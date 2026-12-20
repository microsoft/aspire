// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Bunit;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class ExemplarsDialogTests : DashboardTestContext
{
    [TestMethod]
    public void Render_NoExemplars_ShowsLocalizedEmptyMessage()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);

        var context = new OtlpContext { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };
        var resource = new OtlpResource("app", instanceId: null, uninstrumentedPeer: false, context);
        var content = new ExemplarsDialogViewModel
        {
            Exemplars = [],
            Resources = [],
            Instrument = new OtlpInstrumentSummary
            {
                Name = "histogram",
                Description = string.Empty,
                Unit = string.Empty,
                Type = OtlpInstrumentType.Histogram,
                AggregationTemporality = OtlpAggregationTemporality.Cumulative,
                IsMonotonic = false,
                Parent = new OtlpScope("meter", version: string.Empty, attributes: []),
                ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
            }
        };

        var cut = Render<ExemplarsDialog>(builder => builder.Add(p => p.Content, content));

        cut.WaitForAssertion(() => Assert.AreEqual("No metrics data found", cut.Find(".aspire-empty-message").TextContent.Trim()));
    }
}
