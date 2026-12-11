// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Carries publication-time report details that are not part of the validated analysis record.</summary>
internal sealed record PrCommentDetails
{
    internal string? Summary { get; init; }
    internal IReadOnlyDictionary<long, string> ErrorExcerpts { get; init; } = ImmutableDictionary<long, string>.Empty;
    internal IReadOnlyDictionary<string, string> CauseIssueUrls { get; init; } = ImmutableDictionary<string, string>.Empty;
    /// <summary>Single-line explanation of why the build was not retried automatically.</summary>
    internal string Outcome { get; init; } = "";

    internal static PrCommentDetails From(ValidatedAnalysis analysis, string outcome) => new()
    {
        Summary = analysis.Summary,
        ErrorExcerpts = analysis.ErrorExcerpts,
        CauseIssueUrls = analysis.CauseIssueUrls,
        Outcome = outcome,
    };
}

/// <summary>Renders validated failure decisions as pull-request retry and final-report comments.</summary>
/// <remarks>
/// Rendered bodies exclude the per-attempt marker line, which <see cref="PullRequestEffects"/> prepends. Agent-authored
/// text (summaries and reasons) is placed in code spans so it cannot add links or mention users.
/// </remarks>
internal static class PrCommentRenderer
{
    // Leaves room for the marker line prepended by PullRequestEffects.
    private const int MaximumBodyBytes = ValidationRules.MaximumCommentBytes - 100;
    private const int MaximumRetryTests = 20;
    // Longest issue URL for the longest permitted owner/repository names and a maximum issue number.
    private static readonly string StandInCauseIssueUrl = $"https://github.com/{new string('o', 39)}/{new string('r', 100)}/issues/{int.MaxValue}";

    /// <summary>Detail tiers tried in order until the final report fits the comment budget.</summary>
    private enum DetailLevel
    {
        Full,
        ErrorsOnly,
        /// <summary>One line per job, test, and tracked cause, omitting trailing entries that do not fit the budget.</summary>
        Minimal,
    }

    /// <summary>Renders the smallest final report. Validation requires it to fit so publication always has a report to post.</summary>
    /// <remarks>
    /// Validation runs before tracking-issue links are resolved, so every cause is treated as linked. Causes can be
    /// shed to a single "… and N more" line, so the stand-in link only affects reports that fit with every cause listed.
    /// </remarks>
    internal static string RenderMinimalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl)
        => RenderReport(analysis, Sanitize(collectedJobs), runUrl, new PrCommentDetails
        {
            CauseIssueUrls = analysis.Causes.Distinct(StringComparer.Ordinal).ToImmutableDictionary(cause => cause, _ => StandInCauseIssueUrl, StringComparer.Ordinal),
        }, DetailLevel.Minimal);

    /// <summary>Renders the most detailed final report that fits the comment budget.</summary>
    internal static string RenderFinalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, PrCommentDetails details)
    {
        var jobs = Sanitize(collectedJobs);
        var body = "";
        foreach (var level in Enum.GetValues<DetailLevel>())
        {
            body = RenderReport(analysis, jobs, runUrl, details, level);
            if (Fits(body))
            {
                break;
            }
        }
        return body;
    }

    /// <summary>Renders the retry comment, omitting trailing jobs and tests that do not fit the comment budget.</summary>
    internal static string RenderRetry(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, string? summary, int retryNumber)
    {
        var jobs = Sanitize(collectedJobs);
        var jobLines = RenderJobs(analysis, jobs, new PrCommentDetails(), DetailLevel.Minimal);
        var testLines = analysis.Tests.Select(test => RenderTest(test, jobs, DetailLevel.Minimal, includeReason: false)).ToArray();
        var description = summary is { } text
            ? "**Summary**: " + MarkdownFormatting.CodeSpan(text)
            : analysis.Verdict == AnalysisVerdict.FlakyTest
                ? "The failures appear to be caused by flaky tests."
                : "The failures appear to be caused by transient infrastructure issues.";
        // Tests are shed before jobs because each failed test belongs to a failed job that remains listed.
        return FitLists([Math.Min(testLines.Length, MaximumRetryTests), jobLines.Length], counts => MarkdownTemplate.Render(
            "CommentRetry",
            ("RETRY_NUMBER", retryNumber.ToString(CultureInfo.InvariantCulture)),
            ("MAX_RETRIES", PullRequestRetryPolicy.MaxAutomaticRetries.ToString(CultureInfo.InvariantCulture)),
            ("SUMMARY", description),
            ("FAILED_JOBS", RenderList(jobLines, counts[1])),
            ("TEST_SECTION", testLines.Length == 0 ? "" : "\n\n**Failed tests:**\n" + RenderList(testLines, counts[0])),
            ("RUN_URL", runUrl)) + "\n");
    }

    internal static string RenderAnalysisUnavailable(string runUrl, string outcome)
        => MarkdownTemplate.Render("CommentAnalysisUnavailable", ("OUTCOME", outcome), ("RUN_URL", runUrl)) + "\n";

    private static string RenderReport(AnalysisReport analysis, WorkflowJob[] jobs, string runUrl, PrCommentDetails details, DetailLevel level)
    {
        var jobLines = RenderJobs(analysis, jobs, details, level);
        var testLines = analysis.Tests.Select(test => RenderTest(test, jobs, level, includeReason: true)).ToArray();
        var causes = analysis.Causes.Where(details.CauseIssueUrls.ContainsKey)
            .Select(cause => $"- [{MarkdownFormatting.CodeSpan(cause)}]({details.CauseIssueUrls[cause]})")
            .ToArray();
        var template = analysis.Verdict switch
        {
            AnalysisVerdict.TransientInfrastructure => "CommentTransientInfrastructure",
            AnalysisVerdict.FlakyTest => "CommentFlakyTests",
            AnalysisVerdict.CodeIssue => "CommentCodeIssue",
            _ => "CommentMixedFailures",
        };
        // Counts are ordered by shedding priority: tests, then tracked causes, then jobs. Each failed test belongs to a
        // failed job that remains listed, and tracked causes link out to issues while jobs explain this run's failure.
        // The trailing newline preserves the final blank line in the published comment contract.
        string Render(int[] counts) => MarkdownTemplate.Render(
            template,
            ("SUMMARY_SECTION", details.Summary is { } summary ? "\n\n**Summary**: " + MarkdownFormatting.CodeSpan(summary) : ""),
            ("FAILED_JOBS", RenderList(jobLines, counts[2])),
            ("TEST_SECTION", testLines.Length == 0 ? "" : "\n\n**Failed tests:**\n" + RenderList(testLines, counts[0])),
            ("CAUSE_SECTION", causes.Length == 0 ? "" : "\n\n**Tracked causes:**\n" + RenderList(causes, counts[1])),
            ("OUTCOME", details.Outcome),
            ("RUN_URL", runUrl)) + "\n";

        int[] all = [testLines.Length, causes.Length, jobLines.Length];
        // Only the last tier omits list entries; richer tiers fall through to it when they do not fit.
        return level == DetailLevel.Minimal ? FitLists(all, Render) : Render(all);
    }

    /// <summary>
    /// Renders with every listed entry when that fits, otherwise sheds trailing entries from each list in turn.
    /// </summary>
    /// <remarks>
    /// <paramref name="counts"/> is ordered by shedding priority. A list is shortened only after every earlier list has
    /// been emptied, and its omitted entries are summarized by a single "… and N more" line. A comment that names some
    /// failures and links the run is more useful than no comment, and an oversized comment would fail publication and
    /// leave the PR without the analysis. When even empty lists do not fit, the oversized body is returned for
    /// validation to reject.
    /// </remarks>
    private static string FitLists(int[] counts, Func<int[], string> render)
    {
        var current = counts.ToArray();
        var body = render(current);
        if (Fits(body))
        {
            return body;
        }
        for (var index = 0; index < current.Length; index++)
        {
            var fitting = LargestFittingCount(current[index] - 1, count =>
            {
                current[index] = count;
                return Fits(render(current));
            });
            current[index] = Math.Max(fitting, 0);
            if (fitting >= 0)
            {
                return render(current);
            }
        }
        return render(current);
    }

    /// <summary>Returns the largest count in [0, <paramref name="maximum"/>] that fits, or -1 when none does.</summary>
    /// <remarks>Rendered size grows with the number of listed entries, so a binary search finds the boundary.</remarks>
    private static int LargestFittingCount(int maximum, Func<int, bool> fits)
    {
        var (low, high) = (0, maximum);
        var best = -1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (fits(middle))
            {
                best = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }
        return best;
    }

    private static bool Fits(string body) => Encoding.UTF8.GetByteCount(body) <= MaximumBodyBytes;

    private static string RenderList(string[] lines, int count)
        => count >= lines.Length
            ? string.Join('\n', lines)
            : string.Join('\n', lines.Take(count).Append($"- … and {(lines.Length - count).ToString(CultureInfo.InvariantCulture)} more"));

    private static string[] RenderJobs(AnalysisReport analysis, WorkflowJob[] jobs, PrCommentDetails details, DetailLevel level)
    {
        var classified = analysis.Jobs.ToDictionary(job => job.Id?.GetRawText() ?? "null");
        return jobs.Select(job =>
        {
            var decision = classified[job.Id?.GetRawText() ?? "null"];
            var classification = decision.Classification is { } value ? EnumText(value) : "";
            var text = $"- {MarkdownFormatting.CodeSpan(job.Name!)} — {MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(decision.Reason ?? "", limit: 500))} ({classification})";
            if (level == DetailLevel.Minimal)
            {
                return text;
            }
            if (FindFailedStep(job) is { } step)
            {
                text += "\n  - **Failed step**: " + MarkdownFormatting.CodeSpan(step);
            }
            if (job.Id is { ValueKind: JsonValueKind.Number } id && id.TryGetInt64(out var jobId) &&
                details.ErrorExcerpts.TryGetValue(jobId, out var excerpt))
            {
                text += "\n  - **Error**:\n\n" + MarkdownFormatting.Indent(excerpt, spaces: 8) + "\n";
            }
            return text;
        }).ToArray();
    }

    private static string RenderTest(AnalysisTest test, WorkflowJob[] jobs, DetailLevel level, bool includeReason)
    {
        var job = jobs.FirstOrDefault(j => j.Name == DiagnosticTextSanitizer.Sanitize(test.Job ?? "", limit: 500));
        var classification = test.Classification is { } value ? EnumText(value) : "";
        var text = $"- {MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(test.Name ?? "", limit: 500))}" +
            (job is null ? "" : " in job " + MarkdownFormatting.CodeSpan(job.Name!)) + $" ({classification})";
        if (level == DetailLevel.Minimal)
        {
            return includeReason ? text + "\n" + RenderTestReason(test) : text;
        }
        text += "\n  - **Error**:\n\n" + MarkdownFormatting.Indent(DiagnosticTextSanitizer.Sanitize(test.Error ?? "", limit: 1000, multiline: true), spaces: 8) + "\n";
        if (level == DetailLevel.Full)
        {
            var stack = DiagnosticTextSanitizer.Sanitize(test.StackTrace ?? "", limit: 2000, multiline: true);
            if (stack.Length > 0)
            {
                text += "  - **Stack Trace** (first frames):\n\n" + MarkdownFormatting.Indent(string.Join('\n', stack.Split('\n').Take(5)), spaces: 8) + "\n";
            }
            foreach (var (output, heading) in new[] { (test.StandardOutput, "Standard Output"), (test.StandardError, "Standard Error") })
            {
                var diagnostic = DiagnosticTextSanitizer.Sanitize(output ?? "", limit: 4000, multiline: true);
                if (diagnostic.Length > 0)
                {
                    text += $"  - **{heading}** (sensitive values redacted):\n\n" + MarkdownFormatting.Indent(diagnostic, spaces: 8) + "\n";
                }
            }
        }
        return text + RenderTestReason(test);
    }

    private static string RenderTestReason(AnalysisTest test)
        => "  - **Reason**: " + MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(test.Reason ?? "", limit: 500));

    private static string? FindFailedStep(WorkflowJob job)
    {
        if (job.Steps is not { ValueKind: JsonValueKind.Array } steps)
        {
            return null;
        }
        foreach (var element in steps.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Object &&
                ToContract<WorkflowStep>(element) is { Conclusion: "failure", Name: { } name })
            {
                return DiagnosticTextSanitizer.Sanitize(name, limit: 200);
            }
        }
        return null;
    }

    private static WorkflowJob[] Sanitize(IEnumerable<WorkflowJob> jobs)
        => jobs.Select(job => job with { Name = DiagnosticTextSanitizer.Sanitize(job.Name!, limit: 500) }).ToArray();
}
