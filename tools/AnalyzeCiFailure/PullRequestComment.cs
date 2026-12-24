// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AnalyzeCiFailure;

/// <summary>What the analysis did for one failed attempt of a pull-request run, or that a later attempt passed.</summary>
internal enum AttemptOutcome
{
    /// <summary>The failed jobs were retried, by the analysis or by the fallback when no analysis was published.</summary>
    Retried = 1,
    /// <summary>A final report was posted without retrying.</summary>
    Reported,
    /// <summary>No analysis decision was published and the retry limit was reached.</summary>
    Unavailable,
    /// <summary>The attempt passed after an earlier attempt failed.</summary>
    Passed,
}

/// <summary>One attempt in a pull-request run's comment history.</summary>
/// <param name="Verdict">
/// The analysis verdict, required for <see cref="AttemptOutcome.Reported"/>. A <see cref="AttemptOutcome.Retried"/>
/// record has no verdict when the fallback retried a run that has no published analysis.
/// </param>
internal sealed record AttemptRecord(int Attempt, AttemptOutcome Outcome, AnalysisVerdict? Verdict = null);

/// <summary>Builds and reads the one analysis comment kept for each pull-request CI run.</summary>
/// <remarks>
/// Each analyzed attempt edits the run's comment instead of adding another, so retries do not stack comments on the
/// PR. The comment shows the latest attempt's report and records every attempt in a hidden history line, which also
/// tells the fallback whether an attempt was already reported. A footer below the report links each failed attempt,
/// followed by the pending retry or the attempt that passed:
/// <code>
/// &lt;!-- analyze-ci-failure run:24500000000 --&gt;
/// &lt;!-- analyze-ci-failure attempts:1=retried/flaky-test,2=retried/transient-infrastructure --&gt;
/// 🔁 **CI Failure Analysis: Retrying Failed Jobs (retry 2 of 2)**
/// ...latest attempt's report...
/// &lt;!-- analyze-ci-failure history --&gt;
/// [Failed CI run (attempt 1)](…/attempts/1) · [Failed CI run (attempt 2)](…/attempts/2) · [Retry (attempt 3)](…/attempts/3)
/// </code>
/// Only comments written by <see cref="PullRequestEffects.CommentAuthor"/> are read, and the history line is parsed
/// strictly; a malformed history is discarded rather than trusted.
/// </remarks>
internal static partial class PullRequestComment
{
    /// <summary>Bytes kept free in the comment budget for the marker, history, footer, and retry-passed lines.</summary>
    /// <remarks>
    /// The footer has up to one link per history entry plus one, and each link can be about 240 bytes for the longest
    /// owner and repository names.
    /// </remarks>
    internal const int ReservedBytes = 4000;

    // Analysis covers at most MaxPullRequestRetries + 1 attempts and a run passes once, so this only bounds the
    // history of a comment that was edited unexpectedly.
    private const int MaximumHistoryEntries = 10;

    private const string HistoryDelimiter = "<!-- analyze-ci-failure history -->";

    internal static string Marker(long runId) => $"<!-- analyze-ci-failure run:{runId.ToString(CultureInfo.InvariantCulture)} -->";

    /// <summary>Composes the full comment text for <paramref name="body"/> with its markers and history.</summary>
    /// <param name="body">The rendered report, which ends with a newline.</param>
    internal static string Compose(long runId, string runUrl, IReadOnlyList<AttemptRecord> history, string body)
    {
        var builder = new StringBuilder()
            .Append(Marker(runId)).Append('\n')
            .Append("<!-- analyze-ci-failure attempts:")
            .AppendJoin(',', history.Select(record => record.Attempt.ToString(CultureInfo.InvariantCulture) + "=" + OutcomeText(record.Outcome) +
                (record.Verdict is { } verdict ? "/" + CiFailureJson.EnumText(verdict) : "")))
            .Append(" -->\n")
            .Append(body)
            .Append(HistoryDelimiter).Append('\n');
        var footer = Footer(runUrl, history);
        if (footer.Count > 0)
        {
            builder.AppendJoin(" · ", footer).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>Reads the attempt history and report body from a comment composed by <see cref="Compose"/>.</summary>
    /// <returns>
    /// The history ordered by attempt, or empty when the history line is missing or malformed, and the body, or
    /// <see langword="null"/> when the comment does not have the composed layout.
    /// </returns>
    internal static (ImmutableArray<AttemptRecord> History, string? Body) Parse(long runId, string text)
    {
        var lines = text.ReplaceLineEndings("\n");
        var prefix = Marker(runId) + "\n";
        if (!lines.StartsWith(prefix, StringComparison.Ordinal))
        {
            return ([], null);
        }
        var rest = lines[prefix.Length..];
        var end = rest.IndexOf('\n');
        var match = end < 0 ? Match.Empty : AttemptsLineRegex().Match(rest[..end]);
        if (!match.Success)
        {
            return ([], null);
        }
        var history = ParseHistory(match.Groups["entries"].Value);
        var delimiter = rest.IndexOf("\n" + HistoryDelimiter + "\n", end, StringComparison.Ordinal);
        var body = delimiter < 0 ? null : rest[(end + 1)..(delimiter + 1)];
        return (history, body);
    }

    /// <summary>Returns <paramref name="history"/> with <paramref name="record"/> replacing any record for the same attempt.</summary>
    internal static ImmutableArray<AttemptRecord> With(IEnumerable<AttemptRecord> history, AttemptRecord record)
        => [.. history.Where(existing => existing.Attempt != record.Attempt).Append(record).OrderBy(existing => existing.Attempt).TakeLast(MaximumHistoryEntries)];

    /// <summary>Replaces the heading of a failure report with a note that a later attempt passed.</summary>
    /// <remarks>The rest of the report stays so the PR keeps a record of what failed and was retried.</remarks>
    internal static string MarkPassed(string body, string runUrl, int attempt)
    {
        var headingEnd = body.IndexOf('\n');
        var attemptText = attempt.ToString(CultureInfo.InvariantCulture);
        return "✅ **CI Failure Analysis: Retry Passed**\n\n" +
            $"[Attempt {attemptText}]({runUrl}/attempts/{attemptText}) passed. The earlier failure is summarized below." +
            (headingEnd < 0 ? "\n" : body[headingEnd..]);
    }

    private static ImmutableArray<AttemptRecord> ParseHistory(string entries)
    {
        if (entries.Length == 0)
        {
            return [];
        }
        var history = ImmutableArray.CreateBuilder<AttemptRecord>();
        foreach (var entry in entries.Split(','))
        {
            var match = AttemptEntryRegex().Match(entry);
            if (!match.Success ||
                !int.TryParse(match.Groups["attempt"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) ||
                ParseOutcome(match.Groups["outcome"].Value) is not { } outcome)
            {
                return [];
            }
            AnalysisVerdict? verdict = null;
            if (match.Groups["verdict"].Success)
            {
                if (!CiFailureJson.TryReadEnum<AnalysisVerdict>(match.Groups["verdict"].Value, out var parsed) || !Enum.IsDefined(parsed))
                {
                    return [];
                }
                verdict = parsed;
            }
            if (verdict.HasValue ? outcome is not (AttemptOutcome.Retried or AttemptOutcome.Reported) : outcome == AttemptOutcome.Reported)
            {
                return [];
            }
            history.Add(new AttemptRecord(attempt, outcome, verdict));
        }
        return [.. history.DistinctBy(record => record.Attempt).OrderBy(record => record.Attempt).TakeLast(MaximumHistoryEntries)];
    }

    /// <summary>Links every failed attempt in order, then the rerun of a retried attempt or the attempt that passed.</summary>
    /// <remarks>
    /// The rerun link is only added while a retry is the latest record. Once an attempt passes, the passed attempt is
    /// linked instead because it is that rerun, or a later manual rerun.
    /// </remarks>
    private static List<string> Footer(string runUrl, IReadOnlyList<AttemptRecord> history)
    {
        string Link(string label, long attempt)
        {
            var text = attempt.ToString(CultureInfo.InvariantCulture);
            return $"[{label} (attempt {text})]({runUrl}/attempts/{text})";
        }

        var links = history
            .Where(record => record.Outcome != AttemptOutcome.Passed)
            .Select(record => Link("Failed CI run", record.Attempt))
            .ToList();
        switch (history.Count > 0 ? history[^1] : null)
        {
            case { Outcome: AttemptOutcome.Retried } retried:
                links.Add(Link("Retry", retried.Attempt + 1L));
                break;
            case { Outcome: AttemptOutcome.Passed } passed:
                links.Add(Link("Passed CI run", passed.Attempt));
                break;
        }
        return links;
    }

    private static string OutcomeText(AttemptOutcome outcome) => outcome switch
    {
        AttemptOutcome.Retried => "retried",
        AttemptOutcome.Reported => "reported",
        AttemptOutcome.Unavailable => "unavailable",
        _ => "passed",
    };

    private static AttemptOutcome? ParseOutcome(string text) => text switch
    {
        "retried" => AttemptOutcome.Retried,
        "reported" => AttemptOutcome.Reported,
        "unavailable" => AttemptOutcome.Unavailable,
        "passed" => AttemptOutcome.Passed,
        _ => null,
    };

    [GeneratedRegex(@"^<!-- analyze-ci-failure attempts:(?<entries>[a-z0-9=/,-]{0,400}) -->\z")]
    private static partial Regex AttemptsLineRegex();

    // One history entry, for example "1=retried/flaky-test" or "3=passed".
    [GeneratedRegex(@"^(?<attempt>[1-9][0-9]{0,3})=(?<outcome>[a-z]+)(?:/(?<verdict>[a-z-]+))?\z")]
    private static partial Regex AttemptEntryRegex();
}
