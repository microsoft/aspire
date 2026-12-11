// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Handles a failed pull-request run that has no published analysis decision, for example because collection
/// failed or found incomplete evidence, the daily AI credit cap was reached, or publication failed. In enforce mode
/// the auto-rerun workflow stops retrying pull-request runs on its own, so without this fallback the PR would be
/// left with neither a retry nor an explanation.
/// </summary>
internal static class PullRequestFallback
{
    internal static Task<int> RunAsync(string repository, GitHubApiClient api, CancellationToken ct)
        => RunAsync(repository, api, Environment.GetEnvironmentVariable, ct);

    internal static async Task<int> RunAsync(string repository, GitHubApiClient api, Func<string, string?> environment, CancellationToken ct)
    {
        // The scope is empty when collection failed before identifying the run; the auto-rerun workflow
        // revalidates the run before retrying it.
        if (environment("RUN_SCOPE") is { Length: > 0 } scope && scope != "pull-request")
        {
            Console.WriteLine("::notice::The CI run is not a pull-request run; no pull-request fallback is needed.");
            return 0;
        }
        if (!PullRequestAnalysisMode.IsEnforced(environment(PullRequestAnalysisMode.EnvironmentVariable)))
        {
            Console.WriteLine("::notice::Shadow mode: the auto-rerun workflow still owns pull-request retries.");
            return 0;
        }
        if (!long.TryParse(environment("RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0 ||
            !int.TryParse(environment("RUN_ATTEMPT"), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt <= 0)
        {
            Console.WriteLine("::notice::The failed run is unknown; skipping the pull-request fallback.");
            return 0;
        }

        var runUrl = $"https://github.com/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}";
        var gitHub = new AnalysisGitHubClient(api, ct);
        var effects = new PullRequestEffects(gitHub, new AnalysisDiagnostics());
        var prNumber = environment("PR_NUMBERS") is { } pr && PullRequestEffects.PullRequestNumberRegex().IsMatch(pr) ? pr : null;
        if (prNumber is null)
        {
            // Collection can fail before it resolves the subject PR. Recover the PR from the live run so the fallback
            // can still revalidate the run and report once retries are exhausted.
            var (isPullRequestRun, recovered) = await RecoverPullRequestNumberAsync(gitHub, repository, runId, runUrl);
            if (!isPullRequestRun)
            {
                Console.WriteLine("::notice::The CI run is not a pull-request run; no pull-request fallback is needed.");
                return 0;
            }
            prNumber = recovered;
        }
        PullRequestRun? run = prNumber is not null ? new(repository, runId, attempt, runUrl, prNumber) : null;
        if (run is not null)
        {
            if (await effects.GetStaleReasonAsync(run) is { } stale)
            {
                Console.WriteLine($"::notice::Skipping the pull-request fallback for {runUrl} attempt={run.AttemptText}: {Display(stale)}.");
                return 0;
            }
            // Publication can fail after the analysis already retried or commented; that decision stands.
            if (await effects.HasCommentAsync(run))
            {
                Console.WriteLine($"::notice::The analysis decision for {runUrl} attempt={run.AttemptText} is already on PR #{run.PrNumber}.");
                return 0;
            }
        }
        ct.ThrowIfCancellationRequested();

        // Within the retry budget, fall back to the pattern-based retry policy that applies when no analysis runs.
        // Its cap matches MaxAutomaticRetries, so it never retries further than a validated analysis would.
        if (attempt <= PullRequestRetryPolicy.MaxAutomaticRetries)
        {
            var reference = environment("DEFAULT_BRANCH") is { Length: > 0 } branch
                ? branch
                : throw new ValidationException("DEFAULT_BRANCH is required to dispatch the auto-rerun workflow.");
            await effects.DispatchAutoRerunAsync(repository, runId, attempt, reference);
        }
        else if (run is not null)
        {
            await effects.UpsertCommentAsync(
                run,
                PrCommentRenderer.RenderAnalysisUnavailable(
                    runUrl,
                    run.Attempt,
                    "The CI was not retried automatically because the retry limit was reached. Please review the failed jobs."),
                AttemptOutcome.Unavailable);
        }
        else
        {
            Console.WriteLine($"::notice::The retry limit was reached for {runUrl} and its subject PR is unknown; nothing to report.");
        }
        return 0;
    }

    /// <summary>
    /// Reads the live run and resolves its subject pull request. Returns <c>IsPullRequestRun: false</c> only when the
    /// run is known not to be a pull-request run.
    /// </summary>
    private static async Task<(bool IsPullRequestRun, string? PrNumber)> RecoverPullRequestNumberAsync(
        AnalysisGitHubClient gitHub, string repository, long runId, string runUrl)
    {
        try
        {
            if (await gitHub.GetAsync($"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}") is not JsonObject liveRun)
            {
                throw new ValidationException($"GitHub returned invalid metadata for run {runUrl}");
            }
            if (Text(liveRun["event"]) is not ("pull_request" or "pull_request_target"))
            {
                return (false, null);
            }
            var association = await PullRequestAssociation.FindAsync(gitHub, repository, liveRun);
            if (association.Number is not { } number)
            {
                Console.WriteLine($"::notice::Unable to resolve the subject PR for {runUrl} ({association.Outcome}).");
                return (true, null);
            }
            return (true, number.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is ValidationException or JsonException)
        {
            // The auto-rerun workflow revalidates the run and its PR before retrying, so an unknown PR still allows
            // the dispatch within the retry budget.
            Console.WriteLine($"::warning::Unable to resolve the subject PR for {runUrl}: {Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 500))}");
            return (true, null);
        }
    }
}