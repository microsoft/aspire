// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string?>> s_noDimensionFilters = new Dictionary<string, IReadOnlyList<string?>>();

    // Reads every stored point of an instrument at full fidelity, ordered so that the points describing the same
    // observation are adjacent with the newest first. That is the key the instrument read deduplicates on (see
    // s_effectiveMetricPointsCteSql): a delta number is observed at its end, everything else at its start, per
    // dimension and histogram aggregation. NULL aggregation IDs sort together, matching PARTITION BY.
    private static readonly string s_exportMetricPointsSql = string.Create(CultureInfo.InvariantCulture, $"""
        SELECT
            p.point_id AS PointId,
            p.dimension_id AS DimensionId,
            p.point_type AS PointType,
            p.start_time_unix_nano AS StartTimeUnixNano,
            p.end_time_unix_nano AS EndTimeUnixNano,
            p.repeat_count AS RepeatCount,
            p.integer_value AS IntegerValue,
            p.double_value AS DoubleValue,
            p.histogram_sum AS HistogramSum,
            p.histogram_count AS HistogramCount,
            p.histogram_aggregation_start_unix_nano AS HistogramAggregationStartUnixNano,
            p.histogram_aggregation_id AS HistogramAggregationId,
            i.aggregation_temporality AS AggregationTemporality,
            p.point_type AS SourcePointType,
            p.start_time_unix_nano AS SourceStartTimeUnixNano,
            p.end_time_unix_nano AS SourceEndTimeUnixNano,
            p.bucket_counts AS BucketCounts,
            p.explicit_bounds AS ExplicitBounds
        FROM telemetry_metric_points p
        JOIN telemetry_metric_dimensions d ON d.dimension_id = p.dimension_id
        JOIN telemetry_metric_instruments i ON i.instrument_id = d.instrument_id
        WHERE d.instrument_id IN @InstrumentIds
        ORDER BY
            p.dimension_id,
            CASE
                WHEN p.point_type <> {HistogramPointType} AND i.aggregation_temporality = {(int)OtlpAggregationTemporality.Delta}
                    THEN p.end_time_unix_nano
                ELSE p.start_time_unix_nano
            END,
            p.histogram_aggregation_id,
            p.point_id DESC;
        """);

    /// <summary>
    /// Reads all of an instrument's data at full fidelity, in pages of at most <paramref name="maxPointsPerPage"/> points.
    /// Only the resource that exactly matches <paramref name="resourceKey"/> is read, including its instance ID when
    /// that is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="GetInstrumentAsync"/> loads an instrument's whole history at once. Writing a recording reads every
    /// instrument, and a recording lifts the per-dimension point limit, so one busy counter can hold most of a large store.
    /// Paging keeps the memory needed per page bounded instead.
    /// </para>
    /// <para>
    /// The points are the ones <see cref="GetInstrumentAsync"/> returns for the whole time range: when an observation was
    /// stored more than once (an exporter sent it again), only the newest copy is returned, with the same exemplars.
    /// One difference: points of a cumulative number series all carry the series' start, as OTLP expects, rather than
    /// the start of the interval since the previous point.
    /// Paging by time window can't do that, because a level or histogram interval that overlaps two windows
    /// would be returned by both. Instead, one query streams the points ordered by the deduplication key, so copies of an
    /// observation are adjacent and never split across pages.
    /// </para>
    /// <para>
    /// The read runs in one transaction, so all pages come from one snapshot. Enumerate the result to the end or
    /// dispose it, to release the connection.
    /// </para>
    /// </remarks>
    internal IEnumerable<OtlpInstrumentData> ReadInstrumentPages(
        ResourceKey resourceKey,
        string meterName,
        string instrumentName,
        int maxPointsPerPage,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPointsPerPage, 1);

        // Look the resource up exactly. Elsewhere a key without an instance ID matches every instance of the service,
        // which would export each instance's points under the first one's identity, and again for each instance.
        var instruments = ReadCache(() => _cachedResourcesByKey.TryGetValue(resourceKey, out var resource)
            ? resource.Scopes.Values
                .Where(scope => string.Equals(scope.Scope.Scope.Name, meterName, StringComparison.Ordinal))
                .SelectMany(scope => scope.Instruments.Values)
                .Where(instrument => string.Equals(instrument.Summary.Name, instrumentName, StringComparison.Ordinal))
                .ToList()
            : []);
        if (instruments.Count == 0)
        {
            yield break;
        }

        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);

        var dimensions = GetMetricDimensions(
            connection,
            transaction,
            instruments,
            s_noDimensionFilters,
            knownAttributeValues: new(),
            out var hasOverflow).ToDictionary(dimension => dimension.DimensionId, dimension => dimension.Scope.Attributes);

        var points = connection.Query<MetricPointDataRecord>(
            s_exportMetricPointsSql,
            new { InstrumentIds = instruments.Select(instrument => instrument.InstrumentId) },
            transaction,
            buffered: false);

        // The start of each dimension's cumulative number series: its first point's start, which is the start its first
        // export reported. See CreateInstrumentPage.
        var seriesStarts = new Dictionary<long, long>();

        // The kept points of the current page, and the copies dropped in favor of one of them (copy ID, kept ID).
        var page = new List<MetricPointDataRecord>(Math.Min(maxPointsPerPage, 1_024));
        var droppedCopies = new List<(long CopyPointId, long KeptPointId)>();
        MetricPointDataRecord? kept = null;
        foreach (var point in points)
        {
            if (kept is not null && IsSameObservation(kept, point))
            {
                // The instrument read attaches a copy's exemplars to the kept point only when both have the same type and
                // stored start (see MaterializeMetricExemplars). A resent delta number is stored with a later start, so
                // its older copy's exemplars aren't returned there, and aren't here either.
                if (point.PointType == kept.PointType && point.StartTimeUnixNano == kept.StartTimeUnixNano)
                {
                    droppedCopies.Add((point.PointId, kept.PointId));
                }
                continue;
            }

            // Copies follow the point they duplicate, so a full page is only written once the next observation starts:
            // by then every copy of its last point has been seen.
            if (page.Count == maxPointsPerPage)
            {
                yield return CreateInstrumentPage(connection, transaction, instruments[0].Summary, dimensions, hasOverflow, seriesStarts, page, droppedCopies);
                cancellationToken.ThrowIfCancellationRequested();
                page.Clear();
                droppedCopies.Clear();
            }

            // Points are ordered by start within a dimension, so the first one seen starts the series, unless eviction
            // removed earlier ones.
            if (IsCumulativeNumber(point))
            {
                seriesStarts.TryAdd(point.DimensionId, _evictedSeriesStarts.GetValueOrDefault(point.DimensionId, point.StartTimeUnixNano));
            }

            page.Add(point);
            kept = point;
        }

        if (page.Count > 0)
        {
            yield return CreateInstrumentPage(connection, transaction, instruments[0].Summary, dimensions, hasOverflow, seriesStarts, page, droppedCopies);
        }
    }

    private static bool IsSameObservation(MetricPointDataRecord kept, MetricPointDataRecord point) =>
        kept.DimensionId == point.DimensionId &&
        GetObservationTimeUnixNano(kept) == GetObservationTimeUnixNano(point) &&
        kept.HistogramAggregationId == point.HistogramAggregationId;

    private static bool IsCumulativeNumber(MetricPointDataRecord point) =>
        point.PointType != HistogramPointType && point.AggregationTemporality == (int)OtlpAggregationTemporality.Cumulative;

    private static long GetObservationTimeUnixNano(MetricPointDataRecord point) =>
        point.PointType != HistogramPointType && point.AggregationTemporality == (int)OtlpAggregationTemporality.Delta
            ? point.EndTimeUnixNano
            : point.StartTimeUnixNano;

    private OtlpInstrumentData CreateInstrumentPage(
        SqliteConnection connection,
        SqliteTransaction transaction,
        OtlpInstrumentSummary summary,
        Dictionary<long, KeyValuePair<string, string>[]> dimensionAttributes,
        bool hasOverflow,
        Dictionary<long, long> seriesStarts,
        List<MetricPointDataRecord> points,
        List<(long CopyPointId, long KeptPointId)> droppedCopies)
    {
        var exemplars = ReadExportExemplars(connection, transaction, points, droppedCopies);
        var dimensions = new List<DimensionScope>();
        DimensionScope? dimension = null;
        var dimensionId = 0L;
        foreach (var point in points)
        {
            // Points are ordered by dimension, so each dimension is one run of the page.
            if (dimension is null || point.DimensionId != dimensionId)
            {
                dimensionId = point.DimensionId;
                dimension = new DimensionScope(_otlpContext.Options.MaxMetricsCount, dimensionAttributes[dimensionId]);
                dimensions.Add(dimension);
            }

            // The store chains number points: each one's start is the previous one's end, so a dashboard chart can tell
            // the interval each value covers. In OTLP, every point of a cumulative series instead carries the series'
            // start, and a new start means the counter reset. Exporting the stored starts would make tools read every
            // point as a reset, so cumulative numbers are given their series' start. A real reset can't be told apart
            // in the store; it shows as a drop in the value. Histograms store their aggregation start separately.
            var value = IsCumulativeNumber(point)
                ? CreateMetricValue(point, seriesStarts[point.DimensionId])
                : CreateMetricValue(point);
            value.Exemplars.AddRange(exemplars[point.PointId]);
            dimension.Values.Add(value);
        }

        return new OtlpInstrumentData
        {
            Summary = summary,
            Dimensions = dimensions,
            KnownAttributeValues = new(),
            HasOverflow = hasOverflow
        };
    }

    /// <summary>
    /// Reads the exemplars of a page's points and of the copies dropped in their favor, keyed by the kept point's ID,
    /// as <see cref="GetInstrumentAsync"/> attaches them.
    /// </summary>
    private static ILookup<long, MetricsExemplar> ReadExportExemplars(
        SqliteConnection connection,
        SqliteTransaction transaction,
        List<MetricPointDataRecord> points,
        List<(long CopyPointId, long KeptPointId)> droppedCopies)
    {
        var pointIds = points.Select(point => point.PointId)
            .Concat(droppedCopies.Select(copy => copy.CopyPointId))
            .ToArray();
        var keptPointIdByPointId = droppedCopies.ToDictionary(copy => copy.CopyPointId, copy => copy.KeptPointId);

        var records = new List<ExportExemplarRecord>();
        foreach (var pointIdBatch in pointIds.Chunk(MaxMetricReadBatchSize))
        {
            records.AddRange(connection.Query<ExportExemplarRecord>("""
                SELECT
                    e.exemplar_id AS ExemplarId,
                    e.point_id AS PointId,
                    e.time_unix_nano AS TimeUnixNano,
                    e.exemplar_value AS ExemplarValue,
                    e.span_id AS SpanId,
                    e.trace_id AS TraceId
                FROM telemetry_metric_exemplars e
                WHERE e.point_id IN @PointIds;
                """, new { PointIds = pointIdBatch }, transaction));
        }

        if (records.Count == 0)
        {
            return Array.Empty<KeyValuePair<long, MetricsExemplar>>().ToLookup(pair => pair.Key, pair => pair.Value);
        }

        var attributes = MaterializeMetricExemplarAttributes(connection, transaction, records.Select(record => record.ExemplarId).ToArray());
        return records
            .Select(record => (KeptPointId: keptPointIdByPointId.GetValueOrDefault(record.PointId, record.PointId), Record: record))
            .OrderBy(item => item.KeptPointId)
            .ThenBy(item => item.Record.ExemplarId)
            .ToLookup(
                item => item.KeptPointId,
                item => new MetricsExemplar
                {
                    TimeUnixNano = checked((ulong)item.Record.TimeUnixNano),
                    Value = item.Record.ExemplarValue,
                    SpanId = item.Record.SpanId,
                    TraceId = item.Record.TraceId,
                    Attributes = attributes[item.Record.ExemplarId].Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue)).ToArray()
                });
    }

    internal sealed class ExportExemplarRecord
    {
        public required long ExemplarId { get; init; }
        public required long PointId { get; init; }
        public required long TimeUnixNano { get; init; }
        public required double ExemplarValue { get; init; }
        public required string SpanId { get; init; }
        public required string TraceId { get; init; }
    }
}
