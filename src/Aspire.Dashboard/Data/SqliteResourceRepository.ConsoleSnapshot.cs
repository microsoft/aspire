// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Api;
using Aspire.Dashboard.Model;
using Aspire.Shared.ConsoleLogs;
using Dapper;

namespace Aspire.Dashboard.Data;

public sealed partial class SqliteResourceRepository
{
    internal Task<ConsoleLogSnapshotLine[]> GetConsoleLogSnapshotAsync(
        IReadOnlyList<ResourceViewModel> allResources, string[] resourceNames, string? search, int limit, bool fromStart, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (resourceNames.Length == 0 || limit == 0)
        {
            return Task.FromResult(Array.Empty<ConsoleLogSnapshotLine>());
        }
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        connection.CreateFunction<string, string?>("console_timestamp", static content => ParseSnapshotTimestamp(content).SortKey, isDeterministic: true);
        var fragments = SearchTextParser.ParseFragments(search);
        var hasSearch = fragments.Length != 0;
        var labels = hasSearch ? GetConsoleLogSearchLabels(allResources) : null;
        connection.CreateFunction<string, string, bool>("console_matches", (content, resourceName) =>
            LogEntry.MatchesSearch(content, labels?.GetValueOrDefault(resourceName, resourceName), alternateName: null, fragments),
            isDeterministic: true);
        // Console timestamps are embedded in content, not separate schema columns:
        //   2026-10-12T03:00:00.123456789Z message
        // Keep all nine fractional digits. Untimestamped lines (such as stack trace continuations) inherit
        // the time of their own resource's preceding capture for ordering only; their output timestamp
        // remains absent. Each running count group has at most one timestamp, so MAX carries that timestamp
        // forward even when clocks go backwards. Group before search filtering because the timestamp can
        // come from a line that doesn't match the search.
        var rows = connection.Query<ConsoleSnapshotRecord>("""
            WITH timestamps AS MATERIALIZED (
                SELECT console_log_id, resource_name, console_timestamp(content) AS timestamp_key
                FROM console_logs
                WHERE resource_name IN @ResourceNames
            ), timestamp_groups AS (
                SELECT console_log_id, resource_name, timestamp_key,
                    COUNT(timestamp_key) OVER (PARTITION BY resource_name ORDER BY console_log_id ROWS UNBOUNDED PRECEDING) AS timestamp_group
                FROM timestamps
            ), capture_sort_keys AS (
                SELECT console_log_id, MAX(timestamp_key) OVER (PARTITION BY resource_name, timestamp_group) AS sort_key
                FROM timestamp_groups
            )
            SELECT c.resource_name AS ResourceName, c.content AS Content, c.is_stderr AS IsError,
                COALESCE(s.sort_key, '') AS SortKey,
                c.console_log_id AS CaptureId
            FROM capture_sort_keys s
            JOIN console_logs c ON c.console_log_id = s.console_log_id
            WHERE CASE WHEN @HasSearch THEN console_matches(c.content, c.resource_name) ELSE 1 END
            ORDER BY CASE WHEN @FromStart THEN SortKey END,
                CASE WHEN @FromStart THEN CaptureId END,
                SortKey DESC, CaptureId DESC
            LIMIT @Limit;
            """, new { ResourceNames = resourceNames, HasSearch = hasSearch, Limit = limit, FromStart = fromStart }).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(rows.OrderBy(r => r.SortKey, StringComparer.Ordinal).ThenBy(r => r.CaptureId).Select(r =>
        {
            var parsed = ParseSnapshotTimestamp(r.Content);
            return new ConsoleLogSnapshotLine(r.ResourceName, parsed.Timestamp, parsed.Content, r.IsError);
        }).ToArray());
    }

    private static Dictionary<string, string> GetConsoleLogSearchLabels(IReadOnlyList<ResourceViewModel> allResources)
    {
        // Match the live CLI: a duplicate display name requires the replica ID, but resources in the legacy Hidden state don't count.
        var replicasByDisplayName = allResources
            .Where(resource => resource.KnownState is not KnownResourceState.Hidden)
            .ToLookup(resource => resource.DisplayName, StringComparers.ResourceName);

        return allResources.ToDictionary(resource => resource.Name,
            resource => ResourceViewModel.GetResourceName(resource, replicasByDisplayName[resource.DisplayName]), StringComparers.ResourceName);
    }

    private static (string? Timestamp, string? SortKey, string Content) ParseSnapshotTimestamp(string content)
    {
        // Lines can carry up to 9 fractional digits, e.g. "2026-10-12T23:59:59.999999999+05:30 text".
        // DateTimeOffset keeps only 7 and rounds, which can carry into the next second, so parse the
        // whole seconds and offset alone and append the original fraction to the UTC sort key.
        var match = SnapshotTimestampRegex().Match(content);
        if (!match.Success || !DateTimeOffset.TryParse(match.Groups["seconds"].Value + match.Groups["offset"].Value,
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
        {
            return (null, null, content);
        }
        var fraction = match.Groups["fraction"].Value.PadRight(9, '0');
        var text = content[match.Length..];
        if (text.Length > 0 && char.IsWhiteSpace(text[0]))
        {
            text = text[1..];
        }

        return (match.Value, timestamp.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + fraction, text);
    }

    [GeneratedRegex(@"^(?<seconds>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(?<fraction>\d{1,9}))?(?<offset>Z|[+-]\d{2}:\d{2})", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotTimestampRegex();

    // Dapper.AOT emits row factories outside this class, so the result type must be accessible.
    internal sealed class ConsoleSnapshotRecord
    {
        public required string ResourceName { get; init; }
        public required string Content { get; init; }
        public bool IsError { get; init; }
        public required string SortKey { get; init; }
        public long CaptureId { get; init; }
    }
}
