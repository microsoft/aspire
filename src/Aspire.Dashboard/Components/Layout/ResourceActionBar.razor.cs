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
public partial class ResourceActionBar : ComponentBase, IDisposable
{
    // The menu, the error count, the endpoint link and the commands in a sidebar row. More would leave too little room
    // for the name.
    private const int MaxSidebarRowButtons = 3;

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

    /// <summary>
    /// The number of unviewed errors a sidebar row shows beside the actions, which takes the place of a command button.
    /// </summary>
    [Parameter]
    public int ErrorCount { get; set; }

    /// <summary>
    /// Called after the resource's terminal is opened from the menu, including when it was already the current page.
    /// </summary>
    [Parameter]
    public EventCallback OnTerminalSelected { get; set; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    protected override void OnInitialized()
    {
        DashboardCommandExecutor.ExecutingChanged += OnExecutingChanged;
    }

    // The same command can be run from the menu, or from another place that shows this resource's actions.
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

    private IEnumerable<CommandViewModel> GetCommands() =>
        View == ResourceActionBarView.SidebarRow ? GetSidebarCommands() : GetHighlightedCommands(Resource);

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
        if (!ResourceByName.TryGetValue(Resource.Name, out var resource) ||
            resource.Commands.FirstOrDefault(c => string.Equals(c.Name, commandName, StringComparisons.CommandName)) is not { } command)
        {
            return Task.CompletedTask;
        }

        return DashboardCommandExecutor.ExecuteResourceActionAsync(resource, command, r => ResourceViewModel.GetResourceName(r, ResourceByName));
    }

    private static IEnumerable<CommandViewModel> GetHighlightedCommands(ResourceViewModel resource) => resource.Commands
        .Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden)
        .Take(DashboardUIHelpers.MaxHighlightedCommands);

    private IEnumerable<CommandViewModel> GetSidebarCommands()
    {
        // The menu, the error count and the endpoint link come first. Commands get the buttons that are left, because the
        // menu also has every command.
        var availableButtons = MaxSidebarRowButtons - 1 - (ErrorCount > 0 ? 1 : 0) - (PrimaryUrl is not null ? 1 : 0);
        if (availableButtons == 0)
        {
            return [];
        }

        // Custom highlighted commands are the resource author's primary actions, so they replace the lifecycle shortcut.
        var visibleCommands = Resource.Commands.Where(c => c.State != CommandViewModelState.Hidden).ToArray();
        var customCommands = visibleCommands
            .Where(c => c.IsHighlighted &&
                c.Name is not (CommandViewModel.StartCommand or CommandViewModel.StopCommand or CommandViewModel.RestartCommand))
            .Take(availableButtons)
            .ToArray();
        if (customCommands.Length > 0)
        {
            return customCommands;
        }

        string[] preferred = Resource.KnownState switch
        {
            KnownResourceState.Running => [CommandViewModel.StopCommand, CommandViewModel.RestartCommand],
            KnownResourceState.NotStarted or KnownResourceState.Exited or KnownResourceState.Finished or KnownResourceState.FailedToStart =>
                [CommandViewModel.StartCommand],
            _ => []
        };
        return preferred
            .SelectMany(name => visibleCommands.Where(c => c.Name == name))
            .Concat(visibleCommands.Where(c => c.IsHighlighted))
            .Take(1);
    }

    public void Dispose()
    {
        DashboardCommandExecutor.ExecutingChanged -= OnExecutingChanged;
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
