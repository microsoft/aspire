// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Aspire.TestTools;
using Aspire.TestUtilities;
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

    [Fact]
    [RequiresTools(["node"])]
    public async Task PullRequestRetryPolicyAndAutoRerunWorkflowShareTheAutomaticRetryCap()
    {
        // When analysis cannot decide, the auto-rerun workflow's own cap decides the retry instead, so both caps
        // must agree for the same attempts.
        int[] attempts = [1, 2, 3, 4];
        var common = Path.Combine(RepoRoot.Path, ".github", "workflows", "auto-rerun", "common.js");
        var result = await RunProcessAsync(
            "node",
            [
                "-e",
                "const common = require(process.argv[1]); process.stdout.write(JSON.stringify(JSON.parse(process.argv[2])" +
                    ".map(runAttempt => common.computeRerunEligibility({ runAttempt, forceRerunAll: true }))));",
                common,
                JsonSerializer.Serialize(attempts),
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            attempts.Select(attempt => PullRequestRetryPolicy.Decide(AnalysisVerdict.TransientInfrastructure, attempt).Retry),
            JsonSerializer.Deserialize<bool[]>(_lastStandardOutput));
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
    [InlineData("enforce", "pull-request", "42", 1, false, "dispatch")]
    [InlineData("enforce", "pull-request", "42", 2, false, "dispatch")]
    [InlineData("enforce", "", "", 1, false, "dispatch")]
    [InlineData("enforce", "pull-request", "42", 3, false, "comment")]
    [InlineData("enforce", "pull-request", "", 3, false, "comment")]
    [InlineData("enforce", "", "", 3, false, "comment")]
    [InlineData("enforce", "pull-request", "42", 1, true, "none")]
    [InlineData("shadow", "pull-request", "42", 1, false, "none")]
    [InlineData("enforce", "main", "", 1, false, "none")]
    public async Task PullRequestFallbackHandsUndecidedRunsBackToTheAutoRerunWorkflowInEnforceMode(
        string mode, string scope, string prNumbers, int attempt, bool alreadyCommented, string expected)
    {
        var run = FakePullRequestGitHub.Run with { Attempt = attempt };
        var github = new FakePullRequestGitHub
        {
            RunAttempt = attempt,
            Comments = alreadyCommented
                ? [new JsonObject { ["id"] = 7, ["body"] = PullRequestEffects.CommentMarker(run) + "\nRetrying", ["user"] = new JsonObject { ["login"] = "github-actions[bot]" } }]
                : [],
        };
        var environment = CreateFallbackEnvironment(mode, scope, prNumbers, attempt);

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        var mutations = github.Requests.Where(request => !request.StartsWith("GET ", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            expected switch
            {
                "dispatch" => ["POST /repos/microsoft/aspire/actions/workflows/auto-rerun-transient-ci-failures.yml/dispatches"],
                "comment" => ["POST /repos/microsoft/aspire/issues/42/comments"],
                _ => [],
            },
            mutations);
        if (expected == "dispatch")
        {
            Assert.Equal(
                $$$"""{"ref":"main","inputs":{"run_id":"123","expected_run_attempt":"{{{attempt}}}"}}""",
                github.DispatchBody);
        }
        if (expected == "comment")
        {
            Assert.Contains("retry limit was reached", github.CommentBody, StringComparison.Ordinal);
        }
        if (prNumbers.Length == 0 && expected != "none")
        {
            // An unknown PR is recovered from the live run and then revalidated like a known one.
            Assert.Equal(
                ["GET /repos/microsoft/aspire/actions/runs/123", "GET /repos/microsoft/aspire/pulls/42", "GET /repos/microsoft/aspire/actions/runs/123",
                    "GET /repos/microsoft/aspire/issues/42/comments"],
                github.Requests.Take(4));
        }
    }

    [Theory]
    [InlineData("pull_request", 1, "dispatch")]
    [InlineData("pull_request", 3, "none")]
    [InlineData("push", 1, "none")]
    public async Task PullRequestFallbackWithAnUnresolvableSubjectPullRequestOnlyDispatchesPullRequestRunsWithinBudget(string runEvent, int attempt, string expected)
    {
        var github = new FakePullRequestGitHub { RunAttempt = attempt, RunEvent = runEvent, RunPullRequests = [] };
        var environment = CreateFallbackEnvironment("enforce", "", "", attempt);

        using var api = github.CreateApi();
        var exitCode = await PullRequestFallback.RunAsync("microsoft/aspire", api, name => environment.GetValueOrDefault(name), CancellationToken.None);

        Assert.Equal(0, exitCode);
        string[] lookups = runEvent == "push"
            ? ["GET /repos/microsoft/aspire/actions/runs/123"]
            : ["GET /repos/microsoft/aspire/actions/runs/123", "GET /repos/microsoft/aspire/commits/A/pulls"];
        Assert.Equal(
            expected == "dispatch"
                ? [.. lookups, "POST /repos/microsoft/aspire/actions/workflows/auto-rerun-transient-ci-failures.yml/dispatches"]
                : lookups,
            github.Requests);
        Assert.Null(github.CommentBody);
    }

    [Fact]
    public async Task PullRequestFallbackSkipsStaleRunsAndFailsWhenTheDispatchFails()
    {
        var environment = CreateFallbackEnvironment("enforce", "pull-request", "42", attempt: 1);
        var closed = new FakePullRequestGitHub { PrState = "closed" };
        var failing = new FakePullRequestGitHub { FailDispatch = true };

        using var closedApi = closed.CreateApi();
        using var failingApi = failing.CreateApi();
        var closedExit = await PullRequestFallback.RunAsync("microsoft/aspire", closedApi, name => environment.GetValueOrDefault(name), CancellationToken.None);
        var error = await Assert.ThrowsAsync<ValidationException>(
            () => PullRequestFallback.RunAsync("microsoft/aspire", failingApi, name => environment.GetValueOrDefault(name), CancellationToken.None));

        Assert.Equal(0, closedExit);
        Assert.Equal(["GET /repos/microsoft/aspire/pulls/42"], closed.Requests);
        Assert.StartsWith("Unable to dispatch auto-rerun-transient-ci-failures.yml for run 123", error.Message, StringComparison.Ordinal);
        Assert.Null(failing.CommentBody);
    }

    private static Dictionary<string, string> CreateFallbackEnvironment(string mode, string scope, string prNumbers, int attempt) => new()
    {
        ["RUN_SCOPE"] = scope,
        ["CI_PR_ANALYSIS_MODE"] = mode,
        ["RUN_ID"] = "123",
        ["RUN_ATTEMPT"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["PR_NUMBERS"] = prNumbers,
        ["DEFAULT_BRANCH"] = "main",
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
              {"run_id":201,"run_url":"https://github.com/microsoft/aspire/actions/runs/201","job":"Tests","observed_at":"yesterday","pr_number":0}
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
        Assert.Equal(4, value.Total);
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

        public string PrState { get; init; } = "open";
        public bool PrLocked { get; init; }
        public string PrHead { get; init; } = "a";
        public int RunAttempt { get; init; } = 1;
        public string RunStatus { get; init; } = "completed";
        public string RunEvent { get; init; } = "pull_request";
        public JsonArray RunPullRequests { get; init; } =
            [new JsonObject { ["number"] = 42, ["base"] = new JsonObject { ["repo"] = new JsonObject { ["url"] = "https://api.github.com/repos/microsoft/aspire" } } }];
        public bool FailDispatch { get; init; }
        public JsonArray Comments { get; init; } = [];
        public List<string> Requests { get; } = [];
        public string? CommentBody { get; private set; }
        public string? DispatchBody { get; private set; }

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
                        ["event"] = RunEvent, ["pull_requests"] = RunPullRequests.DeepClone(),
                    }.ToJsonString());
                case ("GET", "/repos/microsoft/aspire/commits/A/pulls"):
                    return GitHubHttpMessageHandler.Json("[]");
                case ("POST", "/repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs"):
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
                case ("POST", "/repos/microsoft/aspire/actions/workflows/auto-rerun-transient-ci-failures.yml/dispatches"):
                    DispatchBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                    return new HttpResponseMessage(FailDispatch ? HttpStatusCode.Forbidden : HttpStatusCode.NoContent) { Content = new StringContent(FailDispatch ? "{}" : "") };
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
