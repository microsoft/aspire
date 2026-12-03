// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Frozen;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;

namespace Aspire.Dashboard.Model;

/// <summary>
/// The latest request activity of each resource in the resource list, and a notification when it changes.
/// </summary>
public sealed class ResourcePaneActivityStore
{
    internal FrozenDictionary<ResourceKey, ResourcePaneActivitySnapshot> Snapshots { get; private set; } = FrozenDictionary<ResourceKey, ResourcePaneActivitySnapshot>.Empty;

    /// <summary>
    /// Raised after the snapshots are replaced.
    /// </summary>
    public event Action? Changed;

    internal ResourcePaneActivitySnapshot? GetSnapshot(ResourceKey key) => Snapshots.GetValueOrDefault(key);

    internal void Update(FrozenDictionary<ResourceKey, ResourcePaneActivitySnapshot> snapshots)
    {
        Snapshots = snapshots;
        Changed?.Invoke();
    }

    internal void Clear() => Update(FrozenDictionary<ResourceKey, ResourcePaneActivitySnapshot>.Empty);
}

internal sealed record ResourcePaneActivitySnapshot(
    ResourcePaneActivity Activity, DateTime WindowStart, DateTime WindowEnd, DateTime Refreshed, bool Sampled);

internal sealed record ResourcePaneActivity(int TraceCount, int FailedTraceCount, TimeSpan? P95, int DurationSampleCount, DateTime LatestStartTime)
{
    internal static IReadOnlyDictionary<ResourceKey, ResourcePaneActivity> Summarize(GetRequestSpansResponse response) =>
        response.Items.GroupBy(span => span.Resource.ResourceKey).ToDictionary(group => group.Key, group =>
        {
            var durations = group.Select(span => span.Duration).Where(duration => duration >= TimeSpan.Zero).Order().ToArray();
            // Use nearest-rank p95, matching the application summary. These are server/consumer
            // spans, not whole-trace durations or an instrument's histogram percentiles.
            // Twenty valid durations give the empirical distribution its first 5% tail sample.
            // Smaller sets still show activity/failures, but do not imply a meaningful p95.
            var p95 = durations.Length >= 20
                ? (TimeSpan?)durations[(int)Math.Ceiling(durations.Length * 0.95) - 1]
                : null;
            return new ResourcePaneActivity(
                group.Select(span => span.TraceId).Distinct(StringComparers.OtlpTraceId).Count(),
                group.Where(span => span.Status == OtlpSpanStatusCode.Error).Select(span => span.TraceId).Distinct(StringComparers.OtlpTraceId).Count(),
                p95,
                durations.Length,
                group.Max(span => span.StartTime));
        });
}
