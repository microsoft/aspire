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

    /// <summary>Detail tiers tried in order until the final report fits the comment budget.</summary>
    private enum DetailLevel
    {
        Full,
        ErrorsOnly,
        Minimal,
    }

    /// <summary>Renders the smallest final report. Validation requires it to fit so publication always has a report to post.</summary>
    internal static string RenderMinimalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl)
        => RenderReport(analysis, Sanitize(collectedJobs), runUrl, new PrCommentDetails(), DetailLevel.Minimal);

    /// <summary>Renders the most detailed final report that fits the comment budget.</summary>
    internal static string RenderFinalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, PrCommentDetails details)
    {
        var jobs = Sanitize(collectedJobs);
        var body = "";
        foreach (var level in Enum.GetValues<DetailLevel>())
        {
            body = RenderReport(analysis, jobs, runUrl, details, level);
            if (Encoding.UTF8.GetByteCount(body) <= MaximumBodyBytes)
            {
                break;
            }
        }
        return body;
    }

    internal static string RenderRetry(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, string? summary, int retryNumber)
    {
        var jobs = Sanitize(collectedJobs);
        var tests = analysis.Tests.Take(MaximumRetryTests).Select(test => RenderTest(test, jobs, DetailLevel.Minimal, includeReason: false)).ToList();
        if (analysis.Tests.Length > MaximumRetryTests)
        {
            tests.Add($"- … and {(analysis.Tests.Length - MaximumRetryTests).ToString(CultureInfo.InvariantCulture)} more");
        }
        var description = summary is { } text
            ? "**Summary**: " + MarkdownFormatting.CodeSpan(text)
            : analysis.Verdict == AnalysisVerdict.FlakyTest
                ? "The failures appear to be caused by flaky tests."
                : "The failures appear to be caused by transient infrastructure issues.";
        return MarkdownTemplate.Render(
            "CommentRetry",
            ("RETRY_NUMBER", retryNumber.ToString(CultureInfo.InvariantCulture)),
            ("MAX_RETRIES", PullRequestRetryPolicy.MaxAutomaticRetries.ToString(CultureInfo.InvariantCulture)),
            ("SUMMARY", description),
            ("FAILED_JOBS", RenderJobs(analysis, jobs, new PrCommentDetails(), DetailLevel.Minimal)),
            ("TEST_SECTION", tests.Count == 0 ? "" : "\n\n**Failed tests:**\n" + string.Join('\n', tests)),
            ("RUN_URL", runUrl)) + "\n";
    }

    internal static string RenderAnalysisUnavailable(string runUrl, string outcome)
        => MarkdownTemplate.Render("CommentAnalysisUnavailable", ("OUTCOME", outcome), ("RUN_URL", runUrl)) + "\n";

    private static string RenderReport(AnalysisReport analysis, WorkflowJob[] jobs, string runUrl, PrCommentDetails details, DetailLevel level)
    {
        var tests = analysis.Tests.Select(test => RenderTest(test, jobs, level, includeReason: true)).ToArray();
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
        var body = MarkdownTemplate.Render(
            template,
            ("SUMMARY_SECTION", details.Summary is { } summary ? "\n\n**Summary**: " + MarkdownFormatting.CodeSpan(summary) : ""),
            ("FAILED_JOBS", RenderJobs(analysis, jobs, details, level)),
            ("TEST_SECTION", tests.Length == 0 ? "" : "\n\n**Failed tests:**\n" + string.Join('\n', tests)),
            ("CAUSE_SECTION", causes.Length == 0 ? "" : "\n\n**Tracked causes:**\n" + string.Join('\n', causes)),
            ("OUTCOME", details.Outcome),
            ("RUN_URL", runUrl));

        // Preserve the final blank line in the published comment contract.
        return body + "\n";
    }

    private static string RenderJobs(AnalysisReport analysis, WorkflowJob[] jobs, PrCommentDetails details, DetailLevel level)
    {
        var classified = analysis.Jobs.ToDictionary(job => job.Id?.GetRawText() ?? "null");
        return string.Join('\n', jobs.Select(job =>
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
        }));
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
