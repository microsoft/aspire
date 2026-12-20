// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
[UseCulture("en-US")]
public class ResourcesLayoutHomeTests : DashboardTestContext
{
    // A tab's content is a page scoped by the resource list beside it, not a pane over the table, so no page has a
    // close button. The table is the home page, reached from the application name or by expanding the list. Escape,
    // which used to press the close button, still leads there from every page (see ResourcesLayout.razor.js).
    [TestMethod]
    [DataRow("/resources")]
    [DataRow("/resources/api")]
    [DataRow("/resources/api?terminal=true")]
    [DataRow("/resources?resource=api&resource=cache")]
    [DataRow("/terminals/resource/api")]
    [DataRow("/consolelogs")]
    [DataRow("/consolelogs/resource/api")]
    [DataRow("/structuredlogs/resource/api?logLevel=Error")]
    [DataRow("/traces?type=server")]
    [DataRow("/traces/detail/missing?resource=api&type=server&filters=example&spanId=span")]
    [DataRow("/metrics/resource/api/meter/Test/instrument/Requests?duration=30")]
    public void Pages_HaveNoCloseButtonAndEscapeGoesHome(string url)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        Assert.IsEmpty(cut.FindAll(".resource-header-controls .detail-page-close"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreEqual("true", cut.Find(".resources-layout").GetAttribute("data-escape-home"));
    }

    // Escape goes home only where there's a table to go to and it isn't already showing or loading. On a narrow layout
    // the list is a drawer that Escape closes, and without the resource service "/" redirects to the telemetry overview.
    [TestMethod]
    [DataRow("home")]
    [DataRow("narrow")]
    [DataRow("no-resource-service")]
    [DataRow("home-loading")]
    public async Task EscapeHome_IsOffWhereItWouldNotReachTheTable(string scenario)
    {
        var viewport = new ViewportInformation(IsDesktop: scenario != "narrow", IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, scenario == "no-resource-service"
            ? new TestDashboardClient(isEnabled: false)
            : new TestDashboardClient(isEnabled: true,
                initialResources: [ModelTestHelpers.CreateResource("api")],
                resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(scenario switch
        {
            "home" => "/",
            "no-resource-service" => "/resources",
            _ => "/resources/api"
        });
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        if (scenario == "home-loading")
        {
            Assert.AreEqual("true", cut.Find(".resources-layout").GetAttribute("data-escape-home"));
            // What the brand does before it navigates home (see MainLayout.GoToAllResourcesAsync).
            await cut.InvokeAsync(cut.Instance.OnHomeNavigationStarting);
        }

        Assert.IsNull(cut.Find(".resources-layout").GetAttribute("data-escape-home"));
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/?unrelated=value")]
    public void Home_ShowsTheResourceListAsTheFullPageTable(string url)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsTrue(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreSequenceEqual(["api", "cache"], cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        // The table isn't one of the tabs, so none is shown selected.
        Assert.IsEmpty(header.FindAll(".resources-tab-header [aria-current]"));
        // Home has its own URL. It doesn't redirect to the overview.
        Assert.AreEqual(url.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Home_DoesNotRestoreTheRememberedSelection(bool isDesktop)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var sessionStorage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.LastSelectedResources ? (true, new List<string> { "api" }) : (false, null)
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<ISessionStorage>(sessionStorage));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // The overview restores the last selection when it's entered without one. Home lists every resource and has
        // no selection of its own, so it stays where it is.
        Assert.AreEqual(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreEqual(isDesktop, cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        // A narrow layout has no room for the table, so home opens the list as its drawer.
        Assert.AreEqual(!isDesktop, cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
    }

    // Resizing across the breakpoint keeps the user on "/": the table becomes the open drawer and back again.
    [TestMethod]
    public void Home_SwitchesBetweenTableAndOpenDrawerWhenTheViewportChanges()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var narrow = desktop with { IsDesktop = false };
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<CascadingValue<ViewportInformation>>(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindComponent<ResourcesLayout>().Instance.IsLoaded));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.AreEqual(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsFalse(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.AreSequenceEqual(["api", "cache"], cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")));
        // On home the drawer is the page, so there's nothing beneath it to close to.
        Assert.IsEmpty(cut.FindAll($"[aria-label='{Resources.Layout.ResourcePaneClose}']"));

        cut.Render(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.AreEqual(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    // A narrow layout has no tab strip: home and the views are listed in the main navigation menu. Home is current
    // while the drawer shows the resource list. Overview opens the overview of all resources, and Home goes back.
    [TestMethod]
    public async Task NarrowHome_NavMenuSelectsHomeAndOverviewOpensTheOverview()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var narrow = desktop with { IsDesktop = false };
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<CascadingValue<ViewportInformation>>(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        var layout = cut.FindComponent<ResourcesLayout>();
        cut.WaitForAssertion(() => Assert.IsTrue(layout.Instance.IsLoaded));

        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.IsEmpty(cut.FindAll(".resources-tab-header"));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.AreEqual("true", cut.Find(".resources-layout").GetAttribute("data-list-home"));
        Assert.AreSequenceEqual(
            [Resources.Layout.ResourceTabHome, Resources.Layout.ResourceTabOverview, Resources.Layout.NavMenuConsoleLogsTab,
                Resources.StructuredLogs.StructuredLogsHeader, Resources.Layout.NavMenuTracesTab, Resources.Layout.NavMenuMetricsTab],
            layout.Instance.GetMobileNavMenuEntries().Select(e => e.Text));
        Assert.AreSequenceEqual([Resources.Layout.ResourceTabHome], GetActiveEntries());
        Assert.AreEqual(ResourceTab.Overview, layout.Instance.CurrentTab);

        // Choosing the current tab opens its content.
        await cut.InvokeAsync(GetEntry(Resources.Layout.ResourceTabOverview).OnClick);
        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.AreEqual("resources", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsNull(cut.Find(".resources-layout").GetAttribute("data-list-home"));
        Assert.AreSequenceEqual([Resources.Layout.ResourceTabOverview], GetActiveEntries());

        await cut.InvokeAsync(GetEntry(Resources.Layout.ResourceTabHome).OnClick);
        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.AreEqual(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.AreSequenceEqual([Resources.Layout.ResourceTabHome], GetActiveEntries());

        MobileNavMenuEntry GetEntry(string text) => layout.Instance.GetMobileNavMenuEntries().Single(e => e.Text == text);
        IEnumerable<string> GetActiveEntries() => layout.Instance.GetMobileNavMenuEntries().Where(e => e.IsActive).Select(e => e.Text);
    }

    [TestMethod]
    public void Home_HasNoListControls()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // The table isn't a list beside a page, so there's nothing to hide or dock. It's left by choosing a row,
        // "All resources" or a tab, and reached from the brand in the header.
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsEmpty(cut.FindAll(".resource-pane-toggle-button"));
        Assert.AreSequenceEqual(["resourcePaneFilterButton", "resourcePaneGroupingButton"],
            cut.FindAll(".resource-pane-head fluent-button").Select(button => button.Id));
    }

    [TestMethod]
    [DataRow("/resources")]
    [DataRow("/resources/api")]
    [DataRow("/traces/resource/api?type=server")]
    public void DockedList_IsHiddenFromThePageTitleRow(string url)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // The one control for the docked list's width is the toggle beside the page title. The list's head only
        // filters and groups.
        Assert.IsNotNull(Assert.ContainsSingle(cut.FindAll(".resource-pane-toggle-button")).Closest(".resource-header-row"));
        Assert.AreSequenceEqual(["resourcePaneFilterButton", "resourcePaneGroupingButton"],
            cut.FindAll(".resource-pane-head fluent-button").Select(button => button.Id));
    }

    [TestMethod]
    public async Task Home_SelectingARowOpensItsOverviewBesideTheDockedList()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        cut.Find(".resource-row[data-resource-name='cache'] .resource-row-link").Click();
        cut.Render();
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(navigation.Uri));

        Assert.AreEqual("resources/cache", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [TestMethod]
    public async Task Home_AllResourcesRowOpensTheOverviewOfAllResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsTrue(cut.Find(".resource-content").HasAttribute("inert"));

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync();
        cut.Render();

        Assert.AreEqual("resources", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [TestMethod]
    public async Task CurrentTab_ChosenWhileHomeIsLoadingOpensForAllResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // What the brand does before it navigates home (see MainLayout.GoToAllResourcesAsync).
        await cut.InvokeAsync(cut.Instance.OnHomeNavigationStarting);
        Assert.AreEqual("true", cut.Find(".resources-layout").GetAttribute("data-home-pending"));
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("resources/api", navigation.ToBaseRelativePath(navigation.Uri));

        navigation.NavigateTo("/");
        cut.Render();

        // The overview opens for home's selection, every resource, rather than the table staying open.
        cut.WaitForAssertion(() => Assert.AreEqual("resources", navigation.ToBaseRelativePath(navigation.Uri)));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsNull(cut.Find(".resources-layout").GetAttribute("data-home-pending"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TabMenu_ChoiceWhileHomeIsLoadingOpensForAllResources(bool homeLandsFirst)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // The overflow and compact menus are built for the selection they're opened with, here "api".
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var menu = header.FindComponents<AspireMenuButton>().First(button => button.Instance.ButtonClass == "resource-tabs-compact-button");
        var console = menu.Instance.ItemsProvider().Single(item => item.Id == "tab-Console-menu-item");

        // What the brand does before it navigates home (see MainLayout.GoToAllResourcesAsync).
        await cut.InvokeAsync(cut.Instance.OnHomeNavigationStarting);
        if (homeLandsFirst)
        {
            navigation.NavigateTo("/");
            cut.Render();
            await cut.InvokeAsync(console.OnClick!);
        }
        else
        {
            // Home is still loading: the choice waits for it, then opens for home's selection.
            await cut.InvokeAsync(console.OnClick!);
            Assert.AreEqual("resources/api", navigation.ToBaseRelativePath(navigation.Uri));
            navigation.NavigateTo("/");
            cut.Render();
        }

        cut.WaitForAssertion(() => Assert.AreEqual("consolelogs", navigation.ToBaseRelativePath(navigation.Uri)));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    [DataRow("row", true)]
    [DataRow("all", true)]
    [DataRow("navigation", true)]
    [DataRow("tab", true)]
    [DataRow("row", false)]
    [DataRow("all", false)]
    [DataRow("navigation", false)]
    [DataRow("tab", false)]
    public async Task Home_LeavingPreservesSidebarCollapsePreference(string exit, bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, collapsed);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.AreEqual(collapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));

        navigation.NavigateTo("/");
        cut.Render();
        // Home shows the full list regardless of the sidebar preference.
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));

        switch (exit)
        {
            case "row":
                cut.Find(".resource-row[data-resource-name='cache'] .resource-row-link").Click();
                break;
            case "all":
                await cut.Find(".resource-row-all .resource-row-link").ClickAsync();
                break;
            case "tab":
                await header.Find("#tab-Traces").ClickAsync(new MouseEventArgs());
                break;
            default:
                navigation.NavigateTo("/structuredlogs");
                break;
        }
        cut.Render();

        var saved = await storage.GetUnprotectedAsync<bool>(BrowserStorageKeys.ResourcePaneCollapsed);
        Assert.IsTrue(saved.Success);
        Assert.AreEqual(collapsed, saved.Value);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.AreEqual(collapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
    }

    [TestMethod]
    [DataRow("/resources")]
    [DataRow("/structuredlogs")]
    [DataRow("/traces?resource=api")]
    [DataRow("/traces/detail/missing")]
    public void Home_NavigatingToAPageOpensItsContent(string nextUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        navigation.NavigateTo(nextUrl);
        cut.Render();

        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        // Going back to home, for example with the browser's back button, shows the table again.
        navigation.NavigateTo("/");
        cut.Render();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [TestMethod]
    [DataRow("/resources", "/resources")]
    [DataRow("/resources/api", "/resources")]
    [DataRow("/consolelogs", "/consolelogs")]
    [DataRow("/structuredlogs", "/structuredlogs")]
    [DataRow("/traces", "/traces")]
    [DataRow("/traces/detail/missing", "/traces")]
    [DataRow("/Traces/Detail/missing", "/traces")]
    [DataRow("/metrics", "/metrics")]
    [DataRow("/metrics?meter=Test&duration=30", "/metrics")]
    [DataRow("/metrics?meter=Test&instrument=Requests&duration=30", "/metrics")]
    [DataRow("/metrics/resource/api/meter/Test", "/metrics")]
    [DataRow("/metrics/resource/api/meter/Test/instrument/Requests", "/metrics")]
    [DataRow("/traces?type=server", "/traces?type=server")]
    [DataRow("/structuredlogs?logLevel=Error", "/structuredlogs?logLevel=Error")]
    [DataRow("/metrics?duration=30", "/metrics?duration=30")]
    public async Task ResourceDropdown_OpensAndClosesDrawer(string url, string expectedDestination)
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // On a narrow layout the list is a drawer opened from the page title, so it has no docking toggle.
        Assert.IsEmpty(cut.FindAll(".resource-pane-toggle-button"));
        Assert.IsTrue(cut.Find(".resource-pane").HasAttribute("hidden"));
        await cut.Find(".resource-picker").ClickAsync();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsTrue(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.IsFalse(cut.Find(".resource-pane").HasAttribute("hidden"));

        await cut.Find($"[aria-label='{Resources.Layout.ResourcePaneClose}']").ClickAsync();
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreEqual(url.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));

        await cut.Find(".resource-picker").ClickAsync();
        await cut.Find(".resource-row-all .resource-row-link").ClickAsync();
        cut.Render();
        Assert.AreEqual(expectedDestination.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [TestMethod]
    public async Task ViewportChange_SwitchesBetweenListToggleAndResourceDropdown()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var mobile = desktop with { IsDesktop = false };
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<CascadingValue<ViewportInformation>>(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindComponent<ResourcesLayout>().Instance.IsLoaded));
        Assert.ContainsSingle(cut.FindAll(".resource-pane-toggle-button"));

        cut.Render(p => p.Add(v => v.Value, mobile).AddChildContent<ResourcesLayout>());
        Assert.IsEmpty(cut.FindAll(".resource-pane-toggle-button"));
        await cut.Find(".resource-picker").ClickAsync();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        cut.Render(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.ContainsSingle(cut.FindAll(".resource-pane-toggle-button"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [TestMethod]
    public void TraceLinks_CarrySelectionAndListFiltersToNewTabs()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/traces?resource=api&resource=cache&type=server&filters=example");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        navigation.NavigateTo(cut.Instance.GetTraceDetailUrl("trace", "span"));
        cut.Render();

        Assert.AreSequenceEqual(["api", "cache"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("/traces?resource=api&resource=cache&type=server&filters=example", cut.Instance.DetailParentUrl);
    }

    [TestMethod]
    public async Task TraceActionsViewDetails_CarriesSelectionAndListFilters()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/traces?resource=api&resource=cache&type=server&filters=example");
        var layout = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        layout.WaitForAssertion(() => Assert.IsTrue(layout.Instance.IsLoaded));

        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var summary = new TraceSummary
        {
            TraceId = "trace",
            LastUpdatedTimestampTicks = 0,
            FullName = "api: GET /",
            StartTime = DateTime.UnixEpoch,
            Duration = TimeSpan.Zero,
            RootResource = new OtlpResource("api", "instance", uninstrumentedPeer: false, context),
            Resources = [],
            HasError = false,
            HasGenAI = false
        };
        var actions = Render<TraceActions>(p => p
            .Add(a => a.Summary, summary)
            .AddCascadingValue(layout.Instance));

        var viewDetails = Assert.ContainsSingle(item => item.Text == Resources.ControlsStrings.ActionViewDetailsText,
            actions.FindComponent<AspireMenuButton>().Instance.ItemsProvider());
        await actions.InvokeAsync(viewDetails.OnClick!);

        Assert.AreEqual(navigation.ToAbsoluteUri(layout.Instance.GetTraceDetailUrl("trace")).AbsoluteUri, navigation.Uri);
        Assert.AreEqual("traces/detail/trace?resource=api&resource=cache&type=server&filters=example", navigation.ToBaseRelativePath(navigation.Uri));
    }
}
