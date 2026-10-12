// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Api;
using Dapper;

namespace Aspire.Dashboard.Data;

public sealed partial class SqliteResourceRepository
{
    internal Task<ConsoleLogSnapshotLine[]> GetConsoleLogSnapshotAsync(string[] resourceNames, string? search, int limit, bool fromStart, CancellationToken cancellationToken)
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
        // Console timestamps are embedded in content, not separate schema columns:
        //   2026-10-12T03:00:00.123456789Z message
        // Keep all nine fractional digits. Untimestamped lines inherit the preceding capture's
        // time for ordering only; their output timestamp remains absent. capture ID breaks ties.
        // SQLite applies the global limit after filtering; only the requested rows cross into managed memory.
        var rows = connection.Query<ConsoleSnapshotRecord>("""
            SELECT c.resource_name AS ResourceName, c.content AS Content, c.is_stderr AS IsError,
                COALESCE(console_timestamp(c.content), (
                    SELECT console_timestamp(p.content) FROM console_logs p
                    WHERE p.console_log_id < c.console_log_id AND console_timestamp(p.content) IS NOT NULL
                    ORDER BY p.console_log_id DESC LIMIT 1
                ), '') AS SortKey,
                c.console_log_id AS CaptureId
            FROM console_logs c
            WHERE c.resource_name IN @ResourceNames
                AND (@Search IS NULL OR instr(lower(c.content), lower(@Search)) > 0)
            ORDER BY CASE WHEN @FromStart THEN SortKey END,
                CASE WHEN @FromStart THEN CaptureId END,
                SortKey DESC, CaptureId DESC
            LIMIT @Limit;
            """, new { ResourceNames = resourceNames, Search = search, Limit = limit, FromStart = fromStart }).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(rows.OrderBy(r => r.SortKey, StringComparer.Ordinal).ThenBy(r => r.CaptureId).Select(r =>
        {
            var parsed = ParseSnapshotTimestamp(r.Content);
            return new ConsoleLogSnapshotLine(r.ResourceName, parsed.Timestamp, parsed.Content, r.IsError);
        }).ToArray());
    }

    private static (string? Timestamp, string? SortKey, string Content) ParseSnapshotTimestamp(string content)
    {
        var match = SnapshotTimestampRegex().Match(content);
        if (!match.Success || !DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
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

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.(?<fraction>\d{1,9}))?(?:Z|[+-]\d{2}:\d{2})", RegexOptions.CultureInvariant)]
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
