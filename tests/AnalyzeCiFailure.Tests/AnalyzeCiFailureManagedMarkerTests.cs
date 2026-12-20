// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;

namespace Infrastructure.Tests;

/// <summary>Checks managed issue markers inside test or job text, CRLF managed sections and partial issue failures.</summary>
[TestClass]
public sealed partial class AnalyzeCiFailureManagedMarkerTests(TestContext output) : AnalyzeCiFailureScenario(output)
{
    [TestMethod]
    [DataRow("occurrences:start", false, false)]
    [DataRow("tests:end", false, true)]
    [DataRow("occurrences:start", true, true)]
    [DataRow("tests:end", true, false)]
    [RequiresTools(["git"])]
    public async Task PublicationTreatsInlineManagedMarkersAsTestOrJobText(string marker, bool inJob, bool crlf)
    {
        await WriteGroupedFixtureAsync();
        var text = $"Name <!-- ci-failure-{marker} --> value";
        var data = EvidenceDirectory;
        var analysis = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(analysis, "analysis-result.json");
        var causePath = Path.Combine(analysis, "causes", "debugger-timeout.json");
        var trustedPath = Path.Combine(data, "test-failures.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        var collected = JsonNode.Parse(await File.ReadAllTextAsync(trustedPath))!;
        if (inJob)
        {
            await File.WriteAllTextAsync(
                Path.Combine(data, "diagnostics/failed-jobs.json"),
                new JsonArray(new JsonObject { ["id"] = 123, ["name"] = text }).ToJsonString());
            foreach (var test in summary["failed_tests"]!.AsArray())
            {
                test!["job"] = text;
            }
            foreach (var test in collected.AsArray())
            {
                test!["job"] = text;
            }
        }
        else
        {
            summary["failed_tests"]![0]!["name"] = text;
            cause["tests"]![0]!["name"] = text;
            collected[0]!["test"] = text;
        }
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());
        await File.WriteAllTextAsync(trustedPath, collected.ToJsonString());

        var first = await RunSuccessfulGroupedPublicationAsync();

        Assert.IsTrue(first.ExitCode == 0, first.Output);
        var body = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        if (crlf)
        {
            body = body.ReplaceLineEndings("\r\n");
        }
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "issue.json"),
            new JsonArray(new JsonObject
            {
                ["number"] = 77,
                ["state"] = "open",
                ["body"] = body,
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
            }).ToJsonString());
        foreach (var file in new[] { Path.Combine(data, "run-context.json"), Path.Combine(data, "diagnostics/run.json"), summaryPath })
        {
            var run = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            run[Path.GetFileName(file) == "run.json" ? "id" : "run_id"] = 124;
            if (Path.GetFileName(file) == "run.json")
            {
                run["html_url"] = "https://github.com/microsoft/aspire/actions/runs/124";
            }
            await File.WriteAllTextAsync(file, run.ToJsonString());
        }

        var second = await RunPublicationCommandAsync();

        Assert.IsTrue(second.ExitCode == 0, second.Output);
        var updated = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        Assert.Contains("[123](https://github.com/microsoft/aspire/actions/runs/123)", updated, StringComparison.Ordinal);
        Assert.Contains("[124](https://github.com/microsoft/aspire/actions/runs/124)", updated, StringComparison.Ordinal);
        Assert.Contains(text, updated, StringComparison.Ordinal);
        foreach (var managed in new[] { "occurrences:start", "occurrences:end", "tests:start", "tests:end" })
        {
            Assert.AreEqual(1, updated.Split('\n').Count(line => line.TrimEnd('\r') == $"<!-- ci-failure-{managed} -->"));
        }
    }

    [TestMethod]
    [DataRow("occurrences:start")]
    [DataRow("tests:end")]
    [RequiresTools(["git"])]
    public async Task PublicationKeepsGenuinelyAmbiguousWholeLineMarkersUnsupported(string marker)
    {
        await WriteGroupedFixtureAsync();
        var body = marker == "occurrences:start"
            ? ExistingGroupedIssue.Replace("## Occurrences\n", "<!-- ci-failure-occurrences:start -->\n## Occurrences\n", StringComparison.Ordinal)
            : ExistingGroupedIssue.Replace(
                "Operator notes: keep this.",
                "Operator notes: keep this.\n<!-- ci-failure-tests:start -->\nold tests\n<!-- ci-failure-tests:end -->\n<!-- ci-failure-tests:end -->",
                StringComparison.Ordinal);

        var result = await RunSuccessfulGroupedPublicationAsync(body: body, state: "closed");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.IsFalse(File.Exists(Path.Combine(_workspace.Path, "issue-body.md")));
        Assert.IsNotNull(FindIssuePatch("state", "open"));
        var original = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue.json")))!;
        Assert.AreEqual(body, original[0]!["body"]!.GetValue<string>());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task SameRunPublicationReplayRecognizesCrLfManagedSectionsWithoutAppendingOccurrence()
    {
        await WriteGroupedFixtureAsync();
        var first = await RunSuccessfulGroupedPublicationAsync();
        Assert.IsTrue(first.ExitCode == 0, first.Output);
        var bodyPath = Path.Combine(_workspace.Path, "issue-body.md");
        var body = (await File.ReadAllTextAsync(bodyPath))
            .Replace(
                "<!-- ci-failure-occurrences:start -->",
                "Operator notes: preserve CRLF replay.\n\n<!-- ci-failure-occurrences:start -->",
                StringComparison.Ordinal)
            .ReplaceLineEndings("\r\n");
        Assert.Contains("<!-- ci-failure-tests:start -->\r\n", body, StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "issue.json"),
            new JsonArray(new JsonObject
            {
                ["number"] = 77,
                ["state"] = "open",
                ["body"] = body,
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
            }).ToJsonString());
        File.Delete(bodyPath);

        var replay = await RunPublicationCommandAsync();

        Assert.IsTrue(replay.ExitCode == 0, replay.Output);
        var updated = await File.ReadAllTextAsync(bodyPath);
        foreach (var managed in new[] { "occurrences:start", "occurrences:end", "tests:start", "tests:end" })
        {
            Assert.AreEqual(1, updated.Split('\n').Count(line => line.TrimEnd('\r') == $"<!-- ci-failure-{managed} -->"));
        }
        Assert.AreEqual(1, updated.Split('\n').Count(line => line.TrimEnd('\r') == "## Observed tests"));
        Assert.EndsWith("<!-- ci-failure-occurrences:end -->", updated.TrimEnd(), StringComparison.Ordinal);
        Assert.Contains("Operator notes: preserve CRLF replay.", updated, StringComparison.Ordinal);
        var remote = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show", "refs/heads/memory/ci-failure-analysis:causes/debugger-timeout.json"]);
        Assert.AreEqual(0, remote.ExitCode);
        var history = JsonNode.Parse(remote.Output)!;
        Assert.AreEqual(123, Assert.ContainsSingle(history["occurrences"]!.AsArray())!["run_id"]!.GetValue<int>());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task LaterIssueFailureKeepsEarlierLocalLinkAndAllDurableOccurrences()
    {
        await WriteLaterIssueFailureFixtureAsync();
        var analysisDirectory = Path.Combine(_workspace.Path, "ci-analysis-output");

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("POST /repos/microsoft/aspire/issues: HTTP 500.", result.Output, StringComparison.Ordinal);
        var recovery = RecoveryDirectory("publication");
        Assert.IsTrue(File.Exists(Path.Combine(recovery, "manifest.json")));
        var recoveryOutcome = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.AnalysisOutcome>(
            await File.ReadAllTextAsync(Path.Combine(recovery, "collection-outcome.json")));
        Assert.AreEqual("failed", recoveryOutcome.Status);
        Assert.AreEqual("publication", Assert.ContainsSingle(recoveryOutcome.Problems).Stage);
        foreach (var id in new[] { "debugger-timeout", "second-timeout" })
        {
            Assert.IsTrue(File.Exists(Path.Combine(recovery, "requests", $"{id}.issue-body.md")));
            var path = Path.Combine(_workspace.Path, "memory-repo", "causes", $"{id}.json");
            var local = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            Assert.AreEqual(
                id == "debugger-timeout" ? "https://github.com/microsoft/aspire/issues/77" : null,
                local["issue_url"]?.GetValue<string>());
            var durable = await RunProcessAsync(
                "git",
                ["--no-pager", "--git-dir", "remote.git",
                "show", $"refs/heads/memory/ci-failure-analysis:causes/{id}.json"]);
            Assert.IsTrue(durable.ExitCode == 0, durable.Output);
            var stored = JsonNode.Parse(durable.Output)!;
            Assert.IsNull(stored["issue_url"]);
            var occurrence = Assert.ContainsSingle(stored["occurrences"]!.AsArray())!;
            Assert.AreEqual(123, occurrence["run_id"]!.GetValue<int>());
            Assert.AreEqual(2, occurrence["tests"]!.AsArray().Count);
            Assert.IsFalse(File.Exists(Path.Combine(analysisDirectory, $"{id}.issue-body.md")));
        }
        Assert.IsFalse(File.Exists(Path.Combine(_workspace.Path, "pr-comment.md")));
    }
}
