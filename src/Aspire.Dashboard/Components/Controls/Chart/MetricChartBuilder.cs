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
/// table, summary and sparklines all use it, so that they agree on what an instrument's values mean.
/// </summary>
internal sealed class MetricChartBuilder
{
    private readonly OtlpInstrumentSummary _instrument;
    private readonly List<DimensionScope> _dimensions;
    private readonly ChartDataCalculator _calculator;
    private readonly DateTimeOffset _graphEnd;
    private readonly DateTimeOffset _latestTime;
    private readonly Func<DateTimeOffset, DateTimeOffset> _toLocal;

    /// <param name="instrument">The instrument.</param>
    /// <param name="dimensions">The dimensions to show.</param>
    /// <param name="pointCount">The number of intervals in the duration.</param>
    /// <param name="duration">The duration to show.</param>
    /// <param name="graphEnd">The end of the last finished interval.</param>
    /// <param name="latestTime">The time to get the current level at. See <see cref="MetricDataTime.Latest"/>.</param>
    /// <param name="toLocal">Converts the times on the x-axis.</param>
    public MetricChartBuilder(
        OtlpInstrumentSummary instrument, List<DimensionScope> dimensions, int pointCount, TimeSpan duration,
        DateTimeOffset graphEnd, DateTimeOffset latestTime, Func<DateTimeOffset, DateTimeOffset> toLocal)
    {
        _instrument = instrument;
        _dimensions = dimensions;
        _calculator = new ChartDataCalculator(pointCount, duration);
        _graphEnd = graphEnd;
        _latestTime = latestTime;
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
        var data = BuildChart(view, name);
        if (view == MetricChartView.Percentiles)
        {
            // The percentiles already checked the bounds.
            var counts = _calculator.CalculateChartValues(_dimensions, _graphEnd, _toLocal, name, checkHistogramBounds: false);
            return (data, (GetLatestTotal(GetObservationTotals(counts.Traces.Single().Values)), GetLatestInRange(data.GetSummaryTrace().Values)));
        }

        var trace = data.Traces.Single();
        if (_instrument.Type == OtlpInstrumentType.Histogram)
        {
            trace.Values = GetObservationTotals(trace.Values);
            return (data, (GetLatestTotal(trace.Values), _calculator.FindLatestHistogramP50(_dimensions, _graphEnd)));
        }

        if (!ChartDataCalculator.IsMonotonicCounter(_instrument))
        {
            return (data, (FindLatestLevel(), null));
        }

        var (totals, rates) = _calculator.CalculateCounterSeries(_dimensions, _graphEnd, _instrument.AggregationTemporality, trace.Values);
        trace.Values = view == MetricChartView.Rate ? rates : totals;

        // A cumulative total is a current value, like a level. A delta total comes from the graph.
        return (data, (IsDelta ? GetLatestTotal(totals) : FindLatestLevel(), GetLatestInRange(rates)));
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
        foreach (var group in _dimensions.GroupBy(dimension => Array.Find(dimension.Attributes, attribute => attribute.Key == tag).Value, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var dimensions = group.ToList();
            var trace = _calculator.CalculateChartValues(dimensions, _graphEnd, _toLocal, getName(group.Key), checkHistogramBounds: false).Traces.Single();
            if (ChartDataCalculator.IsMonotonicCounter(_instrument))
            {
                var (totals, rates) = _calculator.CalculateCounterSeries(dimensions, _graphEnd, _instrument.AggregationTemporality, trace.Values);
                trace.Values = view == MetricChartView.Rate ? rates
                    : IsDelta ? KeepObservationGaps(totals, rates)
                    : totals;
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
        var latestValue = values.LastOrDefault(value => value is not null);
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

    private double? FindLatestLevel() => _calculator.FindLatestLevel(_dimensions, _latestTime);

    // Delta exports have no lifetime total, so their total is from the start of the visible range.
    private List<double?> GetObservationTotals(List<double?> counts) => IsDelta ? ChartDataCalculator.AccumulateWindowTotals(counts) : counts;

    // The final point extends the line to the edge of the graph, but represents an unfinished interval.
    private static double? GetLatestTotal(List<double?> totals) => totals[..^1].LastOrDefault(value => value is not null);

    // The first point's interval ends at the left edge, so its values are from before the selected range.
    private static double? GetLatestInRange(List<double?> values) => values[1..^1].LastOrDefault(value => value is not null);

    private static List<double?> KeepObservationGaps(List<double?> totals, List<double?> observations) =>
        [.. totals.Select((total, index) => observations[index] is not null ? total : null)];
}

internal readonly record struct SparklineValues(double? LatestValue, SparklineKind Kind, List<double?> Values);
