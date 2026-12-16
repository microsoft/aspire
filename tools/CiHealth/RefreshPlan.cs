// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;

namespace CiHealth;

internal sealed record LaneRefresh(Population Lane, bool Reuse, HashSet<DateOnly> Days);

internal sealed class RefreshPlan
{
    private const int OverlapDays = 3;
    private const int RecheckIntervalDays = 7;
    private const int RecheckDays = 30;

    private readonly SeedConfig _config;
    private readonly JsonObject? _prior;
    private readonly DateOnly[] _retained;
    private readonly DateOnly _lastFull;
    private readonly string _cutoffText;

    public IReadOnlyList<LaneRefresh> Lanes { get; }
    public LaneRefresh PullRequests { get; }
    public JsonObject PriorEvidence { get; }

    public RefreshPlan(SeedConfig config, IReadOnlyList<Population> lanes, JsonObject? priorEnvelope, DateTimeOffset cutoff)
    {
        _config = config;
        _cutoffText = SeedConfig.FormatTime(cutoff);
        _prior = priorEnvelope?["state"]?.AsObject();
        PriorEvidence = _prior?["evidence"]?["attempts"]?.AsObject() ?? new JsonObject();

        var today = DateOnly.FromDateTime(cutoff.UtcDateTime);
        _retained = [.. Enumerable.Range(1 - config.EffectiveRetention, config.EffectiveRetention).Select(today.AddDays)];
        var recheck = _retained.Skip(1).TakeLast(RecheckDays).ToHashSet();
        var priorFull = _prior is null ? today : Date(_prior["last_full_reconciliation"]!);
        var priorIdentity = _prior?["identity"];
        var oldLanes = priorIdentity?["lanes"]?.AsArray().ToDictionary(row => row!["id"]!.GetValue<string>(), StringComparer.Ordinal);
        var fresh = _retained.TakeLast(OverlapDays).ToHashSet();
        fresh.UnionWith(Rows("records").Concat(Rows("pr_ci_records")).Where(row =>
            Text(row, "final_status") != "completed" || RetryEvidence(row, cutoff)).Select(RunDay).Where(_retained.Contains));
        if (today.DayNumber - priorFull.DayNumber >= RecheckIntervalDays)
        {
            fresh.UnionWith(recheck);
        }

        var deliveryCovered = Coverage("complete_dates");
        Lanes = lanes.Select(lane => Plan(lane, oldLanes?.GetValueOrDefault(lane.Id), deliveryCovered)).ToArray();
        PullRequests = Plan(config.PullRequests, priorIdentity?["pr_ci"], Coverage("pr_ci_complete_dates"));

        // Missing/corrupt prior state must not become an implicit cold rebuild.
        // A new lane can backfill, but a refresh that would rebuild every
        // population must be requested explicitly.
        var populations = Lanes.Append(PullRequests).ToArray();
        if (_prior is not null && populations.All(lane => lane.Days.Count == _retained.Length))
        {
            throw new InvalidDataException("Every population would require a full rebuild; use manual rebuild.");
        }
        _lastFull = populations.All(lane => lane.Days.IsSupersetOf(recheck)) ? today : priorFull;

        LaneRefresh Plan(Population lane, JsonNode? oldIdentity, HashSet<DateOnly> coverage)
        {
            var reuse = JsonNode.DeepEquals(oldIdentity, lane.ToIdentity());
            return new LaneRefresh(lane, reuse, (reuse ? _retained.Where(day => fresh.Contains(day) || !coverage.Contains(day)) : _retained).ToHashSet());
        }
    }

    public IReadOnlyList<JsonObject> MergeLane(LaneRefresh lane, IReadOnlyList<JsonObject> observed)
    {
        var refreshedIds = observed.Select(row => Text(row, "identity")).ToHashSet(StringComparer.Ordinal);
        var merged = new List<JsonObject>(observed);
        if (lane.Reuse)
        {
            var population = lane == PullRequests ? "pr_ci_records" : "records";
            foreach (var row in Rows(population))
            {
                var day = RunDay(row);
                if (Text(row, "lane_id") != lane.Lane.Id || day < _retained[0] || day > _retained[^1] || refreshedIds.Contains(Text(row, "identity")))
                {
                    continue;
                }
                if (!lane.Days.Contains(day))
                {
                    merged.Add((JsonObject)row.DeepClone());
                }
                else if (row["counted"]!.GetValue<bool>())
                {
                    // A deleted or temporarily absent counted run still belongs
                    // to the history, but must not look freshly verified.
                    var carried = (JsonObject)row.DeepClone();
                    if (carried["source_refresh"] is JsonObject provenance)
                    {
                        provenance["last_missing_at"] = _cutoffText;
                    }
                    else
                    {
                        var lastVerified = _prior!["last_full_reconciliation"]!;
                        carried["source_refresh"] = new JsonObject
                        {
                            ["status"] = "carried_forward_unverified",
                            ["first_missing_at"] = _cutoffText,
                            ["last_missing_at"] = _cutoffText,
                            ["last_verified_full_refresh"] = Date(lastVerified) >= day ? lastVerified.DeepClone() : null,
                        };
                    }
                    merged.Add(carried);
                }
            }
        }
        return merged;
    }

    public JsonObject Build(IReadOnlyList<JsonObject> delivery, IReadOnlyList<JsonObject> prs, JsonObject evidence)
    {
        var source = _config.SourceIdentity();
        source["lanes"] = new JsonArray(Lanes.Select(lane => (JsonNode)lane.Lane.ToIdentity()).ToArray());
        var dates = new JsonObject();
        foreach (var date in _retained)
        {
            var key = SeedConfig.FormatDate(date);
            dates[key] = PullRequests.Days.Contains(date) && Lanes.All(lane => lane.Days.Contains(date))
                ? JsonValue.Create(_cutoffText) : _prior?["date_observed_at"]?[key]?.DeepClone();
        }
        return new JsonObject
        {
            ["schema_version"] = 2,
            ["collected_at"] = _cutoffText,
            ["identity"] = _config.Identity(),
            ["state"] = new JsonObject
            {
                ["schema_version"] = 5, ["identity"] = source,
                ["last_full_reconciliation"] = SeedConfig.FormatDate(_lastFull), ["date_observed_at"] = dates,
                ["complete_dates"] = DateArray(), ["pr_ci_complete_dates"] = DateArray(),
                ["records"] = Sorted(delivery), ["pr_ci_records"] = Sorted(prs),
                ["evidence"] = new JsonObject
                {
                    ["schema_version"] = 2, ["parser_version"] = 3, ["selection_policy_version"] = 2, ["attempts"] = evidence,
                },
            },
        };

        JsonArray DateArray() => new(_retained.Select(day => (JsonNode?)JsonValue.Create(SeedConfig.FormatDate(day))).ToArray());
        static JsonArray Sorted(IReadOnlyList<JsonObject> records) => new(records
            .OrderBy(row => Text(row, "created_at"), StringComparer.Ordinal)
            .ThenBy(row => row["id"]!.ToJsonString(), StringComparer.Ordinal)
            .Select(row => row.DeepClone()).ToArray());
    }

    private bool RetryEvidence(JsonObject row, DateTimeOffset now)
    {
        if (row["source_refresh"] is not null || PriorEvidence[EvidenceKey(row)] is not JsonObject item ||
            item["retry_count"]!.GetValue<int>() >= 3)
        {
            return false;
        }
        var reason = Text(item, "reason");
        if (reason == "collection_time_limit" || (item["incomplete_reasons"] as JsonArray)?.Any(node =>
                node?.GetValue<string>() == "collection_time_limit") == true)
        {
            return true;
        }
        return (reason is "missing_artifact" or "expired_artifact" or "artifact_outside_attempt" or "unverifiable_provenance" or "missing_attempt_window") &&
            row["initial_completed_at"] is { } completed &&
            now - DateTimeOffset.Parse(completed.GetValue<string>(), CultureInfo.InvariantCulture) < TimeSpan.FromHours(24);
    }

    internal static string EvidenceKey(JsonObject row) => $"{Text(row, "identity")}:{row["initial_attempt"]?.ToJsonString()}";
    internal static DateOnly RunDay(JsonObject row) => DateOnly.ParseExact(Text(row, "created_at")[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly Date(JsonNode value) => DateOnly.ParseExact(value.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private IEnumerable<JsonObject> Rows(string key) => _prior?[key]?.AsArray().OfType<JsonObject>() ?? [];
    private HashSet<DateOnly> Coverage(string key) => _prior?[key]?.AsArray().Select(node => Date(node!)).ToHashSet() ?? [];
    private static string Text(JsonObject row, string name) => row[name]!.GetValue<string>();
}
