// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class ReproduceFlakyTestsWorkflowTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task RunnerMatrixValidationTestsPassOnWindows() => RunTests("python");

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task RunnerMatrixValidationTestsPassOnUnix() => RunTests("python3");

    private async Task RunTests(string python)
    {
        var result = await TestProcessRunner.RunAsync(
            output,
            python,
            [
                "-m",
                "unittest",
                "discover",
                "-s",
                ".github/workflows/reproduce-flaky-tests",
                "-p",
                "test_*.py",
                "-v"
            ],
            RepoRoot.Path);

        Assert.True(
            result.ExitCode == 0,
            $"{python} exited with code {result.ExitCode}.{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}{result.StandardError}");
    }
}
