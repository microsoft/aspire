// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CiHealth;

internal static class SeedValidation
{
    private static readonly string[] s_sourceFields = ["evidence_parser_version", "graph_history_days", "pr_ci", "rolling_window_days"];
    private static readonly string[] s_recordFields =
    [
        "branch", "counted", "created_at", "event", "final_conclusion", "final_status", "id", "identity",
        "initial_attempt", "initial_completed_at", "initial_conclusion", "initial_started_at", "lane_id",
        "latest_attempt", "rerun_actor", "source", "workflow",
    ];
    private static readonly string[] s_evidenceFields =
    [
        "artifact_identity", "created_at", "failed_test_cases", "identity", "initial_attempt", "initial_completed_at",
        "initial_started_at", "kind", "lane_id", "observed_at", "parser_version", "reason", "retry_count",
        "run_id", "selection_policy_version",
    ];
    private static readonly string[] s_linkFields = ["identity", "lane_id", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at"];
    private static readonly HashSet<string> s_reasons =
    [
        "archive_entry_limit", "archive_entry_size_limit", "archive_size_limit", "archive_uncompressed_size_limit",
        "artifact_outside_attempt", "collection_time_limit", "expired_artifact", "malformed_archive", "malformed_result",
        "missing_artifact", "missing_attempt_window", "no_failed_test", "no_recognized_result_files",
        "structured_failed_test", "unverifiable_provenance",
    ];

    public static void Validate(JsonObject envelope, string repository, DateTimeOffset now)
    {
        RequireFields(envelope, ["schema_version", "identity", "collected_at", "state", "sha256"]);
        Require(Number(envelope, "schema_version") == 2, "Unsupported seed schema.");
        var cutoff = Timestamp(envelope, "collected_at");
        Require(cutoff <= now, "Seed collection timestamp is in the future.");
        var cutoffDate = DateOnly.FromDateTime(cutoff.UtcDateTime);
        var identity = Object(envelope, "identity");
        RequireFields(identity, ["repository", "history_retention_days", "source"]);
        Require(Text(identity, "repository") == repository, "Seed repository does not match.");
        var source = Object(identity, "source");
        RequireFields(source, s_sourceFields);
        Require(Number(source, "evidence_parser_version") == 3, "Unsupported evidence parser version.");
        var retention = Number(identity, "history_retention_days", maximum: int.MaxValue);
        var reportWindow = Number(source, "rolling_window_days", maximum: int.MaxValue);
        var graphWindow = Number(source, "graph_history_days", maximum: int.MaxValue);
        retention = Math.Max(retention, Math.Max(reportWindow * 2, graphWindow + reportWindow - 1));
        var pr = Object(source, "pr_ci");
        RequireFields(pr, ["attempt_one_population", "event", "id", "provider", "workflow"]);
        ValidateLane(pr);
        Require(Text(pr, "event") == "pull_request" && Boolean(pr, "attempt_one_population"), "Invalid PR population.");

        var state = Object(envelope, "state");
        RequireFields(state, ["schema_version", "identity", "last_full_reconciliation", "date_observed_at",
            "complete_dates", "pr_ci_complete_dates", "records", "pr_ci_records", "evidence"]);
        Require(Number(state, "schema_version") == 5, "Unsupported seed state schema.");
        Require(Day(Text(state, "last_full_reconciliation")) <= cutoffDate, "Invalid reconciliation date.");
        var stateIdentity = Object(state, "identity");
        RequireFields(stateIdentity, [.. s_sourceFields, "lanes"]);
        Require(s_sourceFields.All(field => JsonNode.DeepEquals(source[field], stateIdentity[field])), "Seed source identity does not match its state.");
        var lanes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in Array(stateIdentity, "lanes"))
        {
            var lane = AsObject(node);
            RequireFields(lane, ["branch", "definition_id", "definition_name", "diagnostics", "eligible_reasons",
                "event", "id", "organization", "project", "provider", "workflow"]);
            ValidateLane(lane);
            var id = Text(lane, "id");
            Require(id != Text(pr, "id") && lanes.TryAdd(id, lane), "Duplicate seed lane.");
            Require(Text(lane, "event") != "pull_request" && ValidBranch(Text(lane, "branch")), "Invalid delivery population.");
            _ = Boolean(lane, "diagnostics");
            Require(lane["definition_id"] is null && lane["definition_name"] is null && lane["organization"] is null &&
                lane["project"] is null && Array(lane, "eligible_reasons").Count == 0, "Unexpected non-GitHub lane metadata.");
        }
        Require(lanes.Count > 0, "Seed has no delivery lanes.");

        var observedDates = Object(state, "date_observed_at");
        foreach (var (date, stamp) in observedDates)
        {
            ValidateRetainedDate(date, cutoffDate, retention);
            Require(stamp is null || Timestamp(observedDates, date) <= cutoff, "Date observation is newer than collection.");
        }
        var deliveryDates = ParseDates(Array(state, "complete_dates"), cutoffDate, retention);
        var prDates = ParseDates(Array(state, "pr_ci_complete_dates"), cutoffDate, retention);
        var delivery = Array(state, "records");
        var pullRequests = Array(state, "pr_ci_records");
        Require(delivery.Count + pullRequests.Count <= 100_000, "Seed exceeds its record count limit.");
        var failures = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        ValidateRecords(delivery, lanes, deliveryDates, cutoff, failures);
        ValidateRecords(pullRequests, new Dictionary<string, JsonObject> { [Text(pr, "id")] = pr }, prDates, cutoff, failures);

        var evidence = Object(state, "evidence");
        RequireFields(evidence, ["attempts", "parser_version", "schema_version", "selection_policy_version"]);
        ValidateEvidenceVersions(evidence);
        Require(Number(evidence, "schema_version") == 2, "Unsupported evidence cache schema.");
        var attempts = Object(evidence, "attempts");
        Require(attempts.Count <= 25_000, "Seed exceeds its evidence count limit.");
        foreach (var (key, node) in attempts)
        {
            Require(failures.TryGetValue(key, out var failure), "Evidence does not correspond to an initial failure.");
            ValidateEvidence(AsObject(node), failure!, cutoff);
        }
    }

    private static void ValidateLane(JsonObject lane)
    {
        Require(Text(lane, "provider") == "github-actions" &&
            Matches(Text(lane, "id"), "[a-z0-9][a-z0-9-]{0,127}") &&
            Matches(Text(lane, "workflow"), @"[\w.-]+\.ya?ml") &&
            Matches(Text(lane, "event"), "[a-z_]+"), "Invalid GitHub lane identity.");
    }

    private static void ValidateRecords(JsonArray records, Dictionary<string, JsonObject> lanes, HashSet<DateOnly> dates,
        DateTimeOffset cutoff, Dictionary<string, JsonObject> failures)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in records)
        {
            var record = AsObject(node);
            RequireFields(record, s_recordFields, "source_refresh");
            var identity = Text(record, "identity");
            var id = Number(record, "id");
            Require(Text(record, "source") == "github" && identity == FormattableString.Invariant($"github:{id}") &&
                identities.Add(identity), "Invalid or duplicate GitHub run identity.");
            Require(lanes.TryGetValue(Text(record, "lane_id"), out var lane), "Run does not belong to a seed lane.");
            var branch = OptionalText(record, "branch");
            Require(Text(record, "workflow") == Text(lane!, "workflow") && Text(record, "event") == Text(lane!, "event") &&
                (lane!["branch"] is null || branch == Text(lane, "branch")) &&
                (branch is null || ValidBranch(branch)), "Run does not match its GitHub population.");
            var created = Timestamp(record, "created_at");
            Require(created <= cutoff && dates.Contains(DateOnly.FromDateTime(created.UtcDateTime)),
                "Run falls outside its populated dates.");
            var latest = Number(record, "latest_attempt");
            var initial = record["initial_attempt"] is null ? (long?)null : Number(record, "initial_attempt", maximum: latest);
            var counted = Boolean(record, "counted");
            var initialConclusion = OptionalText(record, "initial_conclusion");
            Require(ValidConclusion(initialConclusion) && ValidConclusion(OptionalText(record, "final_conclusion")) &&
                Text(record, "final_status") is "completed" or "in_progress" or "pending" or "queued" or "requested" or "waiting" &&
                (!counted || (initial is not null && initialConclusion is "success" or "failure")), "Invalid run outcome.");
            Require(OptionalText(record, "rerun_actor") is null or "github-actions[bot]", "Invalid run actor.");
            foreach (var field in new[] { "initial_started_at", "initial_completed_at" })
            {
                if (record[field] is not null)
                {
                    _ = Timestamp(record, field);
                }
            }
            if (record.ContainsKey("source_refresh"))
            {
                var refresh = Object(record, "source_refresh");
                RequireFields(refresh, ["status", "first_missing_at", "last_missing_at", "last_verified_full_refresh"]);
                Require(counted && Text(refresh, "status") == "carried_forward_unverified" &&
                    Timestamp(refresh, "first_missing_at") <= Timestamp(refresh, "last_missing_at"),
                    "Invalid carried-forward run provenance.");
                if (OptionalText(refresh, "last_verified_full_refresh") is { } lastVerified)
                {
                    Require(Day(lastVerified) <= DateOnly.FromDateTime(Timestamp(refresh, "first_missing_at").UtcDateTime),
                        "Invalid last verified date.");
                }
            }
            if (counted && initialConclusion == "failure")
            {
                failures[FormattableString.Invariant($"{identity}:{initial}")] = record;
            }
        }
    }

    private static void ValidateEvidence(JsonObject evidence, JsonObject failure, DateTimeOffset cutoff)
    {
        RequireFields(evidence, s_evidenceFields, "incomplete_reasons", "failed_test_cases_lower_bound");
        ValidateEvidenceVersions(evidence);
        Require(Number(evidence, "run_id") == Number(failure, "id") &&
            s_linkFields.All(field => JsonNode.DeepEquals(failure[field], evidence[field])), "Evidence run linkage does not match.");
        _ = Number(evidence, "retry_count", minimum: 0);
        _ = Number(evidence, "failed_test_cases", minimum: 0);
        Require(Text(evidence, "kind") is "test" or "other" && s_reasons.Contains(Text(evidence, "reason")) &&
            Matches(Text(evidence, "artifact_identity"), "sha256:[0-9a-f]{64}") && Timestamp(evidence, "observed_at") <= cutoff,
            "Invalid GitHub test evidence.");
        if (evidence.ContainsKey("incomplete_reasons"))
        {
            Require(Array(evidence, "incomplete_reasons").All(node => node?.GetValueKind() == JsonValueKind.String &&
                s_reasons.Contains(node.GetValue<string>())), "Invalid evidence incompleteness reason.");
        }
        if (evidence.ContainsKey("failed_test_cases_lower_bound"))
        {
            _ = Boolean(evidence, "failed_test_cases_lower_bound");
        }
    }

    private static void ValidateEvidenceVersions(JsonObject evidence) =>
        Require(Number(evidence, "parser_version") == 3 && Number(evidence, "selection_policy_version") == 2,
            "Unsupported evidence parser or selection policy.");

    private static bool ValidConclusion(string? value) => value is null or "action_required" or "cancelled" or "failure" or
        "neutral" or "skipped" or "stale" or "startup_failure" or "success" or "timed_out";

    internal static bool ValidBranch(string value) => Matches(value, @"[^\s~^:?*\[\\\x00-\x1f\x7f]+") &&
        !value.StartsWith("refs/", StringComparison.Ordinal) && !value.StartsWith('-') && !value.EndsWith('.') &&
        !value.Contains("..", StringComparison.Ordinal) && !value.Contains("@{", StringComparison.Ordinal) && value != "@" &&
        value.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));

    private static HashSet<DateOnly> ParseDates(JsonArray values, DateOnly cutoff, long retention)
    {
        var days = new HashSet<DateOnly>();
        foreach (var value in values)
        {
            var date = ValidateRetainedDate(AsText(value), cutoff, retention);
            Require(days.Add(date), "Seed contains duplicate coverage dates.");
        }
        return days;
    }

    private static DateOnly ValidateRetainedDate(string value, DateOnly cutoff, long retention)
    {
        var date = Day(value);
        Require(cutoff.DayNumber - date.DayNumber >= 0 && cutoff.DayNumber - date.DayNumber < retention,
            "Seed has a coverage date outside retention.");
        return date;
    }

    private static DateOnly Day(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : throw new InvalidDataException("Invalid seed date.");

    private static DateTimeOffset Timestamp(JsonObject obj, string field)
    {
        var text = Text(obj, field);
        if (!Matches(text, @"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,6})?(?:Z|\+00:00)") ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
        {
            throw new InvalidDataException($"Invalid seed UTC timestamp in {field}.");
        }
        return value;
    }

    private static bool Matches(string text, string pattern) =>
        Regex.IsMatch(text, $@"\A(?:{pattern})\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static void RequireFields(JsonObject obj, string[] required, params string[] optional) =>
        Require(required.All(obj.ContainsKey) && obj.All(pair => required.Contains(pair.Key) || optional.Contains(pair.Key)),
            "Seed contains missing or non-allowlisted fields.");

    private static JsonObject AsObject(JsonNode? node) =>
        node as JsonObject ?? throw new InvalidDataException("Expected a seed object.");

    private static JsonObject Object(JsonObject obj, string field) => AsObject(obj[field]);

    private static JsonArray Array(JsonObject obj, string field) =>
        obj[field] as JsonArray ?? throw new InvalidDataException($"Expected a seed array in {field}.");

    private static string AsText(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String
        ? node.GetValue<string>() : throw new InvalidDataException("Expected a seed string.");

    private static string Text(JsonObject obj, string field) => AsText(obj[field]);

    private static string? OptionalText(JsonObject obj, string field) => obj[field] is null ? null : Text(obj, field);

    private static long Number(JsonObject obj, string field, long minimum = 1, long maximum = long.MaxValue)
    {
        var value = obj[field];
        if (value?.GetValueKind() == JsonValueKind.Number &&
            long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) &&
            number >= minimum && number <= maximum)
        {
            return number;
        }
        throw new InvalidDataException($"Invalid seed integer in {field}.");
    }

    private static bool Boolean(JsonObject obj, string field) => obj[field]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidDataException($"Invalid seed boolean in {field}."),
    };

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
