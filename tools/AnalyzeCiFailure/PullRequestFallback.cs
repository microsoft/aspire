// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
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
        var effects = new PullRequestEffects(new AnalysisGitHubClient(api, ct), new AnalysisDiagnostics());
        PullRequestRun? run = environment("PR_NUMBERS") is { } pr && PullRequestEffects.PullRequestNumberRegex().IsMatch(pr)
            ? new(repository, runId, attempt, runUrl, pr)
            : null;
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
            await effects.DispatchAutoRerunAsync(repository, runId, reference);
        }
        else if (run is not null)
        {
            await effects.UpsertCommentAsync(run, PrCommentRenderer.RenderAnalysisUnavailable(
                runUrl,
                "The CI was not retried automatically because the retry limit was reached. Please review the failed jobs."));
        }
        else
        {
            Console.WriteLine($"::notice::The retry limit was reached for {runUrl} and its subject PR is unknown; nothing to report.");
        }
        return 0;
    }
}