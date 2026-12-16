// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Records the analysis outcome as a check run on the analyzed commit, so the verdict and retry decision are visible
/// from the commit and its pull request rather than only from the analyzer's own workflow run.
/// </summary>
/// <remarks>
/// The check run is informational. Its conclusion is always <c>success</c> because it reports that the analysis
/// completed, not whether CI passed; the analyzed CI run keeps its own failed checks. Failing to create it only
/// produces a warning because the retry, comment, and history effects have already been applied.
/// https://docs.github.com/rest/checks/runs#create-a-check-run
/// </remarks>
internal static class AnalysisCheckRun
{
    internal const string Name = "Analyze CI failure";

    /// <summary>
    /// Names the environment variable holding a GitHub App installation token with <c>checks: write</c>. GitHub
    /// assigns a check run to a check suite owned by the app that creates it. A run created with the workflow's
    /// <c>GITHUB_TOKEN</c> lands in whichever GitHub Actions suite GitHub picks for the commit, and GitHub links it to
    /// that suite's job instead of its <c>details_url</c>.
    /// https://github.com/orgs/community/discussions/24616
    /// </summary>
    internal const string TokenEnvironmentVariable = "CI_ANALYSIS_CHECKS_TOKEN";

    /// <summary>Returns the analyzer's own workflow run URL, or <see langword="null"/> outside GitHub Actions.</summary>
    internal static string? GetAnalysisRunUrl(string repository)
    {
        // The analyzer only runs on github.com, like every other URL it builds. GITHUB_RUN_ID is the numeric run ID.
        // https://docs.github.com/actions/reference/workflows-and-actions/variables#default-environment-variables
        if (AnalysisCommandContext.GetEnvironmentVariable("GITHUB_RUN_ID") is not { Length: > 0 } runId ||
            !long.TryParse(runId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        return $"https://github.com/{repository}/actions/runs/{runId}";
    }

    /// <summary>Describes a verdict for readers, using the same wording as the PR comment headings.</summary>
    internal static string DescribeVerdict(AnalysisVerdict verdict) => verdict switch
    {
        AnalysisVerdict.TransientInfrastructure => "Transient infrastructure failure",
        AnalysisVerdict.FlakyTest => "Test failures",
        AnalysisVerdict.CodeIssue => "Code issue",
        AnalysisVerdict.MainRepositoryBreakage => "Broken on main",
        AnalysisVerdict.Mixed => "Mixed failures",
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, null),
    };

    /// <summary>Creates a completed, successful check run on the analyzed commit, and warns instead of failing on errors.</summary>
    internal static async Task CreateAsync(
        AnalysisGitHubClient github,
        AnalysisDiagnostics diagnostics,
        ValidatedAnalysis analysis,
        string decision,
        string decisionMarkdown,
        CancellationToken cancellationToken)
    {
        var run = analysis.Bundle.Run;
        var analysisRunUrl = GetAnalysisRunUrl(run.Repository);
        var summary = decisionMarkdown + $"\nAnalyzed failed run: {run.Url} (attempt {run.Attempt.ToString(CultureInfo.InvariantCulture)})\n" +
            (analysisRunUrl is null ? "" : $"\nAnalysis run: {analysisRunUrl}\n");
        var body = new JsonObject
        {
            ["name"] = Name,
            ["head_sha"] = run.HeadSha,
            ["status"] = "completed",
            ["conclusion"] = "success",
            ["output"] = new JsonObject
            {
                ["title"] = $"{DescribeVerdict(analysis.Report.Verdict!.Value)}: {decision}",
                ["summary"] = summary,
            },
        };
        if (analysisRunUrl is not null)
        {
            body["details_url"] = analysisRunUrl;
        }

        try
        {
            await github.SendAsync(HttpMethod.Post, $"repos/{run.Repository}/check-runs", body, HttpStatusCode.Created);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            diagnostics.Receipt("check-run", "unknown", new { sha = run.HeadSha, reason = error.Message });
            AnalysisCommandContext.Output.WriteLine($"::warning::Unable to create the {Name} check run for {run.HeadSha}: " +
                Display(DiagnosticTextSanitizer.Sanitize(error.Message, limit: 500)));
            return;
        }
        diagnostics.Receipt("check-run", "confirmed", new { sha = run.HeadSha });
    }
}
