// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using Aspire.Dashboard.Configuration;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Aspire.Dashboard.Otlp.Storage;

/// <summary>
/// Tracks the size of a recording's telemetry store and decides what the store accepts once it reaches its budget.
/// </summary>
/// <remarks>
/// Only recordings (<c>aspire otel record</c>) have a budget. The repository measures the store after every write and
/// either evicts the oldest telemetry (<see cref="RecordingWhenFull.Rolling"/>) or starts dropping new telemetry
/// (<see cref="RecordingWhenFull.Stop"/>). Dropped items are reported to OTLP clients as partial success, which the
/// OTLP specification says clients must not retry, so a full recorder doesn't cause export errors in the app.
/// See https://opentelemetry.io/docs/specs/otlp/#partial-success.
/// </remarks>
internal sealed class TelemetryStorageBudget
{
    // In stop mode, new traces, logs and metrics are rejected from this fraction of the budget. The rest is a reserve
    // for late spans of traces that are already recorded, so the traces kept at the beginning of a recording are
    // complete instead of missing the child spans that finish after the store filled up.
    internal const double StopModeSoftLimitRatio = 0.95;

    // Rolling mode evicts down to this fraction of the budget rather than to the budget itself, so a store at its
    // budget doesn't run an eviction pass after every OTLP request.
    internal const double RollingTargetRatio = 0.9;

    private long _usedBytes;
    private long _receivedSpans;
    private long _receivedLogs;
    private long _receivedMetricPoints;
    private long _droppedSpans;
    private long _droppedLogs;
    private long _droppedMetricPoints;
    private long _evictedTraces;
    private long _evictedSpans;
    private long _evictedLogs;
    private long _evictedMetricPoints;
    private long _rejectedSpans;
    private long _rejectedLogs;
    private long _rejectedMetricPoints;
    private volatile bool _isSoftFull;
    private volatile bool _isHardFull;
    private volatile bool _isClosed;

    public TelemetryStorageBudget(long maxBytes, RecordingWhenFull policy)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBytes, 0);

        MaxBytes = maxBytes;
        Policy = policy;
    }

    public long MaxBytes { get; }

    public RecordingWhenFull Policy { get; }

    public long UsedBytes => Interlocked.Read(ref _usedBytes);

    /// <summary>
    /// Gets the number of spans sent to the recording, whether they were stored or dropped.
    /// </summary>
    /// <remarks>
    /// The received counts tell an empty recording apart from one whose data was all dropped. The store's size
    /// can't: the schema and resource metadata take space even when no telemetry arrived. They count arrivals, so
    /// an item an exporter sends more than once (the same span ID again, for example on a retry) is counted each
    /// time but stored once. They can therefore exceed what the recording holds, even with nothing dropped.
    /// </remarks>
    public long ReceivedSpans => Interlocked.Read(ref _receivedSpans);

    public long ReceivedLogs => Interlocked.Read(ref _receivedLogs);

    public long ReceivedMetricPoints => Interlocked.Read(ref _receivedMetricPoints);

    public long DroppedSpans => Interlocked.Read(ref _droppedSpans);

    public long DroppedLogs => Interlocked.Read(ref _droppedLogs);

    public long DroppedMetricPoints => Interlocked.Read(ref _droppedMetricPoints);

    public long EvictedTraces => Interlocked.Read(ref _evictedTraces);

    /// <summary>
    /// Gets the number of spans evicted from traces that were otherwise kept. Spans of evicted traces aren't included.
    /// </summary>
    public long EvictedSpans => Interlocked.Read(ref _evictedSpans);

    public long EvictedLogs => Interlocked.Read(ref _evictedLogs);

    public long EvictedMetricPoints => Interlocked.Read(ref _evictedMetricPoints);

    /// <summary>
    /// Gets the number of spans the store refused for reasons other than the budget, such as invalid data.
    /// </summary>
    /// <remarks>
    /// The rejected counts are separate from the dropped ones because the remedy differs: a larger budget doesn't help.
    /// Without them, an app that only sends an unsupported kind of metric would get an empty recording and no reason.
    /// </remarks>
    public long RejectedSpans => Interlocked.Read(ref _rejectedSpans);

    public long RejectedLogs => Interlocked.Read(ref _rejectedLogs);

    public long RejectedMetricPoints => Interlocked.Read(ref _rejectedMetricPoints);

    /// <summary>
    /// Gets a value indicating whether telemetry was lost because of the budget, either dropped or evicted.
    /// </summary>
    public bool IsTruncated =>
        DroppedSpans > 0 || DroppedLogs > 0 || DroppedMetricPoints > 0 ||
        EvictedTraces > 0 || EvictedSpans > 0 || EvictedLogs > 0 || EvictedMetricPoints > 0;

    /// <summary>
    /// Gets a value indicating whether new telemetry is rejected. Spans for traces that already exist are still
    /// accepted until <see cref="RejectsAllTelemetry"/> is set.
    /// </summary>
    public bool RejectsNewTelemetry => _isClosed || _isSoftFull;

    /// <summary>
    /// Gets a value indicating whether all telemetry is rejected, including late spans for existing traces.
    /// </summary>
    public bool RejectsAllTelemetry => _isClosed || _isHardFull;

    /// <summary>
    /// Gets a value indicating whether ingestion is closed because the recording is being written to its output.
    /// </summary>
    public bool IsClosed => _isClosed;

    /// <summary>
    /// Rejects all further telemetry so the store doesn't change while it is written to the recording output.
    /// </summary>
    public void Close() => _isClosed = true;

    public void RecordReceivedSpans(long count) => Interlocked.Add(ref _receivedSpans, count);

    public void RecordReceivedLogs(long count) => Interlocked.Add(ref _receivedLogs, count);

    public void RecordReceivedMetricPoints(long count) => Interlocked.Add(ref _receivedMetricPoints, count);

    public void RecordDroppedSpans(long count) => Interlocked.Add(ref _droppedSpans, count);

    public void RecordDroppedLogs(long count) => Interlocked.Add(ref _droppedLogs, count);

    public void RecordDroppedMetricPoints(long count) => Interlocked.Add(ref _droppedMetricPoints, count);

    public void RecordRejectedSpans(long count) => Interlocked.Add(ref _rejectedSpans, count);

    public void RecordRejectedLogs(long count) => Interlocked.Add(ref _rejectedLogs, count);

    public void RecordRejectedMetricPoints(long count) => Interlocked.Add(ref _rejectedMetricPoints, count);

    public void RecordEvicted(long traces, long spans, long logs, long metricPoints)
    {
        Interlocked.Add(ref _evictedTraces, traces);
        Interlocked.Add(ref _evictedSpans, spans);
        Interlocked.Add(ref _evictedLogs, logs);
        Interlocked.Add(ref _evictedMetricPoints, metricPoints);
    }

    /// <summary>
    /// Stops accepting new telemetry in stop mode after a write was rejected because it didn't fit. Late spans of
    /// recorded traces are still accepted while they fit.
    /// </summary>
    public void MarkNearlyFull() => _isSoftFull = true;

    /// <summary>
    /// Records the store's current size and, in stop mode, whether it has reached its limits.
    /// </summary>
    public void UpdateUsage(long usedBytes)
    {
        Interlocked.Exchange(ref _usedBytes, usedBytes);

        if (Policy == RecordingWhenFull.Stop)
        {
            // Once full, the store stays full. Deletes free pages, but a stop-mode recording never deletes, and
            // reopening after a transient dip would interleave late, unrelated telemetry into the kept beginning.
            if (usedBytes >= MaxBytes * StopModeSoftLimitRatio)
            {
                _isSoftFull = true;
            }

            if (usedBytes >= MaxBytes)
            {
                _isHardFull = true;
            }
        }
    }

    /// <summary>
    /// Measures the bytes the store's pages hold, excluding free pages.
    /// </summary>
    /// <remarks>
    /// SQLite doesn't shrink the database file when rows are deleted. It keeps the freed pages on a free list and
    /// reuses them for later writes, so the file size stops growing once eviction starts but doesn't fall. Counting
    /// only the pages in use makes eviction observable and makes the budget a bound on the data, not the file.
    /// The page count includes pages that are only in the write-ahead log, as seen by this connection.
    /// See https://sqlite.org/pragma.html#pragma_page_count and https://sqlite.org/pragma.html#pragma_freelist_count.
    /// </remarks>
    /// <param name="connection">The connection to measure through.</param>
    /// <param name="transaction">
    /// The connection's open transaction, if any. Measured inside a write's transaction, the size includes the write's
    /// uncommitted changes, which is how stop mode checks whether a write fits before committing it.
    /// </param>
    public static long MeasureUsedBytes(SqliteConnection connection, IDbTransaction? transaction)
    {
        var pageCount = connection.QuerySingle<long>("PRAGMA page_count;", transaction: transaction);
        var freePageCount = connection.QuerySingle<long>("PRAGMA freelist_count;", transaction: transaction);
        var pageSize = connection.QuerySingle<long>("PRAGMA page_size;", transaction: transaction);

        return (pageCount - freePageCount) * pageSize;
    }
}
