// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Recording;
using Aspire.Dashboard.Tests.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Tests.TelemetryRepositoryTests;
using Aspire.Shared.Recording;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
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
    public async Task Rolling_EvictingAllTelemetryOfAResource_RemovesTheResource()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        // Short-lived processes, as in a build: each instance is its own resource, with a log and a metric instrument.
        const int jobCount = 20;
        for (var i = 0; i < jobCount; i++)
        {
            await AddJobTelemetryAsync(writer, $"instance-{i}");
        }
        Assert.Equal(jobCount, context.Repository.GetResources().Count(resource => resource.ResourceName == "job"));

        // A long-running service fills the store, and eviction removes the oldest telemetry, eventually all the jobs'.
        for (var batch = 0; budget.EvictedLogs < jobCount || budget.EvictedMetricPoints < jobCount; batch++)
        {
            Assert.True(batch < 1_000, "Not all job telemetry was evicted.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        Assert.Equal(["app"], context.Repository.GetResources().Select(resource => resource.ResourceName));

        // The caches were cleared with the deleted rows, so a new instance is added as a new resource.
        await AddJobTelemetryAsync(writer, "instance-new");
        Assert.Equal(
            [("app", "TestId"), ("job", "instance-new")],
            context.Repository.GetResources().Select(resource => (resource.ResourceName, resource.InstanceId)).Order());
        var job = context.Repository.GetResources().Single(resource => resource.ResourceName == "job");
        Assert.Single(context.Repository.GetInstrumentSummaries(job.ResourceKey));

        static async Task AddJobTelemetryAsync(ITelemetryRepositoryWriter writer, string instanceId)
        {
            var logs = new AddContext();
            await writer.AddLogsAsync(logs,
            [
                new ResourceLogs
                {
                    Resource = CreateResource(name: "job", instanceId: instanceId),
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(time: s_testTime, message: "done") } } }
                }
            ]);
            var metrics = new AddContext();
            await writer.AddMetricsAsync(metrics,
            [
                new ResourceMetrics
                {
                    Resource = CreateResource(name: "job", instanceId: instanceId),
                    ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "meter"), Metrics = { CreateSumMetric("requests", s_testTime.AddSeconds(1)) } } }
                }
            ]);
            Assert.Equal((1, 1), (logs.SuccessCount, metrics.SuccessCount));
        }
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

        // On Windows, the recording doesn't inherit its parent's ACL: only the current user has access.
        if (OperatingSystem.IsWindows())
        {
            AssertOnlyCurrentUserHasAccess(outputPath);
        }
    }

    [Fact]
    public async Task Rolling_OneTraceHoldsTheWholeStore_EvictsOnlyItsOldestSpans()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        // A build or test run: every span is under one root, which ends, and so is exported, last.
        const int spanCount = 400;
        for (var i = 0; i < spanCount; i++)
        {
            await AddSpanAsync($"span-{i:D3}", parentSpanId: "root", s_testTime.AddSeconds(i), s_testTime.AddSeconds(i + 1));
        }
        await AddSpanAsync("root", parentSpanId: null, s_testTime, s_testTime.AddSeconds(spanCount + 1));

        Assert.Equal(0, budget.EvictedTraces);
        Assert.InRange(budget.EvictedSpans, 1, spanCount - 1);
        Assert.True(budget.IsTruncated);
        Assert.InRange(budget.UsedBytes, 1, budget.MaxBytes);

        // The spans that are left are the newest ones, without gaps, and the root although it started first.
        var trace = Assert.Single(Assert.Single(context.Repository.ReadTracePages(pageSize: 10, CancellationToken.None)));
        Assert.Equal(
            Enumerable.Range((int)budget.EvictedSpans, spanCount - (int)budget.EvictedSpans).Select(i => GetHexId($"span-{i:D3}")).Append(GetHexId("root")).Order(StringComparer.Ordinal),
            trace.Spans.Select(span => span.SpanId).Order(StringComparer.Ordinal));

        // The trace list is read from summaries, which must describe the spans that are left.
        var summary = Assert.Single((await context.Repository.GetTraceSummariesAsync(CreateTracesRequest(), CancellationToken.None)).PagedResult.Items);
        Assert.Equal("app: Test span. Id: root", summary.FullName);
        Assert.Equal(s_testTime, summary.StartTime);
        Assert.Equal(trace.Spans.Count, Assert.Single(summary.Resources).TotalSpans);

        async Task AddSpanAsync(string spanId, string? parentSpanId, DateTime start, DateTime end)
        {
            var addContext = new AddContext();
            await writer.AddTracesAsync(addContext, CreateResourceSpans(CreateResource(name: "app"),
                CreateSpan("build", spanId, start, end, parentSpanId, attributes: [new("payload", s_payload)])));
            Assert.Equal(1, addContext.SuccessCount);
        }
    }

    [Fact]
    public async Task Rolling_PrimarySpanAndResourceOfALargeTraceEvicted_SummaryUsesTheRemainingSpans()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        // The root is a short span of another service that fails: it's the first span to be evicted.
        await writer.AddTracesAsync(new AddContext(), CreateResourceSpans(CreateResource(name: "starter"),
            CreateSpan("build", "root", s_testTime, s_testTime.AddMilliseconds(1), status: new Status { Code = Status.Types.StatusCode.Error })));
        var i = 0;
        for (; budget.EvictedSpans == 0; i++)
        {
            Assert.True(i < 1_000, "No spans were evicted.");
            await writer.AddTracesAsync(new AddContext(), CreateResourceSpans(CreateResource(name: "app"),
                CreateSpan("build", $"span-{i:D3}", s_testTime.AddSeconds(i + 1), s_testTime.AddSeconds(i + 2), parentSpanId: "root", attributes: [new("payload", s_payload)])));
        }

        var response = await context.Repository.GetTraceSummariesAsync(CreateTracesRequest(), CancellationToken.None);
        var summary = Assert.Single(response.PagedResult.Items);
        var firstRemaining = budget.EvictedSpans - 1;
        Assert.Equal($"app: Test span. Id: span-{firstRemaining:D3}", summary.FullName);
        Assert.Equal(s_testTime.AddSeconds(firstRemaining + 1), summary.StartTime);
        Assert.False(summary.HasError);
        var resource = Assert.Single(summary.Resources);
        Assert.Equal(("app", i - (int)firstRemaining, 0), (resource.Resource.ResourceName, resource.TotalSpans, resource.ErroredSpans));
        // Nothing refers to the other service any more, so its resource is reclaimed.
        Assert.Equal(["app"], context.Repository.GetResources().Select(r => r.ResourceName));
    }

    [Fact]
    public async Task Rolling_LargeTraceAmongSmallOnes_EvictsTheOldestOfBoth()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        const int stepCount = 150;
        for (var i = 0; i < stepCount; i++)
        {
            var start = s_testTime.AddSeconds(i);
            await writer.AddTracesAsync(new AddContext(), CreateResourceSpans(CreateResource(name: "app"),
                CreateSpan("large", $"span-{i:D3}", start, start.AddMilliseconds(1), attributes: [new("payload", s_payload)]),
                CreateSpan($"small-{i:D3}", "root", start, start.AddMilliseconds(2), attributes: [new("payload", s_payload)])));
        }

        Assert.True(budget.EvictedTraces > 0);
        Assert.True(budget.EvictedSpans > 0);
        var traces = Assert.Single(context.Repository.ReadTracePages(pageSize: 1_000, CancellationToken.None));
        var large = traces.Single(trace => trace.TraceId == GetHexId("large"));
        // The newest telemetry of both kinds is kept, and the small traces that are left are the newest ones.
        Assert.Contains(large.Spans, span => span.SpanId == GetHexId($"span-{stepCount - 1:D3}"));
        Assert.Equal(
            Enumerable.Range((int)budget.EvictedTraces, stepCount - (int)budget.EvictedTraces).Select(i => GetHexId($"small-{i:D3}")),
            traces.Where(trace => trace != large).Select(trace => trace.TraceId).Order(StringComparer.Ordinal));
        Assert.Equal(stepCount - (int)budget.EvictedSpans, large.Spans.Count);
    }

    [Fact]
    public async Task Rolling_FirstPointsOfACumulativeSeriesEvicted_ExportKeepsTheSeriesStart()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        const int pointCount = 20;
        for (var i = 1; i <= pointCount; i++)
        {
            await writer.AddMetricsAsync(new AddContext(), CreateResourceMetrics(new Metric
            {
                Name = "requests",
                Sum = new Sum
                {
                    AggregationTemporality = AggregationTemporality.Cumulative,
                    IsMonotonic = true,
                    DataPoints = { CreateNumberDataPoint(s_testTime, s_testTime.AddSeconds(i), i, path: null, exemplar: false) }
                }
            }));
        }

        // Evict in more than one pass: only the first one sees the point that has the series' own start.
        for (var batch = 0; budget.EvictedMetricPoints < 5; batch++)
        {
            Assert.True(batch < 1_000, "Not enough metric points were evicted.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }

        var resource = Assert.Single(context.Repository.GetResources());
        var page = Assert.Single(context.Repository.ReadInstrumentPages(resource.ResourceKey, "meter", "requests", maxPointsPerPage: 100, CancellationToken.None));
        var values = Assert.Single(page.Dimensions).Values;
        Assert.Equal(pointCount - (int)budget.EvictedMetricPoints, values.Count);
        Assert.All(values, value => Assert.Equal(DateTimeToUnixNanoseconds(s_testTime), value.StartTimeUnixNano));
    }

    [Fact]
    public async Task Rolling_OneExportFarLargerThanTheBudget_IsReducedBelowTheLimitAtOnce()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var usedByEmptyStore = budget.UsedBytes;

        // Twenty passes that each remove a tenth leave about 12% of the export, so it must be more than eight times
        // the budget to need more of them.
        var payloadCount = (int)(budget.MaxBytes * 16 / s_payload.Length);
        var logs = new RepeatedField<LogRecord>();
        for (var i = 0; i < payloadCount; i++)
        {
            logs.Add(CreateLogRecord(time: s_testTime.AddSeconds(i), message: $"{i} {s_payload}"));
        }
        await context.Repository.AsWriter().AddLogsAsync(new AddContext(),
        [
            new ResourceLogs { Resource = CreateResource(name: "app"), ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { logs } } } }
        ]);

        // No other write follows that could finish the job.
        Assert.InRange(budget.UsedBytes, usedByEmptyStore + 1, budget.MaxBytes);
        var kept = context.Repository.ReadLogPages(pageSize: 1_000, CancellationToken.None).SelectMany(page => page).ToList();
        Assert.Equal(payloadCount - budget.EvictedLogs, kept.Count);
        Assert.StartsWith($"{payloadCount - 1} ", kept[^1].Message);
    }

    [Fact]
    public async Task JsonLinesRecording_DeltasOutOfOrderAndRetried_KeepTheIntervalsTheyWereSentWith()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var writer = context.Repository.AsWriter();
        // The second export arrives late, the third is a retry of the first, and the last follows a gap. Each is sent as a
        // counter and as a histogram, which the store keeps differently.
        foreach (var (start, end, value) in ((int, int, int)[])[(10, 20, 1), (0, 10, 2), (10, 20, 1), (50, 60, 3)])
        {
            await writer.AddMetricsAsync(new AddContext(), CreateResourceMetrics(
                new Metric
                {
                    Name = "counter",
                    Sum = new Sum
                    {
                        AggregationTemporality = AggregationTemporality.Delta,
                        IsMonotonic = true,
                        DataPoints = { CreateNumberDataPoint(s_testTime.AddSeconds(start), s_testTime.AddSeconds(end), value, path: null, exemplar: false) }
                    }
                },
                new Metric
                {
                    Name = "histogram",
                    Histogram = new Histogram
                    {
                        AggregationTemporality = AggregationTemporality.Delta,
                        DataPoints =
                        {
                            new HistogramDataPoint
                            {
                                Count = (ulong)value,
                                Sum = value,
                                ExplicitBounds = { 1 },
                                BucketCounts = { (ulong)value, 0 },
                                StartTimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(start)),
                                TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(end))
                            }
                        }
                    }
                }));
        }

        var directory = Directory.CreateDirectory(Path.Combine(context.TemporaryDirectory!.FullName, "written"));
        await RecordingJsonLinesWriter.WriteAsync(context.Repository, directory.FullName, new RecordingManifest
        {
            AspireVersion = null,
            StartedAt = s_testTime,
            EndedAt = s_testTime,
            WhenFull = "Rolling",
            MaxSizeBytes = 1,
            Statistics = new RecordingStatistics()
        }, onPageWritten: () => { }, CancellationToken.None);

        var metrics = ReadJsonLines(directory, RecordingConstants.MetricsFileName)
            .SelectMany(line => line.GetProperty("resourceMetrics").EnumerateArray())
            .SelectMany(resource => resource.GetProperty("scopeMetrics").EnumerateArray())
            .SelectMany(scope => scope.GetProperty("metrics").EnumerateArray())
            .ToList();
        (int, int, string)[] expected = [(0, 10, "2"), (10, 20, "1"), (50, 60, "3")];
        Assert.Equal(expected, GetIntervals("counter", "sum", "asInt"));
        Assert.Equal(expected, GetIntervals("histogram", "histogram", "count"));

        IEnumerable<(int Start, int End, string Value)> GetIntervals(string name, string kind, string valueProperty) => metrics
            .Where(metric => metric.GetProperty("name").GetString() == name)
            .SelectMany(metric => metric.GetProperty(kind).GetProperty("dataPoints").EnumerateArray())
            .Select(point => (GetSeconds(point, "startTimeUnixNano"), GetSeconds(point, "timeUnixNano"), point.GetProperty(valueProperty).ToString() ?? string.Empty))
            .Order();

        static int GetSeconds(JsonElement point, string property) =>
            (int)((ulong.Parse(point.GetProperty(property).GetString()!, CultureInfo.InvariantCulture) - DateTimeToUnixNanoseconds(s_testTime)) / 1_000_000_000);
    }

    [Fact]
    public async Task Rejected_TelemetryTheStoreCannotHold_IsCountedApartFromDroppedTelemetry()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        await writer.AddMetricsAsync(new AddContext(), CreateResourceMetrics(new Metric
        {
            Name = "latency",
            ExponentialHistogram = new ExponentialHistogram
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                DataPoints = { new ExponentialHistogramDataPoint(), new ExponentialHistogramDataPoint() }
            }
        }));
        // An exporter that retries sends spans again that are already stored, which isn't a loss. One batch also repeats a span.
        await writer.AddTracesAsync(new AddContext(), CreateSpans("trace", ("root", null)));
        await writer.AddTracesAsync(new AddContext(), CreateSpans("trace", ("root", null), ("child", "root"), ("child", "root")));
        // A span that is its own parent can't be stored.
        await writer.AddTracesAsync(new AddContext(), CreateSpans("trace", ("loop", "loop")));

        Assert.Equal((2, 2), (budget.ReceivedMetricPoints, budget.RejectedMetricPoints));
        Assert.Equal((5, 1), (budget.ReceivedSpans, budget.RejectedSpans));
        Assert.Equal((0, 0, 0), (budget.DroppedSpans, budget.DroppedLogs, budget.DroppedMetricPoints));
        Assert.False(budget.IsTruncated);
    }

    [Fact]
    public async Task Rejected_DroppedForSize_IsNotCountedAsRejected()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Stop);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();

        for (var batch = 0; budget.DroppedSpans == 0; batch++)
        {
            Assert.True(batch < 1_000, "No spans were dropped.");
            await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch, traceCount: 5));
        }
        await writer.AddLogsAsync(new AddContext(), CreateLogs(3));

        Assert.Equal(3, budget.DroppedLogs);
        Assert.Equal((0, 0, 0), (budget.RejectedSpans, budget.RejectedLogs, budget.RejectedMetricPoints));
    }

    [Fact]
    public async Task ReadPages_ReturnEveryLogAndTraceOnceInOrder()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var writer = context.Repository.AsWriter();
        await writer.AddLogsAsync(new AddContext(), CreateLogs(5));
        // Logs with equal timestamps, across a page boundary.
        await writer.AddLogsAsync(new AddContext(), CreateLogs(5));
        await writer.AddTracesAsync(new AddContext(), CreateTraceBatch(batch: 0, traceCount: 5, payload: "small"));

        var logPages = context.Repository.ReadLogPages(pageSize: 3, CancellationToken.None).ToList();
        var tracePages = context.Repository.ReadTracePages(pageSize: 2, CancellationToken.None).ToList();

        Assert.Equal([3, 3, 3, 1], logPages.Select(page => page.Count));
        Assert.Equal(["log 0", "log 0", "log 1", "log 1", "log 2", "log 2", "log 3", "log 3", "log 4", "log 4"], logPages.SelectMany(page => page).Select(log => log.Message));
        Assert.Equal(10, logPages.SelectMany(page => page).Select(log => log.InternalId).Distinct().Count());
        Assert.Equal([2, 2, 1], tracePages.Select(page => page.Count));
        Assert.Equal(Enumerable.Range(0, 5).Select(trace => GetTraceId(batch: 0, trace)), tracePages.SelectMany(page => page).Select(trace => trace.TraceId));
        Assert.All(tracePages.SelectMany(page => page), trace => Assert.Equal(2, trace.Spans.Count));
    }

    [Fact]
    public async Task JsonLinesRecording_ProcessesWithTheSameResourceKey_KeepTheirOwnAttributes()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var writer = context.Repository.AsWriter();
        foreach (var host in (string[])["a", "b"])
        {
            var resource = CreateResource(name: "worker", attributes: [new("host.name", host)]);
            await writer.AddTracesAsync(new AddContext(), CreateResourceSpans(resource, CreateSpan($"trace-{host}", $"span-{host}", s_testTime, s_testTime.AddSeconds(1))));
            await writer.AddLogsAsync(new AddContext(),
            [
                new ResourceLogs { Resource = resource, ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(time: s_testTime, message: $"log {host}") } } } }
            ]);
        }

        var directory = Directory.CreateDirectory(Path.Combine(context.TemporaryDirectory!.FullName, "written"));
        await RecordingJsonLinesWriter.WriteAsync(context.Repository, directory.FullName, new RecordingManifest
        {
            AspireVersion = null,
            StartedAt = s_testTime,
            EndedAt = s_testTime,
            WhenFull = "Rolling",
            MaxSizeBytes = 1,
            Statistics = new RecordingStatistics()
        }, onPageWritten: () => { }, CancellationToken.None);

        var spans = Assert.Single(ReadJsonLines(directory, RecordingConstants.TracesFileName)).GetProperty("resourceSpans").EnumerateArray()
            .Select(resource => (GetHost(resource), Assert.Single(resource.GetProperty("scopeSpans")[0].GetProperty("spans").EnumerateArray()).GetProperty("name").GetString()));
        Assert.Equal([("a", "Test span. Id: span-a"), ("b", "Test span. Id: span-b")], spans.Order());
        var logs = Assert.Single(ReadJsonLines(directory, RecordingConstants.LogsFileName)).GetProperty("resourceLogs").EnumerateArray()
            .Select(resource => (GetHost(resource), Assert.Single(resource.GetProperty("scopeLogs")[0].GetProperty("logRecords").EnumerateArray()).GetProperty("body").GetProperty("stringValue").GetString()));
        Assert.Equal([("a", "log a"), ("b", "log b")], logs.Order());

        // Tools are told that attribute values lost their type.
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory.FullName, RecordingConstants.ManifestFileName)));
        Assert.Equal("string", manifest.RootElement.GetProperty("attributeValueType").GetString());

        static string? GetHost(JsonElement resource) => resource.GetProperty("resource").GetProperty("attributes").EnumerateArray()
            .Single(attribute => attribute.GetProperty("key").GetString() == "host.name").GetProperty("value").GetProperty("stringValue").GetString();
    }

    [Fact]
    public async Task FinalizeAsync_ExistingEmptyOutputDirectory_IsKeptAndFilled()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        var output = context.TemporaryDirectory!.CreateSubdirectory("output");
        // Replacing the directory, as opposed to filling it, would lose its own metadata.
        var creationTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const UnixFileMode outputMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (OperatingSystem.IsWindows())
        {
            output.CreationTimeUtc = creationTime;
        }
        else
        {
            output.UnixFileMode = outputMode;
        }

        var state = await FinalizeRecordingAsync(context, output.FullName);

        Assert.Equal(RecordingConstants.StatusCompleted, state.Status);
        Assert.NotNull(state.SavingProgressAt);
        Assert.Equal(
            [RecordingConstants.LogsFileName, RecordingConstants.MetricsFileName, RecordingConstants.ManifestFileName, RecordingConstants.TracesFileName],
            output.EnumerateFileSystemInfos().Select(entry => entry.Name).Order(StringComparer.Ordinal));
        output.Refresh();
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(creationTime, output.CreationTimeUtc);
        }
        else
        {
            Assert.Equal(outputMode, output.UnixFileMode);
            // Others can list the user's directory, but not read the recording.
            Assert.All(output.EnumerateFiles(), file => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, file.UnixFileMode));
        }
    }

    [Fact]
    public async Task FinalizeAsync_OutputDirectoryNoLongerEmpty_KeepsTheRecordingAndReportsWhere()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Rolling);
        await context.Repository.AsWriter().AddTracesAsync(new AddContext(), CreateTraceBatch(batch: 0, traceCount: 1, payload: "small"));
        var output = context.TemporaryDirectory!.CreateSubdirectory("output");
        var otherFile = Path.Combine(output.FullName, RecordingConstants.TracesFileName);
        await File.WriteAllTextAsync(otherFile, "another recording");

        var state = await FinalizeRecordingAsync(context, output.FullName);

        Assert.Equal(RecordingConstants.StatusFailed, state.Status);
        Assert.Equal("another recording", await File.ReadAllTextAsync(otherFile));
        var kept = Assert.Single(output.EnumerateDirectories());
        Assert.Contains($"'{kept.FullName}'", state.Error);
        Assert.Equal(
            [RecordingConstants.LogsFileName, RecordingConstants.MetricsFileName, RecordingConstants.ManifestFileName, RecordingConstants.TracesFileName],
            kept.EnumerateFiles().Select(file => file.Name).Order(StringComparer.Ordinal));
        Assert.Single(ReadJsonLines(kept, RecordingConstants.TracesFileName));
    }

    // Finalizes the recording and returns the final state published for the CLI, whether or not finalizing succeeded.
    private static async Task<RecordingState> FinalizeRecordingAsync(SqliteRepositoryTestContext<SqliteTelemetryRepository> context, string outputPath)
    {
        var stateFilePath = Path.Combine(context.TemporaryDirectory!.FullName, "state.json");
        var runStore = new TestDashboardRunStore(databasePath: Path.Combine(context.TemporaryDirectory.FullName, "pool.db"));
        await using var dashboardClient = new TestDashboardClient();
        using var dataSourcePool = TestDashboardDataSource.CreatePool(context.Repository, dashboardClient, runStore);
        using var lifetime = new TestHostApplicationLifetime();
        var options = new DashboardOptions
        {
            Recording = { Enabled = true, OutputPath = outputPath, ControlApiKey = "key", StateFilePath = stateFilePath }
        };
        var session = new RecordingSession(Options.Create(options), dataSourcePool, lifetime, TimeProvider.System, NullLogger<RecordingSession>.Instance);

        var exception = await Record.ExceptionAsync(() => session.FinalizeAsync(CancellationToken.None));

        var state = RecordingStateFile.TryRead(stateFilePath)!;
        Assert.Equal(state.Status == RecordingConstants.StatusFailed, exception is IOException);
        return state;
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyCurrentUserHasAccess(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(
            [identity.User],
            security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference));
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
    public async Task Stop_ExportLargerThanTheRemainingSpace_IsRejectedWhole()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Stop);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();
        await writer.AddTracesAsync(new AddContext(), CreateSpans("trace", ("root", null)));

        // About 2.4 MB of logs in one export, more than the whole 1 MiB budget. The store is far from full when the
        // export arrives, so only measuring before the commit can keep it within the limit.
        const int logCount = 600;
        var logsContext = new AddContext();
        await writer.AddLogsAsync(logsContext,
        [
            new ResourceLogs
            {
                Resource = CreateResource(name: "app"),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { Enumerable.Range(0, logCount).Select(i => CreateLogRecord(time: s_testTime.AddSeconds(i), message: s_payload)) } } }
            }
        ]);

        Assert.Equal((0, logCount), (logsContext.SuccessCount, logsContext.FailureCount));
        Assert.Equal(logCount, budget.DroppedLogs);
        Assert.Empty((await context.Repository.GetLogsAsync(CreateLogsContext(), CancellationToken.None)).Items);
        using (var connection = context.Database.OpenConnection())
        {
            Assert.InRange(TelemetryStorageBudget.MeasureUsedBytes(connection, transaction: null), 1, budget.MaxBytes);
        }

        // The store stops accepting new telemetry, but a late span of a recorded trace still fits.
        Assert.True(budget.RejectsNewTelemetry);
        var newTrace = new AddContext();
        await writer.AddTracesAsync(newTrace, CreateSpans("other", ("root", null)));
        var lateSpan = new AddContext();
        await writer.AddTracesAsync(lateSpan, CreateSpans("trace", ("child", "root")));
        Assert.Equal((0, 1), (newTrace.SuccessCount, newTrace.FailureCount));
        Assert.Equal((1, 0), (lateSpan.SuccessCount, lateSpan.FailureCount));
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
    public async Task Close_WhileWritesWaitForTheWriteLock_DropsThem()
    {
        using var context = await CreateRecordingRepositoryAsync(RecordingWhenFull.Stop);
        var budget = context.Repository.StorageBudget!;
        var writer = context.Repository.AsWriter();
        await writer.AddTracesAsync(new AddContext(), CreateSpans("trace", ("root", null)));

        // Each write passes the admission check, which runs before the lock, then waits for the lock held here. The
        // store is closed while they wait, as finalization does.
        var logsContext = new AddContext();
        var metricsContext = new AddContext();
        var tracesContext = new AddContext();
        Task logs, metrics, traces;
        using (await context.Database.WriteLock.LockAsync())
        {
            logs = writer.AddLogsAsync(logsContext, CreateLogs(count: 2));
            metrics = writer.AddMetricsAsync(metricsContext, CreateMetrics());
            // A late span of a recorded trace, which a store that is only nearly full would still accept.
            traces = writer.AddTracesAsync(tracesContext, CreateSpans("trace", ("child", "root")));
            budget.Close();
        }
        await Task.WhenAll(logs, metrics, traces);

        Assert.Equal((0, 2), (logsContext.SuccessCount, logsContext.FailureCount));
        Assert.Equal((0, 1), (metricsContext.SuccessCount, metricsContext.FailureCount));
        Assert.Equal((0, 1), (tracesContext.SuccessCount, tracesContext.FailureCount));
        Assert.Equal((2, 1, 1), (budget.DroppedLogs, budget.DroppedMetricPoints, budget.DroppedSpans));
        Assert.Empty((await context.Repository.GetLogsAsync(CreateLogsContext(), CancellationToken.None)).Items);
        Assert.Empty(context.Repository.GetResources().SelectMany(resource => context.Repository.GetInstrumentSummaries(resource.ResourceKey)));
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
            await RecordingJsonLinesWriter.WriteAsync(source.Repository, directory.FullName, manifest, onPageWritten: () => { }, CancellationToken.None);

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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(1_000)]
    public async Task ReadInstrumentPages_ReturnsTheSamePointsAsTheWholeInstrumentRead(int maxPointsPerPage)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var writer = context.Repository.AsWriter();
        // Each step is one export, so repeated values merge and the resent delta is stored as a second copy.
        for (var step = 0; step < 8; step++)
        {
            await writer.AddMetricsAsync(new AddContext(), CreatePagingTestMetrics(step));
        }

        var resource = Assert.Single(context.Repository.GetResources());
        foreach (var instrumentName in new[] { "requests", "deltas", "latency" })
        {
            var whole = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                ResourceKey = resource.ResourceKey,
                MeterName = "meter",
                InstrumentName = instrumentName,
                StartTime = DateTime.MinValue,
                EndTime = DateTime.MaxValue
            }, CancellationToken.None);

            var pages = context.Repository.ReadInstrumentPages(resource.ResourceKey, "meter", instrumentName, maxPointsPerPage, CancellationToken.None).ToList();

            Assert.All(pages, page => Assert.InRange(page.Dimensions.Sum(dimension => dimension.Values.Count), 1, maxPointsPerPage));
            // The paged read gives every point of a cumulative number series the series' start, as OTLP expects.
            Assert.Equal(DescribePoints([whole!], useCumulativeSeriesStarts: true), DescribePoints(pages, useCumulativeSeriesStarts: false));
        }
    }

    [Fact]
    public async Task JsonLinesRecording_InstrumentLargerThanAPage_IsSplitAndImportsEveryPoint()
    {
        var directory = Directory.CreateTempSubdirectory("aspire-tests-recording-");
        try
        {
            using var source = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            // A value change on every point keeps them from merging, so the instrument holds one more point than a page.
            const int pointCount = TelemetryPageReader.MetricPointPageSize + 1;
            var sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true };
            for (var i = 1; i <= pointCount; i++)
            {
                var time = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(i));
                sum.DataPoints.Add(new NumberDataPoint { AsInt = i, StartTimeUnixNano = DateTimeToUnixNanoseconds(s_testTime), TimeUnixNano = time });
            }
            var addContext = new AddContext();
            await source.Repository.AsWriter().AddMetricsAsync(addContext, CreateResourceMetrics(new Metric { Name = "requests", Sum = sum }));
            Assert.Equal(pointCount, addContext.SuccessCount);

            await RecordingJsonLinesWriter.WriteAsync(source.Repository, directory.FullName, new RecordingManifest
            {
                AspireVersion = "1.0.0",
                StartedAt = s_testTime,
                EndedAt = s_testTime,
                WhenFull = nameof(RecordingWhenFull.Rolling),
                MaxSizeBytes = RecordingOptions.DefaultMaxSizeBytes,
                Statistics = new RecordingStatistics()
            }, onPageWritten: () => { }, CancellationToken.None);

            var metricLines = ReadJsonLines(directory, RecordingConstants.MetricsFileName);
            Assert.Equal(2, metricLines.Count);
            // Every point of the cumulative series carries its start, across pages too. Tools would read a new start as
            // a counter reset.
            var starts = metricLines
                .SelectMany(line => line.GetProperty("resourceMetrics").EnumerateArray())
                .SelectMany(resourceMetrics => resourceMetrics.GetProperty("scopeMetrics").EnumerateArray())
                .SelectMany(scopeMetrics => scopeMetrics.GetProperty("metrics").EnumerateArray())
                .SelectMany(metric => metric.GetProperty("sum").GetProperty("dataPoints").EnumerateArray())
                .Select(point => point.GetProperty("startTimeUnixNano").ToString())
                .Distinct()
                .ToList();
            Assert.Equal([DateTimeToUnixNanoseconds(s_testTime).ToString(CultureInfo.InvariantCulture)], starts);

            using var target = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            var importService = new TelemetryImportService(
                target.Repository,
                new TestOptionsMonitor<DashboardOptions>(new DashboardOptions()),
                NullLogger<TelemetryImportService>.Instance,
                new DashboardActivitySource());
            await importService.ImportFileAsync(directory.FullName, CancellationToken.None);

            var resource = Assert.Single(target.Repository.GetResources());
            var instrument = await target.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                ResourceKey = resource.ResourceKey,
                MeterName = "meter",
                InstrumentName = "requests",
                StartTime = DateTime.MinValue,
                EndTime = DateTime.MaxValue
            }, CancellationToken.None);
            var values = Assert.Single(instrument!.Dimensions).Values;
            Assert.Equal(pointCount, values.Count);
            Assert.Equal(Enumerable.Range(1, pointCount).Select(i => (long)i), values.Select(value => ((MetricValue<long>)value).Value));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task JsonLinesRecording_ServiceWithAndWithoutInstanceId_ExportsEachPointOnceUnderItsResource()
    {
        var directory = Directory.CreateTempSubdirectory("aspire-tests-recording-");
        try
        {
            using var source = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            // A resource key without an instance ID also matches every instance of the service in most reads.
            foreach (var (instanceId, value) in new[] { ((string?)null, 1), ("instance-1", 2) })
            {
                var resource = new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "app" } } } };
                if (instanceId is not null)
                {
                    resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = instanceId } });
                }
                await source.Repository.AsWriter().AddMetricsAsync(new AddContext(),
                [
                    new ResourceMetrics
                    {
                        Resource = resource,
                        ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "meter"), Metrics = { CreateSumMetric("requests", s_testTime.AddSeconds(1), value: value) } } }
                    }
                ]);
            }

            await RecordingJsonLinesWriter.WriteAsync(source.Repository, directory.FullName, new RecordingManifest
            {
                AspireVersion = "1.0.0",
                StartedAt = s_testTime,
                EndedAt = s_testTime,
                WhenFull = nameof(RecordingWhenFull.Rolling),
                MaxSizeBytes = RecordingOptions.DefaultMaxSizeBytes,
                Statistics = new RecordingStatistics()
            }, onPageWritten: () => { }, CancellationToken.None);

            var exported = ReadJsonLines(directory, RecordingConstants.MetricsFileName)
                .SelectMany(line => line.GetProperty("resourceMetrics").EnumerateArray())
                .SelectMany(resourceMetrics => resourceMetrics.GetProperty("scopeMetrics").EnumerateArray()
                    .SelectMany(scopeMetrics => scopeMetrics.GetProperty("metrics").EnumerateArray())
                    .SelectMany(metric => metric.GetProperty("sum").GetProperty("dataPoints").EnumerateArray())
                    .Select(point => (
                        InstanceId: resourceMetrics.GetProperty("resource").GetProperty("attributes").EnumerateArray()
                            .Where(attribute => attribute.GetProperty("key").GetString() == "service.instance.id")
                            .Select(attribute => attribute.GetProperty("value").GetProperty("stringValue").GetString())
                            .SingleOrDefault(),
                        Value: point.GetProperty("asInt").ToString())))
                .OrderBy(point => point.Value, StringComparer.Ordinal)
                .ToList();
            Assert.Equal([((string?)null, "1"), ("instance-1", "2")], exported);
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
                // Valid JSON with null entries, which deserialize as null elements.
                """{"resourceSpans":[null]}""",
                """{"resourceSpans":[{"scopeSpans":[{"spans":[null]}]}]}""",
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

    private static RepeatedField<ResourceSpans> CreateResourceSpans(Resource resource, params Span[] spans) =>
        [new ResourceSpans { Resource = resource, ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { spans } } } }];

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

    // One export step of the paging test's instruments:
    // - "requests", a cumulative counter in two dimensions; repeated values merge into one point, and some points carry
    //   exemplars.
    // - "deltas", a delta counter. The last step resends the export of step 2 with a new value: the store keeps both
    //   copies, and reads return the newest. (It's the last step because GetInstrumentAsync can't yet read exemplars
    //   when a later delta is stored with the same start as an earlier one, which a resend in the middle causes.)
    // - "latency", a cumulative histogram whose count stays the same for a step, so that step merges.
    private static RepeatedField<ResourceMetrics> CreatePagingTestMetrics(int step)
    {
        long[] pathAValues = [1, 1, 2, 3, 3, 3, 5, 8];
        var time = s_testTime.AddSeconds(step + 1);
        var requests = new Metric
        {
            Name = "requests",
            Sum = new Sum
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                IsMonotonic = true,
                DataPoints =
                {
                    CreateNumberDataPoint(s_testTime, time, pathAValues[step], "/a", exemplar: step == 3),
                    CreateNumberDataPoint(s_testTime, time, (step + 1) * 10, "/b", exemplar: step % 2 == 0)
                }
            }
        };

        var (deltaStart, deltaEnd, deltaValue) = step == 7 ? (1, 2, 9) : (step, step + 1, step + 5);
        var deltas = new Metric
        {
            Name = "deltas",
            Sum = new Sum
            {
                AggregationTemporality = AggregationTemporality.Delta,
                IsMonotonic = true,
                DataPoints = { CreateNumberDataPoint(s_testTime.AddSeconds(deltaStart), s_testTime.AddSeconds(deltaEnd), deltaValue, path: null, exemplar: step is 1 or 7) }
            }
        };

        var count = (ulong)(step == 4 ? 4 : step + 1);
        var latency = new Metric
        {
            Name = "latency",
            Histogram = new Histogram
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                DataPoints =
                {
                    new HistogramDataPoint
                    {
                        Count = count,
                        Sum = count * 1.5,
                        ExplicitBounds = { 1, 2 },
                        BucketCounts = { count, 0, 0 },
                        StartTimeUnixNano = DateTimeToUnixNanoseconds(s_testTime),
                        TimeUnixNano = DateTimeToUnixNanoseconds(time)
                    }
                }
            }
        };

        return CreateResourceMetrics(requests, deltas, latency);
    }

    private static NumberDataPoint CreateNumberDataPoint(DateTime start, DateTime end, long value, string? path, bool exemplar)
    {
        var point = new NumberDataPoint { AsInt = value, StartTimeUnixNano = DateTimeToUnixNanoseconds(start), TimeUnixNano = DateTimeToUnixNanoseconds(end) };
        if (path is not null)
        {
            point.Attributes.Add(new KeyValue { Key = "path", Value = new AnyValue { StringValue = path } });
        }
        if (exemplar)
        {
            point.Exemplars.Add(CreateExemplar(end, value));
        }
        return point;
    }

    private static RepeatedField<ResourceMetrics> CreateResourceMetrics(params Metric[] metrics) =>
    [
        new ResourceMetrics
        {
            Resource = CreateResource(name: "app"),
            ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "meter"), Metrics = { metrics } } }
        }
    ];

    // Describes every point of the instruments in a comparable, order-independent form: the dimension, interval, value,
    // repeat count and exemplars. With useCumulativeSeriesStarts, a cumulative number point is described with the
    // earliest start of its dimension, which is the series' start.
    private static List<string> DescribePoints(IEnumerable<OtlpInstrumentData> instruments, bool useCumulativeSeriesStarts) =>
        instruments
            .SelectMany(instrument => instrument.Dimensions.Select(dimension => (instrument.Summary.AggregationTemporality, Dimension: dimension)))
            .SelectMany(item => item.Dimension.Values.Select(value =>
            {
                var dimension = item.Dimension;
                var start = useCumulativeSeriesStarts && item.AggregationTemporality == OtlpAggregationTemporality.Cumulative && value is not HistogramValue
                    ? dimension.Values.Min(other => other.StartTimeUnixNano)
                    : value.StartTimeUnixNano;
                var description = value switch
                {
                    MetricValue<long> number => number.Value.ToString(CultureInfo.InvariantCulture),
                    MetricValue<double> number => number.Value.ToString(CultureInfo.InvariantCulture),
                    HistogramValue histogram => $"{histogram.Sum}/{string.Join(",", histogram.Values)}",
                    _ => throw new InvalidOperationException($"Unexpected value {value.GetType()}.")
                };
                var exemplars = string.Join(",", value.Exemplars.Select(exemplar => $"{exemplar.TimeUnixNano}={exemplar.Value}"));
                return $"{string.Join(",", dimension.Attributes)} {start}-{value.EndTimeUnixNano} {description} x{value.Count} [{exemplars}]";
            }))
            .Order(StringComparer.Ordinal)
            .ToList();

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
