// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class CliE2eBatchTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task RunsEveryClassOnceAndRetainsFailureAndClassResults()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var result = await TestProcessRunner.RunAsync(
            output,
            "bash",
            [Path.Combine(RepoRoot.Path, "tests/Infrastructure.Tests/WorkflowScripts/cli-e2e-batch.harness.sh"), RepoRoot.Path, workspace.Path],
            RepoRoot.Path);

        Assert.Equal(0, result.ExitCode);
    }
}
