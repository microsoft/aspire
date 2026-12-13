// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class AutoMergeOneLocTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["node"])]
    public async Task OnlyEligibleHandbacksAreApprovedAndQueued()
    {
        using var node = new NodeCommand(output, nameof(AutoMergeOneLocTests))
            .WithTimeout(TimeSpan.FromMinutes(1));
        var result = await node.ExecuteScriptAsync(
            "--test",
            Path.Combine(RepoRoot.Path, "tests", "Infrastructure.Tests", "WorkflowScripts", "auto-merge-oneloc.test.js"));

        Assert.True(result.ExitCode == 0, result.Output);
    }
}
