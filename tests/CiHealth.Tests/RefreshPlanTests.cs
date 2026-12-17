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

        var plan = new RefreshPlan(config, lanes, prior, s_now);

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
            FixtureLanes(prior), prior, s_now.AddDays(7));

        Assert.All(plan.Lanes.Append(plan.PullRequests), lane => Assert.Equal(26, lane.Days.Count));
    }

    [Fact]
    public void ExistingSeedCannotSilentlyRebuildEveryPopulation()
    {
        var prior = Load();
        var incompatible = FixtureLanes(prior).Select(lane => lane with { Workflow = "changed.yml" }).ToArray();
        var config = new SeedConfig(90, new Population("github-pr-ci", "changed.yml", "pull_request", null, false), []);

        Assert.Throws<InvalidDataException>(() => new RefreshPlan(config, incompatible, prior, s_now));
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
        var plan = new RefreshPlan(config, FixtureLanes(prior), prior, s_now);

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

        Assert.DoesNotContain(day, new RefreshPlan(config, lanes, prior, s_now).Lanes[0].Days);
        attempt["incomplete_reasons"] = new JsonArray("malformed_archive");
        Assert.Contains(day, new RefreshPlan(config, lanes, prior, s_now).Lanes[0].Days);
        attempt["retry_count"] = 3;
        Assert.DoesNotContain(day, new RefreshPlan(config, lanes, prior, s_now).Lanes[0].Days);
    }

    private static JsonObject Load() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "python-seed.json")))!.AsObject();

    private static Population[] FixtureLanes(JsonObject prior) =>
        prior["state"]!["identity"]!["lanes"]!.AsArray().Select(lane => new Population(
            lane!["id"]!.GetValue<string>(), lane["workflow"]!.GetValue<string>(), lane["event"]!.GetValue<string>(),
            lane["branch"]!.GetValue<string>(), lane["diagnostics"]!.GetValue<bool>())).ToArray();
}
