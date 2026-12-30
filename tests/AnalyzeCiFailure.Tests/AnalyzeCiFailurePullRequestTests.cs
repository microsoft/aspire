// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Aspire.TestTools;
using Infrastructure.Tests.TestServices;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks pull-request retry decisions, live-state guards, comment upserts, and the unpublished-analysis fallback.</summary>
public sealed partial class AnalyzeCiFailurePullRequestTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [InlineData("PullRequest", "TransientInfrastructure", 1, true)]
    [InlineData("PullRequest", "TransientInfrastructure", 2, true)]
    [InlineData("PullRequest", "TransientInfrastructure", 3, false)]
    [InlineData("PullRequest", "FlakyTest", 1, true)]
    [InlineData("PullRequest", "FlakyTest", 2, true)]
    [InlineData("PullRequest", "FlakyTest", 3, false)]
    [InlineData("PullRequest", "CodeIssue", 1, false)]
    [InlineData("PullRequest", "CodeIssue", 3, false)]
    [InlineData("PullRequest", "Mixed", 1, false)]
    [InlineData("Main", "TransientInfrastructure", 1, true)]
    [InlineData("Main", "TransientInfrastructure", 2, true)]
    [InlineData("Main", "TransientInfrastructure", 3, false)]
    [InlineData("Main", "FlakyTest", 1, false)]
    [InlineData("Main", "MainRepositoryBreakage", 1, false)]
    [InlineData("Main", "Mixed", 1, false)]
    public void CiRetryPolicyRetriesOnlyTransientFailuresWithinTheBudget(string scope, string verdict, int attempt, bool retry)
    {
        var decision = CiRetryPolicy.Decide(Enum.Parse<RunScope>(scope), Enum.Parse<AnalysisVerdict>(verdict), attempt);

        Assert.Equal(retry, decision.Retry);
        Assert.Equal(retry ? attempt : 0, decision.RetryNumber);
        Assert.NotEmpty(decision.Reason);
    }

    [Theory]
    [InlineData("enforce", true)]
    [InlineData(" Enforce ", true)]
    [InlineData("shadow", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void PullRequestAnalysisModeEnforcesOnlyTheExplicitValue(string? value, bool enforced)
        => Assert.Equal(enforced, PullRequestAnalysisMode.IsEnforced(value));

    [Theory]
    [InlineData("fresh", null)]
    [InlineData("closed", "closed or locked")]
    [InlineData("locked", "closed or locked")]
    [InlineData("advanced", "attempt advanced from 1 to 2")]
    [InlineData("in-progress", "no longer a completed failure")]
    [InlineData("new-commits", "newer commits")]
    [InlineData("other-workflow", "belongs to workflow '.github/workflows/other.yml', not '.github/workflows/ci.yml'")]
    [InlineData("earlier-attempt-passed", "already passed CI in attempt 1 of run 123")]
    // Another run passing at the same commit may have selected fewer tests, so it never suppresses this run.
    [InlineData("other-run-passed", null)]
    public async Task PullRequestEffectsSkipStaleRunAttempts(string scenario, string? expected)
    {
        var attempt = scenario is "advanced" or "earlier-attempt-passed" ? 2 : 1;
        var github = new FakePullRequestGitHub
        {
            PrState = scenario == "closed" ? "closed" : "open",
            PrLocked = scenario == "locked",
            PrHead = scenario == "new-commits" ? "b" : "a",
            RunAttempt = attempt,
            RunStatus = scenario == "in-progress" ? "in_progress" : "completed",
            RunPath = scenario == "other-workflow" ? ".github/workflows/other.yml" : ".github/workflows/ci.yml",
            PassedAttempts = scenario == "earlier-attempt-passed" ? [1] : [],
            CommitRuns = scenario switch
            {
                "other-run-passed" => [CreateCommitRun(456, "A", "success")],
                _ => [],
            },
        };

        var reason = await github.CreateEffects().GetStaleReasonAsync(
            FakePullRequestGitHub.Run with { Attempt = scenario == "earlier-attempt-passed" ? 2 : 1 });

        if (expected is null)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.NotNull(reason);
            Assert.Contains(expected, reason.Description, StringComparison.Ordinal);
            Assert.Equal(scenario == "advanced", reason.Superseded);
        }
    }

    [Theory]
    [InlineData("fresh", null)]
    [InlineData("advanced", "attempt advanced from 1 to 2")]
    [InlineData("in-progress", "no longer a completed failure")]
    [InlineData("other-workflow", "belongs to workflow '.github/workflows/other.yml'")]
    [InlineData("pull-request", "not a push to main or a release branch")]
    [InlineData("other-branch", "not a push to main or a release branch")]
    [InlineData("main-moved", "main moved from A to B")]
    public async Task MainBranchEffectsSkipStaleRunAttempts(string scenario, string? expected)
    {
        var github = CreateMainGitHub(scenario);

        var reason = await github.CreateMainEffects().GetStaleReasonAsync(MainRun, checkRetryEligibility: true);

        if (expected is null)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.NotNull(reason);
            Assert.Contains(expected, reason.Reason.Description, StringComparison.Ordinal);
            Assert.Equal(scenario == "advanced", reason.Reason.Superseded);
            Assert.Equal(scenario == "main-moved", reason.RecordCauses);
        }
    }

    [Theory]
    [InlineData("TransientInfrastructure", 1, "fresh", true, false, "retried failed jobs (retry 1 of 2)")]
    [InlineData("TransientInfrastructure", 2, "fresh", true, false, "retried failed jobs (retry 2 of 2)")]
    [InlineData("TransientInfrastructure", 3, "fresh", false, true, "not retried:")]
    [InlineData("FlakyTest", 1, "fresh", false, true, "not retried:")]
    [InlineData("Mixed", 1, "fresh", false, true, "not retried:")]
    [InlineData("TransientInfrastructure", 1, "main-moved", false, true, "retry skipped: main moved from A to B")]
    [InlineData("TransientInfrastructure", 1, "advanced", false, false, "retry skipped: run attempt advanced from 1 to 2")]
    public async Task MainBranchRetriesOnlyFreshTransientInfrastructureFailures(
        string verdict, int attempt, string scenario, bool rerun, bool recordCauses, string decision)
    {
        var github = CreateMainGitHub(scenario, attempt);

        var result = await github.CreateMainEffects().RetryAsync(
            MainRun with { Attempt = attempt }, Enum.Parse<AnalysisVerdict>(verdict), CancellationToken.None);

        Assert.Equal(rerun, result.Retried);
        Assert.Equal(scenario == "advanced", result.Superseded);
        Assert.Equal(recordCauses, result.RecordCauses);
        Assert.StartsWith(decision, result.Description, StringComparison.Ordinal);
        Assert.Equal(rerun, github.Requests.Contains("POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs"));
        if (!rerun && result.Description.StartsWith("not retried", StringComparison.Ordinal))
        {
            Assert.Equal(["GET /repos/microsoft/aspire/actions/runs/123"], github.Requests);
        }
    }

    [Fact]
    public async Task MainBranchRetryFailsWhenGitHubRejectsTheRerun()
    {
        var github = new FakePullRequestGitHub { RunEvent = "push", RunHeadBranch = "main", FailRerun = true };

        var error = await Assert.ThrowsAsync<ValidationException>(() => github.CreateMainEffects().RetryAsync(
            MainRun, AnalysisVerdict.TransientInfrastructure, CancellationToken.None));

        Assert.Contains("Unable to request rerun", error.Message, StringComparison.Ordinal);
    }

    private static CollectedWorkflowRun MainRun => AnalyzeCiFailureFixtures.CreateEvidence(RunScope.Main).Run;

    private static FakePullRequestGitHub CreateMainGitHub(string scenario, int attempt = 1) => new()
    {
        RunAttempt = scenario == "advanced" ? attempt + 1 : attempt,
        RunStatus = scenario == "in-progress" ? "in_progress" : "completed",
        RunPath = scenario == "other-workflow" ? ".github/workflows/other.yml" : ".github/workflows/ci.yml",
        RunEvent = scenario == "pull-request" ? "pull_request" : "push",
        RunHeadBranch = scenario == "other-branch" ? "feature/other" : "main",
        MainHead = scenario == "main-moved" ? "B" : "A",
    };

    [Theory]
    [InlineData("none", 1, "POST /repos/microsoft/aspire/issues/42/comments", "1=reported/code-issue")]
    [InlineData("bot", 1, "PATCH /repos/microsoft/aspire/issues/comments/7", "1=reported/code-issue")]
    [InlineData("bot", 2, "PATCH /repos/microsoft/aspire/issues/comments/7", "1=retried/flaky-test,2=reported/code-issue")]
    [InlineData("legacy", 2, "PATCH /repos/microsoft/aspire/issues/comments/7", "2=reported/code-issue")]
    [InlineData("human", 1, "POST /repos/microsoft/aspire/issues/42/comments", "1=reported/code-issue")]
    [InlineData("other-run", 1, "POST /repos/microsoft/aspire/issues/42/comments", "1=reported/code-issue")]
    public async Task PullRequestCommentIsOnePerRunAndRecordsEachAttempt(string existing, int attempt, string mutation, string attempts)
    {
        var run = FakePullRequestGitHub.Run with { Attempt = attempt };
        var botFirstAttempt = PullRequestComment.Compose(123, run.RunUrl, [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest)], "old\n");
        var github = new FakePullRequestGitHub
        {
            Comments = existing switch
            {
                "bot" => [CreateComment(botFirstAttempt, "github-actions[bot]")],
                "legacy" => [CreateComment(PullRequestComment.Marker(123) + "\nold", "github-actions[bot]")],
                "human" => [CreateComment(botFirstAttempt, "maintainer")],
                "other-run" => [CreateComment(botFirstAttempt.Replace("run:123", "run:456", StringComparison.Ordinal), "github-actions[bot]")],
                _ => [],
            },
        };

        var url = await github.CreateEffects().UpsertCommentAsync(run, "Report body\n", AttemptOutcome.Reported, AnalysisVerdict.CodeIssue);

        Assert.Equal(["GET /repos/microsoft/aspire/issues/42/comments", mutation], github.Requests);
        var (history, body) = PullRequestComment.Parse(123, github.CommentBody!);
        Assert.Equal("Report body\n", body);
        Assert.Equal(attempts, string.Join(',', history.Select(record => $"{record.Attempt}={record.Outcome.ToString().ToLowerInvariant()}" +
            (record.Verdict is { } verdict ? "/" + CiFailureJson.EnumText(verdict) : ""))));
        Assert.Equal($"https://github.com/microsoft/aspire/pull/42#issuecomment-{(mutation.StartsWith("PATCH", StringComparison.Ordinal) ? 7 : 100)}", url);
    }

    [Fact]
    public void PullRequestCommentRoundTripsItsHistoryAndDiscardsTamperedHistory()
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        var text = PullRequestComment.Compose(
            123,
            runUrl,
            [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest), new(2, AttemptOutcome.Reported, AnalysisVerdict.CodeIssue)],
            "Heading\n\nDetails\n");

        Assert.Equal(
            """
            <!-- analyze-ci-failure run:123 -->
            <!-- analyze-ci-failure attempts:1=retried/flaky-test,2=reported/code-issue -->
            Heading

            Details
            <!-- analyze-ci-failure history -->
            [Failed CI run (attempt 1)](https://github.com/microsoft/aspire/actions/runs/123/attempts/1) · [Failed CI run (attempt 2)](https://github.com/microsoft/aspire/actions/runs/123/attempts/2)

            """.ReplaceLineEndings("\n"),
            text);
        var (history, body) = PullRequestComment.Parse(123, text.ReplaceLineEndings("\r\n"));
        Assert.Equal<AttemptRecord>(
            [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest), new(2, AttemptOutcome.Reported, AnalysisVerdict.CodeIssue)],
            history);
        Assert.Equal("Heading\n\nDetails\n", body);
        Assert.Equal(([], null), PullRequestComment.Parse(456, text));
        Assert.Equal(([], null), PullRequestComment.Parse(123, PullRequestComment.Marker(123) + "\nHeading\n"));
        var unanalyzedRetry = text.Replace("1=retried/flaky-test", "1=retried", StringComparison.Ordinal);
        Assert.Equal<AttemptRecord>(
            [new(1, AttemptOutcome.Retried), new(2, AttemptOutcome.Reported, AnalysisVerdict.CodeIssue)],
            PullRequestComment.Parse(123, unanalyzedRetry).History);
        foreach (var tampered in new[] { "2=reported", "2=passed/code-issue", "2=unavailable/code-issue", "2=retried/bogus", "2=unknown", "0=passed", "2=passed,x" })
        {
            var (tamperedHistory, tamperedBody) = PullRequestComment.Parse(123, text.Replace("2=reported/code-issue", tampered, StringComparison.Ordinal));
            Assert.Empty(tamperedHistory);
            Assert.Equal("Heading\n\nDetails\n", tamperedBody);
        }
    }

    // "R" stands for the run URL to keep the expected footers readable.
    [Theory]
    [InlineData("1=retried", "[Failed CI run (attempt 1)](R/attempts/1) · [Retry (attempt 2)](R/attempts/2)")]
    [InlineData("1=retried,2=retried", "[Failed CI run (attempt 1)](R/attempts/1) · [Failed CI run (attempt 2)](R/attempts/2) · [Retry (attempt 3)](R/attempts/3)")]
    [InlineData("1=retried,2=reported", "[Failed CI run (attempt 1)](R/attempts/1) · [Failed CI run (attempt 2)](R/attempts/2)")]
    [InlineData("1=retried,2=unavailable", "[Failed CI run (attempt 1)](R/attempts/1) · [Failed CI run (attempt 2)](R/attempts/2)")]
    [InlineData("1=retried,2=retried,3=passed", "[Failed CI run (attempt 1)](R/attempts/1) · [Failed CI run (attempt 2)](R/attempts/2) · [Passed CI run (attempt 3)](R/attempts/3)")]
    [InlineData("1=retried,4=passed", "[Failed CI run (attempt 1)](R/attempts/1) · [Passed CI run (attempt 4)](R/attempts/4)")]
    public void PullRequestCommentFooterLinksFailedAttemptsThenTheRetryOrPassedAttempt(string attempts, string footer)
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        var history = attempts.Split(',').Select(entry => entry.Split('=') switch
        {
            [var attempt, "retried"] => new AttemptRecord(int.Parse(attempt, CultureInfo.InvariantCulture), AttemptOutcome.Retried, AnalysisVerdict.FlakyTest),
            [var attempt, "reported"] => new AttemptRecord(int.Parse(attempt, CultureInfo.InvariantCulture), AttemptOutcome.Reported, AnalysisVerdict.CodeIssue),
            [var attempt, "unavailable"] => new AttemptRecord(int.Parse(attempt, CultureInfo.InvariantCulture), AttemptOutcome.Unavailable),
            [var attempt, _] => new AttemptRecord(int.Parse(attempt, CultureInfo.InvariantCulture), AttemptOutcome.Passed),
            _ => throw new ArgumentException(entry, nameof(attempts)),
        }).ToList();

        var text = PullRequestComment.Compose(123, runUrl, history, "Heading\n\n");

        Assert.EndsWith(
            "Heading\n\n<!-- analyze-ci-failure history -->\n" + footer.Replace("(R/", "(" + runUrl + "/", StringComparison.Ordinal) + "\n",
            text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("passed", "PATCH")]
    [InlineData("shadow", "none")]
    [InlineData("first-attempt", "none")]
    [InlineData("failed", "none")]
    [InlineData("advanced", "none")]
    [InlineData("closed", "none")]
    [InlineData("no-comment", "none")]
    [InlineData("already-marked", "none")]
    [InlineData("rerun-after-pass", "none")]
    public async Task PullRequestRetryPassedMarksOnlyAnalyzedRunsThatPassedOnALaterAttempt(string scenario, string expected)
    {
        const string runUrl = "https://github.com/microsoft/aspire/actions/runs/123";
        ImmutableArray<AttemptRecord> history = [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest), new(2, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest)];
        if (scenario == "already-marked")
        {
            history = PullRequestComment.With(history, new(3, AttemptOutcome.Passed));
        }
        if (scenario == "rerun-after-pass")
        {
            // Attempt 2 passed and was marked; a manual rerun of the passing run must not stack a second notice.
            history = [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest), new(2, AttemptOutcome.Passed)];
        }
        var github = new FakePullRequestGitHub
        {
            PrState = scenario == "closed" ? "closed" : "open",
            RunAttempt = scenario == "advanced" ? 4 : 3,
            RunConclusion = scenario == "failed" ? "failure" : "success",
            Comments = scenario == "no-comment"
                ? []
                : [CreateComment(PullRequestComment.Compose(123, runUrl, history, "🔁 **CI Failure Analysis: Retrying Failed Jobs (retry 2 of 2)**\n\nSummary\n"), "github-actions[bot]")],
        };
        var environment = new Dictionary<string, string>
        {
            ["CI_PR_ANALYSIS_MODE"] = scenario == "shadow" ? "shadow" : "enforce",
            ["RUN_ID"] = "123",
            ["RUN_ATTEMPT"] = scenario == "first-attempt" ? "1" : "3",
        };

        using var api = github.CreateApi();
        var exitCode = await PullRequestRetryPassed.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            expected == "PATCH" ? ["PATCH /repos/microsoft/aspire/issues/comments/7"] : [],
            github.Requests.Where(request => !request.StartsWith("GET ", StringComparison.Ordinal)));
        if (expected == "PATCH")
        {
            var (updated, body) = PullRequestComment.Parse(123, github.CommentBody!);
            Assert.Equal<AttemptRecord>([.. history, new(3, AttemptOutcome.Passed)], updated);
            Assert.Equal(
                "✅ **CI Failure Analysis: Retry Passed**\n\n[Attempt 3](https://github.com/microsoft/aspire/actions/runs/123/attempts/3) passed. " +
                    "The earlier failure is summarized below.\n\nSummary\n",
                body);
        }
    }

    private static JsonObject CreateComment(string body, string author)
        => new() { ["id"] = 7, ["body"] = body, ["user"] = new JsonObject { ["login"] = author } };

    private static JsonObject CreateCommitRun(long id, string headSha, string? conclusion)
        => new() { ["id"] = id, ["head_sha"] = headSha, ["conclusion"] = conclusion };

    [Fact]
    public void PlainTextNeutralizesMarkdownMentionsReferencesAndLinksInAgentText()
    {
        var text = MarkdownFormatting.PlainText(
            "Hi @user,\n\n see #123 and GH-5 at https://evil.example or www.evil.example <img src=x> *bold* [x](y) `Code.Name` ok");

        Assert.Equal(
            "Hi \\@\u200Buser\\, see \\#\u200B123 and GH\\-\u200B5 at https\\:\u200B\\/\\/evil\\.example or www\u200B\\.evil\\.example " +
                "\\<img src\\=x\\> \\*bold\\* \\[x\\]\\(y\\) ` Code.Name ` ok",
            text);
    }

    [Theory]
    [InlineData("enforce", "pull-request", "42", 1, "none", "retry")]
    [InlineData("enforce", "pull-request", "42", 2, "none", "retry")]
    [InlineData("enforce", "", "", 1, "none", "retry")]
    [InlineData("enforce", "pull-request", "42", 3, "none", "comment")]
    [InlineData("enforce", "pull-request", "", 3, "none", "comment")]
    [InlineData("enforce", "", "", 3, "none", "comment")]
    [InlineData("enforce", "pull-request", "42", 1, "attempt", "none")]
    [InlineData("enforce", "pull-request", "42", 2, "earlier-attempt", "retry")]
    [InlineData("shadow", "pull-request", "42", 1, "none", "none")]
    [InlineData("enforce", "main", "", 1, "none", "none")]
    public async Task PullRequestFallbackRetriesUndecidedRunsWithinTheBudgetAndReportsThemAfterwardInEnforceMode(
        string mode, string scope, string prNumbers, int attempt, string commented, string expected)
    {
        var run = FakePullRequestGitHub.Run with { Attempt = attempt };
        var github = new FakePullRequestGitHub
        {
            RunAttempt = attempt,
            Comments = commented switch
            {
                // The run's comment records attempt 1, so it covers attempt 1 but not attempt 2.
                "attempt" or "earlier-attempt" =>
                    [CreateComment(PullRequestComment.Compose(123, run.RunUrl, [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest)], "Retrying\n"), "github-actions[bot]")],
                _ => [],
            },
        };
        var environment = CreateFallbackEnvironment(mode, scope, prNumbers, attempt);

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        var mutations = github.Requests.Where(request => !request.StartsWith("GET ", StringComparison.Ordinal)).ToList();
        var commentMutation = commented == "earlier-attempt" ? "PATCH /repos/microsoft/aspire/issues/comments/7" : "POST /repos/microsoft/aspire/issues/42/comments";
        Assert.Equal(
            expected switch
            {
                "retry" => ["POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", commentMutation],
                "comment" => [commentMutation],
                _ => [],
            },
            mutations);
        if (expected != "none")
        {
            var (history, body) = PullRequestComment.Parse(123, github.CommentBody!);
            var record = expected == "retry" ? new AttemptRecord(attempt, AttemptOutcome.Retried) : new AttemptRecord(attempt, AttemptOutcome.Unavailable);
            Assert.Equal<AttemptRecord>(
                commented == "earlier-attempt" ? [new(1, AttemptOutcome.Retried, AnalysisVerdict.FlakyTest), record] : [record],
                history);
            Assert.Equal(
                "⚠️ **CI Failure Analysis: Analysis Unavailable**\n\nThe CI build failed, but the automated failure analysis did not complete.\n\n" +
                    (expected == "retry"
                        ? $"The failed jobs were retried automatically (retry {attempt} of 2).\n\n"
                        : "The CI was not retried automatically because the retry limit was reached. Please review the failed jobs.\n\n"),
                body);
        }
        if (prNumbers.Length == 0 && expected != "none")
        {
            // An unknown PR is recovered from the live run and then revalidated like a known one. The staleness checks
            // run immediately before the first mutation so a push during the comment lookup isn't missed.
            string[] expectedLookups =
            [
                "GET /repos/microsoft/aspire/actions/runs/123", "GET /repos/microsoft/aspire/issues/42/comments",
                "GET /repos/microsoft/aspire/pulls/42", "GET /repos/microsoft/aspire/actions/runs/123",
                .. FakePullRequestGitHub.CommitPassedRequests(attempt),
            ];
            Assert.Equal(
                expectedLookups,
                github.Requests.Take(expectedLookups.Length));
            if (expected == "retry")
            {
                Assert.Equal("POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", github.Requests[expectedLookups.Length]);
            }
        }
    }

    [Theory]
    [InlineData("pull_request", 1)]
    [InlineData("pull_request", 3)]
    [InlineData("push", 1)]
    public async Task PullRequestFallbackWithAnUnresolvableSubjectPullRequestNeitherRetriesNorReports(string runEvent, int attempt)
    {
        var github = new FakePullRequestGitHub { RunAttempt = attempt, RunEvent = runEvent, RunPullRequests = [] };
        var environment = CreateFallbackEnvironment("enforce", "", "", attempt);

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            runEvent == "push"
                ? ["GET /repos/microsoft/aspire/actions/runs/123"]
                : ["GET /repos/microsoft/aspire/actions/runs/123", "GET /repos/microsoft/aspire/commits/A/pulls"],
            github.Requests);
        Assert.Null(github.CommentBody);
    }

    [Fact]
    public async Task PullRequestFallbackNeitherRetriesNorReportsRunsOfOtherWorkflows()
    {
        // Collection rejects another workflow's run before resolving its PR, so the fallback recovers the PR itself.
        var github = new FakePullRequestGitHub { RunPath = ".github/workflows/other.yml" };
        var environment = CreateFallbackEnvironment("enforce", "", "", attempt: 1);

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            [
                "GET /repos/microsoft/aspire/actions/runs/123", "GET /repos/microsoft/aspire/issues/42/comments",
                "GET /repos/microsoft/aspire/pulls/42", "GET /repos/microsoft/aspire/actions/runs/123",
            ],
            github.Requests);
        Assert.Null(github.CommentBody);
    }

    [Fact]
    public async Task PullRequestFallbackSkipsStaleRunsAndDoesNotCommentWhenTheRerunFails()
    {
        var environment = CreateFallbackEnvironment("enforce", "pull-request", "42", attempt: 1);
        var closed = new FakePullRequestGitHub { PrState = "closed" };
        var failing = new FakePullRequestGitHub { FailRerun = true };

        using var closedApi = closed.CreateApi();
        using var failingApi = failing.CreateApi();
        var closedExit = await PullRequestFallback.RunAsync("microsoft/aspire", closedApi, name => environment.GetValueOrDefault(name), CancellationToken.None);
        await Assert.ThrowsAsync<ValidationException>(
            () => PullRequestFallback.RunAsync("microsoft/aspire", failingApi, name => environment.GetValueOrDefault(name), CancellationToken.None));

        Assert.Equal(0, closedExit);
        Assert.Equal(
            ["GET /repos/microsoft/aspire/issues/42/comments", "GET /repos/microsoft/aspire/pulls/42", "GET /repos/microsoft/aspire/actions/runs/123"],
            closed.Requests);
        Assert.Equal("POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", failing.Requests[^1]);
        Assert.Null(failing.CommentBody);
    }

    private static Dictionary<string, string> CreateFallbackEnvironment(string mode, string scope, string prNumbers, int attempt) => new()
    {
        ["RUN_SCOPE"] = scope,
        ["CI_PR_ANALYSIS_MODE"] = mode,
        ["RUN_ID"] = "123",
        ["RUN_ATTEMPT"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["PR_NUMBERS"] = prNumbers,
    };
    [Fact]
    public void ErrorExcerptsAreKeptOnlyWhenEveryLineOccursInCapturedJobDiagnostics()
    {
        var paths = new EvidencePaths(Path.Combine(_workspace.Path, "excerpt-evidence"));
        Directory.CreateDirectory(Path.Combine(paths.RootDirectory, "diagnostics"));
        File.WriteAllText(
            paths.JobLog("1"),
            "2026-05-10T18:34:22.1234567Z src/App.cs(10,5): error CS0103: The name 'x' does not exist\n2026-05-10T18:34:23.0000000Z Build FAILED.\n");
        File.WriteAllText(paths.JobAnnotations("2"), """[{"message":"Process completed with exit code 1."}]""");
        File.WriteAllText(paths.JobLog("4"), "Build FAILED.\n");
        var evidence = AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest);
        var proposal = AnalyzeCiFailureFixtures.CreateInfrastructureProposal(evidence) with
        {
            Jobs =
            [
                new ProposedJobDecision
                {
                    JobId = 1, Classification = JobClassification.CodeIssue, Reason = "Compile error",
                    ErrorExcerpt = "src/App.cs(10,5): error CS0103: The name 'x' does not exist\n\nBuild FAILED.",
                },
                new ProposedJobDecision
                {
                    JobId = 2, Classification = JobClassification.CodeIssue, Reason = "Exit code", ErrorExcerpt = "Process completed with exit code 1.",
                },
                new ProposedJobDecision
                {
                    JobId = 3, Classification = JobClassification.CodeIssue, Reason = "Invented", ErrorExcerpt = "error CS9999: not in the log",
                },
                new ProposedJobDecision
                {
                    JobId = 4, Classification = JobClassification.CodeIssue, Reason = "Partly invented",
                    ErrorExcerpt = "Build FAILED.\nerror CS9999: not in the log",
                },
            ],
        };

        var excerpts = ReportDetails.VerifyErrorExcerpts(paths, proposal);

        Assert.Collection(
            excerpts.OrderBy(pair => pair.Key),
            pair => Assert.Equal(
                new KeyValuePair<long, string>(1, "src/App.cs(10,5): error CS0103: The name 'x' does not exist\n\nBuild FAILED."),
                pair),
            pair => Assert.Equal(new KeyValuePair<long, string>(2, "Process completed with exit code 1."), pair));
    }

    [Fact]
    public void CauseOccurrencesAreReadMostRecentFirstAndMalformedOccurrencesAreDropped()
    {
        var paths = new EvidencePaths(Path.Combine(_workspace.Path, "occurrence-evidence"));
        Directory.CreateDirectory(paths.PriorCausesDirectory);
        File.WriteAllText(paths.PriorCause("known-flake.json"), """
            {"id":"known-flake","occurrences":[
              {"run_id":100,"run_url":"https://github.com/microsoft/aspire/actions/runs/100","job":"Tests / Linux","observed_at":"2026-05-01T10:00:00Z","pr_number":0},
              {"run_id":300,"run_url":"https://github.com/microsoft/aspire/actions/runs/300","job":"Tests | Windows","observed_at":"2026-05-03T10:00:00Z","pr_number":42},
              {"run_id":200,"run_url":"https://evil.example/actions/runs/200","job":"Tests","observed_at":"2026-05-02T10:00:00Z","pr_number":0},
              {"run_id":201,"run_url":"https://github.com/microsoft/aspire/actions/runs/201","job":"Tests","observed_at":"yesterday","pr_number":0},
              {"run_id":202,"run_attempt":2,"run_url":"https://github.com/microsoft/aspire/actions/runs/202/attempts/3","job":"Tests","observed_at":"2026-05-02T10:00:00Z","pr_number":0},
              {"run_id":203,"run_url":"https://github.com/microsoft/aspire/actions/runs/203/attempts/2","job":"Tests","observed_at":"2026-05-02T10:00:00Z","pr_number":0},
              {"run_id":204,"run_attempt":0,"run_url":"https://github.com/microsoft/aspire/actions/runs/204/attempts/0","job":"Tests","observed_at":"2026-05-02T10:00:00Z","pr_number":0}
            ]}
            """);
        File.WriteAllText(paths.PriorCause("new-cause.json"), """{"id":"new-cause","occurrences":[]}""");
        FailureCause[] causes =
        [
            new("known-flake", "known-flake.json", CauseType.FlakyTest, [], default) { IsExistingProposal = true },
            new("new-cause", "new-cause.json", CauseType.FlakyTest, [], default),
            new("missing-cause", "missing-cause.json", CauseType.FlakyTest, [], default) { IsExistingProposal = true },
        ];

        var occurrences = ReportDetails.ReadCauseOccurrences(paths, causes, "microsoft/aspire");

        var (id, value) = Assert.Single(occurrences);
        Assert.Equal("known-flake", id);
        Assert.Equal(7, value.Total);
        Assert.Equal<CauseOccurrenceRow>(
            [
                new CauseOccurrenceRow("2026-05-03T10:00:00Z", "300", "https://github.com/microsoft/aspire/actions/runs/300", "Tests | Windows", "#42"),
                new CauseOccurrenceRow("2026-05-01T10:00:00Z", "100", "https://github.com/microsoft/aspire/actions/runs/100", "Tests / Linux", "main"),
            ],
            value.Recent);
    }

    /// <summary>Serves the pull-request, run, comment, and rerun endpoints used by <see cref="PullRequestEffects"/>.</summary>
    private sealed class FakePullRequestGitHub
    {
        internal static PullRequestRun Run { get; } = new("microsoft/aspire", 123, 1, "https://github.com/microsoft/aspire/actions/runs/123", "42");

        private const string AttemptsPath = "/repos/microsoft/aspire/actions/runs/123/attempts/";

        /// <summary>Returns the requests that check whether the run's commit already passed CI.</summary>
        internal static IEnumerable<string> CommitPassedRequests(int attempt)
            => Enumerable.Range(1, attempt - 1).Select(earlier => $"GET {AttemptsPath}{earlier}");

        public string PrState { get; init; } = "open";
        public bool PrLocked { get; init; }
        public string PrHead { get; init; } = "a";
        public int RunAttempt { get; init; } = 1;
        public string RunStatus { get; init; } = "completed";
        public string RunConclusion { get; init; } = "failure";
        public string RunPath { get; init; } = ".github/workflows/ci.yml";
        public string RunEvent { get; init; } = "pull_request";
        public string RunHeadBranch { get; init; } = "feature";
        public string MainHead { get; init; } = "A";
        public JsonArray RunPullRequests { get; init; } =
            [new JsonObject { ["number"] = 42, ["base"] = new JsonObject { ["repo"] = new JsonObject { ["url"] = "https://api.github.com/repos/microsoft/aspire" } } }];
        public int[] PassedAttempts { get; init; } = [];
        public JsonArray CommitRuns { get; init; } = [];
        public bool FailRerun { get; init; }
        public JsonArray Comments { get; init; } = [];
        public List<string> Requests { get; } = [];
        public string? CommentBody { get; private set; }

        public PullRequestEffects CreateEffects()
            => new(new AnalysisGitHubClient(CreateApi(), CancellationToken.None), new AnalysisDiagnostics());

        public MainBranchEffects CreateMainEffects()
            => new(new AnalysisGitHubClient(CreateApi(), CancellationToken.None), new AnalysisDiagnostics());

        public GitHubApiClient CreateApi()
            => new(new HttpClient(new GitHubHttpMessageHandler(SendAsync)), _ => Task.FromResult("token"), new Uri("https://api.github.com/"));

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            switch (request.Method.Method, path)
            {
                case ("GET", "/repos/microsoft/aspire/pulls/42"):
                    return GitHubHttpMessageHandler.Json(new JsonObject
                    {
                        ["state"] = PrState, ["locked"] = PrLocked, ["head"] = new JsonObject { ["sha"] = PrHead },
                    }.ToJsonString());
                case ("GET", "/repos/microsoft/aspire/actions/runs/123"):
                    return GitHubHttpMessageHandler.Json(new JsonObject
                    {
                        ["id"] = 123, ["run_attempt"] = RunAttempt, ["status"] = RunStatus, ["conclusion"] = RunConclusion, ["head_sha"] = "A",
                        ["workflow_id"] = 7, ["path"] = RunPath, ["event"] = RunEvent, ["head_branch"] = RunHeadBranch,
                        ["pull_requests"] = RunPullRequests.DeepClone(),
                    }.ToJsonString());
                case ("GET", "/repos/microsoft/aspire/git/ref/heads/main"):
                    return GitHubHttpMessageHandler.Json(new JsonObject
                    {
                        ["ref"] = "refs/heads/main", ["object"] = new JsonObject { ["sha"] = MainHead },
                    }.ToJsonString());
                case ("GET", _) when path.StartsWith(AttemptsPath, StringComparison.Ordinal):
                    var earlier = int.Parse(path[AttemptsPath.Length..], CultureInfo.InvariantCulture);
                    return GitHubHttpMessageHandler.Json(new JsonObject
                    {
                        ["id"] = 123, ["run_attempt"] = earlier, ["status"] = "completed", ["head_sha"] = "A",
                        ["conclusion"] = PassedAttempts.Contains(earlier) ? "success" : "failure",
                    }.ToJsonString());
                case ("GET", "/repos/microsoft/aspire/actions/workflows/7/runs"):
                    return GitHubHttpMessageHandler.Json(new JsonObject { ["workflow_runs"] = CommitRuns.DeepClone() }.ToJsonString());
                case ("GET", "/repos/microsoft/aspire/commits/A/pulls"):
                    return GitHubHttpMessageHandler.Json("[]");
                case ("POST", "/repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs"):
                    return new HttpResponseMessage(FailRerun ? HttpStatusCode.Forbidden : HttpStatusCode.Created) { Content = new StringContent("{}") };
                case ("GET", "/repos/microsoft/aspire/issues/42/comments"):
                    return GitHubHttpMessageHandler.Json(Comments.ToJsonString());
                case ("POST", "/repos/microsoft/aspire/issues/42/comments"):
                case ("PATCH", "/repos/microsoft/aspire/issues/comments/7"):
                    CommentBody = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["body"]!.GetValue<string>();
                    var id = request.Method == HttpMethod.Post ? 100 : 7;
                    return new HttpResponseMessage(request.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK)
                    {
                        Content = new StringContent(new JsonObject
                        {
                            ["id"] = id, ["html_url"] = $"https://github.com/microsoft/aspire/pull/42#issuecomment-{id}",
                        }.ToJsonString()),
                    };
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
        }
    }
}
