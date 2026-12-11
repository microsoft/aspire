// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Runs the dotnet-servicing-update file-based apps the way the workflow does (<c>dotnet run app.cs</c>
/// from the app directory), catching broken argument handling or a break in the folder's isolation
/// from the repository's Directory.Build.*, global.json, and NuGet.config. The apps' logic is tested
/// by the file-based xUnit apps in <c>dotnet-servicing-update/tests/</c>, which this class also runs
/// so CI covers them.
/// </summary>
/// <remarks>
/// These tests share one class so xUnit runs them sequentially: concurrent <c>dotnet run</c>
/// invocations that build the same file-based app (a test app builds the app it <c>#:ref</c>s)
/// would race on the SDK's build output for that app.
/// </remarks>
[Trait("Category", "AgenticWorkflow")]
public sealed class DotNetServicingUpdateAppTests(ITestOutputHelper output)
{
    private static string SourceDirectory => Path.Combine(RepoRoot.Path, ".github", "workflows", "dotnet-servicing-update");

    private static string TestsDirectory => Path.Combine(SourceDirectory, "tests");

    [Theory]
    [InlineData("detect.cs", "Usage: dotnet run detect.cs -- <repo-root> <output-json>")]
    [InlineData("patch-gate.cs", "Usage: dotnet run patch-gate.cs -- <patch-directory> <agent-output-json> <targets-json> <workflow-md>")]
    public async Task AppBuildsAndPrintsUsageWithoutArguments(string app, string usage)
    {
        var run = await RunAsync(SourceDirectory, ["run", app]);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(usage, run.StandardError.Trim());
    }

    [Fact]
    public async Task PatchGateFailsTheStepWithAnAnnotationAndPassesWithoutOutputs()
    {
        // The workflow relies on the exit code to stop the create_pull_request handler and on the
        // ::error:: prefix to surface the reason codes in the run summary.
        using var workspace = TemporaryWorkspace.Create(output);
        var patches = Directory.CreateDirectory(Path.Combine(workspace.Path, "patches")).FullName;
        var missing = Path.Combine(workspace.Path, "missing.json");
        var workflow = Path.Combine(RepoRoot.Path, ".github", "workflows", "dotnet-servicing-update.md");

        var passed = await RunAsync(SourceDirectory, ["run", "patch-gate.cs", "--", patches, missing, missing, workflow]);
        await File.WriteAllTextAsync(Path.Combine(patches, "aw-dotnet-servicing.bundle"), "bundle");
        var failed = await RunAsync(SourceDirectory, ["run", "patch-gate.cs", "--", patches, missing, missing, workflow]);

        Assert.Equal(0, passed.ExitCode);
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("::error::.NET servicing patch gate failed: aw-dotnet-servicing.bundle bundle-transport", failed.StandardError.Trim());
    }

    /// <summary>Discovered rather than listed so a new test app cannot be silently skipped.</summary>
    public static TheoryData<string> TestApps => new(
        Directory.GetFiles(TestsDirectory, "*.tests.cs").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));

    [Fact]
    public void EveryTestAppTargetsAnApp()
    {
        // A test app's file name sets its assembly name, and Directory.Build.targets grants
        // InternalsVisibleTo only to "<app>.tests", so each test app must be named after an app.
        var apps = Directory.GetFiles(SourceDirectory, "*.cs").Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var testApps = TestApps.Select(row => row.Data).ToList();

        Assert.NotEmpty(testApps);
        Assert.All(testApps, testApp => Assert.Contains(testApp[..^".tests.cs".Length] + ".cs", apps));
    }

    [Theory]
    [MemberData(nameof(TestApps))]
    public async Task TestAppPasses(string testApp)
    {
        // Run from tests/, as a developer does, so the test app resolves its relative #:ref path and
        // picks up the folder's global.json and Directory.* files.
        var run = await RunAsync(TestsDirectory, ["run", testApp]);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("=== TEST EXECUTION SUMMARY ===", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(" Failed: 0", run.StandardOutput, StringComparison.Ordinal);
    }

    private Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        return TestProcessRunner.RunAsync(output, dotnet, arguments, workingDirectory);
    }
}
