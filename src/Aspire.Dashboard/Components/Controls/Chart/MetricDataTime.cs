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
/// <param name="IsFrozen">Whether time doesn't move forward.</param>
internal readonly record struct MetricDataTime(DateTimeOffset GraphEnd, DateTimeOffset Latest, bool IsFrozen)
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
            return new MetricDataTime(endTime, endTime, IsFrozen: true);
        }

        if (pauseManager.AreMetricsPaused(out var pausedAt))
        {
            return new MetricDataTime(pausedAt.Value, pausedAt.Value, IsFrozen: true);
        }

        var now = timeProvider.GetUtcNow();
        return new MetricDataTime(now.Subtract(s_receiveDelay), now, IsFrozen: false);
    }
}
