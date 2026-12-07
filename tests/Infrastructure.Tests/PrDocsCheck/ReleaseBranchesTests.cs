// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.PrDocsCheck;
using Aspire.TestUtilities;
using Xunit;
using ToolProcessResult = Aspire.PrDocsCheck.ProcessResult;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Tests for the pr-docs-check <c>enumerate-release-branches</c> command, which lists
/// microsoft/aspire.dev <c>release/*</c> branches through the GitHub API.
/// </summary>
public sealed class ReleaseBranchesTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["git"])]
    public void IgnoresCollidingOriginReleaseRefAbsentFromAspireDev()
    {
        // The PR checkout configures origin for microsoft/aspire, so a local origin/release/* ref
        // says nothing about aspire.dev and must not be reported.
        using var workspace = TemporaryWorkspace.Create(output);
        GitCli.Run(workspace.Path, "init", "--initial-branch=main");
        GitCli.Run(
            workspace.Path,
            "-c", "user.name=Branch Enumeration Tests",
            "-c", "user.email=branch-enumeration@example.test",
            "commit", "--allow-empty", "-m", "Create source branch");
        GitCli.Run(workspace.Path, "update-ref", "refs/remotes/origin/release/99.9", "HEAD");
        var calls = new List<(string FileName, IReadOnlyList<string> Arguments)>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new Cli(stdout, stderr, _ => null, workspace.Path)
        {
            RunProcess = (fileName, arguments, _, _, _) =>
            {
                calls.Add((fileName, arguments));
                return new ToolProcessResult(0, [], "");
            },
        };

        var exitCode = cli.RunEnumerateReleaseBranches([]);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
        var call = Assert.Single(calls);
        Assert.Equal("gh", call.FileName);
        Assert.Contains("/repos/microsoft/aspire.dev/branches?per_page=100", call.Arguments);
    }

    [Fact]
    public void SortsAndDeduplicatesApiReleaseBranches()
    {
        var branches = ReleaseBranches.Enumerate((_, _, _, _, _) =>
            new ToolProcessResult(0, "release/13.5\nrelease/13.4\nrelease/13.5\n"u8.ToArray(), ""));

        Assert.Equal(["release/13.4", "release/13.5"], branches);
    }

    [Fact]
    public void ReportsApiFailure()
    {
        var error = Assert.Throws<BranchEnumerationException>(() => ReleaseBranches.Enumerate((_, _, _, _, _) =>
            new ToolProcessResult(1, [], "API unavailable")));

        Assert.Equal("API unavailable", error.Message);
    }
}
