// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class MetricTableTests : DashboardTestContext
{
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
