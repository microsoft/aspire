// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>The result of a main-branch retry decision.</summary>
/// <param name="Retried">Whether the failed jobs were rerun.</param>
/// <param name="Superseded">Whether a newer attempt of the run started, so that attempt's analysis owns the outcome.</param>
/// <param name="RecordCauses">Whether this attempt's causes should be recorded in history and cause issues now.</param>
/// <param name="Description">A description of the decision for the step summary.</param>
internal sealed record MainRetryOutcome(bool Retried, bool Superseded, bool RecordCauses, string Description);

/// <summary>Why retrying a main run attempt would be stale.</summary>
/// <param name="Reason">The stale reason.</param>
/// <param name="RecordCauses">
/// Whether the attempt still owns its outcome. Only a moved main branch leaves the failure with no later attempt to
/// record it; a newer attempt of the same run, or a run that isn't a CI push to main, doesn't record here.
/// </param>
internal sealed record MainStaleReason(StaleReason Reason, bool RecordCauses);

/// <summary>Retries a failed main-branch run after rechecking live GitHub state.</summary>
internal sealed class MainBranchEffects(AnalysisGitHubClient github, AnalysisDiagnostics diagnostics)
{
    internal const string Branch = "main";

    /// <summary>Reruns the failed jobs when <see cref="CiRetryPolicy"/> allows it and the run is not stale.</summary>
    internal async Task<MainRetryOutcome> RetryAsync(CollectedWorkflowRun run, AnalysisVerdict verdict, CancellationToken cancellationToken)
    {
        var decision = CiRetryPolicy.Decide(RunScope.Main, verdict, run.Attempt);
        diagnostics.Record("publication", "main-retry", new { verdict, attempt = run.Attempt, retry = decision.Retry, reason = decision.Reason });
        if (await GetStaleReasonAsync(run, checkRetryEligibility: decision.Retry) is { } stale)
        {
            var reason = stale.Reason;
            diagnostics.Receipt("main-retry", "skipped", new
            {
                reason = "stale",
                detail = reason.Description,
                superseded = reason.Superseded,
                recordCauses = stale.RecordCauses,
            });
            var action = decision.Retry ? "retry" : "publication";
            AnalysisCommandContext.Output.WriteLine($"::notice::Skipping {action} for {run.Url} attempt={run.Attempt}: {Display(reason.Description)}.");
            return new(false, reason.Superseded, stale.RecordCauses, $"{action} skipped: {reason.Description}");
        }
        if (!decision.Retry)
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Not retrying {run.Url} attempt={run.Attempt}: {Display(decision.Reason)}");
            return new(false, false, true, $"not retried: {decision.Reason}");
        }
        cancellationToken.ThrowIfCancellationRequested();
        await WorkflowRunEffects.RerunFailedJobsAsync(github, diagnostics, run.Repository, run.Id, run.Attempt, run.Url);
        return new(true, false, false, CiRetryPolicy.DescribeRetry(RunScope.Main, decision.RetryNumber, requested: true));
    }

    /// <summary>
    /// Detects superseded attempts before retry or publication, and checks retry eligibility only when a rerun is planned.
    /// </summary>
    /// <remarks>
    /// Main analyses are serialized, so a retry can start well after the run failed. Once main moves, the newer push
    /// starts its own CI run, which makes retrying the older commit redundant. Comparing the branch ref with the run's
    /// commit detects that without listing and paging recent workflow runs.
    /// </remarks>
    internal async Task<MainStaleReason?> GetStaleReasonAsync(CollectedWorkflowRun run, bool checkRetryEligibility)
    {
        var current = await WorkflowRunEffects.GetCurrentRunAsync(github, run.Repository, run.Id, run.Attempt, run.Url);
        if (current.Stale is { } stale && (stale.Superseded || checkRetryEligibility))
        {
            return new(stale, RecordCauses: false);
        }
        if (!checkRetryEligibility)
        {
            return null;
        }
        // Main and release/* pushes share this path; staleness compares against the run's own branch.
        var branch = Text(current.Json["head_branch"]);
        if (Text(current.Json["event"]) != "push" || !AspireCiWorkflowConventions.IsTrackedPushBranch(branch))
        {
            return new(new($"the run is not a push to {Branch} or a release branch", Superseded: false), RecordCauses: false);
        }
        string? branchHead;
        try
        {
            branchHead = Text(Field(Field(await github.GetAsync($"repos/{run.Repository}/git/ref/heads/{branch}"), "object"), "sha"));
        }
        catch (JsonException ex)
        {
            throw new ValidationException($"Unable to read the {branch} branch ref: {ex.Message}", ex);
        }
        if (branchHead is not { Length: > 0 })
        {
            throw new ValidationException($"GitHub returned an invalid {branch} branch ref.");
        }
        return string.Equals(branchHead, current.HeadSha, StringComparison.OrdinalIgnoreCase)
            ? null
            : new(new($"{branch} moved from {current.HeadSha} to {branchHead}", Superseded: false), RecordCauses: true);
    }
}
