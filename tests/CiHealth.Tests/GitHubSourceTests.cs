// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using Xunit;

namespace CiHealth.Tests;

public class GitHubSourceTests
{
    [Fact]
    public async Task DiscoversQuietReleaseOnBootstrapAndKeepsItOnlyWhileRetainedAndSelected()
    {
        var cutoff = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var workflow = new WorkflowSource("ci", "ci.yml", "push", [SeedConfig.ReleaseSelector], []);
        var release = workflow.ForBranch("release/17.0");
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), [workflow]);
        var responses = new QuietReleaseResponses();
        using var quota = new GitHubQuotaHandler(responses, TimeProvider.System, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);
        var token = TestContext.Current.CancellationToken;
        var prior = new JsonObject
        {
            ["state"] = new JsonObject
            {
                ["identity"] = new JsonObject { ["lanes"] = new JsonArray(release.ToIdentity()) },
                ["records"] = new JsonArray(new JsonObject
                {
                    ["lane_id"] = release.Id, ["created_at"] = "2026-10-01T00:00:00Z",
                }),
            },
        };

        Assert.Equal(release, Assert.Single(await source.DiscoverLanesAsync(config, cutoff, null, token)));
        Assert.Equal(release, Assert.Single(await source.DiscoverLanesAsync(config, cutoff, prior, token)));
        // The old date is absent from coverage and this release was not in the previous seed.
        prior["state"]!["identity"]!["lanes"] = new JsonArray(workflow.ForBranch("release/16.0").ToIdentity());
        Assert.Equal(release, Assert.Single(await source.DiscoverLanesAsync(config, cutoff, prior, token)));
        prior["state"]!["identity"]!["lanes"] = new JsonArray(release.ToIdentity());
        Assert.Empty(await source.DiscoverLanesAsync(config, cutoff.AddDays(20), prior, token));
        var literal = workflow with { Branches = ["main"] };
        Assert.Equal(literal.ForBranch("main"),
            Assert.Single(await source.DiscoverLanesAsync(config with { Sources = [literal] }, cutoff, prior, token)));
        Assert.Equal(4, quota.ApiRequests);
    }

    [Fact]
    public async Task DeliveryCanCountSecondAttemptButPrDoesNot()
    {
        using var quota = new GitHubQuotaHandler(new AttemptResponses(), TimeProvider.System, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);
        var cutoff = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var day = DateOnly.FromDateTime(cutoff.UtcDateTime);
        var token = TestContext.Current.CancellationToken;

        var delivery = Assert.Single(await source.CollectLaneAsync(
            new LaneRefresh(new Population("ci-main", "ci.yml", "push", "main", true), false, [day]), cutoff, token));
        var pr = Assert.Single(await source.CollectLaneAsync(
            new LaneRefresh(new Population("github-pr-ci", "ci.yml", "pull_request", null, false), false, [day]), cutoff, token));

        Assert.Equal(2, delivery["initial_attempt"]!.GetValue<int>());
        Assert.True(delivery["counted"]!.GetValue<bool>());
        Assert.Equal(1, pr["initial_attempt"]!.GetValue<int>());
        Assert.Equal("cancelled", pr["initial_conclusion"]!.GetValue<string>());
        Assert.False(pr["counted"]!.GetValue<bool>());
        Assert.Equal(5, quota.ApiRequests);
    }

    [Fact]
    public void TruncatedOrDuplicateRunPagesDoNotClaimCoverage()
    {
        var incomplete = JsonNode.Parse("""[{"total_count":2,"workflow_runs":[{"id":1}]}]""")!.AsArray();
        var duplicate = JsonNode.Parse("""[{"total_count":2,"workflow_runs":[{"id":1}]},{"total_count":2,"workflow_runs":[{"id":1}]}]""")!.AsArray();

        Assert.Throws<InvalidDataException>(() => GitHubSource.CompletePageRows(incomplete, "workflow_runs", cap: 1000));
        Assert.Throws<InvalidDataException>(() => GitHubSource.CompletePageRows(duplicate, "workflow_runs", cap: 1000));
    }

    private sealed class AttemptResponses : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var payload = uri.AbsolutePath.Split('/')[^1] switch
            {
                "1" => """{"id":9007199254740993,"run_attempt":1,"status":"completed","conclusion":"cancelled"}""",
                "2" => """{"id":9007199254740993,"run_attempt":2,"status":"completed","conclusion":"success"}""",
                _ => $$"""
                  {"total_count":1,"workflow_runs":[{"id":9007199254740993,
                  "run_attempt":2,"event":"{{(uri.Query.Contains("event=pull_request", StringComparison.Ordinal) ? "pull_request" : "push")}}",
                  "head_branch":"main","status":"completed","conclusion":"success","created_at":"2026-12-14T10:00:00Z"}]}
                  """,
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }

    }

    private sealed class QuietReleaseResponses : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var includesQuietRun = request.RequestUri!.Query.Contains("created=2026-09-16", StringComparison.Ordinal);
            var payload = includesQuietRun
                ? """{"total_count":1,"workflow_runs":[{"id":1,"event":"push","head_branch":"release/17.0","created_at":"2026-10-01T00:00:00Z"}]}"""
                : """{"total_count":0,"workflow_runs":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }
}
