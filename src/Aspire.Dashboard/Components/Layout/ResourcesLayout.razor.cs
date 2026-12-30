// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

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
    private const string ResourcesSectionKey = "section:resources";
    private const string ParametersSectionKey = "section:parameters";
    private const string TelemetrySectionKey = "section:telemetry";

    // The tab shown for each route's first path segment. Any other route shows Overview.
    private static readonly Dictionary<string, ResourceTab> s_tabsByBasePath = new(StringComparers.UrlPath)
    {
        [DashboardUrls.ResourceOverviewBasePath] = ResourceTab.Overview,
        [DashboardUrls.ParametersBasePath] = ResourceTab.Parameters,
        [DashboardUrls.ConsoleLogBasePath] = ResourceTab.Console,
        [DashboardUrls.TerminalsBasePath] = ResourceTab.Terminal,
        [DashboardUrls.StructuredLogsBasePath] = ResourceTab.StructuredLogs,
        [DashboardUrls.TracesBasePath] = ResourceTab.Traces,
        [DashboardUrls.MetricsBasePath] = ResourceTab.Metrics,
    };

    // Routes whose pages cross-fade when switching between them, mapped to the data-resource-tab value each page
    // renders. Parameters isn't one of the tab strip's views, so it doesn't animate.
    private static readonly Dictionary<string, string> s_transitionTabsByBasePath = s_tabsByBasePath
        .Where(route => route.Value != ResourceTab.Parameters)
        .ToDictionary(route => route.Key, route => route.Value.ToString());

    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    private ResourcePaneGrouping _grouping;
    private readonly CancellationTokenSource _cts = new();
    private readonly ResourceFilter _filter = new();
    private (ResourceTab Tab, SelectionUrlProvider Provider)? _selectionUrlProvider;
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
    // Resources whose display name is shared by another resource, such as replicas, are shown by their unique name.
    // The set is rebuilt lazily when the resources change, so resolving a name doesn't scan every resource.
    private DuplicateDisplayNames _duplicateDisplayNames = new(Version: -1, Names: new(StringComparers.ResourceName));
    private int _resourceVersion;

    private Task? _resourceSubscriptionTask;
    private Task? _ageRefreshTask;
    private Subscription? _unviewedErrorLogsSubscription;
    private Subscription? _telemetryResourcesSubscription;
    private Dictionary<ResourceKey, int>? _unviewedErrorCounts;
    private Dictionary<string, OtlpResource> _telemetryResourcesByName = new(StringComparers.ResourceName);
    private Dictionary<ResourceKey, ResourceSignalAvailability> _resourceSignalAvailability = [];
    private List<TelemetryOnlyResource> _telemetryOnlyResources = [];
    private bool _isLoaded;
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
    internal HealthBucket? OverviewStatusFilter => _filter.StatusPreset;
    // Null until the saved filter loads or the user makes a choice. The pane shows all sources by default.
    private bool? _showTelemetryOnlyResources;
    private bool ShowTelemetryOnlyResources => _showTelemetryOnlyResources ?? true;
    // The name telemetry sources are stored under in BrowserStorageKeys.ResourcePaneKinds.
    private const string TelemetrySourcesKind = "TelemetrySources";
    private bool _pendingLandingRedirect;
    private string? _persistedPaneMode;
    private bool _hasLocation;
    private string? _lastLocation;
    // Set when the sidebar should scroll to the selection the next time it can.
    private bool _revealSidebarSelection = true;
    private string? _preserveSidebarScrollLocation;
    private bool _isDisposed;
    private IReadOnlyList<string> _selectedResourceNames = [];
    private List<SelectedResourceItem> _selectedItems = [];
    private SelectionAnchor? _selectionAnchor;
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
    public required ILocalStorage LocalStorage { get; init; }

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

    /// <summary>
    /// Gets a value indicating whether the initial resource snapshot has been received.
    /// </summary>
    internal bool IsLoaded => _isLoaded;

    /// <summary>
    /// Gets the tab of the current page.
    /// </summary>
    internal ResourceTab CurrentTab { get; private set; }

    /// <summary>
    /// Gets the names of the resources selected in the resource list, in selection order. The list is empty when no
    /// resource is selected, in which case telemetry pages show data from every resource.
    /// </summary>
    internal IReadOnlyList<string> SelectedResourceNames => _selectedResourceNames;

    /// <summary>
    /// Gets a value indicating whether more than one resource is selected. A telemetry source's service name selects
    /// every instance of it, so one selected name can select several sources.
    /// </summary>
    internal bool IsMultiSelection => _selectedItems.Count > 1;

    /// <summary>
    /// Gets the resource name when exactly one resource is selected, otherwise <c>null</c>.
    /// </summary>
    internal string? SelectedResourceName => _selectedResourceNames.Count == 1 ? _selectedResourceNames[0] : null;

    /// <summary>
    /// The name of the section in the desktop tabs row where tab pages render their filter controls.
    /// </summary>
    internal const string TabToolbarSectionName = "resource-tab-toolbar";

    /// <summary>
    /// The name of the section where the current page renders actions beside the resource title.
    /// </summary>
    internal const string HeaderActionsSectionName = "resource-header-actions";

    /// <summary>
    /// The name of the section where the current page renders status in the desktop workspace footer.
    /// </summary>
    internal const string FooterStatusSectionName = "resource-footer-status";

    /// <summary>
    /// The name of the section where a page renders its own title, such as breadcrumbs, in place of the resource
    /// title on desktop. The layout only renders it while a page has called <see cref="SetHasPageHeaderTitle"/>.
    /// </summary>
    internal const string PageHeaderTitleSectionName = "resource-page-header-title";

    private bool _hasPageHeaderTitle;

    /// <summary>
    /// Sets whether the current page fills <see cref="PageHeaderTitleSectionName"/>. A section outlet can't report
    /// whether it has content, so the page tells the layout to show its title instead of the resource title.
    /// </summary>
    internal void SetHasPageHeaderTitle(bool value)
    {
        if (!_isDisposed && _hasPageHeaderTitle != value)
        {
            _hasPageHeaderTitle = value;
            StateHasChanged();
        }
    }

    /// <summary>
    /// Gets the app model resource that matches <see cref="SelectedResourceName"/>, if any.
    /// </summary>
    internal ResourceViewModel? SelectedResource { get; private set; }

    /// <summary>
    /// Gets the app model resources of a multi-resource selection. Selected resources that only send telemetry are
    /// not included.
    /// </summary>
    internal IEnumerable<ResourceViewModel> SelectedResources => _selectedItems.Select(i => i.Resource).OfType<ResourceViewModel>();

    /// <summary>
    /// Gets a value indicating whether resources are selected and all of them are parameters. A selection that also
    /// includes a telemetry source, or a name that doesn't match a resource, isn't parameter-only.
    /// </summary>
    internal bool IsParameterOnlySelection => _selectedItems.Count > 0 && _selectedItems.All(i => i.Resource is { IsParameter: true });

    /// <summary>
    /// Gets a value indicating whether resources are selected and all of them are telemetry sources. A selection that
    /// also includes an app model resource, or a name that doesn't match a resource, isn't telemetry-only.
    /// </summary>
    internal bool IsTelemetryOnlySelection => _selectedItems.Count > 0 && _selectedItems.All(i => i.TelemetryOnly is not null);

    /// <summary>
    /// Gets a value indicating whether resources are selected and none of them write console logs, because each is a
    /// parameter or a telemetry source.
    /// </summary>
    internal bool IsSelectionWithoutConsoleLogs => _selectedItems.Count > 0 && _selectedItems.All(i => i.Resource is { IsParameter: true } || i.TelemetryOnly is not null);

    /// <summary>
    /// Gets a value indicating whether resources have loaded and the one selected name matches no resource or
    /// telemetry source. The resource header reports the same state.
    /// </summary>
    internal bool IsSelectedResourceNotFound => _isLoaded && _selectedItems is [{ Resource: null, TelemetryOnly: null }];

    internal IReadOnlyList<string> AvailableResourceTags => TagStore.GetAllTags(_resourceByName.Values);

    internal ConcurrentDictionary<string, ResourceViewModel> ResourceByName => _resourceByName;

    /// <summary>
    /// Raised on the renderer's synchronization context after resources change, so pages that display data owned by
    /// the layout (such as the resource overview) can refresh.
    /// </summary>
    internal event Action? ResourcesChanged;

    /// <summary>
    /// Raised on the renderer's synchronization context after <see cref="OverviewStatusFilter"/> changes. The layout is a
    /// fixed cascading value, so rendering it doesn't refresh the overview's selected status.
    /// </summary>
    internal event Action? OverviewStatusFilterChanged;

    protected override async Task OnInitializedAsync()
    {
        // Switching between the live view and a recording, including restoring one when the dashboard opens,
        // re-creates the page and can dispose this layout while it's still initializing. Capture the token before
        // the first await: DisposeAsync cancels and then disposes the source, after which its Token throws.
        var cancellationToken = _cts.Token;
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

        _unviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();
        UpdateTelemetryOnlyResources();

        // Pane keys share one local-storage snapshot. Start the other independent reads first so they
        // overlap that snapshot instead of waiting until each pane key has been applied.
        var viewPreferencesTask = ViewPreferences.EnsureLoadedAsync();
        var showHiddenResourcesTask = SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowHiddenResources);
        // The display store's order and collapsed state share one storage snapshot. When the AppHost client is
        // already connected, the application name that scopes collapsed state is known now, so that snapshot joins
        // the initial storage wave. Otherwise it's read once the client connects.
        var settingsLoaded = DashboardClient.IsEnabled
            ? Task.WhenAll(TagStore.EnsureLoadedAsync(), DisplayStore.EnsureLoadedAsync())
            : DisplayStore.EnsureLoadedAsync();

        var panePreferences = await LocalStorage.ReadSnapshotAsync([
            BrowserStorageKeys.ResourcePaneCollapsed,
            BrowserStorageKeys.ResourcePaneWidth,
            BrowserStorageKeys.ResourcePaneMode,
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
        // The URL selects the mode when navigating from the main navigation. Other resource URLs, such as a row's
        // link, don't include it, so the last mode is remembered.
        var paneModeResult = panePreferences.GetUnprotected<string>(BrowserStorageKeys.ResourcePaneMode);
        if (paneModeResult.Success)
        {
            _persistedPaneMode = paneModeResult.Value;
        }
        if (DashboardClient.IsEnabled && paneModeResult.Success && Enum.TryParse<ResourcePaneMode>(paneModeResult.Value, ignoreCase: true, out var storedPaneMode))
        {
            // Migrate the former Tags navigation view to the resource pane's grouping preference.
            _grouping = storedPaneMode == ResourcePaneMode.Tags ? ResourcePaneGrouping.Tags : ResourcePaneGrouping.None;
            PaneState.SetMode(ResourcePaneMode.Resources);
        }
        var groupingResult = panePreferences.GetUnprotected<string>(BrowserStorageKeys.ResourcePaneGrouping);
        if (groupingResult.Success && Enum.TryParse<ResourcePaneGrouping>(groupingResult.Value, out var grouping) && Enum.IsDefined(grouping))
        {
            _grouping = grouping;
        }
        else if (_grouping == ResourcePaneGrouping.Tags)
        {
            await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneGrouping, _grouping.ToString());
        }
        await viewPreferencesTask;
        // A comma-separated list of the kinds of items the pane lists, such as "Resources,Parameters,TelemetrySources".
        // The pane used to have a toggle for each kind. Resources and parameters are now always listed (the filter's
        // types narrow them down), so only the telemetry sources entry still counts.
        if (_showTelemetryOnlyResources is null)
        {
            var kindsResult = panePreferences.GetUnprotected<string>(BrowserStorageKeys.ResourcePaneKinds);
            _showTelemetryOnlyResources = !kindsResult.Success || kindsResult.Value is not { } storedKinds ||
                storedKinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(TelemetrySourcesKind, StringComparer.Ordinal);
        }
        await ApplyPaneModeFromLocationAsync(_lastLocation);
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
            _filter.ShowHiddenResources = showHiddenResources.Value;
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
                if (_isDisposed || (_unviewedErrorCounts is { } current && current.Count == counts.Count &&
                    counts.All(pair => current.TryGetValue(pair.Key, out var previous) && previous == pair.Value)))
                {
                    return;
                }

                _unviewedErrorCounts = counts;
                StateHasChanged();
            });
        });
        // The counts could have changed after they were first read and before the subscription was added.
        _unviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();

        _telemetryResourcesSubscription = TelemetryRepository.OnNewResources(async () =>
        {
            await InvokeAsync(() =>
            {
                UpdateTelemetryOnlyResources();
                // Standalone, this is the only callback: removed telemetry sources must drop their row handlers here.
                PruneRowHandlers();
                UpdateSelection();
                QueuePaneActivityRefresh();
                StateHasChanged();
                ResourcesChanged?.Invoke();
            });
        });
        _paneActivitySubscription = TelemetryRepository.OnNewTraces(null, SubscriptionType.Other, () =>
            InvokeAsync(() => QueuePaneActivityRefresh()));

        // Standalone resources come from OTLP. The disabled AppHost client cannot be awaited or subscribed to.
        if (!DashboardClient.IsEnabled)
        {
            // Wait for the collapsed state before showing telemetry sources, so a collapsed section doesn't open first.
            await settingsLoaded;
            _isLoaded = true;
            UpdateTelemetryOnlyResources();
            UpdateSelection();
            ResourcesChanged?.Invoke();
            return;
        }

        // Wait for stored tags, order and collapsed state before showing resources, so the list doesn't first appear in another arrangement.
        await settingsLoaded;
        var (snapshot, subscription) = await DataSource.ResourceRepository.SubscribeResourcesAsync(cancellationToken);
        foreach (var resource in snapshot)
        {
            UpsertResource(resource);
        }
        UpdateResourceTagFilters();

        _isLoaded = true;
        UpdateTelemetryOnlyResources();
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
                        UpsertResource(resource);
                    }
                    else if (changeType == ResourceViewModelChangeType.Delete)
                    {
                        _resourceByName.TryRemove(resource.Name, out _);
                        Interlocked.Increment(ref _resourceVersion);
                    }
                }

                await InvokeAsync(async () =>
                {
                    UpdateResourceTagFilters();
                    UpdateTelemetryOnlyResources();
                    // After the telemetry sources are refreshed, so both kinds of row handlers are pruned against
                    // the current rows.
                    PruneRowHandlers();
                    UpdateSelection();
                    await TryRedirectLandingAsync();
                    StateHasChanged();
                    ResourcesChanged?.Invoke();
                });
            }
        });

        ResourcesChanged?.Invoke();
    }

    private void UpsertResource(ResourceViewModel resource)
    {
        _resourceByName[resource.Name] = resource;
        Interlocked.Increment(ref _resourceVersion);

        // New types and states are visible unless the user has hidden them already.
        _filter.ResourceTypesToVisibility.TryAdd(resource.ResourceType, true);
        _filter.ResourceStatesToVisibility.TryAdd(ResourceFilter.GetStateKey(resource), true);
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
        var previousTab = CurrentTab;
        var previousSelection = _selectedResourceNames;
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
        var selectionChanged = !previousSelection.SequenceEqual(_selectedResourceNames, StringComparers.ResourceName);
        if (!string.Equals(location, _selectionAnchorLocation, StringComparison.Ordinal))
        {
            // History can return to an entry from before the anchor row was clicked, in another group, and still select
            // the same resources. The browser doesn't say whether a navigation went back, so any navigation the layout
            // didn't make drops the row. Ranges then start from the selected resource without a remembered row.
            _selectionAnchor = null;
        }
        _selectionAnchorLocation = null;
        if (selectionChanged)
        {
            // Changing the tab or a filter keeps the selection, so it must not move the list.
            _revealSidebarSelection = !preserveSidebarScroll;
        }
        if (previousTab != CurrentTab || selectionChanged)
        {
            // Reused pages must replace subscriptions and terminal state before an
            // asynchronous operation can expose their previous resource's content.
            ResourcesChanged?.Invoke();
        }
        if (_resourceContextMenu is { } menu)
        {
            await menu.CloseAsync();
        }
        await ApplyPaneModeFromLocationAsync(location);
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
        var scrollSidebar = _revealSidebarSelection && showResizer && _isLoaded &&
            _selectedItems.Any(item => item.Resource is not null || item.TelemetryOnly is not null);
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
                await _jsModule.InvokeVoidAsync("registerRouteTransitions", _layoutElement, s_transitionTabsByBasePath);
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
    public async Task SetPaneWidthFractionAsync(double fraction)
    {
        if (!IsPaneWidthFraction(fraction))
        {
            Logger.LogWarning("Cannot save invalid resource pane width fraction {Fraction}.", fraction);
            return;
        }

        _animatePaneTransition = false;
        CancelPaneSelectionReveal();
        _paneWidthPreference = fraction;
        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneWidth, fraction);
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
        if (_isDisposed || _resourceContextMenu is not { } menu || !_resourceByName.TryGetValue(resourceName, out var resource))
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
                Text = GetResourceName(resource),
                Icon = ResourceIconHelpers.GetIconForResource(IconResolver, resource, IconSize.Size16)
            },
            .. GetResourceMenuItems(resource)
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
        var parsedLocation = ParseLocation(baseRelativePath);
        var wasAllResources = _hasLocation && _selectedResourceNames.Count == 0;
        _hasLocation = true;

        CurrentTab = parsedLocation.Tab;
        RouteResourceName = parsedLocation.RouteResourceName;
        if (!parsedLocation.KeepSelection)
        {
            _selectedResourceNames = parsedLocation.SelectedResourceNames;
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

    /// <summary>
    /// Gets the resource in the URL path of the current page. It's usually the selected resource, but with several
    /// selected resources, the metrics page uses it for the resource whose instruments are displayed.
    /// </summary>
    internal string? RouteResourceName { get; private set; }

    // The provider builds the page URL; the layout still adds the multi-selection and pane to it.
    internal void SetSelectionUrlProvider(ResourceTab tab, SelectionUrlProvider provider)
    {
        _selectionUrlProvider = (tab, provider);
        StateHasChanged();
    }

    internal void ClearSelectionUrlProvider(SelectionUrlProvider provider)
    {
        if (_selectionUrlProvider is { } registered && registered.Provider == provider)
        {
            _selectionUrlProvider = null;
        }
    }

    /// <summary>
    /// Gets the URL of the given tab for the resources currently selected in the resource list.
    /// </summary>
    internal string GetTabUrl(ResourceTab tab)
    {
        if (tab == ResourceTab.Terminal && _selectedResourceNames.Count > 1)
        {
            // The Terminals page shows one resource's terminal. Several resources can't be shown, so open the page to
            // choose one. A single selected resource is kept even without a terminal, and the page explains why it's
            // empty.
            return DashboardUrls.TerminalsUrl();
        }

        if (_selectedResourceNames.Count == 1 && tab is ResourceTab.Overview or ResourceTab.Terminal &&
            CurrentTab is ResourceTab.Overview or ResourceTab.Terminal)
        {
            return WithCurrentResourceViewState(GetTabUrl(tab, _selectedResourceNames, RouteResourceName));
        }

        return GetTabUrl(tab, _selectedResourceNames, RouteResourceName);
    }

    internal string? DetailParentUrl
    {
        get
        {
            var uri = NavigationManager.ToAbsoluteUri(NavigationManager.Uri);
            var path = NavigationManager.ToBaseRelativePath(uri.GetLeftPart(UriPartial.Path));
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var query = HttpUtility.ParseQueryString(uri.Query);
            // "pane=tags" is a legacy grouping shortcut, not a pane mode. Replaying it on
            // parent navigation would overwrite grouping changes made in the current list.
            if (string.Equals(query["pane"], "tags", StringComparisons.UrlPath))
            {
                query.Remove("pane");
            }
            string parentUrl;
            if (CurrentTab == ResourceTab.Traces && segments.Length == 3 &&
                string.Equals(segments[1], "detail", StringComparisons.UrlPath))
            {
                parentUrl = GetTabUrl(ResourceTab.Traces);
                query.Remove("spanId");
            }
            else if (CurrentTab == ResourceTab.Metrics && segments.Length == 7 &&
                string.Equals(segments[1], "resource", StringComparisons.UrlPath) &&
                string.Equals(segments[3], "meter", StringComparisons.UrlPath) &&
                string.Equals(segments[5], "instrument", StringComparisons.UrlPath))
            {
                parentUrl = "/" + string.Join('/', segments[..5]);
                query.Remove("instrument");
            }
            else if (CurrentTab == ResourceTab.Metrics && query["instrument"] is not null)
            {
                parentUrl = "/" + path;
                query.Remove("instrument");
            }
            else if (CurrentTab == ResourceTab.Metrics &&
                (segments.Length == 5 && string.Equals(segments[1], "resource", StringComparisons.UrlPath) &&
                    string.Equals(segments[3], "meter", StringComparisons.UrlPath) || query["meter"] is not null))
            {
                parentUrl = GetTabUrl(ResourceTab.Metrics);
                query.Remove("meter");
                query.Remove("instrument");
            }
            else if (RouteResourceName is not null || CurrentTab == ResourceTab.Overview)
            {
                parentUrl = GetTabUrl(CurrentTab == ResourceTab.Terminal ? ResourceTab.Overview : CurrentTab, []);
                query.Remove(DashboardUrls.ResourceSelectionQueryName);
            }
            else
            {
                parentUrl = "/" + path;
            }

            var parentQueryIndex = parentUrl.IndexOf('?');
            var parentQuery = HttpUtility.ParseQueryString(parentQueryIndex >= 0 ? parentUrl[(parentQueryIndex + 1)..] : string.Empty);
            foreach (var key in query.AllKeys.OfType<string>())
            {
                // Selection is encoded by the parent route. Other query values, including repeated
                // filters, keep their scope when closing a deep link.
                if (key != DashboardUrls.ResourceSelectionQueryName || parentQuery[key] is null)
                {
                    parentQuery.Remove(key);
                    foreach (var value in query.GetValues(key) ?? [])
                    {
                        parentQuery.Add(key, value);
                    }
                }
            }

            var parentPath = parentQueryIndex >= 0 ? parentUrl[..parentQueryIndex] : parentUrl;
            return parentPath + (parentQuery.Count > 0 ? $"?{parentQuery}" : string.Empty);
        }
    }

    internal string GetTraceDetailUrl(string traceId, string? spanId = null)
    {
        var url = DashboardUrls.AddResourceSelection(DashboardUrls.TraceDetailUrl(traceId, spanId), _selectedResourceNames);
        if (CurrentTab == ResourceTab.Traces)
        {
            var query = HttpUtility.ParseQueryString(NavigationManager.ToAbsoluteUri(NavigationManager.Uri).Query);
            foreach (var key in new[] { "type", "filters" })
            {
                if (query[key] is { } value)
                {
                    url = QueryHelpers.AddQueryString(url, key, value);
                }
            }
        }

        return url;
    }

    private async Task ApplyPaneModeFromLocationAsync(string location)
    {
        if (!DashboardClient.IsEnabled)
        {
            return;
        }

        var mode = ParsePaneMode(NavigationManager.ToBaseRelativePath(location)) ?? PaneState.Mode;
        if (mode == ResourcePaneMode.Tags)
        {
            await SetGroupingAsync(ResourcePaneGrouping.Tags);
            mode = ResourcePaneMode.Resources;
        }
        PaneState.SetMode(mode);
        var modeValue = mode.ToString();
        if (string.Equals(_persistedPaneMode, modeValue, StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneMode, modeValue);
            _persistedPaneMode = modeValue;
        }
        catch (JSDisconnectedException)
        {
            // The circuit disconnected while navigating. There is nothing to persist to.
        }
    }

    /// <summary>
    /// Gets the resource list mode from a URL such as <c>/resources?pane=tags</c>, or <c>null</c> when the URL
    /// doesn't specify one.
    /// </summary>
    internal static ResourcePaneMode? ParsePaneMode(string baseRelativePath)
    {
        var queryIndex = baseRelativePath.IndexOf('?');
        if (queryIndex < 0)
        {
            return null;
        }

        var query = baseRelativePath[queryIndex..];
        var fragmentIndex = query.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            query = query[..fragmentIndex];
        }

        if (!QueryHelpers.ParseQuery(query).TryGetValue(DashboardUrls.ResourcePaneQueryName, out var values))
        {
            return null;
        }

        return values.ToString().ToLowerInvariant() switch
        {
            DashboardUrls.ResourcePaneResourcesValue => ResourcePaneMode.Resources,
            DashboardUrls.ResourcePaneTagsValue => ResourcePaneMode.Tags,
            _ => null
        };
    }

    internal static ResourceLocation ParseLocation(string baseRelativePath)
    {
        var path = baseRelativePath;
        var query = string.Empty;
        var fragmentIndex = path.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            path = path[..fragmentIndex];
        }
        var queryIndex = path.IndexOf('?');
        if (queryIndex >= 0)
        {
            query = path[queryIndex..];
            path = path[..queryIndex];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return new ResourceLocation(ResourceTab.Overview, RouteResourceName: null, SelectedResourceNames: [], KeepSelection: false);
        }

        // Trace details are addressed by trace id. Keep the previously selected resources so the resource header
        // and tabs stay stable while drilling into a trace.
        if (string.Equals(segments[0], DashboardUrls.TracesBasePath, StringComparisons.UrlPath) &&
            segments.Length > 1 &&
            string.Equals(segments[1], "detail", StringComparisons.UrlPath))
        {
            var names = QueryHelpers.ParseQuery(query).TryGetValue(DashboardUrls.ResourceSelectionQueryName, out var selection)
                ? selection.OfType<string>().Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparers.ResourceName).ToList()
                : [];
            return new ResourceLocation(ResourceTab.Traces, RouteResourceName: null, SelectedResourceNames: names, KeepSelection: names.Count == 0);
        }

        var tab = s_tabsByBasePath.GetValueOrDefault(segments[0], ResourceTab.Overview);

        string? routeResourceName = null;
        if (tab == ResourceTab.Overview)
        {
            // resources/{name}
            if (segments.Length > 1)
            {
                routeResourceName = Uri.UnescapeDataString(segments[1]);
            }
        }
        else if (segments.Length > 2 && string.Equals(segments[1], "resource", StringComparisons.UrlPath))
        {
            // {page}/resource/{name}
            routeResourceName = Uri.UnescapeDataString(segments[2]);
        }

        // Several selected resources are listed in the query string, for example ?resource=api&resource=worker.
        var selectedResourceNames = new List<string>();
        var queryParameters = QueryHelpers.ParseQuery(query);
        if (queryParameters.TryGetValue(DashboardUrls.ResourceSelectionQueryName, out var queryValues))
        {
            foreach (var value in queryValues)
            {
                if (!string.IsNullOrEmpty(value) && !selectedResourceNames.Contains(value, StringComparers.ResourceName))
                {
                    selectedResourceNames.Add(value);
                }
            }
        }

        if (selectedResourceNames.Count == 0 && routeResourceName is not null)
        {
            selectedResourceNames.Add(routeResourceName);
        }

        return new ResourceLocation(tab, routeResourceName, selectedResourceNames, KeepSelection: false);
    }

    private void UpdateSelection()
    {
        _selectedItems = GetSelectionItems(_selectedResourceNames);

        SelectedResource = _selectedItems is [{ Resource: { } selected }] ? selected : null;

        if (_isLoaded)
        {
            PaneState.SelectionRunId = DataSource.SelectedRun.RunId;
            PaneState.SelectionPersistentKeys = _selectedItems
                .Where(i => i.Resource is not null)
                .ToDictionary(i => i.Name, i => i.Resource!.PersistentKey, StringComparers.ResourceName);
        }
    }

    /// <summary>
    /// After switching between the live view and a recording, replaces selected resources that don't exist in the
    /// new run with the same resource in it, matched by persistent key: replica names end with a random suffix that
    /// differs between runs. Resources with no match are dropped, which shows every resource when none is left.
    /// </summary>
    private void CarrySelectionAcrossRuns()
    {
        var previousRunId = PaneState.SelectionRunId;
        if (previousRunId is null || string.Equals(previousRunId, DataSource.SelectedRun.RunId, StringComparison.Ordinal) || _selectedResourceNames.Count == 0)
        {
            return;
        }

        var selection = new List<string>();
        foreach (var name in _selectedResourceNames)
        {
            string? match = null;
            if (IsKnownResourceName(name) || ResolveTelemetrySources(name).Count > 0)
            {
                match = name;
            }
            else if (PaneState.SelectionPersistentKeys.TryGetValue(name, out var persistentKey))
            {
                match = _resourceByName.Values
                    .Where(r => string.Equals(r.PersistentKey, persistentKey, StringComparisons.ResourceName))
                    .Select(r => r.Name)
                    .FirstOrDefault();
            }

            if (match is not null && !selection.Contains(match, StringComparers.ResourceName))
            {
                selection.Add(match);
            }
        }

        if (!selection.SequenceEqual(_selectedResourceNames, StringComparers.ResourceName))
        {
            NavigationManager.NavigateTo(GetSelectionUrl(selection), new NavigationOptions { ReplaceHistoryEntry = true });
        }
    }

    private async Task TryRedirectLandingAsync()
    {
        if (!_pendingLandingRedirect || !_isLoaded)
        {
            return;
        }

        _pendingLandingRedirect = false;

        // Read at redirect time: Help can clear the saved selection during initialization without changing the URL.
        var lastSelected = await SessionStorage.GetAsync<List<string>>(BrowserStorageKeys.LastSelectedResources);
        var resourceNames = lastSelected is { Success: true, Value: { } names }
            ? names.Where(IsKnownResourceName).ToList()
            : [];

        if (resourceNames.Count > 0)
        {
            NavigationManager.NavigateTo(GetTabUrl(ResourceTab.Overview, resourceNames), new NavigationOptions { ReplaceHistoryEntry = true });
        }
    }

    private bool IsKnownResourceName(string name) =>
        ResourceViewModel.TryGetResourceByName(name, _resourceByName, out _);

    private async Task PersistSelectedResourcesAsync()
    {
        // Navigating to a page without a selection, such as all structured logs, doesn't clear the remembered
        // selection. Only clearing the selection in the resource list does.
        if (_selectedResourceNames.Count == 0)
        {
            return;
        }

        await SetStoredSelectionAsync(_selectedResourceNames);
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

    private void UpdateTelemetryOnlyResources()
    {
        // Reuse the resource subscription's snapshot for signal availability and row lookups.
        // Looking up every row through GetResourceByCompositeName repeatedly scans all sources.
        var allTelemetryResources = TelemetryRepository.GetResources(includeUninstrumentedPeers: true);
        // Composite names aren't unique: ("api-a", "1") and ("api", "a-1") both map to "api-a-1".
        // Leave ambiguous names unmapped rather than attributing another source's signals to an app resource.
        _telemetryResourcesByName = allTelemetryResources
            .GroupBy(r => r.ResourceKey.GetCompositeName(), StringComparers.ResourceName)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparers.ResourceName);
        _resourceSignalAvailability = TelemetryRepository.GetResourceSignalAvailability();
        // Resources that send telemetry but aren't part of the app model (for example a browser app) are listed
        // in their own pane so they don't appear in Resources or Tags.
        var telemetryResources = allTelemetryResources.Where(r => !r.UninstrumentedPeer).ToList();
        var appModelKeys = new HashSet<ResourceKey>();
        foreach (var resource in _resourceByName.Values)
        {
            if (GetTelemetryResource(resource) is { } otlpResource)
            {
                appModelKeys.Add(otlpResource.ResourceKey);
            }
        }

        var instanceCounts = telemetryResources.CountBy(r => r.ResourceName, StringComparers.ResourceName)
            .ToDictionary(StringComparers.ResourceName);
        _telemetryOnlyResources = telemetryResources
            .Where(r => !appModelKeys.Contains(r.ResourceKey))
            .Select(r => new TelemetryOnlyResource(
                GetTelemetrySourceName(r, instanceCounts[r.ResourceName]),
                OtlpHelpers.GetResourceName(r, telemetryResources),
                r))
            .OrderBy(r => r.DisplayName, StringComparers.ResourceName)
            .ToList();
    }

    /// <summary>
    /// Gets the name that URLs and the selection use for a telemetry source: its service name while it's the only
    /// instance, otherwise its composite name, for example "api-0196c8ad-5f42-7c3e-9a1b-2d3e4f5a6b7c". These names
    /// resolve the way the telemetry API and CLI resolve resource names (see <see cref="ResolveTelemetrySources"/>),
    /// so a link keeps working when instances come and go: the service name then selects every instance. The display
    /// label can't be used because it changes when a second instance appears and shortens GUID instance IDs.
    /// </summary>
    private static string GetTelemetrySourceName(OtlpResource resource, int instanceCount) =>
        instanceCount > 1 ? resource.ResourceKey.GetCompositeName() : resource.ResourceName;

    /// <summary>
    /// Gets the telemetry sources a selected name stands for. A service name selects every instance of that service,
    /// and a composite name selects one instance. An ambiguous composite name selects nothing.
    /// </summary>
    private List<TelemetryOnlyResource> ResolveTelemetrySources(string name)
    {
        var matches = OtlpHelpers.ResolveResourceNameMatches(name, _telemetryOnlyResources.Select(r => r.Resource));
        if (matches.Count > 0)
        {
            return _telemetryOnlyResources.Where(r => matches.Contains(r.Resource)).ToList();
        }

        // Telemetry pages link to a source by its display label, which shortens a GUID instance ID to its last eight
        // characters, for example "api-4f5a6b7c". That label isn't a composite name, so match it exactly.
        return _telemetryOnlyResources.Where(r => string.Equals(r.DisplayName, name, StringComparisons.ResourceName)).Take(2).ToList() is [var labelMatch]
            ? [labelMatch]
            : [];
    }

    /// <summary>
    /// Gets the resources and telemetry sources the given names select. A telemetry source's service name expands to
    /// an item for each of its instances. A name that matches nothing keeps an item so pages can report it.
    /// </summary>
    private List<SelectedResourceItem> GetSelectionItems(IEnumerable<string> resourceNames)
    {
        var items = new List<SelectedResourceItem>();
        foreach (var name in resourceNames)
        {
            if (ResourceViewModel.TryGetResourceByName(name, _resourceByName, out var resource))
            {
                items.Add(new SelectedResourceItem(name, resource, TelemetryOnly: null));
                continue;
            }

            var sources = ResolveTelemetrySources(name);
            if (sources.Count == 0)
            {
                items.Add(new SelectedResourceItem(name, Resource: null, TelemetryOnly: null));
                continue;
            }

            foreach (var source in sources)
            {
                if (!items.Any(item => item.TelemetryOnly == source))
                {
                    items.Add(new SelectedResourceItem(source.Name, Resource: null, source));
                }
            }
        }

        return items;
    }

    private IEnumerable<TelemetryOnlyResource> GetVisibleTelemetryResources() =>
        OverviewStatusFilter is not null ? [] : _telemetryOnlyResources.Where(r =>
            (!DashboardClient.IsEnabled || ShowTelemetryOnlyResources || IsSelected(r)) &&
            r.DisplayName.Contains(_filter.TextFilter, StringComparisons.UserTextSearch));

    private IEnumerable<ResourceViewModel> GetOrderableResources() =>
        _resourceByName.Values.Where(r => !r.IsParameter && !r.IsResourceHidden(_filter.ShowHiddenResources));

    internal IEnumerable<ResourceGridViewModel> GetPaneRows()
    {
        var filteredResources = DisplayStore.OrderResources(GetOrderableResources())
            .Where(MatchesResourceFilter)
            .Select(r => new ResourceGridViewModel { Resource = r })
            .ToList();

        // Nested resources are placed under their parent after sorting so children keep their order.
        return ResourceGridViewModel.OrderNestedResources(filteredResources, r => DisplayStore.IsResourceCollapsed(r.PersistentKey))
            .Where(r => !r.IsHidden);
    }

    private List<ResourceViewModel> GetParameterPaneRows() =>
        _resourceByName.Values
            .Where(r => r.IsParameter && _filter.Matches(r))
            .OrderBy(r => r.HasMissingParameterValueState() ? 0 : 1)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance)
            .ToList();

    private bool IsResourcePaneGrouped => DashboardClient.IsEnabled && _grouping != ResourcePaneGrouping.None;

    private IEnumerable<PaneSection> GetPaneSections()
    {
        if (DashboardClient.IsEnabled)
        {
            if (IsResourcePaneGrouped)
            {
                foreach (var group in GetResourceGroups())
                {
                    yield return new GroupPaneSection(GetGroupKey(group), group);
                }
            }
            else if (GetPaneRows().ToList() is { Count: > 0 } treeRows)
            {
                yield return new TreePaneSection(treeRows);
            }
        }

        if (GetVisibleTelemetryResources().ToList() is { Count: > 0 } telemetryRows)
        {
            yield return new TelemetryPaneSection(telemetryRows);
        }

        // Tags already include parameters in their groups.
        if (DashboardClient.IsEnabled && _grouping != ResourcePaneGrouping.Tags && GetParameterPaneRows() is { Count: > 0 } parameterRows)
        {
            yield return new ParametersPaneSection(parameterRows);
        }
    }

    private void RenderPaneSection(RenderTreeBuilder builder, PaneSection section)
    {
        switch (section)
        {
            case GroupPaneSection { Group: var group }:
                RenderPaneGroup(builder, section.Key, GetGroupName(group.Value), group.Resources.Select(GetResourceName).ToList(),
                    GetPaneCountText(group.Resources.Count, 0, 0), RenderGroupIcon(group), RenderFlatResourceRows(group.Resources, section.Key),
                    isSection: false, actionTag: _grouping == ResourcePaneGrouping.Tags ? group.Value : null);
                break;
            case TreePaneSection tree:
                RenderPaneGroup(builder, section.Key, ResourcesLoc[nameof(Resources.Resources.ResourcesHeader)],
                    section.Resources.Select(GetResourceName).ToList(), GetPaneCountText(tree.Rows.Count, 0, 0),
                    icon: null, RenderTreeResourceRows(tree.Rows, GetTreeGuides(tree.Rows), section.Key), isSection: true, actionTag: null);
                break;
            case ParametersPaneSection parameters:
                RenderPaneGroup(builder, section.Key, Loc[nameof(Resources.Layout.NavMenuParametersTab)],
                    parameters.Rows.Select(GetResourceName).ToList(), GetPaneCountText(0, parameters.Rows.Count, 0),
                    IsResourcePaneGrouped ? RenderSectionIcon(new Icons.Regular.Size16.Key(), "var(--colorPaletteDarkOrangeForeground2)") : null,
                    RenderFlatResourceRows(parameters.Rows, section.Key), isSection: true, actionTag: null);
                break;
            case TelemetryPaneSection telemetry:
                RenderPaneGroup(builder, section.Key, Loc[nameof(Resources.Layout.NavMenuTelemetrySourcesTab)],
                    telemetry.Rows.Select(row => row.Name).ToList(), GetPaneCountText(0, 0, telemetry.Rows.Count),
                    IsResourcePaneGrouped ? RenderSectionIcon(new Icons.Regular.Size16.DataUsage(), "var(--colorPaletteBlueForeground2)") : null,
                    RenderTelemetryRows(telemetry.Rows), isSection: true, actionTag: null);
                break;
            default:
                throw new InvalidOperationException($"Unexpected resource pane section: {section.GetType().Name}.");
        }
    }

    /// <summary>
    /// Gets the filtered resources grouped by the selected property. Text search matches group names or resources.
    /// </summary>
    private List<ResourceGroup> GetResourceGroups()
    {
        var resources = _resourceByName.Values.Where(r => !r.IsResourceHidden(_filter.ShowHiddenResources));
        var byTags = _grouping == ResourcePaneGrouping.Tags;
        var groups = byTags ? GetTagGroups(resources) : resources
            .Where(r => !r.IsParameter)
            .GroupBy(r => _grouping == ResourcePaneGrouping.ResourceType ? r.ResourceType
                : string.IsNullOrEmpty(r.State) ? nameof(KnownResourceState.Unknown) : r.State, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ResourceGroup(group.Key, group.OrderBy(r => r, ResourceViewModelNameComparer.Instance).ToList()))
            .OrderBy(group => GetGroupName(group.Value), StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Replay before filtering so a hidden anchor still determines the order of the remaining groups.
        return DisplayStore.OrderGroups(_grouping.ToString(), groups, GetGroupOrderKey)
            .Where(group => !byTags || IsTagVisible(GetGroupOrderKey(group)))
            .Select(group =>
            {
                var textFilter = group.Value is not null && GetGroupName(group.Value).Contains(_filter.TextFilter, StringComparisons.UserTextSearch)
                    ? string.Empty
                    : _filter.TextFilter;
                return new ResourceGroup(group.Value, group.Resources.Where(r => _filter.Matches(r, textFilter)).ToList());
            })
            .Where(group => group.Resources.Count > 0)
            .ToList();
    }

    private string GetGroupName(string? value) => _grouping switch
    {
        ResourcePaneGrouping.Tags => value ?? Loc[nameof(Resources.Layout.ResourcePaneUntaggedGroup)],
        ResourcePaneGrouping.State => string.IsNullOrEmpty(value) ? ColumnsLoc[nameof(Columns.UnknownStateLabel)] : value.Humanize(),
        _ => value ?? string.Empty
    };

    // Tags are normalized to nonempty values, so the empty key uniquely identifies the synthetic untagged group.
    private static string GetGroupOrderKey(ResourceGroup group) => group.Value ?? string.Empty;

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
            Checked = _grouping == grouping,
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
        if (IsResourcePaneGrouped)
        {
            return;
        }

        // Collect the parent names once rather than scanning every resource for each resource.
        var parentNames = new HashSet<string>(StringComparers.ResourceName);
        foreach (var resource in _resourceByName.Values)
        {
            if (resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName) is { Length: > 0 } parentName)
            {
                parentNames.Add(parentName);
            }
        }

        var parentKeys = _resourceByName.Values
            .Where(r => !r.IsResourceHidden(_filter.ShowHiddenResources) && parentNames.Contains(r.Name))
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

    private async Task SetNestedResourcesCollapsedAsync(List<string> parentKeys, bool collapsed)
    {
        if (!await DisplayStore.SetResourcesCollapsedAsync(parentKeys, collapsed))
        {
            await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.BrowserStorageSaveFailed)]);
        }
    }

    private async Task SetGroupingAsync(ResourcePaneGrouping grouping)
    {
        _grouping = grouping;
        StateHasChanged();
        try
        {
            await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneGrouping, grouping.ToString());
        }
        catch (JSDisconnectedException ex)
        {
            // Legacy Tags navigation also persists grouping while the circuit is initializing.
            Logger.LogDebug(ex, "Resource pane grouping persistence stopped because the circuit disconnected.");
        }
    }

    // Resources with multiple tags appear in each group; untagged resources initially appear last. Parameters are part of
    // the groups too, after the group's resources: an app tags a parameter like the resource that uses it, so the
    // parameter shows next to that resource.
    private List<ResourceGroup> GetTagGroups(IEnumerable<ResourceViewModel> resources)
    {
        var orderedResources = OrderTagGroupResources(resources).ToList();
        var tagsByResource = TagStore.GetTagsByResource(orderedResources);
        var groups = new List<ResourceGroup>();
        foreach (var tag in TagStore.GetAllTags(orderedResources))
        {
            var taggedResources = orderedResources
                .Where(r => ResourceTagStore.HasTag(r, tag, tagsByResource))
                .ToList();

            if (taggedResources.Count > 0)
            {
                groups.Add(new ResourceGroup(tag, taggedResources));
            }
        }

        var untaggedResources = orderedResources
            .Where(r => !tagsByResource.ContainsKey(r.DisplayName))
            .ToList();

        if (untaggedResources.Count > 0)
        {
            groups.Add(new ResourceGroup(Value: null, untaggedResources));
        }

        return groups;
    }

    private static IOrderedEnumerable<ResourceViewModel> OrderTagGroupResources(IEnumerable<ResourceViewModel> resources) =>
        resources.OrderBy(r => r.IsParameter)
            .ThenBy(r => r.ResourceType)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance);

    // The tag filter keys untagged resources by the empty string, and tags missing from it are visible.
    private bool IsTagVisible(string tag) =>
        !_filter.ResourceTagsToVisibility.TryGetValue(tag, out var visible) || visible;

    private bool IsGroupCollapsed(string paneKey)
    {
        var (grouping, key) = SplitPaneKey(paneKey);
        return DisplayStore.IsGroupCollapsed(grouping, key);
    }

    private async Task ToggleCollapsedGroupAsync(string paneKey)
    {
        var (grouping, key) = SplitPaneKey(paneKey);
        if (!await DisplayStore.ToggleGroupCollapsedAsync(grouping, key))
        {
            await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.BrowserStorageSaveFailed)]);
        }
    }

    private string GetGroupKey(ResourceGroup group) => $"{_grouping}:{group.Value}";

    // Pane keys are "{grouping}:{value}", for example "Tags:frontend", "Tags:" for the untagged group, or
    // "section:telemetry". Values can contain ':', but grouping names and "section" can't, so split at the first one.
    private static (string Grouping, string Key) SplitPaneKey(string paneKey)
    {
        var separator = paneKey.IndexOf(':');
        return (paneKey[..separator], paneKey[(separator + 1)..]);
    }

    private void OnTagsChanged() => _ = InvokeAsync(() =>
    {
        if (_isLoaded)
        {
            UpdateResourceTagFilters();
        }
        StateHasChanged();
    });

    private IReadOnlyList<ResourcePaneFilter.FilterGroup> GetFilterGroups() =>
    [
        // Telemetry sources aren't resources, so they have no type, but they're listed with the resources. Their
        // option comes after the types, which include Parameter.
        new(ResourcePaneFilter.TypesGroupId, ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourcesResourceTypesHeader)], _filter.ResourceTypesToVisibility, r => [r.ResourceType],
            TrailingOptions:
            [
                new ResourcePaneFilter.FilterOption(
                    "telemetry-sources",
                    Loc[nameof(Resources.Layout.NavMenuTelemetrySourcesTab)],
                    () => _telemetryOnlyResources.Count,
                    () => ShowTelemetryOnlyResources,
                    SetTelemetrySourcesShownAsync)
            ]),
        new(ResourcePaneFilter.StatesGroupId, ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourcesResourceStatesHeader)],
            _filter.ResourceStatesToVisibility, r => [ResourceFilter.GetStateKey(r)], GetStateFilterLabel,
            Preset: OverviewStatusFilter is null ? null : _filter.IsStateVisible,
            BeforeValuesChange: FreezeOverviewStatusFilter,
            HideWhenEmpty: ResourceFilter.IsDerivedStateKey,
            GetTooltip: GetStateFilterTooltip,
            QualifyDuplicateLabel: QualifyStateFilterLabel),
        new(ResourcePaneFilter.TagsGroupId,
            Loc[nameof(Resources.Layout.NavMenuTagsTab)],
            _filter.ResourceTagsToVisibility,
            r => _filter.ResourceTagsByResource.GetValueOrDefault(r.DisplayName) ?? [string.Empty],
            key => string.IsNullOrEmpty(key) ? Loc[nameof(Resources.Layout.ResourcePaneUntaggedGroup)] : key)
    ];

    private IEnumerable<ResourceViewModel> GetFilterCountResources() =>
        _resourceByName.Values.Where(r => !r.IsResourceHidden(_filter.ShowHiddenResources));

    private string GetStateFilterLabel(string key)
    {
        var stateName = ResourceFilter.GetStateName(key);
        return ResourceStateViewModel.GetDerivedStateLabel(key) ?? (stateName.Length == 0
            ? ResourcesLoc[nameof(Resources.Resources.ResourceFilterOptionEmpty)].Value
            : stateName);
    }

    private string QualifyStateFilterLabel(string key, string label) =>
        ResourcesLoc[nameof(Resources.Resources.ResourceFilterStateWithOverviewStatus),
            label, ResourcesLoc[GetHealthBucketLabelKey(ResourceFilter.GetHealthBucket(key))]];

    private string? GetStateFilterTooltip(string key) =>
        key is ResourceFilter.ExitedNonZeroStateKey or ResourceFilter.FinishedNonZeroStateKey
            ? ResourcesLoc[nameof(Resources.Resources.ResourceFilterNonZeroExitCodeTooltip)].Value
            : null;

    private void UpdateResourceTagFilters()
    {
        var resources = _resourceByName.Values.ToList();
        var tagsByResource = TagStore.GetTagsByResource(resources);
        ColorGenerator.TagInstance.ResolveAll(tagsByResource.Values.SelectMany(tags => tags));
        var filterKeys = TagStore.GetAllTags(resources).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (resources.Any(r => !tagsByResource.ContainsKey(r.DisplayName)))
        {
            filterKeys.Add(string.Empty);
        }

        foreach (var key in _filter.ResourceTagsToVisibility.Keys)
        {
            if (!filterKeys.Contains(key))
            {
                _filter.ResourceTagsToVisibility.TryRemove(key, out _);
            }
        }

        foreach (var key in filterKeys)
        {
            _filter.ResourceTagsToVisibility.TryAdd(key, true);
        }

        _filter.ResourceTagsByResource = tagsByResource;
    }

    private bool NoFiltersSet =>
        OverviewStatusFilter is null &&
        _filter.ResourceTypesToVisibility.Values.All(v => v) &&
        _filter.ResourceStatesToVisibility.Values.All(v => v) &&
        _filter.ResourceTagsToVisibility.Values.All(v => v);

    private bool CanReorderPane =>
        _isLoaded && DashboardClient.IsEnabled &&
        _filter.TextFilter.Length == 0 && NoFiltersSet;

    private bool CanReorderResources => CanReorderPane && _grouping == ResourcePaneGrouping.None;

    private bool CanReorderGroups => CanReorderPane && _grouping != ResourcePaneGrouping.None;

    private bool MatchesResourceFilter(ResourceViewModel resource) =>
        !resource.IsParameter && _filter.Matches(resource);

    private string GetReorderParentName(ResourceViewModel resource)
    {
        var parentName = resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName);
        return parentName is not null && _resourceByName.TryGetValue(parentName, out var parent) && MatchesResourceFilter(parent)
            ? parentName : string.Empty;
    }

    [JSInvokable]
    public async Task<bool> ReorderResourceAsync(string resourceName, string targetName, bool after)
    {
        // Revalidate on the server: filters, grouping, or the resource tree can change during a drag.
        if (CanReorderResources &&
            _resourceByName.TryGetValue(resourceName, out var resource) &&
            _resourceByName.TryGetValue(targetName, out var target) &&
            MatchesResourceFilter(resource) && MatchesResourceFilter(target))
        {
            switch (await DisplayStore.MoveResourceAsync(resource, target, after, GetOrderableResources()))
            {
                case ResourceOrderMoveResult.Unchanged:
                    return false;
                case ResourceOrderMoveResult.NotSaved:
                    await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.BrowserStorageSaveFailed)]);
                    return false;
                case ResourceOrderMoveResult.Moved:
                    _orderStatus = string.Format(CultureInfo.CurrentCulture,
                        Loc[after ? nameof(Resources.Layout.ResourcePaneMovedAfter) : nameof(Resources.Layout.ResourcePaneMovedBefore)],
                        GetResourceName(resource), GetResourceName(target));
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
    public async Task<bool> ReorderGroupAsync(string grouping, string groupKey, string targetKey, bool after)
    {
        var groups = CanReorderGroups && string.Equals(grouping, _grouping.ToString(), StringComparison.Ordinal)
            ? GetResourceGroups() : [];
        var group = groups.Find(group => StringComparers.ResourceName.Equals(GetGroupKey(group), groupKey));
        var target = groups.Find(group => StringComparers.ResourceName.Equals(GetGroupKey(group), targetKey));
        if (group is not null && target is not null)
        {
            switch (await DisplayStore.MoveGroupAsync(grouping, GetGroupOrderKey(group), GetGroupOrderKey(target), after, groups.Select(GetGroupOrderKey)))
            {
                case ResourceOrderMoveResult.Unchanged:
                    return false;
                case ResourceOrderMoveResult.NotSaved:
                    await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.BrowserStorageSaveFailed)]);
                    return false;
                case ResourceOrderMoveResult.Moved:
                    _orderStatus = string.Format(CultureInfo.CurrentCulture,
                        Loc[after ? nameof(Resources.Layout.ResourcePaneMovedAfter) : nameof(Resources.Layout.ResourcePaneMovedBefore)],
                        GetGroupName(group.Value), GetGroupName(target.Value));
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
        if (!_resourceByName.TryGetValue(uniqueResourceName, out var resource))
        {
            return;
        }

        if (!await DisplayStore.ToggleResourceCollapsedAsync(resource.PersistentKey))
        {
            await ToastService.ShowWarningToastAsync(Loc[nameof(Resources.Layout.BrowserStorageSaveFailed)]);
        }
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
        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneCollapsed, _isPaneCollapsed);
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

    internal Task ToggleOverviewStatusFilterAsync(HealthBucket status) => InvokeAsync(() =>
    {
        _filter.SetStatusPreset(OverviewStatusFilter == status ? null : status);
        if (OverviewStatusFilter is not null && !ViewportInformation.IsDesktop)
        {
            OpenDrawer();
            _focusResourcePaneSearch = true;
        }

        OverviewStatusFilterChanged?.Invoke();
        StateHasChanged();
    });

    private void FreezeOverviewStatusFilter()
    {
        if (OverviewStatusFilter is null)
        {
            return;
        }

        _filter.FreezeStatusPreset();
        OverviewStatusFilterChanged?.Invoke();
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

    internal bool ShowHiddenResources => _filter.ShowHiddenResources;

    internal EventCallback<bool> ShowHiddenResourcesChanged => EventCallback.Factory.Create<bool>(this, SetShowHiddenResources);

    private int GetHiddenResourceCount() => _resourceByName.Values.Count(r => r.IsResourceHidden(showHiddenResources: false));

    // The setting is shared with the pages' own show hidden resources option, so it's saved to the same session key.
    private async Task SetShowHiddenResourcesFromFilterAsync(bool value)
    {
        await SessionStorage.SetAsync(BrowserStorageKeys.ResourcesShowHiddenResources, value);
        SetShowHiddenResources(value);
    }

    private void SetShowHiddenResources(bool value)
    {
        if (_filter.ShowHiddenResources == value)
        {
            return;
        }

        _filter.ShowHiddenResources = value;
        ResourcesChanged?.Invoke();
    }

    // The density is set in the settings panel, which isn't part of this layout.
    private void OnViewPreferencesChanged() => InvokeAsync(StateHasChanged);

    private bool IsCompact => ViewPreferences.Density == ResourceListDensity.Compact;

    // The time a row shows, in the sidebar and in the full canvas's health column: when the resource stopped, once it
    // has, rather than when it started, since "Started 3 h ago" says little about a resource that exited a minute ago.
    // Older app hosts don't report a stop time, so a stopped resource without one still shows when it started.
    private (string Label, DateTime Time)? GetRowTime(ResourceViewModel resource) =>
        resource.IsStopped() && resource.StopTimeStamp is { } stopTimeStamp
            ? (Loc[nameof(Resources.Layout.ResourceHeaderStopped)], stopTimeStamp)
            : resource.StartTimeStamp is { } startTimeStamp
                ? (Loc[nameof(Resources.Layout.ResourceHeaderStarted)], startTimeStamp)
                : null;

    // The tooltip: only the exact time, for example "2:30:45 PM", since the row already shows the age.
    private string GetRowTimeTooltip((string Label, DateTime Time) rowTime) => FormatHelpers.FormatTooltipDateTime(TimeProvider, rowTime.Time);

    // The accessible name, for example "Stopped 1m ago (2:30:45 PM)". Unlike the tooltip, it contains the
    // short age the row shows, so the accessible name includes the visible text (WCAG 2.5.3, label in name:
    // https://www.w3.org/WAI/WCAG22/Understanding/label-in-name).
    private string GetRowTimeDescription((string Label, DateTime Time) rowTime, string tooltip) => $"{GetRowTimeText(rowTime)} ({tooltip})";

    // What a row shows: the verb, so a stopped resource doesn't read as running, and a short age ("Started 7m ago").
    private string GetRowTimeText((string Label, DateTime Time) rowTime)
    {
        var age = DashboardUIHelpers.FormatTimeAgo(
            TimeProvider.GetUtcNow() - new DateTimeOffset(rowTime.Time),
            Loc,
            useShortFormat: true,
            lessThanMinuteText: Loc[nameof(Resources.Layout.ResourceStartedAgeNow)]);

        return $"{rowTime.Label} {age}";
    }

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

    private static IEnumerable<CommandViewModel> GetHighlightedCommands(ResourceViewModel resource) => resource.Commands
        .Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden)
        .Take(DashboardUIHelpers.MaxHighlightedCommands);

    private IEnumerable<CommandViewModel> GetInlineRowCommands(ResourceViewModel resource) =>
        _isPaneFullCanvas ? GetHighlightedCommands(resource) : GetSidebarCommands(resource);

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

    private string? GetParentDescription(ResourceViewModel resource)
    {
        var parentName = resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName);
        if (string.IsNullOrEmpty(parentName))
        {
            return null;
        }

        var parent = _resourceByName.TryGetValue(parentName, out var value) ? GetResourceName(value) : parentName;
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

    private static Dictionary<string, IReadOnlyList<bool>> GetTreeGuides(IReadOnlyList<ResourceGridViewModel> rows)
    {
        var guides = new Dictionary<string, IReadOnlyList<bool>>(StringComparers.ResourceName);
        var ancestors = new List<ResourceGridViewModel>();
        foreach (var row in rows)
        {
            if (ancestors.Count > row.Depth)
            {
                ancestors.RemoveRange(row.Depth, ancestors.Count - row.Depth);
            }

            var continuation = new bool[row.Depth];
            // Ancestor trunks continue through descendants only while that ancestor
            // has another sibling. The current level always draws its elbow.
            for (var level = 0; level < row.Depth; level++)
            {
                var child = level + 1 == row.Depth ? row : ancestors[level + 1];
                continuation[level] = ancestors[level].Children[^1] != child;
            }
            guides.Add(row.Resource.Name, continuation);
            ancestors.Add(row);
        }
        return guides;
    }

    private bool IsCommandDisabled(ResourceViewModel resource, CommandViewModel command) =>
        DashboardClient.IsReadOnly || command.State == CommandViewModelState.Disabled || DashboardCommandExecutor.IsExecuting(resource.Name, command.Name);

    private List<MenuButtonItem> GetPaneGroupMenuItems(string groupKey, string groupName, bool isTag) =>
        ResourceMenuBuilder.CreateGroupMenuItems(groupName, $"resource-pane-group-menu-header-{Guid.NewGuid():N}",
            isTag ? new Icons.Regular.Size16.Tag() : null,
            () => GetPaneGroupMembers(groupKey),
            (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
            (resource, command) => EventCallback.Factory.Create(this, () => ExecuteResourceCommandAsync(resource, command)).InvokeAsync(),
            selectAllItem: new MenuButtonItem
            {
                Text = Loc[nameof(Dashboard.Resources.Layout.ResourcePaneGroupSelectAll)],
                Icon = new Icons.Regular.Size16.SelectAllOn(),
                // Read the rows when the item is clicked because the group can change while its menu is open.
                OnClick = () => EventCallback.Factory.Create(this, () => SelectResourceGroupAsync(new MouseEventArgs(), GetPaneGroupRowNames(groupKey), groupKey)).InvokeAsync()
            });

    private PaneSection? GetPaneSection(string key) => GetPaneSections().FirstOrDefault(section => IsPaneSection(section, key));

    private List<string> GetPaneGroupRowNames(string groupKey) => GetPaneSection(groupKey) is { } section ? GetRowNames(section) : [];

    private IReadOnlyList<ResourceViewModel> GetPaneGroupMembers(string groupKey) => GetPaneSection(groupKey)?.Resources.ToList() ?? [];

    private List<MenuButtonItem> GetResourceMenuItems(ResourceViewModel resource)
    {
        var items = new List<MenuButtonItem>();
        if (CanViewResourceTerminal(resource))
        {
            items.Add(new MenuButtonItem
            {
                Text = TerminalLoc[nameof(TerminalStrings.TerminalTitle)],
                Icon = new Icons.Regular.Size20.WindowConsole(),
                OnClick = () =>
                {
                    NavigateToResourceTerminal(resource);
                    return Task.CompletedTask;
                }
            });
        }

        ResourceMenuBuilder.AddMenuItems(
            items,
            resource,
            _resourceByName,
            onViewDetails: EventCallback.Empty,
            EventCallback.Factory.Create<CommandViewModel>(this, command => ExecuteResourceCommandAsync(resource, command)),
            (r, command) => DashboardCommandExecutor.IsExecuting(r.Name, command.Name),
            showViewDetails: false,
            showTerminalItem: false,
            showConsoleLogsItem: false,
            showUrls: false);
        var endpoints = GetResourceEndpointMenuItems(resource);
        if (endpoints.Count > 0)
        {
            if (items.Count > 0 && !items[^1].IsDivider)
            {
                items.Add(new MenuButtonItem { IsDivider = true });
            }
            items.AddRange(endpoints);
        }
        ResourceMenuBuilder.AddViewJsonMenuItem(items, resource, _resourceByName);
        return items;
    }

    private static List<MenuButtonItem> GetResourceEndpointMenuItems(ResourceViewModel resource) =>
        ResourceUrlHelpers.GetUrls(resource, includeInternalUrls: false, includeNonEndpointUrls: true)
            .Select(url =>
            {
                var address = DashboardUIHelpers.MaskQueryStringValues(url.OriginalUrlString);
                var text = url.DisplayName is { Length: > 0 } name ? $"{name}: {address}" : address;
                return url.Url is { } href
                    ? MenuButtonItem.CreateExternalLink(text, href, new Icons.Regular.Size16.Open(), tooltip: address)
                    : new MenuButtonItem { Text = text, Tooltip = address, IsDisabled = true };
            }).ToList();

    private bool CanViewResourceTerminal(ResourceViewModel resource) =>
        DashboardClient.IsEnabled && !DashboardClient.IsReadOnly && ResourceSelectHelpers.HasUsableTerminal(resource);

    private bool HasViewableResourceTerminal => _resourceByName.Values.Any(CanViewResourceTerminal);

    private string GetResourceTerminalUrl(ResourceViewModel resource) =>
        WithCurrentResourceViewState(DashboardUrls.TerminalsUrl(GetResourceName(resource)));

    internal string WithCurrentResourceViewState(string url)
    {
        var location = new Uri(NavigationManager.Uri);
        var query = HttpUtility.ParseQueryString(location.Query);
        // The destination path already identifies a single resource. Keep the remaining view state.
        query.Remove(DashboardUrls.ResourceSelectionQueryName);
        return url + (query.Count > 0 ? $"?{query}" : string.Empty) + location.Fragment;
    }

    private void NavigateToResourceTerminal(ResourceViewModel resource)
    {
        CloseDrawer();
        NavigationManager.NavigateTo(GetResourceTerminalUrl(resource));
    }

    private Task ExecuteResourceCommandAsync(string uniqueResourceName, string commandName)
    {
        // The row's handler is shared across renders, so the resource and command are resolved when it runs: the
        // resource may have been replaced by an update since the handler was created.
        if (!_resourceByName.TryGetValue(uniqueResourceName, out var resource) ||
            resource.Commands.FirstOrDefault(c => string.Equals(c.Name, commandName, StringComparisons.CommandName)) is not { } command)
        {
            return Task.CompletedTask;
        }

        return ExecuteResourceCommandAsync(resource, command);
    }

    private Task ExecuteResourceCommandAsync(ResourceViewModel resource, CommandViewModel command)
    {
        if (resource.IsParameter &&
            string.Equals(command.Name, CommandViewModel.SetParameterCommand, StringComparisons.CommandName))
        {
            // The parameter editor is on its Overview, so this does nothing when the parameter is already selected.
            NavigationManager.NavigateTo(DashboardUrls.ResourceOverviewUrl(GetResourceName(resource)));
            return Task.CompletedTask;
        }

        return DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);
    }

    internal string GetResourceName(ResourceViewModel resource) =>
        IsReplica(resource) ? resource.Name : resource.DisplayName;

    private static string GetRowIconColor(string name, bool isUnavailable) =>
        isUnavailable
            ? "var(--colorNeutralForeground3)"
            : $"var(--resource-row-icon-forced-color, {ColorGenerator.Instance.GetColorVariableByKey(name)})";

    internal bool IsReplica(ResourceViewModel resource) =>
        GetDuplicateDisplayNames().Contains(resource.DisplayName);

    private HashSet<string> GetDuplicateDisplayNames()
    {
        // Renders and command completions (which continue on the thread pool) can both get here, while the resource
        // subscription updates the resources and then the version on another thread. The set and the version it was
        // built for are published together as one immutable snapshot, so concurrent rebuilds can't pair a set built
        // from older resources with a newer version, which would keep it stale until the next resource update. A
        // snapshot built while an update is in progress is labeled with the earlier version and rebuilt next time.
        var version = Volatile.Read(ref _resourceVersion);
        var snapshot = Volatile.Read(ref _duplicateDisplayNames);
        if (snapshot.Version != version)
        {
            var seen = new HashSet<string>(StringComparers.ResourceName);
            var duplicates = new HashSet<string>(StringComparers.ResourceName);
            foreach (var resource in _resourceByName.Values)
            {
                if (!seen.Add(resource.DisplayName))
                {
                    duplicates.Add(resource.DisplayName);
                }
            }

            snapshot = new DuplicateDisplayNames(version, duplicates);
            Volatile.Write(ref _duplicateDisplayNames, snapshot);
        }

        return snapshot.Names;
    }

    private sealed record DuplicateDisplayNames(int Version, HashSet<string> Names);

    private RowHandlers GetRowHandlers(ResourceViewModel resource)
    {
        if (!_rowHandlers.TryGetValue(resource.Name, out var handlers))
        {
            handlers = new RowHandlers(this, resource.Name);
            _rowHandlers[resource.Name] = handlers;
        }

        return handlers;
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
        foreach (var name in _rowHandlers.Keys.Where(name => !_resourceByName.ContainsKey(name)).ToList())
        {
            _rowHandlers.Remove(name);
        }

        if (_telemetryRowClicks.Count > 0)
        {
            var telemetryNames = _telemetryOnlyResources.Select(resource => resource.Name).ToHashSet(StringComparers.ResourceName);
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

    private bool HasMultipleReplicas(ResourceViewModel resource) => GetDuplicateDisplayNames().Contains(resource.DisplayName);

    private OtlpResource? GetTelemetryResource(ResourceViewModel resource) => _telemetryResourcesByName.GetValueOrDefault(resource.Name);

    private List<string> GetTelemetrySignals(OtlpResource resource)
    {
        var availability = _resourceSignalAvailability.GetValueOrDefault(resource.ResourceKey);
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
            var telemetryResource = GetTelemetryResource(resource);
            return CurrentTab switch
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

        return CurrentTab switch
        {
            ResourceTab.Parameters => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            ResourceTab.Terminal when !CanViewResourceTerminal(resource) => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            _ => GetTelemetryUnavailableReason(GetTelemetryResource(resource))
        };
    }

    // A telemetry source isn't part of the app model, so like a parameter it has no console logs or terminal. Choosing
    // it keeps the current page, which explains why it's empty (see GetSelectionUrl). Like the other rows, it's never
    // unavailable while the content is closed (see GetResourceUnavailableReason).
    private string? GetTelemetryRowUnavailableReason(OtlpResource resource) =>
        _isPaneFullCanvas ? null
        : CurrentTab switch
        {
            ResourceTab.Console => Loc[nameof(Resources.Layout.ResourcePaneTelemetrySourceNoConsoleLogs)].Value,
            ResourceTab.Terminal or ResourceTab.Parameters => Loc[nameof(Resources.Layout.ResourceTabUnavailable)].Value,
            _ => GetTelemetryUnavailableReason(resource)
        };

    private string? GetTelemetryUnavailableReason(OtlpResource? resource)
    {
        var availability = resource is not null ? _resourceSignalAvailability.GetValueOrDefault(resource.ResourceKey) : default;

        return CurrentTab switch
        {
            ResourceTab.StructuredLogs when !availability.HasLogs => Loc[nameof(Resources.Layout.ResourcePaneNoStructuredLogs)].Value,
            ResourceTab.Traces when !availability.HasTraces => Loc[nameof(Resources.Layout.ResourcePaneNoTraces)].Value,
            ResourceTab.Metrics when !availability.HasMetrics => Loc[nameof(Resources.Layout.ResourcePaneNoMetrics)].Value,
            _ => null
        };
    }

    internal int GetUnviewedErrorCount(ResourceViewModel resource)
    {
        return _unviewedErrorCounts is not null &&
            GetTelemetryResource(resource) is { } otlpResource &&
            _unviewedErrorCounts.TryGetValue(otlpResource.ResourceKey, out var count)
            ? count
            : 0;
    }

    /// <summary>
    /// Gets the telemetry source that matches <see cref="SelectedResourceName"/>, if any. Telemetry sources send
    /// telemetry without being part of the app model.
    /// </summary>
    internal TelemetryOnlyResource? SelectedTelemetryOnlyResource =>
        _selectedItems is [{ TelemetryOnly: { } telemetryOnly }] ? telemetryOnly : null;

    /// <summary>
    /// Gets the telemetry keys for the selected resources, or all sources in the current pane when there is
    /// no selection.
    /// </summary>
    internal IReadOnlyList<ResourceKey>? GetSelectionTelemetryKeys(IReadOnlyCollection<string>? resourceNames)
    {
        if (resourceNames is null || resourceNames.Count == 0)
        {
            resourceNames = _selectedResourceNames;
        }

        if (resourceNames.Count == 0)
        {
            return GetPaneTelemetryKeys(includeHiddenResources: _filter.ShowHiddenResources);
        }

        // Resolve even a single selection here. A page opened before the resource's first signal can
        // still have its "all resources" key; returning null would widen the query when telemetry arrives.
        var keys = new List<ResourceKey>();
        foreach (var item in GetSelectionItems(resourceNames))
        {
            var otlpResource = item.Resource is { } resource ? GetTelemetryResource(resource) : item.TelemetryOnly?.Resource;
            if (otlpResource is not null && !keys.Contains(otlpResource.ResourceKey))
            {
                keys.Add(otlpResource.ResourceKey);
            }
        }

        return keys;
    }

    /// <summary>
    /// Gets the names the given resources report their telemetry under, or the current selection's when none are given:
    /// what metric pins are kept by (see <see cref="MetricPinStore"/>). Unlike <see cref="GetSelectionTelemetryKeys"/>,
    /// it includes resources that haven't sent telemetry yet, so a pin made now applies to them once they do. A
    /// resource's replicas report its name, its display name in the app model.
    /// </summary>
    internal IReadOnlyList<string> GetSelectionPinResourceNames(IReadOnlyCollection<string>? resourceNames)
    {
        if (resourceNames is null || resourceNames.Count == 0)
        {
            resourceNames = _selectedResourceNames;
        }

        IEnumerable<string> names;
        if (resourceNames.Count > 0)
        {
            names = GetSelectionItems(resourceNames).Select(item =>
                item.Resource is { } resource
                    ? GetPinResourceName(resource)
                    : item.TelemetryOnly?.Resource.ResourceKey.Name)
                .OfType<string>();
        }
        else
        {
            // All resources: the app's resources, parameters with telemetry, and the telemetry sources while the pane
            // lists them. A parameter only has telemetry when a source reports under its name.
            names = GetOrderableResources().Select(GetPinResourceName)
                .Concat(_resourceByName.Values.Where(r => r.IsParameter).Select(GetTelemetryResource).OfType<OtlpResource>().Select(r => r.ResourceKey.Name));
            if (!DashboardClient.IsEnabled || ShowTelemetryOnlyResources)
            {
                names = names.Concat(_telemetryOnlyResources.Select(r => r.Resource.ResourceKey.Name));
            }
        }

        return [.. names.Distinct(StringComparers.ResourceName)];

        // The name the resource's telemetry has, or will have: its display name, which replicas share.
        string GetPinResourceName(ResourceViewModel resource) => GetTelemetryResource(resource)?.ResourceKey.Name ?? resource.DisplayName;
    }

    internal IReadOnlyList<ResourceKey> GetPaneTelemetryKeys(bool includeHiddenResources)
    {
        // "All resources" covers the app's resources, and the telemetry sources while the pane lists them. A parameter
        // only has telemetry when a source reports under its name.
        var keys = _resourceByName.Values
            .Where(r => !r.IsResourceHidden(includeHiddenResources))
            .Select(GetTelemetryResource).OfType<OtlpResource>().Select(r => r.ResourceKey);
        if (!DashboardClient.IsEnabled || ShowTelemetryOnlyResources)
        {
            keys = keys.Concat(_telemetryOnlyResources.Select(r => r.Resource.ResourceKey));
        }

        return keys.Distinct().ToList();
    }

    /// <summary>
    /// Gets the title for the page when nothing is selected.
    /// </summary>
    private string GetScopeTitle() =>
        Loc[DashboardClient.IsEnabled ? nameof(Resources.Layout.ResourceHeaderAllResources) : nameof(Resources.Layout.TelemetryHeaderAllSources)];

    // Sets the filter's "Telemetry sources" option (see GetFilterGroups).
    private async Task SetTelemetrySourcesShownAsync(bool shown)
    {
        if (_showTelemetryOnlyResources == shown)
        {
            return;
        }

        _showTelemetryOnlyResources = shown;
        // Remembered in the browser, as the toggle this option replaced was. The value lists the kinds shown, and
        // telemetry sources is the only one that can still be hidden (see where it's read).
        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourcePaneKinds, shown ? TelemetrySourcesKind : string.Empty);

        // "All resources" covers telemetry sources only while they're listed, so pages showing all resources refresh.
        ResourcesChanged?.Invoke();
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
    /// Gets the replicas that run now of the resource a missing replica belonged to. A replica's name is its resource's
    /// display name and a suffix ("catalogservice-wfpmezqc"), and restarting the app replaces it with a replica under
    /// a new suffix, so a page left open on the old name finds nothing. Resources whose name is their display name
    /// aren't replicas, and "catalog-shell" isn't a replica of "catalog": the suffix has no hyphen.
    /// </summary>
    internal List<ResourceViewModel> GetReplacementReplicas(string missingName) =>
        _resourceByName.Values
            .Where(resource => !string.Equals(resource.Name, resource.DisplayName, StringComparisons.ResourceName) &&
                missingName.Length > resource.DisplayName.Length + 1 &&
                missingName.StartsWith(resource.DisplayName + "-", StringComparisons.ResourceName) &&
                !missingName.AsSpan(resource.DisplayName.Length + 1).Contains('-'))
            .OrderBy(resource => resource.Name, StringComparers.ResourceName)
            .ToList();

    /// <summary>
    /// Gets a value indicating whether an app model resource is one of the named resources. Names are either the
    /// resource's unique name or, for resources without replicas, its display name.
    /// </summary>
    internal static bool IsResourceInSelection(ResourceViewModel resource, IReadOnlyCollection<string> resourceNames) =>
        resourceNames.Contains(resource.Name, StringComparers.ResourceName) ||
        resourceNames.Contains(resource.DisplayName, StringComparers.ResourceName);

    /// <summary>
    /// Adds the current multi-resource selection to a page URL, so changing page state such as filters keeps the
    /// selection. A single selected resource is already part of the page's URL path.
    /// </summary>
    internal string AddSelectionToUrl(string url) => _selectedResourceNames.Count > 1 ? DashboardUrls.AddResourceSelection(url, _selectedResourceNames) : url;

    internal bool IsTabAvailable(ResourceTab tab) => IsTabAvailable(tab, _selectedItems);

    private bool IsTabAvailable(ResourceTab tab, IReadOnlyList<SelectedResourceItem> selection)
    {
        if (tab == ResourceTab.Terminal)
        {
            return selection is [{ Resource: { } resource }] && CanViewResourceTerminal(resource);
        }

        if (tab == ResourceTab.Parameters)
        {
            return DashboardClient.IsEnabled &&
                selection.Count == 0 &&
                _resourceByName.Values.Any(r => r.IsParameter);
        }

        // Console logs come from the app host.
        if (!DashboardClient.IsEnabled && tab is ResourceTab.Console)
        {
            return false;
        }

        if (selection.Count == 0)
        {
            // Without a selection the telemetry pages list every resource, so all of them are available.
            return true;
        }

        // With several selected resources, a tab is available when any of them supports it.
        return selection.Any(item => IsTabAvailable(tab, item));
    }

    private bool IsTabAvailable(ResourceTab tab, SelectedResourceItem item)
    {
        if (item.Resource is { } resource)
        {
            // A parameter usually has no telemetry, but telemetry named after it is its own, as it is for any resource.
            var telemetryResource = GetTelemetryResource(resource);
            return tab switch
            {
                ResourceTab.Overview => true,
                // Parameters don't run, so they have no console logs.
                ResourceTab.Console => !resource.IsParameter,
                ResourceTab.Traces => telemetryResource is not null,
                _ => telemetryResource is { UninstrumentedPeer: false }
            };
        }

        if (item.TelemetryOnly is not null)
        {
            return tab is ResourceTab.Overview or ResourceTab.StructuredLogs or ResourceTab.Traces or ResourceTab.Metrics;
        }

        // The resource isn't known (yet). Keep the tab so the page can report it.
        return tab == CurrentTab;
    }

    private static string? GetRouteResourceName(IReadOnlyList<string> resourceNames, string? activeResourceName) =>
        resourceNames.Count switch
        {
            0 => null,
            1 => resourceNames[0],
            _ => activeResourceName is not null && resourceNames.Contains(activeResourceName, StringComparers.ResourceName) ? activeResourceName : null
        };

    internal static string GetTabUrl(ResourceTab tab, IReadOnlyList<string> resourceNames, string? activeResourceName = null)
    {
        if (resourceNames.Count > 1)
        {
            // The metrics page displays one resource's instruments at a time, and keeps the displayed resource in
            // the URL path.
            var url = tab switch
            {
                ResourceTab.Overview => DashboardUrls.ResourceOverviewUrl(),
                ResourceTab.Parameters => DashboardUrls.ParametersUrl(),
                ResourceTab.Console => DashboardUrls.ConsoleLogsUrl(),
                ResourceTab.Terminal => DashboardUrls.TerminalsUrl(),
                ResourceTab.StructuredLogs => DashboardUrls.StructuredLogsUrl(),
                ResourceTab.Traces => DashboardUrls.TracesUrl(),
                ResourceTab.Metrics => DashboardUrls.MetricsUrl(GetRouteResourceName(resourceNames, activeResourceName)),
                _ => throw new InvalidOperationException($"Unexpected tab: {tab}")
            };

            return DashboardUrls.AddResourceSelection(url, resourceNames);
        }

        var resourceName = resourceNames.Count == 1 ? resourceNames[0] : null;
        return tab switch
        {
            ResourceTab.Overview => DashboardUrls.ResourceOverviewUrl(resourceName),
            ResourceTab.Parameters => resourceName is null
                ? DashboardUrls.ParametersUrl()
                : DashboardUrls.AddResourceSelection(DashboardUrls.ParametersUrl(), [resourceName]),
            ResourceTab.Console => DashboardUrls.ConsoleLogsUrl(resourceName),
            ResourceTab.Terminal => DashboardUrls.TerminalsUrl(resourceName),
            ResourceTab.StructuredLogs => DashboardUrls.StructuredLogsUrl(resourceName),
            ResourceTab.Traces => DashboardUrls.TracesUrl(resourceName),
            ResourceTab.Metrics => DashboardUrls.MetricsUrl(resourceName),
            _ => throw new InvalidOperationException($"Unexpected tab: {tab}")
        };
    }

    /// <summary>
    /// Gets the URL that selects the given resources on the current tab. The tab stays open even when the selection
    /// has no data for it, such as a parameter on a telemetry page or a resource without a terminal, and the page
    /// explains why it's empty. The current page can supply URLs that preserve its view.
    /// </summary>
    private string GetSelectionUrl(IReadOnlyList<string> resourceNames)
    {
        var selection = GetSelectionItems(resourceNames);

        ResourceTab tab;
        if (CurrentTab == ResourceTab.Parameters && selection.Count > 0 ||
            CurrentTab == ResourceTab.Terminal && selection.Count > 1)
        {
            // The parameters view lists every parameter, and a parameter's editor is on its overview. The Terminals
            // page shows one resource's terminal. Every selection has an overview, including parameters and
            // telemetry sources.
            tab = ResourceTab.Overview;
        }
        else
        {
            tab = CurrentTab;
        }

        if (tab == CurrentTab && _selectionUrlProvider is { } registered && registered.Tab == tab)
        {
            var resourceName = GetRouteResourceName(resourceNames, RouteResourceName);
            var sameScope = resourceNames.SequenceEqual(_selectedResourceNames, StringComparers.ResourceName);
            var url = registered.Provider(resourceName, resourceNames, sameScope);
            return resourceNames.Count > 1 ? DashboardUrls.AddResourceSelection(url, resourceNames) : url;
        }

        return GetTabUrl(tab, resourceNames, RouteResourceName);
    }

    /// <summary>
    /// Gets the URL a resource row links to, which selects only that resource.
    /// </summary>
    private string GetRowUrl(string resourceName) => GetSelectionUrl([resourceName]);

    /// <summary>
    /// Handles a click on a resource row. A click selects the resource, Ctrl+click (Cmd+click on macOS) adds or
    /// removes it from the selection, and Shift+click selects the range of rows between the last clicked row and
    /// this one.
    /// </summary>
    private async Task OnRowClickAsync(MouseEventArgs e, string resourceName, string sectionKey)
    {
        _isResourcePickerOpen &= e.ShiftKey || e.CtrlKey || e.MetaKey;

        IReadOnlyList<string> selection;
        if (e.ShiftKey && ExtendSelection(sectionKey, resourceName) is { } range)
        {
            selection = range;
        }
        else if (e.CtrlKey || e.MetaKey)
        {
            var toggled = GetToggleBaseSelection();
            if (toggled.RemoveAll(n => string.Equals(n, resourceName, StringComparisons.ResourceName)) == 0)
            {
                toggled.Add(resourceName);
            }

            selection = toggled;
            _selectionAnchor = new(resourceName, sectionKey);
        }
        else
        {
            selection = [resourceName];
            _selectionAnchor = new(resourceName, sectionKey);
        }

        await NavigateToSelectionAsync(selection, preserveSidebarScroll: e.ShiftKey || e.CtrlKey || e.MetaKey);
    }

    // A single selected resource is shown by its row alone, so a one-resource group doesn't duplicate the highlight.
    private bool IsResourceGroupSelected(List<string> groupResourceNames) =>
        groupResourceNames.Count > 1 &&
        groupResourceNames.Count == _selectedItems.Count &&
        groupResourceNames.All(IsSelected);

    internal Task SelectGraphTagGroupAsync(string tagName, MouseEventArgs e, IEnumerable<ResourceViewModel> graphResources, bool showHiddenResources) => InvokeAsync(async () =>
    {
        var graphMembers = ResourceGraphMapper.GetTagMembers(graphResources, tagName, TagStore);
        if (graphMembers.Count == 0)
        {
            Logger.LogDebug("Tag group '{TagName}' is no longer available in the graph for selection.", tagName);
            return;
        }

        // A tag applies to every replica of a displayed member. Tagged parameters belong to the group
        // even though they never have graph nodes. Neither expansion uses the sidebar's filters.
        var displayNames = graphMembers.Select(r => r.DisplayName).ToHashSet(StringComparers.ResourceName);
        var visibleResources = _resourceByName.Values.Where(r => !r.IsResourceHidden(showHiddenResources));
        var replicas = visibleResources.Where(r => !r.IsParameter && displayNames.Contains(r.DisplayName));
        var parameters = ResourceGraphMapper.GetTagMembers(visibleResources.Where(r => r.IsParameter), tagName, TagStore);
        var members = graphMembers.Concat(replicas).Concat(parameters)
            .DistinctBy(r => r.Name, StringComparers.ResourceName);
        var selection = OrderTagGroupResources(members).Select(GetResourceName).ToList();
        await SelectResourceGroupAsync(e, selection, groupKey: null);
        StateHasChanged();
    });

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
    /// Shift+click extends the selection from the last clicked row through the whole group. A group that isn't selected
    /// from the pane has a <see langword="null"/> <paramref name="groupKey"/> and so has no range.
    /// </summary>
    private async Task SelectResourceGroupAsync(MouseEventArgs e, List<string> groupResourceNames, string? groupKey)
    {
        _isResourcePickerOpen &= e.ShiftKey || e.CtrlKey || e.MetaKey;
        if (groupResourceNames.Count == 0)
        {
            return;
        }

        if (e.ShiftKey && groupKey is not null && ExtendSelection(groupKey) is { } range)
        {
            await NavigateToSelectionAsync(range, preserveSidebarScroll: true);
            return;
        }

        IReadOnlyList<string> selection;
        if (e.CtrlKey || e.MetaKey)
        {
            // Like rows, a modifier click toggles the group's resources in the current selection.
            var toggled = GetToggleBaseSelection();
            if (groupResourceNames.All(n => toggled.Contains(n, StringComparers.ResourceName)))
            {
                toggled.RemoveAll(n => groupResourceNames.Contains(n, StringComparers.ResourceName));
            }
            else
            {
                toggled.AddRange(groupResourceNames.Where(n => !toggled.Contains(n, StringComparers.ResourceName)));
            }

            selection = toggled;
        }
        else
        {
            selection = groupResourceNames;
        }

        // Like a row, the clicked group anchors the next range at its own last row, not at whatever the selection ends with.
        _selectionAnchor = new(groupResourceNames[^1], groupKey);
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
        var reopenCurrentContent = IsAllSelected &&
            string.Equals(path.TrimEnd('/'), GetTabUrl(CurrentTab, []).TrimStart('/'), StringComparisons.UrlPath) &&
            (CurrentTab != ResourceTab.Metrics || query["meter"] is null && query["instrument"] is null);
        _selectionAnchor = null;
        var wasFullCanvas = _isPaneFullCanvas;

        // Remember the cleared selection so entering the overview later doesn't select a resource again.
        await SetStoredSelectionAsync([]);

        // On a narrow layout the list is a drawer over the page, and choosing a row closes it. From the home page
        // the navigation below leaves the table for the overview of all resources.
        SetResourceListVisible(false);
        if (!reopenCurrentContent)
        {
            var url = DashboardClient.IsEnabled && CurrentTab == ResourceTab.Overview ? DashboardUrls.ResourceListUrl() : GetSelectionUrl([]);
            _dockingNavigation = wasFullCanvas ? NavigationManager.ToAbsoluteUri(url).AbsoluteUri : null;
            NavigationManager.NavigateTo(url);
        }
    }

    /// <summary>
    /// Gets the selection a Ctrl+click (Cmd+click on macOS) adds to or removes from. On home it starts empty; on a page
    /// scoped to "All resources" it starts with every resource so the click can deselect a resource. Likewise a
    /// telemetry source's service name stands for each of its instances, so one instance can be deselected.
    /// </summary>
    private List<string> GetToggleBaseSelection()
    {
        if (!IsAllSelected)
        {
            return _selectedItems.Select(GetSelectionRowName).Distinct(StringComparers.ResourceName).ToList();
        }

        // "Select all" covers telemetry sources only while the pane lists them, as its telemetry scope does (see
        // GetPaneTelemetryKeys). Deselecting one resource must not add sources the filter hides.
        var names = GetAllResourceNames();
        if (DashboardClient.IsEnabled && ShowTelemetryOnlyResources)
        {
            names.AddRange(_telemetryOnlyResources.Select(r => r.Name).Where(n => !names.Contains(n, StringComparers.ResourceName)));
        }

        return names;
    }

    private async Task NavigateToSelectionAsync(IReadOnlyList<string> resourceNames, bool preserveSidebarScroll)
    {
        if (resourceNames.Count == 0)
        {
            // Clear the remembered selection before Overview can restore it during navigation.
            await SetStoredSelectionAsync(resourceNames);
        }

        var url = GetSelectionUrl(resourceNames);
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

    /// <summary>
    /// Gets the names of the resources that "All resources" stands for, in the order of the resource list. The pane's
    /// filters don't apply because they only narrow down the list.
    /// </summary>
    internal List<string> GetAllResourceNames()
    {
        if (!DashboardClient.IsEnabled)
        {
            return _telemetryOnlyResources.Select(r => r.Name).ToList();
        }

        var names = _resourceByName.Values
            .Where(r => !r.IsResourceHidden(_filter.ShowHiddenResources))
            .OrderBy(r => r.ResourceType)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance)
            .Select(GetResourceName)
            .ToList();

        return names;
    }

    /// <summary>
    /// Gets the names in the range from the last clicked row through the clicked row, or through all of the section's
    /// rows when its header was clicked and <paramref name="resourceName"/> is <see langword="null"/>. The row the range
    /// starts at is kept for the next Shift+click. Returns <see langword="null"/> when there's no visible row to start from.
    /// </summary>
    private List<string>? ExtendSelection(string sectionKey, string? resourceName = null)
    {
        // The selection can also change by navigating, for example with a link to a resource. Ranges then start at the
        // last selected resource, without knowing which of its rows was meant.
        var anchor = _selectionAnchor is not null && IsSelected(_selectionAnchor.ResourceName)
            ? _selectionAnchor
            : _selectedResourceNames is [.., var last] ? new(GetSelectionAnchorName(last), SectionKey: null) : null;

        // A resource with several tags has a row in each of their groups. A collapsed section's header stands for its rows.
        var rows = GetPaneSections()
            .Where(section => IsPaneSection(section, sectionKey) || !IsGroupCollapsed(section.Key))
            .SelectMany(section => GetRowNames(section).Select(name => (Name: name, IsClicked: IsPaneSection(section, sectionKey), section.Key)))
            .ToList();

        // The clicked row can be unknown, or no longer visible because its group was collapsed or the grouping changed.
        // Then prefer the resource's row in the clicked section, so the range doesn't include other groups, or else its first row.
        int[] anchorIndexes =
        [
            rows.FindIndex(row => IsAnchor(row.Name) && StringComparer.OrdinalIgnoreCase.Equals(row.Key, anchor?.SectionKey)),
            rows.FindIndex(row => IsAnchor(row.Name) && row.IsClicked),
            rows.FindIndex(row => IsAnchor(row.Name))
        ];
        var anchorIndex = anchorIndexes.FirstOrDefault(index => index >= 0, -1);
        var start = rows.FindIndex(IsTarget);
        if (anchorIndex < 0 || start < 0)
        {
            return null;
        }

        // Keep the row the range actually started at, so the next Shift+click doesn't pick the resource's row in another group.
        _selectionAnchor = new(rows[anchorIndex].Name, rows[anchorIndex].Key);
        var end = Math.Max(anchorIndex, rows.FindLastIndex(IsTarget));
        start = Math.Min(anchorIndex, start);
        return rows[start..(end + 1)].Select(row => row.Name).Distinct(StringComparers.ResourceName).ToList();

        bool IsAnchor(string name) => string.Equals(name, anchor?.ResourceName, StringComparisons.ResourceName);
        bool IsTarget((string Name, bool IsClicked, string Key) row) =>
            row.IsClicked && (resourceName is null || string.Equals(row.Name, resourceName, StringComparisons.ResourceName));
    }

    private static bool IsPaneSection(PaneSection section, string key) => StringComparer.OrdinalIgnoreCase.Equals(section.Key, key);

    private List<string> GetRowNames(PaneSection section) =>
        section is TelemetryPaneSection telemetry
            ? telemetry.Rows.Select(row => row.Name).ToList()
            : section.Resources.Select(GetResourceName).ToList();

    private string GetSelectionRowName(SelectedResourceItem item) =>
        item.Resource is { } resource ? GetResourceName(resource) : item.Name;

    private string GetSelectionAnchorName(string selectionName) =>
        _selectedItems.Find(item => item.Resource is not null && StringComparers.ResourceName.Equals(item.Name, selectionName)) is { } item
            ? GetSelectionRowName(item)
            : selectionName;

    private bool IsSelected(string resourceName) => _selectedItems.Any(item => StringComparers.ResourceName.Equals(GetSelectionRowName(item), resourceName));

    private bool IsSelected(ResourceViewModel resource) => _selectedItems.Any(item => StringComparers.ResourceName.Equals(item.Resource?.Name, resource.Name));

    private bool IsSelected(TelemetryOnlyResource resource) => _selectedItems.Any(item => item.TelemetryOnly == resource);

    // An empty selection scopes a page to all resources, but home is a list without a selection.
    private bool IsAllSelected => !IsResourceListShownAsHome && _selectedResourceNames.Count == 0;

    private string? GetRowAriaCurrent(bool isSelected) => isSelected ? (IsMultiSelection ? "true" : "page") : null;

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
        if (!IsPlainClick(e) || (tab == CurrentTab && !IsResourceListShownAsHome && _homeNavigation is null))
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
        NavigationManager.NavigateTo(href);

        return Task.CompletedTask;
    }

    private IEnumerable<TabItem> GetTabs()
    {
        if (CurrentTab == ResourceTab.Parameters)
        {
            yield return CreateTab(ResourceTab.Parameters, Loc[nameof(Resources.Layout.NavMenuParametersTab)], new Icons.Regular.Size24.Key(), isVisible: true);
            yield break;
        }

        // Tabs that don't apply are returned hidden rather than left out, so the menus and the strip agree on them.
        var errorCount = _selectedItems.Sum(i => i.Resource is { } r ? GetUnviewedErrorCount(r) : 0);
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
            isVisible: HasViewableResourceTerminal || CurrentTab == ResourceTab.Terminal);
        yield return CreateTab(ResourceTab.StructuredLogs, StructuredLogsLoc[nameof(Resources.StructuredLogs.StructuredLogsHeader)], new Icons.Regular.Size24.SlideTextSparkle(),
            isVisible: true, errorCount);
        yield return CreateTab(ResourceTab.Traces, Loc[nameof(Resources.Layout.NavMenuTracesTab)], new Icons.Regular.Size24.GanttChart(),
            isVisible: true);
        yield return CreateTab(ResourceTab.Metrics, Loc[nameof(Resources.Layout.NavMenuMetricsTab)], new Icons.Regular.Size24.ChartMultiple(),
            isVisible: true);

        TabItem CreateTab(ResourceTab tab, string text, Icon icon, bool isVisible, int errorCount = 0)
        {
            // Tabs are never disabled. A tab that doesn't apply to the selection still navigates, and the page explains why it is empty.
            return new TabItem(tab, text, icon, isVisible, GetTabUrl(tab), errorCount, IsTabAvailable(tab));
        }
    }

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
                Checked = tab.Tab == CurrentTab && !IsResourceListShownAsHome,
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
            var isActive = tab.Tab == CurrentTab && !IsResourceListShownAsHome;
            yield return new MobileNavMenuEntry(
                GetTabId(tab.Tab),
                tab.Text,
                () => isActive && _homeNavigation is null ? Task.CompletedTask : OpenTabAsync(tab.Tab),
                tab.Icon,
                IsActive: isActive,
                ErrorCount: tab.ErrorCount);
        }
    }

    internal static string GetHealthBucketLabelKey(HealthBucket status) => status switch
    {
        HealthBucket.Attention => nameof(Resources.Resources.HomeNeedsAttentionLabel),
        HealthBucket.Pending => nameof(Resources.Resources.HomePendingLabel),
        HealthBucket.Running => nameof(Resources.Resources.HomeRunningLabel),
        HealthBucket.Finished => nameof(Resources.Resources.HomeFinishedLabel),
        HealthBucket.NotStarted => nameof(Resources.Resources.HomeNotStartedLabel),
        HealthBucket.Unknown => nameof(Resources.Resources.HomeUnknownLabel),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    internal static string GetStateClass(ResourceViewModel resource) =>
        resource.IsParameter && resource.HasMissingParameterValueState()
            ? "state-warning"
            : resource.KnownState switch
            {
                KnownResourceState.Running when resource.HealthStatus is HealthStatus.Unhealthy or HealthStatus.Degraded => "state-warning",
                KnownResourceState.Running => "state-success",
                KnownResourceState.UnresolvedParameters => "state-warning",
                KnownResourceState.FailedToStart or KnownResourceState.RuntimeUnhealthy => "state-error",
                KnownResourceState.Exited or KnownResourceState.Finished when resource.TryGetNonZeroExitCode(out _) => "state-error",
                KnownResourceState.Starting or KnownResourceState.Building or KnownResourceState.Waiting or KnownResourceState.Stopping => "state-pending",
                null when resource.StateStyle == KnownResourceStateStyles.Error => "state-error",
                null when resource.StateStyle == KnownResourceStateStyles.Warning => "state-warning",
                null when resource.StateStyle == KnownResourceStateStyles.Success => "state-success",
                null when resource.IsStateInProgress => "state-pending",
                _ => "state-neutral"
            };

    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        _cts.Cancel();
        _subscribedMainLayout?.HomeNavigationStarting -= OnHomeNavigationStarting;
        _subscribedMainLayout?.ClearPageNavMenuEntries(_mobileNavMenuEntries);
        TagStore.Changed -= OnTagsChanged;
        ViewPreferences.Changed -= OnViewPreferencesChanged;
        DisplayStore.Changed -= OnDisplayChanged;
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

    internal sealed record ResourceLocation(ResourceTab Tab, string? RouteResourceName, IReadOnlyList<string> SelectedResourceNames, bool KeepSelection);

    /// <summary>
    /// A telemetry source listed in the resource pane.
    /// </summary>
    /// <param name="Name">The stable name that URLs and the selection use. See <see cref="GetTelemetrySourceName"/>.</param>
    /// <param name="DisplayName">The label shown for the source, which shortens GUID instance IDs.</param>
    /// <param name="Resource">The telemetry source.</param>
    internal sealed record TelemetryOnlyResource(string Name, string DisplayName, OtlpResource Resource);

    private sealed record SelectedResourceItem(string Name, ResourceViewModel? Resource, TelemetryOnlyResource? TelemetryOnly);

    // The row that Shift+click ranges start at. A resource with several tags has a row in each of their groups, so the
    // section identifies which one. It's null when the resource wasn't selected from a row or group in the pane.
    private sealed record SelectionAnchor(string ResourceName, string? SectionKey);

    private sealed record ResourceGroup(string? Value, List<ResourceViewModel> Resources);

    private abstract record PaneSection(string Key, IEnumerable<ResourceViewModel> Resources);

    private sealed record GroupPaneSection(string Key, ResourceGroup Group) : PaneSection(Key, Group.Resources);

    private sealed record TreePaneSection(IReadOnlyList<ResourceGridViewModel> Rows)
        : PaneSection(ResourcesSectionKey, Rows.Select(row => row.Resource));

    private sealed record ParametersPaneSection(IReadOnlyList<ResourceViewModel> Rows) : PaneSection(ParametersSectionKey, Rows);

    private sealed record TelemetryPaneSection(IReadOnlyList<TelemetryOnlyResource> Rows) : PaneSection(TelemetrySectionKey, []);

    private sealed record TabItem(ResourceTab Tab, string Text, Icon Icon, bool IsVisible, string Href, int ErrorCount, bool IsAvailable);

    /// <summary>
    /// The event handlers of a resource's row, and of its actions in the resource overview. They're created once per
    /// resource and reused by every render, so Blazor sees unchanged handlers and skips re-rendering the row's buttons
    /// and menus. Each handler resolves the current resource by its unique name when it runs. The name a row shows,
    /// and selects, is its display name unless another resource shares it, and a display name can equal another
    /// resource's unique name, so it can't be used to find the resource.
    /// </summary>
    private sealed class RowHandlers
    {
        private const int MaxCachedSectionClicks = 32;
        private readonly ResourcesLayout _layout;
        private readonly string _resourceName;
        private readonly Dictionary<string, EventCallback<MouseEventArgs>> _commands = new(StringComparers.CommandName);
        // A resource with several tags has a row, and so a click handler, in each of their groups.
        private readonly Dictionary<string, EventCallback<MouseEventArgs>> _clicks = new(StringComparer.OrdinalIgnoreCase);

        public RowHandlers(ResourcesLayout layout, string uniqueResourceName)
        {
            _layout = layout;
            _resourceName = uniqueResourceName;
            ToggleCollapse = EventCallback.Factory.Create<MouseEventArgs>(layout, () => layout.OnToggleCollapseAsync(uniqueResourceName));
            MenuItems = () => layout._resourceByName.TryGetValue(uniqueResourceName, out var resource) ? layout.GetResourceMenuItems(resource) : [];
        }

        public EventCallback<MouseEventArgs> ToggleCollapse { get; }

        public Func<IList<MenuButtonItem>> MenuItems { get; }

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
                    _layout._resourceByName.TryGetValue(_resourceName, out var resource)
                        ? _layout.OnRowClickAsync(e, _layout.GetResourceName(resource), sectionKey)
                        : Task.CompletedTask);
                _clicks[sectionKey] = callback;
            }

            return callback;
        }

        public EventCallback<MouseEventArgs> Command(string commandName)
        {
            if (!_commands.TryGetValue(commandName, out var callback))
            {
                callback = EventCallback.Factory.Create<MouseEventArgs>(_layout, () => _layout.ExecuteResourceCommandAsync(_resourceName, commandName));
                _commands[commandName] = callback;
            }

            return callback;
        }
    }
}

// Keep these types outside ResourcesLayout. [Layout(typeof(ResourcesLayout))] roots nested types for trimming,
// which also roots reflection-based members inherited by enums and delegates.

internal delegate string SelectionUrlProvider(string? routeResourceName, IReadOnlyList<string> resourceNames, bool sameScope);

internal enum ResourceTab
{
    Overview,
    Parameters,
    Console,
    Terminal,
    StructuredLogs,
    Traces,
    Metrics
}

internal enum ResourcePaneGrouping
{
    None,
    Tags,
    ResourceType,
    State
}
