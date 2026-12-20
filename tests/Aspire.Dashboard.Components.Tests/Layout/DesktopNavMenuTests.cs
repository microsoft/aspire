// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
public class DesktopNavMenuTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Navigation_ReflectsAppHostMode(bool enabled)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentKeyCode(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchor(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: enabled));
        Services.GetRequiredService<NavigationManager>().NavigateTo(enabled ? "/terminals/resource/shell" : "/traces/detail/abc");
        Render<FluentTooltipProvider>();
        var cut = Render<DesktopNavMenu>();

        // With an AppHost, telemetry sources are part of the resources view, so it has the only entry.
        var link = Assert.ContainsSingle(cut.FindAll("nav.desktop-nav-menu > a"));
        Assert.AreEqual(enabled ? DashboardUrls.ResourceOverviewUrl("shell") : DashboardUrls.StructuredLogsUrl(), link.GetAttribute("href"));
        Assert.AreEqual(enabled ? Resources.Layout.NavMenuResourcesTab : Resources.Layout.NavMenuTelemetrySourcesTab, link.GetAttribute("aria-label"));
        Assert.AreEqual("page", link.GetAttribute("aria-current"));
    }

    [TestMethod]
    [DataRow("/consolelogs")]
    [DataRow("/consolelogs/resource/api")]
    [DataRow("/terminals/resource/shell")]
    [DataRow("/structuredlogs/resource/api")]
    [DataRow("/traces/detail/abc")]
    [DataRow("/metrics/resource/api")]
    public void SelectionPages_HighlightResources(string url)
    {
        RenderNavMenu(url);
        var cut = Render<DesktopNavMenu>();

        // The pages of a selection have their own entries in the top navigation, so the app navigation has no entries for them.
        Assert.AreEqual("desktop-nav-resources", cut.Find("a[aria-current='page']").Id);
    }

    [TestMethod]
    public void Resources_KeepsTheCurrentSelection()
    {
        string[] selection = ["api", "worker"];
        RenderNavMenu(DashboardUrls.AddResourceSelection(DashboardUrls.ConsoleLogsUrl(), selection));
        var cut = Render<DesktopNavMenu>();

        Assert.AreEqual(DashboardUrls.AddResourceSelection(DashboardUrls.ResourceOverviewUrl(), selection), cut.Find("#desktop-nav-resources").GetAttribute("href"));
    }

    [TestMethod]
    public void Resources_FromSelectedTelemetrySource_KeepsTheSelection()
    {
        RenderNavMenu(DashboardUrls.StructuredLogsUrl("telemetry-source"));
        var cut = Render<DesktopNavMenu>();

        Assert.AreEqual(DashboardUrls.ResourceOverviewUrl("telemetry-source"), cut.Find("#desktop-nav-resources").GetAttribute("href"));
    }

    private void RenderNavMenu(string url)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        Render<FluentTooltipProvider>();
    }
}
