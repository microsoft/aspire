// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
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
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Layout;

[UseCulture("en-US")]
public class ResourcesLayoutTests : DashboardTestContext
{
    [Theory]
    [InlineData("Waiting for Deployment", "info", true, "state-pending")]
    [InlineData("Canceled", "info", false, "state-neutral")]
    [InlineData("Provisioned", "success", false, "state-success")]
    [InlineData("Failed to provision", "error", false, "state-error")]
    [InlineData("Unsupported", "warning", false, "state-warning")]
    public void CustomResourceState_UsesProgressAndStyle(string state, string style, bool inProgress, string expected)
    {
        var resource = ModelTestHelpers.CreateResource(stateText: state, stateStyle: style, isStateInProgress: inProgress);

        Assert.Equal(expected, resource.GetStateClass());
    }

    [Theory]
    [InlineData(KnownResourceState.Building, "state-pending")]
    [InlineData(KnownResourceState.Waiting, "state-pending")]
    [InlineData(KnownResourceState.Running, "state-success")]
    [InlineData(KnownResourceState.FailedToStart, "state-error")]
    public void KnownResourceState_TakesPrecedenceOverProgress(KnownResourceState state, string expected)
    {
        var resource = ModelTestHelpers.CreateResource(state: state, isStateInProgress: true);

        Assert.Equal(expected, resource.GetStateClass());
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, "state-success")]
    [InlineData(HealthStatus.Degraded, "state-warning")]
    [InlineData(HealthStatus.Unhealthy, "state-warning")]
    public void RunningResourceState_UsesWarningStyleUnlessHealthy(HealthStatus healthStatus, string expected)
    {
        var resource = ModelTestHelpers.CreateResource(state: KnownResourceState.Running, reportHealthStatus: healthStatus);

        Assert.Equal(expected, resource.GetStateClass());
    }

    [Theory]
    [InlineData(KnownResourceState.Exited, -1, "state-error")]
    [InlineData(KnownResourceState.Finished, 1, "state-error")]
    [InlineData(KnownResourceState.Exited, 0, "state-neutral")]
    [InlineData(KnownResourceState.Finished, 0, "state-neutral")]
    [InlineData(KnownResourceState.Exited, null, "state-neutral")]
    [InlineData(KnownResourceState.Finished, null, "state-neutral")]
    public void StoppedResourceState_UsesErrorStyleOnlyForNonZeroExitCode(KnownResourceState state, int? exitCode, string expected)
    {
        var properties = new Dictionary<string, ResourcePropertyViewModel>();
        if (exitCode is int code)
        {
            properties.Add(KnownProperties.Resource.ExitCode, new(KnownProperties.Resource.ExitCode, Value.ForNumber(code),
                isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false));
        }

        var resource = ModelTestHelpers.CreateResource(state: state, properties: properties);

        Assert.Equal(expected, resource.GetStateClass());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CollapsedPane_PickerSelectsResourceAndCloses(bool appHostEnabled, bool selected)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var picker = cut.Find("#resourcePanePickerButton");
        Assert.Equal(selected ? "api" : appHostEnabled ? "All resources" : "All sources", picker.TextContent.Trim());
        Assert.Equal("dialog", picker.GetAttribute("aria-haspopup"));
        Assert.Equal("false", picker.GetAttribute("aria-expanded"));
        var iconClass = appHostEnabled && selected ? ".resource-row-icon" : ".resource-header-icon";
        Assert.Single(picker.QuerySelectorAll($"[slot='start'] > {iconClass}"));
        Assert.Empty(cut.FindAll(".resource-header-row > .resource-header-icon"));
        Assert.Empty(cut.FindAll(".resource-pane"));

        await picker.ClickAsync(new MouseEventArgs());

        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".resource-picker-popover .resource-pane"));
        Assert.Equal("auto", cut.Find(".resource-picker-popover").GetAttribute("popover"));
        Assert.Empty(cut.FindAll(".resource-pane-resizer"));
        Assert.Single(cut.FindAll(".resource-pane-popup .resource-pane-search"));
        Assert.Empty(cut.FindAll("#resourcePaneFilterButton"));
        Assert.Empty(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.False(cut.Find(".resource-pane-popup").HasAttribute("inert"));
        await cut.Find(".resource-row-link[aria-label='cache']").ClickAsync(new MouseEventArgs());
        Assert.Equal(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("cache") : DashboardUrls.StructuredLogsUrl("cache"),
            new Uri(navigation.Uri).PathAndQuery);
        Assert.Equal("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-pane"));

        cut.Render();
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("cache", cut.Find("#resourcePanePickerButton").TextContent.Trim());
        Assert.Contains("pane-collapsed", cut.Find(".resources-layout").ClassList);
    }

    [Theory]
    [InlineData(true, "None")]
    [InlineData(true, "Control")]
    [InlineData(true, "Shift")]
    [InlineData(true, "Meta")]
    [InlineData(false, "None")]
    [InlineData(false, "Control")]
    [InlineData(false, "Shift")]
    [InlineData(false, "Meta")]
    public async Task CollapsedPane_SelectingAllClosesPicker(bool appHostEnabled, string modifier)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync(new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        });
        cut.Render();

        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(appHostEnabled ? DashboardUrls.ResourceListUrl() : DashboardUrls.StructuredLogsUrl(), new Uri(navigation.Uri).PathAndQuery);
        Assert.Equal("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-pane"));
    }

    [Fact]
    public async Task CollapsedPane_PickerDismissesAndExpandingRestoresSidebar()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(cut.Instance.OnResourcePickerClosedAsync);

        Assert.Equal("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-pane"));
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());

        Assert.Single(cut.FindAll(".resources-layout > .resource-pane"));
        Assert.Empty(cut.FindAll("#resourcePanePickerButton"));
        Assert.Single(cut.FindAll(".resource-pane-resizer"));
        Assert.Single(cut.FindAll(".resource-header-row > .resource-header-icon"));
        Assert.Single(cut.FindAll("#resourcePaneFilterButton"));
        Assert.Single(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.Equal("api", cut.Find(".resource-title").TextContent.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaneCollapsePreference_IsSavedAndRestoredByANewLayout(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());
        if (!collapsed)
        {
            await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());
        }

        var storage = Services.GetRequiredService<ILocalStorage>();
        var saved = await storage.GetUnprotectedAsync<bool>(BrowserStorageKeys.ResourcePaneCollapsed);
        Assert.True(saved.Success);
        Assert.Equal(collapsed, saved.Value);
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var restored = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        restored.WaitForAssertion(() => Assert.True(restored.Instance.ViewModel.IsLoaded));
        Assert.Equal(collapsed, restored.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
    }

    [Fact]
    public async Task Dispose_WhileModuleImportIsPending_ReleasesModuleWithoutRegisteringListeners()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var import = TestJSObjectReference.SetupImport(this, "./Components/Layout/ResourcesLayout.razor.js");
        var module = new TestJSObjectReference();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(import.Invocations));

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        await cut.InvokeAsync(() => import.SetResult(module));

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => Task.FromResult(module.DisposeCount == 1),
            "The module imported after disposal was not released.");
        Assert.Empty(module.Invocations);
    }

    [Theory]
    [InlineData("registerRouteTransitions")]
    [InlineData("registerPaneInteractions")]
    public async Task Dispose_WhileListenerRegistrationIsPending_StopsSetup(string registration)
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
                if (identifier == registration)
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

        Assert.Equal(1, module.DisposeCount);
        Assert.Empty(module.RejectedInvocations);
        Assert.False(Renderer.UnhandledException.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MobilePicker_UsesDrawerRegardlessOfDesktopCollapsePreference(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, collapsed) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await cut.Find(".resource-pane-open-button").ClickAsync(new MouseEventArgs());

        Assert.Contains("drawer-open", cut.Find(".resources-layout").ClassList);
        Assert.False(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.Single(cut.FindAll("#resourcePaneFilterButton"));
        Assert.Single(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.Empty(cut.FindAll("#resourcePanePickerButton"));
        Assert.Empty(cut.FindAll(".resource-picker-popover"));
    }

    [Theory]
    [InlineData(true, "Control")]
    [InlineData(true, "Shift")]
    [InlineData(true, "Meta")]
    [InlineData(false, "Control")]
    [InlineData(false, "Shift")]
    [InlineData(false, "Meta")]
    public async Task CollapsedPane_ModifierSelectionKeepsPickerOpen(bool appHostEnabled, string modifier)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var api = ModelTestHelpers.CreateResource("api-instance", displayName: "api");
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [api, ModelTestHelpers.CreateResource("cache"), ModelTestHelpers.CreateResource("worker")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
            await AddTelemetryAsync("worker");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl(api.Name) : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());

        await cut.Find(".resource-row-link[aria-label='worker']").ClickAsync(new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        });
        cut.Render();
        Assert.Equal(modifier == "Shift" ? ["api", "cache", "worker"] : ["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".resource-picker-popover .resource-pane"));

        await cut.Find(".resource-row-link[aria-label='cache']").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-pane"));
    }

    [Theory]
    [InlineData("preset")]
    [InlineData("state")]
    [InlineData("hidden")]
    public async Task CollapsedPane_PickerShowsResetButtonOnlyWhileFiltered(string filter)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.FailedToStart),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("internal", state: KnownResourceState.Running, hidden: true)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name]").Count));

        if (filter == "state")
        {
            var running = GetFilterCheckboxes(OpenFilter(cut), "states").Single(box => box.Instance.Label == "Running");
            await running.InvokeAsync(() => running.Instance.ValueChanged.InvokeAsync(false));
        }
        else if (filter == "hidden")
        {
            await cut.InvokeAsync(() => cut.Instance.ViewModel.ShowHiddenResources = true);
        }

        await cut.Find(".resource-pane-toggle-button").ClickAsync(new MouseEventArgs());
        if (filter == "preset")
        {
            // Filtering from the Overview applies to the picker without opening it over the page.
            await cut.InvokeAsync(() => cut.Instance.ViewModel.ToggleOverviewStatusFilter(HealthBucket.Attention));
            Assert.Equal(HealthBucket.Attention, cut.Instance.ViewModel.OverviewStatusFilter);
            Assert.Empty(cut.FindAll(".resource-pane"));
        }

        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        Assert.Equal(filter == "hidden" ? 3 : 1, cut.FindAll(".resource-picker-popover [data-resource-name]").Count);
        Assert.Empty(cut.FindAll("#resourcePaneFilterButton"));
        Assert.Empty(cut.FindAll("#resourcePaneGroupingButton"));

        var focusCount = GetSearchFocusCount();
        await cut.Find(".resource-picker-popover .resource-pane-filter-reset").ClickAsync(new MouseEventArgs());

        Assert.Equal(2, cut.FindAll(".resource-picker-popover [data-resource-name]").Count);
        Assert.Empty(cut.FindAll(".resource-pane-filter-reset"));
        cut.WaitForAssertion(() => Assert.Equal(focusCount + 1, GetSearchFocusCount()));

        int GetSearchFocusCount() => JSInterop.Invocations.Count(call => call.Identifier == "focusResourcePaneSearch");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollapsedPane_ModifierDeselectingLastResourceKeepsPickerOpen(bool appHostEnabled)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, true) : (false, null);
        if (!appHostEnabled)
        {
            await AddTelemetryAsync("api");
            await AddTelemetryAsync("cache");
        }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("api") : DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        await cut.Find(".resource-row-link[aria-label='api']").ClickAsync(new MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".resource-picker-popover .resource-pane"));

        navigation.NavigateTo(appHostEnabled ? DashboardUrls.ResourceOverviewUrl("cache") : DashboardUrls.StructuredLogsUrl("cache"));
        cut.Render();
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-pane"));
    }

    [Theory]
    [InlineData("Control")]
    [InlineData("Shift")]
    [InlineData("Meta")]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key switch
        {
            BrowserStorageKeys.ResourcePaneCollapsed => (true, true),
            BrowserStorageKeys.ResourcePaneGrouping => (true, nameof(ResourcePaneGrouping.ResourceType)),
            _ => (false, null)
        };
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        var click = new MouseEventArgs
        {
            CtrlKey = modifier == "Control",
            ShiftKey = modifier == "Shift",
            MetaKey = modifier == "Meta"
        };
        const string header = ".resource-picker-popover [data-resource-group-key='ResourceType:Project'] .resource-tag-toggle";
        await cut.Find(header).ClickAsync(click);
        cut.Render();

        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        await cut.Find(header).ClickAsync(click);
        cut.Render();
        // A Ctrl or Cmd click on the selected group removes it from the selection. A shift-click selects the group
        // again, and selecting what's already selected keeps it.
        string[] expected = modifier == "Shift" ? ["api", "worker"] : [];
        Assert.Equal(expected, cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".resource-picker-popover .resource-pane"));
    }

    [Fact]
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

        const string toggle = ".resource-picker-popover [data-resource-group-key='ResourceType:Project'] .resource-tag-toggle";
        const string api = ".resource-picker-popover .resource-row-link[aria-label='api']";
        const string cache = ".resource-picker-popover .resource-row-link[aria-label='cache']";

        var cut = await RenderPickerAsync();
        Assert.Single(cut.FindAll(api));
        await cut.Find(toggle).ClickAsync(new MouseEventArgs());
        Assert.Equal("true", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var restored = await RenderPickerAsync();
        Assert.Equal("false", restored.Find(toggle).GetAttribute("aria-expanded"));
        Assert.Empty(restored.FindAll(api));
        Assert.Single(restored.FindAll(cache));

        await restored.Find(toggle).ClickAsync(new MouseEventArgs());
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);

        var expanded = await RenderPickerAsync();
        Assert.Equal("true", expanded.Find(toggle).GetAttribute("aria-expanded"));
        Assert.Single(expanded.FindAll(api));

        async Task<IRenderedComponent<ResourcesLayout>> RenderPickerAsync()
        {
            var layout = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
            layout.WaitForAssertion(() => Assert.True(layout.Instance.ViewModel.IsLoaded));
            await layout.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
            return layout;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollapsedPane_GraphTagSelection_KeepsPickerOpenOnlyWhenKeepingListPosition(bool keepListPosition)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resources = new[] { ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache") };
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: resources, resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await Services.GetRequiredService<ILocalStorage>().SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, true);
        await Services.GetRequiredService<ResourceTagStore>().AddTagAsync("api", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("cache"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());

        // Shift+click on a graph group replaces the selection, like a plain click, but keeps the list as it is.
        await cut.InvokeAsync(() => cut.Instance.ViewModel.SelectTagGroupAsync("Backend", toggle: false, keepListPosition, resources, showHiddenResources: false));
        cut.Render();

        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(keepListPosition ? "true" : "false", cut.Find("#resourcePanePickerButton").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task SelectedRow_ClickedAgain_KeepsSelection()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var url = navigation.Uri;

        // A second click on the only selected resource doesn't clear the selection, which would widen the console
        // logs to every resource. "All resources" is the explicit way to do that.
        await cut.Find(".resource-row[data-resource-name='api'] .resource-row-link").ClickAsync();
        cut.Render();

        Assert.Equal(url, navigation.Uri);
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Single(cut.FindAll(".resource-row.selected"));
    }

    [Theory]
    [InlineData(true, "api")]
    [InlineData(true, "cache")]
    [InlineData(false, "api")]
    [InlineData(false, "cache")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await cut.Find($".resource-row-link[aria-label='{resourceName}']").ClickAsync();
        cut.Render();

        Assert.Equal(DashboardUrls.TracesUrl(resourceName), new Uri(navigation.Uri).PathAndQuery);
        Assert.Equal([resourceName], cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping
            ? (true, nameof(ResourcePaneGrouping.ResourceType))
            : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.AddResourceSelection(DashboardUrls.TraceDetailUrl("abc", "span"), ["api", "worker"]));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await SelectAllInGroupAsync(cut, "Project");
        cut.Render();

        Assert.Equal("/traces?resource=api&resource=worker", new Uri(navigation.Uri).PathAndQuery);
        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
                    storedSelection = Assert.IsType<List<string>>(value);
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
        Assert.False(cut.Instance.ViewModel.IsLoaded);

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
            Assert.Single(cut.FindAll("[data-resource-name='api']"));
            Assert.Equal(expectedUrl, new Uri(navigation.Uri).PathAndQuery);
        });
    }

    [Fact]
    public async Task TabOverflowRegistration_UsesStableLayoutIdForCleanup()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations["registerTabOverflow"]));

        var registration = Assert.Single(JSInterop.Invocations["registerTabOverflow"]);
        var registrationId = Assert.IsType<string>(registration.Arguments[0]);
        Assert.NotEmpty(registrationId);

        await DisposeComponentsAsync();

        var cleanup = Assert.Single(JSInterop.Invocations["unregisterTabOverflow"]);
        Assert.Equal(registrationId, Assert.IsType<string>(Assert.Single(cleanup.Arguments)));
    }

    [Theory]
    [InlineData(KnownResourceTypes.Project, KnownProperties.Project.Path, "MyFrontend.csproj")]
    [InlineData(KnownResourceTypes.Container, KnownProperties.Container.Image, "postgres:17")]
    [InlineData(KnownResourceTypes.Executable, KnownProperties.Executable.Path, "worker.exe")]
    [InlineData("PostgresDatabase", KnownProperties.Resource.Source, "catalogdb")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Compact));
        Assert.Empty(cut.FindAll(".resource-row-source"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        // The Source column is the source alone; the type is in the name column, before the state dot.
        var source = cut.Find("[data-resource-name='source'] .resource-row-source-value");
        Assert.Equal(value, source.TextContent);
        Assert.Equal(original, source.GetAttribute("data-tooltip"));
        Assert.Equal($"Source: {original}", source.GetAttribute("aria-label"));
        Assert.Equal("0", source.GetAttribute("tabindex"));
        Assert.Equal(type, cut.Find("[data-resource-name='source'] .resource-row-meta .resource-row-type").TextContent);
        // A resource without a source keeps an empty track, so the columns stay aligned.
        Assert.Empty(cut.FindAll("[data-resource-name='empty'] .resource-row-source-value"));
        Assert.Equal(2, cut.FindAll(".resource-row-source").Count);
        Assert.Empty(cut.FindAll(".resource-relationship-summary, .resource-row-dependencies, .resource-row-references"));
    }

    [Fact]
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
        var clock = Assert.IsType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(stopped).AddMinutes(1);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        // A two-line row shows the age after the state. A stopped resource's is how long ago it stopped, which says
        // more than how long ago it started. The tooltip only adds the exact time; the accessible name has both.
        var workerTime = cut.Find("[data-resource-name='worker'] .resource-row-sidebar-start time");
        Assert.Equal("Stopped 1m ago", workerTime.TextContent);
        Assert.Equal(stopped.ToString("O", System.Globalization.CultureInfo.InvariantCulture), workerTime.GetAttribute("datetime"));
        Assert.Equal("2:00:37 PM", workerTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        Assert.Equal("Stopped 1m ago (2:00:37 PM)", workerTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);
        var apiTime = cut.Find("[data-resource-name='api'] .resource-row-sidebar-start time");
        Assert.Equal("11:00:37 AM", apiTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        Assert.Equal("Started 3h ago (11:00:37 AM)", apiTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);

        // The expanded list shows the same short age; the state beside it says which it is.
        ResourceSetupHelpers.ToggleResourceList(cut);
        var wideWorkerTime = cut.Find("[data-resource-name='worker'] .resource-row-wide-metadata time");
        Assert.Equal("Stopped 1m ago", wideWorkerTime.TextContent.Trim());
        Assert.Equal("2:00:37 PM", wideWorkerTime.GetAttribute("data-tooltip"), ignoreWhiteSpaceDifferences: true);
        Assert.Equal("Stopped 1m ago (2:00:37 PM)", wideWorkerTime.GetAttribute("aria-label"), ignoreWhiteSpaceDifferences: true);
        Assert.Equal("Started 3h ago", cut.Find("[data-resource-name='api'] .resource-row-wide-metadata time").TextContent.Trim());
    }

    [Fact]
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
        var clock = Assert.IsType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(started).AddMinutes(10);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        // Two-line rows show the age after the state; a compact row has no room for it.
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        Assert.Equal(["Started 10m ago", "Started 10m ago"], cut.FindAll(".resource-row-sidebar-start time").Select(time => time.TextContent));
    }

    [Theory]
    [InlineData(ResourceListDensity.Compact)]
    [InlineData(ResourceListDensity.Comfortable)]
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
        var clock = Assert.IsType<TestTimeProvider>(Services.GetRequiredService<BrowserTimeProvider>());
        clock.UtcNow = new DateTimeOffset(api.StartTimeStamp!.Value).AddMinutes(10);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));
        var compact = density is ResourceListDensity.Compact;
        Assert.Empty(cut.FindAll(".resource-row-wide-metadata"));
        Assert.Equal("Running", GetStateText(cut.Find("[data-resource-name='api']")));
        // A compact sidebar row is a single line without the start time. The expanded list below has a column for it.
        Assert.Equal(compact ? [] : ["Started 10m ago"], cut.FindAll("[data-resource-name='api'] time").Select(time => time.TextContent));
        if (!compact)
        {
            var separator = cut.Find("[data-resource-name='api'] .state-dot + span + .resource-row-sep:has(+ .resource-row-sidebar-start)");
            Assert.Equal("·", separator.TextContent);
            Assert.Equal("true", separator.GetAttribute("aria-hidden"));
            Assert.Empty(cut.FindAll("[data-resource-name='missing'] .resource-row-sep"));
        }
        Assert.Equal("Finished", GetStateText(cut.Find("[data-resource-name='finished']")));
        Assert.Empty(cut.FindAll(".resource-pane-canvas-toggle"));
        ResourceSetupHelpers.ToggleResourceList(cut);

        var row = cut.Find("[data-resource-name='api']");
        // The URLs column is the resources grid's: the URL opens in a new tab, and the tcp address isn't a link but takes
        // focus for its tooltip. Addresses are masked. The internal and inactive URLs aren't listed.
        var urls = row.QuerySelector(".resource-row-endpoints fluent-overflow")!;
        Assert.True(cut.FindComponent<UrlsColumnDisplay>().Instance.UseNeutralOverflowButton);
        var link = Assert.Single(urls.QuerySelectorAll("a"));
        Assert.Equal(address, link.GetAttribute("href"));
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("Friendly API", link.TextContent);
        Assert.Equal(DashboardUIHelpers.MaskUrlForDisplay(address), link.GetAttribute("data-tooltip"));
        var tcp = Assert.Single(urls.QuerySelectorAll("span[tabindex='0']"));
        Assert.Equal(DashboardUIHelpers.MaskUrlForDisplay(tcpAddress), tcp.TextContent);
        // The URLs column has the links, so the row has no open-URL button that would repeat the first one.
        Assert.Empty(row.QuerySelectorAll(".resource-row-primary-endpoint"));
        var health = row.QuerySelector(".resource-row-health")!;
        Assert.Empty(row.QuerySelectorAll(".resource-row-health-status"));
        Assert.Equal("Running", GetStateText(row));
        Assert.Contains("Healthy", row.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
        Assert.Empty(cut.FindAll(".resource-pane-canvas-toggle"));
        var time = health.QuerySelector(".resource-row-start-time time")!;
        Assert.Equal(api.StartTimeStamp!.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture), time.GetAttribute("datetime"));
        // Every row repeats its age, so the row shows the verb and a short age; the tooltip adds the exact time.
        Assert.Equal("Started 10m ago", time.TextContent.Trim());
        Assert.Equal(FormatHelpers.FormatTooltipDateTime(clock, api.StartTimeStamp.Value), time.GetAttribute("data-tooltip"));
        Assert.Equal($"Started 10m ago ({FormatHelpers.FormatTooltipDateTime(clock, api.StartTimeStamp.Value)})", time.GetAttribute("aria-label"));
        Assert.Equal("above", time.GetAttribute("data-tooltip-positioning"));
        Assert.Equal("0", time.GetAttribute("tabindex"));
        var absent = cut.Find("[data-resource-name='missing'] .resource-row-wide-metadata");
        // A resource with no source leaves the Source column empty; its type is in the name column.
        Assert.Equal(string.Empty, absent.TextContent.Trim());
        Assert.Empty(absent.QuerySelectorAll("time, .url-container"));
        var parameter = cut.Find("[data-resource-name='key'] .resource-row-wide-metadata");
        Assert.Equal(string.Empty, parameter.TextContent.Trim());
        Assert.Empty(parameter.QuerySelectorAll("time, .resource-row-health-status, .url-container"));

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        ResourceSetupHelpers.ToggleResourceList(cut);
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.Equal("Started 11m ago",
            cut.Find("[data-resource-name='api'] .resource-row-health time").TextContent.Trim()));

        // In the full-page list, a compact row ends its name column with the type and then the state dot, as the
        // sidebar does, next to the Started column. There is one dot per row.
        if (compact)
        {
            var dot = Assert.Single(cut.FindAll("[data-resource-name='api'] .resource-row-meta-state"));
            Assert.Equal("resource-row-meta", dot.ParentElement!.ClassName);
        }

        // Compact rows show the state as a dot that names it in its tooltip. The other densities spell it out.
        string? GetStateText(AngleSharp.Dom.IElement resourceRow) => compact
            ? resourceRow.QuerySelector(".resource-row-meta-state")!.GetAttribute("data-tooltip")
            : resourceRow.QuerySelector(".state-dot + span")!.TextContent;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        const string row = "[data-resource-name='setting']";
        const string cell = row + " .resource-row-endpoints";
        Assert.Equal(valueSource, cut.Find($"{row} .resource-row-source").TextContent.Trim());
        Assert.Equal(valueSourcePath, cut.Find($"{row} .resource-row-source-value").GetAttribute("data-tooltip"));
        Assert.Null(cut.Find($"{row} .resource-row-wide-metadata").GetAttribute("aria-hidden"));
        var mask = DashboardUIHelpers.GetMaskingText(8).Text;
        var value = cut.Find($"{cell} .grid-value");
        Assert.Equal(secret ? mask : parameterValue, value.TextContent.Trim());
        Assert.Equal(secret ? null : parameterValue, value.GetAttribute("data-tooltip"));

        await AssertVisualizerAsync();

        var maskButtons = cut.FindAll($"{cell} .grid-value-mask-button");
        if (secret)
        {
            await Assert.Single(maskButtons).ClickAsync(new());
            Assert.Equal(parameterValue, cut.Find($"{cell} .grid-value").TextContent.Trim());
            await AssertVisualizerAsync();
            await cut.Find($"{cell} .grid-value-mask-button").ClickAsync(new());
            Assert.Equal(mask, cut.Find($"{cell} .grid-value").TextContent.Trim());
        }
        else
        {
            Assert.Empty(maskButtons);
        }

        async Task AssertVisualizerAsync()
        {
            await cut.Find($"{cell} fluent-button[aria-label='Open in text visualizer']").ClickAsync(new());
            var dialog = Assert.IsAssignableFrom<IDialogInstance>(dialogService.LastInstance);
            var content = Assert.IsType<TextVisualizerDialogViewModel>(dialog.Options.Parameters["Content"]);
            Assert.Equal(parameterValue, content.Text);
            Assert.Equal(secret, content.ContainsSecret);
            await dialog.CloseAsync();
        }
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        var cell = cut.Find("[data-resource-name='setting'] .resource-row-endpoints");
        Assert.Equal("Value not set", cell.TextContent.Trim());
        await cell.QuerySelector("button")!.ClickAsync(new());
        Assert.Equal("/resources/setting", new Uri(Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var originalUrl = navigation.Uri;
        var fallback = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for cache");
        var expected = fallback.Instance.ItemsProvider().Select(item => (item.Text, item.IsDivider, item.IsDisabled)).ToArray();

        await cut.InvokeAsync(() => cut.Instance.OpenResourceContextMenuAsync("cache", 20, 40));

        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == "resource-pane-context-menu-anchor");
        Assert.True(menu.Instance.Open);
        Assert.Equal("cache", menu.Instance.Items[0].Text);
        Assert.True(menu.Instance.Items[0].IsHeader);
        Assert.Equal(expected, menu.Instance.Items.Skip(1).Select(item => (item.Text, item.IsDivider, item.IsDisabled)));
        Assert.Equal([("enabled", readOnly), ("disabled", true)], menu.Instance.Items
            .Where(item => item.Text is "enabled" or "disabled" or "hidden").Select(item => (item.Text, item.IsDisabled)));
        Assert.Equal(["api", "cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(originalUrl, navigation.Uri);

        if (!readOnly)
        {
            await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Text == "enabled").OnClick!);
            cut.WaitForAssertion(() => Assert.Equal([("cache", "enabled")], executed));
        }
    }

    [Fact]
    public async Task FullCanvas_ReusesFilteredGroupedPaneAndCollapsesOnNavigation()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("api", "Public");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var search = cut.FindComponent<FluentTextInput>();
        await cut.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("api"));
        var groups = cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")).ToArray();
        var rows = cut.FindAll(".resource-row").Select(r => r.GetAttribute("data-resource-name")).ToArray();
        var url = navigation.Uri;

        ResourceSetupHelpers.ToggleResourceList(cut);

        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.True(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal("true", cut.Find(".resource-content").GetAttribute("aria-hidden"));
        Assert.Equal(url, navigation.Uri);
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(groups, cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")));
        Assert.Equal(rows, cut.FindAll(".resource-row").Select(r => r.GetAttribute("data-resource-name")));
        Assert.Equal(1, client.ResourceSubscriptionCount);
        Assert.Equal("api", search.Instance.Value);

        cut.Find(".resource-row:not(.resource-row-all) .resource-row-link").Click();
        cut.Render();

        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.True(cut.Find(".resource-content").HasAttribute("inert"));
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(navigation.Uri));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("api", search.Instance.Value);
        Assert.Equal(groups, cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key")));
        Assert.Equal(1, client.ResourceSubscriptionCount);
    }

    [Theory]
    [InlineData(420d, "21.875vw", null)]
    [InlineData(1.01d, "21.875vw", null)]
    [InlineData(0d, "21.875vw", null)]
    [InlineData(-0.25d, "21.875vw", null)]
    [InlineData(0.25d, "25vw", 0.25d)]
    [InlineData(1d, "100vw", 1d)]
    [InlineData(0.234375d, "23.4375vw", 0.234d)]
    [InlineData(0.21875d, "21.875vw", 0.219d)]
    [InlineData(0.00025d, "0.025vw", 0.001d)]
    public async Task PaneWidth_RoundsValidFractionsOnlyWhenSaving(double width, string expectedWidth, double? savedWidth)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneWidth ? (true, width) : (false, null);
        var savedWidths = new List<double>();
        storage.OnSetUnprotectedAsync = (key, value) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneWidth)
            {
                savedWidths.Add(Assert.IsType<double>(value));
            }
        };
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        Assert.Equal(GetExpectedLayoutStyle(expectedWidth), cut.Find(".resources-layout").GetAttribute("style"));
        var resizer = cut.Find(".resource-pane-resizer");
        Assert.Equal(ResourcesLayout.MinimumPaneWidthPx.ToString(CultureInfo.InvariantCulture), resizer.GetAttribute("aria-valuemin"));
        Assert.Equal(ResourcesLayout.MaximumPaneWidthPx.ToString(CultureInfo.InvariantCulture), resizer.GetAttribute("aria-valuemax"));

        // Move away from the restored width first, so saving a valid width must change the rendered style.
        await cut.InvokeAsync(() => cut.Instance.SetPaneWidthFractionAsync(0.5));
        await cut.InvokeAsync(() => cut.Instance.SetPaneWidthFractionAsync(width));

        Assert.Equal(savedWidth is { } saved ? [0.5, saved] : [0.5], savedWidths);
        Assert.Equal(GetExpectedLayoutStyle(savedWidth.HasValue ? expectedWidth : "50vw"), cut.Find(".resources-layout").GetAttribute("style"));
    }

    [Theory]
    [InlineData("unexpected", true)]
    [InlineData("canceled", false)]
    [InlineData("disposed", false)]
    public async Task PaneWidth_DispatchesUnexpectedCallbackFailures(string failureKind, bool dispatch)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Exception failure = failureKind switch
        {
            "unexpected" => new InvalidOperationException("Unexpected resize failure."),
            "canceled" => new OperationCanceledException(),
            "disposed" => new ObjectDisposedException("browser storage"),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind))
        };
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnSetUnprotectedAsync = (key, _) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneWidth)
            {
                throw failure;
            }
        };

        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        if (dispatch)
        {
            await ResizeAsync();
            Assert.Same(failure, await Renderer.UnhandledException.DefaultTimeout());
        }
        else
        {
            Assert.IsAssignableFrom(failure.GetType(), await Record.ExceptionAsync(ResizeAsync));
            Assert.False(Renderer.UnhandledException.IsCompleted);
        }

        Task ResizeAsync() => cut.InvokeAsync(() => cut.Instance.SetPaneWidthFractionAsync(0.5));
    }

    private static string GetExpectedLayoutStyle(string expandedWidth) =>
        string.Create(CultureInfo.InvariantCulture,
            $"--resource-pane-expanded-width: {expandedWidth}; --resource-pane-min-width: {ResourcesLayout.MinimumPaneWidthPx}px; --resource-pane-max-width: {ResourcesLayout.MaximumPaneWidthPx}px");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullCanvas_TabNavigationOpensContentBeforeDestinationRenders(bool initiallyCollapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, initiallyCollapsed) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/consolelogs/resource/api");
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => cut.Instance.SetPaneWidthFractionAsync(0.25));
        ResourceSetupHelpers.ToggleResourceList(cut);
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        await header.Find("#tab-Traces").ClickAsync(new MouseEventArgs());

        Assert.Equal("http://localhost/traces/resource/api", navigation.Uri);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Equal(initiallyCollapsed, cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(GetExpectedLayoutStyle("25vw"), cut.Find(".resources-layout").GetAttribute("style"));
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Empty(JSInterop.Invocations["startPaneSelectionReveal"]);
        cut.Render();
        Assert.Equal(ResourceTab.Traces, cut.Instance.ViewModel.CurrentTab);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
    }

    [Theory]
    [InlineData("resource-tabs-overflow-button", "tab-Traces-menu-item", "/traces/resource/api")]
    [InlineData("resource-tabs-overflow-button", "tab-Console-menu-item", "/consolelogs/resource/api")]
    [InlineData("resource-tabs-compact-button", "tab-Traces-menu-item", "/traces/resource/api")]
    [InlineData("resource-tabs-compact-button", "tab-Console-menu-item", "/consolelogs/resource/api")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        await cut.InvokeAsync(() => cut.Instance.SetOverflowTabs(["tab-Traces", "tab-Console"]));
        var menuItem = header.FindComponents<AspireMenuButton>()
            .Single(b => b.Instance.ButtonClass == buttonClass)
            .Instance.ItemsProvider().Single(item => item.Id == menuItemId);

        await header.InvokeAsync(menuItem.OnClick!);

        Assert.Equal(expectedPath, "/" + navigation.ToBaseRelativePath(navigation.Uri));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-collapsed"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Empty(JSInterop.Invocations["startPaneSelectionReveal"]);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(layout.ViewModel.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));

        cut.Render(builder => builder.Add(p => p.Value, mobile).AddChildContent<ResourcesLayout>());
        Assert.Same(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.Empty(cut.FindAll(".resource-pane-canvas-toggle,.pane-full-canvas,.pane-selection-reveal,.pane-motion-enabled"));
        Assert.True(cut.Find(".resource-pane").HasAttribute("hidden"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(["cache"], layout.ViewModel.SelectedResourceNames);
        cut.Find(".resource-pane-open-button").Click();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Single(cut.FindAll($"[aria-label='{Resources.Layout.ResourcePaneClose}']"));

        cut.Render(builder => builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.Empty(cut.FindAll(".resource-pane-canvas-toggle"));
        Assert.Empty(cut.FindAll(".pane-full-canvas"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("navigate")]
    [InlineData("reverse")]
    [InlineData("resize")]
    public async Task FullCanvas_SelectionRevealOwnsOnlyItsCurrentNavigation(string interruption)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        Assert.Empty(JSInterop.Invocations["startPaneSelectionReveal"]);
        ResourceSetupHelpers.ToggleResourceList(cut);
        var fitCalls = JSInterop.Invocations["fitPaneToActions"].Count;
        cut.Find("[data-resource-name='api'] .resource-row-link").Click();
        cut.Render();
        var target = navigation.Uri;
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-selection-reveal"));
        Assert.Equal("true", cut.Find(".resource-content").GetAttribute("aria-hidden"));
        Assert.Single(JSInterop.Invocations["startPaneSelectionReveal"]);
        Assert.Equal(fitCalls, JSInterop.Invocations["fitPaneToActions"].Count);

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
                await cut.InvokeAsync(() => cut.Instance.SetPaneWidthFractionAsync(0.25));
                break;
        }

        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(target));
        await cut.InvokeAsync(() => cut.Instance.CompletePaneSelectionReveal(target));
        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-selection-reveal"));
            Assert.Equal(interruption == "reverse", cut.Find(".resource-content").HasAttribute("inert"));
            Assert.Equal(interruption == "complete" ? 1 : 0, JSInterop.Invocations["focusPaneSelectionReveal"].Count);
            Assert.Equal(interruption == "navigate" ? ["cache"] : ["api"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Equal(fitCalls, JSInterop.Invocations["fitPaneToActions"].Count);
        });
    }

    [Fact]
    public void SelectedResource_FooterOnlyHoldsPageStatus()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames));
        // No page has put content in the status bar, so it has nothing to show and CSS hides it.
        var footer = cut.Find(".resource-workspace-foot");
        Assert.Equal(cut.Find(".resources-layout"), footer.ParentElement);
        var pageStatus = Assert.Single(footer.Children);
        Assert.Equal("resource-footer-page-status", pageStatus.ClassName);
        Assert.Empty(pageStatus.Children);
    }

    [Fact]
    public void Narrow_SelectedResourceHasNoFooter()
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, resourceType: KnownResourceTypes.Project)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames));
        Assert.Empty(cut.FindAll("footer"));
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.Equal(["Tags:API", "Tags:Backend", "Tags:"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));
        Assert.Equal(["api", "api", "cache"], cut.FindAll(".resource-tag-group .resource-row-name").Select(n => n.TextContent.Trim()));
        Assert.Equal(new[] { "API", "Backend" }.Select(ColorGenerator.TagInstance.GetColorVariableByKey),
            cut.FindComponents<FluentIcon<Microsoft.FluentUI.AspNetCore.Components.Icons.Filled.Size16.Tag>>()
                .Select(icon => icon.Instance.CustomColor));
        Assert.Empty(Services.GetRequiredService<ResourceTagStore>().GetAllTags());
    }

    [Theory]
    [InlineData("Tags")]
    [InlineData("ResourceType")]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".resource-tag-group")));
        var groups = cut.FindAll(".resource-tag-group").Select(g => (
            g.GetAttribute("data-resource-group-key"),
            string.Join(", ", g.QuerySelectorAll(".resource-row-name").Select(n => n.TextContent.Trim())))).ToList();
        var sections = cut.FindAll(".resource-pane-section-header .resource-tag-name").Select(s => s.TextContent.Trim()).ToList();
        if (grouping == "Tags")
        {
            // A parameter shows with the resources that share its tags, after them. Untagged ones are with the untagged.
            Assert.Equal([("Tags:Backend", "api, api-key"), ("Tags:", "theme")], groups);
            Assert.Empty(sections);
        }
        else
        {
            // Other groupings are about resources: the parameters stay in their own section rather than disappearing.
            Assert.Equal([("ResourceType:Project", "api")], groups);
            Assert.Equal(["Parameters"], sections);
            Assert.Equal(
                ["api-key", "theme"],
                cut.FindAll(".resource-pane-section-header ~ .resource-row .resource-row-name").Select(n => n.TextContent.Trim()));
        }
    }

    [Theory]
    [InlineData("None")]
    [InlineData("ResourceType")]
    public async Task ParametersSection_SelectsAllParametersIndependentlyOfCollapse(string grouping)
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        const string toggle = ".resource-pane-section-header button[aria-label='Parameters, 2 parameters']";

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find(toggle).GetAttribute("aria-expanded")));
        cut.Find(toggle).Click();
        Assert.Equal("false", cut.Find(toggle).GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".resource-row-kind-parameter"));
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);

        await SelectAllInGroupAsync(cut, "Parameters");
        cut.Render();
        Assert.Equal(["api-key", "theme"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("true", cut.Find(toggle).GetAttribute("aria-current"));
        Assert.Equal("false", cut.Find(toggle).GetAttribute("aria-expanded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping
            ? (true, nameof(ResourcePaneGrouping.None))
            : (false, null);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        const string header = ".resource-pane-section-header button[aria-label='Parameters, 2 parameters']";
        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames));

        await SelectAllInGroupAsync(cut, "Parameters");
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.Equal(["api-key", "theme"], Assert.IsType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        await cut.Find(header).ClickAsync(new MouseEventArgs { CtrlKey = !useCommand, MetaKey = useCommand });
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(Assert.IsType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources]));
            Assert.Equal(DashboardUrls.ResourceOverviewUrl(), new Uri(navigation.Uri).PathAndQuery);
            Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        });
    }

    [Theory]
    [InlineData(nameof(ResourcePaneGrouping.ResourceType), false)]
    [InlineData(nameof(ResourcePaneGrouping.ResourceType), true)]
    [InlineData(nameof(ResourcePaneGrouping.State), false)]
    [InlineData(nameof(ResourcePaneGrouping.State), true)]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await SelectAllInGroupAsync(cut, "Parameters");
        cut.Render();
        Assert.Equal(["api-key", "theme"], cut.Instance.ViewModel.SelectedResourceNames);

        if (collapseParameters)
        {
            await cut.Find(".resource-pane-section-header button[aria-label='Parameters, 2 parameters']").ClickAsync(new MouseEventArgs());
            Assert.Empty(cut.FindAll(".resource-row-kind-parameter"));
        }

        await cut.Find(".resource-row-link[aria-label='api']").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();
        Assert.Equal(collapseParameters ? ["api"] : ["api", "worker", "api-key", "theme"], cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Theory]
    // From a row above, through the rest of its group and the whole clicked group.
    [InlineData("api", "Gamma", null, new[] { "api", "shared", "cache", "worker" })]
    // From a row below, back through the whole clicked group.
    [InlineData("worker", "Alpha", null, new[] { "api", "shared", "cache", "worker" })]
    // From a row in the clicked group.
    [InlineData("api", "Alpha", null, new[] { "api", "shared" })]
    // "shared" is also in Alpha, which is outside the range.
    [InlineData("worker", "Beta", null, new[] { "cache", "shared", "worker" })]
    // A collapsed header stands for its rows, but other collapsed groups are skipped.
    [InlineData("api", "Gamma", "Gamma", new[] { "api", "shared", "cache", "worker" })]
    [InlineData("api", "Gamma", "Beta", new[] { "api", "shared", "worker" })]
    // Without a visible row to start from, only the group is selected.
    [InlineData("api", "Gamma", "Alpha", new[] { "worker" })]
    // A link to "shared" doesn't say which of its rows to start from, so the one in the clicked group is used.
    [InlineData("shared", "Beta", null, new[] { "cache", "shared" })]
    public async Task GroupHeader_ShiftClickExtendsSelectionThroughGroup(string selected, string clickedGroup, string? collapsedGroup, string[] expected)
    {
        var cut = await RenderTagGroupsAsync(selected,
            ("api", "Alpha"), ("shared", "Alpha"), ("cache", "Beta"), ("shared", "Beta"), ("worker", "Gamma"));
        if (collapsedGroup is not null)
        {
            await cut.Find(GetHeader(collapsedGroup)).ClickAsync(new MouseEventArgs());
        }

        await cut.Find(GetHeader(clickedGroup)).ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(expected.Order(), cut.Instance.ViewModel.SelectedResourceNames.Order());
        Assert.Equal(clickedGroup == collapsedGroup ? "false" : "true", cut.Find(GetHeader(clickedGroup)).GetAttribute("aria-expanded"));

        static string GetHeader(string group) => $".resource-tag-group[aria-label='{group}'] .resource-tag-toggle";
    }

    [Theory]
    // "api" is in Alpha and Beta, and "web" is in Beta and Gamma. The range starts from the row that was clicked, not from its other row.
    [InlineData("Alpha", "api", "Beta", null, new[] { "api", "worker", "cache", "web" })]
    [InlineData("Beta", "api", "Beta", null, new[] { "api", "cache", "web" })]
    [InlineData("Beta", "api", "Gamma", null, new[] { "api", "cache", "web", "db" })]
    [InlineData("Beta", "api", "Alpha", null, new[] { "api", "worker" })]
    // Shift+click on a row ends at that row, not at the resource's other row.
    [InlineData("Beta", "api", "Beta", null, new[] { "api", "cache", "web" }, "web")]
    [InlineData("Alpha", "worker", "Gamma", null, new[] { "worker", "api", "cache", "web", "db" }, "web")]
    // Selecting all of a group starts from the group's last row.
    [InlineData("Gamma", null, "Alpha", null, new[] { "api", "worker", "cache", "web", "db" })]
    // When the clicked row is no longer visible, the range starts from the row that still is.
    [InlineData("Alpha", "api", "Beta", "Alpha", new[] { "api", "cache", "web" })]
    [InlineData("Alpha", "api", "Gamma", "Alpha", new[] { "api", "cache", "web", "db" })]
    public async Task ShiftClick_UsesClickedRowsOfResourceWithSeveralTags(string startGroup, string? startResource, string clickedGroup, string? collapsedGroup, string[] expected, string? clickedResource = null)
    {
        var cut = await RenderTagGroupsAsync(selected: "db",
            ("api", "Alpha"), ("worker", "Alpha"), ("api", "Beta"), ("cache", "Beta"), ("web", "Beta"), ("db", "Gamma"), ("web", "Gamma"));

        if (startResource is null)
        {
            await SelectAllInGroupAsync(cut, startGroup);
        }
        else
        {
            await cut.Find($"{GetGroup(startGroup)} .resource-row-link[aria-label='{startResource}']").ClickAsync(new MouseEventArgs());
        }

        cut.Render();
        if (collapsedGroup is not null)
        {
            await cut.Find($"{GetGroup(collapsedGroup)} .resource-tag-toggle").ClickAsync(new MouseEventArgs());
        }

        var clicked = clickedResource is null ? ".resource-tag-toggle" : $".resource-row-link[aria-label='{clickedResource}']";
        await cut.Find($"{GetGroup(clickedGroup)} {clicked}").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(expected.Order(), cut.Instance.ViewModel.SelectedResourceNames.Order());

        static string GetGroup(string group) => $".resource-tag-group[aria-label='{group}']";
    }

    [Fact]
    public async Task ShiftClick_Twice_StartsFromRowTheFirstRangeUsed()
    {
        // A link to "api" doesn't say which of its rows was meant. The first range picks Beta's, and the next one must too.
        var cut = await RenderTagGroupsAsync(selected: "api",
            ("api", "Alpha"), ("worker", "Alpha"), ("api", "Beta"), ("cache", "Beta"), ("db", "Gamma"));
        await cut.Find(".resource-tag-group[aria-label='Beta'] .resource-tag-toggle").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();
        Assert.Equal(["api", "cache"], cut.Instance.ViewModel.SelectedResourceNames.Order());

        await cut.Find(".resource-tag-group[aria-label='Gamma'] .resource-tag-toggle").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(["api", "cache", "db"], cut.Instance.ViewModel.SelectedResourceNames.Order());
    }

    [Fact]
    public async Task ShiftClick_AfterHistoryReturnsToSameSelection_DoesNotStartFromLaterClickedRow()
    {
        var cut = await RenderTagGroupsAsync(selected: "tag-c",
            ("tag-a", "Alpha"), ("tag-c", "Alpha"), ("tag-b", "Beta"), ("tag-c", "Beta"));
        var navigation = Services.GetRequiredService<NavigationManager>();
        // The same selection at another location, like a filter change in the query.
        var start = navigation.Uri + "?filter=initial";
        await cut.InvokeAsync(() => navigation.NavigateTo(start));
        cut.Render();

        await cut.Find(".resource-tag-group[aria-label='Beta'] .resource-row-link[aria-label='tag-c']").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.NotEqual(start, navigation.Uri);

        // Back to the entry before the Beta click, which still selects tag-c.
        await cut.InvokeAsync(() => navigation.NavigateTo(start));
        cut.Render();
        Assert.Equal(["tag-c"], cut.Instance.ViewModel.SelectedResourceNames);

        await cut.Find(".resource-tag-group[aria-label='Alpha'] .resource-row-link[aria-label='tag-a']").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(["tag-a", "tag-c"], cut.Instance.ViewModel.SelectedResourceNames.Order());
    }

    [Fact]
    public async Task RowClick_AfterManyTagChanges_SelectsFromCurrentGroup()
    {
        var cut = await RenderTagGroupsAsync(selected: "db", ("api", "Tag0"), ("worker", "Other"), ("db", "Other"));
        var tags = Services.GetRequiredService<ResourceTagStore>();
        // More sections than a resource's cached click handlers, so the cache starts over while rows are rendered.
        for (var i = 1; i <= 40; i++)
        {
            await cut.InvokeAsync(() => tags.AddTagAsync("api", $"Tag{i}"));
            await cut.InvokeAsync(() => tags.RemoveTagAsync("api", $"Tag{i - 1}"));
            cut.Render();
        }

        await cut.Find(".resource-tag-group[aria-label='Tag40'] .resource-row-link[aria-label='api']").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);

        await cut.Find(".resource-tag-group[aria-label='Other'] .resource-row-link[aria-label='worker']").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();
        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames.Order());
    }

    [Fact]
    public async Task ShiftClick_AfterCtrlClickingGroup_StartsFromGroupsLastRow()
    {
        var cut = await RenderTagGroupsAsync(selected: "c", ("a", "Alpha"), ("b", "Alpha"), ("c", "Alpha"), ("d", "Beta"));
        await cut.Find(".resource-tag-group[aria-label='Alpha'] .resource-row-link[aria-label='c']").ClickAsync(new MouseEventArgs());
        cut.Render();
        await cut.Find(".resource-tag-group[aria-label='Alpha'] .resource-tag-toggle").ClickAsync(new MouseEventArgs { CtrlKey = true });
        cut.Render();
        Assert.Equal(["a", "b", "c"], cut.Instance.ViewModel.SelectedResourceNames.Order());

        await cut.Find(".resource-tag-group[aria-label='Beta'] .resource-tag-toggle").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(["c", "d"], cut.Instance.ViewModel.SelectedResourceNames.Order());
    }

    [Fact]
    public async Task ShiftClick_AfterHistoryChangesSelection_DoesNotStartFromLaterClickedRow()
    {
        var cut = await RenderTagGroupsAsync(selected: "tag-c",
            ("tag-a", "Alpha"), ("tag-c", "Alpha"), ("tag-b", "Beta"), ("tag-c", "Beta"));
        var navigation = Services.GetRequiredService<NavigationManager>();
        var start = navigation.Uri;

        await cut.Find(".resource-tag-group[aria-label='Beta'] .resource-row-link[aria-label='tag-b']").ClickAsync(new MouseEventArgs());
        cut.Render();
        await cut.Find(".resource-tag-group[aria-label='Beta'] .resource-row-link[aria-label='tag-c']").ClickAsync(new MouseEventArgs());
        cut.Render();
        var tagB = DashboardUrls.ResourceOverviewUrl("tag-b");

        // Back twice: through tag-b to the starting tag-c, which the later Beta click doesn't describe.
        await cut.InvokeAsync(() => navigation.NavigateTo(tagB));
        cut.Render();
        await cut.InvokeAsync(() => navigation.NavigateTo(start));
        cut.Render();
        Assert.Equal(["tag-c"], cut.Instance.ViewModel.SelectedResourceNames);

        await cut.Find(".resource-tag-group[aria-label='Alpha'] .resource-row-link[aria-label='tag-a']").ClickAsync(new MouseEventArgs { ShiftKey = true });
        cut.Render();

        Assert.Equal(["tag-a", "tag-c"], cut.Instance.ViewModel.SelectedResourceNames.Order());
    }

    [Theory]
    [InlineData("Tags", "Tags:A new group")]
    [InlineData("ResourceType", "ResourceType:AAA")]
    [InlineData("State", "State:Building")]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Alpha");
        await tags.AddTagAsync("cache", "Beta");
        await tags.AddTagAsync("api", "Untagged");
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var originalKeys = GetKeys();
        var memberships = cut.FindAll(".resource-tag-group").ToDictionary(group => group.GetAttribute("data-resource-group-key")!,
            group => group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()).ToArray());
        var movedKey = originalKeys[^1];
        var targetKey = originalKeys[0];
        Assert.Equal(originalKeys.Length, cut.FindAll("[data-resource-group-drag-handle]").Count);
        Assert.Equal("true", cut.Find(".resource-pane-list").GetAttribute("data-group-reorder-enabled"));
        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        var expectedKeys = new[] { movedKey }.Concat(originalKeys[..^1]).ToArray();
        Assert.Equal(expectedKeys, GetKeys());
        Assert.All(memberships, pair => Assert.Equal(pair.Value,
            GetGroup(pair.Key).QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim())));
        Assert.Equal(["Alpha", "Untagged"], tags.GetTags("api"));
        Assert.Equal(["Beta"], tags.GetTags("cache"));

        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        Assert.Equal(expectedKeys, GetKeys());

        GetGroup(movedKey).QuerySelector(".resource-tag-toggle")!.Click();
        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: true)));
        Assert.Empty(GetGroup(movedKey).QuerySelectorAll(".resource-row"));
        Assert.Equal("false", GetGroup(movedKey).QuerySelector(".resource-tag-toggle")!.GetAttribute("aria-expanded"));
        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        GetGroup(movedKey).QuerySelector(".resource-tag-toggle")!.Click();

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
        cut.WaitForAssertion(() => Assert.Equal(expectedKeys.Prepend(newGroupKey), GetKeys()));

        var menu = await OpenGroupingMenuAsync(cut);
        var otherMode = grouping == "Tags" ? "ResourceType" : "Tags";
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{otherMode}").OnClick!);
        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync(grouping, movedKey, targetKey, after: false)));
        await cut.Find("#resourcePaneGroupingButton").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{grouping}").OnClick!);
        Assert.Equal(expectedKeys.Prepend(newGroupKey), GetKeys());

        string[] GetKeys() => cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("data-resource-group-key")!).ToArray();
        AngleSharp.Dom.IElement GetGroup(string key) => cut.FindAll(".resource-tag-group").Single(group => group.GetAttribute("data-resource-group-key") == key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppHost_ReorderReadFailureReachesTheRenderer(bool groupReorder)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Exited)
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        var grouping = groupReorder ? "State" : "None";
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        var appName = Services.GetRequiredService<IOptions<DashboardOptions>>().Value.GetApplicationNameOrDefault();
        var storageKey = groupReorder ? BrowserStorageKeys.GroupOrderKey(appName) : BrowserStorageKeys.ResourceOrderKey(appName);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var originalOrder = GetOrder();
        Assert.Equal(2, originalOrder.Length);
        var target = originalOrder[0];
        var source = originalOrder[1];

        Assert.True(await ReorderAsync(after: false));
        Assert.Equal([source, target], GetOrder());
        var announcement = GetAnnouncement();
        Assert.False(string.IsNullOrWhiteSpace(announcement));

        storage.IsReadFailed = key => key == storageKey;
        Assert.False(await ReorderAsync(after: true));
        Assert.IsType<InvalidOperationException>(await Renderer.UnhandledException.DefaultTimeout());
        Assert.Equal([source, target], GetOrder());
        Assert.Equal(announcement, GetAnnouncement());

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

    [Theory]
    [InlineData("Search")]
    [InlineData("types")]
    [InlineData("states")]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "State") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-group-drag-handle]").Count));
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

        Assert.Equal("false", cut.Find(".resource-pane-list").GetAttribute("data-group-reorder-enabled"));
        Assert.Empty(cut.FindAll("[data-resource-group-drag-handle]"));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderGroupAsync("State", "State:Running", "State:Exited", after: false)));
        await cut.InvokeAsync(reset);
        Assert.Equal(2, cut.FindAll("[data-resource-group-drag-handle]").Count);
        Assert.Equal(originalKeys, GetGroupKeys());

        string?[] GetGroupKeys() => cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("data-resource-group-key")).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppHost_ResourceLinksHaveAccessibleMetadataInsteadOfHoverTooltips(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running, properties: new()
            {
                [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString("Persistent"), false, null, 0, null, false)
            })], resourceChannelProvider: () => channel));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneCollapsed ? (true, collapsed) : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        if (collapsed)
        {
            await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        }

        Assert.Equal(
            [
                ("cache", "Running; Container (persistent); Health state: Healthy", (string?)null)
            ],
            cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => (
                link.GetAttribute("aria-label"), link.GetAttribute("aria-description"), link.GetAttribute("data-tooltip"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_SourceLinksHaveAccessibleNamesInsteadOfHoverTooltips(bool collapsed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key switch
        {
            BrowserStorageKeys.ResourcePaneCollapsed => (true, collapsed),
            BrowserStorageKeys.ResourceListDensity => (true, nameof(ResourceListDensity.Compact)),
            _ => (false, null)
        };
        await AddTelemetryAsync("api");
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        if (collapsed)
        {
            await cut.Find("#resourcePanePickerButton").ClickAsync(new MouseEventArgs());
        }

        Assert.Equal(
            [
                ("All sources", "1 telemetry source", (string?)null),
                ("api", "Telemetry sources; Structured logs", null)
            ],
            cut.FindAll(".resource-row-link").Select(link => (
                link.GetAttribute("aria-label"), link.GetAttribute("aria-description"), link.GetAttribute("data-tooltip"))));
        var sourceRow = cut.Find(".resource-row-kind-telemetry");
        Assert.Equal("api", sourceRow.QuerySelector(".resource-row-name")!.TextContent);
        Assert.Empty(sourceRow.QuerySelectorAll(".resource-row-sub"));
    }

    // The pane used to have a toggle for each kind of item, stored as a list such as "Resources,Parameters". Telemetry
    // sources, off by default then, stay hidden for someone who never turned them on. Without a stored value they're
    // listed, like everything the filter starts with.
    [Theory]
    [InlineData(null, true)]
    [InlineData("Resources,Parameters", false)]
    [InlineData("Resources,Parameters,TelemetrySources", true)]
    public async Task AppHost_TelemetryOnlyResourcesAreListedUnlessFilteredOut(string? storedKinds, bool initiallyListed)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        await AddTelemetryAsync("browser");
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneKinds && storedKinds is not null ? (true, storedKinds) : (false, null);
        var stored = new Dictionary<string, object?>();
        storage.OnSetUnprotectedAsync = (key, value) => stored[key] = value;

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        string[] listed = initiallyListed ? ["cache", "browser"] : ["cache"];
        cut.WaitForAssertion(() => Assert.Equal(listed, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));
        Assert.Equal(initiallyListed ? "1 resource, 1 telemetry source" : "1 resource", GetAllResourcesCountText(cut));

        // The filter's "Telemetry sources" option changes it, and the choice is remembered.
        var filter = OpenFilter(cut);
        var option = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
        Assert.Equal(initiallyListed, option.Instance.Value);
        await cut.InvokeAsync(() => option.Instance.ValueChanged.InvokeAsync(!initiallyListed));

        string[] toggled = initiallyListed ? ["cache"] : ["cache", "browser"];
        cut.WaitForAssertion(() => Assert.Equal(toggled, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));
        Assert.Equal(initiallyListed ? string.Empty : "TelemetrySources", stored[BrowserStorageKeys.ResourcePaneKinds]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppHost_TelemetrySourcesChoiceDuringStartupOverridesSavedSnapshot(bool resetFilter)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        await AddTelemetryAsync("cache");
        await AddTelemetryAsync("browser");
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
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
            Assert.False(cut.Instance.ViewModel.IsLoaded);
            filter = OpenFilter(cut);
            var option = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
            Assert.True(option.Instance.Value);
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

        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var currentOption = GetFilterCheckboxes(filter, "types").Single(box => box.Instance.Label == "Telemetry sources");
        Assert.Equal(resetFilter, currentOption.Instance.Value);
        string[] expected = resetFilter ? ["cache", "browser"] : ["cache"];
        Assert.Equal(expected, cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label")));
        Assert.Equal(expected.Order(StringComparer.Ordinal), cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order(StringComparer.Ordinal));
        var saved = await storage.GetUnprotectedAsync<string>(BrowserStorageKeys.ResourcePaneKinds);
        Assert.True(saved.Success);
        Assert.Equal(resetFilter ? "TelemetrySources" : string.Empty, saved.Value);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        // In the two-line densities a parameter row has no type: its kind is clear from its icon and section.
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api", "worker"], cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")));
            var parameter = cut.Find(".resource-row-kind-parameter");
            Assert.Equal("parameter", parameter.GetAttribute("data-resource-name"));
            Assert.Empty(parameter.QuerySelectorAll(".resource-row-type"));
            Assert.EndsWith("Parameter", parameter.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.Equal("2 resources, 1 parameter", GetAllResourcesCountText(cut));
        });
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["frontend", "worker"], GetNames()));

        await channel.Writer.WriteAsync(
        [
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("proxy", resourceType: "Project")),
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("redis", resourceType: "Container"))
        ]);
        cut.WaitForAssertion(() => Assert.Equal(["redis", "frontend", "proxy", "worker"], GetNames()));

        string?[] GetNames() => cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["root", "a", "b", "worker"], GetNames()));

        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("b", "a", after: false)));
        Assert.Equal(["root", "b", "a", "worker"], GetNames());
        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("a", "b", after: true)));
        Assert.Empty(toasts.FindComponents<FluentToast>());
        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("a", "worker", after: true)));
        Assert.Equal(Resources.Layout.ResourcePaneReorderUnavailable, Assert.Single(toasts.FindComponents<FluentToast>()).Instance.Title);
        Assert.Equal(["root", "b", "a", "worker"], GetNames());

        Assert.Empty(cut.FindAll("[data-resource-name='root'] .resource-row-child-count"));
        cut.Find("[data-resource-name='root'] .resource-row-toggle").Click();
        Assert.Equal(["root", "worker"], GetNames());
        // A collapsed parent says how many rows it hides.
        var childCount = cut.Find("[data-resource-name='root'] .resource-row-child-count");
        Assert.Equal("2", childCount.TextContent);
        Assert.Equal(string.Format(System.Globalization.CultureInfo.CurrentCulture, Resources.Layout.ResourcePaneNestedCount, 2), childCount.GetAttribute("data-tooltip"));
        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("worker", "root", after: false)));
        cut.Find("[data-resource-name='root'] .resource-row-toggle").Click();
        Assert.Equal(["worker", "root", "b", "a"], GetNames());
        Assert.Empty(cut.FindAll("[data-resource-name='root'] .resource-row-child-count"));

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("0", properties: new()
        {
            [KnownProperties.Resource.ParentName] = new(KnownProperties.Resource.ParentName, Value.ForString("root"), false, null, 0, null, false)
        }))]);
        cut.WaitForAssertion(() => Assert.Equal(["worker", "root", "0", "b", "a"], GetNames()));

        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["root", "a", "worker", "b"], GetNames()));

        var items = GetNestingItems();
        Assert.Equal([(Resources.Resources.ResourceExpandAllChildren, true), (Resources.Resources.ResourceCollapseAllChildren, false)],
            items.Select(item => (item.Text, item.IsDisabled)));
        await cut.InvokeAsync(items[1].OnClick!);
        cut.WaitForAssertion(() => Assert.Equal(["root", "worker"], GetNames()));

        // Only one parent collapsed: both items apply.
        cut.Find("[data-resource-name='worker'] .resource-row-toggle").Click();
        cut.WaitForAssertion(() => Assert.Equal(["root", "worker", "b"], GetNames()));
        Assert.Equal([false, false], GetNestingItems().Select(item => item.IsDisabled));

        await cut.InvokeAsync(GetNestingItems()[0].OnClick!);
        cut.WaitForAssertion(() => Assert.Equal(["root", "a", "worker", "b"], GetNames()));

        // Grouped lists don't nest children under their parents, so the items aren't offered.
        var grouping = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.MenuButtonId == "resourcePaneGroupingButton");
        await cut.InvokeAsync(grouping.Instance.ItemsProvider().Single(item => item.Id == $"resource-grouping-{ResourcePaneGrouping.ResourceType}").OnClick!);
        Assert.Equal(System.Enum.GetValues<ResourcePaneGrouping>().Select(value => $"resource-grouping-{value}"),
            grouping.Instance.ItemsProvider().Where(item => !item.IsHeader).Select(item => item.Id));

        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();

        List<MenuButtonItem> GetNestingItems()
        {
            var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.MenuButtonId == "resourcePaneGroupingButton");
            var menuItems = menu.Instance.ItemsProvider().ToList();
            // The nesting items follow the grouping choices in their own titled section.
            var divider = menuItems.FindIndex(item => item.IsDivider);
            Assert.Equal(5, divider);
            Assert.Equal([Resources.Layout.ResourcePaneGrouping, Resources.Layout.ResourcePaneChildResources],
                menuItems.Where(item => item.IsHeader).Select(item => item.Text));
            Assert.True(menuItems[divider + 1].IsHeader);
            return menuItems.Skip(divider + 2).ToList();
        }
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["api"], GetNames()));

        var filter = OpenFilter(cut);
        Assert.False(GetShowHidden().Instance.Value);
        Assert.False(GetShowHidden().Instance.Disabled);
        Assert.Equal("1", filter.Find(".resource-filter-show-hidden .filter-count").TextContent.Trim());
        Assert.True(filter.Find(".filter-popover-reset").HasAttribute("disabled"));

        await cut.InvokeAsync(() => GetShowHidden().Instance.ValueChanged.InvokeAsync(true));
        cut.WaitForAssertion(() => Assert.Equal(["api", "hidden-flag"], GetNames()));
        Assert.True(GetShowHidden().Instance.Value);
        Assert.Equal(true, stored[BrowserStorageKeys.ResourcesShowHiddenResources]);

        // Reset returns every filter to its default, and hidden resources are hidden by default.
        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.Equal(["api"], GetNames()));
        Assert.False(cut.Instance.ViewModel.ShowHiddenResources);
        Assert.Equal(false, stored[BrowserStorageKeys.ResourcesShowHiddenResources]);

        IRenderedComponent<FluentCheckbox> GetShowHidden() => filter.FindComponents<FluentCheckbox>()
            .Single(box => box.Instance.Class?.Contains("resource-filter-show-hidden-checkbox", StringComparison.Ordinal) == true);
        string?[] GetNames() => cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name] .resource-row-sub").Count));
        Assert.Empty(cut.FindAll(".resource-row-meta"));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Compact));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-pane-list.density-compact")));
        // The badge on the icon marks the persistent container, so the sidebar's type text doesn't.
        AssertCompactRows(cacheTypeText: "Container");
        Assert.Empty(cut.FindAll("[data-resource-name='api'] .persistent-container-badge"));
        Assert.Single(cut.FindAll("[data-resource-name='cache'] .persistent-container-badge"));
        Assert.Equal("Running; Project; Health state: Healthy", cut.Find("[data-resource-name='api'] .resource-row-link").GetAttribute("aria-description"));

        // The expanded resource list keeps the same single-line identity next to its metadata columns.
        ResourceSetupHelpers.ToggleResourceList(cut);
        AssertCompactRows(cacheTypeText: "Container (persistent)");

        // One line per resource: the name, then the type and state columns, with no second line of state text.
        void AssertCompactRows(string cacheTypeText)
        {
            Assert.Empty(cut.FindAll("[data-resource-name] .resource-row-sub"));
            Assert.Equal("Project", Assert.Single(cut.FindAll("[data-resource-name='api'] .resource-row-meta .resource-row-type")).TextContent);
            var cacheType = Assert.Single(cut.FindAll("[data-resource-name='cache'] .resource-row-meta .resource-row-type"));
            Assert.Equal(cacheTypeText, cacheType.TextContent);
            Assert.Equal("Container (persistent)", cacheType.GetAttribute("data-tooltip"));
            Assert.Equal(["Running", "Running"],
                cut.FindAll("[data-resource-name] .resource-row-meta-state").Select(state => state.GetAttribute("data-tooltip")));
        }
    }

    [Fact]
    public async Task TerminalTab_NavigatesWithinTheSelectionAndStaysForNonTerminalResources()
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Terminal));
        await header.Find("#tab-Terminal").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/terminals/resource/shell", navigation.Uri);
        cut.Render();
        Assert.Equal("page", header.Find("#tab-Terminal").GetAttribute("aria-current"));

        cut.Find(".resource-row-link[aria-label='other-shell']").Click();
        Assert.Equal("http://localhost/terminals/resource/other-shell", navigation.Uri);
        cut.Render();
        Assert.Equal(["other-shell"], cut.Instance.ViewModel.SelectedResourceNames);

        cut.Find(".resource-row-link[aria-label='api']").Click();
        Assert.Equal("http://localhost/terminals/resource/api", navigation.Uri);
        cut.Render();
        Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.False(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Terminal));
        // Another resource has a terminal, so the tab stays and keeps the selected resource.
        var terminalTab = header.Find("#tab-Terminal");
        Assert.Equal("Terminals", terminalTab.TextContent.Trim());
        Assert.Equal("/terminals/resource/api", terminalTab.GetAttribute("href"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminalTab_AndOverviewPreservePaneQueryAndFragment(bool hasTerminal)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                hasTerminal ? TerminalSetupHelpers.CreateTerminalResource("shell") : ModelTestHelpers.CreateResource("shell"),
                // Another resource's terminal keeps the tab visible when the selected resource has none.
                TerminalSetupHelpers.CreateTerminalResource("other-shell")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/shell?filter=initial#output");
        var header = Render<SectionOutlet>(p => p.Add(p => p.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await header.Find("#tab-Terminal").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/terminals/resource/shell?filter=initial#output", navigation.Uri);
        cut.Render();
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/resources/shell?filter=initial#output", navigation.Uri);
    }

    [Fact]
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

        cut.WaitForAssertion(() => Assert.Equal(
            ["tab-Overview", "tab-Console", "tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Header_MissingReplica_LinksToTheReplicasThatReplacedIt(bool terminal)
    {
        // Restarting the app replaces a replica ("api-old") with ones under new suffixes. The page left open on the old
        // name says it wasn't found and links to the replicas of the same resource that run now.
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
        Services.GetRequiredService<NavigationManager>().NavigateTo(terminal
            ? DashboardUrls.TerminalsUrl("api-old")
            : DashboardUrls.ConsoleLogsUrl("api-old"));

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            var link = cut.Find(".resource-header-meta a");
            Assert.Equal("Show api", link.TextContent);
            // The Terminals page shows one resource's terminal, so the replicas open on their overview, like a row
            // selection.
            Assert.Equal(ResourceNavigation.GetTabUrl(terminal ? ResourceTab.Overview : ResourceTab.Console, ["api-new1", "api-new2"]), link.GetAttribute("href"));
        });
    }

    [Fact]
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

        cut.WaitForAssertion(() => Assert.Equal(
            ["tab-Overview", "tab-Console", "tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.Id)));
        // Each tab links to its page for the selection, so it can be opened in a new browser tab.
        Assert.Equal(
            [
                ResourceNavigation.GetTabUrl(ResourceTab.Overview, ["api", "worker"]),
                ResourceNavigation.GetTabUrl(ResourceTab.Console, ["api", "worker"]),
                ResourceNavigation.GetTabUrl(ResourceTab.StructuredLogs, ["api", "worker"]),
                ResourceNavigation.GetTabUrl(ResourceTab.Traces, ["api", "worker"]),
                ResourceNavigation.GetTabUrl(ResourceTab.Metrics, ["api", "worker"])
            ],
            header.FindAll(".resources-tab-header a.resource-tab").Select(t => t.GetAttribute("href")));
        Assert.Equal(["tab-Console"], header.FindAll(".resources-tab-header a[aria-current='page']").Select(t => t.Id));
        // The resources send no telemetry, so their telemetry tabs are flagged unavailable but stay enabled.
        Assert.Equal(
            ["tab-StructuredLogs", "tab-Traces", "tab-Metrics"],
            header.FindAll(".resources-tab-header a[data-tooltip]").Select(t => t.Id));

        // Selecting an unavailable tab still navigates.
        await header.Find("#tab-Traces").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/traces?resource=api&resource=worker", navigation.Uri);
        cut.Render();

        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/resources?resource=api&resource=worker", navigation.Uri);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        // A click with a modifier opens the link in a new browser tab or window, so the layout doesn't navigate.
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { CtrlKey = true });
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { ShiftKey = true });
        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs { MetaKey = true });
        Assert.Equal("http://localhost/resources/api", navigation.Uri);

        await header.Find("#tab-Console").ClickAsync(new MouseEventArgs());
        Assert.Equal("http://localhost/consolelogs/resource/api", navigation.Uri);
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("")]
    [InlineData("UnknownCommandIcon")]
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
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-row-highlighted")));
        preview.Render();
        Assert.Equal(originalStyle, preview.Find("svg").GetAttribute("style"));

        using var gridActions = Render<ResourceActions>(builder => builder
            .AddCascadingValue(viewport)
            .Add(component => component.Resource, resource)
            .Add(component => component.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>(StringComparers.ResourceName) { [resource.Name] = resource })
            .Add(component => component.MaxHighlightedCount, 1)
            .Add(component => component.CommandSelected, EventCallback<CommandViewModel>.Empty)
            .Add(component => component.OnViewDetails, EventCallback<string?>.Empty)
            .Add(component => component.IsCommandExecuting, (_, _) => false));
        preview.Render();
        Assert.Equal(originalStyle, preview.Find("svg").GetAttribute("style"));

        using var overview = Render<ResourceActionBar>(builder => builder
            .Add(component => component.Resource, resource)
            .Add(component => component.ResourceByName, cut.Instance.ViewModel.ResourceByName)
            .Add(component => component.ResourceName, resource.Name)
            .Add(component => component.View, ResourceActionBarView.Overview));
        preview.Render();
        Assert.Equal(originalStyle, preview.Find("svg").GetAttribute("style"));

        cut.Render();
        preview.Render();
        Assert.Equal(originalStyle, preview.Find("svg").GetAttribute("style"));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-resource-name='api'] .resource-row-actions")));

        // The actions are on the rows and in the overview, not above the resource's other pages.
        Assert.Empty(cut.FindAll(".resource-header .resource-actions"));
        var stopButton = Assert.Single(cut.FindAll("[data-resource-name='api'] .resource-row-actions fluent-button[aria-label='Stop api']"));
        await cut.InvokeAsync(() => stopButton.Click());
        cut.WaitForAssertion(() => Assert.Equal([("api", "resource-stop")], executed));

        var menuButton = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api");
        Assert.Contains(menuButton.Instance.ItemsProvider(), item => item.Text == "Custom command");
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("setting", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("cache"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        const string backendGroup = ".resource-tag-group[aria-label='Backend']";
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll($"{backendGroup} .resource-tag-action")));
        Assert.Equal("1", cut.Find(".untagged .resource-tag-count").TextContent);
        Assert.Single(cut.FindAll(".untagged .resource-tag-action"));

        var trigger = cut.Find($"{backendGroup} .resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Collection(menu.Instance.Items,
            item => Assert.True(item.IsHeader),
            item => Assert.Equal("Select all", item.Text),
            item => Assert.True(item.IsDivider),
            item => Assert.Equal("Stop", item.Text));
        var command = menu.Instance.Items[^1];
        Assert.Equal("1 of 3", command.Description);
        FindEnabledMenuItem(menu, "Stop");

        await cut.InvokeAsync(() => tags.AddTagAsync("cache", "Backend"));
        cut.WaitForAssertion(() => Assert.Equal("4", cut.Find($"{backendGroup} .resource-tag-count").TextContent));
        await ActivateMenuItemAsync(menu, "Stop");

        Assert.Equal(["api"], executed);
    }

    [Theory]
    [InlineData("None", "Resources", new[] { "api", "cache" })]
    [InlineData("ResourceType", "Project", new[] { "api" })]
    [InlineData("State", "Running", new[] { "api" })]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("cache"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        var trigger = cut.WaitForElement($".resource-pane-group[aria-label='{groupName}'] .resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        await ActivateMenuItemAsync(menu, "Refresh");

        Assert.Equal(expected, executed.Order());
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        await Services.GetRequiredService<ResourceTagStore>().AddTagAsync("api", "Backend");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        const string rowAction = "[data-resource-name='api'] .resource-row-actions fluent-button[aria-label='Refresh api']";
        cut.WaitForAssertion(() => Assert.False(cut.Find(rowAction).HasAttribute("disabled")));

        var trigger = cut.Find(".resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        FindEnabledMenuItem(menu, "Refresh");
        // The model's delegate returns the command's task, which the rendered item's event doesn't.
        var action = Assert.Single(menu.Instance.Items, item => item.Text == "Refresh");
        Task execution = null!;
        await cut.InvokeAsync(() => { execution = action.OnClick!(); });
        try
        {
            cut.WaitForAssertion(() => Assert.True(cut.Find(rowAction).HasAttribute("disabled")));
        }
        finally
        {
            response.SetResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
        }

        await execution.DefaultTimeout();
        cut.WaitForAssertion(() => Assert.False(cut.Find(rowAction).HasAttribute("disabled")));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".resource-row-actions").Count));

        // The row shows its display name, but its actions act on the resource itself.
        var stopButton = cut.Find("[data-resource-name='worker-xyz'] .resource-row-actions fluent-button[aria-label='Stop api-abc']");
        await cut.InvokeAsync(() => stopButton.Click());
        cut.WaitForAssertion(() => Assert.Equal([("worker-xyz", "resource-stop")], executed));
        var menuButton = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api-abc");
        Assert.NotEmpty(menuButton.Instance.ItemsProvider());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-row-highlighted")));
        Assert.Equal("stop api", cut.Find(".resource-row-highlighted").GetAttribute("aria-label"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pane-full-canvas .resource-row-highlighted")));
        var buttons = cut.FindAll(".resource-row-highlighted");
        Assert.Equal(["stop api"], buttons.Select(b => b.GetAttribute("aria-label")));
        Assert.All(buttons, b => Assert.Equal(readOnly, b.HasAttribute("disabled")));
        if (!readOnly)
        {
            await cut.InvokeAsync(() => buttons[0].Click());
            cut.WaitForAssertion(() => Assert.Equal(["stop"], executed));
        }
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pane-full-canvas")));

        Assert.Collection(cut.FindAll("[data-resource-name='api'] .resource-row-actions fluent-button"),
            button =>
            {
                Assert.Equal("deploy api", button.GetAttribute("aria-label"));
                Assert.False(button.HasAttribute("disabled"));
            },
            button =>
            {
                Assert.Equal("inspect api", button.GetAttribute("aria-label"));
                Assert.True(button.HasAttribute("disabled"));
            },
            button => Assert.Equal("Actions for api", button.GetAttribute("aria-label")));
        Assert.Equal(["Actions for shell"],
            cut.FindAll("[data-resource-name='shell'] .resource-row-actions fluent-button").Select(button => button.GetAttribute("aria-label")));
        var terminalMenu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        Assert.Contains(terminalMenu.Instance.ItemsProvider(), item => item.Text == "Terminal");
    }

    [Theory]
    [InlineData(CommandViewModelState.Enabled, true, true, false, ResourceListDensity.Compact, true, false)]
    [InlineData(CommandViewModelState.Disabled, true, true, false, ResourceListDensity.Comfortable, true, false)]
    [InlineData(CommandViewModelState.Enabled, true, true, true, ResourceListDensity.Compact, true, false)]
    [InlineData(CommandViewModelState.Enabled, false, true, false, ResourceListDensity.Comfortable, false, false)]
    [InlineData(CommandViewModelState.Hidden, true, true, false, ResourceListDensity.Compact, false, false)]
    [InlineData(CommandViewModelState.Enabled, true, false, false, ResourceListDensity.Comfortable, true, false)]
    [InlineData(CommandViewModelState.Enabled, false, false, false, ResourceListDensity.Compact, false, false)]
    [InlineData(CommandViewModelState.Enabled, true, true, false, ResourceListDensity.Comfortable, true, true)]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));
        AssertRowActions();
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pane-full-canvas")));
        AssertRowActions();

        if (showSetInline && !readOnly && setState == CommandViewModelState.Enabled)
        {
            await cut.InvokeAsync(() => cut.Find("[data-resource-name='setting-id'] fluent-button[aria-label='Set parameter setting']").Click());
            var navigation = Services.GetRequiredService<NavigationManager>();
            Assert.Equal(navigation.ToAbsoluteUri(DashboardUrls.ResourceOverviewUrl("setting")).AbsoluteUri, navigation.Uri);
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
            Assert.Equal(expectedActions, actions.Select(button => (button.GetAttribute("aria-label"), button.HasAttribute("disabled"))));

            var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for setting");
            var menuItems = menu.Instance.ItemsProvider();
            Assert.Contains(menuItems, item => item.Text == "Custom");
            Assert.Equal(hasValue, menuItems.Any(item => item.Text == "Delete parameter"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".resource-row-highlighted").Count));
        Assert.Collection(cut.FindAll(".resource-row-highlighted"),
            button =>
            {
                Assert.Equal("deploy api", button.GetAttribute("aria-label"));
                Assert.Equal(readOnly, button.HasAttribute("disabled"));
            },
            button =>
            {
                Assert.Equal("inspect api", button.GetAttribute("aria-label"));
                Assert.True(button.HasAttribute("disabled"));
            });
        var menu = cut.FindComponents<AspireMenuButton>().Single(b => b.Instance.Title == "Actions for api");
        Assert.Contains(menu.Instance.ItemsProvider(), item => item.Text == "stop");
    }

    [Theory]
    [InlineData(false, false, true, new[] { "deploy api", "inspect api", "Actions for api" })]
    [InlineData(false, true, true, new[] { "https: https://localhost:5001", "deploy api", "Actions for api" })]
    [InlineData(true, false, true, new[] { "deploy api", "Actions for api", "1 unviewed error logs" })]
    [InlineData(true, true, true, new[] { "https: https://localhost:5001", "Actions for api", "1 unviewed error logs" })]
    [InlineData(true, false, false, new[] { "stop api", "Actions for api", "1 unviewed error logs" })]
    [InlineData(true, true, false, new[] { "https: https://localhost:5001", "Actions for api", "1 unviewed error logs" })]
    public async Task Sidebar_ShowsAtMostThreeButtons(bool hasError, bool hasLink, bool hasCustomCommands, string[] expected)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        static CommandViewModel Command(string name) =>
            new(name, CommandViewModelState.Enabled, name, "", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "", iconVariant: IconVariant.Regular);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running,
                    urls: hasLink ? [new UrlViewModel("https", new Uri("https://localhost:5001"), false, false, UrlDisplayPropertiesViewModel.Empty)] : [],
                    commands: hasCustomCommands
                        ? [Command(CommandViewModel.StopCommand), Command("deploy"), Command("inspect")]
                        : [Command(CommandViewModel.StopCommand)])
            ], resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        if (hasError)
        {
            await AddTelemetryAsync("api", severity: SeverityNumber.Error);
        }

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.Equal(expected,
            cut.FindAll("[data-resource-name='api'] :is(.resource-row-actions :is(a, fluent-button), .resource-row-error-link)").Select(button => button.GetAttribute("aria-label"))));
    }

    [Fact]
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
        Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>()).OnGetUnprotectedAsync =
            key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name='catalogdb']").Count));
        foreach (var membership in cut.FindAll("[data-resource-name='catalogdb']"))
        {
            Assert.Empty(membership.QuerySelectorAll(".resource-row-relationship"));
            Assert.Contains("Child of postgres", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.Contains("Depends on migration", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.Contains("References cache", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.Empty(membership.QuerySelectorAll(".resource-tree-guide, .resource-tree-stem"));
            Assert.Equal("0", membership.QuerySelector(".resource-row-link")!.GetAttribute("data-resource-depth"));
        }
        ResourceSetupHelpers.ToggleResourceList(cut);
        Assert.All(cut.FindAll("[data-resource-name='catalogdb']"), membership =>
        {
            Assert.Empty(membership.QuerySelectorAll(".resource-relationship-summary, .resource-row-dependencies, .resource-row-references"));
            Assert.Single(membership.QuerySelectorAll(".resource-row-source"));
            Assert.Contains("Depends on migration", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.Contains("References cache", membership.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
        });
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var first = cut.Find("[data-resource-name='first']");
        Assert.True(first.QuerySelector(".resource-tree-guide")!.ClassList.Contains("continuing"));
        Assert.Single(first.QuerySelectorAll(".resource-tree-stem"));
        var nested = cut.Find("[data-resource-name='nested']");
        Assert.Collection(nested.QuerySelectorAll(".resource-tree-guide"),
            guide =>
            {
                Assert.True(guide.ClassList.Contains("continuing"));
                Assert.False(guide.ClassList.Contains("branch"));
            },
            guide =>
            {
                Assert.False(guide.ClassList.Contains("continuing"));
                Assert.True(guide.ClassList.Contains("branch"));
            });
        var last = cut.Find("[data-resource-name='last'] .resource-tree-guide");
        Assert.True(last.ClassList.Contains("branch"));
        Assert.False(last.ClassList.Contains("continuing"));
        first.QuerySelector(".resource-row-toggle")!.Click();
        Assert.Empty(cut.FindAll("[data-resource-name='nested']"));
        Assert.Single(cut.FindAll("[data-resource-name='first'] .resource-tree-guide.continuing"));
    }

    [Theory]
    [InlineData(true, ResourceListDensity.Comfortable)]
    [InlineData(true, ResourceListDensity.Compact)]
    [InlineData(false, ResourceListDensity.Comfortable)]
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
        const string initialUrl = "/resources?resource=api&resource=shell&filter=one&filter=two#output";
        const string terminalUrl = "/terminals/resource/shell?filter=one&filter=two#output";
        navigation.NavigateTo(initialUrl);
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));

        var rail = cut.Find("a.resource-row-primary-endpoint").ParentElement!;
        Assert.Collection(rail.Children,
            endpoint => Assert.True(endpoint.ClassList.Contains("resource-row-primary-endpoint")),
            command => Assert.True(command.ClassList.Contains("resource-row-highlighted")),
            menu => Assert.True(menu.ClassList.Contains("aspire-menu-button")));

        if (!desktop)
        {
            cut.Find(".resource-pane-open-button").Click();
            Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        }

        // Opening the terminal from the row's menu selects only its resource and keeps the other URL state.
        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        var terminalItem = Assert.Single(menu.Instance.ItemsProvider(), item => item.Text == "Terminal");
        await cut.InvokeAsync(Assert.IsType<Func<Task>>(terminalItem.OnClick));
        Assert.Equal("http://localhost" + terminalUrl, navigation.Uri);
        cut.Render();
        Assert.Equal(["shell"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(ResourceTab.Terminal, cut.Instance.ViewModel.CurrentTab);
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    [Fact]
    public void RowEndpoints_HideCredentialsFragmentsAndQueryValues()
    {
        const string address = "https://user:password@localhost:7443/catalog?token=secret#access_token=fragment";
        const string tcpAddress = "redis://:password@localhost:6379";
        var displayAddress = $"https://localhost:7443/catalog?token={DashboardUIHelpers.GetMaskingText(8).Text}";
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, urls:
                [
                    new UrlViewModel("https", new Uri(address), false, false, new UrlDisplayPropertiesViewModel("Catalog", 0)),
                    new UrlViewModel("redis", new Uri(tcpAddress), false, false, UrlDisplayPropertiesViewModel.Empty)
                ])
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("a.resource-row-primary-endpoint")));

        var link = cut.Find("a.resource-row-primary-endpoint");
        Assert.Equal(address, link.GetAttribute("href"));
        Assert.Equal($"Catalog: {displayAddress}", link.GetAttribute("data-tooltip"));
        Assert.Equal($"Catalog: {displayAddress}", link.GetAttribute("aria-label"));

        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for api");
        Assert.Collection(menu.Instance.ItemsProvider().Where(item => item.Tooltip?.Contains("localhost", StringComparison.Ordinal) == true),
            item =>
            {
                Assert.Equal($"Catalog: {displayAddress}", item.Text);
                Assert.Equal(displayAddress, item.Tooltip);
            },
            item =>
            {
                Assert.Equal("redis://localhost:6379", item.Text);
                Assert.Equal("redis://localhost:6379", item.Tooltip);
            });
    }

    [Fact]
    public async Task RowMenuCommand_DisablesTheRowButtonWhileRunning()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var response = new TaskCompletionSource<ResourceCommandResponseViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new CommandViewModel("resource-stop", CommandViewModelState.Enabled, "Stop", "Stop resource", confirmationMessage: "", argumentInputs: [], isHighlighted: true, iconName: "Stop", iconVariant: IconVariant.Filled);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running, commands: [stop])],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: (_, _, _, _, _) => response.Task));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ConsoleLogsUrl("api"));
        Render<FluentToastProvider>();
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.False(cut.Find(".resource-row-highlighted").HasAttribute("disabled")));

        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for api");
        var stopItem = Assert.Single(menu.Instance.ItemsProvider(), item => item.Text == "Stop");
        var running = cut.InvokeAsync(Assert.IsType<Func<Task>>(stopItem.OnClick));
        cut.WaitForAssertion(() => Assert.True(cut.Find(".resource-row-highlighted").HasAttribute("disabled")));

        response.SetResult(new ResourceCommandResponseViewModel { Kind = ResourceCommandResponseKind.Succeeded });
        await running.DefaultTimeout();
        cut.WaitForAssertion(() => Assert.False(cut.Find(".resource-row-highlighted").HasAttribute("disabled")));
    }

    [Fact]
    public async Task RowMenuTerminal_WhenTheTerminalIsAlreadyOpen_ClosesTheDrawer()
    {
        var viewport = new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.TerminalsUrl("shell"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-resource-name='shell']")));
        cut.Find(".resource-pane-open-button").Click();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));

        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        var terminalItem = Assert.Single(menu.Instance.ItemsProvider(), item => item.Text == "Terminal");
        await cut.InvokeAsync(Assert.IsType<Func<Task>>(terminalItem.OnClick));
        cut.Render();

        Assert.False(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    [Fact]
    public void RowMenuTerminal_IsUnavailableInReadOnlyDashboards()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true, isReadOnly: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        var menu = cut.FindComponents<AspireMenuButton>().Single(button => button.Instance.Title == "Actions for shell");
        Assert.All(menu.Instance.ItemsProvider(), item => Assert.NotEqual("Terminal", item.Text));
        Assert.False(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Terminal));
    }

    private async Task<IRenderedComponent<ResourcesLayout>> RenderTagGroupsAsync(string selected, params (string Resource, string Tag)[] resourceTags)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: resourceTags.Select(t => t.Resource).Distinct().Select(name => ModelTestHelpers.CreateResource(name)).ToList(),
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, nameof(ResourcePaneGrouping.Tags)) : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        foreach (var (resource, tag) in resourceTags)
        {
            await tags.AddTagAsync(resource, tag);
        }

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl(selected));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        return cut;
    }

    private static async Task SelectAllInGroupAsync(IRenderedComponent<ResourcesLayout> cut, string groupName)
    {
        var trigger = cut.Find($".resource-pane-group[aria-label='{groupName}'] .resource-tag-action");
        await trigger.ClickAsync(new MouseEventArgs());
        var menu = cut.FindComponents<AspireMenu>().Single(m => m.Instance.Anchor == trigger.Id);
        await ActivateMenuItemAsync(menu, "Select all");
    }

    // Finds a menu item as it's rendered, so an item rendered as a header or disabled fails the test rather than still
    // running its action through the menu model.
    private static AngleSharp.Dom.IElement FindEnabledMenuItem(IRenderedComponent<AspireMenu> menu, string text)
    {
        var element = menu.FindAll("fluent-menu-item").Single(e => e.TextContent.Contains(text, StringComparison.Ordinal));
        Assert.False(element.HasAttribute("disabled"));
        return element;
    }

    private static Task ActivateMenuItemAsync(IRenderedComponent<AspireMenu> menu, string text)
    {
        var element = FindEnabledMenuItem(menu, text);
        return menu.InvokeAsync(() => element.TriggerEvent("onmenuitemchange", new MenuItemEventArgs { Id = element.Id, Text = text }));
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
        var target = groupId switch { "types" => 0, "states" => 1, _ => 2 };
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

    [Theory]
    [InlineData(HealthStatus.Unhealthy, "Running (Unhealthy)")]
    [InlineData(HealthStatus.Degraded, "Running (Degraded)")]
    public async Task FilterPopover_ShowsStateCountsAndSplitsRunningResourcesByHealth(HealthStatus healthStatus, string label)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, reportHealthStatus: HealthStatus.Healthy),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.FailedToStart)
            ],
            resourceChannelProvider: () => channel));
        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        var boxes = GetFilterCheckboxes(filter, "states");

        // "All" has no count: it isn't a value of the filter.
        Assert.Equal("(All)", boxes[0].Instance.Label);
        Assert.Equal([("FailedToStart", "1"), ("Running", "2")], GetStateCounts());

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, reportHealthStatus: healthStatus))]);
        await filter.WaitForAssertionAsync(() =>
            Assert.Equal([("FailedToStart", "1"), ("Running", "1"), (label, "1")], GetStateCounts()));

        var running = Assert.Single(filter.FindComponents<FluentCheckbox>(), box => box.Instance.Label == "Running");
        await running.InvokeAsync(() => running.Instance.ValueChanged.InvokeAsync(false));
        Assert.Equal(["cache", "worker"], GetResourceNames());

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, reportHealthStatus: HealthStatus.Healthy))]);
        await filter.WaitForAssertionAsync(() =>
        {
            Assert.Equal([("FailedToStart", "1"), ("Running", "2")], GetStateCounts());
            Assert.Equal(["cache"], GetResourceNames());
        });

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, reportHealthStatus: healthStatus))]);
        await filter.WaitForAssertionAsync(() => Assert.Equal(["cache", "worker"], GetResourceNames()));
        var derived = Assert.Single(filter.FindComponents<FluentCheckbox>(), box => box.Instance.Label == label);
        await derived.InvokeAsync(() => derived.Instance.ValueChanged.InvokeAsync(false));

        // An unchecked state stays listed after its last resource leaves it, so its exclusion can still be cleared.
        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("worker", state: KnownResourceState.Running, reportHealthStatus: HealthStatus.Healthy))]);
        await filter.WaitForAssertionAsync(() =>
        {
            Assert.Equal([("FailedToStart", "1"), ("Running", "2"), (label, "0")], GetStateCounts());
            Assert.False(Assert.Single(filter.FindComponents<FluentCheckbox>(), box => box.Instance.Label == label).Instance.Value);
            Assert.Equal(["cache"], GetResourceNames());
        });

        IEnumerable<(string? Label, string Count)> GetStateCounts() =>
            filter.FindComponents<FluentCheckbox>().Skip(1).Select(box => box.Instance.Label)
                .Zip(filter.FindAll(".resource-filter-group .filter-option .filter-count").Select(count => count.TextContent.Trim()));

        IEnumerable<string?> GetResourceNames() =>
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).Order(StringComparer.Ordinal);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        var boxes = GetFilterCheckboxes(filter, "tags");

        Assert.Equal(
            [("(All)", (string?)null), ("Untagged", "1"), ("Backend", "2"), ("Shared", "1")],
            boxes.Select((box, index) => (box.Instance.Label!, index == 0 ? null : filter.FindAll(".resource-filter-group:not(.resource-filter-kinds) .filter-option .filter-count")[index - 1].TextContent.Trim())));

        await SetAllFilterValuesAsync(cut, filter, "tags", isVisible: false);
        await cut.InvokeAsync(() => GetFilterCheckboxes(filter, "tags").Single(box => box.Instance.Label == "Backend").Instance.ValueChanged.InvokeAsync(true));

        cut.WaitForAssertion(() => Assert.Equal(
            ["api", "worker"],
            cut.FindAll("[data-resource-name]").Select(e => e.GetAttribute("data-resource-name"))));

        // The popover stays open while values change, and OK only closes it.
        Assert.Single(cut.FindAll(".filter-popover-content"));
        cut.Find(".filter-popover-done").Click();
        Assert.Empty(cut.FindAll(".filter-popover-content"));
        Assert.Equal(["api", "worker"], cut.FindAll("[data-resource-name]").Select(e => e.GetAttribute("data-resource-name")));
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("api", "Backend");
        await tags.AddTagAsync("api", "API");
        await tags.AddTagAsync("worker", "Backend");

        // The docked list beside the overview of all resources. The default URL, "/", is the full-page table.
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(["Tags:API", "Tags:Backend", "Tags:"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));

        var filter = OpenFilter(cut);
        await SetAllFilterValuesAsync(cut, filter, "tags", isVisible: false);
        await cut.InvokeAsync(() => GetFilterCheckboxes(filter, "tags").Single(box => box.Instance.Label == "Backend").Instance.ValueChanged.InvokeAsync(true));

        // api also carries API, but only the filtered tag keeps a group.
        cut.WaitForAssertion(() => Assert.Equal(["Tags:Backend"],
            cut.FindAll(".resource-tag-group").Select(g => g.GetAttribute("data-resource-group-key"))));
        Assert.Equal(["api", "worker"], cut.FindAll(".resource-tag-group .resource-row-name").Select(n => n.TextContent.Trim()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilterPopover_StateAllClearsOverviewPreset(bool allStatesMatch)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api-service", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker-service", state: allStatesMatch ? KnownResourceState.Running : KnownResourceState.FailedToStart),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("[data-resource-name]").Count));

        var search = cut.FindComponent<FluentTextInput>();
        await search.InvokeAsync(() => search.Instance.ValueChanged.InvokeAsync("service"));
        await cut.InvokeAsync(() => cut.Instance.ViewModel.ToggleOverviewStatusFilter(HealthBucket.Running));
        cut.WaitForAssertion(() => Assert.Equal(allStatesMatch ? ["api-service", "worker-service"] : ["api-service"], GetResourceNames()));

        var filter = OpenFilter(cut);
        var all = GetFilterCheckboxes(filter, "states")[0];
        Assert.Null(all.Instance.CheckState);
        await all.Find("fluent-checkbox").ChangeAsync(new ChangeEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Null(cut.Instance.ViewModel.OverviewStatusFilter);
            Assert.True(all.Instance.CheckState);
            Assert.Equal(["api-service", "worker-service"], GetResourceNames());
        });

        await all.Find("fluent-checkbox").ChangeAsync(new ChangeEventArgs());
        cut.WaitForAssertion(() => Assert.Empty(GetResourceNames()));

        IEnumerable<string?> GetResourceNames() =>
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task FilterPopover_SeparatesCustomStateFromKnownStateWithTheSameText()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("worker", stateText: "running")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name]").Count));

        await cut.InvokeAsync(() => cut.Instance.ViewModel.ToggleOverviewStatusFilter(HealthBucket.Running));
        cut.WaitForAssertion(() => Assert.Equal(["api"], GetResourceNames()));

        var filter = OpenFilter(cut);
        var states = GetFilterCheckboxes(filter, "states").Skip(1).ToList();
        Assert.Equal([("Running (Running)", true), ("running (Unknown)", false)], states.Select(box => (box.Instance.Label, box.Instance.Value)));

        // Editing a checkbox keeps the preset's checks, so the known state stays shown alongside the custom one.
        var custom = states[1];
        await custom.InvokeAsync(() => custom.Instance.ValueChanged.InvokeAsync(true));
        cut.WaitForAssertion(() =>
        {
            Assert.Null(cut.Instance.ViewModel.OverviewStatusFilter);
            Assert.Equal(["api", "worker"], GetResourceNames());
        });

        IEnumerable<string?> GetResourceNames() =>
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name")).Order(StringComparer.Ordinal);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name]").Count));

        var filter = OpenFilter(cut);
        Assert.True(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        await SetAllFilterValuesAsync(cut, filter, "states", isVisible: false);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-resource-name]")));
        Assert.False(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-name]").Count));
        Assert.True(cut.Find(".filter-popover-reset").HasAttribute("disabled"));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["api", "browser", "parameter"], GetRowNames()));
        Assert.Equal(["api", "browser"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        // Telemetry sources aren't a resource type, so their option comes after the types, with its own count.
        var filter = OpenFilter(cut);
        var types = GetFilterCheckboxes(filter, "types");
        Assert.Equal(["(All)", KnownResourceTypes.Container, KnownResourceTypes.Parameter, "Telemetry sources"], types.Select(box => box.Instance.Label));
        Assert.Equal(["1", "1", "1"], filter.FindAll(".resource-filter-group .filter-count").Select(count => count.TextContent));
        Assert.True(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        // Hiding them takes them out of the list and out of what "all resources" covers.
        await cut.InvokeAsync(() => types.Single(box => box.Instance.Label == "Telemetry sources").Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() => Assert.Equal(["api", "parameter"], GetRowNames()));
        Assert.Equal(["api"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
        Assert.Equal("2/3", filter.Find(".resource-filter-group-summary").TextContent);
        Assert.False(cut.Find(".filter-popover-reset").HasAttribute("disabled"));

        // Parameters are a resource type, so the types filter them like the other resources.
        types = GetFilterCheckboxes(filter, "types");
        await cut.InvokeAsync(() => types.Single(box => box.Instance.Label == KnownResourceTypes.Parameter).Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() => Assert.Equal(["api"], GetRowNames()));

        // Reset shows everything again, telemetry sources included.
        cut.Find(".filter-popover-reset").Click();
        cut.WaitForAssertion(() => Assert.Equal(["api", "browser", "parameter"], GetRowNames()));
        Assert.Equal(["api", "browser"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        IEnumerable<string> GetRowNames() => cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name").Select(name => name.TextContent.Trim());
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["api", "browser"], GetTelemetryNames()));
        Assert.Equal(["api", "browser", "pending"], GetPinNames());

        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: true);
        Assert.Equal(["api", "browser", "hidden-flag", "hidden-state"], GetTelemetryNames());
        Assert.Equal(["api", "browser", "hidden-flag", "hidden-state", "pending"], GetPinNames());
        await ResourceSetupHelpers.ToggleHiddenResourcesAsync(cut, show: false);

        Assert.Equal(["api", "browser"], GetTelemetryNames());
        Assert.Equal(["api", "browser", "pending"], GetPinNames());

        IEnumerable<string> GetTelemetryNames() => cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name).Order();
        IEnumerable<string> GetPinNames() => cut.Instance.ViewModel.GetSelectionPinResourceNames(null).Order();
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas")));
        Assert.Equal(2, cut.FindAll("[data-resource-name]").Count);
        Assert.Equal(string.Empty, navigationManager.ToBaseRelativePath(navigationManager.Uri));
        var allRow = cut.Find(".resource-row-all");
        Assert.Equal("All resources", allRow.QuerySelector(".resource-row-name")!.TextContent.Trim());
        Assert.False(allRow.ClassList.Contains("selected"));
        Assert.Null(allRow.QuerySelector(".resource-row-link")!.GetAttribute("aria-current"));
        Assert.Empty(cut.FindAll(".resource-row.selected[data-resource-name]"));
        // No tab is shown selected, but the overview is kept as the tab to open for a selection.
        Assert.Empty(header.FindAll(".resources-tab-header [aria-current]"));
        Assert.Equal(ResourceTab.Overview, cut.Instance.ViewModel.CurrentTab);
        Assert.Equal(DashboardUrls.ResourceOverviewUrl("api"), cut.Find("[data-resource-name='api'] .resource-row-link").GetAttribute("href"));

        // Clicking the current tab opens the overview of all resources.
        await header.Find("#tab-Overview").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Equal("resources", navigationManager.ToBaseRelativePath(navigationManager.Uri));
        Assert.Equal(["tab-Overview"], header.FindAll(".resources-tab-header [aria-current='page']").Select(t => t.Id));
        Assert.Equal("page", cut.Find(".resource-row-all.selected .resource-row-link").GetAttribute("aria-current"));
        Assert.Equal("All resources", cut.Find(".resource-header-title").TextContent.Trim());
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        Assert.False(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.False(cut.Find(".resource-content").HasAttribute("inert"));
        Assert.Equal(ResourceTab.Overview, cut.Instance.ViewModel.CurrentTab);
        Assert.Equal("All resources", cut.Find(".resource-header-title").TextContent.Trim());
    }

    [Theory]
    [InlineData("/resources/api", "/resources")]
    [InlineData("/terminals/resource/api", "/terminals")]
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

        cut.WaitForAssertion(() => Assert.Equal("api", cut.Find(".resource-header-title").TextContent.Trim()));
        Assert.Equal(["api"], cut.FindAll(".resource-row.selected[data-resource-name]").Select(r => r.GetAttribute("data-resource-name")));
        var allRow = cut.Find(".resource-row-all");
        var allLink = allRow.QuerySelector(".resource-row-link")!;
        Assert.False(allRow.ClassList.Contains("selected"));
        Assert.Null(allLink.GetAttribute("aria-current"));
        Assert.Equal(allResourcesUrl, allLink.GetAttribute("href"));

        await cut.InvokeAsync(() => allLink.Click());

        // The row navigates to the resources without a selection. The router then gives the layout the new location.
        Assert.Equal(navigationManager.ToAbsoluteUri(allResourcesUrl).AbsoluteUri, navigationManager.Uri);
        cut.Render();
        cut.WaitForAssertion(() => Assert.Equal("All resources", cut.Find(".resource-header-title").TextContent.Trim()));
        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        Assert.Equal(navigationManager.ToAbsoluteUri(allResourcesUrl).AbsoluteUri, navigationManager.Uri);
        cut.Render();

        Assert.True(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.Empty(cut.FindAll(".resource-row.selected[data-resource-name]"));
        Assert.Empty(cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link[aria-current]"));
        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".resource-row:not(.resource-row-all)").Count));

        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        cut.Render();

        Assert.True(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.Empty(cut.FindAll(".resource-row.selected:not(.resource-row-all)"));
        Assert.Empty(cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link[aria-current]"));
        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(["browser"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        await cut.InvokeAsync(() => cut.Find(".resource-row-kind-telemetry .resource-row-link").Click());
        cut.Render();

        Assert.False(cut.Find(".resource-row-all").ClassList.Contains("selected"));
        Assert.Equal(["browser"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("page", cut.Find(".resource-row-kind-telemetry.selected .resource-row-link").GetAttribute("aria-current"));
        Assert.Single(cut.FindAll(".resource-row.selected"));
    }

    [Theory]
    [InlineData("Metrics", "/metrics/resource/cache?resource=cache&resource=api")]
    [InlineData("Traces", "/traces?resource=cache&resource=api")]
    [InlineData("StructuredLogs", "/structuredlogs?resource=cache&resource=api")]
    public async Task Telemetry_ChangingTheSelectionStaysOnTheCurrentTabEvenWithoutTelemetry(string tabName, string multiSelectionUrl)
    {
        var tab = System.Enum.Parse<ResourceTab>(tabName);
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(ResourceNavigation.GetTabUrl(tab, ["api"]));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        // Neither resource sends telemetry, which would otherwise send a selection to the overview.
        var cacheLink = cut.Find("[data-resource-name='cache'] .resource-row-link");
        Assert.Equal(ResourceNavigation.GetTabUrl(tab, ["cache"]), cacheLink.GetAttribute("href"));
        await cut.InvokeAsync(() => cacheLink.Click());
        Assert.Equal(ResourceNavigation.GetTabUrl(tab, ["cache"]), "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Find("[data-resource-name='api'] .resource-row-link")
            .Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true }));
        Assert.Equal(multiSelectionUrl, "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.Equal(["cache", "api"], cut.Instance.ViewModel.SelectedResourceNames);

        await cut.InvokeAsync(() => cut.Find(".resource-row-all .resource-row-link").Click());
        Assert.Equal(ResourceNavigation.GetTabUrl(tab, []), "/" + navigation.ToBaseRelativePath(navigation.Uri));
        cut.Render();
        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Theory]
    [InlineData("Metrics")]
    [InlineData("Traces")]
    [InlineData("StructuredLogs")]
    public async Task Telemetry_SelectingOnlyAParameterStaysOnTheCurrentTab(string tabName)
    {
        var tab = System.Enum.Parse<ResourceTab>(tabName);
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("parameter", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(ResourceNavigation.GetTabUrl(tab, ["api"]));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        var parameterLink = cut.Find("[data-resource-name='parameter'] .resource-row-link");
        Assert.Equal(ResourceNavigation.GetTabUrl(tab, ["parameter"]), parameterLink.GetAttribute("href"));
        await cut.InvokeAsync(() => parameterLink.Click());

        Assert.Equal(ResourceNavigation.GetTabUrl(tab, ["parameter"]), "/" + navigation.ToBaseRelativePath(navigation.Uri));
    }

    [Fact]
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
            Assert.Equal(["cache"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Equal(Resources.Traces.TracesNoTraces, cut.Find(".telemetry-empty-content > div").TextContent.Trim());
            Assert.Equal("http://localhost/traces/resource/cache", navigation.Uri);
        });
    }

    [Theory]
    // The root URL is the home page, the table of every resource, at every width.
    [InlineData(true, true, "/", "")]
    // Narrowing the window must not move the user off home (it shows the list as the open drawer instead).
    [InlineData(true, false, "/", "")]
    // Without a resource service there are no resources to list, so it opens on the overview of the telemetry sources.
    [InlineData(false, true, "/", "resources")]
    [InlineData(false, false, "/", "resources")]
    // Links created by older tools.
    [InlineData(true, true, "/?resource=api", "resources/api")]
    [InlineData(true, true, "/?view=Graph", "graph")]
    public void RootUrl_IsHomeUnlessItAsksForAnotherPage(bool resourceServiceEnabled, bool isDesktop, string url, string expectedUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: resourceServiceEnabled));
        Services.AddLocalization();
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo(url);

        var cut = Render<Aspire.Dashboard.Components.Pages.Home>(p => p.AddCascadingValue(viewport));

        Assert.Equal(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri));

        // The layout renders the page again while a redirect is in flight. It's only asked for once.
        cut.Render();
        Assert.Equal(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        // What the application name does (see MainLayout.GoToAllResourcesAsync).
        navigation.NavigateTo(DashboardUrls.HomeUrl());
        cut.Render();

        Assert.Equal(isDesktop, cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.Equal(!isDesktop, cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
        Assert.Equal("http://localhost/", navigation.Uri);
    }

    [Theory]
    [InlineData("/resources/catalogservice-old", "resources/catalogservice-new")]
    [InlineData("/resources?resource=catalogservice-old&resource=gone-old&resource=cache", "resources?resource=catalogservice-new&resource=cache")]
    // Nothing carries over, so all resources are shown.
    [InlineData("/resources/gone-old", "resources")]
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

        cut.WaitForAssertion(() => Assert.Equal(expectedUrl, navigationManager.ToBaseRelativePath(navigationManager.Uri)));
        Assert.Equal(Services.GetRequiredService<DashboardDataSource>().SelectedRun.RunId, paneState.SelectionRunId);
    }

    [Fact]
    public async Task Sidebar_ScrollsWhenTheDeepLinkedResourceArrives()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var api = ModelTestHelpers.CreateResource("api-instance", displayName: "api");
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache")], resourceChannelProvider: () => channel));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl(api.Name));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-resource-name='cache']")));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations["registerPaneResizer"]));
        Assert.Empty(JSInterop.Invocations["scrollSidebarToSelection"]);

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, api)]);
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => cut.InvokeAsync(() => JSInterop.Invocations["scrollSidebarToSelection"].Count == 1),
            "The sidebar didn't scroll after the selected resource arrived.");
        Assert.Equal(api.Name, cut.Instance.ViewModel.SelectedResource?.Name);
        Assert.Equal("page", cut.Find("[data-resource-name='api-instance'] .resource-row-link").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task Sidebar_ScrollsOnlyWhenSelectionChanges()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api"), ModelTestHelpers.CreateResource("cache")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations["scrollSidebarToSelection"]));

        NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        NavigateTo(DashboardUrls.StructuredLogsUrl("api", logLevel: "error"));
        Assert.Single(JSInterop.Invocations["scrollSidebarToSelection"]);

        await cut.InvokeAsync(() => cut.Find("[data-resource-name='cache'] .resource-row-link").Click(new MouseEventArgs { CtrlKey = true }));
        cut.Render();
        Assert.Equal(["api", "cache"], cut.Instance.ViewModel.SelectedResourceNames);
        NavigateTo(cut.Instance.ViewModel.GetTabUrl(ResourceTab.Traces));
        Assert.Equal(["api", "cache"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Single(JSInterop.Invocations["scrollSidebarToSelection"]);

        NavigateTo(DashboardUrls.TracesUrl("cache"));
        cut.WaitForAssertion(() => Assert.Equal(2, JSInterop.Invocations["scrollSidebarToSelection"].Count));

        void NavigateTo(string url)
        {
            navigation.NavigateTo(url);
            cut.Render();
        }
    }

    [Theory]
    [InlineData("Ctrl", new[] { "cache", "api", "worker" }, 1)]
    [InlineData("Shift", new[] { "cache", "api", "worker" }, 1)]
    [InlineData(null, new[] { "api", "worker" }, 2)]
    public async Task Sidebar_ModifierGroupSelectionKeepsScrollPosition(string? modifier, string[] expectedSelection, int expectedScrolls)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("worker", resourceType: KnownResourceTypes.Project),
                ModelTestHelpers.CreateResource("cache", resourceType: KnownResourceTypes.Container)
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await Services.GetRequiredService<ILocalStorage>()
            .SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneGrouping, nameof(ResourcePaneGrouping.ResourceType));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceOverviewUrl("cache"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(JSInterop.Invocations["scrollSidebarToSelection"]));

        if (modifier is null)
        {
            await SelectAllInGroupAsync(cut, "Project");
        }
        else
        {
            await cut.Find("[data-resource-group-key='ResourceType:Project'] .resource-tag-toggle")
                .ClickAsync(new MouseEventArgs { CtrlKey = modifier == "Ctrl", ShiftKey = modifier == "Shift" });
        }
        cut.Render();

        Assert.Equal(expectedSelection, cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(expectedScrolls, JSInterop.Invocations["scrollSidebarToSelection"].Count);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-drag-handle]").Count));
        Assert.True(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("cache", originalApi.Name, after: false)));

        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("aaa"))]);
        cut.WaitForAssertion(() => Assert.Equal(["aaa", "cache", "api-first-run"],
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name"))));
        await channel.Writer.WriteAsync([
            new(ResourceViewModelChangeType.Delete, originalApi),
            new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("api-second-run", displayName: "api"))
        ]);
        cut.WaitForAssertion(() => Assert.Equal(["aaa", "cache", "api-second-run"],
            cut.FindAll("[data-resource-name]").Select(row => row.GetAttribute("data-resource-name"))));
    }

    [Theory]
    [InlineData("Search")]
    [InlineData("types")]
    [InlineData("states")]
    [InlineData("Tags")]
    [InlineData("ResourceType")]
    [InlineData("State")]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-resource-drag-handle]").Count));
        var originalNames = GetNames();
        Func<Task> reset;
        if (mode == "Search")
        {
            var input = cut.FindComponent<FluentTextInput>();
            await cut.InvokeAsync(() => input.Instance.ValueChanged.InvokeAsync("a"));
            reset = () => input.Instance.ValueChanged.InvokeAsync(string.Empty);
        }
        else if (mode is "types" or "states")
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

        Assert.Empty(cut.FindAll("[data-resource-drag-handle]"));
        Assert.Equal("false", cut.Find(".resource-pane-list").GetAttribute("data-reorder-enabled"));
        Assert.False(await cut.InvokeAsync(() => cut.Instance.ReorderResourceAsync("api", "cache", after: false)));
        await cut.InvokeAsync(reset);
        Assert.Equal(2, cut.FindAll("[data-resource-drag-handle]").Count);
        Assert.Equal("true", cut.Find(".resource-pane-list").GetAttribute("data-reorder-enabled"));
        Assert.Equal(originalNames, GetNames());

        string?[] GetNames() => cut.FindAll(".resource-row-kind-resource").Select(row => row.GetAttribute("data-resource-name")).ToArray();
    }

    [Theory]
    [InlineData("Persistent", ResourceListDensity.Comfortable, "Container (persistent)")]
    [InlineData("Persistent", ResourceListDensity.Compact, "Container (persistent)")]
    [InlineData("Session", ResourceListDensity.Comfortable, "Container")]
    [InlineData("Session", ResourceListDensity.Compact, "Container")]
    [InlineData(null, ResourceListDensity.Comfortable, "Container")]
    [InlineData(null, ResourceListDensity.Compact, "Container")]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(density));

        // Only compact sidebar rows have a type column; the other densities show the start time instead. The column
        // leaves the lifetime to the badge.
        Assert.Equal(density is ResourceListDensity.Compact ? ["Container"] : [],
            cut.FindAll("[data-resource-name='cache'] .resource-row-type").Select(type => type.TextContent));
        Assert.Equal($"Running; {expectedType}; Health state: Healthy", cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("aria-description"));
        ResourceSetupHelpers.ToggleResourceList(cut);
        var type = cut.Find("[data-resource-name='cache'] .resource-row-type");
        Assert.Equal(expectedType, type.TextContent);
        Assert.Equal(expectedType, type.GetAttribute("data-tooltip"));
        Assert.Equal($"Running; {expectedType}; Health state: Healthy", cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("aria-description"));
        var badges = cut.FindAll("[data-resource-name='cache'] .resource-row-icon .persistent-container-badge");
        Assert.Equal(lifetime == "Persistent" ? 1 : 0, badges.Count);
        if (lifetime == "Persistent")
        {
            var badge = Assert.Single(badges);
            Assert.Equal("img", badge.GetAttribute("role"));
            const string description = "This container is persistent and won't be stopped when the app host is shut down.";
            Assert.Equal(description, badge.GetAttribute("aria-label"));
            Assert.Equal(description, badge.GetAttribute("data-tooltip"));
        }
        Assert.Empty(cut.FindAll(".persistent-container-icon"));
    }

    [Theory]
    [InlineData("Tags", new[] { "Backend", "Shared", "Untagged" })]
    [InlineData("ResourceType", new[] { "Container", "Project" })]
    [InlineData("State", new[] { "Exited", "Running", "Unknown" })]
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
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        Assert.Empty(cut.FindAll(".resource-tag-group"));

        var menu = await OpenGroupingMenuAsync(cut);
        Assert.Equal(["None", "Tags", "Resource type", "State"], menu.Instance.Items.Where(item => !item.IsHeader).Select(item => item.Text));
        Assert.All(menu.Instance.Items.Where(item => !item.IsHeader), item => Assert.Equal(MenuItemRole.Radio, item.Role));
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == $"resource-grouping-{grouping}").OnClick!);
        Assert.Equal(expectedGroups, cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("aria-label")));
        Assert.Equal("http://localhost/structuredlogs/resource/api", navigation.Uri);
        Assert.Equal("3 resources", GetAllResourcesCountText(cut));

        var group = cut.FindAll(".resource-tag-group")[0];
        var groupName = group.GetAttribute("aria-label");
        var resourceNames = group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()).ToList();
        Assert.NotEmpty(resourceNames);
        group.QuerySelector(".resource-tag-toggle")!.Click();
        Assert.Empty(cut.FindAll(".resource-tag-group")[0].QuerySelectorAll(".resource-row"));
        Assert.Equal("http://localhost/structuredlogs/resource/api", navigation.Uri);
        cut.FindAll(".resource-tag-group")[0].QuerySelector(".resource-tag-toggle")!.Click();
        Assert.Equal(resourceNames, cut.FindAll(".resource-tag-group")[0].QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()));

        await SelectAllInGroupAsync(cut, groupName!);
        cut.Render();
        Assert.Equal(resourceNames, cut.Instance.ViewModel.SelectedResourceNames);
        await cut.FindComponent<FluentTextInput>().InvokeAsync(() => cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(groupName));
        Assert.Equal(groupName, Assert.Single(cut.FindAll(".resource-tag-group")).GetAttribute("aria-label"));
        await cut.FindComponent<FluentTextInput>().InvokeAsync(() => cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(string.Empty));

        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == "resource-grouping-None").OnClick!);
        Assert.Empty(cut.FindAll(".resource-tag-group"));
        Assert.Equal(["cache", "api", "worker"], cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-name").Select(name => name.TextContent.Trim()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "Tags") : (false, null);
        var tags = Services.GetRequiredService<ResourceTagStore>();
        await tags.AddTagAsync("worker", "Backend");
        await tags.AddTagAsync("parameter", "Backend");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("cache"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var click = new MouseEventArgs { CtrlKey = ctrlKey, MetaKey = metaKey };

        // A click on the pane's header without a modifier toggles the group, so its menu selects instead.
        await (ctrlKey || metaKey
            ? cut.Find(".resource-tag-group[aria-label='Backend'] .resource-tag-toggle").ClickAsync(click)
            : SelectAllInGroupAsync(cut, "Backend"));
        cut.Render();
        string[] expectedSelection = ctrlKey || metaKey
            ? ["cache", "api-1", "api-2", "worker", "parameter"]
            : ["api-1", "api-2", "worker", "parameter"];
        Assert.Equal(expectedSelection, cut.Instance.ViewModel.SelectedResourceNames);
        var sidebarUrl = navigation.Uri;

        await cut.InvokeAsync(() => navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("cache")));
        cut.Render();
        await cut.Instance.ViewModel.SelectTagGroupAsync("bAcKeNd", toggle: ctrlKey || metaKey, keepListPosition: ctrlKey || metaKey, resources.Where(r => !r.IsParameter), showHiddenResources: false);
        cut.Render();
        cut.WaitForAssertion(() => Assert.Equal(expectedSelection, cut.Instance.ViewModel.SelectedResourceNames));
        Assert.Equal(sidebarUrl, navigation.Uri);
    }

    [Theory]
    [InlineData("Tags")]
    [InlineData("ResourceType")]
    [InlineData("State")]
    public async Task AppHost_GroupingIsPersistedIndependentlyOfPaneNavigation(string grouping)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, grouping) : (false, null);
        string? storedGrouping = null;
        storage.OnSetUnprotectedAsync = (key, value) =>
        {
            if (key == BrowserStorageKeys.ResourcePaneGrouping)
            {
                storedGrouping = Assert.IsType<string>(value);
            }
        };
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".resource-tag-group")));
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl());
        cut.Render();
        Assert.Single(cut.FindAll("#resourcePaneGroupingButton"));
        Assert.Single(cut.FindAll(".resource-tag-group"));
        navigation.NavigateTo(DashboardUrls.ResourceListUrl());
        cut.Render();
        Assert.Single(cut.FindAll(".resource-tag-group"));

        var menu = await OpenGroupingMenuAsync(cut);
        Assert.Equal($"resource-grouping-{grouping}", Assert.Single(menu.Instance.Items, item => item.Checked).Id);
        await cut.InvokeAsync(menu.Instance.Items.Single(item => item.Id == "resource-grouping-None").OnClick!);
        Assert.Equal("None", storedGrouping);
        Assert.Empty(cut.FindAll(".resource-tag-group"));
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneGrouping ? (true, "State") : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() =>
        {
            var group = Assert.Single(cut.FindAll(".resource-tag-group"));
            Assert.Equal("Unknown", group.GetAttribute("aria-label"));
            Assert.Equal(["api", "worker"], group.QuerySelectorAll(".resource-row-name").Select(name => name.TextContent.Trim()));
        });

        await channel.Writer.WriteAsync([new ResourceViewModelChange(ResourceViewModelChangeType.Upsert,
            ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running))]);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["Running", "Unknown"], cut.FindAll(".resource-tag-group").Select(group => group.GetAttribute("aria-label")));
            Assert.Equal(["api", "worker"], cut.FindAll(".resource-tag-group .resource-row-name").Select(name => name.TextContent.Trim()));
        });
    }

    [Fact]
    public void AppHost_FilterButtonOpensPopoverAndShowsTooltipOnButton()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")], resourceChannelProvider: () => channel));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));

        var button = cut.Find("#resourcePaneFilterButton");
        Assert.Equal("Filters", button.GetAttribute("data-tooltip"));
        Assert.Equal("Filters", button.GetAttribute("aria-label"));
        Assert.Equal("false", button.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".filter-popover-content"));
        button.Click();

        Assert.Equal("true", cut.Find("#resourcePaneFilterButton").GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".filter-popover-content"));
        Assert.Equal(["Resource types", "State", "Tags"], cut.FindAll(".resource-filter-group-name").Select(name => name.TextContent.Trim()));
    }

    [Theory]
    [InlineData("/structuredlogs")]
    [InlineData("/traces/detail/abc")]
    [InlineData("/metrics")]
    public async Task Standalone_RendersTelemetryResources(string path)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(isEnabled: false, whenConnected: Task.FromCanceled(new CancellationToken(canceled: true)));
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        Services.GetRequiredService<NavigationManager>().NavigateTo(path);

        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.Equal(["api", "worker"], cut.Instance.ViewModel.GetAllResourceNames());
            Assert.Equal(3, cut.FindAll(".resource-row").Count);
            Assert.Equal("2 telemetry sources", GetAllResourcesCountText(cut));
            var header = cut.Find(".resource-pane-group[aria-label='Telemetry sources'] .resource-tag-header");
            Assert.NotNull(header.QuerySelector(".resource-tag-toggle"));
        });
        await SelectAllInGroupAsync(cut, "Telemetry sources");
        cut.Render();
        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(0, client.ResourceSubscriptionCount);
    }

    [Fact]
    public async Task Standalone_NewTelemetryAppearsAndSearchFiltersResources()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        cut.WaitForAssertion(() => Assert.Equal(["api", "worker"], cut.Instance.ViewModel.GetAllResourceNames()));

        await cut.FindComponent<FluentTextInput>().InvokeAsync(() =>
            cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("WORK"));

        cut.WaitForAssertion(() =>
        {
            var links = cut.FindAll(".resource-row-link");
            Assert.Equal([DashboardUrls.StructuredLogsUrl(), DashboardUrls.StructuredLogsUrl("worker")],
                links.Select(link => link.GetAttribute("href")));
            Assert.Equal(["api", "worker"], cut.Instance.ViewModel.GetAllResourceNames());
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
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
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.Equal(hasResources ? 2 : 1, cut.FindAll(".resource-row").Count);
        });

        if (hasResources)
        {
            await cut.FindComponent<FluentTextInput>().InvokeAsync(() =>
                cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("no-match"));
        }

        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".resource-row"));
            var message = Assert.Single(cut.FindAll(".resource-pane-list > .aspire-pane-message"));
            Assert.Equal(appHostEnabled ? "No resources found" : "No telemetry sources", message.TextContent.Trim());
            Assert.Equal(cut.Find(".resource-row-all"), message.PreviousElementSibling);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TelemetrySource_SubtitleAndAccessibilityDescriptionTrackAvailableSignals(bool appHostEnabled)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appHostEnabled,
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await AddTelemetryAsync("browser");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.ViewModel.IsLoaded));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Comfortable));
        cut.WaitForAssertion(() =>
            Assert.Equal(["Structured logs"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent)));
        Assert.Equal("Telemetry sources; Structured logs",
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
            Assert.Equal(["Structured logs", "·", "Traces"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent)));
        Assert.Equal("Telemetry sources; Structured logs, Traces",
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
            Assert.Equal(["Structured logs", "·", "Traces", "·", "Metrics"], subtitle.Children.Select(element => element.TextContent));
            var separators = subtitle.QuerySelectorAll(".resource-row-sep");
            Assert.Equal(2, separators.Length);
            Assert.All(separators, separator => Assert.Equal("true", separator.GetAttribute("aria-hidden")));
            Assert.Equal("Telemetry sources; Structured logs, Traces, Metrics",
                cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
        });

        await repository.ClearStructuredLogsAsync();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["Traces", "·", "Metrics"], cut.Find(".resource-row-kind-telemetry .resource-row-sub").Children.Select(element => element.TextContent));
            Assert.Equal($"Telemetry sources; Traces, Metrics; {Resources.Layout.ResourcePaneNoStructuredLogs}",
                cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
        });

        await cut.InvokeAsync(() => preferences.SetDensityAsync(ResourceListDensity.Compact));
        Assert.Equal("browser", cut.Find(".resource-row-kind-telemetry .resource-row-text").TextContent.Trim());
        Assert.Empty(cut.FindAll(".resource-row-kind-telemetry .resource-row-sub"));
        Assert.Equal($"Telemetry sources; Traces, Metrics; {Resources.Layout.ResourcePaneNoStructuredLogs}",
            cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("aria-description"));
    }

    [Fact]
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
        Assert.Equal("http://localhost/metrics", navigation.Uri);
        cut.Render();
        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("api")).Click();
        cut.Render();
        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("worker")).Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal(2, cut.Instance.ViewModel.GetSelectionTelemetryKeys(cut.Instance.ViewModel.SelectedResourceNames)?.Count);
        Assert.Equal("/traces?resource=api&resource=worker", cut.Instance.ViewModel.GetTabUrl(ResourceTab.Traces));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".resource-row-kind-telemetry .resource-row-sub").Count(subtitle => subtitle.TextContent.Contains("Metrics"))));

        Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        Assert.Equal("/metrics", cut.Instance.ViewModel.GetTabUrl(ResourceTab.Metrics));
    }

    [Fact]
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
        var storage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        storage.OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourcePaneKinds ? (true, "Resources,Parameters") : (false, null);
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.MetricsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(["api", "worker"], cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("aria-label"))));

        cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Single(link => link.GetAttribute("aria-label") == "api")
            .Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });
        cut.Render();

        Assert.Equal(["worker"], cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Fact]
    public async Task Standalone_RemovedTelemetrySource_DropsItsRowHandler()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        await AddTelemetryAsync("api");
        await AddTelemetryAsync("worker");
        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(["api", "worker"], cut.Instance.TelemetryRowClickNames.Order()));

        // Without an AppHost, the telemetry subscription is the only one, so it removes the handlers of the sources
        // that are gone. Otherwise every source ever shown would keep its handler for the layout's lifetime.
        await Services.GetRequiredService<SqliteTelemetryRepository>().ClearSelectedSignalsAsync(new() { ["worker"] = [AspireDataType.Resource] });

        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".resource-row-kind-telemetry"));
            Assert.Equal(["api"], cut.Instance.TelemetryRowClickNames);
        });
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames));

        cut.FindAll(".resource-row-link").Single(link => link.GetAttribute("href") == DashboardUrls.MetricsUrl("frontend")).Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { MetaKey = true });
        cut.Render();

        Assert.Equal(["api", "worker"], cut.Instance.ViewModel.SelectedResourceNames);
    }

    [Fact]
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
        Assert.Same(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.Equal("http://localhost/structuredlogs/resource/api", navigation.Uri);
        cut.Find(".resource-pane-open-button").Click();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));

        cut.Render(builder => builder.Add(p => p.Value, desktop).AddChildContent<ResourcesLayout>());
        Assert.Same(layout, cut.FindComponent<ResourcesLayout>().Instance);
        Assert.Equal("http://localhost/structuredlogs/resource/api", navigation.Uri);
    }

    [Fact]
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
            Assert.Equal(["api"], cut.Instance.ViewModel.GetAllResourceNames());
            // Telemetry sources are listed by default, so "all resources" covers browser too.
            Assert.Equal(["api", "browser"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
            Assert.Equal([DashboardUrls.StructuredLogsUrl("api"), DashboardUrls.StructuredLogsUrl("browser")],
                cut.FindAll(".resource-row:not(.resource-row-all) .resource-row-link").Select(link => link.GetAttribute("href")));
            Assert.Single(cut.FindAll(".resource-pane-group[aria-label='Telemetry sources'] .resource-tag-action"));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Console));
        });

        // A selected telemetry source doesn't change the URLs of the selection's pages.
        navigation.NavigateTo(DashboardUrls.TracesUrl("browser"));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["browser"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Equal("/metrics/resource/browser?duration=15", cut.Instance.ViewModel.AddSelectionToUrl("/metrics/resource/browser?duration=15"));
            Assert.False(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Console));
        });

        // Former telemetry pane links are ignored, so all resources still include the app's resources.
        navigation.NavigateTo("/structuredlogs?logLevel=error");
        cut.Render();
        await AddTelemetryAsync("worker");
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api", "browser", "worker"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Console));
        });
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.ViewModel.GetAllResourceNames()));

        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("api"));
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.Equal(["api"], Assert.IsType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        navigation.NavigateTo(DashboardUrls.ResourceOverviewUrl("browser"));
        cut.Render();
        cut.WaitForAssertion(() =>
            Assert.Equal(["browser"], Assert.IsType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources])));

        await cut.Find(".resource-row-all .resource-row-link").ClickAsync(new MouseEventArgs());
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(Assert.IsType<List<string>>(stored[BrowserStorageKeys.LastSelectedResources]));
            Assert.Equal(DashboardUrls.ResourceListUrl(), new Uri(navigation.Uri).PathAndQuery);
            Assert.Empty(cut.Instance.ViewModel.SelectedResourceNames);
        });
    }

    [Fact]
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
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.Equal(["api"], cut.Instance.ViewModel.GetAllResourceNames());
        });
        Assert.Equal(1, client.ResourceSubscriptionCount);
        cut.Find(".resource-pane-open-button").Click();
        Assert.True(cut.Find(".resources-layout").ClassList.Contains("drawer-open"));
    }

    [Fact]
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

        var localStorage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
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
            BrowserStorageKeys.ResourcePaneWidth => (true, 0.25d),
            BrowserStorageKeys.ResourcePaneGrouping => (true, nameof(ResourcePaneGrouping.State)),
            _ => (false, null)
        };

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.StructuredLogsUrl("api"));
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        await allReadsStarted.Task.DefaultTimeout();
        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.Contains("pane-collapsed", cut.Find(".resources-layout").ClassList);
        });
    }

    [Fact]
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
        var localStorage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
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

        Assert.False(collapsedRequested);
        whenConnected.SetResult();

        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.True(collapsedRequested);
            Assert.Single(cut.FindAll("[data-resource-name='parent']"));
            Assert.Empty(cut.FindAll("[data-resource-name='child']"));
        });
    }

    [Fact]
    public void OnInitialize_LoadsWithoutWritingWhenSettingsAreUnavailable()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(
            isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);

        var localStorage = Assert.IsType<TestLocalStorage>(Services.GetRequiredService<ILocalStorage>());
        localStorage.IsUnprotectedReadFailed = _ => true;
        localStorage.OnSetUnprotectedAsync = (key, _) => throw new JSException($"Cannot save '{key}'.");

        Services.GetRequiredService<NavigationManager>().NavigateTo(DashboardUrls.ResourceListUrl());
        var cut = Render<ResourcesLayout>(builder => builder.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ViewModel.IsLoaded);
            Assert.Equal(["api"], cut.Instance.ViewModel.GetAllResourceNames());
        });
    }

    [Fact]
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
            Assert.Equal(["api-a"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.NotNull(cut.Instance.ViewModel.SelectedTelemetryOnlyResource);
            Assert.Equal([DashboardUrls.StructuredLogsUrl("api")],
                cut.FindAll(".resource-row-kind-telemetry .resource-row-link").Select(link => link.GetAttribute("href")));
        });

        // A second instance changes the labels, but the open link still selects the service: now both instances.
        await AddTelemetryAsync("api", instanceId: "b");
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Equal(["api-a", "api-b"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.True(cut.Instance.ViewModel.IsMultiSelection);
            Assert.Null(cut.Instance.ViewModel.SelectedTelemetryOnlyResource);
            var rows = cut.FindAll(".resource-row-kind-telemetry");
            Assert.All(rows, row => Assert.True(row.ClassList.Contains("selected")));
            Assert.Equal([DashboardUrls.StructuredLogsUrl("api-a"), DashboardUrls.StructuredLogsUrl("api-b")],
                rows.Select(row => row.QuerySelector(".resource-row-link")!.GetAttribute("href")));
        });

        // Deselecting an instance keeps the other one.
        cut.FindAll(".resource-row-kind-telemetry .resource-row-link").Single(link => link.GetAttribute("aria-label") == "api-a")
            .Click(new MouseEventArgs { CtrlKey = true });
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api-b"], cut.Instance.ViewModel.SelectedResourceNames);
            Assert.Equal(["api-b"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.False(cut.Instance.ViewModel.IsMultiSelection);
            Assert.Equal("b", cut.Instance.ViewModel.SelectedTelemetryOnlyResource?.Resource.InstanceId);
        });
    }

    [Fact]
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
            Assert.Equal(["api-4f5a6b7c", "api-bbbbcccc"], links.Select(link => link.GetAttribute("aria-label")));
            Assert.Equal([DashboardUrls.StructuredLogsUrl($"api-{firstInstanceId}"), DashboardUrls.StructuredLogsUrl($"api-{secondInstanceId}")],
                links.Select(link => link.GetAttribute("href")));
        });

        // Telemetry pages link to a source by its label, which still selects it.
        navigation.NavigateTo(DashboardUrls.StructuredLogsUrl("api-bbbbcccc"));
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(secondInstanceId, cut.Instance.ViewModel.SelectedTelemetryOnlyResource?.Resource.InstanceId);
            Assert.True(cut.FindAll(".resource-row-kind-telemetry")[1].ClassList.Contains("selected"));
        });
    }

    [Fact]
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
            Assert.True(cut.Instance.ViewModel.SelectedResource?.IsParameter);
            Assert.Empty(cut.FindAll(".resource-row-kind-telemetry"));
            Assert.Equal(["browser"], cut.Instance.ViewModel.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));
            Assert.Equal(["browser"], cut.Instance.ViewModel.GetPaneTelemetryKeys(includeHiddenResources: false).Select(key => key.GetCompositeName()));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Overview));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.StructuredLogs));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Traces));
            Assert.True(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Metrics));
            Assert.False(cut.Instance.ViewModel.IsTabAvailable(ResourceTab.Console));

            var parameterRow = cut.Find(".resource-row-kind-parameter");
            Assert.False(parameterRow.ClassList.Contains("resource-row-unavailable"));
            Assert.Equal(DashboardUrls.StructuredLogsUrl("browser"), parameterRow.QuerySelector(".resource-row-link")!.GetAttribute("href"));
        });
    }

    private Task AddTelemetryAsync(string name, string? instanceId = null, SeverityNumber? severity = null)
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
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(severity: severity) } } }
            }
        ]);
    }
}
