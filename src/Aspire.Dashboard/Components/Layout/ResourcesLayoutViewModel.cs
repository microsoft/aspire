// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Web;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Humanizer;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// The state of <see cref="ResourcesLayout"/>: the resources and telemetry sources, the resource list's filter and
/// grouping, and the selection. It answers questions about that state, such as which rows the list shows and which
/// tabs the selection supports, while the layout handles rendering, navigation, browser storage and subscriptions.
/// </summary>
internal sealed class ResourcesLayoutViewModel
{
    public const string ResourcesSectionKey = "section:resources";
    public const string ParametersSectionKey = "section:parameters";
    public const string TelemetrySectionKey = "section:telemetry";

    private readonly IDashboardClient _dashboardClient;
    private readonly ResourceTagStore _tagStore;
    private readonly ResourceDisplayStore _displayStore;
    private readonly IStringLocalizer<Resources.Layout> _loc;
    private readonly IStringLocalizer<Columns> _columnsLoc;
    private readonly NavigationManager _navigationManager;
    private readonly Func<bool> _isResourceListShownAsHome;
    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    // Resources whose display name is shared by another resource, such as replicas, are shown by their unique name.
    // The set is rebuilt lazily when the resources change, so resolving a name doesn't scan every resource.
    private DuplicateDisplayNames _duplicateDisplayNames = new(Version: -1, Names: new(StringComparers.ResourceName));
    private int _resourceVersion;
    private Dictionary<string, OtlpResource> _telemetryResourcesByName = new(StringComparers.ResourceName);
    private Dictionary<ResourceKey, ResourceSignalAvailability> _resourceSignalAvailability = [];
    private List<TelemetryOnlyResource> _telemetryOnlyResources = [];
    private List<SelectedResourceItem> _selectedItems = [];
    private (ResourceTab Tab, SelectionUrlProvider Provider)? _selectionUrlProvider;
    // The layout cascades this to the pages as a fixed cascading value, so it's created once.
    private TraceDetailUrlProvider? _traceDetailUrlProvider;

    // isResourceListShownAsHome gets whether the resource list fills the page at the home URL. It's a callback because that
    // also depends on the viewport, which the layout owns.
    public ResourcesLayoutViewModel(
        IDashboardClient dashboardClient,
        ResourceTagStore tagStore,
        ResourceDisplayStore displayStore,
        IStringLocalizer<Resources.Layout> loc,
        IStringLocalizer<Columns> columnsLoc,
        NavigationManager navigationManager,
        Func<bool> isResourceListShownAsHome)
    {
        _dashboardClient = dashboardClient;
        _tagStore = tagStore;
        _displayStore = displayStore;
        _loc = loc;
        _columnsLoc = columnsLoc;
        _navigationManager = navigationManager;
        _isResourceListShownAsHome = isResourceListShownAsHome;
    }

    /// <summary>
    /// Gets the app model resources by their unique name. The resource subscription updates it on the thread pool.
    /// </summary>
    public ConcurrentDictionary<string, ResourceViewModel> ResourceByName => _resourceByName;

    /// <summary>
    /// Gets the resource list's filter.
    /// </summary>
    public ResourceFilter Filter { get; } = new();

    /// <summary>
    /// Gets or sets whether hidden resources are shown. Setting it raises <see cref="ShowHiddenResourcesChanged"/> when
    /// the value changes.
    /// </summary>
    public bool ShowHiddenResources
    {
        get => Filter.ShowHiddenResources;
        set
        {
            if (Filter.ShowHiddenResources == value)
            {
                return;
            }

            Filter.ShowHiddenResources = value;
            ShowHiddenResourcesChanged?.Invoke();
        }
    }

    /// <summary>
    /// Raised when <see cref="ShowHiddenResources"/> changes.
    /// </summary>
    public event Action? ShowHiddenResourcesChanged;

    /// <summary>
    /// Gets the overview status the resource list is filtered by, if any.
    /// </summary>
    public HealthBucket? OverviewStatusFilter => Filter.StatusPreset;

    /// <summary>
    /// Raised after <see cref="OverviewStatusFilter"/> changes. The view model is a fixed cascading value, so rendering the
    /// layout doesn't refresh the overview's selected status.
    /// </summary>
    public event Action? OverviewStatusFilterChanged;

    /// <summary>
    /// Gets whether the current page provides its own title, such as breadcrumbs, in place of the resource title on desktop.
    /// </summary>
    public bool HasPageHeaderTitle { get; private set; }

    /// <summary>
    /// Raised when <see cref="HasPageHeaderTitle"/> changes.
    /// </summary>
    public event Action? HasPageHeaderTitleChanged;

    /// <summary>
    /// Raised on the renderer's synchronization context after resources or the selection change, so pages that display
    /// data owned by the layout (such as the resource overview) can refresh.
    /// </summary>
    public event Action? ResourcesChanged;

    /// <summary>
    /// Raised when a page sets the URL provider for its tab's selection links (see <see cref="SetSelectionUrlProvider"/>),
    /// so the layout can render the resource list's links again.
    /// </summary>
    public event Action? SelectionUrlProviderChanged;

    /// <summary>
    /// Raised when a page asks to select resources (see <see cref="SelectTagGroupAsync"/>). The layout navigates to the
    /// selection, as it does for a click in the resource list.
    /// </summary>
    public event Func<SelectionRequest, Task>? SelectionRequested;

    /// <summary>
    /// Gets or sets the row that a Shift+click range in the resource list starts from.
    /// </summary>
    public SelectionAnchor? SelectionAnchor { get; set; }

    /// <summary>
    /// Gets or sets the property the resource list groups resources by.
    /// </summary>
    public ResourcePaneGrouping Grouping { get; set; }

    /// <summary>
    /// Gets or sets whether the filter shows telemetry sources. It's null until the saved filter loads or the user makes a
    /// choice.
    /// </summary>
    public bool? StoredShowTelemetryOnlyResources { get; set; }

    /// <summary>
    /// Gets whether the filter shows telemetry sources. The pane shows all sources by default.
    /// </summary>
    public bool ShowTelemetryOnlyResources => StoredShowTelemetryOnlyResources ?? true;

    /// <summary>
    /// Gets or sets a value indicating whether the initial resource snapshot has been received.
    /// </summary>
    public bool IsLoaded { get; set; }

    /// <summary>
    /// Gets or sets the tab of the current page.
    /// </summary>
    public ResourceTab CurrentTab { get; set; }

    /// <summary>
    /// Gets or sets the resource in the URL path of the current page. It's usually the selected resource, but with several
    /// selected resources, the metrics page uses it for the resource whose instruments are displayed.
    /// </summary>
    public string? RouteResourceName { get; set; }

    /// <summary>
    /// Gets or sets the number of unviewed error logs of each telemetry resource.
    /// </summary>
    public Dictionary<ResourceKey, int>? UnviewedErrorCounts { get; set; }

    /// <summary>
    /// Gets the telemetry sources that aren't part of the app model, ordered by display name.
    /// </summary>
    public IReadOnlyList<TelemetryOnlyResource> TelemetryOnlyResources => _telemetryOnlyResources;

    /// <summary>
    /// Gets or sets the names of the resources selected in the resource list, in selection order. The list is empty when no
    /// resource is selected, in which case telemetry pages show data from every resource. Call
    /// <see cref="UpdateSelectedItems"/> after changing it.
    /// </summary>
    public IReadOnlyList<string> SelectedResourceNames { get; set; } = [];

    /// <summary>
    /// Gets the resources and telemetry sources that <see cref="SelectedResourceNames"/> select.
    /// </summary>
    public IReadOnlyList<SelectedResourceItem> SelectedItems => _selectedItems;

    /// <summary>
    /// Gets a value indicating whether more than one resource is selected. A telemetry source's service name selects
    /// every instance of it, so one selected name can select several sources.
    /// </summary>
    public bool IsMultiSelection => _selectedItems.Count > 1;

    /// <summary>
    /// Gets the resource name when exactly one resource is selected, otherwise <c>null</c>.
    /// </summary>
    public string? SelectedResourceName => SelectedResourceNames.Count == 1 ? SelectedResourceNames[0] : null;

    /// <summary>
    /// Gets the app model resource that matches <see cref="SelectedResourceName"/>, if any.
    /// </summary>
    public ResourceViewModel? SelectedResource { get; private set; }

    /// <summary>
    /// Gets the app model resources of a multi-resource selection. Selected resources that only send telemetry are
    /// not included.
    /// </summary>
    public IEnumerable<ResourceViewModel> SelectedResources => _selectedItems.Select(i => i.Resource).OfType<ResourceViewModel>();

    /// <summary>
    /// Gets a value indicating whether resources are selected and all of them are parameters. A selection that also
    /// includes a telemetry source, or a name that doesn't match a resource, isn't parameter-only.
    /// </summary>
    public bool IsParameterOnlySelection => _selectedItems.Count > 0 && _selectedItems.All(i => i.Resource is { IsParameter: true });

    /// <summary>
    /// Gets a value indicating whether resources are selected and all of them are telemetry sources. A selection that
    /// also includes an app model resource, or a name that doesn't match a resource, isn't telemetry-only.
    /// </summary>
    public bool IsTelemetryOnlySelection => _selectedItems.Count > 0 && _selectedItems.All(i => i.TelemetryOnly is not null);

    /// <summary>
    /// Gets a value indicating whether resources are selected and none of them write console logs, because each is a
    /// parameter or a telemetry source.
    /// </summary>
    public bool IsSelectionWithoutConsoleLogs => _selectedItems.Count > 0 && _selectedItems.All(i => i.Resource is { IsParameter: true } || i.TelemetryOnly is not null);

    /// <summary>
    /// Gets a value indicating whether resources have loaded and the one selected name matches no resource or
    /// telemetry source. The resource header reports the same state.
    /// </summary>
    public bool IsSelectedResourceNotFound => IsLoaded && _selectedItems is [{ Resource: null, TelemetryOnly: null }];

    /// <summary>
    /// Gets the telemetry source that matches <see cref="SelectedResourceName"/>, if any. Telemetry sources send
    /// telemetry without being part of the app model.
    /// </summary>
    public TelemetryOnlyResource? SelectedTelemetryOnlyResource =>
        _selectedItems is [{ TelemetryOnly: { } telemetryOnly }] ? telemetryOnly : null;

    // An empty selection scopes a page to all resources, but home is a list without a selection.
    public bool IsAllSelected => !_isResourceListShownAsHome() && SelectedResourceNames.Count == 0;

    public IReadOnlyList<string> AvailableResourceTags => _tagStore.GetAllTags(_resourceByName.Values);

    public bool IsResourcePaneGrouped => _dashboardClient.IsEnabled && Grouping != ResourcePaneGrouping.None;

    public bool CanReorderResources => CanReorderPane && Grouping == ResourcePaneGrouping.None;

    public bool CanReorderGroups => CanReorderPane && Grouping != ResourcePaneGrouping.None;

    public bool HasViewableResourceTerminal => _resourceByName.Values.Any(CanViewResourceTerminal);

    private bool NoFiltersSet =>
        OverviewStatusFilter is null &&
        Filter.ResourceTypesToVisibility.Values.All(v => v) &&
        Filter.ResourceStatesToVisibility.Values.All(v => v) &&
        Filter.ResourceTagsToVisibility.Values.All(v => v);

    private bool CanReorderPane =>
        IsLoaded && _dashboardClient.IsEnabled &&
        Filter.TextFilter.Length == 0 && NoFiltersSet;

    /// <summary>
    /// Filters the resource list by an overview status, or clears the filter when that status is already selected. Call it
    /// on the renderer's synchronization context.
    /// </summary>
    public void ToggleOverviewStatusFilter(HealthBucket status)
    {
        Filter.SetStatusPreset(OverviewStatusFilter == status ? null : status);
        OverviewStatusFilterChanged?.Invoke();
    }

    /// <summary>
    /// Replaces the overview status filter with the equivalent state filter, so individual states can be changed.
    /// </summary>
    public void FreezeOverviewStatusFilter()
    {
        if (OverviewStatusFilter is null)
        {
            return;
        }

        Filter.FreezeStatusPreset();
        OverviewStatusFilterChanged?.Invoke();
    }

    /// <summary>
    /// Sets whether the current page fills <see cref="ResourcesLayoutNames.PageHeaderTitleSectionName"/>. A section outlet
    /// can't report whether it has content, so the page tells the layout to show its title instead of the resource title.
    /// </summary>
    public void SetHasPageHeaderTitle(bool value)
    {
        if (HasPageHeaderTitle != value)
        {
            HasPageHeaderTitle = value;
            HasPageHeaderTitleChanged?.Invoke();
        }
    }

    public void UpsertResource(ResourceViewModel resource)
    {
        _resourceByName[resource.Name] = resource;
        Interlocked.Increment(ref _resourceVersion);

        // New types and states are visible unless the user has hidden them already.
        Filter.ResourceTypesToVisibility.TryAdd(resource.ResourceType, true);
        Filter.ResourceStatesToVisibility.TryAdd(ResourceFilter.GetStateKey(resource), true);
    }

    public void RemoveResource(string resourceName)
    {
        _resourceByName.TryRemove(resourceName, out _);
        Interlocked.Increment(ref _resourceVersion);
    }

    public bool IsKnownResourceName(string name) =>
        ResourceViewModel.TryGetResourceByName(name, _resourceByName, out _);

    /// <summary>
    /// Recomputes <see cref="SelectedItems"/> and <see cref="SelectedResource"/> from <see cref="SelectedResourceNames"/>,
    /// the resources and the telemetry sources.
    /// </summary>
    public void UpdateSelectedItems()
    {
        _selectedItems = GetSelectionItems(SelectedResourceNames);

        SelectedResource = _selectedItems is [{ Resource: { } selected }] ? selected : null;
    }

    /// <summary>
    /// Gets the selection after switching between the live view and a recording. Selected resources that don't exist in the
    /// new run are replaced with the same resource in it, matched by persistent key: replica names end with a random suffix
    /// that differs between runs. Resources with no match are dropped, which shows every resource when none is left.
    /// </summary>
    /// <param name="persistentKeys">The persistent keys of the resources selected in the previous run, by resource name.</param>
    public List<string> GetSelectionInRun(IReadOnlyDictionary<string, string> persistentKeys)
    {
        var selection = new List<string>();
        foreach (var name in SelectedResourceNames)
        {
            string? match = null;
            if (IsKnownResourceName(name) || ResolveTelemetrySources(name).Count > 0)
            {
                match = name;
            }
            else if (persistentKeys.TryGetValue(name, out var persistentKey))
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

        return selection;
    }

    public void UpdateTelemetryOnlyResources(ITelemetryRepository telemetryRepository)
    {
        // Reuse the resource subscription's snapshot for signal availability and row lookups.
        // Looking up every row through GetResourceByCompositeName repeatedly scans all sources.
        var allTelemetryResources = telemetryRepository.GetResources(includeUninstrumentedPeers: true);
        // Composite names aren't unique: ("api-a", "1") and ("api", "a-1") both map to "api-a-1".
        // Leave ambiguous names unmapped rather than attributing another source's signals to an app resource.
        _telemetryResourcesByName = allTelemetryResources
            .GroupBy(r => r.ResourceKey.GetCompositeName(), StringComparers.ResourceName)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparers.ResourceName);
        _resourceSignalAvailability = telemetryRepository.GetResourceSignalAvailability();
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
    public List<SelectedResourceItem> GetSelectionItems(IEnumerable<string> resourceNames)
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
            (!_dashboardClient.IsEnabled || ShowTelemetryOnlyResources || IsSelected(r)) &&
            r.DisplayName.Contains(Filter.TextFilter, StringComparisons.UserTextSearch));

    public IEnumerable<ResourceViewModel> GetOrderableResources() =>
        _resourceByName.Values.Where(r => !r.IsParameter && !r.IsResourceHidden(Filter.ShowHiddenResources));

    public IEnumerable<ResourceGridViewModel> GetPaneRows()
    {
        var filteredResources = _displayStore.OrderResources(GetOrderableResources())
            .Where(MatchesResourceFilter)
            .Select(r => new ResourceGridViewModel { Resource = r })
            .ToList();

        // Nested resources are placed under their parent after sorting so children keep their order.
        return ResourceGridViewModel.OrderNestedResources(filteredResources, r => _displayStore.IsResourceCollapsed(r.PersistentKey))
            .Where(r => !r.IsHidden);
    }

    private List<ResourceViewModel> GetParameterPaneRows() =>
        _resourceByName.Values
            .Where(r => r.IsParameter && Filter.Matches(r))
            .OrderBy(r => r.HasMissingParameterValueState() ? 0 : 1)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance)
            .ToList();

    public IEnumerable<PaneSection> GetPaneSections()
    {
        if (_dashboardClient.IsEnabled)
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
        if (_dashboardClient.IsEnabled && Grouping != ResourcePaneGrouping.Tags && GetParameterPaneRows() is { Count: > 0 } parameterRows)
        {
            yield return new ParametersPaneSection(parameterRows);
        }
    }

    /// <summary>
    /// Gets the filtered resources grouped by the selected property. Text search matches group names or resources.
    /// </summary>
    public List<ResourceGroup> GetResourceGroups()
    {
        var resources = _resourceByName.Values.Where(r => !r.IsResourceHidden(Filter.ShowHiddenResources));
        var byTags = Grouping == ResourcePaneGrouping.Tags;
        var groups = byTags ? GetTagGroups(resources) : resources
            .Where(r => !r.IsParameter)
            .GroupBy(r => Grouping == ResourcePaneGrouping.ResourceType ? r.ResourceType
                : string.IsNullOrEmpty(r.State) ? nameof(KnownResourceState.Unknown) : r.State, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ResourceGroup(group.Key, group.OrderBy(r => r, ResourceViewModelNameComparer.Instance).ToList()))
            .OrderBy(group => GetGroupName(group.Value), StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Replay before filtering so a hidden anchor still determines the order of the remaining groups.
        return _displayStore.OrderGroups(Grouping.ToString(), groups, GetGroupOrderKey)
            .Where(group => !byTags || IsTagVisible(GetGroupOrderKey(group)))
            .Select(group =>
            {
                var textFilter = group.Value is not null && GetGroupName(group.Value).Contains(Filter.TextFilter, StringComparisons.UserTextSearch)
                    ? string.Empty
                    : Filter.TextFilter;
                return new ResourceGroup(group.Value, group.Resources.Where(r => Filter.Matches(r, textFilter)).ToList());
            })
            .Where(group => group.Resources.Count > 0)
            .ToList();
    }

    public string GetGroupName(string? value) => Grouping switch
    {
        ResourcePaneGrouping.Tags => value ?? _loc[nameof(Resources.Layout.ResourcePaneUntaggedGroup)],
        ResourcePaneGrouping.State => string.IsNullOrEmpty(value) ? _columnsLoc[nameof(Columns.UnknownStateLabel)] : value.Humanize(),
        _ => value ?? string.Empty
    };

    // Tags are normalized to nonempty values, so the empty key uniquely identifies the synthetic untagged group.
    public static string GetGroupOrderKey(ResourceGroup group) => group.Value ?? string.Empty;

    // Resources with multiple tags appear in each group; untagged resources initially appear last. Parameters are part of
    // the groups too, after the group's resources: an app tags a parameter like the resource that uses it, so the
    // parameter shows next to that resource.
    private List<ResourceGroup> GetTagGroups(IEnumerable<ResourceViewModel> resources)
    {
        var orderedResources = OrderTagGroupResources(resources).ToList();
        var tagsByResource = _tagStore.GetTagsByResource(orderedResources);
        var groups = new List<ResourceGroup>();
        foreach (var tag in _tagStore.GetAllTags(orderedResources))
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

    public static IOrderedEnumerable<ResourceViewModel> OrderTagGroupResources(IEnumerable<ResourceViewModel> resources) =>
        resources.OrderBy(r => r.IsParameter)
            .ThenBy(r => r.ResourceType)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance);

    // The tag filter keys untagged resources by the empty string, and tags missing from it are visible.
    private bool IsTagVisible(string tag) =>
        !Filter.ResourceTagsToVisibility.TryGetValue(tag, out var visible) || visible;

    public bool IsGroupCollapsed(string paneKey)
    {
        var (grouping, key) = SplitPaneKey(paneKey);
        return _displayStore.IsGroupCollapsed(grouping, key);
    }

    public string GetGroupKey(ResourceGroup group) => $"{Grouping}:{group.Value}";

    // Pane keys are "{grouping}:{value}", for example "Tags:frontend", "Tags:" for the untagged group, or
    // "section:telemetry". Values can contain ':', but grouping names and "section" can't, so split at the first one.
    public static (string Grouping, string Key) SplitPaneKey(string paneKey)
    {
        var separator = paneKey.IndexOf(':');
        return (paneKey[..separator], paneKey[(separator + 1)..]);
    }

    public IEnumerable<ResourceViewModel> GetFilterCountResources() =>
        _resourceByName.Values.Where(r => !r.IsResourceHidden(Filter.ShowHiddenResources));

    public void UpdateResourceTagFilters()
    {
        var resources = _resourceByName.Values.ToList();
        var tagsByResource = _tagStore.GetTagsByResource(resources);
        ColorGenerator.TagInstance.ResolveAll(tagsByResource.Values.SelectMany(tags => tags));
        var filterKeys = _tagStore.GetAllTags(resources).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (resources.Any(r => !tagsByResource.ContainsKey(r.DisplayName)))
        {
            filterKeys.Add(string.Empty);
        }

        foreach (var key in Filter.ResourceTagsToVisibility.Keys)
        {
            if (!filterKeys.Contains(key))
            {
                Filter.ResourceTagsToVisibility.TryRemove(key, out _);
            }
        }

        foreach (var key in filterKeys)
        {
            Filter.ResourceTagsToVisibility.TryAdd(key, true);
        }

        Filter.ResourceTagsByResource = tagsByResource;
    }

    public bool MatchesResourceFilter(ResourceViewModel resource) =>
        !resource.IsParameter && Filter.Matches(resource);

    public string GetReorderParentName(ResourceViewModel resource)
    {
        var parentName = resource.GetResourcePropertyValue(KnownProperties.Resource.ParentName);
        return parentName is not null && _resourceByName.TryGetValue(parentName, out var parent) && MatchesResourceFilter(parent)
            ? parentName : string.Empty;
    }

    public int GetHiddenResourceCount() => _resourceByName.Values.Count(r => r.IsResourceHidden(showHiddenResources: false));

    public static Dictionary<string, IReadOnlyList<bool>> GetTreeGuides(IReadOnlyList<ResourceGridViewModel> rows)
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

    private PaneSection? GetPaneSection(string key) => GetPaneSections().FirstOrDefault(section => IsPaneSection(section, key));

    public List<string> GetPaneGroupRowNames(string groupKey) => GetPaneSection(groupKey) is { } section ? GetRowNames(section) : [];

    public IReadOnlyList<ResourceViewModel> GetPaneGroupMembers(string groupKey) => GetPaneSection(groupKey)?.Resources.ToList() ?? [];

    public bool CanViewResourceTerminal(ResourceViewModel resource) =>
        _dashboardClient.IsEnabled && !_dashboardClient.IsReadOnly && ResourceSelectHelpers.HasUsableTerminal(resource);

    public string GetResourceName(ResourceViewModel resource) =>
        IsReplica(resource) ? resource.Name : resource.DisplayName;

    public bool IsReplica(ResourceViewModel resource) =>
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

    public OtlpResource? GetTelemetryResource(ResourceViewModel resource) => _telemetryResourcesByName.GetValueOrDefault(resource.Name);

    public ResourceSignalAvailability GetSignalAvailability(OtlpResource resource) =>
        _resourceSignalAvailability.GetValueOrDefault(resource.ResourceKey);

    public int GetUnviewedErrorCount(ResourceViewModel resource)
    {
        return UnviewedErrorCounts is not null &&
            GetTelemetryResource(resource) is { } otlpResource &&
            UnviewedErrorCounts.TryGetValue(otlpResource.ResourceKey, out var count)
            ? count
            : 0;
    }

    /// <summary>
    /// Gets the telemetry keys for the selected resources, or all sources in the current pane when there is
    /// no selection.
    /// </summary>
    public IReadOnlyList<ResourceKey>? GetSelectionTelemetryKeys(IReadOnlyCollection<string>? resourceNames)
    {
        if (resourceNames is null || resourceNames.Count == 0)
        {
            resourceNames = SelectedResourceNames;
        }

        if (resourceNames.Count == 0)
        {
            return GetPaneTelemetryKeys(includeHiddenResources: Filter.ShowHiddenResources);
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
    public IReadOnlyList<string> GetSelectionPinResourceNames(IReadOnlyCollection<string>? resourceNames)
    {
        if (resourceNames is null || resourceNames.Count == 0)
        {
            resourceNames = SelectedResourceNames;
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
            if (!_dashboardClient.IsEnabled || ShowTelemetryOnlyResources)
            {
                names = names.Concat(_telemetryOnlyResources.Select(r => r.Resource.ResourceKey.Name));
            }
        }

        return [.. names.Distinct(StringComparers.ResourceName)];

        // The name the resource's telemetry has, or will have: its display name, which replicas share.
        string GetPinResourceName(ResourceViewModel resource) => GetTelemetryResource(resource)?.ResourceKey.Name ?? resource.DisplayName;
    }

    public IReadOnlyList<ResourceKey> GetPaneTelemetryKeys(bool includeHiddenResources)
    {
        // "All resources" covers the app's resources, and the telemetry sources while the pane lists them. A parameter
        // only has telemetry when a source reports under its name.
        var keys = _resourceByName.Values
            .Where(r => !r.IsResourceHidden(includeHiddenResources))
            .Select(GetTelemetryResource).OfType<OtlpResource>().Select(r => r.ResourceKey);
        if (!_dashboardClient.IsEnabled || ShowTelemetryOnlyResources)
        {
            keys = keys.Concat(_telemetryOnlyResources.Select(r => r.Resource.ResourceKey));
        }

        return keys.Distinct().ToList();
    }

    /// <summary>
    /// Gets the replicas that run now of the resource a missing replica belonged to. A replica's name is its resource's
    /// display name and a suffix ("catalogservice-wfpmezqc"), and restarting the app replaces it with a replica under
    /// a new suffix, so a page left open on the old name finds nothing. Resources whose name is their display name
    /// aren't replicas, and "catalog-shell" isn't a replica of "catalog": the suffix has no hyphen.
    /// </summary>
    public List<ResourceViewModel> GetReplacementReplicas(string missingName) =>
        _resourceByName.Values
            .Where(resource => !string.Equals(resource.Name, resource.DisplayName, StringComparisons.ResourceName) &&
                missingName.Length > resource.DisplayName.Length + 1 &&
                missingName.StartsWith(resource.DisplayName + "-", StringComparisons.ResourceName) &&
                !missingName.AsSpan(resource.DisplayName.Length + 1).Contains('-'))
            .OrderBy(resource => resource.Name, StringComparers.ResourceName)
            .ToList();

    /// <summary>
    /// Adds the current multi-resource selection to a page URL, so changing page state such as filters keeps the
    /// selection. A single selected resource is already part of the page's URL path.
    /// </summary>
    public string AddSelectionToUrl(string url) => SelectedResourceNames.Count > 1 ? DashboardUrls.AddResourceSelection(url, SelectedResourceNames) : url;

    public bool IsTabAvailable(ResourceTab tab) => IsTabAvailable(tab, _selectedItems);

    public bool IsTabAvailable(ResourceTab tab, IReadOnlyList<SelectedResourceItem> selection)
    {
        if (tab == ResourceTab.Terminal)
        {
            return selection is [{ Resource: { } resource }] && CanViewResourceTerminal(resource);
        }

        if (tab == ResourceTab.Parameters)
        {
            return _dashboardClient.IsEnabled &&
                selection.Count == 0 &&
                _resourceByName.Values.Any(r => r.IsParameter);
        }

        // Console logs come from the app host.
        if (!_dashboardClient.IsEnabled && tab is ResourceTab.Console)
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

    // A single selected resource is shown by its row alone, so a one-resource group doesn't duplicate the highlight.
    public bool IsResourceGroupSelected(List<string> groupResourceNames) =>
        groupResourceNames.Count > 1 &&
        groupResourceNames.Count == _selectedItems.Count &&
        groupResourceNames.All(IsSelected);

    /// <summary>
    /// Gets the selection a Ctrl+click (Cmd+click on macOS) adds to or removes from. On home it starts empty; on a page
    /// scoped to "All resources" it starts with every resource so the click can deselect a resource. Likewise a
    /// telemetry source's service name stands for each of its instances, so one instance can be deselected.
    /// </summary>
    public List<string> GetToggleBaseSelection()
    {
        if (!IsAllSelected)
        {
            return _selectedItems.Select(GetSelectionRowName).Distinct(StringComparers.ResourceName).ToList();
        }

        // "Select all" covers telemetry sources only while the pane lists them, as its telemetry scope does (see
        // GetPaneTelemetryKeys). Deselecting one resource must not add sources the filter hides.
        var names = GetAllResourceNames();
        if (_dashboardClient.IsEnabled && ShowTelemetryOnlyResources)
        {
            names.AddRange(_telemetryOnlyResources.Select(r => r.Name).Where(n => !names.Contains(n, StringComparers.ResourceName)));
        }

        return names;
    }

    /// <summary>
    /// Gets the selection after clicking a group of resources. A click selects the group, and Ctrl+click (Cmd+click on
    /// macOS) toggles the group's resources in the current selection, as it does for a row.
    /// </summary>
    public List<string> GetGroupSelection(IReadOnlyList<string> groupResourceNames, bool toggle)
    {
        if (!toggle)
        {
            return groupResourceNames.ToList();
        }

        var toggled = GetToggleBaseSelection();
        if (groupResourceNames.All(n => toggled.Contains(n, StringComparers.ResourceName)))
        {
            toggled.RemoveAll(n => groupResourceNames.Contains(n, StringComparers.ResourceName));
        }
        else
        {
            toggled.AddRange(groupResourceNames.Where(n => !toggled.Contains(n, StringComparers.ResourceName)));
        }

        return toggled;
    }

    /// <summary>
    /// Selects the resources in a resource graph's tag group, as clicking the tag's group in the resource list does. Does
    /// nothing when the tag is no longer in the graph.
    /// </summary>
    /// <param name="tagName">The tag of the group to select.</param>
    /// <param name="toggle">Whether to add the group to, or remove it from, the selection instead of replacing it.</param>
    /// <param name="keepListPosition">Whether the resource list keeps its scroll position, and its picker stays open.</param>
    /// <param name="graphResources">The resources in the graph.</param>
    /// <param name="showHiddenResources">Whether the graph shows hidden resources.</param>
    public Task SelectTagGroupAsync(string tagName, bool toggle, bool keepListPosition, IEnumerable<ResourceViewModel> graphResources, bool showHiddenResources)
    {
        var members = GetTagGroupMembers(tagName, graphResources, showHiddenResources);
        if (members.Count == 0)
        {
            return Task.CompletedTask;
        }

        var selection = GetGroupSelection(members, toggle);
        // Like a row, the clicked group anchors the next range at its own last row, not at whatever the selection ends with.
        SelectionAnchor = new(members[^1], SectionKey: null);
        return SelectionRequested?.Invoke(new(selection, keepListPosition)) ?? Task.CompletedTask;
    }

    // The members are ordered as the resource list's tag group.
    private List<string> GetTagGroupMembers(string tagName, IEnumerable<ResourceViewModel> graphResources, bool showHiddenResources)
    {
        var graphMembers = ResourceGraphMapper.GetTagMembers(graphResources, tagName, _tagStore);
        if (graphMembers.Count == 0)
        {
            return [];
        }

        // A tag applies to every replica of a displayed member. Tagged parameters belong to the group
        // even though they never have graph nodes. Neither expansion uses the sidebar's filters.
        var displayNames = graphMembers.Select(r => r.DisplayName).ToHashSet(StringComparers.ResourceName);
        var visibleResources = _resourceByName.Values.Where(r => !r.IsResourceHidden(showHiddenResources));
        var replicas = visibleResources.Where(r => !r.IsParameter && displayNames.Contains(r.DisplayName));
        var parameters = ResourceGraphMapper.GetTagMembers(visibleResources.Where(r => r.IsParameter), tagName, _tagStore);
        var members = graphMembers.Concat(replicas).Concat(parameters)
            .DistinctBy(r => r.Name, StringComparers.ResourceName);

        return OrderTagGroupResources(members).Select(GetResourceName).ToList();
    }

    public void NotifyResourcesChanged() => ResourcesChanged?.Invoke();

    /// <summary>
    /// Gets the names of the resources that "All resources" stands for, in the order of the resource list. The pane's
    /// filters don't apply because they only narrow down the list.
    /// </summary>
    public List<string> GetAllResourceNames()
    {
        if (!_dashboardClient.IsEnabled)
        {
            return _telemetryOnlyResources.Select(r => r.Name).ToList();
        }

        var names = _resourceByName.Values
            .Where(r => !r.IsResourceHidden(Filter.ShowHiddenResources))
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
    public List<string>? ExtendSelection(string sectionKey, string? resourceName = null)
    {
        // The selection can also change by navigating, for example with a link to a resource. Ranges then start at the
        // last selected resource, without knowing which of its rows was meant.
        var anchor = SelectionAnchor is not null && IsSelected(SelectionAnchor.ResourceName)
            ? SelectionAnchor
            : SelectedResourceNames is [.., var last] ? new(GetSelectionAnchorName(last), SectionKey: null) : null;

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
        SelectionAnchor = new(rows[anchorIndex].Name, rows[anchorIndex].Key);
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

    public bool IsSelected(string resourceName) => _selectedItems.Any(item => StringComparers.ResourceName.Equals(GetSelectionRowName(item), resourceName));

    public bool IsSelected(ResourceViewModel resource) => _selectedItems.Any(item => StringComparers.ResourceName.Equals(item.Resource?.Name, resource.Name));

    public bool IsSelected(TelemetryOnlyResource resource) => _selectedItems.Any(item => item.TelemetryOnly == resource);

    /// <summary>
    /// Gets the URL of a trace's detail page that keeps the selection and the trace list's filters.
    /// </summary>
    public TraceDetailUrlProvider TraceDetailUrls => _traceDetailUrlProvider ??= GetTraceDetailUrl;

    // The provider builds the page URL; GetSelectionUrl still adds the multi-selection to it.
    public void SetSelectionUrlProvider(ResourceTab tab, SelectionUrlProvider provider)
    {
        _selectionUrlProvider = (tab, provider);
        SelectionUrlProviderChanged?.Invoke();
    }

    public void ClearSelectionUrlProvider(SelectionUrlProvider provider)
    {
        if (_selectionUrlProvider is { } registered && registered.Provider == provider)
        {
            _selectionUrlProvider = null;
        }
    }

    /// <summary>
    /// Gets the URL of the given tab for the resources currently selected in the resource list.
    /// </summary>
    public string GetTabUrl(ResourceTab tab)
    {
        if (tab == ResourceTab.Terminal && SelectedResourceNames.Count > 1)
        {
            // The Terminals page shows one resource's terminal. Several resources can't be shown, so open the page to
            // choose one. A single selected resource is kept even without a terminal, and the page explains why it's
            // empty.
            return DashboardUrls.TerminalsUrl();
        }

        if (SelectedResourceNames.Count == 1 && tab is ResourceTab.Overview or ResourceTab.Terminal &&
            CurrentTab is ResourceTab.Overview or ResourceTab.Terminal)
        {
            return ResourceViewStateHelpers.WithCurrentResourceViewState(_navigationManager, ResourceNavigation.GetTabUrl(tab, SelectedResourceNames, RouteResourceName));
        }

        return ResourceNavigation.GetTabUrl(tab, SelectedResourceNames, RouteResourceName);
    }

    /// <summary>
    /// Gets the URL that closes the current page's detail view, such as a trace or an instrument, keeping the page's
    /// other query values.
    /// </summary>
    public string? DetailParentUrl
    {
        get
        {
            var uri = _navigationManager.ToAbsoluteUri(_navigationManager.Uri);
            var path = _navigationManager.ToBaseRelativePath(uri.GetLeftPart(UriPartial.Path));
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var query = HttpUtility.ParseQueryString(uri.Query);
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
                parentUrl = ResourceNavigation.GetTabUrl(CurrentTab == ResourceTab.Terminal ? ResourceTab.Overview : CurrentTab, []);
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

    /// <summary>
    /// Gets the URL of a trace's detail page. It keeps the selection, and on the traces page, the trace list's filters.
    /// </summary>
    public string GetTraceDetailUrl(string traceId, string? spanId = null)
    {
        var url = DashboardUrls.AddResourceSelection(DashboardUrls.TraceDetailUrl(traceId, spanId), SelectedResourceNames);
        if (CurrentTab == ResourceTab.Traces)
        {
            var query = HttpUtility.ParseQueryString(_navigationManager.ToAbsoluteUri(_navigationManager.Uri).Query);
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

    /// <summary>
    /// Gets the URL that selects the given resources on the current tab. The tab stays open even when the selection
    /// has no data for it, such as a parameter on a telemetry page or a resource without a terminal, and the page
    /// explains why it's empty. The current page can supply URLs that preserve its view.
    /// </summary>
    public string GetSelectionUrl(IReadOnlyList<string> resourceNames)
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
            var resourceName = ResourceNavigation.GetRouteResourceName(resourceNames, RouteResourceName);
            var sameScope = resourceNames.SequenceEqual(SelectedResourceNames, StringComparers.ResourceName);
            var url = registered.Provider(resourceName, resourceNames, sameScope);
            return resourceNames.Count > 1 ? DashboardUrls.AddResourceSelection(url, resourceNames) : url;
        }

        return ResourceNavigation.GetTabUrl(tab, resourceNames, RouteResourceName);
    }

    /// <summary>
    /// Gets the URL a resource row links to, which selects only that resource.
    /// </summary>
    public string GetRowUrl(string resourceName) => GetSelectionUrl([resourceName]);

    /// <summary>
    /// A telemetry source listed in the resource pane.
    /// </summary>
    /// <param name="Name">The stable name that URLs and the selection use. See <see cref="GetTelemetrySourceName"/>.</param>
    /// <param name="DisplayName">The label shown for the source, which shortens GUID instance IDs.</param>
    /// <param name="Resource">The telemetry source.</param>
    internal sealed record TelemetryOnlyResource(string Name, string DisplayName, OtlpResource Resource);

    internal sealed record SelectedResourceItem(string Name, ResourceViewModel? Resource, TelemetryOnlyResource? TelemetryOnly);

    internal sealed record ResourceGroup(string? Value, List<ResourceViewModel> Resources);

    internal abstract record PaneSection(string Key, IEnumerable<ResourceViewModel> Resources);

    internal sealed record GroupPaneSection(string Key, ResourceGroup Group) : PaneSection(Key, Group.Resources);

    internal sealed record TreePaneSection(IReadOnlyList<ResourceGridViewModel> Rows)
        : PaneSection(ResourcesSectionKey, Rows.Select(row => row.Resource));

    internal sealed record ParametersPaneSection(IReadOnlyList<ResourceViewModel> Rows) : PaneSection(ParametersSectionKey, Rows);

    internal sealed record TelemetryPaneSection(IReadOnlyList<TelemetryOnlyResource> Rows) : PaneSection(TelemetrySectionKey, []);

    private sealed record DuplicateDisplayNames(int Version, HashSet<string> Names);
}

// The row that Shift+click ranges start at. A resource with several tags has a row in each of their groups, so the
// section identifies which one. It's null when the resource wasn't selected from a row or group in the pane.
internal sealed record SelectionAnchor(string ResourceName, string? SectionKey);

/// <summary>
/// A page's request to select resources.
/// </summary>
/// <param name="ResourceNames">The names of the resources to select.</param>
/// <param name="KeepListPosition">
/// Whether the resource list keeps its scroll position, and its picker stays open, as with a modifier click on a row.
/// </param>
internal sealed record SelectionRequest(IReadOnlyList<string> ResourceNames, bool KeepListPosition);
