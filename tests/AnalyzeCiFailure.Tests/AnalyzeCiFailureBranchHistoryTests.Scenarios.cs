// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using Infrastructure.Tests.TestServices;
using Xunit;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;
using static Infrastructure.Tests.TestServices.GitHubScenarioFixture;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailureBranchHistoryTests
{
    [Fact]
    public async Task LastSuccessfulMainRunUsesExplicitOrderingForShuffledResults()
    {
        using var fixture = WorkflowRuns((_, _) => Json("""
            {
              "total_count": 3,
              "workflow_runs": [
                {"id": 30, "created_at": "2026-08-30T11:00:00Z", "head_sha": "after"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "latest"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "latest"},
                {"id": 10, "created_at": "2026-08-30T08:00:00Z", "head_sha": "older"}
              ]
            }
            """));

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(20, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("latest", output.RootElement.GetProperty("head_sha").GetString());
        AssertWorkflowRunFilters(fixture);
    }

    [Fact]
    public async Task LastSuccessfulMainRunOrdersRunsCreatedInTheSameSecond()
    {
        using var fixture = WorkflowRuns((_, _) => Json("""
            {
              "total_count": 3,
              "workflow_runs": [
                {"id": 26, "created_at": "2026-08-30T10:00:00Z", "head_sha": "later"},
                {"id": 24, "created_at": "2026-08-30T10:00:00Z", "head_sha": "earlier"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "older"}
              ]
            }
            """));
        var outputPath = Path.Combine(_workspace.Path, "last-success.json");

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            outputPath,
            failedRunId: 25);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(24, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("earlier", output.RootElement.GetProperty("head_sha").GetString());
    }

    [Fact]
    public async Task LastSuccessfulMainRunKeepsPushFilterAcrossPages()
    {
        using var fixture = WorkflowRuns((page, _) => page == 2
            ? Json("""{"total_count":101,"workflow_runs":[{"id":101,"created_at":"2026-08-30T09:30:00Z","head_sha":"page-two"}]}""")
            : WorkflowRunPage(101, 1, "2026-08-30T09:00:00Z", "page-one"));

        var outputPath = Path.Combine(_workspace.Path, "last-success.json");
        var result = await RunHistoryAsync(fixture, "2026-08-30T10:00:00Z", outputPath);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(101, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(2, fixture.Requests.Count);
        AssertWorkflowRunFilters(fixture);
    }

    [Fact]
    public async Task LastSuccessfulMainRunContinuesPastStaleTotalCount()
    {
        using var fixture = WorkflowRuns((page, _) => page switch
        {
            3 => Json("""{"total_count":150,"workflow_runs":[{"id":301,"created_at":"2026-08-30T09:45:00Z","head_sha":"page-three"}]}"""),
            2 => WorkflowRunPage(150, 102, "2026-08-30T09:30:00Z", "page-two"),
            1 => WorkflowRunPage(150, 2, "2026-08-30T09:00:00Z", "page-one"),
            _ => throw new InvalidOperationException($"Unexpected history page: {page}"),
        });
        var outputPath = Path.Combine(_workspace.Path, "last-success.json");

        var result = await RunHistoryAsync(fixture, "2026-08-30T10:00:00Z", outputPath);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(301, output.RootElement.GetProperty("id").GetInt64());
        Assert.Contains(
            fixture.Requests,
            call => call.Contains("&page=3&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LastSuccessfulMainRunRejectsPartialPagination()
    {
        using var fixture = WorkflowRuns((page, _) => page == 2
            ? Json("""{"total_count":150,"workflow_runs":[{"id":101,"created_at":"2026-08-30T09:30:00Z","head_sha":"partial"}]}""")
            : WorkflowRunPage(150, 1, "2026-08-30T09:00:00Z", "page-one"));

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("GitHub returned only 101 of 150 unique workflow runs.", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z","head_sha":"latest"}]}""")]
    [InlineData("""{"total_count":"1","workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z","head_sha":"latest"}]}""")]
    [InlineData("""{"total_count":1,"workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z"}]}""")]
    public async Task LastSuccessfulMainRunRejectsMalformedMetadata(string response)
    {
        using var fixture = WorkflowRuns((_, _) => Json(response));

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("GitHub returned invalid workflow-run metadata.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LastSuccessfulMainRunSubdividesCappedWindows()
    {
        using var fixture = WorkflowRuns((_, calls) => Json(calls == 1
            ? """{"total_count":1000,"workflow_runs":[]}"""
            : """{"total_count":1,"workflow_runs":[{"id":77,"created_at":"2026-08-30T09:30:00Z","head_sha":"subdivided"}]}"""));

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(77, output.RootElement.GetProperty("id").GetInt64());
        Assert.True(fixture.Requests.Count >= 2);
        Assert.True(RequestedWindows(fixture).Count() >= 2);
    }

    [Fact]
    public async Task LastSuccessfulMainRunFallsBackToOlderWindow()
    {
        using var fixture = WorkflowRuns((_, calls) => Json(calls == 1
            ? """{"total_count":0,"workflow_runs":[]}"""
            : """{"total_count":1,"workflow_runs":[{"id":55,"created_at":"2026-08-28T09:00:00Z","head_sha":"older-window"}]}"""));

        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(55, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Equal(2, RequestedWindows(fixture).Count());
    }

    [Fact]
    public async Task LastSuccessfulMainRunSurfacesApiFailure()
    {
        using var fixture = WorkflowRuns((_, _) => Failure());
        var result = await RunHistoryAsync(
            fixture,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
    }

    [Theory]
    [InlineData("""[{"commits":[]}]""")]
    [InlineData("""[{"total_commits":"0","commits":[]}]""")]
    [InlineData("""[{"total_commits":1,"commits":[{"sha":"broken"}]}]""")]
    public async Task CandidateMergeCollectionRejectsMalformedComparisonMetadata(string response)
    {
        using var fixture = CandidateHistory(response);

        var (candidates, state) = await RunCandidateHistoryAsync(fixture);

        Assert.Equal("[]\n", candidates);
        Assert.Equal("unavailable", state);
    }

    [Theory]
    [InlineData("""[{"status":"identical","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"behind","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"diverged","total_commits":1,"commits":[{"sha":"diverged","commit":{"message":"Diverged commit"},"html_url":"https://github.com/microsoft/aspire/commit/diverged"}]}]""")]
    [InlineData("""[{"status":"unknown","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"ahead","total_commits":0,"commits":[]}]""")]
    public async Task CandidateMergeCollectionRequiresAheadComparison(string response)
    {
        using var fixture = CandidateHistory(response);

        var (candidates, state) = await RunCandidateHistoryAsync(fixture);

        Assert.Equal("[]\n", candidates);
        Assert.Equal("unavailable", state);
    }

    [Fact]
    public async Task CandidateMergeCollectionRequiresEveryUniqueCommit()
    {
        using var fixture = CandidateHistory(
            """
            [
              {
                "status": "ahead",
                "total_commits": 2,
                "commits": [
                  {"sha":"duplicate","commit":{"message":"Duplicate commit"},"html_url":"https://github.com/microsoft/aspire/commit/duplicate"}
                ]
              },
              {
                "commits": [
                  {"sha":"duplicate","commit":{"message":"Duplicate commit"},"html_url":"https://github.com/microsoft/aspire/commit/duplicate"}
                ]
              }
            ]
            """,
            ("duplicate", $"[[{AssociatedPullRequest}]]"));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal("incomplete", state);
    }

    [Fact]
    public async Task CandidateMergeCollectionPreservesResultsWhenAssociationIsIncomplete()
    {
        using var fixture = CandidateHistory(
            """
            [
              {
                "status": "ahead",
                "total_commits": 2,
                "commits": [
                  {"sha":"unavailable","commit":{"message":"Unavailable commit"},"html_url":"https://github.com/microsoft/aspire/commit/unavailable"}
                ]
              },
              {
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            """,
            ("associated", $"[[{AssociatedPullRequest}]]"),
            ("unavailable", null));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal("associated", candidate.GetProperty("sha").GetString());
        Assert.Equal(41, candidate.GetProperty("pull_request").GetProperty("number").GetInt32());
        Assert.Equal("incomplete", state);
        Assert.Contains($"GET {ComparePath}&page=2", fixture.Requests);
        Assert.Contains("GET /repos/microsoft/aspire/commits/unavailable/pulls?per_page=100", fixture.Requests);
        Assert.Contains("GET /repos/microsoft/aspire/commits/associated/pulls?per_page=100", fixture.Requests);
    }

    [Fact]
    public async Task CandidateMergeCollectionFindsAssociationOnLaterPage()
    {
        using var fixture = CandidateHistory(
            """
            [
              {
                "status": "ahead",
                "total_commits": 1,
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            """,
            ("associated", $$$"""
            [
              [{"number":17,"merged_at":null,"base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}],
              [{{{AssociatedPullRequest}}}]
            ]
            """));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal(41, candidate.GetProperty("pull_request").GetProperty("number").GetInt32());
        Assert.Equal("available", state);
        Assert.Contains("GET /repos/microsoft/aspire/commits/associated/pulls?per_page=100&page=2", fixture.Requests);
    }

    [Fact]
    public async Task CandidateMergeCollectionReportsIncompleteWhenAssociationIsAmbiguous()
    {
        using var fixture = CandidateHistory(
            """[{"status":"ahead","total_commits":1,"commits":[{"sha":"ambiguous","commit":{"message":"Ambiguous commit"},"html_url":"https://github.com/microsoft/aspire/commit/ambiguous"}]}]""",
            ("ambiguous", """
            [[
              {"number":41,"title":"First PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}},
              {"number":42,"title":"Second PR","html_url":"https://github.com/microsoft/aspire/pull/42","merged_at":"2026-08-30T00:01:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}
            ]]
            """));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        Assert.Empty(candidates.RootElement.EnumerateArray());
        Assert.Equal("incomplete", state);
    }

    [Fact]
    public async Task CandidateMergeCollectionReportsIncompleteWhenAssociationIsMissing()
    {
        using var fixture = CandidateHistory(
            """
            [
              {
                "status": "ahead",
                "total_commits": 1,
                "commits": [
                  {"sha":"direct","commit":{"message":"Direct commit"},"html_url":"https://github.com/microsoft/aspire/commit/direct"}
                ]
              }
            ]
            """,
            ("direct", "[[]]"));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        Assert.Empty(candidates.RootElement.EnumerateArray());
        Assert.Equal("incomplete", state);
    }

    [Fact]
    public async Task CandidateMergeCollectionReportsIncompleteWhenCompareRangeIsTruncated()
    {
        using var fixture = CandidateHistory(
            """
            [
              {
                "status": "ahead",
                "total_commits": 5,
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            """,
            ("associated", $"[[{AssociatedPullRequest}]]"));
        var (candidateJson, state) = await RunCandidateHistoryAsync(fixture);

        using var candidates = JsonDocument.Parse(candidateJson);
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal("associated", candidate.GetProperty("sha").GetString());
        Assert.Equal("incomplete", state);
    }

    private const string ComparePath = "/repos/microsoft/aspire/compare/trusted-success...trusted-failure?per_page=100";
    private const string AssociatedPullRequest = """{"number":41,"title":"Associated PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}""";

    private static GitHubScenarioFixture CandidateHistory(string compare, params (string Sha, string? Pages)[] associations)
        => new((request, fixture) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get)
            {
                if (path == ComparePath)
                {
                    return fixture.Pages(request, compare);
                }
                foreach (var (sha, pages) in associations)
                {
                    if (path == $"/repos/microsoft/aspire/commits/{sha}/pulls?per_page=100")
                    {
                        return pages is null ? Failure() : fixture.Pages(request, pages);
                    }
                }
            }
            throw new InvalidOperationException($"Unexpected candidate-history request: {request.Method} {request.RequestUri}");
        });

    private static GitHubScenarioFixture WorkflowRuns(Func<int, int, HttpResponseMessage> respond, string workflow = "137649006")
        => new((request, fixture) =>
        {
            var uri = request.RequestUri!;
            if (request.Method != HttpMethod.Get || uri.AbsolutePath != $"/repos/microsoft/aspire/actions/workflows/{workflow}/runs")
            {
                throw new InvalidOperationException($"Unexpected workflow-runs request: {request.Method} {uri}");
            }
            var page = uri.Query.Split('&').Single(part => part.StartsWith("page=", StringComparison.Ordinal));
            return respond(int.Parse(page.AsSpan("page=".Length), CultureInfo.InvariantCulture), fixture.Requests.Count);
        });

    private static HttpResponseMessage WorkflowRunPage(int total, int firstId, string createdAt, string sha)
        => Json(JsonSerializer.Serialize(new
        {
            total_count = total,
            workflow_runs = Enumerable.Range(firstId, 100).Reverse().Select(id => new { id, created_at = createdAt, head_sha = sha }),
        }));

    private static IEnumerable<string> RequestedWindows(GitHubScenarioFixture fixture)
        => fixture.Requests.Select(call => call.Split('&').Single(part => part.StartsWith("created=", StringComparison.Ordinal))).Distinct(StringComparer.Ordinal);

    private static void AssertWorkflowRunFilters(GitHubScenarioFixture fixture)
        => Assert.All(fixture.Requests, call =>
            Assert.Contains("?branch=main&event=push&status=success&per_page=100&", call, StringComparison.Ordinal));
}
