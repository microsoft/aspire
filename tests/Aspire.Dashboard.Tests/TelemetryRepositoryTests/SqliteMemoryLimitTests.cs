// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Dapper;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.TelemetryRepositoryTests;

public sealed class SqliteMemoryLimitTests
{
    private const long MemoryLimitBytes = 4 * 1024 * 1024;
    private static readonly DateTime s_testTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Logs_OverLimit_EvictsOldest()
    {
        using var context = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([], MemoryLimitBytes);

        for (var i = 0; i < 100; i++)
        {
            await AddLogsAsync(context.Repository, firstIndex: i * 10, count: 10, messageLength: 10_000);
            Assert.InRange(GetUsedBytes(context.Database), 1, MemoryLimitBytes);
        }

        var indexes = await GetLogIndexesAsync(context.Repository);
        Assert.InRange(indexes.Count, 100, 999);
        Assert.Equal(Enumerable.Range(1000 - indexes.Count, indexes.Count), indexes);
    }

    [Fact]
    public async Task Traces_OverLimit_EvictsOldest()
    {
        using var context = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([], MemoryLimitBytes);

        for (var i = 0; i < 1000; i += 10)
        {
            var scopeSpans = new ScopeSpans { Scope = CreateScope() };
            for (var j = i; j < i + 10; j++)
            {
                scopeSpans.Spans.Add(CreateSpan(
                    traceId: $"trace-{j:D4}",
                    spanId: "span",
                    startTime: s_testTime.AddSeconds(j),
                    endTime: s_testTime.AddSeconds(j + 1),
                    attributes: [KeyValuePair.Create("payload", new string('x', 5_000))]));
            }
            await context.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans { Resource = CreateResource(), ScopeSpans = { scopeSpans } }
            });
            Assert.InRange(GetUsedBytes(context.Database), 1, MemoryLimitBytes);
        }

        Assert.Null(context.Repository.GetTrace(GetHexId("trace-0000")));
        Assert.NotNull(context.Repository.GetTrace(GetHexId("trace-0999")));
    }

    [Fact]
    public async Task Metrics_OverLimit_KeepsLogsAndLatestPointOfEachDimension()
    {
        const long limit = 2 * 1024 * 1024;
        using var context = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([], limit);
        await AddLogsAsync(context.Repository, firstIndex: 0, count: 5, messageLength: 100);
        // An unchanged value extends its first point, so this point is the oldest and is still current.
        await AddMetricsAsync(context.Repository, second: 0, value: _ => 1, "constant");

        var names = Enumerable.Range(0, 100).Select(i => $"changing-{i}").ToArray();
        for (var i = 1; i <= 400; i++)
        {
            await AddMetricsAsync(context.Repository, second: i, value: _ => i, names);
            Assert.InRange(GetUsedBytes(context.Database), 1, limit);
        }
        await AddMetricsAsync(context.Repository, second: 401, value: _ => 1, "constant");

        using var connection = context.Database.OpenConnection();
        Assert.InRange(connection.QuerySingle<int>("SELECT COUNT(*) FROM telemetry_metric_points;"), 1_000, 39_999);
        var constant = connection.QuerySingle<(long RepeatCount, long IntegerValue)>("""
            SELECT points.repeat_count, points.integer_value
            FROM telemetry_metric_points AS points
            JOIN telemetry_metric_dimensions AS dimensions ON dimensions.dimension_id = points.dimension_id
            JOIN telemetry_metric_instruments AS instruments ON instruments.instrument_id = dimensions.instrument_id
            WHERE instruments.instrument_name = 'constant';
            """);
        Assert.Equal((2, 1), constant);
        Assert.Equal(Enumerable.Range(0, 5), await GetLogIndexesAsync(context.Repository));
    }

    [Fact]
    public async Task Metrics_LatestPointsExceedLimit_EvictsOldestDimensions()
    {
        const long limit = 1024 * 1024;
        using var context = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([], limit);

        for (var i = 0; i < 50; i++)
        {
            await AddMetricsAsync(context.Repository, second: i, value: _ => 1, Enumerable.Range(i * 100, 100).Select(n => $"metric-{n}").ToArray());
        }

        using var connection = context.Database.OpenConnection();
        Assert.InRange(connection.QuerySingle<int>("SELECT COUNT(*) FROM telemetry_metric_points;"), 1, 4_999);
        Assert.Equal(1, connection.QuerySingle<int>("""
            SELECT COUNT(*)
            FROM telemetry_metric_dimensions AS dimensions
            JOIN telemetry_metric_instruments AS instruments ON instruments.instrument_id = dimensions.instrument_id
            WHERE instruments.instrument_name = 'metric-4999';
            """));
    }

    [Fact]
    public async Task ClearLogs_ReleasesMemory()
    {
        using var context = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([], long.MaxValue);
        var emptyBytes = GetAllocatedBytes(context.Database);
        await AddLogsAsync(context.Repository, firstIndex: 0, count: 500, messageLength: 10_000);
        Assert.InRange(GetAllocatedBytes(context.Database), 5_000_000, long.MaxValue);

        await context.Repository.ClearStructuredLogsAsync();

        // The resource that sent the logs remains, so allow for a few more pages than an empty database.
        Assert.InRange(GetAllocatedBytes(context.Database), 1, emptyBytes + 100_000);
    }

    private static async Task AddLogsAsync(ITelemetryRepositoryWriter repository, int firstIndex, int count, int messageLength)
    {
        var scopeLogs = new ScopeLogs { Scope = CreateScope() };
        for (var i = firstIndex; i < firstIndex + count; i++)
        {
            scopeLogs.LogRecords.Add(CreateLogRecord(time: s_testTime.AddSeconds(i), message: $"{i}:{new string('x', messageLength)}"));
        }

        await repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs { Resource = CreateResource(), ScopeLogs = { scopeLogs } }
        });
    }

    private static async Task AddMetricsAsync(ITelemetryRepositoryWriter repository, int second, Func<string, int> value, params string[] names)
    {
        var scopeMetrics = new ScopeMetrics { Scope = CreateScope() };
        scopeMetrics.Metrics.AddRange(names.Select(name => CreateSumMetric(name, s_testTime.AddSeconds(second), value: value(name))));

        var context = new AddContext();
        await repository.AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics { Resource = CreateResource(), ScopeMetrics = { scopeMetrics } }
        });
        Assert.Equal(0, context.FailureCount);
    }

    private static async Task<List<int>> GetLogIndexesAsync(ITelemetryRepository repository)
    {
        var logs = await repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [], StartIndex = 0, Count = int.MaxValue, Filters = [] }, CancellationToken.None);
        return logs.Items.Select(log => int.Parse(log.Message.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture)).ToList();
    }

    private static long GetUsedBytes(DashboardSqliteDatabase database) => GetPages(database, "page_count - freelist_count");

    private static long GetAllocatedBytes(DashboardSqliteDatabase database) => GetPages(database, "page_count");

    private static long GetPages(DashboardSqliteDatabase database, string expression)
    {
        using var connection = database.OpenConnection();
        return connection.QuerySingle<long>($"SELECT ({expression}) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size;");
    }
}
