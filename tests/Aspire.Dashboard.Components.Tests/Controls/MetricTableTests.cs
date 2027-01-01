// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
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
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("queue.depth", "jobs", OtlpInstrumentType.Gauge);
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
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromSeconds(30), dataEndTime: end, enableSummary: true, splitTag: tag, filterTag: tag);

        cut.WaitForAssertion(() => Assert.Equal(["Time", tag, "jobs"], cut.FindAll("th").Select(cell => cell.TextContent.Trim())));
        var grid = cut.FindComponent<FluentDataGrid<MetricViewBase>>().Instance;
        var changed = await cut.InvokeAsync(() => grid.ItemsProvider!(new GridItemsProviderRequest<MetricViewBase>()).AsTask());
        var rows = changed.Items.Cast<MetricValueView>().ToArray();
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
            var result = grid.ItemsProvider!(new GridItemsProviderRequest<MetricViewBase> { StartIndex = workerCount - 2, Count = 4 });
            Assert.True(result.IsCompletedSuccessfully);
            var all = result.Result;
            Assert.Equal(workerCount * 2, all.TotalItemCount);
            Assert.Equal(["worker-63", "worker-64", "worker-01", "worker-02"],
                all.Items.Cast<MetricValueView>().Select(row => row.TagValue));
        });
    }

    [Fact]
    public async Task UpdateData_Split_AnnouncesNewRowAtSameTimeAsAnotherSeries()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);

        var end = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("queue.depth", "jobs", OtlpInstrumentType.Gauge);
        const string tag = "worker.id";
        DimensionScope CreateDimension(string worker)
        {
            var time = end.AddSeconds(-3.5).UtcDateTime;
            var dimension = new DimensionScope(capacity: 10, [KeyValuePair.Create(tag, worker)]);
            dimension.Values.Add(new MetricValue<long>(1, time, time));
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [CreateDimension("worker-1")], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromSeconds(30), dataEndTime: end, enableSummary: true, splitTag: tag, filterTag: tag);
        cut.WaitForAssertion(() => Assert.Equal([[0]], GetAnnouncedRows()));

        await cut.InvokeAsync(() => model.UpdateDataAsync(summary, [CreateDimension("worker-1"), CreateDimension("worker-2")], hasOverflow: false));
        cut.WaitForAssertion(() => Assert.Equal([[0], [1]], GetAnnouncedRows()));

        List<List<int>> GetAnnouncedRows() =>
            [.. JSInterop.Invocations["announceDataGridRows"].Select(invocation => Assert.IsType<List<int>>(invocation.Arguments[1]))];
    }

    [Theory]
    [InlineData(false, "Rate", "Requests per second", "1", "0.315")]
    [InlineData(true, "Total", "Requests", "13.14678", "3.14678")]
    public async Task Render_DeltaCounter_ShowsSummaryAndSelectedSeries(bool total, string selectedMode, string unit, string latestValue, string previousValue)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var instrument = MetricsSetupHelpers.CreateInstrumentSummary("requests", "{request}", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta, isMonotonic: true);
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.Values.Add(new MetricValue<double>(3.14678, endTime.AddSeconds(-17).UtcDateTime, endTime.AddSeconds(-15).UtcDateTime));
        dimension.Values.Add(new MetricValue<long>(10, endTime.AddSeconds(-7).UtcDateTime, endTime.AddSeconds(-5).UtcDateTime));

        var model = new InstrumentViewModel { ShowRunningTotal = total };
        await model.UpdateDataAsync(instrument, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromMinutes(5), dataEndTime: endTime, enableSummary: true);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("13.15", cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal("Total requests in view", cut.Find(".metric-chart-summary-label").TextContent.Trim());
            Assert.Equal("1 request / sec", cut.Find(".metric-chart-current").TextContent.Trim());
            Assert.Equal(["Time", unit], cut.FindAll("th").Select(column => column.TextContent.Trim()));
            Assert.Equal([latestValue, previousValue], cut.FindAll("[role='gridcell']:has([aria-label='Value increased'])").Select(cell => cell.TextContent.Trim()));
            Assert.Equal(selectedMode, cut.Find(".metric-chart-mode [aria-pressed=true]").TextContent.Trim());
        });
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "region")]
    [InlineData(true, null)]
    public async Task Render_LiveCounter_ShowsLatestRateAtGraphEnd(bool showTotal, string? splitTag)
    {
        // The graph ends a second before the current time, which is 2 seconds into the unfinished interval.
        var lastIntervalEnd = new DateTimeOffset(2025, 6, 1, 11, 0, 0, TimeSpan.Zero);
        // The character before AM and PM depends on the platform's culture data, so use a time format without them.
        var timeProvider = new TestTimeProvider { UtcNow = lastIntervalEnd.AddSeconds(3), ConfiguredTimeFormat = TimeFormat.TwentyFourHour };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);

        var summary = MetricsSetupHelpers.CreateInstrumentSummary("counter", "widgets", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta, isMonotonic: true);
        // The rate goes up every second, so it's always a change that has a row.
        var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("region", "east")]);
        for (var second = -19; second <= 4; second++)
        {
            var end = lastIntervalEnd.AddSeconds(second);
            dimension.Values.Add(new MetricValue<long>(20 + second, end.AddSeconds(-1).UtcDateTime, end.UtcDateTime));
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showTotal };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromMinutes(5), enableSummary: true, splitTag: splitTag, filterTag: "region");
        var grid = cut.FindComponent<FluentDataGrid<MetricViewBase>>().Instance;

        cut.WaitForAssertion(() => Assert.Equal([showTotal ? "12:00:10" : "12:00:02", "12:00:00"], GetTimes()));
        var key = await GetLatestKeyAsync();

        // The displayed time moves with the graph, but it's still the same row.
        timeProvider.UtcNow = lastIntervalEnd.AddSeconds(5);
        await cut.InvokeAsync(() => model.UpdateDataAsync(summary, [dimension], hasOverflow: false));
        cut.WaitForAssertion(() => Assert.Equal([showTotal ? "12:00:10" : "12:00:04", "12:00:00"], GetTimes()));
        Assert.Equal(key, await GetLatestKeyAsync());

        IEnumerable<string> GetTimes() => cut.FindAll("[role='row']").Skip(1).Take(2).Select(row => row.QuerySelector("[role='gridcell']")!.TextContent.Trim());

        async Task<object> GetLatestKeyAsync()
        {
            var rows = await cut.InvokeAsync(() => grid.ItemsProvider!(new GridItemsProviderRequest<MetricViewBase>()).AsTask());
            return grid.ItemKey(rows.Items.First());
        }
    }

    [Fact]
    public async Task Render_DeltaHistogramCount_ShowsRunningTotals()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrument = MetricsSetupHelpers.CreateInstrumentSummary("duration", "ms", OtlpInstrumentType.Histogram, OtlpAggregationTemporality.Delta);
        var dimension = new DimensionScope(capacity: 100, []);
        AddPoint(secondsBeforeEnd: 17, count: 3);
        AddPoint(secondsBeforeEnd: 7, count: 10);

        var model = new InstrumentViewModel { ShowRunningTotal = true };
        await model.UpdateDataAsync(instrument, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromMinutes(5), dataEndTime: endTime, enableSummary: true);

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
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Render_CounterWithOneExport_ShowsNoMetricsWhenThereAreNoTicks(bool imported, bool paused)
    {
        var endTime = DateTimeOffset.UtcNow;
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: new TestTimeProvider { UtcNow = endTime });
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();
        Services.GetRequiredService<PauseManager>().SetMetricsPaused(paused);

        var instrument = MetricsSetupHelpers.CreateInstrumentSummary("requests", "{request}", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Cumulative, isMonotonic: true);
        var dimension = new DimensionScope(capacity: 100, []);
        // A rate needs two exports.
        dimension.Values.Add(new MetricValue<long>(3, endTime.AddSeconds(-20).UtcDateTime, endTime.AddSeconds(-10).UtcDateTime));

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(instrument, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromMinutes(5), dataEndTime: imported ? endTime : null, enableSummary: true);

        cut.WaitForAssertion(() =>
        {
            // The total is in the summary once the table has calculated.
            Assert.Equal("3", cut.Find(".metric-chart-summary-value").TextContent.Trim());
            // A live table keeps loading until its first tick.
            var emptyMessages = cut.FindAll(".aspire-empty-message").Select(element => element.TextContent.Trim());
            Assert.Equal(imported || paused ? [ControlsStrings.MetricTableNoMetricsFound] : [], emptyMessages);
        });
    }

    [Theory]
    [InlineData("Número")]
    [InlineData("<b>Bold</b>")]
    public async Task Render_UnitColumnHeader_ShowsTraceNameAsText(string unit)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);
        MetricsSetupHelpers.SetupChartContainer(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("Name", unit, OtlpInstrumentType.Gauge);

        var model = new InstrumentViewModel();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<MetricTable>(this, model, TimeSpan.FromSeconds(1));

        // Plotly needs HTML-encoded trace names, but the table renders them as Blazor text, so encoding
        // them there would show entities like "N&#250;mero".
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("[col-title-text]"), h => h.TextContent.Trim() == unit));
    }
}
