// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// Computes chart data (time-bucketed values and exemplars) from metric dimensions.
/// Produces raw traces and x-values without tooltips or span resolution — those are
/// added by the consuming Blazor component.
/// </summary>
internal sealed class ChartDataCalculator
{
    internal const int MedianPercentile = 50;

    private readonly int _pointCount;
    private readonly TimeSpan _duration;

    public ChartDataCalculator(int pointCount, TimeSpan duration)
    {
        _pointCount = pointCount;
        _duration = duration;
    }

    public TimeSpan IntervalDuration => _duration / _pointCount;

    public ChartData CalculateChartValues(List<DimensionScope> dimensions, DateTimeOffset startTime, Func<DateTimeOffset, DateTimeOffset> toLocal, string yLabel, bool checkHistogramBounds = true)
    {
        var yValues = new List<double?>();
        var xValues = new List<DateTimeOffset>();
        var checkBounds = checkHistogramBounds && dimensions.Exists(static dimension => dimension.Values.Count > 0 && dimension.Values[0] is HistogramValue);
        var hasIncompatibleBounds = false;

        foreach (var (start, end) in GetIntervals(startTime))
        {
            xValues.Add(toLocal(end));
            yValues.Add(TryCalculatePoint(dimensions, start, end, out var tickPointValue) ? tickPointValue : null);

            // Compatibility is a property of the histogram data, not the selected visualization.
            // Count mode only intersects contributing bounds; it does not accumulate percentile buckets.
            if (checkBounds && !hasIncompatibleBounds &&
                TryAggregateHistogram(dimensions, start, end, collectBucketCounts: false, exemplars: null, out _, out var bounds))
            {
                hasIncompatibleBounds = bounds!.Length == 0;
            }
        }

        var trace = new ChartTrace
        {
            Name = yLabel
        };
        trace.Values.AddRange(yValues);

        return new ChartData
        {
            Traces = [trace],
            XValues = xValues,
            // TODO: Exemplars on non-histogram charts don't work well, so they aren't included for now.
            Exemplars = [],
            HasIncompatibleHistogramBounds = hasIncompatibleBounds
        };
    }

    public ChartData CalculateHistogramValues(List<DimensionScope> dimensions, DateTimeOffset startTime, Func<DateTimeOffset, DateTimeOffset> toLocal, string yLabel)
    {
        var intervals = GetIntervals(startTime);
        var traces = new Dictionary<int, ChartTrace>
        {
            [MedianPercentile] = new() { Name = $"P50 {yLabel}", Percentile = MedianPercentile },
            [90] = new() { Name = $"P90 {yLabel}", Percentile = 90 },
            [99] = new() { Name = $"P99 {yLabel}", Percentile = 99 }
        };
        var xValues = new List<DateTimeOffset>();
        var exemplars = new List<ChartExemplar>();
        var hasIncompatibleBounds = false;

        foreach (var (start, end) in intervals)
        {
            xValues.Add(toLocal(end));

            if (!TryCalculateHistogramPoints(dimensions, start, end, traces, exemplars, out var incompatibleBounds))
            {
                foreach (var trace in traces)
                {
                    trace.Value.Values.Add(null);
                }
            }
            hasIncompatibleBounds |= incompatibleBounds;
        }

        exemplars = exemplars.Where(p => p.Start <= startTime && p.Start >= intervals[0].Start).OrderBy(p => p.Start).ToList();

        return new ChartData
        {
            Traces = traces.OrderBy(kvp => kvp.Key).Select(kvp => kvp.Value).ToList(),
            XValues = xValues,
            Exemplars = exemplars,
            HasIncompatibleHistogramBounds = hasIncompatibleBounds
        };
    }

    /// <summary>
    /// Gets whether the instrument is a counter: a sum that only increases. Its values are a running total,
    /// so the change per interval is usually more telling than the total itself.
    /// </summary>
    internal static bool IsMonotonicCounter(OtlpInstrumentSummary instrument)
        => instrument.Type == OtlpInstrumentType.Sum && instrument.IsMonotonic;

    public (List<double?> Totals, List<double?> Rates) CalculateCounterSeries(
        List<DimensionScope> dimensions, DateTimeOffset startTime, OtlpAggregationTemporality temporality, List<double?> cumulativeTotals)
    {
        if (temporality != OtlpAggregationTemporality.Delta)
        {
            return (cumulativeTotals, CalculateCumulativeRates(dimensions, startTime));
        }

        var secondsPerInterval = IntervalDuration.TotalSeconds;
        var increases = CalculateDeltaIncreases(dimensions, startTime);
        return (AccumulateWindowTotals(increases), [.. increases.Select(increase => increase is { } value ? ToFinite(value / secondsPerInterval) : (double?)null)]);
    }

    /// <summary>
    /// Calculates the per-second rate of a counter over the length of an interval, up to <paramref name="endTime"/>.
    /// </summary>
    /// <remarks>
    /// This is for the interval that hasn't finished. Its own rate can come from only a second of data, so a single export
    /// could make it several times higher or lower than the finished rates, and the graph's axis would be rescaled to fit it.
    /// Known limitation: a drop takes up to an interval to show fully, which is 24 minutes in a 12 hour graph. A burst that
    /// falls across two intervals can also make this rate briefly higher than either of theirs. This isn't addressed because
    /// a shorter window would bring back the jumps, and the finished intervals show the correct rates.
    /// Known limitation: the rate of a cumulative counter can be briefly too high after a series starts or restarts, because
    /// it's divided by the time that exports cover. 100 requests in the first second and none after it is 100 per second, and
    /// falls to 10 per second over a 10 second interval. This isn't addressed because dividing by the whole interval would make
    /// steady counters look like they're slowing down. A counter that increases by 10 per second and is exported every 60
    /// seconds would fall to 2 per second by 8 seconds after an export.
    /// </remarks>
    public double? CalculateLatestRate(List<DimensionScope> dimensions, DateTimeOffset endTime, OtlpAggregationTemporality temporality)
    {
        if (temporality != OtlpAggregationTemporality.Delta)
        {
            // The middle of the three intervals is the one that ends at the end time.
            return new ChartDataCalculator(pointCount: 1, IntervalDuration).CalculateCumulativeRates(dimensions, endTime)[1];
        }

        // Stored delta exports are added up in groups, such as 2 minutes in a 12 hour graph, and a group can't be split. End
        // at a group's boundary so the window always has the same number of groups. The rate would otherwise go up and down
        // by a whole group as they enter and leave the window at different times.
        // The rate can be up to a group behind as a result, which is 2 minutes in a 12 hour graph and a second in a 5 minute one.
        var groupTicks = MetricDataPointInterval.Get(_duration).Ticks;
        var end = new DateTimeOffset(endTime.UtcTicks - (endTime.UtcTicks % groupTicks), TimeSpan.Zero);
        return TryCalculateDeltaPoint(dimensions, end - IntervalDuration, end, out var increase)
            ? ToFinite(increase / IntervalDuration.TotalSeconds)
            : null;
    }

    internal static List<double?> AccumulateWindowTotals(List<double?> increases)
    {
        var totals = new List<double?>(increases.Count) { null };
        var runningTotal = new FiniteSum();
        var hasTotal = false;
        // Delta exports have no lifetime total. Accumulate only from the start of the displayed window,
        // excluding the leading point whose interval ends at that boundary.
        for (var i = 1; i < increases.Count; i++)
        {
            if (increases[i] is { } increase)
            {
                runningTotal.Add(increase);
                hasTotal = true;
            }
            totals.Add(hasTotal ? runningTotal.Value : null);
        }

        return totals;
    }

    public double? FindLatestHistogramP50(List<DimensionScope> dimensions, DateTimeOffset startTime)
    {
        // Search from the latest interval. Skip the unfinished interval and the extra one before the visible range.
        foreach (var (start, end) in GetIntervals(startTime)[1..^1].Reverse())
        {
            if (TryAggregateHistogram(dimensions, start, end, collectBucketCounts: true, exemplars: null, out var counts, out var bounds) &&
                CalculatePercentile(MedianPercentile, counts!, bounds!) is { } p50)
            {
                return p50;
            }
        }

        return null;
    }

    /// <summary>
    /// Calculates the per-second rate of a cumulative counter in each interval of <see cref="CalculateChartValues"/>.
    /// </summary>
    public List<double?> CalculateCumulativeRates(List<DimensionScope> dimensions, DateTimeOffset startTime)
    {
        // A cumulative counter has a running total per dimension (attribute set). The rates are calculated per
        // dimension and then added up, rather than calculated from the sum of the totals. A dimension can be missing
        // from an interval, for example when it's exported less often, and a sum of A=10,000 and B=5,000 that drops
        // to 10,000 without B would otherwise look like a counter reset followed by an increase of 10,000.
        var totals = new FiniteSum[_pointCount + 2];
        var hasTotal = new bool[_pointCount + 2];
        foreach (var dimension in dimensions)
        {
            var values = CalculateCumulativeRates(dimension, startTime);
            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] is { } value)
                {
                    totals[i].Add(value);
                    hasTotal[i] = true;
                }
            }
        }

        return [.. totals.Select((total, i) => hasTotal[i] ? total.Value : (double?)null)];
    }

    /// <summary>
    /// Calculates the per-second rate of a cumulative counter in each chart interval, by spreading each increase over
    /// the time it was observed in.
    /// </summary>
    private List<double?> CalculateCumulativeRates(DimensionScope dimension, DateTimeOffset startTime)
    {
        // The rate can't come from the difference between chart intervals. A stored total starts at the previous export,
        // so 100 at 5s followed by 160 at 65s is 160 for the whole minute. All of the increase would be in one interval.
        // An interval's largest total also hides a reset when the counter passes its old total before the interval ends.
        var pointDuration = IntervalDuration;
        var windowStart = CalcOffset(_pointCount + 1, startTime, pointDuration).UtcDateTime;
        var increases = new double[_pointCount + 2];
        var observedSeconds = new double[_pointCount + 2];

        foreach (var metric in dimension.Values)
        {
            if (metric.Increase is { } increase)
            {
                if (metric.EarlierIncrease is { } earlierIncrease)
                {
                    AddIncrease(earlierIncrease.Start, increase.Start, earlierIncrease.Value);
                }

                // Exports with the same total are merged. The increase was in the first one, and the rest is time without one.
                AddIncrease(increase.Start, metric.FirstEnd, increase.Value);
                AddIncrease(metric.FirstEnd, metric.End, increase: 0);
            }
        }

        // Exports can cover only part of an interval, such as the latest one. Dividing by its full length would be too low.
        return [.. increases.Select((increase, i) => observedSeconds[i] > 0 ? ToFinite(increase / observedSeconds[i]) : (double?)null)];

        void AddIncrease(DateTime start, DateTime end, double increase)
        {
            // Known limitation: the increase is lost when two exports of a series have the same end but different totals, and
            // are in different rollups. This isn't addressed because it's unlikely. Times are in nanoseconds, and SDKs export
            // a series once at each time.
            if (end <= start)
            {
                return;
            }

            var firstIndex = Math.Max(0, (int)Math.Floor((start - windowStart) / pointDuration));
            for (var i = firstIndex; i < increases.Length; i++)
            {
                var intervalStart = windowStart + pointDuration * i;
                if (intervalStart >= end)
                {
                    break;
                }

                var intervalEnd = intervalStart + pointDuration;
                var overlap = (end < intervalEnd ? end : intervalEnd) - (start > intervalStart ? start : intervalStart);
                increases[i] += increase * (overlap / (end - start));
                observedSeconds[i] += overlap.TotalSeconds;
            }
        }
    }

    private static double GetNumber(MetricValueBase metric) => metric switch
    {
        MetricValue<long> longMetric => longMetric.Value,
        MetricValue<double> doubleMetric => doubleMetric.Value,
        HistogramValue histogram => histogram.Count,
        _ => 0
    };

    /// <summary>
    /// Calculates a delta counter's increase in each interval of <see cref="CalculateChartValues"/>.
    /// </summary>
    public List<double?> CalculateDeltaIncreases(List<DimensionScope> dimensions, DateTimeOffset startTime)
    {
        return [.. GetIntervals(startTime).Select(interval =>
            TryCalculateDeltaPoint(dimensions, interval.Start, interval.End, out var value) ? value : (double?)null)];
    }

    /// <summary>
    /// Adds up the delta observations in an interval. Each one is a change, so unlike the level that
    /// <see cref="TryCalculatePoint"/> calculates, all of the observations in the interval count.
    /// </summary>
    internal static bool TryCalculateDeltaPoint(List<DimensionScope> dimensions, DateTimeOffset start, DateTimeOffset end, out double pointValue)
    {
        var hasValue = false;
        var sum = new FiniteSum();
        // Known limitation: a start before 1970 becomes a huge number, so an interval from before to after the start of 1970 is
        // empty. It could only happen when imported telemetry has times within moments of 1970-01-01, such as from a device
        // whose clock wasn't set. This isn't addressed because it's very unlikely and only affects that one interval.
        var startUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(start.UtcDateTime);
        var endUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(end.UtcDateTime);

        foreach (var dimension in dimensions)
        {
            var dimensionValues = dimension.Values;
            for (var i = dimensionValues.Count - 1; i >= 0; i--)
            {
                var metric = dimensionValues[i];

                // An observation is at the end of its export interval, which puts it in exactly one chart interval so it
                // can't be counted twice.
                // Compare in nanoseconds: End is truncated to 100ns ticks, which would move an end just past a chart
                // boundary back onto it, into the interval before the one its rollup was grouped into.
                if (metric.EndTimeUnixNano <= startUnixNano || metric.EndTimeUnixNano > endUnixNano)
                {
                    continue;
                }

                sum.Add(GetNumber(metric));
                hasValue = true;
            }
        }

        return TryGetPointValue(sum, hasValue, out pointValue);
    }

    private static bool TryGetPointValue(FiniteSum sum, bool hasValue, out double pointValue)
    {
        pointValue = sum.Value;

        // JS interop doesn't support serializing NaN values.
        if (double.IsNaN(pointValue))
        {
            pointValue = default;
            return false;
        }

        return hasValue;
    }

    /// <summary>
    /// Gets the value, or the largest finite value of its sign when it's beyond a double's range. Each stored value is
    /// finite, but sums and differences of them can overflow. JS interop serializes chart values with System.Text.Json,
    /// which throws on infinity, so an overflow would stop the chart from rendering. The largest finite value still draws
    /// as off the scale.
    /// </summary>
    internal static double ToFinite(double value) => Math.Clamp(value, double.MinValue, double.MaxValue);

    /// <summary>
    /// Gets the most recently exported level of a gauge or up-down counter, or total of a cumulative counter or histogram,
    /// added up across the series that are still reporting. The chart's points are the largest value in each interval, which
    /// can be higher than the current value. A total is lower after the app restarts.
    /// </summary>
    /// <remarks>
    /// For live data, <paramref name="endTime"/> should be the current time. Each rollup only has its largest and latest
    /// values, so an earlier time that excludes the latest value gives the rollup's largest value instead.
    /// </remarks>
    public double? FindLatestLevel(List<DimensionScope> dimensions, DateTimeOffset endTime)
    {
        var levels = GetLatestLevels(dimensions, endTime);
        if (levels.Count == 0)
        {
            return null;
        }

        var sum = new FiniteSum();
        foreach (var (_, level) in levels)
        {
            sum.Add(level);
        }
        return sum.Value;
    }

    /// <summary>
    /// Gets the level that each series adds to <see cref="FindLatestLevel"/>. Series that have stopped reporting are left out.
    /// </summary>
    /// <remarks>
    /// Whether a series stopped is decided by comparing it with the others, so pass all of them and group the results.
    /// Closed connections would otherwise look current in a group that only has closed connections.
    /// </remarks>
    public List<(DimensionScope Dimension, double Level)> GetLatestLevels(List<DimensionScope> dimensions, DateTimeOffset endTime)
    {
        // Known limitation: the result is wrong for sums that are both non-monotonic and delta. Their values are changes
        // rather than levels, so exports of +10 then -2 give -2 (or 8 if a longer range rolls them up into one value), and
        // the UI labels that as the current value. The readings in the metric filters have the same problem.
        //
        // This isn't addressed because it's uncommon. OpenTelemetry SDKs export up-down counters as cumulative, even when
        // delta is preferred, so apps that send telemetry straight to the dashboard aren't affected. The known sources are
        // the OpenTelemetry Collector's StatsD (by default) and Datadog receivers, which export counts this way.
        //
        // Adding up the changes to get a level isn't a fix. Changes sent before the dashboard started or while metrics were
        // paused are never received, and StatsD and Datadog counts are usually numbers of events, which have no current level.
        // If this needs to be supported, show the total for the selected range, as is done for delta counters.
        // See:
        // - https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/metrics/sdk_exporters/otlp.md
        // - https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/main/receiver/statsdreceiver/README.md
        var startTime = (endTime - _duration).UtcDateTime;
        var endUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(endTime.UtcDateTime);

        // Values are ordered by start, and a late export's value starts at its own end, so the last value isn't always the
        // latest. Exports at 10s, 30s and then 20s can be [0s, 10s], [10s, 30s] and [20s, 20s].
        //
        // Known limitation: the first one is used when two exports of a series have the same end but different levels. This
        // isn't addressed because it's unlikely. Times are in nanoseconds, and SDKs export a series once at each time.
        var latestValues = new List<(DimensionScope Dimension, MetricValueBase Value)>();
        foreach (var dimension in dimensions)
        {
            if (dimension.Values.Where(IsExportedInRange).MaxBy(value => value.EndTimeUnixNano) is { } latestValue)
            {
                latestValues.Add((dimension, latestValue));
            }
        }
        if (latestValues.Count == 0)
        {
            return [];
        }

        // Series that stopped reporting, such as closed connections, aren't part of the current total. A series is only
        // considered stopped once its next export is overdue, because resources can export infrequently and at different times.
        var latestEndUnixNano = latestValues.Max(latest => Math.Min(latest.Value.EndTimeUnixNano, endUnixNano));
        var toleranceUnixNano = (ulong)IntervalDuration.Ticks * TimeSpan.NanosecondsPerTick;
        return [.. latestValues
            .Where(latest => latest.Value.EndTimeUnixNano + GetExportInterval(latest.Value) + toleranceUnixNano >= latestEndUnixNano)
            .Select(latest => (latest.Dimension, GetNumber(latest.Value)))];

        // A repeated value is stored once, from the export before it to its last export, so it can end after the range.
        // It's in the range if its first export is.
        bool IsExportedInRange(MetricValueBase value) => value.End > startTime && value.FirstEndTimeUnixNano <= endUnixNano;

        // The time before a value's first export isn't always an export interval. A series' first value usually starts when the
        // app did, or has no start, so a connection opened after 8 hours would look like it's exported every 8 hours. The time
        // between exports is used instead, once there's more than one.
        //
        // One or two exports can still give an interval that's far too long. Two can be hours apart when telemetry is imported,
        // because a repeated value is exported from the dashboard as only its first and last exports. The interval is limited
        // to 60 seconds in that case, which is how often OpenTelemetry SDKs export by default.
        // See https://opentelemetry.io/docs/specs/otel/configuration/sdk-environment-variables/#periodic-exporting-metricreader
        //
        // Known limitation: a series that's exported less than once a minute can be left out while it's still reporting, unless
        // its latest value has been exported at least three times. This isn't addressed because it also has to be out of step
        // with the other series, and an app normally exports all series of an instrument together.
        static ulong GetExportInterval(MetricValueBase value)
        {
            const ulong MaxUncertainIntervalUnixNano = 60UL * TimeSpan.TicksPerSecond * TimeSpan.NanosecondsPerTick;

            var exportCount = value is HistogramValue histogram ? histogram.ExportCount : value.Count;
            var interval = exportCount > 1
                ? (value.EndTimeUnixNano - value.FirstEndTimeUnixNano) / (exportCount - 1)
                : value.EndTimeUnixNano > value.StartTimeUnixNano ? value.EndTimeUnixNano - value.StartTimeUnixNano : 0;
            return exportCount > 2 ? interval : Math.Min(interval, MaxUncertainIntervalUnixNano);
        }
    }

    internal static bool TryCalculatePoint(List<DimensionScope> dimensions, DateTimeOffset start, DateTimeOffset end, out double pointValue)
    {
        var hasValue = false;
        var sum = new FiniteSum();
        var endUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(end.UtcDateTime);

        foreach (var dimension in dimensions)
        {
            var dimensionValues = dimension.Values;
            var dimensionValue = 0d;
            // The first value replaces the initial zero rather than being compared with it. Gauges and up-down counters
            // can be negative, and comparing -5 with zero would report a level of 0.
            var hasDimensionValue = false;
            for (var i = dimensionValues.Count - 1; i >= 0; i--)
            {
                var metric = dimensionValues[i];
                // MetricValueBase.Start/End are DateTime (Kind=Utc from Unix timestamps).
                // Use explicit DateTimeOffset conversion to avoid silent local-time assumption
                // if a DateTime with Kind=Unspecified is ever stored.
                var metricStart = new DateTimeOffset(metric.Start, TimeSpan.Zero);
                var metricEnd = new DateTimeOffset(metric.End, TimeSpan.Zero);

                // Values are ordered by start, oldest first. A late export's value ends before the one it's in the middle
                // of, e.g. [20s, 20s] after [10s, 30s], so an earlier end doesn't end the search.
                if (metricEnd < start)
                {
                    continue;
                }

                if (metric is HistogramValue histogram)
                {
                    if (histogram.AggregationTemporality == OtlpAggregationTemporality.Delta)
                    {
                        if (metricStart >= start && metricStart < end)
                        {
                            dimensionValue += histogram.Count;
                            hasValue = true;
                        }
                        continue;
                    }

                    if (metricStart < end)
                    {
                        // Cumulative counts can decrease after a reset. Use the latest matching
                        // snapshot, not the maximum count from before the reset. An interval
                        // starting at the window end belongs to the following window.
                        dimensionValue = histogram.Count;
                        hasValue = true;
                        break;
                    }
                    continue;
                }

                // Compare in nanoseconds: Start is truncated to 100ns ticks, which would move a start just past the
                // interval end back onto it, and into this interval.
                //
                // A start time is optional, and gauges often leave it out. A start of 0 means it's unknown, not 1970, so the
                // value is only known from its first export.
                var startUnixNano = metric.StartTimeUnixNano == 0 ? metric.FirstEndTimeUnixNano : metric.StartTimeUnixNano;
                if (startUnixNano <= endUnixNano)
                {
                    var value = GetNumber(metric);
                    dimensionValue = hasDimensionValue ? Math.Max(value, dimensionValue) : value;
                    hasDimensionValue = true;
                    hasValue = true;
                }
            }

            sum.Add(dimensionValue);
        }

        return TryGetPointValue(sum, hasValue, out pointValue);
    }

    internal static bool TryCalculateHistogramPoints(List<DimensionScope> dimensions, DateTimeOffset start, DateTimeOffset end, Dictionary<int, ChartTrace> traces, List<ChartExemplar> exemplars, out bool incompatibleBounds)
    {
        var hasValue = TryAggregateHistogram(dimensions, start, end, collectBucketCounts: true, exemplars,
            out var currentBucketCounts, out var explicitBounds);
        incompatibleBounds = hasValue && explicitBounds!.Length == 0;

        if (hasValue)
        {
            foreach (var percentileValues in traces)
            {
                var percentileValue = CalculatePercentile(percentileValues.Key, currentBucketCounts!, explicitBounds!);
                percentileValues.Value.Values.Add(percentileValue);
            }
        }

        return hasValue;
    }

    private static bool TryAggregateHistogram(List<DimensionScope> dimensions, DateTimeOffset start, DateTimeOffset end,
        bool collectBucketCounts, List<ChartExemplar>? exemplars,
        out ulong[]? currentBucketCounts, out double[]? explicitBounds)
    {
        var hasValue = false;
        currentBucketCounts = null;
        explicitBounds = null;

        var cumulativeStart = start.Subtract(TimeSpan.FromSeconds(1));
        var cumulativeEnd = end.Add(TimeSpan.FromSeconds(1));

        foreach (var dimension in dimensions)
        {
            var dimensionValues = dimension.Values;
            for (var i = dimensionValues.Count - 1; i >= 0; i--)
            {
                var metric = dimensionValues[i];
                // MetricValueBase.Start is DateTime (Kind=Utc from Unix timestamps).
                // Use explicit DateTimeOffset conversion to avoid silent local-time assumption.
                var metricStart = new DateTimeOffset(metric.Start, TimeSpan.Zero);
                var histogramValue = GetHistogramValue(metric);
                var isDelta = histogramValue.AggregationTemporality == OtlpAggregationTemporality.Delta;
                // Retain the existing cumulative sampling tolerance. Delta intervals must belong
                // to exactly one half-open chart window, or their observations would be double-counted.
                if (isDelta
                    ? metricStart >= start && metricStart < end
                    : metricStart >= cumulativeStart && metricStart <= cumulativeEnd)
                {
                    if (exemplars is not null)
                    {
                        CollectExemplars(exemplars, metric);
                    }

                    // Only use the first recorded entry if it is the beginning of data.
                    // We can verify the first entry is the beginning of data by checking if the number of buckets equals the total count.
                    if (i == 0 && CountBuckets(histogramValue) != histogramValue.Count)
                    {
                        continue;
                    }

                    var previous = !isDelta && i > 0 ? GetHistogramValue(dimensionValues[i - 1]) : null;
                    var previousHistogramValues = previous is not null && previous.AggregationId == histogramValue.AggregationId ? previous.Values : null;
                    var added = collectBucketCounts
                        ? HistogramBuckets.Add(ref currentBucketCounts, ref explicitBounds, histogramValue.Values,
                            histogramValue.ExplicitBounds, previousHistogramValues.AsSpan())
                        : HistogramBuckets.AddBounds(ref explicitBounds, histogramValue.Values,
                            histogramValue.ExplicitBounds, previousHistogramValues.AsSpan());
                    if (added)
                    {
                        hasValue = true;
                        if (!collectBucketCounts && explicitBounds!.Length == 0)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return hasValue;
    }

    internal static double? CalculatePercentile(int percentile, ulong[] counts, double[] explicitBounds)
    {
        if (percentile < 0 || percentile > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), percentile, "Percentile must be between 0 and 100.");
        }

        // counts has explicitBounds.Length + 1 entries. The last entry is the overflow
        // bucket (+Inf) for values exceeding the last explicit bound.
        var totalCount = 0ul;
        foreach (var count in counts)
        {
            totalCount += count;
        }

        if (totalCount == 0 || explicitBounds.Length == 0)
        {
            return null;
        }

        var targetCount = (percentile / 100.0) * totalCount;
        var accumulatedCount = 0ul;

        for (var i = 0; i < explicitBounds.Length; i++)
        {
            accumulatedCount += counts[i];

            if (accumulatedCount >= targetCount)
            {
                return explicitBounds[i];
            }
        }

        // The percentile falls in the overflow (+Inf) bucket. There is no upper bound
        // for this bucket, so return the last explicit bound as the best available estimate.
        return explicitBounds[explicitBounds.Length - 1];
    }

    /// <summary>
    /// Gets the time covered by each point of the chart, oldest first. There are two more than the point count: one before
    /// the visible range, and an unfinished one after <paramref name="startTime"/> so the chart is drawn to its right edge.
    /// </summary>
    private (DateTimeOffset Start, DateTimeOffset End)[] GetIntervals(DateTimeOffset startTime)
    {
        var pointDuration = _duration / _pointCount;
        var intervals = new (DateTimeOffset Start, DateTimeOffset End)[_pointCount + 2];
        for (var i = 0; i < intervals.Length; i++)
        {
            var pointIndex = _pointCount + 1 - i;
            intervals[i] = (CalcOffset(pointIndex, startTime, pointDuration), CalcOffset(pointIndex - 1, startTime, pointDuration));
        }

        return intervals;
    }

    internal static DateTimeOffset CalcOffset(int pointIndex, DateTimeOffset now, TimeSpan pointDuration)
    {
        return now.Subtract(pointDuration * pointIndex);
    }

    private static void CollectExemplars(List<ChartExemplar> exemplars, MetricValueBase metric)
    {
        if (!metric.HasExemplars)
        {
            return;
        }

        foreach (var exemplar in metric.Exemplars)
        {
            var exists = false;
            foreach (var existingExemplar in exemplars)
            {
                if (exemplar.TimeUnixNano == existingExemplar.TimeUnixNano &&
                    exemplar.Value == existingExemplar.Value &&
                    exemplar.SpanId == existingExemplar.SpanId &&
                    exemplar.TraceId == existingExemplar.TraceId)
                {
                    exists = true;
                    break;
                }
            }
            if (exists)
            {
                continue;
            }

            exemplars.Add(new ChartExemplar
            {
                TimeUnixNano = exemplar.TimeUnixNano,
                Value = exemplar.Value,
                TraceId = exemplar.TraceId,
                SpanId = exemplar.SpanId,
                Span = null
            });
        }
    }

    private static HistogramValue GetHistogramValue(MetricValueBase metric)
    {
        if (metric is HistogramValue histogramValue)
        {
            return histogramValue;
        }

        throw new InvalidOperationException("Unexpected metric type: " + metric.GetType());
    }

    private static ulong CountBuckets(HistogramValue histogramValue)
    {
        ulong value = 0ul;
        for (var i = 0; i < histogramValue.Values.Length; i++)
        {
            value += histogramValue.Values[i];
        }
        return value;
    }

    /// <summary>
    /// Adds up values, with a finite total that doesn't depend on their order. Clamping each addition would: for
    /// <c>double.MaxValue</c>, <c>double.MaxValue</c> and <c>-double.MaxValue</c>, it would give 0 in that order and
    /// <c>double.MaxValue</c> with the negative value first.
    /// </summary>
    private struct FiniteSum
    {
        // A power of two, so scaling is exact except for values below about 1e-298, which don't matter next to a total
        // beyond a double's range. 2^32 values of double.MaxValue fit in the scaled total.
        private static readonly double s_scaleDown = Math.ScaleB(1, -32);
        private static readonly double s_scaleUp = Math.ScaleB(1, 32);

        private double _sum;
        private double _scaledSum;

        public void Add(double value)
        {
            _sum += value;
            _scaledSum += value * s_scaleDown;
        }

        // The total is used as is unless it overflowed, so it's unchanged for values in a double's range.
        public readonly double Value => double.IsFinite(_sum) ? _sum : ToFinite(_scaledSum * s_scaleUp);
    }
}
