// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Humanizer;
using System.Globalization;
using System.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;
using static Aspire.Dashboard.Components.Layout.ResourcesLayoutViewModel;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// Layout for the resource-centric pages (overview, console logs, structured logs, traces and metrics).
/// It hosts the resource list on the left, and the selected resource's header and tabs above the page.
/// </summary>
/// <remarks>
/// Blazor keeps a layout instance alive while navigating between pages that share it, so the resource list,
/// its scroll position, filters and expanded state survive switching tabs or resources. Collapsed resources and
/// groups are also saved in browser storage for the current application. The selected resource and tab are
/// derived from the current URL, which keeps every view addressable and lets the browser's back/forward buttons work as expected.
/// </remarks>
public sealed partial class ResourcesLayout : LayoutComponentBase, IAsyncDisposable
{
    private const string FilterButtonId = "resourcePaneFilterButton";
    private const string GroupingButtonId = "resourcePaneGroupingButton";
    private const string ResourcePickerButtonId = "resourcePanePickerButton";
    // The list has layouts down to this width (see the resource-pane container queries in ResourcesLayout.razor.css):
    // below 380px the type column goes, and names truncate with an ellipsis while the icon, the start of the name and
    // the state stay visible. A row's action rail keeps its width, so on hover, focus or touch screens the names get
    // the least room; any narrower and nested rows lose their names entirely. It opens wider, at the default.
    internal const int MinimumPaneWidthPx = 240;
    internal const int MaximumPaneWidthPx = 560;
    // Target a 420px pane when the browser viewport spans a 1920px-wide display.
    internal const double DefaultPaneWidthFraction = 420d / 1920;

    private readonly CancellationTokenSource _cts = new();
    private readonly string _tabOverflowRegistrationId = Guid.NewGuid().ToString("N");
    // Registered with the main layout, which lists these views in the narrow layout's navigation menu. It's created
    // once so the layout can tell whether the registered entries are still this layout's when it's disposed.
    private Func<IEnumerable<MobileNavMenuEntry>>? _mobileNavMenuEntries;
    // Blazor compares event handlers and delegates by reference when it diffs a render. A lambda created for each row
    // on each render would make every row's handlers, buttons and menus look changed, so each resource's handlers
    // are created once and reused across renders (see RowHandlers). They're keyed by the resource's unique name, not
    // the name a row shows: a display name can equal another resource's unique name.
    private readonly Dictionary<string, RowHandlers> _rowHandlers = new(StringComparers.ResourceName);
    // Telemetry-only rows have no resource, only a name to select, and are kept apart so they can't share an entry
    // with a resource whose unique name is the same.
    private readonly Dictionary<string, EventCallback<MouseEventArgs>> _telemetryRowClicks = new(StringComparers.ResourceName);

    private Task? _resourceSubscriptionTask;
    private Task? _ageRefreshTask;
    private Subscription? _unviewedErrorLogsSubscription;
    private Subscription? _telemetryResourcesSubscription;
    private bool _isPaneCollapsed;
    private bool _isDrawerOpen;
    // The viewport home's table or drawer was last set up for (see OnParametersSetAsync).
    private bool _renderedIsDesktop;
    // Whether the resource list fills the page as a table. It does at the home URL, and only there, so the table
    // is a page with its own address rather than a state of whichever tab was showing (see IsResourceListHome).
    private bool _isPaneFullCanvas;
    private bool _wasPaneFullCanvas;
    private bool _animatePaneTransition;
    private bool _isPaneSelectionReveal;
    private Task? _paneInteractionsRegistration;
    private string? _animatedPaneNavigation;
    private string? _startPaneSelectionReveal;
    private string? _focusPaneSelectionReveal;
    private AspireMenu? _resourceContextMenu;
    private IReadOnlyList<MenuButtonItem> _resourceContextMenuItems = [];
    private bool _isResourcePickerOpen;
    private string? _resourcePickerSelectionLocation;
    private bool _wasResourcePickerOpen;
    private bool _focusResourcePaneSearch;
    // The name telemetry sources are stored under in BrowserStorageKeys.ResourcePaneKinds.
    private const string TelemetrySourcesKind = "TelemetrySources";
    private bool _pendingLandingRedirect;
    private bool _hasLocation;
    private string? _lastLocation;
    // Set when the sidebar should scroll to the selection the next time it can.
    private bool _revealSidebarSelection = true;
    private string? _preserveSidebarScrollLocation;
    private bool _isDisposed;
    // The location this layout navigated to for a selection it made. The anchor only describes that history entry, so
    // arriving anywhere else, such as with Back, Forward or a link, drops it, even when the selection is the same.
    private string? _selectionAnchorLocation;
    private double? _paneWidthPreference;
    private ElementReference _layoutElement;
    private IJSObjectReference? _jsModule;
    private bool _isTabOverflowRegistered;
    private string[] _overflowTabIds = [];
    private DotNetObjectReference<ResourcesLayout>? _selfRef;
    private bool _isResizerRegistered;
    private bool _arePaneInteractionsRegistered;
    private string? _orderStatus;

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required IDashboardSettingsRepository Settings { get; init; }

    [Inject]
    public required ISessionStorage SessionStorage { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    [Inject]
    public required ResourceTagStore TagStore { get; init; }

    [Inject]
    public required ResourceDisplayStore DisplayStore { get; init; }

    [Inject]
    public required Microsoft.FluentUI.AspNetCore.Components.INotificationService ToastService { get; init; }

    [Inject]
    public required ResourcePaneState PaneState { get; init; }

    [Inject]
    public required DashboardViewPreferences ViewPreferences { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Resources> ResourcesLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.StructuredLogs> StructuredLogsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<TerminalStrings> TerminalLoc { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Columns> ColumnsLoc { get; init; }

    [Inject]
    public required ILogger<ResourcesLayout> Logger { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    /// <summary>
    /// The containing layout, which notifies this layout when home navigation starts.
    /// It's absent when the layout is rendered on its own.
    /// </summary>
    [CascadingParameter]
    public MainLayout? MainLayout { get; set; }

    private MainLayout? _subscribedMainLayout;

    // A click on the brand starts a navigation to home that the layout learns about only when it lands. A tab chosen
    // in between waits for it, and then opens for home's selection, which is every resource, instead of racing it
    // with a URL for the resources that were selected.
    private string? _homeNavigation;
    private ResourceTab? _tabAfterHome;

    // Choosing "All resources" on the home table navigates to the overview of all resources. That navigation would
    // otherwise cancel the list's motion as it docks (see OnParametersSetAsync).
    private string? _dockingNavigation;

    private ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    private ResourcesLayoutViewModel? _viewModel;

    /// <summary>
    /// Gets the resources, the resource list's filter and grouping, and the selection.
    /// </summary>
    /// <remarks>
    /// Created on first use because it needs the injected services, which aren't set when the layout is constructed.
    /// </remarks>
    internal ResourcesLayoutViewModel ViewModel => _viewModel ??= new(DashboardClient, TagStore, DisplayStore, Loc, ColumnsLoc, NavigationManager, () => IsResourceListShownAsHome);

    protected override async Task OnInitializedAsync()
    {
        // Switching between the live view and a recording, including restoring one when the dashboard opens,
        // re-creates the page and can dispose this layout while it's still initializing. Capture the token before
        // the first await: DisposeAsync cancels and then disposes the source, after which its Token throws.
        var cancellationToken = _cts.Token;
        ViewModel.ShowHiddenResourcesChanged += OnShowHiddenResourcesChanged;
        ViewModel.SelectionUrlProviderChanged += OnSelectionUrlProviderChanged;
        ViewModel.SelectionRequested += OnSelectionRequestedAsync;
        ViewModel.OverviewStatusFilterChanged += OnOverviewStatusFilterChanged;
        ViewModel.HasPageHeaderTitleChanged += OnHasPageHeaderTitleChanged;
        _ageRefreshTask = RefreshAgesPeriodicallyAsync(cancellationToken);
        _paneActivityTimerTask = RefreshPaneActivityPeriodicallyAsync(cancellationToken);

        _lastLocation = NavigationManager.Uri;
        UpdateFromLocation(_lastLocation);
        _renderedIsDesktop = ViewportInformation.IsDesktop;

        // OnParametersSetAsync only acts on a location change, and the location this layout is created with isn't
        // one, so the home check also runs here. No transition: there's no earlier view to animate from.
        if (IsResourceListHome(_lastLocation))
        {
            SetResourceListVisible(true);
            _animatePaneTransition = false;
        }

        ViewModel.UnviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();
        ViewModel.UpdateTelemetryOnlyResources(TelemetryRepository);

        // Pane settings share one snapshot. Start the other independent reads first so they
        // overlap that snapshot instead of waiting until each pane key has been applied.
        var viewPreferencesTask = ViewPreferences.EnsureLoadedAsync();
        var showHiddenResourcesTask = SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowHiddenResources);
        // The display store's order and collapsed state share one storage snapshot. When the AppHost client is
        // already connected, the application name that scopes collapsed state is known now, so that snapshot joins
        // the initial storage wave. Otherwise it's read once the client connects.
        var settingsLoaded = DashboardClient.IsEnabled
            ? Task.WhenAll(TagStore.EnsureLoadedAsync(), DisplayStore.EnsureLoadedAsync())
            : DisplayStore.EnsureLoadedAsync();

        var panePreferences = await Settings.ReadSnapshotAsync([
            BrowserStorageKeys.ResourcePaneCollapsed,
            BrowserStorageKeys.ResourcePaneWidth,
            BrowserStorageKeys.ResourcePaneGrouping,
            BrowserStorageKeys.ResourcePaneKinds
        ]);
        var paneCollapsedResult = panePreferences.GetUnprotected<bool>(BrowserStorageKeys.ResourcePaneCollapsed);
        if (paneCollapsedResult.Success)
        {
            _isPaneCollapsed = paneCollapsedResult.Value;
        }

        var paneWidthResult = panePreferences.GetUnprotected<double>(BrowserStorageKeys.ResourcePaneWidth);
        if (paneWidthResult.Success)
        {
            if (IsPaneWidthFraction(paneWidthResult.Value))
            {
                _paneWidthPreference = paneWidthResult.Value;
            }
            else
            {
                Logger.LogDebug("Ignoring invalid saved resource pane width fraction {Fraction}.", paneWidthResult.Value);
            }
        }
        var groupingResult = panePreferences.GetUnprotected<string>(BrowserStorageKeys.ResourcePaneGrouping);
        if (groupingResult.Success && Enum.TryParse<ResourcePaneGrouping>(groupingResult.Value, out var grouping) && Enum.IsDefined(grouping))
        {
            ViewModel.Grouping = grouping;
        }
        await viewPreferencesTask;
        // A comma-separated list of the kinds of items the pane lists, such as "Resources,Parameters,TelemetrySources".
        // The pane used to have a toggle for each kind. Resources and parameters are now always listed (the filter's
        // types narrow them down), so only the telemetry sources entry still counts.
        if (ViewModel.StoredShowTelemetryOnlyResources is null)
        {
            var kindsResult = panePreferences.GetUnprotected<string>(BrowserStorageKeys.ResourcePaneKinds);
            ViewModel.StoredShowTelemetryOnlyResources = !kindsResult.Success || kindsResult.Value is not { } storedKinds ||
                storedKinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(TelemetrySourcesKind, StringComparer.Ordinal);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        TagStore.Changed += OnTagsChanged;
        ViewPreferences.Changed += OnViewPreferencesChanged;
        DisplayStore.Changed += OnDisplayChanged;

        var showHiddenResources = await showHiddenResourcesTask;
        if (showHiddenResources.Success)
        {
            ViewModel.ShowHiddenResources = showHiddenResources.Value;
        }

        // Don't subscribe after DisposeAsync has run: nothing would dispose these subscriptions.
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _unviewedErrorLogsSubscription = TelemetryRepository.OnUnviewedErrorLogsChanged(async () =>
        {
            await InvokeAsync(() =>
            {
                // Callbacks can overlap. Read the counts here so an earlier callback can't replace them with older ones.
                var counts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();
                if (_isDisposed || (ViewModel.UnviewedErrorCounts is { } current && current.Count == counts.Count &&
                    counts.All(pair => current.TryGetValue(pair.Key, out var previous) && previous == pair.Value)))
                {
                    return;
                }

                ViewModel.UnviewedErrorCounts = counts;
                StateHasChanged();
            });
        });
        // The counts could have changed after they were first read and before the subscription was added.
        ViewModel.UnviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();

        _telemetryResourcesSubscription = TelemetryRepository.OnNewResources(async () =>
        {
            await InvokeAsync(() =>
            {
                ViewModel.UpdateTelemetryOnlyResources(TelemetryRepository);
                // Standalone, this is the only callback: removed telemetry sources must drop their row handlers here.
                PruneRowHandlers();
                UpdateSelection();
                QueuePaneActivityRefresh();
                StateHasChanged();
                ViewModel.NotifyResourcesChanged();
            });
        });
        _paneActivitySubscription = TelemetryRepository.OnNewTraces(null, SubscriptionType.Other, () =>
            InvokeAsync(() => QueuePaneActivityRefresh()));

        // Standalone resources come from OTLP. The disabled AppHost client cannot be awaited or subscribed to.
        if (!DashboardClient.IsEnabled)
        {
            // Wait for the collapsed state before showing telemetry sources, so a collapsed section doesn't open first.
            await settingsLoaded;
            ViewModel.IsLoaded = true;
            ViewModel.UpdateTelemetryOnlyResources(TelemetryRepository);
            UpdateSelection();
            ViewModel.NotifyResourcesChanged();
            return;
        }

        // Wait for stored tags, order and collapsed state before showing resources, so the list doesn't first appear in another arrangement.
        await settingsLoaded;
        var (snapshot, subscription) = await DataSource.ResourceRepository.SubscribeResourcesAsync(cancellationToken);
        foreach (var resource in snapshot)
        {
            ViewModel.UpsertResource(resource);
        }
        ViewModel.UpdateResourceTagFilters();

        ViewModel.IsLoaded = true;
        ViewModel.UpdateTelemetryOnlyResources(TelemetryRepository);
        CarrySelectionAcrossRuns();
        UpdateSelection();
        await TryRedirectLandingAsync();

        _resourceSubscriptionTask = Task.Run(async () =>
        {
            await foreach (var changes in subscription.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var (changeType, resource) in changes)
                {
                    if (changeType == ResourceViewModelChangeType.Upsert)
                    {
                        ViewModel.UpsertResource(resource);
                    }
                    else if (changeType == ResourceViewModelChangeType.Delete)
                    {
                        ViewModel.RemoveResource(resource.Name);
                    }
                }

                await InvokeAsync(async () =>
                {
                    ViewModel.UpdateResourceTagFilters();
                    ViewModel.UpdateTelemetryOnlyResources(TelemetryRepository);
                    // After the telemetry sources are refreshed, so both kinds of row handlers are pruned against
                    // the current rows.
                    PruneRowHandlers();
                    UpdateSelection();
                    await TryRedirectLandingAsync();
                    StateHasChanged();
                    ViewModel.NotifyResourcesChanged();
                });
            }
        });

        ViewModel.NotifyResourcesChanged();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (!ReferenceEquals(MainLayout, _subscribedMainLayout))
        {
            _subscribedMainLayout?.HomeNavigationStarting -= OnHomeNavigationStarting;
            _subscribedMainLayout?.ClearPageNavMenuEntries(_mobileNavMenuEntries);
            _subscribedMainLayout = MainLayout;
            _subscribedMainLayout?.HomeNavigationStarting += OnHomeNavigationStarting;
            _mobileNavMenuEntries ??= GetMobileNavMenuEntries;
            _subscribedMainLayout?.SetPageNavMenuEntries(_mobileNavMenuEntries);
        }
        if (!ViewportInformation.IsDesktop)
        {
            _isResourcePickerOpen = false;
        }
        // Compared with the viewport home's state was last set for, so a resize during initialization isn't missed.
        var viewportChanged = _renderedIsDesktop != ViewportInformation.IsDesktop;
        _renderedIsDesktop = ViewportInformation.IsDesktop;
        if (!ViewportInformation.IsDesktop && (_isPaneFullCanvas || _isPaneSelectionReveal))
        {
            _isPaneFullCanvas = false;
            _animatePaneTransition = false;
            CancelPaneSelectionReveal();
            _animatedPaneNavigation = null;
            _isDrawerOpen = false;
            ClearPaneActivity();
        }

        // A resize doesn't change the URL, so the location handling below won't run. Home is the table on a wide
        // layout and the open drawer on a narrow one, so switch between them here.
        if (viewportChanged && IsResourceListHome(NavigationManager.Uri))
        {
            SetResourceListVisible(true);
            _animatePaneTransition = false;
        }

        // The router sets a new body on every navigation. Selection is updated here, rather than in a
        // LocationChanged handler, so it's current before the page in the body renders.
        var location = NavigationManager.Uri;
        if (string.Equals(location, _lastLocation, StringComparison.Ordinal))
        {
            return;
        }

        _lastLocation = location;
        var preserveSidebarScroll = string.Equals(location, _preserveSidebarScrollLocation, StringComparison.Ordinal);
        _preserveSidebarScrollLocation = null;

        // Only a row selection owns this reveal. Tab changes and unrelated navigation
        // cancel it rather than replaying a stale full-canvas transition.
        _animatePaneTransition = _isPaneFullCanvas && string.Equals(location, _animatedPaneNavigation, StringComparison.Ordinal);
        _isPaneSelectionReveal = _animatePaneTransition;
        _startPaneSelectionReveal = _isPaneSelectionReveal ? location : null;
        _focusPaneSelectionReveal = null;
        _animatedPaneNavigation = null;
        // Docking from home started its motion before navigating. Let it finish rather than jump.
        _animatePaneTransition |= string.Equals(location, _dockingNavigation, StringComparison.Ordinal);
        _dockingNavigation = null;
        var brandWentHome = string.Equals(location, _homeNavigation, StringComparison.Ordinal);
        _homeNavigation = null;
        var tabAfterHome = _tabAfterHome;
        _tabAfterHome = null;
        // Home shows the full list without changing the saved sidebar collapse preference.
        var showResourceList = IsResourceListHome(location);
        _isPaneFullCanvas = false;
        ClearPaneActivity();
        var previousTab = ViewModel.CurrentTab;
        var previousSelection = ViewModel.SelectedResourceNames;
        // Closing the menu can yield a render. Publish the new selection first so
        // its reveal cannot briefly show the previous resource's heading.
        UpdateFromLocation(location);
        // Set before showResourceList is applied, which reopens the drawer on a narrow home.
        _isDrawerOpen = false;
        if (showResourceList)
        {
            SetResourceListVisible(true);
            // The list grows across the page when the brand is clicked. Arriving at home any other way, such as with
            // the back button or a link, shows the table at once, like any other page.
            _animatePaneTransition = brandWentHome;
        }
        // Modifier selection changes the URL without dismissing the picker. Other navigation still closes it.
        _isResourcePickerOpen = _isResourcePickerOpen && string.Equals(location, _resourcePickerSelectionLocation, StringComparison.Ordinal);
        _resourcePickerSelectionLocation = null;
        var selectionChanged = !previousSelection.SequenceEqual(ViewModel.SelectedResourceNames, StringComparers.ResourceName);
        if (!string.Equals(location, _selectionAnchorLocation, StringComparison.Ordinal))
        {
            // History can return to an entry from before the anchor row was clicked, in another group, and still select
            // the same resources. The browser doesn't say whether a navigation went back, so any navigation the layout
            // didn't make drops the row. Ranges then start from the selected resource without a remembered row.
            ViewModel.SelectionAnchor = null;
        }
        _selectionAnchorLocation = null;
        if (selectionChanged)
        {
            // Changing the tab or a filter keeps the selection, so it must not move the list.
            _revealSidebarSelection = !preserveSidebarScroll;
        }
        if (previousTab != ViewModel.CurrentTab || selectionChanged)
        {
            // Reused pages must replace subscriptions and terminal state before an
            // asynchronous operation can expose their previous resource's content.
            ViewModel.NotifyResourcesChanged();
        }
        if (_resourceContextMenu is { } menu)
        {
            await menu.CloseAsync();
        }
        await TryRedirectLandingAsync();
        await PersistSelectedResourcesAsync();

        // Home has landed: open the tab chosen while it was in flight, for home's selection.
        if (tabAfterHome is { } chosenTab && GetTabs().FirstOrDefault(t => t.Tab == chosenTab && t.IsVisible)?.Href is { } chosenHref)
        {
            await NavigateToTabAsync(chosenHref);
        }
    }

    // Whether Escape, when nothing else uses it, goes to the dashboard's home as the brand does (see
    // registerResourceContextMenu in ResourcesLayout.razor.js). Every page beside the docked list can go there. Home
    // itself can't, nor a narrow layout, where home is the drawer rather than the table, nor a dashboard without
    // the resource service, whose "/" redirects to the structured logs (see Home). While home is loading, Escape would
    // only start the same navigation again.
    internal bool CanEscapeGoHome =>
        ViewportInformation.IsDesktop && DashboardClient.IsEnabled && !_isPaneFullCanvas && _homeNavigation is null;

    internal void OnHomeNavigationStarting()
    {
        // Home is already showing, so the navigation won't change the location, and nothing would release a tab
        // held for it.
        if (!IsResourceListHome(NavigationManager.Uri))
        {
            _homeNavigation = NavigationManager.ToAbsoluteUri(DashboardUrls.HomeUrl()).AbsoluteUri;
            // Marks the layout as waiting for home (data-home-pending).
            StateHasChanged();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The menu is a sibling, not a child of this layout, so its entries need a separate refresh.
        _subscribedMainLayout?.RefreshPageNavMenuEntries(_mobileNavMenuEntries);

        var focusResourcePaneSearch = _focusResourcePaneSearch;
        _focusResourcePaneSearch = false;
        var scrollExpandedPane = _isPaneFullCanvas && !_wasPaneFullCanvas;
        _wasPaneFullCanvas = _isPaneFullCanvas;
        var pickerChanged = _isResourcePickerOpen != _wasResourcePickerOpen;
        var showResizer = ViewportInformation.IsDesktop && !_isPaneCollapsed && !_isPaneFullCanvas;
        var registrationChanged = showResizer != _isResizerRegistered || !_arePaneInteractionsRegistered;
        // The initial snapshot may arrive before the selected resource. Wait for it before scrolling.
        var scrollSidebar = _revealSidebarSelection && showResizer && ViewModel.IsLoaded &&
            ViewModel.SelectedItems.Any(item => item.Resource is not null || item.TelemetryOnly is not null);
        if (!showResizer)
        {
            // The list may be re-created before the sidebar shows again, which loses its scroll position.
            _revealSidebarSelection = true;
        }
        else if (scrollSidebar)
        {
            _revealSidebarSelection = false;
        }
        if (_isTabOverflowRegistered && !pickerChanged && !focusResourcePaneSearch && !registrationChanged &&
            _startPaneSelectionReveal is null && _focusPaneSelectionReveal is null && !scrollSidebar && !scrollExpandedPane)
        {
            return;
        }

        try
        {
            if (_jsModule is null)
            {
                var module = await JS.InvokeAsync<IJSObjectReference>("import", $"./{Assets["Components/Layout/ResourcesLayout.razor.js"]}");
                if (_isDisposed)
                {
                    // DisposeAsync ran while the import was pending, so it had no module to unregister listeners
                    // from or release. Registering now would attach listeners to a removed layout.
                    await JSInteropHelpers.SafeDisposeAsync(module);
                    return;
                }
                _jsModule = module;
                await _jsModule.InvokeVoidAsync("registerRouteTransitions", _layoutElement, ResourceNavigation.TransitionTabsByBasePath);
                if (_isDisposed)
                {
                    // DisposeAsync ran during registration. It has already unregistered listeners and released
                    // the module, so continuing setup would call into a disposed module.
                    return;
                }
            }
            _selfRef ??= DotNetObjectReference.Create(this);
            if (_isResourcePickerOpen != _wasResourcePickerOpen)
            {
                _wasResourcePickerOpen = _isResourcePickerOpen;
                await _jsModule.InvokeVoidAsync("setResourcePickerOpen", _layoutElement, _selfRef, _wasResourcePickerOpen);
            }
            if (focusResourcePaneSearch)
            {
                await _jsModule.InvokeVoidAsync("focusResourcePaneSearch", _layoutElement);
            }
            if (scrollExpandedPane)
            {
                await _jsModule.InvokeVoidAsync("scrollExpandedPaneToTop", _layoutElement);
            }
            else if (scrollSidebar)
            {
                await _jsModule.InvokeVoidAsync("scrollSidebarToSelection", _layoutElement);
            }
            if (!_isTabOverflowRegistered)
            {
                _isTabOverflowRegistered = true;
                await _jsModule.InvokeVoidAsync("registerTabOverflow", _tabOverflowRegistrationId, _selfRef);
            }
            if (!_arePaneInteractionsRegistered)
            {
                // Re-renders can overlap asynchronous setup. Sharing the registration prevents
                // handlers from being replaced while they hold the initiating selection control.
                var registration = _paneInteractionsRegistration ??= _jsModule.InvokeVoidAsync("registerPaneInteractions", _layoutElement, _selfRef).AsTask();
                try
                {
                    await registration;
                }
                catch
                {
                    // A faulted shared task would fail every later render, so the handlers could never
                    // register after the circuit reconnects. Only clear this attempt: an overlapping render
                    // may already have started a newer one.
                    if (ReferenceEquals(_paneInteractionsRegistration, registration))
                    {
                        _paneInteractionsRegistration = null;
                    }
                    throw;
                }
                if (_isDisposed)
                {
                    return;
                }
                _arePaneInteractionsRegistered = true;
            }
            if (registrationChanged && showResizer)
            {
                await _jsModule.InvokeVoidAsync("registerPaneResizer", _layoutElement, _selfRef, MinimumPaneWidthPx, MaximumPaneWidthPx, DefaultPaneWidthFraction);
            }
            else if (registrationChanged)
            {
                await _jsModule.InvokeVoidAsync("unregisterPaneResizer", _layoutElement);
            }

            _isResizerRegistered = showResizer;

            if (_startPaneSelectionReveal is { } startLocation)
            {
                _startPaneSelectionReveal = null;
                await _jsModule.InvokeVoidAsync("startPaneSelectionReveal", _layoutElement, _selfRef, startLocation);
            }
            if (_focusPaneSelectionReveal is { } focusLocation)
            {
                _focusPaneSelectionReveal = null;
                // This render has removed inert. Focus only after the selected page is
                // accessible, not while its normal-width surface is still clipped.
                await _jsModule.InvokeVoidAsync("focusPaneSelectionReveal", _layoutElement, focusLocation);
            }
        }
        catch (JSDisconnectedException)
        {
            // The circuit disconnected while rendering. There is nothing to register.
        }
    }

    /// <summary>
    /// Called by the tab strip when the tabs that no longer fit change. They move to the "..." menu.
    /// </summary>
    [JSInvokable]
    public void SetOverflowTabs(string[] tabIds)
    {
        if (_isDisposed || _overflowTabIds.SequenceEqual(tabIds))
        {
            return;
        }

        _overflowTabIds = tabIds;
        StateHasChanged();
    }

    private IList<MenuButtonItem> GetOverflowMenuItems() =>
        GetTabMenuItems().Where(item => _overflowTabIds.Contains(item.Id!.Replace("-menu-item", string.Empty, StringComparison.Ordinal))).ToList();

    /// <summary>
    /// Called by the pane resizer after the user resizes the resource list.
    /// </summary>
    [JSInvokable]
    public Task SetPaneWidthFractionAsync(double fraction) =>
        DashboardUIHelpers.DispatchCallbackErrorsAsync(SetPaneWidthCoreAsync(fraction), DispatchExceptionAsync);

    private async Task SetPaneWidthCoreAsync(double fraction)
    {
        if (!IsPaneWidthFraction(fraction))
        {
            Logger.LogWarning("Cannot save invalid resource pane width fraction {Fraction}.", fraction);
            return;
        }

        _animatePaneTransition = false;
        CancelPaneSelectionReveal();
        _paneWidthPreference = fraction;
        // Keep small positive fractions valid when the preference is loaded again.
        var savedFraction = Math.Max(0.001, DashboardUIHelpers.RoundPaneFractionForStorage(fraction));
        await Settings.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneWidth, savedFraction);
        StateHasChanged();
    }

    private static bool IsPaneWidthFraction(double value) => value is > 0 and <= 1;

    private string GetLayoutStyle()
    {
        var fraction = _paneWidthPreference ?? DefaultPaneWidthFraction;
        return string.Create(CultureInfo.InvariantCulture,
            $"--resource-pane-expanded-width: {fraction * 100:R}vw; --resource-pane-min-width: {MinimumPaneWidthPx}px; --resource-pane-max-width: {MaximumPaneWidthPx}px");
    }

    /// <summary>
    /// Gets whether a location is the dashboard's home, "/", where the resource list fills the page as a table.
    /// </summary>
    /// <remarks>
    /// The table isn't a view of a selection, so it isn't one of the tabs: it's the list itself at full width, and
    /// it has its own URL. Reloading, the back button and links to "/" therefore all show the table, and the
    /// overview of all resources keeps /resources to itself. A narrow layout has no room for the table, so there home
    /// is the open drawer, still at "/".
    /// </remarks>
    private bool IsResourceListHome(string location)
    {
        return DashboardClient.IsEnabled && IsRootLocation(location);
    }

    private bool IsHome => _lastLocation is { } location && IsResourceListHome(location);

    // Home shows the list in place of any tab's content: no resource tab is selected, and choosing one, including the
    // current tab, opens its content.
    private bool IsResourceListShownAsHome => _isPaneFullCanvas || (!ViewportInformation.IsDesktop && IsHome);

    // Whether a location is the root URL, "/", whatever its query string.
    private bool IsRootLocation(string location)
    {
        var path = NavigationManager.ToAbsoluteUri(location).GetLeftPart(UriPartial.Path);
        return NavigationManager.ToBaseRelativePath(path).Trim('/').Length == 0;
    }

    internal void SetResourceListVisible(bool visible)
    {
        CancelPaneSelectionReveal();
        _animatedPaneNavigation = null;
        _animatePaneTransition = true;
        _isPaneFullCanvas = ViewportInformation.IsDesktop && visible;
        _isDrawerOpen = !ViewportInformation.IsDesktop && visible;
        if (_isPaneFullCanvas)
        {
            QueuePaneActivityRefresh(immediate: true);
        }
        else
        {
            ClearPaneActivity();
        }
        StateHasChanged();
    }

    private void CancelPaneSelectionReveal()
    {
        _isPaneSelectionReveal = false;
        _startPaneSelectionReveal = null;
        _focusPaneSelectionReveal = null;
    }

    [JSInvokable]
    public void CompletePaneSelectionReveal(string location)
    {
        // A canceled animation can finish after a second selection or browser navigation.
        // Only the reveal that still owns this location may expose or focus its details.
        if (_isDisposed || !_isPaneSelectionReveal || !string.Equals(location, _lastLocation, StringComparison.Ordinal))
        {
            return;
        }

        _isPaneSelectionReveal = false;
        _animatePaneTransition = false;
        _focusPaneSelectionReveal = location;
        StateHasChanged();
    }

    [JSInvokable]
    public async Task OpenResourceContextMenuAsync(string resourceName, int clientX, int clientY)
    {
        if (_isDisposed || _resourceContextMenu is not { } menu || !ViewModel.ResourceByName.TryGetValue(resourceName, out var resource))
        {
            return;
        }

        // Use the row's actions, not the current selection: a context click must not silently
        // turn a single-resource command into a batch command or navigate to another resource.
        _resourceContextMenuItems =
        [
            new MenuButtonItem
            {
                Id = "resource-pane-context-menu-header",
                IsHeader = true,
                Text = ViewModel.GetResourceName(resource),
                Icon = ResourceIconHelpers.GetIconForResource(IconResolver, resource, IconSize.Size16)
            },
            .. ResourceMenuBuilder.CreateResourceActionMenuItems(
                resource,
                ViewModel.ResourceByName,
                EventCallback.Factory.Create<CommandViewModel>(this, command => ExecuteResourceCommandAsync(resource, command)),
                (r, command) => DashboardCommandExecutor.IsExecuting(r.Name, command.Name),
                EventCallback.Factory.Create(this, CloseDrawer))
        ];
        await menu.OpenAsync(clientX, clientY);
        StateHasChanged();
    }

    private async Task OnResourceContextMenuOpenChangedAsync(bool open)
    {
        if (!open && _jsModule is { } module)
        {
            // Restore before an item callback can open a dialog; never steal focus from that dialog.
            await module.InvokeVoidAsync("restoreResourceContextMenuFocus", _layoutElement);
        }
    }

    /// <summary>
    /// Derives the tab and selected resources from a URL such as <c>/traces/resource/api?type=http</c>.
    /// </summary>
    private void UpdateFromLocation(string location)
    {
        var baseRelativePath = NavigationManager.ToBaseRelativePath(location);
        var parsedLocation = ResourceNavigation.ParseLocation(baseRelativePath);
        var wasAllResources = _hasLocation && ViewModel.SelectedResourceNames.Count == 0;
        _hasLocation = true;

        ViewModel.CurrentTab = parsedLocation.Tab;
        ViewModel.RouteResourceName = parsedLocation.RouteResourceName;
        if (!parsedLocation.KeepSelection)
        {
            ViewModel.SelectedResourceNames = parsedLocation.SelectedResourceNames;
        }

        // The overview without a selection lists all resources. Entering the resources view that way, for example
        // from the navigation rail, restores the last selection instead. Switching to the overview tab while all
        // resources are already shown keeps them.
        // The home page lists every resource and has no selection of its own, so it never restores one. That holds on
        // narrow layouts too, where "/" gives way to the overview of all resources (see Home): restoring a selection
        // there would race that redirect and could open a resource instead.
        _pendingLandingRedirect = DashboardClient.IsEnabled
            && parsedLocation.Tab == ResourceTab.Overview
            && parsedLocation.SelectedResourceNames.Count == 0
            && !wasAllResources
            && !IsRootLocation(location);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        ViewModel.UpdateSelectedItems();

        if (ViewModel.IsLoaded)
        {
            PaneState.SelectionRunId = DataSource.SelectedRun.RunId;
            PaneState.SelectionPersistentKeys = ViewModel.SelectedItems
                .Where(i => i.Resource is not null)
                .ToDictionary(i => i.Name, i => i.Resource!.PersistentKey, StringComparers.ResourceName);
        }
    }

    /// <summary>
    /// After switching between the live view and a recording, navigates to the selection in the new run (see
    /// <see cref="ResourcesLayoutViewModel.GetSelectionInRun"/>).
    /// </summary>
    private void CarrySelectionAcrossRuns()
    {
        var previousRunId = PaneState.SelectionRunId;
        if (previousRunId is null || string.Equals(previousRunId, DataSource.SelectedRun.RunId, StringComparison.Ordinal) || ViewModel.SelectedResourceNames.Count == 0)
        {
            return;
        }

        var selection = ViewModel.GetSelectionInRun(PaneState.SelectionPersistentKeys);
        if (!selection.SequenceEqual(ViewModel.SelectedResourceNames, StringComparers.ResourceName))
        {
            NavigationManager.NavigateTo(ViewModel.GetSelectionUrl(selection), new NavigationOptions { ReplaceHistoryEntry = true });
        }
    }

    private async Task TryRedirectLandingAsync()
    {
        if (!_pendingLandingRedirect || !ViewModel.IsLoaded)
        {
            return;
        }

        _pendingLandingRedirect = false;

        // Read at redirect time: Help can clear the saved selection during initialization without changing the URL.
        var lastSelected = await SessionStorage.GetAsync<List<string>>(BrowserStorageKeys.LastSelectedResources);
        var resourceNames = lastSelected is { Success: true, Value: { } names }
            ? names.Where(ViewModel.IsKnownResourceName).ToList()
            : [];

        if (resourceNames.Count > 0)
        {
            NavigationManager.NavigateTo(ResourceNavigation.GetTabUrl(ResourceTab.Overview, resourceNames), new NavigationOptions { ReplaceHistoryEntry = true });
        }
    }

    private async Task PersistSelectedResourcesAsync()
    {
        // Navigating to a page without a selection, such as all structured logs, doesn't clear the remembered
        // selection. Only clearing the selection in the resource list does.
        if (ViewModel.SelectedResourceNames.Count == 0)
        {
            return;
        }

        await SetStoredSelectionAsync(ViewModel.SelectedResourceNames);
    }

    private async Task SetStoredSelectionAsync(IReadOnlyList<string> resourceNames)
    {
        // Only the AppHost's resources view restores a remembered selection (see TryRedirectLandingAsync).
        if (!DashboardClient.IsEnabled)
        {
            return;
        }

        try
        {
            await SessionStorage.SetAsync(BrowserStorageKeys.LastSelectedResources, resourceNames.ToList());
        }
        catch (JSDisconnectedException)
        {
            // The circuit disconnected while navigating. There is nothing to persist to.
        }
    }

    private void RenderPaneSection(RenderTreeBuilder builder, PaneSection section)
    {
        switch (section)
        {
            case GroupPaneSection { Group: var group }:
                RenderPaneGroup(builder, section.Key, ViewModel.GetGroupName(group.Value), group.Resources.Select(ViewModel.GetResourceName).ToList(),
                    GetPaneCountText(group.Resources.Count, 0, 0), RenderGroupIcon(group), RenderFlatResourceRows(group.Resources, section.Key),
                    isSection: false, actionTag: ViewModel.Grouping == ResourcePaneGrouping.Tags ? group.Value : null);
                break;
            case TreePaneSection tree:
                RenderPaneGroup(builder, section.Key, ResourcesLoc[nameof(Resources.Resources.ResourcesHeader)],
                    section.Resources.Select(ViewModel.GetResourceName).ToList(), GetPaneCountText(tree.Rows.Count, 0, 0),
                    icon: null, RenderTreeResourceRows(tree.Rows, GetTreeGuides(tree.Rows), section.Key), isSection: true, actionTag: null);
                break;
            case ParametersPaneSection parameters:
                RenderPaneGroup(builder, section.Key, Loc[nameof(Resources.Layout.NavMenuParametersTab)],
                    parameters.Rows.Select(ViewModel.GetResourceName).ToList(), GetPaneCountText(0, parameters.Rows.Count, 0),
                    ViewModel.IsResourcePaneGrouped ? RenderSectionIcon(new Icons.Regular.Size16.Key(), "var(--colorPaletteDarkOrangeForeground2)") : null,
                    RenderFlatResourceRows(parameters.Rows, section.Key), isSection: true, actionTag: null);
                break;
            case TelemetryPaneSection telemetry:
                RenderPaneGroup(builder, section.Key, Loc[nameof(Resources.Layout.NavMenuTelemetrySourcesTab)],
                    telemetry.Rows.Select(row => row.Name).ToList(), GetPaneCountText(0, 0, telemetry.Rows.Count),
                    ViewModel.IsResourcePaneGrouped ? RenderSectionIcon(new Icons.Regular.Size16.DataUsage(), "var(--colorPaletteBlueForeground2)") : null,
                    RenderTelemetryRows(telemetry.Rows), isSection: true, actionTag: null);
                break;
            default:
                throw new InvalidOperationException($"Unexpected resource pane section: {section.GetType().Name}.");
        }
    }

    private List<MenuButtonItem> GetGroupingMenuItems()
    {
        var items = new List<MenuButtonItem>
        {
            new MenuButtonItem
            {
                IsHeader = true,
                Text = Loc[nameof(Resources.Layout.ResourcePaneGrouping)],
                Icon = new Icons.Regular.Size20.GroupList(),
                RenderKey = "resource-grouping-header"
            }
        };

        items.AddRange(Enum.GetValues<ResourcePaneGrouping>().Select(grouping => new MenuButtonItem
        {
            Id = $"resource-grouping-{grouping}",
            Class = "resource-grouping-menu-item",
            Text = Loc[grouping switch
            {
                ResourcePaneGrouping.None => nameof(Resources.Layout.ResourcePaneGroupingNone),
                ResourcePaneGrouping.Tags => nameof(Resources.Layout.NavMenuTagsTab),
                ResourcePaneGrouping.ResourceType => nameof(Resources.Layout.ResourcePaneGroupingResourceType),
                _ => nameof(Resources.Layout.ResourcePaneGroupingState)
            }],
            Tooltip = string.Empty,
            Role = MenuItemRole.Radio,
            Checked = ViewModel.Grouping == grouping,
            OnClick = () => SetGroupingAsync(grouping)
        }));

        AddNestedResourceMenuItems(items);

        return items;
    }

    // Expanding and collapsing all nested resources shares the view options menu with the grouping choices because it is
    // also a choice of how the list is arranged. Children are only nested under their parents when the list isn't grouped,
    // so the section is only offered then. The menu's items are created each time it opens, so their state is current.
    private void AddNestedResourceMenuItems(List<MenuButtonItem> items)
    {
        if (ViewModel.IsResourcePaneGrouped)
        {
            return;
        }

        // Collect the parent names once rather than scanning every resource for each resource.
        var parentNames = new HashSet<string>(StringComparers.ResourceName);
        foreach (var resource in ViewModel.ResourceByName.Values)
        {
            if (resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName) is { Length: > 0 } parentName)
            {
                parentNames.Add(parentName);
            }
        }

        var parentKeys = ViewModel.ResourceByName.Values
            .Where(r => !r.IsResourceHidden(ViewModel.ShowHiddenResources) && parentNames.Contains(r.Name))
            .Select(r => r.PersistentKey)
            .ToList();
        if (parentKeys.Count == 0)
        {
            return;
        }

        var collapsedCount = parentKeys.Count(DisplayStore.IsResourceCollapsed);

        items.Add(new MenuButtonItem { IsDivider = true, RenderKey = "resource-nesting-divider" });
        items.Add(new MenuButtonItem
        {
            IsHeader = true,
            Text = Loc[nameof(Resources.Layout.ResourcePaneChildResources)],
            Icon = new Icons.Regular.Size16.TextBulletListTree(),
            RenderKey = "resource-nesting-header"
        });
        items.Add(new MenuButtonItem
        {
            Id = "resource-nesting-expand-all",
            Text = ResourcesLoc[nameof(Resources.Resources.ResourceExpandAllChildren)],
            Tooltip = string.Empty,
            Icon = new Icons.Regular.Size16.ArrowExpandAll(),
            IsDisabled = collapsedCount == 0,
            OnClick = () => SetNestedResourcesCollapsedAsync(parentKeys, collapsed: false)
        });
        items.Add(new MenuButtonItem
        {
            Id = "resource-nesting-collapse-all",
            Text = ResourcesLoc[nameof(Resources.Resources.ResourceCollapseAllChildren)],
            Tooltip = string.Empty,
            Icon = new Icons.Regular.Size16.ArrowCollapseAll(),
            IsDisabled = collapsedCount == parentKeys.Count,
            OnClick = () => SetNestedResourcesCollapsedAsync(parentKeys, collapsed: true)
        });
    }

    private Task SetNestedResourcesCollapsedAsync(List<string> parentKeys, bool collapsed) =>
        DisplayStore.SetResourcesCollapsedAsync(parentKeys, collapsed);

    private async Task SetGroupingAsync(ResourcePaneGrouping grouping)
    {
        ViewModel.Grouping = grouping;
        StateHasChanged();
        try
        {
            await Settings.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneGrouping, grouping.ToString());
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Resource pane grouping persistence stopped because the circuit disconnected.");
        }
    }

    private async Task ToggleCollapsedGroupAsync(string paneKey)
    {
        var (grouping, key) = SplitPaneKey(paneKey);
        await DisplayStore.ToggleGroupCollapsedAsync(grouping, key);
    }

    private void OnTagsChanged() => _ = InvokeAsync(() =>
    {
        if (ViewModel.IsLoaded)
        {
            ViewModel.UpdateResourceTagFilters();
        }
        StateHasChanged();
    });

    private IReadOnlyList<ResourcePaneFilter.FilterGroup> GetFilterGroups() =>
    [
        // Telemetry sources aren't resources, so they have no type, but they're listed with the resources. Their
        // option comes after the types, which include Parameter.
        new(ResourcePaneFilter.TypesGroupId, ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourcesResourceTypesHeader)], ViewModel.Filter.ResourceTypesToVisibility, r => [r.ResourceType],
            TrailingOptions:
            [
                new ResourcePaneFilter.FilterOption(
                    "telemetry-sources",
                    Loc[nameof(Resources.Layout.NavMenuTelemetrySourcesTab)],
                    () => ViewModel.TelemetryOnlyResources.Count,
                    () => ViewModel.ShowTelemetryOnlyResources,
                    SetTelemetrySourcesShownAsync)
            ]),
        new(ResourcePaneFilter.StatesGroupId, ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourcesResourceStatesHeader)],
            ViewModel.Filter.ResourceStatesToVisibility, r => [ResourceFilter.GetStateKey(r)], GetStateFilterLabel,
            Preset: ViewModel.OverviewStatusFilter is null ? null : ViewModel.Filter.IsStateVisible,
            BeforeValuesChange: ViewModel.FreezeOverviewStatusFilter,
            HideWhenEmpty: ResourceFilter.IsDerivedStateKey,
            GetTooltip: GetStateFilterTooltip,
            QualifyDuplicateLabel: QualifyStateFilterLabel),
        new(ResourcePaneFilter.TagsGroupId,
            Loc[nameof(Resources.Layout.NavMenuTagsTab)],
            ViewModel.Filter.ResourceTagsToVisibility,
            r => ViewModel.Filter.ResourceTagsByResource.GetValueOrDefault(r.DisplayName) ?? [string.Empty],
            key => string.IsNullOrEmpty(key) ? Loc[nameof(Resources.Layout.ResourcePaneUntaggedGroup)] : key)
    ];

    private string GetStateFilterLabel(string key)
    {
        var stateName = ResourceFilter.GetStateName(key);
        return ResourceStateViewModel.GetDerivedStateLabel(key) ?? (stateName.Length == 0
            ? ResourcesLoc[nameof(Resources.Resources.ResourceFilterOptionEmpty)].Value
            : stateName);
    }

    private string QualifyStateFilterLabel(string key, string label) =>
        ResourcesLoc[nameof(Resources.Resources.ResourceFilterStateWithOverviewStatus),
            label, ResourcesLoc[ResourceFilter.GetHealthBucket(key).GetLabelKey()]];

    private string? GetStateFilterTooltip(string key) =>
        key is ResourceFilter.ExitedNonZeroStateKey or ResourceFilter.FinishedNonZeroStateKey
            ? ResourcesLoc[nameof(Resources.Resources.ResourceFilterNonZeroExitCodeTooltip)].Value
            : null;

    [JSInvokable]
    public Task<bool> ReorderResourceAsync(string resourceName, string targetName, bool after) =>
        DashboardUIHelpers.DispatchCallbackErrorsAsync(ReorderResourceCoreAsync(resourceName, targetName, after), DispatchExceptionAsync);

    private async Task<bool> ReorderResourceCoreAsync(string resourceName, string targetName, bool after)
    {
        // Revalidate on the server: filters, grouping, or the resource tree can change during a drag.
        if (ViewModel.CanReorderResources &&
            ViewModel.ResourceByName.TryGetValue(resourceName, out var resource) &&
            ViewModel.ResourceByName.TryGetValue(targetName, out var target) &&
            ViewModel.MatchesResourceFilter(resource) && ViewModel.MatchesResourceFilter(target))
        {
            switch (await DisplayStore.MoveResourceAsync(resource, target, after, ViewModel.GetOrderableResources()))
            {
                case ResourceOrderMoveResult.Unchanged:
                    return false;
                case ResourceOrderMoveResult.Moved:
                    _orderStatus = string.Format(CultureInfo.CurrentCulture,
                        Loc[after ? nameof(Resources.Layout.ResourcePaneMovedAfter) : nameof(Resources.Layout.ResourcePaneMovedBefore)],
                        ViewModel.GetResourceName(resource), ViewModel.GetResourceName(target));
                    StateHasChanged();
                    return true;
            }
        }

        Logger.LogDebug("Rejected resource reorder from '{ResourceName}' to '{TargetName}' because the visible list changed or the resources aren't siblings.", resourceName, targetName);
        await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.ResourcePaneReorderUnavailable)]);
        return false;
    }

    // Collapsed state changes the pane's rows.
    private void OnDisplayChanged() => _ = InvokeAsync(() =>
    {
        if (_isDisposed)
        {
            return;
        }

        StateHasChanged();
    });

    [JSInvokable]
    public Task<bool> ReorderGroupAsync(string grouping, string groupKey, string targetKey, bool after) =>
        DashboardUIHelpers.DispatchCallbackErrorsAsync(ReorderGroupCoreAsync(grouping, groupKey, targetKey, after), DispatchExceptionAsync);

    private async Task<bool> ReorderGroupCoreAsync(string grouping, string groupKey, string targetKey, bool after)
    {
        var groups = ViewModel.CanReorderGroups && string.Equals(grouping, ViewModel.Grouping.ToString(), StringComparison.Ordinal)
            ? ViewModel.GetResourceGroups() : [];
        var group = groups.Find(group => StringComparers.ResourceName.Equals(ViewModel.GetGroupKey(group), groupKey));
        var target = groups.Find(group => StringComparers.ResourceName.Equals(ViewModel.GetGroupKey(group), targetKey));
        if (group is not null && target is not null)
        {
            switch (await DisplayStore.MoveGroupAsync(grouping, GetGroupOrderKey(group), GetGroupOrderKey(target), after, groups.Select(GetGroupOrderKey)))
            {
                case ResourceOrderMoveResult.Unchanged:
                    return false;
                case ResourceOrderMoveResult.Moved:
                    _orderStatus = string.Format(CultureInfo.CurrentCulture,
                        Loc[after ? nameof(Resources.Layout.ResourcePaneMovedAfter) : nameof(Resources.Layout.ResourcePaneMovedBefore)],
                        ViewModel.GetGroupName(group.Value), ViewModel.GetGroupName(target.Value));
                    StateHasChanged();
                    return true;
            }
        }

        Logger.LogDebug("Rejected group reorder from '{GroupKey}' to '{TargetKey}' because the grouping or visible list changed.", groupKey, targetKey);
        await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.ResourcePaneGroupReorderUnavailable)]);
        return false;
    }

    private async Task OnToggleCollapseAsync(string uniqueResourceName)
    {
        if (!ViewModel.ResourceByName.TryGetValue(uniqueResourceName, out var resource))
        {
            return;
        }

        await DisplayStore.ToggleResourceCollapsedAsync(resource.PersistentKey);
    }

    private async Task TogglePaneCollapsedAsync()
    {
        _isResourcePickerOpen = false;
        CancelPaneSelectionReveal();
        _animatedPaneNavigation = null;
        _animatePaneTransition = true;
        _isPaneCollapsed = _isPaneFullCanvas || !_isPaneCollapsed;
        _isPaneFullCanvas = false;
        ClearPaneActivity();
        await Settings.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, _isPaneCollapsed);
    }

    private void OpenDrawer() => _isDrawerOpen = true;

    private void CloseDrawer() => _isDrawerOpen = false;

    private void OnPaneFiltersReset()
    {
        // Resetting from the picker removes the focused button, so move focus to the search box beside it.
        if (_isResourcePickerOpen)
        {
            _focusResourcePaneSearch = true;
        }
    }

    private void ToggleResourcePicker()
    {
        _isResourcePickerOpen = !_isResourcePickerOpen;
        _focusResourcePaneSearch = _isResourcePickerOpen;
    }

    private void OnOverviewStatusFilterChanged()
    {
        if (ViewModel.OverviewStatusFilter is not null && !ViewportInformation.IsDesktop)
        {
            OpenDrawer();
            _focusResourcePaneSearch = true;
        }

        StateHasChanged();
    }

    private void OnHasPageHeaderTitleChanged()
    {
        if (!_isDisposed)
        {
            StateHasChanged();
        }
    }

    [JSInvokable]
    public Task OnResourcePickerClosedAsync() => InvokeAsync(() =>
    {
        if (_isDisposed || !_isResourcePickerOpen)
        {
            return;
        }

        _isResourcePickerOpen = false;
        StateHasChanged();
    });

    // The setting is shared with the pages' own show hidden resources option, so it's saved to the same session key.
    private async Task SetShowHiddenResourcesFromFilterAsync(bool value)
    {
        await SessionStorage.SetAsync(BrowserStorageKeys.ResourcesShowHiddenResources, value);
        ViewModel.ShowHiddenResources = value;
    }

    // Pages, such as the console logs menu, can also change the setting.
    private void OnShowHiddenResourcesChanged()
    {
        ViewModel.NotifyResourcesChanged();
        StateHasChanged();
    }

    private void OnSelectionUrlProviderChanged() => StateHasChanged();

    // A page, such as the overview's resource graph, selects resources as a click in the resource list does.
    private Task OnSelectionRequestedAsync(SelectionRequest request) => InvokeAsync(async () =>
    {
        if (_isDisposed)
        {
            return;
        }

        _isResourcePickerOpen &= request.KeepListPosition;
        await NavigateToSelectionAsync(request.ResourceNames, preserveSidebarScroll: request.KeepListPosition);
        StateHasChanged();
    });

    // The density is set in the settings panel, which isn't part of this layout.
    private void OnViewPreferencesChanged() => InvokeAsync(StateHasChanged);

    private bool IsCompact => ViewPreferences.Density == ResourceListDensity.Compact;

    // Relative ages remain current even when the resource itself has no updates.
    private async Task RefreshAgesPeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_isPaneCollapsed || _isPaneFullCanvas)
                {
                    await InvokeAsync(StateHasChanged).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private string? GetParentDescription(ResourceViewModel resource)
    {
        var parentName = resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName);
        if (string.IsNullOrEmpty(parentName))
        {
            return null;
        }

        var parent = ViewModel.ResourceByName.TryGetValue(parentName, out var value) ? ViewModel.GetResourceName(value) : parentName;
        return string.Format(CultureInfo.CurrentCulture, Loc[nameof(Dashboard.Resources.Layout.ResourcePaneChildOf)], parent);
    }

    private string? GetRelationshipDescription(ResourceViewModel resource, string type, string label)
    {
        // Relationship targets use logical display names, e.g. "catalogservice",
        // rather than replica IDs such as "catalogservice-mmdgfsxd". Keep that
        // logical scope: a dependency is not a claim about a particular replica.
        var names = GetRelationshipNames(resource, type);
        return names.Length == 0 ? null : string.Format(CultureInfo.CurrentCulture, Loc[label], string.Join(", ", names));
    }

    private static string[] GetRelationshipNames(ResourceViewModel resource, string type) =>
        resource.Relationships
            .Where(r => r.Type == type && !StringComparers.ResourceName.Equals(r.ResourceName, resource.DisplayName))
            .Select(r => r.ResourceName)
            .Distinct(StringComparers.ResourceName)
            .Order(StringComparers.ResourceName)
            .ToArray();

    private List<MenuButtonItem> GetPaneGroupMenuItems(string groupKey, string groupName, bool isTag) =>
        ResourceMenuBuilder.CreateGroupMenuItems(groupName, $"resource-pane-group-menu-header-{Guid.NewGuid():N}",
            isTag ? new Icons.Regular.Size16.Tag() : null,
            () => ViewModel.GetPaneGroupMembers(groupKey),
            (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
            (resource, command) => EventCallback.Factory.Create(this, () => ExecuteResourceCommandAsync(resource, command)).InvokeAsync(),
            selectAllItem: new MenuButtonItem
            {
                Text = Loc[nameof(Dashboard.Resources.Layout.ResourcePaneGroupSelectAll)],
                Icon = new Icons.Regular.Size16.SelectAllOn(),
                // Read the rows when the item is clicked because the group can change while its menu is open.
                OnClick = () => EventCallback.Factory.Create(this, () => SelectResourceGroupAsync(new MouseEventArgs(), ViewModel.GetPaneGroupRowNames(groupKey), groupKey)).InvokeAsync()
            });

    private Task ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command) =>
        DashboardCommandExecutor.ExecuteResourceActionAsync(resource, command, ViewModel.GetResourceName);

    private static string GetRowIconColor(string name, bool isUnavailable) =>
        isUnavailable
            ? "var(--colorNeutralForeground3)"
            : $"var(--resource-row-icon-forced-color, {ColorGenerator.Instance.GetColorVariableByKey(name)})";

    private RowHandlers GetRowHandlers(ResourceViewModel resource)
    {
        if (!_rowHandlers.TryGetValue(resource.Name, out var handlers))
        {
            handlers = new RowHandlers(this, resource.Name);
            _rowHandlers[resource.Name] = handlers;
        }

        return handlers;
    }

    private ResourcePaneRowModel GetPaneRowModel(ResourceViewModel resource, ResourceGridViewModel? row, IReadOnlyList<bool>? treeGuides)
    {
        var name = ViewModel.GetResourceName(resource);
        var isSelected = ViewModel.IsSelected(resource);
        var stateText = ResourceStateViewModel.GetStateViewModel(resource, ColumnsLoc).Text;
        var errorCount = ViewModel.GetUnviewedErrorCount(resource);
        var unavailableReason = GetResourceUnavailableReason(resource);

        return new ResourcePaneRowModel
        {
            Resource = resource,
            Row = row,
            TreeGuides = treeGuides,
            Name = name,
            Href = ViewModel.GetRowUrl(name),
            IsSelected = isSelected,
            AriaCurrent = GetRowAriaCurrent(isSelected),
            IsAllSelected = ViewModel.IsAllSelected,
            StateText = stateText,
            TypeLabel = GetResourceTypeLabel(resource),
            AccessibilityDescription = GetResourceAccessibilityDescription(resource, stateText, errorCount, unavailableReason),
            ErrorCount = errorCount,
            Urls = ResourceUrlHelpers.GetUrls(resource, includeInternalUrls: false, includeNonEndpointUrls: true),
            HasMultipleReplicas = ViewModel.IsReplica(resource),
            // The whole row is the drag source, so reordering doesn't need a separate grip.
            CanReorder = ViewModel.CanReorderResources && !resource.IsParameter,
            ReorderParentName = ViewModel.GetReorderParentName(resource),
            UnavailableReason = unavailableReason,
            IsHidden = resource.IsResourceHidden(showHiddenResources: false),
            IconColor = GetRowIconColor(name, unavailableReason is not null)
        };
    }

    private EventCallback<MouseEventArgs> GetTelemetryRowClick(string telemetryResourceName)
    {
        if (!_telemetryRowClicks.TryGetValue(telemetryResourceName, out var click))
        {
            click = EventCallback.Factory.Create<MouseEventArgs>(this, e => OnRowClickAsync(e, telemetryResourceName, TelemetrySectionKey));
            _telemetryRowClicks[telemetryResourceName] = click;
        }

        return click;
    }

    // The telemetry sources that have a row click handler, for tests.
    internal IReadOnlyCollection<string> TelemetryRowClickNames => _telemetryRowClicks.Keys;

    // Removes the handlers of resources and telemetry sources that no longer exist.
    private void PruneRowHandlers()
    {
        foreach (var name in _rowHandlers.Keys.Where(name => !ViewModel.ResourceByName.ContainsKey(name)).ToList())
        {
            _rowHandlers.Remove(name);
        }

        if (_telemetryRowClicks.Count > 0)
        {
            var telemetryNames = ViewModel.TelemetryOnlyResources.Select(resource => resource.Name).ToHashSet(StringComparers.ResourceName);
            foreach (var name in _telemetryRowClicks.Keys.Where(name => !telemetryNames.Contains(name)).ToList())
            {
                _telemetryRowClicks.Remove(name);
            }
        }
    }

    private string GetResourceTypeLabel(ResourceViewModel resource) => resource.GetResourceTypeDisplayName(ResourcesLoc);

    private string GetResourceAccessibilityDescription(ResourceViewModel resource, string stateText, int errorCount, string? unavailableReason)
    {
        List<string> descriptions = [stateText, GetResourceTypeLabel(resource)];
        if (unavailableReason is not null)
        {
            descriptions.Add(unavailableReason);
        }
        if (resource.HealthStatus is { } health)
        {
            descriptions.Add($"{ResourcesLoc[nameof(Resources.Resources.ResourcesDetailsHealthStateProperty)]}: {health.Humanize()}");
        }
        if (GetParentDescription(resource) is { } parent)
        {
            descriptions.Add(parent);
        }
        if (GetRelationshipDescription(resource, KnownRelationshipTypes.WaitFor, nameof(Resources.Layout.ResourcePaneDependsOn)) is { } dependencies)
        {
            descriptions.Add(dependencies);
        }
        if (GetRelationshipDescription(resource, KnownRelationshipTypes.Reference, nameof(Resources.Layout.ResourcePaneReferences)) is { } references)
        {
            descriptions.Add(references);
        }
        if (resource.IsResourceHidden(showHiddenResources: false))
        {
            descriptions.Add(ColumnsLoc[nameof(Columns.HiddenResourceIconTooltip)]);
        }
        if (errorCount > 0)
        {
            descriptions.Add(string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Layout.ResourcePaneUnviewedErrors)], errorCount));
        }

        return string.Join("; ", descriptions);
    }

    private List<string> GetTelemetrySignals(OtlpResource resource)
    {
        var availability = ViewModel.GetSignalAvailability(resource);
        List<string> signals = [];
        if (availability.HasLogs)
        {
            signals.Add(Loc[nameof(Resources.Layout.NavMenuStructuredLogsTab)]);
        }
        if (availability.HasTraces)
        {
            signals.Add(Loc[nameof(Resources.Layout.NavMenuTracesTab)]);
        }
        if (availability.HasMetrics)
        {
            signals.Add(Loc[nameof(Resources.Layout.NavMenuMetricsTab)]);
        }

        return signals;
    }

    private string GetTelemetryRowAccessibilityDescription(OtlpResource resource, string? unavailableReason)
    {
        var description = Loc[nameof(Resources.Layout.NavMenuTelemetrySourcesTab)].Value;
        var signals = GetTelemetrySignals(resource);
        if (signals.Count > 0)
        {
            description += $"; {string.Join(", ", signals)}";
        }
        if (unavailableReason is not null)
        {
            description += $"; {unavailableReason}";
        }

        return description;
    }

    private string? GetResourceUnavailableReason(ResourceViewModel resource)
    {
        // While the resource list fills the page, its content is closed and no tab is shown selected (see
        // RenderTabNavigation). CurrentTab is only kept for the next selection, so no row is unavailable for it.
        if (_isPaneFullCanvas)
        {
            return null;
        }

        if (resource.IsParameter)
        {
            // A parameter with telemetry named after it (see GetTelemetryResource) is like any other resource on the
            // telemetry pages.
            var telemetryResource = ViewModel.GetTelemetryResource(resource);
            return ViewModel.CurrentTab switch
            {
                ResourceTab.Console => Loc[nameof(Resources.Layout.ResourcePaneParameterNoConsoleLogs)].Value,
                ResourceTab.StructuredLogs or ResourceTab.Traces or ResourceTab.Metrics when telemetryResource is not null => GetTelemetryUnavailableReason(telemetryResource),
                ResourceTab.StructuredLogs => Loc[nameof(Resources.Layout.ResourcePaneParameterWithoutStructuredLogs)].Value,
                ResourceTab.Traces => Loc[nameof(Resources.Layout.ResourcePaneParameterWithoutTraces)].Value,
                ResourceTab.Metrics => Loc[nameof(Resources.Layout.ResourcePaneParameterWithoutMetrics)].Value,
                ResourceTab.Terminal => Loc[nameof(Resources.Layout.ResourcePaneParameterWithoutTerminal)].Value,
                _ => null
            };
        }

        return ViewModel.CurrentTab switch
        {
            ResourceTab.Parameters => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            ResourceTab.Terminal when !ViewModel.CanViewResourceTerminal(resource) => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            _ => GetTelemetryUnavailableReason(ViewModel.GetTelemetryResource(resource))
        };
    }

    // A telemetry source isn't part of the app model, so like a parameter it has no console logs or terminal. Choosing
    // it keeps the current page, which explains why it's empty (see ResourcesLayoutViewModel.GetSelectionUrl). Like the other
    // rows, it's never unavailable while the content is closed (see GetResourceUnavailableReason).
    private string? GetTelemetryRowUnavailableReason(OtlpResource resource) =>
        _isPaneFullCanvas ? null
        : ViewModel.CurrentTab switch
        {
            ResourceTab.Console => Loc[nameof(Resources.Layout.ResourcePaneTelemetrySourceNoConsoleLogs)].Value,
            ResourceTab.Terminal or ResourceTab.Parameters => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            _ => GetTelemetryUnavailableReason(resource)
        };

    private string? GetTelemetryUnavailableReason(OtlpResource? resource)
    {
        var availability = resource is not null ? ViewModel.GetSignalAvailability(resource) : default;

        return ViewModel.CurrentTab switch
        {
            ResourceTab.StructuredLogs when !availability.HasLogs => Loc[nameof(Resources.Layout.ResourcePaneNoStructuredLogs)].Value,
            ResourceTab.Traces when !availability.HasTraces => Loc[nameof(Resources.Layout.ResourcePaneNoTraces)].Value,
            ResourceTab.Metrics when !availability.HasMetrics => Loc[nameof(Resources.Layout.ResourcePaneNoMetrics)].Value,
            _ => null
        };
    }

    /// <summary>
    /// Gets the title for the page when nothing is selected.
    /// </summary>
    private string GetScopeTitle() =>
        Loc[DashboardClient.IsEnabled ? nameof(Resources.Layout.ResourceHeaderAllResources) : nameof(Resources.Layout.TelemetryHeaderAllSources)];

    // The header names what the page is scoped to: the parameters, a resource or telemetry source, a multi-selection, a
    // resource that wasn't found, or every resource.
    private HeaderContent GetHeaderContent()
    {
        if (ViewModel.CurrentTab == ResourceTab.Parameters)
        {
            return new HeaderContent(
                Loc[nameof(Resources.Layout.NavMenuParametersTab)],
                new ResourcesLayoutHeaderIcon(new Icons.Regular.Size20.Key(), Color.Default, Class: "neutral"));
        }

        if (ViewModel.SelectedResource is { } selected)
        {
            var selectedName = ViewModel.GetResourceName(selected);
            return new HeaderContent(
                selectedName,
                new ResourcesLayoutHeaderIcon(
                    ResourceIconHelpers.GetIconForResource(IconResolver, selected, IconSize.Size20),
                    Color.Custom,
                    ColorGenerator.Instance.GetColorVariableByKey(selectedName),
                    Resource: selected));
        }

        if (ViewModel.SelectedTelemetryOnlyResource is { } telemetryOnly)
        {
            return new HeaderContent(
                telemetryOnly.DisplayName,
                new ResourcesLayoutHeaderIcon(new Icons.Filled.Size20.DataUsage(), Color.Custom, ColorGenerator.Instance.GetColorVariableByKey(telemetryOnly.DisplayName)));
        }

        if (ViewModel.IsMultiSelection)
        {
            var selectedItemsAreParameters = ViewModel.SelectedItems.All(item => item.Resource is { IsParameter: true });
            var title = string.Format(
                CultureInfo.CurrentCulture,
                Loc[selectedItemsAreParameters
                    ? nameof(Resources.Layout.ResourceHeaderSelectedParameters)
                    : nameof(Resources.Layout.ResourceHeaderSelectedResources)],
                ViewModel.SelectedItems.Count);
            return new HeaderContent(
                title,
                new ResourcesLayoutHeaderIcon(selectedItemsAreParameters ? new Icons.Regular.Size20.Key() : new Icons.Regular.Size20.Stack(), Color.Primary));
        }

        if (ViewModel.SelectedResourceName is { } missingName && ViewModel.IsLoaded)
        {
            var replicas = ViewModel.GetReplacementReplicas(missingName);
            return new HeaderContent(
                missingName,
                new ResourcesLayoutHeaderIcon(new Icons.Regular.Size20.QuestionCircle(), Color.Default, Class: "neutral"),
                IsNotFound: true,
                // Select the replacements as a row click would, so a tab that can't show several resources, like the
                // terminal, moves to one that can.
                ReplacementHref: replicas.Count > 0 ? ViewModel.GetSelectionUrl(replicas.Select(replica => replica.Name).ToList()) : null,
                ReplacementText: replicas.Count > 0
                    ? string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Layout.ResourceHeaderShowReplacement)], replicas[0].DisplayName)
                    : null);
        }

        return new HeaderContent(
            GetScopeTitle(),
            new ResourcesLayoutHeaderIcon(new Icons.Regular.Size20.AppsList(), Color.Default, Class: "scope"));
    }

    // Sets the filter's "Telemetry sources" option (see GetFilterGroups).
    private async Task SetTelemetrySourcesShownAsync(bool shown)
    {
        if (ViewModel.StoredShowTelemetryOnlyResources == shown)
        {
            return;
        }

        ViewModel.StoredShowTelemetryOnlyResources = shown;
        // Remembered in the browser, as the toggle this option replaced was. The value lists the kinds shown, and
        // telemetry sources is the only one that can still be hidden (see where it's read).
        await Settings.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneKinds, shown ? TelemetrySourcesKind : string.Empty);

        // "All resources" covers telemetry sources only while they're listed, so pages showing all resources refresh.
        ViewModel.NotifyResourcesChanged();
    }

    private string GetPaneCountText(int resourceCount, int parameterCount, int telemetrySourceCount)
    {
        var resourceCountText = resourceCount > 0
            ? string.Format(CultureInfo.CurrentCulture,
                Loc[resourceCount == 1 ? nameof(Resources.Layout.ResourcePaneCountSingular) : nameof(Resources.Layout.ResourcePaneCountPlural)],
                resourceCount)
            : null;
        var parameterCountText = parameterCount > 0
            ? string.Format(CultureInfo.CurrentCulture,
                Loc[parameterCount == 1 ? nameof(Resources.Layout.ResourcePaneParameterCountSingular) : nameof(Resources.Layout.ResourcePaneParameterCountPlural)],
                parameterCount)
            : null;
        var telemetrySourceCountText = telemetrySourceCount > 0
            ? string.Format(CultureInfo.CurrentCulture,
                Loc[telemetrySourceCount == 1 ? nameof(Resources.Layout.TelemetryPaneCountSingular) : nameof(Resources.Layout.TelemetryPaneCountPlural)],
                telemetrySourceCount)
            : null;

        var counts = new[] { resourceCountText, parameterCountText, telemetrySourceCountText }
            .OfType<string>()
            .ToList();
        if (counts.Count == 0)
        {
            return string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Layout.ResourcePaneCountPlural)], 0);
        }

        return counts.Skip(1).Aggregate(
            counts[0],
            (combined, count) => string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Layout.ResourcePaneMixedCount)], combined, count));
    }

    /// <summary>
    /// Handles a click on a resource row. A click selects the resource, Ctrl+click (Cmd+click on macOS) adds or
    /// removes it from the selection, and Shift+click selects the range of rows between the last clicked row and
    /// this one.
    /// </summary>
    private async Task OnRowClickAsync(MouseEventArgs e, string resourceName, string sectionKey)
    {
        _isResourcePickerOpen &= e.ShiftKey || e.CtrlKey || e.MetaKey;
        IReadOnlyList<string> selection;
        if (e.ShiftKey && ViewModel.ExtendSelection(sectionKey, resourceName) is { } range)
        {
            selection = range;
        }
        else if (e.CtrlKey || e.MetaKey)
        {
            var toggled = ViewModel.GetToggleBaseSelection();
            if (toggled.RemoveAll(n => string.Equals(n, resourceName, StringComparisons.ResourceName)) == 0)
            {
                toggled.Add(resourceName);
            }

            selection = toggled;
            ViewModel.SelectionAnchor = new(resourceName, sectionKey);
        }
        else
        {
            selection = [resourceName];
            ViewModel.SelectionAnchor = new(resourceName, sectionKey);
        }

        await NavigateToSelectionAsync(selection, preserveSidebarScroll: e.ShiftKey || e.CtrlKey || e.MetaKey);
    }

    /// <summary>
    /// Handles a click on a group's header. A click expands or collapses the group. Modifier clicks select like they do
    /// on a row, with the header standing for all of the group's resources.
    /// </summary>
    private Task OnResourceGroupHeaderClickAsync(MouseEventArgs e, string groupKey, List<string> groupResourceNames) =>
        e.ShiftKey || e.CtrlKey || e.MetaKey
            ? SelectResourceGroupAsync(e, groupResourceNames, groupKey)
            : ToggleCollapsedGroupAsync(groupKey);

    /// <summary>
    /// Selects a group's resources. Ctrl+click (Cmd+click on macOS) adds them to or removes them from the selection, and
    /// Shift+click extends the selection from the last clicked row through the whole group.
    /// </summary>
    private async Task SelectResourceGroupAsync(MouseEventArgs e, List<string> groupResourceNames, string groupKey)
    {
        _isResourcePickerOpen &= e.ShiftKey || e.CtrlKey || e.MetaKey;
        if (groupResourceNames.Count == 0)
        {
            return;
        }

        if (e.ShiftKey && ViewModel.ExtendSelection(groupKey) is { } range)
        {
            await NavigateToSelectionAsync(range, preserveSidebarScroll: true);
            return;
        }

        var selection = ViewModel.GetGroupSelection(groupResourceNames, toggle: e.CtrlKey || e.MetaKey);
        // Like a row, the clicked group anchors the next range at its own last row, not at whatever the selection ends with.
        ViewModel.SelectionAnchor = new(groupResourceNames[^1], groupKey);
        await NavigateToSelectionAsync(selection, preserveSidebarScroll: e.ShiftKey || e.CtrlKey || e.MetaKey);
    }

    private async Task OnAllResourcesClickAsync()
    {
        _isResourcePickerOpen = false;
        var uri = NavigationManager.ToAbsoluteUri(NavigationManager.Uri);
        var path = NavigationManager.ToBaseRelativePath(uri.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(uri.Query);
        // A direct detail link can also have no resource selection. Preserve the URL only
        // for top-level tab content, not a trace detail or a meter/instrument view.
        var reopenCurrentContent = ViewModel.IsAllSelected &&
            string.Equals(path.TrimEnd('/'), ResourceNavigation.GetTabUrl(ViewModel.CurrentTab, []).TrimStart('/'), StringComparisons.UrlPath) &&
            (ViewModel.CurrentTab != ResourceTab.Metrics || query["meter"] is null && query["instrument"] is null);
        ViewModel.SelectionAnchor = null;
        var wasFullCanvas = _isPaneFullCanvas;

        // Remember the cleared selection so entering the overview later doesn't select a resource again.
        await SetStoredSelectionAsync([]);

        // On a narrow layout the list is a drawer over the page, and choosing a row closes it. From the home page
        // the navigation below leaves the table for the overview of all resources.
        SetResourceListVisible(false);
        if (!reopenCurrentContent)
        {
            var url = DashboardClient.IsEnabled && ViewModel.CurrentTab == ResourceTab.Overview ? DashboardUrls.ResourceListUrl() : ViewModel.GetSelectionUrl([]);
            _dockingNavigation = wasFullCanvas ? NavigationManager.ToAbsoluteUri(url).AbsoluteUri : null;
            NavigationManager.NavigateTo(url);
        }
    }

    private async Task NavigateToSelectionAsync(IReadOnlyList<string> resourceNames, bool preserveSidebarScroll)
    {
        if (resourceNames.Count == 0)
        {
            // Clear the remembered selection before Overview can restore it during navigation.
            await SetStoredSelectionAsync(resourceNames);
        }

        var url = ViewModel.GetSelectionUrl(resourceNames);
        var location = NavigationManager.ToAbsoluteUri(url).AbsoluteUri;
        _animatedPaneNavigation = _isPaneFullCanvas && resourceNames.Count == 1 ? location : null;
        _resourcePickerSelectionLocation = _isResourcePickerOpen ? location : null;
        _selectionAnchorLocation = location;
        // Modifier selection is an edit in the current list, not a request to reveal its first selected row.
        _preserveSidebarScrollLocation = preserveSidebarScroll && ViewportInformation.IsDesktop && !_isPaneCollapsed && !_isPaneFullCanvas
            ? location
            : null;
        NavigationManager.NavigateTo(url);
    }

    private string? GetRowAriaCurrent(bool isSelected) => isSelected ? (ViewModel.IsMultiSelection ? "true" : "page") : null;

    private static string GetTabId(ResourceTab tab) => $"tab-{tab}";

    // Goes home as the brand does, which clears the stored selection.
    private Task GoHomeAsync()
    {
        if (MainLayout is { } mainLayout)
        {
            return mainLayout.GoToAllResourcesAsync();
        }

        NavigationManager.NavigateTo(DashboardUrls.HomeUrl());
        return Task.CompletedTask;
    }

    // A plain click on a tab is handled here rather than by the browser, which the script stops from following the
    // link (see registerTabOverflow in ResourcesLayout.razor.js): a tab chosen while home loads waits for it, and leaving
    // home's resource list docks it. A click with Ctrl, Shift, Alt or Cmd opens the link in a new browser tab or window
    // instead, and a middle click doesn't raise a click at all.
    private Task OnTabClickAsync(MouseEventArgs e, ResourceTab tab)
    {
        // The current tab is already showing, unless home's resource list covers it: choosing it then opens its content.
        if (!IsPlainClick(e) || (tab == ViewModel.CurrentTab && !IsResourceListShownAsHome && _homeNavigation is null))
        {
            return Task.CompletedTask;
        }

        return OpenTabAsync(tab);
    }

    private static bool IsPlainClick(MouseEventArgs e) => e.Button == 0 && !e.CtrlKey && !e.ShiftKey && !e.AltKey && !e.MetaKey;

    private Task NavigateToTabAsync(string href)
    {
        if (_isPaneFullCanvas)
        {
            // Reveal the destination as soon as navigation starts, even if its page is
            // slow to render or the current tab's menu item doesn't change the URL.
            SetResourceListVisible(false);
        }

        // Every tab choice navigates immediately, so rapidly switching tabs creates a history entry for each
        // intermediate tab. People are unlikely to switch tabs that rapidly in real use, and holding back
        // choices until each page renders to coalesce them is too complicated to be worth it.
        // Every tab choice navigates immediately, so rapidly switching tabs creates a history entry for each
        // intermediate tab. People are unlikely to switch tabs that rapidly in real use, and holding back
        // choices until each page renders to coalesce them is too complicated to be worth it.
        NavigationManager.NavigateTo(href);

        return Task.CompletedTask;
    }

    private IEnumerable<TabItem> GetTabs()
    {
        if (ViewModel.CurrentTab == ResourceTab.Parameters)
        {
            yield return CreateTab(ResourceTab.Parameters, Loc[nameof(Resources.Layout.NavMenuParametersTab)], new Icons.Regular.Size24.Key(), isVisible: true);
            yield break;
        }

        // Tabs that don't apply are returned hidden rather than left out, so the menus and the strip agree on them.
        var errorCount = ViewModel.SelectedItems.Sum(i => i.Resource is { } r ? ViewModel.GetUnviewedErrorCount(r) : 0);
        // Overview stays for a resource that isn't known, such as a replica that was replaced: its page says the
        // resource wasn't found, and the tab is the way back to it from the resource's other pages. Console logs come
        // from the app host, so a dashboard without one has no console.
        yield return CreateTab(ResourceTab.Overview, Loc[nameof(Resources.Layout.ResourceTabOverview)], new Icons.Regular.Size24.Board(),
            isVisible: true);
        yield return CreateTab(ResourceTab.Console, Loc[nameof(Resources.Layout.NavMenuConsoleLogsTab)], new Icons.Regular.Size24.SlideText(),
            isVisible: DashboardClient.IsEnabled);
        // Shown whenever any resource has a terminal, not only when the selection does, so the navigation doesn't
        // shift as the selection changes. Without a terminal in the selection it opens the Terminals page instead.
        yield return CreateTab(ResourceTab.Terminal, Loc[nameof(Resources.Layout.NavMenuTerminalsTab)], new Icons.Regular.Size20.WindowConsole(),
            isVisible: ViewModel.HasViewableResourceTerminal || ViewModel.CurrentTab == ResourceTab.Terminal);
        yield return CreateTab(ResourceTab.StructuredLogs, StructuredLogsLoc[nameof(Resources.StructuredLogs.StructuredLogsHeader)], new Icons.Regular.Size24.SlideTextSparkle(),
            isVisible: true, errorCount);
        yield return CreateTab(ResourceTab.Traces, Loc[nameof(Resources.Layout.NavMenuTracesTab)], new Icons.Regular.Size24.GanttChart(),
            isVisible: true);
        yield return CreateTab(ResourceTab.Metrics, Loc[nameof(Resources.Layout.NavMenuMetricsTab)], new Icons.Regular.Size24.ChartMultiple(),
            isVisible: true);

        TabItem CreateTab(ResourceTab tab, string text, Icon icon, bool isVisible, int errorCount = 0)
        {
            // Tabs are never disabled. A tab that doesn't apply to the selection still navigates, and the page explains why it is empty.
            return new TabItem(tab, text, icon, isVisible, ViewModel.GetTabUrl(tab), errorCount, ViewModel.IsTabAvailable(tab));
        }
    }

    // The strip shows only the visible tabs. A plain click on one is handled by OnTabClickAsync.
    private List<ResourceTabNavigationItem> GetTabNavigationItems(IEnumerable<TabItem> tabs, ResourceTab? activeTab) =>
        tabs.Where(tab => tab.IsVisible)
            .Select(tab => new ResourceTabNavigationItem(
                GetTabId(tab.Tab),
                tab.Text,
                tab.Icon,
                tab.Href,
                tab.ErrorCount,
                tab.IsAvailable,
                IsActive: tab.Tab == activeTab,
                EventCallback.Factory.Create<MouseEventArgs>(this, e => OnTabClickAsync(e, tab.Tab))))
            .ToList();

    // Opens a tab chosen from the strip, one of its menus or the narrow layout's navigation menu. It waits for a home
    // navigation in flight, and its URL is worked out when it's chosen: the strip and menus can have been rendered for
    // the selection before home's.
    private Task OpenTabAsync(ResourceTab tab)
    {
        if (_homeNavigation is not null)
        {
            // Home is loading. Open this tab once it has, for home's selection (see OnParametersSetAsync).
            _tabAfterHome = tab;
            return Task.CompletedTask;
        }

        return GetTabs().FirstOrDefault(t => t.Tab == tab && t.IsVisible)?.Href is { } href
            ? NavigateToTabAsync(href)
            : Task.CompletedTask;
    }

    // Mirrors GetTabs() as a dropdown for when the tab row no longer fits and would otherwise need its own horizontal
    // scrollbar (see the "resource-tabs-nav" container query in the stylesheet).
    private IList<MenuButtonItem> GetTabMenuItems()
    {
        var items = new List<MenuButtonItem>();

        foreach (var tab in GetTabs())
        {
            if (!tab.IsVisible)
            {
                continue;
            }

            items.Add(new MenuButtonItem
            {
                Id = $"{GetTabId(tab.Tab)}-menu-item",
                Class = "resource-tab-menu-item",
                Text = tab.Text,
                StartIcon = tab.Icon,
                Role = MenuItemRole.Radio,
                // Like the tab strip, the menu shows no current view while the content is closed.
                Checked = tab.Tab == ViewModel.CurrentTab && !IsResourceListShownAsHome,
                Tooltip = tab.IsAvailable ? null : Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
                OnClick = () => OpenTabAsync(tab.Tab)
            });
        }

        return items;
    }

    // A narrow layout has no room for the tab strip, so home and the views are listed at the top of the main
    // navigation menu instead (see MainLayout.SetPageNavMenuEntries). The menu evaluates this each time it renders, so it
    // shows the current selection's views. Without the resource service there's no home to go to (see IsResourceListHome).
    internal IEnumerable<MobileNavMenuEntry> GetMobileNavMenuEntries()
    {
        if (DashboardClient.IsEnabled)
        {
            var homeIsActive = IsResourceListShownAsHome;
            yield return new MobileNavMenuEntry(
                nameof(Resources.Layout.ResourceTabHome),
                Loc[nameof(Resources.Layout.ResourceTabHome)],
                () => homeIsActive || _homeNavigation is not null ? Task.CompletedTask : GoHomeAsync(),
                new Icons.Regular.Size24.Home(),
                ActiveIcon: new Icons.Filled.Size24.Home(),
                IsActive: homeIsActive);
        }

        foreach (var tab in GetTabs())
        {
            if (!tab.IsVisible)
            {
                continue;
            }

            // Like the tab strip, no view is current while home's resource list covers the content.
            var isActive = tab.Tab == ViewModel.CurrentTab && !IsResourceListShownAsHome;
            yield return new MobileNavMenuEntry(
                GetTabId(tab.Tab),
                tab.Text,
                () => isActive && _homeNavigation is null ? Task.CompletedTask : OpenTabAsync(tab.Tab),
                tab.Icon,
                IsActive: isActive,
                ErrorCount: tab.ErrorCount);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        _cts.Cancel();
        _subscribedMainLayout?.HomeNavigationStarting -= OnHomeNavigationStarting;
        _subscribedMainLayout?.ClearPageNavMenuEntries(_mobileNavMenuEntries);
        TagStore.Changed -= OnTagsChanged;
        ViewPreferences.Changed -= OnViewPreferencesChanged;
        DisplayStore.Changed -= OnDisplayChanged;
        ViewModel.ShowHiddenResourcesChanged -= OnShowHiddenResourcesChanged;
        ViewModel.SelectionUrlProviderChanged -= OnSelectionUrlProviderChanged;
        ViewModel.SelectionRequested -= OnSelectionRequestedAsync;
        ViewModel.OverviewStatusFilterChanged -= OnOverviewStatusFilterChanged;
        ViewModel.HasPageHeaderTitleChanged -= OnHasPageHeaderTitleChanged;
        _unviewedErrorLogsSubscription?.Dispose();
        _telemetryResourcesSubscription?.Dispose();
        _paneActivitySubscription?.Dispose();
        await TaskHelpers.WaitIgnoreCancelAsync(_resourceSubscriptionTask);
        await TaskHelpers.WaitIgnoreCancelAsync(_ageRefreshTask);
        await TaskHelpers.WaitIgnoreCancelAsync(_paneActivityTimerTask);
        await TaskHelpers.WaitIgnoreCancelAsync(_paneActivityRefreshTask);
        _cts.Dispose();

        if (_jsModule is { } module)
        {
            try
            {
                await module.InvokeVoidAsync("unregisterPaneResizer", _layoutElement);
                await module.InvokeVoidAsync("unregisterPaneInteractions", _layoutElement);
                await module.InvokeVoidAsync("unregisterResourcePicker", _layoutElement);
                await module.InvokeVoidAsync("cancelPaneSelectionReveal", _layoutElement);
                await module.InvokeVoidAsync("unregisterTabOverflow", _tabOverflowRegistrationId);
                await module.InvokeVoidAsync("unregisterRouteTransitions", _layoutElement);
            }
            catch (JSDisconnectedException)
            {
                // The circuit is gone, so the browser has already discarded the handlers.
            }

            await JSInteropHelpers.SafeDisposeAsync(module);
        }

        _selfRef?.Dispose();
    }

    private sealed record TabItem(ResourceTab Tab, string Text, Icon Icon, bool IsVisible, string Href, int ErrorCount, bool IsAvailable);

    private sealed record HeaderContent(string Title, ResourcesLayoutHeaderIcon Icon, bool IsNotFound = false, string? ReplacementHref = null, string? ReplacementText = null);

    /// <summary>
    /// The event handlers of a resource's row. They're created once per resource and reused by every render, so Blazor
    /// sees unchanged handlers and skips re-rendering the row. Each handler resolves the current resource by its unique
    /// name when it runs. The name a row shows, and selects, is its display name unless another resource shares it, and
    /// a display name can equal another resource's unique name, so it can't be used to find the resource.
    /// </summary>
    private sealed class RowHandlers
    {
        private const int MaxCachedSectionClicks = 32;
        private readonly ResourcesLayout _layout;
        private readonly string _resourceName;
        // A resource with several tags has a row, and so a click handler, in each of their groups.
        private readonly Dictionary<string, EventCallback<MouseEventArgs>> _clicks = new(StringComparer.OrdinalIgnoreCase);

        public RowHandlers(ResourcesLayout layout, string uniqueResourceName)
        {
            _layout = layout;
            _resourceName = uniqueResourceName;
            ToggleCollapse = EventCallback.Factory.Create<MouseEventArgs>(layout, () => layout.OnToggleCollapseAsync(uniqueResourceName));
        }

        public EventCallback<MouseEventArgs> ToggleCollapse { get; }

        public EventCallback<MouseEventArgs> Click(string sectionKey)
        {
            if (!_clicks.TryGetValue(sectionKey, out var callback))
            {
                // Sections come and go with tag edits and custom states, and a resource rarely has a row in more than a
                // few at once. Start over rather than keep every section it was ever in. A callback that's still
                // rendered keeps working because it finds the resource when it runs, and the next render replaces it.
                if (_clicks.Count >= MaxCachedSectionClicks)
                {
                    _clicks.Clear();
                }

                callback = EventCallback.Factory.Create<MouseEventArgs>(_layout, e =>
                    _layout.ViewModel.ResourceByName.TryGetValue(_resourceName, out var resource)
                        ? _layout.OnRowClickAsync(e, _layout.ViewModel.GetResourceName(resource), sectionKey)
                        : Task.CompletedTask);
                _clicks[sectionKey] = callback;
            }

            return callback;
        }
    }
}

// Keep these types outside ResourcesLayout. [Layout(typeof(ResourcesLayout))] roots nested types for trimming,
// which also roots reflection-based members inherited by enums and delegates.

internal delegate string SelectionUrlProvider(string? routeResourceName, IReadOnlyList<string> resourceNames, bool sameScope);

internal enum ResourcePaneGrouping
{
    None,
    Tags,
    ResourceType,
    State
}
