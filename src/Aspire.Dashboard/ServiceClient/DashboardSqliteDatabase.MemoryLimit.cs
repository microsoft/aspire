// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Aspire.Dashboard.ServiceClient;

public sealed partial class DashboardSqliteDatabase
{
    // Evict below the limit instead of down to it, so a full database doesn't evict on every write.
    private const double EvictionTargetRatio = 0.98;

    // SQLite's per-table size table (dbstat) isn't compiled into the bundled library, so sizes are estimated from text
    // lengths plus a rough fixed cost per row, including its indexes. They only decide which kind of data to evict from.
    // How much to evict is decided by the actual database size.
    private static readonly EvictionCandidate[] s_evictionCandidates =
    [
        new(
            """
            SELECT
                (SELECT TOTAL(300 + LENGTH(message)) FROM telemetry_logs) +
                (SELECT TOTAL(100 + 3 * LENGTH(attribute_key) + 2 * LENGTH(attribute_value)) FROM telemetry_log_attributes);
            """,
            """
            DELETE FROM telemetry_logs
            WHERE log_id IN (
                SELECT log_id
                FROM telemetry_logs
                ORDER BY timestamp_ticks, log_id
                LIMIT (SELECT (COUNT(*) + 49) / 50 FROM telemetry_logs)
            );
            """),
        new(
            """
            SELECT
                (SELECT COUNT(*) * 500 FROM telemetry_spans) +
                (SELECT TOTAL(200 + 3 * LENGTH(attribute_key) + 2 * LENGTH(attribute_value)) FROM telemetry_span_attributes) +
                (SELECT TOTAL(200 + LENGTH(attribute_value)) FROM telemetry_span_event_attributes);
            """,
            """
            DELETE FROM telemetry_traces
            WHERE trace_id IN (
                SELECT trace_id
                FROM telemetry_traces
                ORDER BY first_span_timestamp_ticks, trace_id
                LIMIT (SELECT (COUNT(*) + 49) / 50 FROM telemetry_traces)
            );
            """),
        new(
            """
            SELECT
                (SELECT TOTAL(100 + IFNULL(LENGTH(bucket_counts), 0) + IFNULL(LENGTH(explicit_bounds), 0)) FROM telemetry_metric_points) +
                (SELECT COUNT(*) * 200 FROM telemetry_metric_exemplars) +
                (SELECT TOTAL(50 + LENGTH(attribute_key) + LENGTH(attribute_value)) FROM telemetry_metric_dimension_attributes);
            """,
            // An unchanged value updates its existing point, so the newest point of a dimension can have an old ID.
            // Keep it: it holds the current value.
            """
            DELETE FROM telemetry_metric_points
            WHERE point_id IN (
                SELECT point_id
                FROM telemetry_metric_points AS points
                WHERE EXISTS (
                    SELECT 1
                    FROM telemetry_metric_points AS newer
                    WHERE newer.dimension_id = points.dimension_id AND newer.point_id > points.point_id
                )
                ORDER BY point_id
                LIMIT (SELECT (COUNT(*) + 49) / 50 FROM telemetry_metric_points)
            );
            """,
            // With very high cardinality, one point per dimension can already exceed the limit.
            """
            DELETE FROM telemetry_metric_dimensions
            WHERE dimension_id IN (
                SELECT dimension_id
                FROM telemetry_metric_points
                GROUP BY dimension_id
                ORDER BY MAX(point_id)
                LIMIT (SELECT (COUNT(*) + 49) / 50 FROM telemetry_metric_dimensions)
            );
            """),
        new(
            "SELECT TOTAL(100 + LENGTH(content)) FROM console_logs;",
            """
            DELETE FROM console_logs
            WHERE console_log_id IN (
                SELECT console_log_id
                FROM console_logs
                ORDER BY console_log_id
                LIMIT (SELECT (COUNT(*) + 49) / 50 FROM console_logs)
            );
            """)
    ];

    private readonly long _memoryLimitBytes;

    /// <summary>
    /// Raised while <see cref="WriteLock"/> is held, after old data was removed to stay within the memory limit.
    /// </summary>
    internal event Action? DataEvicted;

    /// <summary>
    /// Removes the oldest data when an in-memory database is larger than its limit. Does nothing for a database file.
    /// </summary>
    /// <remarks>
    /// The caller must hold <see cref="WriteLock"/> and have committed its transaction. The kind of data that uses the
    /// most memory is evicted first, so a flood of metrics doesn't remove a small number of logs.
    /// </remarks>
    internal void EnforceMemoryLimit(TracingSqliteConnection connection)
    {
        if (!IsInMemory || GetUsedBytes(connection, transaction: null) <= _memoryLimitBytes)
        {
            return;
        }

        var targetBytes = (long)(_memoryLimitBytes * EvictionTargetRatio);
        var evicted = false;
        using (var transaction = connection.BeginTransaction())
        {
            var sizes = s_evictionCandidates.ToDictionary(
                candidate => candidate,
                candidate => connection.QuerySingle<double>(candidate.EstimateSizeSql, transaction: transaction));

            while (sizes.Count > 0 && GetUsedBytes(connection, transaction) > targetBytes)
            {
                var (largest, size) = sizes.MaxBy(pair => pair.Value);
                if (largest.EvictSql.Any(sql => connection.Execute(sql, transaction: transaction) > 0))
                {
                    // Each statement removes about a fiftieth of the rows.
                    sizes[largest] = size * 0.98;
                    evicted = true;
                }
                else
                {
                    sizes.Remove(largest);
                }
            }

            transaction.Commit();
        }

        if (evicted)
        {
            DataEvicted?.Invoke();
        }
    }

    /// <summary>
    /// Returns the pages of deleted rows to the process. Does nothing for a database file.
    /// </summary>
    /// <remarks>
    /// SQLite keeps the pages of deleted rows for reuse, so clearing data wouldn't reduce memory use on its own.
    /// The caller must hold <see cref="WriteLock"/> and have committed its transaction.
    /// </remarks>
    internal void ReleaseUnusedMemory(TracingSqliteConnection connection)
    {
        if (IsInMemory)
        {
            connection.Execute("PRAGMA incremental_vacuum;");
        }
    }

    private static long GetUsedBytes(SqliteConnection connection, IDbTransaction? transaction)
    {
        // Free pages are reused before the database grows, so they don't count as used.
        return connection.QuerySingle<long>("""
            SELECT (page_count - freelist_count) * page_size
            FROM pragma_page_count, pragma_freelist_count, pragma_page_size;
            """, transaction: transaction);
    }

    private sealed class EvictionCandidate(string estimateSizeSql, params string[] evictSql)
    {
        public string EstimateSizeSql { get; } = estimateSizeSql;

        /// <summary>
        /// Gets the statements that remove the oldest rows. Each one is used only when the previous ones removed nothing.
        /// </summary>
        public string[] EvictSql { get; } = evictSql;
    }
}
