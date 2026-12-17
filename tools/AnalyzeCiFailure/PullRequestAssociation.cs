// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>The result of resolving the pull request that a CI run was triggered for.</summary>
/// <param name="Number">The single associated pull request, or <see langword="null"/> when none or several match.</param>
/// <param name="Outcome">One of <c>resolved</c>, <c>ambiguous</c>, <c>head-sha-mismatch</c>, or <c>no-match</c>.</param>
/// <param name="Method">The lookup that produced the outcome: <c>run-metadata</c>, <c>commit</c>, or <c>head-branch</c>.</param>
internal sealed record PullRequestAssociation(long? Number, string Outcome, string Method)
{
    /// <summary>
    /// Resolves the single pull request in <paramref name="repository"/> for a pull-request run from the run's own
    /// metadata, then the pull requests associated with its head commit, then pull requests from its head branch
    /// at that commit.
    /// </summary>
    /// <remarks>
    /// The run's <c>pull_requests</c> list is empty for runs from forks, so the later lookups recover those PRs.
    /// Several candidates are reported as ambiguous rather than guessed.
    /// </remarks>
    internal static async Task<PullRequestAssociation> FindAsync(AnalysisGitHubClient gitHub, string repository, JsonObject run)
    {
        static (long? Number, bool Ambiguous) SelectSinglePullRequestNumber(IEnumerable<JsonNode?> candidates)
        {
            var numbers = candidates.OfType<JsonValue>()
                .Select(GitHubJson.ReadRequiredId).Distinct().ToArray();
            return (numbers.Length == 1 ? numbers[0] : null, numbers.Length > 1);
        }
        var (number, ambiguous) = SelectSinglePullRequestNumber((run["pull_requests"] as JsonArray ?? []).Where(pullRequest =>
            Text(Field(Field(Field(pullRequest, "base"), "repo"), "url")) == $"https://api.github.com/repos/{repository}")
            .Select(pullRequest => Field(pullRequest, "number")));
        var method = "run-metadata";
        var mismatchedHead = false;
        var headSha = Text(run["head_sha"]) ?? "";
        if (number is null && !ambiguous && headSha.Length > 0)
        {
            method = "commit";
            var associatedPullRequests = await gitHub.GetRowsAsync($"repos/{repository}/commits/{headSha}/pulls?per_page=100");
            (number, ambiguous) = SelectSinglePullRequestNumber(associatedPullRequests.Where(pullRequest => Text(Field(Field(Field(pullRequest, "base"), "repo"), "full_name")) == repository)
                .Select(pullRequest => Field(pullRequest, "number")));
        }
        var headOwner = Text(Field(Field(run["head_repository"], "owner"), "login")) ?? "";
        var headBranch = Text(run["head_branch"]) ?? "";
        if (number is null && !ambiguous && headSha.Length > 0 && headOwner.Length > 0 && headBranch.Length > 0)
        {
            method = "head-branch";
            var associatedPullRequests = await gitHub.GetRowsAsync(
                $"repos/{repository}/pulls?state=all&per_page=100&head={Uri.EscapeDataString($"{headOwner}:{headBranch}")}");
            mismatchedHead = associatedPullRequests.Count > 0 && !associatedPullRequests.Any(pullRequest => Text(Field(Field(pullRequest, "head"), "sha")) == headSha);
            (number, ambiguous) = SelectSinglePullRequestNumber(associatedPullRequests.Where(pullRequest => Text(Field(Field(pullRequest, "head"), "sha")) == headSha).Select(pullRequest => Field(pullRequest, "number")));
        }
        if (ambiguous)
        {
            return new(null, "ambiguous", method);
        }
        return new(number, number is not null ? "resolved" : mismatchedHead ? "head-sha-mismatch" : "no-match", method);
    }
}
