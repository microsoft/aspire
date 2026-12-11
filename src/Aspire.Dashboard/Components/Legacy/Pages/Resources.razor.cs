// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using Aspire.Dashboard.Components.Controls.Grid;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Utils;
using Aspire.Hosting.Utils;
using Humanizer;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Legacy.Pages;

public partial class Resources : ComponentBase, IComponentWithTelemetry, IAsyncDisposable, IPageWithSessionAndUrlState<Resources.ResourcesViewModel, Resources.ResourcesPageState>
{
    private const string ScrollContainerId = "resourcesScrollContainer";
    private const string GraphContainerId = "resourcesGraphContainer";
    private const string TypeColumn = nameof(TypeColumn);
    private const string NameColumn = nameof(NameColumn);
    private const string StateColumn = nameof(StateColumn);
    private const string StartTimeColumn = nameof(StartTimeColumn);
    private const string SourceColumn = nameof(SourceColumn);
    private const string UrlsColumn = nameof(UrlsColumn);
    private const string ValueColumn = nameof(ValueColumn);
    private const string ActionsColumn = nameof(ActionsColumn);
    private const string ResourceContextMenuHeaderId = "resource-context-menu-header";

    private Subscription? _logsSubscription;
    private IList<GridColumn>? _gridColumns;
    private EventCallback _onToggleCollapseAllCallback;
    private EventCallback _onToggleResourceTypeCallback;
    private bool _hideResourceGraph;
    private bool _isDisposing;
    private Dictionary<ResourceKey, int>? _resourceUnviewedErrorCounts;

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }
    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    public ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;
    [Inject]
    public required NavigationManager NavigationManager { get; init; }
    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }
    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }
    [Inject]
    public required IJSRuntime JS { get; init; }
    [Inject]
    public required ISessionStorage SessionStorage { get; init; }
    [Inject]
    public required ILocalStorage LocalStorage { get; init; }
    [Inject]
    public required IOptionsMonitor<DashboardOptions> DashboardOptions { get; init; }
    [Inject]
    public required ComponentTelemetryContextProvider TelemetryContextProvider { get; init; }
    [Inject]
    public required ILogger<Resources> Logger { get; init; }
    [Inject]
    public required DashboardDialogService DialogService { get; init; }
    [Inject]
    public required IconResolver IconResolver { get; init; }
    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }
    [Inject]
    public required ResourceDisplayStore DisplayStore { get; init; }

    public string BasePath => DashboardUrls.ResourcesBasePath;
    public string SessionStorageKey => BrowserStorageKeys.ResourcesPageState;
    public ResourcesViewModel PageViewModel { get; set; } = null!;

    [Parameter]
    [SupplyParameterFromQuery(Name = "view")]
    public string? ViewKindName { get; set; }

    [Parameter]
    [SupplyParameterFromQuery(Name = "showHiddenResources")]
    public bool ShowHiddenResources { get; set; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    [Parameter]
    [SupplyParameterFromQuery]
    public string? HiddenTypes { get; set; }

    [Parameter]
    [SupplyParameterFromQuery]
    public string? HiddenStates { get; set; }

    [Parameter]
    [SupplyParameterFromQuery]
    public string? HiddenHealthStates { get; set; }

    [Parameter]
    [SupplyParameterFromQuery]
    public string? HiddenSlices { get; set; }

    [Parameter]
    [SupplyParameterFromQuery(Name = "resource")]
    public string? ResourceName { get; set; }

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    private readonly TaskCompletionSource _loadingTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isFilterPopupVisible;
    private Task? _resourceSubscriptionTask;
    private string? _elementIdBeforeDetailsViewOpened;
    private string? _pendingFocusElementId;
    private AspireFluentDataGrid<ResourceGridViewModel> _dataGrid = null!;
    private GridColumnManager _manager = null!;
    private int _maxHighlightedCount;
    private readonly List<MenuButtonItem> _resourcesMenuItems = new();
    private DotNetObjectReference<ResourcesInterop>? _resourcesInteropReference;
    private IJSObjectReference? _jsModule;
    private bool _graphInitializing;
    private bool _graphInitialized;
    private AspirePageContentLayout? _contentLayout;
    private TotalItemsFooter _totalItemsFooter = default!;
    private int _totalItemsCount;

    private AspireMenu? _contextMenu;
    private bool _contextMenuOpen;
    private readonly List<MenuButtonItem> _contextMenuItems = new();
    private string? _contextMenuFocusElementId;

    private bool _showResourceTypeColumn;
    private SliceInformationViewModel? _sliceFilterInformation;
    private string? _sliceFilterApplicationName;

    private bool Filter(ResourceViewModel resource) =>
        PageViewModel.Filter(
            resource,
            includeExcludedFromSelection: string.Equals(
                resource.Name,
                PageViewModel.SelectedResource?.Name,
                StringComparisons.ResourceName));

    private async Task OnAllFilterVisibilityCheckedChangedAsync()
    {
        await VisibleResourcesChangedAsync();
        UpdateMenuButtons();
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
    }

    private async Task OnResourceFilterVisibilityChangedAsync(string resourceType, bool isVisible)
    {
        await VisibleResourcesChangedAsync();
        UpdateMenuButtons();
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
    }

    private async Task HandleSearchFilterChangedAsync()
    {
        await VisibleResourcesChangedAsync();
    }

    private async Task VisibleResourcesChangedAsync()
    {
        await UpdateResourceGraphResourcesAsync();

        // Only clear the selected resource if it no longer passes the current filter.
        // This preserves the selection when a filter is removed (result set expands) and
        // the selected resource is still visible.
        if (PageViewModel.SelectedResource is null || !Filter(PageViewModel.SelectedResource))
        {
            await ClearSelectedResourceAsync();
        }

        await _dataGrid.SafeRefreshDataAsync();
    }

    // Internal for tests
    internal bool NoFiltersSet => AreAllTypesVisible && AreAllStatesVisible && AreAllHealthStatesVisible && AreAllSlicesVisible;
    internal bool AreAllTypesVisible => PageViewModel.ResourceTypesToVisibility.Values.All(value => value);
    internal bool AreAllStatesVisible => PageViewModel.ResourceStatesToVisibility.Values.All(value => value);
    internal bool AreAllHealthStatesVisible => PageViewModel.ResourceHealthStatusesToVisibility.Values.All(value => value);
    internal bool AreAllSlicesVisible => PageViewModel.ResourceSlicesToVisibility.Values.All(value => value);

    private readonly EnumerableGridSort<ResourceGridViewModel> _nameSort = EnumerableGridSort<ResourceGridViewModel>.ByAscending(item => item.Resource, ResourceViewModelNameComparer.Instance);
    private readonly EnumerableGridSort<ResourceGridViewModel> _stateSort = EnumerableGridSort<ResourceGridViewModel>.ByAscending(item => item.Resource.State).ThenAscending(item => item.Resource, ResourceViewModelNameComparer.Instance);
    private readonly EnumerableGridSort<ResourceGridViewModel> _startTimeSort = EnumerableGridSort<ResourceGridViewModel>.ByDescending(item => item.Resource.StartTimeStamp).ThenAscending(item => item.Resource, ResourceViewModelNameComparer.Instance);
    private readonly EnumerableGridSort<ResourceGridViewModel> _typeSort = EnumerableGridSort<ResourceGridViewModel>.ByAscending(item => item.Resource.ResourceTypeDisplayName).ThenAscending(item => item.Resource, ResourceViewModelNameComparer.Instance);

    protected override async Task OnInitializedAsync()
    {
        if (!DashboardClient.IsEnabled)
        {
            // Should never reach here.
            throw new InvalidOperationException("Unable to display the resources page because the dashboard client is not enabled.");
        }

        TelemetryContextProvider.Initialize(TelemetryContext);

        _gridColumns = [
            new GridColumn(Name: NameColumn, DesktopWidth: "1.5fr", MobileWidth: "1.5fr"),
            new GridColumn(Name: StateColumn, DesktopWidth: "1.25fr", MobileWidth: "1.25fr"),
            new GridColumn(Name: StartTimeColumn, DesktopWidth: "1fr", IsVisible: () => PageViewModel.SelectedViewKind != ResourceViewKind.Parameters),
            new GridColumn(Name: TypeColumn, DesktopWidth: "1fr", IsVisible: () => _showResourceTypeColumn),
            new GridColumn(Name: SourceColumn, DesktopWidth: "2.25fr"),
            new GridColumn(Name: ValueColumn, DesktopWidth: "3.25fr", MobileWidth: "1.5fr", IsVisible: () => PageViewModel.SelectedViewKind == ResourceViewKind.Parameters),
            new GridColumn(Name: UrlsColumn, DesktopWidth: "2.25fr", MobileWidth: "2fr", IsVisible: () => PageViewModel.SelectedViewKind != ResourceViewKind.Parameters),
            new GridColumn(Name: ActionsColumn, DesktopWidth: "auto", MobileWidth: "1fr")
        ];

        _onToggleCollapseAllCallback = EventCallback.Factory.Create(this, OnToggleCollapseAll);
        _onToggleResourceTypeCallback = EventCallback.Factory.Create(this, OnToggleResourceType);

        _hideResourceGraph = DashboardOptions.CurrentValue.UI.DisableResourceGraph ?? false;

        PageViewModel = new ResourcesViewModel
        {
            SelectedViewKind = ResourceViewKind.Table
        };

        _resourceUnviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();

        var showResourceTypeColumn = await SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowResourceTypes);
        if (showResourceTypeColumn.Success)
        {
            _showResourceTypeColumn = showResourceTypeColumn.Value;
        }

        var showHiddenResources = await SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowHiddenResources);
        if (showHiddenResources.Success)
        {
            PageViewModel.ShowHiddenResources = showHiddenResources.Value;
        }
        UpdateMenuButtons();

        // The initial resource snapshot can arrive after the dashboard connects. Wait for it before reading launch
        // groups because the AppHost finalizes that metadata while it prepares its initial resource model.
        await DashboardClient.WhenConnected;
        await DashboardClient.WhenResourcesReady;
        ReconcileSliceFilters();
        await DisplayStore.EnsureLoadedAsync();

        await SubscribeResourcesAsync();

        _logsSubscription = TelemetryRepository.OnNewLogs(null, SubscriptionType.Other, async () =>
        {
            var newResourceUnviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();

            // Only update UI if the error counts have changed.
            if (ResourceErrorCountsChanged(newResourceUnviewedErrorCounts))
            {
                _resourceUnviewedErrorCounts = newResourceUnviewedErrorCounts;
                await InvokeAsync(_dataGrid.SafeRefreshDataAsync);
            }
        });

        async Task SubscribeResourcesAsync()
        {
            var (snapshot, subscription) = await DashboardClient.SubscribeResourcesAsync(_cts.Token);

            // Apply snapshot.
            foreach (var resource in snapshot)
            {
                var added = UpdateFromResource(resource);
                Debug.Assert(added, "Should not receive duplicate resources in initial snapshot data.");
            }

            UpdateMaxHighlightedCount();
            _loadingTcs.SetResult();
            await _dataGrid.SafeRefreshDataAsync();

            // Listen for updates and apply.
            _resourceSubscriptionTask = Task.Run(async () =>
            {
                await foreach (var changes in subscription.WithCancellation(_cts.Token).ConfigureAwait(false))
                {
                    var selectedResourceHasChanged = false;

                    foreach (var (changeType, resource) in changes)
                    {
                        if (changeType == ResourceViewModelChangeType.Upsert)
                        {
                            UpdateFromResource(
                                resource,
                                // The new type/state/health status should be visible if it's either
                                // 1) new, or
                                // 2) previously visible
                                t => !PageViewModel.ResourceTypesToVisibility.TryGetValue(t, out var value) || value,
                                s => !PageViewModel.ResourceStatesToVisibility.TryGetValue(s, out var value) || value,
                                s => !PageViewModel.ResourceHealthStatusesToVisibility.TryGetValue(s, out var value) || value);

                            if (string.Equals(PageViewModel.SelectedResource?.Name, resource.Name, StringComparisons.ResourceName))
                            {
                                PageViewModel.SelectedResource = resource;
                                selectedResourceHasChanged = true;
                            }
                        }
                        else if (changeType == ResourceViewModelChangeType.Delete)
                        {
                            var removed = _resourceByName.TryRemove(resource.Name, out _);
                            Debug.Assert(removed, "Cannot remove unknown resource.");
                        }
                    }

                    UpdateMaxHighlightedCount();
                    await InvokeAsync(async () =>
                    {
                        if (ReconcileSliceFilters())
                        {
                            await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
                        }

                        await UpdateResourceGraphResourcesAsync();
                        await _dataGrid.SafeRefreshDataAsync();
                        if (selectedResourceHasChanged)
                        {
                            // Notify page that the selected resource parameter has changed.
                            // This is required so the resource open in the details view is refreshed.
                            StateHasChanged();
                        }
                    });
                }
            });
        }
    }

    private bool UpdateFromResource(ResourceViewModel resource)
    {
        var preselectedHiddenResourceTypes = HiddenTypes?.Split(' ').Select(StringUtils.Unescape).ToHashSet();
        var preselectedHiddenResourceStates = HiddenStates?.Split(' ').Select(StringUtils.Unescape).ToHashSet();
        var preselectedHiddenResourceHealthStates = HiddenHealthStates?.Split(' ').Select(StringUtils.Unescape).ToHashSet();

        return UpdateFromResource(
            resource,
            type => preselectedHiddenResourceTypes is null || !preselectedHiddenResourceTypes.Contains(type),
            state => preselectedHiddenResourceStates is null || !preselectedHiddenResourceStates.Contains(state),
            healthStatus => preselectedHiddenResourceHealthStates is null || !preselectedHiddenResourceHealthStates.Contains(healthStatus));
    }

    private bool UpdateFromResource(ResourceViewModel resource, Func<string, bool> resourceTypeVisible, Func<string, bool> stateVisible, Func<string, bool> healthStatusVisible)
    {
        // This is ok from threadsafty perspective because we are the only thread that's modifying resources.
        bool added;
        if (_resourceByName.TryGetValue(resource.Name, out _))
        {
            added = false;
            _resourceByName[resource.Name] = resource;
        }
        else
        {
            added = _resourceByName.TryAdd(resource.Name, resource);
        }

        // Don't add Parameter to resource type filters. Parameters have their own dedicated view
        // and are excluded from the Table and Graph views regardless of the type filter.
        if (!resource.IsParameter)
        {
            PageViewModel.ResourceTypesToVisibility.AddOrUpdate(resource.ResourceType, resourceTypeVisible(resource.ResourceType), (_, _) => resourceTypeVisible(resource.ResourceType));
        }
        PageViewModel.ResourceStatesToVisibility.AddOrUpdate(resource.State ?? string.Empty, stateVisible(resource.State ?? string.Empty), (_, _) => stateVisible(resource.State ?? string.Empty));
        PageViewModel.ResourceHealthStatusesToVisibility.AddOrUpdate(resource.HealthStatus?.Humanize() ?? string.Empty, healthStatusVisible(resource.HealthStatus?.Humanize() ?? string.Empty), (_, _) => healthStatusVisible(resource.HealthStatus?.Humanize() ?? string.Empty));

        UpdateMenuButtons();

        return added;
    }

    private bool ReconcileSliceFilters()
    {
        var information = DashboardClient.Slices;
        var applicationName = DashboardClient.ApplicationName;
        if (ReferenceEquals(information, _sliceFilterInformation) &&
            string.Equals(applicationName, _sliceFilterApplicationName, StringComparison.Ordinal))
        {
            return false;
        }

        IReadOnlyList<string> hiddenGroups = string.Equals(applicationName, _sliceFilterApplicationName, StringComparison.Ordinal)
            ? PageViewModel.ResourceSlicesToVisibility.Where(pair => !pair.Value).Select(pair => pair.Key).ToList()
            : [];

        SliceInformationViewModel.ReconcileVisibility(information, PageViewModel.ResourceSlicesToVisibility, hiddenGroups);
        _sliceFilterInformation = information;
        _sliceFilterApplicationName = applicationName;
        return true;
    }

    private void ApplySliceFiltersFromQuery() =>
        SliceInformationViewModel.SetHiddenGroups(
            PageViewModel.ResourceSlicesToVisibility,
            HiddenSlices?.Split(' ').Select(StringUtils.Unescape) ?? []);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_isDisposing)
        {
            return;
        }

        try
        {
            if (firstRender)
            {
                var initialFocusElementId = PageViewModel.SelectedViewKind == ResourceViewKind.Graph ? GraphContainerId : ScrollContainerId;
                await JS.InvokeVoidAsync("focusElement", initialFocusElementId, true);
            }

            if (_pendingFocusElementId is { } pendingFocusElementId)
            {
                _pendingFocusElementId = null;
                await JS.InvokeVoidAsync("focusElement", pendingFocusElementId);
            }

            if (PageViewModel.SelectedViewKind == ResourceViewKind.Graph && !_graphInitialized && !_graphInitializing)
            {
                // Prevent reentrant renders from initializing the graph again while import is pending.
                _graphInitializing = true;
                try
                {
                    _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-resourcegraph.js"]}");

                    _resourcesInteropReference = DotNetObjectReference.Create(new ResourcesInterop(this));

                    // Static icons used by the graph that aren't tied to a specific resource. Converted to raw
                    // SVG path data here (the same way resource/state icons are) so the JS can render them.
                    var graphIcons = new GraphIconsDto(
                        new GraphMenuIconDto(
                            Path: ResourceGraphMapper.GetIconPathData(new Icons.Regular.Size16.Settings()),
                            LabelFormat: Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphResourceActionsButton)].Value,
                            TagLabelFormat: Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphTagActionsButton)].Value),
                        new GraphHiddenIconDto(
                            Path: ResourceGraphMapper.GetIconPathData(new Icons.Regular.Size16.EyeOff()),
                            Tooltip: ColumnsLoc[nameof(Columns.HiddenResourceIconTooltip)].Value),
                        // The Aspire Outage game is only offered by the new dashboard's overview graph.
                        Game: null);

                    await _jsModule.InvokeVoidAsync("initializeResourcesGraph", _resourcesInteropReference, graphIcons, false);
                    _graphInitialized = true;
                    await UpdateResourceGraphResourcesAsync();
                    await UpdateResourceGraphSelectedAsync();
                }
                finally
                {
                    _graphInitializing = false;
                }
            }
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Resources page rendering stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Resources page rendering stopped because the page was disposed.");
        }
    }

    private async Task UpdateResourceGraphResourcesAsync()
    {
        if (PageViewModel.SelectedViewKind != ResourceViewKind.Graph)
        {
            return;
        }

        await InvokeResourceGraphAsync("updateResourcesGraph", GetResourceGraphResources());
    }

    private async Task InvokeResourceGraphAsync(string identifier, params object?[] args)
    {
        if (!_graphInitialized || _jsModule is null)
        {
            return;
        }

        try
        {
            await _jsModule.InvokeVoidAsync(identifier, args);
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Resource graph call '{Identifier}' stopped because the circuit disconnected.", identifier);
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Resource graph call '{Identifier}' stopped because the page was disposed.", identifier);
        }
    }

    private List<ResourceDto> GetResourceGraphResources()
    {
        var activeResources = ResourceGraphMapper.OrderResources(_resourceByName.Values.Where(Filter));
        var slices = DashboardClient.Slices;
        return activeResources.Select(r => ResourceGraphMapper.MapResource(r, activeResources, _resourceByName, ColumnsLoc, PageViewModel.ShowHiddenResources, IconResolver, r.AppHostTags, slices)).ToList();
    }

    private Task ExportResourceGraphAsync()
    {
        return TextVisualizerDialog.OpenDialogAsync(new OpenTextVisualizerDialogOptions
        {
            DialogService = DialogService,
            ValueDescription = Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphExportMermaidButton)],
            MarkdownDescription = Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphExportMermaidDescription)],
            // Map the current model even while the graph's asynchronous initialization is pending.
            Value = ResourceGraphMermaidExporter.Export(GetResourceGraphResources()),
            DownloadFileName = "resources.mmd",
            FixedFormat = DashboardUIHelpers.PlaintextFormat
        });
    }

    private class ResourcesInterop(Resources resources)
    {
        [JSInvokable]
        public Task<bool> TagGroupContextMenu(string tagName, int clientX, int clientY) =>
            resources.ShowTagGroupContextMenuAsync(tagName, clientX, clientY);

        [JSInvokable]
        public async Task SelectResource(string id)
        {
            if (resources._resourceByName.TryGetValue(id, out var resource))
            {
                await resources.InvokeAsync(async () =>
                {
                    await resources.ShowResourceDetailsAsync(resource, null!);
                    resources.StateHasChanged();
                });
            }
        }

        [JSInvokable]
        public async Task ResourceContextMenu(string id, int clientX, int clientY, string? focusElementId)
        {
            if (resources._resourceByName.TryGetValue(id, out var resource))
            {
                await resources.InvokeAsync(async () =>
                {
                    await resources.ShowContextMenuAsync(resource, clientX, clientY, focusElementId);
                });
            }
        }
    }

    internal IEnumerable<ResourceViewModel> GetFilteredResources()
    {
        return _resourceByName
            .Values
            .Where(Filter);
    }

    internal ValueTask<GridItemsProviderResult<ResourceGridViewModel>> GetData(GridItemsProviderRequest<ResourceGridViewModel> request)
    {
        // Get filtered and ordered resources.
        var filteredResources = GetFilteredResources()
            .Select(r => new ResourceGridViewModel { Resource = r });
        filteredResources = request.SortColumns.Count == 0
            ? filteredResources
                .OrderBy(p => p.Resource.ResourceType)
                .ThenBy(p => p.Resource, ResourceViewModelNameComparer.Instance)
            : EnumerableGridItemsProvider.ApplySorting(filteredResources, request);

        // Rearrange resources based on parent information.
        // This must happen after resources are ordered so nested resources are in the right order.
        // Collapsed resources are filtered out of results.
        var orderedResources = ResourceGridViewModel.OrderNestedResources(filteredResources.ToList(), r => DisplayStore.IsResourceCollapsed(r.PersistentKey))
            .Where(r => !r.IsHidden)
            .ToList();

        // Paging visible resources.
        var result = EnumerableGridItemsProvider.GetPage(orderedResources,
            request with { Count = request.Count ?? DashboardUIHelpers.DefaultDataGridResultCount });

        _totalItemsCount = orderedResources.Count;
        _totalItemsFooter.UpdateDisplayedCount(result.Items.Count);

        return ValueTask.FromResult(result);
    }

    private Task OnDataGridSortChangedAsync(DataGridSortEventArgs<ResourceGridViewModel> _)
        => _dataGrid.SafeRefreshDataAsync();

    private void UpdateMenuButtons()
    {
        _resourcesMenuItems.Clear();

        if (HasAnyChildResources())
        {
            if (HasCollapsedResources())
            {
                _resourcesMenuItems.Add(new MenuButtonItem
                {
                    IsDisabled = false,
                    OnClick = _onToggleCollapseAllCallback.InvokeAsync,
                    Text = Loc[nameof(Dashboard.Resources.Resources.ResourceExpandAllChildren)],
                    Icon = new Icons.Regular.Size16.Eye()
                });
            }
            else
            {
                _resourcesMenuItems.Add(new MenuButtonItem
                {
                    IsDisabled = false,
                    OnClick = _onToggleCollapseAllCallback.InvokeAsync,
                    Text = Loc[nameof(Dashboard.Resources.Resources.ResourceCollapseAllChildren)],
                    Icon = new Icons.Regular.Size16.EyeOff()
                });
            }
        }

        if (_showResourceTypeColumn)
        {
             _resourcesMenuItems.Add(new MenuButtonItem
            {
                IsDisabled = false,
                OnClick = _onToggleResourceTypeCallback.InvokeAsync,
                Text = Loc[nameof(Dashboard.Resources.Resources.ResourcesHideTypes)],
                Icon = new Icons.Regular.Size16.EyeOff()
            });
        }
        else
        {
            _resourcesMenuItems.Add(new MenuButtonItem
            {
                IsDisabled = false,
                OnClick = _onToggleResourceTypeCallback.InvokeAsync,
                Text = Loc[nameof(Dashboard.Resources.Resources.ResourcesShowTypes)],
                Icon = new Icons.Regular.Size16.Eye()
            });
        }

        CommonMenuItems.AddToggleHiddenResourcesMenuItem(
            _resourcesMenuItems,
            ControlsStringsLoc,
            PageViewModel.ShowHiddenResources,
            _resourceByName.Values,
            SessionStorage,
            EventCallback.Factory.Create<bool>(
                this,
                async value =>
                {
                    PageViewModel.ShowHiddenResources = value;
                    UpdateMenuButtons();

                    await VisibleResourcesChangedAsync();
                }),
            SliceInformationViewModel.IsExcludedFromSelection);
    }

    private bool HasCollapsedResources()
    {
        return _resourceByName.Values.Any(r => Filter(r) && DisplayStore.IsResourceCollapsed(r.PersistentKey));
    }

    private void UpdateMaxHighlightedCount()
    {
        var maxHighlightedCount = 0;
        foreach (var resource in GetFilteredResources())
        {
            var resourceHighlightedCount = 0;
            foreach (var command in resource.Commands)
            {
                if (command.IsHighlighted && command.State != CommandViewModelState.Hidden)
                {
                    resourceHighlightedCount++;
                }
            }
            maxHighlightedCount = Math.Max(maxHighlightedCount, resourceHighlightedCount);
        }

        // Don't attempt to display more than 2 highlighted commands. Many commands will take up too much space.
        // Extra highlighted commands are still available in the menu.
        _maxHighlightedCount = Math.Min(maxHighlightedCount, DashboardUIHelpers.MaxHighlightedCommands);
    }

    protected override async Task OnParametersSetAsync()
    {
        if (await this.InitializeViewModelAsync())
        {
            return;
        }

        UpdateMaxHighlightedCount();

        // Wait until the initial data is loaded. This is required so there isn't a race between data loading and using resources here.
        await _loadingTcs.Task;

        // If filters were saved in page state, resource filters now need to be recomputed since the URL has changed.
        foreach (var resourceViewModel in _resourceByName)
        {
            UpdateFromResource(resourceViewModel.Value);
        }

        if (ResourceName is not null)
        {
            if (_resourceByName.TryGetValue(ResourceName, out var selectedResource))
            {
                await ShowResourceDetailsAsync(selectedResource, focusElementId: null);
            }
            else
            {
                Logger.LogDebug("Can't navigate to {ResourceName} from URL. Resource not found.", ResourceName);
            }

            // Navigate to remove ?resource=xxx in the URL. A small delay is required here, otherwise the page rendering breaks.
            await Task.Delay(200, _cts.Token);

            NavigationManager.NavigateTo(DashboardUrls.ResourcesUrl(), new NavigationOptions { ReplaceHistoryEntry = true });
        }

        UpdateTelemetryProperties();
    }

    private bool ResourceErrorCountsChanged(Dictionary<ResourceKey, int> newResourceUnviewedErrorCounts)
    {
        if (_resourceUnviewedErrorCounts == null || _resourceUnviewedErrorCounts.Count != newResourceUnviewedErrorCounts.Count)
        {
            return true;
        }

        foreach (var (resource, count) in newResourceUnviewedErrorCounts)
        {
            if (!_resourceUnviewedErrorCounts.TryGetValue(resource, out var oldCount) || oldCount != count)
            {
                return true;
            }
        }

        return false;
    }

    private async Task ShowContextMenuAsync(ResourceViewModel resource, int clientX, int clientY, string? focusElementId)
    {
        if (_contextMenu is { } contextMenu)
        {
            _contextMenuFocusElementId = focusElementId;
            _contextMenuItems.Clear();

            // The graph context menu is cursor-positioned and detached from the node it targets, so
            // without a label it's ambiguous which resource the actions apply to. Add a header row
            // identifying the resource at the top of the menu.
            _contextMenuItems.Add(new MenuButtonItem
            {
                Id = ResourceContextMenuHeaderId,
                IsHeader = true,
                Text = ResourceViewModel.GetResourceName(resource, _resourceByName),
                Icon = ResourceIconHelpers.GetIconForResource(IconResolver, resource, IconSize.Size16)
            });

            ResourceMenuBuilder.AddMenuItems(
                _contextMenuItems,
                resource,
                _resourceByName,
                EventCallback.Factory.Create(this, () => ShowResourceDetailsAsync(resource, focusElementId)),
                EventCallback.Factory.Create<CommandViewModel>(this, (command) => ExecuteResourceCommandAsync(resource, command)),
                (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
                showViewDetails: true,
                showTerminalItem: true,
                showConsoleLogsItem: true,
                showUrls: true);
            ResourceMenuBuilder.AddViewJsonMenuItem(_contextMenuItems, resource, _resourceByName);

            await contextMenu.OpenAsync(clientX, clientY);
            StateHasChanged();
        }
    }

    private async Task<bool> ShowTagGroupContextMenuAsync(string tagName, int clientX, int clientY)
    {
        var items = ResourceMenuBuilder.CreateTagGroupMenuItems(tagName, ResourceContextMenuHeaderId,
            () => ResourceGraphMapper.GetTagMembers(_resourceByName.Values.Where(Filter), tagName, tagStore: null),
            (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
            ExecuteResourceCommandAsync);
        if (_contextMenu is not { } contextMenu || items.Count == 0)
        {
            Logger.LogDebug("The graph menu for tag '{TagName}' is no longer available.", tagName);
            return false;
        }

        _contextMenuItems.Clear();
        _contextMenuItems.AddRange(items);
        await contextMenu.OpenAsync(clientX, clientY);
        StateHasChanged();
        return true;
    }

    private async Task ShowResourceDetailsAsync(ResourceViewModel resource, string? focusElementId)
    {
        Logger.LogDebug("Showing details for resource {ResourceName}.", resource.Name);

        _elementIdBeforeDetailsViewOpened = focusElementId;

        if (string.Equals(PageViewModel.SelectedResource?.Name, resource.Name, StringComparisons.ResourceName))
        {
            await ClearSelectedResourceAsync();
        }
        else
        {
            var refreshSliceVisibility = IsVisibleOnlyWhileSelected(PageViewModel.SelectedResource) ||
                IsVisibleOnlyWhileSelected(resource);
            PageViewModel.SelectedResource = resource;

            // Ensure that the selected resource is visible in the grid. All parents must be expanded.
            var collapsedParents = new List<string>();
            var current = resource;
            while (current != null)
            {
                if (current.GetResourcePropertyValue(KnownProperties.Resource.ParentName) is { Length: > 0 } value)
                {
                    if (_resourceByName.TryGetValue(value, out current))
                    {
                        if (DisplayStore.IsResourceCollapsed(current.PersistentKey))
                        {
                            collapsedParents.Add(current.PersistentKey);
                        }
                        continue;
                    }
                }

                break;
            }

            if (collapsedParents.Count > 0)
            {
                // The legacy page doesn't report failed saves. It's kept working but isn't being improved.
                await DisplayStore.SetResourcesCollapsedAsync(collapsedParents, collapsed: false);
            }

            var resourceViewKind = GetVisibleViewKindForSelectedResource(PageViewModel.SelectedViewKind, resource);
            if (resourceViewKind == ResourceViewKind.Graph)
            {
                if (refreshSliceVisibility)
                {
                    await UpdateResourceGraphResourcesAsync();
                }

                await UpdateResourceGraphSelectedAsync();
            }
            else
            {
                // Parameters have their own view. If required, switch view so the selected resource is visible.
                if (resourceViewKind != PageViewModel.SelectedViewKind)
                {
                    PageViewModel.SelectedViewKind = resourceViewKind;
                    await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: true);
                }
            }

            await _dataGrid.SafeRefreshDataAsync();
        }
    }

    private async Task ClearSelectedResourceAsync(bool causedByUserAction = false)
    {
        Logger.LogDebug("Clearing selected resource.");

        var refreshSliceVisibility = IsVisibleOnlyWhileSelected(PageViewModel.SelectedResource);
        PageViewModel.SelectedResource = null;
        if (_elementIdBeforeDetailsViewOpened is not null && causedByUserAction)
        {
            _pendingFocusElementId = _elementIdBeforeDetailsViewOpened;
        }

        _elementIdBeforeDetailsViewOpened = null;

        await InvokeAsync(StateHasChanged);

        if (PageViewModel.SelectedViewKind == ResourceViewKind.Graph)
        {
            if (refreshSliceVisibility)
            {
                await UpdateResourceGraphResourcesAsync();
            }

            await UpdateResourceGraphSelectedAsync();
        }
        else if (refreshSliceVisibility)
        {
            await _dataGrid.SafeRefreshDataAsync();
        }
    }

    private bool IsVisibleOnlyWhileSelected(ResourceViewModel? resource) =>
        resource is not null && !PageViewModel.ShowHiddenResources && SliceInformationViewModel.IsExcludedFromSelection(resource);

    private string GetResourceName(ResourceViewModel resource) => ResourceViewModel.GetResourceName(resource, _resourceByName);

    private bool HasMultipleReplicas(ResourceViewModel resource)
    {
        var count = 0;
        foreach (var (_, item) in _resourceByName)
        {
            if (item.IsResourceHidden(PageViewModel.ShowHiddenResources) ||
                (!PageViewModel.ShowHiddenResources && SliceInformationViewModel.IsExcludedFromSelection(item)))
            {
                continue;
            }

            if (string.Equals(item.DisplayName, resource.DisplayName, StringComparisons.ResourceName))
            {
                count++;
                if (count >= 2)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private string GetRowClass(ResourceViewModel resource)
    {
        var classes = string.Equals(resource.Name, PageViewModel.SelectedResource?.Name, StringComparisons.ResourceName)
            ? "selected-row resource-row"
            : "resource-row";

        if (resource.IsResourceHidden(showHiddenResources: false))
        {
            classes += " resource-row-hidden";
        }
        if (SliceInformationViewModel.IsExcludedFromSelection(resource))
        {
            classes += " resource-row-out-of-slice";
        }

        return classes;
    }

    private async Task ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command)
    {
        await DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);
    }

    private async Task OnToggleCollapse(ResourceGridViewModel viewModel)
    {
        // View model data is recreated if data updates, so the collapsed state is kept in the display store.
        viewModel.IsCollapsed = !viewModel.IsCollapsed;

        // The legacy page doesn't report failed saves. It's kept working but isn't being improved.
        await DisplayStore.SetResourcesCollapsedAsync([viewModel.Resource.PersistentKey], viewModel.IsCollapsed);
        await _dataGrid.SafeRefreshDataAsync();
        UpdateMenuButtons();
    }

    private async Task OnToggleCollapseAll()
    {
        var resourcesWithChildren = _resourceByName.Values
            .Where(Filter)
            .Where(r => _resourceByName.Values.Any(nested => nested.GetResourcePropertyValue(KnownProperties.Resource.ParentName) == r.Name))
            .ToList();

        // The legacy page doesn't report failed saves. It's kept working but isn't being improved.
        await DisplayStore.SetResourcesCollapsedAsync(resourcesWithChildren.Select(r => r.PersistentKey), collapsed: !HasCollapsedResources());
        await _dataGrid.SafeRefreshDataAsync();
        UpdateMenuButtons();
    }

    private async Task OnToggleResourceType()
    {
        _showResourceTypeColumn = !_showResourceTypeColumn;
        await SessionStorage.SetAsync(BrowserStorageKeys.ResourcesShowResourceTypes, _showResourceTypeColumn);
        await _dataGrid.SafeRefreshDataAsync();
        UpdateMenuButtons();
    }

    private static List<DisplayedUrl> GetDisplayedUrls(ResourceViewModel resource)
    {
        return ResourceUrlHelpers.GetUrls(resource, includeInternalUrls: false, includeNonEndpointUrls: true);
    }

    private bool HasAnyChildResources()
    {
        return _resourceByName.Values.Any(r => !string.IsNullOrEmpty(r.GetResourcePropertyValue(KnownProperties.Resource.ParentName)));
    }

    private Task OnTabChangeAsync(FluentTab? newTab)
    {
        if (_isDisposing)
        {
            return Task.CompletedTask;
        }

        var id = newTab?.Id?.Substring("tab-".Length);

        if (id is null
            || !Enum.TryParse(typeof(ResourceViewKind), id, out var o)
            || o is not ResourceViewKind viewKind
            || PageViewModel.SelectedViewKind == viewKind)
        {
            return Task.CompletedTask;
        }

        return OnViewChangedAsync(viewKind);
    }

    private async Task OnViewChangedAsync(ResourceViewKind newView)
    {
        newView = GetVisibleViewKindForViewChange(newView, PageViewModel.SelectedResource);

        PageViewModel.SelectedViewKind = newView;
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: true);

        if (newView == ResourceViewKind.Graph)
        {
            await UpdateResourceGraphResourcesAsync();
            await UpdateResourceGraphSelectedAsync();
        }
        else
        {
            // Refresh the data grid when switching between Table and Parameters views
            // since the filter logic depends on the selected view
            UpdateMaxHighlightedCount();
            await _dataGrid.SafeRefreshDataAsync();
        }
    }

    internal static ResourceViewKind GetVisibleViewKindForSelectedResource(ResourceViewKind selectedViewKind, ResourceViewModel resource)
    {
        return (selectedViewKind, resource.IsParameter) switch
        {
            (ResourceViewKind.Graph, false) => ResourceViewKind.Graph,
            (_, true) => ResourceViewKind.Parameters,
            _ => ResourceViewKind.Table
        };
    }

    internal static ResourceViewKind GetVisibleViewKindForViewChange(ResourceViewKind requestedViewKind, ResourceViewModel? selectedResource)
    {
        return requestedViewKind == ResourceViewKind.Graph && selectedResource?.IsParameter == true
            ? ResourceViewKind.Parameters
            : requestedViewKind;
    }

    private Task UpdateResourceGraphSelectedAsync()
    {
        return InvokeResourceGraphAsync("updateResourcesGraphSelected", PageViewModel.SelectedResource?.Name);
    }

    public sealed class ResourcesViewModel
    {
        public required ResourceViewKind SelectedViewKind { get; set; }
        public ResourceViewModel? SelectedResource { get; set; }
        public string TextFilter { get; set; } = "";
        public bool ShowHiddenResources { get; set; }
        public ConcurrentDictionary<string, bool> ResourceTypesToVisibility { get; } = new(StringComparers.ResourceName);
        public ConcurrentDictionary<string, bool> ResourceStatesToVisibility { get; } = new(StringComparers.ResourceState);
        public ConcurrentDictionary<string, bool> ResourceHealthStatusesToVisibility { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, bool> ResourceSlicesToVisibility { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Filter(ResourceViewModel resource, bool includeExcludedFromSelection = false)
        {
            // In Parameters view, only show parameters; in Table and Graph views, exclude parameters
            if (SelectedViewKind == ResourceViewKind.Parameters && !resource.IsParameter)
            {
                return false;
            }
            if (SelectedViewKind is ResourceViewKind.Table or ResourceViewKind.Graph && resource.IsParameter)
            {
                return false;
            }

            // In Parameters view, ignore resource type filtering since we always show only parameters
            return (SelectedViewKind == ResourceViewKind.Parameters || IsKeyValueTrue(resource.ResourceType, ResourceTypesToVisibility))
                   && IsKeyValueTrue(resource.State ?? string.Empty, ResourceStatesToVisibility)
                   && IsKeyValueTrue(resource.HealthStatus?.Humanize() ?? string.Empty, ResourceHealthStatusesToVisibility)
                   && SliceInformationViewModel.IsVisible(resource, ResourceSlicesToVisibility)
                   && (TextFilter.Length == 0 || resource.MatchesFilter(TextFilter))
                   && !resource.IsResourceHidden(ShowHiddenResources)
                   && (ShowHiddenResources || includeExcludedFromSelection || !SliceInformationViewModel.IsExcludedFromSelection(resource));

            static bool IsKeyValueTrue(string key, IDictionary<string, bool> dictionary) => dictionary.TryGetValue(key, out var value) && value;
        }
    }

    public class ResourcesPageState
    {
        public required string? ViewKind { get; set; }
        public required IDictionary<string, bool> ResourceTypesToVisibility { get; set; }
        public required IDictionary<string, bool> ResourceStatesToVisibility { get; set; }
        public required IDictionary<string, bool> ResourceHealthStatusesToVisibility { get; set; }
        public IDictionary<string, bool>? ResourceSlicesToVisibility { get; set; }
    }

    public enum ResourceViewKind
    {
        Table,
        Parameters,
        Graph
    }

    public Task UpdateViewModelFromQueryAsync(ResourcesViewModel viewModel)
    {
        // Don't allow the view to be updated from the query string if the resource graph is disabled.
        if (!_hideResourceGraph && Enum.TryParse(typeof(ResourceViewKind), ViewKindName, out var view) && view is ResourceViewKind vk)
        {
            viewModel.SelectedViewKind = vk;
        }

        ApplySliceFiltersFromQuery();
        return Task.CompletedTask;
    }

    public string GetUrlFromSerializableViewModel(ResourcesPageState serializable)
    {
        var url = DashboardUrls.ResourcesUrl(
            view: serializable.ViewKind,
            // add resource?
            hiddenTypes: SerializeFiltersToString(serializable.ResourceTypesToVisibility),
            hiddenStates: SerializeFiltersToString(serializable.ResourceStatesToVisibility),
            hiddenHealthStates: SerializeFiltersToString(serializable.ResourceHealthStatusesToVisibility));

        var hiddenSlices = SerializeFiltersToString(serializable.ResourceSlicesToVisibility);
        return hiddenSlices is null
            ? url
            : QueryHelpers.AddQueryString(url, "hiddenSlices", hiddenSlices);

        static string? SerializeFiltersToString(IDictionary<string, bool>? filters)
        {
            if (filters is null)
            {
                return null;
            }

            var escapedFilters = filters.Where(kvp => !kvp.Value).Select(kvp => StringUtils.Escape(kvp.Key)).ToList();
            return escapedFilters.Count == 0 ? null : string.Join(" ", escapedFilters);
        }
    }

    public ResourcesPageState ConvertViewModelToSerializable()
    {
        return new ResourcesPageState
        {
            ViewKind = PageViewModel.SelectedViewKind != ResourceViewKind.Table ? PageViewModel.SelectedViewKind.ToString() : null,
            ResourceTypesToVisibility = PageViewModel.ResourceTypesToVisibility,
            ResourceStatesToVisibility = PageViewModel.ResourceStatesToVisibility,
            ResourceHealthStatusesToVisibility = PageViewModel.ResourceHealthStatusesToVisibility,
            ResourceSlicesToVisibility = PageViewModel.ResourceSlicesToVisibility
        };
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposing = true;

        _resourcesInteropReference?.Dispose();
        _cts.Cancel();
        _logsSubscription?.Dispose();
        TelemetryContext.Dispose();
        await JSInteropHelpers.SafeDisposeAsync(_jsModule);

        await TaskHelpers.WaitIgnoreCancelAsync(_resourceSubscriptionTask);
    }

    private async Task ContextMenuOpenChangedAsync(bool open)
    {
        _contextMenuOpen = open;
        await InvokeResourceGraphAsync("updateResourcesGraphContextMenu", open);
        await InvokeAsync(StateHasChanged);
    }

    // IComponentWithTelemetry impl
    public ComponentTelemetryContext TelemetryContext { get; } = new(ComponentType.Page, TelemetryComponentIds.Resources);

    public void UpdateTelemetryProperties()
    {
        var properties = new List<ComponentTelemetryProperty>
        {
            new(TelemetryPropertyKeys.ResourceView, new AspireTelemetryProperty(PageViewModel.SelectedViewKind.ToString(), AspireTelemetryPropertyType.UserSetting))
        };

        TelemetryContext.UpdateTelemetryProperties(properties.ToArray(), Logger);
    }
}
