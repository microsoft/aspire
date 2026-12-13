// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Shared.ConsoleLogs;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using IToastService = Microsoft.FluentUI.AspNetCore.Components.INotificationService;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Pages;

public sealed partial class ConsoleLogs : ComponentBase, IComponentWithTelemetry, IAsyncDisposable, IPageWithSessionAndUrlState<ConsoleLogs.ConsoleLogsViewModel, ConsoleLogs.ConsoleLogsPageState>
{
    private static readonly TimeSpan s_noLogsMessageDelay = TimeSpan.FromSeconds(1.5);

    [DebuggerDisplay("Resource = {Resource.Name}, IsCancellationRequested = {CancellationToken.IsCancellationRequested}")]
    private sealed class ConsoleLogsSubscription
    {
        private static int s_subscriptionId;

        private readonly CancellationTokenSource _cts = new();
        private readonly int _subscriptionId = Interlocked.Increment(ref s_subscriptionId);
        private readonly ILogger _logger;

        public ResourceViewModel Resource { get; }
        public string ResourcePrefix { get; set; }
        public Task? SubscriptionTask { get; set; }
        public LogEntries History { get; }
        public string Status { get; set; } = nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs);
        public bool Failed => Status == nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        // Accessed only by the log entry channel reader.
        public bool ReplaceHistoryOnNextLogs { get; set; }
        private long _cancelTimestamp;

        public CancellationToken CancellationToken { get; }
        public int SubscriptionId => _subscriptionId;

        public ConsoleLogsSubscription(ResourceViewModel resource, string resourcePrefix, ILogger logger, int maximumEntryCount)
        {
            Resource = resource;
            ResourcePrefix = resourcePrefix;
            _logger = logger;
            History = new LogEntries(maximumEntryCount);
            CancellationToken = _cts.Token;

            CancellationToken.Register(static state =>
            {
                var s = (ConsoleLogsSubscription)state!;
                s._logger.LogDebug("Canceling subscription {SubscriptionId} to {ResourceName}.", s.SubscriptionId, s.Resource.Name);
            }, this);
        }

        public void Cancel()
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            _cancelTimestamp = Stopwatch.GetTimestamp();
            _cts.Cancel();
            _logger.LogDebug("Canceling subscription for resource {ResourceName}.", Resource.Name);
        }

        public TimeSpan GetCancelElapsedTime() => Stopwatch.GetElapsedTime(_cancelTimestamp);

        public async Task WaitForCancellationAsync()
        {
            try
            {
                await TaskHelpers.WaitIgnoreCancelAsync(SubscriptionTask);
            }
            finally
            {
                _cts.Dispose();
            }
        }
    }

    [Inject]
    public required IOptions<DashboardOptions> Options { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required ILocalStorage LocalStorage { get; init; }

    [Inject]
    public required ISessionStorage SessionStorage { get; init; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    public ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    [Inject]
    public required ILogger<ConsoleLogs> Logger { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.ConsoleLogs> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> ResourcesLoc { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required ConsoleLogsManager ConsoleLogsManager { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required PauseManager PauseManager { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required ComponentTelemetryContextProvider TelemetryContextProvider { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }

    [Inject]
    public required IToastService ToastService { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; init; }

    /// <summary>
    /// The resources layout hosting this page. When present, the layout's resource pane selects the resource
    /// and displays resource commands, so the page doesn't display its own resource selector.
    /// </summary>
    [CascadingParameter]
    public ResourcesLayout? ResourcesLayout { get; set; }

    [CascadingParameter(Name = nameof(ResourcesLayout.ShowHiddenResources))]
    public bool? LayoutShowHiddenResources { get; set; }

    [Parameter]
    public string? ResourceName { get; set; }

    /// <summary>
    /// Gets or sets the resources selected in the resource list when several resources are selected. Their console
    /// logs are displayed together, like the logs of all resources.
    /// </summary>
    [Parameter]
    [SupplyParameterFromQuery(Name = DashboardUrls.ResourceSelectionQueryName)]
    public string[]? SelectedResourceNames { get; set; }

    private record struct LogEntryToWrite(LogEntry Entry, int? LineNumber);

    // Batches keep the subscription that read them so the reader can drop data queued before deselection.
    private record struct LogBatchToWrite(ConsoleLogsSubscription Subscription, IReadOnlyList<LogEntryToWrite> Entries, bool IsRetry = false);

    private readonly CancellationTokenSource _resourceSubscriptionCts = new();
    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    private readonly Channel<LogBatchToWrite> _logEntryChannel = Channel.CreateUnbounded<LogBatchToWrite>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    private ImmutableList<SelectViewModel<ResourceTypeDetails>>? _resources;
    private CancellationToken _resourceSubscriptionToken;
    private Task? _resourceSubscriptionTask;
    private Task? _logEntryChannelReaderTask;
    private readonly Dictionary<string, ConsoleLogsSubscription> _consoleLogsSubscriptions = new(StringComparers.ResourceName);
    internal int ConsoleLogSubscriptionCount => _consoleLogsSubscriptions.Count;
    private bool _isSubscribedToAll;
    // The single resource whose logs are shown, or null for every resource. It's set for a missing resource's
    // placeholder too, so its page knows the logs it shows belong to it. See OnParametersSetAsync.
    private string? _subscribedResourceName;
    private IReadOnlyList<string>? _allResourcesSelection;
    internal LogEntries _logEntries = null!;
    private readonly object _updateLogsLock = new object();
    private long _logSequence;
    private CancellationTokenSource? _showNoLogsMessageCts;
    private Task? _showNoLogsMessageDelayTask;
    private LogViewer? _logViewerRef;

    // UI
    private SelectViewModel<ResourceTypeDetails> _allResource = null!;
    private SelectViewModel<ResourceTypeDetails>? _missingResource;
    private AspirePageContentLayout? _contentLayout;
    private readonly List<CommandViewModel> _highlightedCommands = new();
    private readonly List<MenuButtonItem> _logsMenuItems = new();
    private readonly List<MenuButtonItem> _resourceMenuItems = new();

    // State
    private bool _showHiddenResources;
    private bool _showTimestamp;
    private bool _isTimestampUtc;
    private bool _noWrapLogs;
    private bool _showNoLogsMessage;
    private bool _consoleLogsWereLoaded = true;
    private string _logFilter = string.Empty;
    public ConsoleLogsViewModel PageViewModel { get; set; } = null!;
    private IDisposable? _consoleLogsFiltersChangedSubscription;
    private string? _layoutUnavailableConsoleLogsMessage;

    public string BasePath => DashboardUrls.ConsoleLogBasePath;
    public string SessionStorageKey => BrowserStorageKeys.ConsoleLogsPageState;

    protected override async Task OnInitializedAsync()
    {
        TelemetryContextProvider.Initialize(TelemetryContext);
        _resourceSubscriptionToken = _resourceSubscriptionCts.Token;
        _logEntries = new(DashboardUIHelpers.GetVirtualizedItemCount(Options.Value.Frontend.MaxConsoleLogCount));
        _allResource = new() { Id = null, Name = ControlsStringsLoc[nameof(ControlsStrings.LabelAll)] };
        PageViewModel = new ConsoleLogsViewModel { SelectedResource = GetFallbackOption(), Status = Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsLoadingResources)] };
        _logEntryChannelReaderTask = StartLogEntryChannelReaderTask();

        if (ResourcesLayout is { } layout)
        {
            layout.ResourcesChanged += OnLayoutResourcesChanged;
        }

        _consoleLogsFiltersChangedSubscription = ConsoleLogsManager.OnFiltersChanged(() => InvokeAsync(() =>
            SubscribeAsync(IsAllSelected(), PageViewModel.SelectedResource.Id?.InstanceId, resetLogs: true)));

        var consoleSettingsTask = LocalStorage.GetUnprotectedAsync<ConsoleLogConsoleSettings>(BrowserStorageKeys.ConsoleLogConsoleSettings);
        var showHiddenResourcesTask = SessionStorage.GetAsync<bool>(BrowserStorageKeys.ResourcesShowHiddenResources);
        var consoleLogsManagerTask = ConsoleLogsManager.EnsureInitializedAsync();

        var consoleSettingsResult = await consoleSettingsTask;
        if (consoleSettingsResult.Value is { } consoleSettings)
        {
            _showTimestamp = consoleSettings.ShowTimestamp;
            _isTimestampUtc = consoleSettings.IsTimestampUtc;
            _noWrapLogs = consoleSettings.NoWrapLogs;
        }

        var showHiddenResources = await showHiddenResourcesTask;
        if (showHiddenResources.Success)
        {
            _showHiddenResources = showHiddenResources.Value;
        }

        await consoleLogsManagerTask;

        var loadingTcs = new TaskCompletionSource();

        await TrackResourceSnapshotsAsync();

        // Wait for resource to be selected. If selected resource isn't available after a few seconds then stop waiting.
        try
        {
            await loadingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), _resourceSubscriptionToken);
            Logger.LogDebug("Loading task completed.");
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Load task canceled.");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Load timeout while waiting for resource {ResourceName}.", ResourceName);
            SetStatus(PageViewModel, nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsLogsNotYetAvailable));
        }

        async Task TrackResourceSnapshotsAsync()
        {
            if (!DashboardClient.IsEnabled)
            {
                return;
            }

            var (snapshot, subscription) = await DataSource.ResourceRepository.SubscribeResourcesAsync(_resourceSubscriptionToken);

            Logger.LogDebug("Received initial resource snapshot with {ResourceCount} resources.", snapshot.Length);

            foreach (var resource in snapshot)
            {
                var added = _resourceByName.TryAdd(resource.Name, resource);
                Debug.Assert(added, "Should not receive duplicate resources in initial snapshot data.");
            }

            UpdateResourcesList();

            // Set loading task result if the selected resource is already in the snapshot or there is no selected resource.
            if (ResourceName != null)
            {
                if (ResourceViewModel.TryGetResourceByName(ResourceName, _resourceByName, out var selectedResource))
                {
                    SetSelectedResourceOption(selectedResource);
                }
            }
            else
            {
                Logger.LogDebug("All resources selected.");
                loadingTcs.TrySetResult();
            }

            _resourceSubscriptionTask = Task.Run(async () =>
            {
                await foreach (var changes in subscription.WithCancellation(_resourceSubscriptionToken).ConfigureAwait(false))
                {
                    await InvokeAsync(async () =>
                    {
                        var selectedResourceName = PageViewModel.SelectedResource?.Id?.InstanceId;
                        var needsRender = false;

                        foreach (var (changeType, resource) in changes)
                        {
                            // An upsert can add a resource or update one already visible in the picker.
                            var isNewResource = changeType == ResourceViewModelChangeType.Upsert &&
                                !_resourceByName.ContainsKey(resource.Name) &&
                                !resource.IsResourceHidden(_showHiddenResources);

                            await OnResourceChanged(changeType, resource);

                            // Frequent updates to unselected resources shouldn't push stale values to the
                            // search input while its change is still being debounced.
                            needsRender |= changeType == ResourceViewModelChangeType.Delete || isNewResource ||
                                string.Equals(resource.Name, selectedResourceName, StringComparisons.ResourceName);

                            // The initial snapshot can be empty. Select the requested resource when it arrives.
                            if (ResourceName is not null && IsMissingResourceSelected() && changeType == ResourceViewModelChangeType.Upsert &&
                                string.Equals(ResourceName, resource.Name, StringComparisons.ResourceName))
                            {
                                SetSelectedResourceOption(resource);
                                needsRender = true;
                            }
                        }

                        if (needsRender)
                        {
                            UpdateMenuButtons();
                            StateHasChanged();
                        }
                    });
                }
            });
        }

        void SetSelectedResourceOption(ResourceViewModel resource)
        {
            PageViewModel.SelectedResource = GetSelectedOption();

            Logger.LogDebug("Selected console resource from name {ResourceName}.", ResourceName);
            loadingTcs.TrySetResult();
        }
    }

    private async Task StartLogEntryChannelReaderTask()
    {
        await foreach (var batch in _logEntryChannel.GetBatchesAsync(minReadInterval: TimeSpan.FromMilliseconds(100), cancellationToken: _resourceSubscriptionToken))
        {
            var hasNewLogEntry = false;
            lock (_updateLogsLock)
            {
                // Insert the read entries together: initial loads of several resources interleave their histories,
                // which LogEntries merges in one pass instead of moving the buffer for each entry.
                var entriesToInsert = new List<LogEntry>();
                foreach (var logBatch in batch)
                {
                    var subscription = logBatch.Subscription;
                    if (subscription.CancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    var resourceName = subscription.Resource.Name;
                    if (logBatch.IsRetry)
                    {
                        subscription.ReplaceHistoryOnNextLogs = true;
                        continue;
                    }

                    var entries = logBatch.Entries;
                    if (subscription.ReplaceHistoryOnNextLogs && entries.Any(e => e.Entry.Type != LogEntryType.Pause))
                    {
                        _logEntries.InsertSortedRange(entriesToInsert);
                        entriesToInsert.Clear();

                        // A restarted stream has independently numbered replay. Replace this source only
                        // when its first batch arrives, rather than guessing which old lines it repeats.
                        var retained = _logEntries.GetEntries()
                            .Where(e => e.Type == LogEntryType.Pause || !StringComparers.ResourceName.Equals(e.SourceResourceName, resourceName))
                            .Select(e => e.Clone()).ToList();
                        subscription.History.ClearLogsRetainingPauses();
                        _logEntries.ReplaceEntries(retained, GetBaseline(retained), static _ => true);
                        subscription.ReplaceHistoryOnNextLogs = false;
                    }

                    var sourceEntriesToInsert = new List<LogEntry>();
                    HashSet<LogPauseViewModel>? checkedPauses = null;
                    foreach (var (logEntry, sourceLineNumber) in entries)
                    {
                        logEntry.ResourcePrefix = subscription.ResourcePrefix;
                        if (logEntry.Pause is { } pause)
                        {
                            pause.ResourcePrefix = subscription.ResourcePrefix;
                        }
                        logEntry.SourceResourceName = resourceName;
                        logEntry.SourceLineNumber = sourceLineNumber;
                        // Console logs are filtered in the UI by the timestamp of the log entry.
                        var timestampFilterDate = ConsoleLogsManager.GetFilterDate(resourceName);

                        // Check if log entry is not displayed because of remove.
                        if (logEntry.Timestamp is not null && timestampFilterDate is not null && !(logEntry.Timestamp > timestampFilterDate))
                        {
                            continue;
                        }

                        // Check if log entry is not displayed because of pause.
                        if (_logEntries.FindPauseFilter(logEntry) is { } filteredPause)
                        {
                            if ((checkedPauses ??= []).Add(filteredPause))
                            {
                                _logEntries.InsertSortedRange(entriesToInsert);
                                entriesToInsert.Clear();
                                subscription.History.InsertSortedRange(sourceEntriesToInsert);
                                sourceEntriesToInsert.Clear();

                                var sourceHasPause = subscription.History.ContainsPause(filteredPause);
                                var viewerHasPause = _logEntries.ContainsPause(filteredPause);
                                if (!sourceHasPause || !viewerHasPause)
                                {
                                    // An evicted pause still filters replay; restore its row so hidden lines
                                    // contribute to the numbering of subsequent visible entries.
                                    var pauseEntry = LogEntry.CreatePause(filteredPause);
                                    pauseEntry.SourceSequence = ++_logSequence;
                                    if (!sourceHasPause)
                                    {
                                        subscription.History.InsertSorted(pauseEntry);
                                    }
                                    if (!viewerHasPause)
                                    {
                                        _logEntries.InsertSorted(pauseEntry.Clone());
                                    }
                                    hasNewLogEntry = true;
                                }
                            }
                            filteredPause.FilteredCount++;
                            continue;
                        }

                        if (sourceLineNumber is { } lineNumber)
                        {
                            SetInitialBaseline(_logEntries, logEntry, lineNumber);
                            SetInitialBaseline(subscription.History, logEntry, lineNumber);
                        }

                        checkedPauses?.Clear();
                        logEntry.SourceSequence = ++_logSequence;
                        if (logEntry.Type is LogEntryType.Pause)
                        {
                            logEntry.Pause!.SourceResourceName = resourceName;
                            // A pause filters the entries read after it, so it's inserted before them.
                            _logEntries.InsertSortedRange(entriesToInsert);
                            entriesToInsert.Clear();
                            subscription.History.InsertSortedRange(sourceEntriesToInsert);
                            sourceEntriesToInsert.Clear();
                            subscription.History.InsertSorted(logEntry);
                            _logEntries.InsertSorted(logEntry.Clone());
                        }
                        else
                        {
                            sourceEntriesToInsert.Add(logEntry);
                            entriesToInsert.Add(logEntry.Clone());
                        }
                        hasNewLogEntry = true;
                    }

                    subscription.History.InsertSortedRange(sourceEntriesToInsert);
                }

                _logEntries.InsertSortedRange(entriesToInsert);
            }

            await InvokeAsync(async () =>
            {
                if (hasNewLogEntry)
                {
                    _showNoLogsMessage = false;
                }

                await _logViewerRef.SafeRefreshDataAsync();
            });
        }
    }

    private static void SetInitialBaseline(LogEntries entries, LogEntry entry, int sourceLineNumber)
    {
        if (entries.BaseLineNumber is not null)
        {
            return;
        }

        // Only a preceding pause affects insertion; another source's hidden count can exceed this source's numbering.
        var precedingPause = entries.GetEntries().LastOrDefault(e =>
            entry.Timestamp is not { } timestamp || e.Timestamp is { } existing && existing <= timestamp)?.Pause;
        entries.BaseLineNumber = Math.Max(1, sourceLineNumber - (precedingPause?.FilteredCount ?? 0));
    }

    private static int? GetBaseline(IReadOnlyList<LogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].SourceLineNumber is not null)
            {
                // The insert after a leading pause adds its hidden lines to the baseline.
                return entries[i].LineNumber - (i > 0 ? entries[i - 1].Pause?.FilteredCount ?? 0 : 0);
            }
        }
        return null;
    }

    private SelectViewModel<ResourceTypeDetails> GetSelectedOption()
    {
        Debug.Assert(_resources is not null);
        // The visibility filter applies to the picker, not to an explicit link.
        var options = ResourceName is not null && !_showHiddenResources
            ? ResourceSelectHelpers.CreateOptions(_resourceByName, Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsUnknownState)], showHiddenResources: true)
            : _resources;
        return options.GetResource(Logger, ResourceName, canSelectGrouping: true, fallbackViewModel: GetFallbackOption());
    }

    // A page about one resource never falls back to every resource's logs: when the resource isn't known, for example
    // a replica that was replaced, the page selects a placeholder for it and shows no logs. The layout's header says
    // the resource wasn't found. If the resource appears later, the resource subscription selects it.
    private SelectViewModel<ResourceTypeDetails> GetFallbackOption()
    {
        if (ResourceName is null)
        {
            return _allResource;
        }

        if (_missingResource is null || !string.Equals(_missingResource.Name, ResourceName, StringComparisons.ResourceName))
        {
            _missingResource = new() { Id = null, Name = ResourceName };
        }

        return _missingResource;
    }

    private bool IsMissingResourceSelected() => _missingResource is not null && PageViewModel.SelectedResource == _missingResource;

    private string NoLogsForParameters => Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsNoLogsForParameters)].Value;

    private string? GetUnavailableConsoleLogsMessage() =>
        ResourcesLayout is null && GetSelectedResource() is { IsParameter: true }
            ? NoLogsForParameters
            : _layoutUnavailableConsoleLogsMessage;

    private string? GetLayoutUnavailableConsoleLogsMessage() => ResourcesLayout switch
    {
        { IsParameterOnlySelection: true } => NoLogsForParameters,
        { SelectedTelemetryOnlyResource: { } source } => Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsNoLogsForSelection), source.DisplayName].Value,
        _ => null
    };

    private void OnLayoutResourcesChanged()
    {
        // On direct navigation the layout can resolve the selected parameter or source after the page first renders.
        var message = GetLayoutUnavailableConsoleLogsMessage();
        if (_layoutUnavailableConsoleLogsMessage != message)
        {
            _layoutUnavailableConsoleLogsMessage = message;
            StateHasChanged();
        }
    }

    private void SetStatus(ConsoleLogsViewModel viewModel, string statusName)
    {
        Logger.LogDebug("Setting status to '{StatusName}'.", statusName);
        viewModel.Status = Loc[statusName];
    }

    protected override async Task OnParametersSetAsync()
    {
        Logger.LogDebug("Initializing console logs view model.");

        _layoutUnavailableConsoleLogsMessage = GetLayoutUnavailableConsoleLogsMessage();
        var showHiddenResources = LayoutShowHiddenResources ?? _showHiddenResources;
        var visibilityChanged = _showHiddenResources != showHiddenResources;
        if (visibilityChanged)
        {
            _showHiddenResources = showHiddenResources;
            UpdateResourcesList();
        }

        // In the resources layout, the resource list owns the selection. The page doesn't restore a resource
        // remembered in the session, which could differ from the selection.
        if (ResourcesLayout is null)
        {
            if (await this.InitializeViewModelAsync())
            {
                return;
            }
        }
        else
        {
            await UpdateViewModelFromQueryAsync(PageViewModel);
        }

        UpdateMenuButtons();

        // Determine if we're subscribing to "All" resources or a specific resource
        var isAllSelected = IsAllSelected();
        var selectedResourceName = PageViewModel.SelectedResource.Id?.InstanceId;

        // Check if subscription needs to change
        var needsNewSubscription = false;

        var allResourcesSelection = SelectedResourceNames is { Length: > 1 } && ResourcesLayout is not null ? SelectedResourceNames : null;

        if (visibilityChanged && isAllSelected && allResourcesSelection is null)
        {
            needsNewSubscription = true;
        }
        else if (isAllSelected != _isSubscribedToAll)
        {
            Logger.LogDebug("Switching to or from 'All' mode");
            needsNewSubscription = true;
        }
        else if (isAllSelected && !(_allResourcesSelection ?? []).SequenceEqual(allResourcesSelection ?? [], StringComparers.ResourceName))
        {
            Logger.LogDebug("Switching the resources displayed in 'All' mode");
            needsNewSubscription = true;
        }
        else if (selectedResourceName is not null &&
            (!string.Equals(_subscribedResourceName, selectedResourceName, StringComparisons.ResourceName) ||
                (_resourceByName.ContainsKey(selectedResourceName) &&
                    (!_consoleLogsSubscriptions.TryGetValue(selectedResourceName, out var current) ||
                        current.CancellationToken.IsCancellationRequested || current.Failed))))
        {
            Logger.LogDebug("Switching to different single resource: {ResourceName}", selectedResourceName);
            needsNewSubscription = true;
        }
        else if (IsMissingResourceSelected() && !string.Equals(_subscribedResourceName, ResourceName, StringComparisons.ResourceName))
        {
            // Navigated to a resource that doesn't exist, from another resource's logs. Those logs must not keep
            // streaming under the missing resource's header. When the shown resource is deleted instead, the
            // placeholder replaces it without a navigation and the subscribed name matches, so its logs are kept.
            Logger.LogDebug("Switching to missing resource: {ResourceName}", ResourceName);
            needsNewSubscription = true;
        }

        _allResourcesSelection = allResourcesSelection;

        if (needsNewSubscription)
        {
            await SubscribeAsync(isAllSelected, selectedResourceName, resetLogs: false);
        }

        UpdateTelemetryProperties();
    }

    private async Task SubscribeAsync(bool isAllSelected, string? selectedResourceName, bool resetLogs)
    {
        Logger.LogDebug("Subscription change needed. IsAllSelected: {IsAllSelected}, SelectedResource: {SelectedResource}", isAllSelected, selectedResourceName);

        var selectedResource = selectedResourceName is not null ? _resourceByName.GetValueOrDefault(selectedResourceName) : null;
        ResourceViewModel[] resources = isAllSelected
            ? _resourceByName.Values.Where(IsIncludedInAllResources).ToArray()
            : selectedResource is not null ? [selectedResource] : [];
        var names = resources.Select(r => r.Name).ToHashSet(StringComparers.ResourceName);
        var retiring = _consoleLogsSubscriptions.Values
            .Where(s => s.CancellationToken.IsCancellationRequested || !names.Contains(s.Resource.Name)).ToArray();

        _isSubscribedToAll = isAllSelected;
        _subscribedResourceName = isAllSelected ? null : IsMissingResourceSelected() ? ResourceName : selectedResourceName;
        _consoleLogsWereLoaded = !DashboardClient.IsReadOnly || WereConsoleLogsLoaded(isAllSelected, selectedResource);
        var rebuiltLogs = resetLogs;
        lock (_updateLogsLock)
        {
            if (resetLogs)
            {
                retiring = _consoleLogsSubscriptions.Values.ToArray();
            }

            foreach (var subscription in retiring)
            {
                _consoleLogsSubscriptions.Remove(subscription.Resource.Name);
                subscription.Cancel();
            }

            if (resetLogs)
            {
                _logEntries.Clear(keepActivePauseEntries: false);
            }
            else if (retiring.Length > 0 || _logEntries.GetEntries().Any(e => e.SourceResourceName is { } name && !names.Contains(name)))
            {
                // Retained source histories restore rows displaced from the combined view without merging a snapshot.
                if (_consoleLogsSubscriptions.Count == 1)
                {
                    _logEntries.ReplaceEntriesFrom(_consoleLogsSubscriptions.Values.Single().History);
                }
                else
                {
                    var retained = _consoleLogsSubscriptions.Values.SelectMany(s => s.History.GetEntries())
                        .OrderBy(e => e.SourceSequence).ToList();
                    var baseline = GetBaseline(retained);
                    if (retained.All(e => e.Timestamp is not null))
                    {
                        // Sorted input avoids repeatedly shifting a large buffer during reconstruction.
                        var sorted = retained.OrderBy(e => e.Timestamp).ThenBy(e => e.SourceSequence).ToList();
                        var sortedBaseline = GetBaseline(sorted);
                        if (sortedBaseline is null or > 0)
                        {
                            retained = sorted;
                            baseline = sortedBaseline;
                        }
                        // A pause can sort before an earlier-arriving future-dated line. If that would make
                        // the baseline invalid, replay arrival order to preserve the existing line numbers.
                    }
                    _logEntries.ReplaceEntries(retained.Select(e => e.Clone()).ToList(), baseline,
                        pause => pause.SourceResourceName is { } name && _consoleLogsSubscriptions.ContainsKey(name));
                }
                rebuiltLogs = true;
            }
        }

        // Keep the output and streams of still-selected resources visible while added sources load.
        var hasNewSubscription = false;
        foreach (var resource in resources)
        {
            var started = SubscribeToSingleResource(resource);
            hasNewSubscription |= started;
        }

        if (isAllSelected)
        {
            SetStatus(PageViewModel, resources.Length > 0
                ? nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs)
                : nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsLoadingResources));
        }
        else if (selectedResource is not null && _consoleLogsSubscriptions.TryGetValue(selectedResource.Name, out var selectedSubscription))
        {
            SetStatus(PageViewModel, selectedSubscription.Status);
        }
        else
        {
            SetStatus(PageViewModel, nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsLogsNotYetAvailable));
        }

        if (rebuiltLogs || (hasNewSubscription && !_showNoLogsMessage))
        {
            if (resources.Length > 0)
            {
                StartNoLogsMessageDelay();
            }
            else
            {
                ResetNoLogsMessage();
            }
        }

        UpdateMenuButtons();
        if (rebuiltLogs)
        {
            await _logViewerRef.SafeRefreshDataAsync();
        }
        await WaitForSubscriptionsAsync(retiring);
    }

    private bool WereConsoleLogsLoaded(bool isAllSelected, ResourceViewModel? selectedResource)
    {
        if (isAllSelected)
        {
            return _resourceByName.Values
                .Where(IsIncludedInAllResources)
                .Any(resource => resource.ConsoleLogsLoaded);
        }

        return selectedResource?.ConsoleLogsLoaded == true;
    }

    /// <summary>
    /// Gets a value indicating whether a resource's console logs are displayed in 'All' mode. When several resources
    /// are selected in the resource list, only they are displayed.
    /// </summary>
    private bool IsIncludedInAllResources(ResourceViewModel resource) => _allResourcesSelection is { } selection
        ? ResourcesLayout.IsResourceInSelection(resource, selection)
        : !resource.IsResourceHidden(_showHiddenResources);

    private string GetNoLogsMessage() => _consoleLogsWereLoaded
        ? Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsNoLogsFound)]
        : Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsNotCapturedForRun)];

    private bool IsAllSelected()
    {
        return PageViewModel?.SelectedResource is not null && PageViewModel.SelectedResource == _allResource;
    }

    private void UpdateMenuButtons()
    {
        _highlightedCommands.Clear();
        _logsMenuItems.Clear();
        _resourceMenuItems.Clear();

        var selectedResource = GetSelectedResource();

        _logsMenuItems.Add(new()
        {
            IsDisabled = PageViewModel.SelectedResource is null && !_isSubscribedToAll,
            OnClick = DownloadLogsAsync,
            Text = Loc[nameof(Dashboard.Resources.ConsoleLogs.DownloadLogs)],
            Icon = new Icons.Regular.Size16.ArrowDownload()
        });

        _logsMenuItems.Add(new()
        {
            IsDivider = true
        });

        // Only show the "Hide hidden resources" menu item when viewing all resources
        // Use IsAllSelected() instead of _isSubscribedToAll because UpdateMenuButtons()
        // can be called before the subscription is established
        if (IsAllSelected())
        {
            CommonMenuItems.AddToggleHiddenResourcesMenuItem(
                _logsMenuItems,
                ControlsStringsLoc,
                _showHiddenResources,
                _resourceByName.Values,
                SessionStorage,
                EventCallback.Factory.Create<bool>(this, async
                value =>
                {
                    if (ResourcesLayout is { } layout)
                    {
                        await layout.ShowHiddenResourcesChanged.InvokeAsync(value);
                    }
                    else
                    {
                        _showHiddenResources = value;
                        UpdateResourcesList();
                        await SubscribeAsync(isAllSelected: true, selectedResourceName: null, resetLogs: false);
                    }

                    await this.RefreshIfMobileAsync(_contentLayout);
                }));
        }

        _logsMenuItems.Add(new()
        {
            OnClick = () => ToggleTimestampAsync(showTimestamp: !_showTimestamp, isTimestampUtc: _isTimestampUtc),
            Text = _showTimestamp ? Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsTimestampHide)] : Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsTimestampShow)],
            Icon = new Icons.Regular.Size16.CalendarClock()
        });

        // UTC timestamps only apply when timestamps are shown.
        if (_showTimestamp)
        {
            _logsMenuItems.Add(new()
            {
                OnClick = () => ToggleTimestampAsync(showTimestamp: _showTimestamp, isTimestampUtc: !_isTimestampUtc),
                Text = Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsTimestampShowUtc)],
                Icon = _isTimestampUtc ? new Icons.Regular.Size16.CheckboxChecked() : new Icons.Regular.Size16.CheckboxUnchecked(),
            });
        }

        _logsMenuItems.Add(new()
        {
            OnClick = () => ToggleWrapLogsAsync(noWrapLogs: !_noWrapLogs),
            Text = _noWrapLogs ? Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWrapLogs)] : Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsNoWrapLogs)],
            Icon = _noWrapLogs ? new Icons.Regular.Size16.TextWrap() : new Icons.Regular.Size16.TextWrapOff()
        });
        if (selectedResource != null)
        {
            if (ViewportInformation.IsDesktop)
            {
                _highlightedCommands.AddRange(selectedResource.Commands.Where(c => c.IsHighlighted && c.State != CommandViewModelState.Hidden).Take(DashboardUIHelpers.MaxHighlightedCommands));
            }

            ResourceMenuBuilder.AddMenuItems(
                _resourceMenuItems,
                selectedResource,
                _resourceByName,
                EventCallback.Factory.Create(this, () =>
                {
                    NavigationManager.NavigateTo(DashboardUrls.ResourceOverviewUrl(selectedResource.Name));
                    return Task.CompletedTask;
                }),
                EventCallback.Factory.Create<CommandViewModel>(this, ExecuteResourceCommandAsync),
                (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
                showViewDetails: true,
                showTerminalItem: true,
                showConsoleLogsItem: false,
                showUrls: true);
        }
    }

    private ResourceViewModel? GetSelectedResource()
    {
        var name = PageViewModel?.SelectedResource.Id?.InstanceId;
        if (name == null)
        {
            return null;
        }
        _resourceByName.TryGetValue(name, out var resource);
        return resource;
    }

    private async Task ToggleTimestampAsync(bool showTimestamp, bool isTimestampUtc)
    {
        _showTimestamp = showTimestamp;
        _isTimestampUtc = isTimestampUtc;
        await UpdateConsoleLogSettingsAsync();
    }

    private async Task ToggleWrapLogsAsync(bool noWrapLogs)
    {
        _noWrapLogs = noWrapLogs;
        await UpdateConsoleLogSettingsAsync();
    }

    private async Task UpdateConsoleLogSettingsAsync()
    {
        await LocalStorage.SetUnprotectedAsync(BrowserStorageKeys.ConsoleLogConsoleSettings, new ConsoleLogConsoleSettings(_showTimestamp, _isTimestampUtc, _noWrapLogs));
        UpdateMenuButtons();
        StateHasChanged();
        await this.RefreshIfMobileAsync(_contentLayout);
    }

    private async Task ExecuteResourceCommandAsync(CommandViewModel command)
    {
        var selectedResource = GetSelectedResource();
        if (selectedResource is null)
        {
            Logger.LogWarning("No resource selected for command execution.");
            return;
        }

        await DashboardCommandExecutor.ExecuteAsync(selectedResource, command, GetResourceName);
    }

    private async Task CancelAllSubscriptionsAsync()
    {
        if (_consoleLogsSubscriptions.Count == 0)
        {
            return;
        }

        var subscriptionsToCancel = _consoleLogsSubscriptions.Values.ToList();
        _consoleLogsSubscriptions.Clear();

        foreach (var subscription in subscriptionsToCancel)
        {
            subscription.Cancel();
        }

        await WaitForSubscriptionsAsync(subscriptionsToCancel);
    }

    private static Task WaitForSubscriptionsAsync(IEnumerable<ConsoleLogsSubscription> subscriptions) =>
        Task.WhenAll(subscriptions.Select(s => s.WaitForCancellationAsync()));

    private bool SubscribeToSingleResource(ResourceViewModel resource)
    {
        if (resource.IsParameter)
        {
            return false;
        }

        var resourceName = resource.Name;

        if (_consoleLogsSubscriptions.TryGetValue(resourceName, out var existing))
        {
            if (!existing.Failed || existing.CancellationToken.IsCancellationRequested)
            {
                return false;
            }

            existing.Status = nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs);
            LoadLogsForResource(existing, isRetry: true);
            return true;
        }

        var maximumEntryCount = DashboardUIHelpers.GetVirtualizedItemCount(Options.Value.Frontend.MaxConsoleLogCount);
        var subscription = new ConsoleLogsSubscription(resource, GetResourceName(resource), Logger, maximumEntryCount);
        Logger.LogDebug("Creating new subscription {SubscriptionId} for resource {ResourceName}.", subscription.SubscriptionId, resourceName);

        _consoleLogsSubscriptions[resourceName] = subscription;
        LoadLogsForResource(subscription, isRetry: false);
        return true;
    }

    private void StartNoLogsMessageDelay()
    {
        ResetNoLogsMessage();

        _showNoLogsMessageCts = new();
        _showNoLogsMessageDelayTask = ShowNoLogsMessageAfterDelayAsync(_showNoLogsMessageCts.Token);
    }

    private void ResetNoLogsMessage()
    {
        _showNoLogsMessageCts?.Cancel();
        _showNoLogsMessage = false;
    }

    private async Task ShowNoLogsMessageAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(s_noLogsMessageDelay, cancellationToken);

            await InvokeAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    var hasNoLogEntries = false;
                    lock (_updateLogsLock)
                    {
                        hasNoLogEntries = _logEntries.EntriesCount == 0;
                    }

                    _showNoLogsMessage = hasNoLogEntries;
                    StateHasChanged();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to show the no logs message.");
        }
    }

    private string GetResourceName(ResourceViewModel resource) => ResourceViewModel.GetResourceName(resource, _resourceByName);

    internal static ImmutableList<SelectViewModel<ResourceTypeDetails>> GetConsoleLogResourceSelectViewModels(
        ConcurrentDictionary<string, ResourceViewModel> resourcesByName,
        SelectViewModel<ResourceTypeDetails> allResourceViewModel,
        string resourceUnknownStateText,
        bool showHiddenResources,
        out SelectViewModel<ResourceTypeDetails>? optionToSelect)
    {
        var builder = ResourceSelectHelpers.CreateOptions(resourcesByName, resourceUnknownStateText, showHiddenResources).ToBuilder();

        // If there are multiple resources, add "All" option.
        // If there is one resource then it is automatically selected.
        // If there are no resources, default to "All" (which will show no logs but is ready for when resources appear).
        if (builder.Count == 1)
        {
            optionToSelect = builder.Single();
        }
        else
        {
            builder.Insert(0, allResourceViewModel);
            optionToSelect = null;
        }

        return builder.ToImmutableList();

    }

    private void UpdateResourcesList()
    {
        var unknownStateText = Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsUnknownState)];
        if (ResourcesLayout is not null)
        {
            // The layout owns selection, and a named route isn't limited by the resource list's visibility.
            _resources = ResourceSelectHelpers.CreateOptions(_resourceByName, unknownStateText, showHiddenResources: true);
            return;
        }

        _resources = GetConsoleLogResourceSelectViewModels(_resourceByName, _allResource, unknownStateText, _showHiddenResources, out var optionToSelect);
        if (optionToSelect is not null)
        {
            if (ResourcesLayout is not null || _isSubscribedToAll)
            {
                _resources = _resources.Insert(0, _allResource);
            }
            else
            {
                PageViewModel.SelectedResource = optionToSelect;
            }
        }
    }

    private void LoadLogsForResource(ConsoleLogsSubscription subscription, bool isRetry)
    {
        Logger.LogDebug("Starting log subscription {SubscriptionId}.", subscription.SubscriptionId);
        var consoleLogsTask = Task.Run(async () =>
        {
            subscription.CancellationToken.ThrowIfCancellationRequested();

            Logger.LogDebug("Subscribing to console logs with subscription {SubscriptionId} to resource {ResourceName}.", subscription.SubscriptionId, subscription.Resource.Name);

            var hasError = false;
            try
            {
                lock (_updateLogsLock)
                {
                    if (isRetry)
                    {
                        _logEntryChannel.Writer.TryWrite(new LogBatchToWrite(subscription, [], IsRetry: true));
                    }
                    else
                    {
                        var pauseIntervals = PauseManager.ConsoleLogPauseIntervals;
                        Logger.LogDebug("Adding {PauseIntervalsCount} pause intervals on initial logs load.", pauseIntervals.Length);

                        if (pauseIntervals.Length > 0)
                        {
                            var entries = pauseIntervals
                                .Select(priorPause => new LogEntryToWrite(LogEntry.CreatePause(GetResourceName(subscription.Resource), priorPause.Start, priorPause.End), LineNumber: null))
                                .ToArray();
                            _logEntryChannel.Writer.TryWrite(new LogBatchToWrite(subscription, entries));
                        }
                    }
                }

                var logParser = new LogParser(ConsoleColor.Black, encodeForHtml: true);
                await foreach (var batch in DashboardClient.SubscribeConsoleLogs(subscription.Resource.Name, subscription.CancellationToken).ConfigureAwait(false))
                {
                    subscription.CancellationToken.ThrowIfCancellationRequested();

                    if (batch.Count is 0)
                    {
                        continue;
                    }

                    // Publish the source batch atomically. Publishing each parsed line separately
                    // lets the reader drain a partial batch and render an intermediate end anchor.
                    var logEntries = batch.Select(line => new LogEntryToWrite(
                        logParser.CreateLogEntry(line.Content, line.IsErrorMessage, resourcePrefix: null),
                        line.LineNumber)).ToArray();
                    _logEntryChannel.Writer.TryWrite(new LogBatchToWrite(subscription, logEntries));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // If the subscription is being canceled then error could be transient from cancellation. Ignore errors during cancellation.
                if (!subscription.CancellationToken.IsCancellationRequested)
                {
                    hasError = true;
                    Logger.LogError(ex, "Error watching logs for resource {ResourceName}.", subscription.Resource.Name);
                }
            }
            finally
            {
                // Keep a completed subscription in the selection so a retained resource's log history
                // isn't replayed and appended a second time.
                if (!subscription.CancellationToken.IsCancellationRequested)
                {
                    await InvokeAsync(() =>
                    {
                        if (subscription.CancellationToken.IsCancellationRequested)
                        {
                            return;
                        }

                        subscription.Status = hasError
                            ? nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs)
                            : nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsFinishedWatchingLogs);
                        if (!_isSubscribedToAll)
                        {
                            SetStatus(PageViewModel, subscription.Status);
                            StateHasChanged();
                        }
                    });
                }

                Logger.LogDebug("Subscription {SubscriptionId} finished watching logs for resource {ResourceName}. Cancel duration: {Duration}", subscription.SubscriptionId, subscription.Resource.Name, subscription.GetCancelElapsedTime());
            }
        });

        subscription.SubscriptionTask = consoleLogsTask;
    }

    private async Task HandleSelectedOptionChangedAsync()
    {
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
    }

    private async Task OnResourceChanged(ResourceViewModelChangeType changeType, ResourceViewModel resource)
    {
        var resourceNamesChanged = false;
        if (changeType == ResourceViewModelChangeType.Upsert)
        {
            resourceNamesChanged = !_resourceByName.TryGetValue(resource.Name, out var previous) ||
                !string.Equals(previous.DisplayName, resource.DisplayName, StringComparison.Ordinal);
            _resourceByName[resource.Name] = resource;
            UpdateResourcesList();

            // If we're subscribed to all resources and this is a new resource, subscribe to it
            if (_isSubscribedToAll && IsIncludedInAllResources(resource))
            {
                if (_consoleLogsSubscriptions.TryGetValue(resource.Name, out var existing) && existing.CancellationToken.IsCancellationRequested)
                {
                    await SubscribeAsync(isAllSelected: true, selectedResourceName: null, resetLogs: false);
                }
                else
                {
                    var removedStaleRows = false;
                    lock (_updateLogsLock)
                    {
                        if (existing is null && _logEntries.GetEntries().Any(e => StringComparers.ResourceName.Equals(e.SourceResourceName, resource.Name)))
                        {
                            // Deleted sources keep their visible rows, but a recreated source must not append its replay to them.
                            var retained = _logEntries.GetEntries()
                                .Where(e => !StringComparers.ResourceName.Equals(e.SourceResourceName, resource.Name))
                                .Select(e => e.Clone()).ToList();
                            _logEntries.ReplaceEntries(retained, GetBaseline(retained),
                                pause => !StringComparers.ResourceName.Equals(pause.SourceResourceName, resource.Name));
                            removedStaleRows = true;
                        }
                    }
                    if (SubscribeToSingleResource(resource))
                    {
                        SetStatus(PageViewModel, nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs));
                    }
                    if (removedStaleRows)
                    {
                        await _logViewerRef.SafeRefreshDataAsync();
                    }
                }
            }
            else if (StringComparers.ResourceName.Equals(_subscribedResourceName, resource.Name))
            {
                if (!_consoleLogsSubscriptions.TryGetValue(resource.Name, out var current) || current.CancellationToken.IsCancellationRequested)
                {
                    await SubscribeAsync(isAllSelected: false, selectedResourceName: resource.Name, resetLogs: false);
                }
                else if (current.Failed && SubscribeToSingleResource(resource))
                {
                    SetStatus(PageViewModel, current.Status);
                }
            }
        }
        else if (changeType == ResourceViewModelChangeType.Delete)
        {
            var removed = _resourceByName.TryRemove(resource.Name, out _);
            Debug.Assert(removed, "Cannot remove unknown resource.");
            resourceNamesChanged = removed;

            if (_consoleLogsSubscriptions.TryGetValue(resource.Name, out var subscription))
            {
                subscription.Cancel();
                if (_isSubscribedToAll)
                {
                    lock (_updateLogsLock)
                    {
                        // The combined viewer retains its bounded rows, but deleted source histories must not accumulate.
                        _consoleLogsSubscriptions.Remove(resource.Name);
                        _logEntries.RemovePauseFilters(resource.Name);
                    }
                    await subscription.WaitForCancellationAsync();
                }
            }

            if (string.Equals(PageViewModel.SelectedResource.Id?.InstanceId, resource.Name, StringComparisons.ResourceName))
            {
                // The selected resource was deleted. A page about that resource keeps the logs it has and selects the
                // placeholder for the missing resource, rather than switching to every resource's logs.
                if (ResourceName is not null)
                {
                    PageViewModel.SelectedResource = GetFallbackOption();
                }
                else
                {
                    PageViewModel.SelectedResource = _allResource;
                    await HandleSelectedOptionChangedAsync();
                }
            }

            UpdateResourcesList();
        }

        if (resourceNamesChanged && UpdateResourcePrefixes())
        {
            await _logViewerRef.SafeRefreshDataAsync();
        }
    }

    private bool UpdateResourcePrefixes()
    {
        lock (_updateLogsLock)
        {
            var changedPrefixes = new Dictionary<string, string>(StringComparers.ResourceName);
            foreach (var subscription in _consoleLogsSubscriptions.Values)
            {
                if (!_resourceByName.TryGetValue(subscription.Resource.Name, out var resource))
                {
                    continue;
                }

                var prefix = GetResourceName(resource);
                if (string.Equals(subscription.ResourcePrefix, prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                subscription.ResourcePrefix = prefix;
                changedPrefixes.Add(subscription.Resource.Name, prefix);
                foreach (var entry in subscription.History.GetEntries())
                {
                    SetPrefix(entry, prefix);
                }
            }

            if (changedPrefixes.Count == 0)
            {
                return false;
            }

            foreach (var entry in _logEntries.GetEntries())
            {
                if (entry.SourceResourceName is { } name && changedPrefixes.TryGetValue(name, out var prefix))
                {
                    SetPrefix(entry, prefix);
                }
            }
            return true;
        }

        static void SetPrefix(LogEntry entry, string prefix)
        {
            entry.ResourcePrefix = prefix;
            if (entry.Pause is { } pause)
            {
                pause.ResourcePrefix = prefix;
            }
        }
    }

    private async Task DownloadLogsAsync()
    {
        // Write all log entry content to a stream as UTF8 chars. Strip control sequences from log lines.
        var stream = new MemoryStream();
        lock (_updateLogsLock)
        {
            LogEntrySerializer.WriteLogEntriesToStream(_logEntries.GetEntries(), stream);
        }
        stream.Seek(0, SeekOrigin.Begin);

        await JS.DownloadFileAsync(GetFileName(), stream);
    }

    internal string GetFileName()
    {
        // A missing resource's placeholder has no ID, only the requested name. Its logs can still be downloaded, for
        // example the logs kept from a replica that was removed.
        var fileNamePrefix = _isSubscribedToAll
            ? "AllResources"
            : string.Join("_", (PageViewModel.SelectedResource.Id?.InstanceId ?? PageViewModel.SelectedResource.Name).Split(Path.GetInvalidFileNameChars()));

        return $"{fileNamePrefix}-{TimeProvider.GetLocalNow().ToString("yyyyMMddhhmmss", CultureInfo.InvariantCulture)}.txt";
    }

    private async Task ClearConsoleLogs(ResourceKey? key)
    {
        var now = TimeProvider.GetUtcNow().UtcDateTime;
        var resourceNames = key is null
            ? DataSource.ResourceRepository.GetResources().Select(resource => resource.Name).ToList()
            : [key.Value.ToString()];

        await DataSource.ResourceRepository.ClearConsoleLogsAsync(resourceNames, now);

        var newFilters = key is null
            ? ConsoleLogsFilters.CreateClearAll(now)
            : ConsoleLogsManager.Filters.WithResourceCleared(key.Value.ToString(), now);

        // Save filters to session storage so they're persisted when navigating to and from the console logs page.
        // This makes remove behavior persistent which matches removing telemetry.
        await ConsoleLogsManager.UpdateFiltersAsync(newFilters);
    }

    private DateTime? PausedAt => PauseManager.ConsoleLogPauseIntervals.LastOrDefault() is { End: null } pause
        ? pause.Start
        : null;

    private void OnPausedChanged(bool isPaused)
    {
        Logger.LogDebug("Console logs paused new value: {IsPausedNewValue}", isPaused);

        var timestamp = DateTime.UtcNow;
        PauseManager.SetConsoleLogsPaused(isPaused, timestamp);

        if (PageViewModel.SelectedResource != null)
        {
            lock (_updateLogsLock)
            {
                if (isPaused)
                {
                    foreach (var subscription in _consoleLogsSubscriptions.Values.Where(s =>
                        !s.CancellationToken.IsCancellationRequested && (s.Failed || s.SubscriptionTask?.IsCompleted == false)))
                    {
                        Logger.LogDebug("Inserting new pause log entry for {Resource} starting at {StartTimestamp}.", subscription.Resource.Name, timestamp);
                        _logEntryChannel.Writer.TryWrite(new LogBatchToWrite(subscription,
                            [new LogEntryToWrite(LogEntry.CreatePause(GetResourceName(subscription.Resource), timestamp), LineNumber: null)]));
                    }
                }
                else
                {
                    foreach (var subscription in _consoleLogsSubscriptions.Values)
                    {
                        if (_logEntries.FindActivePause(subscription.Resource.Name) is { } pause)
                        {
                            Logger.LogDebug("Updating pause log entry for {Resource} starting at {StartTimestamp} with end of {EndTimestamp}.", subscription.Resource.Name, pause.StartTime, timestamp);
                            pause.EndTime = timestamp;
                        }
                    }
                    foreach (var entry in _logEntries.GetEntries())
                    {
                        if (entry.Pause is { EndTime: null, SourceResourceName: { } name } pause &&
                            !_consoleLogsSubscriptions.ContainsKey(name))
                        {
                            pause.EndTime = timestamp;
                        }
                    }
                }
            }

            _ = InvokeAsync(_logViewerRef.SafeRefreshDataAsync);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (ResourcesLayout is { } layout)
        {
            layout.ResourcesChanged -= OnLayoutResourcesChanged;
        }

        ResetNoLogsMessage();
        _showNoLogsMessageCts?.Cancel();
        await TaskHelpers.WaitIgnoreCancelAsync(_showNoLogsMessageDelayTask);

        _consoleLogsFiltersChangedSubscription?.Dispose();

        _resourceSubscriptionCts.Cancel();
        _resourceSubscriptionCts.Dispose();
        await TaskHelpers.WaitIgnoreCancelAsync(_resourceSubscriptionTask);
        await TaskHelpers.WaitIgnoreCancelAsync(_logEntryChannelReaderTask);

        await CancelAllSubscriptionsAsync();

        TelemetryContext.Dispose();
    }

    public class ConsoleLogsViewModel
    {
        public required string Status { get; set; }
        public required SelectViewModel<ResourceTypeDetails> SelectedResource { get; set; }
    }

    public record ConsoleLogsPageState(string? SelectedResource);

    public record ConsoleLogConsoleSettings(bool ShowTimestamp, bool IsTimestampUtc, bool NoWrapLogs);

    public Task UpdateViewModelFromQueryAsync(ConsoleLogsViewModel viewModel)
    {
        if (_resources is not null)
        {
            if (ResourceName is not null)
            {
                viewModel.SelectedResource = GetSelectedOption();
                viewModel.Status ??= Loc[nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsLogsNotYetAvailable)];
                return Task.CompletedTask;
            }
            else if (ResourcesLayout is null && TryGetSingleResource() is { } r)
            {
                // If there is no resource selected and there is only one resource available, select it.
                viewModel.SelectedResource = _resources.GetResource(Logger, r.Name, canSelectGrouping: false, fallbackViewModel: _allResource);
                return this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
            }
        }

        viewModel.SelectedResource = _allResource;
        return Task.CompletedTask;

        ResourceViewModel? TryGetSingleResource()
        {
            var actualResources = _resourceByName.Values.Where(r => !r.IsResourceHidden(showHiddenResources: _showHiddenResources)).ToList();
            return actualResources.Count == 1 ? actualResources[0] : null;
        }
    }

    public string GetUrlFromSerializableViewModel(ConsoleLogsPageState serializable)
    {
        var url = DashboardUrls.ConsoleLogsUrl(serializable.SelectedResource);
        return serializable.SelectedResource is null && ResourcesLayout is not null ? ResourcesLayout.AddSelectionToUrl(url) : url;
    }

    public ConsoleLogsPageState ConvertViewModelToSerializable()
    {
        var selectedResourceName = GetSelectedResource() is { } selectedResource
            ? GetResourceName(selectedResource)
            : null;
        return new ConsoleLogsPageState(selectedResourceName);
    }

    internal IReadOnlyList<MenuButtonItem> LogsMenuItemsForTest => _logsMenuItems;

    // IComponentWithTelemetry impl
    public ComponentTelemetryContext TelemetryContext { get; } = new(ComponentType.Page, TelemetryComponentIds.ConsoleLogs);

    public void UpdateTelemetryProperties()
    {
        TelemetryContext.UpdateTelemetryProperties([
            new ComponentTelemetryProperty(TelemetryPropertyKeys.ConsoleLogsShowTimestamp, new AspireTelemetryProperty(_showTimestamp, AspireTelemetryPropertyType.UserSetting))
        ], Logger);
    }
}
