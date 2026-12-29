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
public sealed partial class AnalyzeCiFailureOverflowTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Fact]
    [RequiresTools(["git"])]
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

        var second = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(second.ExitCode == 0, second.Output);
        var complete = JsonNode.Parse(await File.ReadAllTextAsync(runPath))!;
        Assert.Empty(complete["pending_cause_ids"]!.AsArray());
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(11, issues.Count);
        var paths = new EvidencePaths(Path.Combine(_workspace.Path, "occurrence-evidence"));
        Directory.CreateDirectory(paths.PriorCausesDirectory);
        foreach (var id in complete["causes"]!.AsArray().Select(id => id!.GetValue<string>()))
        {
            var history = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/causes", id + ".json")))!;
            Assert.Single(history["occurrences"]!.AsArray());
            Assert.Contains(issues, issue => issue!["html_url"]!.GetValue<string>() == history["issue_url"]!.GetValue<string>() &&
                issue["body"]!.GetValue<string>().StartsWith($"<!-- ci-failure-cause:{id} -->", StringComparison.Ordinal));

            var cause = new FailureCause(id, id + ".json", CauseType.InfrastructureFailure, [], default) { IsExistingProposal = true };
            await File.WriteAllTextAsync(paths.PriorCause(cause.FileName), history.ToJsonString());
            var recent = ReportDetails.ReadCauseOccurrences(paths, [cause], "microsoft/aspire")[id].Recent;
            Assert.Equal($"https://github.com/microsoft/aspire/actions/runs/123/attempts/{complete["run_attempt"]!.GetValue<int>()}",
                Assert.Single(recent).RunUrl);
        }
        var before = PublicationMutations.Count;

        var replay = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(replay.ExitCode == 0, replay.Output);
        Assert.Equal(before, PublicationMutations.Count);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CompletedScheduledBatchAllowsLaterAttemptWithDifferentCauses()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        Assert.Equal(3, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        Assert.Equal(0, (await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z")).ExitCode);

        var evidencePath = Path.Combine(EvidenceDirectory, "evidence.json");
        var proposalPath = Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json");
        var evidence = TransientJson.Read<EvidenceBundle>(await File.ReadAllTextAsync(evidencePath));
        var proposal = TransientJson.Read<AnalysisProposal>(await File.ReadAllTextAsync(proposalPath));
        var original = Assert.IsType<NewCauseProposal>(proposal.Causes[0]);
        var id = original.Definition!.Id!;
        var attempt = evidence.Run.Attempt + 1;
        await File.WriteAllTextAsync(evidencePath, TransientJson.Write(evidence with
        {
            Run = evidence.Run with { Attempt = attempt },
            PriorCauseIdentities = [new PriorCauseIdentity { Id = id, Type = CauseType.InfrastructureFailure }],
        }));
        await File.WriteAllTextAsync(proposalPath, TransientJson.Write(proposal with
        {
            Run = proposal.Run with { Attempt = attempt },
            Causes = [new ExistingCauseProposal
            {
                Id = id, JobIds = original.JobIds, TestRefs = original.TestRefs, Reason = "Same observed mechanism",
            }],
        }));

        var published = await RunTypedPublicationCommandAsync("2026-10-22T01:00:00Z");

        Assert.True(published.ExitCode == 0, published.Output);
        var record = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/runs/123.json")))!;
        Assert.Equal(attempt, record["run_attempt"]!.GetValue<int>());
        Assert.Equal(id, Assert.Single(record["causes"]!.AsArray())!.GetValue<string>());
        Assert.Empty(record["pending_cause_ids"]!.AsArray());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task SmallScheduledReportSkipsAnOlderAttemptReplayedAfterANewerOne()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 2);
        var olderAttempt = TransientJson.Read<EvidenceBundle>(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"))).Run.Attempt;
        Assert.Equal(0, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        await RewriteAttemptAsExistingCausesAsync(olderAttempt + 1);
        Assert.Equal(0, (await RunTypedPublicationCommandAsync("2026-10-22T01:00:00Z")).ExitCode);
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        var newerRecord = await File.ReadAllTextAsync(runPath);
        var mutations = PublicationMutations.Count;

        await RewriteAttemptAsExistingCausesAsync(olderAttempt);
        var replay = await RunTypedPublicationCommandAsync("2026-10-23T01:00:00Z");

        Assert.True(replay.ExitCode == 0, replay.Output);
        Assert.Equal(olderAttempt + 1, JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["run_attempt"]!.GetValue<int>());
        Assert.Equal(newerRecord, await File.ReadAllTextAsync(runPath));
        Assert.Equal(mutations, PublicationMutations.Count);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task LargeOlderAttemptReplayedAfterASmallNewerOneLeavesTheNewerRecord()
    {
        // The newer attempt has one cause, so its run record has no pending_cause_ids. The older attempt has eleven,
        // enough for batch publication, and must still be recognised as superseded.
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        var evidencePath = Path.Combine(EvidenceDirectory, "evidence.json");
        var proposalPath = Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json");
        var olderEvidence = await File.ReadAllTextAsync(evidencePath);
        var olderProposal = await File.ReadAllTextAsync(proposalPath);
        var evidence = TransientJson.Read<EvidenceBundle>(olderEvidence);
        var proposal = TransientJson.Read<AnalysisProposal>(olderProposal);
        var newerAttempt = evidence.Run.Attempt + 1;
        await File.WriteAllTextAsync(evidencePath, TransientJson.Write(evidence with { Run = evidence.Run with { Attempt = newerAttempt } }));
        await File.WriteAllTextAsync(proposalPath, TransientJson.Write(proposal with
        {
            Run = proposal.Run with { Attempt = newerAttempt },
            Causes = [new NewCauseProposal
            {
                Definition = new ProposedCauseDefinition
                {
                    Id = "newer-attempt-single-cause", Type = CauseType.InfrastructureFailure,
                    Title = "Newer attempt single cause", ErrorPattern = "newer attempt failure",
                },
                JobIds = [.. proposal.Causes.SelectMany(cause => cause.JobIds).Distinct()],
                TestRefs = [.. proposal.Causes.SelectMany(cause => cause.TestRefs).Distinct()],
                Reason = "One mechanism explains every failed job",
            }],
        }));
        var newer = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);
        Assert.True(newer.ExitCode == 0, newer.Output);
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        var newerRecord = await File.ReadAllTextAsync(runPath);
        Assert.Null(JsonNode.Parse(newerRecord)!["pending_cause_ids"]);
        var mutations = PublicationMutations.Count;

        await File.WriteAllTextAsync(evidencePath, olderEvidence);
        await File.WriteAllTextAsync(proposalPath, olderProposal);
        var replay = await RunTypedPublicationCommandAsync("2026-10-23T01:00:00Z");

        Assert.True(replay.ExitCode == 0, replay.Output);
        Assert.Equal(newerRecord, await File.ReadAllTextAsync(runPath));
        Assert.Equal(mutations, PublicationMutations.Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [RequiresTools(["git"])]
    public async Task ScheduledBatchFailureRetainsCommittedProgressAndResumesRemainingCauses(int status)
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 21);
        var first = await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true);
        Assert.True(first.ExitCode == 3, first.Output);
        var mutations = PublicationMutations.Count;
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "next-mutation-status"),
            status.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var failure = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.Equal(1, failure.ExitCode);
        Assert.Contains($"HTTP {status}", failure.Output, StringComparison.Ordinal);
        Assert.Equal(mutations + 1, PublicationMutations.Count);
        var runPath = Path.Combine(_workspace.Path, "memory-repo/runs/123.json");
        Assert.Equal(11, JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray().Count);
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        Assert.Equal(10, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);

        var resumed = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(resumed.ExitCode == 3, resumed.Output);
        Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray());
        Assert.Equal(20, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        var completed = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");
        Assert.True(completed.ExitCode == 0, completed.Output);
        Assert.Equal(21, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        Assert.Empty(JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]!.AsArray());
    }

    [Fact]
    [RequiresTools(["bash", "git"])]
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
        var recoveredIssue = issues[0]!;
        recoveredIssue["state"] = "closed";
        recoveredIssue["body"] = recoveredIssue["body"]!.GetValue<string>() + "Operator closed this episode.";
        var previous = recoveredIssue.DeepClone();
        previous["number"] = 76;
        previous["html_url"] = "https://github.com/microsoft/aspire/issues/76";
        previous["body"] = recoveredIssue["body"]!.GetValue<string>()
            .Replace("/actions/runs/123", "/actions/runs/122", StringComparison.Ordinal);
        issues.Add(previous);
        await File.WriteAllTextAsync(issuesPath, issues.ToJsonString());
        // Discard only the test's failed local checkout: recovery must use the
        // remote pending set, not links that failed to push.
        Directory.Delete(Path.Combine(_workspace.Path, "memory-repo"), recursive: true);
        var clone = await RunProcessAsync("git", ["--no-pager", "clone", "-b", "memory/ci-failure-analysis", "remote.git", "memory-repo"]);
        Assert.True(clone.ExitCode == 0, clone.Output);
        var path = Path.Combine(_workspace.Path, "memory-repo/causes/cause-1.json");
        var history = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        history["issue_url"] = previous["html_url"]!.DeepClone();
        await File.WriteAllTextAsync(path, history.ToJsonString());

        var recovered = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(recovered.ExitCode == 3, recovered.Output);
        Assert.Equal(11, JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray().Count);
        Assert.Equal(recoveredIssue["html_url"]!.GetValue<string>(),
            JsonNode.Parse(await File.ReadAllTextAsync(path))!["issue_url"]!.GetValue<string>());
        var completed = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");
        Assert.True(completed.ExitCode == 0, completed.Output);
        var updated = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(12, updated.Count);
        Assert.Equal("closed", updated[0]!["state"]!.GetValue<string>());
        Assert.Contains("Operator closed this episode.", updated[0]!["body"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("changed-membership")]
    [InlineData("duplicate-pending")]
    [InlineData("unknown-pending")]
    [InlineData("unreadable-pending")]
    [RequiresTools(["git"])]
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
        var before = PublicationMutations.Count;

        var rejected = await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.Equal(1, rejected.ExitCode);
        Assert.Equal(before, PublicationMutations.Count);
        Assert.Contains("publication", rejected.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["git"])]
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

        var result = await RunTypedPublicationCommandAsync("2026-10-21T02:00:00Z");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("cannot be published within its managed-section or body budget", result.Output, StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(pending, JsonNode.Parse(await File.ReadAllTextAsync(runPath))!["pending_cause_ids"]));
        issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        Assert.Equal(11, issues.Count);
        Assert.True(JsonNode.DeepEquals(unwritable, issues.Single(issue => issue!["number"]!.GetValue<int>() == 88)));
    }

    [Theory]
    [InlineData(true, false, false, 1)]
    [InlineData(true, true, false, 1)]
    [InlineData(false, false, false, 0)]
    [InlineData(false, true, false, 0)]
    [InlineData(true, false, true, 1)]
    [RequiresTools(["git"])]
    public async Task SmallScheduledReportsRejectUnwritableBodiesWhileCiKeepsItsWarningPolicy(
        bool scheduled, bool oversized, bool repositoryBreakage, int exitCode)
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 1);
        var evidencePath = Path.Combine(EvidenceDirectory, "evidence.json");
        var proposalPath = Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json");
        var bundle = TransientJson.Read<EvidenceBundle>(await File.ReadAllTextAsync(evidencePath));
        var proposal = TransientJson.Read<AnalysisProposal>(await File.ReadAllTextAsync(proposalPath));
        var cause = Assert.IsType<NewCauseProposal>(Assert.Single(proposal.Causes));
        var causeType = repositoryBreakage ? CauseType.MainRepositoryBreakage : CauseType.InfrastructureFailure;
        if (repositoryBreakage)
        {
            cause = cause with { Definition = cause.Definition! with { Type = causeType } };
            var job = Assert.Single(proposal.Jobs);
            proposal = proposal with
            {
                Jobs = [job with { Classification = JobClassification.MainRepositoryBreakage }],
                Causes = [cause],
            };
            await File.WriteAllTextAsync(proposalPath, TransientJson.Write(proposal));
        }
        Assert.Equal(0, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        var issuesPath = Path.Combine(_workspace.Path, "issue.json");
        var issues = JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray();
        var issue = Assert.Single(issues)!;
        var body = issue["body"]!.GetValue<string>();
        body = oversized ? body + new string('x', count: 65000) : body.Replace(
            "<!-- ci-failure-occurrences:end -->", "<!-- operator-edited-occurrences:end -->", StringComparison.Ordinal);
        issue["body"] = body;
        await File.WriteAllTextAsync(issuesPath, issues.ToJsonString());
        bundle = bundle with
        {
            Run = bundle.Run with
            {
                Id = 124, Url = "https://github.com/microsoft/aspire/actions/runs/124",
                Event = scheduled ? "schedule" : "push",
                WorkflowPath = scheduled ? ".github/workflows/tests-daily-smoke.yml" : ".github/workflows/ci.yml",
            },
            PriorCauseIdentities = [new PriorCauseIdentity { Id = cause.Definition!.Id!, Type = causeType }],
        };
        proposal = proposal with
        {
            Run = proposal.Run with { Id = 124 },
            Causes = [new ExistingCauseProposal
            {
                Id = cause.Definition!.Id, JobIds = cause.JobIds, TestRefs = cause.TestRefs, Reason = "Same observed mechanism",
            }],
        };
        await File.WriteAllTextAsync(evidencePath, TransientJson.Write(bundle));
        await File.WriteAllTextAsync(proposalPath, TransientJson.Write(proposal));

        var result = await RunTypedPublicationCommandAsync("2026-10-21T02:00:00Z");

        Assert.True(result.ExitCode == exitCode, result.Output);
        Assert.Equal(body, Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(issuesPath))!.AsArray())!["body"]!.GetValue<string>());
        Assert.Contains(scheduled
            ? "Repair the issue and rerun publication with its original artifacts."
            : "Skipping body update.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ScheduledBatchesCreateLinkedIssuesForClosedRecurrence()
    {
        await WriteScheduledOverflowFixtureAsync(causeCount: 11);
        Assert.Equal(3, (await RunSuccessfulGroupedPublicationAsync(useTypedProposal: true)).ExitCode);
        Assert.Equal(0, (await RunTypedPublicationCommandAsync("2026-10-21T01:00:00Z")).ExitCode);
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

        var first = await RunTypedPublicationCommandAsync("2026-10-22T01:00:00Z");
        var last = await RunTypedPublicationCommandAsync("2026-10-22T01:00:00Z");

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

    /// <summary>Rewrites the evidence and proposal as another attempt of the same run whose causes are already recorded.</summary>
    private async Task RewriteAttemptAsExistingCausesAsync(int attempt)
    {
        var evidencePath = Path.Combine(EvidenceDirectory, "evidence.json");
        var proposalPath = Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json");
        var evidence = TransientJson.Read<EvidenceBundle>(await File.ReadAllTextAsync(evidencePath));
        var proposal = TransientJson.Read<AnalysisProposal>(await File.ReadAllTextAsync(proposalPath));
        var causes = proposal.Causes.Select(cause => cause switch
        {
            NewCauseProposal created => new ExistingCauseProposal
            {
                Id = created.Definition!.Id!, JobIds = created.JobIds, TestRefs = created.TestRefs, Reason = "Same observed mechanism",
            },
            _ => cause,
        }).ToArray();
        await File.WriteAllTextAsync(evidencePath, TransientJson.Write(evidence with
        {
            Run = evidence.Run with { Attempt = attempt },
            PriorCauseIdentities = [.. causes.Select(cause => new PriorCauseIdentity { Id = ((ExistingCauseProposal)cause).Id, Type = CauseType.InfrastructureFailure })],
        }));
        await File.WriteAllTextAsync(proposalPath, TransientJson.Write(proposal with
        {
            Run = proposal.Run with { Attempt = attempt },
            Causes = [.. causes],
        }));
    }

    private async Task WriteScheduledOverflowFixtureAsync(int causeCount)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "persist-individual-issues"), "");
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
    [RequiresTools(["git"])]
    public async Task OverflowUsesOneIssueWhileRetainingEveryCause(int causeCount, int issueCount)
    {
        var ids = await WriteOverflowFixtureAsync(causeCount, largeDiagnostics: false);

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var requests = PublicationMutations;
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
    [RequiresTools(["git"])]
    public async Task AggregateRecoversAfterCreationAndRetiresOnlyOwnedContinuationContent()
    {
        await WriteOverflowFixtureAsync(causeCount: 120, largeDiagnostics: true);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-overflow-comment-once"), "");
        var first = await RunSuccessfulGroupedPublicationAsync();
        Assert.Equal(1, first.ExitCode);

        var retry = await RunPublicationCommandAsync();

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

        var shortened = await RunPublicationCommandAsync();

        Assert.True(shortened.ExitCode == 0, shortened.Output);
        var updated = JsonNode.Parse(await File.ReadAllTextAsync(pagesPath))!.AsArray();
        Assert.Equal(pageCount, updated.Count);
        Assert.Contains("Operator continuation notes.", updated[0]!["body"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.All(updated, page => Assert.Contains("superseded", page!["body"]!.GetValue<string>(), StringComparison.Ordinal));
        Assert.Contains("Operator issue notes.", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md")), StringComparison.Ordinal);
        var requests = PublicationMutations;
        Assert.Equal(1, requests.Count(request => request!["method"]!.GetValue<string>() == "POST" &&
            request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues"));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("human")]
    [InlineData("duplicate")]
    [InlineData("broken-markers")]
    [RequiresTools(["git"])]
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
        var before = PublicationMutations.Count;

        var retry = await RunPublicationCommandAsync();

        Assert.Equal(1, retry.ExitCode);
        Assert.Equal(before, PublicationMutations.Count);
    }

    [Fact]
    [RequiresTools(["git"])]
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

        var retry = await RunPublicationCommandAsync();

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

    private async Task<string[]> WriteOverflowFixtureAsync(int causeCount, bool largeDiagnostics)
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
        // The last main attempt isn't retried, so its causes are recorded.
        var attempt = CiRetryPolicy.MaxMainRetries + 1;
        await WriteValidationFixtureAsync(
            JsonSerializer.Serialize(new
            {
                run_id = 123, run_attempt = attempt, run_scope = "main", verdict = "transient-infra",
                failed_jobs = new[] { new { id = 123, classification = "transient-infra" } },
                failed_tests = Array.Empty<object>(), causes = ids,
            }),
            $$"""{"run_id":123,"run_attempt":{{attempt}},"run_scope":"main","pr_numbers":""}""",
            """[{"id":123,"name":"Tests"}]""",
            definitions);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "main-run-attempt"), attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return ids;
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
                        Error = $"Intermittent timeout {index}",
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
            PrCommentDetails.From(result, ""));

        // Ten listed errors with 9,000 characters of output each cannot fit at full detail, so the report keeps
        // each listed error message but omits captured output.
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(comment), 1, 65000);
        Assert.Equal(10, comment.Split("Intermittent timeout ", StringSplitOptions.None).Length - 1);
        // The shared reason is shown once above the tests it explains.
        Assert.Equal(1, comment.Split("Independent timeout evidence", StringSplitOptions.None).Length - 1);
        // Error messages and failed tests each list the first ten tests.
        Assert.Equal([.. Enumerable.Range(1, 10), .. Enumerable.Range(1, 10)], ListedNumbers(comment, "Tests.Case"));
        Assert.Contains("Showing 10 of 11 error messages.", comment, StringComparison.Ordinal);
        Assert.Contains("Showing 10 of 11 failed tests.", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("Standard Output", comment, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 150, 200)]
    [InlineData(false, 10, 10)]
    [InlineData(true, 150, 40)]
    [InlineData(true, 3, 1)]
    public void PrCommentsListAtMostTenJobsAndTestsInCollapsedSections(bool retry, int jobCount, int testCount)
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        var ids = Enumerable.Range(1, jobCount).Select(index => JsonSerializer.SerializeToElement(index)).ToArray();
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.CodeIssue,
            Jobs = ids.Select(id => new AnalysisJob { Id = id, Classification = JobClassification.CodeIssue, Reason = "Compilation failed" }).ToImmutableArray(),
            Tests = Enumerable.Range(1, testCount).Select(index => new AnalysisTest
            {
                Name = $"Tests.Case{index}", Job = "Job 1", Classification = TestClassification.CodeIssue, Reason = "Assertion failed",
            }).ToImmutableArray(),
        };
        var jobs = ids.Select(id => new WorkflowJob { Id = id, Name = $"Job {id.GetInt32()}" }).ToArray();

        var comment = retry
            ? PrCommentRenderer.RenderRetry(report, jobs, runUrl, new PrCommentDetails(), retryNumber: 1)
            : PrCommentRenderer.RenderFinalReport(report, jobs, runUrl, new PrCommentDetails { Outcome = "**Not retried automatically**: code issue." });

        Assert.Equal(Enumerable.Range(1, Math.Min(jobCount, 10)), ListedNumbers(comment, "Job "));
        Assert.Equal(Enumerable.Range(1, Math.Min(testCount, 10)), ListedNumbers(comment, "Tests.Case"));
        Assert.Equal(
            [
                .. (jobCount > 10 ? [$"Showing 10 of {Text(jobCount)} failed jobs."] : Array.Empty<string>()),
                .. (testCount > 10 ? [$"Showing 10 of {Text(testCount)} failed tests."] : Array.Empty<string>()),
            ],
            comment.Split('\n').Where(line => line.StartsWith("Showing ", StringComparison.Ordinal)));
        Assert.Equal(
            [
                "<summary><b>Failure details</b></summary>",
                jobCount == 1 ? "<summary>Failed job (1)</summary>" : $"<summary>Failed jobs ({Text(jobCount)})</summary>",
                testCount == 1 ? "<summary>Failed test (1)</summary>" : $"<summary>Failed tests ({Text(testCount)})</summary>",
            ],
            comment.Split('\n').Where(line => line.StartsWith("<summary>", StringComparison.Ordinal)));
        Assert.Equal(["<details>", "<details open>", "<details>"], comment.Split('\n').Where(line => line.StartsWith("<details", StringComparison.Ordinal)));

        static string Text(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrCommentsOmitTrailingTestsBeforeJobsToFitTheCommentBudget(bool retry)
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        // Four-byte runes count once toward each display limit, so ten listed jobs and tests exceed the byte budget.
        var wide = string.Concat(Enumerable.Repeat("\U0001F600", 490));
        var ids = Enumerable.Range(1, 10).Select(index => JsonSerializer.SerializeToElement(index)).ToArray();
        var jobs = ids.Select(id => new WorkflowJob { Id = id, Name = $"Job {id.GetInt32()} {wide}" }).ToArray();
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.CodeIssue,
            Jobs = ids.Select(id => new AnalysisJob { Id = id, Classification = JobClassification.CodeIssue, Reason = wide }).ToImmutableArray(),
            Tests = Enumerable.Range(1, 10).Select(index => new AnalysisTest
            {
                Name = $"Tests.Case{index} {wide}", Job = jobs[0].Name, Classification = TestClassification.CodeIssue, Reason = wide,
            }).ToImmutableArray(),
        };

        var comment = retry
            ? PrCommentRenderer.RenderRetry(report, jobs, runUrl, new PrCommentDetails(), retryNumber: 1)
            : PrCommentRenderer.RenderFinalReport(report, jobs, runUrl, new PrCommentDetails { Outcome = "**Not retried automatically**: code issue." });

        var listedTests = ListedNumbers(comment, "Tests.Case");
        var composed = PullRequestComment.Compose(123, runUrl, [new(1, retry ? AttemptOutcome.Retried : AttemptOutcome.Reported, AnalysisVerdict.CodeIssue)], comment);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(composed), 1, 65000);
        Assert.Contains($"[Failed CI run (attempt 1)]({runUrl}/attempts/1)", composed, StringComparison.Ordinal);
        Assert.Equal(Enumerable.Range(1, 10), ListedNumbers(comment, "Job "));
        Assert.Equal(Enumerable.Range(1, listedTests.Length), listedTests);
        Assert.InRange(listedTests.Length, 1, 9);
        Assert.Contains($"Showing {listedTests.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)} of 10 failed tests.", comment, StringComparison.Ordinal);
    }

    [Fact]
    public void PrFinalReportListsAtMostTenTrackedCauses()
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
            TrackedCauses = causes.Select((cause, index) => (Cause: cause, Issue: index + 1))
                .ToImmutableDictionary(item => item.Cause, item => new TrackedCauseDetails(
                    new CauseIssueReference(FormattableString.Invariant($"https://github.com/microsoft/aspire/issues/{item.Issue}"), null), null)),
            Outcome = "**Not retried automatically**: code issue.",
        });
        var minimal = PrCommentRenderer.RenderMinimalReport(report, jobs, runUrl);

        Assert.Equal("**Cause:** " + string.Join(", ", Enumerable.Range(1, 10).Select(issue =>
            FormattableString.Invariant($"[#{issue}](https://github.com/microsoft/aspire/issues/{issue})"))),
            Assert.Single(comment.Split('\n'), line => line.StartsWith("**Cause:**", StringComparison.Ordinal)));
        Assert.Equal(Enumerable.Range(1, 10).Select(issue =>
            FormattableString.Invariant($"[#{issue}](https://github.com/microsoft/aspire/issues/{issue})")),
            comment.Split('\n').Where(line => line.StartsWith("[#", StringComparison.Ordinal)));
        Assert.Contains("Showing 10 of 1000 tracked causes.", comment, StringComparison.Ordinal);
        Assert.Contains("  - [` Job 3 `](https://github.com/microsoft/aspire/actions/runs/123/job/3)", comment, StringComparison.Ordinal);
        // Validation budgets for the tracked-causes section before issue links are resolved.
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(minimal), 1, 65000);
        Assert.Contains("<summary>Tracked causes (1000)</summary>", minimal, StringComparison.Ordinal);
    }

    // Matches list items rendered either as a plain code span or as a linked job, including entries indented under
    // a shared reason:
    //   - ` Tests.Case7 ` in [` Job 1 `](https://github.com/.../job/1)
    //   - [` Job 7 `](https://github.com/.../job/7) · failed step ` Build `
    private static int[] ListedNumbers(string comment, string prefix)
        => comment.Split('\n')
            .Select(line => line.TrimStart(' '))
            .Select(line => line.StartsWith("- [", StringComparison.Ordinal) ? "- " + line[3..] : line)
            .Where(line => line.StartsWith("- ` " + prefix, StringComparison.Ordinal))
            .Select(line => int.Parse(line[("- ` " + prefix).Length..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
}
