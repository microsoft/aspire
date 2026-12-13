// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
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

    /// <summary>
    /// Returns why effects for <paramref name="run"/> would be stale, or <see langword="null"/> when the PR is open,
    /// unlocked, still at the run's head commit, the run attempt is the latest completed failed attempt, and the
    /// commit has not already passed CI.
    /// </summary>
    /// <remarks>
    /// A newer push, a manual or automatic rerun, a closed PR, or a commit that already passed all make a retry or
    /// report for this attempt misleading, so effects are skipped rather than failed.
    /// </remarks>
    internal async Task<string?> GetStaleReasonAsync(PullRequestRun run)
    {
        var (closed, prHead) = await GetPullRequestStateAsync(run.Repository, run.PrNumber);
        if (closed is not null)
        {
            return closed;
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
        return await GetCommitPassedReasonAsync(github, run.Repository, current);
    }

    /// <summary>
    /// Returns why the commit of a failed pull-request run already passed CI, or <see langword="null"/> when no earlier
    /// attempt of the run and no other pull-request run of the same workflow passed at that commit.
    /// </summary>
    /// <remarks>
    /// A commit that passed once is proven good, so a later failure comes from a manual rerun of a passing commit. The
    /// person who reran it sees the result; analyzing, retrying, or reporting it would only replace the comment that
    /// records the passing retry.
    /// </remarks>
    internal static async Task<string?> GetCommitPassedReasonAsync(AnalysisGitHubClient github, string repository, JsonObject run)
    {
        if (!GitHubJson.TryReadId(run["id"], out var runId) ||
            run["run_attempt"] is not JsonValue attemptValue || !attemptValue.TryGetValue<int>(out var attempt) || attempt <= 0 ||
            Text(run["head_sha"]) is not { Length: > 0 } headSha ||
            !GitHubJson.TryReadId(run["workflow_id"], out var workflowId))
        {
            throw new ValidationException("Invalid workflow run metadata for the passed-commit check.");
        }
        var runIdText = runId.ToString(CultureInfo.InvariantCulture);
        for (var earlier = 1; earlier < attempt; earlier++)
        {
            var earlierText = earlier.ToString(CultureInfo.InvariantCulture);
            if (Text(Field(await github.GetAsync($"repos/{repository}/actions/runs/{runIdText}/attempts/{earlierText}"), "conclusion")) == "success")
            {
                return $"commit {headSha} already passed CI in attempt {earlierText} of run {runIdText}";
            }
        }
        // The list reports each run's latest attempt. Earlier attempts of the analyzed run are checked above.
        // https://docs.github.com/rest/actions/workflow-runs#list-workflow-runs-for-a-workflow
        var runs = await github.GetAsync(
            $"repos/{repository}/actions/workflows/{workflowId.ToString(CultureInfo.InvariantCulture)}/runs" +
            $"?head_sha={Uri.EscapeDataString(headSha)}&event=pull_request&status=success&per_page=100");
        if (Field(runs, "workflow_runs") is not JsonArray rows)
        {
            throw new ValidationException($"Invalid workflow runs for commit {headSha}.");
        }
        foreach (var row in rows)
        {
            if (string.Equals(Text(Field(row, "head_sha")), headSha, StringComparison.OrdinalIgnoreCase) &&
                Text(Field(row, "conclusion")) == "success" &&
                GitHubJson.TryReadId(Field(row, "id"), out var passedId) && passedId != runId)
            {
                return $"commit {headSha} already passed CI in run {passedId.ToString(CultureInfo.InvariantCulture)}";
            }
        }
        return null;
    }

    /// <summary>
    /// Returns why the PR cannot take comments (closed or locked), or <see langword="null"/>, and the PR's head commit.
    /// </summary>
    internal async Task<(string? ClosedReason, string Head)> GetPullRequestStateAsync(string repository, string prNumber)
    {
        var pr = await GetObjectAsync($"repos/{repository}/pulls/{prNumber}", $"PR #{prNumber}");
        if (Text(pr["state"]) is not { } state || pr["locked"] is not JsonValue locked || !locked.TryGetValue<bool>(out var isLocked) ||
            Text(Field(pr["head"], "sha")) is not { } head)
        {
            throw new ValidationException($"Unable to determine whether PR #{prNumber} is actionable");
        }
        return (state != "open" || isLocked ? $"PR #{prNumber} is closed or locked" : null, head);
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

    /// <summary>Returns whether the run attempt is already in the run's comment, which means a decision was already reported.</summary>
    internal async Task<bool> HasCommentAsync(PullRequestRun run)
        => await FindCommentAsync(run.Repository, run.PrNumber, run.RunId) is { } comment &&
            PullRequestComment.Parse(run.RunId, comment.Body).History.Any(record => record.Attempt == run.Attempt);

    /// <summary>
    /// Shows <paramref name="body"/> as the latest report in the run's comment and records the attempt in its history.
    /// Creates the comment for the run's first reported attempt and edits it for later attempts and republication.
    /// </summary>
    /// <param name="body">The rendered report, without the marker and history lines.</param>
    internal async Task<string> UpsertCommentAsync(PullRequestRun run, string body, AttemptOutcome outcome, AnalysisVerdict? verdict = null)
        => (await UpsertCommentAsync(
            run.Repository,
            run.PrNumber,
            run.RunId,
            run.RunUrl,
            history => (PullRequestComment.With(history, new AttemptRecord(run.Attempt, outcome, verdict)), body),
            createIfMissing: true))!;

    /// <summary>
    /// Marks the run's comment when a retried attempt passed, keeping the earlier report below a "Retry Passed" heading.
    /// Returns <see langword="false"/> without changes when the run has no comment, the comment already covers the
    /// attempt, or an earlier attempt already passed. A rerun of a passing run keeps the first passing retry.
    /// </summary>
    internal async Task<bool> MarkRetryPassedAsync(string repository, string prNumber, long runId, string runUrl, int attempt)
    {
        var url = await UpsertCommentAsync(
            repository,
            prNumber,
            runId,
            runUrl,
            history => history.Length == 0 || history[^1].Attempt >= attempt || history.Any(record => record.Outcome == AttemptOutcome.Passed)
                ? null
                : (PullRequestComment.With(history, new AttemptRecord(attempt, AttemptOutcome.Passed)), null),
            createIfMissing: false);
        return url is not null;
    }

    /// <param name="update">
    /// Returns the new history and body for the comment's current history, a <see langword="null"/> body to keep the
    /// current body under a "Retry Passed" heading, or <see langword="null"/> to leave the comment unchanged.
    /// </param>
    private async Task<string?> UpsertCommentAsync(
        string repository,
        string prNumber,
        long runId,
        string runUrl,
        Func<ImmutableArray<AttemptRecord>, (ImmutableArray<AttemptRecord> History, string? Body)?> update,
        bool createIfMissing)
    {
        var existing = await FindCommentAsync(repository, prNumber, runId);
        if (existing is null && !createIfMissing)
        {
            return null;
        }
        var (history, currentBody) = existing is null ? ([], null) : PullRequestComment.Parse(runId, existing.Value.Body);
        if (update(history) is not { } next)
        {
            return null;
        }
        string body;
        if (next.Body is { } replacement)
        {
            body = replacement;
        }
        else if (currentBody is not null)
        {
            body = PullRequestComment.MarkPassed(currentBody, runUrl, next.History[^1].Attempt);
        }
        else
        {
            // A comment without the composed layout has no report to keep.
            return null;
        }
        var text = PullRequestComment.Compose(runId, runUrl, next.History, body);
        var action = existing is null ? "pr-comment-create" : "pr-comment-edit";
        JsonNode? response;
        try
        {
            response = existing is null
                ? await github.SendJsonAsync(HttpMethod.Post, $"repos/{repository}/issues/{prNumber}/comments", new JsonObject { ["body"] = text }, HttpStatusCode.Created)
                : await github.SendJsonAsync(HttpMethod.Patch, $"repos/{repository}/issues/comments/{existing.Value.Id}", new JsonObject { ["body"] = text }, HttpStatusCode.OK);
        }
        catch (Exception error)
        {
            // A failed response cannot establish whether GitHub accepted the mutation.
            diagnostics.Receipt(action, "unknown", new { pr = prNumber, reason = error.Message });
            throw;
        }
        // GitHub returns PR conversation comments under either the /pull/ or /issues/ route.
        var url = Text(Field(response, "html_url")) ?? "";
        if (!GitHubJson.TryReadId(Field(response, "id"), out var id) ||
            !Regex.IsMatch(url, "^" + Regex.Escape($"https://github.com/{repository}/") + "(?:pull|issues)/" +
                Regex.Escape(prNumber) + "#issuecomment-" + id.ToString(CultureInfo.InvariantCulture) + @"\z"))
        {
            diagnostics.Receipt(action, "unknown", new { pr = prNumber, reason = "non-canonical comment URL" });
            throw new ValidationException("Comment publication did not return a canonical comment URL");
        }
        diagnostics.Receipt(action, "confirmed", new { url });
        return url;
    }

    /// <summary>Finds the oldest comment for the run written by <see cref="CommentAuthor"/>.</summary>
    private async Task<(string Id, string Body)?> FindCommentAsync(string repository, string prNumber, long runId)
    {
        JsonArray comments;
        try
        {
            comments = await github.GetRowsAsync($"repos/{repository}/issues/{prNumber}/comments?per_page=100");
        }
        catch (Exception ex) when (ex is ValidationException or JsonException)
        {
            throw new ValidationException($"Failed to list existing analysis comments: {ex.Message}", ex);
        }
        var marker = PullRequestComment.Marker(runId) + "\n";
        var match = comments
            .Where(comment => Text(Field(Field(comment, "user"), "login")) == CommentAuthor &&
                (Text(Field(comment, "body")) ?? "").ReplaceLineEndings("\n").StartsWith(marker, StringComparison.Ordinal))
            .OrderBy(comment => GitHubJson.ReadRequiredId(Field(comment, "id")))
            .FirstOrDefault();
        return match is null ? null : (GetValueText(Field(match, "id"))!, Text(Field(match, "body"))!);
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
