// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Otlp.Storage;

/// <summary>
/// One call from a resource to another, as a trace recorded it.
/// </summary>
internal readonly record struct ResourceFlowCall(
    long SourceResourceId,
    long TargetResourceId,
    string TraceId,
    DateTime StartTime,
    TimeSpan Duration,
    bool IsError,
    bool IsAsync);

/// <summary>
/// The calls from one resource to another, summarized.
/// </summary>
internal sealed record ResourceFlowSummary(
    long SourceResourceId,
    long TargetResourceId,
    int CallCount,
    int ErrorCount,
    bool IsAsync,
    double CallsPerMinute,
    TimeSpan AverageDuration,
    TimeSpan MedianDuration,
    TimeSpan P95Duration,
    TimeSpan MaxDuration,
    DateTime LastCallTime,
    string LatestTraceId,
    string? LatestFailedTraceId);

internal static class ResourceFlowAggregator
{
    // A rate over a very short interval says little. This is also the interval used when every call is at one instant.
    private static readonly TimeSpan s_minimumRateInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Summarizes calls for each pair of resources, the busiest pair first.
    /// </summary>
    /// <param name="calls">The calls, in any order.</param>
    /// <param name="windowStart">The start of the window the calls were read for.</param>
    /// <param name="windowEnd">The end of the window the calls were read for.</param>
    public static List<ResourceFlowSummary> Summarize(IEnumerable<ResourceFlowCall> calls, DateTime windowStart, DateTime windowEnd)
    {
        var groups = new Dictionary<(long Source, long Target), Group>();
        var oldestCall = DateTime.MaxValue;
        foreach (var call in calls)
        {
            if (!groups.TryGetValue((call.SourceResourceId, call.TargetResourceId), out var group))
            {
                group = new Group();
                groups.Add((call.SourceResourceId, call.TargetResourceId), group);
            }

            group.Add(call);
            if (call.StartTime < oldestCall)
            {
                oldestCall = call.StartTime;
            }
        }

        // The calls cover only part of the window when the application is younger than the window or when the oldest
        // calls were left out. Dividing by the whole window would understate how busy the resources are.
        var rateInterval = TimeSpan.Zero;
        if (groups.Count > 0)
        {
            rateInterval = windowEnd - (oldestCall > windowStart ? oldestCall : windowStart);
            if (rateInterval < s_minimumRateInterval)
            {
                rateInterval = s_minimumRateInterval;
            }
        }

        var summaries = new List<ResourceFlowSummary>(groups.Count);
        foreach (var ((source, target), group) in groups)
        {
            var durations = group.Durations;
            durations.Sort();
            var totalTicks = 0L;
            foreach (var duration in durations)
            {
                totalTicks += duration.Ticks;
            }

            summaries.Add(new ResourceFlowSummary(
                source,
                target,
                group.CallCount,
                group.ErrorCount,
                // A pair with some messages and some requests is shown as what most of its calls are.
                IsAsync: group.AsyncCount * 2 > group.CallCount,
                CallsPerMinute: group.CallCount / rateInterval.TotalMinutes,
                AverageDuration: TimeSpan.FromTicks(totalTicks / durations.Count),
                MedianDuration: GetPercentile(durations, 0.5),
                P95Duration: GetPercentile(durations, 0.95),
                MaxDuration: durations[^1],
                group.LastCallTime,
                group.LatestTraceId!,
                group.LatestFailedTraceId));
        }

        return summaries
            .OrderByDescending(summary => summary.CallCount)
            .ThenBy(summary => summary.SourceResourceId)
            .ThenBy(summary => summary.TargetResourceId)
            .ToList();
    }

    // Nearest rank, the way the overview's activity summary computes percentiles.
    private static TimeSpan GetPercentile(List<TimeSpan> sortedDurations, double percentile)
    {
        var index = (int)Math.Ceiling(percentile * sortedDurations.Count) - 1;
        return sortedDurations[Math.Clamp(index, 0, sortedDurations.Count - 1)];
    }

    private sealed class Group
    {
        private DateTime _lastFailedCallTime = DateTime.MinValue;

        public List<TimeSpan> Durations { get; } = [];
        public int CallCount => Durations.Count;
        public int ErrorCount { get; private set; }
        public int AsyncCount { get; private set; }
        public DateTime LastCallTime { get; private set; } = DateTime.MinValue;
        public string? LatestTraceId { get; private set; }
        public string? LatestFailedTraceId { get; private set; }

        public void Add(ResourceFlowCall call)
        {
            Durations.Add(call.Duration);
            if (call.IsAsync)
            {
                AsyncCount++;
            }

            if (LatestTraceId is null || call.StartTime > LastCallTime)
            {
                LastCallTime = call.StartTime;
                LatestTraceId = call.TraceId;
            }

            if (call.IsError)
            {
                ErrorCount++;
                if (LatestFailedTraceId is null || call.StartTime > _lastFailedCallTime)
                {
                    _lastFailedCallTime = call.StartTime;
                    LatestFailedTraceId = call.TraceId;
                }
            }
        }
    }
}
