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
                Console.WriteLine($"::warning::Discarded the proposed error excerpt for job {id} because it does not occur in the captured log or annotations.");
            }
        }
        return verified.ToImmutable();
    }

    /// <summary>Reads tracking-issue links for referenced existing causes from the collected prior-cause catalogue.</summary>
    internal static ImmutableDictionary<string, string> ReadCauseIssueUrls(EvidencePaths paths, ValidatedAnalysis analysis, string repository)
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
            Console.WriteLine($"::warning::Unable to read cause issue links: {Display(DiagnosticTextSanitizer.Sanitize(ex.Message, limit: 300))}");
        }
        return urls.ToImmutable();
    }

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
}
