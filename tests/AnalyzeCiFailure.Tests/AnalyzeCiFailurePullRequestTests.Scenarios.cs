// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using AnalyzeCiFailure;
using Infrastructure.Tests.TestServices;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;
using static Infrastructure.Tests.TestServices.GitHubScenarioFixture;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailurePullRequestTests
{
    [TestMethod]
    [DataRow("open")]
    [DataRow("closed")]
    public async Task CauseIssueInventoryFailsWhenEitherIssueLookupFails(string failingState)
    {
        using var fixture = new GitHubScenarioFixture((request, _) =>
            request.RequestUri!.PathAndQuery switch
            {
                var path when path == IssueInventoryPath(failingState) => Failure(),
                var path when path == IssueInventoryPath("open") || path == IssueInventoryPath("closed") => Json("[]"),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}"),
            });
        var queries = CreatePublicationQueries(fixture);

        var exception = await Assert.ThrowsExactlyAsync<ValidationException>(() => queries.GetCauseIssuesAsync("microsoft/aspire"));

        Assert.Contains($"Failed to load {failingState} cause issues", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("""{"state":"open","locked":false}""", false, true)]
    [DataRow("""{"state":"closed","locked":false}""", false, false)]
    [DataRow("""{"state":"open","locked":true}""", false, false)]
    [DataRow("", true, null)]
    [DataRow("", false, null)]
    [DataRow("{}", false, null)]
    [DataRow("""{"state":"open","locked":"false"}""", false, null)]
    [DataRow("""{"state":1,"locked":false}""", false, null)]
    public async Task PrActionableLookupRequiresOpenUnlockedResponse(
        string response,
        bool requestFails,
        bool? actionable)
    {
        using var fixture = new GitHubScenarioFixture((_, _) => requestFails ? Failure() : Json(response));
        var queries = CreatePublicationQueries(fixture);

        if (actionable is { } expected)
        {
            Assert.AreEqual(expected, await queries.IsPullRequestOpenAndUnlockedAsync("microsoft/aspire", "42"));
        }
        else
        {
            var exception = await Assert.ThrowsExactlyAsync<ValidationException>(() => queries.IsPullRequestOpenAndUnlockedAsync("microsoft/aspire", "42"));
            Assert.Contains("Unable to determine whether PR #42 is actionable", exception.Message, StringComparison.Ordinal);
        }

        Assert.AreEqual("GET /repos/microsoft/aspire/pulls/42", Assert.ContainsSingle(fixture.Requests));
    }

    [TestMethod]
    public async Task ExistingAnalysisCommentLookupSurfacesApiFailure()
    {
        using var fixture = new GitHubScenarioFixture((_, _) => Failure());
        var queries = CreatePublicationQueries(fixture);
        var exception = await Assert.ThrowsExactlyAsync<ValidationException>(() => queries.FindAnalysisCommentIdAsync("microsoft/aspire", "42"));

        Assert.Contains("Failed to list existing analysis comments", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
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
        var id = await CreatePublicationQueries(fixture).FindAnalysisCommentIdAsync("microsoft/aspire", "42");
        Assert.AreEqual("GET /repos/microsoft/aspire/issues/42/comments?per_page=100", Assert.ContainsSingle(fixture.Requests));

        Assert.AreEqual("1", id);
    }

    [TestMethod]
    public async Task CauseIssueInventoryPaginatesAndExcludesPullRequests()
    {
        var openPath = IssueInventoryPath("open");
        var closedPath = IssueInventoryPath("closed");
        using var fixture = new GitHubScenarioFixture((request, routes) => request.RequestUri!.PathAndQuery switch
        {
            var path when path == openPath => routes.Pages(request, """[[{"number":1,"body":"open"},{"number":99,"body":"pr","pull_request":{}}],[{"number":3,"body":"second page"}]]"""),
            var path when path == closedPath => routes.Pages(request, """[[{"number":2,"body":"closed"},{"number":98,"body":"pr","pull_request":{}}],[{"number":4,"body":"second closed page"}]]"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}"),
        });
        var (open, closed) = await CreatePublicationQueries(fixture).GetCauseIssuesAsync("microsoft/aspire");

        Assert.AreEqual("""[{"number":1,"body":"open"},{"number":3,"body":"second page"}]""", open.ToJsonString());
        Assert.AreEqual("""[{"number":2,"body":"closed"},{"number":4,"body":"second closed page"}]""", closed.ToJsonString());
        Assert.AreSequenceEqual([$"GET {openPath}", $"GET {openPath}&page=2", $"GET {closedPath}", $"GET {closedPath}&page=2"], fixture.Requests);
    }

    private AnalysisPublicationQueries CreatePublicationQueries(HttpMessageHandler handler)
        => new(new AnalysisGitHubClient(CreateGitHubClient(handler), CancellationToken.None));

    private static string IssueInventoryPath(string state)
        => $"/repos/microsoft/aspire/issues?state={state}&labels=ci-failure-cause&per_page=100";
}
