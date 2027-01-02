// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// A menu button with all of a resource's actions: its terminal, details, telemetry, commands and endpoints.
/// </summary>
public partial class ResourceActionsMenuButton : ComponentBase, IDisposable
{
    // Created once so the menu button sees an unchanged provider and skips re-rendering.
    private readonly Func<IList<MenuButtonItem>> _itemsProvider;

    public ResourceActionsMenuButton()
    {
        _itemsProvider = GetMenuItems;
    }

    /// <summary>
    /// The resource whose actions the menu shows.
    /// </summary>
    [Parameter, EditorRequired]
    public required ResourceViewModel Resource { get; set; }

    /// <summary>
    /// All resources by their unique name, used to resolve the resource's current state and the names of replicas.
    /// </summary>
    [Parameter, EditorRequired]
    public required IDictionary<string, ResourceViewModel> ResourceByName { get; set; }

    /// <summary>
    /// The name shown for the resource.
    /// </summary>
    [Parameter, EditorRequired]
    public required string ResourceName { get; set; }

    /// <summary>
    /// Whether the button is in a resource list row, which uses a compact, transparent button.
    /// </summary>
    [Parameter]
    public bool IsRow { get; set; }

    /// <summary>
    /// Called after the resource's terminal is opened from the menu, including when it was already the current page.
    /// </summary>
    [Parameter]
    public EventCallback OnTerminalSelected { get; set; }

    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    protected override void OnInitialized()
    {
        DashboardCommandExecutor.ExecutingChanged += OnExecutingChanged;
    }

    // An open menu disables the commands that are running. The same command can be run from another place that shows
    // this resource's actions, and finishes while the menu is open, so rendering again refreshes the open menu's items.
    private void OnExecutingChanged(string resourceName)
    {
        _ = InvokeAsync(() =>
        {
            if (string.Equals(resourceName, Resource.Name, StringComparisons.ResourceName))
            {
                StateHasChanged();
            }
        });
    }

    private List<MenuButtonItem> GetMenuItems()
    {
        // The menu is built when it opens, from the resource's latest state.
        if (!ResourceByName.TryGetValue(Resource.Name, out var resource))
        {
            return [];
        }

        return ResourceMenuBuilder.CreateResourceActionMenuItems(
            resource,
            ResourceByName,
            EventCallback.Factory.Create<CommandViewModel>(this, command =>
                DashboardCommandExecutor.ExecuteResourceActionAsync(resource, command, r => ResourceViewModel.GetResourceName(r, ResourceByName))),
            (r, command) => DashboardCommandExecutor.IsExecuting(r.Name, command.Name),
            OnTerminalSelected);
    }

    public void Dispose()
    {
        DashboardCommandExecutor.ExecutingChanged -= OnExecutingChanged;
    }
}
