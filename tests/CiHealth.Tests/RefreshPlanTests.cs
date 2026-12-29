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
    public void RechecksPreviousRerunWindowAfterLongGap()
    {
        var prior = Load();
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);
        var plan = new RefreshPlan(config, FixtureLanes(prior), prior, s_now.AddDays(35), GitHubSource.ShouldRetryEvidence);

        Assert.All(plan.Lanes.Append(plan.PullRequests), lane =>
        {
            Assert.Contains(new DateOnly(2026, 12, 14), lane.Days);
            Assert.Contains(new DateOnly(2026, 11, 13), lane.Days);
            Assert.DoesNotContain(new DateOnly(2026, 11, 12), lane.Days);
        });
    }

    [Fact]
    public void WeeklyReconciliationRechecksAnUncountedRunWithinThePreviousRerunHorizon()
    {
        var prior = Load();
        var run = prior["state"]!["records"]![0]!.AsObject();
        run["created_at"] = "2026-12-14T01:00:00Z";
        run["final_status"] = "completed";
        run["final_conclusion"] = "cancelled";
        run["latest_attempt"] = 1;
        run["initial_attempt"] = null;
        run["initial_conclusion"] = null;
        run["counted"] = false;

        var laneId = run["lane_id"]!.GetValue<string>();
        var coverage = prior["state"]!["coverage"]![laneId]!;
        coverage["last_full_reconciliation"] = "2027-01-11";
        coverage["date_observed_at"]!["2026-12-14"] = "2026-12-15T00:00:00Z";
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);

        // The run was reconciled at age 28, then rerun successfully at age 29.
        // At age 35 it is outside the current 30-day window but still retained.
        var plan = new RefreshPlan(config, FixtureLanes(prior), prior, s_now.AddDays(35), GitHubSource.ShouldRetryEvidence);

        var lane = Assert.Single(plan.Lanes, item => item.Lane.Id == laneId);
        Assert.Contains(new DateOnly(2026, 12, 14), lane.Days);
    }

    [Fact]
    public void WeeklyReconciliationIncludesThirtyDayBoundaryWithoutRefreshingOldestDay()
    {
        var prior = Load();
        var lanes = FixtureLanes(prior);
        var pr = new Population("github-pr-ci", "ci.yml", "pull_request", null, false);
        var cutoff = s_now.AddDays(7);
        var boundary = DateOnly.FromDateTime(cutoff.UtcDateTime).AddDays(-30);

        var longer = new RefreshPlan(new SeedConfig(90, pr, []), lanes, prior, cutoff, GitHubSource.ShouldRetryEvidence);
        Assert.All(longer.Lanes.Append(longer.PullRequests), lane => Assert.Contains(boundary, lane.Days));

        var shortest = new RefreshPlan(new SeedConfig(31, pr, []), lanes, prior, cutoff, GitHubSource.ShouldRetryEvidence);
        Assert.All(shortest.Lanes.Append(shortest.PullRequests), lane => Assert.DoesNotContain(boundary, lane.Days));
    }

    [Fact]
    public void WeeklyReconciliationWithThirtyFiveDaysKeepsTheOldestDay()
    {
        var prior = Load();
        var cutoff = s_now.AddDays(7);
        var plan = new RefreshPlan(new SeedConfig(35, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []),
            FixtureLanes(prior), prior, cutoff, GitHubSource.ShouldRetryEvidence);
        var oldest = DateOnly.FromDateTime(cutoff.UtcDateTime).AddDays(-34);

        Assert.All(plan.Lanes.Append(plan.PullRequests), lane =>
        {
            Assert.Equal(34, lane.Days.Count);
            Assert.DoesNotContain(oldest, lane.Days);
        });
    }

    [Fact]
    public async Task OneLaneFillsItsCoverageGapWithoutRestampingOtherLanes()
    {
        const string missingDate = "2026-10-01";
        var prior = Load();
        var lanes = FixtureLanes(prior);
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), []);
        var coverage = prior["state"]!["coverage"]!;
        coverage[lanes[1].Id]!["date_observed_at"]!.AsObject().Remove(missingDate);

        var result = await CiHealthCollector.CollectAsync(config, new EmptyProvider(lanes, Fail: false), prior, s_now,
            _ => { }, TestContext.Current.CancellationToken);

        var refreshed = result["state"]!["coverage"]!;
        Assert.Equal("2026-12-14T17:00:00Z", refreshed[lanes[1].Id]!["date_observed_at"]![missingDate]!.GetValue<string>());
        Assert.Equal("2026-12-14T14:00:00Z", refreshed[lanes[0].Id]!["date_observed_at"]![missingDate]!.GetValue<string>());
        Assert.Equal("2026-12-14T14:00:00Z", refreshed[config.PullRequests.Id]!["date_observed_at"]![missingDate]!.GetValue<string>());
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
            state["evidence"]!["attempts"]![RefreshPlan.EvidenceKey(run.AsObject())]![field] = run[field]!.DeepClone();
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
        var retry = new RefreshPlan(config, lanes, prior, s_now, GitHubSource.ShouldRetryEvidence);
        Assert.Contains(day, retry.Lanes[0].Days);
        Assert.DoesNotContain(day, retry.Lanes[1].Days);
        Assert.DoesNotContain(day, retry.PullRequests.Days);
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
        Assert.Equal(s_now, DateTimeOffset.Parse(result["state"]!["coverage"]![lanes[0].Id]!["date_observed_at"]!
            ["2026-12-14"]!.GetValue<string>()));

        await Assert.ThrowsAsync<IOException>(() =>
            CiHealthCollector.CollectAsync(config, new EmptyProvider(lanes, Fail: true), prior, s_now, _ => { }, token));
    }

    private sealed record EmptyProvider(IReadOnlyList<Population> Lanes, bool Fail) : ICiHealthProvider
    {
        public Task<LaneDiscovery> DiscoverLanesAsync(SeedConfig config, DateTimeOffset cutoff, JsonObject? prior,
            CancellationToken cancellationToken) => Task.FromResult(new LaneDiscovery(Lanes, new JsonObject()));

        public Task<IReadOnlyList<JsonObject>> CollectLaneAsync(LaneRefresh work, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            Fail ? Task.FromException<IReadOnlyList<JsonObject>>(new IOException("One day was not observed.")) :
                Task.FromResult<IReadOnlyList<JsonObject>>([]);

        public bool ShouldRetryEvidence(JsonObject run, JsonObject prior, DateTimeOffset cutoff) => false;

        public Task<JsonObject?> CollectFailureEvidenceAsync(JsonObject run, JsonObject? prior, DateTimeOffset cutoff,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Untouched evidence should not be fetched.");
    }

    private static JsonObject Load() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "github-seed-v3.json")))!.AsObject();

    private static Population[] FixtureLanes(JsonObject prior) =>
        prior["state"]!["identity"]!["lanes"]!.AsArray().Select(lane => new Population(
            lane!["id"]!.GetValue<string>(), lane["workflow"]!.GetValue<string>(), lane["event"]!.GetValue<string>(),
            lane["branch"]!.GetValue<string>(), lane["diagnostics"]!.GetValue<bool>())).ToArray();
}
