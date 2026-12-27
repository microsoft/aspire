// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Components;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Tests.Shared.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class ChartDataCalculatorTests
{
    private static readonly DateTimeOffset s_startTime = new(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private static OtlpContext CreateContext() =>
        new() { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };

    // Identity function for time conversion — tests use UTC directly.
    private static DateTimeOffset ToLocal(DateTimeOffset dt) => dt;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddExemplars_SubTickTimestamps_PreserveDistinctSamplesAndDeduplicateRetries(bool histogram)
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        var sampleTime = s_startTime.UtcDateTime;
        var first = TelemetryTestHelpers.CreateExemplar(sampleTime, 1);
        first.TimeUnixNano += 10;
        var second = first.Clone();
        second.TimeUnixNano += 10;
        if (histogram)
        {
            var point = HistogramTestHelpers.CreatePoint(sampleTime, sampleTime.AddSeconds(1), [3, 0], [100]);
            point.Exemplars.AddRange([first, second, first.Clone()]);
            dimension.AddHistogramValue(point, OtlpAggregationTemporality.Cumulative, context);
            dimension.AddHistogramValue(point, OtlpAggregationTemporality.Cumulative, context);
            var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(5));
            var data = calculator.CalculateHistogramValues([dimension], s_startTime, time => time.ToOffset(TimeSpan.FromHours(2)), "ms");
            Assert.Equal([first.TimeUnixNano, second.TimeUnixNano], data.Exemplars.Select(exemplar => exemplar.TimeUnixNano));
            Assert.All(data.Exemplars, exemplar =>
            {
                Assert.Equal(s_startTime, exemplar.Start);
                Assert.Equal(TimeSpan.Zero, exemplar.Start.Offset);
            });
        }
        else
        {
            var point = new NumberDataPoint
            {
                StartTimeUnixNano = first.TimeUnixNano - 10,
                TimeUnixNano = first.TimeUnixNano + 1_000_000_000,
                AsInt = 1
            };
            point.Exemplars.AddRange([first, second, first.Clone()]);
            dimension.AddPointValue(point, context);
            dimension.AddPointValue(point, context);
        }
        var value = Assert.Single(dimension.Values);
        Assert.Equal([first.TimeUnixNano, second.TimeUnixNano], value.Exemplars.Select(exemplar => exemplar.TimeUnixNano));
        Assert.All(value.Exemplars, exemplar => Assert.Equal(sampleTime, exemplar.Start));
    }

    [Fact]
    public void CalcOffset_ReturnsCorrectOffset()
    {
        var now = s_startTime;
        var duration = TimeSpan.FromSeconds(10);

        Assert.Equal(now, ChartDataCalculator.CalcOffset(0, now, duration));
        Assert.Equal(now.Subtract(TimeSpan.FromSeconds(10)), ChartDataCalculator.CalcOffset(1, now, duration));
        Assert.Equal(now.Subtract(TimeSpan.FromSeconds(30)), ChartDataCalculator.CalcOffset(3, now, duration));
        Assert.Equal(now.Add(TimeSpan.FromSeconds(10)), ChartDataCalculator.CalcOffset(-1, now, duration));
    }

    [Theory]
    [InlineData(50, 10.0)]
    [InlineData(90, 50.0)]
    [InlineData(99, 100.0)]
    public void CalculatePercentile_ReturnsExpectedBucket(int percentile, double expected)
    {
        // Buckets: [0, 10) = 50 items, [10, 50) = 40 items, [50, 100) = 10 items
        ulong[] counts = [50, 40, 10];
        double[] bounds = [10.0, 50.0, 100.0];

        var result = ChartDataCalculator.CalculatePercentile(percentile, counts, bounds);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void CalculatePercentile_AllInOneBucket_ReturnsThatBound()
    {
        ulong[] counts = [0, 0, 100];
        double[] bounds = [10.0, 50.0, 100.0];

        Assert.Equal(100.0, ChartDataCalculator.CalculatePercentile(50, counts, bounds));
        Assert.Equal(100.0, ChartDataCalculator.CalculatePercentile(99, counts, bounds));
    }

    [Fact]
    public void CalculatePercentile_InvalidPercentile_Throws()
    {
        ulong[] counts = [10];
        double[] bounds = [1.0];

        Assert.Throws<ArgumentOutOfRangeException>(() => ChartDataCalculator.CalculatePercentile(-1, counts, bounds));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChartDataCalculator.CalculatePercentile(101, counts, bounds));
    }

    [Fact]
    public void CalculatePercentile_OverflowBucket_ReturnsLastBound()
    {
        // Most data is in the overflow (+Inf) bucket beyond the last explicit bound.
        // counts has explicitBounds.Length + 1 entries; the last entry is the overflow bucket.
        ulong[] counts = [0, 0, 5, 95];
        double[] bounds = [10.0, 50.0, 100.0];

        // P50 is in the overflow bucket — best estimate is the last finite bound.
        Assert.Equal(100.0, ChartDataCalculator.CalculatePercentile(50, counts, bounds));
        Assert.Equal(100.0, ChartDataCalculator.CalculatePercentile(99, counts, bounds));
    }

    [Fact]
    public void CalculatePercentile_ZeroTotalCount_ReturnsNull()
    {
        ulong[] counts = [0, 0, 0];
        double[] bounds = [10.0, 50.0];

        Assert.Null(ChartDataCalculator.CalculatePercentile(50, counts, bounds));
    }

    [Fact]
    public void TryCalculatePoint_MetricInRange_ReturnsValue()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        var start = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2025, 6, 15, 12, 0, 10, TimeSpan.Zero);

        // Add a metric value with timestamps within [start, end].
        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 42,
            StartTimeUnixNano = ToNanos(start),
            TimeUnixNano = ToNanos(end)
        }, context);

        var result = ChartDataCalculator.TryCalculatePoint([dimension], start, end, out var pointValue);

        Assert.True(result);
        Assert.Equal(42, pointValue);
    }

    [Fact]
    public void TryCalculatePoint_MetricOutOfRange_ReturnsFalse()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        var metricStart = new DateTimeOffset(2025, 6, 15, 11, 0, 0, TimeSpan.Zero);
        var metricEnd = new DateTimeOffset(2025, 6, 15, 11, 0, 10, TimeSpan.Zero);

        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 42,
            StartTimeUnixNano = ToNanos(metricStart),
            TimeUnixNano = ToNanos(metricEnd)
        }, context);

        // Query a time range that doesn't overlap the metric.
        var queryStart = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var queryEnd = new DateTimeOffset(2025, 6, 15, 12, 0, 10, TimeSpan.Zero);

        var result = ChartDataCalculator.TryCalculatePoint([dimension], queryStart, queryEnd, out var pointValue);

        Assert.False(result);
        Assert.Equal(0, pointValue);
    }

    [Fact]
    public void TryCalculatePoint_MultipleDimensions_SumsValues()
    {
        var context = CreateContext();
        var dim1 = new DimensionScope(capacity: 100, []);
        var dim2 = new DimensionScope(capacity: 100, []);
        var start = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2025, 6, 15, 12, 0, 10, TimeSpan.Zero);

        dim1.AddPointValue(new NumberDataPoint
        {
            AsInt = 10,
            StartTimeUnixNano = ToNanos(start),
            TimeUnixNano = ToNanos(end)
        }, context);

        dim2.AddPointValue(new NumberDataPoint
        {
            AsInt = 20,
            StartTimeUnixNano = ToNanos(start),
            TimeUnixNano = ToNanos(end)
        }, context);

        var result = ChartDataCalculator.TryCalculatePoint([dim1, dim2], start, end, out var pointValue);

        Assert.True(result);
        Assert.Equal(30, pointValue);
    }

    [Fact]
    public void TryCalculatePoint_StaggeredDimensionChanges_SumsCurrentValues()
    {
        var context = CreateContext();
        var stableDimension = new DimensionScope(capacity: 100, []);
        var changingDimension = new DimensionScope(capacity: 100, []);
        var start = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);

        for (var minute = 1; minute <= 3; minute++)
        {
            stableDimension.AddPointValue(new NumberDataPoint
            {
                AsInt = 10,
                StartTimeUnixNano = ToNanos(start),
                TimeUnixNano = ToNanos(start.AddMinutes(minute))
            }, context);
            changingDimension.AddPointValue(new NumberDataPoint
            {
                AsInt = 15 + (minute * 5),
                StartTimeUnixNano = ToNanos(start),
                TimeUnixNano = ToNanos(start.AddMinutes(minute))
            }, context);
        }

        var result = ChartDataCalculator.TryCalculatePoint(
            [stableDimension, changingDimension],
            start.AddMinutes(3).AddSeconds(-1),
            start.AddMinutes(3),
            out var pointValue);

        Assert.True(result);
        Assert.Equal(40, pointValue);
    }

    [Fact]
    public void TryCalculatePoint_MultipleMetricsInDimension_TakesMax()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        var start = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2025, 6, 15, 12, 0, 10, TimeSpan.Zero);

        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 5,
            StartTimeUnixNano = ToNanos(start),
            TimeUnixNano = ToNanos(start.AddSeconds(5))
        }, context);

        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 15,
            StartTimeUnixNano = ToNanos(start.AddSeconds(5)),
            TimeUnixNano = ToNanos(end)
        }, context);

        var result = ChartDataCalculator.TryCalculatePoint([dimension], start, end, out var pointValue);

        Assert.True(result);
        Assert.Equal(15, pointValue);
    }

    [Fact]
    public void FindLatestLevel_UsesLatestValueOfEachReportingSeries()
    {
        // Integer and double values are rolled up separately, so the last value in the list isn't always the latest.
        var changedType = CreateLevels((80, -20, -4, 16), (3d, -20, -1, 3), (70, -20, -10, 1));
        var stopped = CreateLevels((5, -290, -100, 190));
        // Exports every 60 seconds, so its last one being 40 seconds ago doesn't mean it stopped.
        var infrequent = CreateLevels((7, -280, -40, 4));

        Assert.Equal(10, FindLatestLevel(changedType, stopped, infrequent));
    }

    [Theory]
    // Exported once, after the end of the range.
    [InlineData(1, 3d)]
    // Repeated every second since before the end of the range.
    [InlineData(10, 80d)]
    public void FindLatestLevel_ValueEndsAfterRange_IsUsedWhenExportedInRange(int exportCount, double expected)
    {
        Assert.Equal(expected, FindLatestLevel(CreateLevels((3, -10, -5, 5), (80, -5, 5, exportCount))));
    }

    [Fact]
    public void FindLatestLevel_RepeatedPastRange_DoesNotMakeOtherSeriesLookStopped()
    {
        var repeated = CreateLevels((4, -60, 600, 660));
        var ended = CreateLevels((6, -60, 0, 60));

        Assert.Equal(10, FindLatestLevel(repeated, ended));
    }

    [Fact]
    public void FindLatestLevel_ValuesOutsideRange_ReturnsNull()
    {
        Assert.Null(FindLatestLevel(CreateLevels((1, -400, -300, 100), (2, 1, 2, 1))));
    }

    private static double? FindLatestLevel(params DimensionScope[] dimensions)
        => new ChartDataCalculator(pointCount: 30, duration: TimeSpan.FromMinutes(5)).FindLatestLevel([.. dimensions], s_startTime);

    // Start and end are in seconds from the end of the range.
    private static DimensionScope CreateLevels(params (object Value, int Start, int End, int ExportCount)[] levels)
    {
        var dimension = new DimensionScope(capacity: 100, []);
        foreach (var (value, startSeconds, endSeconds, exportCount) in levels)
        {
            var start = s_startTime.AddSeconds(startSeconds).UtcDateTime;
            var end = s_startTime.AddSeconds(endSeconds).UtcDateTime;
            MetricValueBase level = value is int integer ? new MetricValue<long>(integer, start, end) : new MetricValue<double>((double)value, start, end);
            level.Count = (ulong)exportCount;
            dimension.Values.Add(level);
        }
        return dimension;
    }

    [Fact]
    public void CalculateChartValues_ProducesCorrectStructure()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);

        // Add a metric covering the entire time range so at least one bucket has data.
        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 100,
            StartTimeUnixNano = 0,
            TimeUnixNano = long.MaxValue
        }, context);

        var calculator = new ChartDataCalculator(pointCount: 30, duration: TimeSpan.FromMinutes(5));
        var data = calculator.CalculateChartValues([dimension], s_startTime, ToLocal, "Bytes");

        // 30 points + 2 extra = 32 x-values
        Assert.Equal(32, data.XValues.Count);
        Assert.Single(data.Traces);

        var trace = data.Traces[0];
        Assert.Equal("Bytes", trace.Name);
        Assert.Equal(32, trace.Values.Count);
        Assert.Equal(32, trace.DiffValues.Count);

        // Non-histogram charts produce no exemplars.
        Assert.Empty(data.Exemplars);
    }

    [Fact]
    public void CalculateChartValues_XValuesInChronologicalOrder()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 1,
            StartTimeUnixNano = 0,
            TimeUnixNano = long.MaxValue
        }, context);

        var calculator = new ChartDataCalculator(pointCount: 10, duration: TimeSpan.FromSeconds(100));
        var data = calculator.CalculateChartValues([dimension], s_startTime, ToLocal, "Count");

        for (var i = 1; i < data.XValues.Count; i++)
        {
            Assert.True(data.XValues[i] > data.XValues[i - 1],
                $"xValues[{i}] ({data.XValues[i]}) should be after xValues[{i - 1}] ({data.XValues[i - 1]})");
        }
    }

    [Fact]
    public void CalculateCounterIncreaseValues_DimensionMissingFromInterval_NotTreatedAsReset()
    {
        var context = CreateContext();
        var frequentDimension = new DimensionScope(capacity: 100, []);
        var stoppedDimension = new DimensionScope(capacity: 100, []);
        var processStart = s_startTime.AddSeconds(-60);

        // Cumulative totals. The second dimension stops reporting, so it has no value in the latest intervals.
        // Summing the totals first would give 1502, 1503, 1003, 1003: a drop that looks like a reset.
        foreach (var (secondsBeforeEnd, value) in new[] { (35, 1000), (25, 1001), (15, 1002), (5, 1003) })
        {
            frequentDimension.AddPointValue(new NumberDataPoint
            {
                AsInt = value,
                StartTimeUnixNano = ToNanos(processStart),
                TimeUnixNano = ToNanos(s_startTime.AddSeconds(-secondsBeforeEnd))
            }, context);
        }
        foreach (var (secondsBeforeEnd, value) in new[] { (35, 500), (25, 501) })
        {
            stoppedDimension.AddPointValue(new NumberDataPoint
            {
                AsInt = value,
                StartTimeUnixNano = ToNanos(processStart),
                TimeUnixNano = ToNanos(s_startTime.AddSeconds(-secondsBeforeEnd))
            }, context);
        }

        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(30));
        var increases = calculator.CalculateCounterIncreaseValues([frequentDimension, stoppedDimension], s_startTime, OtlpAggregationTemporality.Cumulative);

        Assert.Equal([null, 1, 1, 0, null], increases);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(60)]
    public void CalculateCounterSeries_CumulativeExportInterval_DoesNotChangeRate(int exportSeconds)
    {
        // The latest export is 3 seconds before the end, so it covers only part of the newest interval (-10s to 0s).
        var exports = Enumerable.Range(0, 240 / exportSeconds)
            .Select(i => -3 - i * exportSeconds)
            .Reverse()
            .Select(seconds => (seconds, 1000 + seconds * 2));

        var rates = CalculateCumulativeRates(pointCount: 6, exports);

        Assert.Equal([2, 2, 2, 2, 2, 2, 2, null], rates);
    }

    [Fact]
    public void CalculateCounterSeries_CumulativeIncreaseAfterIdle_IsNotSpreadOverIdleTime()
    {
        // Exports with the same total are merged. The increase of 30 was between -25s and -15s.
        var rates = CalculateCumulativeRates(pointCount: 6,
            [(-65, 100), (-55, 100), (-45, 100), (-35, 100), (-25, 100), (-15, 130), (-5, 130)]);

        Assert.Equal([0, 0, 0, 0, 1.5, 1.5, 0, null], rates);
    }

    [Fact]
    public void CalculateCounterSeries_CumulativeReset_UsesNewTotalAsIncrease()
    {
        // The rate is 1 from -25s to -15s, then 2 until -5s.
        var rates = CalculateCumulativeRates(pointCount: 3, [(-25, 100), (-15, 110), (-5, 20)]);

        Assert.Equal([null, 1, 1.5, 2, null], rates);
    }

    [Fact]
    public void CalculateCounterSeries_SingleCumulativeExport_HasNoRate()
    {
        var rates = CalculateCumulativeRates(pointCount: 3, [(-5, 100)]);

        Assert.Equal([null, null, null, null, null], rates);
    }

    private static List<double?> CalculateCumulativeRates(int pointCount, IEnumerable<(int Seconds, int Total)> exports)
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 1000, []);
        foreach (var (seconds, total) in exports)
        {
            dimension.AddPointValue(new NumberDataPoint
            {
                AsInt = total,
                StartTimeUnixNano = ToNanos(s_startTime.AddSeconds(seconds - 10)),
                TimeUnixNano = ToNanos(s_startTime.AddSeconds(seconds))
            }, context);
        }

        var calculator = new ChartDataCalculator(pointCount, duration: TimeSpan.FromSeconds(pointCount * 10));
        var (_, rates) = calculator.CalculateCounterSeries([dimension], s_startTime, OtlpAggregationTemporality.Cumulative, cumulativeTotals: []);

        // Spreading an increase over intervals leaves rounding errors.
        return [.. rates.Select(rate => rate is { } value ? Math.Round(value, 6) : (double?)null)];
    }

    [Fact]
    public void CalculateCounterIncreaseValues_DeltaExportsInSameInterval_AreSummed()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);

        // Two exports in the newest interval (-10s to 0s), and one in the interval before it.
        foreach (var (start, end, value) in new[] { (-25, -15, 3), (-9, -6, 4), (-6, -2, 6) })
        {
            dimension.AddPointValue(new NumberDataPoint
            {
                AsInt = value,
                StartTimeUnixNano = ToNanos(s_startTime.AddSeconds(start)),
                TimeUnixNano = ToNanos(s_startTime.AddSeconds(end))
            }, context);
        }

        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(30));
        var increases = calculator.CalculateCounterIncreaseValues([dimension], s_startTime, OtlpAggregationTemporality.Delta);

        Assert.Equal([null, null, 3, 10, null], increases);
    }

    [Fact]
    public void CalculateCounterIncreaseValues_DeltaValueWithCount_CountsEachExport()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);

        // An older dashboard stored exports with the same value as one value with a count.
        foreach (var end in new[] { -25, -15, -5 })
        {
            dimension.AddPointValue(new NumberDataPoint
            {
                AsInt = 5,
                StartTimeUnixNano = ToNanos(s_startTime.AddSeconds(end - 10)),
                TimeUnixNano = ToNanos(s_startTime.AddSeconds(end))
            }, context);
        }
        Assert.Single(dimension.Values);

        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(30));
        var increases = calculator.CalculateCounterIncreaseValues([dimension], s_startTime, OtlpAggregationTemporality.Delta);

        Assert.Equal(15, increases.Sum());

        // Refreshing a chart clones its values through the instrument cache, which must keep the count.
        var cached = CreateInstrumentData([dimension], OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta);
        var merged = MetricInstrumentDataCache.Merge(cached, cached, [], s_startTime.AddHours(-1).UtcDateTime);
        Assert.Equal(15, calculator.CalculateCounterIncreaseValues(merged.Dimensions, s_startTime, OtlpAggregationTemporality.Delta).Sum());
    }

    [Fact]
    public void TryCalculatePoints_IntegerAndDoubleRollupsWithEndsOutOfOrder_FindBothRows()
    {
        // Values are ordered by start. An instrument's integer and double values are rolled up separately, so a later
        // row can end before an earlier one.
        var dimension = new DimensionScope(capacity: 100, []);
        var start = s_startTime.UtcDateTime;
        dimension.Values.Add(new MetricValue<long>(10, start, start.AddSeconds(11)));
        dimension.Values.Add(new MetricValue<double>(5, start.AddSeconds(1), start.AddSeconds(9)));
        var bucketStart = s_startTime.AddSeconds(10);
        var bucketEnd = s_startTime.AddSeconds(20);

        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint([dimension], bucketStart, bucketEnd, out var delta));
        Assert.Equal(10, delta);
        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], bucketStart, bucketEnd, out var level));
        Assert.Equal(10, level);
    }

    [Fact]
    public void TryCalculatePoint_NegativeLevel_IsPreserved()
    {
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = -5,
            StartTimeUnixNano = ToNanos(s_startTime.AddSeconds(-5)),
            TimeUnixNano = ToNanos(s_startTime.AddSeconds(-5))
        }, CreateContext());

        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime.AddSeconds(-10), s_startTime, out var value));
        Assert.Equal(-5, value);
    }

    [Fact]
    public void TryCalculateDeltaPoint_EndJustPastBoundary_IsInTheNextInterval()
    {
        // The end is 50ns past the boundary. Truncated to 100ns ticks it would be on the boundary, in the earlier interval,
        // while the rollup query grouped it into the later one.
        var dimension = new DimensionScope(capacity: 100, []);
        var boundaryUnixNano = ToNanos(s_startTime);
        dimension.Values.Add(new MetricValue<long>(4, boundaryUnixNano - 1_000, boundaryUnixNano + 50));

        Assert.False(ChartDataCalculator.TryCalculateDeltaPoint([dimension], s_startTime.AddSeconds(-10), s_startTime, out _));
        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint([dimension], s_startTime, s_startTime.AddSeconds(10), out var value));
        Assert.Equal(4, value);
    }

    [Fact]
    public void TryCalculatePoint_StartJustPastIntervalEnd_IsNotInTheInterval()
    {
        var dimension = new DimensionScope(capacity: 100, []);
        var endUnixNano = ToNanos(s_startTime);
        dimension.Values.Add(new MetricValue<long>(4, endUnixNano + 50, endUnixNano + 1_000));

        Assert.False(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime.AddSeconds(-10), s_startTime, out _));
        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime, s_startTime.AddSeconds(10), out var value));
        Assert.Equal(4, value);
    }

    [Fact]
    public void TryCalculateDeltaPoint_SumOverflows_StaysFinite()
    {
        // Each value is finite, but their sum isn't. A rollup that SQLite summed can also already be infinite.
        var dimension = new DimensionScope(capacity: 100, []);
        var start = s_startTime.UtcDateTime;
        dimension.Values.Add(new MetricValue<double>(double.MaxValue, start, start.AddSeconds(1)));
        dimension.Values.Add(new MetricValue<double>(double.MaxValue, start.AddSeconds(1), start.AddSeconds(2)));
        dimension.Values.Add(new MetricValue<double>(double.PositiveInfinity, start.AddSeconds(2), start.AddSeconds(3)));
        dimension.Values.Add(new MetricValue<double>(double.MinValue, start.AddSeconds(3), start.AddSeconds(4)));

        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint([dimension], s_startTime, s_startTime.AddSeconds(10), out var value));
        Assert.Equal(double.MaxValue, value);
    }

    [Fact]
    public void TryCalculatePoint_DimensionSumOverflows_StaysFinite()
    {
        var dim1 = new DimensionScope(capacity: 100, []);
        var dim2 = new DimensionScope(capacity: 100, []);
        var start = s_startTime.UtcDateTime;
        dim1.Values.Add(new MetricValue<double>(double.MinValue, start, start.AddSeconds(1)));
        dim2.Values.Add(new MetricValue<double>(double.MinValue, start, start.AddSeconds(1)));

        Assert.True(ChartDataCalculator.TryCalculatePoint([dim1, dim2], s_startTime, s_startTime.AddSeconds(10), out var value));
        Assert.Equal(double.MinValue, value);
    }

    [Theory]
    [InlineData(double.MaxValue, double.MaxValue, double.MinValue)]
    [InlineData(double.MinValue, double.MaxValue, double.MaxValue)]
    [InlineData(double.MaxValue, double.MinValue, double.MaxValue)]
    public void TryCalculatePoint_LargeOpposingDimensions_TotalDoesNotDependOnOrder(double first, double second, double third)
    {
        var start = s_startTime.UtcDateTime;
        var dimensions = new[] { first, second, third }.Select(value =>
        {
            var dimension = new DimensionScope(capacity: 100, []);
            dimension.Values.Add(new MetricValue<double>(value, start, start.AddSeconds(1)));
            return dimension;
        }).ToList();

        Assert.True(ChartDataCalculator.TryCalculatePoint(dimensions, s_startTime, s_startTime.AddSeconds(10), out var level));
        Assert.Equal(double.MaxValue, level);
    }

    [Theory]
    [InlineData(double.MaxValue, double.MaxValue, double.MinValue)]
    [InlineData(double.MinValue, double.MaxValue, double.MaxValue)]
    public void TryCalculateDeltaPoint_LargeOpposingValues_TotalDoesNotDependOnOrder(double first, double second, double third)
    {
        var dimension = new DimensionScope(capacity: 100, []);
        var start = s_startTime.UtcDateTime;
        dimension.Values.Add(new MetricValue<double>(first, start, start.AddSeconds(1)));
        dimension.Values.Add(new MetricValue<double>(second, start.AddSeconds(1), start.AddSeconds(2)));
        dimension.Values.Add(new MetricValue<double>(third, start.AddSeconds(2), start.AddSeconds(3)));

        Assert.True(ChartDataCalculator.TryCalculateDeltaPoint([dimension], s_startTime, s_startTime.AddSeconds(10), out var delta));
        Assert.Equal(double.MaxValue, delta);
    }

    [Fact]
    public void CalculateCounterIncreases_DifferenceOverflows_StaysFinite()
    {
        var increases = ChartDataCalculator.CalculateCounterIncreases([double.MinValue, double.MaxValue], OtlpAggregationTemporality.Cumulative);

        Assert.Equal([null, double.MaxValue], increases);
    }

    [Fact]
    public void CalculateCounterIncreaseValues_DimensionTotalOverflows_StaysFinite()
    {
        var calculator = new ChartDataCalculator(pointCount: 2, duration: TimeSpan.FromSeconds(20));
        var dimensions = new List<DimensionScope>();
        for (var i = 0; i < 2; i++)
        {
            var dimension = new DimensionScope(capacity: 100, []);
            var start = s_startTime.UtcDateTime;
            dimension.Values.Add(new MetricValue<double>(0, start.AddSeconds(-25), start.AddSeconds(-25)));
            dimension.Values.Add(new MetricValue<double>(double.MaxValue, start.AddSeconds(-5), start.AddSeconds(-5)));
            dimensions.Add(dimension);
        }

        var increases = calculator.CalculateCounterIncreaseValues(dimensions, s_startTime, OtlpAggregationTemporality.Cumulative);

        // Each dimension increases by the largest finite value in the third interval, and their total overflows.
        Assert.Equal([null, null, double.MaxValue, null], increases);
    }

    [Fact]
    public void CalculateCounterIncreaseValues_NoDimensions_AllNullValues()
    {
        var calculator = new ChartDataCalculator(pointCount: 3, duration: TimeSpan.FromSeconds(30));

        var increases = calculator.CalculateCounterIncreaseValues([], s_startTime, OtlpAggregationTemporality.Cumulative);

        Assert.Equal([null, null, null, null, null], increases);
    }

    [Fact]
    public void CalculateChartValues_NoDimensions_AllNullValues()
    {
        var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(50));
        var data = calculator.CalculateChartValues([], s_startTime, ToLocal, "Count");

        Assert.Equal(7, data.XValues.Count); // 5 + 2
        Assert.All(data.Traces[0].Values, v => Assert.Null(v));
    }

    [Fact]
    public void CalculateHistogramValues_ProducesThreePercentileTraces()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);

        // Add a histogram value that covers the time range.
        var histogramPoint = new HistogramDataPoint
        {
            StartTimeUnixNano = 0,
            TimeUnixNano = (ulong)s_startTime.AddSeconds(1).ToUnixTimeMilliseconds() * 1_000_000,
            Count = 100,
            Sum = 500.0,
        };
        histogramPoint.ExplicitBounds.AddRange([10.0, 50.0, 100.0]);
        histogramPoint.BucketCounts.AddRange([50UL, 40UL, 10UL, 0UL]);

        dimension.AddHistogramValue(histogramPoint, OtlpAggregationTemporality.Cumulative, context);

        var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(50));
        var data = calculator.CalculateHistogramValues([dimension], s_startTime, ToLocal, "ms");

        Assert.Equal(3, data.Traces.Count);
        Assert.Equal(50, data.Traces[0].Percentile);
        Assert.Equal(90, data.Traces[1].Percentile);
        Assert.Equal(99, data.Traces[2].Percentile);
        Assert.Equal("P50 ms", data.Traces[0].Name);
        Assert.Equal("P90 ms", data.Traces[1].Name);
        Assert.Equal("P99 ms", data.Traces[2].Name);

        // Each trace should have 7 values (5 + 2 extra points).
        Assert.All(data.Traces, t => Assert.Equal(7, t.Values.Count));
        Assert.All(data.Traces, t => Assert.Equal(7, t.DiffValues.Count));
    }

    [Fact]
    public void CalculateHistogramValues_NoDimensions_AllNullValuesAndDifferences()
    {
        var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(10));
        var data = calculator.CalculateHistogramValues([], s_startTime, ToLocal, "ms");

        Assert.False(data.HasIncompatibleHistogramBounds);
        Assert.Equal(3, data.Traces.Count);
        Assert.All(data.Traces, trace =>
        {
            Assert.Equal([null, null, null, null, null, null, null], trace.Values);
            Assert.Equal(trace.Values, trace.DiffValues);
        });
    }

    [Theory]
    [InlineData(OtlpAggregationTemporality.Cumulative, false)]
    [InlineData(OtlpAggregationTemporality.Cumulative, true)]
    [InlineData(OtlpAggregationTemporality.Delta, false)]
    [InlineData(OtlpAggregationTemporality.Delta, true)]
    public void CalculateHistogramValues_StackedDifferences_PreservesMissingIntervals(OtlpAggregationTemporality temporality, bool sameBucket)
    {
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime.AddMilliseconds(-500);
        dimension.AddHistogramValue(
            HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), sameBucket ? [100, 0, 0, 0] : [50, 40, 10, 0], [10, 50, 100]),
            temporality, CreateContext());
        var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(10));
        var data = calculator.CalculateHistogramValues([dimension], s_startTime, ToLocal, "ms");

        Assert.False(data.HasIncompatibleHistogramBounds);
        Assert.Collection(data.Traces,
            trace => AssertTrace(trace, percentile: 50, value: 10, difference: 10),
            trace => AssertTrace(trace, percentile: 90, value: sameBucket ? 10 : 50, difference: sameBucket ? 0 : 40),
            trace => AssertTrace(trace, percentile: 99, value: sameBucket ? 10 : 100, difference: sameBucket ? 0 : 50));

        void AssertTrace(ChartTrace trace, int percentile, double value, double difference)
        {
            var hasLastValue = temporality == OtlpAggregationTemporality.Cumulative;
            Assert.Equal(percentile, trace.Percentile);
            Assert.Equal([null, null, null, null, null, value, hasLastValue ? value : null], trace.Values);
            Assert.Equal([null, null, null, null, null, difference, hasLastValue ? difference : null], trace.DiffValues);
        }
    }

    [Fact]
    public void TryCalculateHistogramPoints_StaggeredDimensionChanges_CombinesObservationDeltas()
    {
        var context = CreateContext();
        var stableDimension = new DimensionScope(capacity: 100, []);
        var changingDimension = new DimensionScope(capacity: 100, []);
        var start = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);

        for (var minute = 1; minute <= 3; minute++)
        {
            stableDimension.AddHistogramValue(CreateHistogramPoint(start, minute, 10, [10, 0, 0]), OtlpAggregationTemporality.Cumulative, context);
            changingDimension.AddHistogramValue(CreateHistogramPoint(start, minute, checked((ulong)(15 + (minute * 5))), [0, 0, checked((ulong)(15 + (minute * 5)))]), OtlpAggregationTemporality.Cumulative, context);
        }

        var traces = new Dictionary<int, ChartTrace>
        {
            [25] = new ChartTrace { Name = "P25", Percentile = 25 }
        };
        var exemplars = new List<ChartExemplar>();

        var firstResult = ChartDataCalculator.TryCalculateHistogramPoints(
            [stableDimension, changingDimension],
            start,
            start,
            traces,
            exemplars,
            out _);
        var secondResult = ChartDataCalculator.TryCalculateHistogramPoints(
            [stableDimension, changingDimension],
            start.AddMinutes(1),
            start.AddMinutes(1),
            traces,
            exemplars,
            out _);

        Assert.True(firstResult);
        Assert.True(secondResult);
        Assert.Equal([10, 100], traces[25].Values);

        static HistogramDataPoint CreateHistogramPoint(DateTimeOffset start, int minute, ulong count, ulong[] bucketCounts)
        {
            var point = new HistogramDataPoint
            {
                StartTimeUnixNano = ToNanos(start),
                TimeUnixNano = ToNanos(start.AddMinutes(minute)),
                Count = count,
                Sum = count
            };
            point.ExplicitBounds.AddRange([10, 100]);
            point.BucketCounts.AddRange(bucketCounts);
            return point;
        }
    }

    [Fact]
    public void CalculateHistogramValues_XValuesInChronologicalOrder()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);

        var histogramPoint = new HistogramDataPoint
        {
            StartTimeUnixNano = 0,
            TimeUnixNano = (ulong)s_startTime.AddSeconds(1).ToUnixTimeMilliseconds() * 1_000_000,
            Count = 10,
            Sum = 100.0,
        };
        histogramPoint.ExplicitBounds.AddRange([50.0]);
        histogramPoint.BucketCounts.AddRange([5UL, 5UL]);

        dimension.AddHistogramValue(histogramPoint, OtlpAggregationTemporality.Cumulative, context);

        var calculator = new ChartDataCalculator(pointCount: 10, duration: TimeSpan.FromSeconds(100));
        var data = calculator.CalculateHistogramValues([dimension], s_startTime, ToLocal, "ms");

        for (var i = 1; i < data.XValues.Count; i++)
        {
            Assert.True(data.XValues[i] > data.XValues[i - 1],
                $"xValues[{i}] ({data.XValues[i]}) should be after xValues[{i - 1}] ({data.XValues[i - 1]})");
        }
    }

    [Fact]
    public void HistogramBuckets_DifferentLayouts_MergesOnlyAtSharedBoundaries()
    {
        ulong[]? counts = [1, 5, 0];
        double[]? bounds = [10, 100];
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, [1, 2, 2, 0], [10, 50, 100], []));

        Assert.NotNull(bounds);
        Assert.NotNull(counts);
        Assert.Equal([10d, 100d], bounds);
        Assert.Equal([2ul, 9ul, 0ul], counts);
    }

    [Fact]
    public void HistogramBuckets_DifferentLayouts_PreservesOverflowCounts()
    {
        ulong[]? counts = [1, 2, 3];
        double[]? bounds = [10, 100];
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, [4, 5, 6, 7], [10, 50, 100], []));

        Assert.NotNull(bounds);
        Assert.NotNull(counts);
        Assert.Equal([10d, 100d], bounds);
        Assert.Equal([5ul, 13ul, 10ul], counts);
    }

    [Fact]
    public void HistogramBuckets_FirstContribution_SubtractsPreviousCountsWithoutChangingSource()
    {
        ulong[] incoming = [3, 5, 7];
        ulong[] previous = [1, 2, 3];
        ulong[]? counts = null;
        double[]? bounds = null;
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, incoming, [10, 100], previous));

        Assert.NotNull(counts);
        Assert.Equal([2ul, 3ul, 4ul], counts);
        Assert.Equal([3ul, 5ul, 7ul], incoming);
        Assert.Equal([1ul, 2ul, 3ul], previous);
    }

    [Fact]
    public void HistogramBuckets_CommonBoundsAreSubsetOfIncoming_ReusesIncomingBounds()
    {
        ulong[]? counts = [1, 2, 3, 4];
        double[]? bounds = [10, 50, 100];
        double[] incomingBounds = [10, 100];
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, [5, 6, 7], incomingBounds, []));

        Assert.Same(incomingBounds, bounds);
        Assert.NotNull(counts);
        Assert.Equal([6ul, 11ul, 11ul], counts);
    }

    [Fact]
    public void HistogramBuckets_PartiallySharedBounds_CombinesCumulativeDifferences()
    {
        ulong[]? counts = [1, 2, 3, 4];
        double[]? bounds = [10, 50, 100];
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, [5, 6, 7, 8], [10, 75, 100], [1, 2, 3, 4]));

        Assert.NotNull(bounds);
        Assert.NotNull(counts);
        Assert.Equal([10d, 100d], bounds);
        Assert.Equal([5ul, 13ul, 8ul], counts);
    }

    [Fact]
    public void HistogramBuckets_NoSharedBounds_CombinesIntoOverflowBucket()
    {
        ulong[]? counts = [1, 2];
        double[]? bounds = [10];
        Assert.True(HistogramBuckets.Add(ref counts, ref bounds, [3, 4], [20], []));

        Assert.NotNull(bounds);
        Assert.NotNull(counts);
        Assert.Empty(bounds);
        Assert.Equal([10ul], counts);
    }

    [Fact]
    public void HistogramBuckets_UnchangedDifferentLayout_DoesNotReduceAccumulatorBounds()
    {
        ulong[] originalCounts = [1, 2, 3];
        double[] originalBounds = [10, 100];
        ulong[]? counts = originalCounts;
        double[]? bounds = originalBounds;
        Assert.False(HistogramBuckets.Add(ref counts, ref bounds, [4, 5, 6], [20, 200], [4, 5, 6]));

        Assert.Same(originalCounts, counts);
        Assert.Same(originalBounds, bounds);
        Assert.Equal([1ul, 2ul, 3ul], originalCounts);
    }

    [Theory]
    [InlineData(OtlpAggregationTemporality.Cumulative)]
    [InlineData(OtlpAggregationTemporality.Delta)]
    public void CalculateHistogramValues_EqualBucketLengthsWithDifferentBounds_UsesSharedBounds(OtlpAggregationTemporality temporality)
    {
        var first = new DimensionScope(100, []);
        var second = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime.AddSeconds(-1);
        first.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [10, 0, 0], [10, 100]),
            temporality, CreateContext());
        second.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [0, 10, 0], [50, 100]),
            temporality, CreateContext());

        var calculator = new ChartDataCalculator(5, TimeSpan.FromSeconds(10));
        var data = calculator.CalculateHistogramValues([first, second], s_startTime, ToLocal, "ms");
        Assert.False(data.HasIncompatibleHistogramBounds);
        Assert.All(data.Traces, trace => Assert.All(trace.Values.OfType<double>(), value => Assert.Equal(100, value)));
        Assert.All(data.Traces, trace => Assert.Contains(100d, trace.Values));
        Assert.False(calculator.CalculateChartValues([first, second], s_startTime, ToLocal, "Count").HasIncompatibleHistogramBounds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddHistogramValue_InvalidPoint_RejectsBeforeExtendingSnapshot(bool nonFiniteSum)
    {
        var context = CreateContext();
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime;
        var valid = HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [10, 0], [100]);
        dimension.AddHistogramValue(valid, OtlpAggregationTemporality.Cumulative, context);
        var previous = Assert.IsType<HistogramValue>(Assert.Single(dimension.Values));
        var invalid = nonFiniteSum
            ? HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(200), [10, 0], [100])
            : HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(200), [1], []);
        if (nonFiniteSum)
        {
            invalid.Sum = double.NaN;
        }

        var exception = Assert.Throws<InvalidOperationException>(
            () => dimension.AddHistogramValue(invalid, OtlpAggregationTemporality.Cumulative, context));

        Assert.Equal(nonFiniteSum
            ? "Histogram data point sum must be finite."
            : "Histogram data point has bucket counts without any explicit bounds.", exception.Message);
        Assert.Same(previous, Assert.Single(dimension.Values));
        Assert.Equal(time.AddMilliseconds(100), previous.End);
        Assert.Equal(10UL, previous.Count);
        valid.TimeUnixNano = ToNanos(s_startTime.AddMilliseconds(300));
        dimension.AddHistogramValue(valid, OtlpAggregationTemporality.Cumulative, context);
        Assert.Same(previous, Assert.Single(dimension.Values));
        Assert.Equal(time.AddMilliseconds(300), previous.End);
    }

    [Theory]
    [InlineData(15ul, false)]
    [InlineData(20ul, false)]
    [InlineData(25ul, false)]
    [InlineData(15ul, true)]
    public void AddHistogramValue_StaleCumulativePoint_RejectsBeforeMutatingAggregation(ulong staleCount, bool changedStart)
    {
        var context = CreateContext();
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime;
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [10, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(200), [20, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        var previous = Assert.IsType<HistogramValue>(dimension.Values[1]);
        var stale = HistogramTestHelpers.CreatePoint(
            changedStart ? time.AddSeconds(-1) : time, time.AddMilliseconds(150), [staleCount, 0], [100]);

        var exception = Assert.Throws<InvalidOperationException>(
            () => dimension.AddHistogramValue(stale, OtlpAggregationTemporality.Cumulative, context));

        Assert.Equal("Cumulative histogram point timestamp is earlier than the previous point.", exception.Message);
        Assert.Equal(2, dimension.Values.Count);
        Assert.Equal(time.AddMilliseconds(200), previous.End);
        Assert.Equal(20ul, previous.Count);
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(300), [25, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        Assert.Equal(
            [(time, time.AddMilliseconds(100), 10ul),
             (time.AddMilliseconds(100), time.AddMilliseconds(200), 20ul),
             (time.AddMilliseconds(200), time.AddMilliseconds(300), 25ul)],
            dimension.Values.Cast<HistogramValue>().Select(value => (value.Start, value.End, value.Count)));
        Assert.All(dimension.Values.Cast<HistogramValue>(), value => Assert.Equal(previous.AggregationId, value.AggregationId));

        var traces = new Dictionary<int, ChartTrace>
        {
            [50] = new() { Name = "P50", Percentile = 50 },
            [90] = new() { Name = "P90", Percentile = 90 },
            [99] = new() { Name = "P99", Percentile = 99 }
        };
        Assert.True(ChartDataCalculator.TryCalculateHistogramPoints([dimension], s_startTime, s_startTime.AddSeconds(1),
            traces, [], out var incompatibleBounds));
        Assert.False(incompatibleBounds);
        Assert.All(traces.Values, trace => Assert.Equal([100d], trace.Values));
        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime, s_startTime.AddSeconds(1), out var count));
        Assert.Equal(25, count);
    }

    [Theory]
    [InlineData(OtlpAggregationTemporality.Cumulative)]
    [InlineData(OtlpAggregationTemporality.Delta)]
    public void CalculateHistogramValues_NoSharedBounds_ReportsUnavailablePercentilesAndRetainsCount(OtlpAggregationTemporality temporality)
    {
        var first = new DimensionScope(100, []);
        var second = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime.AddSeconds(-1);
        first.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [3, 0], [10]),
            temporality, CreateContext());
        second.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [5, 0], [20]),
            temporality, CreateContext());

        var calculator = new ChartDataCalculator(5, TimeSpan.FromSeconds(10));
        var data = calculator.CalculateHistogramValues([first, second], s_startTime, ToLocal, "ms");
        Assert.True(data.HasIncompatibleHistogramBounds);
        Assert.All(data.Traces, trace =>
        {
            Assert.Equal([null, null, null, null, null, null, null], trace.Values);
            Assert.Equal(trace.Values, trace.DiffValues);
        });
        Assert.True(ChartDataCalculator.TryCalculatePoint([first, second], time, time.AddSeconds(1), out var count));
        Assert.Equal(8, count);
        var countData = calculator.CalculateChartValues([first, second], s_startTime, ToLocal, "Count");
        Assert.True(countData.HasIncompatibleHistogramBounds);
        Assert.Contains(8d, Assert.Single(countData.Traces).Values);

        var filteredData = calculator.CalculateChartValues([first], s_startTime, ToLocal, "Count");
        Assert.False(filteredData.HasIncompatibleHistogramBounds);
        Assert.Contains(3d, Assert.Single(filteredData.Traces).Values);
        Assert.False(calculator.CalculateChartValues([first, second], s_startTime.AddMinutes(1), ToLocal, "Count").HasIncompatibleHistogramBounds);
    }

    [Theory]
    [InlineData(OtlpAggregationTemporality.Cumulative)]
    [InlineData(OtlpAggregationTemporality.Delta)]
    public void CalculateChartValues_UnchangedIncompatibleHistogram_DoesNotWarn(OtlpAggregationTemporality temporality)
    {
        var first = new DimensionScope(100, []);
        var second = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime.AddSeconds(-1);
        first.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [3, 0], [10]),
            temporality, CreateContext());
        second.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [0, 0], [20]),
            temporality, CreateContext());

        var calculator = new ChartDataCalculator(5, TimeSpan.FromSeconds(10));
        Assert.False(calculator.CalculateChartValues([first, second], s_startTime, ToLocal, "Count").HasIncompatibleHistogramBounds);
    }

    [Fact]
    public void CalculateChartValues_PairwiseSharedButNoCommonHistogramBounds_Warns()
    {
        var dimensions = new List<DimensionScope>();
        double[][] layouts = [[10, 100], [10, 200], [100, 200]];
        var time = s_startTime.UtcDateTime.AddSeconds(-1);
        foreach (var layout in layouts)
        {
            var dimension = new DimensionScope(100, []);
            dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddMilliseconds(100), [1, 0, 0], layout),
                OtlpAggregationTemporality.Delta, CreateContext());
            dimensions.Add(dimension);
        }

        var calculator = new ChartDataCalculator(5, TimeSpan.FromSeconds(10));
        var data = calculator.CalculateChartValues(dimensions, s_startTime, ToLocal, "Count");
        Assert.True(data.HasIncompatibleHistogramBounds);
        Assert.Contains(3d, Assert.Single(data.Traces).Values);
    }

    [Fact]
    public void TryCalculateHistogramPoints_DeltaBoundary_BelongsToOneWindow()
    {
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime;
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddSeconds(1), [10, 0, 0], [10, 100]),
            OtlpAggregationTemporality.Delta, CreateContext());
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time.AddSeconds(1), time.AddSeconds(2), [0, 10, 0], [10, 100]),
            OtlpAggregationTemporality.Delta, CreateContext());
        var traces = new Dictionary<int, ChartTrace> { [50] = new() { Name = "P50", Percentile = 50 } };

        Assert.True(ChartDataCalculator.TryCalculateHistogramPoints([dimension], s_startTime, s_startTime.AddSeconds(1),
            traces, [], out _));
        Assert.True(ChartDataCalculator.TryCalculateHistogramPoints([dimension], s_startTime.AddSeconds(1), s_startTime.AddSeconds(2),
            traces, [], out _));
        Assert.Equal([10d, 100d], traces[50].Values);
        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime, s_startTime.AddSeconds(1), out var count));
        Assert.Equal(10, count);
    }

    [Theory]
    [InlineData(-1, 1d)]
    [InlineData(0, 100d)]
    [InlineData(1, 100d)]
    public void TryCalculatePoint_CumulativeResetBoundary_SelectsCorrectSnapshot(int boundaryOffsetTicks, double expectedCount)
    {
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime;
        var boundary = time.AddSeconds(1).AddTicks(boundaryOffsetTicks);
        var context = CreateContext();
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, boundary, [100, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(boundary, time.AddSeconds(2), [1, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);

        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime, s_startTime.AddSeconds(1), out var count));
        Assert.Equal(expectedCount, count);
        Assert.True(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime.AddSeconds(1), s_startTime.AddSeconds(2), out count));
        Assert.Equal(1, count);
        Assert.False(ChartDataCalculator.TryCalculatePoint([dimension], s_startTime.AddSeconds(-1), s_startTime, out count));
        Assert.Equal(0, count);
    }

    [Theory]
    [InlineData(false, 200d)]
    [InlineData(true, 1d)]
    public void CalculateChartValues_CumulativeBoundary_DoesNotSelectFollowingInterval(bool reset, double nextCount)
    {
        var dimension = new DimensionScope(100, []);
        var time = s_startTime.UtcDateTime;
        var context = CreateContext();
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(time, time.AddSeconds(1), [100, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        dimension.AddHistogramValue(HistogramTestHelpers.CreatePoint(reset ? time.AddSeconds(1) : time,
            time.AddSeconds(2), reset ? [1, 0] : [200, 0], [100]),
            OtlpAggregationTemporality.Cumulative, context);
        var calculator = new ChartDataCalculator(pointCount: 1, duration: TimeSpan.FromSeconds(1));

        var data = calculator.CalculateChartValues([dimension], s_startTime.AddSeconds(1), ToLocal, "Count");

        var trace = Assert.Single(data.Traces);
        Assert.Equal([null, 100d, nextCount], trace.Values);
        Assert.Equal(trace.Values, trace.DiffValues);
        Assert.Equal([s_startTime, s_startTime.AddSeconds(1), s_startTime.AddSeconds(2)], data.XValues);
    }

    [Fact]
    public void CalculateChartValues_ToLocalApplied()
    {
        var context = CreateContext();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint
        {
            AsInt = 1,
            StartTimeUnixNano = 0,
            TimeUnixNano = long.MaxValue
        }, context);

        // Apply a +5 hour offset to simulate a time zone.
        var offset = TimeSpan.FromHours(5);
        DateTimeOffset toLocalWithOffset(DateTimeOffset dt) => dt.ToOffset(offset);

        var calculator = new ChartDataCalculator(pointCount: 5, duration: TimeSpan.FromSeconds(50));
        var data = calculator.CalculateChartValues([dimension], s_startTime, toLocalWithOffset, "Count");

        Assert.All(data.XValues, x => Assert.Equal(offset, x.Offset));
    }

    [Fact]
    public void MetricInstrumentDataCache_Merge_ReplacesTailAndAddsDimension()
    {
        var start = s_startTime.UtcDateTime;
        KeyValuePair<string, string>[] firstAttributes = [KeyValuePair.Create("dimension", "first")];
        KeyValuePair<string, string>[] secondAttributes = [KeyValuePair.Create("dimension", "second")];
        var cachedDimension = new DimensionScope(capacity: 100, firstAttributes);
        cachedDimension.Values.Add(new MetricValue<long>(1, start, start.AddSeconds(1)));
        cachedDimension.Values.Add(new MetricValue<long>(2, start.AddSeconds(1), start.AddSeconds(2)));

        var refreshedDimension = new DimensionScope(capacity: 100, firstAttributes);
        refreshedDimension.Values.Add(new MetricValue<long>(1, start, start.AddSeconds(1)));
        refreshedDimension.Values.Add(new MetricValue<long>(2, start.AddSeconds(1), start.AddSeconds(3)));
        refreshedDimension.Values.Add(new MetricValue<long>(3, start.AddSeconds(3), start.AddSeconds(4)));
        var newDimension = new DimensionScope(capacity: 100, secondAttributes);
        newDimension.Values.Add(new MetricValue<long>(4, start.AddSeconds(3), start.AddSeconds(4)));

        var cached = CreateInstrumentData([cachedDimension], OtlpInstrumentType.Gauge, OtlpAggregationTemporality.Cumulative);
        var refreshed = CreateInstrumentData([refreshedDimension, newDimension], OtlpInstrumentType.Gauge, OtlpAggregationTemporality.Cumulative);
        var cursors = new List<MetricDimensionCursor>
        {
            new() { Attributes = firstAttributes, StartTime = start.AddSeconds(1) }
        };

        var merged = MetricInstrumentDataCache.Merge(cached, refreshed, cursors, start);

        Assert.Collection(
            merged.Dimensions[0].Values.Cast<MetricValue<long>>(),
            value => Assert.Equal((1L, start.AddSeconds(1)), (value.Value, value.End)),
            value => Assert.Equal((2L, start.AddSeconds(3)), (value.Value, value.End)),
            value => Assert.Equal((3L, start.AddSeconds(4)), (value.Value, value.End)));
        Assert.Equal(4, Assert.IsType<MetricValue<long>>(Assert.Single(merged.Dimensions[1].Values)).Value);
    }

    [Fact]
    public void MetricInstrumentDataCache_Merge_ReplacesLateArrivingValue()
    {
        var start = s_startTime.UtcDateTime;
        KeyValuePair<string, string>[] attributes = [KeyValuePair.Create("dimension", "first")];
        var cachedDimension = new DimensionScope(capacity: 100, attributes);
        cachedDimension.Values.Add(new MetricValue<long>(1, start, start.AddSeconds(5)));
        cachedDimension.Values.Add(new MetricValue<long>(2, start.AddSeconds(14), start.AddSeconds(15)));
        cachedDimension.Values.Add(new MetricValue<long>(3, start.AddSeconds(29), start.AddSeconds(30)));

        var refreshedDimension = new DimensionScope(capacity: 100, attributes);
        refreshedDimension.Values.Add(new MetricValue<long>(20, start.AddSeconds(14), start.AddSeconds(15)));
        refreshedDimension.Values.Add(new MetricValue<long>(3, start.AddSeconds(29), start.AddSeconds(30)));

        var cached = CreateInstrumentData([cachedDimension], OtlpInstrumentType.Gauge, OtlpAggregationTemporality.Cumulative);
        var refreshed = CreateInstrumentData([refreshedDimension], OtlpInstrumentType.Gauge, OtlpAggregationTemporality.Cumulative);
        var cursors = MetricInstrumentDataCache.CreateCursors(cached, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));

        Assert.Equal(start.AddSeconds(10), Assert.Single(cursors).StartTime);

        var merged = MetricInstrumentDataCache.Merge(cached, refreshed, cursors, start);

        Assert.Collection(
            Assert.Single(merged.Dimensions).Values.Cast<MetricValue<long>>(),
            value => Assert.Equal((1L, start.AddSeconds(5)), (value.Value, value.End)),
            value => Assert.Equal((20L, start.AddSeconds(15)), (value.Value, value.End)),
            value => Assert.Equal((3L, start.AddSeconds(30)), (value.Value, value.End)));
    }

    [Fact]
    public void Merge_DeltaNumberEndingAtCursor_IsKeptFromPreviousRead()
    {
        var start = s_startTime.UtcDateTime;
        var cachedDimension = new DimensionScope(capacity: 100, []);
        cachedDimension.Values.Add(new MetricValue<long>(4, start, start.AddSeconds(60)));
        cachedDimension.Values.Add(new MetricValue<long>(6, start.AddSeconds(60), start.AddSeconds(70)));

        // A delta number is observed at its end, so the refreshed read only has what ends after the cursor.
        var refreshedDimension = new DimensionScope(capacity: 100, []);
        refreshedDimension.Values.Add(new MetricValue<long>(7, start.AddSeconds(60), start.AddSeconds(70)));

        var merged = MetricInstrumentDataCache.Merge(
            CreateInstrumentData([cachedDimension], OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta),
            CreateInstrumentData([refreshedDimension], OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta),
            [new MetricDimensionCursor { Attributes = [], StartTime = start.AddSeconds(60) }],
            start);

        Assert.Collection(
            Assert.Single(merged.Dimensions).Values.Cast<MetricValue<long>>(),
            value => Assert.Equal((4L, start.AddSeconds(60)), (value.Value, value.End)),
            value => Assert.Equal((7L, start.AddSeconds(70)), (value.Value, value.End)));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(15, 2)]
    [InlineData(16, 5)]
    [InlineData(30, 5)]
    [InlineData(31, 10)]
    [InlineData(60, 10)]
    [InlineData(61, 30)]
    [InlineData(180, 30)]
    [InlineData(181, 60)]
    [InlineData(360, 60)]
    [InlineData(361, 120)]
    [InlineData(720, 120)]
    [InlineData(721, 300)]
    public void MetricDataPointInterval_Get_ReturnsDurationResolution(int durationMinutes, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), MetricDataPointInterval.Get(TimeSpan.FromMinutes(durationMinutes)));
    }

    private static OtlpInstrumentData CreateInstrumentData(List<DimensionScope> dimensions, OtlpInstrumentType type, OtlpAggregationTemporality temporality)
    {
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, CreateContext());

        return new OtlpInstrumentData
        {
            Summary = new OtlpInstrumentSummary
            {
                Name = "test",
                Description = "test",
                Unit = "items",
                Type = type,
                AggregationTemporality = temporality,
                IsMonotonic = type == OtlpInstrumentType.Sum,
                Parent = OtlpScope.Empty,
                ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
            },
            Dimensions = dimensions,
            KnownAttributeValues = [],
            HasOverflow = false
        };
    }

    private static ulong ToNanos(DateTimeOffset dt) => (ulong)(dt.ToUnixTimeMilliseconds() * 1_000_000);
}
