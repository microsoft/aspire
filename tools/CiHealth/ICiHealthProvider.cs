// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;

namespace CiHealth;

internal sealed record LaneDiscovery(IReadOnlyList<Population> Lanes, JsonObject ReleaseCoverage);

internal interface ICiHealthProvider
{
    Task<LaneDiscovery> DiscoverLanesAsync(SeedConfig config, DateTimeOffset cutoff, JsonObject? prior,
        CancellationToken cancellationToken);

    // An empty result means every requested day was observed and had no runs.
    // Throw on incomplete collection so the planner cannot mark those days covered.
    Task<IReadOnlyList<JsonObject>> CollectLaneAsync(LaneRefresh work, DateTimeOffset cutoff, CancellationToken cancellationToken);

    bool ShouldRetryEvidence(JsonObject run, JsonObject prior, DateTimeOffset cutoff);

    Task<JsonObject?> CollectFailureEvidenceAsync(JsonObject run, JsonObject? prior, DateTimeOffset cutoff,
        CancellationToken cancellationToken);
}
