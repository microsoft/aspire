// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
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

    // The original start of each cumulative number series that lost points to eviction, by dimension ID. The store chains
    // number points (each one starts where the previous one ended), so once the first is evicted the rest no longer say when
    // counting began, which exports need. It's kept in memory rather than in the store because only recordings evict this
    // way, and a recording's store never outlives the process. Changing the schema would discard every persisted dashboard.
    private readonly ConcurrentDictionary<long, long> _evictedSeriesStarts = new();

    // How many passes can be spent on freeing space beyond the limit, down to RollingTargetRatio, which only saves later
    // writes from evicting again. Getting below the limit itself isn't bounded: no other write may follow to finish the
    // job, and the recording would then be saved over the size the user asked for.
    private const int MaxHeadroomEvictionPasses = 20;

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
        context.DroppedCount += rejected;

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
        context.DroppedCount += count;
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

        // This ends: every pass removes a share of what's left, rounded up, and one that finds nothing to remove breaks.
        for (var pass = 0; usedBytes > (pass < MaxHeadroomEvictionPasses ? targetBytes : budget.MaxBytes); pass++)
        {
            using var transaction = connection.BeginTransaction();

            // Deleting a trace or a span cascades to its attributes, events and links; deleting a metric point cascades to
            // its exemplars. Resources and instruments are removed below once nothing refers to them.
            var (traces, spans) = EvictOldestSpans(connection, transaction);
            var logs = connection.Execute("""
                DELETE FROM telemetry_logs
                WHERE log_id IN (
                    SELECT log_id
                    FROM telemetry_logs
                    ORDER BY timestamp_ticks, log_id
                    LIMIT ((SELECT COUNT(*) FROM telemetry_logs) + @Divisor - 1) / @Divisor
                );
                """, new { Divisor = EvictionDivisor }, transaction);
            RememberEvictedSeriesStarts(connection, transaction);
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
            var deletedDimensionIds = connection.Query<long>("""
                DELETE FROM telemetry_metric_dimensions
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM telemetry_metric_points p
                    WHERE p.dimension_id = telemetry_metric_dimensions.dimension_id
                )
                RETURNING dimension_id;
                """, transaction: transaction).AsList();
            var dimensions = deletedDimensionIds.Count;

            var metadata = DeleteUnreferencedMetadata(connection, transaction);
            transaction.Commit();

            foreach (var dimensionId in deletedDimensionIds)
            {
                _evictedSeriesStarts.TryRemove(dimensionId, out _);
            }

            metricStateChanged |= metricPoints > 0 || dimensions > 0;
            metadataDeleted |= metadata > 0;

            if (traces + spans + logs + metricPoints + dimensions + metadata == 0)
            {
                // Only metadata that telemetry still refers to is left, so nothing else can be evicted. Accept being
                // over budget.
                break;
            }

            budget.RecordEvicted(traces, spans, logs, metricPoints);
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

    /// <summary>
    /// Evicts about 1/<see cref="EvictionDivisor"/> of the stored spans, oldest first.
    /// </summary>
    /// <remarks>
    /// Traces are normally evicted whole, so the ones that are kept are complete. That doesn't work for a trace that holds
    /// more spans than one pass should evict, such as a build or test run whose spans are all under one root: evicting it
    /// would remove the newest telemetry with the oldest. Such a trace loses only its oldest spans.
    /// </remarks>
    /// <returns>The number of traces evicted whole, and of spans evicted from traces that were kept.</returns>
    private static (int Traces, int Spans) EvictOldestSpans(SqliteConnection connection, SqliteTransaction transaction)
    {
        var spanCount = connection.QuerySingle<long>("SELECT COUNT(*) FROM telemetry_spans;", transaction: transaction);
        var target = (spanCount + EvictionDivisor - 1) / EvictionDivisor;

        // At most EvictionDivisor - 1 traces can each hold more than 1/EvictionDivisor of the spans.
        var largeTraceIds = connection.Query<string>("""
            SELECT trace_id
            FROM telemetry_spans
            GROUP BY trace_id
            HAVING COUNT(*) > @Target;
            """, new { Target = target }, transaction).ToArray();

        var spans = 0;
        if (largeTraceIds.Length > 0)
        {
            // Of the oldest spans in the store, evict those in large traces. Taking them from the whole store, rather than
            // from each large trace, removes nothing from a large trace that is newer than everything else. A large trace
            // always keeps some spans, because it has more than the number selected here. Spans are ordered by when they
            // ended, which is when SDKs export them. Ordering by start would evict a root span, which starts first and
            // ends last, as soon as it arrives. Rows added later have a higher rowid, which orders spans that ended together.
            spans = connection.Execute("""
                DELETE FROM telemetry_spans
                WHERE trace_id IN @LargeTraceIds
                  AND rowid IN (
                    SELECT rowid
                    FROM telemetry_spans
                    ORDER BY end_time_ticks, rowid
                    LIMIT @Target
                );
                """, new { LargeTraceIds = largeTraceIds, Target = target }, transaction);
            if (spans > 0)
            {
                RefreshTraceSummaries(connection, transaction, largeTraceIds);
            }
        }

        // Evict the oldest other traces, whole, until the pass has evicted its share. A trace is included when the ones
        // before it haven't reached the share yet, so at least one is evicted unless large traces already covered it.
        var traces = connection.Execute("""
            DELETE FROM telemetry_traces
            WHERE trace_id IN (
                SELECT trace_id
                FROM (
                    SELECT
                        t.trace_id,
                        COALESCE(SUM(c.span_count) OVER (
                            ORDER BY t.first_span_timestamp_ticks, t.trace_id
                            ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING
                        ), 0) AS older_span_count
                    FROM telemetry_traces t
                    JOIN (SELECT trace_id, COUNT(*) AS span_count FROM telemetry_spans GROUP BY trace_id) c ON c.trace_id = t.trace_id
                    WHERE t.trace_id NOT IN @LargeTraceIds
                )
                WHERE older_span_count < @Remaining
            );
            """, new { LargeTraceIds = largeTraceIds, Remaining = target - spans }, transaction);

        return (traces, spans);
    }

    /// <summary>
    /// Recomputes what the store keeps about traces as a whole after some of their spans were deleted.
    /// </summary>
    /// <remarks>
    /// Trace lists are read from these summaries. One that still names a deleted span as its primary span would drop out of
    /// them. The rules for the primary span and the name are those of <see cref="UpsertTraces"/>: the first root span, or
    /// the first span when there's no root.
    /// </remarks>
    private static void RefreshTraceSummaries(SqliteConnection connection, SqliteTransaction transaction, string[] traceIds)
    {
        connection.Execute("""
            UPDATE telemetry_traces AS t
            SET first_span_timestamp_ticks = summary.first_start,
                last_span_end_timestamp_ticks = summary.last_end,
                duration_ticks = summary.last_end - summary.first_start,
                has_error = summary.has_error,
                primary_span_id = (
                    SELECT s.span_id
                    FROM telemetry_spans s
                    WHERE s.trace_id = t.trace_id
                    ORDER BY COALESCE(s.parent_span_id, '') <> '', s.start_time_ticks, s.span_id
                    LIMIT 1
                ),
                full_name = (
                    SELECT r.resource_name || ': ' || s.name
                    FROM telemetry_spans s
                    JOIN telemetry_resources r ON r.resource_id = s.resource_id
                    WHERE s.trace_id = t.trace_id
                    ORDER BY COALESCE(s.parent_span_id, '') <> '', s.start_time_ticks, s.span_id
                    LIMIT 1
                ),
                has_gen_ai = EXISTS (
                    SELECT 1
                    FROM telemetry_span_attributes a
                    WHERE a.trace_id = t.trace_id AND a.attribute_key IN ('gen_ai.system', 'gen_ai.provider.name') AND a.attribute_value <> ''
                )
            FROM (
                SELECT trace_id, MIN(start_time_ticks) AS first_start, MAX(end_time_ticks) AS last_end, MAX(status = @ErrorStatus) AS has_error
                FROM telemetry_spans
                WHERE trace_id IN @TraceIds
                GROUP BY trace_id
            ) AS summary
            WHERE t.trace_id = summary.trace_id;

            -- A span counts towards its own resource and towards the uninstrumented peer it calls, if any.
            UPDATE telemetry_trace_resources AS tr
            SET total_spans = COALESCE(counts.total_spans, 0),
                errored_spans = COALESCE(counts.errored_spans, 0)
            FROM telemetry_trace_resources AS existing
            LEFT JOIN (
                SELECT trace_id, resource_id, COUNT(*) AS total_spans, SUM(status = @ErrorStatus) AS errored_spans
                FROM (
                    SELECT trace_id, resource_id, status
                    FROM telemetry_spans
                    WHERE trace_id IN @TraceIds
                    UNION ALL
                    SELECT trace_id, uninstrumented_peer_resource_id, status
                    FROM telemetry_spans
                    WHERE trace_id IN @TraceIds AND uninstrumented_peer_resource_id IS NOT NULL
                )
                GROUP BY trace_id, resource_id
            ) AS counts ON counts.trace_id = existing.trace_id AND counts.resource_id = existing.resource_id
            WHERE existing.trace_id IN @TraceIds
              AND tr.trace_id = existing.trace_id
              AND tr.resource_id = existing.resource_id;

            -- A resource without spans left in the trace must not be kept because the summary lists it.
            DELETE FROM telemetry_trace_resources
            WHERE trace_id IN @TraceIds AND total_spans = 0;
            """, new { TraceIds = traceIds, ErrorStatus = (int)OtlpSpanStatusCode.Error }, transaction);
    }

    /// <summary>
    /// Records the start of the cumulative number series that the next metric point eviction removes the first point of.
    /// </summary>
    private void RememberEvictedSeriesStarts(SqliteConnection connection, SqliteTransaction transaction)
    {
        var starts = connection.Query<SeriesStartRecord>("""
            SELECT p.dimension_id AS DimensionId, MIN(p.start_time_unix_nano) AS StartTimeUnixNano
            FROM (
                SELECT dimension_id, point_type, start_time_unix_nano
                FROM telemetry_metric_points
                ORDER BY point_id
                LIMIT ((SELECT COUNT(*) FROM telemetry_metric_points) + @Divisor - 1) / @Divisor
            ) p
            JOIN telemetry_metric_dimensions d ON d.dimension_id = p.dimension_id
            JOIN telemetry_metric_instruments i ON i.instrument_id = d.instrument_id
            WHERE p.point_type <> @HistogramPointType AND i.aggregation_temporality = @Cumulative
            GROUP BY p.dimension_id;
            """, new { Divisor = EvictionDivisor, HistogramPointType, Cumulative = (int)OtlpAggregationTemporality.Cumulative }, transaction);
        foreach (var start in starts)
        {
            // Only the first eviction sees the series' own first point. Later ones see a chained start.
            _evictedSeriesStarts.TryAdd(start.DimensionId, start.StartTimeUnixNano);
        }
    }

    internal sealed class SeriesStartRecord
    {
        public required long DimensionId { get; init; }
        public required long StartTimeUnixNano { get; init; }
    }
}
