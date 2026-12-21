// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Otlp.Model;
using Dapper;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private string GetFlowResourcesSql(IReadOnlyList<ResourceKey> resourceKeys)
    {
        // Unlike the trace picker, a graph node without an instance ID doesn't stand for every replica.
        // Resolve exact keys and put only numeric database IDs into the SQL, as in GetResourceIdSqlList.
        return ReadCache(() =>
        {
            var ids = resourceKeys
                .Select(key => _cachedResourcesByKey.GetValueOrDefault(key))
                .OfType<CachedResource>()
                .Select(resource => resource.ResourceId.ToString(CultureInfo.InvariantCulture));
            return $"SELECT resource_id FROM telemetry_resources WHERE resource_id IN ({string.Join(',', ids)})";
        });
    }

    private DateTime? GetLatestResourceFlowCallTimeFromDatabase(IReadOnlyList<ResourceKey> resourceKeys, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);

        // Walk each resource's span-time index newest first and stop at its first cross-resource call.
        // Later local spans or calls outside the graph must not move the recording's flow window.
        var ticks = connection.QuerySingle<long?>($"""
            WITH flow_resources AS ({GetFlowResourcesSql(resourceKeys)})
            SELECT MAX((
                SELECT s.start_time_ticks
                FROM telemetry_spans s
                WHERE s.resource_id = r.resource_id AND (
                    (s.uninstrumented_peer_resource_id <> s.resource_id
                        AND s.uninstrumented_peer_resource_id IN (SELECT resource_id FROM flow_resources))
                    OR EXISTS (
                        SELECT 1 FROM telemetry_spans p
                        WHERE p.trace_id = s.trace_id AND p.span_id = s.parent_span_id AND p.resource_id <> s.resource_id
                            AND p.resource_id IN (SELECT resource_id FROM flow_resources)))
                ORDER BY s.start_time_ticks DESC
                LIMIT 1
            ))
            FROM flow_resources r;
            """);
        return ticks is { } value ? new DateTime(value, DateTimeKind.Utc) : null;
    }

    private GetResourceFlowResponse GetResourceFlowFromDatabase(GetResourceFlowRequest request, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);

        var parameters = new DynamicParameters();
        parameters.Add("FlowStartTicks", request.StartTime.Ticks);
        parameters.Add("FlowEndTicks", request.EndTime.Ticks);
        // Only calls with both endpoints in the graph count toward the limit and the extra row used to detect truncation.
        parameters.Add("FlowMaxCount", (long)Math.Max(request.MaxCallCount, 0) + 1);
        parameters.Add("ClientKind", (int)OtlpSpanKind.Client);
        parameters.Add("ProducerKind", (int)OtlpSpanKind.Producer);
        parameters.Add("ConsumerKind", (int)OtlpSpanKind.Consumer);
        parameters.Add("ErrorStatus", (int)OtlpSpanStatusCode.Error);

        // The calls of one trace are found the same way, with the other traces of the window left out. Without a trace
        // there is nothing to add, so the query for every trace stays the same.
        var callTraceFilter = "";
        var peerTraceFilter = "";
        if (request.TraceId is { } traceId)
        {
            parameters.Add("FlowTraceId", traceId);
            callTraceFilter = "AND c.trace_id = @FlowTraceId";
            peerTraceFilter = "AND s.trace_id = @FlowTraceId";
        }

        // A call is a span whose parent is in another resource, or a client or producer span that names an
        // uninstrumented peer (the peer is only recorded on spans without children, so no call is counted twice).
        // Both halves start from the resources so that the span window is read through the index of a resource's
        // spans in time order instead of scanning every span.
        // The duration is the caller's view of the call: the client span lasts until the response arrived. A message's
        // producer span ends when the message is sent, which says nothing about the receiver, so the receiver's span is used.
        var records = connection.Query<ResourceFlowCallRecord>($"""
            WITH flow_resources AS ({GetFlowResourcesSql(request.ResourceKeys)})
            SELECT
                p.resource_id AS SourceResourceId,
                c.resource_id AS TargetResourceId,
                c.trace_id AS TraceId,
                c.start_time_ticks AS StartTimeTicks,
                CASE WHEN p.kind = @ClientKind AND c.kind <> @ConsumerKind
                    THEN p.end_time_ticks - p.start_time_ticks
                    ELSE c.end_time_ticks - c.start_time_ticks
                END AS DurationTicks,
                CASE WHEN c.status = @ErrorStatus OR (p.kind IN (@ClientKind, @ProducerKind) AND p.status = @ErrorStatus)
                    THEN 1 ELSE 0
                END AS IsError,
                CASE WHEN c.kind = @ConsumerKind OR p.kind = @ProducerKind THEN 1 ELSE 0 END AS IsAsync
            FROM flow_resources r
            CROSS JOIN telemetry_spans c
                ON c.resource_id = r.resource_id
                AND c.start_time_ticks >= @FlowStartTicks
                AND c.start_time_ticks < @FlowEndTicks
                {callTraceFilter}
            JOIN telemetry_spans p
                ON p.trace_id = c.trace_id
                AND p.span_id = c.parent_span_id
            WHERE p.resource_id <> c.resource_id
                AND p.resource_id IN (SELECT resource_id FROM flow_resources)
            UNION ALL
            SELECT
                s.resource_id,
                s.uninstrumented_peer_resource_id,
                s.trace_id,
                s.start_time_ticks,
                s.end_time_ticks - s.start_time_ticks,
                CASE WHEN s.status = @ErrorStatus THEN 1 ELSE 0 END,
                CASE WHEN s.kind = @ProducerKind THEN 1 ELSE 0 END
            FROM flow_resources r
            CROSS JOIN telemetry_spans s
                ON s.resource_id = r.resource_id
                AND s.start_time_ticks >= @FlowStartTicks
                AND s.start_time_ticks < @FlowEndTicks
                {peerTraceFilter}
            WHERE s.uninstrumented_peer_resource_id IS NOT NULL
                AND s.uninstrumented_peer_resource_id <> s.resource_id
                AND s.uninstrumented_peer_resource_id IN (SELECT resource_id FROM flow_resources)
            ORDER BY StartTimeTicks DESC
            LIMIT @FlowMaxCount;
            """, parameters).AsList();

        var isTruncated = records.Count > request.MaxCallCount;
        var calls = new List<ResourceFlowCall>(Math.Min(records.Count, Math.Max(request.MaxCallCount, 0)));
        foreach (var record in records.Take(Math.Max(request.MaxCallCount, 0)))
        {
            calls.Add(new ResourceFlowCall(
                record.SourceResourceId,
                record.TargetResourceId,
                record.TraceId,
                new DateTime(record.StartTimeTicks, DateTimeKind.Utc),
                TimeSpan.FromTicks(Math.Max(record.DurationTicks, 0)),
                record.IsError != 0,
                record.IsAsync != 0));
        }

        var edges = new List<ResourceFlowEdge>();
        foreach (var summary in ResourceFlowAggregator.Summarize(calls, request.StartTime, request.EndTime))
        {
            // A resource can be deleted after the rows are read, invalidating its cached metadata.
            if (GetCachedResource(summary.SourceResourceId) is not { } source || GetCachedResource(summary.TargetResourceId) is not { } target)
            {
                continue;
            }

            edges.Add(new ResourceFlowEdge
            {
                Source = source,
                Target = target,
                CallCount = summary.CallCount,
                ErrorCount = summary.ErrorCount,
                IsAsync = summary.IsAsync,
                CallsPerMinute = summary.CallsPerMinute,
                AverageDuration = summary.AverageDuration,
                MedianDuration = summary.MedianDuration,
                P95Duration = summary.P95Duration,
                MaxDuration = summary.MaxDuration,
                LastCallTime = summary.LastCallTime,
                LatestTraceId = summary.LatestTraceId,
                LatestFailedTraceId = summary.LatestFailedTraceId
            });
        }

        return new GetResourceFlowResponse
        {
            Edges = edges,
            IsTruncated = isTruncated
        };
    }

    internal sealed class ResourceFlowCallRecord
    {
        public long SourceResourceId { get; init; }
        public long TargetResourceId { get; init; }
        public required string TraceId { get; init; }
        public long StartTimeTicks { get; init; }
        public long DurationTicks { get; init; }
        public long IsError { get; init; }
        public long IsAsync { get; init; }
    }
}
