// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Aspire.TestTools;
using Infrastructure.Tests.TestServices;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks pull-request retry decisions, live-state guards, comment upserts, and the unpublished-analysis fallback.</summary>
public sealed partial class AnalyzeCiFailureWorkflowTests
{
    [Theory]
    [InlineData("TransientInfrastructure", 1, true)]
    [InlineData("TransientInfrastructure", 2, true)]
    [InlineData("TransientInfrastructure", 3, false)]
    [InlineData("FlakyTest", 1, true)]
    [InlineData("FlakyTest", 2, true)]
    [InlineData("FlakyTest", 3, false)]
    [InlineData("CodeIssue", 1, false)]
    [InlineData("CodeIssue", 3, false)]
    [InlineData("Mixed", 1, false)]
    public void PullRequestRetryPolicyRetriesOnlyTransientFailuresWithinTheBudget(string verdict, int attempt, bool retry)
    {
        var decision = PullRequestRetryPolicy.Decide(Enum.Parse<AnalysisVerdict>(verdict), attempt);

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
    public async Task PullRequestEffectsSkipStaleRunAttempts(string scenario, string? expected)
    {
        var github = new FakePullRequestGitHub
        {
            PrState = scenario == "closed" ? "closed" : "open",
            PrLocked = scenario == "locked",
            PrHead = scenario == "new-commits" ? "b" : "a",
            RunAttempt = scenario == "advanced" ? 2 : 1,
            RunStatus = scenario == "in-progress" ? "in_progress" : "completed",
        };

        var reason = await github.CreateEffects().GetStaleReasonAsync(FakePullRequestGitHub.Run);

        if (expected is null)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.Contains(expected, reason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("none", "POST /repos/microsoft/aspire/issues/42/comments")]
    [InlineData("bot", "PATCH /repos/microsoft/aspire/issues/comments/7")]
    [InlineData("human", "POST /repos/microsoft/aspire/issues/42/comments")]
    [InlineData("other-attempt", "POST /repos/microsoft/aspire/issues/42/comments")]
    public async Task PullRequestCommentIsEditedOnlyWhenTheBotAlreadyCommentedOnTheAttempt(string existing, string mutation)
    {
        var marker = PullRequestEffects.CommentMarker(FakePullRequestGitHub.Run);
        var github = new FakePullRequestGitHub
        {
            Comments = existing switch
            {
                "bot" => [new JsonObject { ["id"] = 7, ["body"] = marker + "\nold", ["user"] = new JsonObject { ["login"] = "github-actions[bot]" } }],
                "human" => [new JsonObject { ["id"] = 7, ["body"] = marker + "\nquoted", ["user"] = new JsonObject { ["login"] = "maintainer" } }],
                "other-attempt" => [new JsonObject
                {
                    ["id"] = 7,
                    ["body"] = PullRequestEffects.CommentMarker(FakePullRequestGitHub.Run with { Attempt = 2 }) + "\nold",
                    ["user"] = new JsonObject { ["login"] = "github-actions[bot]" },
                }],
                _ => [],
            },
        };

        var url = await github.CreateEffects().UpsertCommentAsync(FakePullRequestGitHub.Run, "Report body");

        Assert.Equal(
            ["GET /repos/microsoft/aspire/issues/42/comments", mutation],
            github.Requests);
        Assert.Equal(marker + "\nReport body", github.CommentBody);
        Assert.Equal($"https://github.com/microsoft/aspire/pull/42#issuecomment-{(existing == "bot" ? 7 : 100)}", url);
    }

    [Theory]
    [InlineData("shadow", 1, "success", false, false)]
    [InlineData("enforce", 1, "success", false, false)]
    [InlineData("enforce", 1, "failure", true, true)]
    [InlineData("enforce", 2, "failure", false, true)]
    [InlineData("enforce", 1, "skipped", true, true)]
    [InlineData("shadow", 1, "failure", false, false)]
    public async Task PullRequestFallbackRetriesOnceAndExplainsUnpublishedAnalysisInEnforceMode(
        string mode, int attempt, string publication, bool rerun, bool comment)
    {
        var github = new FakePullRequestGitHub { RunAttempt = attempt };
        var environment = new Dictionary<string, string>
        {
            ["HAS_WORK"] = "true",
            ["RUN_SCOPE"] = "pull-request",
            ["PUBLICATION_RESULT"] = publication,
            ["CI_PR_ANALYSIS_MODE"] = mode,
            ["RUN_ID"] = "123",
            ["RUN_ATTEMPT"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PR_NUMBERS"] = "42",
        };

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(rerun, github.Requests.Contains("POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs"));
        Assert.Equal(comment, github.CommentBody is not null);
        if (!comment)
        {
            Assert.Empty(github.Requests);
        }
        else
        {
            Assert.Contains(rerun ? "Retrying the failed jobs once" : "was not retried automatically", github.CommentBody, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PullRequestFallbackSkipsStaleRunsAndWarnsInsteadOfFailing()
    {
        var environment = new Dictionary<string, string>
        {
            ["HAS_WORK"] = "true", ["RUN_SCOPE"] = "pull-request", ["PUBLICATION_RESULT"] = "failure",
            ["CI_PR_ANALYSIS_MODE"] = "enforce", ["RUN_ID"] = "123", ["RUN_ATTEMPT"] = "1", ["PR_NUMBERS"] = "42",
        };
        var closed = new FakePullRequestGitHub { PrState = "closed" };
        var failing = new FakePullRequestGitHub { FailRerun = true };

        using var closedApi = closed.CreateApi();
        using var failingApi = failing.CreateApi();
        var closedExit = await PullRequestFallback.RunAsync("microsoft/aspire", closedApi, name => environment.GetValueOrDefault(name), CancellationToken.None);
        var failingExit = await PullRequestFallback.RunAsync("microsoft/aspire", failingApi, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, closedExit);
        Assert.Equal(["GET /repos/microsoft/aspire/pulls/42"], closed.Requests);
        Assert.Equal(0, failingExit);
        Assert.Contains("POST /repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs", failing.Requests);
        Assert.Null(failing.CommentBody);
    }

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

    /// <summary>Serves the pull-request, run, comment, and rerun endpoints used by <see cref="PullRequestEffects"/>.</summary>
    private sealed class FakePullRequestGitHub
    {
        internal static PullRequestRun Run { get; } = new("microsoft/aspire", 123, 1, "https://github.com/microsoft/aspire/actions/runs/123", "42");

        public string PrState { get; init; } = "open";
        public bool PrLocked { get; init; }
        public string PrHead { get; init; } = "a";
        public int RunAttempt { get; init; } = 1;
        public string RunStatus { get; init; } = "completed";
        public bool FailRerun { get; init; }
        public JsonArray Comments { get; init; } = [];
        public List<string> Requests { get; } = [];
        public string? CommentBody { get; private set; }

        public PullRequestEffects CreateEffects()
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
                        ["id"] = 123, ["run_attempt"] = RunAttempt, ["status"] = RunStatus, ["conclusion"] = "failure", ["head_sha"] = "A",
                    }.ToJsonString());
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
