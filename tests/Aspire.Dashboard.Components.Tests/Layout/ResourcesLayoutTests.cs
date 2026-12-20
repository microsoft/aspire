// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
[UseCulture("en-US")]
public class ResourcesLayoutTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("Waiting for Deployment", "info", true, "state-pending")]
    [DataRow("Canceled", "info", false, "state-neutral")]
    [DataRow("Provisioned", "success", false, "state-success")]
    [DataRow("Failed to provision", "error", false, "state-error")]
    [DataRow("Unsupported", "warning", false, "state-warning")]
    public void CustomResourceState_UsesProgressAndStyle(string state, string style, bool inProgress, string expected)
    {
        var resource = ModelTestHelpers.CreateResource(stateText: state, stateStyle: style, isStateInProgress: inProgress);

        Assert.AreEqual(expected, ResourcesLayout.GetStateClass(resource));
    }

    [TestMethod]
    [DataRow(KnownResourceState.Building, "state-pending")]
    [DataRow(KnownResourceState.Waiting, "state-pending")]
    [DataRow(KnownResourceState.Running, "state-success")]
    [DataRow(KnownResourceState.FailedToStart, "state-error")]
    public void KnownResourceState_TakesPrecedenceOverProgress(KnownResourceState state, string expected)
    {
        var resource = ModelTestHelpers.CreateResource(state: state, isStateInProgress: true);

        Assert.AreEqual(expected, ResourcesLayout.GetStateClass(resource));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task CollapsedPane_PickerSelectsResourceAndCloses(bool appHostEnabled, bool selected)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled
            ? selected ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.ResourceListUrl()
            : DashboardUrls.StructuredLogsUrl(selected ? "api" : null));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var picker = cut.Find("#resourcePanePickerButton");
        Assert.AreEqual(selected ? "api" : appHostEnabled ? "All resources" : "All sources", picker.TextContent.Trim());
        Assert.AreEqual("dialog", picker.GetAttribute("aria-haspopup"));
        Assert.AreEqual("false", picker.GetAttribute("aria-expanded"));
        var iconClass = appHostEnabled && selected ? ".resource-row-icon" : ".resource-header-icon";
        Assert.ContainsSingle(picker.QuerySelectorAll($"[slot='start'] > {iconClass}"));
        Assert.IsEmpty(cut.FindAll(".resource-header-row > .resource-header-icon"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));

        await picker.ClickAsync(new MouseEventArgs());

        Assert.AreEqual("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.ContainsSingle(cut.FindAll(".resource-picker-popover .resource-pane"));
        Assert.AreEqual("auto", cut.Find(".resource-picker-popover").GetAttribute("popover"));
        Assert.IsEmpty(cut.FindAll(".resource-pane-resizer"));
        Assert.ContainsSingle(cut.FindAll(".resource-pane-popup .resource-pane-search"));
        Assert.IsEmpty(cut.FindAll("#resourcePaneFilterButton"));
        Assert.IsEmpty(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.IsFalse(cut.Find(".resource-pane-popup").HasAttribute("inert"));
        await cut.Find(".resource-row-link[aria-label='cache']").ClickAsync(new MouseEventArgs());
        Assert.AreEqual(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("cache") : DashboardUrls.StructuredLogsUrl("cache"),
            new Uri(navigation.Uri).PathAndQuery);
        Assert.AreEqual("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));

        cut.Render();
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("cache", cut.Find("#resourcePanePickerButton").TextContent.Trim());
        Assert.Contains("pane-collapsed", cut.Find(".resources-layout").ClassList);
    }

    [TestMethod]
    [DataRow(true, "None")]
    [DataRow(true, "Control")]
    [DataRow(true, "Shift")]
    [DataRow(true, "Meta")]
    [DataRow(false, "None")]
    [DataRow(false, "Control")]
    [DataRow(false, "Shift")]
    [DataRow(false, "Meta")]
    public async Task CollapsedPane_SelectingAllClosesPicker(bool appHostEnabled, string modifier)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync(new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        });
        cut.Render();

        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.AreEqual(appHostEnabled ? DashboardUrls.ResourceListUrl() : DashboardUrls.StructuredLogsUrl(), new Uri(navigation.Uri).PathAndQuery);
        Assert.AreEqual("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));
    }

    [TestMethod]
    public async Task CollapsedPane_PickerDismissesAndExpandingRestoresSidebar()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(cut.Instance.OnResourcePickerClosedAsync);

        Assert.AreEqual("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());

        Assert.ContainsSingle(cut.FindAll(".resources-layout > .resource-pane"));
        Assert.IsEmpty(cut.FindAll("#resourcePanePickerButton"));
        Assert.ContainsSingle(cut.FindAll(".resource-pane-resizer"));
        Assert.ContainsSingle(cut.FindAll(".resource-header-row > .resource-header-icon"));
        Assert.ContainsSingle(cut.FindAll("#resourcePaneFilterButton"));
        Assert.ContainsSingle(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.AreEqual("api", cut.Find(".resource-title").TextContent.Trim());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PaneCollapsePreference_IsSavedAndRestoredByANewLayout(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());
        if (!collapsed)
        {
            await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());
        }

        var storage = Services.GetRequiredService<ILocalStorage>();
        var saved = await storage.GetUnprotectedAsync<bool>(BrowserStorageKeys.ResourcePaneCollapsed);
        Assert.IsTrue(saved.Success);
        Assert.AreEqual(collapsed, saved.Value);
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var restored = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        restored.WaitForAssertion(() => Assert.IsTrue(restored.Instance.IsLoaded));
        Assert.AreEqual(collapsed, restored.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
    }

    [TestMethod]
    public async Task Dispose_WhileModuleImportIsPending_ReleasesModuleWithoutRegisteringListeners()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var import = TestJSObjectReference.SetupImport(this, "./Components/Layout/ResourcesLayout.razor.js");
        var module = new TestJSObjectReference();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(import.Invocations));

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        await cut.InvokeAsync(() => import.SetResult(module));

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => Task.FromResult(module.DisposeCount == 1),
            "The module imported after disposal was not released.");
        Assert.IsEmpty(module.Invocations);
    }

    [TestMethod]
    public async Task Dispose_WhileRouteTransitionRegistrationIsPending_StopsSetup()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource();
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier =>
            {
                if (identifier == "registerRouteTransitions")
                {
                    started.TrySetResult();
                    return release.Task;
                }
                return Task.CompletedTask;
            }
        };
        TestJSObjectReference.SetupImport(this, "./Components/Layout/ResourcesLayout.razor.js").SetResult(module);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        await started.Task.DefaultTimeout();

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        // Resume registration on the renderer's dispatcher, then queue a no-op behind it, so the rest of
        // the setup has run before the assertions.
        await cut.InvokeAsync(release.SetResult);
        await cut.InvokeAsync(() => { });

        Assert.AreEqual(1, module.DisposeCount);
        Assert.IsEmpty(module.RejectedInvocations);
        Assert.IsFalse(Renderer.UnhandledException.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MobilePicker_UsesDrawerRegardlessOfDesktopCollapsePreference(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, collapsed) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.Find(".resource-pane-open-button").ClickAsync(new MouseEventArgs());

        Assert.Contains("drawer-open", cut.Find(".resources-layout").ClassList);
        Assert.IsFalse(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.ContainsSingle(cut.FindAll("#resourcePaneFilterButton"));
        Assert.ContainsSingle(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.IsEmpty(cut.FindAll("#resourcePanePickerButton"));
        Assert.IsEmpty(cut.FindAll(".resource-picker-popover"));
    }

    [TestMethod]
    [DataRow(true, "Control")]
    [DataRow(true, "Shift")]
    [DataRow(true, "Meta")]
    [DataRow(false, "Control")]
    [DataRow(false, "Shift")]
    [DataRow(false, "Meta")]
    public async Task CollapsedPane_ModifierSelectionKeepsPickerOpen(bool appHostEnabled, string modifier)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
            await AddTelemetryAsync("worker");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());

        await cut.Find(".resource-row-link[aria-label='worker']").ClickAsync(new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        });
        cut.Render();
        Assert.AreSequenceEqual(modifier == "Shift" ? ["api", "cache", "worker"] : ["api", "worker"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.ContainsSingle(cut.FindAll(".resource-picker-popover .resource-pane"));

        await cut.Find(".resource-row-link[aria-label='cache']").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CollapsedPane_ModifierDeselectingLastResourceKeepsPickerOpen(bool appHostEnabled)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.Find(".resource-row-link[aria-label='api']").ClickAsync(new MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.AreEqual("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.ContainsSingle(cut.FindAll(".resource-picker-popover .resource-pane"));

        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("cache") : DashboardUrls.StructuredLogsUrl("cache"));
        cut.Render();
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-pane"));
    }

    [TestMethod]
    [DataRow("Control")]
    [DataRow("Shift")]
    [DataRow("Meta")]
    public async Task CollapsedPane_ModifierGroupSelectionKeepsPickerOpen(string modifier)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("worker", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("cache")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key switch
        {
            BrowserStorageKeys.ResourcePaneCollapsed => (true, true),
            BrowserStorageKeys.ResourcePaneGrouping => (true, nameof(ResourcePaneGrouping.ResourceType)),
            _ => (false, null)
        };
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        var click = new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        };
        var groupUrl = DashboardUrls.AddResourceSelection(DashboardUrls.ResourceListUrl(), ["api", "worker"]);
        await cut.FindAll(".resource-tag-link").Single(link => link.GetAttribute("href") == groupUrl).ClickAsync(click);
        cut.Render();

        Assert.AreSequenceEqual(["api", "worker"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        await cut.FindAll(".resource-tag-link").Single(link => link.GetAttribute("href") == groupUrl).ClickAsync(click);
        cut.Render();
        // A Ctrl or Cmd click on the selected group removes it from the selection. A shift-click selects the group
        // again, and selecting what's already selected keeps it.
        string[] expected = modifier == "Shift" ? ["api", "worker"] : [];
        Assert.AreSequenceEqual(expected, cut.Instance.SelectedResourceNames);
        Assert.AreEqual("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.ContainsSingle(cut.FindAll(".resource-picker-popover .resource-pane"));
    }

    [TestMethod]
    public async Task CollapsedPane_PickerRemembersGroupCollapseAndExpansion()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("cache", resourceType: KnownResourceTypes.Container)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Services.GetRequiredService<ILocalStorage>();
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, true);
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneGrouping, nameof(ResourcePaneGrouping.ResourceType));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("cache"));

        const string toggle = ".resource-picker-popover [data-resource-group-key='ResourceType:Project'] .resource-row-toggle";
        const string api = ".resource-picker-popover .resource-row-link[aria-label='api']";
        const string cache = ".resource-picker-popover .resource-row-link[aria-label='cache']";

        var cut = await RenderPickerAsync();
        Assert.ContainsSingle(cut.FindAll(api));
        await cut.Find(toggle).ClickAsync(new MouseEventArgs());
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var restored = await RenderPickerAsync();
        Assert.AreEqual("false", restored.Find(toggle).GetAttribute("aria-expanded"));
        Assert.IsEmpty(restored.FindAll(api));
        Assert.ContainsSingle(restored.FindAll(cache));

        await restored.Find(toggle).ClickAsync(new MouseEventArgs());
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var expanded = await RenderPickerAsync();
        Assert.AreEqual("true", expanded.Find(toggle).GetAttribute("aria-expanded"));
        Assert.ContainsSingle(expanded.FindAll(api));

        async Task<IRenderedComponent<ResourcesLayout>> RenderPickerAsync()
        {
            var layout = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
            layout.WaitForAssertion(() => Assert.IsTrue(layout.Instance.IsLoaded));
            await layout.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
            return layout;
        }
    }

    [TestMethod]
    public async Task SelectedRow_ClickedAgain_KeepsSelection()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var url = navigation.Uri;

        // A second click on the only selected resource doesn't clear the selection, which would widen the console
        // logs to every resource. "All resources" is the explicit way to do that.
        await cut.Find(".resource-row[data-resource-name='api'] .resource-row-link").ClickAsync();
        cut.Render();

        Assert.AreEqual(url, navigation.Uri);
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
        Assert.ContainsSingle(cut.FindAll(".resource-row.selected"));
    }

    [TestMethod]
    [DataRow(true, "api")]
    [DataRow(true, "cache")]
    [DataRow(false, "api")]
    [DataRow(false, "cache")]
    public async Task TraceDetails_SelectingResourceReturnsToTraces(bool appHostEnabled, string resourceName)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.AddResourceSelection(DashboardUrls.TraceDetailUrl("abc", "span"), ["api"]));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.Find($".resource-row-link[aria-label='{resourceName}']").ClickAsync();
        cut.Render();

        Assert.AreEqual(DashboardUrls.TracesUrl(resourceName), new Uri(navigation.Uri).PathAndQuery);
        Assert.AreSequenceEqual([resourceName], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    public async Task TraceDetails_SelectingSelectedGroupReturnsToTraces()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("worker", resourceType: KnownResourceTypes.Project)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping
            ? (true, nameof(ResourcePaneGrouping.ResourceType))
            : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.AddResourceSelection(DashboardUrls.TraceDetailUrl("abc", "span"), ["api", "worker"]));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.Find(".resource-tag-link").ClickAsync();
        cut.Render();

        Assert.AreEqual("/traces?resource=api&resource=worker", new Uri(navigation.Uri).PathAndQuery);
        Assert.AreSequenceEqual(["api", "worker"], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Landing_RestoresSelectionOnlyIfStillStored(bool clearSelectionDuringStartup)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var finishPaneRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localStorage = new TestLocalStorage
        {
            OnBeforeGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? finishPaneRead.Task : Task.CompletedTask
        };
        List<string> storedSelection = ["api"];
        var sessionStorage = new TestSessionStorage
        {
            OnGetAsync = key => key == BrowserStorageKeys.LastSelectedResources ? (true, storedSelection) : (false, null),
            OnSetAsync = (key, value) =>
            {
                if (key == BrowserStorageKeys.LastSelectedResources)
                {
                    storedSelection = Assert.IsExactInstanceOfType<List<string>>(value);
                }
            }
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services =>
            {
                services.AddSingleton<ILocalStorage>(localStorage);
                services.AddSingleton<ISessionStorage>(sessionStorage);
            });
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        Assert.IsFalse(cut.Instance.IsLoaded);

        await cut.InvokeAsync(async () =>
        {
            // Help can clear the selection and reopen the same overview URL while the layout is starting.
            if (clearSelectionDuringStartup)
            {
                await sessionStorage.SetAsync(BrowserStorageKeys.LastSelectedResources, new List<string>());
                navigation.NavigateTo(DashboardUrls.ResourceListUrl());
            }

            finishPaneRead.SetResult();
        });

        var expectedUrl = clearSelectionDuringStartup ? DashboardUrls.ResourceListUrl() : DashboardUrls.ResourceOverviewUrl("api");
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll("[data-resource-name='api']"));
            Assert.AreEqual(expectedUrl, new Uri(navigation.Uri).PathAndQuery);
        });
    }

    [TestMethod]
    public async Task TabOverflowRegistration_UsesStableLayoutIdForCleanup()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(JSInterop.Invocations["registerTabOverflow"]));

        var registration = Assert.ContainsSingle(JSInterop.Invocations["registerTabOverflow"]);
        var registrationId = Assert.IsExactInstanceOfType<string>(registration.Arguments[0]);
        Assert.IsNotEmpty(registrationId);

        await DisposeComponentsAsync();

        var cleanup = Assert.ContainsSingle(JSInterop.Invocations["unregisterTabOverflow"]);
        Assert.AreEqual(registrationId, Assert.IsExactInstanceOfType<string>(Assert.ContainsSingle(cleanup.Arguments)));
    }

    [TestMethod]
    [DataRow(KnownResourceTypes.Project, KnownProperties.Project.Path, "MyFrontend.csproj")]
    [DataRow(KnownResourceTypes.Container, KnownProperties.Container.Image, "postgres:17")]
    [DataRow(KnownResourceTypes.Executable, KnownProperties.Executable.Path, "worker.exe")]
    [DataRow("PostgresDatabase", KnownProperties.Resource.Source, "catalogdb")]
    public async Task FullCanvas_SourceUsesProductValuesAndPreservesEmptyTrack(string type, string property, string value)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var original = type is KnownResourceTypes.Project or KnownResourceTypes.Executable ? Path.Combine("workspace", value) : value;
        var resource = ModelTestHelpers.CreateResource("source", resourceType: type, properties: new()
        {
            [property] = new(property, Value.ForString(original), false, null, 0, null, false)
        });
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [resource, ModelTestHelpers.CreateResource("empty")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Compact));
        Assert.IsEmpty(cut.FindAll(".resource-row-source"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        // The Source column is the source alone; the type is in the name column, before the state dot.
        var source = cut.Find("[data-resource-name='source'] .resource-row-source-value");
        Assert.AreEqual(value, source.TextContent);
        Assert.AreEqual(original, source.GetAttribute("data-tooltip"));
        Assert.AreEqual($"Source: {original}", source.GetAttribute("aria-label"));
        Assert.AreEqual("0", source.GetAttribute("tabindex"));
        Assert.AreEqual(type, cut.Find("[data-resource-name='source'] .resource-row-meta .resource-row-type").TextContent);
        // A resource without a source keeps an empty track, so the columns stay aligned.
        Assert.IsEmpty(cut.FindAll("[data-resource-name='empty'] .resource-row-source-value"));
        Assert.AreEqual(2, cut.FindAll(".resource-row-source").Count);
        Assert.IsEmpty(cut.FindAll(".resource-relationship-summary, .resource-row-dependencies, .resource-row-references"));
    }

    [TestMethod]
    public async Task RowTime_ShowsWhenAStoppedResourceStopped()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var started = new DateTime(2026, 11, 6, 10, 0, 37, DateTimeKind.Utc);
        var stopped = started.AddHours(3);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, startTimeStamp: started),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Exited, startTimeStamp: started, stopTimeStamp: stopped)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var clock = Assert.IsExactInstanceOfType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(stopped).AddMinutes(1);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        // A two-line row shows the age after the state. A stopped resource's is how long ago it stopped, which says
        // more than how long ago it started. The tooltip only adds the exact time; the accessible name has both.
        var workerTime = cut.Find("[data-resource-name='worker'] .resource-row-sidebar-start time");
        Assert.AreEqual("Stopped 1m ago", workerTime.TextContent);
        Assert.AreEqual(stopped.ToString("O", System.Globalization.CultureInfo.InvariantCulture), workerTime.GetAttribute("datetime"));
        AssertEx.AreEqual("2:00:37 PM", workerTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        AssertEx.AreEqual("Stopped 1m ago (2:00:37 PM)", workerTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);
        var apiTime = cut.Find("[data-resource-name='api'] .resource-row-sidebar-start time");
        AssertEx.AreEqual("11:00:37 AM", apiTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        AssertEx.AreEqual("Started 3h ago (11:00:37 AM)", apiTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);

        // The expanded list shows the same short age; the state beside it says which it is.
        ResourceSetupHelpers.ToggleResourceList(cut);
        var wideWorkerTime = cut.Find("[data-resource-name='worker'] .resource-row-wide-metadata time");
        Assert.AreEqual("Stopped 1m ago", wideWorkerTime.TextContent.Trim());
        AssertEx.AreEqual("2:00:37 PM", wideWorkerTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        AssertEx.AreEqual("Stopped 1m ago (2:00:37 PM)", wideWorkerTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);
        Assert.AreEqual("Started 3h ago", cut.Find("[data-resource-name='api'] .resource-row-wide-metadata time").TextContent.Trim());
    }

    [TestMethod]
    public async Task RowAges_ShowWhenEveryResourceShowsTheSameAge()
    {
        // Right after the app starts every row says the same age. They still show: hiding them until they differed
        // left the column blank for minutes, which read as the ages not loading.
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var started = new DateTime(2026, 11, 8, 10, 0, 0, DateTimeKind.Utc);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, startTimeStamp: started),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running, startTimeStamp: started)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var clock = Assert.IsExactInstanceOfType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(started).AddMinutes(10);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        // Two-line rows show the age after the state; a compact row has no room for it.
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        Assert.AreSequenceEqual(["Started 10m ago", "Started 10m ago"], cut.FindAll(".resource-row-sidebar-start time").Select(time => time.TextContent));
    }

    [TestMethod]
    [DataRow(ResourceListDensity.Compact)]
    [DataRow(ResourceListDensity.Comfortable)]
    public async Task WideRowMetadata_PreservesRuntimeStateAndAccessibleHealthWithRelativeStart(ResourceListDensity density)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        const string address = "https://example.test/api?token=synthetic-secret&mode=preview";
        const string tcpAddress = "tcp://example.test:5432?password=synthetic-secret";
        var api = ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, urls:
        [
            new("https", new Uri(address), false, false, new("Friendly API", 0)),
            new("tcp", new Uri(tcpAddress), false, false, UrlDisplayPropertiesViewModel.Empty),
            new("internal", new Uri("https://internal.test"), true, false, UrlDisplayPropertiesViewModel.Empty),
            new("inactive", new Uri("https://inactive.test"), false, true, UrlDisplayPropertiesViewModel.Empty)
        ]);
        var missing = new ResourceViewModel
        {
            Name = "missing",
            DisplayName = "missing",
            ResourceType = KnownResourceTypes.Executable,
            Uid = "missing",
            ReplicaIndex = 0,
            State = null,
            StateStyle = null,
            KnownState = null,
            CreationTimeStamp = null,
            StartTimeStamp = null,
            StopTimeStamp = null,
            Environment = [],
            Urls = [],
            Volumes = [],
            Relationships = [],
            Properties = System.Collections.Immutable.ImmutableDictionary<string, ResourcePropertyViewModel>.Empty,
            Commands = [],
            HealthReports = []
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [api, missing, ModelTestHelpers.CreateResource("key", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Parameter),
                ModelTestHelpers.CreateResource("finished", state: KnownResourceState.Finished)],
            resourceChannelProvider: () => channel));
        var clock = Assert.IsExactInstanceOfType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(api.StartTimeStamp!.Value).AddMinutes(10);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));
        var compact = density is ResourceListDensity.Compact;
        Assert.IsEmpty(cut.FindAll(".resource-row-wide-metadata"));
        Assert.AreEqual("Running", GetStateText(cut.Find("[data-resource-name='api']")));
        // A compact sidebar row is a single line without the start time. The expanded list below has a column for it.
        Assert.AreSequenceEqual(compact ? [] : ["Started 10m ago"], cut.FindAll("[data-resource-name='api'] time").Select(time => time.TextContent));
        if (!compact)
        {
            var separator = cut.Find("[data-resource-name='api'] .state-dot + span + .resource-row-sep:has(+ .resource-row-sidebar-start)");
            Assert.AreEqual("·", separator.TextContent);
            Assert.AreEqual("true", separator.GetAttribute("aria-hidden"));
            Assert.IsEmpty(cut.FindAll("[data-resource-name='missing'] .resource-row-sep"));
        }
        Assert.AreEqual("Finished", GetStateText(cut.Find("[data-resource-name='finished']")));
        Assert.IsEmpty(cut.FindAll(".resource-pane-canvas-toggle"));
        ResourceSetupHelpers.ToggleResourceList(cut);

        var row = cut.Find("[data-resource-name='api']");
        // The URLs column is the resources grid's: the URL opens in a new tab, and the tcp address isn't a link but takes
        // focus for its tooltip. Addresses are masked. The internal and inactive URLs aren't listed.
        var urls = row.QuerySelector(".resource-row-endpoints fluent-overflow")!;
        Assert.IsTrue(cut.FindComponent<UrlsColumnDisplay>().Instance.UseNeutralOverflowButton);
        var link = Assert.ContainsSingle(urls.QuerySelectorAll("a"));
        Assert.AreEqual(address, link.GetAttribute("href"));
        Assert.AreEqual("_blank", link.GetAttribute("target"));
        Assert.AreEqual("Friendly API", link.TextContent);
        Assert.AreEqual(DashboardUIHelpers.MaskUrlForDisplay(address), link.GetAttribute("data-tooltip"));
        var tcp = Assert.ContainsSingle(urls.QuerySelectorAll("span[tabindex='0']"));
        Assert.AreEqual(DashboardUIHelpers.MaskUrlForDisplay(tcpAddress), tcp.TextContent);
        // The URLs column has the links, so the row has no open-URL button that would repeat the first one.
        Assert.IsEmpty(row.QuerySelectorAll(".resource-row-primary-endpoint"));
        var health = row.QuerySelector(".resource-row-health")!;
        Assert.IsEmpty(row.QuerySelectorAll(".resource-row-health-status"));
        Assert.AreEqual("Running", GetStateText(row));
        Assert.Contains("Healthy", row.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
        Assert.IsEmpty(cut.FindAll(".resource-pane-canvas-toggle"));
        var time = health.QuerySelector(".resource-row-start-time time")!;
        Assert.AreEqual(api.StartTimeStamp!.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture), time.GetAttribute("datetime"));
        // Every row repeats its age, so the row shows the verb and a short age; the tooltip adds the exact time.
        Assert.AreEqual("Started 10m ago", time.TextContent.Trim());
        Assert.AreEqual(FormatHelpers.FormatTooltipDateTime(clock, api.StartTimeStamp.Value), time.GetAttribute("data-tooltip"));
        Assert.AreEqual($"Started 10m ago ({FormatHelpers.FormatTooltipDateTime(clock, api.StartTimeStamp.Value)})", time.GetAttribute("aria-label"));
        Assert.AreEqual("above", time.GetAttribute("data-tooltip-positioning"));
        Assert.AreEqual("0", time.GetAttribute("tabindex"));
        var absent = cut.Find("[data-resource-name='missing'] .resource-row-wide-metadata");
        // A resource with no source leaves the Source column empty; its type is in the name column.
        Assert.AreEqual(string.Empty, absent.TextContent.Trim());
        Assert.IsEmpty(absent.QuerySelectorAll("time, .url-container"));
        var parameter = cut.Find("[data-resource-name='key'] .resource-row-wide-metadata");
        Assert.AreEqual(string.Empty, parameter.TextContent.Trim());
        Assert.IsEmpty(parameter.QuerySelectorAll("time, .resource-row-health-status, .url-container"));

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        ResourceSetupHelpers.ToggleResourceList(cut);
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.AreEqual("Started 11m ago",
            cut.Find("[data-resource-name='api'] .resource-row-health time").TextContent.Trim()));

        // In the full-page list, a compact row ends its name column with the type and then the state dot, as the
        // sidebar does, next to the Started column. There is one dot per row.
        if (compact)
        {
            var dot = Assert.ContainsSingle(cut.FindAll("[data-resource-name='api'] .resource-row-meta-state"));
            Assert.AreEqual("resource-row-meta", dot.ParentElement!.ClassName);
        }

        // Compact rows show the state as a dot that names it in its tooltip. The other densities spell it out.
        string? GetStateText(AngleSharp.Dom.IElement resourceRow) => compact
            ? resourceRow.QuerySelector(".resource-row-meta-state")!.GetAttribute("data-tooltip")
            : resourceRow.QuerySelector(".state-dot + span")!.TextContent;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExpandedTable_ParameterShowsSourceAndValueWithVisualizer(bool secret)
    {
        const string parameterValue = "example-value";
        const string valueSource = "User secrets";
        const string valueSourcePath = "/app/config/secrets.json";
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var parameter = ModelTestHelpers.CreateResource("setting", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Parameter, properties: new()
        {
            [KnownProperties.Parameter.Value] = new(KnownProperties.Parameter.Value, Value.ForString(parameterValue), secret, null, 0, null, false),
            [KnownProperties.Resource.Source] = new(KnownProperties.Resource.Source, Value.ForString("Parameters:setting"), false, null, 0, null, false),
            [KnownProperties.Parameter.ValueSource] = new(KnownProperties.Parameter.ValueSource, Value.ForString("user-secrets"), false, null, 0, null, true),
            [KnownProperties.Parameter.ValueSourcePath] = new(KnownProperties.Parameter.ValueSourcePath, Value.ForString(valueSourcePath), false, null, 0, null, false)
        });
        var dialogService = new TestDialogService();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, initialResources: [parameter],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<IDialogService>(dialogService));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        const string row = "[data-resource-name='setting']";
        const string cell = row + " .resource-row-endpoints";
        Assert.AreEqual(valueSource, cut.Find($"{row} .resource-row-source").TextContent.Trim());
        Assert.AreEqual(valueSourcePath, cut.Find($"{row} .resource-row-source-value").GetAttribute("data-tooltip"));
        Assert.IsNull(cut.Find($"{row} .resource-row-wide-metadata").GetAttribute("aria-hidden"));
        var mask = DashboardUIHelpers.GetMaskingText(8).Text;
        var value = cut.Find($"{cell} .grid-value");
        Assert.AreEqual(secret ? mask : parameterValue, value.TextContent.Trim());
        Assert.AreEqual(secret ? null : parameterValue, value.GetAttribute("data-tooltip"));

        await AssertVisualizerAsync();

        var maskButtons = cut.FindAll($"{cell} .grid-value-mask-button");
        if (secret)
        {
            await Assert.ContainsSingle(maskButtons).ClickAsync(new());
            Assert.AreEqual(parameterValue, cut.Find($"{cell} .grid-value").TextContent.Trim());
            await AssertVisualizerAsync();
            await cut.Find($"{cell} .grid-value-mask-button").ClickAsync(new());
            Assert.AreEqual(mask, cut.Find($"{cell} .grid-value").TextContent.Trim());
        }
        else
        {
            Assert.IsEmpty(maskButtons);
        }

        async Task AssertVisualizerAsync()
        {
            await cut.Find($"{cell} fluent-button[aria-label='Open in text visualizer']").ClickAsync(new());
            var dialog = Assert.IsInstanceOfType<IDialogInstance>(dialogService.LastInstance);
            var content = Assert.IsExactInstanceOfType<TextVisualizerDialogViewModel>(dialog.Options.Parameters["Content"]);
            Assert.AreEqual(parameterValue, content.Text);
            Assert.AreEqual(secret, content.ContainsSecret);
            await dialog.CloseAsync();
        }
    }

    [TestMethod]
    public async Task ExpandedTable_UnresolvedParameterOffersEditorInsteadOfShowingErrorValue()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var parameter = ModelTestHelpers.CreateResource("setting", state: KnownResourceState.ValueMissing, resourceType: KnownResourceTypes.Parameter,
            properties: new()
            {
                [KnownProperties.Parameter.Value] = new(KnownProperties.Parameter.Value, Value.ForString("Configuration lookup failed."), false, null, 0, null, false)
            },
            commands:
            [
                new(CommandViewModel.SetParameterCommand, CommandViewModelState.Enabled, "Set parameter", "",
                    confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular)
            ]);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, initialResources: [parameter],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        var cell = cut.Find("[data-resource-name='setting'] .resource-row-endpoints");
        Assert.AreEqual("Value not set", cell.TextContent.Trim());
        await cell.QuerySelector("button")!.ClickAsync(new());
        Assert.AreEqual("/resources/setting", new Uri(Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContextMenu_UsesTargetRowActionsWithoutChangingSelection(bool readOnly)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var executed = new System.Collections.Concurrent.ConcurrentQueue<(string Resource, string Command)>();
        static CommandViewModel Command(string name, CommandViewModelState state) => new(name, state, name, "",
            confirmationMessage: "", argumentInputs: [], isHighlighted: false, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: readOnly,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("cache", commands:
                [
                    Command("enabled", CommandViewModelState.Enabled),
                    Command("disabled", CommandViewModelState.Disabled),
                    Command("hidden", CommandViewModelState.Hidden)
                ])
            ], resourceChannelProvider: () => channel, executeResourceCommand: (resource, _, command, _, _) =>
            {
                executed.Enqueue((resource, command.Name));
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources?resource=api&resource=cache");
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var originalUrl = navigation.Uri;
        var fallback = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for cache");
        var expected = fallback.Instance.ItemsProvider().Select(item => (item.Text, item.IsDivider, item.IsDisabled)).ToArray();

        await cut.InvokeAsync(() => cut.Instance.OpenResourceContextMenuAsync("cache", 20, 40));

        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == "resource-pane-context-menu-anchor");
        Assert.IsTrue(menu.Instance.Open);
        Assert.AreEqual("cache", menu.Instance.Items[0].Text);
        Assert.IsTrue(menu.Instance.Items[0].IsHeader);
        Assert.AreSequenceEqual(expected, menu.Instance.Items.Skip(1).Select(item => (item.Text, item.IsDivider, item.IsDisabled)));
        Assert.AreSequenceEqual([("enabled", readOnly), ("disabled", true)], menu.Instance.Items
            .Where(item => item.Text is "enabled" or "disabled" or "hidden").Select(item => (item.Text, item.IsDisabled)));
        Assert.AreSequenceEqual(["api", "cache"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(originalUrl, navigation.Uri);

        if (!readOnly)
        {
            await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Text == "enabled").OnClick!);
            cut.WaitForAssertion(() => Assert.AreSequenceEqual([("cache", "enabled")], executed));
        }
    }

    [TestMethod]
    public async Task FullCanvas_ReusesFilteredGroupedPaneAndCollapsesOnNavigation()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("api", "Public");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var search = cut.FindComponent<FluentTextInput>();
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("api"));
        var groups = cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")).ToArray();
        var rows = cut.FindAll(".resource-row").Select(r => r.GetAttribute("data-resource-name")).ToArray();
        var url = navigation.Uri;

        ResourceSetupHelpers.ToggleResourceList(cut);

        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsTrue(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreEqual("true", cut.Find(".resource-content").GetAttribute("aria-hidden"));
        Assert.AreEqual(url, navigation.Uri);
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.AreSequenceEqual(groups, cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")));
        Assert.AreSequenceEqual(rows, cut.FindAll(".resource-row").Select(r => r.GetAttribute("data-resource-name")));
        Assert.AreEqual(1, client.ResourceSubscriptionCount);
        Assert.AreEqual("api", search.Instance.Value);

        cut.Find(".resource-row:not(.resource-row-all) .resource-row-link").Click();
        cut.Render();

        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsTrue(cut.Find(".resource-content").HasAttribute("inert"));
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(navigation.Uri));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("api", search.Instance.Value);
        Assert.AreSequenceEqual(groups, cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")));
        Assert.AreEqual(1, client.ResourceSubscriptionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FullCanvas_TabNavigationOpensContentBeforeDestinationRenders(bool initiallyCollapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, initiallyCollapsed) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/consolelogs/resource/api");
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => cut.Instance.SetPaneWidthAsync(440));
        ResourceSetupHelpers.ToggleResourceList(cut);
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        await header.Find("#tab-Traces").ClickAsync(new MouseEventArgs());

        Assert.AreEqual("http://localhost/traces/resource/api", navigation.Uri);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.AreEqual(initiallyCollapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreEqual("--resource-pane-expanded-width: 440px", cut.Find(".resources-layout").GetAttribute("style"));
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
        Assert.IsEmpty(JSInterop.Invocations["startPaneSelectionReveal"]);
        cut.Render();
        Assert.AreEqual(ResourceTab.Traces, cut.Instance.CurrentTab);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [TestMethod]
    [DataRow("resource-tabs-overflow-button", "tab-Traces-menu-item", "/traces/resource/api")]
    [DataRow("resource-tabs-overflow-button", "tab-Console-menu-item", "/consolelogs/resource/api")]
    [DataRow("resource-tabs-compact-button", "tab-Traces-menu-item", "/traces/resource/api")]
    [DataRow("resource-tabs-compact-button", "tab-Console-menu-item", "/consolelogs/resource/api")]
    public async Task FullCanvas_TabMenuNavigationOpensContentBeforeDestinationRenders(string buttonClass, string menuItemId, string expectedPath)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/consolelogs/resource/api");
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        await cut.InvokeAsync(() => cut.Instance.SetOverflowTabs(["tab-Traces", "tab-Console"]));
        var menuItem = header.FindComponents<AspireMenuButton>()
            .Single(b => b.Instance.ButtonClass == buttonClass)
            .Instance.ItemsProvider().Single(item => item.Id == menuItemId);

        await header.InvokeAsync(menuItem.OnClick!);

        Assert.AreEqual(expectedPath, "/" + navigation.ToBaseRelativePath(navigation.Uri));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
        Assert.IsEmpty(JSInterop.Invocations["startPaneSelectionReveal"]);
    }

    [TestMethod]
    public void FullCanvas_ViewportChangeExitsToNormalDrawerAndDoesNotReenter()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var mobile = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop,
            new TestDashboardClient(isEnabled: true, initialResources: [ModelTestHelpers.CreateResource("cache")],
                resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/cache");
        var cut = Render<CascadingValue<ViewportInformation>>(builder =>
            builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        var layout = cut.FindComponent<ResourcesLayout>().Instance;
        cut.WaitForAssertion(() => Assert.IsTrue(layout.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        cut.Render(builder => builder.Add(p => p.Value, mobile).AddChildContent<ResourcesLayout>());
        Assert.AreSame(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.IsEmpty(cut.FindAll(".resource-pane-canvas-toggle,.pane-full-canvas,.pane-selection-reveal,.pane-motion-enabled"));
        Assert.IsTrue(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreSequenceEqual(["cache"], layout.SelectedResourceNames);
        cut.Find(".resource-pane-open-button").Click();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.ContainsSingle(cut.FindAll($"[aria-label='{Resources.Layout.ResourcePaneClose}']"));

        cut.Render(builder => builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.IsEmpty(cut.FindAll(".resource-pane-canvas-toggle"));
        Assert.IsEmpty(cut.FindAll(".pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [TestMethod]
    [DataRow("complete")]
    [DataRow("navigate")]
    [DataRow("reverse")]
    [DataRow("resize")]
    public async Task FullCanvas_SelectionRevealOwnsOnlyItsCurrentNavigation(string interruption)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsEmpty(JSInterop.Invocations["startPaneSelectionReveal"]);
        ResourceSetupHelpers.ToggleResourceList(cut);
        var fitCalls = JSInterop.Invocations["fitPaneToActions"].Count;
        cut.Find("[data-resource-name='api'] .resource-row-link").Click();
        cut.Render();
        var target = navigation.Uri;
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-selection-reveal"));
        Assert.AreEqual("true", cut.Find(".resource-content").GetAttribute("aria-hidden"));
        Assert.ContainsSingle(JSInterop.Invocations["startPaneSelectionReveal"]);
        Assert.AreEqual(fitCalls, JSInterop.Invocations["fitPaneToActions"].Count);

        switch (interruption)
        {
            case "navigate":
                navigation.NavigateTo("/resources/cache");
                cut.Render();
                break;
            case "reverse":
                ResourceSetupHelpers.ToggleResourceList(cut);
                break;
            case "resize":
                await cut.InvokeAsync(() => cut.Instance.SetPaneWidthAsync(440));
                break;
        }

        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(target));
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(target));
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-selection-reveal"));
            Assert.AreEqual(interruption == "reverse", cut.Find(".resource-content").HasAttribute("inert"));
            Assert.AreEqual(interruption == "complete" ? 1 : 0, JSInterop.Invocations["focusPaneSelectionReveal"].Count);
            Assert.AreSequenceEqual(interruption == "navigate" ? ["cache"] : ["api"], cut.Instance.SelectedResourceNames);
            Assert.AreEqual(fitCalls, JSInterop.Invocations["fitPaneToActions"].Count);
        });
    }

    [TestMethod]
    public void SelectedResource_FooterOnlyHoldsPageStatus()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames));
        // No page has put content in the status bar, so it has nothing to show and CSS hides it.
        var footer = cut.Find(".resource-workspace-foot");
        Assert.AreEqual(cut.Find(".resources-layout"), footer.ParentElement);
        var pageStatus = Assert.ContainsSingle(footer.Children);
        Assert.AreEqual("resource-footer-page-status", pageStatus.ClassName);
        Assert.IsEmpty(pageStatus.Children);
    }

    [TestMethod]
    public void Narrow_SelectedResourceHasNoFooter()
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames));
        Assert.IsEmpty(cut.FindAll("footer"));
    }

    [TestMethod]
    public void AppHostTagsParticipateInGroupingWithoutUserTags()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var name = KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Tag;
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", properties: new()
                {
                    [name] = new(name, Value.ForList(Value.ForString("Backend"), Value.ForString("API")), false, null, 0, null, false)
                }),
                ModelTestHelpers.CreateResource("cache")
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["Tags:API", "Tags:Backend", "Tags:"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));
        Assert.AreSequenceEqual(["api", "api", "cache"], cut.FindAll(".resource-tag-group .resource-row-name").Select(n => n.TextContent.Trim()));
        Assert.AreSequenceEqual(new[] { "API", "Backend" }.Select(ColorGenerator.TagInstance.GetColorVariableByKey),
            cut.FindComponents<FluentIcon<Microsoft.FluentUI.AspNetCore.Components.Icons.Filled.Size16.Tag>>()
                .Select(icon => icon.Instance.CustomColor));
        Assert.IsEmpty(Services.GetRequiredService<ResourceTagStore>().GetAllTags());
    }

    [TestMethod]
    [DataRow("Tags")]
    [DataRow("ResourceType")]
    public void Grouping_ParametersJoinTagGroupsAndKeepTheirSectionOtherwise(string grouping)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var name = KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Tag;
        Dictionary<string, ResourcePropertyViewModel> Tags(params string[] tags) => new()
        {
            [name] = new(name, Value.ForList([.. tags.Select(Value.ForString)]), false, null, 0, null, false)
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: "Project", properties: Tags("Backend")),
                ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter, properties: Tags("Backend")),
                ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.IsNotEmpty(cut.FindAll(".resource-tag-group")));
        var groups = cut.FindAll(".resource-tag-group").Select(g => (
            g.GetAttribute("data-resource-group-key"),
            string.Join(", ", g.QuerySelectorAll(".resource-row-name").Select(n => n.TextContent.Trim())))).ToList();
        var sections = cut.FindAll(".resource-pane-section-header .resource-tag-name").Select(s => s.TextContent.Trim()).ToList();
        if (grouping == "Tags")
        {
            // A parameter shows with the resources that share its tags, after them. Untagged ones are with the untagged.
            Assert.AreSequenceEqual([("Tags:Backend", "api, api-key"), ("Tags:", "theme")], groups);
            Assert.IsEmpty(sections);
        }
        else
        {
            // Other groupings are about resources: the parameters stay in their own section rather than disappearing.
            Assert.AreSequenceEqual([("ResourceType:Project", "api")], groups);
            Assert.AreSequenceEqual(["Parameters"], sections);
            Assert.AreSequenceEqual(
                ["api-key", "theme"],
                cut.FindAll(".resource-pane-section-header ~ .resource-row .resource-row-name").Select(n => n.TextContent.Trim()));
        }
    }

    [TestMethod]
    [DataRow("None")]
    [DataRow("ResourceType")]
    public void ParametersSection_SelectsAllParametersIndependentlyOfCollapse(string grouping)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: "Project"),
                ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter),
                ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        const string toggle = ".resource-pane-section-header [role='button'][aria-label='Expand or collapse Parameters']";
        const string link = ".resource-pane-section-header a[aria-label='Parameters, 2 parameters']";

        cut.WaitForAssertion(() => Assert.AreEqual("true", cut.Find(toggle).GetAttribute("aria-expanded")));
        cut.Find(toggle).Click();
        Assert.AreEqual("false", cut.Find(toggle).GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".resource-row-kind-parameter"));
        Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);

        cut.Find(link).Click();
        cut.Render();
        Assert.AreSequenceEqual(["api-key", "theme"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("true", cut.Find(link).GetAttribute("aria-current"));
        Assert.AreEqual("false", cut.Find(toggle).GetAttribute("aria-expanded"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ParametersSection_ModifierClickClearsRememberedSelection(bool useCommand)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var stored = new ConcurrentDictionary<string, object?>();
        var sessionStorage = new TestSessionStorage
        {
            OnGetAsync = key => (stored.TryGetValue(key, out var value), value),
            OnSetAsync = (key, value) => stored[key] = value
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter),
                ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<ISessionStorage>(sessionStorage));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping
            ? (true, nameof(ResourcePaneGrouping.None))
            : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        const string link = ".resource-pane-section-header a[aria-label='Parameters, 2 parameters']";
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames));

        await cut.Find(link).ClickAsync(new MouseEventArgs());
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.AreSequenceEqual(["api-key", "theme"], Assert.IsExactInstanceOfType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        await cut.Find(link).ClickAsync(new MouseEventArgs { CtrlKey = !useCommand, MetaKey = useCommand });
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(Assert.IsExactInstanceOfType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources]));
            Assert.AreEqual(DashboardUrls.ResourceOverviewUrl(), new Uri(navigation.Uri).PathAndQuery);
            Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        });
    }

    [TestMethod]
    [DataRow(nameof(ResourcePaneGrouping.ResourceType), false)]
    [DataRow(nameof(ResourcePaneGrouping.ResourceType), true)]
    [DataRow(nameof(ResourcePaneGrouping.State), false)]
    [DataRow(nameof(ResourcePaneGrouping.State), true)]
    public async Task ParametersSection_ShiftClickSelectsOnlyVisibleRange(string grouping, bool collapseParameters)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter),
                ModelTestHelpers.CreateResource("theme", resourceType: KnownResourceTypes.Parameter)
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.Find(".resource-pane-section-header a[aria-label='Parameters, 2 parameters']").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.AreSequenceEqual(["api-key", "theme"], cut.Instance.SelectedResourceNames);

        if (collapseParameters)
        {
            await cut.Find(".resource-pane-section-header [role='button'][aria-label='Expand or collapse Parameters']").ClickAsync(new MouseEventArgs());
            Assert.IsEmpty(cut.FindAll(".resource-row-kind-parameter"));
        }

        await cut.Find(".resource-row-link[aria-label='api']").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();
        Assert.AreSequenceEqual(collapseParameters ? ["api"] : ["api", "worker", "api-key", "theme"], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    [DataRow("Tags", "Tags:A new group")]
    [DataRow("ResourceType", "ResourceType:AAA")]
    [DataRow("State", "State:Building")]
    public async Task AppHost_GroupMovesPreserveMembershipAndNewGroupsUseDefaultOrder(string grouping, string newGroupKey)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited),
                ModelTestHelpers.CreateResource("worker", resourceType: "Executable")
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Alpha");
        await tags.AddTagAsync("cache", "Beta");
        await tags.AddTagAsync("api", "Untagged");
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var originalKeys = GetKeys();
        var memberships = cut.FindAll(".resource-tag-group").ToDictionary(group => group.GetAttribute("data-resource-group-key")!,
            group => group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()).ToArray());
        var movedKey = originalKeys[^1];
        var targetKey = originalKeys[0];
        Assert.AreEqual(originalKeys.Length, cut.FindAll("[data-resource-group-drag-handle]").Count);
        Assert.AreEqual("true", cut.Find(".resource-pane-list").GetAttribute("data-group-reorder-enabled"));
        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        var expectedKeys = new[] { movedKey }.Concat(originalKeys[..^1]).ToArray();
        Assert.AreSequenceEqual(expectedKeys, GetKeys());
        AssertEx.All(memberships, pair => Assert.AreSequenceEqual(pair.Value,
            GetGroup(pair.Key).QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim())));
        Assert.AreSequenceEqual(["Alpha", "Untagged"], tags.GetTags("api"));
        Assert.AreSequenceEqual(["Beta"], tags.GetTags("cache"));

        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        Assert.AreSequenceEqual(expectedKeys, GetKeys());

        GetGroup(movedKey).QuerySelector(".resource-row-toggle")!.Click();
        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: true)));
        Assert.IsEmpty(GetGroup(movedKey).QuerySelectorAll(".resource-row"));
        Assert.AreEqual("false", GetGroup(movedKey).QuerySelector(".resource-row-toggle")!.GetAttribute("aria-expanded"));
        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        GetGroup(movedKey).QuerySelector(".resource-row-toggle")!.Click();

        var search = cut.FindComponent<FluentTextInput>();
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("api"));
        if (grouping == "Tags")
        {
            await tags.AddTagAsync("api", "A new group");
        }
        else
        {
            await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
                ModelTestHelpers.CreateResource("new-resource", state: KnownResourceState.Building, resourceType: "AAA"))]);
        }
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync(string.Empty));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(expectedKeys.Prepend(newGroupKey), GetKeys()));

        var menu = await OpenGroupingMenuAsync(cut);
        var otherMode = grouping == "Tags" ? "ResourceType" : "Tags";
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{otherMode}").OnClick!);
        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        await cut.Find("#resourcePaneGroupingButton").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{grouping}").OnClick!);
        Assert.AreSequenceEqual(expectedKeys.Prepend(newGroupKey), GetKeys());

        string[] GetKeys() => cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("data-resource-group-key")!).ToArray();
        AngleSharp.Dom.IElement GetGroup(string key) => cut.FindAll(".resource-tag-group").Single(group => group.GetAttribute("data-resource-group-key") == key);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AppHost_ReorderReadFailureWarnsAndPreservesOrderAndAnnouncement(bool groupReorder)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited)
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        var grouping = groupReorder ? "State" : "None";
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var appName = Services.GetRequiredService<IOptions<DashboardOptions>>().Value.GetApplicationNameOrDefault();
        var storageKey = groupReorder ? BrowserStorageKeys.GroupOrderKey(appName) : BrowserStorageKeys.ResourceOrderKey(appName);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var toasts = Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var originalOrder = GetOrder();
        Assert.AreEqual(2, originalOrder.Length);
        var target = originalOrder[0];
        var source = originalOrder[1];

        Assert.IsTrue(await ReorderAsync(after: false));
        Assert.AreSequenceEqual([source, target], GetOrder());
        var announcement = GetAnnouncement();
        Assert.IsFalse(string.IsNullOrWhiteSpace(announcement));

        storage.IsReadFailed = key => key == storageKey;
        Assert.IsFalse(await ReorderAsync(after: true));
        toasts.WaitForAssertion(() =>
            Assert.AreEqual(Resources.Layout.BrowserStorageSaveFailed, Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance.Title));
        cut.Render();
        Assert.AreSequenceEqual([source, target], GetOrder());
        Assert.AreEqual(announcement, GetAnnouncement());

        Task<bool> ReorderAsync(bool after) => cut.InvokeAsync(() => groupReorder
            ? cut.Instance.ReorderGroupAsync(grouping, source, target, after)
            : cut.Instance.ReorderResourceAsync(source, target, after));

        string[] GetOrder()
        {
            var attribute = groupReorder ? "data-resource-group-key" : "data-resource-name";
            return cut.FindAll($".resource-pane-list [{attribute}]").Select(element => element.GetAttribute(attribute)!).ToArray();
        }

        string GetAnnouncement() => cut.Find(".resource-pane-list [role='status'][aria-live='polite']").TextContent;
    }

    [TestMethod]
    [DataRow("Search")]
    [DataRow("types")]
    [DataRow("states")]
    [DataRow("health")]
    public async Task AppHost_GroupReorderingRequiresClearSearchAndFilters(string filter)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited)
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "State") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-group-drag-handle]").Count));
        var originalKeys = GetGroupKeys();
        Func<Task> reset;
        if (filter == "Search")
        {
            var search = cut.FindComponent<FluentTextInput>();
            await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("a"));
            reset = () => search.Instance.ValueChanged.InvokeAsync(string.Empty);
        }
        else
        {
            var filterPopover = OpenFilter(cut);
            await SetAllFilterValuesAsync(cut, filterPopover, filter, isVisible: false);
            reset = () => SetAllFilterValuesAsync(cut, filterPopover, filter, isVisible: true);
        }

        Assert.AreEqual("false", cut.Find(".resource-pane-list").GetAttribute("data-group-reorder-enabled"));
        Assert.IsEmpty(cut.FindAll("[data-resource-group-drag-handle]"));
        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync("State", "State:Running", "State:Exited", after: false)));
        await cut.InvokeAsync(reset);
        Assert.AreEqual(2, cut.FindAll("[data-resource-group-drag-handle]").Count);
        Assert.AreSequenceEqual(originalKeys, GetGroupKeys());

        string?[] GetGroupKeys() => cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("data-resource-group-key")).ToArray();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AppHost_ResourceLinksHaveAccessibleMetadataInsteadOfHoverTooltips(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running, properties: new()
            {
                [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString("Persistent"), false, null, 0, null, false)
            })], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, collapsed) : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        if (collapsed)
        {
            await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        }

        Assert.AreSequenceEqual(
            [
                ("cache", "Running; Container (persistent); Health state: Healthy", (string?)null)
            ],
            cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => (
                link.GetAttribute("aria-label"), link.GetAttribute("aria-description"), link.GetAttribute("data-tooltip"))));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Standalone_SourceLinksHaveAccessibleNamesInsteadOfHoverTooltips(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key switch
        {
            BrowserStorageKeys.ResourcePaneCollapsed => (true, collapsed),
            BrowserStorageKeys.ResourceListDensity => (true, nameof(ResourceListDensity.Compact)),
            _ => (false, null)
        };
        await AddTelemetryAsync("api");
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        if (collapsed)
        {
            await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        }

        Assert.AreSequenceEqual(
            [
                ("All sources", "1 telemetry source", (string?)null),
                ("api", "Telemetry sources; Structured logs", null)
            ],
            cut.FindAll(".resource-row-link").Select(link => (
                link.GetAttribute("aria-label"), link.GetAttribute("aria-description"), link.GetAttribute("data-tooltip"))));
        var sourceRow = cut.Find(".resource-row-kind-telemetry");
        Assert.AreEqual("api", sourceRow.QuerySelector(".resource-row-name")!.TextContent);
        Assert.IsEmpty(sourceRow.QuerySelectorAll(".resource-row-sub"));
    }

    // The pane used to have a toggle for each kind of item, stored as a list such as "Resources,Parameters". Telemetry
    // sources, off by default then, stay hidden for someone who never turned them on. Without a stored value they're
    // listed, like everything the filter starts with.
    [TestMethod]
    [DataRow(null, true)]
    [DataRow("Resources,Parameters", false)]
    [DataRow("Resources,Parameters,TelemetrySources", true)]
    public async Task AppHost_TelemetryOnlyResourcesAreListedUnlessFilteredOut(string? storedKinds, bool initiallyListed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        await AddTelemetryAsync("browser");
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneKinds && storedKinds is not null ? (true, storedKinds) : (false, null);
        var stored = new Dictionary<string, object?>();
        storage.OnSetUnprotectedAsync = (key, value) => stored[key] = value;

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        string[] listed = initiallyListed ? ["cache", "browser"] : ["cache"];
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(listed, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));
        Assert.AreEqual(initiallyListed ? "1 resource, 1 telemetry source" : "1 resource", GetAllResourcesCountText(cut));

        // The filter's "Telemetry sources" option changes it, and the choice is remembered.
        var filter = OpenFilter(cut);
        var option = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
        Assert.AreEqual(initiallyListed, option.Instance.Value);
        await cut.InvokeAsync(() => option.Instance.ValueChanged.InvokeAsync(!initiallyListed));

        string[] toggled = initiallyListed ? ["cache"] : ["cache", "browser"];
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(toggled, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));
        Assert.AreEqual(initiallyListed ? string.Empty : "TelemetrySources", stored[BrowserStorageKeys.ResourcePaneKinds]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AppHost_TelemetrySourcesChoiceDuringStartupOverridesSavedSnapshot(bool resetFilter)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        await AddTelemetryAsync("cache");
        await AddTelemetryAsync("browser");
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneKinds, resetFilter ? string.Empty : "TelemetrySources");
        var viewPreferenceRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseViewPreference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.OnBeforeGetUnprotectedAsync = key =>
        {
            if (key == BrowserStorageKeys.GroupOverview)
            {
                viewPreferenceRead.TrySetResult();
                return releaseViewPreference.Task;
            }

            return Task.CompletedTask;
        };

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        IRenderedComponent<ResourcePaneFilter> filter;
        try
        {
            await viewPreferenceRead.Task.WaitAsync(DefaultWaitTimeout);
            Assert.IsFalse(cut.Instance.IsLoaded);
            filter = OpenFilter(cut);
            var option = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
            Assert.IsTrue(option.Instance.Value);
            await cut.InvokeAsync(() => option.Instance.ValueChanged.InvokeAsync(false));
            if (resetFilter)
            {
                await cut.Find(".filter-popover-reset").ClickAsync(new MouseEventArgs());
            }
        }
        finally
        {
            releaseViewPreference.TrySetResult();
        }

        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var currentOption = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
        Assert.AreEqual(resetFilter, currentOption.Instance.Value);
        string[] expected = resetFilter ? ["cache", "browser"] : ["cache"];
        Assert.AreSequenceEqual(expected, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label")));
        Assert.AreSequenceEqual(expected.Order(StringComparer.Ordinal), cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order(StringComparer.Ordinal));
        var saved = await storage.GetUnprotectedAsync<string>(BrowserStorageKeys.ResourcePaneKinds);
        Assert.IsTrue(saved.Success);
        Assert.AreEqual(resetFilter ? "TelemetrySources" : string.Empty, saved.Value);
    }

    [TestMethod]
    public async Task AppHost_CountsResourcesAndParametersSeparately()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter)
            ],
            resourceChannelProvider: () => channel));

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        // In the two-line densities a parameter row has no type: its kind is clear from its icon and section.
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api", "worker"], cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")));
            var parameter = cut.Find(".resource-row-kind-parameter");
            Assert.AreEqual("parameter", parameter.GetAttribute("data-resource-name"));
            Assert.IsEmpty(parameter.QuerySelectorAll(".resource-row-type"));
            Assert.EndsWith("Parameter", parameter.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.AreEqual("2 resources, 1 parameter", GetAllResourcesCountText(cut));
        });
    }

    [TestMethod]
    public async Task AppHost_DefaultResourceOrderSortsLateResourcesByTypeThenName()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("worker", resourceType: "Project"),
                ModelTestHelpers.CreateResource("frontend", resourceType: "Project")
            ], resourceChannelProvider: () => channel));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["frontend", "worker"], GetNames()));

        await channel.Writer.WriteAsync(
        [
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("proxy", resourceType: "Project")),
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("redis", resourceType: "Container"))
        ]);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["redis", "frontend", "proxy", "worker"], GetNames()));

        string?[] GetNames() => cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [TestMethod]
    public async Task AppHost_ReorderingPreservesHierarchyAndNewSiblingsUseDefaultOrder()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("root"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("a", properties: new()
                {
                    [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("root"), false, null, 0, null, false)
                }),
                ModelTestHelpers.CreateResource("b", properties: new()
                {
                    [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("root"), false, null, 0, null, false)
                })
            ], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var toasts = Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["root", "a", "b", "worker"], GetNames()));

        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("b", "a", after: false)));
        Assert.AreSequenceEqual(["root", "b", "a", "worker"], GetNames());
        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("a", "b", after: true)));
        Assert.IsEmpty(toasts.FindComponents<FluentToast>());
        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("a", "worker", after: true)));
        Assert.AreEqual(Resources.Layout.ResourcePaneReorderUnavailable, Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance.Title);
        Assert.AreSequenceEqual(["root", "b", "a", "worker"], GetNames());

        Assert.IsEmpty(cut.FindAll("[data-resource-name='root'] .resource-row-child-count"));
        cut.Find("[data-resource-name='root'] .resource-row-toggle").Click();
        Assert.AreSequenceEqual(["root", "worker"], GetNames());
        // A collapsed parent says how many rows it hides.
        var childCount = cut.Find("[data-resource-name='root'] .resource-row-child-count");
        Assert.AreEqual("2", childCount.TextContent);
        Assert.AreEqual(string.Format(System.Globalization.CultureInfo.CurrentCulture, Resources.Layout.ResourcePaneNestedCount, 2), childCount.GetAttribute("data-tooltip"));
        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("worker", "root", after: false)));
        cut.Find("[data-resource-name='root'] .resource-row-toggle").Click();
        Assert.AreSequenceEqual(["worker", "root", "b", "a"], GetNames());
        Assert.IsEmpty(cut.FindAll("[data-resource-name='root'] .resource-row-child-count"));

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("0", properties: new()
        {
            [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("root"), false, null, 0, null, false)
        }))]);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["worker", "root", "0", "b", "a"], GetNames()));

        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [TestMethod]
    public async Task GroupingMenu_ExpandsAndCollapsesAllNestedResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("root"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("a", properties: new()
                {
                    [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("root"), false, null, 0, null, false)
                }),
                ModelTestHelpers.CreateResource("b", properties: new()
                {
                    [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("worker"), false, null, 0, null, false)
                })
            ], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["root", "a", "worker", "b"], GetNames()));

        var items = GetNestingItems();
        Assert.AreSequenceEqual([(Resources.Resources.ResourceExpandAllChildren, true), (Resources.Resources.ResourceCollapseAllChildren, false)],
            items.Select(item => (item.Text, item.IsDisabled)));
        await cut.InvokeAsync(items[1].OnClick!);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["root", "worker"], GetNames()));

        // Only one parent collapsed: both items apply.
        cut.Find("[data-resource-name='worker'] .resource-row-toggle").Click();
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["root", "worker", "b"], GetNames()));
        Assert.AreSequenceEqual([false, false], GetNestingItems().Select(item => item.IsDisabled));

        await cut.InvokeAsync(GetNestingItems()[0].OnClick!);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["root", "a", "worker", "b"], GetNames()));

        // Grouped lists don't nest children under their parents, so the items aren't offered.
        var grouping = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.MenuButtonId == "resourcePaneGroupingButton");
        await cut.InvokeAsync(grouping.Instance.ItemsProvider().Single(item => item.Id == $"resource-grouping-{ResourcePaneGrouping.ResourceType}").OnClick!);
        Assert.AreSequenceEqual(System.Enum.GetValues<ResourcePaneGrouping>().Select(value => $"resource-grouping-{value}"),
            grouping.Instance.ItemsProvider().Where(item => !item.IsHeader).Select(item => item.Id));

        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();

        List<MenuButtonItem> GetNestingItems()
        {
            var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.MenuButtonId == "resourcePaneGroupingButton");
            var menuItems = menu.Instance.ItemsProvider().ToList();
            // The nesting items follow the grouping choices in their own titled section.
            var divider = menuItems.FindIndex(item => item.IsDivider);
            Assert.AreEqual(5, divider);
            Assert.AreSequenceEqual([Resources.Layout.ResourcePaneGrouping, Resources.Layout.ResourcePaneChildResources],
                menuItems.Where(item => item.IsHeader).Select(item => item.Text));
            Assert.IsTrue(menuItems[divider + 1].IsHeader);
            return menuItems.Skip(divider + 2).ToList();
        }
    }

    [TestMethod]
    public async Task FilterPopover_ShowHiddenResourcesListsThemUntilReset()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var stored = new ConcurrentDictionary<string, object?>();
        var sessionStorage = new TestSessionStorage
        {
            OnGetAsync = key => (stored.TryGetValue(key, out var value), value),
            OnSetAsync = (key, value) => stored[key] = value
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("hidden-flag", hidden: true)
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<ISessionStorage>(sessionStorage));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], GetNames()));

        var filter = OpenFilter(cut);
        Assert.IsFalse(GetShowHidden().Instance.Value);
        Assert.IsFalse(GetShowHidden().Instance.Disabled);
        Assert.AreEqual("1", filter.Find(".resource-filter-show-hidden .filter-count").TextContent.Trim());
        Assert.IsTrue(filter.Find(".filter-popover-reset").HasAttribute("disabled"));

        await cut.InvokeAsync(() => GetShowHidden().Instance.ValueChanged.InvokeAsync(true));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "hidden-flag"], GetNames()));
        Assert.IsTrue(GetShowHidden().Instance.Value);
        Assert.AreEqual(true, stored[BrowserStorageKeys.ResourcesShowHiddenResources]);

        // Reset returns every filter to its default, and hidden resources are hidden by default.
        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], GetNames()));
        Assert.IsFalse(cut.Instance.ShowHiddenResources);
        Assert.AreEqual(false, stored[BrowserStorageKeys.ResourcesShowHiddenResources]);

        IRenderedComponent<FluentCheckbox> GetShowHidden() => filter.FindComponents<FluentCheckbox>()
            .Single(box => box.Instance.Class?.Contains("resource-filter-show-hidden-checkbox", StringComparison.Ordinal) == true);
        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [TestMethod]
    public async Task CompactDensity_ShowsOneLineWithTypeAndStateColumns()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running, resourceType: "Container", properties: new()
                {
                    [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString("Persistent"), false, null, 0, null, false)
                })
            ], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        // The setting applies right away, without reloading the page.
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-name] .resource-row-sub").Count));
        Assert.IsEmpty(cut.FindAll(".resource-row-meta"));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Compact));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-pane-list.density-compact")));
        AssertCompactRows();
        Assert.IsEmpty(cut.FindAll("[data-resource-name='api'] .persistent-container-badge"));
        Assert.ContainsSingle(cut.FindAll("[data-resource-name='cache'] .persistent-container-badge"));
        Assert.AreEqual("Running; Project; Health state: Healthy", cut.Find("[data-resource-name='api'] .resource-row-link").GetAttribute("aria-description"));

        // The expanded resource list keeps the same single-line identity next to its metadata columns.
        ResourceSetupHelpers.ToggleResourceList(cut);
        AssertCompactRows();

        // One line per resource: the name, then the type and state columns, with no second line of state text.
        void AssertCompactRows()
        {
            Assert.IsEmpty(cut.FindAll("[data-resource-name] .resource-row-sub"));
            Assert.AreEqual("Project", Assert.ContainsSingle(cut.FindAll("[data-resource-name='api'] .resource-row-meta .resource-row-type")).TextContent);
            var cacheType = Assert.ContainsSingle(cut.FindAll("[data-resource-name='cache'] .resource-row-meta .resource-row-type"));
            Assert.AreEqual("Container (persistent)", cacheType.TextContent);
            Assert.IsTrue(cacheType.ClassList.Contains("resource-row-type-persistent"));
            Assert.AreSequenceEqual(["Running", "Running"],
                cut.FindAll("[data-resource-name] .resource-row-meta-state").Select(state => state.GetAttribute("data-tooltip")));
        }
    }

    [TestMethod]
    public async Task TerminalTab_NavigatesWithinTheSelectionAndFallsBackForNonTerminalResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                TerminalSetupHelpers.CreateTerminalResource("shell"),
                TerminalSetupHelpers.CreateTerminalResource("other-shell"),
                ModelTestHelpers.CreateResource("api")
            ], resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("shell"));
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Terminal));
        await header.Find("#tab-Terminal").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/terminals/resource/shell", navigation.Uri);
        cut.Render();
        Assert.AreEqual("page", header.Find("#tab-Terminal").GetAttribute("aria-current"));

        cut.Find(".resource-row-link[aria-label='other-shell']").Click();
        Assert.AreEqual("http://localhost/terminals/resource/other-shell", navigation.Uri);
        cut.Render();
        Assert.AreSequenceEqual(["other-shell"], cut.Instance.SelectedResourceNames);

        cut.Find(".resource-row-link[aria-label='api']").Click();
        Assert.AreEqual("http://localhost/resources/api", navigation.Uri);
        cut.Render();
        Assert.IsFalse(cut.Instance.IsTabAvailable(ResourceTab.Terminal));
        // Another resource has a terminal, so the tab stays and opens the Terminals page instead.
        var terminalTab = header.Find("#tab-Terminal");
        Assert.AreEqual("Terminals", terminalTab.TextContent.Trim());
        Assert.AreEqual("/terminals", terminalTab.GetAttribute("href"));
    }

    [TestMethod]
    public async Task TerminalTab_AndOverviewPreservePaneQueryAndFragment()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/shell?pane=tags#output");
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await header.Find("#tab-Terminal").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/terminals/resource/shell?pane=tags#output", navigation.Uri);
        cut.Render();
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/resources/shell?pane=tags#output", navigation.Uri);
    }

    [TestMethod]
    public void Tabs_KeepOverviewForAResourceThatIsNotFound()
    {
        // A replica that was replaced leaves its pages' URLs behind. Its overview says it wasn't found, so the tab stays
        // as the way back to it from the resource's console logs.
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api-replaced"));

        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["tab-Overview", "tab-Console", "tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.Id)));
    }

    [TestMethod]
    public void Header_MissingReplica_LinksToTheReplicasThatReplacedIt()
    {
        // Restarting the app replaces a replica ("api-old") with ones under new suffixes. The page left open on the old
        // name says it wasn't found and links to the replicas of the same resource that run now, on the same tab.
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource(resourceName: "api-new1", displayName: "api"),
                ModelTestHelpers.CreateResource(resourceName: "api-new2", displayName: "api"),
                // Not a replica of "api": its name is its display name.
                ModelTestHelpers.CreateResource(resourceName: "api-gateway", displayName: "api-gateway")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api-old"));

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            var link = cut.Find(".resource-header-meta a");
            Assert.AreEqual("Show api", link.TextContent);
            Assert.AreEqual(ResourcesLayout.GetTabUrl(ResourceTab.Console, ["api-new1", "api-new2"]), link.GetAttribute("href"));
        });
    }

    [TestMethod]
    public async Task Tabs_ShowTheSelectionsPagesAsLinksAndNeverDisableThoseWithoutTelemetry()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.AddResourceSelection(DashboardUrls.ConsoleLogsUrl(), ["api", "worker"]));

        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["tab-Overview", "tab-Console", "tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.Id)));
        // Each tab links to its page for the selection, so it can be opened in a new browser tab.
        Assert.AreSequenceEqual(
            [
                ResourcesLayout.GetTabUrl(ResourceTab.Overview, ["api", "worker"]),
                ResourcesLayout.GetTabUrl(ResourceTab.Console, ["api", "worker"]),
                ResourcesLayout.GetTabUrl(ResourceTab.StructuredLogs, ["api", "worker"]),
                ResourcesLayout.GetTabUrl(ResourceTab.Traces, ["api", "worker"]),
                ResourcesLayout.GetTabUrl(ResourceTab.Metrics, ["api", "worker"])
            ],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.GetAttribute("href")));
        Assert.AreSequenceEqual(["tab-Console"], header.FindAll(".resources-tab-header a[aria-current='page']").Select(t => t.Id));
        // The resources send no telemetry, so their telemetry tabs are flagged unavailable but stay enabled.
        Assert.AreSequenceEqual(
            ["tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a[data-tooltip]").Select(t => t.Id));

        // Selecting an unavailable tab still navigates.
        await header.Find("#tab-Traces").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/traces?resource=api&resource=worker", navigation.Uri);
        cut.Render();

        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/resources?resource=api&resource=worker", navigation.Uri);
    }

    [TestMethod]
    public async Task Tabs_ModifiedClickLeavesTheLinkToTheBrowser()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // A click with a modifier opens the link in a new browser tab or window, so the layout doesn't navigate.
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { CtrlKey = true });
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { ShiftKey = true });
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { MetaKey = true });
        Assert.AreEqual("http://localhost/resources/api", navigation.Uri);

        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs());
        Assert.AreEqual("http://localhost/consolelogs/resource/api", navigation.Uri);
    }

    [TestMethod]
    [DataRow("Stop")]
    [DataRow("")]
    [DataRow("UnknownCommandIcon")]
    public void RowActions_DoNotRecolorSharedCommandIcons(string iconName)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var command = new CommandViewModel("resource-stop", CommandViewModelState.Enabled, "Stop", "Stop resource", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: iconName, iconVariant: IconVariant.Filled);
        var resource = ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands: [command]);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [resource],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var icon = Services.GetRequiredService<IconResolver>().ResolveHighlightedCommandIcon(command.IconName, command.IconVariant);
        var preview = Render<FluentIcon<Icon>>(builder => builder.Add(component => component.Value, icon));
        var originalStyle = preview.Find("svg").GetAttribute("style");

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-row-highlighted")));
        preview.Render();
        Assert.AreEqual(originalStyle, preview.Find("svg").GetAttribute("style"));

        using var gridActions = Render<ResourceActions>(builder => builder
            .AddCascadingValue(viewport)
            .Add(component => component.Resource, resource)
            .Add(component => component.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>(StringComparers.ResourceName) { [resource.Name] = resource })
            .Add(component => component.MaxHighlightedCount, 1)
            .Add(component => component.CommandSelected, EventCallback<CommandViewModel>.Empty)
            .Add(component => component.OnViewDetails, EventCallback<string?>.Empty)
            .Add(component => component.IsCommandExecuting, (_, _) => false));
        preview.Render();
        Assert.AreEqual(originalStyle, preview.Find("svg").GetAttribute("style"));

        using var overview = Render<FluentStack>(builder => builder.AddChildContent(
            cut.Instance.RenderResourceActions(resource, showLabels: true, row: null)));
        preview.Render();
        Assert.AreEqual(originalStyle, preview.Find("svg").GetAttribute("style"));

        cut.Render();
        preview.Render();
        Assert.AreEqual(originalStyle, preview.Find("svg").GetAttribute("style"));
    }

    [TestMethod]
    public async Task RowActions_RunHighlightedCommandsAndOfferTheResourceMenu()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var executed = new List<(string Resource, string Command)>();
        var stop = new CommandViewModel("resource-stop", CommandViewModelState.Enabled, "Stop", "Stop resource", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "Stop", iconVariant: IconVariant.Filled);
        var other = new CommandViewModel("custom", CommandViewModelState.Enabled, "Custom command", "", confirmationMessage: "", argumentInputs: [], isHighlighted: false, iconName: string.Empty, iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands: [stop, other])],
            resourceChannelProvider: () => channel,
            executeResourceCommand: (resource, _, command, _, _) =>
            {
                executed.Add((resource, command.Name));
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll("[data-resource-name='api'] .resource-row-actions")));

        // The actions are on the rows and in the overview, not above the resource's other pages.
        Assert.IsEmpty(cut.FindAll(".resource-header .resource-actions"));
        var stopButton = Assert.ContainsSingle(cut.FindAll("[data-resource-name='api'] .resource-row-actions fluent-button[aria-label='Stop api']"));
        await cut.InvokeAsync(() => stopButton.Click());
        cut.WaitForAssertion(() => Assert.AreSequenceEqual([("api", "resource-stop")], executed));

        var menuButton = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api");
        Assert.Contains(item => item.Text == "Custom command", menuButton.Instance.ItemsProvider());
    }

    [TestMethod]
    public async Task TagActions_ExecuteOnlyEligibleResourcesFromWhenTheMenuOpened()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var executed = new ConcurrentQueue<string>();
        static CommandViewModel Stop(CommandViewModelState state) =>
            new(CommandViewModel.StopCommand, state, "Stop", "", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular);
        var enabled = Stop(CommandViewModelState.Enabled);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", commands: [enabled]),
                ModelTestHelpers.CreateResource("worker", commands: [Stop(CommandViewModelState.Disabled)]),
                ModelTestHelpers.CreateResource("setting", resourceType: KnownResourceTypes.Parameter, commands:
                [
                    new CommandViewModel(CommandViewModel.SetParameterCommand, CommandViewModelState.Enabled, "Set parameter", "",
                        confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular)
                ]),
                ModelTestHelpers.CreateResource("cache", commands: [enabled])
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (resource, _, _, _, _) =>
            {
                executed.Enqueue(resource);
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("setting", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("cache"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        const string backendGroup = ".resource-tag-group[aria-label='Backend']";
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll($"{backendGroup} .resource-tag-action")));
        Assert.AreEqual("1", cut.Find(".untagged .resource-tag-count").TextContent);
        Assert.ContainsSingle(cut.FindAll(".untagged .resource-tag-action"));

        var trigger = cut.Find($"{backendGroup} .resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        var command = Assert.ContainsSingle(item => !item.IsHeader, menu.Instance.Items);
        Assert.AreEqual("Stop", command.Text);
        Assert.AreEqual("1 of 3", command.Description);
        Assert.IsFalse(command.IsDisabled);

        await cut.InvokeAsync(() => tags.AddTagAsync("cache", "Backend"));
        cut.WaitForAssertion(() => Assert.AreEqual("4", cut.Find($"{backendGroup} .resource-tag-count").TextContent));
        var openCommand = Assert.ContainsSingle(item => !item.IsHeader, menu.Instance.Items);
        await cut.InvokeAsync(openCommand.OnClick!);

        Assert.AreSequenceEqual(["api"], executed);
    }

    [TestMethod]
    [DataRow("None", "Resources", new[] { "api", "cache" })]
    [DataRow("ResourceType", "Project", new[] { "api" })]
    [DataRow("State", "Running", new[] { "api" })]
    public async Task GroupActions_RunCommandsForGroupMembers(string grouping, string groupName, string[] expected)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var executed = new ConcurrentQueue<string>();
        var refresh = new CommandViewModel("refresh", CommandViewModelState.Enabled, "Refresh", "",
            confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: "Project", state: KnownResourceState.Running, commands: [refresh]),
                ModelTestHelpers.CreateResource("cache", resourceType: "Container", state: KnownResourceState.Exited, commands: [refresh]),
                ModelTestHelpers.CreateResource("setting", resourceType: KnownResourceTypes.Parameter, commands: [refresh])
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (resource, _, _, _, _) =>
            {
                executed.Enqueue(resource);
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("cache"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        var trigger = cut.WaitForElement($".resource-pane-group[aria-label='{groupName}'] .resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        var action = Assert.ContainsSingle(item => !item.IsHeader, menu.Instance.Items);
        Assert.AreEqual("Refresh", action.Text);
        Assert.IsFalse(action.IsDisabled);
        await cut.InvokeAsync(action.OnClick!);

        Assert.AreSequenceEqual(expected, executed.Order());
    }

    [TestMethod]
    public async Task TagActions_RowCommandIsReenabledOnCompletionWithoutResourceUpdates()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var response = new TaskCompletionSource<ResourceCommandResponseViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new CommandViewModel("refresh", CommandViewModelState.Enabled, "Refresh", "",
            confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", commands: [command])],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (_, _, _, _, _) => response.Task));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        await Services.GetRequiredService<ResourceTagStore>().AddTagAsync("api", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        const string rowAction = "[data-resource-name='api'] .resource-row-actions fluent-button[aria-label='Refresh api']";
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(rowAction).HasAttribute("disabled")));

        var trigger = cut.Find(".resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        var action = Assert.ContainsSingle(item => !item.IsHeader, menu.Instance.Items);
        Task execution = null!;
        await cut.InvokeAsync(() => { execution = action.OnClick!(); });
        try
        {
            cut.WaitForAssertion(() => Assert.IsTrue(cut.Find(rowAction).HasAttribute("disabled")));
        }
        finally
        {
            response.SetResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
        }

        await execution.DefaultTimeout();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Find(rowAction).HasAttribute("disabled")));
    }

    [TestMethod]
    public async Task RowActions_ResolveTheirResourceByUniqueNameWhenADisplayNameMatchesAnotherResource()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var executed = new List<(string Resource, string Command)>();
        var stop = new CommandViewModel("resource-stop", CommandViewModelState.Enabled, "Stop", "Stop resource", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "Stop", iconVariant: IconVariant.Filled);
        // "worker-xyz" is shown as "api-abc", which is also the unique name of the resource shown as "api".
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("worker-xyz", displayName: "api-abc", state: KnownResourceState.Running, commands: [stop]),
                ModelTestHelpers.CreateResource("api-abc", displayName: "api", state: KnownResourceState.Running, commands: [stop])
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (resource, _, command, _, _) =>
            {
                executed.Add((resource, command.Name));
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll(".resource-row-actions").Count));

        // The row shows its display name, but its actions act on the resource itself.
        var stopButton = cut.Find("[data-resource-name='worker-xyz'] .resource-row-actions fluent-button[aria-label='Stop api-abc']");
        await cut.InvokeAsync(() => stopButton.Click());
        cut.WaitForAssertion(() => Assert.AreSequenceEqual([("worker-xyz", "resource-stop")], executed));
        var menuButton = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api-abc");
        Assert.IsNotEmpty(menuButton.Instance.ItemsProvider());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RowActions_UseOnlyHighlightedCommandsInFullPageGrid(bool readOnly)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var executed = new List<string>();
        static CommandViewModel Command(string name, CommandViewModelState state, bool highlighted) =>
            new(name, state, name, "", confirmationMessage: "", argumentInputs: [], isHighlighted: highlighted, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: readOnly,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands:
            [
                Command(CommandViewModel.StartCommand, CommandViewModelState.Hidden, false),
                Command(CommandViewModel.StopCommand, CommandViewModelState.Enabled, true),
                Command(CommandViewModel.RestartCommand, CommandViewModelState.Enabled, false)
            ])],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (_, _, command, _, _) =>
            {
                executed.Add(command.Name);
                return Task.FromResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
            }));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-row-highlighted")));
        Assert.AreEqual("stop api", cut.Find(".resource-row-highlighted").GetAttribute("aria-label"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".pane-full-canvas .resource-row-highlighted")));
        var buttons = cut.FindAll(".resource-row-highlighted");
        Assert.AreSequenceEqual(["stop api"], buttons.Select(b => b.GetAttribute("aria-label")));
        AssertEx.All(buttons, b => Assert.AreEqual(readOnly, b.HasAttribute("disabled")));
        if (!readOnly)
        {
            await cut.InvokeAsync(() => buttons[0].Click());
            cut.WaitForAssertion(() => Assert.AreSequenceEqual(["stop"], executed));
        }
    }

    [TestMethod]
    public void FullPageRowActions_ShowTwoVisibleHighlightsAndMenu()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        static CommandViewModel Command(string name, CommandViewModelState state, bool highlighted) =>
            new(name, state, name, "", confirmationMessage: "", argumentInputs: [], isHighlighted: highlighted, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands:
                [
                    Command(CommandViewModel.StopCommand, CommandViewModelState.Enabled, false),
                    Command("hidden", CommandViewModelState.Hidden, true),
                    Command("deploy", CommandViewModelState.Enabled, true),
                    Command("inspect", CommandViewModelState.Disabled, true),
                    Command("extra", CommandViewModelState.Enabled, true)
                ]),
                TerminalSetupHelpers.CreateTerminalResource("shell")
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".pane-full-canvas")));

        AssertEx.Collection(cut.FindAll("[data-resource-name='api'] .resource-row-actions fluent-button"),
            button =>
            {
                Assert.AreEqual("deploy api", button.GetAttribute("aria-label"));
                Assert.IsFalse(button.HasAttribute("disabled"));
            },
            button =>
            {
                Assert.AreEqual("inspect api", button.GetAttribute("aria-label"));
                Assert.IsTrue(button.HasAttribute("disabled"));
            },
            button => Assert.AreEqual("Actions for api", button.GetAttribute("aria-label")));
        Assert.AreSequenceEqual(["Actions for shell"],
            cut.FindAll("[data-resource-name='shell'] .resource-row-actions fluent-button").Select(button => button.GetAttribute("aria-label")));
        var terminalMenu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        Assert.Contains(item => item.Text == "Terminal", terminalMenu.Instance.ItemsProvider());
    }

    [TestMethod]
    [DataRow(CommandViewModelState.Enabled, true, true, false, ResourceListDensity.Compact, true, false)]
    [DataRow(CommandViewModelState.Disabled, true, true, false, ResourceListDensity.Comfortable, true, false)]
    [DataRow(CommandViewModelState.Enabled, true, true, true, ResourceListDensity.Compact, true, false)]
    [DataRow(CommandViewModelState.Enabled, false, true, false, ResourceListDensity.Comfortable, false, false)]
    [DataRow(CommandViewModelState.Hidden, true, true, false, ResourceListDensity.Compact, false, false)]
    [DataRow(CommandViewModelState.Enabled, true, false, false, ResourceListDensity.Comfortable, true, false)]
    [DataRow(CommandViewModelState.Enabled, false, false, false, ResourceListDensity.Compact, false, false)]
    [DataRow(CommandViewModelState.Enabled, true, true, false, ResourceListDensity.Comfortable, true, true)]
    public async Task ParameterRowActions_ShowVisibleHighlightedCommandsInBothViews(
        CommandViewModelState setState, bool setHighlighted, bool hasValue, bool readOnly, ResourceListDensity density, bool showSetInline, bool customHighlighted)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        static CommandViewModel Command(string name, string displayName, CommandViewModelState state, bool highlighted) =>
            new(name, state, displayName, "", confirmationMessage: "", argumentInputs: [], isHighlighted: highlighted, iconName: "Key", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: readOnly,
            initialResources:
            [
                ModelTestHelpers.CreateResource("setting-id", displayName: "setting", resourceType: KnownResourceTypes.Parameter, commands:
                [
                    Command("custom", "Custom", CommandViewModelState.Enabled, customHighlighted),
                    Command(CommandViewModel.SetParameterCommand, "Set parameter", setState, setHighlighted),
                    Command(CommandViewModel.DeleteParameterCommand, "Delete parameter", hasValue ? CommandViewModelState.Enabled : CommandViewModelState.Hidden, highlighted: false)
                ]),
                ModelTestHelpers.CreateResource("api")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));
        AssertRowActions();
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".pane-full-canvas")));
        AssertRowActions();

        if (showSetInline && !readOnly && setState == CommandViewModelState.Enabled)
        {
            await cut.InvokeAsync(() => cut.Find("[data-resource-name='setting-id'] fluent-button[aria-label='Set parameter setting']").Click());
            var navigation = Services.GetRequiredService<NavigationManager>();
            Assert.AreEqual(navigation.ToAbsoluteUri(DashboardUrls.ResourceOverviewUrl("setting")).AbsoluteUri, navigation.Uri);
        }

        void AssertRowActions()
        {
            var actions = cut.FindAll("[data-resource-name='setting-id'] .resource-row-actions fluent-button");
            var expectedActions = new List<(string? Label, bool Disabled)>();
            if (customHighlighted)
            {
                expectedActions.Add(("Custom setting", readOnly));
            }

            if (showSetInline)
            {
                expectedActions.Add(("Set parameter setting", readOnly || setState == CommandViewModelState.Disabled));
            }

            expectedActions.Add(("Actions for setting", false));
            Assert.AreSequenceEqual(expectedActions, actions.Select(button => (button.GetAttribute("aria-label"), button.HasAttribute("disabled"))));

            var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for setting");
            var menuItems = menu.Instance.ItemsProvider();
            Assert.Contains(item => item.Text == "Custom", menuItems);
            Assert.AreEqual(hasValue, menuItems.Any(item => item.Text == "Delete parameter"));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Sidebar_PrioritizesBothCustomCommandsWithoutChangingTheirSafety(bool readOnly)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        static CommandViewModel Command(string name, CommandViewModelState state) =>
            new(name, state, name, "", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: readOnly,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands:
            [
                Command(CommandViewModel.StopCommand, CommandViewModelState.Enabled),
                Command("hidden", CommandViewModelState.Hidden),
                Command("deploy", CommandViewModelState.Enabled),
                Command("inspect", CommandViewModelState.Disabled)
            ])], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll(".resource-row-highlighted").Count));
        AssertEx.Collection(cut.FindAll(".resource-row-highlighted"),
            button =>
            {
                Assert.AreEqual("deploy api", button.GetAttribute("aria-label"));
                Assert.AreEqual(readOnly, button.HasAttribute("disabled"));
            },
            button =>
            {
                Assert.AreEqual("inspect api", button.GetAttribute("aria-label"));
                Assert.IsTrue(button.HasAttribute("disabled"));
            });
        var menu = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api");
        Assert.Contains(item => item.Text == "stop", menu.Instance.ItemsProvider());
    }

    [TestMethod]
    public void Relationships_KeepParentWaitAndReferenceMeaningInRepeatedTagMemberships()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var tagKey = KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Tag;
        var resource = ModelTestHelpers.CreateResource("catalogdb", properties: new()
        {
            [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("postgres"), false, null, 0, null, false),
            [tagKey] = new(tagKey, Value.ForList([Value.ForString("Data"), Value.ForString("Backend")]), false, null, 0, null, false)
        }, relationships:
        [
            new("migration", KnownRelationshipTypes.WaitFor),
            new("cache", KnownRelationshipTypes.Reference),
            new("catalogdb", KnownRelationshipTypes.Reference),
            new("managed", KnownRelationshipTypes.Manages)
        ]);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [resource, ModelTestHelpers.CreateResource("postgres")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>()).OnGetUnprotectedAsync =
            key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-name='catalogdb']").Count));
        foreach (var membership in cut.FindAll("[data-resource-name='catalogdb']"))
        {
            Assert.IsEmpty(membership.QuerySelectorAll(".resource-row-relationship"));
            Assert.Contains("Child of postgres", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
            Assert.Contains("Depends on migration", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
            Assert.Contains("References cache", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
            Assert.IsEmpty(membership.QuerySelectorAll(".resource-tree-guide, .resource-tree-stem"));
            Assert.AreEqual("0", membership.QuerySelector(".resource-row-link")!.GetAttribute("data-resource-depth"));
        }
        ResourceSetupHelpers.ToggleResourceList(cut);
        AssertEx.All(cut.FindAll("[data-resource-name='catalogdb']"), membership =>
        {
            Assert.IsEmpty(membership.QuerySelectorAll(".resource-relationship-summary, .resource-row-dependencies, .resource-row-references"));
            Assert.ContainsSingle(membership.QuerySelectorAll(".resource-row-source"));
            Assert.Contains("Depends on migration", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
            Assert.Contains("References cache", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description")!);
        });
    }

    [TestMethod]
    public void Hierarchy_GuidesContinueThroughSiblingsAndTerminateAtLastDescendant()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        static ResourceViewModel Child(string name, string parent) => ModelTestHelpers.CreateResource(name, properties: new()
        {
            [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString(parent), false, null, 0, null, false)
        });
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("parent"), Child("first", "parent"),
                Child("nested", "first"), Child("last", "parent")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var first = cut.Find("[data-resource-name='first']");
        Assert.IsTrue(first.QuerySelector(".resource-tree-guide")!.ClassList.Contains("continuing"));
        Assert.ContainsSingle(first.QuerySelectorAll(".resource-tree-stem"));
        var nested = cut.Find("[data-resource-name='nested']");
        AssertEx.Collection(nested.QuerySelectorAll(".resource-tree-guide"),
            guide =>
            {
                Assert.IsTrue(guide.ClassList.Contains("continuing"));
                Assert.IsFalse(guide.ClassList.Contains("branch"));
            },
            guide =>
            {
                Assert.IsFalse(guide.ClassList.Contains("continuing"));
                Assert.IsTrue(guide.ClassList.Contains("branch"));
            });
        var last = cut.Find("[data-resource-name='last'] .resource-tree-guide");
        Assert.IsTrue(last.ClassList.Contains("branch"));
        Assert.IsFalse(last.ClassList.Contains("continuing"));
        first.QuerySelector(".resource-row-toggle")!.Click();
        Assert.IsEmpty(cut.FindAll("[data-resource-name='nested']"));
        Assert.ContainsSingle(cut.FindAll("[data-resource-name='first'] .resource-tree-guide.continuing"));
    }

    [TestMethod]
    [DataRow(true, ResourceListDensity.Comfortable)]
    [DataRow(true, ResourceListDensity.Compact)]
    [DataRow(false, ResourceListDensity.Comfortable)]
    public async Task RowMenuTerminal_SelectsOnlyItsResourceAndPreservesViewState(bool desktop, ResourceListDensity density)
    {
        var viewport = new ViewportInformation(IsDesktop: desktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var stop = new CommandViewModel("resource-stop", CommandViewModelState.Enabled, "Stop", "Stop resource", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "Stop", iconVariant: IconVariant.Filled);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("shell-instance", displayName: "shell", state: KnownResourceState.Running,
                    urls: [new UrlViewModel("https", new Uri("https://localhost:5001"), false, false, UrlDisplayPropertiesViewModel.Empty)],
                    commands: [stop],
                    properties: new()
                    {
                        [KnownProperties.Terminal.Enabled] = new(KnownProperties.Terminal.Enabled, Value.ForString("true"), false, null, 0, null, false)
                    }),
                ModelTestHelpers.CreateResource("api")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        const string initialUrl = "/resources?resource=api&resource=shell&pane=tags&filter=one&filter=two#output";
        const string terminalUrl = "/terminals/resource/shell?pane=tags&filter=one&filter=two#output";
        navigation.NavigateTo(initialUrl);
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));

        var rail = cut.Find("a.resource-row-primary-endpoint").ParentElement!;
        AssertEx.Collection(rail.Children,
            endpoint => Assert.IsTrue(endpoint.ClassList.Contains("resource-row-primary-endpoint")),
            command => Assert.IsTrue(command.ClassList.Contains("resource-row-highlighted")),
            menu => Assert.IsTrue(menu.ClassList.Contains("aspire-menu-button")));

        if (!desktop)
        {
            cut.Find(".resource-pane-open-button").Click();
            Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        }

        // Opening the terminal from the row's menu selects only its resource and keeps the other URL state.
        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        var terminalItem = Assert.ContainsSingle(item => item.Text == "Terminal", menu.Instance.ItemsProvider());
        await cut.InvokeAsync(Assert.IsExactInstanceOfType<Func<Task>>(terminalItem.OnClick));
        Assert.AreEqual("http://localhost" + terminalUrl, navigation.Uri);
        cut.Render();
        Assert.AreSequenceEqual(["shell"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(ResourceTab.Terminal, cut.Instance.CurrentTab);
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    [TestMethod]
    public void RowMenuTerminal_IsUnavailableInReadOnlyDashboards()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        AssertEx.All(menu.Instance.ItemsProvider(), item => Assert.AreNotEqual("Terminal", item.Text));
        Assert.IsFalse(cut.Instance.IsTabAvailable(ResourceTab.Terminal));
    }

    // The filters are a popover that stays open while values change. Expands only the given group, so the checkboxes
    // found are that group's: the first is "(All)", the rest are its values in order.
    private static async Task<IRenderedComponent<AspireMenuButton>> OpenGroupingMenuAsync(IRenderedComponent<ResourcesLayout> cut)
    {
        // Click() only queues the event while the renderer is busy, e.g. applying a resource update from the
        // subscription, so await the click before reading the items the menu populates when it opens.
        await cut.Find("#resourcePaneGroupingButton").ClickAsync(new MouseEventArgs());
        return cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.MenuButtonId == "resourcePaneGroupingButton");
    }

    private static IRenderedComponent<ResourcePaneFilter> OpenFilter(IRenderedComponent<ResourcesLayout> cut)
    {
        cut.Find("#resourcePaneFilterButton").Click();
        return cut.FindComponent<ResourcePaneFilter>();
    }

    private static List<IRenderedComponent<FluentCheckbox>> GetFilterCheckboxes(IRenderedComponent<ResourcePaneFilter> filter, string groupId)
    {
        var target = groupId switch { "types" => 0, "states" => 1, "health" => 2, _ => 3 };
        // The "Show" section at the top lists kinds, not values, and doesn't collapse.
        var count = filter.FindAll("button.resource-filter-group-header").Count;
        for (var i = 0; i < count; i++)
        {
            var header = filter.FindAll("button.resource-filter-group-header")[i];
            if ((header.GetAttribute("aria-expanded") == "true") != (i == target))
            {
                header.Click();
            }
        }

        return filter.FindComponents<FluentCheckbox>().Where(box => box.Instance.Class?.Contains("resource-filter-show-hidden-checkbox", StringComparison.Ordinal) != true).ToList();
    }

    private static string? GetAllResourcesCountText(IRenderedComponent<ResourcesLayout> cut) =>
        cut.Find(".resource-row-all .resource-row-link").GetAttribute("aria-description");

    private static Task SetAllFilterValuesAsync(IRenderedComponent<ResourcesLayout> cut, IRenderedComponent<ResourcePaneFilter> filter, string groupId, bool isVisible) =>
        cut.InvokeAsync(() => GetFilterCheckboxes(filter, groupId)[0].Instance.CheckStateChanged.InvokeAsync(isVisible));

    [TestMethod]
    public void FilterPopover_ShowsHowManyResourcesEachValueMatches()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.FailedToStart)
            ],
            resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        var boxes = GetFilterCheckboxes(filter, "states");

        // "All" has no count: it isn't a value of the filter.
        Assert.AreEqual("(All)", boxes[0].Instance.Label);
        Assert.AreSequenceEqual(
            [(nameof(KnownResourceState.FailedToStart), "1"), (nameof(KnownResourceState.Running), "2")],
            boxes.Skip(1).Select(box => box.Instance.Label!).Zip(filter.FindAll(".resource-filter-group:not(.resource-filter-kinds) .filter-option .filter-count").Select(count => count.TextContent.Trim())));
    }

    [TestMethod]
    public async Task FilterPopover_FiltersResourcesByTags()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("cache")
            ],
            resourceChannelProvider: () => channel));
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("worker", "Shared");

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        var boxes = GetFilterCheckboxes(filter, "tags");

        Assert.AreSequenceEqual(
            [("(All)", (string?)null), ("Untagged", "1"), ("Backend", "2"), ("Shared", "1")],
            boxes.Select((box, index) => (box.Instance.Label!, index == 0 ? null : filter.FindAll(".resource-filter-group:not(.resource-filter-kinds) .filter-option .filter-count")[index - 1].TextContent.Trim())));

        await SetAllFilterValuesAsync(cut, filter, "tags", isVisible: false);
        await cut.InvokeAsync(() => GetFilterCheckboxes(filter, "tags").Single(box => box.Instance.Label == "Backend").Instance.ValueChanged.InvokeAsync(true));

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["api", "worker"],
            cut.FindAll("[data-resource-name]").Select(e => e.GetAttribute("data-resource-name"))));

        // The popover stays open while values change, and OK only closes it.
        Assert.ContainsSingle(cut.FindAll(".filter-popover-content"));
        cut.Find(".filter-popover-done").Click();
        Assert.IsEmpty(cut.FindAll(".filter-popover-content"));
        Assert.AreSequenceEqual(["api", "worker"], cut.FindAll("[data-resource-name]").Select(e => e.GetAttribute("data-resource-name")));
    }

    [TestMethod]
    public async Task FilterPopover_TagGroupingShowsOnlyTheFilteredTags()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker"),
                ModelTestHelpers.CreateResource("cache")
            ],
            resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("api", "API");
        await tags.AddTagAsync("worker", "Backend");

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["Tags:API", "Tags:Backend", "Tags:"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));

        var filter = OpenFilter(cut);
        await SetAllFilterValuesAsync(cut, filter, "tags", isVisible: false);
        await cut.InvokeAsync(() => GetFilterCheckboxes(filter, "tags").Single(box => box.Instance.Label == "Backend").Instance.ValueChanged.InvokeAsync(true));

        // api also carries API, but only the filtered tag keeps a group.
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["Tags:Backend"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));
        Assert.AreSequenceEqual(["api", "worker"], cut.FindAll(".resource-tag-group .resource-row-name").Select(n => n.TextContent.Trim()));
    }

    [TestMethod]
    public async Task FilterPopover_ResetShowsEveryValueAgain()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited)
            ],
            resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        Assert.IsTrue(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        await SetAllFilterValuesAsync(cut, filter, "states", isVisible: false);
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("[data-resource-name]")));
        Assert.IsFalse(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-name]").Count));
        Assert.IsTrue(cut.Find(".filter-popover-reset").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task Filter_ListsTelemetrySourcesAfterTheResourceTypes()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter)
            ],
            resourceChannelProvider: () => channel));
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("browser");
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "browser", "parameter"], GetRowNames()));
        Assert.AreSequenceEqual(["api", "browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        // Telemetry sources aren't a resource type, so their option comes after the types, with its own count.
        var filter = OpenFilter(cut);
        var types = GetFilterCheckboxes(filter, "types");
        Assert.AreSequenceEqual(["(All)", KnownResourceTypes.Container, KnownResourceTypes.Parameter, "Telemetry sources"], types.Select(box => box.Instance.Label));
        Assert.AreSequenceEqual(["1", "1", "1"], filter.FindAll(".resource-filter-group .filter-count").Select(count => count.TextContent));
        Assert.IsTrue(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        // Hiding them takes them out of the list and out of what "all resources" covers.
        await cut.InvokeAsync(() => types.Single(box => box.Instance.Label == "Telemetry sources").Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "parameter"], GetRowNames()));
        Assert.AreSequenceEqual(["api"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
        Assert.AreEqual("2/3", filter.Find(".resource-filter-group-summary").TextContent);
        Assert.IsFalse(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        // Parameters are a resource type, so the types filter them like the other resources.
        types = GetFilterCheckboxes(filter, "types");
        await cut.InvokeAsync(() => types.Single(box => box.Instance.Label == KnownResourceTypes.Parameter).Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], GetRowNames()));

        // Reset shows everything again, telemetry sources included.
        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "browser", "parameter"], GetRowNames()));
        Assert.AreSequenceEqual(["api", "browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        IEnumerable<string> GetRowNames() => cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name").Select(name => name.TextContent.Trim());
    }

    [TestMethod]
    public async Task AllResources_TogglingHiddenResourcesUpdatesTelemetryScope()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("hidden-flag", hidden: true),
                ModelTestHelpers.CreateResource("hidden-state", state: KnownResourceState.Hidden),
                ModelTestHelpers.CreateResource("pending")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        foreach (var name in new[] { "api", "hidden-flag", "hidden-state", "browser" })
        {
            await AddTelemetryAsync(name);
        }

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.MetricsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "browser"], GetTelemetryNames()));
        Assert.AreSequenceEqual(["api", "browser", "pending"], GetPinNames());

        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: true);
        Assert.AreSequenceEqual(["api", "browser", "hidden-flag", "hidden-state"], GetTelemetryNames());
        Assert.AreSequenceEqual(["api", "browser", "hidden-flag", "hidden-state", "pending"], GetPinNames());
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: false);

        Assert.AreSequenceEqual(["api", "browser"], GetTelemetryNames());
        Assert.AreSequenceEqual(["api", "browser", "pending"], GetPinNames());

        IEnumerable<string> GetTelemetryNames() => cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order();
        IEnumerable<string> GetPinNames() => cut.Instance.GetSelectionPinResourceNames(null).Order();
    }

    [TestMethod]
    public async Task Home_ShowsAllResourcesInTheFullCanvasListWithNoTabSelected()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(DashboardUrls.HomeUrl());

        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        // The dashboard opens on its home page: the list of all resources, filling the page, with no view open yet.
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas")));
        Assert.AreEqual(2, cut.FindAll("[data-resource-name]").Count);
        Assert.AreEqual(string.Empty, navigationManager.ToBaseRelativePath(navigationManager.Uri));
        var allRow = cut.Find(".resource-row-all");
        Assert.AreEqual("All resources", allRow.QuerySelector(".resource-row-name")!.TextContent.Trim());
        Assert.IsTrue(allRow.ClassList.Contains("selected"));
        Assert.AreEqual("page", allRow.QuerySelector(".resource-row-link")!.GetAttribute("aria-current"));
        Assert.IsEmpty(cut.FindAll(".resource-row.selected[data-resource-name]"));
        // No tab is shown selected, but the overview is kept as the tab to open for a selection.
        Assert.IsEmpty(header.FindAll(".resources-tab-header [aria-current]"));
        Assert.AreEqual(ResourceTab.Overview, cut.Instance.CurrentTab);
        Assert.AreEqual(DashboardUrls.ResourceOverviewUrl("api"), cut.Find("[data-resource-name='api'] .resource-row-link").GetAttribute("href"));

        // Clicking the current tab opens the overview of all resources.
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.AreEqual("resources", navigationManager.ToBaseRelativePath(navigationManager.Uri));
        Assert.AreSequenceEqual(["tab-Overview"], header.FindAll(".resources-tab-header [aria-current='page']").Select(t => t.Id));
        Assert.AreEqual("All resources", cut.Find(".resource-header-title").TextContent.Trim());
    }

    [TestMethod]
    public void OverviewUrl_ShowsTheOverviewOfAllResourcesNotTheTable()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        // The table has its own URL, "/", so /resources is only the overview: opening or reloading it shows the
        // overview whatever the browser tab showed before.
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsFalse(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.AreEqual(ResourceTab.Overview, cut.Instance.CurrentTab);
        Assert.AreEqual("All resources", cut.Find(".resource-header-title").TextContent.Trim());
    }

    [TestMethod]
    [DataRow("/resources/api", "/resources")]
    [DataRow("/terminals/resource/api", "/terminals")]
    public async Task AllResourcesRow_ClearsSelectionOnCurrentTab(string initialUrl, string allResourcesUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(initialUrl);
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreEqual("api", cut.Find(".resource-header-title").TextContent.Trim()));
        Assert.AreSequenceEqual(["api"], cut.FindAll(".resource-row.selected[data-resource-name]").Select(r => r.GetAttribute("data-resource-name")));
        var allRow = cut.Find(".resource-row-all");
        var allLink = allRow.QuerySelector(".resource-row-link")!;
        Assert.IsFalse(allRow.ClassList.Contains("selected"));
        Assert.IsNull(allLink.GetAttribute("aria-current"));
        Assert.AreEqual(allResourcesUrl, allLink.GetAttribute("href"));

        await cut.InvokeAsync(() => allLink.Click());

        // The row navigates to the resources without a selection. The router then gives the layout the new location.
        Assert.AreEqual(navigationManager.ToAbsoluteUri(allResourcesUrl).AbsoluteUri, navigationManager.Uri);
        cut.Render();
        cut.WaitForAssertion(() => Assert.AreEqual("All resources", cut.Find(".resource-header-title").TextContent.Trim()));
        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        Assert.AreEqual(navigationManager.ToAbsoluteUri(allResourcesUrl).AbsoluteUri, navigationManager.Uri);
        cut.Render();

        Assert.IsTrue(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.IsEmpty(cut.FindAll(".resource-row.selected[data-resource-name]"));
        Assert.IsEmpty(cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link[aria-current]"));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    public async Task AllResourcesRow_IsTheOnlySelectedRowAcrossResourceKinds()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("key", resourceType: KnownResourceTypes.Parameter)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await AddTelemetryAsync("browser");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll(".resource-row:not(.resource-row-all)").Count));

        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        cut.Render();

        Assert.IsTrue(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.IsEmpty(cut.FindAll(".resource-row.selected:not(.resource-row-all)"));
        Assert.IsEmpty(cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link[aria-current]"));
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.AreSequenceEqual(["browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        await cut.InvokeAsync(() => cut.Find(".resource-row-kind-telemetry .resource-row-link").Click());
        cut.Render();

        Assert.IsFalse(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.AreSequenceEqual(["browser"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("page", cut.Find(".resource-row-kind-telemetry.selected .resource-row-link").GetAttribute("aria-current"));
        Assert.ContainsSingle(cut.FindAll(".resource-row.selected"));
    }

    [TestMethod]
    [DataRow("Metrics", "/metrics/resource/cache?resource=cache&resource=api")]
    [DataRow("Traces", "/traces?resource=cache&resource=api")]
    [DataRow("StructuredLogs", "/structuredlogs?resource=cache&resource=api")]
    public async Task Telemetry_ChangingTheSelectionStaysOnTheCurrentTabEvenWithoutTelemetry(string tabName, string multiSelectionUrl)
    {
        var tab = System.Enum.Parse<ResourceTab>(tabName);
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(ResourcesLayout.GetTabUrl(tab, ["api"]));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // Neither resource sends telemetry, which would otherwise send a selection to the overview.
        var cacheLink = cut.Find("[data-resource-name='cache'] .resource-row-link");
        Assert.AreEqual(ResourcesLayout.GetTabUrl(tab, ["cache"]), cacheLink.GetAttribute("href"));
        await cut.InvokeAsync(() => cacheLink.Click());
        Assert.AreEqual(ResourcesLayout.GetTabUrl(tab, ["cache"]), "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Find("[data-resource-name='api'] .resource-row-link")
            .Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true }));
        Assert.AreEqual(multiSelectionUrl, "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.AreSequenceEqual(["cache", "api"], cut.Instance.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        Assert.AreEqual(ResourcesLayout.GetTabUrl(tab, []), "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    [DataRow("Metrics")]
    [DataRow("Traces")]
    [DataRow("StructuredLogs")]
    public async Task Telemetry_SelectingOnlyAParameterNavigatesToOverview(string tabName)
    {
        var tab = System.Enum.Parse<ResourceTab>(tabName);
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(ResourcesLayout.GetTabUrl(tab, ["api"]));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        var parameterLink = cut.Find("[data-resource-name='parameter'] .resource-row-link");
        Assert.AreEqual(DashboardUrls.ResourceOverviewUrl("parameter"), parameterLink.GetAttribute("href"));
        await cut.InvokeAsync(() => parameterLink.Click());

        Assert.AreEqual("http://localhost/resources/parameter", navigation.Uri);
    }

    [TestMethod]
    public void Traces_SelectedResourceWithoutTelemetryShowsEmptyState()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        Services.AddTransient<TracesViewModel>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        FluentUISetupHelpers.SetupFluentList(this);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.TracesUrl("cache"));

        var cut = Render<ResourcesLayout>(builder => builder
            .AddCascadingValue(viewport)
            .Add(p => p.Body, body =>
            {
                body.OpenComponent<Components.Pages.Traces>(0);
                body.AddComponentParameter(1, nameof(Components.Pages.Traces.ResourceName), "cache");
                body.CloseComponent();
            }));

        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
            Assert.AreEqual(Resources.Traces.TracesNoTraces, cut.Find(".telemetry-empty-content > div").TextContent.Trim());
            Assert.AreEqual("http://localhost/traces/resource/cache", navigation.Uri);
        });
    }

    [TestMethod]
    // The root URL is the home page, the table of every resource, at every width.
    [DataRow(true, true, "/", "")]
    // Narrowing the window must not move the user off home (it shows the list as the open drawer instead).
    [DataRow(true, false, "/", "")]
    // Without a resource service there are no resources to list, so it opens on the overview of the telemetry sources.
    [DataRow(false, true, "/", "resources")]
    [DataRow(false, false, "/", "resources")]
    // Links created by older tools.
    [DataRow(true, true, "/?resource=api", "resources/api")]
    [DataRow(true, true, "/?view=Graph", "graph")]
    public void RootUrl_IsHomeUnlessItAsksForAnotherPage(bool resourceServiceEnabled, bool isDesktop, string url, string expectedUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: resourceServiceEnabled));
        Services.AddLocalization();
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(url);

        var cut = Render<Aspire.Dashboard.Components.Pages.Home>(p => p.AddCascadingValue(viewport));

        Assert.AreEqual(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri));

        // The layout renders the page again while a redirect is in flight. It's only asked for once.
        cut.Render();
        Assert.AreEqual(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HomeNavigation_OpensFullResourceList(bool isDesktop)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        // What the application name does (see MainLayout.GoToAllResourcesAsync).
        navigation.NavigateTo(DashboardUrls.HomeUrl());
        cut.Render();

        Assert.AreEqual(isDesktop, cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.AreEqual(!isDesktop, cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.AreEqual("http://localhost/", navigation.Uri);
    }

    [TestMethod]
    [DataRow("/resources/catalogservice-old", "resources/catalogservice-new")]
    [DataRow("/resources?resource=catalogservice-old&resource=gone-old&resource=cache", "resources?resource=catalogservice-new&resource=cache")]
    // Nothing carries over, so all resources are shown.
    [DataRow("/resources/gone-old", "resources")]
    public void RunSwitch_CarriesSelectionToTheSameResourcesInTheNewRun(string url, string expectedUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("catalogservice-new", displayName: "catalogservice"),
                ModelTestHelpers.CreateResource("cache")
            ], resourceChannelProvider: () => channel));
        // The selection was made in another run, where the replica had a different random suffix.
        var paneState = Services.GetRequiredService<ResourcePaneState>();
        paneState.SelectionRunId = "previous-run";
        paneState.SelectionPersistentKeys = new Dictionary<string, string>
        {
            ["catalogservice-old"] = "catalogservice_0",
            ["gone-old"] = "gone_0",
            ["cache"] = "cache_0"
        };
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(url);

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.AreEqual(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri)));
        Assert.AreEqual(Services.GetRequiredService<DashboardDataSource>().SelectedRun.RunId, paneState.SelectionRunId);
    }

    [TestMethod]
    public async Task AppHost_NewResourcesAppendAndRunSpecificNamesKeepTheirPosition()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var originalApi = ModelTestHelpers.CreateResource("api-first-run", displayName: "api");
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [originalApi, ModelTestHelpers.CreateResource("cache")], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-drag-handle]").Count));
        Assert.IsTrue(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("cache", originalApi.Name, after: false)));

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("aaa"))]);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["aaa", "cache", "api-first-run"],
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name"))));
        await channel.Writer.WriteAsync([
            new(ResourceViewModelChangeType.Delete, originalApi),
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("api-second-run", displayName: "api"))
        ]);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["aaa", "cache", "api-second-run"],
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name"))));
    }

    [TestMethod]
    [DataRow("Search")]
    [DataRow("types")]
    [DataRow("states")]
    [DataRow("health")]
    [DataRow("Tags")]
    [DataRow("ResourceType")]
    [DataRow("State")]
    public async Task AppHost_ReorderingRequiresNoSearchFiltersOrGrouping(string mode)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited)
            ], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll("[data-resource-drag-handle]").Count));
        var originalNames = GetNames();
        Func<Task> reset;
        if (mode == "Search")
        {
            var input = cut.FindComponent<FluentTextInput>();
            await cut.InvokeAsync(() => input.Instance.ValueChanged.InvokeAsync("a"));
            reset = () => input.Instance.ValueChanged.InvokeAsync(string.Empty);
        }
        else if (mode is "types" or "states" or "health")
        {
            var filterPopover = OpenFilter(cut);
            await SetAllFilterValuesAsync(cut, filterPopover, mode, isVisible: false);
            reset = () => SetAllFilterValuesAsync(cut, filterPopover, mode, isVisible: true);
        }
        else
        {
            var menu = await OpenGroupingMenuAsync(cut);
            await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{mode}").OnClick!);
            reset = menu.Instance.Items.Single(item => item.Id == "resource-grouping-None").OnClick!;
        }

        Assert.IsEmpty(cut.FindAll("[data-resource-drag-handle]"));
        Assert.AreEqual("false", cut.Find(".resource-pane-list").GetAttribute("data-reorder-enabled"));
        Assert.IsFalse(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("api", "cache", after: false)));
        await cut.InvokeAsync(reset);
        Assert.AreEqual(2, cut.FindAll("[data-resource-drag-handle]").Count);
        Assert.AreEqual("true", cut.Find(".resource-pane-list").GetAttribute("data-reorder-enabled"));
        Assert.AreSequenceEqual(originalNames, GetNames());

        string?[] GetNames() => cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [TestMethod]
    [DataRow("Persistent", ResourceListDensity.Comfortable, "Container (persistent)")]
    [DataRow("Persistent", ResourceListDensity.Compact, "Container (persistent)")]
    [DataRow("Session", ResourceListDensity.Comfortable, "Container")]
    [DataRow("Session", ResourceListDensity.Compact, "Container")]
    [DataRow(null, ResourceListDensity.Comfortable, "Container")]
    [DataRow(null, ResourceListDensity.Compact, "Container")]
    public async Task AppHost_ContainerLifetimeQualifiesTypeAndBadgesResourceGlyph(string? lifetime, ResourceListDensity density, string expectedType)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running, properties: lifetime is null ? [] : new()
            {
                [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString(lifetime), false, null, 0, null, false)
            })], resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));

        // Only compact sidebar rows have a type column; the other densities show the start time instead.
        Assert.AreSequenceEqual(density is ResourceListDensity.Compact ? [expectedType] : [],
            cut.FindAll("[data-resource-name='cache'] .resource-row-type").Select(type => type.TextContent));
        Assert.AreEqual($"Running; {expectedType}; Health state: Healthy", cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("aria-description"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        var type = cut.Find("[data-resource-name='cache'] .resource-row-type");
        Assert.AreEqual(expectedType, type.TextContent);
        Assert.AreEqual(expectedType, type.GetAttribute("data-tooltip"));
        Assert.AreEqual($"Running; {expectedType}; Health state: Healthy", cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("aria-description"));
        var badges = cut.FindAll("[data-resource-name='cache'] .resource-row-icon .persistent-container-badge");
        Assert.AreEqual(lifetime == "Persistent" ? 1 : 0, badges.Count);
        if (lifetime == "Persistent")
        {
            var badge = Assert.ContainsSingle(badges);
            Assert.AreEqual("img", badge.GetAttribute("role"));
            const string description = "This container is persistent and won't be stopped when the app host is shut down.";
            Assert.AreEqual(description, badge.GetAttribute("aria-label"));
            Assert.AreEqual(description, badge.GetAttribute("data-tooltip"));
        }
        Assert.IsEmpty(cut.FindAll(".persistent-container-icon"));
    }

    [TestMethod]
    [DataRow("Tags", new[] { "Backend", "Shared", "Untagged" })]
    [DataRow("ResourceType", new[] { "Container", "Project" })]
    [DataRow("State", new[] { "Exited", "Running", "Unknown" })]
    public async Task AppHost_GroupingSupportsSelectionCollapseSearchAndReset(string grouping, string[] expectedGroups)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Exited, resourceType: "Project"),
                ModelTestHelpers.CreateResource("cache", resourceType: "Container")
            ], resourceChannelProvider: () => channel));
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("api", "Shared");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.IsEmpty(cut.FindAll(".resource-tag-group"));

        var menu = await OpenGroupingMenuAsync(cut);
        Assert.AreSequenceEqual(["None", "Tags", "Resource type", "State"], menu.Instance.Items.Where(item => !item.IsHeader).Select(item => item.Text));
        AssertEx.All(menu.Instance.Items.Where(item => !item.IsHeader), item => Assert.AreEqual(MenuItemRole.Radio, item.Role));
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{grouping}").OnClick!);
        Assert.AreSequenceEqual(expectedGroups, cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("aria-label")));
        Assert.AreEqual("http://localhost/structuredlogs/resource/api", navigation.Uri);
        Assert.AreEqual("3 resources", GetAllResourcesCountText(cut));

        var group = cut.FindAll(".resource-tag-group")[0];
        var groupName = group.GetAttribute("aria-label");
        var resourceNames = group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()).ToList();
        Assert.IsNotEmpty(resourceNames);
        group.QuerySelector(".resource-row-toggle")!.Click();
        Assert.IsEmpty(cut.FindAll(".resource-tag-group")[0].QuerySelectorAll(".resource-row"));
        cut.FindAll(".resource-tag-group")[0].QuerySelector(".resource-row-toggle")!.Click();
        Assert.AreSequenceEqual(resourceNames, cut.FindAll(".resource-tag-group")[0].QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()));

        cut.FindAll(".resource-tag-group")[0].QuerySelector(".resource-tag-link")!.Click();
        cut.Render();
        Assert.AreSequenceEqual(resourceNames, cut.Instance.SelectedResourceNames);
        await cut.FindComponent<FluentTextInput>().InvokeAsync(() => cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(groupName));
        Assert.AreEqual(groupName, Assert.ContainsSingle(cut.FindAll(".resource-tag-group")).GetAttribute("aria-label"));
        await cut.FindComponent<FluentTextInput>().InvokeAsync(() => cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(string.Empty));

        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == "resource-grouping-None").OnClick!);
        Assert.IsEmpty(cut.FindAll(".resource-tag-group"));
        Assert.AreSequenceEqual(["cache", "api", "worker"], cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name").Select(name => name.TextContent.Trim()));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task GraphTagSelection_MatchesSidebarIncludingParametersAndReplicas(bool ctrlKey, bool metaKey)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var tagProperty = KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Tag;
        var resources = new[] { "api-1", "api-2" }.Select(name => ModelTestHelpers.CreateResource(name, displayName: "api", properties: new()
        {
            [tagProperty] = new(tagProperty, Value.ForList(Value.ForString("Backend")), false, null, 0, null, false)
        })).ToList();
        resources.Add(ModelTestHelpers.CreateResource("worker"));
        resources.Add(ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter));
        resources.Add(ModelTestHelpers.CreateResource("cache"));
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: resources, resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("parameter", "Backend");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("cache"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var click = new MouseEventArgs { CtrlKey = ctrlKey, MetaKey = metaKey };

        await cut.Find(".resource-tag-group[aria-label='Backend'] .resource-tag-link").ClickAsync(click);
        cut.Render();
        string[] expectedSelection = ctrlKey || metaKey
            ? ["cache", "api-1", "api-2", "worker", "parameter"]
            : ["api-1", "api-2", "worker", "parameter"];
        Assert.AreSequenceEqual(expectedSelection, cut.Instance.SelectedResourceNames);
        var sidebarUrl = navigation.Uri;

        await cut.InvokeAsync(() => navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("cache")));
        cut.Render();
        await cut.Instance.SelectGraphTagGroupAsync("bAcKeNd", click, resources.Where(r => !r.IsParameter), showHiddenResources: false);
        cut.Render();
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(expectedSelection, cut.Instance.SelectedResourceNames));
        Assert.AreEqual(sidebarUrl, navigation.Uri);
    }

    [TestMethod]
    [DataRow("Tags")]
    [DataRow("ResourceType")]
    [DataRow("State")]
    public async Task AppHost_GroupingIsPersistedIndependentlyOfPaneNavigation(string grouping)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        string? storedGrouping = null;
        storage.OnSetUnprotectedAsync = (key, value) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneGrouping)
            {
                storedGrouping = Assert.IsExactInstanceOfType<string>(value);
            }
        };
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-tag-group")));
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl());
        cut.Render();
        Assert.ContainsSingle(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.ContainsSingle(cut.FindAll(".resource-tag-group"));
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        cut.Render();
        Assert.ContainsSingle(cut.FindAll(".resource-tag-group"));

        var menu = await OpenGroupingMenuAsync(cut);
        Assert.AreEqual($"resource-grouping-{grouping}", Assert.ContainsSingle(item => item.Checked, menu.Instance.Items).Id);
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == "resource-grouping-None").OnClick!);
        Assert.AreEqual("None", storedGrouping);
        Assert.IsEmpty(cut.FindAll(".resource-tag-group"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AppHost_LegacyTagsViewSelectsAndPersistsTagGrouping(bool fromStorage)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => fromStorage && key == BrowserStorageKeys.ResourcePaneMode ? (true, "Tags") : (false, null);
        string? storedGrouping = null;
        string? storedPaneMode = null;
        storage.OnSetUnprotectedAsync = (key, value) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneGrouping)
            {
                storedGrouping = Assert.IsExactInstanceOfType<string>(value);
            }
            else if (key == BrowserStorageKeys.ResourcePaneMode)
            {
                storedPaneMode = Assert.IsExactInstanceOfType<string>(value);
            }
        };
        await Services.GetRequiredService<ResourceTagStore>().AddTagAsync("api", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(fromStorage ? DashboardUrls.ResourceListUrl() : DashboardUrls.TagsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Backend", Assert.ContainsSingle(cut.FindAll(".resource-tag-group")).GetAttribute("aria-label"));
            Assert.AreEqual(ResourcePaneMode.Resources, Services.GetRequiredService<ResourcePaneState>().Mode);
            Assert.AreEqual("Tags", storedGrouping);
            Assert.AreEqual(nameof(ResourcePaneMode.Resources), storedPaneMode);
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AppHost_LegacyTagsNavigationHandlesDisconnectedPersistence(bool grouping)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        var disconnectedKey = grouping ? BrowserStorageKeys.ResourcePaneGrouping : BrowserStorageKeys.ResourcePaneMode;
        var attempted = false;
        storage.OnSetUnprotectedAsync = (key, _) =>
        {
            if (key == disconnectedKey)
            {
                attempted = true;
                throw new JSDisconnectedException("The circuit disconnected during navigation.");
            }
        };
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.TagsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(attempted);
            Assert.IsTrue(cut.Instance.IsLoaded);
        });
    }

    [TestMethod]
    public async Task AppHost_StateGroupingCombinesUnknownStatesAndTracksResourceUpdates()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Unknown),
                ModelTestHelpers.CreateResource("hidden", state: KnownResourceState.Running, hidden: true),
                ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter)
            ], resourceChannelProvider: () => channel));
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "State") : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            var group = Assert.ContainsSingle(cut.FindAll(".resource-tag-group"));
            Assert.AreEqual("Unknown", group.GetAttribute("aria-label"));
            Assert.AreSequenceEqual(["api", "worker"], group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()));
        });

        await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running))]);
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["Running", "Unknown"], cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("aria-label")));
            Assert.AreSequenceEqual(["api", "worker"], cut.FindAll(".resource-tag-group .resource-row-name").Select(name => name.TextContent.Trim()));
        });
    }

    [TestMethod]
    public void AppHost_FilterButtonOpensPopoverAndShowsTooltipOnButton()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));

        var button = cut.Find("#resourcePaneFilterButton");
        Assert.AreEqual("Filters", button.GetAttribute("data-tooltip"));
        Assert.AreEqual("Filters", button.GetAttribute("aria-label"));
        Assert.AreEqual("false", button.GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".filter-popover-content"));
        button.Click();

        Assert.AreEqual("true", cut.Find("#resourcePaneFilterButton").GetAttribute("aria-expanded"));
        Assert.ContainsSingle(cut.FindAll(".filter-popover-content"));
        Assert.AreSequenceEqual(["Resource types", "State", "Health state", "Tags"], cut.FindAll(".resource-filter-group-name").Select(name => name.TextContent.Trim()));
    }

    [TestMethod]
    [DataRow("/structuredlogs")]
    [DataRow("/traces/detail/abc")]
    [DataRow("/metrics")]
    public async Task Standalone_RendersTelemetryResources(string path)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(isEnabled: false, whenConnected: Task.FromCanceled(new CancellationToken(canceled: true)));
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        Services.GetRequiredService<ResourcePaneState>().SetMode(ResourcePaneMode.Tags);
        Services.GetRequiredService<NavigationManager>().NavigateTo(path);

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.IsLoaded);
            Assert.AreSequenceEqual(["api", "worker"], cut.Instance.GetAllResourceNames());
            Assert.AreEqual(3, cut.FindAll(".resource-row").Count);
            Assert.AreEqual("2 telemetry sources", GetAllResourcesCountText(cut));
            var header = cut.Find(".resource-pane-group[aria-label='Telemetry sources'] .resource-tag-header");
            Assert.IsNotNull(header.QuerySelector(".resource-tag-link"));
            Assert.IsNotNull(header.QuerySelector(".resource-row-toggle"));
            Assert.IsEmpty(header.QuerySelectorAll(".resource-tag-action"));
        });
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
    }

    [TestMethod]
    public async Task Standalone_NewTelemetryAppearsAndSearchFiltersResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "worker"], cut.Instance.GetAllResourceNames()));

        await cut.FindComponent<FluentTextInput>().InvokeAsync(() =>
            cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("WORK"));

        cut.WaitForAssertion(() =>
        {
            var links = cut.FindAll(".resource-row-link");
            Assert.AreSequenceEqual([DashboardUrls.StructuredLogsUrl(), DashboardUrls.StructuredLogsUrl("worker")],
                links.Select(link => link.GetAttribute("href")));
            Assert.AreSequenceEqual(["api", "worker"], cut.Instance.GetAllResourceNames());
        });
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task EmptyPane_ShowsMessageAfterAllResources(bool appHostEnabled, bool hasResources)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: hasResources ? [ModelTestHelpers.CreateResource("api")] : [],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        if (!appHostEnabled && hasResources)
        {
            await AddTelemetryAsync("api");
        }
        Services.GetRequiredService<NavigationManager>().NavigateTo(appHostEnabled
            ? DashboardUrls.ResourceListUrl()
            : DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.IsLoaded);
            Assert.AreEqual(hasResources ? 2 : 1, cut.FindAll(".resource-row").Count);
        });

        if (hasResources)
        {
            await cut.FindComponent<FluentTextInput>().InvokeAsync(() =>
                cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("no-match"));
        }

        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll(".resource-row"));
            var message = Assert.ContainsSingle(cut.FindAll(".resource-pane-list > .aspire-pane-message"));
            Assert.AreEqual(appHostEnabled ? "No resources found" : "No telemetry sources", message.TextContent.Trim());
            Assert.AreEqual(cut.Find(".resource-row-all"), message.PreviousElementSibling);
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TelemetrySource_SubtitleAndAccessibilityDescriptionTrackAvailableSignals(bool appHostEnabled)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await AddTelemetryAsync("browser");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Comfortable));
        cut.WaitForAssertion(() =>
            Assert.AreSequenceEqual(["Structured logs"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent)));
        Assert.AreEqual("Telemetry sources; Structured logs",
            cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        var resource = CreateResource("browser");
        resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        await repository.AddTracesAsync(new(),
        [
            new ResourceSpans
            {
                Resource = resource,
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan("trace", "span", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1)) } } }
            }
        ]);
        cut.WaitForAssertion(() =>
            Assert.AreSequenceEqual(["Structured logs", "·", "Traces"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent)));
        Assert.AreEqual("Telemetry sources; Structured logs, Traces",
            cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));

        await repository.AddMetricsAsync(new(),
        [
            new ResourceMetrics
            {
                Resource = resource,
                ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(), Metrics = { CreateSumMetric("browser.requests", DateTime.UnixEpoch) } } }
            }
        ]);
        cut.WaitForAssertion(() =>
        {
            var subtitle = cut.Find(".resource-row-kind-telemetry .resource-row-sub");
            Assert.AreSequenceEqual(["Structured logs", "·", "Traces", "·", "Metrics"], subtitle.Children.Select(element => element.TextContent));
            var separators = subtitle.QuerySelectorAll(".resource-row-sep");
            Assert.AreEqual(2, separators.Length);
            AssertEx.All(separators, separator => Assert.AreEqual("true", separator.GetAttribute("aria-hidden")));
            Assert.AreEqual("Telemetry sources; Structured logs, Traces, Metrics",
                cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
        });

        await repository.ClearStructuredLogsAsync();
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["Traces", "·", "Metrics"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent));
            Assert.AreEqual($"Telemetry sources; Traces, Metrics; {Resources.Layout.ResourcePaneNoStructuredLogs}",
                cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
        });

        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Compact));
        Assert.AreEqual("browser", cut.Find(".resource-row-kind-telemetry .resource-row-text").TextContent.Trim());
        Assert.IsEmpty(cut.FindAll(".resource-row-kind-telemetry .resource-row-sub"));
        Assert.AreEqual($"Telemetry sources; Traces, Metrics; {Resources.Layout.ResourcePaneNoStructuredLogs}",
            cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
    }

    [TestMethod]
    public async Task Standalone_SelectingResourcesPreservesSelectionInPageUrls()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.MetricsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.Find(".resource-row-all a").Click();
        Assert.AreEqual("http://localhost/metrics", navigation.Uri);
        cut.Render();
        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("api")).Click();
        cut.Render();
        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("worker")).Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.AreSequenceEqual(["api", "worker"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(2, cut.Instance.GetSelectionTelemetryKeys(cut.Instance.SelectedResourceNames)?.Count);
        Assert.AreEqual("/traces?resource=api&resource=worker", cut.Instance.GetTabUrl(ResourceTab.Traces));
    }

    [TestMethod]
    public async Task Standalone_AllSourcesMetricsTab_KeepsAllSourcesScope()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        foreach (var name in new[] { "api", "worker" })
        {
            var resource = CreateResource(name);
            resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
            await repository.AddMetricsAsync(new(),
            [
                new ResourceMetrics
                {
                    Resource = resource,
                    ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(), Metrics = { CreateSumMetric("requests", DateTime.UnixEpoch) } } }
                }
            ]);
        }
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourcesUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindAll(".resource-row-kind-telemetry .resource-row-sub").Count(subtitle => subtitle.TextContent.Contains("Metrics"))));

        Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        Assert.AreEqual("/metrics", cut.Instance.GetTabUrl(ResourceTab.Metrics));
    }

    [TestMethod]
    public async Task ModifierClickAfterSelectAll_DoesNotAddHiddenTelemetrySources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: "Project", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker", resourceType: "Project", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await AddTelemetryAsync("browser");
        // Telemetry sources are filtered out, as they stay for someone who never turned on the pane's old toggle.
        var storage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneKinds ? (true, "Resources,Parameters") : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.MetricsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "worker"], cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));

        cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Single(link => link.GetAttribute("aria-label") == "api")
            .Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.AreSequenceEqual(["worker"], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    public async Task Standalone_RemovedTelemetrySource_DropsItsRowHandler()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api", "worker"], cut.Instance.TelemetryRowClickNames.Order()));

        // Without an AppHost, the telemetry subscription is the only one, so it removes the handlers of the sources
        // that are gone. Otherwise every source ever shown would keep its handler for the layout's lifetime.
        await Services.GetRequiredService<SqliteTelemetryRepository>().ClearSelectedSignalsAsync(new() { ["worker"] = [AspireDataType.Resource] });

        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll(".resource-row-kind-telemetry"));
            Assert.AreSequenceEqual(["api"], cut.Instance.TelemetryRowClickNames);
        });
    }

    [TestMethod]
    public async Task Standalone_ModifierClickAfterSelectAll_DeselectsOnlyThatResource()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("frontend");
        await AddTelemetryAsync("worker");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.MetricsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.Instance.SelectedResourceNames));

        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("frontend")).Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { MetaKey = true });
        cut.Render();

        Assert.AreSequenceEqual(["api", "worker"], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    public async Task Standalone_ChangingViewportPreservesLayoutAndRoute()
    {
        var desktop = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var mobile = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, desktop, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<CascadingValue<ViewportInformation>>(builder =>
            builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        var layout = cut.FindComponent<ResourcesLayout>().Instance;

        cut.Render(builder => builder.Add(p => p.Value, mobile).AddChildContent<ResourcesLayout>());
        Assert.AreSame(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.AreEqual("http://localhost/structuredlogs/resource/api", navigation.Uri);
        cut.Find(".resource-pane-open-button").Click();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));

        cut.Render(builder => builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.AreSame(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.AreEqual("http://localhost/structuredlogs/resource/api", navigation.Uri);
    }

    [TestMethod]
    public async Task AppHost_AllResourcesIncludesTelemetrySources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("browser");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api"], cut.Instance.GetAllResourceNames());
            // Telemetry sources are listed by default, so "all resources" covers browser too.
            Assert.AreSequenceEqual(["api", "browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
            Assert.AreSequenceEqual([DashboardUrls.StructuredLogsUrl("api"), DashboardUrls.StructuredLogsUrl("browser")],
                cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("href")));
            var header = cut.Find(".resource-pane-group[aria-label='Telemetry sources'] .resource-tag-header");
            Assert.IsEmpty(header.QuerySelectorAll(".resource-tag-action"));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Console));
        });

        // A selected telemetry source doesn't change the URLs of the selection's pages.
        navigation.NavigateTo(DashboardUrls.TracesUrl("browser"));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["browser"], cut.Instance.SelectedResourceNames);
            Assert.AreEqual("/metrics/resource/browser?duration=15", cut.Instance.AddSelectionToUrl("/metrics/resource/browser?duration=15"));
            Assert.IsFalse(cut.Instance.IsTabAvailable(ResourceTab.Console));
        });

        // Former telemetry pane links are ignored, so all resources still include the app's resources.
        navigation.NavigateTo("/structuredlogs?pane=telemetry");
        cut.Render();
        await AddTelemetryAsync("worker");
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api", "browser", "worker"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Console));
        });
    }

    [TestMethod]
    public async Task AppHost_AllResourcesFromTelemetrySourceDoesNotRestorePreviousSelection()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var stored = new ConcurrentDictionary<string, object?>();
        var sessionStorage = new TestSessionStorage
        {
            OnGetAsync = key => (stored.TryGetValue(key, out var value), value),
            OnSetAsync = (key, value) => stored[key] = value
        };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<ISessionStorage>(sessionStorage));
        await AddTelemetryAsync("browser");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], cut.Instance.GetAllResourceNames()));

        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.AreSequenceEqual(["api"], Assert.IsExactInstanceOfType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("browser"));
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.AreSequenceEqual(["browser"], Assert.IsExactInstanceOfType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync(new MouseEventArgs());
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(Assert.IsExactInstanceOfType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources]));
            Assert.AreEqual(DashboardUrls.ResourceListUrl(), new Uri(navigation.Uri).PathAndQuery);
            Assert.IsEmpty(cut.Instance.SelectedResourceNames);
        });
    }

    [TestMethod]
    public void AppHost_StillSubscribesToAppModelResources()
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.IsLoaded);
            Assert.AreSequenceEqual(["api"], cut.Instance.GetAllResourceNames());
        });
        Assert.AreEqual(1, client.ResourceSubscriptionCount);
        cut.Find(".resource-pane-open-button").Click();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    [TestMethod]
    public async Task OnInitialize_StartsBrowserStorageReadsConcurrently()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(
            isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        var collapsedKey = BrowserStorageKeys.CollapsedResourceNamesKey(client.ApplicationName);

        var expectedKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            BrowserStorageKeys.ResourcePaneCollapsed,
            BrowserStorageKeys.ResourcePaneWidth,
            BrowserStorageKeys.ResourcePaneMode,
            BrowserStorageKeys.ResourcePaneGrouping,
            BrowserStorageKeys.ResourcePaneKinds,
            BrowserStorageKeys.ResourcesShowHiddenResources,
            collapsedKey
        };
        var requestedKeys = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var allReadsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void RecordKey(string key)
        {
            requestedKeys.TryAdd(key, 0);
            if (expectedKeys.All(requestedKeys.ContainsKey))
            {
                allReadsStarted.TrySetResult();
            }
        }

        var sessionStorage = new TestSessionStorage
        {
            OnGetTaskAsync = async key =>
            {
                RecordKey(key);
                await allReadsStarted.Task;
                return (false, null);
            }
        };

        ResourceSetupHelpers.SetupResourcesLayout(
            this,
            viewport,
            client,
            configureServices: services => services.AddSingleton<ISessionStorage>(sessionStorage));

        var localStorage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        var appName = Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Aspire.Dashboard.Configuration.DashboardOptions>>().Value.GetApplicationNameOrDefault();
        expectedKeys.Add(BrowserStorageKeys.ResourceTagsKey(appName));
        expectedKeys.Add(BrowserStorageKeys.ResourceOrderKey(appName));
        localStorage.OnBeforeGetAsync = key =>
        {
            RecordKey(key);
            return allReadsStarted.Task;
        };
        localStorage.OnBeforeGetUnprotectedAsync = key =>
        {
            RecordKey(key);
            return allReadsStarted.Task;
        };
        localStorage.OnGetUnprotectedAsync = key => key switch
        {
            BrowserStorageKeys.ResourcePaneCollapsed => (true, true),
            BrowserStorageKeys.ResourcePaneWidth => (true, 320),
            BrowserStorageKeys.ResourcePaneGrouping => (true, nameof(ResourcePaneGrouping.State)),
            _ => (false, null)
        };

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        await allReadsStarted.Task.DefaultTimeout();
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.IsLoaded);
            Assert.Contains("pane-collapsed", cut.Find(".resources-layout").ClassList);
        });
    }

    [TestMethod]
    public async Task OnInitialize_WhenConnectedCompletesLater_LoadsCollapsedResourceNames()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var whenConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = ModelTestHelpers.CreateResource("parent");
        var child = ModelTestHelpers.CreateResource("child", properties: new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("parent"), false, null, 0, null, false)
        });
        var client = new TestDashboardClient(
            isEnabled: true,
            initialResources: [parent, child],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            whenConnected: whenConnected.Task);
        var collapsedKey = BrowserStorageKeys.CollapsedResourceNamesKey(client.ApplicationName);

        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        var localStorage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        var collapsedRequested = false;
        localStorage.OnGetAsync = key =>
        {
            if (key == collapsedKey)
            {
                collapsedRequested = true;
                return (true, new List<string> { parent.PersistentKey });
            }

            return (false, null);
        };

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("parent"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        Assert.IsFalse(collapsedRequested);
        whenConnected.SetResult();

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.IsLoaded);
            Assert.IsTrue(collapsedRequested);
            Assert.ContainsSingle(cut.FindAll("[data-resource-name='parent']"));
            Assert.IsEmpty(cut.FindAll("[data-resource-name='child']"));
        });
    }

    [TestMethod]
    public void OnInitialize_WhenStoredPaneModeMatches_SkipsRedundantWrite()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(
            isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);

        var localStorage = Assert.IsExactInstanceOfType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        localStorage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneMode
            ? (true, nameof(ResourcePaneMode.Resources))
            : (false, null);
        var paneModeWrites = 0;
        localStorage.OnSetUnprotectedAsync = (key, _) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneMode)
            {
                paneModeWrites++;
            }
        };

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        Assert.AreEqual(0, paneModeWrites);
    }

    [TestMethod]
    public async Task Standalone_TelemetrySourceSelectionResolvesInstancesByStableName()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api", instanceId: "a");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api-a"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.IsNotNull(cut.Instance.SelectedTelemetryOnlyResource);
            Assert.AreSequenceEqual([DashboardUrls.StructuredLogsUrl("api")],
                cut.FindAll(".resource-row-kind-telemetry .resource-row-link").Select(link => link.GetAttribute("href")));
        });

        // A second instance changes the labels, but the open link still selects the service: now both instances.
        await AddTelemetryAsync("api", instanceId: "b");
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames);
            Assert.AreSequenceEqual(["api-a", "api-b"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.IsTrue(cut.Instance.IsMultiSelection);
            Assert.IsNull(cut.Instance.SelectedTelemetryOnlyResource);
            var rows = cut.FindAll(".resource-row-kind-telemetry");
            AssertEx.All(rows, row => Assert.IsTrue(row.ClassList.Contains("selected")));
            Assert.AreSequenceEqual([DashboardUrls.StructuredLogsUrl("api-a"), DashboardUrls.StructuredLogsUrl("api-b")],
                rows.Select(row => row.QuerySelector(".resource-row-link")!.GetAttribute("href")));
        });

        // Deselecting an instance keeps the other one.
        cut.FindAll(".resource-row-kind-telemetry .resource-row-link").Single(link => link.GetAttribute("aria-label") == "api-a")
            .Click(new MouseEventArgs { CtrlKey = true });
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.AreSequenceEqual(["api-b"], cut.Instance.SelectedResourceNames);
            Assert.AreSequenceEqual(["api-b"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.IsFalse(cut.Instance.IsMultiSelection);
            Assert.AreEqual("b", cut.Instance.SelectedTelemetryOnlyResource?.Resource.InstanceId);
        });
    }

    [TestMethod]
    public async Task Standalone_TelemetrySourceWithGuidInstancesLinksByCompositeName()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        const string firstInstanceId = "0196c8ad-5f42-7c3e-9a1b-2d3e4f5a6b7c";
        const string secondInstanceId = "0196c8ad-5f42-7c3e-9a1b-aaaabbbbcccc";
        await AddTelemetryAsync("api", firstInstanceId);
        await AddTelemetryAsync("api", secondInstanceId);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        // Rows show the shortened instance ID, and link by the full one.
        cut.WaitForAssertion(() =>
        {
            var links = cut.FindAll(".resource-row-kind-telemetry .resource-row-link");
            Assert.AreSequenceEqual(["api-4f5a6b7c", "api-bbbbcccc"], links.Select(link => link.GetAttribute("aria-label")));
            Assert.AreSequenceEqual([DashboardUrls.StructuredLogsUrl($"api-{firstInstanceId}"), DashboardUrls.StructuredLogsUrl($"api-{secondInstanceId}")],
                links.Select(link => link.GetAttribute("href")));
        });

        // Telemetry pages link to a source by its label, which still selects it.
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("api-bbbbcccc"));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(secondInstanceId, cut.Instance.SelectedTelemetryOnlyResource?.Resource.InstanceId);
            Assert.IsTrue(cut.FindAll(".resource-row-kind-telemetry")[1].ClassList.Contains("selected"));
        });
    }

    [TestMethod]
    public async Task AppHost_ParameterWithTelemetryShowsItOnTelemetryPages()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api"),
                ModelTestHelpers.CreateResource("browser", resourceType: KnownResourceTypes.Parameter)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await AddTelemetryAsync("browser");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("browser"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        // Telemetry named after the parameter is the parameter's, as it is for any resource, so it isn't a telemetry source.
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Instance.SelectedResource?.IsParameter);
            Assert.IsEmpty(cut.FindAll(".resource-row-kind-telemetry"));
            Assert.AreSequenceEqual(["browser"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.AreSequenceEqual(["browser"], cut.Instance.GetPaneTelemetryKeys(includeHiddenResources: false).Select(key => key.GetCompositeName()));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Overview));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.StructuredLogs));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Traces));
            Assert.IsTrue(cut.Instance.IsTabAvailable(ResourceTab.Metrics));
            Assert.IsFalse(cut.Instance.IsTabAvailable(ResourceTab.Console));

            var parameterRow = cut.Find(".resource-row-kind-parameter");
            Assert.IsFalse(parameterRow.ClassList.Contains("resource-row-unavailable"));
            Assert.AreEqual(DashboardUrls.StructuredLogsUrl("browser"), parameterRow.QuerySelector(".resource-row-link")!.GetAttribute("href"));
        });
    }

    private Task AddTelemetryAsync(string name, string? instanceId = null)
    {
        var resource = CreateResource(name, instanceId);
        if (instanceId is null)
        {
            resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        }

        return Services.GetRequiredService<SqliteTelemetryRepository>().AddLogsAsync(new AddContext(),
        [
            new ResourceLogs
            {
                Resource = resource,
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord() } } }
            }
        ]);
    }
}
