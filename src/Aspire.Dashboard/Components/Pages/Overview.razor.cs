// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.CustomIcons;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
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
    private ResourcesLayoutViewModel? _subscribedLayoutViewModel;
    private IReadOnlyList<string> _lastRenderedSelection = [];

    [Parameter]
    public string? ResourceName { get; set; }

    [CascadingParameter]
    internal ResourcesLayoutViewModel? LayoutViewModel { get; set; }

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

    private ResourceViewModel? Resource => LayoutViewModel?.SelectedResource;

    private ResourcesLayoutViewModel.TelemetryOnlyResource? TelemetrySource =>
        Resource is null ? LayoutViewModel?.SelectedTelemetryOnlyResource : null;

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
        if (!ReferenceEquals(_subscribedLayoutViewModel, LayoutViewModel))
        {
            _subscribedLayoutViewModel?.ResourcesChanged -= OnLayoutChanged;
            _subscribedLayoutViewModel?.OverviewStatusFilterChanged -= OnLayoutChanged;
            _subscribedLayoutViewModel = LayoutViewModel;
            _subscribedLayoutViewModel?.ResourcesChanged += OnLayoutChanged;
            _subscribedLayoutViewModel?.OverviewStatusFilterChanged += OnLayoutChanged;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var selection = LayoutViewModel?.SelectedResourceNames ?? [];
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
    // selected source that previously only sent telemetry. The summary of all resources shows the status filter.
    private void OnLayoutChanged() => StateHasChanged();

    // Preferences can be loaded or changed off the renderer's thread, for example by another component in the circuit.
    private void OnViewPreferencesChanged() => _ = InvokeAsync(StateHasChanged);

    private Task SetHideEmptyPanelsAsync(bool value) => ViewPreferences.SetHideEmptyPanelsAsync(value);

    private string GetResourceName(ResourceViewModel resource) => LayoutViewModel?.GetResourceName(resource) ?? resource.Name;

    // Clicking a tag group in the resource graph selects its resources, as clicking the tag's group in the resource
    // list does.
    private Task OnTagGroupClickAsync(string tagName, MouseEventArgs e, IEnumerable<ResourceViewModel> graphResources, bool showHiddenResources) =>
        LayoutViewModel?.SelectTagGroupAsync(tagName, toggle: e.CtrlKey || e.MetaKey, keepListPosition: e.ShiftKey || e.CtrlKey || e.MetaKey, graphResources, showHiddenResources) ?? Task.CompletedTask;

    private bool IsCommandExecuting(ResourceViewModel resource, CommandViewModel command) =>
        DashboardCommandExecutor.IsExecuting(resource.Name, command.Name);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command, ExecuteResourceCommandOptions options)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName, options);

    public void Dispose()
    {
        _subscribedLayoutViewModel?.ResourcesChanged -= OnLayoutChanged;
        _subscribedLayoutViewModel?.OverviewStatusFilterChanged -= OnLayoutChanged;
        ViewPreferences.Changed -= OnViewPreferencesChanged;
    }
}
