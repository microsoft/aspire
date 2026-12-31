// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.HistogramTestHelpers;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class PlotlyChartTests : DashboardTestContext
{
    private static string GetContainerHtml(string divId) => $"""<div id="{divId}" class="plotly-chart-container"></div>""";

    [Fact]
    public async Task Render_SplitDeltaCounterTotal_LeavesGapsBetweenObservations()
    {
        var timeProvider = new TestTimeProvider();
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("counter", "widgets", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta, isMonotonic: true);
        var end = timeProvider.GetUtcNow();
        var dimension = new DimensionScope(capacity: 10, [KeyValuePair.Create("region", "<east>")]);
        dimension.AddPointValue(CreatePoint(end.AddSeconds(-4), 2), context);
        dimension.AddPointValue(CreatePoint(end.AddSeconds(-2), 3), context);
        var model = new InstrumentViewModel { ShowRunningTotal = true };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(30), dataEndTime: end, enableSummary: true, splitTag: "region", filterTag: "region");

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, invocation => invocation.Identifier == "initializeChart");
            var trace = Assert.Single(Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]));
            Assert.Equal("&lt;east&gt;", trace.Name);
            var firstObservation = trace.X.IndexOf(timeProvider.ToLocalDateTimeOffset(end.AddSeconds(-4)));
            Assert.Equal([2d, null, 5d, null], trace.Y.GetRange(firstObservation, 4));
            var tooltip = Assert.IsType<PlotlyTooltip>(trace.Tooltips[firstObservation]);
            Assert.Null(tooltip.Title);
            Assert.Equal(
                [new("region", "<east>"), new("widgets", "2"), new(ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(timeProvider, trace.X[firstObservation]))],
                tooltip.Rows);
            Assert.Null(trace.Tooltips[firstObservation + 1]);
            Assert.Equal("5", cut.Find(".metric-chart-summary-value").TextContent);
        });

        static NumberDataPoint CreatePoint(DateTimeOffset end, long value) => new()
        {
            AsInt = value,
            StartTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(end.AddSeconds(-1).UtcDateTime),
            TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(end.UtcDateTime)
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Render_SplitSeriesStartsInUnfinishedInterval_ShowsPointAtGraphEnd(bool pause)
    {
        // Pausing uses the system clock.
        var timeProvider = new TestTimeProvider { UtcNow = DateTimeOffset.UtcNow };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        var pauseManager = Services.GetRequiredService<PauseManager>();
        pauseManager.SetMetricsPaused(pause);

        var summary = MetricsSetupHelpers.CreateInstrumentSummary("gauge", "widgets", OtlpInstrumentType.Gauge);

        var duration = TimeSpan.FromHours(12);
        var interval = duration / ChartBase.GraphPointCount;
        var dataTime = MetricDataTime.Get(dataEndTime: null, pauseManager, timeProvider);
        var lastIntervalEnd = dataTime.GetLastIntervalEnd(interval);
        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(
            summary,
            [
                CreateDimension("new", dataTime.GraphEnd),
                CreateDimension("resumed", lastIntervalEnd - (interval * 1.5), dataTime.GraphEnd),
                CreateDimension("steady", lastIntervalEnd - (interval * 0.5), dataTime.GraphEnd)
            ],
            hasOverflow: false);

        MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, duration, enableSummary: true, splitTag: "region", filterTag: "region");

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        // The steady series has a line to its point, which stays at the end of the unfinished interval.
        Assert.Collection(Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]),
            trace => AssertLastPoint(trace, "new", [null, null, 5d], dataTime.GraphEnd),
            trace => AssertLastPoint(trace, "resumed", [5d, null, 5d], dataTime.GraphEnd),
            trace => AssertLastPoint(trace, "steady", [null, 5d, 5d], lastIntervalEnd + interval));

        void AssertLastPoint(PlotlyTrace trace, string name, double?[] lastValues, DateTimeOffset time)
        {
            Assert.Equal(name, trace.Name);
            Assert.Equal(lastValues, trace.Y[^3..]);
            Assert.Equal([lastIntervalEnd - interval, lastIntervalEnd, time], trace.X[^3..]);
            Assert.Equal(
                new PlotlyTooltipRow(ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(timeProvider, time)),
                Assert.IsType<PlotlyTooltip>(trace.Tooltips[^1]).Rows[^1]);
        }

        static DimensionScope CreateDimension(string region, params DateTimeOffset[] times)
        {
            var dimension = new DimensionScope(capacity: 10, [KeyValuePair.Create("region", region)]);
            foreach (var time in times)
            {
                dimension.Values.Add(new MetricValue<long>(5, time.UtcDateTime, time.UtcDateTime));
            }

            return dimension;
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "region")]
    [InlineData(true, null)]
    [InlineData(true, "region")]
    public async Task Render_LiveCounter_ShowsLatestRateAtGraphEnd(bool showTotal, string? splitTag)
    {
        // The graph ends a second before the current time, which is 2 seconds into the unfinished interval.
        var lastIntervalEnd = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var graphEnd = lastIntervalEnd.AddSeconds(2);
        var timeProvider = new TestTimeProvider { UtcNow = graphEnd.AddSeconds(1) };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var summary = MetricsSetupHelpers.CreateInstrumentSummary("counter", "widgets", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta, isMonotonic: true);

        // 2 per second, except for 20 in the first second of the unfinished interval.
        var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("region", "east")]);
        for (var second = -19; second <= 2; second++)
        {
            var end = lastIntervalEnd.AddSeconds(second);
            dimension.Values.Add(new MetricValue<long>(second == 1 ? 20 : 2, end.AddSeconds(-1).UtcDateTime, end.UtcDateTime));
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showTotal };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromMinutes(5), enableSummary: true, splitTag: splitTag, filterTag: "region");

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        var trace = Assert.Single(Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]));
        Assert.Equal(showTotal ? [20d, 40d, 62d] : [2d, 2d, 3.8d], trace.Y[^3..]);
        Assert.Equal([lastIntervalEnd.AddSeconds(-10), lastIntervalEnd, showTotal ? lastIntervalEnd.AddSeconds(10) : graphEnd], trace.X[^3..]);
        Assert.Equal("62", cut.Find(".metric-chart-summary-value").TextContent.Trim());
        Assert.StartsWith("3.8 ", cut.Find(".metric-chart-current").TextContent.Trim());
    }

    [Fact]
    public async Task Render_HistogramExemplars_PreservesBrowserLocalPositionsAndTooltips()
    {
        var timeProvider = new TestTimeProvider { ConfiguredTimeFormat = TimeFormat.TwentyFourHour };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        var context = MetricsSetupHelpers.CreateOtlpContext();
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("histogram", "ms", OtlpInstrumentType.Histogram, OtlpAggregationTemporality.Cumulative);
        var sampleTime = timeProvider.GetUtcNow().AddSeconds(-2);
        var first = CreateExemplar(sampleTime.UtcDateTime, 1);
        first.TimeUnixNano += 10;
        var second = first.Clone();
        second.TimeUnixNano += 10;
        var point = CreatePoint(sampleTime.AddSeconds(-1).UtcDateTime, sampleTime.AddSeconds(1).UtcDateTime, [2, 0], [100]);
        point.Exemplars.AddRange([first, second]);
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddHistogramValue(point, OtlpAggregationTemporality.Cumulative, context);
        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(5));

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, invocation => invocation.Identifier == "initializeChart");
            var trace = Assert.IsType<PlotlyTrace>(invocation.Arguments[2]);
            var localSampleTime = timeProvider.ToLocalDateTimeOffset(sampleTime);
            Assert.Equal([localSampleTime, localSampleTime], trace.X);
            Assert.All(trace.X, time => Assert.Equal(TimeSpan.FromHours(1), time.Offset));
            Assert.Equal([1d, 1d], trace.Y);
            Assert.Equal(2, trace.TraceData.Count);
            Assert.All(trace.Tooltips, tooltip =>
            {
                var details = Assert.IsType<PlotlyTooltip>(tooltip);
                Assert.Equal($"Trace: {OtlpHelpers.ToShortenedId(first.TraceId.ToHexString())}", details.Title);
                Assert.Equal([new("Value", "1 ms"), new("Time", "0:59:57")], details.Rows);
            });
        });
    }

    [Theory]
    [InlineData(25, 0)]
    [InlineData(20, 5)]
    public async Task Render_HistogramPercentileTooltips_GroupOnlyEqualReadings(int middleCount, int upperCount)
    {
        var timeProvider = new TestTimeProvider();
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("histogram", "ms", OtlpInstrumentType.Histogram, OtlpAggregationTemporality.Delta);
        var end = timeProvider.GetUtcNow();
        var point = CreatePoint(end.AddSeconds(-3).UtcDateTime, end.AddSeconds(-2).UtcDateTime, [75, (ulong)middleCount, (ulong)upperCount, 0], [10, 50, 100]);
        var dimension = new DimensionScope(capacity: 10, []);
        dimension.AddHistogramValue(point, summary.AggregationTemporality, context);
        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(30), dataEndTime: end);

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var traces = Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]);
            var bucket = traces[0].X.IndexOf(timeProvider.ToLocalDateTimeOffset(end.AddSeconds(-2)));
            var time = new PlotlyTooltipRow(ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(timeProvider, traces[0].X[bucket]));
            var p90 = new PlotlyTooltipRow("P90 ms", "50");
            var p99 = new PlotlyTooltipRow("P99 ms", upperCount == 0 ? "50" : "100");
            Assert.Collection(traces,
                trace => Assert.Equal([new("P50 ms", "10"), time], Assert.IsType<PlotlyTooltip>(trace.Tooltips[bucket]).Rows),
                trace => Assert.Equal(upperCount == 0 ? [p90, p99, time] : [p90, time], Assert.IsType<PlotlyTooltip>(trace.Tooltips[bucket]).Rows),
                trace => Assert.Equal(upperCount == 0 ? [p90, p99, time] : [p99, time], Assert.IsType<PlotlyTooltip>(trace.Tooltips[bucket]).Rows));
        });
    }

    [Fact]
    public void Render_NoInstrument_NoPlotlyInvocations()
    {
        // Arrange
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var model = new InstrumentViewModel();

        // Act
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        // Assert
        cut.MarkupMatches(GetContainerHtml(cut.Instance.ChartDivId));

        Assert.Collection(JSInterop.Invocations,
            i =>
            {
                Assert.Equal("import", i.Identifier);
                Assert.Equal("/js/app-metrics.js", i.Arguments[0]);
            });
    }

    [Theory]
    // The interval is a thirtieth of a second, so the first one ends just before 12:59:57.
    [InlineData(TimeFormat.System, "12:59:56 AM", "%-I:%M:%S %p")]
    [InlineData(TimeFormat.TwelveHour, "12:59:56 AM", "%-I:%M:%S %p")]
    [InlineData(TimeFormat.TwentyFourHour, "0:59:56", "%H:%M:%S")]
    public async Task Render_HasInstrument_InitializeChartInvocation(TimeFormat timeFormat, string expectedTooltipTime, string expectedPlotlyTimeFormat)
    {
        // Arrange
        var timeProvider = new TestTimeProvider { ConfiguredTimeFormat = timeFormat };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "Name-<b>Bold</b>",
            Unit = "Unit-<b>Bold</b>",
            Description = "Description-<b>Bold</b>",
            Parent = new OtlpScope("Parent-Name-<b>Bold</b>", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            // Not a counter: counters chart their change per interval, and this test checks the reported value.
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

        var model = new InstrumentViewModel();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint
        {
            AsDouble = 1.23456,
            StartTimeUnixNano = 1,
            TimeUnixNano = long.MaxValue
        }, context);

        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        // Act
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));

        // Assert
        cut.MarkupMatches(GetContainerHtml(cut.Instance.ChartDivId));

        Assert.Collection(JSInterop.Invocations,
            i =>
            {
                Assert.Equal("import", i.Identifier);
                Assert.Equal("/js/app-metrics.js", i.Arguments[0]);
            },
            i =>
            {
                Assert.Equal("initializeChart", i.Identifier);
                Assert.Equal(cut.Instance.ChartDivId, i.Arguments[0]);
                Assert.Collection((IEnumerable<PlotlyTrace>)i.Arguments[1]!, trace =>
                {
                    Assert.Equal("Unit-&lt;b&gt;Bold&lt;/b&gt;", trace.Name);
                    var tooltip = Assert.IsType<PlotlyTooltip>(trace.Tooltips[0]);
                    Assert.Null(tooltip.Title);
                    Assert.Collection(tooltip.Rows,
                        row => Assert.Equal(new PlotlyTooltipRow("Unit-<b>Bold</b>", "1.235"), row),
                        row =>
                        {
                            Assert.Equal("Time", row.Label);
                            Assert.Equal(expectedTooltipTime, row.Value, ignoreWhiteSpaceDifferences: true);
                        });
                });
                Assert.Equal(expectedPlotlyTimeFormat, Assert.IsType<PlotlyUserLocale>(i.Arguments[5]).Time);
            });
    }

    [Fact]
    public async Task Render_DimensionlessInstrument_UsesLocalizedValueLegend()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        // The real resolver gives "1" no display text, which is the case being tested.
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var context = MetricsSetupHelpers.CreateOtlpContext();
        // OpenTelemetry's unit for dimensionless values. It has no display text.
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("Name", "1", OtlpInstrumentType.Gauge);

        var model = new InstrumentViewModel();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
        Assert.Equal(ControlsStrings.PlotlyChartValue, trace.Name);
    }

    [Fact]
    public async Task Render_GaugeAfterShowingHistogramCount_LegendUsesInstrumentUnit()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("Name", "widgets", OtlpInstrumentType.Gauge);

        // The legacy page reuses the model, so the choice made for a histogram is still set after selecting another instrument.
        var model = new InstrumentViewModel { ShowCount = true };
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
        Assert.Equal("widgets", trace.Name);
    }

    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.DashboardCultures), MemberType = typeof(DashboardLocalizationTestHelpers))]
    [InlineData("fr-FR")]
    public Task Render_HasInstrument_InitializeChartSendsCultureLocale(string cultureName) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, AssertChartCultureLocaleAsync);

    private async Task AssertChartCultureLocaleAsync()
    {
        var timeProvider = new TestTimeProvider();
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("Name", "Unit", OtlpInstrumentType.Gauge);

        var model = new InstrumentViewModel();
        var dimension = new DimensionScope(capacity: 100, []);
        dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        var trace = Assert.Single(Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]));
        Assert.NotEmpty(trace.Tooltips);
        Assert.Equal(trace.X.Count, trace.Tooltips.Count);
        Assert.All(trace.X.Zip(trace.Tooltips), pair =>
        {
            var (time, tooltip) = pair;
            var details = Assert.IsType<PlotlyTooltip>(tooltip);
            Assert.Equal(new PlotlyTooltipRow(ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(timeProvider, time)), details.Rows[^1]);
        });
        var locale = Assert.IsType<PlotlyUserLocale>(invocation.Arguments[5]);
        var formatInfo = PlotlyChart.GetGregorianFormatInfo(CultureInfo.CurrentCulture);
        var numberFormat = NumberFormatInfo.CurrentInfo;
        Assert.Equal(formatInfo.DayNames, locale.Days);
        Assert.Equal(formatInfo.AbbreviatedDayNames, locale.ShortDays);
        Assert.Equal(formatInfo.MonthNames.Take(12), locale.Months);
        Assert.Equal(formatInfo.AbbreviatedMonthNames.Take(12), locale.ShortMonths);
        Assert.Equal(numberFormat.NumberDecimalSeparator, locale.Decimal);
        Assert.Equal(numberFormat.NumberGroupSeparator, locale.Thousands);
    }

    [Fact]
    public void GetGregorianFormatInfo_NonGregorianCalendar_UsesGregorianMonthNames()
    {
        // Plotly labels Gregorian JavaScript dates. Set the calendar explicitly because the default
        // calendar for a culture like ar-SA differs between ICU versions.
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("ar-SA").Clone();
        culture.DateTimeFormat.Calendar = culture.OptionalCalendars.First(c => c is HijriCalendar or UmAlQuraCalendar);
        var gregorianFormat = (DateTimeFormatInfo)culture.DateTimeFormat.Clone();
        gregorianFormat.Calendar = culture.OptionalCalendars.OfType<GregorianCalendar>().First();

        var formatInfo = PlotlyChart.GetGregorianFormatInfo(culture);

        Assert.IsType<GregorianCalendar>(formatInfo.Calendar);
        Assert.Equal(gregorianFormat.MonthNames, formatInfo.MonthNames);
        Assert.NotEqual(culture.DateTimeFormat.MonthNames[0], formatInfo.MonthNames[0]);
    }

    [Theory]
    [InlineData(false, true, 5, "{request}", "Requests", null, null)]
    [InlineData(true, false, 5, "{request}", "Requests per second", "Total requests", "0 requests / sec")]
    [InlineData(true, true, 5, "{request}", "Requests", "Total requests", "0 requests / sec")]
    [InlineData(true, true, 1, "{request}", "Requests", "Total request", "0 requests / sec")]
    [InlineData(true, false, 5, "1", "Value per second", "Total", "0 / sec")]
    [InlineData(true, false, 5, "By", "Bytes per second", "Total", "0 bytes / sec")]
    [InlineData(true, false, null, "{request}", "Requests per second", "Total requests", "\u2014 requests / sec")]
    [InlineData(true, false, null, "1", "Value per second", "Total", "\u2014 / sec")]
    public async Task Render_CumulativeCounter_ShowsRateOrTotal(bool enableCounterSummary, bool showRunningTotal, int? total, string unit,
        string expectedTrace, string? expectedTotalLabel, string? expectedRate)
    {
        var timeProvider = new TestTimeProvider();
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("requests", unit, OtlpInstrumentType.Sum, OtlpAggregationTemporality.Cumulative, isMonotonic: true);

        var dimensions = new List<DimensionScope>();
        if (total is { } value)
        {
            var dimension = new DimensionScope(capacity: 100, []);
            // A rate needs two exports. The same total an hour either side of now gives a rate of zero.
            var now = timeProvider.GetUtcNow().UtcDateTime;
            foreach (var hours in new[] { -1, 1 })
            {
                dimension.AddPointValue(new NumberDataPoint
                {
                    AsInt = value,
                    StartTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(now.AddHours(-3)),
                    TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(now.AddHours(hours))
                }, context);
            }
            dimensions.Add(dimension);
        }
        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal };
        await model.UpdateDataAsync(instrumentSummary, dimensions, hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1), enableSummary: enableCounterSummary);

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
            Assert.Equal(expectedTrace, trace.Name);
            var values = trace.Y.OfType<double>().ToList();
            if (total is { } runningTotal)
            {
                Assert.NotEmpty(values);
                Assert.All(values, v => Assert.Equal(showRunningTotal ? runningTotal : 0, v));
            }
            else
            {
                Assert.Empty(values);
            }

            if (enableCounterSummary)
            {
                var expectedTotal = total?.ToString(CultureInfo.InvariantCulture) ?? "\u2014";
                Assert.Equal(unit == "By" ? $"{expectedTotal} bytes" : expectedTotal, cut.Find(".metric-chart-summary-value").TextContent.Trim());
                var rate = cut.Find(".metric-chart-current");
                Assert.Equal(expectedRate, rate.TextContent.Trim());
                Assert.Equal(total is null ? null : expectedRate, rate.GetAttribute("data-tooltip"));
                if (total is not null)
                {
                    Assert.Equal("0", Assert.Single(rate.QuerySelectorAll("strong")).TextContent);
                }
                else
                {
                    Assert.Empty(rate.QuerySelectorAll("strong"));
                }
                Assert.Equal(expectedTotalLabel, cut.Find(".metric-chart-summary-label").TextContent.Trim());
            }
            else
            {
                Assert.Empty(cut.FindAll(".metric-chart-summary"));
            }
        });
    }

    [Theory]
    [InlineData(true, false, 10, "513", "Total requests in view", "1 request / sec", "Requests per second", 1d)]
    [InlineData(true, true, 10, "513", "Total requests in view", "1 request / sec", "Requests", 13d)]
    [InlineData(false, true, -10, "-10", "Current requests", null, "Requests", -10d)]
    [InlineData(false, true, 1, "1", "Current request", null, "Requests", 1d)]
    public async Task Render_DeltaSum_ShowsTotalAndRateOrCurrentValue(bool isMonotonic, bool showRunningTotal, int lastValue,
        string expectedSummaryValue, string expectedLabel, string? expectedRate, string expectedTrace, double expectedLastCompletedValue)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("requests", "{request}", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Delta, isMonotonic: isMonotonic);
        var dimension = new DimensionScope(capacity: 100, []);
        // The last value is in the unfinished interval, so it's in the total but not the rate.
        foreach (var (end, value) in new[] { (-305, 100), (-15, 3), (-5, lastValue), (5, 500) })
        {
            dimension.Values.Add(new MetricValue<long>(value, endTime.AddSeconds(end - 2).UtcDateTime, endTime.AddSeconds(end).UtcDateTime));
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromMinutes(5), dataEndTime: endTime, enableSummary: true);

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
            Assert.Equal(expectedTrace, trace.Name);
            Assert.Equal(expectedLastCompletedValue, trace.Y[^2]);
            Assert.Equal(expectedSummaryValue, cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal(expectedLabel, cut.Find(".metric-chart-summary-label").TextContent.Trim());
            if (isMonotonic)
            {
                Assert.Equal(expectedRate, cut.Find(".metric-chart-current").TextContent.Trim());
            }
            else
            {
                Assert.Empty(cut.FindAll(".metric-chart-summary-actions"));
            }
        });
    }

    [Theory]
    [InlineData("ms", 2.5, true, "2.5 milliseconds", "Current value", "2.5 milliseconds")]
    [InlineData("ms", 1d, true, "1 millisecond", "Current value", "1 millisecond")]
    [InlineData("ms", 1234.5678, true, "1.235 s", "Current value", "1,234.568 milliseconds")]
    [InlineData("ms", null, true, "\u2014", "Current value", null)]
    [InlineData("{connection}", 1234.5678, true, "1,235", "Current connections", "1,234.568 connections")]
    [InlineData("{connection}", null, true, "\u2014", "Current connections", null)]
    [InlineData("1", null, true, "\u2014", "Current value", null)]
    [InlineData("ms", 2.5, false, null, null, null)]
    public async Task Render_Gauge_ShowsLatestValueOnlyInModernGraph(
        string unit, double? sampleValue, bool enableSummary, string? expectedValue, string? expectedLabel, string? expectedTooltip)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("gauge", unit, OtlpInstrumentType.Gauge);
        var dimension = new DimensionScope(capacity: 100, []);
        void Add(double offset, double value)
        {
            var sampleTime = endTime.AddSeconds(offset).UtcDateTime;
            dimension.Values.Add(new MetricValue<double>(value, sampleTime, sampleTime));
        }

        Add(-30.5, 100);
        if (sampleValue is { } value)
        {
            Add(-18.5, 20);
            // A higher value in the same graph interval, which the graph shows but isn't current.
            Add(-2.8, 400);
            Add(-2.5, value);
        }
        Add(0.5, 500);

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(30), dataEndTime: endTime, enableSummary: enableSummary);

        cut.WaitForAssertion(() =>
        {
            Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            if (enableSummary)
            {
                var value = cut.Find(".metric-chart-summary-value");
                Assert.Equal(expectedValue, value.TextContent.Trim());
                Assert.Equal(expectedTooltip, value.GetAttribute("data-tooltip"));
                Assert.Equal(expectedLabel, cut.Find(".metric-chart-summary-label").TextContent.Trim());
                Assert.Empty(cut.FindAll(".metric-chart-summary-actions"));
            }
            else
            {
                Assert.Empty(cut.FindAll(".metric-chart-summary"));
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UpdateDataAsync_LiveOrPausedValueDropsInUnfinishedInterval_ShowsLatestValue(bool pause, bool cumulativeCounter)
    {
        // Pausing uses the system clock, so the chart opens before it to have time to pass before the pause.
        var openedTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var timeProvider = new TestTimeProvider { UtcNow = openedTime };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var summary = MetricsSetupHelpers.CreateInstrumentSummary(
            "instrument",
            "widgets",
            cumulativeCounter ? OtlpInstrumentType.Sum : OtlpInstrumentType.Gauge,
            cumulativeCounter ? OtlpAggregationTemporality.Cumulative : OtlpAggregationTemporality.Unspecified,
            isMonotonic: cumulativeCounter);

        // A rollup has its largest and latest values, which both start when the rollup does.
        static DimensionScope CreateRollup(DateTimeOffset latestTime, long largest, long latest)
        {
            var dimension = new DimensionScope(capacity: 10, []);
            var startTime = latestTime.AddMinutes(-1).UtcDateTime;
            dimension.Values.Add(new MetricValue<long>(largest, startTime, latestTime.AddSeconds(-30).UtcDateTime));
            dimension.Values.Add(new MetricValue<long>(latest, startTime, latestTime.UtcDateTime));
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [CreateRollup(openedTime.AddSeconds(-0.5), largest: 100, latest: 5)], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromHours(12), enableSummary: true);
        cut.WaitForAssertion(() => Assert.Equal("5", cut.Find(".metric-chart-summary-value").TextContent.Trim()));

        // The graph's intervals are 24 minutes, so the one that these are in hasn't finished.
        Services.GetRequiredService<PauseManager>().SetMetricsPaused(pause);
        timeProvider.UtcNow = openedTime.AddMinutes(10);
        await cut.InvokeAsync(() => model.UpdateDataAsync(summary, [CreateRollup(timeProvider.UtcNow.AddSeconds(-0.5), largest: 80, latest: 7)], hasOverflow: false));
        cut.WaitForAssertion(() => Assert.Equal("7", cut.Find(".metric-chart-summary-value").TextContent.Trim()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateDataAsync_ImportedOrPausedDataChangesWithinUpdateInterval_ShowsNewData(bool imported)
    {
        // Time doesn't pass between the updates, so a throttled one would never be shown.
        var end = DateTimeOffset.UtcNow;
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: new TestTimeProvider { UtcNow = end });
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.GetRequiredService<PauseManager>().SetMetricsPaused(!imported);

        var summary = MetricsSetupHelpers.CreateInstrumentSummary("instrument", "widgets", OtlpInstrumentType.Gauge);

        DimensionScope CreateDimension(long value)
        {
            var dimension = new DimensionScope(capacity: 10, []);
            var time = end.AddSeconds(-5).UtcDateTime;
            dimension.Values.Add(new MetricValue<long>(value, time, time));
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [CreateDimension(5)], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromMinutes(5), dataEndTime: imported ? end : null, enableSummary: true);
        cut.WaitForAssertion(() => Assert.Equal("5", cut.Find(".metric-chart-summary-value").TextContent.Trim()));

        await cut.InvokeAsync(() => model.UpdateDataAsync(summary, [CreateDimension(7)], hasOverflow: false));

        cut.WaitForAssertion(() => Assert.Equal("7", cut.Find(".metric-chart-summary-value").TextContent.Trim()));
    }

    [Theory]
    [InlineData(OtlpAggregationTemporality.Delta, false, false, "525", "Total observations in view")]
    [InlineData(OtlpAggregationTemporality.Delta, true, false, "525", "Total observations in view")]
    [InlineData(OtlpAggregationTemporality.Cumulative, false, false, "25", "Total observations")]
    [InlineData(OtlpAggregationTemporality.Cumulative, true, true, "1", "Total observation")]
    public async Task Render_HistogramSummary_ShowsTotalAndLatestCompletedP50(OtlpAggregationTemporality temporality,
        bool showRunningTotal, bool singleObservation, string expectedTotal, string expectedLabel)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = MetricsSetupHelpers.CreateOtlpContext();
        var summary = MetricsSetupHelpers.CreateInstrumentSummary("duration", "ms", OtlpInstrumentType.Histogram, temporality);
        var dimension = new DimensionScope(capacity: 100, []);
        void Add(double start, ulong[] counts) => dimension.AddHistogramValue(
            CreatePoint(endTime.AddSeconds(start).UtcDateTime, endTime.AddSeconds(start + 0.25).UtcDateTime, counts, [10, 50]), temporality, context);

        if (temporality == OtlpAggregationTemporality.Delta)
        {
            Add(-30.5, [100, 0, 0]); // The extra bucket before the visible range.
            if (!singleObservation)
            {
                Add(-18.5, [20, 0, 0]);
            }
            Add(-2.5, [0, singleObservation ? 1UL : 5UL, 0]);
            Add(0.5, [500, 0, 0]); // The unfinished bucket is in the total but not P50.
        }
        else
        {
            Add(-0.5, [0, singleObservation ? 1UL : 25UL, 0]);
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal, ShowCount = true };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(30), dataEndTime: endTime, enableSummary: true);

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var traces = Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]);
            Assert.Equal(expectedTotal, cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal(expectedLabel, cut.Find(".metric-chart-summary-label").TextContent.Trim());
            var p50 = cut.Find(".metric-chart-current");
            Assert.Equal("P50: 50 milliseconds", p50.TextContent.Trim());
            Assert.Equal("P50: 50 milliseconds", p50.GetAttribute("data-tooltip"));
            Assert.Null(cut.Find(".metric-chart-summary-value").GetAttribute("data-tooltip"));
            Assert.Equal("50", Assert.Single(p50.QuerySelectorAll("strong")).TextContent);
            if (showRunningTotal)
            {
                var trace = Assert.Single(traces);
                Assert.Equal("Count", trace.Name);
                Assert.Equal(singleObservation ? 1d : 25d, trace.Y[^2]);
                if (temporality == OtlpAggregationTemporality.Delta && !singleObservation)
                {
                    Assert.Contains(20d, trace.Y);
                }
            }
            else
            {
                Assert.Equal(["P50 Milliseconds", "P90 Milliseconds", "P99 Milliseconds"], traces.Select(t => t.Name));
                var overlappingBucket = traces[0].Y.FindIndex(value => value == 50);
                var emptyBucket = traces[0].Y.FindIndex(value => value is null);
                Assert.Equal([50d, 0d, 0d], traces.Select(trace => trace.Y[overlappingBucket]));
                Assert.All(traces, trace =>
                {
                    var tooltip = Assert.IsType<PlotlyTooltip>(trace.Tooltips[overlappingBucket]);
                    Assert.Equal(
                        [new("P50 Milliseconds", "50"), new("P90 Milliseconds", "50"), new("P99 Milliseconds", "50"),
                            new(ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(cut.Instance.TimeProvider, trace.X[overlappingBucket]))],
                        tooltip.Rows);
                    Assert.Null(trace.Tooltips[emptyBucket]);
                });
            }
        });
    }

    [Fact]
    public async Task UpdateDataAsync_RefreshedDimensionsWithEqualAttributes_DoesNotReinitializeChart()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();
        var instrumentSummary = MetricsSetupHelpers.CreateInstrumentSummary("requests", "{request}", OtlpInstrumentType.Sum, OtlpAggregationTemporality.Cumulative, isMonotonic: true);

        // Refreshing instrument data builds new dimension instances with new attribute arrays,
        // even when the attribute values are the same.
        DimensionScope CreateDimension(int value)
        {
            var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("http.route", "/"), KeyValuePair.Create("http.response.status_code", "200")]);
            dimension.AddPointValue(new NumberDataPoint { AsInt = value, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(instrumentSummary, [CreateDimension(1)], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart"));

        await cut.InvokeAsync(() => model.UpdateDataAsync(instrumentSummary, [CreateDimension(2)], hasOverflow: false));
        cut.Render();

        // A full re-initialization replaces the chart's DOM, which flickers and can reset the page's scroll position.
        Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
    }

    [Theory]
    [InlineData("ms", OtlpInstrumentType.Sum, false)]
    [InlineData("{request}", OtlpInstrumentType.Gauge, false)]
    [InlineData("{request}", OtlpInstrumentType.Sum, true)]
    public async Task UpdateDataAsync_SameInstrumentKeyWithDifferentUnitTypeOrMonotonicity_ReinitializesChart(string unit, OtlpInstrumentType type, bool isMonotonic)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var context = MetricsSetupHelpers.CreateOtlpContext();

        static OtlpInstrumentSummary CreateInstrument(string unit, OtlpInstrumentType type, bool isMonotonic) =>
            MetricsSetupHelpers.CreateInstrumentSummary("requests", unit, type, OtlpAggregationTemporality.Cumulative, isMonotonic);

        DimensionScope CreateDimension()
        {
            var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("http.route", "/")]);
            dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 1, TimeUnixNano = long.MaxValue }, context);
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(CreateInstrument("{request}", OtlpInstrumentType.Sum, isMonotonic: false), [CreateDimension()], hasOverflow: false);

        var cut = MetricsSetupHelpers.RenderChart<PlotlyChart>(this, model, TimeSpan.FromSeconds(1));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart"));

        // Switching resources can show an instrument with the same meter, name and dimensions but a
        // different unit, type or monotonicity. Only a full initialization replaces the rendered trace names and layout.
        await cut.InvokeAsync(() => model.UpdateDataAsync(CreateInstrument(unit, type, isMonotonic), [CreateDimension()], hasOverflow: false));
        cut.Render();

        cut.WaitForAssertion(() => Assert.Equal(2, JSInterop.Invocations.Count(i => i.Identifier == "initializeChart")));
    }

    [Fact]
    public async Task UpdateDataAsync_SubscriptionRemovedDuringUpdate_CompletesSuccessfully()
    {
        var model = new InstrumentViewModel();
        var firstSubscriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueFirstSubscription = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSubscriptionCalled = false;

        async Task FirstSubscription()
        {
            firstSubscriptionStarted.SetResult();
            await continueFirstSubscription.Task;
        }

        Task SecondSubscription()
        {
            secondSubscriptionCalled = true;
            return Task.CompletedTask;
        }

        model.AddDataUpdateSubscription(FirstSubscription);
        model.AddDataUpdateSubscription(SecondSubscription);

        var updateTask = model.UpdateDataAsync(null!, [], hasOverflow: false);
        await firstSubscriptionStarted.Task;

        model.RemoveDataUpdateSubscription(SecondSubscription);
        continueFirstSubscription.SetResult();

        await updateTask;

        Assert.True(secondSubscriptionCalled);
    }
}
