// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// The values that a chart shows for an instrument.
/// </summary>
internal enum MetricChartView
{
    /// <summary>
    /// The level of a gauge or up-down counter, or the total of a counter.
    /// </summary>
    Values,

    /// <summary>
    /// The per-second rate of a counter.
    /// </summary>
    Rate,

    /// <summary>
    /// The percentiles of a histogram.
    /// </summary>
    Percentiles,

    /// <summary>
    /// The number of observations of a histogram.
    /// </summary>
    Count
}

/// <summary>
/// Chooses what to show for each type of instrument, and calculates it with <see cref="ChartDataCalculator"/>. The graph,
/// table, summary, filters and sparklines all use it, so that they agree on what an instrument's values mean.
/// </summary>
internal sealed class MetricChartBuilder
{
    private readonly OtlpInstrumentSummary _instrument;
    private readonly List<DimensionScope> _dimensions;
    private readonly ChartDataCalculator _calculator;
    private readonly TimeSpan _duration;
    private readonly DateTimeOffset _graphEnd;
    private readonly MetricDataTime _time;
    private readonly Func<DateTimeOffset, DateTimeOffset> _toLocal;

    /// <param name="instrument">The instrument.</param>
    /// <param name="dimensions">The dimensions to show.</param>
    /// <param name="pointCount">The number of intervals in the duration.</param>
    /// <param name="duration">The duration to show.</param>
    /// <param name="graphEnd">The end of the last interval to treat as finished. The intervals are measured back from it.</param>
    /// <param name="time">The end of the graph, which can be in an unfinished interval, and the time to get the current level at.</param>
    /// <param name="toLocal">Converts the times on the x-axis.</param>
    public MetricChartBuilder(
        OtlpInstrumentSummary instrument, List<DimensionScope> dimensions, int pointCount, TimeSpan duration,
        DateTimeOffset graphEnd, MetricDataTime time, Func<DateTimeOffset, DateTimeOffset> toLocal)
    {
        _instrument = instrument;
        _dimensions = dimensions;
        _calculator = new ChartDataCalculator(pointCount, duration);
        _duration = duration;
        _graphEnd = graphEnd;
        _time = time;
        _toLocal = toLocal;
    }

    private bool IsDelta => _instrument.AggregationTemporality == OtlpAggregationTemporality.Delta;

    /// <summary>
    /// Calculates the values of all dimensions combined.
    /// </summary>
    public ChartData BuildChart(MetricChartView view, string name)
    {
        return view == MetricChartView.Percentiles
            ? _calculator.CalculateHistogramValues(_dimensions, _graphEnd, _toLocal, name)
            : _calculator.CalculateChartValues(_dimensions, _graphEnd, _toLocal, name);
    }

    /// <summary>
    /// Calculates the values of all dimensions combined, and the summary shown with them. A counter's summary is its total and
    /// rate, a histogram's is its total number of observations and P50, and any other instrument's is its current level.
    /// </summary>
    public (ChartData Data, (double? PrimaryValue, double? SecondaryValue) Summary) BuildChartWithSummary(MetricChartView view, string name)
    {
        // Known limitation: P50 leaves out the last export of an imported delta histogram that has no start time. The export's
        // end is used as its start, which is also the end of the graph, so the export is in the unfinished interval that P50
        // skips. There is no P50 if it's the only export. The total isn't affected because it includes that interval.
        //
        // This isn't addressed because it's unlikely. OpenTelemetry SDKs send the start time, and the export of a live metric
        // is included once its interval finishes. A fix would have to place these exports by their end instead, but the counts,
        // percentiles and stored rollups all place histograms by their start.
        var data = BuildChart(view, name);
        if (view == MetricChartView.Percentiles)
        {
            // Only a delta total needs the counts. The percentiles already checked the bounds.
            var observationTotal = IsDelta
                ? GetObservationTotal(_calculator.CalculateChartValues(_dimensions, _graphEnd, _toLocal, name, checkHistogramBounds: false).Traces.Single().Values)
                : FindLatestLevel();
            return (data, (observationTotal, GetLatestInRange(data.GetSummaryTrace().Values)));
        }

        var trace = data.Traces.Single();
        if (_instrument.Type == OtlpInstrumentType.Histogram)
        {
            var total = GetObservationTotal(trace.Values);
            trace.Values = GetObservationTotals(trace.Values);
            return (data, (total, _calculator.FindLatestHistogramP50(_dimensions, _graphEnd)));
        }

        if (!ChartDataCalculator.IsMonotonicCounter(_instrument))
        {
            return (data, (FindLatestLevel(), null));
        }

        var (totals, rates) = SetCounterValues(trace, _dimensions, view);

        // The summary has the same rate as the end of the graph, including when the graph shows totals.
        var displayedRates = view == MetricChartView.Rate ? trace.Values : ReplaceUnfinishedRate(rates, _dimensions);
        var latestRate = displayedRates[^1] ?? GetLatestInRange(displayedRates);

        // A cumulative total is a current value, like a level. A delta total comes from the graph.
        return (data, (IsDelta ? GetLatestTotal(totals) : FindLatestLevel(), latestRate));
    }

    /// <summary>
    /// Calculates the values of each value of a tag, for the values that have data in the visible range.
    /// </summary>
    public List<(string? TagValue, ChartTrace Trace)> BuildSplitTraces(string tag, MetricChartView view, Func<string?, string> getName)
    {
        // Known limitation: there is no limit on the number of series, and every series is sent to the browser on each
        // update. The graph is slow to draw when a tag has a very large number of values, such as 1,000. That isn't
        // addressed because tags with so many values are unlikely, and people can use the filters to reduce them to a
        // manageable set. Only dimensions that match the filters are split.
        var traces = new List<(string? TagValue, ChartTrace Trace)>();
        foreach (var group in _dimensions.GroupBy(dimension => GetTagValue(dimension, tag), StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var dimensions = group.ToList();
            var trace = _calculator.CalculateChartValues(dimensions, _graphEnd, _toLocal, getName(group.Key), checkHistogramBounds: false).Traces.Single();
            // The trace already has the totals of a cumulative counter, so only its rates need to be calculated.
            if (ChartDataCalculator.IsMonotonicCounter(_instrument) && (IsDelta || view == MetricChartView.Rate))
            {
                var (totals, rates) = SetCounterValues(trace, dimensions, view);
                if (IsDelta && view != MetricChartView.Rate)
                {
                    trace.Values = KeepObservationGaps(totals, rates);
                }
            }
            else if (_instrument.Type == OtlpInstrumentType.Histogram && IsDelta)
            {
                trace.Values = KeepObservationGaps(ChartDataCalculator.AccumulateWindowTotals(trace.Values), trace.Values);
            }

            // A leading bucket is fetched for rate calculations, but isn't part of the visible window.
            if (trace.Values.Skip(1).Any(value => value is not null))
            {
                traces.Add((group.Key, trace));
            }
        }

        return traces;
    }

    /// <summary>
    /// Gets the reading of each series, by its value of a tag. A reading is what the series adds to the instrument's summary:
    /// a current level or total, or what a delta counter or histogram recorded in the duration.
    /// </summary>
    /// <remarks>
    /// Known limitation: a tag value whose series have all stopped reporting a level has no reading, even when the graph shows
    /// its earlier values. This isn't addressed because it has no current level. The readings add up to the summary, and they
    /// wouldn't if the last level of a stopped series was included.
    /// </remarks>
    public ILookup<string?, double> GetTagReadings(string tag)
    {
        return GetReadings().ToLookup(reading => GetTagValue(reading.Dimension, tag), reading => reading.Value);

        IEnumerable<(DimensionScope Dimension, double Value)> GetReadings()
        {
            var isHistogram = _instrument.Type == OtlpInstrumentType.Histogram;
            if (!IsDelta || (!isHistogram && !ChartDataCalculator.IsMonotonicCounter(_instrument)))
            {
                return _calculator.GetLatestLevels(_dimensions, _time.Latest);
            }

            // Use the graph's intervals, including the unfinished one, so the readings add up to its total.
            var start = _graphEnd - _duration;
            var unfinishedIntervalEnd = _graphEnd + _calculator.IntervalDuration;
            // A histogram has to start before the end. One that was exported without a start time starts at its own end,
            // which can also be the end of imported data.
            var latestEnd = _time.Latest.AddTicks(1);
            var end = latestEnd < unfinishedIntervalEnd ? latestEnd : unfinishedIntervalEnd;
            return _dimensions.SelectMany(dimension =>
            {
                var hasValue = isHistogram
                    ? ChartDataCalculator.TryCalculatePoint([dimension], start, end, out var value)
                    : ChartDataCalculator.TryCalculateDeltaPoint([dimension], start, end, out value);
                return hasValue ? new[] { (dimension, value) } : [];
            });
        }
    }

    /// <summary>
    /// Calculates the values of a sparkline and the latest value shown with it, or <see langword="null"/> if there's no data.
    /// </summary>
    public SparklineValues? BuildSparkline()
    {
        // Histograms show their median. It's the most representative single value for a
        // distribution, and the full chart is one click away for P90/P99.
        var isHistogram = _instrument.Type == OtlpInstrumentType.Histogram;
        var data = BuildChart(isHistogram ? MetricChartView.Percentiles : MetricChartView.Values, _instrument.Name);

        // The unfinished interval shows as a misleading drop at the end of a sparkline.
        var values = data.GetSummaryTrace().Values[..^1];
        // The first reading can be too recent to be in a finished interval, but it's still the current level. Histograms and
        // delta counters don't have a level, so they have no value until an interval with data finishes.
        var latestValue = values.LastOrDefault(value => value is not null) ?? (isHistogram || IsDelta ? null : FindLatestLevel());
        if (latestValue is null)
        {
            return null;
        }

        // The form follows what the reader wants from each instrument type:
        // - Counters only ever grow, so a line of the running total says little. Bars of the
        //   change in each interval show the actual activity, e.g. when requests were made.
        // - Histograms are often sparse (no requests means no data), and a line drawn between rare
        //   points implies values that were never measured. A bar per interval with data doesn't.
        // - Gauges and up-down counters are levels, which is what a line shows best.
        if (isHistogram)
        {
            return new SparklineValues(latestValue, SparklineKind.Bars, values);
        }

        if (!ChartDataCalculator.IsMonotonicCounter(_instrument))
        {
            // The line shows the largest value in each interval, which can be higher than the current level.
            return new SparklineValues(FindLatestLevel() ?? latestValue, SparklineKind.Line, values);
        }

        // The bars have no scale, only relative heights, so they can be the increase per interval or per second.
        if (IsDelta)
        {
            // A delta counter has no running total to show. Its latest change is what the last bar shows, while the
            // chart value is only the largest export in that interval.
            var increases = _calculator.CalculateDeltaIncreases(_dimensions, _graphEnd)[..^1];
            return new SparklineValues(increases.LastOrDefault(value => value is not null), SparklineKind.Bars, increases);
        }

        // A cumulative counter uses the graph's rate because it accounts for app restarts and infrequent exports.
        // The largest total in the latest interval can be from before the app restarted, so it isn't used as the total.
        var rates = _calculator.CalculateCumulativeRates(_dimensions, _graphEnd)[..^1];
        return new SparklineValues(FindLatestLevel() ?? latestValue, SparklineKind.Bars, rates);
    }

    // The value of the dimension's tag, or null if it doesn't have the tag.
    private static string? GetTagValue(DimensionScope dimension, string tag) =>
        Array.Find(dimension.Attributes, attribute => attribute.Key == tag).Value;

    // Changes a counter's trace to the rates or totals of the view, and returns both.
    private (List<double?> Totals, List<double?> Rates) SetCounterValues(ChartTrace trace, List<DimensionScope> dimensions, MetricChartView view)
    {
        var (totals, rates) = _calculator.CalculateCounterSeries(dimensions, _graphEnd, _instrument.AggregationTemporality, trace.Values);

        trace.Values = view == MetricChartView.Rate ? ReplaceUnfinishedRate(rates, dimensions) : totals;
        return (totals, rates);
    }

    // Replaces the rate of the unfinished interval with the rate up to the end of the graph. It's left empty when nothing was
    // exported in the interval, so that a series that stopped reporting ends at its last finished interval.
    private List<double?> ReplaceUnfinishedRate(List<double?> rates, List<DimensionScope> dimensions) => rates[^1] is null
        ? rates
        : [.. rates[..^1], _calculator.CalculateLatestRate(dimensions, _time.GraphEnd, _instrument.AggregationTemporality)];

    // Known limitation: a filter that only matches series that have stopped reporting shows their last level as the current
    // value, while the filter's reading for the same tag value is empty. Whether a series stopped is decided by comparing it
    // with the others. This only has the series that match the filters, but the readings compare all of the instrument's.
    //
    // This isn't addressed because the last level is more useful than an empty summary above a graph that has values. An
    // instrument whose series have all stopped, such as when its app exits, also shows its last level.
    private double? FindLatestLevel() => _calculator.FindLatestLevel(_dimensions, _time.Latest);

    // Delta exports have no lifetime total, so their total is from the start of the visible range.
    private List<double?> GetObservationTotals(List<double?> counts) => IsDelta ? ChartDataCalculator.AccumulateWindowTotals(counts) : counts;

    // A cumulative total is a current value, like a counter's. The graph's last point isn't used because it only has the
    // series that exported in the latest interval, and series can export less often than that. A delta total comes from the graph.
    private double? GetObservationTotal(List<double?> counts) => IsDelta ? GetLatestTotal(GetObservationTotals(counts)) : FindLatestLevel();

    // The unfinished interval counts because everything in it already happened. Unlike a rate, a total isn't misleading
    // when the interval is only partly over.
    private static double? GetLatestTotal(List<double?> totals) => totals.LastOrDefault(value => value is not null);

    // The first point's interval ends at the left edge, so its values are from before the selected range.
    private static double? GetLatestInRange(List<double?> values) => values[1..^1].LastOrDefault(value => value is not null);

    private static List<double?> KeepObservationGaps(List<double?> totals, List<double?> observations) =>
        [.. totals.Select((total, index) => observations[index] is not null ? total : null)];
}

internal readonly record struct SparklineValues(double? LatestValue, SparklineKind Kind, List<double?> Values);
