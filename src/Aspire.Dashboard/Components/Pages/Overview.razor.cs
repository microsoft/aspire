// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.CustomIcons;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Pages;

/// <summary>
/// Displays the overview of the resources selected in <see cref="ResourcesLayout"/>. The page picks the overview for
/// the selection: an app model resource, a parameter, a source that only sends telemetry, or a summary of several
/// resources.
/// </summary>
public sealed partial class Overview : ComponentBase, IDisposable
{
    private ResourcesLayout? _subscribedLayout;
    private IReadOnlyList<string> _lastRenderedSelection = [];

    [Parameter]
    public string? ResourceName { get; set; }

    [CascadingParameter]
    public ResourcesLayout? ResourcesLayout { get; set; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> Loc { get; init; }

    [Inject]
    public required DashboardViewPreferences ViewPreferences { get; init; }

    private bool HideEmptyPanels => ViewPreferences.HideEmptyPanels;

    private ResourceViewModel? Resource => ResourcesLayout?.SelectedResource;

    private ResourcesLayout.TelemetryOnlyResource? TelemetrySource =>
        Resource is null ? ResourcesLayout?.SelectedTelemetryOnlyResource : null;

    private IReadOnlyList<IconToggleOption<bool>> PanelOptions =>
    [
        new(true, new AspireIcons.Size20.HideEmptyPanels(), Loc[nameof(Dashboard.Resources.Resources.ResourceOverviewHideEmptyPanels)]),
        new(false, new Icons.Regular.Size20.Grid(), Loc[nameof(Dashboard.Resources.Resources.ResourceOverviewShowAllPanels)])
    ];

    protected override Task OnInitializedAsync()
    {
        ViewPreferences.Changed += OnViewPreferencesChanged;
        return ViewPreferences.EnsureLoadedAsync();
    }

    protected override void OnParametersSet()
    {
        if (!ReferenceEquals(_subscribedLayout, ResourcesLayout))
        {
            _subscribedLayout?.ResourcesChanged -= OnResourcesChanged;
            _subscribedLayout = ResourcesLayout;
            _subscribedLayout?.ResourcesChanged += OnResourcesChanged;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var selection = ResourcesLayout?.SelectedResourceNames ?? [];
        var selectionChanged = !selection.SequenceEqual(_lastRenderedSelection, StringComparers.ResourceName);
        _lastRenderedSelection = selection;

        // The page and its scroll container are reused when the selection changes, so the browser keeps the previous
        // selection's scroll position. Other renders, such as live resource updates, must leave the position alone.
        if (selectionChanged && !firstRender)
        {
            await JS.InvokeVoidAsync("scrollToTop", ".resource-overview");
        }
    }

    // A resource update can change which overview is displayed, for example when an AppHost resource arrives for a
    // selected source that previously only sent telemetry.
    private void OnResourcesChanged() => StateHasChanged();

    // Preferences can be loaded or changed off the renderer's thread, for example by another component in the circuit.
    private void OnViewPreferencesChanged() => _ = InvokeAsync(StateHasChanged);

    private Task SetHideEmptyPanelsAsync(bool value) => ViewPreferences.SetHideEmptyPanelsAsync(value);

    private string GetResourceName(ResourceViewModel resource) => ResourcesLayout?.GetResourceName(resource) ?? resource.Name;

    private bool IsCommandExecuting(ResourceViewModel resource, CommandViewModel command) =>
        DashboardCommandExecutor.IsExecuting(resource.Name, command.Name);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command, ExecuteResourceCommandOptions options)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName, options);

    public void Dispose()
    {
        _subscribedLayout?.ResourcesChanged -= OnResourcesChanged;
        ViewPreferences.Changed -= OnViewPreferencesChanged;
    }
}
