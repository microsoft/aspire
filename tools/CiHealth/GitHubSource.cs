// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace CiHealth;

internal sealed class GitHubSource(GitHubApiClient client, GitHubQuotaHandler quota) : ICiHealthProvider
{
    private const string Actions = "repos/" + SeedConfig.Repository + "/actions";

    public async Task<LaneDiscovery> DiscoverLanesAsync(SeedConfig config, DateTimeOffset cutoff,
        JsonObject? prior, CancellationToken cancellationToken)
    {
        var end = DateOnly.FromDateTime(cutoff.UtcDateTime);
        var retainedStart = end.AddDays(1 - config.EffectiveRetention);
        var state = prior?["state"];
        var priorLanes = (state?["identity"]?["lanes"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        var discoveredDates = new JsonObject();
        var retainedLanes = (state?["records"] as JsonArray)?.OfType<JsonObject>()
            .Where(row => RefreshPlan.RunDay(row) >= retainedStart)
            .Select(row => row["lane_id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var lanes = new List<Population>();
        foreach (var source in config.Sources)
        {
            lanes.AddRange(source.Branches.Where(branch => branch != SeedConfig.ReleaseSelector && !SeedConfig.IsRelease(branch)).Select(source.ForBranch));
        }
        foreach (var source in config.Sources)
        {
            var branches = source.Branches.Where(SeedConfig.IsRelease).ToHashSet(StringComparer.Ordinal);
            if (source.Branches.Contains(SeedConfig.ReleaseSelector))
            {
                // Known lane dates cannot prove that a previously unseen branch was absent.
                // A lane rename or diagnostics change still proves the branch exists;
                // the refresh plan separately decides whether to reuse that lane's rows.
                var knownReleases = priorLanes.Where(previous =>
                    previous["branch"]?.GetValue<string>() is { } branch && SeedConfig.IsRelease(branch) &&
                    previous["source_id"]?.GetValue<string>() == SeedConfig.GitHubSourceId &&
                    previous["workflow"]?.GetValue<string>() == source.Workflow &&
                    previous["event"]?.GetValue<string>() == source.Event);
                var key = $"{SeedConfig.GitHubSourceId}:{source.Workflow}:{source.Event}:{SeedConfig.ReleaseSelector}";
                var start = retainedStart;
                var recent = end.AddDays(1 - SeedConfig.GraphHistoryDays);
                if (state?["release_discovery"]?[key] is JsonObject coverage &&
                    DateOnly.ParseExact(coverage["start"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture) <= retainedStart)
                {
                    var through = DateOnly.ParseExact(coverage["through"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (through >= retainedStart)
                    {
                        // The last day of the previous snapshot may have been partial.
                        start = through < recent ? through : recent;
                    }
                }
                var runs = await ReadRangeAsync(source.Workflow, source.Event, null,
                    start, end, cutoff, cancellationToken).ConfigureAwait(false);
                branches.UnionWith(runs.Select(run => run["head_branch"]?.GetValue<string>()).OfType<string>().Where(SeedConfig.IsRelease));
                discoveredDates[key] = new JsonObject
                {
                    ["start"] = SeedConfig.FormatDate(retainedStart),
                    ["through"] = SeedConfig.FormatDate(end),
                };
                if (retainedLanes is not null)
                {
                    foreach (var previous in knownReleases)
                    {
                        if (retainedLanes.Contains(previous["id"]!.GetValue<string>()))
                        {
                            branches.Add(previous["branch"]!.GetValue<string>());
                        }
                    }
                }
            }
            lanes.AddRange(branches.Order(StringComparer.Ordinal).Select(source.ForBranch));
        }
        if (lanes.Select(lane => lane.Id).Distinct(StringComparer.Ordinal).Count() != lanes.Count ||
            lanes.Select(lane => (lane.Workflow, lane.Event, lane.Branch)).Distinct().Count() != lanes.Count)
        {
            throw new InvalidDataException("Discovered CI health lane identities or populations overlap.");
        }
        return new LaneDiscovery(lanes, discoveredDates);
    }

    public async Task<IReadOnlyList<JsonObject>> CollectLaneAsync(LaneRefresh work, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var lane = work.Lane;
        var output = new List<JsonObject>();
        foreach (var (start, end) in DateRanges(work.Days))
        {
            var rawRuns = await ReadRangeAsync(lane.Workflow, lane.Event, lane.Branch, start, end, cutoff, cancellationToken).ConfigureAwait(false);
            foreach (var run in rawRuns)
            {
                var normalized = await NormalizeAsync(lane, run, cancellationToken).ConfigureAwait(false);
                output.Add(normalized);
            }
        }
        return output;
    }

    private async Task<JsonObject> NormalizeAsync(Population lane, JsonObject run, CancellationToken cancellationToken)
    {
        var id = RunId(run);
        var latest = run["run_attempt"]?.GetValue<int>() ?? 1;
        JsonObject? initial;
        if (latest == 1)
        {
            initial = lane.Event == "pull_request" || Countable(run) ? run : null;
        }
        else
        {
            initial = null;
            // PR metrics always use attempt 1. Delivery metrics can use a
            // later attempt if earlier attempts were cancelled or skipped.
            var last = lane.Event == "pull_request" ? 1 : latest;
            for (var number = 1; number <= last; number++)
            {
                var attempt = await ReadAttemptAsync(id, number, cancellationToken).ConfigureAwait(false);
                if (lane.Event == "pull_request" || Countable(attempt))
                {
                    initial = attempt;
                    break;
                }
            }
        }
        return new JsonObject
        {
            ["id"] = id, ["identity"] = FormattableString.Invariant($"{SeedConfig.GitHubSourceId}:{id}"),
            ["source"] = "github-actions", ["source_id"] = SeedConfig.GitHubSourceId,
            ["url"] = FormattableString.Invariant($"https://github.com/{SeedConfig.Repository}/actions/runs/{id}"),
            ["raw_result"] = run["conclusion"]?.DeepClone(), ["raw_reason"] = lane.Event,
            ["lane_id"] = lane.Id, ["workflow"] = lane.Workflow, ["event"] = lane.Event,
            ["branch"] = lane.Event == "pull_request" && run["head_branch"]?.GetValue<string>() is { } branch &&
                !SeedValidation.ValidBranch(branch) ? null : run["head_branch"]?.DeepClone(),
            ["created_at"] = run["created_at"]!.DeepClone(),
            ["latest_attempt"] = latest, ["final_status"] = run["status"]?.DeepClone(), ["final_conclusion"] = run["conclusion"]?.DeepClone(),
            ["initial_attempt"] = initial is null ? null : JsonValue.Create(initial["run_attempt"]?.GetValue<int>() ?? 1),
            ["initial_conclusion"] = initial?["conclusion"]?.DeepClone(), ["initial_started_at"] = initial?["run_started_at"]?.DeepClone(),
            ["initial_completed_at"] = initial?["updated_at"]?.DeepClone(),
            ["counted"] = initial is not null && Countable(initial),
            ["rerun_actor"] = run["triggering_actor"]?["login"]?.GetValue<string>() == "github-actions[bot]" ? "github-actions[bot]" : null,
        };
    }

    private async Task<JsonObject> ReadAttemptAsync(long runId, int number, CancellationToken cancellationToken)
    {
        var endpoint = FormattableString.Invariant($"{Actions}/runs/{runId}/attempts/{number}");
        var attempt = await RequestAsync(ct => client.GetJsonAsync(endpoint, ct), cancellationToken).ConfigureAwait(false);
        if (attempt is not JsonObject obj || RunId(obj) != runId || obj["run_attempt"]?.GetValue<int>() != number)
        {
            throw new InvalidDataException(FormattableString.Invariant($"GitHub run {runId} did not return attempt {number}."));
        }
        return obj;
    }

    bool ICiHealthProvider.ShouldRetryEvidence(JsonObject run, JsonObject prior, DateTimeOffset cutoff) =>
        ShouldRetryEvidence(run, prior, cutoff);

    internal static bool ShouldRetryEvidence(JsonObject run, JsonObject prior, DateTimeOffset cutoff) =>
        GitHubEvidence.NeedsRetry(prior, prior["retry_count"]!.GetValue<int>(),
            run["initial_completed_at"] is { } completed
                ? DateTimeOffset.Parse(completed.GetValue<string>(), CultureInfo.InvariantCulture)
                : null, cutoff);

    public Task<JsonObject?> CollectFailureEvidenceAsync(JsonObject run, JsonObject? prior, DateTimeOffset cutoff,
        CancellationToken cancellationToken) =>
        GitHubEvidence.CollectAsync(run, prior, SeedConfig.FormatTime(cutoff), ListArtifactsAsync, DownloadArtifactAsync, cancellationToken);

    internal async Task<JsonArray> ListArtifactsAsync(long runId, CancellationToken cancellationToken)
    {
        var endpoint = FormattableString.Invariant($"{Actions}/runs/{runId}/artifacts?per_page=100");
        var pages = await RequestAsync(ct => client.GetPagesAsync(endpoint, ct), cancellationToken).ConfigureAwait(false);
        return new JsonArray(CompletePageRows(pages, "artifacts", cap: null).Select(row => row.DeepClone()).ToArray());
    }

    private Task<long> DownloadArtifactAsync(long artifactId, string path, long maximumBytes, CancellationToken cancellationToken)
    {
        var endpoint = FormattableString.Invariant($"{Actions}/artifacts/{artifactId}/zip");
        return RequestAsync(ct => client.DownloadFileAsync(endpoint, path, maximumBytes, ct), cancellationToken);
    }

    private async Task<IReadOnlyList<JsonObject>> ReadRangeAsync(string workflow, string @event, string? branch,
        DateOnly start, DateOnly end, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var lower = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var upper = new DateTimeOffset(end.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
        if (upper > cutoff)
        {
            upper = cutoff;
        }
        var interval = $"{SeedConfig.FormatTime(lower)}..{SeedConfig.FormatTime(upper)}";
        var endpoint = $"{Actions}/workflows/{Uri.EscapeDataString(workflow)}/runs?per_page=100" +
            $"&created={Uri.EscapeDataString(interval)}&event={Uri.EscapeDataString(@event)}" +
            (branch is null ? "" : $"&branch={Uri.EscapeDataString(branch)}");
        try
        {
            var pages = await RequestAsync(ct => client.GetPagesAsync(endpoint, ct), cancellationToken).ConfigureAwait(false);
            var rows = CompletePageRows(pages, "workflow_runs", cap: 1000);
            foreach (var row in rows)
            {
                if (row["event"]?.GetValue<string>() != @event || (branch is not null && row["head_branch"]?.GetValue<string>() != branch) ||
                    !DateTimeOffset.TryParse(row["created_at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var created) ||
                    created < lower || created > upper)
                {
                    throw new InvalidDataException("GitHub run is outside its requested population or UTC interval.");
                }
            }
            return rows;
        }
        catch (Exception error) when (end > start &&
            (error is InvalidDataException or GitHubApiException { DownloadFailure: GitHubDownloadFailure.SizeLimit }))
        {
            // GitHub caps filtered searches at 1,000 runs, and the HTTP client
            // bounds the combined bytes of all pages. Split and verify both
            // halves from scratch; partial results don't establish coverage.
            var midpoint = start.AddDays((end.DayNumber - start.DayNumber) / 2);
            var head = await ReadRangeAsync(workflow, @event, branch, start, midpoint, cutoff, cancellationToken).ConfigureAwait(false);
            var tail = await ReadRangeAsync(workflow, @event, branch, midpoint.AddDays(1), end, cutoff, cancellationToken).ConfigureAwait(false);
            return [.. head, .. tail];
        }
    }

    private async Task<T> RequestAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        while (true)
        {
            await quota.WaitForResetAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await request(cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubApiException error) when (quota.ResetPending &&
                error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                // Retry the logical listing; partially read pages were not accepted.
            }
        }
    }

    internal static IReadOnlyList<JsonObject> CompletePageRows(JsonArray pages, string property, int? cap)
    {
        var expected = pages.FirstOrDefault()?["total_count"]?.GetValue<int>();
        if (expected is null || expected < 0 || expected >= cap)
        {
            throw new InvalidDataException("GitHub listing omitted its total or reached its result cap.");
        }
        var rows = new List<JsonObject>();
        var ids = new HashSet<long>();
        foreach (var page in pages)
        {
            if (page?["total_count"]?.GetValue<int>() != expected || page[property] is not JsonArray values)
            {
                throw new InvalidDataException("GitHub listing has inconsistent page totals.");
            }
            foreach (var item in values)
            {
                if (item is not JsonObject row || !ids.Add(RunId(row)))
                {
                    throw new InvalidDataException("GitHub listing contains a duplicate or invalid item.");
                }
                rows.Add(row);
            }
        }
        if (rows.Count != expected)
        {
            throw new InvalidDataException($"GitHub listing is incomplete: expected {expected}, received {rows.Count}.");
        }
        return rows;
    }

    private static IEnumerable<(DateOnly Start, DateOnly End)> DateRanges(HashSet<DateOnly> dates)
    {
        DateOnly? start = null;
        var end = default(DateOnly);
        foreach (var day in dates.Order())
        {
            if (start is { } begin && day.DayNumber != end.DayNumber + 1)
            {
                yield return (begin, end);
                start = null;
            }
            start ??= day;
            end = day;
        }
        if (start is { } last)
        {
            yield return (last, end);
        }
    }

    private static long RunId(JsonObject row) => row["id"]?.GetValue<long>() is > 0 and var id
        ? id : throw new InvalidDataException("GitHub listing contains an invalid ID.");

    private static bool Countable(JsonObject attempt) => attempt["status"]?.GetValue<string>() == "completed" &&
        attempt["conclusion"]?.GetValue<string>() is "success" or "failure";
}
