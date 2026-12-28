// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// The range and resolution of the data points to read for a chart or sparkline.
/// </summary>
internal readonly record struct MetricReadRange(DateTime StartTime, DateTime EndTime, TimeSpan DataPointInterval, TimeSpan HistoryDuration)
{
    public static MetricReadRange Create(DateTime endTime, TimeSpan duration)
    {
        var dataPointInterval = MetricDataPointInterval.Get(duration);

        // Histograms need one preceding rollup to calculate bucket count changes at the beginning of the chart.
        var historyDuration = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, dataPointInterval.Ticks));
        return new MetricReadRange(endTime.Subtract(duration + historyDuration), endTime, dataPointInterval, historyDuration);
    }
}
