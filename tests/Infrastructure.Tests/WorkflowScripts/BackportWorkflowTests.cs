// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Infrastructure.Tests;

public sealed class BackportWorkflowTests(ITestOutputHelper output)
{
    private const string WorkflowRelativePath = ".github/workflows/backport.yml";
    private const string WorkflowFilePath = ".github/workflows/example.yml";
    private const string QuotedDiffPath = "docs/example.md";
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    [RequiresTools(["node"])]
    public async Task CleanupCollectsWorkflowRunIdsBeforeDeleting()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var scriptPath = Path.Combine(workspace.Path, "cleanup-script.js");
        await File.WriteAllTextAsync(scriptPath, CleanupScript());

        using var node = new NodeCommand(output, nameof(BackportWorkflowTests))
            .WithTimeout(TimeSpan.FromMinutes(1));
        var result = await node.ExecuteScriptAsync(
            Path.Combine(RepoRoot.Path, "tests", "Infrastructure.Tests", "WorkflowScripts", "backport-cleanup.harness.mjs"),
            scriptPath);

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GetBackportCommitRejectsOpenPullRequest()
    {
        // GitHub reports a test-merge commit SHA for open pull requests, so the merged flag must be checked.
        var result = await InvokeHarnessAsync<BackportCommitResult>(
            "getBackportCommit",
            new { pullRequest = new { merged = false, merge_commit_sha = new string('a', 40) } });

        Assert.Null(result.MergeCommitSha);
        Assert.Equal("Only merged pull requests can be backported. Merge this pull request first, then comment `/backport to <branch>` again.", result.Error);
    }

    [Theory]
    [RequiresTools(["node"])]
    [InlineData("main")]
    [InlineData("release/13.3")]
    public async Task GetBackportCommitReturnsMergeCommitOfPullRequestMergedIntoLongLivedBranch(string baseRef)
    {
        var sha = new string('b', 40);
        var result = await InvokeHarnessAsync<BackportCommitResult>(
            "getBackportCommit",
            new { pullRequest = new { merged = true, merge_commit_sha = sha, @base = new { @ref = baseRef } } });

        Assert.Null(result.Error);
        Assert.Equal(sha, result.MergeCommitSha);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GetBackportCommitRejectsPullRequestMergedIntoTopicBranch()
    {
        var result = await InvokeHarnessAsync<BackportCommitResult>(
            "getBackportCommit",
            new { pullRequest = new { merged = true, merge_commit_sha = new string('c', 40), @base = new { @ref = "feature/main" } } });

        Assert.Null(result.MergeCommitSha);
        Assert.Equal("Only pull requests merged into `main` or a `release/*` branch can be backported.", result.Error);
    }

    [Fact]
    [RequiresTools(["node", "git"])]
    public async Task ApplyBackportKeepsDiffQuotedInCommitMessageAsText()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var origin = CreateOrigin(workspace);
        File.WriteAllText(Path.Combine(origin, "README.md"), "the typo\n");
        GitCli.Run(origin, "add", "-A");
        var messagePath = Path.Combine(workspace.Path, "message.txt");
        File.WriteAllText(messagePath, $"""
            Fix typo

            diff --git a/{QuotedDiffPath} b/{QuotedDiffPath}
            new file mode 100644
            --- /dev/null
            +++ b/{QuotedDiffPath}
            @@ -0,0 +1 @@
            +example

            """);
        GitCli.Run(origin, "commit", "-q", "-F", messagePath);
        var mergeCommit = GitCli.Run(origin, "rev-parse", "HEAD");
        var checkout = CloneAtRelease(workspace, origin);

        var result = await InvokeHarnessAsync<ApplyBackportResult>("applyBackport", new { repoPath = checkout, mergeCommitSha = mergeCommit });

        Assert.True(result.Success, result.Output);
        Assert.Equal("README.md", ChangedFiles(checkout));
        Assert.Equal("the typo\n", File.ReadAllText(Path.Combine(checkout, "README.md")));
    }

    [Fact]
    [RequiresTools(["node", "git"])]
    public async Task ApplyBackportReplaysOnlyPullRequestChangesOfMergeCommit()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var origin = CreateOrigin(workspace);
        CommitFile(origin, "main-only.txt", "not for release");
        GitCli.Run(origin, "checkout", "-q", "-b", "feature");
        CommitFile(origin, "feature.txt", "feature");
        GitCli.Run(origin, "checkout", "-q", "main");
        GitCli.Run(origin, "merge", "-q", "--no-ff", "-m", "Merge feature", "feature");
        var mergeCommit = GitCli.Run(origin, "rev-parse", "HEAD");
        var checkout = CloneAtRelease(workspace, origin);

        var result = await InvokeHarnessAsync<ApplyBackportResult>("applyBackport", new { repoPath = checkout, mergeCommitSha = mergeCommit });

        Assert.True(result.Success, result.Output);
        Assert.Equal("feature.txt", ChangedFiles(checkout));
    }

    [Fact]
    [RequiresTools(["node", "git"])]
    public async Task ApplyBackportRefusesWorkflowFileChanges()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var origin = CreateOrigin(workspace);
        CommitFile(origin, WorkflowFilePath, "on: push");
        var mergeCommit = GitCli.Run(origin, "rev-parse", "HEAD");
        var checkout = CloneAtRelease(workspace, origin);

        var result = await InvokeHarnessAsync<ApplyBackportResult>("applyBackport", new { repoPath = checkout, mergeCommitSha = mergeCommit });

        Assert.False(result.Success);
        Assert.Equal("workflow-files", result.Reason);
        Assert.Equal(WorkflowFilePath, result.Output);
    }

    [Fact]
    [RequiresTools(["node", "git"])]
    public async Task ApplyBackportReportsConflicts()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var origin = CreateOrigin(workspace);
        GitCli.Run(origin, "checkout", "-q", "release");
        CommitFile(origin, "README.md", "release change");
        GitCli.Run(origin, "checkout", "-q", "main");
        CommitFile(origin, "README.md", "main change");
        var mergeCommit = GitCli.Run(origin, "rev-parse", "HEAD");
        var checkout = CloneAtRelease(workspace, origin);

        var result = await InvokeHarnessAsync<ApplyBackportResult>("applyBackport", new { repoPath = checkout, mergeCommitSha = mergeCommit });

        Assert.False(result.Success);
        Assert.Equal("conflict", result.Reason);
        Assert.Contains("CONFLICT (content): Merge conflict in README.md", result.Output);
    }

    private static string CleanupScript()
    {
        var cleanup = Mapping(Mapping(LoadWorkflow(), "jobs"), "cleanup");
        var steps = Assert.IsType<YamlSequenceNode>(cleanup.Children[new YamlScalarNode("steps")]);
        var step = Assert.IsType<YamlMappingNode>(Assert.Single(steps));
        return Scalar(Mapping(step, "with"), "script");
    }

    private static string CreateOrigin(TemporaryWorkspace workspace)
    {
        var origin = Path.Combine(workspace.Path, "origin");
        Directory.CreateDirectory(origin);
        GitCli.Run(origin, "init", "-q", "-b", "main");
        ConfigureIdentity(origin);
        CommitFile(origin, "README.md", "teh typo\n");
        GitCli.Run(origin, "branch", "release");
        return origin;
    }

    private static string CloneAtRelease(TemporaryWorkspace workspace, string origin)
    {
        var checkout = Path.Combine(workspace.Path, "checkout");
        GitCli.Run(workspace.Path, "clone", "-q", "--branch", "release", origin, checkout);
        ConfigureIdentity(checkout);
        return checkout;
    }

    private static void ConfigureIdentity(string repo)
    {
        GitCli.Run(repo, "config", "user.name", "test");
        GitCli.Run(repo, "config", "user.email", "test@example.com");
        GitCli.Run(repo, "config", "commit.gpgsign", "false");
    }

    private static void CommitFile(string repo, string relativePath, string content)
    {
        var path = Path.Combine(repo, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        GitCli.Run(repo, "add", "-A");
        GitCli.Run(repo, "commit", "-q", "-m", $"Update {relativePath}");
    }

    private static string ChangedFiles(string repo)
        => GitCli.Run(repo, "diff", "--name-only", "origin/release", "HEAD");

    private async Task<T> InvokeHarnessAsync<T>(string operation, object payload)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var requestPath = Path.Combine(workspace.Path, "request.json");
        await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new { operation, payload }, s_jsonOptions));

        using var command = new NodeCommand(output, nameof(BackportWorkflowTests))
            .WithTimeout(TimeSpan.FromMinutes(1));
        var result = await command.ExecuteScriptAsync(
            Path.Combine(RepoRoot.Path, "tests", "Infrastructure.Tests", "WorkflowScripts", "backport.harness.js"),
            requestPath);
        Assert.True(result.ExitCode == 0, result.Output);

        var response = JsonSerializer.Deserialize<HarnessResponse<T>>(result.Output, s_jsonOptions);
        Assert.NotNull(response);
        return response.Result;
    }

    private static YamlMappingNode LoadWorkflow()
    {
        using var reader = File.OpenText(Path.Combine(RepoRoot.Path, WorkflowRelativePath));
        var yaml = new YamlStream();
        yaml.Load(reader);
        return Assert.IsType<YamlMappingNode>(Assert.Single(yaml.Documents).RootNode);
    }

    private static YamlMappingNode Mapping(YamlMappingNode node, string key)
        => Assert.IsType<YamlMappingNode>(node.Children[new YamlScalarNode(key)]);

    private static string Scalar(YamlMappingNode node, string key)
        => Assert.IsType<YamlScalarNode>(node.Children[new YamlScalarNode(key)]).Value!;

    private sealed record HarnessResponse<T>(T Result);

    private sealed record BackportCommitResult(string? MergeCommitSha, string? Error);

    private sealed record ApplyBackportResult(bool Success, string? Reason, string? Output);
}
