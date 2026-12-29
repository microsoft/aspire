// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;

namespace Aspire.Dashboard.Components;

internal static class MetricInstrumentDataCache
{
    public static List<MetricDimensionCursor> CreateCursors(OtlpInstrumentData data, TimeSpan refreshLookback, TimeSpan dataPointInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(refreshLookback, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(dataPointInterval, TimeSpan.Zero);

        var cursors = new List<MetricDimensionCursor>(data.Dimensions.Count);
        foreach (var dimension in data.Dimensions)
        {
            if (dimension.Values.Count == 0)
            {
                continue;
            }

            // Values are ordered by start, and a late export's value can start after the latest one. The refresh has to
            // include the latest one, because the next export extends it if the number is the same.
            var latestValue = dimension.Values.MaxBy(value => value.EndTimeUnixNano)!;
            // Refresh recent complete buckets because data can arrive behind the latest displayed value. Starting from
            // the rolled value's start when it is earlier also retains source points that determine its representative.
            var refreshLookbackUnixNano = checked((ulong)refreshLookback.Ticks * (ulong)TimeSpan.NanosecondsPerTick);
            var pointIntervalUnixNano = checked((ulong)dataPointInterval.Ticks * (ulong)TimeSpan.NanosecondsPerTick);
            var lookbackStartUnixNano = latestValue.EndTimeUnixNano - Math.Min(latestValue.EndTimeUnixNano, refreshLookbackUnixNano);
            var alignedLookbackStartUnixNano = lookbackStartUnixNano - (lookbackStartUnixNano % pointIntervalUnixNano);
            cursors.Add(new MetricDimensionCursor
            {
                DimensionId = dimension.DimensionId,
                StartTime = OtlpHelpers.UnixNanoSecondsToDateTime(Math.Min(latestValue.StartTimeUnixNano, alignedLookbackStartUnixNano))
            });
        }
        return cursors;
    }

    public static OtlpInstrumentData Merge(
        OtlpInstrumentData cached,
        OtlpInstrumentData refreshed,
        IReadOnlyList<MetricDimensionCursor> cursors,
        DateTime windowStart)
    {
        // A delta number is observed at its end, so the refreshed read starts after the cursor and a value ending exactly
        // at the cursor is kept from the previous read. Histograms overlapping the cursor are read again.
        // A level, such as a counter's total, is in the rollup that it starts in. A rollup before the cursor can overlap it,
        // but the refreshed read only has the overlapping values, without the rest of the rollup's increase. The previous
        // read has the whole rollup, which can't have changed because only the latest value is ever extended.
        var isNumber = cached.Summary.Type != OtlpInstrumentType.Histogram;
        var isDeltaNumber = isNumber && cached.Summary.AggregationTemporality == OtlpAggregationTemporality.Delta;
        var isLevel = isNumber && !isDeltaNumber;
        var dimensions = new List<DimensionScope>(refreshed.Dimensions.Count);
        foreach (var refreshedDimension in refreshed.Dimensions)
        {
            var cachedDimension = cached.Dimensions.FirstOrDefault(dimension => dimension.DimensionId == refreshedDimension.DimensionId);
            var cursor = cursors.FirstOrDefault(cursor => cursor.DimensionId == refreshedDimension.DimensionId);
            if (cachedDimension is null || cursor is null)
            {
                dimensions.Add(CloneDimension(refreshedDimension, windowStart));
                continue;
            }

            var mergedDimension = new DimensionScope(refreshedDimension.Capacity, refreshedDimension.Attributes) { DimensionId = refreshedDimension.DimensionId };
            var cursorUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(cursor.StartTime);
            foreach (var value in cachedDimension.Values)
            {
                var isBeforeCursor = isDeltaNumber ? value.EndTimeUnixNano <= cursorUnixNano
                    : isLevel ? value.StartTimeUnixNano < cursorUnixNano
                    : value.End < cursor.StartTime;
                if (value.End >= windowStart && isBeforeCursor)
                {
                    mergedDimension.Values.Add(MetricValueBase.Clone(value));
                }
            }
            foreach (var value in refreshedDimension.Values)
            {
                if (value.End >= windowStart && (!isLevel || value.StartTimeUnixNano >= cursorUnixNano))
                {
                    mergedDimension.Values.Add(MetricValueBase.Clone(value));
                }
            }
            dimensions.Add(mergedDimension);
        }

        return new OtlpInstrumentData
        {
            Summary = refreshed.Summary,
            Dimensions = dimensions,
            KnownAttributeValues = refreshed.KnownAttributeValues,
            HasOverflow = refreshed.HasOverflow
        };
    }

    private static DimensionScope CloneDimension(DimensionScope dimension, DateTime windowStart)
    {
        var clone = new DimensionScope(dimension.Capacity, dimension.Attributes) { DimensionId = dimension.DimensionId };
        foreach (var value in dimension.Values)
        {
            if (value.End >= windowStart)
            {
                clone.Values.Add(MetricValueBase.Clone(value));
            }
        }
        return clone;
    }

    internal static bool AttributesEqual(KeyValuePair<string, string>[] left, KeyValuePair<string, string>[] right)
        => left.AsSpan().SequenceEqual(right);
}