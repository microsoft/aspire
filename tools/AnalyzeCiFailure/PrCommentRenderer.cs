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
    internal IReadOnlyDictionary<string, CauseOccurrences> CauseOccurrences { get; init; } = ImmutableDictionary<string, CauseOccurrences>.Empty;
    /// <summary>Single-line explanation of why the build was not retried automatically.</summary>
    /// <remarks>
    /// Only code-issue reports show it. The other final reports are posted after the retry budget is spent or for
    /// failures that need review, and their heading and summary already say what happened.
    /// </remarks>
    internal string Outcome { get; init; } = "";

    internal static PrCommentDetails From(ValidatedAnalysis analysis, string outcome) => new()
    {
        Summary = analysis.Summary,
        ErrorExcerpts = analysis.ErrorExcerpts,
        CauseIssueUrls = analysis.CauseIssueUrls,
        CauseOccurrences = analysis.CauseOccurrences,
        Outcome = outcome,
    };
}

/// <summary>Renders validated failure decisions as pull-request retry and final-report comments.</summary>
/// <remarks>
/// Rendered bodies exclude the per-attempt marker line, which <see cref="PullRequestEffects"/> prepends. Agent-authored
/// text (summaries and reasons) is placed in code spans so it cannot add links or mention users.
/// <para>
/// The heading, summary, outcome, and run links stay visible. Error messages, failed jobs, failed tests, and cause
/// occurrences are placed in <c>&lt;details&gt;</c> sections nested in one collapsed "Failure details" block so a
/// comment stays short on the PR timeline.
/// </para>
/// </remarks>
internal static class PrCommentRenderer
{
    // Leaves room for the marker line prepended by PullRequestEffects.
    private const int MaximumBodyBytes = ValidationRules.MaximumCommentBytes - 100;
    // A broken build can fail every test job with the same error, so long lists repeat one diagnosis. The leading
    // entries show the failure and the failed run link covers the rest. Also caps occurrence rows per cause.
    private const int MaximumListedItems = 10;
    private const int MaximumStackFrames = 5;
    // Longest issue URL for the longest permitted owner/repository names and a maximum issue number.
    private static readonly string StandInCauseIssueUrl = $"https://github.com/{new string('o', 39)}/{new string('r', 100)}/issues/{int.MaxValue}";
    // Validation runs before the publishing attempt is known, so budget checks assume the longest attempt number.
    private const int StandInAttempt = int.MaxValue;

    /// <summary>Detail tiers tried in order until the comment fits the comment budget.</summary>
    private enum DetailLevel
    {
        /// <summary>Includes the first stack frames and captured output of failed tests with their error messages.</summary>
        Full,
        /// <summary>Error messages without test output, omitting trailing list entries that do not fit the budget.</summary>
        Compact,
    }

    /// <summary>Renders the smallest final report. Validation requires it to fit so publication always has a report to post.</summary>
    /// <remarks>
    /// Validation runs before tracking-issue links and occurrences are resolved, so every cause is treated as linked.
    /// Lists can be shed to a single "Showing N of M" line, so these details only affect reports that fit with every
    /// entry listed.
    /// </remarks>
    internal static string RenderMinimalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl)
        => RenderFinal(analysis, Sanitize(collectedJobs), runUrl, StandInAttempt, new PrCommentDetails
        {
            CauseIssueUrls = analysis.Causes.Distinct(StringComparer.Ordinal).ToImmutableDictionary(cause => cause, _ => StandInCauseIssueUrl, StringComparer.Ordinal),
        }, DetailLevel.Compact);

    /// <summary>Renders the most detailed final report that fits the comment budget.</summary>
    /// <param name="attempt">The failed run attempt the report describes.</param>
    internal static string RenderFinalReport(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, int attempt, PrCommentDetails details)
    {
        var jobs = Sanitize(collectedJobs);
        return RenderFitting(level => RenderFinal(analysis, jobs, runUrl, attempt, details, level));
    }

    /// <summary>Renders the most detailed retry comment that fits the comment budget.</summary>
    /// <param name="attempt">The failed run attempt being retried. The accepted rerun becomes the next attempt.</param>
    internal static string RenderRetry(AnalysisReport analysis, IEnumerable<WorkflowJob> collectedJobs, string runUrl, int attempt, PrCommentDetails details, int retryNumber)
    {
        var jobs = Sanitize(collectedJobs);
        var description = details.Summary is { } text
            ? "**Summary**: " + MarkdownFormatting.CodeSpan(text)
            : analysis.Verdict == AnalysisVerdict.FlakyTest
                ? "The failures appear to be caused by flaky tests."
                : "The failures appear to be caused by transient infrastructure issues.";
        return RenderFitting(level => RenderReport(
            analysis,
            jobs,
            runUrl,
            details,
            level,
            "CommentRetry",
            ("RETRY_NUMBER", retryNumber.ToString(CultureInfo.InvariantCulture)),
            ("MAX_RETRIES", PullRequestRetryPolicy.MaxAutomaticRetries.ToString(CultureInfo.InvariantCulture)),
            ("SUMMARY", description),
            ("RUN_URL", runUrl),
            ("ATTEMPT", attempt.ToString(CultureInfo.InvariantCulture)),
            ("NEXT_ATTEMPT", (attempt + 1L).ToString(CultureInfo.InvariantCulture))));
    }

    /// <param name="attempt">The failed run attempt the comment describes.</param>
    internal static string RenderAnalysisUnavailable(string runUrl, int attempt, string outcome)
        => MarkdownTemplate.Render(
            "CommentAnalysisUnavailable",
            ("OUTCOME", outcome),
            ("RUN_URL", runUrl),
            ("ATTEMPT", attempt.ToString(CultureInfo.InvariantCulture))) + "\n";

    private static string RenderFitting(Func<DetailLevel, string> render)
    {
        var body = render(DetailLevel.Full);
        return Fits(body) ? body : render(DetailLevel.Compact);
    }

    private static string RenderFinal(AnalysisReport analysis, WorkflowJob[] jobs, string runUrl, int attempt, PrCommentDetails details, DetailLevel level)
    {
        (string Name, string Value)[] values =
        [
            ("SUMMARY_SECTION", details.Summary is { } summary ? "\n\n**Summary**: " + MarkdownFormatting.CodeSpan(summary) : ""),
            ("RUN_URL", runUrl),
            ("ATTEMPT", attempt.ToString(CultureInfo.InvariantCulture)),
        ];
        return analysis.Verdict switch
        {
            AnalysisVerdict.TransientInfrastructure => RenderReport(analysis, jobs, runUrl, details, level, "CommentTransientInfrastructure", values),
            AnalysisVerdict.FlakyTest => RenderReport(analysis, jobs, runUrl, details, level, "CommentFlakyTests", values),
            AnalysisVerdict.CodeIssue => RenderReport(analysis, jobs, runUrl, details, level, "CommentCodeIssue", [.. values, ("OUTCOME", details.Outcome)]),
            _ => RenderReport(analysis, jobs, runUrl, details, level, "CommentMixedFailures", values),
        };
    }

    private static string RenderReport(
        AnalysisReport analysis,
        WorkflowJob[] jobs,
        string runUrl,
        PrCommentDetails details,
        DetailLevel level,
        string template,
        params (string Name, string Value)[] values)
    {
        var errors = RenderErrors(analysis, jobs, runUrl, details, level);
        var jobLines = RenderJobs(analysis, jobs, runUrl);
        var testLines = analysis.Tests.Select(test => RenderTest(test, jobs, runUrl)).ToArray();
        var occurrences = RenderOccurrences(analysis, details);
        // Counts are ordered by shedding priority: tests, occurrences, errors, then jobs. Each failed test belongs to a
        // failed job that remains listed, occurrences link out to tracking issues, and the error messages and jobs
        // explain this run's failure. The trailing newline preserves the final blank line in the published comment contract.
        string Render(int[] counts) => MarkdownTemplate.Render(
            template,
            [
                .. values,
                ("DETAILS_SECTION", Sections(
                    (Label(errors.Length, "Error message", "Error messages"), RenderList(errors, counts[2], "error messages", "\n\n")),
                    (Label(jobLines.Length, "Failed job", "Failed jobs"), RenderList(jobLines, counts[3], "failed jobs", "\n")),
                    (Label(testLines.Length, "Failed test", "Failed tests"), RenderList(testLines, counts[0], "failed tests", "\n")),
                    ("Occurrences", RenderList(occurrences, counts[1], "tracked causes", "\n\n")))),
            ]) + "\n";

        int[] capped = [.. new[] { testLines, occurrences, errors, jobLines }.Select(lines => Math.Min(lines.Length, MaximumListedItems))];
        // Only the last tier omits list entries; richer tiers fall through to it when they do not fit.
        return level == DetailLevel.Compact ? FitLists(capped, Render) : Render(capped);
    }

    /// <summary>
    /// Renders with every listed entry when that fits, otherwise sheds trailing entries from each list in turn.
    /// </summary>
    /// <remarks>
    /// <paramref name="counts"/> is ordered by shedding priority. A list is shortened only after every earlier list has
    /// been emptied, and its omitted entries are summarized by its "Showing N of M" line. A comment that names some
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

    /// <summary>
    /// Nests the non-empty sections in one collapsed "Failure details" block, or renders nothing when every section is empty.
    /// </summary>
    /// <remarks>
    /// The outer block keeps the comment short on the PR timeline. The first section is expanded so opening the outer
    /// block shows the most important detail without a second click:
    /// <code>
    /// &lt;details&gt;
    /// &lt;summary&gt;&lt;b&gt;Failure details&lt;/b&gt;&lt;/summary&gt;
    ///
    /// &lt;details open&gt;
    /// &lt;summary&gt;Error messages (2)&lt;/summary&gt;
    /// ...
    /// &lt;/details&gt;
    ///
    /// &lt;details&gt;
    /// &lt;summary&gt;Failed jobs (2)&lt;/summary&gt;
    /// ...
    /// &lt;/details&gt;
    ///
    /// &lt;/details&gt;
    /// </code>
    /// Markdown inside an HTML block is only rendered after the block ends at a blank line, so every tag is surrounded
    /// by blank lines (see https://spec.commonmark.org/0.31.2/#html-blocks).
    /// </remarks>
    private static string Sections(params (string Label, string Content)[] sections)
    {
        var rendered = sections
            .Where(section => section.Content.Length > 0)
            .Select((section, index) => $"<details{(index == 0 ? " open" : "")}>\n<summary>{section.Label}</summary>\n\n{section.Content}\n\n</details>")
            .ToArray();
        return rendered.Length == 0
            ? ""
            : $"\n\n<details>\n<summary><b>Failure details</b></summary>\n\n{string.Join("\n\n", rendered)}\n\n</details>";
    }

    private static string Label(int count, string singular, string plural)
        => count == 1 ? singular : $"{plural} ({count.ToString(CultureInfo.InvariantCulture)})";

    private static string RenderList(string[] items, int count, string noun, string separator)
    {
        var listed = string.Join(separator, items.Take(count));
        if (count >= items.Length)
        {
            return listed;
        }
        var overflow = $"Showing {count.ToString(CultureInfo.InvariantCulture)} of {items.Length.ToString(CultureInfo.InvariantCulture)} {noun}.";
        return listed.Length == 0 ? overflow : listed + "\n\n" + overflow;
    }

    /// <summary>Renders distinct error messages: failed-test errors first, then verified job log excerpts.</summary>
    /// <remarks>
    /// A broken build often fails many tests or jobs with the same message, so identical messages are listed once,
    /// attributed to their first source with a count of the others.
    /// </remarks>
    private static string[] RenderErrors(AnalysisReport analysis, WorkflowJob[] jobs, string runUrl, PrCommentDetails details, DetailLevel level)
    {
        // Sources hold rendered Markdown: a code-span test name or a linked job name.
        var errors = new List<(string Error, List<string> Sources, AnalysisTest? Test)>();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string source, string error, AnalysisTest? test)
        {
            if (error.Trim().Length == 0)
            {
                return;
            }
            if (indexes.TryGetValue(error, out var index))
            {
                errors[index].Sources.Add(source);
                return;
            }
            indexes[error] = errors.Count;
            errors.Add((error, [source], test));
        }
        foreach (var test in analysis.Tests)
        {
            Add(
                MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(test.Name ?? "", limit: 500)),
                DiagnosticTextSanitizer.Sanitize(test.Error ?? "", limit: 1000, multiline: true).Trim('\n'),
                test);
        }
        foreach (var job in jobs)
        {
            if (job.Id is { ValueKind: JsonValueKind.Number } id && id.TryGetInt64(out var jobId) &&
                details.ErrorExcerpts.TryGetValue(jobId, out var excerpt))
            {
                Add(JobReference(job, runUrl), excerpt.Trim('\n'), test: null);
            }
        }
        return errors.Select(entry =>
        {
            var others = entry.Sources.Count - 1;
            var text = "- " + entry.Sources[0] +
                (others switch { 0 => "", 1 => " and 1 other", _ => $" and {others.ToString(CultureInfo.InvariantCulture)} others" }) +
                ":\n\n" + MarkdownFormatting.Indent(entry.Error, spaces: 6);
            if (level == DetailLevel.Full && entry.Test is { } test)
            {
                var stack = DiagnosticTextSanitizer.Sanitize(test.StackTrace ?? "", limit: 2000, multiline: true);
                if (stack.Length > 0)
                {
                    text += "\n\n  - **Stack Trace** (first frames):\n\n" +
                        MarkdownFormatting.Indent(string.Join('\n', stack.Split('\n').Take(MaximumStackFrames)), spaces: 8);
                }
                foreach (var (output, heading) in new[] { (test.StandardOutput, "Standard Output"), (test.StandardError, "Standard Error") })
                {
                    var diagnostic = DiagnosticTextSanitizer.Sanitize(output ?? "", limit: 4000, multiline: true);
                    if (diagnostic.Length > 0)
                    {
                        text += $"\n\n  - **{heading}** (sensitive values redacted):\n\n" + MarkdownFormatting.Indent(diagnostic, spaces: 8);
                    }
                }
            }
            return text;
        }).ToArray();
    }

    private static string[] RenderJobs(AnalysisReport analysis, WorkflowJob[] jobs, string runUrl)
    {
        var classified = analysis.Jobs.ToDictionary(job => job.Id?.GetRawText() ?? "null");
        return jobs.Select(job =>
        {
            var decision = classified[job.Id?.GetRawText() ?? "null"];
            var classification = decision.Classification is { } value ? EnumText(value) : "";
            var text = $"- {JobReference(job, runUrl)} — {MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(decision.Reason ?? "", limit: 500))} ({classification})";
            return FindFailedStep(job) is { } step ? text + "\n  - **Failed step**: " + MarkdownFormatting.CodeSpan(step) : text;
        }).ToArray();
    }

    private static string RenderTest(AnalysisTest test, WorkflowJob[] jobs, string runUrl)
    {
        var job = jobs.FirstOrDefault(j => j.Name == DiagnosticTextSanitizer.Sanitize(test.Job ?? "", limit: 500));
        var classification = test.Classification is { } value ? EnumText(value) : "";
        return $"- {MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(test.Name ?? "", limit: 500))}" +
            (job is null ? "" : " in job " + JobReference(job, runUrl)) + $" ({classification})" +
            "\n  - **Reason**: " + MarkdownFormatting.CodeSpan(DiagnosticTextSanitizer.Sanitize(test.Reason ?? "", limit: 500));
    }

    /// <summary>Renders each tracked cause with its tracking-issue link and most recent recorded occurrences.</summary>
    /// <remarks>Rows use the same table as the cause's tracking issue so the two read alike.</remarks>
    private static string[] RenderOccurrences(AnalysisReport analysis, PrCommentDetails details)
        => analysis.Causes.Distinct(StringComparer.Ordinal)
            .Where(cause => details.CauseIssueUrls.ContainsKey(cause) || details.CauseOccurrences.ContainsKey(cause))
            .Select(cause =>
            {
                var name = details.CauseIssueUrls.TryGetValue(cause, out var url)
                    ? $"[{MarkdownFormatting.CodeSpan(cause)}]({url})"
                    : MarkdownFormatting.CodeSpan(cause);
                if (!details.CauseOccurrences.TryGetValue(cause, out var occurrences) || occurrences.Recent.IsDefaultOrEmpty)
                {
                    return name;
                }
                var rows = occurrences.Recent.Take(MaximumListedItems).Select(row => CauseIssueRenderer.OccurrenceRow(
                    row.ObservedAt[..10],
                    row.RunId,
                    row.RunUrl,
                    MarkdownFormatting.CodeSpan(row.Job.Replace("|", "\\|", StringComparison.Ordinal)),
                    row.Context)).ToArray();
                return $"{name}: Showing {rows.Length.ToString(CultureInfo.InvariantCulture)} most recent of " +
                    $"{occurrences.Total.ToString(CultureInfo.InvariantCulture)} occurrences.\n\n" +
                    CauseIssueRenderer.OccurrencesHeader + "\n" + string.Join('\n', rows);
            }).ToArray();

    /// <summary>Renders a job name linked to the job's log page in the failed run attempt.</summary>
    /// <remarks>
    /// The link is built from the validated run URL and the numeric job ID rather than the collected <c>html_url</c>,
    /// so it always points at this repository's run. Job IDs are unique per attempt, so the link opens the failed
    /// attempt's log even after a retry:
    ///   https://github.com/microsoft/aspire/actions/runs/24500000000/job/71234567890
    /// </remarks>
    private static string JobReference(WorkflowJob job, string runUrl)
        => job.Id is { ValueKind: JsonValueKind.Number } id && id.TryGetInt64(out var jobId) && jobId > 0
            ? $"[{MarkdownFormatting.CodeSpan(job.Name!)}]({runUrl}/job/{jobId.ToString(CultureInfo.InvariantCulture)})"
            : MarkdownFormatting.CodeSpan(job.Name!);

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
