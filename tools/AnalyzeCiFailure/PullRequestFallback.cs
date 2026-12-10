// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.TestTools;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Handles a failed pull-request run whose analysis did not publish, for example because collection was degraded
/// or the agent failed. Without it, enforce mode would leave the PR with neither a retry nor an explanation.
/// </summary>
internal static class PullRequestFallback
{
    internal static Task<int> RunAsync(string repository, GitHubApiClient api, CancellationToken ct)
        => RunAsync(repository, api, Environment.GetEnvironmentVariable, ct);

    internal static async Task<int> RunAsync(string repository, GitHubApiClient api, Func<string, string?> environment, CancellationToken ct)
    {
        if (environment("HAS_WORK") != "true" ||
            environment("RUN_SCOPE") != "pull-request" ||
            environment("PUBLICATION_RESULT") == "success")
        {
            Console.WriteLine("::notice::No pull-request fallback is needed.");
            return 0;
        }
        if (!PullRequestAnalysisMode.IsEnforced(environment(PullRequestAnalysisMode.EnvironmentVariable)))
        {
            Console.WriteLine("::notice::Shadow mode: the pull-request fallback does not retry or comment.");
            return 0;
        }
        if (!long.TryParse(environment("RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0 ||
            !int.TryParse(environment("RUN_ATTEMPT"), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt <= 0 ||
            environment("PR_NUMBERS") is not { } pr || !PullRequestEffects.PullRequestNumberRegex().IsMatch(pr))
        {
            Console.WriteLine("::notice::The failed run or its subject PR is unknown; skipping the pull-request fallback.");
            return 0;
        }

        var run = new PullRequestRun(
            repository,
            runId,
            attempt,
            $"https://github.com/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}",
            pr);
        try
        {
            var effects = new PullRequestEffects(new AnalysisGitHubClient(api, ct), new AnalysisDiagnostics());
            if (await effects.GetStaleReasonAsync(run) is { } stale)
            {
                Console.WriteLine($"::notice::Skipping the pull-request fallback for {run.RunUrl} attempt={run.AttemptText}: {Display(stale)}.");
                return 0;
            }
            ct.ThrowIfCancellationRequested();
            // Without a classification only one blind retry is safe: it recovers most transient failures, while a
            // deterministic failure would otherwise consume every retry without explanation.
            if (attempt == 1)
            {
                await effects.RerunFailedJobsAsync(run);
                await effects.UpsertCommentAsync(run, PrCommentRenderer.RenderAnalysisUnavailable(
                    run.RunUrl,
                    $"Retrying the failed jobs once (retry 1 of {PullRequestRetryPolicy.MaxAutomaticRetries.ToString(CultureInfo.InvariantCulture)}) in case the failure is transient."));
            }
            else
            {
                await effects.UpsertCommentAsync(run, PrCommentRenderer.RenderAnalysisUnavailable(
                    run.RunUrl,
                    "The CI was not retried automatically. Please review the failed jobs."));
            }
        }
        catch (Exception ex) when (ex is ValidationException or HttpRequestException)
        {
            // The completion check reports the missing publication; a fallback failure must not mask that result.
            Console.WriteLine($"::warning::Pull-request fallback failed for {run.RunUrl} attempt={run.AttemptText}: " +
                Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 500)));
        }
        return 0;
    }
}
