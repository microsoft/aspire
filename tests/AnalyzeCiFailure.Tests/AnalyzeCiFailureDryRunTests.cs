// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.TestUtilities;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Proves that <c>publish --dry-run</c> previews publication without any GitHub write or history push.</summary>
public sealed class AnalyzeCiFailureDryRunTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    private static readonly JsonObject s_seededHistory = JsonNode.Parse("""
        {"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","error_pattern":"Connection timed out","occurrences":[]}
        """)!.AsObject();

    [Fact]
    [RequiresTools(["git"])]
    public async Task DryRunSendsNoGitHubWritesAndLeavesHistoryBranchUnchanged()
    {
        await WriteGroupedFixtureAsync();
        // A separate check-run token makes the check run use a second client derived from the first,
        // so this also proves interception covers clients created with WithToken.
        PublicationChecksToken = "checks-token";
        PublicationDryRun = true;

        var result = await RunSuccessfulGroupedPublicationAsync(s_seededHistory);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Empty(PublicationMutations);
        Assert.All(PublicationCalls, call => Assert.StartsWith("GET ", call, StringComparison.Ordinal));
        var historyAfter = await ShowHistoryBranchAsync();
        Assert.Equal(0, historyAfter.ExitCode);
        Assert.Equal(_publicationHistoryBefore!.Output, historyAfter.Output);
        Assert.Contains($"dry_run_dir={DryRunDirectory}", result.Output, StringComparison.Ordinal);
        var effects = await ReadEffectsAsync();
        Assert.Contains(effects, effect => Field(effect, "method") == "POST" && Field(effect, "path") == "repos/microsoft/aspire/check-runs");
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task DryRunSummaryListsTheIssueThatRealPublicationCreates()
    {
        await WriteGroupedFixtureAsync();
        PublicationDryRun = true;
        var preview = await RunSuccessfulGroupedPublicationAsync();
        Assert.True(preview.ExitCode == 0, preview.Output);
        var summary = await File.ReadAllTextAsync(Path.Combine(DryRunDirectory, "summary.md"));
        var previewedIssue = Assert.Single(await ReadEffectsAsync(), IsIssueCreation);

        // Publish the same scenario for real; the dry run's local history checkout must not be reused or pushed.
        TemporaryWorkspace.DeleteDirectoryWithRetries(new DirectoryInfo(Path.Combine(_workspace.Path, "memory-repo")));
        PublicationDryRun = false;
        var published = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(published.ExitCode == 0, published.Output);
        var createdIssue = Assert.Single(PublicationMutations, mutation => mutation["method"]!.GetValue<string>() == "POST" &&
            mutation["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues");
        Assert.True(JsonNode.DeepEquals(createdIssue["body"], previewedIssue["body"]), previewedIssue.ToJsonString());
        await Verifier.Verify(summary, "md").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task DryRunSummaryShowsExistingIssueUpdateAndReopenByItsNumber()
    {
        await WriteGroupedFixtureAsync();
        PublicationDryRun = true;

        var result = await RunSuccessfulGroupedPublicationAsync(body: ExistingGroupedIssue, state: "closed");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Empty(PublicationMutations);
        await Verifier.Verify(await File.ReadAllTextAsync(Path.Combine(DryRunDirectory, "summary.md")), "md").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task DryRunPreviewsPullRequestCommentWithoutPostingIt()
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        PublicationDryRun = true;

        var result = await RunSuccessfulGroupedPublicationAsync(pullRequestMode: "enforce");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Empty(PublicationMutations);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "pr-comment.md")));
        await Verifier.Verify(await File.ReadAllTextAsync(Path.Combine(DryRunDirectory, "summary.md")), "md").UseDirectory("Snapshots");
    }

    private string DryRunDirectory => Path.Combine(_invocationDirectory!, "dry-run");

    private async Task<JsonObject[]> ReadEffectsAsync()
        => [.. JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(DryRunDirectory, "effects.json")))!.AsArray().Select(effect => effect!.AsObject())];

    private static bool IsIssueCreation(JsonObject effect)
        => Field(effect, "method") == "POST" && Field(effect, "path") == "repos/microsoft/aspire/issues";

    private static string? Field(JsonObject effect, string name) => effect[name]?.GetValue<string>();

    private Task<CommandResult> ShowHistoryBranchAsync()
        => RunProcessAsync("git", ["--no-pager", "--git-dir", "remote.git", "show-ref", "--verify", "refs/heads/memory/ci-failure-analysis"]);
}
