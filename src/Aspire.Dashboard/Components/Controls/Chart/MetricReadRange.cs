// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// The range and resolution of the data points to read for a chart or sparkline.
/// </summary>
internal readonly record struct MetricReadRange(DateTime StartTime, DateTime EndTime, TimeSpan DataPointInterval, TimeSpan HistoryDuration)
{
    /// <param name="graphEnd">The end of the last interval shown, which can be a whole interval before <paramref name="latestTime"/>.</param>
    /// <param name="latestTime">The time to read up to. See <see cref="MetricDataTime.Latest"/>.</param>
    /// <param name="duration">The duration to show.</param>
    public static MetricReadRange Create(DateTimeOffset graphEnd, DateTimeOffset latestTime, TimeSpan duration)
    {
        var dataPointInterval = MetricDataPointInterval.Get(duration);

        // Histograms need one preceding rollup to calculate bucket count changes at the beginning of the chart.
        var historyDuration = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, dataPointInterval.Ticks));
        // Start from the graph's end so the first interval is complete. A 1 hour chart at 12:01:50 has 2 minute intervals and
        // shows 11:00:00 to 12:00:00, so an hour before the latest time would be too late.
        var startTime = graphEnd.UtcDateTime.Subtract(duration + historyDuration);
        return new MetricReadRange(startTime, latestTime.UtcDateTime, dataPointInterval, historyDuration);
    }
}
