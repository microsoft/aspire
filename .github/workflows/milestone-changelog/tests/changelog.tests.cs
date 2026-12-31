#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../changelog.cs

using Xunit;

public sealed class ChangelogTests
{
    [Theory]
    [InlineData("prs")]
    [InlineData("prs-docs")]
    public void BatchRetriesMismatchedTrackersBeforeApplyingLimit(string trackerDirectory)
    {
        var memory = Directory.CreateTempSubdirectory("changelog-trackers-");
        try
        {
            var trackers = memory.CreateSubdirectory(trackerDirectory);
            const string tracker = """{"number":42,"mergedAt":"2026-11-05T00:30:00Z","status":"excluded"}""";
            File.WriteAllText(Path.Combine(trackers.FullName, "20261105T0030-42.json"), tracker);
            File.WriteAllText(Path.Combine(trackers.FullName, "20261105T0031-43.json"), tracker);
            var warnings = new List<string>();
            var loaded = ChangelogPage.Load(memory.FullName, warnings.Add);
            var processed = trackerDirectory == "prs" ? loaded.PrTrackers : loaded.DocsPrTrackers;

            var batch = MilestoneChangelog.Unprocessed(
                [new() { ["number"] = 42L }, new() { ["number"] = 43L }, new() { ["number"] = 44L }],
                processed.Select(tracker => tracker.Pr.Number),
                batchSize: 1);

            Assert.Equal(43L, Assert.Single(batch)["number"]!.GetValue<long>());
            Assert.StartsWith("Skipping tracker file 20261105T0031-43.json:", Assert.Single(warnings));
        }
        finally
        {
            memory.Delete(recursive: true);
        }
    }

    [Fact]
    public void MergeMemoryRemovesPersistedInvalidTrackerAndPreservesValidBranchCopy()
    {
        var root = Directory.CreateTempSubdirectory("changelog-memory-");
        try
        {
            var source = root.CreateSubdirectory("agent");
            var destination = root.CreateSubdirectory("branch");
            var incoming = source.CreateSubdirectory("prs");
            var existing = destination.CreateSubdirectory("prs");
            const string validName = "20261105T0030-42.json";
            const string invalidName = "20261105T0031-43.json";
            const string newName = "20261105T0032-44.json";
            const string valid = """{"number":42,"mergedAt":"2026-11-05T00:30:00Z","status":"excluded"}""";
            const string added = """{"number":44,"mergedAt":"2026-11-05T00:32:00Z","status":"excluded"}""";
            File.WriteAllText(Path.Combine(existing.FullName, validName), valid);
            File.WriteAllText(Path.Combine(existing.FullName, invalidName), valid);
            File.WriteAllText(Path.Combine(incoming.FullName, validName), added);
            File.WriteAllText(Path.Combine(incoming.FullName, newName), added);
            var warnings = new List<string>();

            var merged = MilestoneChangelog.MergeMemory(source.FullName, destination.FullName, warnings.Add);

            Assert.Equal([42L, 44L], merged.PrTrackers.Select(tracker => tracker.Pr.Number));
            Assert.Equal([validName, newName], Directory.EnumerateFiles(existing.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal(valid, File.ReadAllText(Path.Combine(existing.FullName, validName)));
            Assert.Collection(warnings,
                warning => Assert.StartsWith($"Skipping tracker file {validName}:", warning),
                warning => Assert.StartsWith($"Skipping tracker file {invalidName}:", warning));
        }
        finally
        {
            root.Delete(recursive: true);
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

    [Fact]
    public void RenderProducesWikiPageFromEntries()
    {
        var page = ChangelogPage.Render(PageData(
        [
            Entry("20261101T0900-fix-crash", "AppHost", "Bug fixes", "\U0001F41B", "Fix crash", "2026-11-01T09:00:00Z", prs: [12]),
            Entry("20261101T1000-new-command", "CLI", "New features", "\U0001F195", "New command", "2026-11-02T08:05:00Z", prs: [10, 11]) with
            {
                Owner = "jamesnk",
                DocsPrs = [5],
                Breaking = true,
                DocsRequired = true,
                CommunityContributors = ["@contrib"],
            },
        ]));

        string[] expected =
        [
            "## Table of Contents",
            "",
            "1 new feature, 1 bug fix",
            "",
            "- [\U0001F3E0 AppHost](#-apphost)",
            "- [\U0001F4BB CLI](#-cli)",
            "",
            "> \u2139\uFE0F This changelog is automatically generated from merged pull requests and may",
            "> contain inaccuracies. For official release notes, see",
            "> [https://aka.ms/notes](https://aka.ms/notes).",
            "",
            "## What's New",
            "",
            "- [2026-11-02 08:05 \u2014 \U0001F195 New command](#-new-command)",
            "- [2026-11-01 09:00 \u2014 \U0001F41B Fix crash](#-fix-crash)",
            "",
            "## \U0001F3E0 AppHost",
            "",
            "1 bug fix",
            "",
            "### Bug fixes",
            "",
            "#### \U0001F41B Fix crash",
            "",
            "Description of Fix crash.",
            "",
            "- Owner: [@davidfowl](https://github.com/davidfowl)",
            "- Changes: [#12](https://github.com/microsoft/aspire/pull/12)",
            "",
            "---",
            "",
            "## \U0001F4BB CLI",
            "",
            "1 new feature",
            "",
            "### New features",
            "",
            "#### \U0001F195 New command",
            "",
            "Description of New command.",
            "",
            "- Owner: [@jamesnk](https://github.com/jamesnk)",
            "- Changes: [#10](https://github.com/microsoft/aspire/pull/10), [#11](https://github.com/microsoft/aspire/pull/11)",
            "- Docs: [microsoft/aspire.dev#5](https://github.com/microsoft/aspire.dev/pull/5)",
            "- \u26A0\uFE0F **Breaking change**",
            "- \U0001F4DD **Documentation required**",
            "- \U0001F30D **Community contribution** by [@contrib](https://github.com/contrib)",
            "",
            "---",
            "",
            "**PRs processed:** \u2705 3 included \u00B7 \u274C 1 excluded \u00B7 \u23F3 2 unprocessed \u00B7 6 total merged in milestone",
            "([View full PR tracker](https://github.com/microsoft/aspire/blob/memory/milestone-changelog/17.1/prs/))",
            "**Docs PRs:** \u2705 1 included \u00B7 \u274C 0 excluded \u00B7 \u23F3 0 unprocessed \u00B7 1 total from [microsoft/aspire.dev](https://github.com/microsoft/aspire.dev)",
            "([View docs PR tracker](https://github.com/microsoft/aspire/blob/memory/milestone-changelog/17.1/prs-docs/))",
            "**PRs analyzed through:** [#11](https://github.com/microsoft/aspire/pull/11) merged 2026-11-02 08:05 UTC",
        ];
        Assert.Equal(string.Join("\n", expected), page);
    }

    [Fact]
    public void RenderGivesRepeatedEntryHeadingsUniqueAnchors()
    {
        var page = ChangelogPage.Render(PageData(
        [
            Entry("20261101T0900-fix-crash", "AppHost", "Bug fixes", "\U0001F41B", "Fix crash", "2026-11-01T09:00:00Z", prs: [1]),
            Entry("20261102T0900-fix-crash", "CLI", "Bug fixes", "\U0001F41B", "Fix crash", "2026-11-02T09:00:00Z", prs: [2]),
            Entry("20261103T0900-bug-fixes", "CLI", "Bug fixes", "", "Bug fixes", "2026-11-03T09:00:00Z", prs: [3]),
        ]));

        var whatsNew = page.Split("## What's New\n\n")[1].Split("\n\n")[0].Split('\n');
        Assert.Equal(
        [
            "- [2026-11-03 09:00 \u2014 Bug fixes](#bug-fixes-2)",
            "- [2026-11-02 09:00 \u2014 \U0001F41B Fix crash](#-fix-crash-1)",
            "- [2026-11-01 09:00 \u2014 \U0001F41B Fix crash](#-fix-crash)",
        ], whatsNew);
    }

    [Fact]
    public void RenderListsOnlyTenNewestEntriesInWhatsNew()
    {
        var entries = Enumerable.Range(1, 11)
            .Select(day => Entry($"202611{day:00}T0000-change-{day}", "CLI", "Improvements", "\u2728", $"Change {day}", $"2026-11-{day:00}T00:00:00Z", prs: [day]))
            .ToArray();

        var page = ChangelogPage.Render(PageData(entries));

        var whatsNew = page.Split("## What's New\n\n")[1].Split("\n\n")[0].Split('\n');
        Assert.Equal(10, whatsNew.Length);
        Assert.StartsWith("- [2026-11-11 00:00 \u2014 \u2728 Change 11]", whatsNew[0]);
        Assert.StartsWith("- [2026-11-02 00:00 \u2014 \u2728 Change 2]", whatsNew[^1]);
    }

    [Fact]
    public void LoadSkipsInvalidChangeFilesAndCountsTrackers()
    {
        var root = Directory.CreateTempSubdirectory("changelog-memory-");
        try
        {
            var memory = root.CreateSubdirectory("memory");
            var changes = memory.CreateSubdirectory("changes");
            var prs = memory.CreateSubdirectory("prs");
            var data = root.CreateSubdirectory("data");
            File.WriteAllText(Path.Combine(changes.FullName, "20261101T0900-good.json"),
                """{"area":"CLI","changeType":"Bug fixes","name":"Good","owner":"jamesnk","prs":[1],"breaking":true,"lastMergedAt":"2026-11-01T09:00:00Z"}""");
            File.WriteAllText(Path.Combine(changes.FullName, "20261101T1000-no-owner.json"),
                """{"area":"CLI","changeType":"Bug fixes","name":"No owner","prs":[2],"lastMergedAt":"2026-11-01T10:00:00Z"}""");
            File.WriteAllText(Path.Combine(changes.FullName, "20261101T1100-broken.json"), "{");
            File.WriteAllText(Path.Combine(changes.FullName, "20261101T1200-duplicate-owner.json"),
                """{"area":"CLI","changeType":"Bug fixes","name":"Duplicate","owner":"jamesnk","owner":"davidfowl","prs":[4],"lastMergedAt":"2026-11-01T12:00:00Z"}""");
            File.WriteAllText(Path.Combine(changes.FullName, "20261101T1300-string-flag.json"),
                """{"area":"CLI","changeType":"Bug fixes","name":"String flag","owner":"jamesnk","prs":[5],"breaking":"true","lastMergedAt":"2026-11-01T13:00:00Z"}""");
            File.WriteAllText(Path.Combine(prs.FullName, "20261101T0900-1.json"), """{"number":1,"mergedAt":"2026-11-01T09:00:00Z","status":"included"}""");
            File.WriteAllText(Path.Combine(prs.FullName, "20261101T1000-2.json"), """{"number":2,"mergedAt":"2026-11-01T10:00:00Z","status":"included"}""");
            File.WriteAllText(Path.Combine(prs.FullName, "20261102T0900-3.json"), """{"number":3,"mergedAt":"2026-11-02T09:00:00Z","status":"excluded"}""");
            File.WriteAllText(Path.Combine(prs.FullName, "20261103T0900-6.json"), """{"number":6,"mergedAt":"2026-11-03T09:00:00Z","status":"unprocessed"}""");
            File.WriteAllText(Path.Combine(prs.FullName, "20261103T1000-7.json"), "null");
            File.WriteAllText(Path.Combine(prs.FullName, "20261104T0900-8.json"), """{"number":1,"mergedAt":"2026-11-04T09:00:00Z","status":"included"}""");
            File.WriteAllText(Path.Combine(data.FullName, "all-milestone-prs.json"), "[{},{},{},{},{},{}]");
            File.WriteAllText(Path.Combine(data.FullName, "all-docs-prs.json"), "[]");
            var warnings = new List<string>();

            var loaded = ChangelogPage.Load(memory.FullName, warnings.Add);
            var (prCounts, docsCounts) = ChangelogPage.ReadCounts(loaded, data.FullName);

            var entry = Assert.Single(loaded.Entries);
            Assert.Equal("20261101T0900-good", entry.Id);
            Assert.True(entry.Breaking);
            Assert.False(entry.DocsRequired);
            Assert.Collection(warnings,
                warning => Assert.Equal("Skipping change file 20261101T1000-no-owner.json: missing owner", warning),
                warning => Assert.StartsWith("Skipping 20261101T1100-broken.json:", warning),
                warning => Assert.StartsWith("Skipping 20261101T1200-duplicate-owner.json:", warning),
                warning => Assert.Equal("Skipping change file 20261101T1300-string-flag.json: breaking must be true or false", warning),
                warning => Assert.Equal("Skipping tracker file 20261101T1000-2.json: PR #2 is included but no valid change entry lists it.", warning),
                warning => Assert.Equal("Skipping tracker file 20261103T0900-6.json: expected status (included or excluded), number, and mergedAt.", warning),
                warning => Assert.Equal("Skipping 20261103T1000-7.json: expected a JSON object, found null.", warning),
                warning => Assert.Equal("Skipping tracker file 20261104T0900-8.json: the filename PR number must match the JSON number (1).", warning));
            Assert.Equal(
                [
                    "changes/20261101T1000-no-owner.json",
                    "changes/20261101T1100-broken.json",
                    "changes/20261101T1200-duplicate-owner.json",
                    "changes/20261101T1300-string-flag.json",
                    "prs/20261101T1000-2.json",
                    "prs/20261103T0900-6.json",
                    "prs/20261103T1000-7.json",
                    "prs/20261104T0900-8.json",
                ],
                loaded.SkippedFiles.Select(file => Path.GetRelativePath(memory.FullName, file).Replace('\\', '/')));
            Assert.Equal(new TrackerCounts(1, 1, 6), prCounts);
            Assert.Equal(4, prCounts.Unprocessed);
            Assert.Equal(new TrackerCounts(0, 0, 0), docsCounts);
            Assert.Equal(3, loaded.AnalyzedThrough?.Number);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void NormalizeJsonMatchesJqSortKeysFormatting()
    {
        var normalized = ChangelogPage.NormalizeJson("""{"b":"\ud83d\udcca \"q\"","a":[],"c":{"z":1.50,"y":"line\nnext\u0001","x":{}}}""");

        Assert.Equal(
            "{\n  \"a\": [],\n  \"b\": \"\U0001F4CA \\\"q\\\"\",\n  \"c\": {\n    \"x\": {},\n    \"y\": \"line\\nnext\\u0001\",\n    \"z\": 1.50\n  }\n}\n",
            normalized);
        Assert.Equal(normalized, ChangelogPage.NormalizeJson(normalized));
    }

    [Theory]
    [InlineData("""{"owner":"a","owner":"b"}""")]
    [InlineData("""{"name":"\ud800"}""")]
    public void NormalizeJsonRejectsMalformedJson(string json)
    {
        // Publish catches JsonException to leave malformed files unformatted; any other exception would abort it.
        Assert.Throws<System.Text.Json.JsonException>(() => ChangelogPage.NormalizeJson(json));
    }

    [Theory]
    [InlineData("\U0001F3E0 AppHost", "-apphost")]
    [InlineData("\U0001F3F7\uFE0F WithTags renamed to Aspire_Tag", "\uFE0F-withtags-renamed-to-aspire_tag")]
    public void SlugMatchesGitHubHeadingAnchors(string heading, string expected)
    {
        Assert.Equal(expected, ChangelogPage.Slug(heading));
    }

    private static ChangeEntry Entry(string id, string area, string changeType, string emoji, string name, string lastMergedAt, long[] prs) =>
        new(id, area, "", changeType, emoji, name, $"Description of {name}.", "davidfowl", prs, [], false, false, [],
            DateTimeOffset.Parse(lastMergedAt, System.Globalization.CultureInfo.InvariantCulture));

    private static ChangelogPageData PageData(IReadOnlyList<ChangeEntry> entries) =>
        new("microsoft/aspire", "microsoft/aspire.dev", "17.1", "https://aka.ms/notes", entries,
            new TrackerCounts(3, 1, 6), new TrackerCounts(1, 0, 1),
            new TrackedPullRequest(11, DateTimeOffset.Parse("2026-11-02T08:05:00Z", System.Globalization.CultureInfo.InvariantCulture)));
}
