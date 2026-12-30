// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>
/// Binds optional presentation details from the proposal and collected catalogue to captured evidence files.
/// These details only enrich comments; when they cannot be verified they are dropped instead of failing publication.
/// </summary>
internal static partial class ReportDetails
{
    /// <summary>Keeps proposed job excerpts only when every nonblank line occurs in the job's captured log or annotations.</summary>
    internal static ImmutableDictionary<long, string> VerifyErrorExcerpts(EvidencePaths paths, AnalysisProposal proposal)
    {
        var verified = ImmutableDictionary.CreateBuilder<long, string>();
        foreach (var job in proposal.Jobs)
        {
            if (job.ErrorExcerpt is not { } proposed)
            {
                continue;
            }
            var excerpt = DiagnosticTextSanitizer.Sanitize(proposed, limit: AnalysisValidator.MaximumErrorExcerptLength, multiline: true).Trim('\n');
            // Compare line by line so the agent may omit the timestamp prefix GitHub adds to each log line, e.g.
            //   2026-05-10T18:34:22.1234567Z error CS0103: The name 'x' does not exist in the current context
            // while still requiring the excerpt text itself to come from captured evidence.
            var lines = excerpt.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
            var id = job.JobId.ToString(CultureInfo.InvariantCulture);
            if (lines.Length == 0)
            {
                continue;
            }
            var source = ReadJobDiagnostics(paths, id);
            if (lines.All(line => source.Contains(line, StringComparison.Ordinal)))
            {
                verified[job.JobId] = excerpt;
            }
            else
            {
                AnalysisCommandContext.Output.WriteLine($"::warning::Discarded the proposed error excerpt for job {id} because it does not occur in the captured log or annotations.");
            }
        }
        return verified.ToImmutable();
    }

    internal static ImmutableDictionary<string, TrackedCauseDetails> ReadTrackedCauses(EvidencePaths paths, ValidatedAnalysis analysis, string repository)
    {
        var urls = ReadCauseIssueUrls(paths, analysis, repository);
        var occurrences = ReadCauseOccurrences(paths, analysis.Causes, repository);
        return urls.Keys.Union(occurrences.Keys, StringComparer.Ordinal).ToImmutableDictionary(
            id => id,
            id => new TrackedCauseDetails(
                urls.TryGetValue(id, out var url) ? new CauseIssueReference(url, null) : null,
                occurrences.GetValueOrDefault(id)),
            StringComparer.Ordinal);
    }

    /// <summary>Reads tracking-issue links for referenced existing causes from the collected prior-cause catalogue.</summary>
    private static ImmutableDictionary<string, string> ReadCauseIssueUrls(EvidencePaths paths, ValidatedAnalysis analysis, string repository)
    {
        var existing = analysis.Causes.Where(cause => cause.IsExistingProposal).Select(cause => cause.Id).ToHashSet(StringComparer.Ordinal);
        var urls = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        if (existing.Count == 0 || !File.Exists(paths.PriorCauseIndex))
        {
            return urls.ToImmutable();
        }
        try
        {
            var prefix = $"https://github.com/{repository}/issues/";
            foreach (var entry in Read(paths.PriorCauseIndex) as JsonArray ?? [])
            {
                if (Text(Field(entry, "id")) is { } id && existing.Contains(id) &&
                    Text(Field(entry, "issue_url")) is { } url && url.StartsWith(prefix, StringComparison.Ordinal) &&
                    IssueNumberRegex().IsMatch(url.AsSpan(prefix.Length)))
                {
                    urls[id] = url;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            AnalysisCommandContext.Output.WriteLine($"::warning::Unable to read cause issue links: {Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 300))}");
        }
        return urls.ToImmutable();
    }

    /// <summary>
    /// Reads recorded occurrences of referenced existing causes from the collected cause history, most recent first.
    /// Occurrences with a malformed date, run ID, or run URL are dropped.
    /// </summary>
    internal static ImmutableDictionary<string, CauseOccurrences> ReadCauseOccurrences(EvidencePaths paths, IEnumerable<FailureCause> causes, string repository)
    {
        var result = ImmutableDictionary.CreateBuilder<string, CauseOccurrences>(StringComparer.Ordinal);
        var runPrefix = $"https://github.com/{repository}/actions/runs/";
        foreach (var cause in causes.Where(cause => cause.IsExistingProposal).DistinctBy(cause => cause.Id, StringComparer.Ordinal))
        {
            var path = paths.PriorCause(cause.FileName);
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                // Stored occurrences have the shape written by AnalysisPublisher.CreateOccurrence:
                //   { "run_id": 123, "run_url": "https://github.com/o/r/actions/runs/123", "job": "Tests / A, Tests / B",
                //     "observed_at": "2026-05-10T18:34:22Z", "pr_number": 0 }
                // Scheduled rows also store "run_attempt": 2 and end their URL with /attempts/2.
                var occurrences = Field(Read(path), "occurrences") as JsonArray ?? [];
                var rows = new List<CauseOccurrenceRow>();
                foreach (var occurrence in occurrences)
                {
                    var runId = Field(occurrence, "run_id") is JsonValue ? GetValueText(Field(occurrence, "run_id")) : "";
                    var prNumber = Field(occurrence, "pr_number") is JsonValue ? GetValueText(Field(occurrence, "pr_number")) : "0";
                    if (Text(Field(occurrence, "observed_at")) is not { } observedAt || !TimestampRegex().IsMatch(observedAt) ||
                        !NumberRegex().IsMatch(runId) || !PullRequestNumberRegex().IsMatch(prNumber) ||
                        Text(Field(occurrence, "run_url")) is not { } runUrl ||
                        !MatchesOccurrenceRunUrl(runUrl, runPrefix + runId, Field(occurrence, "run_attempt")))
                    {
                        continue;
                    }
                    rows.Add(new CauseOccurrenceRow(
                        observedAt,
                        runId,
                        runUrl,
                        DiagnosticTextSanitizer.Sanitize(Text(Field(occurrence, "job")) ?? "", limit: 500),
                        prNumber == "0" ? "main" : "#" + prNumber));
                }
                // ISO 8601 UTC timestamps order chronologically under ordinal comparison.
                result[cause.Id] = new CauseOccurrences(occurrences.Count, rows.OrderByDescending(row => row.ObservedAt, StringComparer.Ordinal).ToImmutableArray());
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
            {
                AnalysisCommandContext.Output.WriteLine($"::warning::Unable to read occurrences for cause {cause.Id}: {Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 300))}");
            }
        }
        return result.ToImmutable();
    }

    private static bool MatchesOccurrenceRunUrl(string runUrl, string baseUrl, JsonNode? attempt)
        => runUrl == baseUrl ||
            (GitHubJson.TryReadId(attempt, out var attemptNumber) && attemptNumber <= int.MaxValue &&
             runUrl == $"{baseUrl}/attempts/{attemptNumber.ToString(CultureInfo.InvariantCulture)}");

    private static string ReadJobDiagnostics(EvidencePaths paths, string jobId)
    {
        var text = new StringBuilder();
        if (File.Exists(paths.JobLog(jobId)))
        {
            text.Append(File.ReadAllText(paths.JobLog(jobId))).Append('\n');
        }
        if (File.Exists(paths.JobAnnotations(jobId)))
        {
            try
            {
                foreach (var annotation in Read(paths.JobAnnotations(jobId)) as JsonArray ?? [])
                {
                    if (Text(Field(annotation, "message")) is { } message)
                    {
                        text.Append(DiagnosticTextSanitizer.Sanitize(message, multiline: true)).Append('\n');
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Annotations are optional context; an unreadable file only narrows what an excerpt can match.
            }
        }
        return text.ToString();
    }

    [GeneratedRegex(@"^[1-9][0-9]*\z")]
    private static partial Regex IssueNumberRegex();

    [GeneratedRegex(@"^[1-9][0-9]*\z")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\z")]
    private static partial Regex PullRequestNumberRegex();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9:.]+Z\z")]
    private static partial Regex TimestampRegex();
}
