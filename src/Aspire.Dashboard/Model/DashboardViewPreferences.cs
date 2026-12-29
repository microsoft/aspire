// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Utils;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Model;

/// <summary>
/// How much room each resource takes in the resource list.
/// </summary>
public enum ResourceListDensity
{
    // Keep the values stable for numeric preferences accepted by Enum.TryParse: 1 was Spacious, which was removed.
    /// <summary>
    /// Two lines per resource: the name, then its state and type.
    /// </summary>
    Comfortable = 0,

    /// <summary>
    /// One line per resource, with its state, type and persistence in aligned columns on the right.
    /// </summary>
    Compact = 2
}

/// <summary>
/// What the overview shows when all resources, a group or several resources are selected.
/// </summary>
public enum GroupOverview
{
    // Keep the remaining values stable for numeric preferences accepted by Enum.TryParse.
    /// <summary>
    /// The app's health, live activity, insights and recent problems.
    /// </summary>
    Summary = 1,

    /// <summary>
    /// A relationship graph of the resources.
    /// </summary>
    Graph
}

/// <summary>
/// The view preferences chosen in the settings. They're kept in the browser's local storage, and shared by the
/// settings panel and the views that apply them, which update as soon as a preference changes.
/// </summary>
public sealed class DashboardViewPreferences(ILocalStorage localStorage, IOptionsMonitor<DashboardOptions> options)
{
    private readonly Lock _lock = new();
    private Task<bool>? _loadTask;
    private (int Density, int GroupOverview, int HideEmptyPanels, int ShowAllResourceUrls) _versions;
    private GroupOverview _groupOverview = GroupOverview.Summary;

    private const ResourceListDensity DefaultDensity = ResourceListDensity.Comfortable;

    /// <summary>
    /// Gets the resource list's density.
    /// </summary>
    public ResourceListDensity Density { get; private set; } = DefaultDensity;

    /// <summary>
    /// Gets what the overview of several resources shows.
    /// </summary>
    /// <remarks>
    /// A graph choice stored before Dashboard:UI:DisableResourceGraph was set shows the summary instead. The stored
    /// choice is kept, so the graph comes back if the setting is removed.
    /// </remarks>
    public GroupOverview GroupOverview
    {
        get => _groupOverview == GroupOverview.Graph && !IsGraphEnabled ? GroupOverview.Summary : _groupOverview;
        private set => _groupOverview = value;
    }

    /// <summary>
    /// Gets a value indicating whether a resource's overview hides panels that have nothing to show.
    /// </summary>
    public bool HideEmptyPanels { get; private set; } = true;

    /// <summary>
    /// Gets whether all resource URLs are displayed directly in the resource list.
    /// </summary>
    public bool ShowAllResourceUrls { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the overview can show the resource graph, which Dashboard:UI:DisableResourceGraph turns off.
    /// </summary>
    public bool IsGraphEnabled => options.CurrentValue.UI.DisableResourceGraph != true;

    /// <summary>
    /// Raised when a preference changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Loads the stored preferences, once per circuit unless browser storage could not be read.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        var loadTask = _loadTask;
        if (loadTask is null || (loadTask.IsCompletedSuccessfully && !loadTask.Result))
        {
            _loadTask = loadTask = LoadAsync();
        }

        return loadTask;
    }

    public async Task SetDensityAsync(ResourceListDensity density)
    {
        lock (_lock)
        {
            if (Density == density)
            {
                return;
            }

            Density = density;
            _versions.Density++;
        }
        Changed?.Invoke();
        await localStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourceListDensity, density.ToString()).ConfigureAwait(false);
    }

    public async Task SetGroupOverviewAsync(GroupOverview groupOverview)
    {
        lock (_lock)
        {
            // Graph deep links and shortcuts go through here, so this is where a disabled graph is enforced.
            if (GroupOverview == groupOverview || (groupOverview == GroupOverview.Graph && !IsGraphEnabled))
            {
                return;
            }

            GroupOverview = groupOverview;
            _versions.GroupOverview++;
        }
        Changed?.Invoke();
        await localStorage.SetUnprotectedAsync(BrowserStorageKeys.GroupOverview, groupOverview.ToString()).ConfigureAwait(false);
    }

    public async Task SetHideEmptyPanelsAsync(bool hideEmptyPanels)
    {
        lock (_lock)
        {
            if (HideEmptyPanels == hideEmptyPanels)
            {
                return;
            }

            HideEmptyPanels = hideEmptyPanels;
            _versions.HideEmptyPanels++;
        }
        Changed?.Invoke();
        await localStorage.SetUnprotectedAsync(BrowserStorageKeys.HideEmptyPanels, hideEmptyPanels).ConfigureAwait(false);
    }

    public async Task SetShowAllResourceUrlsAsync(bool showAllResourceUrls)
    {
        lock (_lock)
        {
            if (ShowAllResourceUrls == showAllResourceUrls)
            {
                return;
            }

            ShowAllResourceUrls = showAllResourceUrls;
            _versions.ShowAllResourceUrls++;
        }
        Changed?.Invoke();
        await localStorage.SetUnprotectedAsync(BrowserStorageKeys.ShowAllResourceUrls, showAllResourceUrls).ConfigureAwait(false);
    }

    private async Task<bool> LoadAsync()
    {
        (int Density, int GroupOverview, int HideEmptyPanels, int ShowAllResourceUrls) versions;
        lock (_lock)
        {
            versions = _versions;
        }

        try
        {
            var snapshot = await localStorage.ReadSnapshotAsync([
                BrowserStorageKeys.ResourceListDensity,
                BrowserStorageKeys.GroupOverview,
                BrowserStorageKeys.HideEmptyPanels,
                BrowserStorageKeys.ShowAllResourceUrls
            ]).ConfigureAwait(false);

            var densityResult = snapshot.GetUnprotected<string>(BrowserStorageKeys.ResourceListDensity);
            var groupOverviewResult = snapshot.GetUnprotected<string>(BrowserStorageKeys.GroupOverview);
            var hideEmptyPanelsResult = snapshot.GetUnprotected<bool>(BrowserStorageKeys.HideEmptyPanels);
            var showAllUrlsResult = snapshot.GetUnprotected<bool>(BrowserStorageKeys.ShowAllResourceUrls);
            if (densityResult.ReadFailed || groupOverviewResult.ReadFailed || hideEmptyPanelsResult.ReadFailed || showAllUrlsResult.ReadFailed)
            {
                return false;
            }

            Task<ResourceListDensity> densityTask;
            Task<GroupOverview> groupOverviewTask;
            lock (_lock)
            {
                // Don't migrate a stored choice that was already edited while the snapshot was pending.
                densityTask = versions.Density == _versions.Density ? ReadDensityAsync(densityResult) : Task.FromResult(Density);
                groupOverviewTask = versions.GroupOverview == _versions.GroupOverview ? ReadGroupOverviewAsync(groupOverviewResult) : Task.FromResult(_groupOverview);
            }
            await Task.WhenAll(densityTask, groupOverviewTask).ConfigureAwait(false);

            var storedDensity = await densityTask.ConfigureAwait(false);
            var storedGroupOverview = await groupOverviewTask.ConfigureAwait(false);
            var storedHideEmptyPanels = !hideEmptyPanelsResult.Success || hideEmptyPanelsResult.Value;
            var storedShowAllUrls = showAllUrlsResult.Success && showAllUrlsResult.Value;
            bool changed;
            lock (_lock)
            {
                // A setter can also run while a migration is in flight.
                var density = versions.Density == _versions.Density ? storedDensity : Density;
                var groupOverview = versions.GroupOverview == _versions.GroupOverview ? storedGroupOverview : _groupOverview;
                var hideEmptyPanels = versions.HideEmptyPanels == _versions.HideEmptyPanels ? storedHideEmptyPanels : HideEmptyPanels;
                var showAllUrls = versions.ShowAllResourceUrls == _versions.ShowAllResourceUrls ? storedShowAllUrls : ShowAllResourceUrls;
                changed = density != Density || groupOverview != _groupOverview || hideEmptyPanels != HideEmptyPanels || showAllUrls != ShowAllResourceUrls;

                Density = density;
                GroupOverview = groupOverview;
                HideEmptyPanels = hideEmptyPanels;
                ShowAllResourceUrls = showAllUrls;
            }

            if (changed)
            {
                Changed?.Invoke();
            }

            return true;
        }
        catch (JSDisconnectedException)
        {
            // A migration write can also be interrupted. Load again if another component asks.
            return false;
        }
    }

    private async Task<ResourceListDensity> ReadDensityAsync(StorageResult<string> result)
    {
        // Rewrite the removed "Spacious" choice once so later loads don't need to migrate it again.
        if (result.Success && result.Value is "Spacious")
        {
            await localStorage.SetUnprotectedAsync(BrowserStorageKeys.ResourceListDensity, nameof(ResourceListDensity.Comfortable)).ConfigureAwait(false);
            return ResourceListDensity.Comfortable;
        }

        return result.Success && Enum.TryParse<ResourceListDensity>(result.Value, out var value) && Enum.IsDefined(value) ? value : DefaultDensity;
    }

    private async Task<GroupOverview> ReadGroupOverviewAsync(StorageResult<string> result)
    {
        // Earlier layouts were stored as "Cards" or "Resources". Replace those removed choices once,
        // so another opening cannot attempt to restore a layout that no longer exists.
        if (result.Success && result.Value is "Cards" or "Resources")
        {
            await localStorage.SetUnprotectedAsync(BrowserStorageKeys.GroupOverview, nameof(GroupOverview.Summary)).ConfigureAwait(false);
            return GroupOverview.Summary;
        }

        return result.Success && Enum.TryParse<GroupOverview>(result.Value, out var value) && Enum.IsDefined(value) ? value : GroupOverview.Summary;
    }
}
