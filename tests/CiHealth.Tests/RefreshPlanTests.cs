// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Xunit;

namespace CiHealth.Tests;

public class RefreshPlanTests
{
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-12-14T17:00:00Z");

    [Fact]
    public void AChangedLaneBackfillsWithoutDiscardingOtherPopulations()
    {
        var prior = Load();
        var lanes = FixtureLanes(prior);
        lanes[1] = lanes[1] with { Workflow = "other-outerloop.yml" };
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);

        var plan = new RefreshPlan(config, lanes, prior, s_now, GitHubSource.ShouldRetryEvidence);

        Assert.Equal([3, 90, 3, 3], plan.Lanes.Select(lane => lane.Days.Count));
        Assert.Equal(3, plan.PullRequests.Days.Count);
        var row = Assert.Single(plan.MergeLane(plan.Lanes[0], []));
        Assert.Equal(9007199254740993L, row["id"]!.GetValue<long>());
        Assert.NotNull(plan.PriorEvidence[RefreshPlan.EvidenceKey(row)]);
        Assert.Empty(plan.MergeLane(plan.Lanes[1], []));
    }

    [Fact]
    public void WeeklyRecheckLeavesOneRetainedDayUntouchedAtMinimumRetention()
    {
        var prior = Load();
        var plan = new RefreshPlan(new SeedConfig(7, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []),
            FixtureLanes(prior), prior, s_now.AddDays(7), GitHubSource.ShouldRetryEvidence);

        Assert.All(plan.Lanes.Append(plan.PullRequests), lane => Assert.Equal(26, lane.Days.Count));
    }

    [Fact]
    public void ExistingSeedCannotSilentlyRebuildEveryPopulation()
    {
        var prior = Load();
        var incompatible = FixtureLanes(prior).Select(lane => lane with { Workflow = "changed.yml" }).ToArray();
        var config = new SeedConfig(90, new Population("github-pr-ci", "changed.yml", "pull_request", null, false), []);

        Assert.Throws<InvalidDataException>(() => new RefreshPlan(config, incompatible, prior, s_now, GitHubSource.ShouldRetryEvidence));
    }

    [Fact]
    public void MissingObservedRunCarriesForwardCountAndEvidence()
    {
        var prior = Load();
        var state = prior["state"]!;
        var run = state["records"]![0]!;
        foreach (var field in new[] { "created_at", "initial_started_at", "initial_completed_at" })
        {
            run[field] = "2026-12-14T01:00:00Z";
            state["evidence"]!["attempts"]!["github:9007199254740993:1"]![field] = run[field]!.DeepClone();
        }
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);
        var plan = new RefreshPlan(config, FixtureLanes(prior), prior, s_now, GitHubSource.ShouldRetryEvidence);

        var carried = Assert.Single(plan.MergeLane(plan.Lanes[0], []));
        Assert.True(carried["counted"]!.GetValue<bool>());
        Assert.Equal("carried_forward_unverified", carried["source_refresh"]!["status"]!.GetValue<string>());
        Assert.Null(carried["source_refresh"]!["last_verified_full_refresh"]);
        Assert.NotNull(plan.PriorEvidence[RefreshPlan.EvidenceKey(carried)]);
    }

    [Fact]
    public void IncompleteArchiveReschedulesAnOlderDayUntilTheRetryBudgetIsSpent()
    {
        var prior = Load();
        var row = prior["state"]!["records"]![0]!.AsObject();
        var day = RefreshPlan.RunDay(row);
        var attempt = prior["state"]!["evidence"]!["attempts"]![RefreshPlan.EvidenceKey(row)]!;
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);
        var lanes = FixtureLanes(prior);

        Assert.DoesNotContain(day, new RefreshPlan(config, lanes, prior, s_now, GitHubSource.ShouldRetryEvidence).Lanes[0].Days);
        attempt["incomplete_reasons"] = new JsonArray("malformed_archive");
        Assert.Contains(day, new RefreshPlan(config, lanes, prior, s_now, GitHubSource.ShouldRetryEvidence).Lanes[0].Days);
        attempt["retry_count"] = 3;
        Assert.DoesNotContain(day, new RefreshPlan(config, lanes, prior, s_now, GitHubSource.ShouldRetryEvidence).Lanes[0].Days);
    }

    [Fact]
    public async Task CollectorKeepsUntouchedEvidenceAndDoesNotPublishIncompleteCoverage()
    {
        var prior = Load();
        var lanes = FixtureLanes(prior);
        var row = prior["state"]!["records"]![0]!.AsObject();
        var key = RefreshPlan.EvidenceKey(row);
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);
        var token = TestContext.Current.CancellationToken;

        var result = await CiHealthCollector.CollectAsync(config, new EmptyProvider(lanes, Fail: false), prior, s_now, _ => { }, token);
        Assert.True(JsonNode.DeepEquals(row, Assert.Single(result["state"]!["records"]!.AsArray())));
        Assert.True(JsonNode.DeepEquals(prior["state"]!["evidence"]!["attempts"]![key],
            result["state"]!["evidence"]!["attempts"]![key]));
        Assert.Contains("2026-12-14", result["state"]!["complete_dates"]!.AsArray().Select(day => day!.GetValue<string>()));

        await Assert.ThrowsAsync<IOException>(() =>
            CiHealthCollector.CollectAsync(config, new EmptyProvider(lanes, Fail: true), prior, s_now, _ => { }, token));
    }

    private sealed record EmptyProvider(IReadOnlyList<Population> Lanes, bool Fail) : ICiHealthProvider
    {
        public Task<IReadOnlyList<Population>> DiscoverLanesAsync(SeedConfig config, DateTimeOffset cutoff, JsonObject? prior,
            CancellationToken cancellationToken) => Task.FromResult(Lanes);

        public Task<IReadOnlyList<JsonObject>> CollectLaneAsync(LaneRefresh work, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            Fail ? Task.FromException<IReadOnlyList<JsonObject>>(new IOException("One day was not observed.")) :
                Task.FromResult<IReadOnlyList<JsonObject>>([]);

        public bool ShouldRetryEvidence(JsonObject run, JsonObject prior, DateTimeOffset cutoff) => false;

        public Task<JsonObject?> CollectFailureEvidenceAsync(JsonObject run, JsonObject? prior, DateTimeOffset cutoff,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Untouched evidence should not be fetched.");
    }

    private static JsonObject Load() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json")))!.AsObject();

    private static Population[] FixtureLanes(JsonObject prior) =>
        prior["state"]!["identity"]!["lanes"]!.AsArray().Select(lane => new Population(
            lane!["id"]!.GetValue<string>(), lane["workflow"]!.GetValue<string>(), lane["event"]!.GetValue<string>(),
            lane["branch"]!.GetValue<string>(), lane["diagnostics"]!.GetValue<bool>())).ToArray();
}
