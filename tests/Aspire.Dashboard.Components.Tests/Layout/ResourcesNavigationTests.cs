// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using NavSection = Aspire.Dashboard.Components.Layout.DesktopNavMenu.NavSection;
using ResourceTab = Aspire.Dashboard.Components.Layout.ResourceTab;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
public class ResourcesNavigationTests
{
    [TestMethod]
    [DataRow("", nameof(NavSection.Resources))]
    [DataRow("?resource=frontend", nameof(NavSection.Resources))]
    [DataRow("resources", nameof(NavSection.Resources))]
    [DataRow("resources/frontend", nameof(NavSection.Resources))]
    [DataRow("consolelogs/resource/frontend", nameof(NavSection.Resources))]
    [DataRow("consolelogs", nameof(NavSection.Resources))]
    [DataRow("consolelogs?pane=resources#logs", nameof(NavSection.Resources))]
    [DataRow("consolelogs?resource=api&resource=worker", nameof(NavSection.Resources))]
    [DataRow("consolelogs?pane=telemetry", nameof(NavSection.Resources))]
    [DataRow("structuredlogs?logLevel=error", nameof(NavSection.Resources))]
    [DataRow("traces/detail/abc", nameof(NavSection.Resources))]
    [DataRow("metrics/resource/frontend", nameof(NavSection.Resources))]
    [DataRow("parameters", nameof(NavSection.Parameters))]
    [DataRow("graph#node", nameof(NavSection.Graph))]
    [DataRow("terminals", nameof(NavSection.Terminals))]
    [DataRow("terminals/resource/shell", nameof(NavSection.Resources))]
    [DataRow("extensions", nameof(NavSection.Extensions))]
    [DataRow("login", nameof(NavSection.None))]
    public void GetSection_WithResourceService(string path, string expectedSection)
    {
        Assert.AreEqual(Enum.Parse<NavSection>(expectedSection), DesktopNavMenu.GetSection(path, hasResourceService: true));
    }

    [TestMethod]
    [DataRow("", nameof(NavSection.Telemetry))]
    [DataRow("resources", nameof(NavSection.Telemetry))]
    [DataRow("resources/frontend", nameof(NavSection.Telemetry))]
    [DataRow("terminals", nameof(NavSection.None))]
    [DataRow("structuredlogs", nameof(NavSection.Telemetry))]
    [DataRow("traces/detail/abc", nameof(NavSection.Telemetry))]
    [DataRow("metrics?meter=m", nameof(NavSection.Telemetry))]
    public void GetSection_WithoutResourceService(string path, string expectedSection)
    {
        Assert.AreEqual(Enum.Parse<NavSection>(expectedSection), DesktopNavMenu.GetSection(path, hasResourceService: false));
    }

    [TestMethod]
    [DataRow("resources?pane=tags", ResourcePaneMode.Tags)]
    [DataRow("resources?pane=TAGS", ResourcePaneMode.Tags)]
    [DataRow("structuredlogs?pane=telemetry", null)]
    [DataRow("resources?resource=api&pane=resources", ResourcePaneMode.Resources)]
    [DataRow("consolelogs/resource/api?pane=tags#end", ResourcePaneMode.Tags)]
    [DataRow("resources", null)]
    [DataRow("resources?resource=api", null)]
    [DataRow("resources?pane=unknown", null)]
    public void ParsePaneMode_ReturnsModeFromQuery(string path, ResourcePaneMode? expectedMode)
    {
        Assert.AreEqual(expectedMode, ResourcesLayout.ParsePaneMode(path));
    }

    [TestMethod]
    [DataRow("resources", nameof(ResourceTab.Overview), null, false)]
    [DataRow("resources/frontend", nameof(ResourceTab.Overview), "frontend", false)]
    [DataRow("resources/my%20app?x=1", nameof(ResourceTab.Overview), "my app", false)]
    [DataRow("resources/shell?terminal=true", nameof(ResourceTab.Overview), "shell", false)]
    [DataRow("consolelogs", nameof(ResourceTab.Console), null, false)]
    [DataRow("consolelogs/resource/frontend", nameof(ResourceTab.Console), "frontend", false)]
    [DataRow("terminals", nameof(ResourceTab.Terminal), null, false)]
    [DataRow("terminals/resource/shell%20%231", nameof(ResourceTab.Terminal), "shell #1", false)]
    [DataRow("structuredlogs/resource/api?logLevel=error", nameof(ResourceTab.StructuredLogs), "api", false)]
    [DataRow("traces", nameof(ResourceTab.Traces), null, false)]
    [DataRow("traces/resource/api", nameof(ResourceTab.Traces), "api", false)]
    [DataRow("traces/detail/abc123", nameof(ResourceTab.Traces), null, true)]
    [DataRow("metrics/resource/api", nameof(ResourceTab.Metrics), "api", false)]
    public void ParseLocation_ReturnsTabAndResource(string path, string expectedTab, string? expectedResourceName, bool expectedKeepSelection)
    {
        var location = ResourcesLayout.ParseLocation(path);

        Assert.AreEqual(Enum.Parse<ResourceTab>(expectedTab), location.Tab);
        Assert.AreEqual(expectedResourceName, location.RouteResourceName);
        Assert.AreSequenceEqual(expectedResourceName is null ? [] : [expectedResourceName], location.SelectedResourceNames);
        Assert.AreEqual(expectedKeepSelection, location.KeepSelection);
    }

    [TestMethod]
    [DataRow("resources?resource=api&resource=worker", nameof(ResourceTab.Overview), null, new[] { "api", "worker" })]
    [DataRow("consolelogs?resource=api&resource=worker&resource=api", nameof(ResourceTab.Console), null, new[] { "api", "worker" })]
    [DataRow("structuredlogs?logLevel=error&resource=api&resource=my%20app", nameof(ResourceTab.StructuredLogs), null, new[] { "api", "my app" })]
    [DataRow("metrics/resource/worker?resource=api&resource=worker#chart", nameof(ResourceTab.Metrics), "worker", new[] { "api", "worker" })]
    [DataRow("resources/api?resource=", nameof(ResourceTab.Overview), "api", new[] { "api" })]
    public void ParseLocation_ReturnsSelectedResourcesFromQuery(string path, string expectedTab, string? expectedRouteResourceName, string[] expectedSelection)
    {
        var location = ResourcesLayout.ParseLocation(path);

        Assert.AreEqual(Enum.Parse<ResourceTab>(expectedTab), location.Tab);
        Assert.AreEqual(expectedRouteResourceName, location.RouteResourceName);
        Assert.AreSequenceEqual(expectedSelection, location.SelectedResourceNames);
        Assert.IsFalse(location.KeepSelection);
    }

    [TestMethod]
    [DataRow(nameof(ResourceTab.Overview), "api", "/resources/api")]
    [DataRow(nameof(ResourceTab.Overview), null, "/resources")]
    [DataRow(nameof(ResourceTab.Console), "api", "/consolelogs/resource/api")]
    [DataRow(nameof(ResourceTab.Console), null, "/consolelogs")]
    [DataRow(nameof(ResourceTab.Terminal), "shell #1", "/terminals/resource/shell%20%231")]
    [DataRow(nameof(ResourceTab.Terminal), null, "/terminals")]
    [DataRow(nameof(ResourceTab.StructuredLogs), "api", "/structuredlogs/resource/api")]
    [DataRow(nameof(ResourceTab.Traces), null, "/traces")]
    [DataRow(nameof(ResourceTab.Metrics), "api", "/metrics/resource/api")]
    [DataRow(nameof(ResourceTab.Metrics), null, "/metrics")]
    public void GetTabUrl_ReturnsTabUrl(string tab, string? resourceName, string expectedUrl)
    {
        Assert.AreEqual(expectedUrl, ResourcesLayout.GetTabUrl(Enum.Parse<ResourceTab>(tab), resourceName is null ? [] : [resourceName]));
    }

    [TestMethod]
    [DataRow(nameof(ResourceTab.Overview), null, "/resources?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.Console), null, "/consolelogs?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.StructuredLogs), null, "/structuredlogs?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.Traces), "api", "/traces?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.Metrics), "worker", "/metrics/resource/worker?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.Metrics), "other", "/metrics?resource=api&resource=worker")]
    [DataRow(nameof(ResourceTab.Metrics), null, "/metrics?resource=api&resource=worker")]
    public void GetTabUrl_WithSeveralResources_AddsSelectionToQuery(string tab, string? activeResourceName, string expectedUrl)
    {
        Assert.AreEqual(expectedUrl, ResourcesLayout.GetTabUrl(Enum.Parse<ResourceTab>(tab), ["api", "worker"], activeResourceName));
    }

    [TestMethod]
    [DataRow(null, "Graph", "/graph")]
    [DataRow("api", "graph", "/graph")]
    [DataRow(null, "Parameters", "/resources")]
    [DataRow("api", null, "/resources/api")]
    [DataRow("api", "Table", "/resources/api")]
    [DataRow(null, null, null)]
    [DataRow("", "Table", null)]
    public void TryGetLegacyRedirectUrl_MapsLegacyResourcesQuery(string? resourceName, string? viewKind, string? expectedUrl)
    {
        Assert.AreEqual(expectedUrl, Home.TryGetLegacyRedirectUrl(resourceName, viewKind));
    }

    [TestMethod]
    public void HeaderSectionUrls_MatchSections()
    {
        Assert.AreEqual(NavSection.Resources, DesktopNavMenu.GetSection(DashboardUrls.HomeUrl().TrimStart('/'), hasResourceService: true));
        Assert.AreEqual(NavSection.Resources, DesktopNavMenu.GetSection(DashboardUrls.ResourceOverviewUrl().TrimStart('/'), hasResourceService: true));
        Assert.AreEqual(NavSection.Parameters, DesktopNavMenu.GetSection(DashboardUrls.ParametersUrl().TrimStart('/'), hasResourceService: true));
        Assert.AreEqual(NavSection.Graph, DesktopNavMenu.GetSection(DashboardUrls.GraphUrl().TrimStart('/'), hasResourceService: true));
    }
}
