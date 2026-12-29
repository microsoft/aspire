// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace CiHealth;

internal static partial class GitHubEvidence
{
    private const int ParserVersion = 3;
    private const int SelectionPolicyVersion = 2;
    private static readonly string[] s_reportTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mmK",
    ];
    private static readonly string[] s_attemptFields = ["identity", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at"];
    private static readonly string[] s_publishedFields =
    [
        "run_id", "identity", "lane_id", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at",
        "observed_at", "retry_count", "artifact_identity", "parser_version", "selection_policy_version", "kind",
        "reason", "failed_test_cases", "failed_test_cases_lower_bound", "incomplete_reasons",
    ];

    public static async Task<JsonObject?> CollectAsync(
        JsonObject run,
        JsonObject? existing,
        string observedAt,
        Func<long, CancellationToken, Task<JsonArray>> listArtifacts,
        Func<long, string, long, CancellationToken, Task<long>> downloadArtifact,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runId = Integer(run["id"]) ?? throw new InvalidDataException("Missing GitHub run ID.");
        var cached = existing is not null &&
            Integer(existing["run_id"]) == runId &&
            Integer(existing["parser_version"]) == ParserVersion &&
            Integer(existing["selection_policy_version"]) == SelectionPolicyVersion &&
            JsonNode.DeepEquals(existing["identity"], run["identity"]) &&
            Integer(existing["initial_attempt"]) == Integer(run["initial_attempt"]) ? existing : null;
        var sameWindow = cached is not null &&
            JsonNode.DeepEquals(cached["initial_started_at"], run["initial_started_at"]) &&
            JsonNode.DeepEquals(cached["initial_completed_at"], run["initial_completed_at"]);
        var carried = run["source_refresh"] is not null;
        if (carried && cached is not null && sameWindow && JsonNode.DeepEquals(cached["created_at"], run["created_at"]) &&
            JsonNode.DeepEquals(cached["lane_id"], run["lane_id"]))
        {
            return PublishedCopy(cached);
        }

        if (!carried && cached is not null && sameWindow && Integer(cached["failed_test_cases"]) == 0 &&
            Integer(cached["retry_count"]) >= 3 &&
            HasReason(cached, "missing_artifact"))
        {
            var negative = PublishedCopy(cached);
            negative["lane_id"] = run["lane_id"]?.DeepClone();
            negative["created_at"] = run["created_at"]?.DeepClone();
            return negative;
        }

        var listed = new JsonArray();
        if (!carried)
        {
            try
            {
                listed = await listArtifacts(runId, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var started = Timestamp(Text(run["initial_started_at"]));
        var completed = Timestamp(Text(run["initial_completed_at"]));
        var window = started is { } start && completed is { } end && start <= end
            ? new AttemptWindow(start.AddMinutes(-5), end.AddMinutes(5))
            : (AttemptWindow?)null;
        var artifacts = window is null ? [] : SelectArtifacts(listed, runId, Text(run["workflow"]));
        var digest = ArtifactIdentity(artifacts, window);
        var now = Timestamp(observedAt) ?? throw new InvalidDataException("Missing evidence observation timestamp.");
        var sameArtifacts = Text(cached?["artifact_identity"]) == digest;
        var priorRetries = Integer(cached?["retry_count"]) ?? 0;
        if (cached is not null && sameArtifacts && sameWindow && !NeedsRetry(cached, priorRetries, completed, now))
        {
            var reused = PublishedCopy(cached);
            reused["artifact_identity"] = digest;
            reused["lane_id"] = run["lane_id"]?.DeepClone();
            reused["created_at"] = run["created_at"]?.DeepClone();
            return reused;
        }

        var (evidence, verifiedAggregate) = await InspectArtifactsAsync(artifacts, window, runId,
            Integer(run["initial_attempt"]), Integer(run["latest_attempt"]) > 1, downloadArtifact,
            timeProvider ?? TimeProvider.System, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var currentReasons = evidence["incomplete_reasons"]?.AsArray();
        // If the current aggregate verifies the selected attempt, a digest
        // change consisting only of later additions does not imply lost evidence.
        var possibleArtifactLoss = !sameArtifacts &&
            !(verifiedAggregate && window is { } verifiedWindow && cached is not null &&
                Integer(cached["failed_test_cases"]) <= Integer(evidence["failed_test_cases"]) &&
                Text(cached["artifact_identity"]) == ArtifactIdentity(artifacts.Where(artifact =>
                    !verifiedWindow.EndsBefore(Text(artifact["created_at"]))).ToArray(), verifiedWindow));
        // A changed listing can omit an artifact entirely. A clean read of
        // the surviving archives cannot disprove failures they don't contain.
        if (ReuseVerifiedFailure() is { } retained &&
            (currentReasons is { Count: > 0 } || possibleArtifactLoss || HasReason(retained, "missing_artifact")))
        {
            var reasons = new SortedSet<string>(currentReasons is { Count: > 0 }
                ? currentReasons.Select(node => node!.GetValue<string>()) : [], StringComparer.Ordinal);
            // The digest doesn't identify which artifacts changed. Preserve
            // possible loss even if the surviving archives count more failures.
            if (possibleArtifactLoss || HasReason(retained, "missing_artifact"))
            {
                reasons.Add("missing_artifact");
            }
            if (Integer(retained["failed_test_cases"]) > Integer(evidence["failed_test_cases"]))
            {
                if (retained["incomplete_reasons"] is JsonArray priorReasons)
                {
                    reasons.UnionWith(priorReasons.Select(node => node!.GetValue<string>()));
                }
                evidence["kind"] = "test";
                evidence["reason"] = "structured_failed_test";
                evidence["failed_test_cases"] = retained["failed_test_cases"]!.DeepClone();
            }
            WithCompleteness(evidence, reasons);
        }
        evidence["run_id"] = runId;
        evidence["lane_id"] = run["lane_id"]?.DeepClone();
        foreach (var field in s_attemptFields)
        {
            evidence[field] = run[field]?.DeepClone();
        }

        evidence["observed_at"] = now.ToUniversalTime().ToString(now.Ticks % TimeSpan.TicksPerSecond == 0
            ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);
        evidence["retry_count"] = sameArtifacts ? priorRetries + 1 : 1L;
        evidence["artifact_identity"] = digest;
        evidence["parser_version"] = ParserVersion;
        evidence["selection_policy_version"] = SelectionPolicyVersion;
        return evidence;

        JsonObject? ReuseVerifiedFailure()
        {
            if (!sameWindow || cached is null || Text(cached["reason"]) != "structured_failed_test")
            {
                return null;
            }
            var retained = PublishedCopy(cached);
            retained["lane_id"] = run["lane_id"]?.DeepClone();
            retained["created_at"] = run["created_at"]?.DeepClone();
            return retained;
        }
    }

    private static JsonObject PublishedCopy(JsonObject evidence) =>
        new(s_publishedFields.Where(evidence.ContainsKey).Select(field => KeyValuePair.Create(field, evidence[field]?.DeepClone())));

    internal static bool NeedsRetry(JsonObject cached, long retries, DateTimeOffset? completed, DateTimeOffset now)
    {
        if (retries >= 3)
        {
            return false;
        }

        return HasReason(cached, "collection_time_limit") || HasReason(cached, "malformed_archive") ||
            (completed is { } end && now - end < TimeSpan.FromHours(24) &&
             (HasReason(cached, "missing_artifact") || HasReason(cached, "expired_artifact") ||
              HasReason(cached, "artifact_outside_attempt") || HasReason(cached, "unverifiable_provenance") ||
              HasReason(cached, "missing_attempt_window")));
    }

    private static bool HasReason(JsonObject evidence, string reason) =>
        Text(evidence["reason"]) == reason || (evidence["incomplete_reasons"] as JsonArray)?.Any(node => Text(node) == reason) == true;

    private static JsonObject[] SelectArtifacts(JsonArray listed, long runId, string? workflow) =>
        listed.Select(node => node as JsonObject ?? throw new InvalidDataException("Invalid GitHub artifact metadata."))
            .Where(artifact => artifact["workflow_run"] is null ||
                artifact["workflow_run"] is JsonObject associatedRun &&
                (associatedRun["id"] is null || Integer(associatedRun["id"]) == runId))
            .Where(artifact => Priority(artifact) == 1 ||
                (Priority(artifact) == 0 && workflow != "tests-outerloop.yml"))
            .OrderBy(Priority)
            .ThenBy(artifact => Text(artifact["created_at"]), StringComparer.Ordinal)
            .ThenBy(artifact => Integer(artifact["id"]))
            .ToArray();

    private static int Priority(JsonObject artifact) => Text(artifact["name"]) switch
    {
        { } name when name.Equals("all-testresults", StringComparison.OrdinalIgnoreCase) => 0,
        { } name when name.StartsWith("logs-", StringComparison.OrdinalIgnoreCase) => 1,
        _ => 2,
    };

    private static bool IsInfrastructureArtifact(string? name) =>
        string.Equals(name, "logs-enumerate-tests-linux", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "logs-enumerate-tests-windows", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "logs-enumerate-tests-macos", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "logs-runsheet", StringComparison.OrdinalIgnoreCase);

    private static string ArtifactIdentity(JsonObject[] artifacts, AttemptWindow? window)
    {
        // GitHub workflow_run metadata uses ASCII field names and integer IDs. Both
        // lists are ordered by Python's ASCII-escaped JSON bytes, not by numeric IDs.
        var values = artifacts.Select(artifact => CanonicalText(artifact["workflow_run"])).ToArray();
        var distinct = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var indices = distinct.Select((value, index) => (value, index))
            .ToDictionary(pair => pair.value, pair => pair.index, StringComparer.Ordinal);
        var rows = artifacts.Select((artifact, index) => CanonicalText(new JsonArray(
            artifact["id"]?.DeepClone(), artifact["name"]?.DeepClone(), artifact["size_in_bytes"]?.DeepClone(),
            artifact["created_at"]?.DeepClone(), artifact["updated_at"]?.DeepClone(), artifact["expired"]?.DeepClone(),
            artifact["digest"]?.DeepClone(), JsonValue.Create(indices[values[index]]),
            JsonValue.Create(window?.Contains(Text(artifact["created_at"])) == true)))).Order(StringComparer.Ordinal);
        var metadata = $"{{\"artifacts\":[{string.Join(',', rows)}],\"workflow_run_metadata\":[{string.Join(',', distinct)}]}}";
        return Sha256(Encoding.ASCII.GetBytes(metadata));
    }

    private static string CanonicalText(JsonNode? node) => Encoding.ASCII.GetString(SeedCodec.Canonicalize(node));

    private static string Sha256(byte[] value) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(value));

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Integer(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<long>(out var number) ? number : value.TryGetValue<int>(out var integer) ? integer : null
        : null;

    private static DateTimeOffset? Timestamp(string? timestamp)
    {
        // Do not let DateTimeOffset supply a local offset for an unqualified
        // report timestamp like 2026-12-14T12:02:00.
        if (timestamp is not { Length: >= 17 })
        {
            return null;
        }
        var offset = timestamp.EndsWith('Z') ? timestamp.Length - 1 : timestamp.LastIndexOfAny(['+', '-']);
        if (offset < 16)
        {
            return null;
        }
        if (timestamp[offset] != 'Z')
        {
            var zoneLength = timestamp.Length - offset;
            if (zoneLength == 3)
            {
                timestamp += ":00";
            }
            else if (zoneLength == 5)
            {
                timestamp = timestamp.Insert(offset + 3, ":");
            }
        }
        // Python normalizes report fractions to microseconds before the window check.
        var point = timestamp.IndexOf('.', 16);
        if (point >= 0 && offset - point > 7 &&
            timestamp.AsSpan(point + 1, offset - point - 1).IndexOfAnyExceptInRange('0', '9') < 0)
        {
            timestamp = timestamp.Remove(point + 7, offset - point - 7);
        }
        return DateTimeOffset.TryParseExact(timestamp, s_reportTimeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    private static JsonObject Evidence(string reason, int failures) => new()
    {
        ["kind"] = failures > 0 ? "test" : "other",
        ["reason"] = reason,
        ["failed_test_cases"] = failures,
    };

    private readonly record struct AttemptWindow(DateTimeOffset Start, DateTimeOffset End)
    {
        public bool Contains(string? timestamp) => Timestamp(timestamp) is { } parsed && parsed >= Start && parsed <= End;
        public bool EndsBefore(string? timestamp) => Timestamp(timestamp) is { } parsed && parsed > End;
    }
}
