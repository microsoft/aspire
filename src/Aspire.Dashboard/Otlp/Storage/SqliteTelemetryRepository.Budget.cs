// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Configuration;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    // Each rolling eviction pass removes 1/EvictionDivisor (rounded up) of the oldest traces, logs and metric points.
    // Removing a share of every signal, rather than only the oldest telemetry overall, keeps all three represented in
    // a recording whose signals arrive at very different rates. The share is computed with integer arithmetic in SQL
    // because SQLite's ceil() is only available in builds compiled with SQLITE_ENABLE_MATH_FUNCTIONS.
    private const int EvictionDivisor = 10;

    // Bounds the work done under the write lock. A store that is still over budget after this many passes (for
    // example because the budget is smaller than its resource metadata) is reduced further on the next write.
    private const int MaxEvictionPasses = 20;

    /// <summary>
    /// Gets the size budget for a recording store, or <see langword="null"/> when the store has no budget.
    /// </summary>
    internal TelemetryStorageBudget? StorageBudget { get; }

    private static TelemetryStorageBudget? CreateStorageBudget(DashboardSqliteDatabase database, DashboardOptions options) =>
        !database.IsReadOnly && options.Recording.Enabled
            ? new TelemetryStorageBudget(options.Recording.MaxSizeBytes, options.Recording.WhenFull)
            : null;

    /// <summary>
    /// Measures the store after a committed write and applies the budget's policy. Must be called while holding the
    /// database write lock.
    /// </summary>
    private void EnforceStorageBudget(SqliteConnection connection)
    {
        if (StorageBudget is not { } budget)
        {
            return;
        }

        var usedBytes = TelemetryStorageBudget.MeasureUsedBytes(connection);
        if (budget.Policy == RecordingWhenFull.Rolling && usedBytes > budget.MaxBytes)
        {
            usedBytes = EvictToBudget(connection, budget, usedBytes);
        }

        budget.UpdateUsage(usedBytes);
    }

    private long EvictToBudget(SqliteConnection connection, TelemetryStorageBudget budget, long usedBytes)
    {
        var targetBytes = (long)(budget.MaxBytes * TelemetryStorageBudget.RollingTargetRatio);
        var metricStateChanged = false;

        for (var pass = 0; pass < MaxEvictionPasses && usedBytes > targetBytes; pass++)
        {
            using var transaction = connection.BeginTransaction();

            // Deleting a trace cascades to its spans, attributes, events and links; deleting a metric point cascades to
            // its exemplars. Resource, scope and instrument rows stay, so later telemetry keeps its identities. Their
            // number grows with services and instruments, not with the volume of telemetry, so they stay small.
            var traces = connection.Execute("""
                DELETE FROM telemetry_traces
                WHERE trace_id IN (
                    SELECT trace_id
                    FROM telemetry_traces
                    ORDER BY first_span_timestamp_ticks, trace_id
                    LIMIT ((SELECT COUNT(*) FROM telemetry_traces) + @Divisor - 1) / @Divisor
                );
                """, new { Divisor = EvictionDivisor }, transaction);
            var logs = connection.Execute("""
                DELETE FROM telemetry_logs
                WHERE log_id IN (
                    SELECT log_id
                    FROM telemetry_logs
                    ORDER BY timestamp_ticks, log_id
                    LIMIT ((SELECT COUNT(*) FROM telemetry_logs) + @Divisor - 1) / @Divisor
                );
                """, new { Divisor = EvictionDivisor }, transaction);
            var metricPoints = connection.Execute("""
                DELETE FROM telemetry_metric_points
                WHERE point_id IN (
                    SELECT point_id
                    FROM telemetry_metric_points
                    ORDER BY point_id
                    LIMIT ((SELECT COUNT(*) FROM telemetry_metric_points) + @Divisor - 1) / @Divisor
                );
                """, new { Divisor = EvictionDivisor }, transaction);

            // A metric dimension is one attribute combination of an instrument, such as a counter tagged with a URL
            // path. All its points can be evicted while new combinations keep arriving, so remove dimensions left
            // without points (their attributes cascade). Otherwise high-cardinality metrics would fill the budget with
            // empty dimensions that eviction never reclaims.
            var dimensions = connection.Execute("""
                DELETE FROM telemetry_metric_dimensions
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM telemetry_metric_points p
                    WHERE p.dimension_id = telemetry_metric_dimensions.dimension_id
                );
                """, transaction: transaction);
            transaction.Commit();

            metricStateChanged |= metricPoints > 0 || dimensions > 0;

            if (traces + logs + metricPoints + dimensions == 0)
            {
                // Only resource, scope and instrument metadata is left. Nothing else can be evicted, so accept being
                // over budget.
                break;
            }

            budget.RecordEvicted(traces, logs, metricPoints);
            usedBytes = TelemetryStorageBudget.MeasureUsedBytes(connection);
        }

        if (metricStateChanged)
        {
            // The metric ingestion state caches each instrument's dimensions, with their point counts and latest
            // points. Clear it so they are reloaded from the store instead of describing rows that were just deleted.
            _metricIngestionState.Clear();
        }

        return usedBytes;
    }
}
