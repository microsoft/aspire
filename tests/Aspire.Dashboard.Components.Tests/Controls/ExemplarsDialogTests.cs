// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Bunit;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class ExemplarsDialogTests : DashboardTestContext
{
    [Fact]
    public void Render_NoExemplars_ShowsLocalizedEmptyMessage()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        FluentUISetupHelpers.SetupFluentDataGrid(this);

        var content = new ExemplarsDialogViewModel
        {
            Exemplars = [],
            Resources = [],
            Instrument = MetricsSetupHelpers.CreateInstrumentSummary("histogram", string.Empty, OtlpInstrumentType.Histogram, OtlpAggregationTemporality.Cumulative)
        };

        var cut = Render<ExemplarsDialog>(builder => builder.Add(p => p.Content, content));

        cut.WaitForAssertion(() => Assert.Equal("No metrics data found", cut.Find(".aspire-empty-message").TextContent.Trim()));
    }
}
