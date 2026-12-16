// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class CloseExpiredGhAwIssuesTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["node"])]
    public async Task ClosesOnlyEligibleExpiredIssuesAcrossPages()
    {
        using var node = new NodeCommand(output, nameof(CloseExpiredGhAwIssuesTests))
            .WithTimeout(TimeSpan.FromMinutes(1));
        var result = await node.ExecuteScriptAsync(
            Path.Combine(RepoRoot.Path, "tests", "Infrastructure.Tests", "WorkflowScripts", "close-expired-gh-aw-issues.harness.js"));

        Assert.True(result.ExitCode == 0, result.Output);
    }
}
