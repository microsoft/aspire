// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Updates a pull-request run's analysis comment when a later attempt of the run passes, so the PR does not keep
/// showing a failure that a retry resolved.
/// </summary>
/// <remarks>
/// The auto-rerun workflow runs this for successful pull-request runs past their first attempt. Only runs that the
/// analysis already commented on are changed, and the live run is revalidated because the workflow event can be
/// replayed or the run can be rerun again before this runs.
/// </remarks>
internal static class PullRequestRetryPassed
{
    internal static Task<int> RunAsync(string repository, GitHubApiClient api, CancellationToken ct)
        => RunAsync(repository, api, AnalysisCommandContext.GetEnvironmentVariable, ct);

    internal static async Task<int> RunAsync(string repository, GitHubApiClient api, Func<string, string?> environment, CancellationToken ct)
    {
        if (!PullRequestAnalysisMode.IsEnforced(environment(PullRequestAnalysisMode.EnvironmentVariable)))
        {
            AnalysisCommandContext.Output.WriteLine("::notice::Shadow mode: the analysis does not comment on pull requests.");
            return 0;
        }
        if (!long.TryParse(environment("RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0 ||
            !int.TryParse(environment("RUN_ATTEMPT"), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt <= 1)
        {
            AnalysisCommandContext.Output.WriteLine("::notice::The run is unknown or was not retried; nothing to update.");
            return 0;
        }

        var runUrl = $"https://github.com/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}";
        var gitHub = new AnalysisGitHubClient(api, ct);
        JsonObject run;
        try
        {
            run = await gitHub.GetAsync($"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}") as JsonObject
                ?? throw new ValidationException($"GitHub returned invalid metadata for run {runUrl}");
        }
        catch (JsonException ex)
        {
            throw new ValidationException($"Unable to read run {runUrl}: {ex.Message}", ex);
        }
        if (!GitHubJson.TryReadId(run["id"], out var currentId) || currentId != runId ||
            run["run_attempt"] is not JsonValue attemptValue || !attemptValue.TryGetValue<int>(out var currentAttempt))
        {
            throw new ValidationException($"Invalid current workflow run metadata for {runUrl}.");
        }
        if (Text(run["event"]) is not ("pull_request" or "pull_request_target") || currentAttempt != attempt ||
            Text(run["status"]) != "completed" || Text(run["conclusion"]) != "success")
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Run {runUrl} attempt={attempt.ToString(CultureInfo.InvariantCulture)} is no longer the passing attempt of a pull-request run; nothing to update.");
            return 0;
        }
        var association = await PullRequestAssociation.FindAsync(gitHub, repository, run);
        if (association.Number is not { } number)
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Unable to resolve the subject PR for {runUrl} ({association.Outcome}); nothing to update.");
            return 0;
        }
        var prNumber = number.ToString(CultureInfo.InvariantCulture);
        ct.ThrowIfCancellationRequested();

        var effects = new PullRequestEffects(gitHub, new AnalysisDiagnostics());
        // A newer push doesn't matter here: the comment describes this run, and this run passed.
        if ((await effects.GetPullRequestStateAsync(repository, prNumber)).ClosedReason is { } closed)
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::{closed}; nothing to update.");
            return 0;
        }
        if (await effects.MarkRetryPassedAsync(repository, prNumber, runId, runUrl, attempt))
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::Marked the analysis comment for {runUrl} on PR #{prNumber} as passed at attempt {attempt.ToString(CultureInfo.InvariantCulture)}.");
        }
        else
        {
            AnalysisCommandContext.Output.WriteLine($"::notice::PR #{prNumber} has no analysis comment for {runUrl} that predates attempt {attempt.ToString(CultureInfo.InvariantCulture)}; nothing to update.");
        }
        return 0;
    }
}
