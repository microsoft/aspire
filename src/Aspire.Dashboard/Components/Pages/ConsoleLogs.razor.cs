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
        public Task? SubscriptionTask { get; set; }
        public Task? BackfillTask { get; set; }
        public string Status { get; set; } = nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs);
        public bool Failed => Status == nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsErrorWatchingLogs);

        // Accessed only by the log entry channel reader.
        public DateTime? LatestTimestamp { get; set; }
        public int? LatestSourceLineNumber { get; set; }
        public int SourceLineOffset { get; set; }
        public LogReplayOverlap? ReplayOverlap { get; set; }
        private long _cancelTimestamp;

        public CancellationToken CancellationToken { get; }
        public int SubscriptionId => _subscriptionId;

        public ConsoleLogsSubscription(ResourceViewModel resource, ILogger logger)
        {
            Resource = resource;
            _logger = logger;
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
                await Task.WhenAll(TaskHelpers.WaitIgnoreCancelAsync(SubscriptionTask), TaskHelpers.WaitIgnoreCancelAsync(BackfillTask));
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
    private record struct LogBatchToWrite(ConsoleLogsSubscription Subscription, IReadOnlyList<LogEntryToWrite> Entries,
        bool IsRetry = false, bool IsBackfill = false, DateTime? PreviousWindowStart = null);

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
    private bool _isSubscribedToAll;
    // The single resource whose logs are shown, or null for every resource. It's set for a missing resource's
    // placeholder too, so its page knows the logs it shows belong to it. See OnParametersSetAsync.
    private string? _subscribedResourceName;
    private IReadOnlyList<string>? _allResourcesSelection;
    internal LogEntries _logEntries = null!;
    private readonly object _updateLogsLock = new object();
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
                    if (logBatch.IsRetry || logBatch.IsBackfill)
                    {
                        _logEntries.InsertSortedRange(entriesToInsert);
                        entriesToInsert.Clear();

                        if (logBatch.IsRetry)
                        {
                            // The retry marker follows every batch queued by the failed stream. The server
                            // restarts numbering, so match replay within the old window by content and order.
                            subscription.ReplayOverlap = new(
                                GetSourceEntries(resourceName), subscription.LatestSourceLineNumber, subscription.LatestTimestamp);
                            subscription.SourceLineOffset = 0;
                        }
                        else
                        {
                            hasNewLogEntry |= ApplyBackfill(logBatch);
                        }

                        continue;
                    }

                    foreach (var (logEntry, lineNumber) in logBatch.Entries)
                    {
                        var sourceLineNumber = lineNumber + subscription.SourceLineOffset;
                        var replay = logEntry.Type != LogEntryType.Pause ? subscription.ReplayOverlap : null;
                        if (replay is not null && !replay.IsInWindow(logEntry, sourceLineNumber))
                        {
                            subscription.ReplayOverlap = replay = null;
                        }

                        if (replay is not null && lineNumber is { } replayLine && replay.Consume(logEntry) is { } matchedLine)
                        {
                            // A shortened backlog may replay B as line 1 even though it was originally
                            // line 2. Carry that offset forward so subsequent output doesn't reuse B's number.
                            subscription.SourceLineOffset = matchedLine - replayLine;
                            continue;
                        }

                        if (sourceLineNumber is { } observedLine &&
                            (subscription.LatestSourceLineNumber is null || observedLine > subscription.LatestSourceLineNumber))
                        {
                            subscription.LatestSourceLineNumber = observedLine;
                        }

                        var replayedTimestamp = replay is not null && logEntry.Timestamp is not null &&
                            logEntry.Timestamp <= subscription.LatestTimestamp;
                        if (logEntry is { Type: not LogEntryType.Pause, Timestamp: { } current } &&
                            (subscription.LatestTimestamp is null || current > subscription.LatestTimestamp))
                        {
                            subscription.LatestTimestamp = current;
                        }

                        logEntry.SourceResourceName = resourceName;
                        logEntry.SourceLineNumber = sourceLineNumber;
                        // Console logs are filtered in the UI by the timestamp of the log entry.
                        var timestampFilterDate = ConsoleLogsManager.GetFilterDate(resourceName);

                        if (_logEntries.BaseLineNumber is null && sourceLineNumber is { } firstLineNumber)
                        {
                            // Narrowing can retain just the pause row. Its hidden count is added when
                            // the first visible line is inserted, so exclude it from the baseline.
                            _logEntries.BaseLineNumber = firstLineNumber - (_logEntries.GetEntries().LastOrDefault()?.Pause?.FilteredCount ?? 0);
                        }

                        // Check if log entry is not displayed because of remove.
                        if (logEntry.Timestamp is not null && timestampFilterDate is not null && !(logEntry.Timestamp > timestampFilterDate))
                        {
                            continue;
                        }

                        // Check if log entry is not displayed because of pause.
                        if (_logEntries.ProcessPauseFilters(logEntry, countFilteredEntry: !replayedTimestamp))
                        {
                            continue;
                        }

                        if (logEntry.Type is LogEntryType.Pause)
                        {
                            logEntry.Pause!.SourceResourceName = resourceName;
                            // A pause filters the entries read after it, so it's inserted before them.
                            _logEntries.InsertSortedRange(entriesToInsert);
                            entriesToInsert.Clear();
                            _logEntries.InsertSorted(logEntry);
                        }
                        else
                        {
                            entriesToInsert.Add(logEntry);
                        }
                        hasNewLogEntry = true;
                    }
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

    private bool ApplyBackfill(LogBatchToWrite batch)
    {
        var resourceName = batch.Subscription.Resource.Name;
        var current = _logEntries.GetEntries();
        var firstRetained = current.Where(e => e.SourceLineNumber is not null && StringComparers.ResourceName.Equals(e.SourceResourceName, resourceName))
            .MinBy(e => e.SourceLineNumber);
        var preferredOffset = DashboardClient.IsReadOnly ? 0 : 1;
        var anchor = -1;
        if (firstRetained is not null)
        {
            // Snapshot and follow streams have independent numbering. Match a retained line by content
            // to align them; prefer the expected numbering offset when identical lines repeat.
            var key = LogReplayKey.Create(firstRetained);
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (LogReplayKey.Create(entry.Entry) == key)
                {
                    if (anchor < 0)
                    {
                        anchor = i;
                    }
                    if (entry.LineNumber + preferredOffset == firstRetained.SourceLineNumber)
                    {
                        anchor = i;
                        break;
                    }
                }
            }
        }

        var offset = anchor >= 0 ? firstRetained!.SourceLineNumber - batch.Entries[anchor].LineNumber : preferredOffset;
        var overlap = anchor < 0 ? GetLogOverlap(resourceName) : null;
        var clearDate = ConsoleLogsManager.GetFilterDate(resourceName);
        var visiblePauses = current.Where(e => e.Pause is not null).Select(e => e.Pause!).ToHashSet();
        var older = new List<LogEntry>();
        for (var i = 0; i < (anchor >= 0 ? anchor : batch.Entries.Count); i++)
        {
            var (entry, lineNumber) = batch.Entries[i];
            var sourceLineNumber = lineNumber + offset;
            if (anchor < 0 &&
                (entry.Timestamp is { } timestamp && batch.PreviousWindowStart is { } windowStart
                    ? timestamp > windowStart
                    : !(sourceLineNumber <= batch.Subscription.LatestSourceLineNumber)))
            {
                // With no shared line, only backfill what belongs to the previous window.
                continue;
            }

            entry.SourceResourceName = resourceName;
            entry.SourceLineNumber = sourceLineNumber;
            if (entry.Timestamp is { } time && time <= clearDate)
            {
                continue;
            }
            if (_logEntries.GetPauseFilter(entry) is { } pause)
            {
                // Recover an evicted pause marker when backfill reaches the hidden rows it represents.
                if (visiblePauses.Add(pause))
                {
                    older.Add(LogEntry.CreatePause(pause));
                }
                continue;
            }
            if (ConsumeOverlap(overlap, entry))
            {
                continue;
            }
            older.Add(entry);
        }

        if (older.Count == 0)
        {
            return false;
        }

        // Reinsert the older rows first, so untimestamped and equal-timestamp lines keep their source
        // order. The reader holds the buffer lock, so the viewer only sees the completed replacement.
        older.AddRange(current);
        _logEntries.ReplaceEntries(older, GetBaseline(older), static _ => true);
        return true;
    }

    private static int? GetBaseline(IReadOnlyList<LogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].SourceLineNumber is { } lineNumber)
            {
                // The insert after a leading pause adds its hidden lines to the baseline.
                return lineNumber - (i > 0 ? entries[i - 1].Pause?.FilteredCount ?? 0 : 0);
            }
        }
        return null;
    }

    private IEnumerable<LogEntry> GetSourceEntries(string resourceName) =>
        _logEntries.GetEntries()
            .Where(e => e.Type != LogEntryType.Pause && StringComparers.ResourceName.Equals(e.SourceResourceName, resourceName));

    private Dictionary<LogReplayKey, int> GetLogOverlap(string resourceName) =>
        GetSourceEntries(resourceName).CountBy(LogReplayKey.Create).ToDictionary();

    private static bool ConsumeOverlap(Dictionary<LogReplayKey, int>? overlap, LogEntry entry)
    {
        if (overlap is not { Count: > 0 })
        {
            return false;
        }

        var key = LogReplayKey.Create(entry);
        if (!overlap.TryGetValue(key, out var count))
        {
            return false;
        }

        if (count == 1)
        {
            overlap.Remove(key);
        }
        else
        {
            overlap[key] = count - 1;
        }

        return true;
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

    private bool IsTelemetryOnlySourceSelected => ResourcesLayout?.SelectedTelemetryOnlyResource is not null;

    private bool IsParameterOnlySelection => ResourcesLayout?.IsParameterOnlySelection == true;

    private void SetStatus(ConsoleLogsViewModel viewModel, string statusName)
    {
        Logger.LogDebug("Setting status to '{StatusName}'.", statusName);
        viewModel.Status = Loc[statusName];
    }

    protected override async Task OnParametersSetAsync()
    {
        Logger.LogDebug("Initializing console logs view model.");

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
                (_resourceByName.TryGetValue(selectedResourceName, out var selected) && !selected.IsParameter &&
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
            : selectedResource is { IsParameter: false } ? [selectedResource] : [];
        var names = resources.Select(r => r.Name).ToHashSet(StringComparers.ResourceName);
        var retiring = _consoleLogsSubscriptions.Values
            .Where(s => s.CancellationToken.IsCancellationRequested || !names.Contains(s.Resource.Name)).ToArray();

        _isSubscribedToAll = isAllSelected;
        _subscribedResourceName = isAllSelected ? null : IsMissingResourceSelected() ? ResourceName : selectedResourceName;
        _consoleLogsWereLoaded = !DashboardClient.IsReadOnly || WereConsoleLogsLoaded(isAllSelected, selectedResource);
        var capacity = DashboardUIHelpers.GetVirtualizedItemCount(Options.Value.Frontend.MaxConsoleLogCount);
        var backfill = false;
        DateTime? previousWindowStart = null;
        lock (_updateLogsLock)
        {
            if (resetLogs)
            {
                retiring = _consoleLogsSubscriptions.Values.ToArray();
            }
            else if (resources.Length > 0 && _logEntries.EntriesCount == capacity && retiring.Any(s => !names.Contains(s.Resource.Name)))
            {
                // A full buffer may have evicted older history for a retained resource. Fetch a snapshot
                // without replacing the visible entries or live streams.
                backfill = true;
                previousWindowStart = _logEntries.GetEntries().FirstOrDefault(e => e is { Type: not LogEntryType.Pause, Timestamp: not null })?.Timestamp;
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
            else if (retiring.Length > 0)
            {
                var retiredNames = retiring.Select(s => s.Resource.Name).ToHashSet(StringComparers.ResourceName);
                var retained = _logEntries.GetEntries().Where(e => e.SourceResourceName is { } name && !retiredNames.Contains(name)).ToList();
                _logEntries.ReplaceEntries(retained, GetBaseline(retained), pause => pause.SourceResourceName is { } name && names.Contains(name));
            }
        }

        // Leave the output and streams of still-selected resources in place. Adding a parameter doesn't
        // affect the log scope, and adding a resource only needs to fetch that resource's output.
        var hasNewSubscription = false;
        foreach (var resource in resources)
        {
            var started = SubscribeToSingleResource(resource);
            hasNewSubscription |= started;
            if (backfill && !started)
            {
                var subscription = _consoleLogsSubscriptions[resource.Name];
                if (subscription.BackfillTask is not { IsCompleted: false })
                {
                    subscription.BackfillTask = Task.Run(() => BackfillOlderLogsAsync(subscription, capacity, previousWindowStart));
                }
            }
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

        if (resetLogs || retiring.Length > 0 || (hasNewSubscription && !_showNoLogsMessage))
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
        if (resetLogs || retiring.Length > 0)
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
    private bool IsIncludedInAllResources(ResourceViewModel resource) => !resource.IsParameter &&
        (_allResourcesSelection is { } selection
            ? ResourcesLayout.IsResourceInSelection(resource, selection)
            : !resource.IsResourceHidden(_showHiddenResources));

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

        var subscription = new ConsoleLogsSubscription(resource, Logger);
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

    private async Task BackfillOlderLogsAsync(ConsoleLogsSubscription subscription, int capacity, DateTime? previousWindowStart)
    {
        var history = new CircularBuffer<LogEntryToWrite>(capacity);
        var parser = new LogParser(ConsoleColor.Black, encodeForHtml: true);
        var resourcePrefix = GetResourceName(subscription.Resource);
        try
        {
            await foreach (var batch in DashboardClient.GetConsoleLogs(subscription.Resource.Name, subscription.CancellationToken).ConfigureAwait(false))
            {
                foreach (var line in batch)
                {
                    history.Add(new LogEntryToWrite(parser.CreateLogEntry(line.Content, line.IsErrorMessage, resourcePrefix), line.LineNumber));
                }
            }

            if (history.Count > 0)
            {
                _logEntryChannel.Writer.TryWrite(new LogBatchToWrite(subscription, history.ToArray(), IsBackfill: true, PreviousWindowStart: previousWindowStart));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!subscription.CancellationToken.IsCancellationRequested)
            {
                Logger.LogWarning(ex, "Error retrieving older logs for resource {ResourceName}.", subscription.Resource.Name);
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

                var resourcePrefix = ResourceViewModel.GetResourceName(subscription.Resource, _resourceByName);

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
                        logParser.CreateLogEntry(line.Content, line.IsErrorMessage, resourcePrefix),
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
        if (changeType == ResourceViewModelChangeType.Upsert)
        {
            _resourceByName[resource.Name] = resource;
            UpdateResourcesList();

            // If we're subscribed to all resources and this is a new resource, subscribe to it
            if (_isSubscribedToAll && IsIncludedInAllResources(resource))
            {
                if (_consoleLogsSubscriptions.TryGetValue(resource.Name, out var existing) && existing.CancellationToken.IsCancellationRequested)
                {
                    await SubscribeAsync(isAllSelected: true, selectedResourceName: null, resetLogs: false);
                }
                else if (SubscribeToSingleResource(resource))
                {
                    SetStatus(PageViewModel, nameof(Dashboard.Resources.ConsoleLogs.ConsoleLogsWatchingLogs));
                }
            }
            else if (StringComparers.ResourceName.Equals(_subscribedResourceName, resource.Name) && !resource.IsParameter &&
                _consoleLogsSubscriptions.TryGetValue(resource.Name, out var current) && current.Failed &&
                SubscribeToSingleResource(resource))
            {
                SetStatus(PageViewModel, current.Status);
            }
        }
        else if (changeType == ResourceViewModelChangeType.Delete)
        {
            var removed = _resourceByName.TryRemove(resource.Name, out _);
            Debug.Assert(removed, "Cannot remove unknown resource.");

            // Cancel subscription for the deleted resource
            if (_consoleLogsSubscriptions.TryGetValue(resource.Name, out var subscription))
            {
                // Keep the logs for a deleted resource until the user changes selection.
                subscription.Cancel();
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
                }
            }

            _ = InvokeAsync(_logViewerRef.SafeRefreshDataAsync);
        }
    }

    public async ValueTask DisposeAsync()
    {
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

    // Rendered text depends on ANSI state inherited from earlier rows, which a shortened replay may omit.
    private readonly record struct LogReplayKey(string? RawContent, LogEntryType Type)
    {
        public static LogReplayKey Create(LogEntry entry) => new(entry.RawContent, entry.Type);
    }

    private sealed class LogReplayOverlap(IEnumerable<LogEntry> entries, int? lastLineNumber, DateTime? lastTimestamp)
    {
        private readonly Dictionary<LogReplayKey, Queue<int>> _positions = entries
            .Where(e => e.SourceLineNumber is not null)
            .GroupBy(LogReplayKey.Create)
            .ToDictionary(g => g.Key, g => new Queue<int>(g.Select(e => e.SourceLineNumber!.Value).Order()));
        private int _position = int.MinValue;

        public bool IsInWindow(LogEntry entry, int? lineNumber) =>
            !(lineNumber > lastLineNumber || entry.Timestamp > lastTimestamp);

        public int? Consume(LogEntry entry)
        {
            if (_positions.TryGetValue(LogReplayKey.Create(entry), out var positions))
            {
                // If a restart replays B but has already evicted the preceding A, a later A is
                // not part of that overlap. Match in source order, including repeated messages.
                while (positions.TryDequeue(out var position))
                {
                    if (position > _position)
                    {
                        _position = position;
                        return position;
                    }
                }
            }

            return null;
        }
    }
}
