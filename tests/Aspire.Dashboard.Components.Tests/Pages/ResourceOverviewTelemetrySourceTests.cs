// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Controls.Overview;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public class ResourceOverviewTelemetrySourceTests : DashboardTestContext
{
    private static readonly ViewportInformation s_viewport = new(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TelemetrySource_ShowsResourceAttributesAndTelemetry(bool hasAppHost)
    {
        Setup(hasAppHost);
        // The source reported different attributes over time, so both environments are listed.
        await AddLogAsync("browser", [new("deployment.environment", "dev"), new("telemetry.sdk.language", "js")]);
        await AddLogAsync("browser", [new("deployment.environment", "prod"), new("telemetry.sdk.language", "js")]);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("browser"));

        var cut = RenderOverview("browser");

        cut.WaitForAssertion(() =>
        {
            var overview = cut.FindComponent<TelemetrySourceOverview>();
            Assert.AreEqual("browser", overview.Instance.Name);
            var status = overview.FindComponent<OverviewStatusCard>();
            var statusCells = status.FindAll(".overview-status-grid td.nameColumn");
            Assert.AreSequenceEqual(
                [("Display name", "browser"), ("Type", "Telemetry source")],
                statusCells.Select(cell => (cell.TextContent.Trim(), cell.NextElementSibling!.TextContent.Trim())));
            Assert.ContainsSingle(statusCells[0].NextElementSibling!.QuerySelectorAll("svg.resource-icon"));
            Assert.IsEmpty(status.FindAll(".overview-status-actions"));
            Assert.AreSequenceEqual(
                [("deployment.environment", "dev"), ("deployment.environment", "prod"), ("service.instance.id", "TestId"), ("service.name", "browser"), ("telemetry.sdk.language", "js")],
                overview.FindComponent<PropertyGrid<TelemetryPropertyViewModel>>().Instance.Items!.Select(item => (item.Name, item.Value)));
            Assert.AreSequenceEqual(
                ["2", "0", "0"],
                overview.FindAll("[aria-labelledby='overview-logs-title'] .overview-stat-value").Select(stat => stat.TextContent));
        });

        // Like a parameter, a telemetry source has no console logs. The Console logs tab is still shown.
        Assert.IsEmpty(cut.FindAll("[aria-labelledby='overview-console-title']"));
        Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Overview));
        Assert.IsFalse(cut.Instance.IsTabAvailable(ResourceTab.Console));
        Assert.IsFalse(cut.Find(".resource-row-kind-telemetry").ClassList.Contains("resource-row-unavailable"));
        if (hasAppHost)
        {
            Assert.AreSequenceEqual(
                ["Resources", "Telemetry sources", "Parameters"],
                cut.FindAll(".resource-pane-section-header .resource-tag-name").Select(s => s.TextContent.Trim()));
        }
    }

    [TestMethod]
    [DataRow(0, "No telemetry", "state-warning")]
    [DataRow(2, "2 telemetry sources", "state-success")]
    public async Task Standalone_SummaryHeaderCountsTelemetrySourcesAndHasNoGraph(int sourceCount, string expectedHeadline, string expectedState)
    {
        Setup(hasAppHost: false);
        // A graph chosen for the app's resources doesn't apply to telemetry sources.
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GroupOverview ? (true, nameof(GroupOverview.Graph)) : (false, null);
        foreach (var name in new[] { "api", "browser" }.Take(sourceCount))
        {
            await AddLogAsync(name, []);
        }
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());

        var cut = RenderOverview(resourceName: null);

        cut.WaitForAssertion(() => Assert.AreEqual(expectedHeadline, cut.Find(".home-telemetry-sources .home-hero-headline").TextContent));
        var header = cut.Find(".home-telemetry-sources");
        Assert.Contains(expectedState, header.ClassList);
        Assert.StartsWith("Started ", header.QuerySelector(".home-hero-sub")!.TextContent);
        Assert.IsEmpty(header.QuerySelectorAll(".home-health-bar, .home-legend"));
        // Until the dashboard receives telemetry, the header explains how to send it, like the empty telemetry pages.
        string[] expectedHelpButtons = sourceCount == 0 ? ["Add telemetry"] : [];
        Assert.AreSequenceEqual(expectedHelpButtons, header.QuerySelectorAll(".telemetry-help-message .telemetry-help-button").Select(button => button.TextContent.Trim()));
        Assert.ContainsSingle(cut.FindAll(".home-activity"));
        Assert.IsEmpty(cut.FindAll(".home.graph-view"));
        Assert.IsEmpty(cut.FindComponents<IconToggleGroup<GroupOverview>>());
        Assert.AreEqual(GroupOverview.Graph, Services.GetRequiredService<DashboardViewPreferences>().GroupOverview);
    }

    [TestMethod]
    public async Task Standalone_SummaryHeaderAfterClearingTelemetryShowsNoSources()
    {
        Setup(hasAppHost: false);
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddLogAsync("browser", []);
        var resourceKey = new ResourceKey("browser", "TestId");
        await repository.ClearSelectedSignalsAsync(new() { [resourceKey.GetCompositeName()] = [AspireDataType.Resource] });
        Assert.IsTrue(repository.HasReceivedTelemetry);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());

        var cut = RenderOverview(resourceName: null);

        cut.WaitForAssertion(() =>
        {
            var header = cut.Find(".home-telemetry-sources");
            Assert.AreEqual("No telemetry", header.QuerySelector(".home-hero-headline")!.TextContent);
            Assert.Contains("state-warning", header.ClassList);
            Assert.IsEmpty(header.QuerySelectorAll(".telemetry-help-message"));
        });
    }

    // With an app host, the overview without a selection summarizes the app's resources, even when telemetry sources
    // are also sending telemetry.
    [TestMethod]
    public async Task AppHost_AllResourcesSummaryIsTheResourceSummary()
    {
        Setup(hasAppHost: true);
        await AddLogAsync("browser", []);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());

        var cut = RenderOverview(resourceName: null);

        cut.WaitForAssertion(() => Assert.AreEqual("No resources need attention", cut.Find(".home-hero-headline").TextContent));
        Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Console));
        Assert.IsEmpty(cut.FindAll(".home-telemetry-sources"));
        Assert.ContainsSingle(cut.FindComponents<IconToggleGroup<GroupOverview>>());
    }

    [TestMethod]
    public async Task AppHost_ParameterAndTelemetrySourceSelectionShowsSummary()
    {
        Setup(hasAppHost: true);
        await AddLogAsync("browser", []);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources?resource=api-key&resource=browser");

        var cut = RenderOverview(resourceName: null);

        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<ApplicationSummary>()));
        Assert.IsEmpty(cut.FindComponents<MissingParametersPanel>());
    }

    // With an app host, selecting only telemetry sources summarizes them, even when the graph is chosen for the app's
    // resources. A selection that includes an app model resource keeps the resource summary and its layout choice.
    [TestMethod]
    [DataRow("/resources?resource=browser&resource=worker", true)]
    [DataRow("/resources?resource=api-TestId&resource=browser", false)]
    public async Task AppHost_TelemetryOnlySelectionShowsTelemetrySourceSummary(string url, bool expectTelemetrySummary)
    {
        Setup(hasAppHost: true);
        JSInterop.SetupModule("/js/app-resourcegraph.js").Mode = JSRuntimeMode.Loose;
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GroupOverview ? (true, nameof(GroupOverview.Graph)) : (false, null);
        await AddLogAsync("browser", []);
        await AddLogAsync("worker", []);
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);

        var cut = RenderOverview(resourceName: null);

        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<ApplicationSummary>()));
        if (expectTelemetrySummary)
        {
            cut.WaitForAssertion(() => Assert.AreEqual("2 telemetry sources", cut.Find(".home-telemetry-sources .home-hero-headline").TextContent));
            Assert.IsEmpty(cut.FindAll(".home.graph-view"));
            Assert.IsEmpty(cut.FindComponents<IconToggleGroup<GroupOverview>>());
        }
        else
        {
            cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".home.graph-view")));
            Assert.IsEmpty(cut.FindAll(".home-telemetry-sources"));
            Assert.ContainsSingle(cut.FindComponents<IconToggleGroup<GroupOverview>>());
        }
    }

    [TestMethod]
    public async Task TelemetrySource_MetricsCardLoadsSavedPins()
    {
        Setup(hasAppHost: false);
        var storage = Services.GetRequiredService<ILocalStorage>();
        var applicationName = Services.GetRequiredService<IOptions<DashboardOptions>>().Value.GetApplicationNameOrDefault();
        await storage.SetAsync(BrowserStorageKeys.MetricPinsKey(applicationName), new List<MetricPin> { new("browser", "test-meter", "requests") });
        await Services.GetRequiredService<SqliteTelemetryRepository>().AddMetricsAsync(new AddContext(),
        [
            new ResourceMetrics
            {
                Resource = TelemetryTestHelpers.CreateResource("browser"),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = TelemetryTestHelpers.CreateScope("test-meter"),
                        Metrics = { TelemetryTestHelpers.CreateSumMetric("requests", DateTime.UtcNow, value: 1) }
                    }
                }
            }
        ]);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("browser"));

        var cut = RenderOverview("browser");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["requests"],
            cut.FindAll("[aria-labelledby='overview-metrics-title'] .overview-metric-name").Select(name => name.TextContent)));
    }

    // A source without a service.instance.id is named by its service name, which selects every instance of the service,
    // so the overview summarizes them rather than showing the other instances' telemetry under that source.
    [TestMethod]
    public async Task TelemetrySource_WithoutInstanceIdAndReplicaShowsSummary()
    {
        Setup(hasAppHost: false);
        await AddLogAsync(new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } } } });
        await AddLogAsync("api", [], instanceId: "replica");
        await AddLogAsync("api", [], instanceId: "replica");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));

        var cut = RenderOverview("api");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            [new ResourceKey("api", null), new ResourceKey("api", "replica")],
            cut.FindComponent<ApplicationSummary>().Instance.TelemetryResourceKeys!.Order()));
        Assert.IsEmpty(cut.FindComponents<TelemetrySourceOverview>());

        await DisposeComponentsAsync();
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api-replica"));
        cut = RenderOverview("api-replica");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["2", "0", "0"],
            cut.FindComponent<TelemetrySourceOverview>().FindAll("[aria-labelledby='overview-logs-title'] .overview-stat-value").Select(stat => stat.TextContent)));
    }

    private void Setup(bool hasAppHost)
    {
        ResourceSetupHelpers.SetupResourceOverview(this, s_viewport, hasAppHost
            ? new TestDashboardClient(isEnabled: true,
                initialResources: [ModelTestHelpers.CreateResource("api-TestId"), ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter)],
                resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
                consoleLogsChannelProvider: _ => Channel.CreateUnbounded<IReadOnlyList<ResourceLogLine>>())
            : new TestDashboardClient(isEnabled: false));
    }

    private IRenderedComponent<ResourcesLayout> RenderOverview(string? resourceName) =>
        Render<ResourcesLayout>(p => p.AddCascadingValue(s_viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Overview>(0);
            builder.AddAttribute(1, nameof(Overview.ResourceName), resourceName);
            builder.CloseComponent();
        }));

    private Task AddLogAsync(string name, KeyValuePair<string, string>[] attributes, string? instanceId = null) =>
        AddLogAsync(TelemetryTestHelpers.CreateResource(name, instanceId, attributes));

    private Task AddLogAsync(Resource resource) =>
        Services.GetRequiredService<SqliteTelemetryRepository>().AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = resource,
                ScopeLogs = { new ScopeLogs { Scope = TelemetryTestHelpers.CreateScope(), LogRecords = { TelemetryTestHelpers.CreateLogRecord() } } }
            }
        ]);
}
