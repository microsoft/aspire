// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static CiHealth.SeedValidation;

namespace CiHealth;

internal sealed record AzureReleaseDiscovery(string RepositoryId, string? Branch);

internal static class AzureSnapshot
{
    internal const string Organization = "dnceng";
    internal const string Project = "internal";
    internal const string ApiBase = "https://dev.azure.com/" + Organization + "/" + Project + "/";
    internal const int Retention = 90;
    internal const int Version = 4;
    private const string Main = "azdo-internal-main";
    private const string Index = "azdo-source-index-main";
    private const string ReleasePrefix = "azdo-internal-release-";
    private const string DiscoveryKey = "azure:dnceng/internal/1602:release/*";
    private const string MissingExactTimes = "not_recorded_in_schema_2";

    internal static string? LatestRelease(IEnumerable<string> branches) => branches
        .Select(branch => (Branch: branch, Version: ReleaseVersion(branch)))
        .Where(candidate => candidate.Version is not null)
        .OrderByDescending(candidate => candidate.Version)
        .ThenBy(candidate => candidate.Branch, StringComparer.Ordinal)
        .Select(candidate => candidate.Branch)
        .FirstOrDefault();

    private static (BigInteger Major, BigInteger Minor)? ReleaseVersion(string branch)
    {
        var match = Regex.Match(branch, @"\Arelease/([0-9]+)\.([0-9]+)\z", RegexOptions.NonBacktracking);
        return match.Success
            ? (BigInteger.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), BigInteger.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    internal static JsonArray Populations(string? release)
    {
        var lanes = new JsonArray(Lane(Main, "main"));
        if (release is not null)
        {
            lanes.Add(Lane(ReleasePrefix + release["release/".Length..], release));
        }
        lanes.Add(Lane(Index, "main"));
        return lanes;
    }

    private static JsonObject Lane(string id, string branch)
    {
        var index = id == Index;
        var definition = index ? 1693 : AzureBuildClient.OfficialDefinition;
        return new()
        {
            ["id"] = id, ["branch"] = branch, ["provider"] = "azure-devops", ["organization"] = Organization,
            ["project"] = Project, ["event"] = "build", ["workflow"] = null, ["diagnostics"] = false,
            ["definition_id"] = definition, ["definition_name"] = index ? "microsoft-aspire-source-index" : "microsoft-aspire",
            ["source_id"] = FormattableString.Invariant($"azure:{Organization}/{Project}/{definition}"),
            ["eligible_reasons"] = index ? new JsonArray("schedule") : new JsonArray("batchedCI", "individualCI"),
        };
    }

    internal static JsonArray Lanes(JsonObject snapshot) => Array(Object(Object(snapshot, "state"), "identity"), "lanes");
    internal static DateTimeOffset Start(DateTimeOffset cutoff) => new(cutoff.UtcDateTime.Date.AddDays(1 - Retention));
    internal static string Stamp(DateTimeOffset timestamp) => timestamp.UtcDateTime.ToString(
        timestamp.Microsecond == 0 && timestamp.Millisecond == 0 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'",
        CultureInfo.InvariantCulture);
    private static string Day(DateTimeOffset timestamp) => timestamp.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static DateTimeOffset ExactTime(string value)
    {
        // Azure uses up to seven fractional digits, e.g. 2026-12-23T21:04:26.8566144Z.
        return value.Length is 20 or (>= 22 and <= 28) &&
            DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time : throw new InvalidDataException("Invalid exact Azure UTC timestamp.");
    }

    internal static JsonObject Create(DateTimeOffset cutoff, AzureReleaseDiscovery release, IEnumerable<JsonObject> records, JsonObject attempts, JsonObject details)
    {
        var lanes = Populations(release.Branch);
        var days = new JsonObject();
        for (var day = Start(cutoff); day <= cutoff; day = day.AddDays(1))
        {
            days.Add(Day(day), Stamp(cutoff));
        }
        var coverage = new JsonObject();
        foreach (var node in lanes)
        {
            coverage.Add(Text(AsObject(node), "id"), new JsonObject
            {
                ["date_observed_at"] = days.DeepClone(), ["last_full_reconciliation"] = Day(cutoff),
            });
        }
        return new()
        {
            ["schema_version"] = Version, ["provider"] = "azure-devops", ["organization"] = Organization, ["project"] = Project,
            ["collected_at"] = Stamp(cutoff), ["release_discovery"] = new JsonObject
            {
                [DiscoveryKey] = new JsonObject
                {
                    ["source"] = "azure_repos_refs", ["repository_id"] = release.RepositoryId, ["branch"] = release.Branch,
                },
            },
            ["details"] = details,
            ["state"] = new JsonObject
            {
                ["schema_version"] = StateVersion, ["coverage"] = coverage,
                ["identity"] = new JsonObject { ["history_retention_days"] = Retention, ["lanes"] = lanes },
                ["records"] = new JsonArray(records.OrderBy(row => Timestamp(row, "created_at"))
                    .ThenBy(row => Text(row, "identity"), StringComparer.Ordinal).ToArray()),
                ["evidence"] = new JsonObject
                {
                    ["schema_version"] = EvidenceVersion, ["parser_version"] = 3, ["selection_policy_version"] = 2, ["attempts"] = attempts,
                },
            },
        };
    }

    private static JsonObject LegacyDiscovery(DateTimeOffset cutoff) => new()
    {
        [DiscoveryKey] = new JsonObject { ["start"] = Day(Start(cutoff)), ["through"] = Day(cutoff) },
    };

    internal static AzureReleaseDiscovery ReadReleaseDiscovery(JsonObject snapshot)
    {
        var discovery = Object(snapshot, "release_discovery");
        RequireFields(discovery, [DiscoveryKey]);
        var entry = Object(discovery, DiscoveryKey);
        RequireFields(entry, ["source", "repository_id", "branch"]);
        var repository = Text(entry, "repository_id");
        var branch = OptionalText(entry, "branch");
        Require(Text(entry, "source") == "azure_repos_refs" && repository.Length != 0 &&
            (branch is null || ReleaseVersion(branch) is not null), "Invalid Azure release discovery.");
        return new(repository, branch);
    }

    internal static JsonObject Read(Stream stream, DateTimeOffset now)
    {
        var snapshot = SeedCodec.ReadGzip(stream, out _);
        Validate(snapshot, now);
        if (Number(snapshot, "schema_version") == 3)
        {
            NormalizeLegacyBuildTimes(snapshot);
        }
        return snapshot;
    }

    internal static void RequireNoPostCutoffTransitions(JsonObject snapshot, DateTimeOffset cutoff)
    {
        var details = Object(snapshot, "details");
        foreach (var node in Array(Object(snapshot, "state"), "records"))
        {
            var row = AsObject(node);
            var detail = Object(details, Text(row, "identity"));
            foreach (var (key, field) in new[] { ("start", "initial_started_at"), ("finish", "initial_completed_at") })
            {
                var afterCutoff = detail["azure_times"] is JsonObject times
                    ? OptionalText(times, key) is { } raw && ExactTime(raw) > cutoff
                    : row[field] is not null && Timestamp(row, field) > cutoff;
                if (afterCutoff)
                {
                    throw new InvalidDataException($"Azure snapshot build {key} time exceeds the collection cutoff. Collect again.");
                }
            }
        }
    }

    internal static void Validate(JsonObject snapshot, DateTimeOffset now)
    {
        RequireFields(snapshot, ["schema_version", "provider", "organization", "project", "collected_at", "release_discovery", "state", "details"]);
        var version = Number(snapshot, "schema_version");
        Require(version is 2 or 3 or Version && Text(snapshot, "provider") == "azure-devops" &&
            Text(snapshot, "organization") == Organization && Text(snapshot, "project") == Project, "Unsupported Azure snapshot identity or schema.");
        var cutoff = Timestamp(snapshot, "collected_at");
        Require(cutoff <= now, "Azure snapshot collection timestamp is in the future.");
        AzureReleaseDiscovery? release = null;
        if (version < Version)
        {
            Require(JsonNode.DeepEquals(snapshot["release_discovery"], LegacyDiscovery(cutoff)), "Invalid legacy Azure release discovery.");
        }
        else
        {
            release = ReadReleaseDiscovery(snapshot);
        }
        var state = Object(snapshot, "state");
        RequireFields(state, ["schema_version", "coverage", "identity", "records", "evidence"]);
        var identity = Object(state, "identity");
        RequireFields(identity, ["history_retention_days", "lanes"]);
        Require(Number(state, "schema_version") == StateVersion && Number(identity, "history_retention_days") == Retention,
            "Unsupported Azure snapshot state or retention.");
        var lanes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in Lanes(snapshot))
        {
            var lane = AsObject(node);
            var id = Text(lane, "id");
            var branch = Text(lane, "branch");
            Require(((id is Main or Index && branch == "main") ||
                     (ReleaseVersion(branch) is not null && id == ReleasePrefix + branch["release/".Length..])) &&
                JsonNode.DeepEquals(lane, Lane(id, branch)) && lanes.TryAdd(id, lane), "Invalid or duplicate Azure lane.");
        }
        Require(lanes.ContainsKey(Main) && lanes.ContainsKey(Index), "Azure snapshot is missing a main or source-index lane.");
        if (release is not null)
        {
            var releaseBranches = lanes.Values.Select(lane => Text(lane, "branch")).Where(branch => branch != "main");
            Require(releaseBranches.SequenceEqual(release.Branch is null ? [] : [release.Branch]),
                "Azure release lane differs from the discovered highest release.");
        }
        var coverageNode = Object(state, "coverage");
        var coverage = ValidateCoverage(coverageNode, [.. lanes.Keys], cutoff, Retention);
        Require(coverage.All(pair => pair.Value.Count == Retention && pair.Value.Values.All(value => value == cutoff) &&
            Text(Object(coverageNode, pair.Key), "last_full_reconciliation") == Day(cutoff)), "Incomplete Azure snapshot date coverage.");
        var records = Array(state, "records");
        var eligible = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        HashSet<string> identities = new(StringComparer.Ordinal);
        ValidateRecords(records, lanes, coverage, identities, cutoff, Retention, eligible, pullRequests: false);

        var evidence = Object(state, "evidence");
        RequireFields(evidence, ["attempts", "parser_version", "schema_version", "selection_policy_version"]);
        Require(Number(evidence, "schema_version") == EvidenceVersion && Number(evidence, "parser_version") == 3 &&
            Number(evidence, "selection_policy_version") == 2, "Unsupported Azure evidence versions.");
        var attempts = Object(evidence, "attempts");
        foreach (var (key, node) in attempts)
        {
            var row = eligible.TryGetValue(key, out var value) && value["initial_started_at"] is not null
                ? value : throw new InvalidDataException("Azure evidence refers to a build that did not complete after starting.");
            ValidateEvidence(AsObject(node), row, cutoff);
            var item = AsObject(node);
            var reason = Text(item, "reason");
            Require(reason is "structured_failed_test" or "no_failed_test" or "no_recognized_result_files" &&
                (reason == "no_recognized_result_files") == (Text(item, "kind") == "other") &&
                (reason == "structured_failed_test") == (Number(item, "failed_test_cases", minimum: 0) > 0) &&
                (item.ContainsKey("incomplete_reasons") == item.ContainsKey("failed_test_cases_lower_bound")) &&
                (!item.ContainsKey("incomplete_reasons") || (Boolean(item, "failed_test_cases_lower_bound") &&
                    JsonNode.DeepEquals(item["incomplete_reasons"], new JsonArray("malformed_result")))), "Invalid Azure test classification.");
        }
        Require(eligible.All(pair => pair.Value["initial_started_at"] is null || pair.Value.ContainsKey("source_refresh") || attempts.ContainsKey(pair.Key)),
            "Azure snapshot is missing completed build evidence.");

        var details = Object(snapshot, "details");
        Require(identities.SetEquals(details.Select(pair => pair.Key)), "Azure snapshot details do not match its builds.");
        foreach (var node in records)
        {
            var row = AsObject(node);
            var conclusion = OptionalText(row, "final_conclusion");
            Require(OptionalText(row, "initial_conclusion") == conclusion &&
                (conclusion is null ? row["initial_attempt"] is null : Number(row, "initial_attempt") == 1), "Invalid Azure build attempt.");
            var detail = Object(details, Text(row, "identity"));
            RequireFields(detail, ["build_number", "source_version"], "timeline_id", "failed_stages", "failed_jobs", "test_runs",
                "failed_tests", "v1_updated_at", "azure_times", "azure_times_unavailable");
            if (version == 2)
            {
                Require(!detail.ContainsKey("azure_times") && !detail.ContainsKey("azure_times_unavailable"), "Schema-2 Azure build has exact timestamps.");
                continue;
            }
            if (!detail.ContainsKey("azure_times"))
            {
                Require(row.ContainsKey("source_refresh") && Text(detail, "azure_times_unavailable") == MissingExactTimes,
                    "Azure build is missing exact timestamps.");
                continue;
            }
            Require(!detail.ContainsKey("azure_times_unavailable"), "Azure build has conflicting exact timestamps.");
            var times = Object(detail, "azure_times");
            RequireFields(times, ["queue", "start", "finish"]);
            var queue = ExactTime(Text(times, "queue"));
            Require(queue <= cutoff && (!row.ContainsKey("source_refresh") ||
                queue <= Timestamp(Object(row, "source_refresh"), "first_missing_at")), "Azure build was queued after the observation cutoff.");
            foreach (var (key, field) in new[] { ("queue", "created_at"), ("start", "initial_started_at"), ("finish", "initial_completed_at") })
            {
                var raw = OptionalText(times, key);
                var expected = raw is null ? null : Stamp(ExactTime(raw));
                var actual = OptionalText(row, field);
                Require(expected == actual || (version == 3 && expected is not null && actual is not null &&
                    ExactTime(expected) == Timestamp(row, field)),
                    "Azure exact timestamps disagree with the build record.");
            }
        }
    }

    private static void NormalizeLegacyBuildTimes(JsonObject snapshot)
    {
        var state = Object(snapshot, "state");
        var attempts = Object(Object(state, "evidence"), "attempts");
        foreach (var node in Array(state, "records"))
        {
            var row = AsObject(node);
            var evidence = attempts[$"{Text(row, "identity")}:1"] as JsonObject;
            foreach (var field in new[] { "created_at", "initial_started_at", "initial_completed_at" })
            {
                if (row[field] is not null)
                {
                    var canonical = Stamp(Timestamp(row, field));
                    row[field] = canonical;
                    if (evidence is not null)
                    {
                        evidence[field] = canonical;
                    }
                }
            }
        }
    }

    internal static JsonObject CarryDetail(JsonObject detail, JsonObject prior)
    {
        var copy = (JsonObject)detail.DeepClone();
        if (Number(prior, "schema_version") == 2)
        {
            copy["azure_times_unavailable"] = MissingExactTimes;
        }
        return copy;
    }
}
