// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model;

public class PlotlyTrace
{
    public required string Name { get; init; }
    public int? SplitSeriesIndex { get; init; }
    public required List<DateTimeOffset> X { get; init; }
    public required List<double?> Y { get; init; }
    public required List<PlotlyTooltip?> Tooltips { get; init; }
    public required List<PlotlyTraceData> TraceData { get; init; }
}

public sealed record PlotlyTraceData(string? TraceId, string? SpanId);

public sealed record PlotlyTooltip(string? Title, PlotlyTooltipRow[] Rows);

public sealed record PlotlyTooltipRow(string Label, string Value);

public class PlotlyUserLocale
{
    public required string Time { get; init; }
    public required List<string> Periods { get; init; }
    public required List<string> Days { get; init; }
    public required List<string> ShortDays { get; init; }
    public required List<string> Months { get; init; }
    public required List<string> ShortMonths { get; init; }
    public required string Decimal { get; init; }
    public required string Thousands { get; init; }
}
