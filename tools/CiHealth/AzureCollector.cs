// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static CiHealth.SeedValidation;

namespace CiHealth;

internal static class AzureCollector
{
    private static readonly string[] s_linkFields = ["identity", "lane_id", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at"];
    // Existing readers fingerprint the structured test result set. These pipelines do not publish tests.
    private static readonly string s_noTestResults = "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData("{\"failed\":[],\"runs\":[]}\n"u8));

    internal static async Task<JsonObject> CollectAsync(AzureBuildClient client, AzureReleaseDiscovery release, DateTimeOffset cutoff,
        JsonObject? prior, Action<string> stage, CancellationToken token)
    {
        if (prior is not null && Number(prior, "schema_version") == AzureSnapshot.Version)
        {
            Require(AzureSnapshot.ReadReleaseDiscovery(prior).RepositoryId == release.RepositoryId,
                "The prior Azure snapshot belongs to a different pipeline repository.");
        }
        var lanes = AzureSnapshot.Populations(release.Branch);
        var rows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var laneIds = new HashSet<string>(lanes.Select(lane => Text(AsObject(lane), "id")), StringComparer.Ordinal);
        var details = new JsonObject();
        var attempts = new JsonObject();
        var priorState = prior is null ? null : Object(prior, "state");
        var priorAttempts = priorState is null ? null : Object(Object(priorState, "evidence"), "attempts");
        var priorDetails = prior is null ? null : Object(prior, "details");

        stage("list-azure-builds");
        foreach (var node in lanes)
        {
            var lane = AsObject(node);
            var reasons = Array(lane, "eligible_reasons");
            foreach (var build in await client.ListAsync(lane, cutoff, token).ConfigureAwait(false))
            {
                var reason = Text(build, "reason");
                if (!reasons.Any(item => item!.GetValue<string>() == reason))
                {
                    continue;
                }
                // The listing is queue-time bounded, but returns the latest build state.
                // Defer later transitions rather than attributing them to this observation.
                if (IsAfterCutoff(build, "startTime", cutoff) || IsAfterCutoff(build, "finishTime", cutoff))
                {
                    continue;
                }
                var (row, detail) = Normalize(build, lane);
                var identity = Text(row, "identity");
                rows.Add(identity, row);
                details.Add(identity, detail);
            }
        }

        stage("reconcile-azure-history");
        var cutoffStamp = AzureSnapshot.Stamp(cutoff);
        var priorRows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (prior is not null && priorState is not null)
        {
            var lastVerified = Text(prior, "collected_at")[..10];
            foreach (var node in Array(priorState, "records"))
            {
                var row = AsObject(node);
                var identity = Text(row, "identity");
                priorRows.Add(identity, row);
                if (rows.ContainsKey(identity) || !Boolean(row, "counted") ||
                    !laneIds.Contains(Text(row, "lane_id")) || Timestamp(row, "created_at") < AzureSnapshot.Start(cutoff))
                {
                    continue;
                }

                // Retention or deletion at the provider must not erase a previously counted build.
                var carried = (JsonObject)row.DeepClone();
                if (carried["source_refresh"] is not JsonObject refresh)
                {
                    refresh = new JsonObject
                    {
                        ["status"] = "carried_forward_unverified", ["first_missing_at"] = cutoffStamp,
                        ["last_verified_full_refresh"] = lastVerified,
                    };
                    carried["source_refresh"] = refresh;
                }
                refresh["last_missing_at"] = cutoffStamp;
                rows.Add(identity, carried);
                details.Add(identity, AzureSnapshot.CarryDetail(Object(priorDetails!, identity), prior));
                if (priorAttempts![$"{identity}:1"] is { } evidence)
                {
                    attempts.Add($"{identity}:1", evidence.DeepClone());
                }
            }
        }

        stage("read-azure-timelines");
        var timelines = new List<(string Identity, JsonObject Row)>();
        foreach (var (identity, row) in rows)
        {
            if (row.ContainsKey("source_refresh") || Text(row, "final_status") != "completed" || row["initial_started_at"] is null)
            {
                continue;
            }
            var key = $"{identity}:1";
            if (priorAttempts?[key] is { } evidence && priorRows.TryGetValue(identity, out var previous) &&
                row.All(pair => JsonNode.DeepEquals(pair.Value, previous[pair.Key])) &&
                JsonNode.DeepEquals(details[identity]!["azure_times"], priorDetails![identity]!["azure_times"]))
            {
                attempts.Add(key, evidence.DeepClone());
                details[identity] = priorDetails[identity]!.DeepClone();
            }
            else
            {
                timelines.Add((identity, row));
            }
        }

        var observed = new ConcurrentDictionary<string, (JsonObject Evidence, JsonObject Detail)>();
        await Parallel.ForEachAsync(timelines, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
            async (item, ct) =>
            {
                var timeline = await client.TimelineAsync(Number(item.Row, "id"), ct).ConfigureAwait(false);
                observed[item.Identity] = ReadTimeline(timeline, item.Row, cutoff);
            }).ConfigureAwait(false);
        foreach (var (identity, (evidence, detail)) in observed)
        {
            attempts.Add($"{identity}:1", evidence);
            foreach (var pair in detail)
            {
                details[identity]![pair.Key] = pair.Value?.DeepClone();
            }
        }

        var snapshot = AzureSnapshot.Create(cutoff, release, rows.Values, attempts, details);
        AzureSnapshot.Validate(snapshot, cutoff);
        return snapshot;
    }

    private static bool IsAfterCutoff(JsonObject build, string field, DateTimeOffset cutoff) =>
        OptionalText(build, field) is { } value && AzureSnapshot.ExactTime(value) > cutoff;

    private static (JsonObject Row, JsonObject Detail) Normalize(JsonObject build, JsonObject lane)
    {
        var id = Number(build, "id");
        var source = Text(lane, "source_id");
        var queue = Text(build, "queueTime");
        var start = OptionalText(build, "startTime");
        var finish = OptionalText(build, "finishTime");
        var rawStatus = Text(build, "status");
        var rawResult = OptionalText(build, "result");
        var status = rawStatus switch
        {
            "notStarted" => "queued",
            "postponed" => "waiting",
            "inProgress" or "cancelling" => "in_progress",
            "completed" => "completed",
            _ => throw new InvalidDataException($"Unknown Azure status on build {id}."),
        };
        var conclusion = rawResult switch
        {
            null or "none" => null,
            "succeeded" or "partiallySucceeded" => "success",
            "failed" => "failure",
            "canceled" => "cancelled",
            _ => throw new InvalidDataException($"Unknown Azure result on build {id}."),
        };
        Require((status == "completed") == (conclusion is not null), $"Inconsistent Azure outcome on build {id}.");
        return (new JsonObject
        {
            ["branch"] = Text(lane, "branch"), ["counted"] = conclusion is "success" or "failure",
            ["created_at"] = AzureSnapshot.Stamp(AzureSnapshot.ExactTime(queue)), ["event"] = "build",
            ["final_conclusion"] = conclusion, ["final_status"] = status, ["id"] = id,
            ["identity"] = FormattableString.Invariant($"{source}:{id}"),
            ["initial_attempt"] = conclusion is null ? null : 1, ["initial_completed_at"] = NormalizeTime(finish),
            ["initial_conclusion"] = conclusion, ["initial_started_at"] = NormalizeTime(start),
            ["lane_id"] = Text(lane, "id"), ["latest_attempt"] = 1, ["raw_reason"] = Text(build, "reason"),
            ["raw_result"] = rawResult, ["raw_status"] = rawStatus, ["rerun_actor"] = null,
            ["source"] = "azure-devops", ["source_id"] = source, ["workflow"] = null,
            ["url"] = FormattableString.Invariant($"{AzureSnapshot.ApiBase}_build/results?buildId={id}"),
        }, new JsonObject
        {
            ["build_number"] = OptionalText(build, "buildNumber"), ["source_version"] = OptionalText(build, "sourceVersion"),
            ["azure_times"] = new JsonObject { ["queue"] = queue, ["start"] = start, ["finish"] = finish },
        });
    }

    private static string? NormalizeTime(string? time) => time is null ? null : AzureSnapshot.Stamp(AzureSnapshot.ExactTime(time));

    private static (JsonObject Evidence, JsonObject Detail) ReadTimeline(JsonObject timeline, JsonObject row, DateTimeOffset cutoff)
    {
        var timelineId = ReadGuid(timeline, "id");
        var scopes = new HashSet<(string Kind, long Attempt, string RecordId, string TimelineId)>();
        List<string> failedStages = [];
        List<string> failedJobs = [];
        foreach (var node in Array(timeline, "records"))
        {
            var record = AsObject(node);
            var type = Text(record, "type");
            if (type is not ("Stage" or "Job"))
            {
                continue;
            }
            // Retry and result evidence comes from the latest record, not a historical view of the timeline.
            // See https://learn.microsoft.com/en-us/rest/api/azure/devops/build/timeline/get?view=azure-devops-rest-7.1#timelinerecord
            if (IsAfterCutoff(record, "startTime", cutoff) || IsAfterCutoff(record, "finishTime", cutoff) ||
                IsAfterCutoff(record, "lastModified", cutoff))
            {
                throw new InvalidDataException($"Azure build {Number(row, "id")} has timeline evidence newer than the collection cutoff. Collect again.");
            }
            var kind = type == "Stage" ? "stage" : "job";
            var current = Number(record, "attempt");
            AddScope(kind, current, ReadGuid(record, "id"), timelineId);
            if (record["previousAttempts"] is not null)
            {
                foreach (var attempt in Array(record, "previousAttempts"))
                {
                    var previous = AsObject(attempt);
                    AddScope(kind, Number(previous, "attempt"), ReadGuid(previous, "recordId"), ReadGuid(previous, "timelineId"));
                }
            }
            if (OptionalText(record, "result") == "failed")
            {
                (kind == "stage" ? failedStages : failedJobs).Add(Text(record, "name"));
            }
        }

        var retryScopes = new JsonArray(scopes.OrderBy(scope => scope.Kind, StringComparer.Ordinal)
            .ThenBy(scope => scope.Attempt).ThenBy(scope => scope.RecordId, StringComparer.Ordinal)
            .ThenBy(scope => scope.TimelineId, StringComparer.Ordinal)
            .Select(scope => new JsonObject
            {
                ["kind"] = scope.Kind, ["attempt"] = scope.Attempt, ["record_id"] = scope.RecordId, ["timeline_id"] = scope.TimelineId,
            }).ToArray());
        var evidence = new JsonObject
        {
            ["failed_test_cases"] = 0, ["kind"] = "other", ["observed_at"] = AzureSnapshot.Stamp(cutoff), ["parser_version"] = 3,
            ["reason"] = "no_recognized_result_files", ["result_identity"] = s_noTestResults,
            ["retry_count"] = scopes.Count == 0 ? 0 : scopes.Max(scope => scope.Attempt) - 1,
            ["retry_scopes"] = retryScopes, ["run_id"] = Number(row, "id"), ["selection_policy_version"] = 2,
        };
        foreach (var field in s_linkFields)
        {
            evidence.Add(field, row[field]?.DeepClone());
        }
        return (evidence, new JsonObject
        {
            ["timeline_id"] = timelineId, ["failed_stages"] = Names(failedStages), ["failed_jobs"] = Names(failedJobs),
            ["test_runs"] = new JsonArray(), ["failed_tests"] = new JsonArray(),
        });

        void AddScope(string kind, long attempt, string recordId, string scopeTimeline)
        {
            if (attempt > 1)
            {
                scopes.Add((kind, attempt, recordId, scopeTimeline));
            }
        }
    }

    private static JsonArray Names(List<string> values) => new(values.Order(StringComparer.Ordinal).Select(value => JsonValue.Create(value)).ToArray());

    private static string ReadGuid(JsonObject value, string field) =>
        Guid.TryParseExact(Text(value, field), "D", out var guid) && guid != Guid.Empty
            ? guid.ToString("D") : throw new InvalidDataException($"Invalid Azure timeline {field}.");
}
