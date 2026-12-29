// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private const int MaxMetricReadBatchSize = 500;
    private static readonly string s_metricPointRangeFilterSql = GetMetricPointRangeFilterSql(point: "p", instrument: "i");
    private static readonly string s_metricSourcePointRangeFilterSql = GetMetricPointRangeFilterSql(point: "source", instrument: "i");
    private static readonly string s_selectedMetricPointsCteSql = $"""
        selected_metric_points AS (
            SELECT
                p.point_id,
                p.dimension_id,
                p.point_type,
                p.start_time_unix_nano,
                p.first_end_time_unix_nano,
                p.end_time_unix_nano,
                p.repeat_count,
                p.integer_value,
                p.double_value,
                p.increase,
                p.histogram_sum,
                p.histogram_count,
                p.histogram_aggregation_start_unix_nano,
                p.histogram_aggregation_id,
                i.aggregation_temporality,
                i.is_monotonic
            FROM telemetry_metric_points p
            JOIN telemetry_metric_dimensions d ON d.dimension_id = p.dimension_id
            JOIN telemetry_metric_instruments i ON i.instrument_id = d.instrument_id
            JOIN metric_dimension_query_ranges r ON r.dimension_id = p.dimension_id
            WHERE {s_metricPointRangeFilterSql}
        )
        """;
    private static readonly string s_effectiveMetricPointsCteSql = $"""
        {s_selectedMetricPointsCteSql},
        ranked_metric_points AS (
            SELECT
                p.*,
                -- Delta numbers of a dimension with the same end are the same observation exported again, and the newest
                -- one wins. Other points are all kept: each has its own part of a counter's increase, and a unique index
                -- already replaces histograms that are exported again.
                ROW_NUMBER() OVER (
                    PARTITION BY
                        p.dimension_id,
                        CASE
                            WHEN p.point_type <> {HistogramPointType} AND p.aggregation_temporality = {(int)OtlpAggregationTemporality.Delta}
                                THEN p.end_time_unix_nano
                            ELSE p.point_id
                        END
                    ORDER BY p.point_id DESC) AS point_rank
            FROM selected_metric_points p
        ),
        effective_metric_points AS (
            SELECT *
            FROM ranked_metric_points
            WHERE point_rank = 1
        )
        """;

    /// <summary>
    /// Gets the filter for the points of a dimension in its query range, joined to the range as <c>r</c>.
    /// </summary>
    private static string GetMetricPointRangeFilterSql(string point, string instrument) => string.Create(CultureInfo.InvariantCulture, $"""
        {point}.end_time_unix_nano >= r.start_time_unix_nano
        -- Buckets are only an index prefilter. The exact checks still apply to windows within a bucket.
        AND {point}.end_time_bucket >= r.start_time_unix_nano / {MetricTimeBucketWidthUnixNano}
        -- A level or histogram interval overlapping the window is part of it, but a delta number is observed at its end,
        -- which belongs to (start, end], like a chart interval. One after the window would otherwise join a rollup in the
        -- window and move its sum out of it. One at the start belongs to the interval before, which a refreshing chart
        -- keeps from its previous read.
        AND CASE
            WHEN {point}.point_type <> {HistogramPointType} AND {instrument}.aggregation_temporality = {(int)OtlpAggregationTemporality.Delta}
                THEN {point}.end_time_unix_nano > r.start_time_unix_nano AND {point}.end_time_unix_nano <= @EndUnixNano
            ELSE {point}.start_time_unix_nano <= @EndUnixNano
        END
        """);

    // An aggregation identity separates cumulative histogram resets within one rollup. Delta histograms each have their
    // own identity and retain their interval start, so none are discarded.
    // A rollup of a level, such as a gauge or a cumulative counter's total, keeps its largest number for the graph and its
    // latest number, which is the current value. A counter's latest is lower than its largest when the app restarted. Each
    // keeps its own times, because the latest can be repeated long after the rollup and the largest would otherwise appear
    // to last as long.
    // The latest number of a cumulative counter also has the increase of the whole rollup. Totals of 100, 110, 5 and 120
    // increase by 10, 5 and 115, so the rollup's is 130. It starts where the first of those increases did. The first total
    // of a series has no increase, so it only counts from when it was first exported, and only if it was repeated.
    // An increase can end long after its rollup, for example when the app is paused in a debugger. Combining it with the
    // increases before it would spread them over the pause too: +100 at 9.1-9.2s and +1 at 9.2-20s would be a steady +101
    // at 9.1-20s. The ones before it are kept as a separate, earlier increase. Only the latest can end after the rollup,
    // because each increase starts where the previous one ended. Exports at the same time have no duration to spread an
    // increase over, so they stay combined when they are all that's before it.
    // Known limitation: the rate is too low when an app stops and restarts within one rollup, because the time it was stopped
    // is counted. +10 at 0-10s and then +120 at 30-40s, after a restart, is a rate of 130 / 40s rather than 130 / 20s. This
    // isn't addressed because the total increase is still right and the effect is small. The time can't be longer than a
    // rollup, which is at most a tenth of a graph interval, or half of one in a 1 minute graph. A fix would have to split a
    // rollup at every restart, and it can only have one earlier increase.
    // Delta numbers are changes that the counter charts add up, so the ones in a rollup become their sum, observed once.
    // Each one is observed at its end, and its start is the previous export's end however long ago that was, so delta
    // numbers are grouped by their end: grouping by start would move a sparse export into the rollup of an earlier one.
    // Like a chart interval, a group includes its end and not its start, so an export at 120s is in the same chart interval
    // as its group. Integers are added up as doubles, because SQLite's SUM throws when integers overflow, which would stop
    // the instrument's charts loading. A sum above 2^53 is rounded, as it would be when charted.
    // Cumulative histograms start at their earliest source interval, not the rounded bucket boundary: rounding a reset at
    // 3.5s to 3s would lower the preceding window's count.
    private static readonly string s_rolledUpMetricPointsCteSql = $"""
        {s_effectiveMetricPointsCteSql},
        classified_metric_points AS (
            SELECT
                p.*,
                p.point_type <> {HistogramPointType} AND p.aggregation_temporality = {(int)OtlpAggregationTemporality.Delta} AS is_delta_number,
                p.point_type <> {HistogramPointType} AND p.aggregation_temporality <> {(int)OtlpAggregationTemporality.Delta} AS is_level,
                COALESCE(p.integer_value, p.double_value) AS number_value
            FROM effective_metric_points p
        ),
        bucketed_metric_points AS (
            SELECT
                p.*,
                (CASE WHEN p.is_delta_number THEN p.end_time_unix_nano - 1 ELSE p.start_time_unix_nano END
                    / @PointIntervalUnixNano) * @PointIntervalUnixNano AS rollup_start_time_unix_nano,
                CASE
                    WHEN p.increase IS NOT NULL THEN p.start_time_unix_nano
                    WHEN p.end_time_unix_nano > p.first_end_time_unix_nano THEN p.first_end_time_unix_nano
                END AS increase_start_time_unix_nano
            FROM classified_metric_points p
        ),
        ranked_rollup_metric_points AS (
            SELECT
                p.*,
                MIN(p.start_time_unix_nano) OVER rollup AS rollup_source_start_time_unix_nano,
                MAX(p.end_time_unix_nano) OVER rollup AS rollup_end_time_unix_nano,
                TOTAL(p.number_value) OVER rollup AS rollup_sum,
                TOTAL(p.increase) OVER rollup AS rollup_increase,
                MIN(p.increase_start_time_unix_nano) OVER rollup AS rollup_increase_start_time_unix_nano,
                TOTAL(p.increase)
                    FILTER (WHERE p.first_end_time_unix_nano <= p.rollup_start_time_unix_nano + @PointIntervalUnixNano)
                    OVER rollup AS earlier_increase,
                MIN(p.increase_start_time_unix_nano)
                    FILTER (WHERE p.first_end_time_unix_nano <= p.rollup_start_time_unix_nano + @PointIntervalUnixNano)
                    OVER rollup AS earlier_increase_start_time_unix_nano,
                ROW_NUMBER() OVER (rollup ORDER BY
                    CASE WHEN p.point_type = {HistogramPointType} THEN p.start_time_unix_nano END DESC,
                    p.number_value DESC,
                    p.point_id DESC) AS rollup_rank,
                ROW_NUMBER() OVER (rollup ORDER BY p.end_time_unix_nano DESC, p.point_id DESC) AS latest_rank
            FROM bucketed_metric_points p
            WINDOW rollup AS (PARTITION BY p.dimension_id, p.rollup_start_time_unix_nano, p.histogram_aggregation_id)
        ),
        split_rollup_metric_points AS (
            SELECT
                p.*,
                p.latest_rank = 1
                    AND p.increase IS NOT NULL
                    AND p.first_end_time_unix_nano > p.rollup_start_time_unix_nano + @PointIntervalUnixNano
                    AND p.earlier_increase_start_time_unix_nano < p.start_time_unix_nano AS has_earlier_increase
            FROM ranked_rollup_metric_points p
        ),
        rolled_up_metric_points AS (
            SELECT
                p.point_id,
                p.dimension_id,
                CASE WHEN p.is_delta_number THEN {DoublePointType} ELSE p.point_type END AS point_type,
                CASE
                    WHEN p.point_type <> {HistogramPointType} THEN p.rollup_start_time_unix_nano
                    WHEN p.aggregation_temporality = {(int)OtlpAggregationTemporality.Delta} THEN p.start_time_unix_nano
                    ELSE p.rollup_source_start_time_unix_nano
                END AS start_time_unix_nano,
                CASE WHEN p.is_delta_number THEN p.rollup_end_time_unix_nano ELSE p.first_end_time_unix_nano END AS first_end_time_unix_nano,
                CASE WHEN p.is_level THEN p.end_time_unix_nano ELSE p.rollup_end_time_unix_nano END AS end_time_unix_nano,
                p.repeat_count,
                p.integer_value,
                CASE WHEN p.is_delta_number THEN p.rollup_sum ELSE p.double_value END AS double_value,
                CASE
                    WHEN p.has_earlier_increase THEN p.increase
                    WHEN p.is_level AND p.is_monotonic AND p.latest_rank = 1 THEN p.rollup_increase
                END AS increase,
                CASE
                    WHEN p.has_earlier_increase THEN p.start_time_unix_nano
                    ELSE COALESCE(p.rollup_increase_start_time_unix_nano, p.first_end_time_unix_nano)
                END AS increase_start_time_unix_nano,
                CASE WHEN p.has_earlier_increase THEN p.earlier_increase END AS earlier_increase,
                CASE WHEN p.has_earlier_increase THEN p.earlier_increase_start_time_unix_nano END AS earlier_increase_start_time_unix_nano,
                p.histogram_sum,
                p.histogram_count,
                p.histogram_aggregation_start_unix_nano,
                p.histogram_aggregation_id,
                p.aggregation_temporality
            FROM split_rollup_metric_points p
            WHERE p.rollup_rank = 1 OR (p.is_level AND p.latest_rank = 1)
        )
        """;
    private static readonly string s_fullFidelityMetricPointsCteSql = $"""
        {s_effectiveMetricPointsCteSql},
        rolled_up_metric_points AS (
            SELECT
                p.*,
                p.start_time_unix_nano AS increase_start_time_unix_nano,
                NULL AS earlier_increase,
                NULL AS earlier_increase_start_time_unix_nano
            FROM effective_metric_points p
        )
        """;

    private OtlpInstrumentData? GetInstrumentFromDatabase(GetInstrumentRequest request, CancellationToken cancellationToken)
    {
        var instruments = GetCachedInstruments(request.ResourceKey, request.MeterName, request.InstrumentName);
        if (instruments.Count == 0)
        {
            return null;
        }

        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        // Keep dimensions, points, exemplars, and their attributes in one snapshot
        // so point trimming cannot change the result between queries.
        using var transaction = connection.BeginTransaction(deferred: true);
        var knownAttributeValues = new Dictionary<string, List<string?>>();
        var dimensions = MaterializeMetricDimensions(
            connection,
            transaction,
            instruments,
            request.StartTime,
            request.EndTime,
            request.DimensionFilters,
            request.DimensionCursors,
            request.DataPointInterval,
            request.IncludeExemplars,
            request.PopulateExemplarAttributes,
            knownAttributeValues,
            out var hasOverflow);
        return new OtlpInstrumentData
        {
            Summary = instruments[0].Summary,
            Dimensions = dimensions,
            KnownAttributeValues = knownAttributeValues,
            HasOverflow = hasOverflow
        };
    }

    private DateTime? GetInstrumentLatestEndTimeFromDatabase(ResourceKey resourceKey, string meterName, string instrumentName)
    {
        using var connection = _database.OpenConnection();
        // The highest bucket contains the maximum exact end time, but the newest point ID may not.
        // Keep both seeks inside a per-dimension scalar query: a top-level MAX can make SQLite
        // scan all points and execute the correlated bucket lookup once per point.
        var endTimeUnixNano = connection.QuerySingleOrDefault<long?>("""
            SELECT MAX((
                SELECT MAX(p.end_time_unix_nano)
                FROM telemetry_metric_points p
                WHERE p.dimension_id = d.dimension_id
                  AND p.end_time_bucket = (
                      SELECT end_time_bucket
                      FROM telemetry_metric_points
                      WHERE dimension_id = d.dimension_id
                      ORDER BY end_time_bucket DESC
                      LIMIT 1)
            ))
            FROM telemetry_metric_dimensions d
            JOIN telemetry_metric_instruments i ON i.instrument_id = d.instrument_id
            JOIN telemetry_resources r ON r.resource_id = i.resource_id
            JOIN telemetry_scopes s ON s.scope_id = i.scope_id
            WHERE r.resource_name = @ResourceName COLLATE NOCASE
                            AND (@InstanceId IS NULL OR r.instance_id = @InstanceId COLLATE NOCASE)
              AND s.scope_name = @MeterName
              AND i.instrument_name = @InstrumentName;
            """, new { ResourceName = resourceKey.Name, resourceKey.InstanceId, MeterName = meterName, InstrumentName = instrumentName });
        if (endTimeUnixNano is null)
        {
            return null;
        }

        var endTime = OtlpHelpers.UnixNanoSecondsToDateTime(checked((ulong)endTimeUnixNano.Value));
        return endTimeUnixNano.Value % TimeSpan.NanosecondsPerTick == 0 ? endTime : endTime.AddTicks(1);
    }

    private List<DimensionScope> MaterializeMetricDimensions(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CachedInstrument> instruments,
        DateTime? startTime,
        DateTime? endTime,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> dimensionFilters,
        IReadOnlyList<MetricDimensionCursor> dimensionCursors,
        TimeSpan? dataPointInterval,
        bool includeExemplars,
        bool populateExemplarAttributes,
        Dictionary<string, List<string?>> knownAttributeValues,
        out bool hasOverflow)
    {
        if (dataPointInterval is { } interval && interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dataPointInterval), interval, "The metric data point interval must be greater than zero.");
        }
        if (dataPointInterval is { } largeInterval && largeInterval.Ticks > long.MaxValue / TimeSpan.NanosecondsPerTick)
        {
            throw new ArgumentOutOfRangeException(nameof(dataPointInterval), largeInterval, "The metric data point interval must fit in signed nanoseconds.");
        }

        var dimensions = GetMetricDimensions(
            connection,
            transaction,
            instruments,
            dimensionFilters,
            knownAttributeValues,
            out hasOverflow);
        if (dimensions.Count == 0)
        {
            return [];
        }

        var results = dimensions
            .Select(dimension => dimension.Scope)
            .ToList();
        if (startTime is null || endTime is null)
        {
            return results;
        }

        var queryParameters = new DynamicParameters();
        queryParameters.Add("EndUnixNano", GetMetricQueryTimeUnixNano(endTime.Value, upperBound: true));
        queryParameters.Add("PointIntervalUnixNano", dataPointInterval is { } pointInterval ? pointInterval.Ticks * TimeSpan.NanosecondsPerTick : 0);
        var dimensionQueryRangesCteSql = CreateMetricDimensionQueryRangesCte(
            dimensions,
            dimensionCursors,
            startTime,
            queryParameters);
        var metricPointsCteSql = dataPointInterval is null ? s_fullFidelityMetricPointsCteSql : s_rolledUpMetricPointsCteSql;
        var pointRecords = connection.Query<MetricPointDataRecord>($"""
            WITH {dimensionQueryRangesCteSql},
            {metricPointsCteSql}
            SELECT
                p.point_id AS PointId,
                p.dimension_id AS DimensionId,
                p.point_type AS PointType,
                p.start_time_unix_nano AS StartTimeUnixNano,
                p.first_end_time_unix_nano AS FirstEndTimeUnixNano,
                p.end_time_unix_nano AS EndTimeUnixNano,
                p.repeat_count AS RepeatCount,
                p.integer_value AS IntegerValue,
                p.double_value AS DoubleValue,
                p.increase AS Increase,
                p.increase_start_time_unix_nano AS IncreaseStartTimeUnixNano,
                p.earlier_increase AS EarlierIncrease,
                p.earlier_increase_start_time_unix_nano AS EarlierIncreaseStartTimeUnixNano,
                p.histogram_sum AS HistogramSum,
                p.histogram_count AS HistogramCount,
                p.histogram_aggregation_start_unix_nano AS HistogramAggregationStartUnixNano,
                p.histogram_aggregation_id AS HistogramAggregationId,
                p.aggregation_temporality AS AggregationTemporality,
                stored.start_time_unix_nano AS SourceStartTimeUnixNano,
                stored.end_time_unix_nano AS SourceEndTimeUnixNano,
                stored.bucket_counts AS BucketCounts,
                stored.explicit_bounds AS ExplicitBounds
            FROM rolled_up_metric_points p
            JOIN telemetry_metric_points stored ON stored.point_id = p.point_id
            ORDER BY p.dimension_id, p.start_time_unix_nano, p.point_id;
            """, queryParameters, transaction).AsList();
        var points = pointRecords.ToLookup(record => record.DimensionId);
        var exemplars = includeExemplars
            ? MaterializeMetricExemplars(
                connection,
                transaction,
                dimensionQueryRangesCteSql,
                queryParameters,
                dataPointInterval,
                pointRecords,
                populateExemplarAttributes)
            : Array.Empty<KeyValuePair<long, MetricsExemplar>>().ToLookup(pair => pair.Key, pair => pair.Value);

        for (var dimensionIndex = 0; dimensionIndex < dimensions.Count; dimensionIndex++)
        {
            var dimensionId = dimensions[dimensionIndex].DimensionId;
            var dimension = results[dimensionIndex];
            foreach (var point in points[dimensionId])
            {
                MetricValueBase value = point.PointType switch
                {
                    LongPointType => new MetricValue<long>(point.IntegerValue!.Value, checked((ulong)point.StartTimeUnixNano), checked((ulong)point.EndTimeUnixNano)),
                    // Stored values are finite, but the sum of a delta rollup overflows to infinity when the values add
                    // up to more than a double can hold, e.g. two exports of 1e308. Infinity isn't a usable metric value:
                    // tables would show it and chart serialization can't. The largest finite value still reads as off the scale.
                    DoublePointType => new MetricValue<double>(Math.Clamp(point.DoubleValue!.Value, double.MinValue, double.MaxValue), checked((ulong)point.StartTimeUnixNano), checked((ulong)point.EndTimeUnixNano)),
                    HistogramPointType => CreateHistogramValue(point),
                    _ => throw new InvalidOperationException($"Unknown metric point type '{point.PointType}'.")
                };
                value.FirstEndTimeUnixNano = checked((ulong)point.FirstEndTimeUnixNano);
                if (value is HistogramValue histogram)
                {
                    histogram.ExportCount = checked((ulong)point.RepeatCount);
                }
                else
                {
                    value.Count = checked((ulong)point.RepeatCount);
                    value.Increase = CreateIncrease(point.Increase, point.IncreaseStartTimeUnixNano);
                    value.EarlierIncrease = CreateIncrease(point.EarlierIncrease, point.EarlierIncreaseStartTimeUnixNano);
                }
                value.Exemplars.AddRange(exemplars[point.PointId]);
                dimension.Values.Add(value);
            }
        }
        return results;

        // A rollup's increase can overflow, like a delta rollup's sum.
        static MetricIncrease? CreateIncrease(double? increase, long? startTimeUnixNano) =>
            increase is not null && startTimeUnixNano is not null
                ? new MetricIncrease(Math.Clamp(increase.Value, double.MinValue, double.MaxValue), checked((ulong)startTimeUnixNano.Value))
                : null;
    }

    private List<StoredMetricDimension> GetMetricDimensions(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<CachedInstrument> instruments,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> dimensionFilters,
        Dictionary<string, List<string?>> knownAttributeValues,
        out bool hasOverflow)
    {
        var dimensionRecords = connection.Query<MetricDimensionAttributeRecord>("""
            SELECT
                d.dimension_id AS DimensionId,
                d.instrument_id AS InstrumentId,
                a.attribute_key AS AttributeKey,
                a.attribute_value AS AttributeValue
            FROM telemetry_metric_dimensions d
            LEFT JOIN telemetry_metric_dimension_attributes a ON a.dimension_id = d.dimension_id
            WHERE d.instrument_id IN @InstrumentIds
            ORDER BY d.dimension_id, a.ordinal;
            """, new { InstrumentIds = instruments.Select(instrument => instrument.InstrumentId) }, transaction).AsList();
        var dimensionIds = dimensionRecords.Select(record => record.DimensionId).Distinct().ToArray();
        var pointAttributes = dimensionRecords
            .Where(record => record.AttributeKey is not null)
            .Select(record => new OwnedAttributeRecord
            {
                OwnerId = record.DimensionId,
                AttributeKey = record.AttributeKey!,
                AttributeValue = record.AttributeValue!
            })
            .ToLookup(record => record.OwnerId);
        hasOverflow = dimensionIds.Any(dimensionId => IsOverflowDimension(pointAttributes[dimensionId]));
        var instrumentsById = instruments.ToDictionary(instrument => instrument.InstrumentId);
        var instrumentIdsByDimensionId = dimensionRecords
            .DistinctBy(record => record.DimensionId)
            .ToDictionary(record => record.DimensionId, record => record.InstrumentId);
        // Dimension rows store only point attributes. Scope attributes are stored once with the scope and merged here for display and filtering.
        var attributes = dimensionIds
            .SelectMany(dimensionId => pointAttributes[dimensionId]
                .Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue))
                .Concat(instrumentsById[instrumentIdsByDimensionId[dimensionId]].Summary.Parent.Attributes)
                .Select(attribute => new OwnedAttributeRecord
                {
                    OwnerId = dimensionId,
                    AttributeKey = attribute.Key,
                    AttributeValue = attribute.Value
                }))
            .ToLookup(record => record.OwnerId);
        PopulateKnownAttributeValues(dimensionIds, attributes, knownAttributeValues);

        // Filters are kept when changing to another resource with the same instrument, and it might not have the same
        // attributes. No filter is shown for an attribute it doesn't have, so filtering by one would hide everything.
        var applicableFilters = dimensionFilters
            .Where(filter => knownAttributeValues.ContainsKey(filter.Key))
            .ToDictionary();

        return dimensionIds
            .Where(dimensionId => MatchesDimensionFilters(attributes[dimensionId], applicableFilters))
            .Select(dimensionId => new StoredMetricDimension(
                dimensionId,
                new DimensionScope(
                    _otlpContext.Options.MaxMetricsCount,
                    attributes[dimensionId].Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue)).ToArray())))
            .ToList();
    }

    private static bool IsOverflowDimension(IEnumerable<OwnedAttributeRecord> attributes)
    {
        using var enumerator = attributes.GetEnumerator();
        return enumerator.MoveNext() &&
            enumerator.Current is { AttributeKey: "otel.metric.overflow", AttributeValue: "true" } &&
            !enumerator.MoveNext();
    }

    private static string CreateMetricDimensionQueryRangesCte(
        IReadOnlyList<StoredMetricDimension> dimensions,
        IReadOnlyList<MetricDimensionCursor> dimensionCursors,
        DateTime? defaultStartTime,
        DynamicParameters queryParameters)
    {
        var sql = new StringBuilder("metric_dimension_query_ranges(dimension_id, start_time_unix_nano) AS (VALUES ");
        for (var i = 0; i < dimensions.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            var dimension = dimensions[i];
            var cursor = dimensionCursors.FirstOrDefault(cursor =>
                cursor.Attributes.SequenceEqual(dimension.Scope.Attributes));
            queryParameters.Add($"DimensionId{i}", dimension.DimensionId);
            queryParameters.Add($"DimensionStartUnixNano{i}", GetMetricQueryTimeUnixNano(cursor?.StartTime ?? defaultStartTime ?? DateTime.UnixEpoch, upperBound: false));
            sql.Append(CultureInfo.InvariantCulture, $"(@DimensionId{i}, @DimensionStartUnixNano{i})");
        }
        sql.Append(')');
        return sql.ToString();
    }

    private static long? GetMetricQueryTimeUnixNano(DateTime time, bool upperBound)
    {
        var ticks = time.Ticks - DateTime.UnixEpoch.Ticks;
        if (ticks < 0)
        {
            return upperBound ? null : 0;
        }
        if (ticks > long.MaxValue / TimeSpan.NanosecondsPerTick)
        {
            return upperBound ? long.MaxValue : null;
        }

        var nanoseconds = ticks * TimeSpan.NanosecondsPerTick;
        // DateTime filters include their entire display tick. Otherwise a read-only query ending at
        // the latest displayed time could exclude a point 20 ns into that tick. Min/MaxValue remain
        // usable as unbounded filters; bounds wholly outside the supported range match no points.
        const long tickRemainder = TimeSpan.NanosecondsPerTick - 1;
        return upperBound ? Math.Min(nanoseconds, long.MaxValue - tickRemainder) + tickRemainder : nanoseconds;
    }

    private static bool MatchesDimensionFilters(IEnumerable<OwnedAttributeRecord> attributes, IReadOnlyDictionary<string, IReadOnlyList<string?>> dimensionFilters)
    {
        foreach (var (key, values) in dimensionFilters)
        {
            var value = attributes.FirstOrDefault(attribute => attribute.AttributeKey == key)?.AttributeValue;
            if (!values.Contains(value))
            {
                return false;
            }
        }
        return true;
    }

    private static void PopulateKnownAttributeValues(
        IReadOnlyList<long> dimensionIds,
        ILookup<long, OwnedAttributeRecord> attributes,
        Dictionary<string, List<string?>> knownAttributeValues)
    {
        // Point and scope attributes were already accepted during ingestion, so intentionally do not limit their
        // merged key or per-key value counts while building display metadata.
        for (var dimensionIndex = 0; dimensionIndex < dimensionIds.Count; dimensionIndex++)
        {
            var dimensionId = dimensionIds[dimensionIndex];
            foreach (var key in knownAttributeValues.Keys.Union(attributes[dimensionId].Select(attribute => attribute.AttributeKey)).Distinct().ToList())
            {
                if (!knownAttributeValues.TryGetValue(key, out var values))
                {
                    values = [];
                    knownAttributeValues.Add(key, values);
                    if (dimensionIndex > 0)
                    {
                        TryAddValue(values, null);
                    }
                }
                var value = attributes[dimensionId].FirstOrDefault(attribute => attribute.AttributeKey == key)?.AttributeValue;
                TryAddValue(values, value);
            }
        }

        static void TryAddValue(List<string?> values, string? value)
        {
            if (!values.Contains(value))
            {
                values.Add(value);
            }
        }
    }

    private static HistogramValue CreateHistogramValue(MetricPointDataRecord point) => new(
        UnpackUInt64Values(point.BucketCounts!),
        point.HistogramSum!.Value,
        checked((ulong)point.HistogramCount!.Value),
        checked((ulong)point.StartTimeUnixNano),
        checked((ulong)point.EndTimeUnixNano),
        UnpackDoubleValues(point.ExplicitBounds!),
        checked((ulong)point.HistogramAggregationStartUnixNano!.Value),
        point.HistogramAggregationId!.Value,
        (OtlpAggregationTemporality)point.AggregationTemporality);

    private static ILookup<long, MetricsExemplar> MaterializeMetricExemplars(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string dimensionQueryRangesCteSql,
        DynamicParameters queryParameters,
        TimeSpan? dataPointInterval,
        IReadOnlyList<MetricPointDataRecord> points,
        bool populateExemplarAttributes)
    {
        // Filter intervals through the time-window index before loading points and exemplars
        // to avoid scanning their history.
        var records = connection.Query<MetricExemplarRecord>($"""
            WITH {dimensionQueryRangesCteSql}
            SELECT
                e.exemplar_id AS ExemplarId,
                source.dimension_id AS DimensionId,
                source.histogram_aggregation_id AS HistogramAggregationId,
                source.start_time_unix_nano AS SourceStartTimeUnixNano,
                source.end_time_unix_nano AS SourceEndTimeUnixNano,
                e.time_unix_nano AS TimeUnixNano,
                e.exemplar_value AS ExemplarValue,
                e.span_id AS SpanId,
                e.trace_id AS TraceId
            FROM telemetry_metric_exemplars e
            JOIN telemetry_metric_points source INDEXED BY ix_telemetry_metric_points_time ON source.point_id = e.point_id
            JOIN telemetry_metric_dimensions d ON d.dimension_id = source.dimension_id
            JOIN telemetry_metric_instruments i ON i.instrument_id = d.instrument_id
            JOIN metric_dimension_query_ranges r ON r.dimension_id = source.dimension_id
            WHERE {s_metricSourcePointRangeFilterSql}
              AND e.time_unix_nano >= r.start_time_unix_nano
              AND e.time_unix_nano <= @EndUnixNano;
            """, queryParameters, transaction).AsList();
        var pointIntervalUnixNano = dataPointInterval is { } interval ? interval.Ticks * TimeSpan.NanosecondsPerTick : (long?)null;
        // Match the SQL partition using source timestamps, independently of the displayed start: a cumulative histogram
        // reset's representative can start at 3.5s while its SQL group starts at 3s.
        // A delta number is keyed by its end, like in s_effectiveMetricPointsCteSql, also without a rollup. One that's
        // exported again replaces the first but can have another start: (1s, 2s], (2s, 3s] and (1s, 2s] again are stored
        // as [1s, 2s], [2s, 3s] and [2s, 2s].
        //
        // Known limitation: without a rollup, points of a level or total with the same start share a key, so their exemplars
        // are all added to one of them. That happens when a series' first export starts at its own end, e.g. [10s, 10s] and
        // then [10s, 20s]. This isn't addressed because SDKs send an earlier start, and it only affects reads of the full
        // detail, such as exporting. Charts use rollups and don't show the exemplars of numbers.
        var temporalities = new Dictionary<long, int>();
        var pointIds = new Dictionary<MetricPointKey, long>();
        foreach (var point in points)
        {
            temporalities[point.DimensionId] = point.AggregationTemporality;
            // The largest and latest points of a level's rollup share a key. Either can hold the rollup's exemplars.
            pointIds.TryAdd(
                GetPointKey(point.DimensionId, point.SourceStartTimeUnixNano, point.SourceEndTimeUnixNano, point.HistogramAggregationId),
                point.PointId);
        }
        var mappedRecords = new List<(long PointId, MetricExemplarRecord Record)>();
        foreach (var record in records)
        {
            if (pointIds.TryGetValue(GetPointKey(record.DimensionId, record.SourceStartTimeUnixNano,
                record.SourceEndTimeUnixNano, record.HistogramAggregationId), out var pointId))
            {
                mappedRecords.Add((pointId, record));
            }
        }
        var attributes = populateExemplarAttributes
            ? MaterializeMetricExemplarAttributes(connection, transaction, mappedRecords.Select(item => item.Record.ExemplarId).Distinct().ToArray())
            : Array.Empty<OwnedAttributeRecord>().ToLookup(record => record.OwnerId);
        return mappedRecords
            .OrderBy(item => item.PointId)
            .ThenBy(item => item.Record.ExemplarId)
            .Select(item => new KeyValuePair<long, MetricsExemplar>(
                item.PointId,
                new MetricsExemplar
                {
                    TimeUnixNano = checked((ulong)item.Record.TimeUnixNano),
                    Value = item.Record.ExemplarValue,
                    SpanId = item.Record.SpanId,
                    TraceId = item.Record.TraceId,
                    Attributes = attributes[item.Record.ExemplarId].Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue)).ToArray()
                }))
            .ToLookup(pair => pair.Key, pair => pair.Value);

        MetricPointKey GetPointKey(long dimensionId, long sourceStartTimeUnixNano, long sourceEndTimeUnixNano, long? aggregationId)
        {
            var isDeltaNumber = aggregationId is null &&
                temporalities.GetValueOrDefault(dimensionId) == (int)OtlpAggregationTemporality.Delta;
            var groupTimeUnixNano = pointIntervalUnixNano is { } intervalUnixNano
                ? ((isDeltaNumber ? sourceEndTimeUnixNano - 1 : sourceStartTimeUnixNano) / intervalUnixNano) * intervalUnixNano
                : isDeltaNumber ? sourceEndTimeUnixNano : sourceStartTimeUnixNano;
            return new MetricPointKey(dimensionId, groupTimeUnixNano, aggregationId);
        }
    }

    private static ILookup<long, OwnedAttributeRecord> MaterializeMetricExemplarAttributes(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<long> exemplarIds)
    {
        var attributes = new List<OwnedAttributeRecord>();
        foreach (var exemplarIdBatch in exemplarIds.Chunk(MaxMetricReadBatchSize))
        {
            attributes.AddRange(connection.Query<OwnedAttributeRecord>("""
                SELECT exemplar_id AS OwnerId, attribute_key AS AttributeKey, attribute_value AS AttributeValue
                FROM telemetry_metric_exemplar_attributes
                WHERE exemplar_id IN @ExemplarIds
                ORDER BY exemplar_id, ordinal;
                """, new { ExemplarIds = exemplarIdBatch }, transaction));
        }
        return attributes.ToLookup(record => record.OwnerId);
    }

    internal sealed class MetricPointDataRecord : MetricPointRecord
    {
        public required long DimensionId { get; init; }
        public required long StartTimeUnixNano { get; init; }
        public required long FirstEndTimeUnixNano { get; init; }
        public double? Increase { get; init; }
        public required long IncreaseStartTimeUnixNano { get; init; }
        public double? EarlierIncrease { get; init; }
        public long? EarlierIncreaseStartTimeUnixNano { get; init; }
        public required long SourceStartTimeUnixNano { get; init; }
        public required long SourceEndTimeUnixNano { get; init; }
        public required long RepeatCount { get; init; }
        public double? HistogramSum { get; init; }
        public long? HistogramAggregationStartUnixNano { get; init; }
        public long? HistogramAggregationId { get; init; }
        public int AggregationTemporality { get; init; }
        public byte[]? BucketCounts { get; init; }
        public byte[]? ExplicitBounds { get; init; }
    }

    internal sealed class MetricDimensionAttributeRecord
    {
        public required long DimensionId { get; init; }
        public required long InstrumentId { get; init; }
        public string? AttributeKey { get; init; }
        public string? AttributeValue { get; init; }
    }

    internal sealed class MetricExemplarRecord
    {
        public required long ExemplarId { get; init; }
        public required long DimensionId { get; init; }
        public long? HistogramAggregationId { get; init; }
        public required long SourceStartTimeUnixNano { get; init; }
        public required long SourceEndTimeUnixNano { get; init; }
        public required long TimeUnixNano { get; init; }
        public required double ExemplarValue { get; init; }
        public required string SpanId { get; init; }
        public required string TraceId { get; init; }
    }

    private sealed record StoredMetricDimension(long DimensionId, DimensionScope Scope);

    /// <summary>
    /// Identifies a point within a dimension. Reads use it for the effective point or rollup that a stored point belongs to,
    /// where <see cref="GroupTimeUnixNano"/> is the start of a level or histogram, the end of a delta number, or the start of
    /// the rollup interval with a data point interval. Ingestion uses it to find inserted histogram ids by their start.
    /// </summary>
    private readonly record struct MetricPointKey(long DimensionId, long GroupTimeUnixNano, long? HistogramAggregationId);
}