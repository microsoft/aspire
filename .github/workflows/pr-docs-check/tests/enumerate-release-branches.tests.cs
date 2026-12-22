#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../enumerate-release-branches.cs
#:include TestSupport.cs

using Aspire.PrDocsCheck;
using Xunit;

namespace PrDocsCheck.Tests;

/// <summary>
/// Tests for the pr-docs-check <c>enumerate-release-branches</c> command, which lists
/// microsoft/aspire.dev <c>release/*</c> branches through the GitHub API.
/// </summary>
public sealed class ReleaseBranchesTests
{
    [Fact]
    public void IgnoresCollidingOriginReleaseRefAbsentFromAspireDev()
    {
        // The PR checkout configures origin for microsoft/aspire, so a local origin/release/* ref
        // says nothing about aspire.dev and must not be reported.
        using var workspace = new TempDirectory();
        Git.Run(workspace.Path, "init", "--initial-branch=main");
        Git.Run(
            workspace.Path,
            "-c", "user.name=Branch Enumeration Tests",
            "-c", "user.email=branch-enumeration@example.test",
            "commit", "--allow-empty", "-m", "Create source branch");
        Git.Run(workspace.Path, "update-ref", "refs/remotes/origin/release/99.9", "HEAD");
        var calls = new List<(string FileName, IReadOnlyList<string> Arguments)>();

        var branches = ReleaseBranches.Enumerate((fileName, arguments, _, _, _) =>
        {
            calls.Add((fileName, arguments));
            return new ProcessResult(0, [], "");
        });

        Assert.Empty(branches);
        var call = Assert.Single(calls);
        Assert.Equal("gh", call.FileName);
        Assert.Contains("/repos/microsoft/aspire.dev/branches?per_page=100", call.Arguments);
    }

    [Fact]
    public void SortsAndDeduplicatesApiReleaseBranches()
    {
        var branches = ReleaseBranches.Enumerate((_, _, _, _, _) =>
            new ProcessResult(0, "release/13.5\nrelease/13.4\nrelease/13.5\n"u8.ToArray(), ""));

        Assert.Equal(["release/13.4", "release/13.5"], branches);
    }

    [Fact]
    public void ReportsApiFailure()
    {
        var error = Assert.Throws<BranchEnumerationException>(() => ReleaseBranches.Enumerate((_, _, _, _, _) =>
            new ProcessResult(1, [], "API unavailable")));

        Assert.Equal("API unavailable", error.Message);
    }
}

/// <summary>Tests for the child-process helper shared by the pr-docs-check apps.</summary>
public sealed class ProcessesTests
{
    // `git hash-object --stdin` reads stdin to EOF, so it blocks if stdin is left open.
    private static readonly string[] s_hashStdin = ["hash-object", "--stdin"];

    [Fact]
    public async Task ChildReadingStdinSeesEofWhenNoInputIsGiven()
    {
        var result = await Task.Run(() => Processes.Run("git", s_hashStdin)).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", result.StandardOutputText.Trim());
    }

    [Fact]
    public async Task ChildReceivesStandardInput()
    {
        var result = await Task.Run(() => Processes.Run("git", s_hashStdin, standardInput: "hello\n"u8.ToArray())).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", result.StandardOutputText.Trim());
    }
}
