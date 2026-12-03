// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// A resource's actions: buttons for its main commands, and a menu with all of its actions. The overview shows labeled
/// buttons; a resource list row shows icons.
/// </summary>
public partial class ResourceActionBar : ComponentBase
{
    // Created once per command and reused by every render, so the buttons see unchanged handlers and skip re-rendering.
    private readonly Dictionary<string, EventCallback<MouseEventArgs>> _commandCallbacks = new(StringComparers.CommandName);

    /// <summary>
    /// The resource whose actions are shown.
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
    /// Where the actions are shown, which decides the commands they include and how they look.
    /// </summary>
    [Parameter]
    public ResourceActionBarView View { get; set; }

    /// <summary>
    /// The resource's main URL, which the sidebar's rows link to.
    /// </summary>
    [Parameter]
    public DisplayedUrl? PrimaryUrl { get; set; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    private IEnumerable<CommandViewModel> GetCommands() =>
        View == ResourceActionBarView.SidebarRow ? GetSidebarCommands(Resource) : GetHighlightedCommands(Resource);

    private bool IsCommandDisabled(CommandViewModel command) =>
        DashboardClient.IsReadOnly || command.State == CommandViewModelState.Disabled || DashboardCommandExecutor.IsExecuting(Resource.Name, command.Name);

    private EventCallback<MouseEventArgs> GetCommandCallback(string commandName)
    {
        if (!_commandCallbacks.TryGetValue(commandName, out var callback))
        {
            callback = EventCallback.Factory.Create<MouseEventArgs>(this, () => ExecuteCommandAsync(commandName));
            _commandCallbacks[commandName] = callback;
        }

        return callback;
    }

    private Task ExecuteCommandAsync(string commandName)
    {
        // The handler is shared across renders, so the resource and command are resolved when it runs: the resource may
        // have been replaced by an update since the handler was created.
        var resource = ResourceByName.TryGetValue(Resource.Name, out var current) ? current : Resource;
        if (resource.Commands.FirstOrDefault(c => string.Equals(c.Name, commandName, StringComparisons.CommandName)) is not { } command)
        {
            return Task.CompletedTask;
        }

        return DashboardCommandExecutor.ExecuteResourceActionAsync(resource, command, r => ResourceViewModel.GetResourceName(r, ResourceByName));
    }

    private static string GetRowActionClass(int actionIndex) =>
        actionIndex < 2 ? $"resource-row-action resource-row-action-priority-{actionIndex}" : "resource-row-action";

    private static IEnumerable<CommandViewModel> GetHighlightedCommands(ResourceViewModel resource) => resource.Commands
        .Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden)
        .Take(DashboardUIHelpers.MaxHighlightedCommands);

    private static IEnumerable<CommandViewModel> GetResourceRowCommands(ResourceViewModel resource)
    {
        string[] preferred = resource.KnownState switch
        {
            KnownResourceState.Running => [CommandViewModel.StopCommand, CommandViewModel.RestartCommand],
            KnownResourceState.NotStarted or KnownResourceState.Exited or KnownResourceState.Finished or KnownResourceState.FailedToStart =>
                [CommandViewModel.StartCommand],
            _ => []
        };
        return preferred
            .SelectMany(name => resource.Commands.Where(c => c.Name == name && c.State != CommandViewModelState.Hidden))
            .Concat(GetHighlightedCommands(resource))
            .DistinctBy(c => c.Name)
            .Take(DashboardUIHelpers.MaxHighlightedCommands);
    }

    private static IEnumerable<CommandViewModel> GetSidebarCommands(ResourceViewModel resource)
    {
        // A custom highlighted command is the resource author's primary action.
        // Keep both supported custom highlights before considering generic lifecycle shortcuts.
        var commands = resource.Commands
            .Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden &&
                c.Name is not (CommandViewModel.StartCommand or CommandViewModel.StopCommand or CommandViewModel.RestartCommand))
            .Take(DashboardUIHelpers.MaxHighlightedCommands)
            .ToArray();
        return commands.Length > 0 ? commands : GetResourceRowCommands(resource).Take(1);
    }
}

/// <summary>
/// Where a <see cref="ResourceActionBar"/> is shown.
/// </summary>
public enum ResourceActionBarView
{
    /// <summary>
    /// The resource's overview, which shows labeled buttons for the highlighted commands.
    /// </summary>
    Overview,

    /// <summary>
    /// A row of the sidebar's resource list, which shows icons for the resource's main URL and command.
    /// </summary>
    SidebarRow,

    /// <summary>
    /// A row of the resource list that fills the page, which shows icons for the highlighted commands.
    /// </summary>
    TableRow
}
