// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Otlp.Model;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class MetricTableRowsTests
{
    private static readonly DateTimeOffset s_start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreateValueRows_Combined_FirstValueIsIncrease()
    {
        var rows = MetricTableRows.CreateValueRows([CreateTrace("Count", 0, 5, 5, null, 3)], CreateTimes(5), isSplit: false, onlyShowChanges: true);

        Assert.Equal(
            [(1, null, 5, ValueDirectionChange.Up), (4, null, 3, ValueDirectionChange.Down)],
            GetValues(rows));
    }

    [Fact]
    public void CreateValueRows_Split_ComparesEachSeriesWithinVisibleRange()
    {
        var rows = MetricTableRows.CreateValueRows(
            [CreateTrace("a", 1, 0, null, 2), CreateTrace("b", 9, 4, 4, 3)], CreateTimes(4), isSplit: true, onlyShowChanges: true);

        Assert.Equal(
            [
                (1, "b", 4, null),
                (1, "a", 0, null),
                (3, "b", 3, ValueDirectionChange.Down),
                (3, "a", 2, ValueDirectionChange.Up)
            ],
            GetValues(rows));
    }

    [Fact]
    public void CreatePercentileRows_UnchangedInterval_ExemplarsAddedToNextRow()
    {
        var trace = new ChartTrace { Name = "P50", Percentile = 50, Values = [1, 1, null, null] };
        var unchanged = CreateExemplar(minutes: 0.5);
        var withoutPercentile = CreateExemplar(minutes: 1.5);

        var rows = MetricTableRows.CreatePercentileRows([trace], CreateTimes(4), [unchanged, withoutPercentile], onlyShowChanges: true);

        Assert.Collection(rows.Cast<HistogramMetricView>(),
            row =>
            {
                Assert.Equal((s_start, ("P50", 1d, ValueDirectionChange.Up)), (row.DateTime, row.Percentiles[50]));
                Assert.Empty(row.Exemplars);
            },
            row =>
            {
                Assert.Equal((s_start.AddMinutes(2), ("P50", null, null)), (row.DateTime, row.Percentiles[50]));
                Assert.Equal([unchanged, withoutPercentile], row.Exemplars);
            });
    }

    [Fact]
    public void CreatePercentileRows_FirstValueIsZero_HasRowWithExemplars()
    {
        var trace = new ChartTrace { Name = "P50", Percentile = 50, Values = [null, 0, 0] };
        var exemplar = CreateExemplar(minutes: 0.5);

        var rows = MetricTableRows.CreatePercentileRows([trace], CreateTimes(3), [exemplar], onlyShowChanges: true);

        var row = Assert.IsType<HistogramMetricView>(Assert.Single(rows));
        Assert.Equal((s_start.AddMinutes(1), ("P50", 0d, ValueDirectionChange.Constant)), (row.DateTime, row.Percentiles[50]));
        Assert.Equal([exemplar], row.Exemplars);
    }

    private static ChartTrace CreateTrace(string name, params double?[] values) => new() { Name = name, Values = [.. values] };

    private static List<DateTimeOffset> CreateTimes(int count) => [.. Enumerable.Range(0, count).Select(i => s_start.AddMinutes(i))];

    private static ChartExemplar CreateExemplar(double minutes) => new()
    {
        TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(s_start.AddMinutes(minutes).UtcDateTime),
        Value = 1,
        TraceId = "trace",
        SpanId = "span",
        Span = null
    };

    private static (int Minute, string? TagValue, double Value, ValueDirectionChange? Change)[] GetValues(List<MetricViewBase> rows) =>
        [.. rows.Cast<MetricValueView>().Select(row => ((int)(row.DateTime - s_start).TotalMinutes, row.TagValue, row.Value, row.ValueChange))];
}
