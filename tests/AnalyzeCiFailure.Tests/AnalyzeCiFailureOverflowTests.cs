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
public sealed partial class AnalyzeCiFailurePublicationTests
{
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
            CauseIssueUrls = causes.ToImmutableDictionary(cause => cause, _ => "https://github.com/microsoft/aspire/issues/12345"),
            Outcome = "**Not retried automatically**: code issue.",
        });
        var minimal = PrCommentRenderer.RenderMinimalReport(report, jobs, runUrl);

        Assert.Equal(10, comment.Split('\n').Count(line => line.StartsWith("[` tracked-cause-", StringComparison.Ordinal)));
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
