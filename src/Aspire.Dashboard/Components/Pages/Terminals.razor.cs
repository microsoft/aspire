// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Pages;

public sealed partial class Terminals : ComponentBase, IAsyncDisposable, IComponentWithTelemetry,
    IPageWithSessionAndUrlState<Terminals.TerminalsViewModel, Terminals.TerminalsPageState>
{
    private readonly CancellationTokenSource _cts = new();
    // URL restoration can read resource names off the renderer while the watch updates this map.
    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    private ImmutableList<SelectViewModel<ResourceTypeDetails>>? _resources;
    private readonly List<CommandViewModel> _highlightedCommands = [];
    private readonly List<MenuButtonItem> _resourceMenuItems = [];
    private readonly List<MenuButtonItem> _optionsMenuItems = [];
    private AspirePageContentLayout? _contentLayout;
    private ResourcesLayoutViewModel? _subscribedLayoutViewModel;
    private Task? _watchTask;
    private bool _showHiddenResources;
    private bool _redirected;
    private bool _disposed;

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required ISessionStorage SessionStorage { get; init; }

    [Inject]
    public required IStringLocalizer<TerminalStrings> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.ConsoleLogs> ConsoleLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> ResourcesLoc { get; init; }

    [Inject]
    public required ILogger<Terminals> Logger { get; init; }

    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    [Inject]
    public required ComponentTelemetryContextProvider TelemetryContextProvider { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; init; }

    [CascadingParameter]
    internal ResourcesLayoutViewModel? LayoutViewModel { get; set; }

    [Parameter]
    public string? ResourceName { get; set; }

    public string BasePath => DashboardUrls.TerminalsBasePath;
    public string SessionStorageKey => BrowserStorageKeys.TerminalsPageState;
    public TerminalsViewModel PageViewModel { get; set; } = new();
    public ComponentTelemetryContext TelemetryContext { get; } = new(ComponentType.Page, TelemetryComponentIds.Terminals);

    protected override async Task OnInitializedAsync()
    {
        TelemetryContextProvider.Initialize(TelemetryContext);
        if (!DashboardClient.IsEnabled || DashboardClient.IsReadOnly)
        {
            RedirectToResources();
            return;
        }

        var cancellationToken = _cts.Token;
        try
        {
            var hidden = await SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowHiddenResources).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _showHiddenResources = hidden.Success && hidden.Value;
            // Connection readiness precedes persistence of the initial resource snapshot.
            await DashboardClient.WhenResourcesReady.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var (snapshot, updates) = await DataSource.ResourceRepository.SubscribeResourcesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var resource in snapshot)
            {
                _resourceByName[resource.Name] = resource;
            }
            UpdateResources();
            _watchTask = WatchResourcesAsync(updates, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        // Blazor still calls OnParametersSetAsync after OnInitializedAsync swallows cancellation from disposal.
        // DisposeAsync already unsubscribed, so subscribing now would leave the disposed page attached to the layout.
        if (_disposed)
        {
            return;
        }

        if (!ReferenceEquals(_subscribedLayoutViewModel, LayoutViewModel))
        {
            _subscribedLayoutViewModel?.ResourcesChanged -= OnLayoutResourcesChanged;
            _subscribedLayoutViewModel = LayoutViewModel;
            _subscribedLayoutViewModel?.ResourcesChanged += OnLayoutResourcesChanged;
        }

        if (_redirected || _resources is null)
        {
            return;
        }

        if (LayoutViewModel is not null)
        {
            var location = ResourceNavigation.ParseLocation(NavigationManager.ToBaseRelativePath(NavigationManager.Uri));
            // The outgoing page can receive cascading parameters while the layout already shows the next route.
            // Don't canonicalize its stale resource back into the URL during navigation or browser history changes.
            if (location.Tab != ResourceTab.Terminal ||
                !string.Equals(location.RouteResourceName, ResourceName, StringComparisons.ResourceName))
            {
                return;
            }
        }

        if (!IsRouteKept && !_resourceByName.Values.Any(ResourceSelectHelpers.HasUsableTerminal))
        {
            RedirectToResources();
            return;
        }

        // The modern resource list owns selection; a saved terminal must not override its URL.
        if (LayoutViewModel is not null)
        {
            await UpdateViewModelFromQueryAsync(PageViewModel);
        }
        else if (await this.InitializeViewModelAsync())
        {
            return;
        }
        UpdateMenus();
    }

    private async Task WatchResourcesAsync(IAsyncEnumerable<IReadOnlyList<ResourceViewModelChange>> updates, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var changes in updates.WithCancellation(cancellationToken))
            {
                await InvokeAsync(async () =>
                {
                    if (cancellationToken.IsCancellationRequested || _redirected)
                    {
                        return;
                    }

                    var previousSelection = PageViewModel.SelectedResource?.Id?.InstanceId;
                    foreach (var (changeType, resource) in changes)
                    {
                        if (changeType == ResourceViewModelChangeType.Delete)
                        {
                            _resourceByName.TryRemove(resource.Name, out _);
                        }
                        else
                        {
                            _resourceByName[resource.Name] = resource;
                        }
                    }
                    UpdateResources();
                    if (!IsRouteKept && !_resourceByName.Values.Any(ResourceSelectHelpers.HasUsableTerminal))
                    {
                        RedirectToResources();
                        return;
                    }

                    if (LayoutViewModel is not null)
                    {
                        // The route owns the selection in the resource list. Resolve it again, so a routed resource
                        // that arrives or gains a terminal shows it, and a removed one is reported, without changing
                        // the URL.
                        PageViewModel.SelectedResource = FindRoutedResource(ResourceName, previousSelection);
                        UpdateMenus();
                        StateHasChanged();
                        return;
                    }

                    PageViewModel.SelectedResource = FindResource(previousSelection);
                    UpdateMenus();
                    if (!string.Equals(previousSelection, PageViewModel.SelectedResource?.Id?.InstanceId, StringComparisons.ResourceName))
                    {
                        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
                    }
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to watch terminal resources.");
            await DispatchExceptionAsync(ex);
        }
    }

    private void UpdateResources()
    {
        var terminals = _resourceByName.Values.Where(ResourceSelectHelpers.HasUsableTerminal)
            .ToDictionary(r => r.Name, StringComparers.ResourceName);
        _resources = ResourceSelectHelpers.CreateOptions(terminals, ConsoleLoc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsUnknownState)],
            showHiddenResources: LayoutViewModel is not null || _showHiddenResources)
            .Insert(0, new() { Id = null, Name = ControlsLoc[nameof(ControlsStrings.LabelNone)] });
    }

    private SelectViewModel<ResourceTypeDetails>? FindResource(string? name)
    {
        if (_resources is null)
        {
            return null;
        }

        return _resources.GetResource(Logger, name, canSelectGrouping: false, fallbackViewModel: _resources[0]);
    }

    /// <summary>
    /// Resolves the resource named by the route when the resource list owns the selection.
    /// </summary>
    private SelectViewModel<ResourceTypeDetails>? FindRoutedResource(string? name, string? previousInstanceId)
    {
        if (_resources is null || name is null || LayoutViewModel is null)
        {
            return FindResource(name);
        }

        // Resolve the name the way the resource list does, against every resource: the exact name first, then a
        // display name that only one resource has. Terminal options only contain resources with a terminal, so
        // resolving against them could pick another resource that shares the name, like "shell-terminal" with the
        // display name "shell" when the selected "shell" has no terminal. Report that the selected resource has no
        // terminal instead.
        if (ResourceViewModel.TryGetResourceByName(name, _resourceByName, out var resource))
        {
            return ResourceSelectHelpers.HasUsableTerminal(resource) ? FindResource(resource.Name) : _resources[0];
        }

        // A display name route like "shell" resolves to a single instance. When a second instance with the same
        // display name arrives, the name becomes ambiguous. Keep showing the instance that the route already resolved
        // to while it still has that display name and a terminal.
        return previousInstanceId is not null &&
            _resourceByName.TryGetValue(previousInstanceId, out var previous) &&
            ResourceSelectHelpers.HasUsableTerminal(previous) &&
            string.Equals(previous.DisplayName, name, StringComparisons.ResourceName)
            ? FindResource(previousInstanceId)
            : _resources[0];
    }

    public async Task UpdateViewModelFromQueryAsync(TerminalsViewModel viewModel)
    {
        var location = NavigationManager.Uri;
        viewModel.SelectedResource = FindRoutedResource(ResourceName, viewModel.SelectedResource?.Id?.InstanceId);
        await SessionStorage.SetAsync(SessionStorageKey, ConvertViewModelToSerializable());
        // Persisting state yields, so resource updates and navigation can run meanwhile. Build the URL from the
        // selection afterwards: a routed resource that arrived during the wait must not be replaced with the URL of
        // the earlier, unresolved selection. Never canonicalize an earlier route over a newer selection either.
        var url = GetUrlFromSerializableViewModel(ConvertViewModelToSerializable());
        // Selecting a resource without a terminal in the resource list keeps this page open, which then explains
        // that the resource has no terminal. Keep that selection in the URL.
        if (string.Equals(location, NavigationManager.Uri, StringComparison.Ordinal) &&
            !IsRouteResourceWithoutTerminal() &&
            NavigationManager.ToBaseRelativePath(location) != url.TrimStart('/'))
        {
            NavigationManager.NavigateTo(url, new NavigationOptions { ReplaceHistoryEntry = true });
        }
    }

    private bool IsRouteResourceWithoutTerminal() =>
        LayoutViewModel is not null && ResourceName is not null && GetSelectedResource() is null;

    /// <summary>
    /// Gets a value indicating whether the URL keeps a resource selected in the resource list. The page then stays
    /// open and explains why it's empty, even when no resource has a terminal.
    /// </summary>
    private bool IsRouteKept => LayoutViewModel is not null && ResourceName is not null;

    private string GetEmptyMessage()
    {
        if (!IsRouteResourceWithoutTerminal())
        {
            return Loc[nameof(TerminalStrings.TerminalsSelectAResource)];
        }

        // The resource list keeps a name that matches nothing so the page can report it, like other resource pages.
        return LayoutViewModel is { IsSelectedResourceNotFound: true }
            ? string.Format(CultureInfo.CurrentCulture, ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourceOverviewNotFound)], ResourceName)
            : Loc[nameof(TerminalStrings.TerminalsResourceHasNoTerminal)];
    }

    // The layout can resolve the selected name after this page renders, for example when a telemetry source arrives.
    private void OnLayoutResourcesChanged()
    {
        if (IsRouteResourceWithoutTerminal())
        {
            StateHasChanged();
        }
    }

    public string GetUrlFromSerializableViewModel(TerminalsPageState serializable)
    {
        var resourceName = GetResourceName(FindResource(serializable.SelectedResource));
        var url = DashboardUrls.TerminalsUrl(resourceName);
        return LayoutViewModel is not null && resourceName is not null
            ? ResourceViewStateHelpers.WithCurrentResourceViewState(NavigationManager, url)
            : url;
    }

    public TerminalsPageState ConvertViewModelToSerializable()
        => new(GetResourceName(PageViewModel.SelectedResource));

    private string? GetResourceName(SelectViewModel<ResourceTypeDetails>? selectedResource)
        => selectedResource?.Id?.InstanceId is { } name && _resourceByName.TryGetValue(name, out var resource)
            ? ResourceViewModel.GetResourceName(resource, _resourceByName)
            : null;

    private ResourceViewModel? GetSelectedResource()
        => PageViewModel.SelectedResource?.Id?.InstanceId is { } name
            ? _resourceByName.GetValueOrDefault(name)
            : null;

    private async Task HandleSelectedResourceChangedAsync()
    {
        UpdateMenus();
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
    }

    private void UpdateMenus()
    {
        _highlightedCommands.Clear();
        _resourceMenuItems.Clear();
        _optionsMenuItems.Clear();
        CommonMenuItems.AddToggleHiddenResourcesMenuItem(_optionsMenuItems, ControlsLoc, _showHiddenResources,
            _resourceByName.Values.Where(ResourceSelectHelpers.HasUsableTerminal), SessionStorage,
            EventCallback.Factory.Create<bool>(this, async showHidden =>
            {
                _showHiddenResources = showHidden;
                var previousSelection = PageViewModel.SelectedResource?.Id?.InstanceId;
                UpdateResources();
                PageViewModel.SelectedResource = FindResource(previousSelection);
                UpdateMenus();
                await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
            }));

        if (GetSelectedResource() is { } resource)
        {
            if (ViewportInformation.IsDesktop)
            {
                _highlightedCommands.AddRange(resource.Commands.Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden)
                    .Take(DashboardUIHelpers.MaxHighlightedCommands));
            }
            ResourceMenuBuilder.AddMenuItems(_resourceMenuItems, resource, _resourceByName,
                EventCallback.Factory.Create(this, () => NavigationManager.NavigateTo(DashboardUrls.ResourceOverviewUrl(resource.Name))),
                EventCallback.Factory.Create<CommandViewModel>(this, ExecuteResourceCommandAsync),
                (r, command) => DashboardCommandExecutor.IsExecuting(r.Name, command.Name),
                showViewDetails: true, showTerminalItem: false, showConsoleLogsItem: true, showUrls: true);
            ResourceMenuBuilder.AddViewJsonMenuItem(_resourceMenuItems, resource, _resourceByName);
        }
    }

    private Task ExecuteResourceCommandAsync(CommandViewModel command)
    {
        if (GetSelectedResource() is not { } resource)
        {
            Logger.LogWarning("No terminal resource selected for command execution.");
            return Task.CompletedTask;
        }

        return DashboardCommandExecutor.ExecuteAsync(resource, command, r => ResourceViewModel.GetResourceName(r, _resourceByName));
    }

    private void RedirectToResources()
    {
        _redirected = true;
        NavigationManager.NavigateTo(DashboardUrls.ResourcesUrl(), new NavigationOptions { ReplaceHistoryEntry = true });
    }

    public void UpdateTelemetryProperties()
    {
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _subscribedLayoutViewModel?.ResourcesChanged -= OnLayoutResourcesChanged;
        await _cts.CancelAsync();
        if (_watchTask is not null)
        {
            await _watchTask;
        }
        _cts.Dispose();
        TelemetryContext.Dispose();
    }

    public sealed class TerminalsViewModel
    {
        public SelectViewModel<ResourceTypeDetails>? SelectedResource { get; set; }
    }

    public sealed record TerminalsPageState(string? SelectedResource);
}
