// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Tests;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Shared;

internal static class MetricsSetupHelpers
{
    public static void SetupChartContainer(BunitContext context)
    {
        var metricTableModule = context.JSInterop.SetupModule("/Components/Controls/Chart/MetricTable.razor.js");
        metricTableModule.SetupVoid("announceDataGridRows", _ => true).SetVoidResult();

        FluentUISetupHelpers.SetupFluentTab(context);
        FluentUISetupHelpers.SetupFluentOverflow(context);

        SetupPlotlyChart(context);
    }

    internal static void SetupPlotlyChart(BunitContext context)
    {
        var module = context.JSInterop.SetupModule("/js/app-metrics.js");
        module.SetupVoid("initializeChart", _ => true).SetVoidResult();
        module.SetupVoid("updateChart", _ => true).SetVoidResult();

        context.Services.AddSingleton<IInstrumentUnitResolver, TestInstrumentUnitResolver>();
    }

    internal static void SetupMetricsPage(BunitContext context, ISessionStorage? sessionStorage = null)
    {
        var metricsModule = context.JSInterop.SetupModule("/Components/Pages/Metrics.razor.js");
        metricsModule.Setup<bool>("registerMetricsSplitter", _ => true).SetResult(true);
        metricsModule.SetupVoid("unregisterMetricsSplitter", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("scrollToTop", _ => true).SetVoidResult();

        var meterOverviewModule = context.JSInterop.SetupModule("/Components/Controls/Chart/MeterOverview.razor.js");
        meterOverviewModule.SetupModule("observeCards", _ => true).SetupVoid("dispose", _ => true).SetVoidResult();

        FluentUISetupHelpers.SetupFluentDivider(context);
        FluentUISetupHelpers.SetupFluentInputLabel(context);
        FluentUISetupHelpers.SetupFluentDataGrid(context);
        FluentUISetupHelpers.SetupFluentList(context);
        FluentUISetupHelpers.SetupFluentSearch(context);
        FluentUISetupHelpers.SetupFluentKeyCode(context);
        FluentUISetupHelpers.SetupFluentTab(context);
        FluentUISetupHelpers.SetupFluentOverflow(context);
        FluentUISetupHelpers.SetupFluentMenu(context);
        FluentUISetupHelpers.SetupFluentToolbar(context);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(context);

        SetupChartContainer(context);

        FluentUISetupHelpers.AddCommonDashboardServices(context, sessionStorage: sessionStorage);
        context.Services.AddSingleton<IThemeResolver, TestThemeResolver>();
        context.Services.AddSingleton<ThemeManager>();
    }

    public static OtlpContext CreateOtlpContext() => new() { Options = new TelemetryLimitOptions(), Logger = NullLogger.Instance };

    public static OtlpInstrumentSummary CreateInstrumentSummary(
        string name,
        string unit,
        OtlpInstrumentType type,
        OtlpAggregationTemporality temporality = OtlpAggregationTemporality.Unspecified,
        bool isMonotonic = false)
    {
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, CreateOtlpContext());
        return new OtlpInstrumentSummary
        {
            Name = name,
            Unit = unit,
            Description = string.Empty,
            Parent = new OtlpScope("test-meter", string.Empty, []),
            Type = type,
            AggregationTemporality = temporality,
            IsMonotonic = isMonotonic,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
    }

    public static IRenderedComponent<TChart> RenderChart<TChart>(
        BunitContext context,
        InstrumentViewModel model,
        TimeSpan duration,
        DateTimeOffset? dataEndTime = null,
        bool enableSummary = false,
        string? splitTag = null,
        string? filterTag = null) where TChart : ChartBase
    {
        return context.Render<TChart>(builder =>
        {
            builder.Add(p => p.InstrumentViewModel, model);
            builder.Add(p => p.Duration, duration);
            builder.Add(p => p.DataEndTime, dataEndTime);
            builder.Add(p => p.EnableSummary, enableSummary);
            builder.Add(p => p.SplitTag, splitTag);
            builder.Add(p => p.DimensionFilters, filterTag is null ? [] : [new DimensionFilterViewModel { Name = filterTag }]);
            builder.AddCascadingValue(new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
    }
}
