// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks that cause issue titles and bodies name the source workflow and branch.</summary>
public sealed class AnalyzeCiFailureIssueTitleTests
{
    [Theory]
    [InlineData(".github/workflows/ci.yml", "main", "CI")]
    [InlineData(".github/workflows/ci.yml", "release/13.2", "CI release/13.2")]
    [InlineData(".github/workflows/ci.yml", "feature", "CI")]
    [InlineData(null, "main", "CI")]
    [InlineData(".github/workflows/tests-outerloop.yml", "main", "Outerloop")]
    [InlineData(".github/workflows/tests-quarantine.yml", "main", "Quarantine")]
    [InlineData(".github/workflows/tests-daily-smoke.yml", "main", "Daily Smoke")]
    [InlineData(".github/workflows/deployment-tests.yml", "main", "Deployment E2E")]
    [InlineData(".github/workflows/update-actionlint.yml", "main", "actionlint")]
    [InlineData(".github/workflows/update-dependencies.yml", "main", "Update Dependencies")]
    public void TitleTagNamesTheSourceWorkflowAndServicingBranch(string? workflowPath, string branch, string expected)
        => Assert.Equal(expected, WorkflowIssueIdentity.TitleTag(workflowPath, branch));

    [Fact]
    public void EveryCatalogueEntryHasADistinctTitleTag()
        => Assert.Equal(ScheduledWorkflowCatalog.Entries.Count, ScheduledWorkflowCatalog.Entries.Select(entry => entry.TitleTag).Distinct(StringComparer.Ordinal).Count());

    [Fact]
    public void ReleaseBranchBreakageNamesTheBranchWithoutTheMainLabel()
    {
        var issue = Render(
            """{"id":"release-build-break","type":"main-repository-breakage","title":"ignored","error_pattern":"boom","occurrences":[{}]}""",
            ".github/workflows/ci.yml", "release/13.2", "push", scope: "main", jobs: "` Build `");

        Assert.Equal("[CI release/13.2] release/13.2 CI failure at failed-sha", issue.Title);
        Assert.Equal("ci-failure-cause", issue.Labels);
        Assert.Contains(
            """
            Workflow: [CI](https://github.com/microsoft/aspire/actions/workflows/ci.yml) (`.github/workflows/ci.yml`)
            Affected branch: `release/13.2`
            Last successful release/13.2 SHA: `unknown`
            Failed release/13.2 SHA: `failed-sha`
            """.ReplaceLineEndings("\n"),
            issue.Body,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ScheduledWorkflowCauseNamesTheWorkflowAndBranch()
    {
        var issue = Render(
            """{"id":"provenance","type":"infra-failure","title":"Provenance verification fails","error_pattern":"AttestationParseFailed","occurrences":[{}]}""",
            ".github/workflows/tests-outerloop.yml", "main", "schedule", scope: "main", jobs: "` outerloop_tests / Cli / Cli (macos-latest) `");

        Assert.Equal("[Outerloop] Provenance verification fails", issue.Title);
        Assert.Contains(
            """
            Build: https://github.com/microsoft/aspire/actions/runs/123
            Workflow: [Outerloop Tests](https://github.com/microsoft/aspire/actions/workflows/tests-outerloop.yml) (`.github/workflows/tests-outerloop.yml`)
            Affected branch: `main`
            Build error leg: ` outerloop_tests / Cli / Cli (macos-latest) `
            """.ReplaceLineEndings("\n"),
            issue.Body,
            StringComparison.Ordinal);
    }

    [Fact]
    public void LongestValidTitleUnderTheLongestTagFitsGitHubsTitleLimit()
    {
        var title = string.Concat(Enumerable.Repeat("😀", 238));
        var issue = Render(
            $$"""{"id":"long-title","type":"infra-failure","title":"{{title}}","error_pattern":"boom","occurrences":[{}]}""",
            ".github/workflows/update-dependencies.yml", "main", "schedule", scope: "main", jobs: "` update `");

        Assert.Equal("[Update Dependencies] " + string.Concat(Enumerable.Repeat("😀", 256 - 22)), issue.Title);
        Assert.Contains($"` {title} `", issue.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("main", "main")]
    [InlineData("release/13.2", "release/13.2")]
    [InlineData("release/13.2 | x", "unavailable")]
    [InlineData(null, "unavailable")]
    public void OccurrenceContextKeepsRowsParseable(string? branch, string expected)
        => Assert.Equal(expected, CauseIssueRenderer.OccurrenceBranch(branch));

    private static CauseIssueRenderer.IssueDraft Render(string cause, string workflowPath, string branch, string eventName, string scope, string jobs)
        => CauseIssueRenderer.RenderCanonicalIssue(
            JsonNode.Parse(cause)!.AsObject(),
            new RunContext { HeadBranch = branch, Event = eventName, HeadSha = JsonDocument.Parse("\"failed-sha\"").RootElement },
            new PublicationEvidence(null, null, null, CandidateHistoryState.Unavailable, null),
            "https://github.com/microsoft/aspire/actions/runs/123",
            scope,
            pr: "0",
            jobs,
            row: $"| 2026-12-23 | [123](https://github.com/microsoft/aspire/actions/runs/123) | {jobs} | {CauseIssueRenderer.OccurrenceBranch(branch)} |",
            workflowPath);
}
