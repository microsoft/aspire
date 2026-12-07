// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Xunit;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;

namespace Infrastructure.Tests;

/// <summary>Checks successful-run search windows, branch selection and candidate-merge context.</summary>
public sealed partial class AnalyzeCiFailureBranchHistoryTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [InlineData("main")]
    [InlineData("release/13.1")]
    public async Task HistoryQueriesTheConfiguredBranch(string branch)
    {
        using var fixture = WorkflowRuns((_, _) => Json(
            """{"total_count":1,"workflow_runs":[{"id":12,"created_at":"2026-10-28T10:00:00Z","head_sha":"successful-sha"}]}"""),
            workflow: "1");
        var github = new AnalysisGitHubClient(CreateGitHubClient(fixture), CancellationToken.None);

        var run = await new BranchHistoryReader(github, "microsoft/aspire", branch)
            .FindLastSuccessfulRunAsync("1", "2026-10-28T11:00:00Z", failedId: 13, eventName: "push");

        Assert.Equal(12, run["id"]!.GetValue<int>());
        Assert.Contains(
            $"?branch={Uri.EscapeDataString(branch)}&",
            Assert.Single(fixture.Requests),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("main", 1)]
    [InlineData("release/13.1", 2)]
    public void MergedPullRequestsMatchTheConfiguredBranch(string? branch, int expected)
    {
        var github = new AnalysisGitHubClient(CreateGitHubClient(), CancellationToken.None);
        var reader = branch is null ? new BranchHistoryReader(github, "microsoft/aspire")
            : new BranchHistoryReader(github, "microsoft/aspire", branch);
        var candidates = JsonNode.Parse("""
            [
              {"number":1,"base":{"ref":"main","repo":{"full_name":"microsoft/aspire"}},"merged_at":"2026-10-28T10:00:00Z"},
              {"number":2,"base":{"ref":"release/13.1","repo":{"full_name":"microsoft/aspire"}},"merged_at":"2026-10-28T10:00:00Z"},
              {"number":3,"base":{"ref":"release/13.1","repo":{"full_name":"other/aspire"}},"merged_at":"2026-10-28T10:00:00Z"},
              {"number":4,"base":{"ref":"release/13.1","repo":{"full_name":"microsoft/aspire"}},"merged_at":null}
            ]
            """)!.AsArray();

        var result = reader.FindMergedPullRequests(candidates);

        Assert.Equal(expected, Assert.Single(result)["number"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void HistoryRejectsAnEmptyBranch(string branch)
    {
        var github = new AnalysisGitHubClient(CreateGitHubClient(), CancellationToken.None);

        Assert.Throws<ValidationException>(() => new BranchHistoryReader(github, "microsoft/aspire", branch));
    }
}
