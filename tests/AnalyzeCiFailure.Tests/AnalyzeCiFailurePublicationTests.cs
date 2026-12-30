// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Exercises fresh destination checks and the retry, comment and check run decisions for PR and main publication.</summary>
public sealed partial class AnalyzeCiFailurePublicationTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Fact]
    [RequiresTools(["git"])]
    public async Task MalformedIssueInventoryCannotAuthorizePublication()
    {
        await WriteGroupedFixtureAsync();
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue.json"), "[null,5]");

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("expected an object", result.Output, StringComparison.Ordinal);
        Assert.Empty(PublicationMutations);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "memory-repo", "runs", "123.json")));
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(1, branch.ExitCode);
    }

    [Theory]
    [InlineData("invalid/repository/name", "2026-10-26T12:00:00Z", "2026-10-26T12:00:00Z", "Invalid publication repository")]
    [InlineData("microsoft/aspire", "not-a-date", "2026-10-26T12:00:00Z", "Invalid observation timestamp")]
    [InlineData("microsoft/aspire", "2026-10-26T12:00:00Z", "not-a-date", "Invalid analysis timestamp")]
    public void PublisherRejectsInvalidArgumentsDuringConstruction(string repository, string observedAt, string analyzedAt, string message)
    {
        var memoryDirectory = Path.Combine(_workspace.Path, "memory-repo");
        var github = CreateGitHubClient();

        var error = Assert.Throws<AnalyzeCiFailure.ValidationException>(() =>
            new AnalyzeCiFailure.AnalysisPublisher(
                _workspace.Path,
                Path.Combine(_workspace.Path, "analysis"),
                memoryDirectory,
                repository,
                observedAt,
                analyzedAt,
                new AnalyzeCiFailure.AnalysisDiagnostics(),
                github,
                github));

        Assert.Equal(message, error.Message);
        Assert.False(Directory.Exists(memoryDirectory));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-job")]
    [InlineData("wrong-test-in-flaky-job")]
    [InlineData("uncovered-flaky-observation")]
    [InlineData("valid-shared-cause")]
    [InlineData("legacy-valid")]
    [InlineData("legacy-wrong-job")]
    [InlineData("legacy-missing-numeric-identity")]
    public async Task CauseReferencesBindNumericJobsRatherThanSharedDisplayNames(string scenario)
    {
        var wrongJob = scenario is "wrong-job" or "wrong-test-in-flaky-job" or "legacy-wrong-job";
        await WriteValidationFixtureAsync(
            """{"run_id":123,"run_scope":"pull-request","verdict":"mixed","pr":{"number":42},"failed_jobs":[{"id":123,"classification":"code-issue"},{"id":456,"classification":"code-issue"}],"failed_tests":[{"name":"Tests.Flaky","job":"Same job name","job_id":123,"error":"Intermittent timeout","classification":"flaky","reason":"Intermittent"},{"name":"Tests.Flaky","job":"Same job name","job_id":456,"error":"Deterministic assertion","classification":"code-issue","reason":"Deterministic"}],"causes":["flaky-failure"]}""",
            """{"run_id":123,"run_scope":"pull-request","pr_numbers":"42"}""",
            """[{"id":123,"name":"Same job name"},{"id":456,"name":"Same job name"}]""",
            "flaky-failure.json",
            CreateCause("flaky-failure", "flaky-test", wrongJob ? 456 : 123));
        var directory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var path = Path.Combine(directory, "analysis-result.json");
        var analysis = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var tests = analysis["failed_tests"]!.AsArray();
        if (scenario is "uncovered-flaky-observation" or "valid-shared-cause")
        {
            tests[1]!["classification"] = "flaky";
        }
        if (scenario.StartsWith("legacy-", StringComparison.Ordinal))
        {
            tests[1]!["name"] = "Tests.Other";
        }
        if (scenario == "wrong-test-in-flaky-job")
        {
            tests.Add(new JsonObject
            {
                ["name"] = "Tests.Other",
                ["job"] = "Same job name",
                ["job_id"] = 456,
                ["error"] = "Another timeout",
                ["classification"] = "flaky",
                ["reason"] = "Intermittent",
            });
            analysis["causes"]!.AsArray().Add("other-failure");
            var other = JsonNode.Parse(CreateCause("other-failure", "flaky-test", jobId: 456))!;
            other["test_name"] = "Tests.Other";
            await File.WriteAllTextAsync(Path.Combine(directory, "causes", "other-failure.json"), other.ToJsonString());
        }
        var collected = new JsonArray(tests.Select(test => (JsonNode)new JsonObject
        {
            ["test"] = test!["name"]!.DeepClone(),
            ["job"] = test["job"]!.DeepClone(),
            ["job_id"] = scenario == "legacy-missing-numeric-identity" ? null : test["job_id"]!.DeepClone(),
            ["error"] = test["error"]!.DeepClone(),
        }).ToArray());
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "test-failures.json"), collected.ToJsonString());
        if (scenario.StartsWith("legacy-", StringComparison.Ordinal))
        {
            foreach (var test in tests)
            {
                test!.AsObject().Remove("job_id");
            }
        }
        await File.WriteAllTextAsync(path, analysis.ToJsonString());
        if (scenario == "valid-shared-cause")
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "causes", "flaky-failure.json"),
                CreateCause("flaky-failure", "flaky-test", jobId: 123, 456));
        }

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.Equal(scenario is "valid" or "valid-shared-cause" or "legacy-valid" ? 0 : 1, result.ExitCode);
        if (wrongJob)
        {
            Assert.Contains(
                scenario == "wrong-test-in-flaky-job" ? "Cause test observation must reference a validated flaky test in its trusted job" :
                "references an unknown or incompatible failed job",
                result.Output,
                StringComparison.Ordinal);
        }
        else if (scenario == "uncovered-flaky-observation")
        {
            Assert.Contains("Every flaky test and job observation must be covered", result.Output, StringComparison.Ordinal);
        }
        else if (scenario == "legacy-missing-numeric-identity")
        {
            Assert.Contains("a collected job", result.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("duplicate", false)]
    [InlineData("duplicate", true)]
    [InlineData("locked", false)]
    [InlineData("locked", true)]
    [InlineData("lookup-failure", false)]
    [InlineData("lookup-failure", true)]
    [InlineData("mismatched-detail", false)]
    [InlineData("mismatched-detail", true)]
    [InlineData("invalid-detail", false)]
    [InlineData("invalid-detail", true)]
    [RequiresTools(["git"])]
    public async Task PublicationRejectsInvalidFreshIssueDestinationBeforeAnyHistoryPush(string scenario, bool storedLink)
    {
        await WriteGroupedFixtureAsync();
        var issue = new JsonObject
        {
            ["number"] = 77,
            ["state"] = scenario == "duplicate" ? "closed" : "open",
            ["state_reason"] = scenario == "duplicate" ? "duplicate" : null,
            ["locked"] = scenario == "locked",
            ["body"] = ExistingGroupedIssue,
            ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
        };
        if (scenario is "mismatched-detail" or "invalid-detail")
        {
            issue["number"] = scenario == "mismatched-detail" ? JsonValue.Create(value: 78) : null;
        }
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-details.json"), issue.ToJsonString());
        if (scenario == "lookup-failure")
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-lookup-failure"), "");
        }
        JsonObject? history = storedLink
            ? JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "debugger-timeout.json")))!.AsObject()
            : null;
        if (history is not null)
        {
            history["issue_url"] = "https://github.com/microsoft/aspire/issues/77";
            history["occurrences"] = new JsonArray();
        }

        var result = await RunSuccessfulGroupedPublicationAsync(history, ExistingGroupedIssue);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            scenario switch
            {
                "duplicate" => "closed as a duplicate",
                "locked" => "locked",
                "lookup-failure" => "GET /repos/microsoft/aspire/issues/77: HTTP 500.",
                _ => storedLink ? "Linked cause issue detail does not match" : "detail lookup returned invalid results",
            },
            result.Output,
            StringComparison.Ordinal);
        Assert.Empty(PublicationMutations);
        Assert.Contains("GET /repos/microsoft/aspire/issues/77", PublicationCalls);
        var remote = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(_publicationHistoryBefore, remote);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "memory-repo", "runs", "123.json")));
    }

    [Theory]
    [InlineData("shadow")]
    [InlineData("retry")]
    [InlineData("existing")]
    [InlineData("closed")]
    [InlineData("no-subject")]
    // A newer attempt owns the outcome, so a "skipped" check run must not hide its decision.
    [InlineData("superseded")]
    [InlineData("superseded-no-subject")]
    [InlineData("superseded-closed")]
    [InlineData("superseded-locked")]
    [InlineData("code-issue")]
    [InlineData("tracked")]
    [InlineData("tracked-closed")]
    [InlineData("title-unavailable")]
    [InlineData("title-timeout")]
    [RequiresTools(["git"])]
    public async Task PullRequestPublicationRetriesOrReportsWithoutWritingSharedState(string scenario)
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        if (scenario is "no-subject" or "superseded-no-subject")
        {
            await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "run-context.json"),
                """{"run_id":123,"run_scope":"pull-request","pr_numbers":"","head_sha":"pr-head"}""");
        }
        const string marker = "<!-- analyze-ci-failure run:123 -->";
        var tracked = scenario is "tracked" or "tracked-closed" or "title-unavailable" or "title-timeout";
        if (tracked)
        {
            await WriteTrackedDebuggerCauseAsync();
            if (scenario == "title-unavailable")
            {
                await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-lookup-failure"), "");
            }
            else if (scenario == "title-timeout")
            {
                await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-lookup-stalls"), "");
            }
            else
            {
                await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-details.json"),
                    """{"number":456,"title":"Fix [debugger] ConnectionString: preserve named configuration"}""");
            }
        }
        if (scenario == "existing")
        {
            await File.WriteAllTextAsync(
                Path.Combine(_workspace.Path, "comments.json"),
                $$$"""[[{"id":1,"body":"{{{marker}}}\nHuman copy","user":{"login":"maintainer"}},{"id":99,"body":"{{{marker}}}\nPrior analysis","user":{"login":"github-actions[bot]"}}]]""");
        }
        if (scenario is "closed" or "tracked-closed" or "superseded-closed")
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "pr-closed"), "");
        }
        if (scenario == "superseded-locked")
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "pr-locked"), "");
        }
        var superseded = scenario.StartsWith("superseded", StringComparison.Ordinal);
        if (superseded)
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "pr-run-attempt"), "2");
        }
        if (scenario == "code-issue")
        {
            var summaryPath = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
            var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
            summary["verdict"] = "code-issue";
            summary["causes"] = new JsonArray();
            summary["failed_jobs"]![0]!["classification"] = "code-issue";
            foreach (var test in summary["failed_tests"]!.AsArray())
            {
                test!["classification"] = "code-issue";
            }
            await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
            File.Delete(Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "debugger-timeout.json"));
        }
        if (scenario == "retry")
        {
            var summaryPath = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
            var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
            summary["summary"] = "`Tests.Connect` timed out";
            await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        }

        var result = await RunSuccessfulGroupedPublicationAsync(pullRequestMode: scenario == "shadow" ? "shadow" : "enforce");

        Assert.True(result.ExitCode == 0, result.Output);
        var calls = PublicationCalls.Where(call => !call.StartsWith("GET /repos/microsoft/aspire/issues?", StringComparison.Ordinal));
        const string runLookup = "GET /repos/microsoft/aspire/actions/runs/123";
        string[] lookups =
        [
            "GET /repos/microsoft/aspire/pulls/42",
            runLookup,
        ];
        const string commentLookup = "GET /repos/microsoft/aspire/issues/42/comments?per_page=100";
        const string titleLookup = "GET /repos/microsoft/aspire/issues/456";
        const string rerun = "POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs";
        const string createComment = "POST /repos/microsoft/aspire/issues/42/comments";
        const string checkRun = "POST /repos/microsoft/aspire/check-runs";
        string[] expected = scenario switch
        {
            "shadow" => [],
            "closed" or "tracked-closed" => [.. lookups, checkRun],
            "no-subject" => [runLookup, checkRun],
            "superseded-no-subject" => [runLookup],
            "superseded" or "superseded-closed" or "superseded-locked" => lookups,
            "retry" => [.. lookups, rerun, commentLookup, createComment, checkRun],
            "tracked" or "title-unavailable" or "title-timeout" => [.. lookups, rerun, titleLookup, commentLookup, createComment, checkRun],
            "existing" => [.. lookups, rerun, commentLookup, "PATCH /repos/microsoft/aspire/issues/comments/99", checkRun],
            _ => [.. lookups, commentLookup, createComment, checkRun],
        };
        Assert.Equal(expected, calls);
        if (superseded)
        {
            Assert.Contains("run attempt advanced from 1 to 2", result.Output, StringComparison.Ordinal);
        }
        else if (scenario != "shadow")
        {
            var output = GetCheckRun()["output"]!;
            Assert.Equal(
                scenario switch
                {
                    "closed" or "tracked-closed" => "Test failures: skipped retry and comment: PR #42 is closed or locked",
                    "no-subject" => "Test failures: skipped retry and comment: no unambiguous subject PR",
                    "code-issue" => "Code issue: posted the final report without retrying: The failure is caused by changes in this pull request, so retrying will not fix it.",
                    _ => "Test failures: retried failed jobs (retry 1 of 2)",
                },
                output["title"]!.GetValue<string>());
            if (scenario == "retry")
            {
                Assert.Equal(
                    """
                    - Verdict: Test failures
                    - Attempt: 1
                    - Summary: ` Tests.Connect ` timed out
                    - Decision: retried failed jobs (retry 1 of 2)
                    - PR comment: https://github.com/microsoft/aspire/pull/42#issuecomment-123

                    Analyzed failed run: https://github.com/microsoft/aspire/actions/runs/123 (attempt 1)

                    Analysis run: https://github.com/microsoft/aspire/actions/runs/456

                    """.ReplaceLineEndings("\n"),
                    output["summary"]!.GetValue<string>());
            }
        }
        var comment = scenario switch
        {
            "existing" => Assert.Single(PublicationMutations, request => request["method"]!.GetValue<string>() == "PATCH")["body"]!["body"]!.GetValue<string>(),
            "retry" or "code-issue" or "tracked" or "title-unavailable" or "title-timeout"
                => await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "pr-comment.md")),
            _ => null,
        };
        if (comment is not null)
        {
            Assert.StartsWith(marker + "\n<!-- analyze-ci-failure attempts:1=", comment, StringComparison.Ordinal);
            Assert.Contains(
                scenario == "code-issue" ? "**Not retried automatically**: " : "Retrying Failed Jobs (retry 1 of 2)",
                comment,
                StringComparison.Ordinal);
            if (tracked)
            {
                var link = scenario == "tracked"
                    ? "[Fix \\[debugger\\] ConnectionString\\:\u200B preserve named configuration (#456)](https://github.com/microsoft/aspire/issues/456)"
                    : "[#456](https://github.com/microsoft/aspire/issues/456)";
                Assert.Contains($"**Cause:** {link}\n", comment, StringComparison.Ordinal);
                Assert.Contains($"<summary>Tracked cause (1)</summary>\n\n{link}\n", comment, StringComparison.Ordinal);
                if (scenario == "title-unavailable")
                {
                    Assert.Contains("::warning::Unable to read the title for cause issue #456:", result.Output, StringComparison.Ordinal);
                }
                else if (scenario == "title-timeout")
                {
                    Assert.Contains("::warning::Timed out reading the title for cause issue #456.", result.Output, StringComparison.Ordinal);
                }
            }
        }
        Assert.Contains(
            scenario == "shadow" ? "- Mode: shadow" : "- Mode: enforce",
            await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "step-summary")),
            StringComparison.Ordinal);
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(1, branch.ExitCode);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [RequiresTools(["git"])]
    public async Task MainInfrastructurePublicationRecordsCausesOnlyAfterTheLastRetry(int attempt)
    {
        await WriteMainInfrastructureFixtureAsync(attempt);

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var retried = attempt <= AnalyzeCiFailure.CiRetryPolicy.MaxMainRetries;
        var calls = PublicationCalls.Where(call => !call.StartsWith("GET /repos/microsoft/aspire/issues?", StringComparison.Ordinal));
        if (retried)
        {
            Assert.Equal(
                [
                    "GET /repos/microsoft/aspire/actions/runs/123",
                    "GET /repos/microsoft/aspire/git/ref/heads/main",
                    "POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs",
                    "POST /repos/microsoft/aspire/check-runs",
                ],
                calls);
        }
        else
        {
            Assert.Equal(
                ["POST /repos/microsoft/aspire/issues", "POST /repos/microsoft/aspire/check-runs"],
                calls.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));
        }
        var decision = retried
            ? $"- Decision: retried failed jobs (retry {attempt} of 2)\n- Causes: not recorded until the run is no longer retried\n"
            : "- Decision: not retried: The failed jobs were already retried 2 times.\n- Causes: recorded in history and cause issues\n" +
                "- Cause issue: https://github.com/microsoft/aspire/issues/77\n";
        var summary = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "step-summary"));
        Assert.Contains(decision, summary, StringComparison.Ordinal);
        var checkRun = GetCheckRun();
        Assert.Equal("Analyze CI failure", checkRun["name"]!.GetValue<string>());
        Assert.Equal("main-head", checkRun["head_sha"]!.GetValue<string>());
        Assert.Equal("completed", checkRun["status"]!.GetValue<string>());
        Assert.Equal("success", checkRun["conclusion"]!.GetValue<string>());
        Assert.Equal("https://github.com/microsoft/aspire/actions/runs/456", checkRun["details_url"]!.GetValue<string>());
        Assert.Equal(
            $"- Verdict: Transient infrastructure failure\n- Attempt: {attempt}\n{decision}\n" +
            $"Analyzed failed run: https://github.com/microsoft/aspire/actions/runs/123 (attempt {attempt})\n\n" +
            "Analysis run: https://github.com/microsoft/aspire/actions/runs/456\n",
            checkRun["output"]!["summary"]!.GetValue<string>());
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(retried ? 1 : 0, branch.ExitCode);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, CiRetryPolicy.MaxMainRetries + 1)]
    [InlineData(false, 1)]
    [RequiresTools(["git"])]
    public async Task MainPublicationDoesNotRecordCausesForASupersededAttempt(bool infrastructure, int attempt)
    {
        if (infrastructure)
        {
            await WriteMainInfrastructureFixtureAsync(attempt);
        }
        else
        {
            await WriteGroupedFixtureAsync();
        }
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "main-run-attempt"),
            (attempt + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(["GET /repos/microsoft/aspire/actions/runs/123"], PublicationCalls);
        var decision = infrastructure && attempt <= CiRetryPolicy.MaxMainRetries ? "retry skipped" : "publication skipped";
        Assert.Contains(
            $"- Decision: {decision}: run attempt advanced from {attempt} to {attempt + 1}\n- Causes: not recorded because the run attempt is superseded\n",
            await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "step-summary")),
            StringComparison.Ordinal);
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(1, branch.ExitCode);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task MainInfrastructurePublicationRecordsCausesWhenTheRerunIsRejected()
    {
        await WriteMainInfrastructureFixtureAsync(attempt: 1);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-rerun"), "");

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unable to request rerun", result.Output, StringComparison.Ordinal);
        Assert.Equal(
            ["POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", "POST /repos/microsoft/aspire/issues", "POST /repos/microsoft/aspire/check-runs"],
            PublicationCalls.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));
        Assert.Equal("Transient infrastructure failure: retry not completed; see the analysis run", GetCheckRun()["output"]!["title"]!.GetValue<string>());
        Assert.Contains("- Cause issue: https://github.com/microsoft/aspire/issues/77\n", GetCheckRun()["output"]!["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(0, branch.ExitCode);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task MainPublicationSucceedsWhenTheCheckRunIsRejected()
    {
        await WriteMainInfrastructureFixtureAsync(attempt: 1);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-check-run"), "");

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("::warning::Unable to create the Analyze CI failure check run for ", result.Output, StringComparison.Ordinal);
        Assert.Equal(
            ["POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", "POST /repos/microsoft/aspire/check-runs"],
            PublicationCalls.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("app-token")]
    [RequiresTools(["git"])]
    public async Task MainPublicationCreatesTheCheckRunWithTheChecksTokenWhenProvided(string checksToken)
    {
        await WriteMainInfrastructureFixtureAsync(attempt: 1);
        PublicationChecksToken = checksToken;

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            [
                "POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs fixture-token",
                $"POST /repos/microsoft/aspire/check-runs {(checksToken.Length == 0 ? "fixture-token" : checksToken)}",
            ],
            PublicationMutations.Select(request => $"{request["method"]} {request["path"]} {request["token"]}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["git"])]
    public async Task FinalPullRequestReportChecksActionabilityAfterIssueTitleLookup(bool pushDuringLookup)
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        await WriteTrackedDebuggerCauseAsync();
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue-details.json"),
            """{"number":456,"title":"Debugger timeout"}""");
        var summaryPath = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["verdict"] = "mixed";
        summary["failed_jobs"]![0]!["classification"] = "code-issue";
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());

        if (pushDuringLookup)
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "advance-pr-head-on-issue-lookup"), "");
        }

        var result = await RunSuccessfulGroupedPublicationAsync(pullRequestMode: "enforce");

        Assert.Equal(0, result.ExitCode);
        const string pull = "GET /repos/microsoft/aspire/pulls/42";
        const string run = "GET /repos/microsoft/aspire/actions/runs/123";
        const string checkRun = "POST /repos/microsoft/aspire/check-runs";
        string[] checks = ["GET /repos/microsoft/aspire/issues/456", pull, run];
        if (pushDuringLookup)
        {
            Assert.Equal([.. checks, checkRun], PublicationCalls);
            Assert.Contains("PR #42 has newer commits than the analyzed run", result.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal([.. checks, "GET /repos/microsoft/aspire/issues/42/comments?per_page=100", "POST /repos/microsoft/aspire/issues/42/comments", checkRun],
                PublicationCalls);
            var comment = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "pr-comment.md"));
            Assert.Contains("**Cause:** [Debugger timeout (#456)](https://github.com/microsoft/aspire/issues/456)", comment, StringComparison.Ordinal);
        }
    }

    private async Task WriteTrackedDebuggerCauseAsync()
    {
        var paths = new EvidencePaths(EvidenceDirectory);
        Directory.CreateDirectory(paths.PriorCausesDirectory);
        await File.WriteAllTextAsync(paths.PriorCause("debugger-timeout.json"),
            """{"id":"debugger-timeout","type":"flaky-test","title":"Old title","test_name":"Tests.Other","occurrences":[]}""");
        await File.WriteAllTextAsync(paths.PriorCauseIndex,
            """[{"id":"debugger-timeout","title":"Old title","issue_url":"https://github.com/microsoft/aspire/issues/456"}]""");
    }

    private JsonObject GetCheckRun()
        => Assert.Single(PublicationMutations, request => request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/check-runs")["body"]!.AsObject();
}
