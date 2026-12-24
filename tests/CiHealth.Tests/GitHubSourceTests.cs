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

        var bootstrap = await source.DiscoverLanesAsync(config, cutoff, null, token);
        Assert.Equal(release, Assert.Single(bootstrap.Lanes));
        prior["state"]!["release_discovery"] = bootstrap.ReleaseCoverage;
        Assert.Equal(release, Assert.Single((await source.DiscoverLanesAsync(config, cutoff, prior, token)).Lanes));
        var renamed = workflow with { Id = "renamed-ci" };
        Assert.Equal(renamed.ForBranch("release/17.0"), Assert.Single((await source.DiscoverLanesAsync(
            config with { Sources = [renamed] }, cutoff, prior, token)).Lanes));
        // The old date is absent from coverage and this release was not in the previous seed.
        prior["state"]!["release_discovery"] = new JsonObject();
        prior["state"]!["identity"]!["lanes"] = new JsonArray(workflow.ForBranch("release/16.0").ToIdentity());
        Assert.Equal(release, Assert.Single((await source.DiscoverLanesAsync(config, cutoff, prior, token)).Lanes));
        prior["state"]!["identity"]!["lanes"] = new JsonArray(release.ToIdentity());
        Assert.Empty((await source.DiscoverLanesAsync(config, cutoff.AddDays(20), prior, token)).Lanes);
        var literal = workflow with { Branches = ["main"] };
        var withoutSelector = await source.DiscoverLanesAsync(config with { Sources = [literal] }, cutoff, prior, token);
        Assert.Equal(literal.ForBranch("main"), Assert.Single(withoutSelector.Lanes));
        Assert.Empty(withoutSelector.ReleaseCoverage);
        Assert.Equal(5, quota.ApiRequests);
        Assert.Equal(["2026-09-16", "2026-11-24", "2026-11-24", "2026-09-16", "2026-10-06"], responses.QueryStarts);
    }

    [Fact]
    public async Task DiscoversBothReleasesWhenTheirCombinedPagesExceedTheListingBudget()
    {
        var cutoff = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var workflow = new WorkflowSource("ci", "ci.yml", "push", [SeedConfig.ReleaseSelector], []);
        var config = new SeedConfig(27, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), [workflow]);
        using var quota = new GitHubQuotaHandler(new LargeReleaseResponses(), TimeProvider.System, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);

        var result = await source.DiscoverLanesAsync(config, cutoff, null, TestContext.Current.CancellationToken);

        Assert.Equal(["release/17.0", "release/18.0"], result.Lanes.Select(lane => lane.Branch));
        var coverage = Assert.Single(result.ReleaseCoverage).Value!;
        Assert.Equal("2026-11-18", coverage["start"]!.GetValue<string>());
        Assert.Equal("2026-12-14", coverage["through"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("release/13.2.1", true)]
    [InlineData("release/preview", true)]
    [InlineData("release/nested/branch", false)]
    public async Task ReleaseSelectorDiscoversMatchingBranches(string branch, bool expected)
    {
        var workflow = new WorkflowSource("ci", "ci.yml", "push", [SeedConfig.ReleaseSelector], []);
        var config = new SeedConfig(90, new Population("github-pr-ci", "ci.yml", "pull_request", null, false), [workflow]);
        using var quota = new GitHubQuotaHandler(new QuietReleaseResponses(branch), TimeProvider.System, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);

        var result = await source.DiscoverLanesAsync(config, DateTimeOffset.Parse("2026-12-14T17:00:00Z"),
            null, TestContext.Current.CancellationToken);

        Assert.Equal(expected ? [branch] : Array.Empty<string>(), result.Lanes.Select(lane => lane.Branch));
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

    [Theory]
    [InlineData("refs/topic", null)]
    [InlineData("feature/topic", "feature/topic")]
    public async Task PrBranchMetadataIsNormalizedWithoutRejectingTheRun(string branch, string? expected)
    {
        using var quota = new GitHubQuotaHandler(new AttemptResponses(branch), TimeProvider.System, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);
        var cutoff = DateTimeOffset.Parse("2026-12-14T17:00:00Z");
        var day = DateOnly.FromDateTime(cutoff.UtcDateTime);

        var pr = Assert.Single(await source.CollectLaneAsync(
            new LaneRefresh(new Population("github-pr-ci", "ci.yml", "pull_request", null, false), false, [day]),
            cutoff, TestContext.Current.CancellationToken));

        Assert.Equal(expected, pr["branch"]?.GetValue<string>());
        Assert.Equal(9007199254740993L, pr["id"]!.GetValue<long>());
    }

    [Fact]
    public void TruncatedOrDuplicateRunPagesDoNotClaimCoverage()
    {
        var incomplete = JsonNode.Parse("""[{"total_count":2,"workflow_runs":[{"id":1}]}]""")!.AsArray();
        var duplicate = JsonNode.Parse("""[{"total_count":2,"workflow_runs":[{"id":1}]},{"total_count":2,"workflow_runs":[{"id":1}]}]""")!.AsArray();

        Assert.Throws<InvalidDataException>(() => GitHubSource.CompletePageRows(incomplete, "workflow_runs", cap: 1000));
        Assert.Throws<InvalidDataException>(() => GitHubSource.CompletePageRows(duplicate, "workflow_runs", cap: 1000));
    }

    private sealed class AttemptResponses(string branch = "main") : HttpMessageHandler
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
                  "head_branch":"{{branch}}","status":"completed","conclusion":"success","created_at":"2026-12-14T10:00:00Z"}]}
                  """,
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }

    }

    private sealed class QuietReleaseResponses(string branch = "release/17.0") : HttpMessageHandler
    {
        public List<string> QueryStarts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            var start = query.IndexOf("created=", StringComparison.Ordinal) + "created=".Length;
            QueryStarts.Add(query.Substring(start, 10));
            var includesQuietRun = QueryStarts[^1] == "2026-09-16";
            var payload = includesQuietRun
                ? $$"""{"total_count":1,"workflow_runs":[{"id":1,"event":"push","head_branch":"{{branch}}","created_at":"2026-10-01T00:00:00Z"}]}"""
                : """{"total_count":0,"workflow_runs":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private sealed class LargeReleaseResponses : HttpMessageHandler
    {
        // Each page fits independently, but two pages exceed a single 16 MiB listing.
        private readonly string _padding = new('x', 9 * 1024 * 1024);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var created = uri.Query.Split('&').Single(part => part.StartsWith("created=", StringComparison.Ordinal));
            var interval = Uri.UnescapeDataString(created["created=".Length..]).Split("..");
            var start = interval[0][..10];
            var end = interval[1][..10];
            var hasOld = Contains("2026-11-20");
            var hasNew = Contains("2026-12-12");
            var pageTwo = uri.Query.EndsWith("&page=2", StringComparison.Ordinal);
            var count = (hasOld ? 1 : 0) + (hasNew ? 1 : 0);
            var row = hasOld && !pageTwo
                ? """{"id":1,"event":"push","head_branch":"release/17.0","created_at":"2026-11-20T12:00:00Z"}"""
                : """{"id":2,"event":"push","head_branch":"release/18.0","created_at":"2026-12-12T12:00:00Z"}""";
            var body = $$"""{"total_count":{{count}},"workflow_runs":[{{(count > 0 ? row : "")}}],"padding":"{{_padding}}"}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            if (count == 2 && !pageTwo)
            {
                response.Headers.Add("Link", $"<{uri.AbsoluteUri}&page=2>; rel=\"next\"");
            }
            return Task.FromResult(response);

            bool Contains(string day) => string.CompareOrdinal(start, day) <= 0 && string.CompareOrdinal(day, end) <= 0;
        }
    }
}
