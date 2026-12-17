// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;

namespace CiHealth;

internal static class CiHealthCollector
{
    public static async Task<JsonObject> CollectAsync(SeedConfig config, ICiHealthProvider provider, JsonObject? prior,
        DateTimeOffset cutoff, Action<string> reportStage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reportStage("discover-github-lanes");
        var discovery = await provider.DiscoverLanesAsync(config, cutoff, prior, cancellationToken).ConfigureAwait(false);
        var plan = new RefreshPlan(config, discovery.Lanes, prior, cutoff, provider.ShouldRetryEvidence);
        var delivery = new List<JsonObject>();
        var evidence = new JsonObject();
        foreach (var lane in plan.Lanes)
        {
            reportStage("collect-delivery-runs");
            Console.Error.WriteLine($"Collecting {lane.Lane.Id}: {lane.Days.Count} days ({(lane.Reuse ? "incremental" : "new population")}).");
            var observed = await provider.CollectLaneAsync(lane, cutoff, cancellationToken).ConfigureAwait(false);
            var runs = plan.MergeLane(lane, observed);
            delivery.AddRange(runs);
            if (lane.Lane.Diagnostics)
            {
                reportStage("collect-failure-evidence");
                foreach (var run in runs.Where(run => run["counted"]!.GetValue<bool>() &&
                    run["initial_conclusion"]?.GetValue<string>() == "failure"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = RefreshPlan.EvidenceKey(run);
                    var existing = plan.PriorEvidence[key]?.AsObject();
                    var untouched = lane.Reuse && !lane.Days.Contains(RefreshPlan.RunDay(run));
                    var record = untouched && existing is not null ? (JsonObject)existing.DeepClone() :
                        await provider.CollectFailureEvidenceAsync(run, existing, cutoff, cancellationToken).ConfigureAwait(false);
                    if (record is not null)
                    {
                        evidence.Add(key, record);
                    }
                }
            }
        }

        reportStage("collect-pr-runs");
        var pullRequests = plan.MergeLane(plan.PullRequests,
            await provider.CollectLaneAsync(plan.PullRequests, cutoff, cancellationToken).ConfigureAwait(false));
        cancellationToken.ThrowIfCancellationRequested();
        return plan.Build(delivery, pullRequests, evidence, discovery.ReleaseCoverage);
    }
}
