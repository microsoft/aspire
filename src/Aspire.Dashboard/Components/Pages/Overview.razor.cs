// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.CustomIcons;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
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
    private bool _hideEmptyPanels = true;

    [Parameter]
    public string? ResourceName { get; set; }

    [CascadingParameter]
    internal ResourcesLayoutViewModel? LayoutViewModel { get; set; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> Loc { get; init; }

    private ResourceViewModel? Resource => LayoutViewModel?.SelectedResource;

    private ResourcesLayoutViewModel.TelemetryOnlyResource? TelemetrySource =>
        Resource is null ? LayoutViewModel?.SelectedTelemetryOnlyResource : null;

    private IReadOnlyList<IconToggleOption<bool>> PanelOptions =>
    [
        new(true, new AspireIcons.Size20.HideEmptyPanels(), Loc[nameof(Dashboard.Resources.Resources.ResourceOverviewHideEmptyPanels)]),
        new(false, new Icons.Regular.Size20.Grid(), Loc[nameof(Dashboard.Resources.Resources.ResourceOverviewShowAllPanels)])
    ];

    protected override void OnParametersSet()
    {
        if (!ReferenceEquals(_subscribedLayoutViewModel, LayoutViewModel))
        {
            _subscribedLayoutViewModel?.ResourcesChanged -= OnResourcesChanged;
            _subscribedLayoutViewModel = LayoutViewModel;
            _subscribedLayoutViewModel?.ResourcesChanged += OnResourcesChanged;
        }
    }

    // A resource update can change which overview is displayed, for example when an AppHost resource arrives for a
    // selected source that previously only sent telemetry.
    private void OnResourcesChanged() => StateHasChanged();

    private Task SetHideEmptyPanelsAsync(bool value)
    {
        _hideEmptyPanels = value;
        return InvokeAsync(StateHasChanged);
    }

    private string GetResourceName(ResourceViewModel resource) => LayoutViewModel?.GetResourceName(resource) ?? resource.Name;

    // Clicking a tag group in the resource graph selects its resources, as clicking the tag's group in the resource
    // list does.
    private Task OnTagGroupClickAsync(string tagName, MouseEventArgs e, IEnumerable<ResourceViewModel> graphResources, bool showHiddenResources) =>
        LayoutViewModel?.SelectTagGroupAsync(tagName, toggle: e.CtrlKey || e.MetaKey, graphResources, showHiddenResources) ?? Task.CompletedTask;

    private bool IsCommandExecuting(ResourceViewModel resource, CommandViewModel command) =>
        DashboardCommandExecutor.IsExecuting(resource.Name, command.Name);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);

    private Task<bool> ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command, ExecuteResourceCommandOptions options)
        => DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName, options);

    public void Dispose()
    {
        _subscribedLayoutViewModel?.ResourcesChanged -= OnResourcesChanged;
    }
}
