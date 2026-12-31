// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Dashboard.Otlp.Model.MetricValues;

[DebuggerDisplay("Start = {Start}, End = {End}, Exemplars = {Exemplars.Count}")]
public abstract class MetricValueBase
{
    private List<MetricsExemplar>? _exemplars;

    public List<MetricsExemplar> Exemplars => _exemplars ??= new List<MetricsExemplar>();
    public bool HasExemplars => _exemplars != null && _exemplars.Count > 0;
    public DateTime Start => OtlpHelpers.UnixNanoSecondsToDateTime(StartTimeUnixNano);
    public DateTime FirstEnd => OtlpHelpers.UnixNanoSecondsToDateTime(FirstEndTimeUnixNano);
    public DateTime End => OtlpHelpers.UnixNanoSecondsToDateTime(EndTimeUnixNano);

    /// <summary>
    /// Gets the normalized interval start in nanoseconds since the Unix epoch.
    /// </summary>
    public ulong StartTimeUnixNano { get; }

    /// <summary>
    /// Gets or sets the time of the first export with this number in nanoseconds since the Unix epoch. Later exports of
    /// the same number only move <see cref="EndTimeUnixNano"/>.
    /// </summary>
    public ulong FirstEndTimeUnixNano { get; set; }

    /// <summary>
    /// Gets or sets the point end in nanoseconds since the Unix epoch.
    /// </summary>
    public ulong EndTimeUnixNano { get; set; }
    public ulong Count = 1;

    /// <summary>
    /// Gets or sets how much a cumulative counter went up, or <see langword="null"/> if this isn't a counter's total or
    /// another value of the same rollup has the increase.
    /// </summary>
    public MetricIncrease? Increase { get; set; }

    /// <summary>
    /// Gets or sets the increases of a rollup before its latest one, or <see langword="null"/> if <see cref="Increase"/>
    /// has all of them. They end at the start of <see cref="Increase"/>. The two are separate when the latest increase
    /// ends after the rollup, so that the earlier ones aren't spread over that time.
    /// </summary>
    public MetricIncrease? EarlierIncrease { get; set; }

    protected MetricValueBase(ulong startTimeUnixNano, ulong endTimeUnixNano)
    {
        StartTimeUnixNano = startTimeUnixNano;
        FirstEndTimeUnixNano = endTimeUnixNano;
        EndTimeUnixNano = endTimeUnixNano;
    }

    internal static MetricValueBase Clone(MetricValueBase item)
    {
        return item.Clone();
    }

    internal abstract bool TryCompare(MetricValueBase other, out int comparisonResult);

    protected abstract MetricValueBase Clone();
}

/// <summary>
/// An increase of a cumulative counter. <see cref="MetricValueBase.Increase"/> ends at its value's
/// <see cref="MetricValueBase.FirstEnd"/>, and <see cref="MetricValueBase.EarlierIncrease"/> where that increase starts.
/// </summary>
public readonly record struct MetricIncrease(double Value, ulong StartTimeUnixNano)
{
    public DateTime Start => OtlpHelpers.UnixNanoSecondsToDateTime(StartTimeUnixNano);
}

[DebuggerDisplay("Start = {Start}, Value = {Value}, SpanId = {SpanId}, TraceId = {TraceId}, Attributes = {Attributes.Count}")]
public sealed class MetricsExemplar
{
    public DateTime Start => OtlpHelpers.UnixNanoSecondsToDateTime(TimeUnixNano);

    /// <summary>
    /// Gets the exemplar timestamp in nanoseconds since the Unix epoch.
    /// </summary>
    public required ulong TimeUnixNano { get; init; }
    public required double Value { get; init; }
    public required string SpanId { get; init; }
    public required string TraceId { get; init; }
    public required KeyValuePair<string, string>[] Attributes { get; init; }
}
