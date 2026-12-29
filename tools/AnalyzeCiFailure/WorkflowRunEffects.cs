// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Why acting on an analyzed run attempt would be stale.</summary>
/// <param name="Description">The stale reason.</param>
/// <param name="Superseded">
/// Whether a newer attempt of the same run started, such as a retry or a manual rerun. The newer attempt's analysis
/// records its own decision, so this attempt's analysis records nothing that would hide it.
/// </param>
internal sealed record StaleReason(string Description, bool Superseded);

/// <summary>The live state of an analyzed run attempt, and why acting on the attempt would be stale.</summary>
/// <param name="Stale">Why the attempt is no longer the latest completed failed CI attempt, or <see langword="null"/>.</param>
internal sealed record CurrentWorkflowRun(JsonObject Json, string HeadSha, StaleReason? Stale);

/// <summary>Run checks and effects shared by pull-request and main-branch retries.</summary>
internal static class WorkflowRunEffects
{
    /// <summary>
    /// Reads the live run and reports it stale when it belongs to another workflow, a later attempt started, or the
    /// attempt is no longer a completed failure.
    /// </summary>
    /// <remarks>
    /// The workflow path is checked because a manual dispatch can name any workflow's failed run, and only CI runs may
    /// be retried or reported.
    /// </remarks>
    internal static async Task<CurrentWorkflowRun> GetCurrentRunAsync(
        AnalysisGitHubClient github,
        string repository,
        long runId,
        int attempt,
        string runUrl)
    {
        JsonObject current;
        try
        {
            current = await github.GetAsync($"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}") as JsonObject
                ?? throw new ValidationException($"GitHub returned invalid metadata for run {runUrl}");
        }
        catch (JsonException ex)
        {
            throw new ValidationException($"Unable to read run {runUrl}: {ex.Message}", ex);
        }
        if (!GitHubJson.TryReadId(current["id"], out var currentId) || currentId != runId ||
            current["run_attempt"] is not JsonValue attemptValue || !attemptValue.TryGetValue<int>(out var currentAttempt) || currentAttempt <= 0 ||
            Text(current["head_sha"]) is not { Length: > 0 } headSha)
        {
            throw new ValidationException($"Invalid current workflow run metadata for {runUrl}.");
        }
        StaleReason? stale = null;
        if (Text(current["path"]) is var workflowPath && workflowPath != AspireCiWorkflowConventions.CiWorkflowPath)
        {
            stale = new($"the run belongs to workflow '{workflowPath}', not '{AspireCiWorkflowConventions.CiWorkflowPath}'", Superseded: false);
        }
        else if (currentAttempt != attempt)
        {
            stale = new(
                $"run attempt advanced from {attempt.ToString(CultureInfo.InvariantCulture)} to {currentAttempt.ToString(CultureInfo.InvariantCulture)}",
                Superseded: true);
        }
        else if (Text(current["status"]) != "completed" || Text(current["conclusion"]) != "failure")
        {
            stale = new("the run attempt is no longer a completed failure", Superseded: false);
        }
        return new(current, headSha, stale);
    }

    /// <summary>Requests a rerun of the run's failed jobs and records whether GitHub accepted it.</summary>
    internal static async Task RerunFailedJobsAsync(
        AnalysisGitHubClient github,
        AnalysisDiagnostics diagnostics,
        string repository,
        long runId,
        int attempt,
        string runUrl)
    {
        var attemptText = attempt.ToString(CultureInfo.InvariantCulture);
        try
        {
            await github.SendAsync(
                HttpMethod.Post,
                $"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}/rerun-failed-jobs",
                body: null,
                HttpStatusCode.Created);
        }
        catch (Exception error)
        {
            diagnostics.Receipt("rerun-failed-jobs", "unknown", new { url = runUrl, attempt, reason = error.Message });
            throw new ValidationException($"Unable to request rerun for {runUrl} attempt={attemptText}: " +
                Display(DiagnosticTextSanitizer.Sanitize(error.Message, limit: 500)), error);
        }
        diagnostics.Receipt("rerun-failed-jobs", "confirmed", new { url = runUrl, attempt });
        AnalysisCommandContext.Output.WriteLine($"::notice::Requested rerun of failed jobs for {runUrl} attempt={attemptText}.");
    }
}
