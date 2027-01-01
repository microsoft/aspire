// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests;
using Aspire.Tests.Shared.DashboardModel;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.TelemetryRepositoryTests;

public sealed class SqliteTelemetryPersistenceTests(ITestOutputHelper testOutputHelper)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TraceSummaries_TimestampRangeSeeksUsingResourceScope(int selectedResourceCount)
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        var start = DateTime.UnixEpoch.AddMilliseconds(1);
        var end = DateTime.UnixEpoch.AddMilliseconds(3);
        await repositoryContext.Repository.AddTracesAsync(new AddContext(),
        [
            Spans("api",
                CreateSpan("1", "1-1", start.AddTicks(-1), end),
                CreateSpan("2", "2-1", start.AddTicks(-1), end.AddSeconds(1))),
            Spans("worker",
                CreateSpan("1", "1-2", start, end, parentSpanId: "1-1"),
                CreateSpan("2", "2-2", end, end.AddSeconds(1), parentSpanId: "2-1"),
                CreateSpan("3", "3-1", end.AddTicks(-1), end))
        ]);

        ResourceKey[] keys = [new("API", "instance"), new("worker", null)];
        var activities = new ConcurrentQueue<Activity>();
        using var listener = ActivityListenerHelper.Create(repositoryContext.Database.ActivitySource, onActivityStopped: activities.Enqueue);
        var result = await repositoryContext.Repository.GetTraceSummariesAsync(new GetTracesRequest
        {
            ResourceKeys = keys[..selectedResourceCount],
            StartIndex = 0,
            Count = 10,
            Filters =
            [
                new FieldTelemetryFilter { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.GreaterThanOrEqual, Value = "1970-01-01T00:00:00.0015Z" },
                new FieldTelemetryFilter { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.LessThan, Value = "1970-01-01T00:00:00.0035Z" }
            ]
        }, TestContext.Current.CancellationToken);

        // Trace 1 matches through its worker span even with only api selected. Trace 2 has no single span inside the range.
        Assert.Equal(selectedResourceCount == 1 ? ["1"] : ["1", "3"],
            result.PagedResult.Items.Select(trace => GetStringId(trace.TraceId)));

        var sql = Assert.Single(activities.Select(a => a.GetTagItem("db.query.text")).OfType<string>(),
            query => query.Contains("paged_traces AS", StringComparison.Ordinal));
        using var connection = repositoryContext.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        command.Parameters.AddWithValue("@StartIndex", 0);
        command.Parameters.AddWithValue("@Count", 10);
        command.Parameters.AddWithValue("@LatestItemCount", int.MaxValue);
        command.Parameters.AddWithValue("@MaxTraceCount", 100_000);
        command.Parameters.AddWithValue("@TraceFilter0", start.Ticks);
        command.Parameters.AddWithValue("@TraceFilter1", end.Ticks);
        if (selectedResourceCount >= 1)
        {
            command.Parameters.AddWithValue("@ResourceName0", keys[0].Name);
            command.Parameters.AddWithValue("@InstanceId0", keys[0].InstanceId!);
        }
        if (selectedResourceCount == 2)
        {
            command.Parameters.AddWithValue("@ResourceName1", keys[1].Name);
        }

        using var reader = command.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }

        var seekKey = selectedResourceCount == 1 ? "trace_id" : "resource_id";
        Assert.Contains(plan, detail => detail.StartsWith("SEARCH s ", StringComparison.Ordinal) &&
            detail.Contains($"{seekKey}=? AND start_time_ticks>? AND start_time_ticks<?", StringComparison.Ordinal));

        static ResourceSpans Spans(string resource, params Span[] spans) => new()
        {
            Resource = CreateResource(resource, "instance"),
            ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { spans } } }
        };
    }

    [Fact]
    public async Task ResourceSignalAvailability_UsesIndexedExistenceProbes()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        using var connection = repositoryContext.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + SqliteTelemetryRepository.ResourceSignalAvailabilitySql;
        using var reader = command.ExecuteReader();
        var probes = new List<string>();
        while (reader.Read())
        {
            var detail = reader.GetString(3);
            if (detail.Contains("telemetry_logs", StringComparison.Ordinal) ||
                detail.Contains("telemetry_spans", StringComparison.Ordinal) ||
                detail.Contains("telemetry_metric_instruments", StringComparison.Ordinal))
            {
                probes.Add(detail);
            }
        }

        Assert.Equal(4, probes.Count);
        Assert.All(probes, probe =>
        {
            Assert.StartsWith("SEARCH ", probe);
            Assert.Contains("USING COVERING INDEX", probe);
        });
    }

    [Theory]
    [InlineData(FilterCondition.GreaterThanOrEqual, "1970-01-01T00:00:00.0015Z", FilterCondition.LessThan, "1970-01-01T00:00:00.0035Z")]
    [InlineData(FilterCondition.GreaterThan, "1970-01-01T00:00:00.0005Z", FilterCondition.LessThanOrEqual, "1970-01-01T00:00:00.0025Z")]
    public async Task LogSummaries_TimestampRangeSeeksLogsAndPageAttributes(
        FilterCondition lowerCondition, string lowerBound, FilterCondition upperCondition, string upperBound)
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        await repositoryContext.Repository.AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = CreateResource(),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords =
                        {
                            CreateLogRecord(time: DateTime.UnixEpoch.AddTicks(9_999), message: "before"),
                            CreateLogRecord(time: DateTime.UnixEpoch.AddTicks(10_000), message: "first",
                                attributes: [KeyValuePair.Create("exception.message", "first exception")]),
                            CreateLogRecord(time: DateTime.UnixEpoch.AddTicks(29_999), message: "last"),
                            CreateLogRecord(time: DateTime.UnixEpoch.AddTicks(30_000), message: "after")
                        }
                    }
                }
            }
        ]);

        var activities = new ConcurrentQueue<Activity>();
        using var listener = ActivityListenerHelper.Create(repositoryContext.Database.ActivitySource, onActivityStopped: activities.Enqueue);
        var result = await repositoryContext.Repository.GetLogSummariesAsync(new GetLogsContext
        {
            ResourceKeys = [],
            StartIndex = 0,
            Count = 1,
            Filters =
            [
                new FieldTelemetryFilter { Field = KnownStructuredLogFields.TimestampField, Condition = lowerCondition, Value = lowerBound },
                new FieldTelemetryFilter { Field = KnownStructuredLogFields.TimestampField, Condition = upperCondition, Value = upperBound }
            ]
        }, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.TotalItemCount);
        var summary = Assert.Single(result.Items);
        Assert.Equal("first", summary.Message);
        Assert.Equal("first exception", summary.ExceptionText);

        var sql = Assert.Single(activities.Select(a => a.GetTagItem("db.query.text")).OfType<string>(),
            query => query.Contains("log_attribute_summaries AS", StringComparison.Ordinal));
        using var connection = repositoryContext.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        command.Parameters.AddWithValue("@StartIndex", 0);
        command.Parameters.AddWithValue("@Count", 1);
        command.Parameters.AddWithValue("@LatestItemCount", int.MaxValue);
        command.Parameters.AddWithValue("@MaxLogCount", 100_000);
        command.Parameters.AddWithValue("@FilterValue0", DateTime.UnixEpoch.AddMilliseconds(1).Ticks);
        command.Parameters.AddWithValue("@FilterValue1", DateTime.UnixEpoch.AddMilliseconds(3).Ticks);
        using var reader = command.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, detail => detail.StartsWith("SEARCH l ", StringComparison.Ordinal) &&
            detail.Contains("timestamp_ticks>? AND timestamp_ticks<?", StringComparison.Ordinal));
        Assert.Contains(plan, detail => detail.StartsWith("SEARCH a ", StringComparison.Ordinal) &&
            detail.Contains("log_id=?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunReadAsync_CancellationInterruptsLongRunningQuery()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        using var cancellationSource = new CancellationTokenSource();
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var queryTask = SqliteTelemetryRepository.RunReadAsync(token =>
        {
            using var connection = repositoryContext.Database.OpenConnection();
            using var interrupt = connection.RegisterInterrupt(token);
            // Signal from inside the statement so cancellation can't happen before SQLite starts executing it.
            // Return immediately so the cancellation interrupts SQLite's recursive query, not managed code.
            connection.CreateFunction("query_started", () =>
            {
                queryStarted.TrySetResult();
                return 1;
            });

            using var command = connection.CreateCommand();
            // This query is deliberately too large to complete within the test timeout without interruption.
            command.CommandText = """
                WITH RECURSIVE numbers(value) AS (
                    SELECT query_started()
                    UNION ALL
                    SELECT value + 1 FROM numbers WHERE value < 1000000000
                )
                SELECT SUM(value) FROM numbers;
                """;
            return command.ExecuteScalar();
        }, cancellationSource.Token);

        await queryStarted.Task.DefaultTimeout();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queryTask).DefaultTimeout();
    }

    [Fact]
    public async Task RunReadAsync_CancellationTranslatesOtherSqliteErrors()
    {
        using var cancellationSource = new CancellationTokenSource();

        var queryTask = SqliteTelemetryRepository.RunReadAsync<object?>(_ =>
        {
            cancellationSource.Cancel();

            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INVALID SQL";
            return command.ExecuteScalar();
        }, cancellationSource.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queryTask).DefaultTimeout();
    }

    [Fact]
    public async Task Cache_UsesCanonicalResourceViewAndScopeAcrossSignals()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var startTime = new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        var resource = CreateResource(attributes: [KeyValuePair.Create("resource-key", "resource-value")]);
        var scope = CreateScope(name: "SharedScope", attributes: [KeyValuePair.Create("scope-key", "scope-value")]);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);

        await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = resource,
                ScopeLogs = { new ScopeLogs { Scope = scope, LogRecords = { CreateLogRecord() } } }
            }
        });
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = resource,
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = scope,
                        Spans = { CreateSpan("cache-trace", "cache-span", startTime, startTime.AddSeconds(1)) }
                    }
                }
            }
        });
        await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = resource,
                ScopeMetrics = { new ScopeMetrics { Scope = scope, Metrics = { CreateSumMetric("requests", startTime) } } }
            }
        });

        var cachedResource = Assert.Single(repositoryContext.Repository.GetResources());
        var log = Assert.Single((await repositoryContext.Repository.GetLogsAsync(CreateLogsContext(), cancellationToken: CancellationToken.None)).Items);
        var span = Assert.Single(Assert.Single((await repositoryContext.Repository.GetTracesAsync(GetTracesRequest.ForResourceKey(cachedResource.ResourceKey), cancellationToken: CancellationToken.None)).PagedResult.Items).Spans);
        var instrument = Assert.Single(repositoryContext.Repository.GetInstrumentSummaries(cachedResource.ResourceKey));

        Assert.Same(cachedResource, log.ResourceView.Resource);
        Assert.Same(cachedResource, span.Source.Resource);
        Assert.Same(log.ResourceView, span.Source);
        Assert.Same(log.Scope, span.Scope);
        Assert.Same(log.Scope, instrument.Parent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstrumentedPeer_RemainsInstrumented(bool resolvePeerDuringIngestion)
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var resolvePeer = resolvePeerDuringIngestion;
        var backend = ModelTestHelpers.CreateResource(resourceName: "backend-TestId", displayName: "backend");
        using var outgoingPeerResolver = new TestOutgoingPeerResolver(onResolve: _ => resolvePeer ? (backend.Name, backend) : (null, null));
        using (var repositoryContext = await CreateRepositoryAsync(workspace.Path, outgoingPeerResolvers: [outgoingPeerResolver]))
        {
            await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(name: "backend", instanceId: "TestId"),
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord() } } }
                }
            });
            await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans
                {
                    Resource = CreateResource(name: "frontend", instanceId: "TestId"),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = CreateScope(),
                            Spans =
                            {
                                CreateSpan(
                                    traceId: "peer-trace",
                                    spanId: "peer-span",
                                    startTime: DateTime.UnixEpoch,
                                    endTime: DateTime.UnixEpoch.AddSeconds(1),
                                    attributes: [KeyValuePair.Create(OtlpSpan.PeerServiceAttributeKey, "backend")],
                                    kind: Span.Types.SpanKind.Client)
                            }
                        }
                    }
                }
            });

            if (!resolvePeerDuringIngestion)
            {
                resolvePeer = true;
                await outgoingPeerResolver.InvokePeerChanges();
            }
        }

        using var reopenedContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
        var backendResource = Assert.IsType<OtlpResource>(
            reopenedContext.Repository.GetResource(new ResourceKey("backend", "TestId")));
        Assert.False(backendResource.UninstrumentedPeer);

        var span = Assert.Single(reopenedContext.Repository.GetTrace(GetHexId("peer-trace"))!.Spans);
        Assert.Same(backendResource, span.UninstrumentedPeer);
    }

    [Fact]
    public async Task InMemory_PeerRecalculation_UpdatesSpansAcrossWriteBatches()
    {
        // More spans than one write batch, so rows are still being consumed after the first batch is written.
        const int spanCount = 120;
        var resolvePeer = false;
        var backend = ModelTestHelpers.CreateResource(resourceName: "backend-TestId", displayName: "backend");
        using var outgoingPeerResolver = new TestOutgoingPeerResolver(onResolve: _ => resolvePeer ? (backend.Name, backend) : (null, null));
        using var repositoryContext = await SqliteRepositoryTestHelpers.CreateInMemoryTelemetryRepositoryAsync([outgoingPeerResolver], memoryLimitBytes: long.MaxValue);
        var scopeSpans = new ScopeSpans { Scope = CreateScope() };
        for (var i = 0; i < spanCount; i++)
        {
            scopeSpans.Spans.Add(CreateSpan(
                traceId: "peer-trace",
                spanId: $"span-{i:D3}",
                startTime: DateTime.UnixEpoch,
                endTime: DateTime.UnixEpoch.AddSeconds(1),
                attributes: [KeyValuePair.Create(OtlpSpan.PeerServiceAttributeKey, "backend")],
                kind: Span.Types.SpanKind.Client));
        }
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans { Resource = CreateResource(name: "frontend", instanceId: "TestId"), ScopeSpans = { scopeSpans } }
        });

        resolvePeer = true;
        await outgoingPeerResolver.InvokePeerChanges();

        var spans = repositoryContext.Repository.GetTrace(GetHexId("peer-trace"))!.Spans;
        Assert.Equal(spanCount, spans.Count);
        Assert.All(spans, span => Assert.Equal("backend", span.UninstrumentedPeer?.ResourceName));
    }

    [Fact]
    public async Task Cache_ReusesPersistedMetadata()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var startTime = new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(attributes: [KeyValuePair.Create("resource-key", "resource-value")]),
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope("TestScope"), LogRecords = { CreateLogRecord() } } }
                }
            });
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics = { new ScopeMetrics { Scope = CreateScope("TestScope"), Metrics = { CreateSumMetric("requests", startTime) } } }
                }
            });
        }

        using var historicalContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
        var firstResource = Assert.Single(historicalContext.Repository.GetResources());

        var secondResource = Assert.Single(historicalContext.Repository.GetResources());
        var summary = Assert.Single(historicalContext.Repository.GetInstrumentSummaries(firstResource.ResourceKey));
        var views = firstResource.GetViews().OrderBy(view => view.Properties.Length).ToList();

        Assert.Same(firstResource, secondResource);
        Assert.Collection(views,
            view =>
            {
                Assert.Same(firstResource, view.Resource);
                Assert.Empty(view.Properties);
            },
            view =>
            {
                Assert.Same(firstResource, view.Resource);
                var property = Assert.Single(view.Properties);
                Assert.Equal(KeyValuePair.Create("resource-key", "resource-value"), property);
            });
        Assert.Equal("requests", summary.Name);
    }

    [Fact]
    public async Task Metrics_ReopenWithResourceView()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(attributes: [KeyValuePair.Create("resource-key", "resource-value")]),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope("TestScope"),
                            Metrics = { CreateSumMetric("requests", new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc)) }
                        }
                    }
                }
            });
        }

        using var reopenedContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
        var resource = Assert.Single(reopenedContext.Repository.GetResources());
        var views = resource.GetViews().OrderBy(view => view.Properties.Length).ToArray();
        var instrument = Assert.Single(reopenedContext.Repository.GetInstrumentSummaries(resource.ResourceKey));

        Assert.Collection(views,
            view => Assert.Empty(view.Properties),
            view => Assert.Equal(KeyValuePair.Create("resource-key", "resource-value"), Assert.Single(view.Properties)));
        Assert.Same(views[1], instrument.ResourceView);
    }

    [Fact]
    public async Task Metrics_ReopenAndAddWithChangedResourceAttributes()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var startTime = new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        ResourceMetrics CreateMetrics(string version) => new()
        {
            Resource = CreateResource(attributes: [KeyValuePair.Create("service.version", version)]),
            ScopeMetrics =
            {
                new ScopeMetrics { Scope = CreateScope("TestScope"), Metrics = { CreateSumMetric("requests", startTime) } }
            }
        };

        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics> { CreateMetrics("1") });
        }

        // The resource comes back from the database on the write path, before the cache was populated. Its instrument
        // still points to the view of version 1, which the export of version 2 doesn't bring along.
        using var reopenedContext = await CreateRepositoryAsync(workspace.Path);
        var context = new AddContext();
        await reopenedContext.Repository.AddMetricsAsync(context, new RepeatedField<ResourceMetrics> { CreateMetrics("2") });

        Assert.Equal(0, context.FailureCount);
        var resource = Assert.Single(reopenedContext.Repository.GetResources());
        Assert.Single(reopenedContext.Repository.GetInstrumentSummaries(resource.ResourceKey));
    }

    [Fact]
    public async Task Logs_ReopenFromNormalizedRowsWithStableIds()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        long logId;
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = CreateScope("TestLogger"),
                            LogRecords = { CreateLogRecord() }
                        }
                    }
                }
            });

            var log = Assert.Single((await repositoryContext.Repository.GetLogsAsync(CreateLogsContext(), cancellationToken: CancellationToken.None)).Items);
            logId = log.InternalId;
        }

        {
            using var historicalContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
            var log = Assert.Single((await historicalContext.Repository.GetLogsAsync(CreateLogsContext(), cancellationToken: CancellationToken.None)).Items);
            Assert.Equal(logId, log.InternalId);
            Assert.Equal("Test Value!", log.Message);
            Assert.Equal("TestLogger", log.Scope.Name);
            Assert.Equal(logId, historicalContext.Repository.GetLog(logId)!.InternalId);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'telemetry_records';";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_logs;";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Traces_ReopenFromNormalizedRowsWithStableEventIds()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var link = new Span.Types.Link
        {
            TraceId = ByteString.CopyFromUtf8("2"),
            SpanId = ByteString.CopyFromUtf8("2-1"),
            TraceState = "state"
        };
        Guid eventId;
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans
                {
                    Resource = CreateResource(),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = CreateScope("TestSource"),
                            Spans =
                            {
                                CreateSpan(
                                    traceId: "1",
                                    spanId: "1-1",
                                    startTime,
                                    startTime.AddSeconds(2),
                                    events: [CreateSpanEvent("event", 1, [KeyValuePair.Create("event-key", "event-value")])],
                                    links: [link],
                                    attributes: [KeyValuePair.Create("span-key", "span-value")]),
                                CreateSpan("1", "1-2", startTime.AddSeconds(1), startTime.AddSeconds(2), parentSpanId: "1-1")
                            }
                        }
                    }
                }
            });

            var trace = Assert.Single((await repositoryContext.Repository.GetTracesAsync(GetTracesRequest.ForResourceKey(new ResourceKey("TestService", "TestId")), cancellationToken: CancellationToken.None)).PagedResult.Items);
            eventId = Assert.Single(trace.FirstSpan.Events).InternalId;
        }

        {
            using var historicalContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
            var trace = Assert.Single((await historicalContext.Repository.GetTracesAsync(GetTracesRequest.ForResourceKey(new ResourceKey("TestService", "TestId")), cancellationToken: CancellationToken.None)).PagedResult.Items);
            Assert.Equal("TestSource", trace.FirstSpan.Scope.Name);
            Assert.Equal(KeyValuePair.Create("span-key", "span-value"), Assert.Single(trace.FirstSpan.Attributes));
            var spanEvent = Assert.Single(trace.FirstSpan.Events);
            Assert.Equal(eventId, spanEvent.InternalId);
            Assert.Equal(KeyValuePair.Create("event-key", "event-value"), Assert.Single(spanEvent.Attributes));
            var persistedLink = Assert.Single(trace.FirstSpan.Links);
            Assert.Equal(link.TraceId.ToHexString(), persistedLink.TraceId);
            Assert.Equal(link.SpanId.ToHexString(), persistedLink.SpanId);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'telemetry_records';";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_spans;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Metrics_ReopenFromNormalizedRows()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope("TestMeter"),
                            Metrics = { CreateSumMetric("requests", startTime, attributes: [KeyValuePair.Create("route", "/api")], value: 42) }
                        }
                    }
                }
            });
        }

        {
            using var historicalContext = await CreateRepositoryAsync(workspace.Path, readOnly: true);
            var resourceKey = new ResourceKey("TestService", "TestId");
            var summary = Assert.Single(historicalContext.Repository.GetInstrumentSummaries(resourceKey));
            Assert.Equal("requests", summary.Name);
            Assert.Equal("TestMeter", summary.Parent.Name);

            var instrument = await historicalContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                ResourceKey = resourceKey,
                MeterName = "TestMeter",
                InstrumentName = "requests",
                StartTime = startTime.AddMinutes(-1),
                EndTime = startTime.AddMinutes(1)
            }, cancellationToken: CancellationToken.None);
            var dimension = Assert.Single(instrument!.Dimensions);
            Assert.Equal(KeyValuePair.Create("route", "/api"), Assert.Single(dimension.Attributes));
            var routeValues = Assert.Single(instrument.KnownAttributeValues);
            Assert.Equal("route", routeValues.Key);
            Assert.Equal("/api", Assert.Single(routeValues.Value));
            Assert.Equal(42, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_metric_points;";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metrics_ReopenRestoresPointCountsForRetention(bool failFirstWrite)
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var options = Options.Create(new DashboardOptions
        {
            TelemetryLimits = new TelemetryLimitOptions { MaxMetricsCount = 3 }
        });

        ResourceMetrics CreatePoints(params int[] values) => new()
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics
                {
                    Scope = CreateScope("TestMeter"),
                    Metrics =
                    {
                        values.Select(value => CreateSumMetric(
                            "requests",
                            startTime.AddMinutes(value),
                            attributes: [KeyValuePair.Create("route", "/api"), KeyValuePair.Create("method", "GET")],
                            value: value))
                    }
                }
            }
        };

        using (var repositoryContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(databasePath, dashboardOptions: options))
        {
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                CreatePoints(1, 2, 3)
            });
        }

        using var reopenedContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(databasePath, dashboardOptions: options);
        if (failFirstWrite)
        {
            using var connection = reopenedContext.Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER fail_metric_trim BEFORE DELETE ON telemetry_metric_points
                BEGIN
                    SELECT RAISE(ABORT, 'test metric trim failure');
                END;
                """;
            command.ExecuteNonQuery();

            await Assert.ThrowsAsync<SqliteException>(() => reopenedContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                CreatePoints(4)
            }));

            command.CommandText = "DROP TRIGGER fail_metric_trim;";
            command.ExecuteNonQuery();
        }

        var context = new AddContext();
        await reopenedContext.Repository.AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            CreatePoints(3, 4, 4, 5)
        });
        Assert.Equal(4, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);

        var instrument = await reopenedContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "TestMeter",
            InstrumentName = "requests",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.Equal([3L, 4L, 5L], Assert.Single(instrument!.Dimensions).Values.Select(value => Assert.IsType<MetricValue<long>>(value).Value));
    }

    [Fact]
    public async Task Metrics_HistogramPackedStorage_ReopensAndRejectsChangedBucketCountLength()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            var histogram = CreateHistogramMetric("histogram", startTime);
            histogram.Histogram.DataPoints[0].ExplicitBounds.Clear();
            histogram.Histogram.DataPoints[0].ExplicitBounds.Add([1, 2]);
            var addContext = new AddContext();
            await repositoryContext.Repository.AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics = { new ScopeMetrics { Scope = CreateScope("TestMeter"), Metrics = { histogram } } }
                }
            });
            Assert.Equal(1, addContext.SuccessCount);
            Assert.Equal(0, addContext.FailureCount);
        }

        using (var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT length(bucket_counts) FROM telemetry_metric_points;";
            Assert.Equal(24L, command.ExecuteScalar());
            command.CommandText = "SELECT length(explicit_bounds) FROM telemetry_metric_points;";
            Assert.Equal(16L, command.ExecuteScalar());
            command.CommandText = """
                SELECT COUNT(*)
                FROM sqlite_schema
                WHERE type = 'table'
                  AND name IN ('telemetry_metric_histograms', 'telemetry_metric_histogram_bucket_counts', 'telemetry_metric_histogram_explicit_bounds');
                """;
            Assert.Equal(0L, command.ExecuteScalar());
        }

        using var reopenedContext = await CreateRepositoryAsync(workspace.Path);
        var changedHistogram = CreateHistogramMetric("histogram", startTime.AddMinutes(1));
        changedHistogram.Histogram.DataPoints[0].BucketCounts.Add(4);
        var changedContext = new AddContext();
        await reopenedContext.Repository.AddMetricsAsync(changedContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics = { new ScopeMetrics { Scope = CreateScope("TestMeter"), Metrics = { changedHistogram } } }
            }
        });

        Assert.Equal(0, changedContext.SuccessCount);
        Assert.Equal(1, changedContext.FailureCount);
        var instrument = await reopenedContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "TestMeter",
            InstrumentName = "histogram",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        var value = Assert.IsType<HistogramValue>(Assert.Single(Assert.Single(instrument!.Dimensions).Values));
        Assert.Equal([1UL, 2UL, 3UL], value.Values);
        Assert.Equal([1d, 2d], value.ExplicitBounds);
    }

    [Fact]
    public async Task Metrics_EquivalentAttributesShareIndexedDimension()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            var addContext = new AddContext();
            foreach (var attributes in new[]
            {
                new[] { KeyValuePair.Create("second", "2"), KeyValuePair.Create("first", "1") },
                new[] { KeyValuePair.Create("first", "1"), KeyValuePair.Create("second", "2") },
                new[] { KeyValuePair.Create("first", "different") }
            })
            {
                await repositoryContext.Repository.AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
                {
                    new ResourceMetrics
                    {
                        Resource = CreateResource(),
                        ScopeMetrics =
                        {
                            new ScopeMetrics
                            {
                                Scope = CreateScope("TestMeter"),
                                Metrics = { CreateSumMetric("requests", startTime, attributes: attributes) }
                            }
                        }
                    }
                });
            }
            Assert.Equal(0, addContext.FailureCount);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_metric_dimensions;";
        Assert.Equal(2L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'ix_telemetry_metric_dimensions_hash';";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Scopes_AreSharedAcrossLogsTracesAndMetrics()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var scope = CreateScope(name: "SharedScope", attributes: [KeyValuePair.Create("scope-key", "scope-value")]);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = scope,
                            LogRecords = { CreateLogRecord() }
                        }
                    }
                }
            });
            await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans
                {
                    Resource = CreateResource(),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = scope,
                            Spans = { CreateSpan("shared-trace", "shared-span", startTime, startTime.AddSeconds(1)) }
                        }
                    }
                }
            });
            await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = scope,
                            Metrics = { CreateSumMetric("requests", startTime) }
                        }
                    }
                }
            });
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_scopes WHERE scope_name = 'SharedScope';";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = """
            SELECT COUNT(DISTINCT scope_id)
            FROM (
                SELECT scope_id FROM telemetry_logs
                UNION ALL
                SELECT scope_id FROM telemetry_spans
                UNION ALL
                SELECT scope_id FROM telemetry_metric_instruments
            );
            """;
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = """
            SELECT COUNT(*)
            FROM telemetry_scope_attributes
            WHERE attribute_key = 'scope-key' AND attribute_value = 'scope-value';
            """;
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = """
            SELECT COUNT(*)
            FROM sqlite_schema
            WHERE type = 'table' AND name IN (
                'telemetry_log_scopes',
                'telemetry_log_scope_attributes',
                'telemetry_trace_scopes',
                'telemetry_trace_scope_attributes',
                'telemetry_metric_scopes',
                'telemetry_metric_scope_attributes');
            """;
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Scopes_ReopenAndReusePersistedScopesWithAndWithoutAttributes()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var attributedScope = CreateScope(name: "AttributedScope", attributes: [KeyValuePair.Create("scope-key", "scope-value")]);
        var emptyScope = CreateScope(name: "EmptyScope");

        for (var iteration = 0; iteration < 2; iteration++)
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            var addContext = new AddContext();
            await repositoryContext.Repository.AddLogsAsync(addContext, new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(),
                    ScopeLogs =
                    {
                        new ScopeLogs { Scope = attributedScope, LogRecords = { CreateLogRecord() } },
                        new ScopeLogs { Scope = emptyScope, LogRecords = { CreateLogRecord() } }
                    }
                }
            });
            Assert.Equal(0, addContext.FailureCount);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_scopes;";
        Assert.Equal(2L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_scope_attributes;";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_logs;";
        Assert.Equal(4L, command.ExecuteScalar());
    }

    [Fact]
    public async Task ResourceViews_EquivalentAttributesShareNormalizedRows()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        {
            using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
            var addContext = new AddContext();
            await repositoryContext.Repository.AddLogsAsync(addContext, new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = CreateResource(attributes: [KeyValuePair.Create("second", "2"), KeyValuePair.Create("first", "1")]),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = CreateScope(),
                            LogRecords = { CreateLogRecord() }
                        }
                    }
                },
                new ResourceLogs
                {
                    Resource = CreateResource(attributes: [KeyValuePair.Create("first", "1"), KeyValuePair.Create("second", "2")]),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = CreateScope(),
                            LogRecords = { CreateLogRecord() }
                        }
                    }
                }
            });
            Assert.Equal(0, addContext.FailureCount);
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resource_views;";
        Assert.Equal(2L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resource_view_attributes;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public async Task ResourceViews_LimitRejectsNewNormalizedRow()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        var addContext = new AddContext();
            await repositoryContext.Repository.AddLogsAsync(addContext, new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords = { CreateLogRecord() }
                    }
                }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        using (var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                WITH RECURSIVE numbers(value) AS (
                    SELECT 1
                    UNION ALL
                    SELECT value + 1 FROM numbers WHERE value < {TelemetryRepositoryLimits.MaxResourceViewCount - 1}
                )
                INSERT INTO telemetry_resource_views (resource_id)
                SELECT resource_id
                FROM telemetry_resources
                CROSS JOIN numbers;
                """;
            command.ExecuteNonQuery();
            command.CommandText = "SELECT COUNT(*) FROM telemetry_resource_views;";
            Assert.Equal((long)TelemetryRepositoryLimits.MaxResourceViewCount, command.ExecuteScalar());
        }

            await repositoryContext.Repository.AddLogsAsync(addContext, new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(attributes: [KeyValuePair.Create("new", "value")]),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords = { CreateLogRecord() }
                    }
                }
            }
        });

        Assert.Equal(1, addContext.FailureCount);
    }

    [Fact]
    public async Task Scopes_AreDeletedAfterTheirFinalOwnerIsCleared()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var scope = CreateScope("SharedScope");
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(),
                ScopeLogs = { new ScopeLogs { Scope = scope, LogRecords = { CreateLogRecord() } } }
            }
        });
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = scope,
                        Spans = { CreateSpan("shared-trace", "shared-span", startTime, startTime.AddSeconds(1)) }
                    }
                }
            }
        });
        await repositoryContext.Repository.AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = scope,
                        Metrics = { CreateSumMetric("requests", startTime) }
                    }
                }
            }
        });

        await repositoryContext.Repository.ClearStructuredLogsAsync();
        Assert.Equal(1L, GetScopeCount(databasePath));
        await repositoryContext.Repository.ClearTracesAsync();
        Assert.Equal(1L, GetScopeCount(databasePath));
        await repositoryContext.Repository.ClearMetricsAsync();
        Assert.Equal(0L, GetScopeCount(databasePath));
    }

    [Fact]
    public async Task ResourcesAndResourceViews_AreRetainedAfterSignalsCleared()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path);
        await repositoryContext.Repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(attributes: [KeyValuePair.Create("signal", "logs")]),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope("Logger"), LogRecords = { CreateLogRecord() } } }
            }
        });
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(attributes: [KeyValuePair.Create("signal", "traces")]),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope("Tracer"),
                        Spans = { CreateSpan("trace", "span", startTime, startTime.AddSeconds(1)) }
                    }
                }
            }
        });

        await repositoryContext.Repository.ClearStructuredLogsAsync();
        await repositoryContext.Repository.ClearTracesAsync();

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resources;";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resource_views;";
        Assert.Equal(3L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resource_view_attributes;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public async Task TraceTrimming_DoesNotRecalculateResourceFlags()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = GetDatabasePath(workspace.Path);
        var startTime = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        using var repositoryContext = await CreateRepositoryAsync(workspace.Path, maxTraceCount: 1);
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "FirstService", instanceId: "first"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { CreateSpan("first-trace", "first-span", startTime, startTime.AddSeconds(1)) }
                    }
                }
            }
        });
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "SecondService", instanceId: "second"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { CreateSpan("second-trace", "second-span", startTime.AddMinutes(1), startTime.AddMinutes(1).AddSeconds(1)) }
                    }
                }
            }
        });

        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_traces;";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM telemetry_resources WHERE has_traces = 1;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    private static long GetScopeCount(string databasePath)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM telemetry_scopes;";
        return (long)command.ExecuteScalar()!;
    }

    private static string GetDatabasePath(string workspacePath) => Path.Combine(workspacePath, "dashboard.db");

    private static async Task<SqliteRepositoryTestContext<SqliteTelemetryRepository>> CreateRepositoryAsync(
        string workspacePath,
        bool readOnly = false,
        int? maxTraceCount = null,
        IEnumerable<IOutgoingPeerResolver>? outgoingPeerResolvers = null)
    {
        var options = new DashboardOptions();
        options.TelemetryLimits.MaxTraceCount = maxTraceCount ?? options.TelemetryLimits.MaxTraceCount;
        var context = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(
            GetDatabasePath(workspacePath),
            readOnly,
            dashboardOptions: Options.Create(options),
            outgoingPeerResolvers: outgoingPeerResolvers);
        return context;
    }

    private static GetLogsContext CreateLogsContext()
    {
        return new GetLogsContext
        {
            ResourceKeys = [],
            StartIndex = 0,
            Count = 10,
            Filters = []
        };
    }
}