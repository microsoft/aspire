// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace AnalyzeCiFailure;

/// <summary>Reads fresh cause destinations, PR actionability and existing analysis comments before publication effects.</summary>
internal sealed class AnalysisPublicationQueries(AnalysisGitHubClient github)
{
    internal const int MaximumIssueTitleLength = 256;
    private static readonly TimeSpan s_issueTitleLookupTimeout = TimeSpan.FromSeconds(2);

    internal static async Task<ImmutableDictionary<string, TrackedCauseDetails>> WithCauseIssueTitlesAsync(
        GitHubApiClient githubApi,
        string repository,
        ImmutableDictionary<string, TrackedCauseDetails> trackedCauses,
        IEnumerable<CauseIssueReference> listedIssues,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(s_issueTitleLookupTimeout);
        var titleClient = new AnalysisGitHubClient(githubApi, deadline.Token);
        var titles = await Task.WhenAll(listedIssues.Select(async reference =>
        {
            var number = reference.Number;
            try
            {
                var issue = await titleClient.GetAsync($"repos/{repository}/issues/{number}");
                if (CiFailureJson.GetValueText(CiFailureJson.Field(issue, "number")) == number &&
                    CiFailureJson.Field(issue, "pull_request") is null &&
                    CiFailureJson.Text(CiFailureJson.Field(issue, "title")) is { } rawTitle &&
                    DiagnosticTextSanitizer.SanitizeRunMetadata(rawTitle, MaximumIssueTitleLength).Trim() is { Length: > 0 } title)
                {
                    return (reference.Url, Title: title);
                }
                AnalysisCommandContext.Output.WriteLine($"::warning::GitHub did not return a usable title for cause issue #{number}.");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                AnalysisCommandContext.Output.WriteLine($"::warning::Timed out reading the title for cause issue #{number}.");
            }
            catch (Exception ex) when (ex is ValidationException or JsonException)
            {
                AnalysisCommandContext.Output.WriteLine($"::warning::Unable to read the title for cause issue #{number}: {CiFailureJson.Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 300))}");
            }
            return (reference.Url, Title: (string?)null);
        }));

        cancellationToken.ThrowIfCancellationRequested();
        if (titles.Length == 0)
        {
            return trackedCauses;
        }
        var titlesByUrl = titles.ToDictionary(item => item.Url, item => item.Title, StringComparer.Ordinal);
        return trackedCauses.ToImmutableDictionary(
            entry => entry.Key,
            entry => entry.Value.Issue is { } issue && titlesByUrl.GetValueOrDefault(issue.Url) is { } title
                ? entry.Value with { Issue = issue with { Title = title } }
                : entry.Value,
            StringComparer.Ordinal);
    }

    internal async Task<(JsonArray Open, JsonArray Closed)> GetCauseIssuesAsync(string repository)
    {
        async Task<JsonArray> State(string state)
        {
            try
            {
                var issues = await github.GetRowsAsync($"repos/{repository}/issues?state={state}&labels=ci-failure-cause&per_page=100");
                return new JsonArray(issues.Where(issue => CiFailureJson.Field(issue, "pull_request") is null)
                    .Select(issue => issue?.DeepClone()).ToArray());
            }
            catch (Exception ex) when (ex is ValidationException or System.Text.Json.JsonException)
            {
                throw new ValidationException($"Failed to load {state} cause issues: {ex.Message}");
            }
        }
        var open = await State("open");
        var closed = await State("closed");

        return (open, closed);
    }

    internal async Task<bool> IsPullRequestOpenAndUnlockedAsync(string repository, string pr)
    {
        JsonNode? response;
        try
        {
            response = await github.GetAsync($"repos/{repository}/pulls/{pr}");
        }
        catch (Exception ex) when (ex is ValidationException or System.Text.Json.JsonException)
        {
            throw new ValidationException($"Unable to determine whether PR #{pr} is actionable: {ex.Message}");
        }
        if (!(response is JsonObject && CiFailureJson.Text(response["state"]) is not null &&
            response["locked"] is JsonValue locked && locked.TryGetValue<bool>(out _)))
        {
            throw new ValidationException($"Unable to determine whether PR #{pr} is actionable");
        }

        return CiFailureJson.Text(response!["state"]) == "open" && CiFailureJson.IsFalse(response["locked"]);
    }

    internal async Task<string> FindAnalysisCommentIdAsync(string repository, string pr)
    {
        JsonArray comments;
        try
        {
            comments = await github.GetRowsAsync($"repos/{repository}/issues/{pr}/comments?per_page=100");
        }
        catch (Exception ex) when (ex is ValidationException or System.Text.Json.JsonException)
        {
            throw new ValidationException($"Failed to list existing analysis comments: {ex.Message}");
        }
        var match = comments.Where(comment => CiFailureJson.Text(CiFailureJson.Field(CiFailureJson.Field(comment, "user"), "login")) == "github-actions[bot]" &&
            (CiFailureJson.Text(CiFailureJson.Field(comment, "body")) ?? "").StartsWith("<!-- analyze-ci-failure -->\n", StringComparison.Ordinal))
            .OrderBy(comment => GitHubJson.ReadRequiredId(CiFailureJson.Field(comment, "id")))
            .FirstOrDefault();

        return match is null ? "" : CiFailureJson.GetValueText(CiFailureJson.Field(match, "id"));
    }
}
