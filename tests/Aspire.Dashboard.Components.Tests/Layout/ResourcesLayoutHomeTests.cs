// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Logs.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Layout;

[UseCulture("en-US")]
public class ResourcesLayoutHomeTests : DashboardTestContext
{
    [Fact]
    public async Task Overview_StatusCountsFilterThePaneAndToggleOff()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Waiting),
                ModelTestHelpers.CreateResource("broken", state: KnownResourceState.FailedToStart),
                ModelTestHelpers.CreateResource("job", state: KnownResourceState.Finished),
                ModelTestHelpers.CreateResource("migrator", state: KnownResourceState.Exited),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.NotStarted),
                ModelTestHelpers.CreateResource("mystery", state: KnownResourceState.Unknown),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.Running)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var cut = RenderOverview(viewport);

        string[] Rows() => cut.FindAll(".resource-pane [data-resource-name]").Select(row => row.GetAttribute("data-resource-name")!).Order().ToArray();

        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll(".home-legend-item").Count));
        var allRows = Rows();
        Assert.Equal(8, allRows.Length);

        async Task FilterAsync(string label, params string[] expected)
        {
            await cut.InvokeAsync(() =>
            {
                var button = cut.FindAll(".home-legend button").Single(button => button.TextContent.Contains(label, StringComparison.Ordinal));
                Assert.Equal($"Filter resources by status, {expected.Length} {label}", button.GetAttribute("aria-label"));
                button.Click();
            });
            cut.WaitForAssertion(() => Assert.Equal(expected, Rows()));
            Assert.Contains(label, cut.Find(".home-legend button[aria-pressed=true]").TextContent);
        }

        await FilterAsync("Running", "api");
        await FilterAsync("Pending", "cache");
        await FilterAsync("Need attention", "broken");
        await FilterAsync("Finished", "job", "migrator");
        await FilterAsync("Unknown", "mystery");
        await FilterAsync("Not started", "worker");
        await cut.InvokeAsync(() => cut.Find(".home-legend button[aria-pressed=true]").Click());
        cut.WaitForAssertion(() => Assert.Equal(allRows, Rows()));
        Assert.Empty(cut.FindAll(".home-legend button[aria-pressed=true]"));

        await FilterAsync("Finished", "job", "migrator");
        await cut.InvokeAsync(() => cut.Find("#resourcePaneFilterButton").Click());
        await cut.InvokeAsync(() => cut.Find(".filter-popover-reset").Click());
        cut.WaitForAssertion(() => Assert.Equal(allRows, Rows()));
        Assert.Empty(cut.FindAll(".home-legend button[aria-pressed=true]"));
    }

    [Fact]
    public async Task Overview_AttentionFilterOnlyMatchesUnambiguousErrors()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api-a-1", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker-1", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));

        // Both API sources have the composite name "api-a-1". Only the worker's error can be attributed.
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new(), [ErrorLogs("api-a", "1"), ErrorLogs("api", "a-1"), ErrorLogs("worker", "1")]);
        var cut = RenderOverview(viewport);

        cut.WaitForAssertion(() => Assert.Equal("1 of 2 resources need attention", cut.Find(".home-hero-headline").TextContent));
        await cut.InvokeAsync(() => cut.Find("button[aria-label='Filter resources by status, 1 Need attention']").Click());
        cut.WaitForAssertion(() => Assert.Equal("worker-1", Assert.Single(cut.FindAll(".resource-pane [data-resource-name]")).GetAttribute("data-resource-name")));

        // The last matching count disappears when the error is read. The pane must still offer a way out.
        repository.MarkViewedErrorLogs(new ResourceKey("worker", "1"));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("All 2 resources are running", cut.Find(".home-hero-headline").TextContent);
            Assert.Empty(cut.FindAll(".resource-pane [data-resource-name]"));
        });
        await cut.InvokeAsync(() => cut.Find("button[aria-label='Clear status filter, Need attention']").Click());
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".resource-row-kind-resource").Count));

        static ResourceLogs ErrorLogs(string name, string instanceId) => new()
        {
            Resource = CreateResource(name, instanceId),
            ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(severity: SeverityNumber.Error) } } }
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overview_StatusFilterExcludesTelemetryOnlySourcesFromModifierSelection(bool useCommand)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api-1", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker-1", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new(), [Logs("api"), Logs("worker"), Logs("browser")]);
        var cut = RenderOverview(viewport);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api-1", "worker-1"], ResourceRows());
            Assert.Single(cut.FindAll(".resource-pane .resource-row-kind-telemetry"));
            Assert.Empty(cut.Instance.SelectedResourceNames);
            Assert.Equal(["api", "browser", "worker"], TelemetryNames());
        });

        await cut.InvokeAsync(() => cut.Find("button[aria-label='Filter resources by status, 2 Running']").ClickAsync());
        Assert.Equal(["api-1", "worker-1"], ResourceRows());
        Assert.Empty(cut.FindAll(".resource-pane .resource-row-kind-telemetry"));
        Assert.Equal(["api", "browser", "worker"], TelemetryNames());
        Assert.Equal(["api", "browser", "worker"], cut.Instance.GetSelectionPinResourceNames(null).Order());

        await RenderAfterNavigationAsync(cut, () => cut.InvokeAsync(() => cut.Find(".resource-pane [data-resource-name='api-1'] .resource-row-link")
            .ClickAsync(new MouseEventArgs { CtrlKey = !useCommand, MetaKey = useCommand })));

        Assert.Equal(["worker-1"], cut.Instance.SelectedResourceNames);
        Assert.Equal(["worker"], TelemetryNames());

        IEnumerable<string?> ResourceRows() => cut.FindAll(".resource-pane [data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).Order();
        IEnumerable<string> TelemetryNames() => cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Overview_StatusFilterModifierDeselectsLastAppResourceFromAll(bool useCommand, bool clickGroup)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api-1", state: KnownResourceState.Running)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new(), [Logs("api"), Logs("browser")]);
        var cut = RenderOverview(viewport);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-pane .resource-row-kind-telemetry")));
        Assert.Empty(cut.Instance.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Instance.ToggleStatusFilterAsync(HealthBucket.Running));
        var selector = clickGroup ? ".resource-pane .resource-tag-link" : ".resource-pane [data-resource-name='api-1'] .resource-row-link";
        await RenderAfterNavigationAsync(cut, () => cut.InvokeAsync(() =>
            cut.Find(selector).ClickAsync(new MouseEventArgs { CtrlKey = !useCommand, MetaKey = useCommand })));

        Assert.Equal(["browser"], cut.Instance.SelectedResourceNames);
        Assert.Equal(["browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
        Assert.Empty(cut.FindAll(".resource-pane .resource-row-kind-telemetry"));
        Assert.Empty(cut.FindAll(".resource-pane .resource-row.selected"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GraphTag_ModifierSelectionPreservesTelemetryFromAllWithStatusFilter(bool useCommand)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resources = new[]
        {
            ModelTestHelpers.CreateResource("api-1", state: KnownResourceState.Running),
            ModelTestHelpers.CreateResource("worker-1", state: KnownResourceState.Waiting)
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: resources, resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api-1", "Backend");
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new(), [Logs("api"), Logs("worker"), Logs("browser")]);
        var cut = RenderOverview(viewport);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-pane .resource-row-kind-telemetry")));
        Assert.Empty(cut.Instance.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Instance.ToggleStatusFilterAsync(HealthBucket.Running));
        await RenderAfterNavigationAsync(cut, () => cut.Instance.SelectGraphTagGroupAsync("Backend",
            new MouseEventArgs { CtrlKey = !useCommand, MetaKey = useCommand }, resources, showHiddenResources: false));

        Assert.Equal(["worker-1", "browser"], cut.Instance.SelectedResourceNames);
        Assert.Equal(["browser", "worker"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order());
        Assert.Empty(cut.FindAll(".resource-pane .resource-row-kind-telemetry, .resource-pane [data-resource-name='worker-1']"));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("worker", 0)]
    [InlineData("api", 1)]
    public async Task Overview_AllResourcesCountIgnoresStatusFilterAndSearch(string searchText, int filteredResourceCount)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Waiting)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new(), [Logs("browser")]);
        var cut = RenderOverview(viewport);
        cut.WaitForAssertion(AssertAllResourcesCount);

        var search = cut.FindComponent<FluentTextInput>();
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync(searchText));
        AssertPaneWithoutStatusFilter();

        await cut.InvokeAsync(() => cut.Instance.ToggleStatusFilterAsync(HealthBucket.Running));

        Assert.Equal(filteredResourceCount, cut.FindAll(".resource-pane [data-resource-name]").Count);
        Assert.Empty(cut.FindAll(".resource-pane .resource-row-kind-telemetry"));
        AssertAllResourcesCount();

        await cut.InvokeAsync(() => cut.Instance.ToggleStatusFilterAsync(HealthBucket.Running));
        AssertPaneWithoutStatusFilter();

        void AssertPaneWithoutStatusFilter()
        {
            Assert.Equal(searchText.Length == 0 ? 2 : 1, cut.FindAll(".resource-pane [data-resource-name]").Count);
            Assert.Equal(searchText.Length == 0 ? 1 : 0, cut.FindAll(".resource-pane .resource-row-kind-telemetry").Count);
            AssertAllResourcesCount();
        }

        void AssertAllResourcesCount()
        {
            const string allRow = ".resource-pane .resource-row-all";
            Assert.Equal("2 resources, 1 telemetry source", cut.Find($"{allRow} .resource-row-link").GetAttribute("aria-description"));
            Assert.Equal("1", cut.Find($"{allRow} .resource-pane-count[data-tooltip='1 telemetry source'] span").TextContent);
        }
    }

    private static ResourceLogs Logs(string name) => new()
    {
        Resource = CreateResource(name, "1"),
        ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord() } } }
    };

    private IRenderedComponent<ResourcesLayout> RenderOverview(ViewportInformation viewport)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        return Render<ResourcesLayout>(builder => builder
            .AddCascadingValue(viewport)
            .Add(p => p.Body, body =>
            {
                body.OpenComponent<Components.Pages.Overview>(0);
                body.CloseComponent();
            }));
    }

    private async Task RenderAfterNavigationAsync(IRenderedComponent<ResourcesLayout> cut, Func<Task> navigateAsync)
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LocationChangedEventArgs> onNavigated = (_, _) => navigated.TrySetResult();
        navigation.LocationChanged += onNavigated;
        try
        {
            await navigateAsync();
            await navigated.Task.WaitAsync(DefaultWaitTimeout);
        }
        finally
        {
            navigation.LocationChanged -= onNavigated;
        }

        // Without a router, the layout needs a render to process the new location.
        cut.Render();
    }

    [Fact]
    public async Task Overview_StatusFilterTracksChangesAndPreservesGroupedSearchWhenCleared()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker-key", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: () => channel));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));
        var search = cut.FindComponent<FluentTextInput>();
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("worker"));
        await cut.InvokeAsync(() => cut.Instance.ToggleStatusFilterAsync(HealthBucket.Running));
        Assert.Equal("worker", cut.Find(".resource-tag-group [data-resource-name]").GetAttribute("data-resource-name"));
        Assert.Single(cut.FindAll("[data-resource-name]"));

        await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Finished))]);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-resource-name]")));

        await cut.InvokeAsync(() => cut.Find("button[aria-label='Clear status filter, Running']").Click());
        cut.WaitForAssertion(() => Assert.Equal(["worker", "worker-key"],
            cut.FindAll(".resource-tag-group [data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).Order()));
    }

    // A tab's content is a page scoped by the resource list beside it, not a pane over the table, so no page has a
    // close button. The table is the home page, reached from the application name or by expanding the list. Escape,
    // which used to press the close button, still leads there from every page (see ResourcesLayout.razor.js).
    [Theory]
    [InlineData("/resources")]
    [InlineData("/resources/api")]
    [InlineData("/resources/api?terminal=true")]
    [InlineData("/resources?resource=api&resource=cache")]
    [InlineData("/terminals/resource/api")]
    [InlineData("/consolelogs")]
    [InlineData("/consolelogs/resource/api")]
    [InlineData("/structuredlogs/resource/api?logLevel=Error")]
    [InlineData("/traces?type=server")]
    [InlineData("/traces/detail/missing?resource=api&type=server&filters=example&spanId=span")]
    [InlineData("/metrics/resource/api/meter/Test/instrument/Requests?duration=30")]
    public void Pages_HaveNoCloseButtonAndEscapeGoesHome(string url)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        Assert.Empty(cut.FindAll(".resource-header-controls .detail-page-close"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal("true", cut.Find(".resources-layout").GetAttribute("data-escape-home"));
    }

    // Escape goes home only where there's a table to go to and it isn't already showing or loading. On a narrow layout
    // the list is a drawer that Escape closes, and without the resource service "/" redirects to the telemetry overview.
    [Theory]
    [InlineData("home")]
    [InlineData("narrow")]
    [InlineData("no-resource-service")]
    [InlineData("home-loading")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));
        if (scenario == "home-loading")
        {
            Assert.Equal("true", cut.Find(".resources-layout").GetAttribute("data-escape-home"));
            // What the brand does before it navigates home (see MainLayout.GoToAllResourcesAsync).
            await cut.InvokeAsync(cut.Instance.OnHomeNavigationStarting);
        }

        Assert.Null(cut.Find(".resources-layout").GetAttribute("data-escape-home"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/?unrelated=value")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.True(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(["api", "cache"], cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")));
        Assert.Empty(cut.Instance.SelectedResourceNames);
        // The table isn't one of the tabs, so none is shown selected.
        Assert.Empty(header.FindAll(".resources-tab-header [aria-current]"));
        // Home has its own URL. It doesn't redirect to the overview.
        Assert.Equal(url.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        // The overview restores the last selection when it's entered without one. Home lists every resource and has
        // no selection of its own, so it stays where it is.
        Assert.Equal(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.Equal(isDesktop, cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        // A narrow layout has no room for the table, so home opens the list as its drawer.
        Assert.Equal(!isDesktop, cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Empty(cut.Instance.SelectedResourceNames);
    }

    // Resizing across the breakpoint keeps the user on "/": the table becomes the open drawer and back again.
    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.FindComponent<ResourcesLayout>().Instance.IsLoaded));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.Equal(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.False(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.Equal(["api", "cache"], cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")));
        // On home the drawer is the page, so there's nothing beneath it to close to.
        Assert.Empty(cut.FindAll($"[aria-label='{Resources.Layout.ResourcePaneClose}']"));

        cut.Render(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.Equal(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    // A narrow layout has no tab strip: home and the views are listed in the main navigation menu. Home is current
    // while the drawer shows the resource list. Overview opens the overview of all resources, and Home goes back.
    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(layout.Instance.IsLoaded));

        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.Empty(cut.FindAll(".resources-tab-header"));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Equal("true", cut.Find(".resources-layout").GetAttribute("data-list-home"));
        Assert.Equal(
            [Resources.Layout.ResourceTabHome, Resources.Layout.ResourceTabOverview, Resources.Layout.NavMenuConsoleLogsTab,
                Resources.StructuredLogs.StructuredLogsHeader, Resources.Layout.NavMenuTracesTab, Resources.Layout.NavMenuMetricsTab],
            layout.Instance.GetMobileNavMenuEntries().Select(e => e.Text));
        Assert.Equal([Resources.Layout.ResourceTabHome], GetActiveEntries());
        Assert.Equal(ResourceTab.Overview, layout.Instance.CurrentTab);

        // Choosing the current tab opens its content.
        await cut.InvokeAsync(GetEntry(Resources.Layout.ResourceTabOverview).OnClick);
        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.Equal("resources", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Null(cut.Find(".resources-layout").GetAttribute("data-list-home"));
        Assert.Equal([Resources.Layout.ResourceTabOverview], GetActiveEntries());

        await cut.InvokeAsync(GetEntry(Resources.Layout.ResourceTabHome).OnClick);
        cut.Render(p => p.Add(v => v.Value, narrow).AddChildContent<ResourcesLayout>());
        Assert.Equal(string.Empty, navigation.ToBaseRelativePath(navigation.Uri));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Equal([Resources.Layout.ResourceTabHome], GetActiveEntries());

        MobileNavMenuEntry GetEntry(string text) => layout.Instance.GetMobileNavMenuEntries().Single(e => e.Text == text);
        IEnumerable<string> GetActiveEntries() => layout.Instance.GetMobileNavMenuEntries().Where(e => e.IsActive).Select(e => e.Text);
    }

    [Fact]
    public void Home_HasNoListControls()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        // The table isn't a list beside a page, so there's nothing to hide or dock. It's left by choosing a row,
        // "All resources" or a tab, and reached from the brand in the header.
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Empty(cut.FindAll(".resource-pane-toggle-button"));
        Assert.Equal(["resourcePaneFilterButton", "resourcePaneGroupingButton"],
            cut.FindAll(".resource-pane-head fluent-button").Select(button => button.Id));
    }

    [Theory]
    [InlineData("/resources")]
    [InlineData("/resources/api")]
    [InlineData("/traces/resource/api?type=server")]
    public void DockedList_IsHiddenFromThePageTitleRow(string url)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        // The one control for the docked list's width is the toggle beside the page title. The list's head only
        // filters and groups.
        Assert.NotNull(Assert.Single(cut.FindAll(".resource-pane-toggle-button")).Closest(".resource-header-row"));
        Assert.Equal(["resourcePaneFilterButton", "resourcePaneGroupingButton"],
            cut.FindAll(".resource-pane-head fluent-button").Select(button => button.Id));
    }

    [Fact]
    public async Task Home_SelectingARowOpensItsOverviewBesideTheDockedList()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        cut.Find(".resource-row[data-resource-name='cache'] .resource-row-link").Click();
        cut.Render();
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(navigation.Uri));

        Assert.Equal("resources/cache", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.Equal(["cache"], cut.Instance.SelectedResourceNames);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [Fact]
    public async Task Home_AllResourcesRowOpensTheOverviewOfAllResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));
        Assert.True(cut.Find(".resource-content").HasAttribute("inert"));

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync();
        cut.Render();

        Assert.Equal("resources", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.Empty(cut.Instance.SelectedResourceNames);
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        // What the brand does before it navigates home (see MainLayout.GoToAllResourcesAsync).
        await cut.InvokeAsync(cut.Instance.OnHomeNavigationStarting);
        Assert.Equal("true", cut.Find(".resources-layout").GetAttribute("data-home-pending"));
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.Equal("resources/api", navigation.ToBaseRelativePath(navigation.Uri));

        navigation.NavigateTo("/");
        cut.Render();

        // The overview opens for home's selection, every resource, rather than the table staying open.
        cut.WaitForAssertion(() => Assert.Equal("resources", navigation.ToBaseRelativePath(navigation.Uri)));
        Assert.Empty(cut.Instance.SelectedResourceNames);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Null(cut.Find(".resources-layout").GetAttribute("data-home-pending"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TabMenu_ChoiceWhileHomeIsLoadingOpensForAllResources(bool homeLandsFirst)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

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
            Assert.Equal("resources/api", navigation.ToBaseRelativePath(navigation.Uri));
            navigation.NavigateTo("/");
            cut.Render();
        }

        cut.WaitForAssertion(() => Assert.Equal("consolelogs", navigation.ToBaseRelativePath(navigation.Uri)));
        Assert.Empty(cut.Instance.SelectedResourceNames);
    }

    [Theory]
    [InlineData("row", true)]
    [InlineData("all", true)]
    [InlineData("navigation", true)]
    [InlineData("tab", true)]
    [InlineData("row", false)]
    [InlineData("all", false)]
    [InlineData("navigation", false)]
    [InlineData("tab", false)]
    public async Task Home_LeavingPreservesSidebarCollapsePreference(string exit, bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, collapsed);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));
        Assert.Equal(collapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));

        navigation.NavigateTo("/");
        cut.Render();
        // Home shows the full list regardless of the sidebar preference.
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));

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
        Assert.True(saved.Success);
        Assert.Equal(collapsed, saved.Value);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Equal(collapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
    }

    [Theory]
    [InlineData("/resources")]
    [InlineData("/structuredlogs")]
    [InlineData("/traces?resource=api")]
    [InlineData("/traces/detail/missing")]
    public void Home_NavigatingToAPageOpensItsContent(string nextUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        navigation.NavigateTo(nextUrl);
        cut.Render();

        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        // Going back to home, for example with the browser's back button, shows the table again.
        navigation.NavigateTo("/");
        cut.Render();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [Theory]
    [InlineData("/resources", "/resources")]
    [InlineData("/resources/api", "/resources")]
    [InlineData("/consolelogs", "/consolelogs")]
    [InlineData("/structuredlogs", "/structuredlogs")]
    [InlineData("/traces", "/traces")]
    [InlineData("/traces/detail/missing", "/traces")]
    [InlineData("/Traces/Detail/missing", "/traces")]
    [InlineData("/metrics", "/metrics")]
    [InlineData("/metrics?meter=Test&duration=30", "/metrics")]
    [InlineData("/metrics?meter=Test&instrument=Requests&duration=30", "/metrics")]
    [InlineData("/metrics/resource/api/meter/Test", "/metrics")]
    [InlineData("/metrics/resource/api/meter/Test/instrument/Requests", "/metrics")]
    [InlineData("/traces?type=server", "/traces?type=server")]
    [InlineData("/structuredlogs?logLevel=Error", "/structuredlogs?logLevel=Error")]
    [InlineData("/metrics?duration=30", "/metrics?duration=30")]
    public async Task ResourceDropdown_OpensAndClosesDrawer(string url, string expectedDestination)
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        // On a narrow layout the list is a drawer opened from the page title, so it has no docking toggle.
        Assert.Empty(cut.FindAll(".resource-pane-toggle-button"));
        Assert.True(cut.Find(".resource-pane").HasAttribute("hidden"));
        await cut.Find(".resource-picker").ClickAsync();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.True(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.False(cut.Find(".resource-pane").HasAttribute("hidden"));

        await cut.Find($"[aria-label='{Resources.Layout.ResourcePaneClose}']").ClickAsync();
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(url.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));

        await cut.Find(".resource-picker").ClickAsync();
        await cut.Find(".resource-row-all .resource-row-link").ClickAsync();
        cut.Render();
        Assert.Equal(expectedDestination.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.Empty(cut.Instance.SelectedResourceNames);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [Fact]
    public async Task ViewportChange_SwitchesBetweenListToggleAndResourceDropdown()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var mobile = desktop with { IsDesktop = false };
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<CascadingValue<ViewportInformation>>(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        cut.WaitForAssertion(() => Assert.True(cut.FindComponent<ResourcesLayout>().Instance.IsLoaded));
        Assert.Single(cut.FindAll(".resource-pane-toggle-button"));

        cut.Render(p => p.Add(v => v.Value, mobile).AddChildContent<ResourcesLayout>());
        Assert.Empty(cut.FindAll(".resource-pane-toggle-button"));
        await cut.Find(".resource-picker").ClickAsync();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        cut.Render(p => p.Add(v => v.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.Single(cut.FindAll(".resource-pane-toggle-button"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [Fact]
    public void TraceLinks_CarrySelectionAndListFiltersToNewTabs()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/traces?resource=api&resource=cache&type=server&filters=example");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsLoaded));

        navigation.NavigateTo(cut.Instance.GetTraceDetailUrl("trace", "span"));
        cut.Render();

        Assert.Equal(["api", "cache"], cut.Instance.SelectedResourceNames);
        Assert.Equal("/traces?resource=api&resource=cache&type=server&filters=example", cut.Instance.DetailParentUrl);
    }

    [Fact]
    public async Task TraceActionsViewDetails_CarriesSelectionAndListFilters()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/traces?resource=api&resource=cache&type=server&filters=example");
        var layout = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        layout.WaitForAssertion(() => Assert.True(layout.Instance.IsLoaded));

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

        var viewDetails = Assert.Single(actions.FindComponent<AspireMenuButton>().Instance.ItemsProvider(),
            item => item.Text == Resources.ControlsStrings.ActionViewDetailsText);
        await actions.InvokeAsync(viewDetails.OnClick!);

        Assert.Equal(navigation.ToAbsoluteUri(layout.Instance.GetTraceDetailUrl("trace")).AbsoluteUri, navigation.Uri);
        Assert.Equal("traces/detail/trace?resource=api&resource=cache&type=server&filters=example", navigation.ToBaseRelativePath(navigation.Uri));
    }
}
