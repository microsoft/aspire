#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../changelog.cs

using Xunit;

public sealed class ChangelogTests
{
    [Fact]
    public void BatchSkipsProcessedPullRequestsBeforeApplyingLimit()
    {
        var trackers = Directory.CreateTempSubdirectory("changelog-trackers-");
        try
        {
            File.WriteAllText(Path.Combine(trackers.FullName, "20261105T0030-42.json"), "");
            File.WriteAllText(Path.Combine(trackers.FullName, "notes.json"), "");

            var batch = MilestoneChangelog.Unprocessed(
                [new() { ["number"] = 42L }, new() { ["number"] = 43L }, new() { ["number"] = 44L }],
                trackers.FullName,
                batchSize: 1);

            Assert.Equal(43L, Assert.Single(batch)["number"]!.GetValue<long>());
        }
        finally
        {
            trackers.Delete(recursive: true);
        }
    }

    [Fact]
    public void WikiIndexAddsMilestoneBeforeExistingEntriesWithoutDuplicatingIt()
    {
        const string home = "# Wiki\n\n## Change logs\n\n- [17.0 Change log](17.0-Change-log)\n\n## Links\n";
        const string link = "- [17.1 Change log](17.1-Change-log)";
        var updated = MilestoneChangelog.UpdateWikiHome(home, link);

        Assert.Equal("# Wiki\n\n## Change logs\n\n- [17.1 Change log](17.1-Change-log)\n- [17.0 Change log](17.0-Change-log)\n\n## Links\n", updated);
        Assert.Equal(updated, MilestoneChangelog.UpdateWikiHome(updated, link));
    }
}
