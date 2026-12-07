// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Runs each pr-docs-check file-based app the way the workflow does (<c>dotnet run app.cs</c>).
/// The other tests in this folder compile Lib/ straight into this assembly, so only these catch
/// an app missing an <c>#:include</c>, an app calling the wrong handler, or a break in the
/// folder's isolation from parent Directory.Build.* files.
/// </summary>
public sealed class PrDocsCheckAppTests(ITestOutputHelper output)
{
    public static TheoryData<string, string> Apps => new()
    {
        { "linked-issues.cs", "usage: linked-issues.cs <pr.json>" },
        { "pr-context.cs", "usage: pr-context.cs <pr.json> <files.json> <out.json>" },
        { "signals.cs", "usage: signals.cs <pr.json> <files.json> <out.json>" },
        { "people.cs", "usage: people.cs team-candidates <pr.json>" },
        { "enumerate-release-branches.cs", "ERROR: No arguments are supported." },
        { "checkout-target.cs", "usage: checkout-target.cs <effective_target> <docs_work_branch>" },
        { "resolve-safe-output-target.cs", "usage: resolve-safe-output-target.cs --agent-output <path>" },
        { "validate-outcome.cs", "usage: validate-outcome.cs --agent-output <path>" },
    };

    [Fact]
    public void EveryAppIsCovered()
    {
        var apps = Directory.GetFiles(SourceDirectory, "*.cs").Select(Path.GetFileName).Order(StringComparer.Ordinal);
        var covered = Apps.Select(row => row.Data.Item1).Order(StringComparer.Ordinal);

        Assert.Equal(covered, apps);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task AppBuildsAndReportsUsage(string app, string expectedError)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";

        // Run from the app directory, as the workflow does (`env -C <dir>`), so the folder's own
        // global.json selects the SDK. Arguments that no app accepts make every app exit with a
        // usage error without touching the network or a git repository.
        var run = await TestProcessRunner.RunAsync(
            output,
            dotnet,
            ["run", app, "--", "--unknown-argument", "1", "2", "3", "4", "5"],
            SourceDirectory);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal("", run.StandardOutput);
        Assert.Contains(expectedError, run.StandardError, StringComparison.Ordinal);
    }

    private static string SourceDirectory => Path.Combine(RepoRoot.Path, ".github", "workflows", "pr-docs-check");
}
