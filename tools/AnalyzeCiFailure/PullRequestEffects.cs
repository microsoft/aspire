// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Identifies the failed pull-request run attempt that PR-directed effects act on.</summary>
internal sealed record PullRequestRun(string Repository, long RunId, int Attempt, string RunUrl, string PrNumber)
{
    internal string RunIdText => RunId.ToString(CultureInfo.InvariantCulture);
    internal string AttemptText => Attempt.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Performs pull-request retry and comment effects after rechecking live GitHub state. PR effects never write
/// cause history, so concurrent analyses of different PR runs cannot race on shared state.
/// </summary>
internal sealed partial class PullRequestEffects(AnalysisGitHubClient github, AnalysisDiagnostics diagnostics)
{
    internal const string CommentAuthor = "github-actions[bot]";

    /// <summary>The workflow that retries failed pull-request runs by pattern when no validated analysis decides.</summary>
    internal const string AutoRerunWorkflow = "auto-rerun-transient-ci-failures.yml";

    /// <summary>Identifies the one comment for a run attempt so republishing edits it instead of adding another.</summary>
    internal static string CommentMarker(PullRequestRun run) => $"<!-- analyze-ci-failure run:{run.RunIdText} attempt:{run.AttemptText} -->";

    /// <summary>
    /// Returns why effects for <paramref name="run"/> would be stale, or <see langword="null"/> when the PR is open,
    /// unlocked, still at the run's head commit, and the run attempt is the latest completed failed attempt.
    /// </summary>
    /// <remarks>
    /// A newer push, a manual or automatic rerun, or a closed PR all make a retry or report for this attempt
    /// misleading, so effects are skipped rather than failed.
    /// </remarks>
    internal async Task<string?> GetStaleReasonAsync(PullRequestRun run)
    {
        var pr = await GetObjectAsync($"repos/{run.Repository}/pulls/{run.PrNumber}", $"PR #{run.PrNumber}");
        if (Text(pr["state"]) is not { } state || pr["locked"] is not JsonValue locked || !locked.TryGetValue<bool>(out var isLocked) ||
            Text(Field(pr["head"], "sha")) is not { } prHead)
        {
            throw new ValidationException($"Unable to determine whether PR #{run.PrNumber} is actionable");
        }
        if (state != "open" || isLocked)
        {
            return $"PR #{run.PrNumber} is closed or locked";
        }
        var current = await GetObjectAsync($"repos/{run.Repository}/actions/runs/{run.RunIdText}", $"run {run.RunUrl}");
        if (!GitHubJson.TryReadId(current["id"], out var currentId) || currentId != run.RunId ||
            current["run_attempt"] is not JsonValue attemptValue || !attemptValue.TryGetValue<int>(out var currentAttempt) || currentAttempt <= 0 ||
            Text(current["head_sha"]) is not { } runHead)
        {
            throw new ValidationException($"Invalid current workflow run metadata for {run.RunUrl}.");
        }
        if (currentAttempt != run.Attempt)
        {
            return $"run attempt advanced from {run.AttemptText} to {currentAttempt.ToString(CultureInfo.InvariantCulture)}";
        }
        if (Text(current["status"]) != "completed" || Text(current["conclusion"]) != "failure")
        {
            return "the run attempt is no longer a completed failure";
        }
        if (!string.Equals(prHead, runHead, StringComparison.OrdinalIgnoreCase))
        {
            return $"PR #{run.PrNumber} has newer commits than the analyzed run";
        }
        return null;
    }

    internal async Task RerunFailedJobsAsync(PullRequestRun run)
    {
        try
        {
            await github.SendAsync(
                HttpMethod.Post,
                $"repos/{run.Repository}/actions/runs/{run.RunIdText}/rerun-failed-jobs",
                body: null,
                HttpStatusCode.Created);
        }
        catch (Exception error)
        {
            diagnostics.Receipt("pr-rerun", "unknown", new { url = run.RunUrl, attempt = run.Attempt, reason = error.Message });
            throw new ValidationException($"Unable to request rerun for {run.RunUrl} attempt={run.AttemptText}: " +
                Display(DiagnosticTextSanitizer.Sanitize(error.Message, limit: 500)), error);
        }
        diagnostics.Receipt("pr-rerun", "confirmed", new { url = run.RunUrl, attempt = run.Attempt });
        Console.WriteLine($"::notice::Requested rerun of failed jobs for {run.RunUrl} attempt={run.AttemptText}.");
    }

    /// <summary>
    /// Starts <see cref="AutoRerunWorkflow"/> for a run attempt through its manual dispatch. The expected attempt marks
    /// the dispatch as an automatic retry: that workflow keeps its own retry policy even in enforce mode, reruns only
    /// this attempt within the automatic attempt cap, requires the pull request to still point at the failed commit
    /// immediately before rerunning, and comments on the PR when it retries.
    /// </summary>
    internal async Task DispatchAutoRerunAsync(string repository, long runId, int attempt, string reference)
    {
        var runIdText = runId.ToString(CultureInfo.InvariantCulture);
        try
        {
            // https://docs.github.com/rest/actions/workflows#create-a-workflow-dispatch-event
            await github.SendAsync(
                HttpMethod.Post,
                $"repos/{repository}/actions/workflows/{AutoRerunWorkflow}/dispatches",
                new JsonObject
                {
                    ["ref"] = reference,
                    ["inputs"] = new JsonObject
                    {
                        ["run_id"] = runIdText,
                        ["expected_run_attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
                    },
                },
                HttpStatusCode.NoContent);
        }
        catch (Exception error)
        {
            diagnostics.Receipt("auto-rerun-dispatch", "unknown", new { run = runId, reason = error.Message });
            throw new ValidationException($"Unable to dispatch {AutoRerunWorkflow} for run {runIdText}: " +
                Display(DiagnosticTextSanitizer.Sanitize(error.Message, limit: 500)), error);
        }
        diagnostics.Receipt("auto-rerun-dispatch", "confirmed", new { run = runId });
        Console.WriteLine($"::notice::Dispatched {AutoRerunWorkflow} for run {runIdText}.");
    }

    /// <summary>Returns whether the run attempt already has its comment, which means a decision was already reported.</summary>
    internal async Task<bool> HasCommentAsync(PullRequestRun run)
        => await FindCommentIdAsync(run, CommentMarker(run)) is not null;

    /// <summary>Creates the run attempt's comment, or edits it when an earlier publication already created it.</summary>
    /// <param name="body">Comment content without the marker line.</param>
    internal async Task<string> UpsertCommentAsync(PullRequestRun run, string body)
    {
        var marker = CommentMarker(run);
        var text = marker + "\n" + body;
        var existing = await FindCommentIdAsync(run, marker);
        var action = existing is null ? "pr-comment-create" : "pr-comment-edit";
        JsonNode? response;
        try
        {
            response = existing is null
                ? await github.SendJsonAsync(HttpMethod.Post, $"repos/{run.Repository}/issues/{run.PrNumber}/comments", new JsonObject { ["body"] = text }, HttpStatusCode.Created)
                : await github.SendJsonAsync(HttpMethod.Patch, $"repos/{run.Repository}/issues/comments/{existing}", new JsonObject { ["body"] = text }, HttpStatusCode.OK);
        }
        catch (Exception error)
        {
            // A failed response cannot establish whether GitHub accepted the mutation.
            diagnostics.Receipt(action, "unknown", new { pr = run.PrNumber, reason = error.Message });
            throw;
        }
        // GitHub returns PR conversation comments under either the /pull/ or /issues/ route.
        var url = Text(Field(response, "html_url")) ?? "";
        if (!GitHubJson.TryReadId(Field(response, "id"), out var id) ||
            !Regex.IsMatch(url, "^" + Regex.Escape($"https://github.com/{run.Repository}/") + "(?:pull|issues)/" +
                Regex.Escape(run.PrNumber) + "#issuecomment-" + id.ToString(CultureInfo.InvariantCulture) + @"\z"))
        {
            diagnostics.Receipt(action, "unknown", new { pr = run.PrNumber, reason = "non-canonical comment URL" });
            throw new ValidationException("Comment publication did not return a canonical comment URL");
        }
        diagnostics.Receipt(action, "confirmed", new { url });
        return url;
    }

    private async Task<string?> FindCommentIdAsync(PullRequestRun run, string marker)
    {
        JsonArray comments;
        try
        {
            comments = await github.GetRowsAsync($"repos/{run.Repository}/issues/{run.PrNumber}/comments?per_page=100");
        }
        catch (Exception ex) when (ex is ValidationException or JsonException)
        {
            throw new ValidationException($"Failed to list existing analysis comments: {ex.Message}", ex);
        }
        var match = comments
            .Where(comment => Text(Field(Field(comment, "user"), "login")) == CommentAuthor &&
                (Text(Field(comment, "body")) ?? "").StartsWith(marker + "\n", StringComparison.Ordinal))
            .OrderBy(comment => GitHubJson.ReadRequiredId(Field(comment, "id")))
            .FirstOrDefault();
        return match is null ? null : GetValueText(Field(match, "id"));
    }

    private async Task<JsonObject> GetObjectAsync(string endpoint, string description)
    {
        try
        {
            return await github.GetAsync(endpoint) as JsonObject
                ?? throw new ValidationException($"GitHub returned invalid metadata for {description}");
        }
        catch (JsonException ex)
        {
            throw new ValidationException($"Unable to read {description}: {ex.Message}", ex);
        }
    }

    [GeneratedRegex(@"^[1-9][0-9]*\z")]
    internal static partial Regex PullRequestNumberRegex();
}
