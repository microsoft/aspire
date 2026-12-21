// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Dapper;

namespace Aspire.Dashboard.Otlp.Storage;

// Reads all logs and traces in pages, for writing a recording. GetLogsAsync and GetTracesAsync also return pages, but each
// call counts every item and skips the earlier ones with OFFSET, so reading a store through them takes time that grows with
// the square of its size: hours for the millions of logs a multi-gigabyte recording can hold. These methods stream the items
// from one query instead, as ReadInstrumentPages does for metrics.
//
// Each read runs in one transaction, so all its pages come from one snapshot. Enumerate the result to the end or dispose it,
// to release the connection.
public sealed partial class SqliteTelemetryRepository
{
    /// <summary>
    /// Reads all logs, oldest first, in pages of at most <paramref name="pageSize"/> logs.
    /// </summary>
    internal IEnumerable<List<OtlpLogEntry>> ReadLogPages(int pageSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);

        // The order matches ix_telemetry_logs_order, so SQLite walks the index instead of sorting the whole table first.
        var records = connection.Query<PageLogRecord>("""
            SELECT
                l.log_id AS LogId,
                l.resource_id AS ResourceId,
                l.resource_view_id AS ResourceViewId,
                l.scope_id AS ScopeId,
                l.timestamp_ticks AS TimestampTicks,
                l.flags AS Flags,
                l.severity AS Severity,
                l.severity_number AS SeverityNumber,
                l.message AS Message,
                l.span_id AS SpanId,
                l.trace_id AS TraceId,
                l.parent_id AS ParentId,
                l.original_format AS OriginalFormat,
                l.event_name AS EventName
            FROM telemetry_logs l
            ORDER BY l.timestamp_ticks, l.log_id;
            """, transaction: transaction, buffered: false);

        foreach (var page in records.Chunk(pageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var logs = MaterializeLogs(connection, [.. page], transaction);
            if (logs.Count > 0)
            {
                yield return logs;
            }
        }
    }

    /// <summary>
    /// Reads all traces with their spans, oldest first, in pages of at most <paramref name="pageSize"/> traces.
    /// </summary>
    internal IEnumerable<List<OtlpTrace>> ReadTracePages(int pageSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);

        var traceIds = connection.Query<string>("""
            SELECT trace_id
            FROM telemetry_traces
            ORDER BY first_span_timestamp_ticks, trace_id;
            """, transaction: transaction, buffered: false);

        foreach (var page in traceIds.Chunk(pageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var traces = new List<OtlpTrace>(page.Length);
            foreach (var batch in page.Chunk(MaxTraceBatchSize))
            {
                var tracesById = MaterializeTraces(connection, batch, transaction);
                traces.AddRange(batch.Select(traceId => tracesById.GetValueOrDefault(traceId)).OfType<OtlpTrace>());
            }

            if (traces.Count > 0)
            {
                yield return traces;
            }
        }
    }
}
