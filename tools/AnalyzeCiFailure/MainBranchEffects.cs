// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>The result of a main-branch retry decision.</summary>
/// <param name="Retried">Whether the failed jobs were rerun.</param>
/// <param name="Description">A description of the decision for the step summary.</param>
internal sealed record MainRetryOutcome(bool Retried, string Description);

/// <summary>Retries a failed main-branch run after rechecking live GitHub state.</summary>
internal sealed class MainBranchEffects(AnalysisGitHubClient github, AnalysisDiagnostics diagnostics)
{
    internal const string Branch = "main";

    /// <summary>Reruns the failed jobs when <see cref="CiRetryPolicy"/> allows it and the run is not stale.</summary>
    internal async Task<MainRetryOutcome> RetryAsync(CollectedWorkflowRun run, AnalysisVerdict verdict, CancellationToken cancellationToken)
    {
        var decision = CiRetryPolicy.Decide(RunScope.Main, verdict, run.Attempt);
        diagnostics.Record("publication", "main-retry", new { verdict, attempt = run.Attempt, retry = decision.Retry, reason = decision.Reason });
        if (!decision.Retry)
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Not retrying {run.Url} attempt={run.Attempt}: {Display(decision.Reason)}");
            return new(false, $"not retried: {decision.Reason}");
        }
        if (await GetStaleReasonAsync(run) is { } stale)
        {
            diagnostics.Receipt("main-retry", "skipped", new { reason = "stale", detail = stale });
            AnalysisCommandContext.Output.WriteLine($"::notice::Skipping retry for {run.Url} attempt={run.Attempt}: {Display(stale)}.");
            return new(false, $"retry skipped: {stale}");
        }
        cancellationToken.ThrowIfCancellationRequested();
        await WorkflowRunEffects.RerunFailedJobsAsync(github, diagnostics, run.Repository, run.Id, run.Attempt, run.Url);
        return new(true, $"retried failed jobs (retry {decision.RetryNumber.ToString(CultureInfo.InvariantCulture)} of " +
            $"{CiRetryPolicy.MaxMainRetries.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>
    /// Returns why retrying <paramref name="run"/> would be stale, or <see langword="null"/> when the run attempt is
    /// the latest completed failed CI attempt of a push to main and main still points at the run's commit.
    /// </summary>
    /// <remarks>
    /// Main analyses are serialized, so a retry can start well after the run failed. Once main moves, the newer push
    /// starts its own CI run, which makes retrying the older commit redundant. Comparing the branch ref with the run's
    /// commit detects that without listing and paging recent workflow runs.
    /// </remarks>
    internal async Task<string?> GetStaleReasonAsync(CollectedWorkflowRun run)
    {
        var current = await WorkflowRunEffects.GetCurrentRunAsync(github, run.Repository, run.Id, run.Attempt, run.Url);
        if (current.StaleReason is { } stale)
        {
            return stale;
        }
        if (Text(current.Json["event"]) != "push" || Text(current.Json["head_branch"]) != Branch)
        {
            return $"the run is not a push to {Branch}";
        }
        string? mainHead;
        try
        {
            mainHead = Text(Field(Field(await github.GetAsync($"repos/{run.Repository}/git/ref/heads/{Branch}"), "object"), "sha"));
        }
        catch (JsonException ex)
        {
            throw new ValidationException($"Unable to read the {Branch} branch ref: {ex.Message}", ex);
        }
        if (mainHead is not { Length: > 0 })
        {
            throw new ValidationException($"GitHub returned an invalid {Branch} branch ref.");
        }
        return string.Equals(mainHead, current.HeadSha, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{Branch} moved from {current.HeadSha} to {mainHead}";
    }
}
