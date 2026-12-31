// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// Creates the rows of the metric table, oldest first, from the same data as the graph.
/// </summary>
internal static class MetricTableRows
{
    /// <summary>
    /// Creates a row for each value.
    /// </summary>
    /// <param name="traces">The series: one for each tag value when split, otherwise one for all dimensions combined.</param>
    /// <param name="xValues">The time of each value.</param>
    /// <param name="isSplit">Whether the instrument is split by a tag.</param>
    /// <param name="onlyShowChanges">Whether to leave out values that are the same as the previous row of the series.</param>
    public static List<MetricViewBase> CreateValueRows(List<ChartTrace> traces, List<DateTimeOffset> xValues, bool isSplit, bool onlyShowChanges)
    {
        var rows = new List<MetricViewBase>();

        // The first value of a split series has nothing to compare with, so it has no direction. Combined values start from
        // zero, so the first one is shown as an increase.
        var previousValues = new double?[traces.Count];
        if (!isSplit)
        {
            Array.Fill(previousValues, 0d);
        }

        // The first interval is before the visible range. A series must not get a row for it when the graph doesn't show it.
        for (var i = isSplit ? 1 : 0; i < xValues.Count; i++)
        {
            // The grid shows the newest row first. Reverse the series so tag values at the same time are in ascending order.
            for (var series = traces.Count - 1; series >= 0; series--)
            {
                var trace = traces[series];
                if (trace.Values[i] is not { } value)
                {
                    continue;
                }

                var difference = value - previousValues[series];
                if (onlyShowChanges && !IsChange(difference))
                {
                    continue;
                }

                previousValues[series] = value;
                rows.Add(new MetricValueView
                {
                    DateTime = xValues[i],
                    TagValue = isSplit ? trace.Name : null,
                    SplitSeriesIndex = trace.SplitSeriesIndex,
                    Value = value,
                    ValueChange = GetDirection(difference),
                    Exemplars = []
                });
            }
        }

        return rows;
    }

    /// <summary>
    /// Creates a row with the percentiles and exemplars of each interval.
    /// </summary>
    public static List<MetricViewBase> CreatePercentileRows(List<ChartTrace> traces, List<DateTimeOffset> xValues, List<ChartExemplar> exemplars, bool onlyShowChanges)
    {
        var rows = new List<MetricViewBase>();
        HistogramMetricView? previous = null;

        for (var i = 0; i < xValues.Count; i++)
        {
            var percentiles = new SortedDictionary<int, (string Name, double? Value, ValueDirectionChange? Direction)>();
            var hasValue = false;
            var hasChange = false;
            foreach (var trace in traces)
            {
                var percentile = trace.Percentile!.Value;
                var value = trace.Values[i];
                var previousValue = previous?.Percentiles[percentile].Value;
                hasValue |= value is not null;
                // A first value of zero is a change. Without a row for it, its exemplars might have no row to be added to.
                hasChange |= IsChange(value - previousValue);
                percentiles.Add(percentile, (trace.Name, value, GetDirection(value - (previousValue ?? 0))));
            }

            // Incompatible bounds can leave valid exemplars without percentile values.
            // Keep their interval visible, but still omit empty chart windows.
            if (!hasValue && !exemplars.Exists(exemplar => IsExemplarInInterval(
                exemplar,
                startTime: i > 0 ? xValues[i - 1] : null,
                endTime: i < xValues.Count - 1 ? xValues[i] : null)))
            {
                continue;
            }

            if (onlyShowChanges && !hasChange)
            {
                continue;
            }

            previous = new HistogramMetricView { DateTime = xValues[i], Percentiles = percentiles, Exemplars = [] };
            rows.Add(previous);
        }

        // Exemplars are added after the rows are created because an interval without a row, e.g. unchanged data, adds its
        // exemplars to the next one.
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].Exemplars.AddRange(exemplars.Where(exemplar => IsExemplarInInterval(
                exemplar,
                startTime: i > 0 ? rows[i - 1].DateTime : null,
                endTime: i < rows.Count - 1 ? rows[i].DateTime : null)));
        }

        Debug.Assert(exemplars.Count == rows.Sum(row => row.Exemplars.Count), $"Expected {exemplars.Count} exemplars but got {rows.Sum(row => row.Exemplars.Count)} exemplars.");
        return rows;
    }

    private static bool IsExemplarInInterval(ChartExemplar exemplar, DateTimeOffset? startTime, DateTimeOffset? endTime)
    {
        return (startTime is null || exemplar.Start >= startTime.Value) &&
            (endTime is null || exemplar.Start < endTime.Value);
    }

    // The limit is an arbitrarily small number. A missing value is a change.
    //
    // Known limitation: smaller changes are left out when the table only shows changes, even though the graph shows them. A
    // counter that goes up by 0.01 in 24 minutes has a rate of about 0.000007 per second, so it might have no rows at all.
    //
    // This isn't addressed because values this small are unlikely, and turning off "Only show value updates" shows them. A
    // counter of whole numbers isn't affected by its rate being low: 1 in 24 minutes is about 0.0007 per second.
    private static bool IsChange(double? difference) => difference is not { } value || Math.Abs(value) >= 0.00002;

    private static ValueDirectionChange? GetDirection(double? difference) => difference switch
    {
        null => null,
        > 0 => ValueDirectionChange.Up,
        < 0 => ValueDirectionChange.Down,
        _ => ValueDirectionChange.Constant
    };
}

// Keep these types outside the table component: Blazor's component preservation includes nested types and
// would otherwise retain Enum.GetValues(Type), which requires dynamic code under Native AOT.
internal abstract record MetricViewBase
{
    public required DateTimeOffset DateTime { get; init; }
    public int? SplitSeriesIndex { get; init; }
    public required List<ChartExemplar> Exemplars { get; init; }
}

internal sealed record MetricValueView : MetricViewBase
{
    public string? TagValue { get; init; }
    public required double Value { get; init; }
    public required ValueDirectionChange? ValueChange { get; init; }
}

internal sealed record HistogramMetricView : MetricViewBase
{
    public required SortedDictionary<int, (string Name, double? Value, ValueDirectionChange? Direction)> Percentiles { get; init; }
}

/// <summary>
/// Describes how a metric value changed relative to its previous value.
/// </summary>
internal enum ValueDirectionChange
{
    /// <summary>
    /// The value increased.
    /// </summary>
    Up,

    /// <summary>
    /// The value decreased.
    /// </summary>
    Down,

    /// <summary>
    /// The value did not change.
    /// </summary>
    Constant
}
