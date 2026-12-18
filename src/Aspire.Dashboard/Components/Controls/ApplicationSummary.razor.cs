// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Controls;

/// <summary>
/// Summarizes overall health, live activity, insights and recent problems for all or selected resources.
/// </summary>
public sealed partial class ApplicationSummary : ComponentBase, IAsyncDisposable
{
    private const string GraphContainerId = "overviewResourcesGraphContainer";
    private const string ResourceContextMenuHeaderId = "application-summary-resource-context-menu-header";
    private const int RecentItemCount = 5;
    private const int InsightItemCount = 4;
    internal const int ActivityBucketCount = 30;
    // Bounds the work done on each refresh; the activity window only needs the most recent spans.
    private const int MaxActivitySpans = 5000;
    private const int MaxActivityErrorLogs = 500;
    internal static readonly TimeSpan s_activityBucketSize = TimeSpan.FromSeconds(30);

    // Metrics arrive every few seconds from each resource, so coalesce telemetry notifications to bound the
    // number of repository queries the page runs.
    private static readonly TimeSpan s_telemetryRefreshDelay = TimeSpan.FromSeconds(1);
    // Traffic on the graph is drawn as moving only for a few seconds after the last call, and the window slides with time.
    // Neither needs a notification, so the flow also refreshes on its own.
    private static readonly TimeSpan s_flowRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly GraphFlowWindow[] s_graphFlowWindows = [GraphFlowWindow.OneMinute, GraphFlowWindow.FiveMinutes, GraphFlowWindow.FifteenMinutes, GraphFlowWindow.OneHour];
    private static readonly List<TelemetryFilter> s_errorLogFilters =
    [
        new FieldTelemetryFilter { Field = nameof(OtlpLogEntry.Severity), Condition = FilterCondition.GreaterThanOrEqual, Value = nameof(LogLevel.Error) },
        new FieldTelemetryFilter { Field = nameof(OtlpLogEntry.Severity), Condition = FilterCondition.LessThanOrEqual, Value = nameof(LogLevel.Critical) }
    ];
    private static readonly FieldTelemetryFilter s_failedTraceFilter = new() { Field = KnownTraceFields.StatusField, Condition = FilterCondition.Equals, Value = nameof(OtlpSpanStatusCode.Error) };
    private static readonly string s_failedTracesUrl = DashboardUrls.TracesUrl(filters: TelemetryFilterFormatter.SerializeFiltersToString([s_failedTraceFilter]));

    private readonly ConcurrentDictionary<string, ResourceViewModel> _resourceByName = new(StringComparers.ResourceName);
    private readonly CancellationTokenSource _cts = new();
    private Task? _resourceSubscriptionTask;
    private Task? _activityRefreshTask;
    private Subscription? _logsSubscription;
    private Subscription? _tracesSubscription;
    private Subscription? _metricsSubscription;
    private Dictionary<ResourceKey, int>? _unviewedErrorCounts;
    private HomeTelemetry? _telemetry;
    private TelemetryRefreshGeneration? _telemetryRefresh;
    // The graph's trace flow refreshes apart from the summary: only the graph shows it, and it needs a different query.
    private TelemetryRefreshGeneration? _flowRefresh;
    private GraphFlowWindow _flowWindow;
    private ResourceGraphFlow _flow = ResourceGraphFlow.Empty;
    private bool _isFlowLoaded;
    private (string Source, string Target)? _selectedFlowEdge;
    private bool _isLoaded;
    private IReadOnlyList<string>? _scopedResourceNames;
    private bool _showHiddenGraphResources;
    private List<ResourceKey>? _scopedTelemetryKeys;
    private readonly string _graphRegistrationId = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<ApplicationSummaryInterop>? _resourcesInteropReference;
    private IJSObjectReference? _jsModule;
    private bool _graphInitializing;
    private bool _graphInitialized;
    // The layout the graph was last set up with, so that a change of the preference is passed on once.
    private GraphLayout _graphLayout;
    private bool _isDisposing;
    private AspireMenu? _contextMenu;
    private bool _contextMenuOpen;
    private readonly List<MenuButtonItem> _contextMenuItems = [];

    internal Func<TimeSpan, CancellationToken, Task> TelemetryRefreshDelayAsync { get; set; } = Task.Delay;

    /// <summary>
    /// Gets or sets the resources to summarize, by name. <see langword="null"/> summarizes every resource.
    /// </summary>
    [Parameter]
    public IReadOnlyList<string>? ResourceNames { get; set; }

    // Null queries all sources; an empty scope has no telemetry. The overview resolves these keys the same way as Traces.
    [Parameter]
    public IReadOnlyList<ResourceKey>? TelemetryResourceKeys { get; set; }

    [CascadingParameter(Name = nameof(ResourcesLayout.ShowHiddenResources))]
    public bool ShowHiddenResources { get; set; }

    /// <summary>
    /// Gets or sets whether the summarized resources are telemetry sources rather than resources of the app model,
    /// as they are without an app host or when only telemetry sources are selected. Telemetry sources have no state or
    /// relationships, so the header counts the sources instead of summarizing resource health, and there's no graph.
    /// </summary>
    [Parameter]
    public bool IsTelemetrySourceSummary { get; set; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Columns> ColumnsLoc { get; init; }

    [Inject]
    public required ILogger<ApplicationSummary> Logger { get; init; }

    [Inject]
    public required DashboardCommandExecutor DashboardCommandExecutor { get; init; }

    [Inject]
    public required ResourceMenuBuilder ResourceMenuBuilder { get; init; }

    [Inject]
    public required DashboardViewPreferences ViewPreferences { get; init; }

    [Inject]
    public required ResourceTagStore TagStore { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Dialogs> DialogsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Layout> LayoutLoc { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; init; }

    [CascadingParameter]
    public ResourcesLayout? ResourceLayout { get; set; }

    private ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;
    private IReadOnlyList<IconToggleOption<GroupOverview>> OverviewOptions =>
        new IconToggleOption<GroupOverview>[]
        {
            new(GroupOverview.Summary, new Icons.Regular.Size20.DataUsage(), DialogsLoc[nameof(Dashboard.Resources.Dialogs.SettingsDialogGroupOverviewSummary)]),
            new(GroupOverview.Graph, new Icons.Regular.Size20.Flow(), Loc[nameof(Dashboard.Resources.Resources.GraphPageTitle)])
        }
        .Where(option => option.Value != GroupOverview.Graph || ViewPreferences.IsGraphEnabled)
        .ToList();

    private IReadOnlyList<IconToggleOption<GraphLayout>> GraphLayoutOptions =>
        new IconToggleOption<GraphLayout>[]
        {
            new(GraphLayout.Force, new Icons.Regular.Size20.Diagram(), Loc[nameof(Dashboard.Resources.Resources.GraphLayoutForce)]),
            new(GraphLayout.Hierarchical, new Icons.Regular.Size20.OrganizationHorizontal(), Loc[nameof(Dashboard.Resources.Resources.GraphLayoutHierarchical)])
        };

    private IEnumerable<(GraphFlowWindow Window, string Text, string Tooltip)> GraphFlowWindowOptions =>
        s_graphFlowWindows.Select(window =>
        {
            var text = ResourceGraphFlowMapper.FormatWindow(window);
            return (window, text, Loc[nameof(Dashboard.Resources.Resources.GraphFlowWindowOption), text].Value);
        });

    // The calls that traces recorded are drawn on the graph, and only while it is shown.
    private bool ShowsGraphFlow => CurrentGroupOverview == GroupOverview.Graph && ViewPreferences.ShowGraphFlow;

    private ResourceGraphFlowEdge? SelectedFlowEdge => _selectedFlowEdge is { } selected
        ? _flow.Edges.FirstOrDefault(edge => edge.Source == selected.Source && edge.Target == selected.Target)
        : null;

    private int GetMissingParameterCount() =>
        _resourceByName.Values.Count(resource => resource.HasMissingParameterValueState() && IsInScope(resource));

    private string GetMissingParametersUrl() =>
        DashboardUrls.AddResourceSelection(
            DashboardUrls.ResourceListUrl(),
            _resourceByName.Values
                .Where(resource => resource.HasMissingParameterValueState() && IsInScope(resource))
                .OrderBy(resource => resource.DisplayName, StringComparers.ResourceName)
                .Select(resource => resource.Name));

    private bool ShowsMovingActivityWindow => CurrentGroupOverview == GroupOverview.Summary && !TelemetryRepository.IsReadOnly;

    // Telemetry sources have no relationships to draw, so their summary never shows the graph, whatever was chosen
    // for the app's resources.
    private GroupOverview CurrentGroupOverview => IsTelemetrySourceSummary ? GroupOverview.Summary : ViewPreferences.GroupOverview;

    private string GetActivityBucketTracesUrl(DateTime bucketStart, bool failed)
    {
        const string timestampFormat = "yyyy-MM-dd'T'HH:mm:ssK";
        List<FieldTelemetryFilter> filters =
        [
            new() { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.GreaterThanOrEqual, Value = bucketStart.ToString(timestampFormat, CultureInfo.InvariantCulture) },
            new() { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.LessThan, Value = (bucketStart + s_activityBucketSize).ToString(timestampFormat, CultureInfo.InvariantCulture) }
        ];
        if (failed)
        {
            filters.Add(s_failedTraceFilter);
        }

        return DashboardUrls.AddResourceSelection(
            DashboardUrls.TracesUrl(filters: TelemetryFilterFormatter.SerializeFiltersToString(filters)),
            _scopedResourceNames ?? []);
    }

    protected override async Task OnInitializedAsync()
    {
        ViewPreferences.Changed += OnViewPreferencesChanged;
        TagStore.Changed += OnTagsChanged;
        await Task.WhenAll(ViewPreferences.EnsureLoadedAsync(), TagStore.EnsureLoadedAsync());

        _unviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();
        _logsSubscription = TelemetryRepository.OnNewLogs(null, SubscriptionType.Other, OnTelemetryChanged);
        _tracesSubscription = TelemetryRepository.OnNewTraces(null, SubscriptionType.Other, OnTracesChanged);
        _metricsSubscription = TelemetryRepository.OnNewMetrics(null, SubscriptionType.Other, OnTelemetryChanged);
        _activityRefreshTask = RefreshActivityPeriodicallyAsync(_cts.Token);

        // Without an app host, every resource is a telemetry source and there's no resource service to subscribe to.
        if (!DashboardClient.IsEnabled)
        {
            _isLoaded = true;
            return;
        }

        var (snapshot, subscription) = await DataSource.ResourceRepository.SubscribeResourcesAsync(_cts.Token);
        foreach (var resource in snapshot)
        {
            _resourceByName[resource.Name] = resource;
        }
        _isLoaded = true;

        _resourceSubscriptionTask = Task.Run(async () =>
        {
            await foreach (var changes in subscription.WithCancellation(_cts.Token).ConfigureAwait(false))
            {
                foreach (var (changeType, resource) in changes)
                {
                    if (changeType == ResourceViewModelChangeType.Upsert)
                    {
                        _resourceByName[resource.Name] = resource;
                    }
                    else if (changeType == ResourceViewModelChangeType.Delete)
                    {
                        _resourceByName.TryRemove(resource.Name, out _);
                    }
                }

                await InvokeAsync(async () =>
                {
                    StateHasChanged();
                    await UpdateResourceGraphResourcesAsync();
                    // Resources that came or went change which of the calls in traces can be drawn.
                    QueueFlowRefresh();
                }).ConfigureAwait(false);
            }
        });
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_isDisposing || CurrentGroupOverview != GroupOverview.Graph || _graphInitialized || _graphInitializing)
        {
            return;
        }

        _graphInitializing = true;
        try
        {
            var module = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-resourcegraph.js"]}");
            if (_isDisposing)
            {
                await JSInteropHelpers.SafeDisposeAsync(module);
                return;
            }

            _jsModule = module;
            _resourcesInteropReference = DotNetObjectReference.Create(new ApplicationSummaryInterop(this));

            var graphIcons = new GraphIconsDto(
                new GraphMenuIconDto(
                    Path: ResourceGraphMapper.GetIconPathData(new Icons.Regular.Size16.Settings()),
                    LabelFormat: Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphResourceActionsButton)].Value,
                    TagLabelFormat: Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphTagActionsButton)].Value),
                new GraphHiddenIconDto(
                    Path: ResourceGraphMapper.GetIconPathData(new Icons.Regular.Size16.EyeOff()),
                    Tooltip: ColumnsLoc[nameof(Dashboard.Resources.Columns.HiddenResourceIconTooltip)].Value),
                ResourceGraphMapper.GetGameStrings(Loc));

            _graphLayout = ViewPreferences.GraphLayout;
            await module.InvokeVoidAsync("initializeResourcesGraph", _resourcesInteropReference, _graphRegistrationId, graphIcons, ResourceLayout is not null, GetGraphLayoutName(_graphLayout));
            if (_isDisposing)
            {
                return;
            }

            _graphInitialized = true;
            await UpdateResourceGraphResourcesAsync();
            UpdateFlowRefresh();
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Application overview graph rendering stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Application overview graph rendering stopped because the component was disposed.");
        }
        finally
        {
            _graphInitializing = false;
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (!_isLoaded || _isDisposing)
        {
            return;
        }

        // Resolve the first selection after the resource snapshot is available, not from a temporary unscoped query.
        var resourceNamesChanged = _scopedResourceNames is null != ResourceNames is null ||
            (_scopedResourceNames is not null && ResourceNames is not null && !_scopedResourceNames.SequenceEqual(ResourceNames, StringComparers.ResourceName));
        if (resourceNamesChanged)
        {
            _scopedResourceNames = ResourceNames?.ToList();
        }

        // Hiding telemetry-only sources can change the keys without changing the selected names.
        var telemetryKeysChanged = _scopedTelemetryKeys is null != TelemetryResourceKeys is null ||
            (_scopedTelemetryKeys is not null && TelemetryResourceKeys is not null && !_scopedTelemetryKeys.SequenceEqual(TelemetryResourceKeys));
        if (telemetryKeysChanged)
        {
            _scopedTelemetryKeys = TelemetryResourceKeys?.ToList();
        }

        UpdateTelemetryRefresh(resourceNamesChanged || telemetryKeysChanged);
        UpdateFlowRefresh();
        if (resourceNamesChanged || _showHiddenGraphResources != ShowHiddenResources)
        {
            _showHiddenGraphResources = ShowHiddenResources;
            await UpdateResourceGraphResourcesAsync();
            QueueFlowRefresh();
        }
    }

    private void UpdateTelemetryRefresh(bool scopeChanged)
    {
        if (!_isLoaded || _isDisposing)
        {
            return;
        }

        var previousRefresh = _telemetryRefresh;
        var showSummary = CurrentGroupOverview == GroupOverview.Summary;
        if (!scopeChanged && showSummary == (previousRefresh is not null))
        {
            return;
        }

        _telemetry = null;
        var refresh = showSummary ? new TelemetryRefreshGeneration(_scopedTelemetryKeys) : null;
        Volatile.Write(ref _telemetryRefresh, refresh);
        previousRefresh?.Dispose();
        if (refresh is not null)
        {
            StartTelemetryRefresh(refresh, immediate: true);
        }
    }

    private Task OnTelemetryChanged()
    {
        QueueTelemetryRefresh();
        return Task.CompletedTask;
    }

    private Task OnTracesChanged()
    {
        QueueTelemetryRefresh();
        QueueFlowRefresh();
        return Task.CompletedTask;
    }

    private void QueueTelemetryRefresh()
    {
        var refresh = Volatile.Read(ref _telemetryRefresh);
        if (refresh is null)
        {
            // Known limitation: disabling Graph via live configuration reload while Graph is open doesn't
            // raise ViewPreferences.Changed. Summary can show loading placeholders until the view is reopened.
            // This is unlikely in normal use, so this transition is intentionally not handled.
            return;
        }

        // Single-flight: the gate (1) is held through delay, load and publish. Notifications that
        // arrive while a refresh is running set the dirty flag (2) so exactly one trailing refresh runs.
        if (Interlocked.CompareExchange(ref refresh.Pending, 1, 0) != 0)
        {
            Interlocked.CompareExchange(ref refresh.Pending, 2, 1);
            return;
        }

        StartTelemetryRefresh(refresh, immediate: false);
    }

    private void StartTelemetryRefresh(TelemetryRefreshGeneration refresh, bool immediate)
    {
        var cancellationToken = refresh.CancellationToken;
        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    if (!immediate)
                    {
                        await TelemetryRefreshDelayAsync(s_telemetryRefreshDelay, cancellationToken).ConfigureAwait(false);
                    }
                    immediate = false;
                    Interlocked.Exchange(ref refresh.Pending, 1);

                    cancellationToken.ThrowIfCancellationRequested();
                    var telemetry = await LoadTelemetryAsync(refresh.ResourceKeys, cancellationToken).ConfigureAwait(false);
                    var unviewedErrorCounts = TelemetryRepository.GetResourceUnviewedErrorLogsCount();
                    await InvokeAsync(() =>
                    {
                        if (!ReferenceEquals(_telemetryRefresh, refresh))
                        {
                            return;
                        }

                        _telemetry = telemetry;
                        _unviewedErrorCounts = unviewedErrorCounts;
                        StateHasChanged();
                    }).ConfigureAwait(false);
                }
                while (Interlocked.CompareExchange(ref refresh.Pending, 0, 1) == 2);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref refresh.Pending, 0);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref refresh.Pending, 0);
                Logger.LogWarning(ex, "Error loading telemetry for the home page.");
            }
        }, CancellationToken.None);
    }

    private async Task<HomeTelemetry> LoadTelemetryAsync(List<ResourceKey>? resourceKeys, CancellationToken cancellationToken)
    {
        var repository = TelemetryRepository;

        // The repository interprets an empty list as unrestricted, so don't query it for an empty pane scope.
        if (resourceKeys is { Count: 0 })
        {
            return HomeTelemetry.Empty;
        }
        var queryKeys = resourceKeys ?? [];

        var telemetryResources = repository.GetResources();
        var logsTask = repository.GetOverviewLogsAsync(queryKeys, RecentItemCount, errorsOnly: true, cancellationToken);
        var tracesTask = repository.GetTraceSummariesAsync(CreateTracesRequest([], 0), cancellationToken);
        var failedTracesTask = repository.GetTraceSummariesAsync(CreateTracesRequest([s_failedTraceFilter], RecentItemCount), cancellationToken);
        var activityTask = LoadActivityAsync(repository, telemetryResources, queryKeys, logsTask, cancellationToken);
        await Task.WhenAll(logsTask, tracesTask, failedTracesTask, activityTask).ConfigureAwait(false);
        var logs = await logsTask.ConfigureAwait(false);
        var traces = (await tracesTask.ConfigureAwait(false)).PagedResult;
        var failedTraces = (await failedTracesTask.ConfigureAwait(false)).PagedResult;
        var instrumentCount = telemetryResources
            .Where(r => resourceKeys is null || resourceKeys.Contains(r.ResourceKey))
            .Sum(r => repository.GetInstrumentSummaries(r.ResourceKey).Count);

        return new HomeTelemetry
        {
            Activity = await activityTask.ConfigureAwait(false),
            LogCount = logs.TotalCount,
            RecentErrors = logs.Recent,
            TraceCount = traces.TotalItemCount,
            RecentFailedTraces = failedTraces.Items.AsEnumerable().Reverse().ToList(),
            InstrumentCount = instrumentCount
        };

        GetTracesRequest CreateTracesRequest(List<TelemetryFilter> filters, int count) => new()
        {
            ResourceKeys = queryKeys,
            StartIndex = 0,
            Count = count,
            LatestItemCount = count,
            Filters = filters
        };
    }

    /// <summary>
    /// Aggregates recent incoming requests (server and consumer spans) into fixed time buckets, plus per-resource
    /// and per-endpoint breakdowns used by the activity chart and insight cards.
    /// </summary>
    private async Task<HomeActivity> LoadActivityAsync(ITelemetryRepository repository, List<OtlpResource> telemetryResources, List<ResourceKey> resourceKeys, Task<OverviewLogs> logsTask, CancellationToken cancellationToken)
    {
        // Align the window to bucket boundaries so bars don't shift between refreshes.
        var now = await GetActivityTimeAsync(repository, resourceKeys, logsTask, cancellationToken).ConfigureAwait(false);
        var windowEnd = new DateTime(((now.Ticks / s_activityBucketSize.Ticks) + 1) * s_activityBucketSize.Ticks, DateTimeKind.Utc);
        var windowStart = windowEnd - (s_activityBucketSize * ActivityBucketCount);

        // Only the window's request spans, with the few fields used here. This refreshes about once a second while
        // telemetry arrives, so it must not materialize traces.
        var requestSpansTask = repository.GetRequestSpansAsync(new GetRequestSpansRequest
        {
            ResourceKeys = resourceKeys,
            StartTime = windowStart,
            EndTime = windowEnd,
            MaxCount = MaxActivitySpans
        }, cancellationToken);
        var errorLogsTask = LoadActivityErrorsAsync();
        await Task.WhenAll(requestSpansTask, errorLogsTask).ConfigureAwait(false);
        var requestSpans = await requestSpansTask.ConfigureAwait(false);
        var spans = requestSpans.Items;

        var resourceNames = new Dictionary<ResourceKey, string>();
        string GetName(OtlpResource resource)
        {
            if (!resourceNames.TryGetValue(resource.ResourceKey, out var name))
            {
                name = OtlpHelpers.GetResourceName(resource, telemetryResources);
                resourceNames[resource.ResourceKey] = name;
            }
            return name;
        }

        var okBuckets = new int[ActivityBucketCount];
        var errorBuckets = new int[ActivityBucketCount];
        var durations = new List<double>();
        var byResource = new Dictionary<ResourceKey, ResourceActivity>();
        var byEndpoint = new Dictionary<(ResourceKey, string), List<double>>();

        foreach (var span in spans)
        {
            var index = (int)((span.StartTime - windowStart).Ticks / s_activityBucketSize.Ticks);
            var isError = span.Status == OtlpSpanStatusCode.Error;
            var durationMs = span.Duration.TotalMilliseconds;
            (isError ? errorBuckets : okBuckets)[index]++;
            durations.Add(durationMs);

            var resource = span.Resource;
            if (!byResource.TryGetValue(resource.ResourceKey, out var resourceActivity))
            {
                resourceActivity = new ResourceActivity(GetName(resource));
                byResource[resource.ResourceKey] = resourceActivity;
            }
            resourceActivity.Requests++;
            if (isError)
            {
                resourceActivity.ErrorSpans++;
            }

            var endpointKey = (resource.ResourceKey, GetEndpointLabel(span));
            if (!byEndpoint.TryGetValue(endpointKey, out var endpointDurations))
            {
                endpointDurations = [];
                byEndpoint[endpointKey] = endpointDurations;
            }
            endpointDurations.Add(durationMs);
        }

        foreach (var log in await errorLogsTask.ConfigureAwait(false))
        {
            if (!byResource.TryGetValue(log.Resource.ResourceKey, out var resourceActivity))
            {
                resourceActivity = new ResourceActivity(GetName(log.Resource));
                byResource[log.Resource.ResourceKey] = resourceActivity;
            }
            resourceActivity.ErrorLogs++;
        }

        var totalRequests = okBuckets.Sum() + errorBuckets.Sum();
        var totalErrors = errorBuckets.Sum();
        var windowMinutes = s_activityBucketSize.TotalMinutes * ActivityBucketCount;
        if (requestSpans.TotalItemCount > spans.Count && spans.Count > 0)
        {
            // Only the newest MaxActivitySpans were sampled, so the rate must be computed over the
            // interval those spans actually cover rather than the full window.
            var oldestSampled = spans.Min(s => s.StartTime);
            if (oldestSampled > windowStart)
            {
                windowMinutes = Math.Max(s_activityBucketSize.TotalMinutes, (windowEnd - oldestSampled).TotalMinutes);
            }
        }

        return new HomeActivity
        {
            WindowStart = windowStart,
            OkBuckets = okBuckets,
            ErrorBuckets = errorBuckets,
            TotalRequests = totalRequests,
            RequestsPerMinute = totalRequests / windowMinutes,
            ErrorRate = totalRequests == 0 ? null : (double)totalErrors / totalRequests,
            P95 = durations.Count == 0 ? null : TimeSpan.FromMilliseconds(Percentile(durations, 0.95)),
            ByResource = byResource,
            SlowestEndpoints = byEndpoint
                .Select(e => new EndpointInsight(byResource[e.Key.Item1].Name, e.Key.Item2, e.Value.Count, TimeSpan.FromMilliseconds(Percentile(e.Value, 0.95))))
                .OrderByDescending(e => e.P95)
                .Take(InsightItemCount)
                .ToList(),
            ErrorHotspots = byResource.Values
                .Where(r => r.TotalErrors > 0)
                .OrderByDescending(r => r.TotalErrors)
                .Take(InsightItemCount)
                .ToList(),
            BusiestResources = byResource.Values
                .Where(r => r.Requests > 0)
                .OrderByDescending(r => r.Requests)
                .Take(InsightItemCount)
                .ToList()
        };

        async Task<List<LogSummary>> LoadActivityErrorsAsync()
        {
            if ((await logsTask.ConfigureAwait(false)).ErrorCount == 0)
            {
                return [];
            }

            // Apply the window before the limit: a recording's window can end before its most recent errors.
            var errorLogs = await repository.GetLogSummariesAsync(new GetLogsContext
            {
                ResourceKeys = resourceKeys,
                StartIndex = 0,
                Count = MaxActivityErrorLogs,
                LatestItemCount = MaxActivityErrorLogs,
                Filters =
                [
                    .. s_errorLogFilters,
                    CreateLogTimeFilter(FilterCondition.GreaterThanOrEqual, windowStart),
                    CreateLogTimeFilter(FilterCondition.LessThan, windowEnd)
                ]
            }, cancellationToken).ConfigureAwait(false);
            return errorLogs.Items;
        }
    }

    // The value is parsed without converting between time zones, so it keeps the UTC time of the stored ticks.
    private static FieldTelemetryFilter CreateLogTimeFilter(FilterCondition condition, DateTime time) => new()
    {
        Field = nameof(OtlpLogEntry.TimeStamp),
        Condition = condition,
        Value = time.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture)
    };

    // A recording ended some time ago, so a window ending at the current time would show it as empty. Its activity window
    // ends at its last request instead, or at its last error log when it has no requests, so error hotspots still show.
    // Only that one item needs to be read, and a recording doesn't get new ones.
    private async Task<DateTime> GetActivityTimeAsync(ITelemetryRepository repository, List<ResourceKey> resourceKeys, Task<OverviewLogs> logsTask, CancellationToken cancellationToken)
    {
        var now = TimeProvider.GetUtcNow().UtcDateTime;
        if (!repository.IsReadOnly)
        {
            return now;
        }

        var latest = await repository.GetRequestSpansAsync(new GetRequestSpansRequest
        {
            ResourceKeys = resourceKeys,
            StartTime = DateTime.MinValue,
            EndTime = DateTime.MaxValue,
            MaxCount = 1
        }, cancellationToken).ConfigureAwait(false);

        if (latest.Items is [var span, ..])
        {
            return span.StartTime;
        }

        var logs = await logsTask.ConfigureAwait(false);
        return logs.Recent is [var log, ..] ? log.TimeStamp : now;
    }

    // Prefer the low-cardinality route template ("GET /api/catalog/{id}") over the span name.
    // See https://opentelemetry.io/docs/specs/semconv/http/http-spans/
    private static string GetEndpointLabel(RequestSpanSummary span)
    {
        var route = span.HttpRoute;
        if (string.IsNullOrEmpty(route))
        {
            return span.Name;
        }

        var method = span.HttpMethod;
        return string.IsNullOrEmpty(method) ? route : $"{method} {route}";
    }

    private static double Percentile(List<double> values, double percentile)
    {
        values.Sort();
        var index = (int)Math.Ceiling(percentile * values.Count) - 1;
        return values[Math.Clamp(index, 0, values.Count - 1)];
    }

    private bool IsInScope(ResourceViewModel resource) => _scopedResourceNames is not { } names ||
        names.Contains(GetResourceName(resource), StringComparers.ResourceName) ||
        names.Contains(resource.Name, StringComparers.ResourceName);

    /// <summary>
    /// Gets the telemetry sources the summary covers. Uninstrumented peers, such as a database that only appears in
    /// other resources' traces, don't send telemetry, so they aren't sources.
    /// </summary>
    private List<OtlpResource> GetTelemetrySources()
    {
        var sources = TelemetryRepository.GetResources();
        if (TelemetryResourceKeys is not { } keys)
        {
            return sources;
        }

        return sources.Where(source => keys.Contains(source.ResourceKey)).ToList();
    }

    private string GetTelemetrySourcesHeadline(int count) => count switch
    {
        0 => Loc[nameof(Dashboard.Resources.Resources.HomeNoTelemetry)],
        1 => LayoutLoc[nameof(Dashboard.Resources.Layout.TelemetryPaneCountSingular), count],
        _ => LayoutLoc[nameof(Dashboard.Resources.Layout.TelemetryPaneCountPlural), count]
    };

    private string GetResourceName(ResourceViewModel resource) => ResourceViewModel.GetResourceName(resource, _resourceByName);

    private void NavigateToResource(ResourceViewModel resource) => NavigationManager.NavigateTo(DashboardUrls.ResourceOverviewUrl(GetResourceName(resource)));

    private Task ExecuteCommandAsync(ResourceViewModel resource, CommandViewModel command) =>
        DashboardCommandExecutor.ExecuteAsync(resource, command, GetResourceName);

    private async Task ShowContextMenuAsync(string id, int clientX, int clientY)
    {
        if (_contextMenu is not { } contextMenu || !_resourceByName.TryGetValue(id, out var resource))
        {
            return;
        }

        _contextMenuItems.Clear();
        _contextMenuItems.Add(new MenuButtonItem
        {
            Id = ResourceContextMenuHeaderId,
            IsHeader = true,
            Text = GetResourceName(resource),
            Icon = ResourceIconHelpers.GetIconForResource(IconResolver, resource, IconSize.Size16)
        });

        ResourceMenuBuilder.AddMenuItems(
            _contextMenuItems,
            resource,
            _resourceByName,
            EventCallback.Factory.Create(this, () =>
            {
                NavigateToResource(resource);
                return Task.CompletedTask;
            }),
            EventCallback.Factory.Create<CommandViewModel>(this, command => ExecuteCommandAsync(resource, command)),
            (menuResource, command) => DashboardCommandExecutor.IsExecuting(menuResource.Name, command.Name),
            showViewDetails: true,
            showTerminalItem: true,
            showConsoleLogsItem: true,
            showUrls: true);
        ResourceMenuBuilder.AddViewJsonMenuItem(_contextMenuItems, resource, _resourceByName);

        await contextMenu.OpenAsync(clientX, clientY);
        StateHasChanged();
    }

    private async Task<bool> ShowTagGroupContextMenuAsync(string tagName, int clientX, int clientY)
    {
        var items = ResourceMenuBuilder.CreateTagGroupMenuItems(tagName, ResourceContextMenuHeaderId,
            () => ResourceGraphMapper.GetTagMembers(GetResourcesInScope(ShowHiddenResources), tagName, TagStore),
            (resource, command) => DashboardCommandExecutor.IsExecuting(resource.Name, command.Name),
            ExecuteCommandAsync);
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

    private async Task ContextMenuOpenChangedAsync(bool open)
    {
        _contextMenuOpen = open;
        if (_jsModule is not null)
        {
            await _jsModule.InvokeVoidAsync("updateResourcesGraphContextMenu", open);
        }

        await InvokeAsync(StateHasChanged);
    }

    private IEnumerable<ResourceViewModel> GetResourcesInScope(bool showHiddenResources) =>
        _resourceByName.Values.Where(r => !r.IsParameter && !r.IsResourceHidden(showHiddenResources) && IsInScope(r));

    private List<ResourceViewModel> GetResources()
    {
        return GetResourcesInScope(showHiddenResources: false)
            .OrderBy(r => NeedsAttention(r) ? 0 : 1)
            .ThenBy(r => r.ResourceType)
            .ThenBy(r => r, ResourceViewModelNameComparer.Instance)
            .ToList();
    }

    private static string GetGraphLayoutName(GraphLayout layout) => layout == GraphLayout.Hierarchical ? "hierarchical" : "force";

    private async Task UpdateResourceGraphLayoutAsync()
    {
        if (!_graphInitialized || _jsModule is null || _graphLayout == ViewPreferences.GraphLayout)
        {
            return;
        }

        _graphLayout = ViewPreferences.GraphLayout;
        try
        {
            await _jsModule.InvokeVoidAsync("setResourcesGraphLayout", GetGraphLayoutName(_graphLayout));
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Application overview graph layout change stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Application overview graph layout change stopped because the component was disposed.");
        }
    }

    private async Task UpdateResourceGraphResourcesAsync()
    {
        if (CurrentGroupOverview != GroupOverview.Graph || !_graphInitialized || _jsModule is null)
        {
            return;
        }

        try
        {
            await _jsModule.InvokeVoidAsync("updateResourcesGraph", GetResourceGraphResources());
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Application overview graph update stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Application overview graph update stopped because the component was disposed.");
        }
    }

    private List<ResourceDto> GetResourceGraphResources()
    {
        var resources = ResourceGraphMapper.OrderResources(GetResourcesInScope(ShowHiddenResources));
        var tagsByResource = TagStore.GetTagsByResource(resources);
        return resources
            .Select(resource => ResourceGraphMapper.MapResource(resource, resources, _resourceByName, ColumnsLoc, ShowHiddenResources, IconResolver,
                tagsByResource.GetValueOrDefault(resource.DisplayName) ?? []))
            .ToList();
    }

    private void UpdateFlowRefresh()
    {
        if (_isDisposing)
        {
            return;
        }

        var window = ViewPreferences.GraphFlowWindow;
        var shouldRefresh = _graphInitialized && ShowsGraphFlow;
        if (shouldRefresh == (_flowRefresh is not null) && (!shouldRefresh || _flowWindow == window))
        {
            return;
        }

        var previousRefresh = _flowRefresh;
        var refresh = shouldRefresh ? new TelemetryRefreshGeneration(resourceKeys: null) : null;
        Volatile.Write(ref _flowRefresh, refresh);
        previousRefresh?.Dispose();
        _flowWindow = window;
        _isFlowLoaded = false;
        if (refresh is null)
        {
            _flow = ResourceGraphFlow.Empty;
            _selectedFlowEdge = null;
            return;
        }

        StartFlowRefresh(refresh, immediate: true);
        if (!TelemetryRepository.IsReadOnly)
        {
            _ = RefreshFlowPeriodicallyAsync(refresh.CancellationToken);
        }
    }

    private void QueueFlowRefresh()
    {
        var refresh = Volatile.Read(ref _flowRefresh);
        if (refresh is null)
        {
            return;
        }

        // Single-flight, like the summary's refresh: notifications that arrive while one runs ask for one trailing refresh.
        if (Interlocked.CompareExchange(ref refresh.Pending, 1, 0) != 0)
        {
            Interlocked.CompareExchange(ref refresh.Pending, 2, 1);
            return;
        }

        StartFlowRefresh(refresh, immediate: false);
    }

    private void StartFlowRefresh(TelemetryRefreshGeneration refresh, bool immediate)
    {
        var cancellationToken = refresh.CancellationToken;
        var window = _flowWindow;
        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    if (!immediate)
                    {
                        await TelemetryRefreshDelayAsync(s_telemetryRefreshDelay, cancellationToken).ConfigureAwait(false);
                    }
                    immediate = false;
                    Interlocked.Exchange(ref refresh.Pending, 1);

                    cancellationToken.ThrowIfCancellationRequested();
                    // The resources of the graph belong to the component, so they are read where it renders.
                    Dictionary<ResourceKey, ResourceGraphFlowNode> nodes = [];
                    await InvokeAsync(() => nodes = GetFlowNodes()).ConfigureAwait(false);
                    var flow = await ResourceGraphFlowMapper.LoadAsync(TelemetryRepository, TimeProvider, window, nodes, cancellationToken).ConfigureAwait(false);
                    await InvokeAsync(async () =>
                    {
                        if (!ReferenceEquals(_flowRefresh, refresh))
                        {
                            return;
                        }

                        _flow = flow;
                        _isFlowLoaded = true;
                        if (_selectedFlowEdge is not null && SelectedFlowEdge is null)
                        {
                            _selectedFlowEdge = null;
                        }

                        StateHasChanged();
                        await UpdateResourceGraphFlowAsync();
                    }).ConfigureAwait(false);
                }
                while (Interlocked.CompareExchange(ref refresh.Pending, 0, 1) == 2);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref refresh.Pending, 0);
            }
            catch (ObjectDisposedException) when (_isDisposing)
            {
                Interlocked.Exchange(ref refresh.Pending, 0);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref refresh.Pending, 0);
                Logger.LogWarning(ex, "Error loading the trace flow of the resource graph.");
            }
        }, CancellationToken.None);
    }

    private async Task RefreshFlowPeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(s_flowRefreshInterval, TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                QueueFlowRefresh();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Traces name the resources that made calls by their telemetry identity. The graph names its resources like the
    // resource list does. A resource sends its telemetry under its composite name.
    private Dictionary<ResourceKey, ResourceGraphFlowNode> GetFlowNodes()
    {
        // Composite names aren't unique: ("api-a", "1") and ("api", "a-1") both map to "api-a-1". Leave ambiguous
        // names unmapped rather than drawing the calls of another source on a resource.
        var keysByName = TelemetryRepository.GetResources(includeUninstrumentedPeers: true)
            .GroupBy(resource => resource.ResourceKey.GetCompositeName(), StringComparers.ResourceName)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().ResourceKey, StringComparers.ResourceName);

        var nodes = new Dictionary<ResourceKey, ResourceGraphFlowNode>();
        foreach (var resource in GetResourcesInScope(ShowHiddenResources))
        {
            if (keysByName.TryGetValue(resource.Name, out var key))
            {
                nodes[key] = new ResourceGraphFlowNode(resource.Name, GetResourceName(resource));
            }
        }

        return nodes;
    }

    private async Task UpdateResourceGraphFlowAsync()
    {
        if (CurrentGroupOverview != GroupOverview.Graph || !_graphInitialized || _jsModule is null)
        {
            return;
        }

        try
        {
            // Without a refresh there's no flow to draw, and the graph removes what it drew.
            var flow = _flowRefresh is null ? null : ResourceGraphFlowMapper.ToDto(_flow, _selectedFlowEdge, Loc);
            await _jsModule.InvokeVoidAsync("updateResourcesGraphFlow", flow);
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "Application overview graph flow update stopped because the circuit disconnected.");
        }
        catch (ObjectDisposedException ex) when (_isDisposing)
        {
            Logger.LogDebug(ex, "Application overview graph flow update stopped because the component was disposed.");
        }
    }

    private Task ToggleGraphFlowAsync() => ViewPreferences.SetShowGraphFlowAsync(!ViewPreferences.ShowGraphFlow);

    // The icon and color a resource has on the graph, for the details of the calls to and from it.
    private (Icon? Icon, string Color) GetFlowResourceAppearance(string resourceName) =>
        _resourceByName.TryGetValue(resourceName, out var resource)
            ? (ResourceIconHelpers.GetIconForResource(IconResolver, resource, IconSize.Size16), ColorGenerator.Instance.GetColorVariableByKey(GetResourceName(resource)))
            : (null, "currentColor");

    private Task ToggleGraphFlowAnimationAsync() => ViewPreferences.SetAnimateGraphFlowAsync(!ViewPreferences.AnimateGraphFlow);

    private Task SelectGraphFlowWindowAsync(GraphFlowWindow window) => ViewPreferences.SetGraphFlowWindowAsync(window);

    private Task SelectFlowEdgeAsync(string source, string target) => InvokeAsync(async () =>
    {
        // Choosing the calls that are shown again closes their details.
        _selectedFlowEdge = _selectedFlowEdge == (source, target) ? null : (source, target);
        StateHasChanged();
        await UpdateResourceGraphFlowAsync();
    });

    private Task CloseFlowDetailsAsync() => InvokeAsync(async () =>
    {
        _selectedFlowEdge = null;
        StateHasChanged();
        await UpdateResourceGraphFlowAsync();
    });

    private Task ExportResourceGraphAsync()
    {
        return TextVisualizerDialog.OpenDialogAsync(new OpenTextVisualizerDialogOptions
        {
            DialogService = DialogService,
            ValueDescription = Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphExportMermaidButton)],
            MarkdownDescription = Loc[nameof(Dashboard.Resources.Resources.ResourcesGraphExportMermaidDescription)],
            Value = ResourceGraphMermaidExporter.Export(GetResourceGraphResources()),
            DownloadFileName = "resources.mmd",
            FixedFormat = DashboardUIHelpers.PlaintextFormat
        });
    }

    /// <summary>
    /// Gets the health state bucket of a resource, as counted by the health bar.
    /// </summary>
    private HealthBucket GetHealthBucket(ResourceViewModel resource) => NeedsAttention(resource)
        ? HealthBucket.Attention
        : ResourcesLayout.GetStateClass(resource) switch
        {
            "state-success" => HealthBucket.Running,
            "state-pending" => HealthBucket.Pending,
            // "Inactive" hid real differences: a job that finished, a resource that was never started, and one the
            // dashboard can't tell. They're counted apart so the legend says which.
            _ => resource.KnownState switch
            {
                KnownResourceState.Finished or KnownResourceState.Exited => HealthBucket.Finished,
                KnownResourceState.NotStarted => HealthBucket.NotStarted,
                _ => HealthBucket.Unknown
            }
        };

    private bool NeedsAttention(ResourceViewModel resource)
    {
        return ResourcesLayout.GetStateClass(resource) is "state-error" or "state-warning" || GetUnviewedErrorCount(resource) > 0;
    }

    private int GetUnviewedErrorCount(ResourceViewModel resource)
    {
        return _unviewedErrorCounts is not null &&
            TelemetryRepository.GetResourceByCompositeName(resource.Name) is { } otlpResource &&
            _unviewedErrorCounts.TryGetValue(otlpResource.ResourceKey, out var count)
            ? count
            : 0;
    }

    /// <summary>
    /// Groups resources by the state buckets shown in the health bar. Every resource is counted in exactly one bucket.
    /// </summary>
    private HealthSummary GetHealthSummary(List<ResourceViewModel> resources)
    {
        int running = 0, pending = 0, attention = 0, finished = 0, notStarted = 0, unknown = 0;
        DateTime? startedAt = null;
        foreach (var resource in resources)
        {
            switch (GetHealthBucket(resource))
            {
                case HealthBucket.Attention:
                    attention++;
                    break;
                case HealthBucket.Running:
                    running++;
                    break;
                case HealthBucket.Pending:
                    pending++;
                    break;
                case HealthBucket.Finished:
                    finished++;
                    break;
                case HealthBucket.NotStarted:
                    notStarted++;
                    break;
                default:
                    unknown++;
                    break;
            }

            if (resource.CreationTimeStamp is { } created && (startedAt is null || created < startedAt))
            {
                startedAt = created;
            }
        }

        return new HealthSummary(resources.Count, running, pending, attention, finished, notStarted, unknown, startedAt, GetMissingParameterCount());
    }

    private string GetHeadline(HealthSummary summary)
    {
        if (summary.Total == 0)
        {
            return Loc[nameof(Dashboard.Resources.Resources.ResourcesNoResources)];
        }

        if (summary.Attention > 0)
        {
            return summary.Total == 1
                ? Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineSingleAttention)]
                : Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineAttention), summary.Attention, summary.Total];
        }

        // Missing parameter values keep resources from starting, so the headline says so rather than reporting that
        // nothing needs attention. Parameters aren't counted as resources, so they have their own headline.
        if (summary.MissingParameters > 0)
        {
            return Loc[summary.MissingParameters == 1
                ? nameof(Dashboard.Resources.Resources.MissingParameterCount)
                : nameof(Dashboard.Resources.Resources.MissingParametersCount), summary.MissingParameters];
        }

        if (summary.Pending > 0)
        {
            return summary.Total == 1
                ? Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineSinglePending)]
                : Loc[nameof(Dashboard.Resources.Resources.HomeHeadlinePending), summary.Pending, summary.Total];
        }

        if (summary.Running == summary.Total)
        {
            return summary.Total == 1
                ? Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineSingleRunning)]
                : Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineAllRunning), summary.Total];
        }

        return Loc[nameof(Dashboard.Resources.Resources.HomeHeadlineHealthy)];
    }

    private static string GetHeroStateClass(HealthSummary summary) => summary switch
    {
        { Attention: > 0 } => "state-error",
        { MissingParameters: > 0 } => "state-warning",
        { Pending: > 0 } => "state-pending",
        { Total: > 0 } => "state-success",
        _ => "state-neutral"
    };

    private static string FormatPercent(int value, int total) => total == 0
        ? "0%"
        : string.Create(CultureInfo.InvariantCulture, $"{value * 100.0 / total:0.##}%");

    private static string FormatCount(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private string GetLogResourceName(OtlpResource resource) => OtlpHelpers.GetResourceName(resource, TelemetryRepository.GetResources());

    private void OnTagsChanged() => _ = InvokeAsync(UpdateResourceGraphResourcesAsync);

    // The settings panel changes what the overview shows while it's displayed.
    private void OnViewPreferencesChanged() => _ = InvokeAsync(async () =>
    {
        UpdateTelemetryRefresh(scopeChanged: false);
        UpdateFlowRefresh();
        StateHasChanged();
        await UpdateResourceGraphLayoutAsync();
        await UpdateResourceGraphResourcesAsync();
        await UpdateResourceGraphFlowAsync();
    });

    // The activity window moves with time: once telemetry stops nothing else queues a refresh, and old requests would stay
    // "last 15 min" indefinitely. The interval matches the window's bucket size, so each refresh can move it by a bucket.
    // Only the summary layout shows the window, and a recording's window doesn't move, so the others skip these queries.
    private async Task RefreshActivityPeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(s_activityBucketSize, TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (ShowsMovingActivityWindow)
                {
                    QueueTelemetryRefresh();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposing = true;
        Interlocked.Exchange(ref _telemetryRefresh, null)?.Dispose();
        Interlocked.Exchange(ref _flowRefresh, null)?.Dispose();
        ViewPreferences.Changed -= OnViewPreferencesChanged;
        TagStore.Changed -= OnTagsChanged;
        _cts.Cancel();
        _logsSubscription?.Dispose();
        _tracesSubscription?.Dispose();
        _metricsSubscription?.Dispose();
        await TaskHelpers.WaitIgnoreCancelAsync(_resourceSubscriptionTask);
        await TaskHelpers.WaitIgnoreCancelAsync(_activityRefreshTask);
        _resourcesInteropReference?.Dispose();
        await JSInteropHelpers.DisposeResourceGraphAsync(_jsModule, _graphRegistrationId);
        _jsModule = null;
        _cts.Dispose();
    }

    private sealed class TelemetryRefreshGeneration : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public TelemetryRefreshGeneration(List<ResourceKey>? resourceKeys)
        {
            ResourceKeys = resourceKeys;
            CancellationToken = _cts.Token;
        }

        public List<ResourceKey>? ResourceKeys { get; }
        public CancellationToken CancellationToken { get; }
        // The generation starts with its immediate refresh already reserved.
        public int Pending = 1;

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    internal sealed class ApplicationSummaryInterop(ApplicationSummary summary)
    {
        [JSInvokable]
        public Task SelectResource(string id) => summary.SelectResourceAsync(id);

        [JSInvokable]
        public Task SelectTagGroup(string tagName, MouseEventArgs e) =>
            (summary.ResourceLayout ?? throw new InvalidOperationException("Tag selection requires a resources layout."))
                .SelectGraphTagGroupAsync(tagName, e, summary.GetResourcesInScope(summary.ShowHiddenResources), summary.ShowHiddenResources);

        [JSInvokable]
        public Task ResourceContextMenu(string id, int clientX, int clientY, string? _) =>
            summary.ShowContextMenuAsync(id, clientX, clientY);

        [JSInvokable]
        public Task<bool> TagGroupContextMenu(string tagName, int clientX, int clientY) =>
            summary.ShowTagGroupContextMenuAsync(tagName, clientX, clientY);

        [JSInvokable]
        public Task SelectFlowEdge(string source, string target) => summary.SelectFlowEdgeAsync(source, target);

        [JSInvokable]
        public Task<bool?> ExecuteGraphGameCommand(string id, string commandName) =>
            summary._resourceByName.TryGetValue(id, out var resource)
                ? summary.DashboardCommandExecutor.ExecuteGraphGameCommandAsync(resource, commandName, summary.GetResourceName)
                : Task.FromResult<bool?>(null);
    }

    private async Task SelectResourceAsync(string id)
    {
        if (_resourceByName.TryGetValue(id, out var resource))
        {
            await InvokeAsync(() => NavigateToResource(resource));
        }
    }

    private readonly record struct HealthSummary(int Total, int Running, int Pending, int Attention, int Finished, int NotStarted, int Unknown, DateTime? StartedAt, int MissingParameters);

    private sealed class HomeActivity
    {
        public required DateTime WindowStart { get; init; }
        public DateTime WindowEnd => WindowStart + (s_activityBucketSize * ActivityBucketCount);
        public required int[] OkBuckets { get; init; }
        public required int[] ErrorBuckets { get; init; }
        public required int TotalRequests { get; init; }
        public required double RequestsPerMinute { get; init; }
        public required double? ErrorRate { get; init; }
        public required TimeSpan? P95 { get; init; }
        public required Dictionary<ResourceKey, ResourceActivity> ByResource { get; init; }
        public required List<EndpointInsight> SlowestEndpoints { get; init; }
        public required List<ResourceActivity> ErrorHotspots { get; init; }
        public required List<ResourceActivity> BusiestResources { get; init; }
    }

    private sealed class ResourceActivity(string name)
    {
        public string Name { get; } = name;
        public int Requests { get; set; }
        public int ErrorSpans { get; set; }
        public int ErrorLogs { get; set; }
        public int TotalErrors => ErrorSpans + ErrorLogs;
    }

    private sealed record EndpointInsight(string ResourceName, string Label, int Count, TimeSpan P95);

    private sealed class HomeTelemetry
    {
        public static HomeTelemetry Empty { get; } = new()
        {
            Activity = new HomeActivity
            {
                WindowStart = DateTime.UtcNow,
                OkBuckets = new int[ActivityBucketCount],
                ErrorBuckets = new int[ActivityBucketCount],
                TotalRequests = 0,
                RequestsPerMinute = 0,
                ErrorRate = null,
                P95 = null,
                ByResource = [],
                SlowestEndpoints = [],
                ErrorHotspots = [],
                BusiestResources = []
            },
            LogCount = 0,
            RecentErrors = [],
            TraceCount = 0,
            RecentFailedTraces = [],
            InstrumentCount = 0
        };

        public required HomeActivity Activity { get; init; }
        public required int LogCount { get; init; }
        public required List<OverviewLog> RecentErrors { get; init; }
        public required int TraceCount { get; init; }
        public required List<TraceSummary> RecentFailedTraces { get; init; }
        public required int InstrumentCount { get; init; }
    }
}

// Keep this enum outside the component so Blazor's OpenComponent does not preserve its
// inherited Enum.GetValues(Type), which requires dynamic code under Native AOT.
internal enum HealthBucket
{
    Attention,
    Pending,
    Running,
    Finished,
    NotStarted,
    Unknown
}
