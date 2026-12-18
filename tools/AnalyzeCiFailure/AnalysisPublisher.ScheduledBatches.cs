// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;
using static AnalyzeCiFailure.ValidationRules;

namespace AnalyzeCiFailure;

internal sealed partial class AnalysisPublisher
{
    private async Task<int> PublishScheduledBatchAsync(
        ValidatedAnalysis analysis,
        JsonNode runId,
        List<PreparedCause> prepared,
        CauseHistoryStore history,
        JsonObject? storedRun)
    {
        var causeIds = prepared.Select(item => item.Cause.Id).ToHashSet(StringComparer.Ordinal);
        var pending = causeIds;
        if (storedRun?["pending_cause_ids"] is { } storedPending)
        {
            pending = ReadIds(storedPending);
            var storedAttempt = GitHubJson.ReadRequiredId(storedRun["run_attempt"]);
            var attempt = analysis.Bundle.Run.Attempt;
            if (pending.Count == 0 && storedAttempt < attempt)
            {
                pending = causeIds;
            }
            else if (pending.Count == 0 && storedAttempt > attempt)
            {
                _diagnostics.Receipt("scheduled-batch", "skipped", new { reason = "superseded" });
                return 0;
            }
            else if (storedAttempt != attempt || !causeIds.SetEquals(ReadIds(storedRun["causes"])) || !pending.IsSubsetOf(causeIds))
            {
                throw new ValidationException("Scheduled publication cause membership changed. Resume with the original evidence and proposal.");
            }
        }
        if (pending.Count == 0)
        {
            _diagnostics.Receipt("scheduled-batch", "skipped", new { reason = "already-complete" });
            return 0;
        }

        var remaining = prepared.Where(item => pending.Contains(item.Cause.Id))
            .OrderBy(item => item.Cause.Id, StringComparer.Ordinal).ToList();
        var destinations = await ResolveDestinationsAsync(remaining, GetValueText(runId));
        var batch = remaining.Take(MaximumIndividualCauseIssues).ToList();

        // The entire pending set is durable before effects. A failed batch leaves it
        // intact; issue occurrence receipts recover creates whose link push was lost.
        await PersistOccurrencesAsync(analysis, analysis.CapturedPublication, runId, prepared, history,
            remaining.Select(item => item.Cause.Id).ToArray());
        await PublishIssuesAsync(analysis, analysis.CapturedPublication, runId, batch, destinations, allowSkippedBodies: false);

        var pendingIds = remaining.Skip(batch.Count).Select(item => item.Cause.Id).ToArray();
        var runPath = history.RunPath(GetValueText(runId));
        var record = (JsonObject)Read(runPath)!;
        record["pending_cause_ids"] = new JsonArray(pendingIds.Select(id => JsonValue.Create(id)).ToArray());
        Write(runPath, record);
        await history.CommitAndPushAsync(GetValueText(runId), batch.Select(item => item.Path).Append(runPath));
        _diagnostics.Record("publication", pendingIds.Length > 0 ? "pending" : "complete",
            new { published = batch.Count, pending = pendingIds.Length });
        return pendingIds.Length;

        static HashSet<string> ReadIds(JsonNode? node)
        {
            if (node is not JsonArray rows)
            {
                throw new ValidationException("Stored scheduled publication progress is unreadable.");
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row is not JsonValue value || !value.TryGetValue<string>(out var id) || string.IsNullOrEmpty(id) || !ids.Add(id))
                {
                    throw new ValidationException("Stored scheduled publication progress has invalid or duplicate cause IDs.");
                }
            }
            return ids;
        }
    }
}
