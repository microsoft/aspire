// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Immutable;
using AnalyzeCiFailure;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Exercises aggregate issue publication without discarding independent causes or history.</summary>
public sealed partial class AnalyzeCiFailureWorkflowTests
{
    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledOverflowPublishesBoundedIndividualBatchesAndReplaysWithoutWrites()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);

        var first = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);

        Assert.True(first.ExitCode == 3, first.Output);
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(runPath))!;
        Assert.Single(pending["pending_cause_ids"]!.AsArray());
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        Assert.Equal(10, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var second = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.True(second.ExitCode == 0, second.Output);
        var complete = JsonNode.Parse(await File.ReadAllTextAsync(runPath))!;
        Assert.Empty(complete["pending_cause_ids"]!.AsArray());
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(11, issues.Count);
        foreach (var id in complete["causes"]!.AsArray().Select(id => id!.GetValue<string>()))
        {
            var history = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/causes", id + ".json")))!;
            Assert.Single(history["occurrences"]!.AsArray());
            Assert.Contains(issues, issue => issue!["html_url"]!.GetValue<string>() == history["issue_url"]!.GetValue<string>() &&
                issue["body"]!.GetValue<string>().StartsWith($"<!-- ci-failure-cause:{id} -->", StringComparison.Ordinal));
        }
        var before = (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET");

        var replay = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.True(replay.ExitCode == 0, replay.Output);
        Assert.Equal(before, (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET"));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledBatchFailureRetainsCommittedProgressAndResumesRemainingCauses(int status)
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 21);
        var first = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);
        Assert.True(first.ExitCode == 3, first.Output);
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");
        var mutations = (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET");
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "next-mutation-status"),
            status.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var failure = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.Equal(1, failure.ExitCode);
        Assert.Contains($"HTTP {status}", failure.Output, StringComparison.Ordinal);
        Assert.Equal(mutations + 1, (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET"));
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        Assert.Equal(11, JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray().Count);
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        Assert.Equal(10, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);

        var resumed = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.True(resumed.ExitCode == 3, resumed.Output);
        Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray());
        Assert.Equal(20, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        var completed = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");
        Assert.True(completed.ExitCode == 0, completed.Output);
        Assert.Equal(21, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        Assert.Empty(JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray());
    }

    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledBatchRecoversUnpushedLinksWithoutDuplicatingOrReopeningIssues()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        var hooks = Directory.CreateDirectory(Path.Combine(_workspace.Path, "remote.git/hooks")).FullName;
        await WriteExecutableAsync(Path.Combine(hooks, "pre-receive"), """
            #!/usr/bin/env bash
            calls=0
            if [ -f batch-push-count ]; then calls="$(cat batch-push-count)"; fi
            calls=$((calls + 1))
            printf '%s\n' "$calls" > batch-push-count
            if [ "$calls" = 2 ]; then
              printf '%s\n' 'injected issue-link push failure' >&2
              exit 1
            fi
            """);

        var failure = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);

        Assert.Equal(1, failure.ExitCode);
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(10, issues.Count);
        issues[0]!["state"] = "closed";
        issues[0]!["body"] = issues[0]!["body"]!.GetValue<string>() + "Operator closed this episode.";
        await File.WriteAllTextAsync(issuesPath, issues.ToJsonString());
        // Discard only the test's failed local checkout: recovery must use the
        // remote pending set, not links that failed to push.
        Directory.Delete(Path.Combine(_workspace.Path, "memory-repo"), recursive: true);
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var recovered = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.True(recovered.ExitCode == 3, recovered.Output);
        Assert.Equal(10, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        var completed = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");
        Assert.True(completed.ExitCode == 0, completed.Output);
        var updated = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(11, updated.Count);
        Assert.Equal("closed", updated[0]!["state"]!.GetValue<string>());
        Assert.Contains("Operator closed this episode.", updated[0]!["body"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("changed-membership")]
    [InlineData("duplicate-pending")]
    [InlineData("unknown-pending")]
    [InlineData("unreadable-pending")]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledBatchRejectsConflictingProgressBeforeIssueWrites(string scenario)
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        Assert.Equal(3, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        var path = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        var record = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        if (scenario == "changed-membership")
        {
            record["causes"]!.AsArray().RemoveAt(0);
        }
        else if (scenario == "duplicate-pending")
        {
            record["pending_cause_ids"]!.AsArray().Add(record["pending_cause_ids"]![0]!.DeepClone());
        }
        else
        {
            record["pending_cause_ids"] = scenario == "unknown-pending" ? new JsonArray("unknown-cause") : JsonValue.Create("not-an-array");
        }
        await File.WriteAllTextAsync(path, record.ToJsonString());
        var before = (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET");
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var rejected = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z");

        Assert.Equal(1, rejected.ExitCode);
        Assert.Equal(before, (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET"));
        Assert.Contains("publication", rejected.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledBatchKeepsUnwritableIssuesPending()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 21);
        var first = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);
        Assert.Equal(3, first.ExitCode);
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.DeepClone();
        var nextCauseId = pending[0]!.GetValue<string>();
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        var unwritable = issues[0]!.DeepClone();
        unwritable["number"] = 88;
        unwritable["html_url"] = "https://github.com/microsoft/aspire/issues/88";
        unwritable["body"] = unwritable["body"]!.GetValue<string>().Replace(
            "<!-- ci-failure-cause:cause-1 -->", $"<!-- ci-failure-cause:{nextCauseId} -->", StringComparison.Ordinal) +
            new string('x', count: 65000);
        issues.Add(unwritable);
        await File.WriteAllTextAsync(issuesPath, issues.ToJsonString());

        var result = await RunTypedPublicationCommandAsync(
            Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh"), "2026-10-21T02:00:00Z");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("cannot be published within its managed-section or body budget", result.Output, StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(pending, JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]));
        issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(11, issues.Count);
        Assert.True(JsonNode.DeepEquals(unwritable, issues.Single(issue => issue!["number"]!.GetValue<int>() == 88)));
    }

    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task ScheduledBatchesCreateLinkedIssuesForClosedRecurrence()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        Assert.Equal(3, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");
        Assert.Equal(0, (await RunTypedPublicationCommandAsync(fakeGh, "2026-10-21T01:00:00Z")).ExitCode);
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        foreach (var issue in issues)
        {
            issue!["state"] = "closed";
        }
        await File.WriteAllTextAsync(issuesPath, issues.ToJsonString());
        var bundle = TransientJson.Read<EvidenceBundle>(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")));
        var proposal = TransientJson.Read<AnalysisProposal>(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json")));
        bundle = bundle with
        {
            Run = bundle.Run with { Id = 124, Url = "https://github.com/microsoft/aspire/actions/runs/124" },
            PriorCauseIdentities = proposal.Causes.Cast<NewCauseProposal>().Select(cause =>
                new PriorCauseIdentity { Id = cause.Definition!.Id!, Type = CauseType.InfrastructureFailure }).ToImmutableArray(),
        };
        proposal = proposal with
        {
            Run = proposal.Run with { Id = 124 },
            Causes = proposal.Causes.Cast<NewCauseProposal>().Select(cause => (ProposedCause)new ExistingCauseProposal
            {
                Id = cause.Definition!.Id, JobIds = cause.JobIds, TestRefs = cause.TestRefs, Reason = "Same observed mechanism",
            }).ToImmutableArray(),
        };
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"), TransientJson.Write(bundle));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json"), TransientJson.Write(proposal));

        var first = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-22T01:00:00Z");
        var last = await RunTypedPublicationCommandAsync(fakeGh, "2026-10-22T01:00:00Z");

        Assert.True(first.ExitCode == 3, first.Output);
        Assert.True(last.ExitCode == 0, last.Output);
        var updated = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(22, updated.Count);
        foreach (var previous in issues)
        {
            var oldIssue = Assert.Single(updated, issue => issue!["number"]!.GetValue<int>() == previous!["number"]!.GetValue<int>());
            Assert.True(JsonNode.DeepEquals(previous, oldIssue));
            Assert.Single(updated.Skip(11), issue => issue!["body"]!.GetValue<string>().Contains(
                "Previous issue: " + previous!["html_url"]!.GetValue<string>(), StringComparison.Ordinal));
        }
    }

    private async Task WriteScheduledOverflowFixtureAsync(int causeCount)
    {
        await WriteOverflowFixtureAsync(causeCount, largeDiagnostics: false);
        var (bundle, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        bundle = bundle with
        {
            Run = bundle.Run with { Event = "schedule", HeadBranch = "main", WorkflowPath = ".github/workflows/tests-daily-smoke.yml" },
        };
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"), TransientJson.Write(bundle));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json"), TransientJson.Write(proposal));
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(11, 1)]
    [InlineData(15, 1)]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task OverflowUsesOneIssueWhileRetainingEveryCause(int causeCount, int issueCount)
    {
        var ids = Enumerable.Range(1, causeCount).Select(index => $"cause-{index}").ToArray();
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123, run_scope = "main", verdict = "transient-infra",
                failed_jobs = new[] { new { id = 123, classification = "transient-infra" } },
                failed_tests = Array.Empty<object>(), causes = ids,
            }),
            """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":123,"name":"Tests"}]""",
            ids.ToDictionary(id => id + ".json", id => CreateCause(id, "infra-failure", jobId: 123)));

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var requests = await ReadHttpRequestsAsync();
        Assert.Equal(issueCount, requests.Count(request =>
            request!["method"]!.GetValue<string>() == "POST" &&
            request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues"));
        var record = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/runs/123.json")))!;
        Assert.Equal(ids.Order(StringComparer.Ordinal), record["causes"]!.AsArray().Select(id => id!.GetValue<string>()).Order(StringComparer.Ordinal));
        foreach (var id in ids)
        {
            Assert.True(File.Exists(Path.Combine(_workspace.Path, "memory-repo/causes", id + ".json")));
        }
        if (causeCount > 10)
        {
            var body = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
            foreach (var id in ids)
            {
                Assert.Contains(id, body, StringComparison.Ordinal);
            }
            Assert.Equal("https://github.com/microsoft/aspire/issues/77", record["overflow_issue_url"]!.GetValue<string>());
        }
    }

    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task AggregateRecoversAfterCreationAndRetiresOnlyOwnedContinuationContent()
    {
        await WriteOverflowFixtureAsync(causeCount: 120, largeDiagnostics: true);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-overflow-comment-once"), "");
        var first = await RunSuccessfulGroupedPublicationAsync();
        Assert.Equal(1, first.ExitCode);
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var retry = await RunPublicationCommandAsync(fakeGh);

        Assert.True(retry.ExitCode == 0, retry.Output);
        var issuePath = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuePath))!;
        issues[0]!["body"] = issues[0]!["body"]!.GetValue<string>() + "Operator issue notes.";
        await File.WriteAllTextAsync(issuePath, issues.ToJsonString());
        var pagesPath = Path.Combine(_workspace.Path, "overflow-comments.json");
        var pages = JsonNode.Parse(await File.ReadAllTextAsync(pagesPath))!.AsArray();
        Assert.True(pages.Count > 0);
        pages[0]!["body"] = pages[0]!["body"]!.GetValue<string>() + "Operator continuation notes.";
        var pageCount = pages.Count;
        await File.WriteAllTextAsync(pagesPath, pages.ToJsonString());
        await WriteOverflowFixtureAsync(causeCount: 11, largeDiagnostics: false);
        for (var index = 12; index <= 120; index++)
        {
            File.Delete(Path.Combine(_workspace.Path, "ci-analysis-output/causes", $"cause-{index}.json"));
        }

        var shortened = await RunPublicationCommandAsync(fakeGh);

        Assert.True(shortened.ExitCode == 0, shortened.Output);
        var updated = JsonNode.Parse(await File.ReadAllTextAsync(pagesPath))!.AsArray();
        Assert.Equal(pageCount, updated.Count);
        Assert.Contains("Operator continuation notes.", updated[0]!["body"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.All(updated, page => Assert.Contains("superseded", page!["body"]!.GetValue<string>(), StringComparison.Ordinal));
        Assert.Contains("Operator issue notes.", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md")), StringComparison.Ordinal);
        var requests = await ReadHttpRequestsAsync();
        Assert.Equal(1, requests.Count(request => request!["method"]!.GetValue<string>() == "POST" &&
            request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues"));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("human")]
    [InlineData("duplicate")]
    [InlineData("broken-markers")]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task AggregatePreflightRejectsUnsafeDestinationsBeforeFurtherMutations(string scenario)
    {
        await WriteOverflowFixtureAsync(causeCount: 11, largeDiagnostics: false);
        var first = await RunSuccessfulGroupedPublicationAsync();
        Assert.True(first.ExitCode == 0, first.Output);
        var path = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
        var issue = issues[0]!;
        if (scenario == "locked")
        {
            issue["locked"] = true;
        }
        else if (scenario == "human")
        {
            issue["user"]!["login"] = "maintainer";
        }
        else if (scenario == "broken-markers")
        {
            issue["body"] = "<!-- ci-failure-overflow:123 -->\nNo managed section.";
        }
        else
        {
            var duplicate = issue.DeepClone();
            duplicate["number"] = 78;
            duplicate["html_url"] = "https://github.com/microsoft/aspire/issues/78";
            issues.Add(duplicate);
        }
        await File.WriteAllTextAsync(path, issues.ToJsonString());
        var before = (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET");
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var retry = await RunPublicationCommandAsync(fakeGh);

        Assert.Equal(1, retry.ExitCode);
        Assert.Equal(before, (await ReadHttpRequestsAsync()).Count(request => request!["method"]!.GetValue<string>() != "GET"));
    }

    [Fact]
    [RequiresTools(["bash", "git", "jq"])]
    public async Task AggregateReplayKeepsFirstStoredJobAttribution()
    {
        await WriteOverflowFixtureAsync(causeCount: 11, largeDiagnostics: false);
        var first = await RunSuccessfulGroupedPublicationAsync();
        Assert.True(first.ExitCode == 0, first.Output);
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/failed-jobs.json"), """[{"id":456,"name":"Replacement job"}]""");
        var path = Path.Combine(_workspace.Path, "ci-analysis-output/analysis-result.json");
        var report = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        report["failed_jobs"]![0]!["id"] = 456;
        await File.WriteAllTextAsync(path, report.ToJsonString());
        foreach (var file in Directory.GetFiles(Path.Combine(_workspace.Path, "ci-analysis-output/causes"), "*.json"))
        {
            var cause = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            cause["job_ids"] = new JsonArray(456);
            await File.WriteAllTextAsync(file, cause.ToJsonString());
        }
        var fakeGh = Path.Combine(Assert.Single(Directory.GetDirectories(_workspace.Path, "fake-bin-*")), "gh");

        var retry = await RunPublicationCommandAsync(fakeGh);

        Assert.True(retry.ExitCode == 0, retry.Output);
        var body = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        Assert.Equal(11, body.Split("Stored affected jobs (first occurrence): ` Tests `", StringSplitOptions.None).Length - 1);
        Assert.Equal(0, body.Split("Replacement job", StringSplitOptions.None).Length - 1);
    }

    [Theory]
    [InlineData("<!-- ci-failure-overflow-content:start -->")]
    [InlineData("<!-- ci-failure-overflow-content:end -->")]
    public void AggregateInlineDiagnosticMarkersRemainDataDuringReplay(string diagnostic)
    {
        const string marker = "<!-- ci-failure-overflow:123 -->";
        var content = "Diagnostic: " + MarkdownFormatting.CodeSpan(diagnostic) + "\n";
        var first = OverflowIssueRenderer.Merge(existing: null, marker, content);

        var replay = OverflowIssueRenderer.Merge(first, marker, content);

        Assert.Equal(first, replay);
    }

    private async Task WriteOverflowFixtureAsync(int causeCount, bool largeDiagnostics)
    {
        var ids = Enumerable.Range(1, causeCount).Select(index => $"cause-{index}").ToArray();
        var definitions = ids.ToDictionary(id => id + ".json", id =>
        {
            var cause = JsonNode.Parse(CreateCause(id, "infra-failure", jobId: 123))!;
            if (largeDiagnostics)
            {
                cause["title"] = new string('t', count: 200) + id;
                cause["error_pattern"] = new string('e', count: 480) + id;
            }
            return cause.ToJsonString();
        });
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123, run_scope = "main", verdict = "transient-infra",
                failed_jobs = new[] { new { id = 123, classification = "transient-infra" } },
                failed_tests = Array.Empty<object>(), causes = ids,
            }),
            """{"run_id":123,"run_scope":"main","pr_numbers":""}""",
            """[{"id":123,"name":"Tests"}]""",
            definitions);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void AggregateUpdatesPreserveOperatorNotesAndLineEndings(string newline)
    {
        const string marker = "<!-- ci-failure-overflow:123 -->";
        var existing = OverflowIssueRenderer.Merge(existing: null, marker, "Old report").ReplaceLineEndings(newline) + "Operator notes: keep this.";

        var updated = OverflowIssueRenderer.Merge(existing, marker, "New report");

        Assert.Equal(
            (marker + "\n<!-- ci-failure-overflow-content:start -->\nNew report\n<!-- ci-failure-overflow-content:end -->").ReplaceLineEndings("\n") +
            newline + "Operator notes: keep this.",
            updated.Replace(marker + "\r\n", marker + "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void AggregatePagesRetainEveryEntryWithinTheIssueBodyBudget()
    {
        var rows = Enumerable.Range(1, count: 300).Select(index => $"cause-{index}: " + new string('x', count: 1000) + "\n").ToArray();

        var pages = OverflowIssueRenderer.Pages(rows, "https://github.com/microsoft/aspire/actions/runs/123");

        Assert.True(pages.Count > 1);
        Assert.All(pages, page => Assert.True(System.Text.Encoding.UTF8.GetByteCount(page) <= 65000));
        var complete = string.Concat(pages);
        foreach (var row in rows)
        {
            Assert.Equal(1, complete.Split(row, StringSplitOptions.None).Length - 1);
        }
    }

    [Fact]
    public void PrFinalReportDropsTestOutputBeforeExceedingTheCommentBudget()
    {
        const int testCount = 11;
        var evidence = AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest);
        evidence = evidence with
        {
            TestEvidence = evidence.TestEvidence with
            {
                Failures = Enumerable.Range(1, testCount).Select(index => new CollectedTestFailure
                {
                    Ref = $"test-{index}", JobId = 123, Name = $"Tests.Case{index}", DisplayName = $"Tests.Case{index}",
                    Diagnostics = new CollectedDiagnostics
                    {
                        Error = "Intermittent timeout",
                        StackTrace = "",
                        StandardOutput = new string('x', count: 4500),
                        StandardError = new string('y', count: 4500),
                    },
                    Sources = [new TestResultSource { ArtifactId = 10, ResultFile = "results.trx", Format = TestArtifactFormat.Trx, ExecutionId = null }],
                }).ToImmutableArray(),
            },
        };
        var proposal = AnalyzeCiFailureFixtures.CreateInfrastructureProposal(evidence) with
        {
            Jobs = [new ProposedJobDecision { JobId = 123, Classification = JobClassification.FlakyTest, Reason = "Independent timeouts" }],
            Tests = evidence.TestEvidence.Failures.Select(test => new ProposedTestDecision
            {
                Ref = test.Ref, Classification = TestClassification.Flaky, Reason = "Independent timeout evidence",
            }).ToImmutableArray(),
            Causes = evidence.TestEvidence.Failures.Select((test, index) => (ProposedCause)new NewCauseProposal
            {
                Definition = new ProposedCauseDefinition { Id = $"cause-{index}", Type = CauseType.FlakyTest, Title = "Timeout", ErrorPattern = "Intermittent timeout" },
                JobIds = [123], TestRefs = [test.Ref], Reason = "Distinct observed mechanism",
            }).ToImmutableArray(),
        };

        var result = AnalysisValidator.Validate(evidence, proposal, "microsoft/aspire");
        var comment = PrCommentRenderer.RenderFinalReport(
            result.Report,
            result.Evidence.Jobs,
            result.Run.Url,
            PrCommentDetails.From(result, "**Not retried automatically**: retry limit reached."));

        // Eleven tests with 9,000 characters of output each cannot fit at full detail, so the report keeps
        // every test's error and reason but omits captured output.
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(comment), 1, 65000);
        Assert.Equal(testCount, comment.Split("Intermittent timeout", StringSplitOptions.None).Length - 1);
        Assert.Equal(testCount, comment.Split("Independent timeout evidence", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("Standard Output", comment, StringComparison.Ordinal);
        Assert.Contains("**Not retried automatically**: retry limit reached.", comment, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 150, 40, true)]
    [InlineData(false, 5, 200, false)]
    [InlineData(true, 150, 40, true)]
    [InlineData(true, 5, 200, false)]
    public void PrCommentsOmitTrailingJobsAndTestsToFitTheCommentBudget(bool retry, int jobCount, int testCount, bool jobsOmitted)
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        var ids = Enumerable.Range(1, jobCount).Select(index => JsonSerializer.SerializeToElement(index)).ToArray();
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.CodeIssue,
            Jobs = ids.Select(id => new AnalysisJob { Id = id, Classification = JobClassification.CodeIssue, Reason = new string('r', count: 500) }).ToImmutableArray(),
            Tests = Enumerable.Range(1, testCount).Select(index => new AnalysisTest
            {
                Name = $"Tests.Case{index}", Job = "Job 1", Classification = TestClassification.CodeIssue, Reason = new string('t', count: 500),
            }).ToImmutableArray(),
        };
        var jobs = ids.Select(id => new WorkflowJob { Id = id, Name = $"Job {id.GetInt32()}" }).ToArray();

        var comment = retry
            ? PrCommentRenderer.RenderRetry(report, jobs, runUrl, summary: null, retryNumber: 1)
            : PrCommentRenderer.RenderFinalReport(report, jobs, runUrl, new PrCommentDetails { Outcome = "**Not retried automatically**: code issue." });

        var listedJobs = ListedNumbers(comment, "Job ");
        var listedTests = ListedNumbers(comment, "Tests.Case");
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(comment), 1, 65000);
        Assert.Contains($"[Source CI run]({runUrl})", comment, StringComparison.Ordinal);
        Assert.Equal(Enumerable.Range(1, listedJobs.Length), listedJobs);
        Assert.Equal(Enumerable.Range(1, listedTests.Length), listedTests);
        Assert.Equal(jobsOmitted, listedJobs.Length < jobCount);
        Assert.InRange(listedTests.Length, 0, testCount - 1);
        Assert.Contains($"- … and {(testCount - listedTests.Length).ToString(System.Globalization.CultureInfo.InvariantCulture)} more", comment, StringComparison.Ordinal);
        if (jobsOmitted)
        {
            // Tests are omitted before jobs, because each failed test belongs to a listed job.
            Assert.Empty(listedTests);
            Assert.NotEmpty(listedJobs);
            Assert.Contains($"- … and {(jobCount - listedJobs.Length).ToString(System.Globalization.CultureInfo.InvariantCulture)} more", comment, StringComparison.Ordinal);
        }

        static int[] ListedNumbers(string comment, string prefix)
            => comment.Split('\n')
                .Where(line => line.StartsWith("- ` " + prefix, StringComparison.Ordinal))
                .Select(line => int.Parse(line[("- ` " + prefix).Length..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
    }

    [Fact]
    public void PrFinalReportOmitsTrailingTrackedCausesBeforeJobsToFitTheCommentBudget()
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        const int causeCount = 1000;
        var ids = Enumerable.Range(1, 3).Select(index => JsonSerializer.SerializeToElement(index)).ToArray();
        var causes = Enumerable.Range(1, causeCount).Select(index => $"tracked-cause-{index}-{new string('c', count: 60)}").ToImmutableArray();
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.CodeIssue,
            Jobs = ids.Select(id => new AnalysisJob { Id = id, Classification = JobClassification.CodeIssue, Reason = "Compilation failed" }).ToImmutableArray(),
            Causes = causes,
        };
        var jobs = ids.Select(id => new WorkflowJob { Id = id, Name = $"Job {id.GetInt32()}" }).ToArray();

        var comment = PrCommentRenderer.RenderFinalReport(report, jobs, runUrl, new PrCommentDetails
        {
            CauseIssueUrls = causes.ToImmutableDictionary(cause => cause, _ => "https://github.com/microsoft/aspire/issues/12345"),
            Outcome = "**Not retried automatically**: code issue.",
        });
        var minimal = PrCommentRenderer.RenderMinimalReport(report, jobs, runUrl);

        var listedCauses = comment.Split('\n').Count(line => line.StartsWith("- [` tracked-cause-", StringComparison.Ordinal));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(comment), 1, 65000);
        Assert.InRange(listedCauses, 1, causeCount - 1);
        Assert.Contains($"- … and {(causeCount - listedCauses).ToString(System.Globalization.CultureInfo.InvariantCulture)} more", comment, StringComparison.Ordinal);
        Assert.Contains("- ` Job 3 `", comment, StringComparison.Ordinal);
        // Validation budgets for the tracked-cause section before issue links are resolved.
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(minimal), 1, 65000);
        Assert.Contains("**Tracked causes:**", minimal, StringComparison.Ordinal);
    }
}
