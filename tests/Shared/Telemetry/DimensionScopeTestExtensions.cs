// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Google.Protobuf.Collections;
using OpenTelemetry.Proto.Metrics.V1;

namespace Aspire.Tests.Shared.Telemetry;

/// <summary>
/// Adds data points to a dimension in the same shape as values read from the telemetry repository.
/// </summary>
internal static class DimensionScopeTestExtensions
{
    /// <summary>
    /// Adds a gauge or cumulative number. Repeated numbers extend the previous value, and a new number starts where the
    /// previous one ended. The repository doesn't merge delta numbers, so add repeated ones to <see cref="DimensionScope.Values"/>.
    /// </summary>
    public static void AddPointValue(this DimensionScope dimension, NumberDataPoint point, OtlpContext context)
    {
        if (point.ValueCase == NumberDataPoint.ValueOneofCase.AsInt)
        {
            AddNumber(dimension, point.AsInt, point, context);
        }
        else
        {
            AddNumber(dimension, point.AsDouble, point, context);
        }
    }

    public static void AddHistogramValue(this DimensionScope dimension, HistogramDataPoint point, OtlpAggregationTemporality temporality, OtlpContext context)
    {
        var previous = dimension.Values.LastOrDefault() as HistogramValue;
        var value = HistogramValue.Create(point, temporality, previous);
        AddExemplars(value, point.Exemplars, context);
        if (!ReferenceEquals(value, previous))
        {
            dimension.Values.Add(value);
        }
    }

    private static void AddNumber<T>(DimensionScope dimension, T number, NumberDataPoint point, OtlpContext context) where T : struct
    {
        var value = dimension.Values.LastOrDefault() as MetricValue<T>;
        if (value is not null && value.Value.Equals(number))
        {
            value.EndTimeUnixNano = point.TimeUnixNano;
            value.Count++;
        }
        else
        {
            value = new MetricValue<T>(number, value?.EndTimeUnixNano ?? point.StartTimeUnixNano, point.TimeUnixNano);
            dimension.Values.Add(value);
        }

        AddExemplars(value, point.Exemplars, context);
    }

    private static void AddExemplars(MetricValueBase value, RepeatedField<Exemplar> exemplars, OtlpContext context)
    {
        foreach (var exemplar in exemplars)
        {
            value.Exemplars.Add(new MetricsExemplar
            {
                TimeUnixNano = exemplar.TimeUnixNano,
                Value = exemplar.HasAsDouble ? exemplar.AsDouble : exemplar.AsInt,
                Attributes = exemplar.FilteredAttributes.ToKeyValuePairs(context),
                SpanId = exemplar.SpanId.ToHexString(),
                TraceId = exemplar.TraceId.ToHexString()
            });
        }
    }
}
