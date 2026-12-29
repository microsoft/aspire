// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CiHealth;

internal static class SeedValidation
{
    internal const int EnvelopeVersion = 3;
    internal const int StateVersion = 6;
    internal const int EvidenceVersion = 3;
    private const int MaxRetryScopes = 1_000;

    private static readonly string[] s_sourceFields = ["evidence_parser_version", "graph_history_days", "pr_ci", "rolling_window_days"];
    private static readonly string[] s_recordFields =
    [
        "branch", "counted", "created_at", "event", "final_conclusion", "final_status", "id", "identity",
        "initial_attempt", "initial_completed_at", "initial_conclusion", "initial_started_at", "lane_id",
        "latest_attempt", "raw_reason", "raw_result", "rerun_actor", "source", "source_id", "url", "workflow",
    ];
    private static readonly string[] s_evidenceFields =
    [
        "created_at", "failed_test_cases", "identity", "initial_attempt", "initial_completed_at",
        "initial_started_at", "kind", "lane_id", "observed_at", "parser_version", "reason", "retry_count",
        "run_id", "selection_policy_version",
    ];
    private static readonly string[] s_linkFields = ["identity", "lane_id", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at"];
    private static readonly HashSet<string> s_reasons =
    [
        "archive_entry_limit", "archive_entry_size_limit", "archive_size_limit", "archive_uncompressed_size_limit",
        "artifact_download_failed", "artifact_outside_attempt", "collection_time_limit", "expired_artifact", "malformed_archive", "malformed_result",
        "missing_artifact", "missing_attempt_window", "no_failed_test", "no_recognized_result_files",
        "report_complexity_limit", "structured_failed_test", "unverifiable_provenance",
    ];

    public static void Validate(JsonObject envelope, string repository, DateTimeOffset now)
    {
        RequireFields(envelope, ["schema_version", "identity", "collected_at", "state", "sha256"]);
        Require(Number(envelope, "schema_version") == EnvelopeVersion, "Unsupported seed schema.");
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
        RequireFields(pr, ["attempt_one_population", "event", "id", "provider", "source_id", "workflow"]);
        ValidateLaneId(pr);
        ValidateGitHubLane(pr, repository);
        Require(Text(pr, "event") == "pull_request" && Boolean(pr, "attempt_one_population"), "Invalid PR population.");

        var state = Object(envelope, "state");
        RequireFields(state, ["schema_version", "identity", "coverage", "release_discovery", "records", "pr_ci_records", "evidence"]);
        Require(Number(state, "schema_version") == StateVersion, "Unsupported seed state schema.");
        var stateIdentity = Object(state, "identity");
        RequireFields(stateIdentity, [.. s_sourceFields, "lanes"]);
        Require(s_sourceFields.All(field => JsonNode.DeepEquals(source[field], stateIdentity[field])), "Seed source identity does not match its state.");
        var lanes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var populations = Array(stateIdentity, "lanes");
        Require(populations.Count > 0, "Seed has no delivery lanes.");
        foreach (var node in populations)
        {
            var lane = AsObject(node);
            ValidateDeliveryLane(lane, repository);
            var id = Text(lane, "id");
            Require(id != Text(pr, "id") && lanes.TryAdd(id, lane), "Duplicate seed lane.");
        }

        var prLanes = new Dictionary<string, JsonObject>(StringComparer.Ordinal) { [Text(pr, "id")] = pr };
        var coverage = ValidateCoverage(Object(state, "coverage"), [.. lanes.Keys, .. prLanes.Keys], cutoff, retention);
        ValidateReleaseDiscovery(Object(state, "release_discovery"), repository, cutoffDate);
        var delivery = Array(state, "records");
        var pullRequests = Array(state, "pr_ci_records");
        Require(delivery.Count + pullRequests.Count <= 100_000, "Seed exceeds its record count limit.");
        var evidenceRows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        ValidateRecords(delivery, lanes, coverage, identities, cutoff, retention, evidenceRows, pullRequests: false);
        ValidateRecords(pullRequests, prLanes, coverage, identities, cutoff, retention, evidenceRows, pullRequests: true);

        var evidence = Object(state, "evidence");
        RequireFields(evidence, ["attempts", "parser_version", "schema_version", "selection_policy_version"]);
        ValidateEvidenceVersions(evidence);
        Require(Number(evidence, "schema_version") == EvidenceVersion, "Unsupported evidence cache schema.");
        var attempts = Object(evidence, "attempts");
        Require(attempts.Count <= 25_000, "Seed exceeds its evidence count limit.");
        foreach (var (key, node) in attempts)
        {
            Require(evidenceRows.TryGetValue(key, out var run), "Evidence does not correspond to an eligible run attempt.");
            ValidateEvidence(AsObject(node), run!, cutoff);
        }
    }

    private static void ValidateLaneId(JsonObject lane) =>
        Require(Matches(Text(lane, "id"), "[a-z0-9][a-z0-9-]{0,127}"), "Invalid seed lane ID.");

    private static void ValidateGitHubLane(JsonObject lane, string repository)
    {
        Require(Text(lane, "provider") == "github-actions" &&
            Text(lane, "source_id") == $"github:{repository}" &&
            Matches(Text(lane, "workflow"), @"[\w.-]+\.ya?ml") &&
            Matches(Text(lane, "event"), "[a-z_]+"), "Invalid GitHub lane identity.");
    }

    private static void ValidateDeliveryLane(JsonObject lane, string repository)
    {
        RequireFields(lane, ["branch", "definition_id", "definition_name", "diagnostics", "eligible_reasons",
            "event", "id", "organization", "project", "provider", "source_id", "workflow"]);
        ValidateLaneId(lane);
        Require(ValidBranch(Text(lane, "branch")), "Invalid delivery population branch.");
        _ = Boolean(lane, "diagnostics");
        var reasons = Array(lane, "eligible_reasons");
        if (Text(lane, "provider") == "github-actions")
        {
            ValidateGitHubLane(lane, repository);
            Require(Text(lane, "event") != "pull_request" && lane["definition_id"] is null && lane["definition_name"] is null &&
                lane["organization"] is null && lane["project"] is null && reasons.Count == 0, "Invalid GitHub delivery population.");
            return;
        }

        var path = AzurePath(lane);
        var definition = Number(lane, "definition_id");
        var distinctReasons = new HashSet<string>(StringComparer.Ordinal);
        Require(Text(lane, "provider") == "azure-devops" && Text(lane, "event") == "build" && lane["workflow"] is null &&
            Text(lane, "source_id") == FormattableString.Invariant($"azure:{path}/{definition}") &&
            reasons.Count > 0 && reasons.All(node => IsAzureReason(AsText(node)) && distinctReasons.Add(AsText(node))),
            "Invalid Azure delivery population.");
        Require(OptionalText(lane, "definition_name") is null or { Length: > 0 }, "Invalid Azure definition name.");
    }

    private static string AzurePath(JsonObject lane) => $"{AzureSlug(Text(lane, "organization"))}/{AzureSlug(Text(lane, "project"))}";

    private static string AzureSlug(string value)
    {
        Require(!string.IsNullOrWhiteSpace(value) && value == value.Trim() && value is not "." and not ".." &&
            !value.Any(character => char.IsControl(character) || character is '/' or '\\'), "Invalid Azure source path.");
        return Uri.EscapeDataString(value.ToLowerInvariant()).ToLowerInvariant();
    }

    private static bool IsAzureReason(string value) => value is "manual" or "individualCI" or "batchedCI" or
        "schedule" or "scheduleForced" or "userCreated" or "validateShelveset" or "checkInShelveset" or
        "pullRequest" or "buildCompletion" or "resourceTrigger";

    internal static Dictionary<string, Dictionary<DateOnly, DateTimeOffset>> ValidateCoverage(
        JsonObject coverage, string[] laneIds, DateTimeOffset cutoff, long retention)
    {
        RequireFields(coverage, laneIds);
        var datesByLane = new Dictionary<string, Dictionary<DateOnly, DateTimeOffset>>(StringComparer.Ordinal);
        var cutoffDate = DateOnly.FromDateTime(cutoff.UtcDateTime);
        foreach (var (id, value) in coverage)
        {
            var lane = AsObject(value);
            RequireFields(lane, ["last_full_reconciliation", "date_observed_at"]);
            if (OptionalText(lane, "last_full_reconciliation") is { } reconciliation)
            {
                Require(Day(reconciliation) <= cutoffDate, "Invalid reconciliation date.");
            }
            var observed = Object(lane, "date_observed_at");
            var dates = new Dictionary<DateOnly, DateTimeOffset>();
            foreach (var (text, _) in observed)
            {
                var date = ValidateRetainedDate(text, cutoffDate, retention);
                var stamp = Timestamp(observed, text);
                Require(DateOnly.FromDateTime(stamp.UtcDateTime) >= date && stamp <= cutoff, "Invalid lane observation timestamp.");
                dates.Add(date, stamp);
            }
            datesByLane.Add(id, dates);
        }
        return datesByLane;
    }

    private static void ValidateReleaseDiscovery(JsonObject discovery, string repository, DateOnly cutoff)
    {
        foreach (var (key, node) in discovery)
        {
            Require(key.Split(':') is ["github", var repo, var workflow, var @event, "release/*"] &&
                repo == repository && Matches(workflow, @"[\w.-]+\.ya?ml") && Matches(@event, "[a-z_]+") &&
                @event != "pull_request", "Invalid GitHub release discovery key.");
            var range = AsObject(node);
            RequireFields(range, ["start", "through"]);
            var through = Day(Text(range, "through"));
            Require(Day(Text(range, "start")) <= through && through <= cutoff, "Invalid release discovery range.");
        }
    }

    internal static void ValidateRecords(JsonArray records, Dictionary<string, JsonObject> lanes,
        Dictionary<string, Dictionary<DateOnly, DateTimeOffset>> coverage, HashSet<string> identities,
        DateTimeOffset cutoff, long retention, Dictionary<string, JsonObject> evidenceRows, bool pullRequests)
    {
        var cutoffDate = DateOnly.FromDateTime(cutoff.UtcDateTime);
        foreach (var node in records)
        {
            var record = AsObject(node);
            var laneId = Text(record, "lane_id");
            if (!lanes.TryGetValue(laneId, out var lane))
            {
                throw new InvalidDataException("Run does not belong to a seed lane.");
            }
            var provider = Text(lane, "provider");
            var azure = provider == "azure-devops";
            RequireFields(record, azure ? [.. s_recordFields, "raw_status"] : s_recordFields, "source_refresh");
            var identity = Text(record, "identity");
            var id = Number(record, "id");
            var sourceId = Text(lane, "source_id");
            Require(Text(record, "source") == provider && Text(record, "source_id") == sourceId &&
                identity == FormattableString.Invariant($"{sourceId}:{id}") && identities.Add(identity), "Invalid or duplicate run identity.");
            var branch = OptionalText(record, "branch");
            Require(OptionalText(record, "workflow") == OptionalText(lane, "workflow") && Text(record, "event") == Text(lane, "event") &&
                (lane["branch"] is null || branch == Text(lane, "branch")) &&
                (branch is null || ValidBranch(branch)), "Run does not match its population.");
            var created = Timestamp(record, "created_at");
            var createdDate = DateOnly.FromDateTime(created.UtcDateTime);
            Require(created <= cutoff && cutoffDate.DayNumber - createdDate.DayNumber < retention &&
                (record.ContainsKey("source_refresh") ||
                 (coverage[laneId].TryGetValue(createdDate, out var observed) && created <= observed)),
                "Run falls outside its lane's populated dates.");
            var latest = Number(record, "latest_attempt");
            var initial = record["initial_attempt"] is null ? (long?)null : Number(record, "initial_attempt", maximum: latest);
            var counted = Boolean(record, "counted");
            var initialConclusion = OptionalText(record, "initial_conclusion");
            if (azure)
            {
                ValidateAzureRun(record, lane, id, latest, initial, initialConclusion, counted);
            }
            else
            {
                var final = OptionalText(record, "final_conclusion");
                var status = Text(record, "final_status");
                Require(Text(record, "url") == FormattableString.Invariant($"https://github.com/{sourceId["github:".Length..]}/actions/runs/{id}") &&
                    Text(record, "raw_reason") == Text(lane, "event") && OptionalText(record, "raw_result") == final,
                    "Invalid GitHub run URL or raw outcome.");
                Require(ValidConclusion(initialConclusion) && ValidConclusion(final) &&
                    (status is "completed" or "in_progress" or "pending" or "queued" or "requested" or "waiting") &&
                    (status == "completed" || final is null) &&
                    (!counted || (initial is not null && initialConclusion is "success" or "failure")) &&
                    (!pullRequests || initial == 1), "Invalid GitHub run outcome.");
                Require(OptionalText(record, "rerun_actor") is null or "github-actions[bot]", "Invalid run actor.");
            }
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
                    created <= Timestamp(refresh, "first_missing_at") &&
                    Timestamp(refresh, "first_missing_at") <= Timestamp(refresh, "last_missing_at") &&
                    Timestamp(refresh, "last_missing_at") <= cutoff,
                    "Invalid carried-forward run provenance.");
                if (OptionalText(refresh, "last_verified_full_refresh") is { } lastVerified)
                {
                    Require(Day(lastVerified) <= DateOnly.FromDateTime(Timestamp(refresh, "first_missing_at").UtcDateTime),
                        "Invalid last verified date.");
                }
            }
            if (azure && Text(record, "final_status") == "completed")
            {
                evidenceRows.Add($"{identity}:1", record);
            }
            else if (!azure && counted && initialConclusion == "failure")
            {
                evidenceRows.Add(FormattableString.Invariant($"{identity}:{initial}"), record);
            }
        }
    }

    private static void ValidateAzureRun(JsonObject run, JsonObject lane, long id, long latest, long? initial,
        string? initialConclusion, bool counted)
    {
        var path = AzurePath(lane);
        Require(Text(run, "url") == FormattableString.Invariant($"https://dev.azure.com/{path}/_build/results?buildId={id}") &&
            Array(lane, "eligible_reasons").Any(reason => AsText(reason) == Text(run, "raw_reason")),
            "Invalid Azure build URL or trigger reason.");
        var status = Text(run, "raw_status") switch
        {
            "notStarted" => "queued",
            "postponed" => "waiting",
            "inProgress" or "cancelling" => "in_progress",
            "completed" => "completed",
            _ => throw new InvalidDataException("Invalid Azure raw status."),
        };
        var rawResult = OptionalText(run, "raw_result");
        var conclusion = rawResult switch
        {
            null or "none" => null,
            "succeeded" or "partiallySucceeded" => "success",
            "failed" => "failure",
            "canceled" => "cancelled",
            _ => throw new InvalidDataException("Invalid Azure raw result."),
        };
        Require(status == Text(run, "final_status") && conclusion == OptionalText(run, "final_conclusion") &&
            (status == "completed") == (conclusion is not null) && counted == (conclusion is "success" or "failure") &&
            latest == 1 && (counted ? initial == 1 : initial is null or 1) &&
            (counted ? initialConclusion == conclusion : initialConclusion is null || initialConclusion == conclusion) &&
            run["rerun_actor"] is null, "Invalid Azure build outcome or attempt.");
    }

    internal static void ValidateEvidence(JsonObject evidence, JsonObject run, DateTimeOffset cutoff)
    {
        var azure = Text(run, "source") == "azure-devops";
        RequireFields(evidence, azure ? [.. s_evidenceFields, "result_identity", "retry_scopes"] : [.. s_evidenceFields, "artifact_identity"],
            "incomplete_reasons", "failed_test_cases_lower_bound");
        ValidateEvidenceVersions(evidence);
        Require(Number(evidence, "run_id") == Number(run, "id") &&
            s_linkFields.All(field => JsonNode.DeepEquals(run[field], evidence[field])), "Evidence run linkage does not match.");
        _ = Number(evidence, "retry_count", minimum: 0);
        _ = Number(evidence, "failed_test_cases", minimum: 0);
        Require(Text(evidence, "kind") is "test" or "other" && s_reasons.Contains(Text(evidence, "reason")) &&
            Matches(Text(evidence, azure ? "result_identity" : "artifact_identity"), "sha256:[0-9a-f]{64}") &&
            Timestamp(evidence, "observed_at") <= cutoff, "Invalid test evidence.");
        if (azure)
        {
            ValidateRetryScopes(Array(evidence, "retry_scopes"));
        }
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

    private static void ValidateRetryScopes(JsonArray scopes)
    {
        Require(scopes.Count <= MaxRetryScopes, "Seed exceeds its Azure retry scope limit.");
        var seen = new HashSet<(string Kind, Guid Timeline, Guid Record, long Attempt)>();
        foreach (var node in scopes)
        {
            var scope = AsObject(node);
            RequireFields(scope, ["kind", "timeline_id", "record_id", "attempt"]);
            var kind = Text(scope, "kind");
            var attempt = Number(scope, "attempt", minimum: 2);
            if (kind is not ("stage" or "job") ||
                !Guid.TryParseExact(Text(scope, "timeline_id"), "D", out var timeline) || timeline == Guid.Empty ||
                !Guid.TryParseExact(Text(scope, "record_id"), "D", out var record) || record == Guid.Empty ||
                !seen.Add((kind, timeline, record, attempt)))
            {
                throw new InvalidDataException("Invalid or duplicate Azure retry scope.");
            }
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

    private static DateOnly ValidateRetainedDate(string value, DateOnly cutoff, long retention)
    {
        var date = Day(value);
        Require(cutoff.DayNumber - date.DayNumber >= 0 && cutoff.DayNumber - date.DayNumber < retention,
            "Seed has a coverage date outside retention.");
        return date;
    }

    private static DateOnly Day(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : throw new InvalidDataException("Invalid seed date.");

    internal static DateTimeOffset Timestamp(JsonObject obj, string field)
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

    internal static void RequireFields(JsonObject obj, string[] required, params string[] optional) =>
        Require(required.All(obj.ContainsKey) && obj.All(pair => required.Contains(pair.Key) || optional.Contains(pair.Key)),
            "Seed contains missing or non-allowlisted fields.");

    internal static JsonObject AsObject(JsonNode? node) =>
        node as JsonObject ?? throw new InvalidDataException("Expected a seed object.");

    internal static JsonObject Object(JsonObject obj, string field) => AsObject(obj[field]);

    internal static JsonArray Array(JsonObject obj, string field) =>
        obj[field] as JsonArray ?? throw new InvalidDataException($"Expected a seed array in {field}.");

    private static string AsText(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String
        ? node.GetValue<string>() : throw new InvalidDataException("Expected a seed string.");

    internal static string Text(JsonObject obj, string field) => AsText(obj[field]);

    internal static string? OptionalText(JsonObject obj, string field) => obj[field] is null ? null : Text(obj, field);

    internal static long Number(JsonObject obj, string field, long minimum = 1, long maximum = long.MaxValue)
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

    internal static bool Boolean(JsonObject obj, string field) => obj[field]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidDataException($"Invalid seed boolean in {field}."),
    };

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
