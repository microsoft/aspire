// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Tests;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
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
}
