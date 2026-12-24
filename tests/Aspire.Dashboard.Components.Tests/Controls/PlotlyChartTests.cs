// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Web;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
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

    [Theory]
    [InlineData(false, "Value: 1 ms", "Time: 0:59:57")]
    [InlineData(true, "1 ms [Value]", "0:59:57 [Time]")]
    public async Task Render_HistogramExemplars_PreservesBrowserLocalPositionsAndTooltips(bool reorderFields, string expectedValueField, string expectedTimeField)
    {
        var timeProvider = new TestTimeProvider { ConfiguredTimeFormat = TimeFormat.TwentyFourHour };
        FluentUISetupHelpers.AddCommonDashboardServices(this, browserTimeProvider: timeProvider);
        MetricsSetupHelpers.SetupPlotlyChart(this);
        if (reorderFields)
        {
            var localizer = new TestStringLocalizer<ControlsStrings>();
            localizer.Overrides[nameof(ControlsStrings.PlotlyChartTooltipFieldFormat)] = "{1} [{0}]";
            localizer.Overrides[nameof(ControlsStrings.PlotlyChartTime)] = "Time";
            localizer.Overrides[nameof(ControlsStrings.PlotlyChartValue)] = "Value";
            localizer.Overrides[nameof(ControlsStrings.PlotlyChartTrace)] = "Trace";
            Services.AddSingleton<IStringLocalizer<ControlsStrings>>(localizer);
        }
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
            Assert.All(trace.Tooltips, tooltip => Assert.Equal(
                $"""
                <b>Trace: {OtlpHelpers.ToShortenedId(first.TraceId.ToHexString())}</b><br />
                {expectedValueField}<br />
                {expectedTimeField}
                """,
                tooltip, ignoreLineEndingDifferences: true));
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
                    Assert.Equal($"<b>Name-&lt;b&gt;Bold&lt;/b&gt;</b><br />Unit-&lt;b&gt;Bold&lt;/b&gt;: 1<br />Time: {expectedTooltipTime}", trace.Tooltips[0], ignoreWhiteSpaceDifferences: true);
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
            var timeField = string.Format(CultureInfo.CurrentCulture, ControlsStrings.PlotlyChartTooltipFieldFormat,
                ControlsStrings.PlotlyChartTime, FormatHelpers.FormatTime(timeProvider, time));
            Assert.EndsWith($"<br />{HttpUtility.HtmlEncode(timeField)}", tooltip, StringComparison.Ordinal);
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
    [InlineData(false, false, true, "{request}", "Requests per interval", null, null)]
    [InlineData(false, true, true, "{request}", "Requests", null, null)]
    [InlineData(true, false, true, "{request}", "Requests per second", "Total requests", "0 requests / sec")]
    [InlineData(true, true, true, "{request}", "Requests", "Total requests", "0 requests / sec")]
    [InlineData(true, false, true, "1", "Value per second", "Total", "0 / sec")]
    [InlineData(true, false, false, "{request}", "Requests per second", "Total requests", "\u2014 requests / sec")]
    [InlineData(true, false, false, "1", "Value per second", "Total", "\u2014 / sec")]
    public async Task Render_CumulativeCounter_ShowsChangeOrTotal(bool enableCounterSummary, bool showRunningTotal, bool hasData, string unit,
        string expectedTrace, string? expectedTotalLabel, string? expectedRate)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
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
        if (hasData)
        {
            // A running total of 5 that doesn't change during the chart's time range.
            var dimension = new DimensionScope(capacity: 100, []);
            dimension.AddPointValue(new NumberDataPoint { AsInt = 5, StartTimeUnixNano = 0, TimeUnixNano = long.MaxValue }, context);
            dimensions.Add(dimension);
        }
        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal };
        await model.UpdateDataAsync(instrumentSummary, dimensions, hasOverflow: false);

        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromSeconds(1));
            builder.Add(p => p.EnableCounterSummary, enableCounterSummary);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
            Assert.Equal(expectedTrace, trace.Name);
            var values = trace.Y.OfType<double>().ToList();
            if (hasData)
            {
                Assert.NotEmpty(values);
                Assert.All(values, v => Assert.Equal(showRunningTotal ? 5 : 0, v));
            }
            else
            {
                Assert.Empty(values);
            }

            if (enableCounterSummary)
            {
                Assert.Equal(hasData ? "5" : "\u2014", cut.Find(".counter-chart-total").TextContent.Trim());
                Assert.Equal(expectedRate, cut.Find(".counter-chart-rate").TextContent.Trim());
                Assert.Equal(expectedTotalLabel, cut.Find(".counter-chart-total-label").TextContent.Trim());
            }
            else
            {
                Assert.Empty(cut.FindAll(".counter-chart-summary"));
            }
        });
    }

    [Theory]
    [InlineData(true, false, "13", "1 request / sec", "Requests per second", 1d)]
    [InlineData(true, true, "13", "1 request / sec", "Requests", 13d)]
    [InlineData(false, false, null, null, "Requests", null)]
    public async Task Render_DeltaSum_ShowsCounterSummaryOnlyForMonotonicGraph(bool isMonotonic, bool showRunningTotal,
        string? expectedTotal, string? expectedRate, string expectedTrace, double? expectedLastCompletedValue)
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
        foreach (var (end, value) in new[] { (-305, 100), (-15, 3), (-5, 10), (5, 500) })
        {
            dimension.AddPointValue(new NumberDataPoint
            {
                StartTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(endTime.AddSeconds(end - 2).UtcDateTime),
                TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(endTime.AddSeconds(end).UtcDateTime),
                AsInt = value
            }, context);
        }

        var model = new InstrumentViewModel { ShowRunningTotal = showRunningTotal };
        await model.UpdateDataAsync(summary, [dimension], hasOverflow: false);
        var cut = Render<PlotlyChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, TimeSpan.FromMinutes(5));
            builder.Add(p => p.DataEndTime, endTime);
            builder.Add(p => p.EnableCounterSummary, true);
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        cut.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "initializeChart");
            var trace = Assert.Single((IEnumerable<PlotlyTrace>)invocation.Arguments[1]!);
            Assert.Equal(expectedTrace, trace.Name);
            if (isMonotonic)
            {
                Assert.Equal(expectedLastCompletedValue, trace.Y[^2]);
                Assert.Equal(expectedTotal, cut.Find(".counter-chart-total").TextContent.Trim());
                Assert.Equal(expectedRate, cut.Find(".counter-chart-rate").TextContent.Trim());
                Assert.Equal("Total requests in view", cut.Find(".counter-chart-total-label").TextContent.Trim());
            }
            else
            {
                Assert.Empty(cut.FindAll(".counter-chart-summary"));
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
