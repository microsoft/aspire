// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Recording;
using Aspire.Dashboard.Tests.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Tests.TelemetryRepositoryTests;
using Aspire.Shared.Recording;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Recording;

public sealed class TelemetryRecordingTests
{
    private static readonly DateTime s_testTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Large enough that a few dozen traces fill the smallest allowed budget, so tests stay fast.
    private static readonly string s_payload = new('x', 4_000);

    [Fact]
    public async Task Rolling_OverBudget_EvictsOldestTracesAndStaysUnderBudget()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;

        const int batchCount = 60;
        for (var batch = 0; batch < batchCount; batch++)
        {
            var addContext = new AddContext();
            await context.Repository.AsWriter().AddTracesAsync(addContext, CreateTraceBatch(batch, traceCount: 5));
            Assert.Equal(0, addContext.FailureCount);
        }

        Assert.True(budget.EvictedTraces > 0);
        // Every span sent is counted as received, including those of traces evicted later.
        Assert.Equal(batchCount * 5 * 2, budget.ReceivedSpans);
        Assert.True(budget.IsTruncated);
        Assert.InRange(budget.UsedBytes, 1, budget.MaxBytes);
        Assert.Null(context.Repository.GetTrace(GetTraceId(batch: 0, trace: 0)));
        Assert.NotNull(context.Repository.GetTrace(GetTraceId(batch: batchCount - 1, trace: 4)));
    }

    [Fact]
    public async Task Rolling_AfterEvictingMetricPoints_AcceptsNewPointsForTheSameDimension()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        for (var i = 1; i <= 20; i++)
        {
            await writer.AddMetricsAsync(new AddContext(), CreateMetrics(s_testTime.AddSeconds(i), value: i));
        }

        // Traces fill the store; each eviction pass also removes a share of the metric points.
        for (var batch = 0; budget.EvictedMetricPoints == 0; batch++)
        {
            Assert.True(batch < 1_000, "No metric points were evicted.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        // Eviction cleared the cached point count and latest point of the dimension; they must be reloaded, not reused.
        var addContext = new AddContext();
        await writer.AddMetricsAsync(addContext, CreateMetrics(s_testTime.AddSeconds(1_000), value: 1_000));

        Assert.Equal(0, addContext.FailureCount);
        Assert.Equal(1, addContext.SuccessCount);
        var resource = Assert.Single(context.Repository.GetResources());
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "meter",
            InstrumentName = "requests",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, CancellationToken.None);
        var values = Assert.Single(instrument!.Dimensions).Values;
        Assert.Equal(20 - (int)budget.EvictedMetricPoints + 1, values.Count);
        Assert.Equal(s_testTime.AddSeconds(1_000), values[^1].End);
    }

    [Fact]
    public async Task Rolling_EvictingAllPointsOfADimension_RemovesTheDimension()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        // A high-cardinality counter: each point has its own attribute combination, so its own dimension.
        const int dimensionCount = 20;
        for (var i = 0; i < dimensionCount; i++)
        {
            await writer.AddMetricsAsync(new AddContext(), CreateMetrics(s_testTime.AddSeconds(i), value: i, attributes: [new("path", $"/items/{i}")]));
        }

        // Traces fill the store; each eviction pass also removes a share of the metric points, until none is left.
        for (var batch = 0; budget.EvictedMetricPoints < dimensionCount; batch++)
        {
            Assert.True(batch < 1_000, "Not all metric points were evicted.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        // A new combination must be accepted: the cached dimensions were reloaded after the empty ones were removed.
        var addContext = new AddContext();
        await writer.AddMetricsAsync(addContext, CreateMetrics(s_testTime.AddSeconds(1_000), value: 1_000, attributes: [new("path", "/items/new")]));
        Assert.Equal(1, addContext.SuccessCount);

        var resource = Assert.Single(context.Repository.GetResources());
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "meter",
            InstrumentName = "requests",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, CancellationToken.None);
        var dimension = Assert.Single(instrument!.Dimensions);
        Assert.Equal([new KeyValuePair<string, string>("path", "/items/new")], dimension.Attributes);
    }

    [Fact]
    public async Task FinalizeAsync_OutputWithTrailingSeparator_WritesBesideItAndLeavesOtherDirectoriesAlone()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        await context.Repository.AsWriter().AddTracesAsync(new AddContext(), CreateTraceBatch(batch: 0, traceCount: 1, payload: "small"));
        var root = context.TemporaryDirectory!.CreateSubdirectory("output");
        var outputPath = Path.Combine(root.FullName, "recording");

        // A directory with the name of a fixed staging suffix, such as a user's own or another recorder's.
        var unrelated = Directory.CreateDirectory($"{outputPath}.tmp");
        await File.WriteAllTextAsync(Path.Combine(unrelated.FullName, "keep.txt"), "keep");

        var runStore = new TestDashboardRunStore(databasePath: Path.Combine(context.TemporaryDirectory.FullName, "pool.db"));
        await using var dashboardClient = new TestDashboardClient();
        using var dataSourcePool = TestDashboardDataSource.CreatePool(context.Repository, dashboardClient, runStore);
        using var lifetime = new TestHostApplicationLifetime();
        var options = new DashboardOptions
        {
            Recording =
            {
                Enabled = true,
                OutputPath = outputPath + Path.DirectorySeparatorChar,
                ControlApiKey = "key"
            }
        };
        var session = new RecordingSession(Options.Create(options), dataSourcePool, lifetime, TimeProvider.System, NullLogger<RecordingSession>.Instance);

        await session.FinalizeAsync(CancellationToken.None);

        Assert.Equal(outputPath, session.OutputPath);
        Assert.Equal(
            [RecordingConstants.LogsFileName, RecordingConstants.MetricsFileName, RecordingConstants.ManifestFileName, RecordingConstants.TracesFileName],
            Directory.EnumerateFiles(outputPath).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // The staging directory was moved into place, and the unrelated directory is untouched.
        Assert.Equal(
            ["recording", "recording.tmp"],
            root.EnumerateDirectories().Select(directory => directory.Name).Order(StringComparer.Ordinal));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(unrelated.FullName, "keep.txt")));
    }

    [Fact]
    public async Task Stop_WhenFull_DropsNewTracesButAcceptsLateSpansForRecordedTraces()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Stop);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        await writer.AddTracesAsync(new AddContext(), CreateSpans("kept-trace", ("root", null)));

        // Fill the store until it reaches its soft limit and starts rejecting new traces.
        for (var batch = 0; !budget.RejectsNewTelemetry; batch++)
        {
            Assert.True(batch < 1_000, "The store never filled up.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        var addContext = new AddContext();
        var request = CreateSpans("kept-trace", ("late-child", "root"));
        request.Add(CreateSpans("new-trace", ("root", null))[0]);
        await writer.AddTracesAsync(addContext, request);

        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(1, addContext.FailureCount);
        Assert.Equal(2, context.Repository.GetTrace(GetHexId("kept-trace"))!.Spans.Count);
        Assert.Null(context.Repository.GetTrace(GetHexId("new-trace")));
        Assert.True(budget.DroppedSpans >= 1);
        Assert.Equal(0, budget.EvictedTraces);
    }

    [Fact]
    public async Task Stop_WhenFull_DropsLogsAndMetrics()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Stop);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        for (var batch = 0; !budget.RejectsNewTelemetry; batch++)
        {
            Assert.True(batch < 1_000, "The store never filled up.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        var logsContext = new AddContext();
        await writer.AddLogsAsync(logsContext, CreateLogs(count: 3));
        var metricsContext = new AddContext();
        await writer.AddMetricsAsync(metricsContext, CreateMetrics());

        Assert.Equal(3, logsContext.FailureCount);
        Assert.Equal(1, metricsContext.FailureCount);
        Assert.Equal(3, budget.DroppedLogs);
        Assert.Equal(1, budget.DroppedMetricPoints);
        // Dropped telemetry was still received: the recording isn't empty because nothing was sent.
        Assert.Equal(3, budget.ReceivedLogs);
        Assert.Equal(1, budget.ReceivedMetricPoints);
        Assert.Empty((await context.Repository.GetLogsAsync(CreateLogsContext(), CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Close_RejectsAllTelemetry()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        await context.Repository.AsWriter().AddTracesAsync(new AddContext(), CreateSpans("trace", ("root", null)));

        context.Repository.StorageBudget!.Close();

        var addContext = new AddContext();
        await context.Repository.AsWriter().AddTracesAsync(addContext, CreateSpans("trace", ("child", "root")));

        Assert.Equal(1, addContext.FailureCount);
        Assert.Single(context.Repository.GetTrace(GetHexId("trace"))!.Spans);
    }

    [Fact]
    public void NonRecordingRepository_HasNoBudget()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();

        Assert.Null(context.Repository.StorageBudget);
    }

    [Fact]
    public async Task JsonLinesRecording_WritesOneOtlpRequestPerLineAndImportsIntoAnotherRepository()
    {
        var directory = Directory.CreateTempSubdirectory("aspire-tests-recording-");
        try
        {
            using var source = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            var writer = source.Repository.AsWriter();
            // One more trace than a page, so traces.jsonl has two lines.
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch: 0, traceCount: TelemetryPageReader.TracePageSize + 1, payload: "small"));
            await writer.AddLogsAsync(new AddContext(), CreateLogs(count: 4));
            await writer.AddMetricsAsync(new AddContext(), CreateMetrics());

            var manifest = new RecordingManifest
            {
                AspireVersion = "1.0.0",
                StartedAt = s_testTime,
                EndedAt = s_testTime.AddMinutes(1),
                WhenFull = nameof(RecordingWhenFull.Rolling),
                MaxSizeBytes = RecordingOptions.DefaultMaxSizeBytes,
                Statistics = new RecordingStatistics { UsedBytes = 123 }
            };
            await RecordingJsonLinesWriter.WriteAsync(source.Repository, directory.FullName, manifest, CancellationToken.None);

            Assert.Equal(
                [RecordingConstants.LogsFileName, RecordingConstants.MetricsFileName, RecordingConstants.ManifestFileName, RecordingConstants.TracesFileName],
                directory.EnumerateFiles().Select(file => file.Name).Order(StringComparer.Ordinal));

            // Each line is a complete OTLP export request for the file's signal and nothing else.
            var traceLines = ReadJsonLines(directory, RecordingConstants.TracesFileName);
            Assert.Equal(2, traceLines.Count);
            Assert.All(traceLines, line => Assert.Equal(["resourceSpans"], line.EnumerateObject().Select(property => property.Name)));
            var logLine = Assert.Single(ReadJsonLines(directory, RecordingConstants.LogsFileName));
            Assert.Equal(["resourceLogs"], logLine.EnumerateObject().Select(property => property.Name));
            var metricLine = Assert.Single(ReadJsonLines(directory, RecordingConstants.MetricsFileName));
            Assert.Equal(["resourceMetrics"], metricLine.EnumerateObject().Select(property => property.Name));
            // The test counter is monotonic. Readers need that to tell counters from up-down counters.
            var sum = metricLine.GetProperty("resourceMetrics")[0].GetProperty("scopeMetrics")[0].GetProperty("metrics")[0].GetProperty("sum");
            Assert.True(sum.GetProperty("isMonotonic").GetBoolean());

            // Recordings are for other tools too, so log records carry only their own attributes, not the dashboard's
            // internal aspire.log_id. ("{OriginalFormat}" from the test log is consumed by the dashboard on ingest.)
            var logRecords = logLine.GetProperty("resourceLogs").EnumerateArray()
                .SelectMany(resourceLogs => resourceLogs.GetProperty("scopeLogs").EnumerateArray())
                .SelectMany(scopeLogs => scopeLogs.GetProperty("logRecords").EnumerateArray())
                .ToList();
            Assert.Equal(4, logRecords.Count);
            Assert.All(logRecords, record => Assert.Equal(["Log"], record.GetProperty("attributes").EnumerateArray().Select(attribute => attribute.GetProperty("key").GetString())));

            var readManifest = JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(Path.Combine(directory.FullName, RecordingConstants.ManifestFileName)),
                RecordingJsonSerializerContext.Default.RecordingManifest)!;
            Assert.Equal(123, readManifest.Statistics.UsedBytes);

            using var target = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            var importService = new TelemetryImportService(
                target.Repository,
                new TestOptionsMonitor<DashboardOptions>(new DashboardOptions()),
                NullLogger<TelemetryImportService>.Instance,
                new DashboardActivitySource());
            await importService.ImportFileAsync(directory.FullName, CancellationToken.None);

            var traces = await target.Repository.GetTracesAsync(CreateTracesRequest(), CancellationToken.None);
            Assert.Equal(TelemetryPageReader.TracePageSize + 1, traces.PagedResult.TotalItemCount);
            Assert.Equal(4, (await target.Repository.GetLogsAsync(CreateLogsContext(), CancellationToken.None)).Items.Count);
            var resource = Assert.Single(target.Repository.GetResources());
            Assert.Single(target.Repository.GetInstrumentSummaries(resource.ResourceKey));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportFile_JsonLines_SkipsBlankAndInvalidLines()
    {
        var directory = Directory.CreateTempSubdirectory("aspire-tests-recording-");
        try
        {
            var path = Path.Combine(directory.FullName, "telemetry.jsonl");
            await File.WriteAllLinesAsync(path,
            [
                """{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"app"}}]},"scopeSpans":[{"scope":{"name":"s"},"spans":[{"traceId":"5b8efff798038103d269b633813fc60c","spanId":"eee19b7ec3c1b174","name":"first","startTimeUnixNano":"1","endTimeUnixNano":"2"}]}]}]}""",
                "",
                "not json",
                // Valid JSON, but the trace ID isn't hex. Only the conversion to protobuf finds that.
                """{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"app"}}]},"scopeSpans":[{"scope":{"name":"s"},"spans":[{"traceId":"x","spanId":"eee19b7ec3c1b176","name":"invalid","startTimeUnixNano":"1","endTimeUnixNano":"2"}]}]}]}""",
                """{"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"app"}}]},"scopeSpans":[{"scope":{"name":"s"},"spans":[{"traceId":"5b8efff798038103d269b633813fc60d","spanId":"eee19b7ec3c1b175","name":"second","startTimeUnixNano":"1","endTimeUnixNano":"2"}]}]}]}"""
            ]);

            using var target = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            var importService = new TelemetryImportService(
                target.Repository,
                new TestOptionsMonitor<DashboardOptions>(new DashboardOptions()),
                NullLogger<TelemetryImportService>.Instance,
                new DashboardActivitySource());
            await importService.ImportFileAsync(path, CancellationToken.None);

            var traces = await target.Repository.GetTracesAsync(CreateTracesRequest(), CancellationToken.None);
            Assert.Equal(2, traces.PagedResult.TotalItemCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static List<JsonElement> ReadJsonLines(DirectoryInfo directory, string fileName) =>
        File.ReadAllLines(Path.Combine(directory.FullName, fileName))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();

    private static async Task<SqliteRepositoryTestContext<SqliteTelemetryRepository>> CreateRecordingRepositoryAsync(RecordingWhenFull whenFull)
    {
        var directory = Directory.CreateTempSubdirectory("aspire-tests-recording-");
        try
        {
            var options = new DashboardOptions
            {
                Recording =
                {
                    Enabled = true,
                    OutputPath = Path.Combine(directory.FullName, "recording.zip"),
                    MaxSizeBytes = RecordingOptions.MinimumMaxSizeBytes,
                    WhenFull = whenFull,
                    ControlApiKey = "key"
                }
            };
            var context = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(
                Path.Combine(directory.FullName, "dashboard.db"),
                pooling: true,
                dashboardOptions: Options.Create(options));
            context.TemporaryDirectory = directory;
            return context;
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    private static string GetTraceId(int batch, int trace) => GetHexId($"trace-{batch}-{trace}");

    // CreateSpan stores the UTF-8 bytes of the ID; the repository keys traces by the bytes' lowercase hex.
    private static string GetHexId(string id) => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(id));

    private static RepeatedField<ResourceSpans> CreateTraceBatch(int batch, int traceCount, string? payload = null)
    {
        var spans = new List<Span>();
        for (var trace = 0; trace < traceCount; trace++)
        {
            var traceId = $"trace-{batch}-{trace}";
            var start = s_testTime.AddSeconds(batch).AddMilliseconds(trace);
            spans.Add(CreateSpan(traceId, "root", start, start.AddMilliseconds(5), attributes: [new("payload", payload ?? s_payload)]));
            spans.Add(CreateSpan(traceId, "child", start, start.AddMilliseconds(1), parentSpanId: "root"));
        }

        return [new ResourceSpans { Resource = CreateResource(name: "app"), ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { spans } } } }];
    }

    private static RepeatedField<ResourceSpans> CreateSpans(string traceId, params (string SpanId, string? ParentSpanId)[] spans)
    {
        return
        [
            new ResourceSpans
            {
                Resource = CreateResource(name: "app"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { spans.Select(span => CreateSpan(traceId, span.SpanId, s_testTime, s_testTime.AddMilliseconds(1), parentSpanId: span.ParentSpanId)) }
                    }
                }
            }
        ];
    }

    private static RepeatedField<ResourceLogs> CreateLogs(int count)
    {
        return
        [
            new ResourceLogs
            {
                Resource = CreateResource(name: "app"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords = { Enumerable.Range(0, count).Select(i => CreateLogRecord(time: s_testTime.AddSeconds(i), message: $"log {i}")) }
                    }
                }
            }
        ];
    }

    private static RepeatedField<ResourceMetrics> CreateMetrics(DateTime? time = null, int? value = null, KeyValuePair<string, string>[]? attributes = null)
    {
        return
        [
            new ResourceMetrics
            {
                Resource = CreateResource(name: "app"),
                ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "meter"), Metrics = { CreateSumMetric("requests", time ?? s_testTime, attributes, value: value) } } }
            }
        ];
    }

    private static GetLogsContext CreateLogsContext() => new()
    {
        ResourceKeys = [],
        StartIndex = 0,
        Count = int.MaxValue,
        Filters = []
    };

    private static GetTracesRequest CreateTracesRequest() => new()
    {
        ResourceKeys = [],
        StartIndex = 0,
        Count = 10,
        Filters = []
    };
}
