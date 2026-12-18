// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;

namespace CiHealth;

internal sealed record LaneRefresh(Population Lane, bool Reuse, HashSet<DateOnly> Days)
{
    public DateOnly? LastFullReconciliation { get; init; }
}

internal sealed class RefreshPlan
{
    private const int OverlapDays = 3;
    private const int RecheckIntervalDays = 7;
    private const int RecheckDays = 30;

    private readonly SeedConfig _config;
    private readonly JsonObject? _prior;
    private readonly DateOnly[] _retained;
    private readonly string _cutoffText;

    public IReadOnlyList<LaneRefresh> Lanes { get; }
    public LaneRefresh PullRequests { get; }
    public JsonObject PriorEvidence { get; }

    public RefreshPlan(SeedConfig config, IReadOnlyList<Population> lanes, JsonObject? priorEnvelope, DateTimeOffset cutoff,
        Func<JsonObject, JsonObject, DateTimeOffset, bool> shouldRetryEvidence)
    {
        _config = config;
        _cutoffText = SeedConfig.FormatTime(cutoff);
        _prior = priorEnvelope?["state"]?.AsObject();
        PriorEvidence = _prior?["evidence"]?["attempts"]?.AsObject() ?? new JsonObject();

        var today = DateOnly.FromDateTime(cutoff.UtcDateTime);
        _retained = [.. Enumerable.Range(1 - config.EffectiveRetention, config.EffectiveRetention).Select(today.AddDays)];
        var recheck = _retained.Skip(1).TakeLast(RecheckDays).ToHashSet();
        var priorIdentity = _prior?["identity"];
        var oldLanes = priorIdentity?["lanes"]?.AsArray().ToDictionary(row => row!["id"]!.GetValue<string>(), StringComparer.Ordinal);
        var retryDays = Rows("records").Concat(Rows("pr_ci_records")).Where(row =>
            Text(row, "final_status") != "completed" ||
            (row["source_refresh"] is null && PriorEvidence[EvidenceKey(row)] is JsonObject item && shouldRetryEvidence(row, item, cutoff)))
            .ToLookup(row => Text(row, "lane_id"), RunDay, StringComparer.Ordinal);

        Lanes = lanes.Select(lane => Plan(lane, oldLanes?.GetValueOrDefault(lane.Id))).ToArray();
        PullRequests = Plan(config.PullRequests, priorIdentity?["pr_ci"]);

        // Missing/corrupt prior state must not become an implicit cold rebuild.
        // A new lane can backfill, but a refresh that would rebuild every
        // population must be requested explicitly.
        var populations = Lanes.Append(PullRequests).ToArray();
        if (_prior is not null && populations.All(lane => lane.Days.Count == _retained.Length))
        {
            throw new InvalidDataException("Every population would require a full rebuild; use manual rebuild.");
        }
        LaneRefresh Plan(Population lane, JsonNode? oldIdentity)
        {
            var reuse = JsonNode.DeepEquals(oldIdentity, lane.ToIdentity());
            if (!reuse)
            {
                return new LaneRefresh(lane, false, _retained.ToHashSet()) { LastFullReconciliation = today };
            }

            var coverage = PriorCoverage(lane.Id);
            var priorFull = coverage?["last_full_reconciliation"] is { } last ? Date(last) : (DateOnly?)null;
            var fresh = _retained.TakeLast(OverlapDays).ToHashSet();
            fresh.UnionWith(retryDays[lane.Id]);
            if (priorFull is null || today.DayNumber - priorFull.Value.DayNumber >= RecheckIntervalDays)
            {
                fresh.UnionWith(recheck);
                if (priorFull is { } previousReconciliation)
                {
                    // A rerun can update an otherwise completed, uncounted run after its
                    // creation date leaves the current window. Revisit dates that were
                    // still rerunnable at the previous reconciliation.
                    var currentWindowStart = today.AddDays(-RecheckDays);
                    var previousRerunHorizonStart = previousReconciliation.AddDays(-RecheckDays);
                    fresh.UnionWith(_retained.Where(day =>
                        day >= previousRerunHorizonStart &&
                        (day < currentWindowStart || day == currentWindowStart && day != _retained[0])));
                }
            }
            var observations = coverage?["date_observed_at"];
            var days = _retained.Where(day => fresh.Contains(day) || !CoversWholeDay(observations, day)).ToHashSet();
            return new LaneRefresh(lane, true, days) { LastFullReconciliation = days.IsSupersetOf(recheck) ? today : priorFull };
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
                        var lastVerified = PriorCoverage(lane.Lane.Id)?["last_full_reconciliation"];
                        carried["source_refresh"] = new JsonObject
                        {
                            ["status"] = "carried_forward_unverified",
                            ["first_missing_at"] = _cutoffText,
                            ["last_missing_at"] = _cutoffText,
                            ["last_verified_full_refresh"] = lastVerified is not null && Date(lastVerified) >= day ? lastVerified.DeepClone() : null,
                        };
                    }
                    merged.Add(carried);
                }
            }
        }
        return merged;
    }

    public JsonObject Build(IReadOnlyList<JsonObject> delivery, IReadOnlyList<JsonObject> prs, JsonObject evidence, JsonObject releaseDiscovery)
    {
        var source = _config.SourceIdentity();
        source["lanes"] = new JsonArray(Lanes.Select(lane => (JsonNode)lane.Lane.ToIdentity()).ToArray());
        var coverage = new JsonObject();
        foreach (var lane in Lanes.Append(PullRequests))
        {
            var dates = new JsonObject();
            var priorDates = lane.Reuse ? PriorCoverage(lane.Lane.Id)?["date_observed_at"] : null;
            foreach (var date in _retained)
            {
                var key = SeedConfig.FormatDate(date);
                dates[key] = lane.Days.Contains(date) ? JsonValue.Create(_cutoffText) : priorDates![key]!.DeepClone();
            }
            coverage.Add(lane.Lane.Id, new JsonObject
            {
                ["date_observed_at"] = dates,
                ["last_full_reconciliation"] = lane.LastFullReconciliation is { } full ? SeedConfig.FormatDate(full) : null,
            });
        }
        return new JsonObject
        {
            ["schema_version"] = SeedValidation.EnvelopeVersion,
            ["collected_at"] = _cutoffText,
            ["identity"] = _config.Identity(),
            ["state"] = new JsonObject
            {
                ["schema_version"] = SeedValidation.StateVersion, ["identity"] = source,
                ["coverage"] = coverage, ["release_discovery"] = releaseDiscovery.DeepClone(),
                ["records"] = Sorted(delivery), ["pr_ci_records"] = Sorted(prs),
                ["evidence"] = new JsonObject
                {
                    ["schema_version"] = SeedValidation.EvidenceVersion, ["parser_version"] = 3, ["selection_policy_version"] = 2, ["attempts"] = evidence,
                },
            },
        };

        static JsonArray Sorted(IReadOnlyList<JsonObject> records) => new(records
            .OrderBy(row => Text(row, "created_at"), StringComparer.Ordinal)
            .ThenBy(row => row["id"]!.ToJsonString(), StringComparer.Ordinal)
            .Select(row => row.DeepClone()).ToArray());
    }

    internal static string EvidenceKey(JsonObject row) => $"{Text(row, "identity")}:{row["initial_attempt"]?.ToJsonString()}";
    internal static DateOnly RunDay(JsonObject row) => DateOnly.ParseExact(Text(row, "created_at")[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool CoversWholeDay(JsonNode? observations, DateOnly day)
    {
        // A refresh only sees the current UTC day up to its cutoff. If
        // refreshes paused, that partial day can be outside the usual overlap.
        var observed = observations?[SeedConfig.FormatDate(day)]?.GetValue<string>();
        return observed is not null &&
            DateOnly.ParseExact(observed.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture) > day;
    }

    private static DateOnly Date(JsonNode value) => DateOnly.ParseExact(value.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private IEnumerable<JsonObject> Rows(string key) => _prior?[key]?.AsArray().OfType<JsonObject>() ?? [];
    private JsonNode? PriorCoverage(string lane) => _prior?["coverage"]?[lane];
    private static string Text(JsonObject row, string name) => row[name]!.GetValue<string>();
}
