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
/// The check run is informational. Its conclusion is always <c>neutral</c>, so it never blocks a merge, and failing to
/// create it only produces a warning because the retry, comment, and history effects have already been applied.
/// https://docs.github.com/rest/checks/runs#create-a-check-run
/// </remarks>
internal static class AnalysisCheckRun
{
    internal const string Name = "CI failure analysis";

    /// <summary>Returns the analyzer's own workflow run URL, or <see langword="null"/> outside GitHub Actions.</summary>
    internal static string? GetAnalysisRunUrl(string repository)
    {
        // GITHUB_SERVER_URL is https://github.com on github.com and the GHES host otherwise; GITHUB_RUN_ID is numeric.
        // https://docs.github.com/actions/reference/workflows-and-actions/variables#default-environment-variables
        if (AnalysisCommandContext.GetEnvironmentVariable("GITHUB_SERVER_URL") is not { Length: > 0 } server ||
            !Uri.TryCreate(server, UriKind.Absolute, out var serverUri) || serverUri.Scheme != Uri.UriSchemeHttps ||
            AnalysisCommandContext.GetEnvironmentVariable("GITHUB_RUN_ID") is not { Length: > 0 } runId ||
            !long.TryParse(runId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        return $"{serverUri.GetLeftPart(UriPartial.Authority)}/{repository}/actions/runs/{runId}";
    }

    /// <summary>Formats the decision lines shared by the step summary and the check run summary.</summary>
    internal static string FormatDecision(ValidatedAnalysis analysis, string decision, IEnumerable<string> details)
    {
        var lines = new List<string>
        {
            $"- Verdict: `{EnumText(analysis.Report.Verdict!.Value)}`",
            $"- Attempt: {analysis.Bundle.Run.Attempt.ToString(CultureInfo.InvariantCulture)}",
            $"- Decision: {decision}",
        };
        lines.AddRange(details);
        if (analysis.Summary is { } summary)
        {
            lines.Add($"- Summary: {MarkdownFormatting.CodeSpan(summary)}");
        }

        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Creates a completed, neutral check run on the analyzed commit, and warns instead of failing on errors.</summary>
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
        var summary = decisionMarkdown + $"\nAnalyzed run: {run.Url} (attempt {run.Attempt.ToString(CultureInfo.InvariantCulture)})\n" +
            (analysisRunUrl is null ? "" : $"\nAnalysis run: {analysisRunUrl}\n");
        var body = new JsonObject
        {
            ["name"] = Name,
            ["head_sha"] = run.HeadSha,
            ["status"] = "completed",
            ["conclusion"] = "neutral",
            ["output"] = new JsonObject
            {
                ["title"] = $"{EnumText(analysis.Report.Verdict!.Value)}: {decision}",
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
