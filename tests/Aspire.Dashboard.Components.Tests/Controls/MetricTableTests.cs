// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class MetricTableTests : DashboardTestContext
{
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
