// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Infrastructure.Tests.TestServices;
using Xunit;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;
using static Infrastructure.Tests.TestServices.GitHubScenarioFixture;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailurePullRequestTests
{
    [Theory]
    [InlineData("open")]
    [InlineData("closed")]
    public async Task CauseIssueCacheFailsWhenEitherIssueLookupFails(string failingState)
    {
        using var fixture = new GitHubScenarioFixture((request, _) =>
            request.RequestUri!.PathAndQuery switch
            {
                var path when path == IssueInventoryPath(failingState) => Failure(),
                var path when path == IssueInventoryPath("open") || path == IssueInventoryPath("closed") => Json("[]"),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}"),
            });
        var openIssuesPath = Path.Combine(_workspace.Path, "open-issues.json");
        var closedIssuesPath = Path.Combine(_workspace.Path, "closed-issues.json");
        await File.WriteAllTextAsync(openIssuesPath, "stale");
        await File.WriteAllTextAsync(closedIssuesPath, "stale");

        var result = await RunIssueInventoryAsync(["microsoft/aspire", openIssuesPath, closedIssuesPath], fixture);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"Failed to load {failingState} cause issues", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(openIssuesPath));
        Assert.False(File.Exists(closedIssuesPath));
    }

    [Theory]
    [InlineData("""{"state":"open","locked":false}""", false, "true")]
    [InlineData("""{"state":"closed","locked":false}""", false, "false")]
    [InlineData("""{"state":"open","locked":true}""", false, "false")]
    [InlineData("", true, "")]
    [InlineData("", false, "")]
    [InlineData("{}", false, "")]
    [InlineData("""{"state":"open","locked":"false"}""", false, "")]
    [InlineData("""{"state":1,"locked":false}""", false, "")]
    public async Task PrActionableLookupRequiresOpenUnlockedResponse(
        string response,
        bool requestFails,
        string expectedOutput)
    {
        using var fixture = new GitHubScenarioFixture((_, _) => requestFails ? Failure() : Json(response));
        var result = await RunActionabilityAsync(["microsoft/aspire", "42"], fixture);
        Assert.Equal("GET /repos/microsoft/aspire/pulls/42", Assert.Single(fixture.Requests));

        if (expectedOutput.Length == 0)
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Unable to determine whether PR #42 is actionable", result.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expectedOutput, result.Output.Trim());
        }
    }

    [Fact]
    public async Task ExistingAnalysisCommentLookupSurfacesApiFailure()
    {
        using var fixture = new GitHubScenarioFixture((_, _) => Failure());
        var result = await RunCommentLookupAsync(["microsoft/aspire", "42"], fixture);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Failed to list existing analysis comments", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingAnalysisCommentLookupReturnsFirstMatchInLargeResponse()
    {
        var response = JsonSerializer.Serialize(
            Enumerable.Range(start: 1, count: 100000).Select(id => new
            {
                id,
                user = new { login = "github-actions[bot]" },
                body = "<!-- analyze-ci-failure -->\nExisting analysis",
            }));
        using var fixture = new GitHubScenarioFixture((_, _) => Json(response));
        var result = await RunCommentLookupAsync(["microsoft/aspire", "42"], fixture);
        Assert.Equal("GET /repos/microsoft/aspire/issues/42/comments?per_page=100", Assert.Single(fixture.Requests));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1", result.Output.Trim());
    }

    [Fact]
    public async Task CauseIssueCachePaginatesAndExcludesPullRequests()
    {
        var openPath = IssueInventoryPath("open");
        var closedPath = IssueInventoryPath("closed");
        using var fixture = new GitHubScenarioFixture((request, routes) => request.RequestUri!.PathAndQuery switch
        {
            var path when path == openPath => routes.Pages(request, """[[{"number":1,"body":"open"},{"number":99,"body":"pr","pull_request":{}}],[{"number":3,"body":"second page"}]]"""),
            var path when path == closedPath => routes.Pages(request, """[[{"number":2,"body":"closed"},{"number":98,"body":"pr","pull_request":{}}],[{"number":4,"body":"second closed page"}]]"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}"),
        });
        var openIssuesPath = Path.Combine(_workspace.Path, "open-issues.json");
        var closedIssuesPath = Path.Combine(_workspace.Path, "closed-issues.json");

        var result = await RunIssueInventoryAsync(["microsoft/aspire", openIssuesPath, closedIssuesPath], fixture);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("""[{"number":1,"body":"open"},{"number":3,"body":"second page"}]""" + "\n", await File.ReadAllTextAsync(openIssuesPath));
        Assert.Equal("""[{"number":2,"body":"closed"},{"number":4,"body":"second closed page"}]""" + "\n", await File.ReadAllTextAsync(closedIssuesPath));
        Assert.Equal([$"GET {openPath}", $"GET {openPath}&page=2", $"GET {closedPath}", $"GET {closedPath}&page=2"], fixture.Requests);
    }

    private static string IssueInventoryPath(string state)
        => $"/repos/microsoft/aspire/issues?state={state}&labels=ci-failure-cause&per_page=100";
}
