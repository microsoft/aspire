// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components;
using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Otlp.Serialization;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.TelemetryRepositoryTests;

public abstract class MetricsTests : TelemetryRepositoryTestBase
{
    private static readonly DateTime s_testTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(40, 84)]
    // The graph still ends at 40s, so it starts at 10s and has an unfinished interval from 40s to 50s.
    [InlineData(50, 126)]
    public async Task GetTagReadings_SumsDeltaCounterValuesInTimeRangeAndMatchingDimensions(int latestSeconds, double expectedGetTotal)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true };
        AddPoint(5, "GET", "ok");
        AddPoint(15, "GET", "ok");
        AddPoint(20, "GET", "ok");
        AddPoint(25, "POST", "ok", doubleValue: 42.5);
        AddPoint(30, null, "ok");
        AddPoint(35, "POST", "error");
        AddPoint(45, "GET", "ok");

        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics
                {
                    Scope = CreateScope(name: "test-meter"),
                    Metrics = { new Metric { Name = "test", Sum = sum } }
                }
            }
        }]);
        Assert.Equal(0, context.FailureCount);

        var counts = await GetTagReadingsAsync(repository, "method", new Dictionary<string, IReadOnlyList<string?>> { ["status"] = ["ok"] }, latestSeconds: latestSeconds);

        Assert.Equal(3, counts.Count);
        Assert.Equal(expectedGetTotal, counts["GET"].Sum());
        Assert.Equal(42.5d, counts["POST"].Sum());
        Assert.Equal(42d, counts[null].Sum());

        void AddPoint(int seconds, string? method, string status, double? doubleValue = null)
        {
            var point = new NumberDataPoint
            {
                TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(seconds))
            };
            if (doubleValue is { } value)
            {
                point.AsDouble = value;
            }
            else
            {
                point.AsInt = 42;
            }
            point.Attributes.Add(new KeyValue { Key = "status", Value = new AnyValue { StringValue = status } });
            if (method is not null)
            {
                point.Attributes.Add(new KeyValue { Key = "method", Value = new AnyValue { StringValue = method } });
            }
            sum.DataPoints.Add(point);
        }
    }

    [Theory]
    [InlineData(true, AggregationTemporality.Unspecified)]
    [InlineData(false, AggregationTemporality.Cumulative)]
    [InlineData(false, AggregationTemporality.Delta)]
    public async Task GetTagReadings_UsesLatestLevelPerSeriesInTimeRange(bool gauge, AggregationTemporality temporality)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var metric = new Metric { Name = "test" };
        if (gauge)
        {
            metric.Gauge = new Gauge();
        }
        else
        {
            metric.Sum = new Sum { AggregationTemporality = temporality };
        }

        AddPoint(15, 80, "gen0", "first");
        AddPoint(25, -3.25, "gen0", "first");
        AddPoint(45, 100, "gen0", "first");
        AddPoint(20, 9, "gen0", "second");
        AddPoint(30, 9, "gen0", "second");
        AddPoint(25, 0, "gen1", "first");
        AddPoint(5, 50, "gen2", "first");
        AddPoint(45, 60, "loh", "first");
        // Repeated values are stored once, ending at their last export, which is after the range.
        AddPoint(15, 5, "poh", "changed");
        AddPoint(25, 10, "poh", "changed");
        AddPoint(45, 10, "poh", "changed");
        AddPoint(20, 7, "poh", "constant");
        AddPoint(30, 7, "poh", "constant");
        AddPoint(50, 7, "poh", "constant");

        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { metric } }
            }
        }]);
        Assert.Equal(0, context.FailureCount);

        var values = await GetTagReadingsAsync(repository, "gc.heap.generation");

        Assert.Equal(3, values.Count);
        Assert.Equal([-3.25, 9d], values["gen0"].Order());
        Assert.Equal([0d], values["gen1"]);
        Assert.Equal([7d, 10d], values["poh"].Order());
        Assert.Empty(values["gen2"]);
        Assert.Empty(values["loh"]);

        void AddPoint(int seconds, double value, string generation, string series)
        {
            var timestamp = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(seconds));
            var point = new NumberDataPoint
            {
                AsDouble = value,
                StartTimeUnixNano = timestamp,
                TimeUnixNano = timestamp,
                Attributes =
                {
                    new KeyValue { Key = "gc.heap.generation", Value = new AnyValue { StringValue = generation } },
                    new KeyValue { Key = "series", Value = new AnyValue { StringValue = series } }
                }
            };
            (gauge ? metric.Gauge.DataPoints : metric.Sum.DataPoints).Add(point);
        }
    }

    [Fact]
    public async Task GetTagReadings_UsesLatestCumulativeCounterValueAfterReset()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true };
        sum.DataPoints.Add(CreatePoint(15, 1500, "/"));
        sum.DataPoints.Add(CreatePoint(20, 1700, "/"));
        sum.DataPoints.Add(CreatePoint(25, 12, "/"));
        sum.DataPoints.Add(CreatePoint(30, 12, "/"));
        sum.DataPoints.Add(CreatePoint(25, 240, "/health"));
        sum.DataPoints.Add(CreatePoint(30, 275, "/health"));
        sum.DataPoints.Add(CreatePoint(5, 100, "/expired"));

        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics
                {
                    Scope = CreateScope(name: "test-meter"),
                    Metrics = { new Metric { Name = "test", Sum = sum } }
                }
            }
        }]);
        Assert.Equal(0, context.FailureCount);

        var counts = await GetTagReadingsAsync(repository, "http.route");

        Assert.Equal(12d, counts["/"].Sum());
        Assert.Equal(275d, counts["/health"].Sum());
        Assert.Empty(counts["/expired"]);

        static NumberDataPoint CreatePoint(int seconds, long value, string route) => new()
        {
            AsInt = value,
            TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(seconds)),
            Attributes = { new KeyValue { Key = "http.route", Value = new AnyValue { StringValue = route } } }
        };
    }

    [Theory]
    [InlineData(AggregationTemporality.Delta, 1250L)]
    [InlineData(AggregationTemporality.Cumulative, 750L)]
    public async Task GetTagReadings_CountsHistogramObservations(AggregationTemporality temporality, long expectedGetCount)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var histogram = new Histogram { AggregationTemporality = temporality };
        AddPoint(1, 15, 4000, "GET");
        AddPoint(15, 20, 500, "GET");
        AddPoint(temporality == AggregationTemporality.Delta ? 20 : 15, 30, 750, "GET");
        AddPoint(20, 30, 25, "POST");
        AddPoint(41, 45, 5000, "GET");

        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics
                {
                    Scope = CreateScope(name: "test-meter"),
                    Metrics = { new Metric { Name = "test", Histogram = histogram } }
                }
            }
        }]);
        Assert.Equal(0, context.FailureCount);

        var counts = await GetTagReadingsAsync(repository, "method");

        Assert.Equal(2, counts.Count);
        Assert.Equal((double)expectedGetCount, counts["GET"].Sum());
        Assert.Equal(25d, counts["POST"].Sum());

        void AddPoint(int startSeconds, int endSeconds, ulong count, string method)
        {
            histogram.DataPoints.Add(new HistogramDataPoint
            {
                StartTimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(startSeconds)),
                TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(endSeconds)),
                Count = count,
                ExplicitBounds = { 1 },
                BucketCounts = { count, 0 },
                Attributes = { new KeyValue { Key = "method", Value = new AnyValue { StringValue = method } } }
            });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CumulativeHistogram_SeriesStoppedByRestart_IsNotInTotalOrReadings(bool sameRequest)
    {
        // The app restarts at 23s and /orders isn't called again. /orders was first called 20s after the app started, so
        // its first value is much longer than its export interval. It still has to be treated as stopped.
        (string, int, int, ulong)[] points =
        [
            .. Enumerable.Range(1, 22).Select(second => ("/home", 0, second, (ulong)second)),
            ("/orders", 0, 20, 100),
            ("/orders", 0, 21, 100),
            ("/orders", 0, 22, 100),
            .. Enumerable.Range(24, 17).Select(second => ("/home", 23, second, (ulong)(second - 23)))
        ];

        await AssertHistogramTotalAsync(points, sameRequest, expectedTotal: 17, ("/home", 17));
    }

    [Fact]
    public async Task CumulativeHistogram_SeriesExportedAtDifferentTimes_AreAllInTotalAndReadings()
    {
        // Each series exports every 10s, but only /home exports in the graph's latest interval.
        (string, int, int, ulong)[] points =
        [
            ("/home", 0, 10, 10), ("/home", 0, 20, 20), ("/home", 0, 30, 30), ("/home", 0, 40, 40),
            ("/orders", 0, 5, 100), ("/orders", 0, 15, 200), ("/orders", 0, 25, 300), ("/orders", 0, 35, 400)
        ];

        await AssertHistogramTotalAsync(points, sameRequest: true, expectedTotal: 440, ("/home", 40), ("/orders", 400));
    }

    private async Task AssertHistogramTotalAsync(
        (string Route, int Start, int End, ulong Count)[] points, bool sameRequest, double expectedTotal, params (string? Route, double Count)[] expectedReadings)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var context = new AddContext();
        foreach (var request in points.Chunk(sameRequest ? points.Length : 1))
        {
            var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
            histogram.DataPoints.AddRange(request.Select(point => new HistogramDataPoint
            {
                StartTimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(point.Start)),
                TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(point.End)),
                Count = point.Count,
                ExplicitBounds = { 1 },
                BucketCounts = { point.Count, 0 },
                Attributes = { new KeyValue { Key = "route", Value = new AnyValue { StringValue = point.Route } } }
            }));
            await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { new Metric { Name = "test", Histogram = histogram } } }
                }
            }]);
        }
        Assert.Equal(0, context.FailureCount);

        var builder = await CreateChartBuilderAsync(repository, pointCount: 30);

        Assert.Equal(expectedTotal, builder.BuildChartWithSummary(MetricChartView.Count, "test").Summary.PrimaryValue);
        Assert.Equal(expectedTotal, builder.BuildChartWithSummary(MetricChartView.Percentiles, "test").Summary.PrimaryValue);
        Assert.Equal(expectedReadings, builder.GetTagReadings("route").Select(reading => (reading.Key, reading.Sum())).OrderBy(reading => reading.Key));
    }

    [Fact]
    public async Task GetTagReadings_StoppedSeries_AreLeftOut()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative };
        AddPoints("open", "current", 3, 38, 39, 40);
        AddPoints("open", "closed", 5, 15, 16, 17);
        AddPoints("draining", "closed", 7, 15, 16, 17);
        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics =
            {
                new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { new Metric { Name = "test", Sum = sum } } }
            }
        }]);
        Assert.Equal(0, context.FailureCount);

        var readings = await GetTagReadingsAsync(repository, "state", pointCount: 30);

        // All of the draining connections closed, so the tag value has no reading rather than its last one.
        var reading = Assert.Single(readings);
        Assert.Equal("open", reading.Key);
        Assert.Equal([3d], reading);

        void AddPoints(string state, string connection, long value, params int[] seconds)
        {
            foreach (var second in seconds)
            {
                sum.DataPoints.Add(new NumberDataPoint
                {
                    AsInt = value,
                    TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(second)),
                    Attributes =
                    {
                        new KeyValue { Key = "state", Value = new AnyValue { StringValue = state } },
                        new KeyValue { Key = "connection", Value = new AnyValue { StringValue = connection } }
                    }
                });
            }
        }
    }

    [Theory]
    [InlineData(OtlpInstrumentType.Gauge, false, 7d)]
    [InlineData(OtlpInstrumentType.Sum, false, 7d)]
    [InlineData(OtlpInstrumentType.Sum, true, null)]
    public async Task BuildSparkline_FirstReadingInUnfinishedInterval_UsesCurrentLevel(OtlpInstrumentType type, bool isDelta, double? expectedValue)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;

        // The start time is optional. Without it, the reading doesn't cover any time before it.
        var point = new NumberDataPoint { AsInt = 7, TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddSeconds(41)) };
        var metric = type == OtlpInstrumentType.Gauge
            ? new Metric { Name = "test", Gauge = new Gauge { DataPoints = { point } } }
            : new Metric
            {
                Name = "test",
                Sum = new Sum
                {
                    IsMonotonic = true,
                    AggregationTemporality = isDelta ? AggregationTemporality.Delta : AggregationTemporality.Cumulative,
                    DataPoints = { point }
                }
            };
        await repository.AsWriter().AddMetricsAsync(new AddContext(), [new ResourceMetrics
        {
            Resource = CreateResource(),
            ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { metric } } }
        }]);

        // The last finished interval ends at 40s.
        var sparkline = (await CreateChartBuilderAsync(repository, pointCount: 30, latestSeconds: 41)).BuildSparkline();

        Assert.Equal(expectedValue, sparkline?.LatestValue);
        // The unfinished interval isn't plotted.
        Assert.All(sparkline?.Values ?? [], Assert.Null);
    }

    /// <summary>
    /// Gets the filter readings for a graph from 10s to 40s. Like the chart, it also reads data from before the range.
    /// A series is treated as stopped when it's overdue by one of the range's points, which with one point is never.
    /// </summary>
    private static async Task<ILookup<string?, double>> GetTagReadingsAsync(
        ITelemetryRepository repository, string tag, Dictionary<string, IReadOnlyList<string?>>? dimensionFilters = null, int pointCount = 1, int latestSeconds = 40)
    {
        return (await CreateChartBuilderAsync(repository, dimensionFilters, pointCount, latestSeconds)).GetTagReadings(tag);
    }

    private static async Task<MetricChartBuilder> CreateChartBuilderAsync(
        ITelemetryRepository repository, Dictionary<string, IReadOnlyList<string?>>? dimensionFilters = null, int pointCount = 1, int latestSeconds = 40)
    {
        var latestTime = s_testTime.AddSeconds(latestSeconds);
        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = Assert.Single(repository.GetResources()).ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_testTime,
            EndTime = latestTime,
            DataPointInterval = TimeSpan.FromSeconds(1),
            DimensionFilters = dimensionFilters ?? []
        }, Xunit.TestContext.Current.CancellationToken);

        Assert.NotNull(instrument);
        // The chart merges every read into a copy, so use one to check that values keep everything the readings need.
        instrument = MetricInstrumentDataCache.Merge(instrument, instrument, cursors: [], windowStart: s_testTime);
        return new MetricChartBuilder(
            instrument.Summary, instrument.Dimensions, pointCount, TimeSpan.FromSeconds(30), graphEnd: s_testTime.AddSeconds(40),
            new MetricDataTime(GraphEnd: s_testTime.AddSeconds(40), Latest: latestTime, IsImported: false), toLocal: static t => t);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedDeltaNumbers_KeepTheirTimes(bool omitStartTime)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var start = s_testTime.AddMinutes(1);
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true };
        for (var i = 1; i <= 100; i++)
        {
            sum.DataPoints.Add(new NumberDataPoint
            {
                AsInt = 5,
                StartTimeUnixNano = omitStartTime ? 0 : DateTimeToUnixNanoseconds(start.AddSeconds((i - 1) * 10)),
                TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(i * 10))
            });
        }

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { new Metric { Name = "test", Unit = "widget", Sum = sum } }
                    }
                }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var windowEnd = start.AddSeconds(1000);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = windowEnd.AddSeconds(-400),
            EndTime = windowEnd,
            DataPointInterval = TimeSpan.FromSeconds(1)
        }, CancellationToken.None);
        Assert.NotNull(instrument);

        var calculator = new ChartDataCalculator(pointCount: 10, duration: TimeSpan.FromSeconds(300));
        var increases = calculator.CalculateDeltaIncreases(instrument.Dimensions, new DateTimeOffset(windowEnd, TimeSpan.Zero));

        // Each 30 second interval has three exports of 5, without dips or spikes. The last point is past the window's end.
        Assert.Equal([.. Enumerable.Repeat<double?>(15, 11), null], increases);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_LargeDeltaSumDoesNotOverflow()
    {
        // Together these exceed long.MaxValue, and SQLite's integer SUM throws when that happens.
        var instrument = await GetRolledUpDeltaInstrumentAsync(4611686018427387904, 4611686018427387904);

        var value = Assert.IsType<MetricValue<double>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(9223372036854775808d, value.Value);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_LargeOpposingDeltasDoNotOverflow()
    {
        var instrument = await GetRolledUpDeltaInstrumentAsync(long.MinValue, long.MinValue, long.MaxValue);

        var value = Assert.IsType<MetricValue<double>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(-9223372036854775808d, value.Value);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_DoubleDeltaSumBeyondDoubleRangeStaysFinite()
    {
        var start = s_testTime.AddMinutes(1);
        var points = new[] { 1e308, 1e308 }.Select((value, i) => new NumberDataPoint
        {
            AsDouble = value,
            StartTimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(i)),
            TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(i + 1))
        });

        // SQLite's SUM of these is infinity.
        var instrument = await GetDeltaInstrumentAsync(points, start, start.AddMinutes(1), TimeSpan.FromMinutes(1), includeExemplars: false);

        var value = Assert.IsType<MetricValue<double>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(double.MaxValue, value.Value);
    }

    private async Task<OtlpInstrumentData> GetRolledUpDeltaInstrumentAsync(params long[] values)
    {
        var start = s_testTime.AddMinutes(1);
        var points = values.Select((value, i) => new NumberDataPoint
        {
            AsInt = value,
            StartTimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(i)),
            TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(i + 1))
        });

        return await GetDeltaInstrumentAsync(points, start, start.AddMinutes(1), TimeSpan.FromMinutes(1), includeExemplars: false);
    }

    private async Task<OtlpInstrumentData> GetDeltaInstrumentAsync(IEnumerable<NumberDataPoint> points, DateTime startTime, DateTime endTime, TimeSpan? dataPointInterval, bool includeExemplars)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true };
        sum.DataPoints.AddRange(points);

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { new Metric { Name = "test", Unit = "widget", Sum = sum } }
                    }
                }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = startTime,
            EndTime = endTime,
            DataPointInterval = dataPointInterval,
            IncludeExemplars = includeExemplars
        }, CancellationToken.None);
        Assert.NotNull(instrument);

        return instrument;
    }

    private static NumberDataPoint CreateDeltaPoint(long value, DateTime start, DateTime end) => new()
    {
        AsInt = value,
        StartTimeUnixNano = DateTimeToUnixNanoseconds(start),
        TimeUnixNano = DateTimeToUnixNanoseconds(end)
    };

    [Fact]
    public async Task GetInstrumentAsync_Rollup_ExcludesDeltasObservedAfterWindow()
    {
        var start = s_testTime.AddMinutes(1);
        var windowEnd = start.AddMilliseconds(15_500);

        // A paused chart's window ends at 15.5s. An export after it must not join the rollup of the exports in it.
        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(4, start.AddMilliseconds(15_000), start.AddMilliseconds(15_200)),
                CreateDeltaPoint(6, start.AddMilliseconds(15_200), start.AddMilliseconds(15_400)),
                CreateDeltaPoint(99, start.AddMilliseconds(15_400), start.AddMilliseconds(15_600))
            ],
            start, windowEnd, TimeSpan.FromSeconds(1), includeExemplars: false);

        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint(instrument.Dimensions, new DateTimeOffset(start, TimeSpan.Zero), new DateTimeOffset(windowEnd, TimeSpan.Zero), out var total));
        Assert.Equal(10, total);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_OutOfOrderDeltaIsSelectedByItsEnd()
    {
        var start = s_testTime.AddMinutes(1);
        var late = CreateDeltaPoint(4, start, start.AddSeconds(10));
        late.Exemplars.Add(CreateExemplar(start.AddSeconds(10), 4));

        // The export at 10s arrives after the one at 20s. A paused chart's window ending at 15s still has it.
        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(6, start.AddSeconds(10), start.AddSeconds(20)),
                late
            ],
            start, start.AddSeconds(15), TimeSpan.FromSeconds(1), includeExemplars: true);

        var value = Assert.IsType<MetricValue<double>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(4, value.Value);
        Assert.Equal(DateTimeToUnixNanoseconds(start.AddSeconds(10)), value.EndTimeUnixNano);
        Assert.Equal(DateTimeToUnixNanoseconds(start.AddSeconds(10)), Assert.Single(value.Exemplars).TimeUnixNano);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GetInstrumentAsync_ResentDeltaInterval_KeysExemplarsByEnd(int dataPointIntervalSeconds)
    {
        var start = s_testTime.AddMinutes(1);
        var windowEnd = start.AddSeconds(4);
        var original = CreateDeltaPoint(2, start.AddSeconds(1), start.AddSeconds(2));
        original.Exemplars.Add(CreateExemplar(start.AddMilliseconds(1_500), 2));
        var third = CreateDeltaPoint(3, start.AddSeconds(2), start.AddSeconds(3));
        third.Exemplars.Add(CreateExemplar(start.AddMilliseconds(2_500), 3));
        var resent = CreateDeltaPoint(20, start.AddSeconds(1), start.AddSeconds(2));
        resent.Exemplars.Add(CreateExemplar(start.AddMilliseconds(1_750), 20));
        var fourth = CreateDeltaPoint(4, start.AddSeconds(3), start.AddSeconds(4));
        fourth.Exemplars.Add(CreateExemplar(start.AddMilliseconds(3_500), 4));

        // These exports are stored as [0s, 1s], [1s, 2s], [2s, 3s], [1s, 2s] for the resend and [3s, 4s]. The resend
        // replaces the export ending at 2s, but not the one ending at 3s, which is a different observation.
        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(1, start, start.AddSeconds(1)),
                original,
                third,
                resent,
                fourth
            ],
            start, windowEnd, dataPointIntervalSeconds == 0 ? null : TimeSpan.FromSeconds(dataPointIntervalSeconds), includeExemplars: true);

        var values = Assert.Single(instrument.Dimensions).Values
            .OrderBy(value => value.EndTimeUnixNano)
            // Only a rollup's sum is a double.
            .Select(value => (Value: value is MetricValue<double> sum ? (long)sum.Value : ((MetricValue<long>)value).Value, End: value.EndTimeUnixNano, Exemplars: value.Exemplars.Select(exemplar => exemplar.Value).ToArray()))
            .ToArray();
        // The superseded export's exemplar stays with the resend that replaced it, like a resent delta histogram.
        (long Value, ulong End, double[] Exemplars)[] expected = dataPointIntervalSeconds switch
        {
            2 =>
            [
                (21, DateTimeToUnixNanoseconds(start.AddSeconds(2)), [2, 20]),
                (7, DateTimeToUnixNanoseconds(start.AddSeconds(4)), [3, 4])
            ],
            _ =>
            [
                (1, DateTimeToUnixNanoseconds(start.AddSeconds(1)), []),
                (20, DateTimeToUnixNanoseconds(start.AddSeconds(2)), [2, 20]),
                (3, DateTimeToUnixNanoseconds(start.AddSeconds(3)), [3]),
                (4, DateTimeToUnixNanoseconds(start.AddSeconds(4)), [4])
            ]
        };
        Assert.Equal(expected.Length, values.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Value, values[i].Value);
            Assert.Equal(expected[i].End, values[i].End);
            Assert.Equal(expected[i].Exemplars, values[i].Exemplars);
        }
    }

    [Fact]
    public async Task GetInstrumentAsync_OutOfOrderEqualDeltas_AreAllKept()
    {
        var start = s_testTime.AddMinutes(1);
        var windowEnd = start.AddSeconds(30);

        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(5, start.AddSeconds(10), start.AddSeconds(20)),
                CreateDeltaPoint(5, start, start.AddSeconds(10)),
                CreateDeltaPoint(5, start.AddSeconds(20), start.AddSeconds(30))
            ],
            start, windowEnd, TimeSpan.FromSeconds(1), includeExemplars: false);

        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint(instrument.Dimensions, new DateTimeOffset(start, TimeSpan.Zero), new DateTimeOffset(windowEnd, TimeSpan.Zero), out var total));
        Assert.Equal(15, total);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_SparseDeltaStaysInItsInterval()
    {
        var start = s_testTime.AddMinutes(1);
        var windowEnd = start.AddSeconds(180);

        // The second export's stored start is the first one's end, two minutes before it was observed.
        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(4, start, start.AddSeconds(10)),
                CreateDeltaPoint(6, start.AddSeconds(170), start.AddSeconds(180))
            ],
            start, windowEnd, TimeSpan.FromMinutes(1), includeExemplars: false);

        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(180));
        var increases = calculator.CalculateDeltaIncreases(instrument.Dimensions, new DateTimeOffset(windowEnd, TimeSpan.Zero));

        Assert.Equal([null, 4, null, 6, null], increases);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_DeltaOnBoundaryStaysInItsChartInterval()
    {
        var start = s_testTime.AddMinutes(1);
        var windowEnd = start.AddSeconds(180);

        // Chart intervals include their end, so the export at 120s belongs to (60s, 120s] and the one at 130s to
        // (120s, 180s], even though both are in the 120s minute.
        var instrument = await GetDeltaInstrumentAsync(
            [
                CreateDeltaPoint(4, start.AddSeconds(110), start.AddSeconds(120)),
                CreateDeltaPoint(6, start.AddSeconds(120), start.AddSeconds(130))
            ],
            start, windowEnd, TimeSpan.FromMinutes(1), includeExemplars: false);

        var calculator = new ChartDataCalculator(pointCount: 2, duration: TimeSpan.FromSeconds(120));
        var increases = calculator.CalculateDeltaIncreases(instrument.Dimensions, new DateTimeOffset(windowEnd, TimeSpan.Zero));

        Assert.Equal([null, 4, 6, null], increases);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_IntegerAndDoubleDeltasAreAddedUp()
    {
        var start = s_testTime.AddMinutes(1);
        var integer = CreateDeltaPoint(4, start, start.AddSeconds(1));
        integer.Exemplars.Add(CreateExemplar(start.AddSeconds(1), 1));

        var instrument = await GetDeltaInstrumentAsync(
            [
                integer,
                new NumberDataPoint { AsDouble = 1.5, StartTimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(1)), TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(2)) }
            ],
            start, start.AddMinutes(1), TimeSpan.FromMinutes(1), includeExemplars: true);

        var value = Assert.IsType<MetricValue<double>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(5.5, value.Value);
        Assert.Single(value.Exemplars);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_KeepsDeltaChangeNearItsTime()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var start = s_testTime.AddMinutes(1);
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true };
        for (var seconds = 10; seconds <= 180; seconds += 10)
        {
            sum.DataPoints.Add(new NumberDataPoint
            {
                AsInt = seconds == 10 ? 4 : 0,
                StartTimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(seconds - 10)),
                TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(seconds))
            });
        }

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { new Metric { Name = "test", Unit = "widget", Sum = sum } }
                    }
                }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var windowEnd = start.AddSeconds(180);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = start,
            EndTime = windowEnd,
            DataPointInterval = TimeSpan.FromMinutes(1)
        }, CancellationToken.None);
        Assert.NotNull(instrument);

        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(180));
        var increases = calculator.CalculateDeltaIncreases(instrument.Dimensions, new DateTimeOffset(windowEnd, TimeSpan.Zero));

        // The change is in the first minute, the rollup it belongs to, rather than moved to the end of the zeros after it.
        Assert.Equal([null, 4, 0, 0, null], increases);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_SumsDeltaNumbersAndKeepsRowsBounded()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var start = s_testTime.AddMinutes(1);
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Delta, IsMonotonic = true };
        foreach (var (seconds, value) in new[] { (1, 4), (2, 6), (3, 5) })
        {
            sum.DataPoints.Add(new NumberDataPoint
            {
                AsInt = value,
                StartTimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(seconds - 1)),
                TimeUnixNano = DateTimeToUnixNanoseconds(start.AddSeconds(seconds))
            });
        }

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { new Metric { Name = "test", Unit = "widget", Sum = sum } }
                    }
                }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = start,
            EndTime = start.AddMinutes(1),
            DataPointInterval = TimeSpan.FromMinutes(1)
        }, CancellationToken.None);

        Assert.NotNull(instrument);
        Assert.Single(Assert.Single(instrument.Dimensions).Values);
        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint(instrument.Dimensions, new DateTimeOffset(start, TimeSpan.Zero), new DateTimeOffset(start.AddMinutes(1), TimeSpan.Zero), out var total));
        Assert.Equal(15, total);
    }

    [Fact]
    public async Task AddMetrics()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2)),
                            CreateSumMetric(metricName: "test2", startTime: s_testTime.AddMinutes(1)),
                        }
                    },
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter2"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1)),
                            CreateHistogramMetric(metricName: "test2", startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });
        var resourceView = Assert.Single(resources[0].GetViews());
        Assert.Empty(resourceView.Properties);

        var instruments = repositoryContext.Repository.GetInstrumentSummaries(resources[0].ResourceKey);
        Assert.Collection(instruments,
            instrument =>
            {
                Assert.Equal("test", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test2", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter2", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test2", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter2", instrument.Parent.Name);
            });

            var instrumentSummary = repositoryContext.Repository.GetInstrumentSummary(resources[0].ResourceKey, "test-meter2", "test2");
            Assert.NotNull(instrumentSummary);
            Assert.Equal(OtlpInstrumentType.Histogram, instrumentSummary.Type);
            Assert.Null(repositoryContext.Repository.GetInstrumentSummary(resources[0].ResourceKey, "test-meter2", "missing"));
    }

    [Fact]
    public async Task AddMetrics_MeterAttributeLimits_LimitsApplied()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync(maxAttributeCount: 5, maxAttributeLength: 16);

        var metricAttributes = new List<KeyValuePair<string, string>>();
        var meterAttributes = new List<KeyValuePair<string, string>>();

        for (var i = 0; i < 10; i++)
        {
            var value = GetValue((i + 1) * 5);
            metricAttributes.Add(new KeyValuePair<string, string>($"Metric_Key{i}", value));
            meterAttributes.Add(new KeyValuePair<string, string>($"Meter_Key{i}", value));
        }

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter", attributes: meterAttributes),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: metricAttributes)
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });

        var instrument = (await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources[0].ResourceKey,
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None))!;

        Assert.Collection(instrument.Summary.Parent.Attributes,
            p =>
            {
                Assert.Equal("Meter_Key0", p.Key);
                Assert.Equal("01234", p.Value);
            },
            p =>
            {
                Assert.Equal("Meter_Key1", p.Key);
                Assert.Equal("0123456789", p.Value);
            },
            p =>
            {
                Assert.Equal("Meter_Key2", p.Key);
                Assert.Equal("012345678901234", p.Value);
            },
            p =>
            {
                Assert.Equal("Meter_Key3", p.Key);
                Assert.Equal("0123456789012345", p.Value);
            },
            p =>
            {
                Assert.Equal("Meter_Key4", p.Key);
                Assert.Equal("0123456789012345", p.Value);
            });

        var dimensionAttributes = instrument.Dimensions.Single().Attributes;
        Assert.Collection(dimensionAttributes,
            p => Assert.Equal(KeyValuePair.Create("Metric_Key0", "01234"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key1", "0123456789"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key2", "012345678901234"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key3", "0123456789012345"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key4", "0123456789012345"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key0", "01234"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key1", "0123456789"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key2", "012345678901234"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key3", "0123456789012345"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key4", "0123456789012345"), p));
        Assert.Equal(10, instrument.KnownAttributeValues.Count);
    }

    [Fact]
    public async Task AddMetrics_MetricAttributeLimits_LimitsApplied()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync(maxAttributeCount: 5, maxAttributeLength: 16);

        var metricAttributes = new List<KeyValuePair<string, string>>();
        var meterAttributes = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("Meter_Key0", GetValue(5))
        };

        for (var i = 0; i < 10; i++)
        {
            var value = GetValue((i + 1) * 5);
            metricAttributes.Add(new KeyValuePair<string, string>($"Metric_Key{i}", value));
        }

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter", attributes: meterAttributes),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: metricAttributes)
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });

        var instrument = (await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources[0].ResourceKey,
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None))!;

        Assert.Collection(instrument.Summary.Parent.Attributes,
            p =>
            {
                Assert.Equal("Meter_Key0", p.Key);
                Assert.Equal("01234", p.Value);
            });

        var dimensionAttributes = instrument.Dimensions.Single().Attributes;
        Assert.Collection(dimensionAttributes,
            p => Assert.Equal(KeyValuePair.Create("Metric_Key0", "01234"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key1", "0123456789"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key2", "012345678901234"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key3", "0123456789012345"), p),
            p => Assert.Equal(KeyValuePair.Create("Metric_Key4", "0123456789012345"), p),
            p => Assert.Equal(KeyValuePair.Create("Meter_Key0", "01234"), p));
        Assert.Equal(6, instrument.KnownAttributeValues.Count);
    }

    [Fact]
    public async Task Metrics_ScopeAttributesAreMergedIntoDimensionsOnRead()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope("TestMeter", attributes: [KeyValuePair.Create("scope-key", "scope-value")]),
                        Metrics =
                        {
                            CreateSumMetric("requests", s_testTime, attributes: [KeyValuePair.Create("point-key", "point-value")])
                        }
                    }
                }
            }
        });

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "TestMeter",
            InstrumentName = "requests",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        Assert.Equal(
            [KeyValuePair.Create("point-key", "point-value"), KeyValuePair.Create("scope-key", "scope-value")],
            Assert.Single(instrument.Dimensions).Attributes);
    }

    [Fact]
    public void RoundtripSeconds()
    {
        var start = s_testTime.AddMinutes(1);
        var nanoSeconds = DateTimeToUnixNanoseconds(start);
        var end = OtlpHelpers.UnixNanoSecondsToDateTime(nanoSeconds);
        Assert.Equal(start, end);
    }

    [Fact]
    public async Task GetInstrument()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), exemplars: new List<Exemplar> { CreateExemplar(startTime: s_testTime.AddMinutes(1), value: 2, attributes: [KeyValuePair.Create("key1", "value1")]) }),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2)),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key1", "value1")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key1", "value2")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key1", "value1"), KeyValuePair.Create("key2", "value1")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key1", "value1"), KeyValuePair.Create("key2", "")])
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });

        var instrumentData = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources[0].ResourceKey,
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = s_testTime.AddMinutes(1),
            EndTime = s_testTime.AddMinutes(1.5),
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrumentData);
        Assert.Equal("test", instrumentData.Summary.Name);
        Assert.Equal("Test metric description", instrumentData.Summary.Description);
        Assert.Equal("widget", instrumentData.Summary.Unit);
        Assert.Equal("test-meter", instrumentData.Summary.Parent.Name);

        Assert.Collection(instrumentData.KnownAttributeValues.OrderBy(kvp => kvp.Key),
            e =>
            {
                Assert.Equal("key1", e.Key);
                Assert.Equal(new[] { null, "value1", "value2" }, e.Value);
            },
            e =>
            {
                Assert.Equal("key2", e.Key);
                Assert.Equal(new[] { null, "value1", "" }, e.Value);
            });

        Assert.Equal(5, instrumentData.Dimensions.Count);
        Assert.All(instrumentData.Dimensions, dimension => Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value));
        var dimensionWithoutAttributes = Assert.Single(instrumentData.Dimensions, dimension => dimension.Attributes.Length == 0);
        var exemplar = Assert.Single(dimensionWithoutAttributes.Values.SelectMany(value => value.Exemplars));

        Assert.Equal("key1", exemplar.Attributes[0].Key);
        Assert.Equal("value1", exemplar.Attributes[0].Value);

        var filteredInstrumentData = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources[0].ResourceKey,
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = s_testTime.AddMinutes(1),
            EndTime = s_testTime.AddMinutes(1.5),
            DimensionFilters = new Dictionary<string, IReadOnlyList<string?>>
            {
                ["key1"] = ["value1"]
            }
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(filteredInstrumentData);
        Assert.Equal(3, filteredInstrumentData.Dimensions.Count);
        Assert.All(filteredInstrumentData.Dimensions, dimension =>
        {
            Assert.Contains(KeyValuePair.Create("key1", "value1"), dimension.Attributes);
            Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value);
        });
        Assert.Equal(instrumentData.KnownAttributeValues, filteredInstrumentData.KnownAttributeValues);

    }

    [Fact]
    public async Task GetInstrument_StaggeredDimensionChanges_ReturnsCurrentValues()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), value: 10, attributes: [KeyValuePair.Create("dimension", "stable")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), value: 20, attributes: [KeyValuePair.Create("dimension", "changing")])
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2), value: 10, attributes: [KeyValuePair.Create("dimension", "stable")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2), value: 25, attributes: [KeyValuePair.Create("dimension", "changing")])
                        }
                    }
                }
            }
        });

        Assert.Equal(0, addContext.FailureCount);
        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(3)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        var dimensions = instrument.Dimensions.ToDictionary(dimension => Assert.Single(dimension.Attributes).Value);
        Assert.Equal(10, Assert.IsType<MetricValue<long>>(Assert.Single(dimensions["stable"].Values)).Value);
        Assert.Equal(25, Assert.IsType<MetricValue<long>>(dimensions["changing"].Values[^1]).Value);
    }

    [Fact]
    public async Task GetInstrumentLatestEndTime()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2), attributes: [KeyValuePair.Create("key", "value")])
                        }
                    }
                }
            }
        });
        var resourceKey = Assert.Single(repositoryContext.Repository.GetResources()).ResourceKey;

        Assert.Equal(s_testTime.AddMinutes(2), repositoryContext.Repository.GetInstrumentLatestEndTime(resourceKey, "test-meter", "test"));
        Assert.Null(repositoryContext.Repository.GetInstrumentLatestEndTime(resourceKey, "test-meter", "missing"));
    }

    [Fact]
    public async Task AddMetrics_Capacity_ValuesRemoved()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync(maxMetricsCount: 3);

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), value: 1),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2), value: 2),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(3), value: 3),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(4), value: 4),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(5), value: 5),
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });

        var instrument = (await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources[0].ResourceKey,
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None))!;

        Assert.Equal("test", instrument.Summary.Name);
        Assert.Equal("Test metric description", instrument.Summary.Description);
        Assert.Equal("widget", instrument.Summary.Unit);
        Assert.Equal("test-meter", instrument.Summary.Parent.Name);

        // Only the last 3 values should be kept.
        var dimension = Assert.Single(instrument.Dimensions);
        Assert.Collection(dimension.Values,
            m =>
            {
                Assert.Equal(s_testTime.AddMinutes(2), m.Start);
                Assert.Equal(s_testTime.AddMinutes(3), m.End);
                Assert.Equal(3, ((MetricValue<long>)m).Value);
            },
            m =>
            {
                Assert.Equal(s_testTime.AddMinutes(3), m.Start);
                Assert.Equal(s_testTime.AddMinutes(4), m.End);
                Assert.Equal(4, ((MetricValue<long>)m).Value);
            },
            m =>
            {
                Assert.Equal(s_testTime.AddMinutes(4), m.Start);
                Assert.Equal(s_testTime.AddMinutes(5), m.End);
                Assert.Equal(5, ((MetricValue<long>)m).Value);
            });
    }

    [Fact]
    public async Task GetMetrics_MultipleInstances()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "123"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 1, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-1")]),
                            CreateSumMetric(metricName: "test1", value: 2, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-2")])
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "456"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 3, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-3")]),
                            CreateSumMetric(metricName: "test2", value: 4, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-4")])
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource2"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 5, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-5")]),
                            CreateSumMetric(metricName: "test3", value: 6, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-6")])
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resourceKey = new ResourceKey("resource1", InstanceId: null);
        var instruments = repositoryContext.Repository.GetInstrumentSummaries(resourceKey);
        Assert.Collection(instruments,
            instrument =>
            {
                Assert.Equal("test1", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test2", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            });

        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            InstrumentName = "test1",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        Assert.Equal("test1", instrument.Summary.Name);

        Assert.Collection(
            instrument.Dimensions.OrderBy(dimension => Assert.Single(dimension.Attributes).Value),
            dimension => Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value),
            dimension => Assert.Equal(2, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value),
            dimension => Assert.Equal(3, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value));

        var knownValues = Assert.Single(instrument.KnownAttributeValues);
        Assert.Equal("key-1", knownValues.Key);

        Assert.Collection(knownValues.Value.Order(),
            v => Assert.Equal("value-1", v),
            v => Assert.Equal("value-2", v),
            v => Assert.Equal("value-3", v));
    }

    [Fact]
    public async Task RemoveMetrics_All()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "123"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 1, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test1", value: 2, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "456"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 3, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test2", value: 4, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource2"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 5, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test3", value: 6, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        // Act
        await repositoryContext.Repository.AsWriter().ClearMetricsAsync();

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resource1Key = new ResourceKey("resource1", InstanceId: null);
        var resource1Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource1Key);
        Assert.Empty(resource1Instruments);

        var resource2Key = new ResourceKey("resource2", InstanceId: null);
        var resource2Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource2Key);

        Assert.Empty(resource2Instruments);
    }

    [Fact]
    public async Task RemoveMetrics_SelectedResource()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "123"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 1, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test1", value: 2, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "456"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 3, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test2", value: 4, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource2"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 5, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test3", value: 6, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        // Act
        await repositoryContext.Repository.AsWriter().ClearMetricsAsync(new ResourceKey("resource1", "456"));

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resource1Key = new ResourceKey("resource1", InstanceId: null);
        var resource1Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource1Key);

        var resource1Instrument = Assert.Single(resource1Instruments);
        Assert.Equal("test1", resource1Instrument.Name);
        Assert.Equal("Test metric description", resource1Instrument.Description);
        Assert.Equal("widget", resource1Instrument.Unit);
        Assert.Equal("test-meter", resource1Instrument.Parent.Name);

        var resource1Test1Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource1Key,
            InstrumentName = "test1",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(resource1Test1Instrument);
        Assert.Equal("test1", resource1Test1Instrument.Summary.Name);

        var resource1Test1Dimensions = Assert.Single(resource1Test1Instrument.Dimensions);
        Assert.Equal(2, Assert.IsType<MetricValue<long>>(resource1Test1Dimensions.Values[^1]).Value);

        var resource1Test2Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource1Key,
            InstrumentName = "test2",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.Null(resource1Test2Instrument);

        var resource2Key = new ResourceKey("resource2", InstanceId: null);
        var resource2Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource2Key);

        Assert.Collection(resource2Instruments,
            instrument =>
            {
                Assert.Equal("test1", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test3", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            });

        var resource2Test1Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource2Key,
            InstrumentName = "test1",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(resource2Test1Instrument);
        Assert.Equal("test1", resource2Test1Instrument.Summary.Name);

        var resource2Test1Dimensions = Assert.Single(resource2Test1Instrument.Dimensions);
        Assert.Equal(5, ((MetricValue<long>)resource2Test1Dimensions.Values.Single()).Value);

        var resource2Test3Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource2Key,
            InstrumentName = "test3",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(resource2Test3Instrument);
        Assert.Equal("test3", resource2Test3Instrument.Summary.Name);

        var resource2Test3Dimensions = Assert.Single(resource2Test3Instrument.Dimensions);
        Assert.Equal(6, ((MetricValue<long>)resource2Test3Dimensions.Values.Single()).Value);
    }

    [Fact]
    public async Task RemoveMetrics_MultipleSelectedResources()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "123"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 1, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-1")]),
                            CreateSumMetric(metricName: "test1", value: 2, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-2")]),
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "456"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 3, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test2", value: 4, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource2"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test1", value: 5, startTime: s_testTime.AddMinutes(1)),
                            CreateSumMetric(metricName: "test3", value: 6, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        // Act
        await repositoryContext.Repository.AsWriter().ClearMetricsAsync(new ResourceKey("resource1", null));

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resource1Key = new ResourceKey("resource1", InstanceId: null);
        var resource1Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource1Key);
        Assert.Empty(resource1Instruments);

        var resource1Test1Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource1Key,
            InstrumentName = "test1",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.Null(resource1Test1Instrument);

        var resource1Test2Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource1Key,
            InstrumentName = "test2",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.Null(resource1Test2Instrument);

        var resource2Key = new ResourceKey("resource2", InstanceId: null);
        var resource2Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource2Key);
        Assert.Collection(resource2Instruments,
            instrument =>
            {
                Assert.Equal("test1", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            },
            instrument =>
            {
                Assert.Equal("test3", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            });

        var resource2Test1Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource2Key,
            InstrumentName = "test1",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(resource2Test1Instrument);
        Assert.Equal("test1", resource2Test1Instrument.Summary.Name);

        var resource2Test1Dimensions = Assert.Single(resource2Test1Instrument.Dimensions);
        Assert.Equal(5, ((MetricValue<long>)resource2Test1Dimensions.Values.Single()).Value);

        var resource2Test3Instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource2Key,
            InstrumentName = "test3",
            MeterName = "test-meter",
            StartTime = s_testTime,
            EndTime = s_testTime.AddMinutes(20)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(resource2Test3Instrument);
        Assert.Equal("test3", resource2Test3Instrument.Summary.Name);

        var resource2Test3Dimensions = Assert.Single(resource2Test3Instrument.Dimensions);
        Assert.Equal(6, ((MetricValue<long>)resource2Test3Dimensions.Values.Single()).Value);
    }

    [Fact]
    public async Task AddMetrics_InvalidInstrument()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        var addContext = new AddContext();

        // Act
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: "resource1", instanceId: "123"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "", value: 1, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-1")]),
                            CreateSumMetric(metricName: "test1", value: 2, startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("key-1", "value-2")]),
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(1, addContext.FailureCount);

        var resource1Key = new ResourceKey("resource1", InstanceId: null);
        var resource1Instruments = repositoryContext.Repository.GetInstrumentSummaries(resource1Key);
        Assert.Collection(resource1Instruments,
            instrument =>
            {
                Assert.Equal("test1", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Equal("test-meter", instrument.Parent.Name);
            });
    }

    [Fact]
    public async Task AddMetrics_UnsupportedAggregationTemporalities_RejectsAffectedMetricsOnly()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var invalidSum = CreateSumMetric(metricName: "invalid-sum", startTime: s_testTime.AddMinutes(1));
        invalidSum.Sum.AggregationTemporality = (AggregationTemporality)3;
        var invalidHistogram = CreateHistogramMetric(metricName: "invalid-histogram", startTime: s_testTime.AddMinutes(1));
        invalidHistogram.Histogram.AggregationTemporality = (AggregationTemporality)3;
        var addContext = new AddContext();

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            invalidSum,
                            CreateSumMetric(metricName: "valid", startTime: s_testTime.AddMinutes(1)),
                            invalidHistogram
                        }
                    }
                }
            }
        });

        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(2, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "valid",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.NotNull(instrument);
        Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(Assert.Single(instrument.Dimensions).Values)).Value);
        Assert.Collection(
            repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("TestService", "TestId")),
            summary => Assert.Equal("valid", summary.Name));
    }

    [Fact]
    public async Task AddMetrics_NonFiniteDoubleDataPointsRejectedIndividually()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var metric = new Metric
        {
            Name = "test",
            Sum = new Sum
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                IsMonotonic = true
            }
        };
        metric.Sum.DataPoints.AddRange(
        [
            CreateDoublePoint(1, 1, "first"),
            CreateDoublePoint(double.NaN, 2),
            CreateDoublePoint(double.PositiveInfinity, 3),
            CreateDoublePoint(double.NegativeInfinity, 4),
            CreateDoublePoint(2, 5, "second")
        ]);
        var addContext = new AddContext();

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { metric }
                    }
                }
            }
        });

        Assert.Equal(2, addContext.SuccessCount);
        Assert.Equal(3, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.Equal(
            [1d, 2d],
            instrument!.Dimensions
                .OrderBy(dimension => Assert.Single(dimension.Attributes).Value)
                .Select(dimension => Assert.IsType<MetricValue<double>>(Assert.Single(dimension.Values)).Value));

        static NumberDataPoint CreateDoublePoint(double value, int minute, string? dimension = null)
        {
            var timestamp = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(minute));
            var point = new NumberDataPoint
            {
                AsDouble = value,
                StartTimeUnixNano = timestamp,
                TimeUnixNano = timestamp
            };
            if (dimension is not null)
            {
                point.Attributes.Add(new KeyValue
                {
                    Key = "dimension",
                    Value = new AnyValue { StringValue = dimension }
                });
            }
            return point;
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task AddMetrics_NonFiniteHistogramSumRejected(double sum)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var metric = CreateHistogramMetric(metricName: "test", startTime: s_testTime.AddMinutes(1));
        metric.Histogram.DataPoints[0].Sum = sum;
        var addContext = new AddContext();

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { metric }
                    }
                }
            }
        });

        Assert.Equal(0, addContext.SuccessCount);
        Assert.Equal(1, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.NotNull(instrument);
        Assert.Empty(instrument.Dimensions);
    }

    [Fact]
    public async Task AddMetrics_NonFiniteExemplarsIgnoredWithoutRejectingPoint()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(
                                metricName: "test",
                                startTime: s_testTime.AddMinutes(1),
                                exemplars:
                                [
                                    CreateExemplar(s_testTime.AddMinutes(1), double.NaN),
                                    CreateExemplar(s_testTime.AddMinutes(2), double.PositiveInfinity),
                                    CreateExemplar(s_testTime.AddMinutes(3), double.NegativeInfinity),
                                    CreateExemplar(s_testTime.AddMinutes(4), 2)
                                ])
                        }
                    }
                }
            }
        });

        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        var value = Assert.Single(Assert.Single(instrument!.Dimensions).Values);
        Assert.Equal(2, Assert.Single(value.Exemplars).Value);
    }

    [Fact]
    public async Task AddMetrics_InvalidHistogramDataPoints()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();

        var histogramMetric = new Metric
        {
            Name = "test",
            Description = "Test metric description",
            Unit = "widget",
            Histogram = new Histogram
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                DataPoints =
                {
                    new HistogramDataPoint
                    {
                        Count = 6,
                        Sum = 1,
                        ExplicitBounds = { },
                        BucketCounts = { 1 },
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(1))
                    },
                    new HistogramDataPoint
                    {
                        Count = 6,
                        Sum = 1,
                        ExplicitBounds = { },
                        BucketCounts = { 1 },
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(2))
                    },
                    new HistogramDataPoint
                    {
                        Count = 6,
                        Sum = 1,
                        ExplicitBounds = { 1, 2, 3 },
                        BucketCounts = { 1, 2, 3 },
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(3))
                    }
                }
            }
        };

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { histogramMetric }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(2, addContext.FailureCount);

        var resources = Assert.Single(repositoryContext.Repository.GetResources());

        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resources.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        Assert.Equal("test", instrument.Summary.Name);
        Assert.Equal("Test metric description", instrument.Summary.Description);
        Assert.Equal("widget", instrument.Summary.Unit);
        Assert.Equal("test-meter", instrument.Summary.Parent.Name);

        var dimension = Assert.Single(instrument.Dimensions);
        Assert.Single(dimension.Values);
    }

    [Fact]
    public async Task AddMetrics_HistogramBucketCountLengthChanges_DataPointRejected()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        var histogramMetric = new Metric
        {
            Name = "test",
            Histogram = new Histogram
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                DataPoints =
                {
                    new HistogramDataPoint
                    {
                        Count = 6,
                        ExplicitBounds = { 1, 2 },
                        BucketCounts = { 1, 2, 3 },
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(1))
                    },
                    new HistogramDataPoint
                    {
                        Count = 10,
                        ExplicitBounds = { 1, 2, 3 },
                        BucketCounts = { 1, 2, 3, 4 },
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_testTime.AddMinutes(2))
                    }
                }
            }
        };

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { histogramMetric }
                    }
                }
            }
        });

        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(1, addContext.FailureCount);

        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        var dimension = Assert.Single(instrument.Dimensions);
        var histogramValue = Assert.IsType<HistogramValue>(Assert.Single(dimension.Values));
        Assert.Equal([1UL, 2UL, 3UL], histogramValue.Values);
        Assert.Equal([1d, 2d], histogramValue.ExplicitBounds);
        Assert.Equal(6UL, histogramValue.Count);
    }

    [Fact]
    public async Task AddMetrics_OverflowDimension()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter", attributes: [KeyValuePair.Create("meter", "value")]),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1), attributes: [KeyValuePair.Create("otel.metric.overflow", "true")]),
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(2), attributes: [KeyValuePair.Create("dimension", "visible")])
                        }
                    },
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter2"),
                        Metrics =
                        {
                            CreateSumMetric(
                                metricName: "test",
                                startTime: s_testTime.AddMinutes(1),
                                attributes:
                                [
                                    KeyValuePair.Create("otel.metric.overflow", "true"),
                                    KeyValuePair.Create("other", "value")
                                ])
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var instrument1 = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            InstrumentName = "test",
            MeterName = "test-meter",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue,
            DimensionFilters = new Dictionary<string, IReadOnlyList<string?>>
            {
                ["dimension"] = ["visible"]
            }
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument1);
        Assert.True(instrument1.HasOverflow);
        Assert.Single(instrument1.Dimensions);

        var instrument2 = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            InstrumentName = "test",
            MeterName = "test-meter2",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument2);
        Assert.False(instrument2.HasOverflow);
    }

    [Fact]
    public async Task AddMetrics_NoScope()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Act
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = null,
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        // Assert
        Assert.Equal(0, addContext.FailureCount);

        var resources = repositoryContext.Repository.GetResources();
        Assert.Collection(resources,
            resource =>
            {
                Assert.Equal("TestService", resource.ResourceName);
                Assert.Equal("TestId", resource.InstanceId);
            });

        var instruments = repositoryContext.Repository.GetInstrumentSummaries(resources[0].ResourceKey);
        Assert.Collection(instruments,
            instrument =>
            {
                Assert.Equal("test", instrument.Name);
                Assert.Equal("Test metric description", instrument.Description);
                Assert.Equal("widget", instrument.Unit);
                Assert.Same(OtlpScope.Empty, instrument.Parent);
            });
    }

    [Fact]
    public async Task GetInstrument_KnownAttributeValuesIgnoreMergedKeyLimit()
    {
        const int previousKnownAttributeLimit = 10_000;
        var pointAttributeCount = (previousKnownAttributeLimit / 2) + 1;
        var scopeAttributeCount = previousKnownAttributeLimit / 2;
        using var repositoryContext = await CreateRepositoryAsync(maxAttributeCount: pointAttributeCount);
        var pointAttributes = Enumerable.Range(0, pointAttributeCount)
            .Select(index => KeyValuePair.Create($"point-key-{index:D5}", $"point-value-{index:D5}"))
            .ToArray();
        var scopeAttributes = Enumerable.Range(0, scopeAttributeCount)
            .Select(index => KeyValuePair.Create($"scope-key-{index:D5}", $"scope-value-{index:D5}"))
            .ToArray();
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter", attributes: scopeAttributes),
                        Metrics = { CreateSumMetric(metricName: "test", startTime: s_testTime, attributes: pointAttributes) }
                    }
                }
            }
        });

        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", "TestId"),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.Equal(pointAttributeCount + scopeAttributeCount, instrument!.KnownAttributeValues.Count);
        Assert.Equal(pointAttributeCount + scopeAttributeCount, Assert.Single(instrument.Dimensions).Attributes.Length);
    }

    [Fact]
    public async Task GetInstrument_KnownAttributeValuesIgnoreMergedPerKeyValueLimit()
    {
        const int previousKnownAttributeValuesPerKeyLimit = 10_000;
        var dimensionCountPerView = (previousKnownAttributeValuesPerKeyLimit / 2) + 1;
        using var repositoryContext = await CreateRepositoryAsync();
        var timestamp = DateTimeToUnixNanoseconds(s_testTime);
        var resourceMetrics = Enumerable.Range(0, 2)
            .Select(viewIndex =>
            {
                // A single metric per view still crosses the old merged limit, without validating
                // the same instrument thousands of times for separately wrapped points.
                var metric = CreateSumMetric("test", s_testTime);
                metric.Sum.DataPoints.Clear();
                for (var dimensionIndex = 0; dimensionIndex < dimensionCountPerView; dimensionIndex++)
                {
                    metric.Sum.DataPoints.Add(new NumberDataPoint
                    {
                        AsInt = 1,
                        StartTimeUnixNano = timestamp,
                        TimeUnixNano = timestamp,
                        Attributes =
                        {
                            new KeyValue { Key = "key", Value = new AnyValue { StringValue = $"value-{viewIndex}-{dimensionIndex:D5}" } }
                        }
                    });
                }

                return new ResourceMetrics
                {
                    Resource = CreateResource(instanceId: $"instance-{viewIndex}"),
                    ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { metric } } }
                };
            });
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics> { resourceMetrics });

        Assert.Equal(dimensionCountPerView * 2, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = new ResourceKey("TestService", null),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);

        Assert.Equal(dimensionCountPerView * 2, Assert.Single(instrument!.KnownAttributeValues).Value.Count);
        Assert.Equal(dimensionCountPerView * 2, instrument.Dimensions.Count);
    }
}

public sealed class SqliteMetricsTests : MetricsTests
{
    private static readonly DateTime s_queryTestTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(59_999_999_900L, 60_000_000_100L, false)]
    [InlineData(59_999_999_900L, 60_000_000_100L, true)]
    [InlineData(60_100_000_000L, 60_900_000_000L, false)]
    [InlineData(60_100_000_000L, 60_900_000_000L, true)]
    public async Task Numeric_Repeats_PreserveExactTimesAcrossTimeBucketsAfterReopening(long firstEnd, long secondEnd, bool rollup)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var exemplar = CreateExemplar(s_queryTestTime.AddSeconds(59), 1);
        var metric = CreateSumMetric("test", s_queryTestTime.AddSeconds(59), value: 42, exemplars: [exemplar]);
        var point = metric.Sum.DataPoints[0];
        point.TimeUnixNano = checked((ulong)firstEnd);
        var addContext = new AddContext();
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        using (var writer = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath))
        {
            point.TimeUnixNano = checked((ulong)secondEnd);
            await writer.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        }
        Assert.Equal(2, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);

        using (var connection = context.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT end_time_unix_nano, end_time_bucket, repeat_count FROM telemetry_metric_points;";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(secondEnd, reader.GetInt64(0));
            Assert.Equal(secondEnd / SqliteTelemetryRepository.MetricTimeBucketWidthUnixNano, reader.GetInt64(1));
            Assert.Equal(2, reader.GetInt64(2));
            Assert.False(reader.Read());
        }

        using var readOnly = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath, readOnly: true);
        var request = new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime.AddSeconds(59),
            EndTime = s_queryTestTime.AddSeconds(61),
            DataPointInterval = rollup ? TimeSpan.FromSeconds(1) : null
        };
        var instrument = await readOnly.Repository.GetInstrumentAsync(request, CancellationToken.None);
        Assert.NotNull(instrument);
        var value = Assert.IsType<MetricValue<long>>(Assert.Single(Assert.Single(instrument.Dimensions).Values));
        Assert.Equal(42, value.Value);
        Assert.Equal(2UL, value.Count);
        Assert.Equal((ulong)firstEnd, value.FirstEndTimeUnixNano);
        Assert.Equal(s_queryTestTime.AddTicks(secondEnd / 100), value.End);
        Assert.Equal(exemplar.TimeUnixNano, Assert.Single(value.Exemplars).TimeUnixNano);
        Assert.Equal(value.End, readOnly.Repository.GetInstrumentLatestEndTime(request.ResourceKey, request.MeterName, request.InstrumentName));

        // A bucket match must not include intervals whose exact end precedes the window.
        var after = await readOnly.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = request.ResourceKey,
            MeterName = request.MeterName,
            InstrumentName = request.InstrumentName,
            StartTime = value.End.AddTicks(1),
            EndTime = request.EndTime,
            DataPointInterval = request.DataPointInterval
        }, CancellationToken.None);
        Assert.NotNull(after);
        Assert.All(after.Dimensions, dimension => Assert.Empty(dimension.Values));
    }

    [Theory]
    [InlineData(100_000_000_000UL, 0)]
    [InlineData(100_000_000_050UL, 1)]
    [InlineData(100_000_000_100UL, 1)]
    public async Task GetInstrumentLatestEndTime_LastExportIsWithinTick_RoundsUpAndIncludesExport(ulong endTimeUnixNano, int expectedTicks)
    {
        var expectedEnd = s_queryTestTime.AddSeconds(100).AddTicks(expectedTicks);

        var delta = await CreateChartAsync(AggregationTemporality.Delta);
        Assert.Equal(5, delta.BuildSparkline()!.Value.LatestValue);
        Assert.Equal((5d, 0.5), delta.BuildChartWithSummary(MetricChartView.Rate, "test").Summary);
        Assert.Equal([5d], Assert.Single(delta.GetTagReadings("tag")));

        var cumulative = await CreateChartAsync(AggregationTemporality.Cumulative);
        Assert.Equal([5d], Assert.Single(cumulative.GetTagReadings("tag")));

        async Task<MetricChartBuilder> CreateChartAsync(AggregationTemporality temporality)
        {
            using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
            var metric = CreateSumMetric("test", s_queryTestTime.AddSeconds(99), value: 5);
            metric.Sum.AggregationTemporality = temporality;
            metric.Sum.DataPoints[0].TimeUnixNano = endTimeUnixNano;
            await context.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);

            var resourceKey = CreateResource().GetResourceKey();
            var end = context.Repository.GetInstrumentLatestEndTime(resourceKey, "test-meter", "test");
            Assert.Equal(expectedEnd, end);

            var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                ResourceKey = resourceKey,
                MeterName = "test-meter",
                InstrumentName = "test",
                StartTime = s_queryTestTime,
                EndTime = end,
                DataPointInterval = TimeSpan.FromSeconds(1)
            }, CancellationToken.None);
            Assert.NotNull(instrument);
            return new MetricChartBuilder(
                instrument.Summary, instrument.Dimensions, pointCount: 3, TimeSpan.FromSeconds(30), graphEnd: expectedEnd,
                new MetricDataTime(GraphEnd: expectedEnd, Latest: expectedEnd, IsImported: false), toLocal: static t => t);
        }
    }

    [Theory]
    [InlineData(60_000_000_100L, 61_000_000_100L)]
    [InlineData(59_999_999_950L, 60_000_000_100L)]
    public async Task Numeric_RepeatsInOneExport_CompareOriginalTimeBucket(long intermediateEnd, long finalEnd)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var metric = CreateSumMetric("test", s_queryTestTime, value: 42);
        var point = metric.Sum.DataPoints[0];
        point.TimeUnixNano = 59_999_999_900;
        var addContext = new AddContext();
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        point.TimeUnixNano = checked((ulong)intermediateEnd);
        var last = point.Clone();
        last.TimeUnixNano = checked((ulong)finalEnd);
        metric.Sum.DataPoints.Add(last);
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(3, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);

        using var connection = context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT end_time_unix_nano, end_time_bucket, repeat_count FROM telemetry_metric_points;";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(finalEnd, reader.GetInt64(0));
        Assert.Equal(finalEnd / SqliteTelemetryRepository.MetricTimeBucketWidthUnixNano, reader.GetInt64(1));
        Assert.Equal(3, reader.GetInt64(2));
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData(120_100_000_000L)]
    [InlineData(60_000_000_000L)]
    public async Task Numeric_LatestEndTime_UsesMaximumTimeNotNewestPoint(long lastEnd)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var metric = CreateSumMetric("test", s_queryTestTime, value: 42);
        var point = metric.Sum.DataPoints[0];
        point.TimeUnixNano = 120_900_000_000;
        var addContext = new AddContext();
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        point.AsInt = 43;
        point.TimeUnixNano = checked((ulong)lastEnd);
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(2, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);

        using var readOnly = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath, readOnly: true);
        Assert.Equal(
            s_queryTestTime.AddMilliseconds(120_900),
            readOnly.Repository.GetInstrumentLatestEndTime(CreateResource().GetResourceKey(), "test-meter", "test"));
    }

    [Fact]
    public async Task Numeric_MixedRepeatBatches_AssignTimeBucketOnlyForCrossings()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var metric = new Metric { Name = "test", Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative } };
        for (var index = 0; index < 202; index++)
        {
            metric.Sum.DataPoints.Add(new NumberDataPoint
            {
                StartTimeUnixNano = 59_000_000_000,
                TimeUnixNano = index < 101 ? 59_900_000_000UL : 60_100_000_000UL,
                AsInt = 42,
                Attributes = { new KeyValue { Key = "dimension", Value = new AnyValue { IntValue = index } } }
            });
        }
        var addContext = new AddContext();
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);

        using var connection = context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        // UPDATE OF fires whenever the column is assigned, even if its value does not change.
        command.CommandText = """
            CREATE TABLE metric_bucket_updates(point_id INTEGER NOT NULL);
            CREATE TRIGGER record_metric_bucket_update AFTER UPDATE OF end_time_bucket ON telemetry_metric_points
            BEGIN
                INSERT INTO metric_bucket_updates(point_id) VALUES (NEW.point_id);
            END;
            """;
        command.ExecuteNonQuery();
        foreach (var point in metric.Sum.DataPoints)
        {
            point.TimeUnixNano = 60_900_000_000;
        }
        await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(404, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);

        command.CommandText = """
            SELECT COUNT(*), MIN(end_time_unix_nano), MAX(end_time_unix_nano),
                   MIN(end_time_bucket), MAX(end_time_bucket), SUM(repeat_count),
                   (SELECT COUNT(*) FROM metric_bucket_updates)
            FROM telemetry_metric_points;
            """;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(202, reader.GetInt64(0));
        Assert.Equal(60_900_000_000, reader.GetInt64(1));
        Assert.Equal(60_900_000_000, reader.GetInt64(2));
        Assert.Equal(1, reader.GetInt64(3));
        Assert.Equal(1, reader.GetInt64(4));
        Assert.Equal(404, reader.GetInt64(5));
        Assert.Equal(101, reader.GetInt64(6));
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Numeric_SubTickExemplars_PreserveTimestampsAfterReopening(bool floatingPoint, bool rollup)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var first = CreateExemplar(s_queryTestTime, 1);
        first.TimeUnixNano = 10;
        var second = first.Clone();
        second.TimeUnixNano = 20;
        var metric = CreateSumMetric("test", s_queryTestTime, exemplars: [first, second, first.Clone()]);
        metric.Sum.DataPoints[0].TimeUnixNano = 80;
        if (floatingPoint)
        {
            metric.Sum.DataPoints[0].AsDouble = 1;
        }
        await context.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);
        using (var reopened = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath))
        {
            await reopened.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);
        }
        using var readOnly = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath, readOnly: true);
        var instrument = await readOnly.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime,
            DataPointInterval = rollup ? TimeSpan.FromSeconds(1) : null
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        var value = Assert.Single(Assert.Single(instrument.Dimensions).Values);
        Assert.Equal([10ul, 20ul], value.Exemplars.Select(exemplar => exemplar.TimeUnixNano));
        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([instrument]);
        var exportedPoint = Assert.Single(Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!);
        Assert.Equal([10ul, 20ul], exportedPoint.Exemplars!.Select(exemplar => exemplar.TimeUnixNano!.Value));
    }

    [Theory]
    [InlineData(new ulong[] { 10, 20, 21, 40 }, new ulong[] { 10, 20 }, new ulong[] { 21, 40 })]
    [InlineData(new ulong[] { 10, 20 }, new ulong[] { 10, 20 }, null)]
    [InlineData(new ulong[] { 21, 40 }, null, new ulong[] { 21, 40 })]
    public async Task Numeric_RepeatedValue_ExportsExemplarsWithThePointTheyWereMeasuredIn(ulong[] exemplarTimes, ulong[]? expectedFirst, ulong[]? expectedSecond)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        foreach (var (start, end) in new[] { (0UL, 20UL), (20UL, 40UL) })
        {
            var metric = CreateSumMetric("test", s_queryTestTime, exemplars: exemplarTimes.Where(time => time > start && time <= end).Select(time =>
            {
                var exemplar = CreateExemplar(s_queryTestTime, value: 1);
                exemplar.TimeUnixNano = time;
                return exemplar;
            }));
            metric.Sum.DataPoints[0].StartTimeUnixNano = 5;
            metric.Sum.DataPoints[0].TimeUnixNano = end;
            await context.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);
        }

        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddTicks(1)
        }, CancellationToken.None);
        Assert.NotNull(instrument);

        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([instrument]);
        var points = Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!;
        Assert.Equal([(5UL, 20UL), (5UL, 40UL)], points.Select(point => (point.StartTimeUnixNano!.Value, point.TimeUnixNano!.Value)));
        Assert.Equal(expectedFirst, GetExemplarTimes(points[0]));
        Assert.Equal(expectedSecond, GetExemplarTimes(points[1]));

        static ulong[]? GetExemplarTimes(OtlpNumberDataPointJson point) => point.Exemplars?.Select(exemplar => exemplar.TimeUnixNano!.Value).ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Numeric_SubTickTimestamps_PreserveIntervalsAfterReopening(bool floatingPoint, bool sameRequest)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var first = CreateSumMetric("test", s_queryTestTime, value: 1);
        var firstPoint = first.Sum.DataPoints[0];
        firstPoint.StartTimeUnixNano = 10;
        firstPoint.TimeUnixNano = 20;
        if (floatingPoint)
        {
            firstPoint.AsDouble = 1;
        }
        var unchanged = first.Clone();
        unchanged.Sum.DataPoints[0].TimeUnixNano = 40;
        var batches = sameRequest ? new[] { new[] { first, unchanged } } : [[first], [unchanged]];
        var addContext = new AddContext();
        foreach (var batch in batches)
        {
            await context.Repository.AddMetricsAsync(addContext, [.. batch.Select(CreateResourceMetrics)]);
        }

        var changed = first.Clone();
        changed.Sum.DataPoints[0].TimeUnixNano = 80;
        if (floatingPoint)
        {
            changed.Sum.DataPoints[0].AsDouble = 2;
        }
        else
        {
            changed.Sum.DataPoints[0].AsInt = 2;
        }
        using (var reopened = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath))
        {
            await reopened.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(changed)]);
        }
        Assert.Equal(3, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);

        using (var connection = context.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT start_time_unix_nano, end_time_unix_nano, repeat_count FROM telemetry_metric_points ORDER BY point_id;";
            using var reader = command.ExecuteReader();
            var rows = new List<(long Start, long End, long RepeatCount)>();
            while (reader.Read())
            {
                rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
            Assert.Equal([(10L, 40L, 2L), (40L, 80L, 1L)], rows);
        }

        using var readOnly = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath, readOnly: true);
        var resourceKey = CreateResource().GetResourceKey();
        var instrument = await readOnly.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = readOnly.Repository.GetInstrumentLatestEndTime(resourceKey, "test-meter", "test")
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        var values = Assert.Single(instrument.Dimensions).Values;
        Assert.Equal([(10ul, 40ul), (40ul, 80ul)], values.Select(value => (value.StartTimeUnixNano, value.EndTimeUnixNano)));
        Assert.Equal([2ul, 1ul], values.Select(value => value.Count));
        Assert.All(values, value => Assert.Equal(s_queryTestTime, value.Start));
        Assert.All(values, value => Assert.Equal(s_queryTestTime, value.End));
        var cursors = MetricInstrumentDataCache.CreateCursors(instrument, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        var cloned = MetricInstrumentDataCache.Merge(instrument, instrument, cursors, s_queryTestTime);
        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([cloned]);
        var exportedPoints = Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!;
        // The repeated value is exported as two points so that its idle time from 20 to 40 is kept.
        Assert.Equal([(10ul, 20ul), (10ul, 40ul), (10ul, 80ul)],
            exportedPoints.Select(point => (point.StartTimeUnixNano!.Value, point.TimeUnixNano!.Value)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Numeric_OutOfRangeNanosecondTimestamp_RejectsPointBeforeDimensionCreation(bool floatingPoint, bool invalidStart)
    {
        using var context = await CreateRepositoryAsync();
        var metric = CreateSumMetric("test", s_queryTestTime);
        var point = metric.Sum.DataPoints[0];
        if (floatingPoint)
        {
            point.AsDouble = 1;
        }
        if (invalidStart)
        {
            point.StartTimeUnixNano = (ulong)long.MaxValue + 1;
        }
        else
        {
            point.TimeUnixNano = (ulong)long.MaxValue + 1;
        }
        var addContext = new AddContext();
        await context.Repository.AsWriter().AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(0, addContext.SuccessCount);
        Assert.Equal(1, addContext.FailureCount);
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        Assert.Empty(instrument.Dimensions);
    }

    [Fact]
    public async Task GetInstrument_NanosecondRollup_AlignsBucketsAndCursorsToUnixEpoch()
    {
        using var context = await CreateRepositoryAsync();
        var first = CreateSumMetric("test", s_queryTestTime, value: 1, exemplars: [CreateExemplar(s_queryTestTime.AddTicks(1), 1)]);
        first.Sum.DataPoints[0].TimeUnixNano = 800;
        var second = CreateSumMetric("test", s_queryTestTime, value: 2, exemplars: [CreateExemplar(s_queryTestTime.AddTicks(10), 2)]);
        second.Sum.DataPoints[0].TimeUnixNano = 1500;
        var addContext = new AddContext();
        await context.Repository.AsWriter().AddMetricsAsync(addContext, [CreateResourceMetrics(first), CreateResourceMetrics(second)]);
        Assert.Equal(2, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddTicks(20),
            DataPointInterval = TimeSpan.FromTicks(7)
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        var values = Assert.Single(instrument.Dimensions).Values;
        Assert.Equal([(0ul, 800ul), (700ul, 1500ul)],
            values.Select(value => (value.StartTimeUnixNano, value.EndTimeUnixNano)));
        Assert.Equal([1d, 2d], values.Select(value => Assert.Single(value.Exemplars).Value));
        var cursors = MetricInstrumentDataCache.CreateCursors(instrument, TimeSpan.Zero, TimeSpan.FromTicks(7));
        Assert.Equal(s_queryTestTime.AddTicks(7), Assert.Single(cursors).StartTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Numeric_MaximumSignedNanosecondTimestamp_IsQueryableAndExportable(bool rollup)
    {
        using var context = await CreateRepositoryAsync();
        var metric = CreateSumMetric("test", s_queryTestTime, value: 1);
        var point = metric.Sum.DataPoints[0];
        point.StartTimeUnixNano = (ulong)long.MaxValue - 200;
        point.TimeUnixNano = (ulong)long.MaxValue;
        var addContext = new AddContext();
        await context.Repository.AsWriter().AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(1, addContext.SuccessCount);
        Assert.Equal(0, addContext.FailureCount);
        var resourceKey = CreateResource().GetResourceKey();
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = context.Repository.GetInstrumentLatestEndTime(resourceKey, "test-meter", "test"),
            DataPointInterval = rollup ? TimeSpan.FromSeconds(1) : null
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        var value = Assert.Single(Assert.Single(instrument.Dimensions).Values);
        Assert.Equal(rollup ? point.StartTimeUnixNano / 1_000_000_000 * 1_000_000_000 : point.StartTimeUnixNano, value.StartTimeUnixNano);
        Assert.Equal(point.TimeUnixNano, value.EndTimeUnixNano);
        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([instrument]);
        var exportedPoint = Assert.Single(Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!);
        Assert.Equal(point.TimeUnixNano, exportedPoint.TimeUnixNano);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetInstrument_WindowOutsideSupportedTimestampRange_ReturnsNoPoints(bool beforeUnixEpoch)
    {
        using var context = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await context.Repository.AsWriter().AddMetricsAsync(addContext,
            [CreateResourceMetrics(CreateSumMetric("test", s_queryTestTime, value: 1))]);
        Assert.Equal(1, addContext.SuccessCount);
        var afterMaximum = OtlpHelpers.UnixNanoSecondsToDateTime((ulong)long.MaxValue).AddTicks(1);
        var instrument = await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = beforeUnixEpoch ? DateTime.MinValue : afterMaximum,
            EndTime = beforeUnixEpoch ? s_queryTestTime.AddTicks(-1) : DateTime.MaxValue
        }, CancellationToken.None);
        Assert.NotNull(instrument);
        Assert.Empty(Assert.Single(instrument.Dimensions).Values);
    }

    [Fact]
    public async Task GetInstrument_PopulateExemplarAttributesFalse_SkipsAttributes()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(
                metricName: "test",
                startTime: s_queryTestTime.AddMinutes(1),
                value: 1,
                exemplars: [CreateExemplar(s_queryTestTime.AddMinutes(1), 2, [KeyValuePair.Create("key", "value")])]))
        });
        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue,
            PopulateExemplarAttributes = false
        }, cancellationToken: CancellationToken.None);

        var exemplar = Assert.Single(Assert.Single(Assert.Single(instrument!.Dimensions).Values).Exemplars);
        Assert.Empty(exemplar.Attributes);
    }

    [Fact]
    public async Task GetInstrument_WithoutTimeRange_ReturnsNoValues()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric("test", s_queryTestTime.AddMinutes(1)))
        });
        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test"
        }, cancellationToken: CancellationToken.None);

        Assert.Empty(Assert.Single(instrument!.Dimensions).Values);
    }

    [Fact]
    public async Task GetInstrument_StaggeredDimensionChanges_ReturnsDimensionTimelines()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();

        for (var minute = 1; minute <= 3; minute++)
        {
            await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope(name: "test-meter"),
                            Metrics =
                            {
                                CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(minute), value: 10, attributes: [KeyValuePair.Create("dimension", "stable")]),
                                CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(minute), value: 15 + (minute * 5), attributes: [KeyValuePair.Create("dimension", "changing")])
                            }
                        }
                    }
                }
            });
        }

        Assert.Equal(0, addContext.FailureCount);
        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddMinutes(4)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        var dimensions = instrument.Dimensions.ToDictionary(dimension => Assert.Single(dimension.Attributes).Value);
        var stableValue = Assert.IsType<MetricValue<long>>(Assert.Single(dimensions["stable"].Values));
        Assert.Equal(10, stableValue.Value);
        Assert.Collection(
            dimensions["changing"].Values.Cast<MetricValue<long>>(),
            value => Assert.Equal(20, value.Value),
            value => Assert.Equal(25, value.Value),
            value => Assert.Equal(30, value.Value));
    }

    [Fact]
    public async Task GetHistogram_StaggeredDimensionChanges_ReturnsDimensionTimelines()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();

        for (var minute = 1; minute <= 3; minute++)
        {
            await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope(name: "test-meter"),
                            Metrics =
                            {
                                CreateTestHistogramMetric(startTime: s_queryTestTime.AddMinutes(minute), value: 10, dimension: "stable"),
                                CreateTestHistogramMetric(startTime: s_queryTestTime.AddMinutes(minute), value: 15 + (minute * 5), dimension: "changing")
                            }
                        }
                    }
                }
            });
        }

        Assert.Equal(0, addContext.FailureCount);
        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddMinutes(4)
        }, cancellationToken: CancellationToken.None);

        Assert.NotNull(instrument);
        var dimensions = instrument.Dimensions.ToDictionary(dimension => Assert.Single(dimension.Attributes).Value);
        var stableValue = Assert.IsType<HistogramValue>(Assert.Single(dimensions["stable"].Values));
        Assert.Equal(10ul, stableValue.Count);
        Assert.Equal(10ul, stableValue.Values[0]);
        Assert.Collection(
            dimensions["changing"].Values.Cast<HistogramValue>(),
            value =>
            {
                Assert.Equal(20ul, value.Count);
                Assert.Equal(20ul, value.Values[0]);
            },
            value =>
            {
                Assert.Equal(25ul, value.Count);
                Assert.Equal(25ul, value.Values[0]);
            },
            value =>
            {
                Assert.Equal(30ul, value.Count);
                Assert.Equal(30ul, value.Values[0]);
            });

        static Metric CreateTestHistogramMetric(DateTime startTime, int value, string dimension)
        {
            var metric = CreateHistogramMetric("test", startTime);
            var point = Assert.Single(metric.Histogram.DataPoints);
            point.Count = checked((ulong)value);
            point.Sum = value;
            point.BucketCounts.Clear();
            point.BucketCounts.AddRange([checked((ulong)value), 0, 0, 0]);
            point.Attributes.Add(new KeyValue
            {
                Key = "dimension",
                Value = new AnyValue { StringValue = dimension }
            });
            return metric;
        }
    }

    [Fact]
    public async Task GetInstrument_DimensionCursor_ReturnsExtendedLatestPoint()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(
                                metricName: "test",
                                startTime: s_queryTestTime.AddMinutes(1),
                                value: 10,
                                attributes: [KeyValuePair.Create("dimension", "one")],
                                exemplars: [CreateExemplar(s_queryTestTime.AddMinutes(1), 10)])
                        }
                    }
                }
            }
        });

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var initialInstrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddMinutes(1)
        }, cancellationToken: CancellationToken.None);
        var initialDimension = Assert.Single(initialInstrument!.Dimensions);
        var initialValue = Assert.IsType<MetricValue<long>>(Assert.Single(initialDimension.Values));

        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(
                                metricName: "test",
                                startTime: s_queryTestTime.AddMinutes(2),
                                value: 10,
                                attributes: [KeyValuePair.Create("dimension", "one")],
                                exemplars: [CreateExemplar(s_queryTestTime.AddMinutes(2), 20)])
                        }
                    }
                }
            }
        });

        var refreshedInstrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddMinutes(2),
            DimensionCursors =
            [
                new MetricDimensionCursor
                {
                    DimensionId = initialDimension.DimensionId,
                    StartTime = s_queryTestTime.AddMinutes(1.5)
                }
            ]
        }, cancellationToken: CancellationToken.None);

        Assert.Equal(0, addContext.FailureCount);
        var refreshedValue = Assert.IsType<MetricValue<long>>(Assert.Single(Assert.Single(refreshedInstrument!.Dimensions).Values));
        Assert.Equal(initialValue.Start, refreshedValue.Start);
        Assert.Equal(s_queryTestTime.AddMinutes(2), refreshedValue.End);
        Assert.Equal(2ul, refreshedValue.Count);
        Assert.Equal(20, Assert.Single(refreshedValue.Exemplars).Value);
    }

    [Fact]
    public async Task GetInstrument_DataPointInterval_RollsUpNumericValuesAndExemplars()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(
                                metricName: "test",
                                startTime: s_queryTestTime.AddMilliseconds(100),
                                value: 3,
                                exemplars: [CreateExemplar(s_queryTestTime.AddMilliseconds(100), 3)]),
                            CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMilliseconds(200), value: 2),
                            CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMilliseconds(800), value: 1)
                        }
                    }
                }
            }
        });

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddSeconds(1),
            DataPointInterval = TimeSpan.FromSeconds(1)
        }, cancellationToken: CancellationToken.None);

        Assert.Equal(0, addContext.FailureCount);
        var values = Assert.Single(instrument!.Dimensions).Values;
        Assert.Equal([3L, 1L], values.Cast<MetricValue<long>>().Select(value => value.Value));
        Assert.All(values, value => Assert.Equal(s_queryTestTime, value.Start));
        var exemplar = Assert.Single(values.SelectMany(value => value.Exemplars));
        Assert.Equal(3, exemplar.Value);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_CumulativeCounterKeepsRateAndLatestTotal()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        // All of the exports are in one rollup. The app restarts three times, and passes its old total after the second one.
        long[] totals = [100, 110, 5, 50, 3, 130, 140, 2, 4, 6];
        var metric = new Metric
        {
            Name = "test",
            Unit = "widget",
            Sum = new Sum
            {
                AggregationTemporality = AggregationTemporality.Cumulative,
                IsMonotonic = true,
                DataPoints =
                {
                    totals.Select((total, index) => new NumberDataPoint
                    {
                        AsInt = total,
                        StartTimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime),
                        TimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(index + 1))
                    })
                }
            }
        };

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { metric } } }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddSeconds(20),
            DataPointInterval = TimeSpan.FromMinutes(1)
        }, CancellationToken.None);

        // The first total and the totals on both sides of each restart are needed for a rate. The latest is the current total.
        var dimension = Assert.Single(instrument!.Dimensions);
        Assert.Equal(
            [(140L, 7), (6L, 10)],
            dimension.Values.Cast<MetricValue<long>>().Select(value => (value.Value, (int)(value.End - s_queryTestTime).TotalSeconds)));

        var calculator = new ChartDataCalculator(pointCount: 1, duration: TimeSpan.FromSeconds(20));
        var end = new DateTimeOffset(s_queryTestTime.AddSeconds(20), TimeSpan.Zero);
        Assert.Equal(6, calculator.FindLatestLevel(instrument.Dimensions, end));
        var (_, rates) = calculator.CalculateCounterSeries(instrument.Dimensions, end, OtlpAggregationTemporality.Cumulative, cumulativeTotals: []);
        // The increases are 10, 5 + 45, 3 + 137, and 2 + 4 over the 9 seconds between the first and last exports.
        Assert.Equal(206 / 9d, Assert.Single(rates.OfType<double>()), precision: 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetInstrumentAsync_LateCumulativeExport_IsNotARestart(bool reopen)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        // The export at 3s arrives after the one at 4s, which is then repeated.
        foreach (var (second, total) in new[] { (1, 100), (2, 110), (4, 130), (3, 120), (5, 130), (6, 150) })
        {
            if (reopen)
            {
                using var writer = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(context.Database.DatabasePath);
                await AddTotalAsync(writer.Repository, second, total);
            }
            else
            {
                await AddTotalAsync(context.Repository, second, total);
            }
        }

        var stored = await GetTotalsAsync(context.Repository, endSecond: 10, dataPointInterval: null);
        Assert.Equal([(100L, 1), (110L, 2), (130L, 5), (120L, 3), (150L, 6)], GetValuesAndEnds(stored));

        var rollup = await GetTotalsAsync(context.Repository, endSecond: 10, dataPointInterval: TimeSpan.FromMinutes(1));
        Assert.Equal([(150L, 6)], GetValuesAndEnds(rollup));
        var value = Assert.Single(Assert.Single(rollup.Dimensions).Values);
        Assert.Equal(new MetricIncrease(50, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(1))), value.Increase);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(100)]
    [InlineData(40)]
    public async Task GetInstrumentAsync_CounterStartsAfterPreviousExport_IncreaseIsNewTotal(int totalAfterRestart)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddTotalAsync(context.Repository, second: 20, 100, startSecond: 0);
        await AddTotalAsync(context.Repository, second: 40, totalAfterRestart, startSecond: 25);
        await AddTotalAsync(context.Repository, second: 41, totalAfterRestart + 10, startSecond: 25);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 50, dataPointInterval: null);

        Assert.Equal([(100L, 20), (totalAfterRestart, 40), (totalAfterRestart + 10, 41)], GetValuesAndEnds(instrument));
        Assert.Equal(
            [
                null,
                new MetricIncrease(totalAfterRestart, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(25))),
                new MetricIncrease(10, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(40)))
            ],
            Assert.Single(instrument.Dimensions).Values.Select(value => value.Increase));
    }

    [Fact]
    public async Task GetInstrumentAsync_IdleCounter_HasNoRateAfterItsLastIncrease()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddTotalAsync(context.Repository, second: 5, 10, startSecond: 0);
        for (var second = 10; second <= 40; second += 5)
        {
            await AddTotalAsync(context.Repository, second, 30, startSecond: 0);
        }

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 40, dataPointInterval: null);

        var calculator = new ChartDataCalculator(pointCount: 4, duration: TimeSpan.FromSeconds(40));
        var end = new DateTimeOffset(s_queryTestTime.AddSeconds(40), TimeSpan.Zero);
        var (_, rates) = calculator.CalculateCounterSeries(instrument.Dimensions, end, OtlpAggregationTemporality.Cumulative, cumulativeTotals: []);
        // The increase of 20 was in the 5 seconds before the first export of 30.
        Assert.Equal([4d, 0d, 0d, 0d], rates.OfType<double>());
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_IncreaseIncludesMixedTypesAndExportsAtTheSameTime()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddTotalAsync(context.Repository, second: 1, 100);
        await AddTotalAsync(context.Repository, second: 2, 110.5);
        await AddTotalAsync(context.Repository, second: 2, 120);
        await AddTotalAsync(context.Repository, second: 3, 5);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 10, dataPointInterval: TimeSpan.FromMinutes(1));

        // Only one of the rollup's values has the increase, so it's counted once.
        Assert.Equal([(120L, 2), (5L, 3)], GetValuesAndEnds(instrument));
        Assert.Equal(
            [null, new MetricIncrease(10.5 + 9.5 + 5, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(1)))],
            Assert.Single(instrument.Dimensions).Values.Select(value => value.Increase));
    }

    [Theory]
    // The latest increase in the spike's rollup lasts until after a pause.
    [InlineData(1, 10, new[] { 9.1, 9.2, 20 }, new[] { 100d, 200, 201 })]
    [InlineData(2, 30, new[] { 27.2, 28.2, 29.2, 149.2, 150.2 }, new[] { 10d, 11, 511, 512, 513 })]
    // Without a pause, the latest increase still ends after the rollup and a chart interval.
    [InlineData(2, 10, new[] { 7.5, 8.5, 9.5, 10.5, 11.5 }, new[] { 1d, 2, 502, 503, 504 })]
    // The app restarts after the spike.
    [InlineData(2, 10, new[] { 8.1, 8.2, 8.3, 25 }, new[] { 100d, 300, 5, 6 })]
    public async Task GetInstrumentAsync_Rollup_IncreaseEndsAfterRollup_RatesMatchAllPoints(int rollupSeconds, int chartIntervalSeconds, double[] seconds, double[] totals)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        foreach (var (second, total) in seconds.Zip(totals))
        {
            await AddTotalAsync(context.Repository, second, total);
        }

        var pointCount = (int)Math.Ceiling(seconds[^1] / chartIntervalSeconds);
        var duration = TimeSpan.FromSeconds(pointCount * chartIntervalSeconds);
        var expected = await GetRatesAsync(dataPointInterval: null);
        var actual = await GetRatesAsync(TimeSpan.FromSeconds(rollupSeconds));

        Assert.Equal(expected.Length, actual.Length);
        Assert.All(expected.Zip(actual), rates => Assert.Equal(rates.First, rates.Second, precision: 6));

        async Task<double[]> GetRatesAsync(TimeSpan? dataPointInterval)
        {
            var instrument = await GetTotalsAsync(context.Repository, (int)duration.TotalSeconds, dataPointInterval);
            var end = new DateTimeOffset(s_queryTestTime + duration, TimeSpan.Zero);
            var (_, rates) = new ChartDataCalculator(pointCount, duration).CalculateCounterSeries(
                instrument.Dimensions, end, OtlpAggregationTemporality.Cumulative, cumulativeTotals: []);
            return [.. rates.OfType<double>()];
        }
    }

    [Theory]
    [InlineData(200, 100)]
    // The first total has no increase, but the time it was repeated for counts.
    [InlineData(100, 0)]
    public async Task GetInstrumentAsync_Rollup_IncreaseEndsAfterRollup_KeepsEarlierIncreaseSeparate(int secondTotal, int expectedEarlierIncrease)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddTotalAsync(context.Repository, second: 9.1, 100);
        await AddTotalAsync(context.Repository, second: 9.2, secondTotal);
        await AddTotalAsync(context.Repository, second: 20, secondTotal + 1);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 20, dataPointInterval: TimeSpan.FromSeconds(1));

        var value = MetricValueBase.Clone(Assert.Single(instrument.Dimensions).Values[^1]);
        Assert.Equal(new MetricIncrease(1, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(9.2))), value.Increase);
        Assert.Equal(new MetricIncrease(expectedEarlierIncrease, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(9.1))), value.EarlierIncrease);
    }

    [Fact]
    public async Task GetInstrumentAsync_Rollup_IncreaseEndsAfterRollup_KeepsIncreaseBetweenExportsAtTheSameTime()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddTotalAsync(context.Repository, second: 9.2, 100);
        await AddTotalAsync(context.Repository, second: 9.2, 110);
        await AddTotalAsync(context.Repository, second: 20, 111);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 20, dataPointInterval: TimeSpan.FromSeconds(1));

        // The increase of 10 has no duration, so it would be lost if it was separate.
        var value = Assert.Single(instrument.Dimensions).Values[^1];
        Assert.Equal(new MetricIncrease(11, DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(9.2))), value.Increase);
        Assert.Null(value.EarlierIncrease);
    }

    [Theory]
    [InlineData(AggregationTemporality.Delta, 10, 10)]
    // The start is unknown, or after the end.
    [InlineData(AggregationTemporality.Delta, 0, 20)]
    [InlineData(AggregationTemporality.Delta, 25, 20)]
    // Another total already covers the time before it.
    [InlineData(AggregationTemporality.Cumulative, 10, 20)]
    public async Task AddMetrics_LateExport_OnlyDeltaKeepsItsStart(AggregationTemporality temporality, int startSecond, int expectedStartSecond)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        await AddAsync(value: 1, startSecond: 5, endSecond: 10);
        await AddAsync(value: 3, startSecond: 20, endSecond: 30);
        await AddAsync(value: 2, startSecond, endSecond: 20);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 30, dataPointInterval: null);

        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([instrument]);
        var points = Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!;
        var late = Assert.Single(points, point => point.TimeUnixNano == GetTime(20));
        Assert.Equal(GetTime(expectedStartSecond), late.StartTimeUnixNano);

        static ulong GetTime(int second) => DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(second));

        async Task AddAsync(int value, int startSecond, int endSecond)
        {
            var metric = CreateSumMetric("test", s_queryTestTime, value: value);
            metric.Sum.AggregationTemporality = temporality;
            metric.Sum.DataPoints[0].StartTimeUnixNano = GetTime(startSecond);
            metric.Sum.DataPoints[0].TimeUnixNano = GetTime(endSecond);
            var addContext = new AddContext();
            await context.Repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
            Assert.Equal(1, addContext.SuccessCount);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task GetInstrumentAsync_GaugeWithoutStartTime_HasNoValueBeforeFirstExport(int? intervalSeconds)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        for (var second = 3; second <= 5; second++)
        {
            var metric = new Metric
            {
                Name = "test",
                Gauge = new Gauge
                {
                    DataPoints = { new NumberDataPoint { AsInt = 7, TimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(second)) } }
                }
            };
            await context.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);
        }

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 5, intervalSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

        var values = Enumerable.Range(1, 5).Select(second =>
        {
            var end = new DateTimeOffset(s_queryTestTime.AddSeconds(second), TimeSpan.Zero);
            return ChartDataCalculator.TryCalculatePoint(instrument.Dimensions, end.AddSeconds(-1), end, out var value) ? value : (double?)null;
        });
        Assert.Equal([null, null, 7, 7, 7], values);
    }

    [Theory]
    // The total drops at 30s, and the app restarts at 50s.
    [InlineData(true, new[] { 0, 0, 20, 20, 20, 20, 50, 50 })]
    // A level can go down without a reset, so only the app restarting at 50s is one.
    [InlineData(false, new[] { 0, 0, 0, 0, 0, 0, 50, 50 })]
    public async Task Export_CumulativeTotals_KeepStartUntilReset(bool isMonotonic, int[] expectedStartSeconds)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        // The totals at 35s, 45s and 55s arrive after later ones.
        var totals = new[] { (0, 10, 100), (0, 20, 120), (0, 30, 50), (0, 40, 60), (0, 35, 55), (50, 60, 200), (0, 45, 70), (50, 55, 190) };
        foreach (var (start, end, total) in totals)
        {
            var metric = CreateSumMetric("test", s_queryTestTime.AddSeconds(end), value: total);
            metric.Sum.IsMonotonic = isMonotonic;
            metric.Sum.DataPoints[0].StartTimeUnixNano = GetTime(start);
            await context.Repository.AddMetricsAsync(new AddContext(), [CreateResourceMetrics(metric)]);
        }

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 60, dataPointInterval: null);

        var exported = TelemetryExportService.ConvertMetricsToOtlpJson([instrument]);
        var points = Assert.Single(Assert.Single(Assert.Single(exported.ResourceMetrics!).ScopeMetrics!).Metrics!).Sum!.DataPoints!;
        var expectedPoints = new[] { (10, 100L), (20, 120L), (30, 50L), (35, 55L), (40, 60L), (45, 70L), (55, 190L), (60, 200L) }
            .Zip(expectedStartSeconds, (point, start) => (GetTime(start), GetTime(point.Item1), point.Item2));
        Assert.Equal(expectedPoints, points.OrderBy(point => point.TimeUnixNano)
            .Select(point => (point.StartTimeUnixNano!.Value, point.TimeUnixNano!.Value, point.AsInt!.Value)));

        static ulong GetTime(int second) => DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(second));
    }

    [Fact]
    public async Task AddMetrics_LateExportsReachRetentionLimit_LatestTotalIsKept()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(maxMetricsCount: 2);
        await AddTotalAsync(context.Repository, second: 10, 100);
        for (var second = 1; second <= 3; second++)
        {
            await AddTotalAsync(context.Repository, second, second);
        }
        await AddTotalAsync(context.Repository, second: 11, 100);

        var instrument = await GetTotalsAsync(context.Repository, endSecond: 20, dataPointInterval: null);

        Assert.Equal([(3L, 3), (100L, 11)], GetValuesAndEnds(instrument));
    }

    [Fact]
    public async Task RepeatedLevelPastRange_FirstExportedAfterRange_IsNotCurrentLevel()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        for (var second = 1; second <= 44; second++)
        {
            await AddTotalAsync(context.Repository, second, 3);
        }
        // First exported at 50s and then every second. The average time between exports would put the first one at 45.5s.
        for (var second = 50; second <= 60; second++)
        {
            await AddTotalAsync(context.Repository, second, 80);
        }

        var request = CreateTotalsRequest(endSecond: 46, dataPointInterval: TimeSpan.FromSeconds(1));
        var instrument = await context.Repository.GetInstrumentAsync(request, CancellationToken.None);

        var calculator = new ChartDataCalculator(pointCount: 46, duration: TimeSpan.FromSeconds(46));
        Assert.Equal(3, calculator.FindLatestLevel(instrument!.Dimensions, new DateTimeOffset(request.EndTime!.Value, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(5, 3)]
    // Increases end after their rollup, because exports are every second.
    [InlineData(0, 2.5)]
    [InlineData(5, 2.5)]
    public async Task GetInstrumentAsync_RefreshAfterEachExport_MatchesFullRead(int refreshLookbackSeconds, double intervalSeconds)
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        OtlpInstrumentData? cached = null;
        int[] totals = [10, 20, 20, 20, 20, 5, 7, 30, 40, 40, 40, 40, 40, 50, 3];
        for (var second = 1; second <= totals.Length; second++)
        {
            await AddTotalAsync(context.Repository, second, totals[second - 1]);

            var full = await GetTotalsAsync(context.Repository, second, interval);
            if (cached is null)
            {
                cached = full;
                continue;
            }

            var cursors = MetricInstrumentDataCache.CreateCursors(cached, TimeSpan.FromSeconds(refreshLookbackSeconds), interval);
            var refreshed = await context.Repository.GetInstrumentAsync(CreateTotalsRequest(second, interval, cursors), CancellationToken.None);
            cached = MetricInstrumentDataCache.Merge(cached, refreshed!, cursors, s_queryTestTime);
            Assert.Equal(GetValues(full), GetValues(cached));
        }

        static List<(long, DateTime, DateTime, DateTime, ulong, MetricIncrease?, MetricIncrease?)> GetValues(OtlpInstrumentData instrument) =>
            [.. Assert.Single(instrument.Dimensions).Values.Cast<MetricValue<long>>()
                .Select(value => (value.Value, value.Start, value.FirstEnd, value.End, value.Count, value.Increase, value.EarlierIncrease))];
    }

    [Fact]
    public async Task GetInstrumentAsync_RefreshReplicasWithSameAttributes_MatchesFullRead()
    {
        using var context = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        // The second replica is behind, so reading it from the first replica's cursor would miss its next exports.
        await AddReplicaTotalsAsync("replica1", valuePerSecond: 100, 1, 2, 3, 4, 5);
        await AddReplicaTotalsAsync("replica2", valuePerSecond: 1, 1, 2, 3);
        var cached = await GetReplicaTotalsAsync(cursors: []);
        var cursors = MetricInstrumentDataCache.CreateCursors(cached, refreshLookback: TimeSpan.Zero, dataPointInterval: TimeSpan.FromSeconds(1));
        await AddReplicaTotalsAsync("replica1", valuePerSecond: 100, 6);
        await AddReplicaTotalsAsync("replica2", valuePerSecond: 1, 4, 5, 6);

        var full = await GetReplicaTotalsAsync(cursors: []);
        var refreshed = await GetReplicaTotalsAsync(cursors);
        var merged = MetricInstrumentDataCache.Merge(cached, refreshed, cursors, s_queryTestTime);

        // The first two totals are in the same second, because a stored total starts at the previous export.
        Assert.Equal([[200, 300, 400, 500, 600], [2, 3, 4, 5, 6]], full.Dimensions.Select(GetTotals));
        Assert.Equal(full.Dimensions.Select(GetTotals), merged.Dimensions.Select(GetTotals));

        static long[] GetTotals(DimensionScope dimension) => [.. dimension.Values.Cast<MetricValue<long>>().Select(value => value.Value)];

        async Task AddReplicaTotalsAsync(string instanceId, int valuePerSecond, params int[] seconds)
        {
            foreach (var second in seconds)
            {
                var metrics = CreateResourceMetrics(CreateSumMetric("test", s_queryTestTime.AddSeconds(second), [KeyValuePair.Create("region", "east")], value: second * valuePerSecond));
                metrics.Resource = CreateResource(instanceId: instanceId);
                var addContext = new AddContext();
                await context.Repository.AddMetricsAsync(addContext, [metrics]);
                Assert.Equal(1, addContext.SuccessCount);
            }
        }

        async Task<OtlpInstrumentData> GetReplicaTotalsAsync(IReadOnlyList<MetricDimensionCursor> cursors) =>
            (await context.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                // No instance ID reads all replicas.
                ResourceKey = new ResourceKey("TestService", InstanceId: null),
                MeterName = "test-meter",
                InstrumentName = "test",
                StartTime = s_queryTestTime,
                EndTime = s_queryTestTime.AddSeconds(10),
                DataPointInterval = TimeSpan.FromSeconds(1),
                DimensionCursors = cursors
            }, CancellationToken.None))!;
    }

    private static async Task AddTotalAsync(SqliteTelemetryRepository repository, double second, double total, double? startSecond = null)
    {
        var metric = CreateSumMetric("test", s_queryTestTime.AddSeconds(second));
        var point = metric.Sum.DataPoints[0];
        point.StartTimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(startSecond ?? second));
        if (double.IsInteger(total))
        {
            point.AsInt = (long)total;
        }
        else
        {
            point.AsDouble = total;
        }

        var addContext = new AddContext();
        await repository.AddMetricsAsync(addContext, [CreateResourceMetrics(metric)]);
        Assert.Equal(1, addContext.SuccessCount);
    }

    private static async Task<OtlpInstrumentData> GetTotalsAsync(SqliteTelemetryRepository repository, int endSecond, TimeSpan? dataPointInterval)
    {
        var instrument = await repository.GetInstrumentAsync(CreateTotalsRequest(endSecond, dataPointInterval), CancellationToken.None);
        Assert.NotNull(instrument);
        return instrument;
    }

    private static GetInstrumentRequest CreateTotalsRequest(int endSecond, TimeSpan? dataPointInterval, IReadOnlyList<MetricDimensionCursor>? cursors = null) => new()
    {
        ResourceKey = CreateResource().GetResourceKey(),
        MeterName = "test-meter",
        InstrumentName = "test",
        StartTime = s_queryTestTime,
        EndTime = s_queryTestTime.AddSeconds(endSecond),
        DataPointInterval = dataPointInterval,
        DimensionCursors = cursors ?? []
    };

    private static List<(long Value, int EndSecond)> GetValuesAndEnds(OtlpInstrumentData instrument) =>
        [.. Assert.Single(instrument.Dimensions).Values.Cast<MetricValue<long>>().Select(value => (value.Value, (int)(value.End - s_queryTestTime).TotalSeconds))];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetInstrumentAsync_Rollup_LevelKeepsLargestAndLatestNumbers(bool upDownCounter)
    {
        using var repositoryContext = await CreateRepositoryAsync();
        // One export spikes to 80, with exports of 3 before it and for a minute after it.
        var points = Enumerable.Range(1, 70).Select(seconds => new NumberDataPoint
        {
            AsInt = seconds == 11 ? 80 : 3,
            StartTimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime),
            TimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime.AddSeconds(seconds)),
            Exemplars = { CreateExemplar(s_queryTestTime.AddSeconds(seconds), seconds) }
        }).ToList();
        var metric = new Metric { Name = "test", Unit = "widget" };
        if (upDownCounter)
        {
            metric.Sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = false, DataPoints = { points } };
        }
        else
        {
            metric.Gauge = new Gauge { DataPoints = { points } };
        }

        var addContext = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(name: "test-meter"), Metrics = { metric } } }
            }
        });
        Assert.Equal(0, addContext.FailureCount);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddSeconds(70),
            DataPointInterval = TimeSpan.FromSeconds(5),
            IncludeExemplars = true
        }, CancellationToken.None);

        // The spike ends when it was exported, instead of lasting as long as the repeated value that follows it.
        var dimension = Assert.Single(instrument!.Dimensions);
        Assert.Equal(
            [(3L, 10), (80L, 11), (3L, 70)],
            dimension.Values.Cast<MetricValue<long>>().Select(value => (value.Value, (int)(value.End - s_queryTestTime).TotalSeconds)));
        Assert.Equal(70, dimension.Values.Sum(value => value.Exemplars.Count));

        var calculator = new ChartDataCalculator(pointCount: 7, duration: TimeSpan.FromSeconds(70));
        var end = new DateTimeOffset(s_queryTestTime.AddSeconds(70), TimeSpan.Zero);
        Assert.Equal(3, calculator.FindLatestLevel(instrument.Dimensions, end));
    }

    [Fact]
    public async Task GetInstrument_IncrementalRollup_RecomputesCompleteLatestBucket()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        await AddMetric(s_queryTestTime.AddSeconds(1), 5);
        await AddMetric(s_queryTestTime.AddSeconds(5), 5);
        await AddMetric(s_queryTestTime.AddSeconds(10), 3);
        await AddMetric(s_queryTestTime.AddMinutes(2), 3);

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var initialInstrument = await GetInstrumentAsync([]);
        var initialValues = GetValues(initialInstrument);
        var cursors = MetricInstrumentDataCache.CreateCursors(initialInstrument, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        var cursor = Assert.Single(cursors);

        Assert.Equal(0, addContext.FailureCount);
        Assert.Equal([5L, 3L], initialValues.Select(value => value.Value));
        Assert.Equal(s_queryTestTime, cursor.StartTime);

        var refreshedInstrument = await GetInstrumentAsync(cursors);
        Assert.Equal(initialValues, GetValues(refreshedInstrument));

        static List<(long Value, ulong Count, DateTime Start, DateTime End)> GetValues(OtlpInstrumentData instrument) =>
            [.. Assert.Single(instrument.Dimensions).Values.Cast<MetricValue<long>>().Select(value => (value.Value, value.Count, value.Start, value.End))];

        async Task AddMetric(DateTime startTime, int value)
        {
            await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
            {
                new ResourceMetrics
                {
                    Resource = CreateResource(),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope(name: "test-meter"),
                            Metrics = { CreateSumMetric(metricName: "test", startTime: startTime, value: value) }
                        }
                    }
                }
            });
        }

        async Task<OtlpInstrumentData> GetInstrumentAsync(IReadOnlyList<MetricDimensionCursor> dimensionCursors)
        {
            return (await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
            {
                ResourceKey = resource.ResourceKey,
                MeterName = "test-meter",
                InstrumentName = "test",
                StartTime = s_queryTestTime,
                EndTime = s_queryTestTime.AddMinutes(2),
                DataPointInterval = TimeSpan.FromMinutes(1),
                DimensionCursors = dimensionCursors
            }, cancellationToken: CancellationToken.None))!;
        }
    }

    [Fact]
    public async Task GetHistogram_DataPointInterval_ReturnsLatestCoherentSnapshot()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var addContext = new AddContext();
        var metrics = new List<Metric>();
        for (var pointIndex = 1; pointIndex <= 3; pointIndex++)
        {
            var metric = CreateHistogramMetric("test", s_queryTestTime.AddMilliseconds(pointIndex * 100));
            var point = Assert.Single(metric.Histogram.DataPoints);
            point.Count = checked((ulong)pointIndex);
            point.Sum = pointIndex * 10;
            point.BucketCounts.Clear();
            point.BucketCounts.AddRange(pointIndex switch
            {
                1 => [1, 0, 0, 0],
                2 => [1, 1, 0, 0],
                _ => [1, 1, 1, 0]
            });
            if (pointIndex == 2)
            {
                point.Exemplars.Add(CreateExemplar(s_queryTestTime.AddMilliseconds(200), 20));
            }
            metrics.Add(metric);
        }
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics = { metrics }
                    }
                }
            }
        });

        var resource = Assert.Single(repositoryContext.Repository.GetResources());
        var instrument = await repositoryContext.Repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resource.ResourceKey,
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = s_queryTestTime,
            EndTime = s_queryTestTime.AddMinutes(1),
            DataPointInterval = TimeSpan.FromMinutes(1)
        }, cancellationToken: CancellationToken.None);

        Assert.Equal(0, addContext.FailureCount);
        var value = Assert.IsType<HistogramValue>(Assert.Single(Assert.Single(instrument!.Dimensions).Values));
        Assert.Equal(3ul, value.Count);
        Assert.Equal(30, value.Sum);
        Assert.Equal([1ul, 1ul, 1ul, 0ul], value.Values);
        Assert.Equal(20, Assert.Single(value.Exemplars).Value);
    }

    [Fact]
    public async Task AddMetrics_LargeHistogramAndDimensionAttributeBatchesRoundTrip()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        var histogram = CreateHistogramMetric(metricName: "histogram", startTime: s_queryTestTime.AddMinutes(1));
        var histogramPoint = histogram.Histogram.DataPoints[0];
        histogramPoint.ExplicitBounds.Clear();
        histogramPoint.BucketCounts.Clear();
        for (var index = 0; index < 200; index++)
        {
            histogramPoint.ExplicitBounds.Add(index + 1);
            histogramPoint.BucketCounts.Add(1);
        }
        histogramPoint.BucketCounts.Add(1);

        var firstDimensionAttributes = Enumerable.Range(0, 128)
            .Select(index => KeyValuePair.Create($"key-{index}", $"first-{index}"))
            .ToArray();
        var secondDimensionAttributes = Enumerable.Range(0, 128)
            .Select(index => KeyValuePair.Create($"key-{index}", $"second-{index}"))
            .ToArray();
        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            histogram,
                            CreateSumMetric(metricName: "sum", startTime: s_queryTestTime.AddMinutes(1), attributes: firstDimensionAttributes),
                            CreateSumMetric(metricName: "sum", startTime: s_queryTestTime.AddMinutes(1), attributes: secondDimensionAttributes)
                        }
                    }
                }
            }
        });

        Assert.Equal(3, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);

        var resourceKey = CreateResource().GetResourceKey();
        var histogramInstrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = "test-meter",
            InstrumentName = "histogram",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        var histogramValue = Assert.IsType<HistogramValue>(Assert.Single(Assert.Single(histogramInstrument!.Dimensions).Values));
        Assert.Equal(Enumerable.Repeat<ulong>(1, 201), histogramValue.Values);
        Assert.Equal(Enumerable.Range(1, 200).Select(value => (double)value), histogramValue.ExplicitBounds);

        var sumInstrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = "test-meter",
            InstrumentName = "sum",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.Collection(
            sumInstrument!.Dimensions,
            dimension =>
            {
                Assert.Equal(firstDimensionAttributes.OrderBy(attribute => attribute.Key), dimension.Attributes);
                Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value);
            },
            dimension =>
            {
                Assert.Equal(secondDimensionAttributes.OrderBy(attribute => attribute.Key), dimension.Attributes);
                Assert.Equal(1, Assert.IsType<MetricValue<long>>(Assert.Single(dimension.Values)).Value);
            });
    }

    [Fact]
    public async Task AddMetrics_DeduplicatesExemplars()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(
                metricName: "test",
                startTime: s_queryTestTime.AddMinutes(1),
                value: 1,
                exemplars: [CreateExemplar(s_queryTestTime.AddMinutes(1), 2, [KeyValuePair.Create("first", "value")])]))
        });
        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(
                metricName: "test",
                startTime: s_queryTestTime.AddMinutes(2),
                value: 1,
                exemplars:
                [
                    CreateExemplar(s_queryTestTime.AddMinutes(1), 2, [KeyValuePair.Create("first", "value")]),
                    CreateExemplar(s_queryTestTime.AddMinutes(2), 3, [KeyValuePair.Create("second", "value")])
                ]))
        });

        Assert.Equal(1, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);

        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        var value = Assert.IsType<MetricValue<long>>(Assert.Single(Assert.Single(instrument!.Dimensions).Values));
        Assert.Collection(value.Exemplars,
            exemplar => Assert.Equal("first", Assert.Single(exemplar.Attributes).Key),
            exemplar => Assert.Equal("second", Assert.Single(exemplar.Attributes).Key));
    }

    [Fact]
    public async Task AddMetrics_UpdateOnlyBatch_ExtendsExistingPoint()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(1), value: 1))
        });
        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            new ResourceMetrics
            {
                Resource = CreateResource(),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(2), value: 1),
                            CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(3), value: 1),
                            CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(4), value: 1)
                        }
                    }
                }
            }
        });

        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        var value = Assert.IsType<MetricValue<long>>(Assert.Single(Assert.Single(instrument!.Dimensions).Values));
        Assert.Equal(4UL, value.Count);
        Assert.Equal(s_queryTestTime.AddMinutes(4), value.End);
    }

    [Fact]
    public async Task AddMetrics_Capacity_TrimsOnlyOverflowingDimensions()
    {
        using var repositoryContext = await CreateRepositoryAsync(maxMetricsCount: 3);
        var repository = Assert.IsType<SqliteTelemetryRepository>(repositoryContext.Repository);
        static ResourceMetrics CreatePoint(string dimension, int value)
        {
            var metric = CreateSumMetric(
                metricName: "test",
                startTime: s_queryTestTime.AddMinutes(value),
                value: value,
                attributes: [KeyValuePair.Create("dimension", dimension)],
                exemplars: [CreateExemplar(s_queryTestTime.AddMinutes(value), value, [KeyValuePair.Create("key", "value")])]);
            metric.Sum.DataPoints[0].StartTimeUnixNano = DateTimeToUnixNanoseconds(s_queryTestTime);

            return CreateResourceMetrics(metric);
        }

        var context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            CreatePoint("first", 1),
            CreatePoint("first", 2),
            CreatePoint("first", 3),
            CreatePoint("second", 1)
        });
        Assert.Equal(4, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);

        context = new AddContext();
        await repository.AsWriter().AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            CreatePoint("first", 4),
            CreatePoint("first", 4),
            CreatePoint("first", 5),
            CreatePoint("second", 2)
        });
        Assert.Equal(4, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);

        var instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.Collection(instrument!.Dimensions,
            dimension =>
            {
                Assert.Equal("first", Assert.Single(dimension.Attributes).Value);
                Assert.Equal([3L, 4L, 5L], dimension.Values.Select(value => Assert.IsType<MetricValue<long>>(value).Value));
                foreach (var value in dimension.Values)
                {
                    Assert.Equal("key", Assert.Single(Assert.Single(value.Exemplars).Attributes).Key);
                }
            },
            dimension =>
            {
                Assert.Equal("second", Assert.Single(dimension.Attributes).Value);
                Assert.Equal([1L, 2L], dimension.Values.Select(value => Assert.IsType<MetricValue<long>>(value).Value));
            });

        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreatePoint("first", 6)
        });
        instrument = await repository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = CreateResource().GetResourceKey(),
            MeterName = "test-meter",
            InstrumentName = "test",
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue
        }, cancellationToken: CancellationToken.None);
        Assert.Equal([4L, 5L, 6L], instrument!.Dimensions[0].Values.Select(value => Assert.IsType<MetricValue<long>>(value).Value));
    }

    [Fact]
    public async Task ClearMetrics_InvalidatesMetricIngestionCache()
    {
        using var repositoryContext = await CreateRepositoryAsync();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(1), value: 1))
        });

        await repositoryContext.Repository.AsWriter().ClearMetricsAsync();

        var context = new AddContext();
        await repositoryContext.Repository.AsWriter().AddMetricsAsync(context, new RepeatedField<ResourceMetrics>
        {
            CreateResourceMetrics(CreateSumMetric(metricName: "test", startTime: s_queryTestTime.AddMinutes(2), value: 2))
        });

        Assert.Equal(1, context.SuccessCount);
        Assert.Equal(0, context.FailureCount);
        Assert.Single(repositoryContext.Repository.GetInstrumentSummaries(CreateResource().GetResourceKey()));
    }

    private static ResourceMetrics CreateResourceMetrics(Metric metric) => new()
    {
        Resource = CreateResource(),
        ScopeMetrics =
        {
            new ScopeMetrics
            {
                Scope = CreateScope(name: "test-meter"),
                Metrics = { metric }
            }
        }
    };
}
