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
/// failed or found incomplete evidence, the daily AI credit cap was reached, or publication failed. The analysis is
/// the only automatic retry for pull-request runs, so without this fallback the PR would be left with neither a retry
/// nor an explanation.
/// </summary>
/// <remarks>
/// Within <see cref="CiRetryPolicy.MaxPullRequestRetries"/> the failed jobs are retried without a verdict,
/// because an unanalyzed failure is more often transient than not and a retry is cheap. After that the run's comment
/// explains that the failure needs review.
/// </remarks>
internal static class PullRequestFallback
{
    internal static Task<int> RunAsync(string repository, GitHubApiClient api, CancellationToken ct)
        => RunAsync(repository, api, AnalysisCommandContext.GetEnvironmentVariable, ct);

    internal static async Task<int> RunAsync(string repository, GitHubApiClient api, Func<string, string?> environment, CancellationToken ct)
    {
        // The scope is empty when collection failed before identifying the run; the live run is checked below.
        if (environment("RUN_SCOPE") is { Length: > 0 } scope && scope != "pull-request")
        {
            AnalysisCommandContext.Output.WriteLine("::notice::The CI run is not a pull-request run; no pull-request fallback is needed.");
            return 0;
        }
        if (!PullRequestAnalysisMode.IsEnforced(environment(PullRequestAnalysisMode.EnvironmentVariable)))
        {
            AnalysisCommandContext.Output.WriteLine("::notice::Shadow mode: pull-request runs are not retried or commented on.");
            return 0;
        }
        if (!long.TryParse(environment("RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0 ||
            !int.TryParse(environment("RUN_ATTEMPT"), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt <= 0)
        {
            AnalysisCommandContext.Output.WriteLine("::notice::The failed run is unknown; skipping the pull-request fallback.");
            return 0;
        }

        var runUrl = $"https://github.com/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}";
        var gitHub = new AnalysisGitHubClient(api, ct);
        var effects = new PullRequestEffects(gitHub, new AnalysisDiagnostics());
        var prNumber = environment("PR_NUMBERS") is { } pr && PullRequestEffects.PullRequestNumberRegex().IsMatch(pr) ? pr : null;
        if (prNumber is null)
        {
            // Collection can fail before it resolves the subject PR. Recover the PR from the live run so the fallback
            // can still revalidate the run against the PR before retrying or reporting it.
            var (isPullRequestRun, recovered) = await RecoverPullRequestNumberAsync(gitHub, repository, runId, runUrl);
            if (!isPullRequestRun)
            {
                AnalysisCommandContext.Output.WriteLine("::notice::The CI run is not a pull-request run; no pull-request fallback is needed.");
                return 0;
            }
            if (recovered is null)
            {
                // Without the PR the fallback cannot check that the run is still the PR's latest failure.
                AnalysisCommandContext.Output.WriteLine($"::notice::The subject PR of {runUrl} is unknown; not retrying or reporting the run.");
                return 0;
            }
            prNumber = recovered;
        }
        var run = new PullRequestRun(repository, runId, attempt, runUrl, prNumber);
        // Publication can fail after the analysis already retried or commented; that decision stands.
        if (await effects.HasCommentAsync(run))
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::The analysis decision for {runUrl} attempt={run.AttemptText} is already on PR #{run.PrNumber}.");
            return 0;
        }
        // Check staleness last, immediately before the rerun. Rerunning an older commit after a push would cancel the
        // newer CI run, because pull-request CI runs share a concurrency group that cancels in-progress runs.
        if (await effects.GetStaleReasonAsync(run) is { } stale)
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Skipping the pull-request fallback for {runUrl} attempt={run.AttemptText}: {Display(stale.Description)}.");
            return 0;
        }
        ct.ThrowIfCancellationRequested();

        if (attempt <= CiRetryPolicy.MaxPullRequestRetries)
        {
            // Rerun before commenting so a "retrying" comment is only posted once GitHub accepted the rerun.
            await effects.RerunFailedJobsAsync(run);
            await effects.UpsertCommentAsync(
                run,
                PrCommentRenderer.RenderAnalysisUnavailable(
                    $"The failed jobs were retried automatically (retry {run.AttemptText} of " +
                    $"{CiRetryPolicy.MaxPullRequestRetries.ToString(CultureInfo.InvariantCulture)})."),
                AttemptOutcome.Retried);
        }
        else
        {
            await effects.UpsertCommentAsync(
                run,
                PrCommentRenderer.RenderAnalysisUnavailable(
                    "The CI was not retried automatically because the retry limit was reached. Please review the failed jobs."),
                AttemptOutcome.Unavailable);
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
                AnalysisCommandContext.Output.WriteLine($"::notice::Unable to resolve the subject PR for {runUrl} ({association.Outcome}).");
                return (true, null);
            }
            return (true, number.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is ValidationException or JsonException)
        {
            AnalysisCommandContext.Output.WriteLine($"::warning::Unable to resolve the subject PR for {runUrl}: {Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 500))}");
            return (true, null);
        }
    }
}