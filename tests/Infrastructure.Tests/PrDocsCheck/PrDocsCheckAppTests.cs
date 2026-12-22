// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Runs each pr-docs-check file-based app the way the workflow does (<c>dotnet run app.cs</c> from
/// the app directory), catching an app missing an <c>#:include</c> or <c>#:package</c>, broken
/// command wiring, or a break in the folder's isolation from parent Directory.Build.*, global.json,
/// and NuGet.config. The apps' logic is tested by the file-based xUnit apps in
/// <c>pr-docs-check/tests/</c>, which this class also runs so CI covers them.
/// </summary>
/// <remarks>
/// These tests share one class so xUnit runs them sequentially: concurrent <c>dotnet run</c>
/// invocations that build the same file-based app (a test app builds the app it <c>#:ref</c>s)
/// would race on the SDK's build output for that app.
/// </remarks>
public sealed class PrDocsCheckAppTests(ITestOutputHelper output)
{
    public static TheoryData<string, string> Apps => new()
    {
        { "linked-issues.cs", "Prints the same-repository issue" },
        { "pr-context.cs", "Writes .pr-docs-check/pr.json" },
        { "signals.cs", "Writes .pr-docs-check/signals.json" },
        { "people.cs", "Resolves who owns the docs PR" },
        { "enumerate-release-branches.cs", "Prints the release/* branches" },
        { "checkout-target.cs", "Checks out the resolved aspire.dev" },
        { "resolve-safe-output-target.cs", "Resolves and cross-checks" },
        { "validate-outcome.cs", "Validates the documentation outcome" },
    };

    [Fact]
    public void EveryAppIsCovered()
    {
        var apps = Directory.GetFiles(PrDocsCheckApps.SourceDirectory, "*.cs").Select(Path.GetFileName).Order(StringComparer.Ordinal);
        var covered = Apps.Select(row => row.Data.Item1).Order(StringComparer.Ordinal);

        Assert.Equal(covered, apps);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task AppBuildsAndPrintsHelp(string app, string expectedDescription)
    {
        // --help exercises the build, package restore, and command wiring without touching the
        // network or a git repository. Expected text is kept short because redirected help wraps.
        var run = await PrDocsCheckApps.RunAsync(output, app, "--help");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.StandardError);
        Assert.Contains(expectedDescription, run.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingArgumentIsAParseError()
    {
        var run = await PrDocsCheckApps.RunAsync(output, "signals.cs");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Required argument 'pr.json' missing", run.StandardError, StringComparison.Ordinal);
    }

    /// <summary>
    /// Discovered rather than listed so a new test app cannot be silently skipped;
    /// <see cref="EveryTestAppTargetsAnApp"/> guards against discovery finding nothing.
    /// </summary>
    public static TheoryData<string> TestApps => new(
        Directory.GetFiles(TestsDirectory, "*.tests.cs").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));

    private static string TestsDirectory => Path.Combine(PrDocsCheckApps.SourceDirectory, "tests");

    [Fact]
    public void EveryTestAppTargetsAnApp()
    {
        // A test app's file name sets its assembly name, and Directory.Build.targets grants
        // InternalsVisibleTo only to "<app>.tests", so each test app must be named after an app.
        var apps = Directory.GetFiles(PrDocsCheckApps.SourceDirectory, "*.cs").Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var testApps = TestApps.Select(row => row.Data).ToList();

        Assert.NotEmpty(testApps);
        Assert.All(testApps, testApp => Assert.Contains(testApp[..^".tests.cs".Length] + ".cs", apps));
    }

    [Theory]
    [MemberData(nameof(TestApps))]
    public async Task TestAppPasses(string testApp)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";

        // Run from tests/, as a developer does, so the test app resolves its relative #:ref and
        // #:include paths and picks up the folder's global.json, NuGet.config, and Directory.* files.
        var run = await TestProcessRunner.RunAsync(output, dotnet, ["run", testApp], TestsDirectory);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("=== TEST EXECUTION SUMMARY ===", run.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(" Failed: 0", run.StandardOutput, StringComparison.Ordinal);
    }
}
