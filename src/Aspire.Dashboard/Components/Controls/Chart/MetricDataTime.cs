// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// The times that metrics are shown at: the end of the data, the time metrics were paused or the current time.
/// </summary>
/// <param name="GraphEnd">The end of the graph. For live metrics it's slightly in the past.</param>
/// <param name="Latest">
/// The time to read data and current levels at. Unlike the graph, they don't wait for an interval to finish or allow for
/// delayed metrics.
/// </param>
/// <param name="IsImported">Whether the data is imported, which ends at its last export rather than at a time.</param>
internal readonly record struct MetricDataTime(DateTimeOffset GraphEnd, DateTimeOffset Latest, bool IsImported)
{
    // Compensates for the delay in receiving metrics from services.
    private static readonly TimeSpan s_receiveDelay = TimeSpan.FromSeconds(1);

    /// <param name="dataEndTime">The end of imported data, which is historical. It's <see langword="null"/> for live data.</param>
    /// <param name="pauseManager">Provides the time metrics were paused.</param>
    /// <param name="timeProvider">Provides the current time.</param>
    public static MetricDataTime Get(DateTimeOffset? dataEndTime, PauseManager pauseManager, TimeProvider timeProvider)
    {
        if (dataEndTime is { } endTime)
        {
            return new MetricDataTime(endTime, endTime, IsImported: true);
        }

        if (pauseManager.AreMetricsPaused(out var pausedAt))
        {
            return new MetricDataTime(pausedAt.Value, pausedAt.Value, IsImported: false);
        }

        var now = timeProvider.GetUtcNow();
        return new MetricDataTime(now.Subtract(s_receiveDelay), now, IsImported: false);
    }

    /// <summary>
    /// Gets the end of the last finished interval, at or before <see cref="GraphEnd"/>.
    /// </summary>
    public DateTimeOffset GetLastIntervalEnd(TimeSpan interval)
    {
        // Imported data has no unfinished interval. Rounding down would leave its last export out of the finished ones.
        //
        // Known limitation: the stored data is grouped at multiples of its own interval, which imported data's intervals don't
        // line up with. A delta total can include up to one stored interval from before the range, such as 1s of a 5 minute
        // chart. This isn't addressed because the difference is small, and rounding up instead would make the last rate too
        // low by including time without data.
        if (IsImported)
        {
            return GraphEnd;
        }

        // Round down to a multiple of the interval, e.g. 12:00:47 to 12:00:40 for 10s intervals. Intervals then stay the
        // same as time passes, and views that open at different times, such as the graph and table, group data the same way.
        return new DateTimeOffset(GraphEnd.UtcTicks - (GraphEnd.UtcTicks % interval.Ticks), TimeSpan.Zero);
    }
}
