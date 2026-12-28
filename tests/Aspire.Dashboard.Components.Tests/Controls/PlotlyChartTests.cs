// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "counter",
            Unit = "widgets",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Delta,
            IsMonotonic = true,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        var end = timeProvider.GetUtcNow();
        var dimension = new DimensionScope(capacity: 10, [KeyValuePair.Create("region", "<east>")]);
        dimension.AddPointValue(CreatePoint(end.AddSeconds(-4), 2), context);
        dimension.AddPointValue(CreatePoint(end.AddSeconds(-2), 3), context);
        var model = new InstrumentViewModel { ShowRunningTotal = true };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(30));
            builder.Add(p => p.DataEndTime, end);
            builder.Add(p => p.EnableSummary, true);
            builder.Add(p => p.SplitTag, "region");
            builder.Add(p => p.DimensionFilters, [new DimensionFilterViewModel { Name = "region" }]);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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

    [Fact]
    public async Task Render_HistogramExemplars_PreservesBrowserLocalPositionsAndTooltips()
    {
        var timeProvider = new TestTimeProvider { ConfiguredTimeFormat = TimeFormat.TwentyFourHour };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "histogram",
            Unit = "ms",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Histogram,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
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

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(5));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "histogram",
            Unit = "ms",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Histogram,
            AggregationTemporality = OtlpAggregationTemporality.Delta,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        var end = timeProvider.GetUtcNow();
        var point = CreatePoint(end.AddSeconds(-3).UtcDateTime, end.AddSeconds(-2).UtcDateTime, [75, (ulong)middleCount, (ulong)upperCount, 0], [10, 50, 100]);
        var dimension = new DimensionScope(capacity: 10, []);
        dimension.AddHistogramValue(point, summary.AggregationTemporality, context);
        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(30));
            builder.Add(p => p.DataEndTime, end);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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
    [InlineData(TimeFormat.System, "12:59:57 AM", "%-I:%M:%S %p")]
    [InlineData(TimeFormat.TwelveHour, "12:59:57 AM", "%-I:%M:%S %p")]
    [InlineData(TimeFormat.TwentyFourHour, "0:59:57", "%H:%M:%S")]
    public async Task Render_HasInstrument_InitializeChartInvocation(TimeFormat timeFormat, string expectedTooltipTime, string expectedPlotlyTimeFormat)
    {
        // Arrange
        var timeProvider = new TestTimeProvider { ConfiguredTimeFormat = timeFormat };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);

        var options = new TelemetryLimitOptions();
        var logger = NullLogger.Instance;
        var context = new OtlpContext { Options = options, Logger = logger };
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
            AsInt = 1,
            StartTimeUnixNano = 0,
            TimeUnixNano = long.MaxValue
        }, context);

        await model.UpdateDataAsync(instrumentSummary, [dimension], hasOverflow: false);

        // Act
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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
                        row => Assert.Equal(new PlotlyTooltipRow("Unit-<b>Bold</b>", "1"), row),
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "Name",
            // OpenTelemetry's unit for dimensionless values. It has no display text.
            Unit = "1",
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

        Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
        var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
        Assert.Equal(ControlsStrings.PlotlyChartValue, trace.Name);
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "Name",
            Unit = "Unit",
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

        Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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
    [InlineData(true, false, null, "{request}", "Requests per second", "Total requests", "\u2014 requests / sec")]
    [InlineData(true, false, null, "1", "Value per second", "Total", "\u2014 / sec")]
    public async Task Render_CumulativeCounter_ShowsRateOrTotal(bool enableCounterSummary, bool showRunningTotal, int? total, string unit,
        string expectedTrace, string? expectedTotalLabel, string? expectedRate)
    {
        var timeProvider = new TestTimeProvider();
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "requests",
            Unit = unit,
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = true,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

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

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.EnableSummary, enableCounterSummary);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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
                Assert.Equal(total?.ToString(CultureInfo.InvariantCulture) ?? "\u2014", cut.Find(".metric-chart-summary-value").TextContent.Trim());
                var rate = cut.Find(".metric-chart-current");
                Assert.Equal(expectedRate, rate.TextContent.Trim());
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
    [InlineData(true, false, 10, "13", "Total requests in view", "1 request / sec", "Requests per second", 1d)]
    [InlineData(true, true, 10, "13", "Total requests in view", "1 request / sec", "Requests", 13d)]
    [InlineData(false, true, -10, "-10", "Current requests", null, "Requests", -10d)]
    [InlineData(false, true, 1, "1", "Current request", null, "Requests", 1d)]
    public async Task Render_DeltaSum_ShowsTotalAndRateOrCurrentValue(bool isMonotonic, bool showRunningTotal, int lastValue,
        string expectedSummaryValue, string expectedLabel, string? expectedRate, string expectedTrace, double expectedLastCompletedValue)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "requests",
            Unit = "{request}",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Delta,
            IsMonotonic = isMonotonic,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
        var dimension = new DimensionScope(capacity: 100, []);
        foreach (var (end, value) in new[] { (-305, 100), (-15, 3), (-5, lastValue), (5, 500) })
        {
            dimension.Values.Add(new MetricValue<long>(value, endTime.AddSeconds(end - 2).UtcDateTime, endTime.AddSeconds(end).UtcDateTime));
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromMinutes(5));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableSummary, true);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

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
    [InlineData("ms", 2.5, true, "2.5", "Current milliseconds")]
    [InlineData("ms", 1d, true, "1", "Current millisecond")]
    [InlineData("{connection}", null, true, "\u2014", "Current connections")]
    [InlineData("1", null, true, "\u2014", "Current value")]
    [InlineData("ms", 2.5, false, null, null)]
    public async Task Render_Gauge_ShowsLatestValueOnlyInModernGraph(
        string unit, double? sampleValue, bool enableSummary, string? expectedValue, string? expectedLabel)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "gauge",
            Unit = unit,
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Gauge,
            AggregationTemporality = OtlpAggregationTemporality.Unspecified,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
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
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(30));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableSummary, enableSummary);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        cut.WaitForAssertion(() =>
        {
            Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            if (enableSummary)
            {
                Assert.Equal(expectedValue, cut.Find(".metric-chart-summary-value").TextContent.Trim());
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "instrument",
            Unit = "widgets",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = cumulativeCounter ? OtlpInstrumentType.Sum : OtlpInstrumentType.Gauge,
            AggregationTemporality = cumulativeCounter ? OtlpAggregationTemporality.Cumulative : OtlpAggregationTemporality.Unspecified,
            IsMonotonic = cumulativeCounter,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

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
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromHours(12));
            builder.Add(p => p.EnableSummary, true);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
        cut.WaitForAssertion(() => Assert.Equal("5", cut.Find(".metric-chart-summary-value").TextContent.Trim()));

        // The graph's intervals are 24 minutes, so the one that these are in hasn't finished.
        Services.GetRequiredService<PauseManager>().SetMetricsPaused(pause);
        timeProvider.UtcNow = openedTime.AddMinutes(10);
        await cut.InvokeAsync(() => model.UpdateDataAsync(summary, [CreateRollup(timeProvider.UtcNow.AddSeconds(-0.5), largest: 80, latest: 7)], hasOverflow: false));
        cut.WaitForAssertion(() => Assert.Equal("7", cut.Find(".metric-chart-summary-value").TextContent.Trim()));
    }
    [Theory]
    [InlineData(OtlpAggregationTemporality.Delta, false, false, "Total observations in view")]
    [InlineData(OtlpAggregationTemporality.Delta, true, false, "Total observations in view")]
    [InlineData(OtlpAggregationTemporality.Cumulative, false, false, "Total observations")]
    [InlineData(OtlpAggregationTemporality.Cumulative, true, true, "Total observation")]
    public async Task Render_HistogramSummary_ShowsTotalAndLatestCompletedP50(OtlpAggregationTemporality temporality,
        bool showRunningTotal, bool singleObservation, string expectedLabel)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        var endTime = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var summary = new OtlpInstrumentSummary
        {
            Name = "duration",
            Unit = "ms",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Histogram,
            AggregationTemporality = temporality,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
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
            Add(0.5, [500, 0, 0]); // The unfinished bucket must not affect the summary.
        }
        else
        {
            Add(-0.5, [0, singleObservation ? 1UL : 25UL, 0]);
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal, ShowCount = true };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(30));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableSummary, true);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var traces = Assert.IsType<PlotlyTrace[]>(invocation.Arguments[1]);
            Assert.Equal(singleObservation ? "1" : "25", cut.Find(".metric-chart-summary-value").TextContent.Trim());
            Assert.Equal(expectedLabel, cut.Find(".metric-chart-summary-label").TextContent.Trim());
            var p50 = cut.Find(".metric-chart-current");
            Assert.Equal("P50: 50 milliseconds", p50.TextContent.Trim());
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var instrumentSummary = new OtlpInstrumentSummary
        {
            Name = "requests",
            Unit = "{request}",
            Description = string.Empty,
            Parent = new OtlpScope("meter", string.Empty, []),
            Type = OtlpInstrumentType.Sum,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = true,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

        // Refreshing instrument data builds new dimension instances with new attribute arrays,
        // even when the attribute values are the same.
        DimensionScope CreateDimension(int value)
        {
            var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("http.route", "/"), KeyValuePair.Create("http.response.status_code", "200")]);
            dimension.AddPointValue(new NumberDataPoint { AsInt = value, StartTimeUnixNano = 0, TimeUnixNano = long.MaxValue }, context);
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(instrumentSummary, [CreateDimension(1)], hasOverflow: false);

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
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

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);
        var scope = new OtlpScope("meter", string.Empty, []);

        OtlpInstrumentSummary CreateInstrument(string instrumentUnit, OtlpInstrumentType instrumentType, bool instrumentIsMonotonic) => new OtlpInstrumentSummary
        {
            Name = "requests",
            Unit = instrumentUnit,
            Description = string.Empty,
            Parent = scope,
            Type = instrumentType,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = instrumentIsMonotonic,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };

        DimensionScope CreateDimension()
        {
            var dimension = new DimensionScope(capacity: 100, [KeyValuePair.Create("http.route", "/")]);
            dimension.AddPointValue(new NumberDataPoint { AsInt = 1, StartTimeUnixNano = 0, TimeUnixNano = long.MaxValue }, context);
            return dimension;
        }

        var model = new InstrumentViewModel();
        await model.UpdateDataAsync(CreateInstrument("{request}", OtlpInstrumentType.Sum, instrumentIsMonotonic: false), [CreateDimension()], hasOverflow: false);

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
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
