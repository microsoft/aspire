// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class MetricTableTests : DashboardTestContext
{
    [Fact]
    public async Task Render_Split_ShowsAllSeriesAndComparesUpdatesWithinEachSeries()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);

        var end = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "queue.depth",
            Unit = "jobs",
            Description = string.Empty,
            Parent = new OtlpScope("test-meter", string.Empty, []),
            Type = OtlpInstrumentType.Gauge,
            AggregationTemporality = OtlpAggregationTemporality.Unspecified,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        const string tag = "worker.id";
        const int workerCount = 64;
        var dimensions = Enumerable.Range(1, workerCount).Select(i =>
        {
            var dimension = new DimensionScope(capacity: 10, [KeyValuePair.Create(tag, $"worker-{i:D2}")]);
            var first = end.AddSeconds(-6.5).UtcDateTime;
            var second = end.AddSeconds(-3.5).UtcDateTime;
            dimension.Values.Add(new MetricValue<long>(i - 1, first, first));
            dimension.Values.Add(new MetricValue<long>(i == workerCount ? i - 2 : i - 1, second, second));
            return dimension;
        }).ToList();
        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, dimensions, hasOverflow: false);
        var cut = Render<MetricTable>(parameters =>
        {
            parameters.Add(p => p.InstrumentViewModel, model);
            parameters.Add(p => p.Duration, TimeSpan.FromSeconds(30));
            parameters.Add(p => p.DataEndTime, end);
            parameters.Add(p => p.EnableSummary, true);
            parameters.Add(p => p.SplitTag, tag);
            parameters.Add(p => p.DimensionFilters, [new DimensionFilterViewModel { Name = tag }]);
        });

        cut.WaitForAssertion(() => Assert.Equal(["Time", tag, "jobs"], cut.FindAll("th").Select(cell => cell.TextContent.Trim())));
        var grid = cut.FindComponent<FluentDataGrid<MetricTable.MetricViewBase>>().Instance;
        var changed = await cut.InvokeAsync(() => grid.ItemsProvider!(new GridItemsProviderRequest<MetricTable.MetricViewBase>()).AsTask());
        var rows = changed.Items.Cast<MetricTable.MetricValueView>().ToArray();
        Assert.Equal(workerCount + 1, changed.TotalItemCount);
        Assert.Equal("worker-64", rows[0].TagValue);
        Assert.Equal(62d, rows[0].Value);
        Assert.Equal(ValueDirectionChange.Down, rows[0].ValueChange);
        Assert.Equal(Enumerable.Range(1, workerCount).Select(i => $"worker-{i:D2}"), rows.Skip(1).Select(row => row.TagValue));
        Assert.All(rows.Skip(1), row => Assert.Null(row.ValueChange));
        Assert.Equal(0d, rows[1].Value);
        Assert.Equal(workerCount + 1, rows.Select(row => grid.ItemKey(row)).Distinct().Count());

        await cut.InvokeAsync(() => cut.FindComponent<FluentSwitch>().Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() =>
        {
            var result = grid.ItemsProvider!(new GridItemsProviderRequest<MetricTable.MetricViewBase> { StartIndex = workerCount - 2, Count = 4 });
            Assert.True(result.IsCompletedSuccessfully);
            var all = result.Result;
            Assert.Equal(workerCount * 2, all.TotalItemCount);
            Assert.Equal(["worker-63", "worker-64", "worker-01", "worker-02"],
                all.Items.Cast<MetricTable.MetricValueView>().Select(row => row.TagValue));
        });
    }

    [Theory]
    [InlineData(false, "Rate", "Requests per second", "1", "0.3")]
    [InlineData(true, "Total", "Requests", "13", "3")]
    public async Task Render_DeltaCounter_ShowsSummaryAndSelectedSeries(bool total, string selectedMode, string unit, string latestValue, string previousValue)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrument = new OtlpInstrumentSummary
        {
            Name = "requests",
            Unit = "{request}",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Delta,
            IsMonotonic = true,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.Values.Add(new MetricValue<long>(3, endTime.AddSeconds(-17).UtcDateTime, endTime.AddSeconds(-15).UtcDateTime));
        dimension.Values.Add(new MetricValue<long>(10, endTime.AddSeconds(-7).UtcDateTime, endTime.AddSeconds(-5).UtcDateTime));

        var model = new InstrumentViewModel { ShowRunningTotal = total };
        await model.UpdateDataAsync(instrument, [dimension], hasOverflow: false);
        var cut = Render<MetricTable>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromMinutes(5));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableSummary, true);
        });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("13", cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal("Total requests in view", cut.Find(".metric-chart-summary-label").TextContent.Trim());
            Assert.Equal("1 request / sec", cut.Find(".metric-chart-current").TextContent.Trim());
            Assert.Equal(["Time", unit], cut.FindAll("th").Select(column => column.TextContent.Trim()));
            Assert.Equal([latestValue, previousValue], cut.FindAll("[role='gridcell']:has([aria-label='Value increased'])").Select(cell => cell.TextContent.Trim()));
            Assert.Equal(selectedMode, cut.Find(".metric-chart-mode [aria-pressed=true]").TextContent.Trim());
        });
    }

    [Fact]
    public async Task Render_DeltaHistogramCount_ShowsRunningTotals()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrument = new OtlpInstrumentSummary
        {
            Name = "duration",
            Unit = "ms",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Histogram,
            AggregationTemporality = OtlpAggregationTemporality.Delta,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        var dimension = new DimensionScope(capacity: 100, []);
        AddPoint(secondsBeforeEnd: 17, count: 3);
        AddPoint(secondsBeforeEnd: 7, count: 10);

        var model = new InstrumentViewModel { ShowRunningTotal = true };
        await model.UpdateDataAsync(instrument, [dimension], hasOverflow: false);
        var cut = Render<MetricTable>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromMinutes(5));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableSummary, true);
        });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("13", cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal(["Time", "Count"], cut.FindAll("th").Select(column => column.TextContent.Trim()));
            Assert.Equal(["13", "3"], cut.FindAll("[role='gridcell']:has([aria-label='Value increased'])").Select(cell => cell.TextContent.Trim()));
        });

        void AddPoint(int secondsBeforeEnd, ulong count) => dimension.AddHistogramValue(new HistogramDataPoint
        {
            StartTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(endTime.AddSeconds(-secondsBeforeEnd).UtcDateTime),
            TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(endTime.AddSeconds(2 - secondsBeforeEnd).UtcDateTime),
            Count = count,
            ExplicitBounds = { 10 },
            BucketCounts = { count, 0 }
        }, instrument.AggregationTemporality, context);
    }

    [Theory]
    [InlineData("Número")]
    [InlineData("<b>Bold</b>")]
    public async Task Render_UnitColumnHeader_ShowsTraceNameAsText(string unit)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "Name",
            Unit = unit,
            Description = "Description",
            Parent = new OtlpScope("Parent-Name", string.Empty, []),
            Type = OtlpInstrumentType.Gauge,
            AggregationTemporality = OtlpAggregationTemporality.Unspecified,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

        var model = new InstrumentViewModel();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 0, TimeUnixNano = long.MaxValue }, context);
        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        var cut = Render<MetricTable>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
        });

        // Plotly needs HTML-encoded trace names, but the table renders them as Blazor text, so encoding
        // them there would show entities like "N&#250;mero".
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("[col-title-text]"), h => h.TextContent.Trim() == unit));
    }
}
