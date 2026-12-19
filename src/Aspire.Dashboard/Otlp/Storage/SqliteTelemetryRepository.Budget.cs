// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Model;
using Dapper;
using Google.Protobuf.Collections;
using Microsoft.Data.Sqlite;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;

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
    /// Deletes instruments without dimensions, then resources without telemetry. Must be called while holding the
    /// write lock, in the eviction transaction.
    /// </summary>
    /// <remarks>
    /// Every process instance is its own resource (a distinct <c>service.instance.id</c>), with its own views and
    /// instruments. A recording of many short-lived processes, such as a build, would otherwise keep their metadata
    /// after evicting their telemetry until it filled the budget. Resources also count towards
    /// <see cref="Configuration.TelemetryLimitOptions.MaxResourceCount"/>, past which new ones are refused.
    /// Deleting a resource cascades to its views. Scopes are kept: there's one per instrumentation library, not per
    /// process, and checking whether one is unused scans the log and span tables.
    /// Each check below is an indexed lookup: dimensions by instrument, logs, spans and instruments by resource, and
    /// spans by uninstrumented peer. A resource that a trace summary still lists is kept, so traces stay complete.
    /// </remarks>
    /// <returns>The number of rows deleted.</returns>
    private static int DeleteUnreferencedMetadata(SqliteConnection connection, SqliteTransaction transaction)
    {
        var instruments = connection.Execute("""
            DELETE FROM telemetry_metric_instruments
            WHERE NOT EXISTS (
                SELECT 1
                FROM telemetry_metric_dimensions d
                WHERE d.instrument_id = telemetry_metric_instruments.instrument_id
            );
            """, transaction: transaction);
        var resources = connection.Execute("""
            DELETE FROM telemetry_resources
            WHERE NOT EXISTS (SELECT 1 FROM telemetry_logs l WHERE l.resource_id = telemetry_resources.resource_id)
              AND NOT EXISTS (SELECT 1 FROM telemetry_spans s WHERE s.resource_id = telemetry_resources.resource_id)
              AND NOT EXISTS (SELECT 1 FROM telemetry_spans s WHERE s.uninstrumented_peer_resource_id = telemetry_resources.resource_id)
              AND NOT EXISTS (SELECT 1 FROM telemetry_metric_instruments i WHERE i.resource_id = telemetry_resources.resource_id)
              AND resource_id NOT IN (SELECT resource_id FROM telemetry_trace_resources);
            """, transaction: transaction);
        return instruments + resources;
    }

    /// <summary>
    /// Determines, before a write commits, whether it would take a stop-mode store past its size limit. Must be called
    /// in the write's transaction, while holding the write lock.
    /// </summary>
    /// <remarks>
    /// The budget's limits are otherwise updated after each write commits. One large export arriving just under the
    /// limit would then be stored whole, taking the store past <c>--max-size</c>. Measuring inside the transaction
    /// includes the write's own pages, so it can be rejected before it's committed.
    /// </remarks>
    private bool ExceedsStopModeLimit(SqliteConnection connection, IDbTransaction transaction) =>
        StorageBudget is { Policy: RecordingWhenFull.Stop } budget &&
        TelemetryStorageBudget.MeasureUsedBytes(connection, transaction) > budget.MaxBytes;

    /// <summary>
    /// Rolls back a write that <see cref="ExceedsStopModeLimit"/> rejected. Everything the write counted as stored is
    /// counted as failed, which OTLP reports to the exporter as a partial success, and as dropped.
    /// </summary>
    private void RejectWriteOverLimit(
        IDbTransaction transaction,
        AddContext context,
        int successCountBefore,
        Action<TelemetryStorageBudget, int> recordDropped)
    {
        transaction.Rollback();
        // Cache entries can refer to rows the rollback removed, such as a resource this write added.
        ClearIngestionCaches();

        var rejected = context.SuccessCount - successCountBefore;
        context.SuccessCount = successCountBefore;
        context.FailureCount += rejected;

        var budget = StorageBudget!;
        recordDropped(budget, rejected);
        budget.MarkNearlyFull();
    }

    /// <summary>
    /// Drops a write that was admitted before it waited for the database write lock, when the budget now rejects it.
    /// Must be called while holding the write lock.
    /// </summary>
    /// <remarks>
    /// Admission is checked before the lock so that a full recording rejects telemetry without waiting for writes in
    /// progress. A write that passed that check can then wait behind another one that fills the store, or behind
    /// finalization closing it, so the check is repeated once the lock is held, before anything is written.
    /// </remarks>
    /// <returns><see langword="true"/> when the write was dropped and counted as failed and dropped.</returns>
    private bool DropsWaitingWrite(AddContext context, Func<TelemetryStorageBudget, bool> rejects, int count, Action<TelemetryStorageBudget, int> recordDropped)
    {
        if (StorageBudget is not { } budget || !rejects(budget))
        {
            return false;
        }

        context.FailureCount += count;
        recordDropped(budget, count);
        return true;
    }

    private static int CountLogRecords(RepeatedField<ResourceLogs> resourceLogs) =>
        resourceLogs.Sum(resource => resource.ScopeLogs.Sum(scope => scope.LogRecords.Count));

    private static int CountMetricDataPoints(RepeatedField<ResourceMetrics> resourceMetrics) =>
        resourceMetrics.Sum(resource => resource.ScopeMetrics.Sum(scope => scope.Metrics.Sum(OtlpHelpers.GetMetricDataPointCount)));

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

        var usedBytes = TelemetryStorageBudget.MeasureUsedBytes(connection, transaction: null);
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
        var metadataDeleted = false;

        for (var pass = 0; pass < MaxEvictionPasses && usedBytes > targetBytes; pass++)
        {
            using var transaction = connection.BeginTransaction();

            // Deleting a trace cascades to its spans, attributes, events and links; deleting a metric point cascades to
            // its exemplars. Resources and instruments are removed below once nothing refers to them.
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

            var metadata = DeleteUnreferencedMetadata(connection, transaction);
            transaction.Commit();

            metricStateChanged |= metricPoints > 0 || dimensions > 0;
            metadataDeleted |= metadata > 0;

            if (traces + logs + metricPoints + dimensions + metadata == 0)
            {
                // Only metadata that telemetry still refers to is left, so nothing else can be evicted. Accept being
                // over budget.
                break;
            }

            budget.RecordEvicted(traces, logs, metricPoints);
            usedBytes = TelemetryStorageBudget.MeasureUsedBytes(connection, transaction: null);
        }

        if (metadataDeleted)
        {
            // Resources, their views and scopes, and instruments are cached by ID. Clear every ingestion cache, as
            // deleting a resource does, so rows that were just deleted aren't reused. Writes reload what they need.
            ClearIngestionCaches();
        }
        else if (metricStateChanged)
        {
            // The metric ingestion state caches each instrument's dimensions, with their point counts and latest
            // points. Clear it so they are reloaded from the store instead of describing rows that were just deleted.
            _metricIngestionState.Clear();
        }

        return usedBytes;
    }
}
