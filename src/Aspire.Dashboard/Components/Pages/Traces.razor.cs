// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components.Controls.Grid;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.GenAI;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Pages;

public partial class Traces : IComponentWithTelemetry, IPageWithSessionAndUrlState<Traces.TracesPageViewModel, Traces.TracesPageState>
{
    private static readonly IEqualityComparer<TraceSummary> s_traceSummaryComparer = EqualityComparer<TraceSummary>.Create(
        static (left, right) => ReferenceEquals(left, right) || (left is not null && right is not null &&
            string.Equals(left.TraceId, right.TraceId, StringComparisons.OtlpTraceId) && left.LastUpdatedTimestampTicks == right.LastUpdatedTimestampTicks),
        static item => HashCode.Combine(item.TraceId.GetHashCode(StringComparisons.OtlpTraceId), item.LastUpdatedTimestampTicks));

    private const string ScrollContainerId = "tracesScrollContainer";
    private const string TimestampColumn = nameof(TimestampColumn);
    private const string NameColumn = nameof(NameColumn);
    private const string SpansColumn = nameof(SpansColumn);
    private const string DurationColumn = nameof(DurationColumn);
    private const string ActionsColumn = nameof(ActionsColumn);
    private readonly CancellationTokenSource _cts = new();
    private IList<GridColumn> _gridColumns = null!;
    private SelectViewModel<ResourceTypeDetails> _allResource = null!;

    private TotalItemsFooter _totalItemsFooter = default!;
    private int _totalItemsCount;
    private int? _displayedItemCount;
    private List<SelectViewModel<SpanType>> _spanTypes = default!;
    private List<OtlpResource> _resources = default!;
    private List<SelectViewModel<ResourceTypeDetails>> _resourceViewModels = default!;
    private Subscription? _resourcesSubscription;
    private Subscription? _tracesSubscription;
    private string _filter = string.Empty;
    private AspirePageContentLayout? _contentLayout;
    private AspireFluentDataGrid<TraceSummary> _dataGrid = null!;
    private readonly GridLiveRefresh _liveRefresh = new();
    private GridColumnManager _manager = null!;

    public string SessionStorageKey => BrowserStorageKeys.TracesPageState;
    public string BasePath => DashboardUrls.TracesBasePath;
    public TracesPageViewModel PageViewModel { get; set; } = null!;

    [Parameter]
    public string? ResourceName { get; set; }

    /// <summary>
    /// Gets or sets the resources selected in the resource list when several resources are selected.
    /// </summary>
    [Parameter]
    [SupplyParameterFromQuery(Name = DashboardUrls.ResourceSelectionQueryName)]
    public string[]? SelectedResourceNames { get; set; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    public ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    [Inject]
    public required ITelemetryRepositoryWriter TelemetryRepositoryWriter { get; init; }

    [Inject]
    public required TracesViewModel TracesViewModel { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required IOptions<DashboardOptions> DashboardOptions { get; init; }

    [Inject]
    public required DashboardMessageBarService MessageService { get; init; }

    [Inject]
    public required ILogger<Traces> Logger { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required ISessionStorage SessionStorage { get; init; }

    [Inject]
    public required PauseManager PauseManager { get; init; }

    [Inject]
    public required ComponentTelemetryContextProvider TelemetryContextProvider { get; init; }

    [Inject]
    public required ITelemetryErrorRecorder ErrorRecorder { get; init; }

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    /// <summary>
    /// The state of the resources layout hosting this page. When present, the layout's resource pane selects the resource
    /// and displays resource commands, so the page doesn't display its own resource selector.
    /// </summary>
    [CascadingParameter]
    internal ResourcesLayoutViewModel? LayoutViewModel { get; set; }

    [Parameter]
    [SupplyParameterFromQuery(Name = "type")]
    public string? SpanTypeText { get; set; }

    [Parameter]
    [SupplyParameterFromQuery(Name = "filters")]
    public string? SerializedFilters { get; set; }

    private async ValueTask<GridItemsProviderResult<TraceSummary>> GetData(GridItemsProviderRequest<TraceSummary> request)
    {
        using var load = _liveRefresh.BeginLoad();

        TracesViewModel.ResourceKeys = LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames);
        TracesViewModel.StartIndex = request.StartIndex;
        TracesViewModel.Count = request.Count is > 0 ? request.Count.Value : DashboardUIHelpers.DefaultDataGridResultCount;
        var traces = await TracesViewModel.GetTracesAsync(request.CancellationToken);

        if (!TelemetryRepository.IsReadOnly)
        {
            if (traces.IsFull && !TelemetryRepository.HasDisplayedMaxTraceLimitMessage)
            {
                TelemetryRepository.MaxTraceLimitMessage = await DashboardUIHelpers.DisplayMaxLimitMessageAsync(
                    MessageService,
                    Loc[nameof(Dashboard.Resources.Traces.MessageExceededLimitTitle)],
                    string.Format(CultureInfo.InvariantCulture, Loc[nameof(Dashboard.Resources.Traces.MessageExceededLimitBody)], DashboardOptions.Value.TelemetryLimits.MaxTraceCount),
                    () => TelemetryRepository.MaxTraceLimitMessage = null);

                TelemetryRepository.HasDisplayedMaxTraceLimitMessage = true;
            }
            else if (!traces.IsFull && TelemetryRepository.MaxTraceLimitMessage is { } message)
            {
                // Telemetry could have been cleared from the dashboard. Automatically remove full message on data update.
                await message.CloseAsync();
            }
        }

        var virtualizedTraceCount = DashboardUIHelpers.GetVirtualizedItemCount(traces.TotalItemCount);
        _displayedItemCount = virtualizedTraceCount < traces.TotalItemCount ? virtualizedTraceCount : null;

        // Updating the total item count as a field doesn't work because it isn't updated with the grid.
        // The workaround is to explicitly update and refresh the control.
        _totalItemsCount = traces.TotalItemCount;
        _totalItemsFooter?.UpdateDisplayedCount(_totalItemsCount, _displayedItemCount);

        return GridItemsProviderResult.From(traces.Items, virtualizedTraceCount);
    }

    protected override void OnInitialized()
    {
        TelemetryContextProvider.Initialize(TelemetryContext);

        _gridColumns = [
            new GridColumn(Name: TimestampColumn, DesktopWidth: "0.8fr", MobileWidth: "0.8fr"),
            new GridColumn(Name: NameColumn, DesktopWidth: "2fr", MobileWidth: "2fr"),
            new GridColumn(Name: SpansColumn, DesktopWidth: "3fr"),
            new GridColumn(Name: DurationColumn, DesktopWidth: "0.8fr"),
            new GridColumn(Name: ActionsColumn, DesktopWidth: "0.5fr", MobileWidth: "1fr")
        ];

        _allResource = new SelectViewModel<ResourceTypeDetails> { Id = null, Name = ControlsStringsLoc[name: nameof(ControlsStrings.LabelAll)] };
        _spanTypes = SpanType.CreateKnownSpanTypes(ControlsStringsLoc);
        PageViewModel = new TracesPageViewModel { SelectedResource = _allResource, SelectedSpanType = _spanTypes[0] };

        UpdateResources();
        if (LayoutViewModel is { } layoutViewModel)
        {
            layoutViewModel.ResourcesChanged += OnLayoutResourcesChanged;
        }
        _resourcesSubscription = TelemetryRepository.OnNewResources(callback: () => InvokeAsync(workItem: async () =>
        {
            UpdateResources();
            await ResolveRouteResourceAsync();
            StateHasChanged();
        }));
    }

    /// <summary>
    /// Resolves the route's resource once its telemetry is known.
    /// </summary>
    /// <remarks>
    /// A resource's page can be opened before the resource sends telemetry. The route then resolves to "All", and,
    /// without resolving it again, the page would keep listing every resource's traces under the selected resource.
    /// </remarks>
    private async Task ResolveRouteResourceAsync()
    {
        if (ResourceName is null ||
            PageViewModel.SelectedResource != _allResource ||
            _resourceViewModels.GetResource(Logger, ResourceName, canSelectGrouping: true, _allResource) is not { } resource ||
            resource == _allResource)
        {
            return;
        }

        PageViewModel.SelectedResource = resource;
        TracesViewModel.ResourceKey = resource.Id?.GetResourceKey();
        TracesViewModel.ResourceKeys = LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames);
        UpdateSubscription();
        await _dataGrid.SafeRefreshDataAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (await this.InitializeViewModelAsync())
        {
            return;
        }

        TracesViewModel.ResourceKey = PageViewModel.SelectedResource.Id?.GetResourceKey();
        TracesViewModel.ResourceKeys = LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames);
        UpdateSubscription();
    }

    private void UpdateResources()
    {
        _resources = TelemetryRepository.GetResources(includeUninstrumentedPeers: true);
        _resourceViewModels = ResourcesSelectHelpers.CreateResources(_resources);
        _resourceViewModels.Insert(0, _allResource);

        UpdateSubscription();
    }

    private Task HandleSelectedResourceChanged()
    {
        return this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: true);
    }

    private async Task HandleSelectedSpanTypeChangedAsync()
    {
        //await ClearSelectedLogEntryAsync();
        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: true);
    }

    private void UpdateSubscription()
    {
        var selectedResourceKey = PageViewModel.SelectedResource.Id?.GetResourceKey();

        // Subscribe to updates.
        if (_tracesSubscription is null || _tracesSubscription.ResourceKey != selectedResourceKey)
        {
            _tracesSubscription?.Dispose();
            _tracesSubscription = TelemetryRepository.OnNewTraces(selectedResourceKey, SubscriptionType.Read,
                () => InvokeAsync(() => _liveRefresh.RequestRefreshAsync(RefreshTracesAsync)));
        }
    }

    private Task RefreshTracesAsync()
    {
        if (_cts.IsCancellationRequested || LayoutViewModel is { CurrentTab: not ResourceTab.Traces })
        {
            return Task.CompletedTask;
        }

        TracesViewModel.ClearData();
        return _dataGrid.SafeRefreshDataAsync();
    }

    private async Task HandleAfterFilterBindAsync()
    {
        TracesViewModel.FilterText = _filter;
        await InvokeAsync(_dataGrid.SafeRefreshDataAsync);
    }

    private string GetResourceName(OtlpResource app) => OtlpHelpers.GetResourceName(app, _resources);

    private static string GetRowClass(TraceSummary entry)
    {
        if (entry.HasError)
        {
            return "trace-row-error";
        }

        return string.Empty;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            // Focus the scroll container without showing the focus ring. The container is a large
            // content area where a visible focus indicator would be visually noisy on initial load.
            await JS.InvokeVoidAsync("focusElement", ScrollContainerId, true);
        }

    }

    private DateTime? PausedAt => PauseManager.AreTracesPaused(out var startTime) ? startTime : null;

    private void OnLayoutResourcesChanged()
    {
        if (LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames) is not { } resourceKeys ||
            TracesViewModel.ResourceKeys is { } current && current.SequenceEqual(resourceKeys))
        {
            return;
        }

        // The layout can finish loading its resource snapshot after the grid's first query.
        TracesViewModel.ResourceKeys = resourceKeys;
        TracesViewModel.ClearData();
        _ = InvokeAsync(_dataGrid.SafeRefreshDataAsync);
    }

    public void Dispose()
    {
        if (LayoutViewModel is { } layoutViewModel)
        {
            layoutViewModel.ResourcesChanged -= OnLayoutResourcesChanged;
        }
        _cts.Cancel();
        _cts.Dispose();
        _resourcesSubscription?.Dispose();
        _tracesSubscription?.Dispose();
    }

    public async Task UpdateViewModelFromQueryAsync(TracesPageViewModel viewModel)
    {
        viewModel.SelectedResource = _resourceViewModels.GetResource(Logger, ResourceName, canSelectGrouping: true, _allResource);
        TracesViewModel.ResourceKey = PageViewModel.SelectedResource.Id?.GetResourceKey();
        TracesViewModel.ResourceKeys = LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames);

        viewModel.SelectedSpanType = _spanTypes.SingleOrDefault(t => t.Id?.Name == SpanTypeText) ?? _spanTypes[0];
        TracesViewModel.SpanType = viewModel.SelectedSpanType.Id;

        if (SerializedFilters is not null)
        {
            var filters = TelemetryFilterFormatter.DeserializeFiltersFromString(SerializedFilters);

            if (filters.Count > 0)
            {
                TracesViewModel.ClearFilters();
                foreach (var filter in filters)
                {
                    TracesViewModel.AddFilter(filter);
                }
            }
        }

        await InvokeAsync(_dataGrid.SafeRefreshDataAsync);
    }

    public string GetUrlFromSerializableViewModel(TracesPageState serializable)
    {
        var filters = (serializable.Filters.Count > 0) ? TelemetryFilterFormatter.SerializeFiltersToString(serializable.Filters) : null;

        // In the resources layout, the resource list owns the selection, so a resource remembered in the session
        // doesn't replace it.
        var url = DashboardUrls.TracesUrl(
            resource: LayoutViewModel is { } layoutViewModel ? layoutViewModel.SelectedResourceName : serializable.SelectedResource,
            type: serializable.SelectedSpanType,
            filters: filters);

        return LayoutViewModel?.AddSelectionToUrl(url) ?? url;
    }

    public TracesPageState ConvertViewModelToSerializable()
    {
        return new TracesPageState
        {
            SelectedResource = PageViewModel.SelectedResource.Id is not null ? PageViewModel.SelectedResource.Name : null,
            SelectedSpanType = PageViewModel.SelectedSpanType.Id?.Name,
            Filters = TracesViewModel.Filters
        };
    }

    private async Task OpenFilterAsync(FieldTelemetryFilter? entry)
    {
        if (_contentLayout is not null)
        {
            await _contentLayout.CloseMobileToolbarAsync();
        }

        var resourceKey = PageViewModel.SelectedResource.Id?.GetResourceKey();
        await FilterHelpers.OpenFilterAsync(
            entry,
            DialogService,
            DialogService.CreateDialogCallback(this, HandleFilterDialog),
            getPropertyKeysAsync: cancellationToken => TelemetryRepository.GetTracePropertyKeysAsync(resourceKey, cancellationToken),
            knownKeys: KnownTraceFields.AllFields,
            getFieldValuesAsync: TelemetryRepository.GetTraceFieldValuesAsync,
            FilterLoc);
    }

    private async Task HandleFilterDialog(DialogResult result)
    {
        if (result.Value is FilterDialogResult filterResult && filterResult.Filter is FieldTelemetryFilter filter)
        {
            if (filterResult.Delete)
            {
                TracesViewModel.RemoveFilter(filter);
            }
            else if (filterResult.Add)
            {
                TracesViewModel.AddFilter(filter);
            }
            else if (filterResult.Enable)
            {
                filter.Enabled = true;
            }
            else if (filterResult.Disable)
            {
                filter.Enabled = false;
            }
        }

        await this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false);
    }

    private Task ClearTraces(ResourceKey? key)
    {
        DataSource.EnsureWritable();
        if (LayoutViewModel?.GetSelectionTelemetryKeys(SelectedResourceNames) is { } keys)
        {
            return Task.WhenAll(keys.Select(resourceKey => TelemetryRepositoryWriter.ClearTracesAsync(resourceKey)));
        }
        return TelemetryRepositoryWriter.ClearTracesAsync(key);
    }

    private List<MenuButtonItem> GetFilterMenuItems()
    {
        return FilterHelpers.GetFilterMenuItems(
            TracesViewModel.Filters,
            clearFilters: TracesViewModel.ClearFilters,
            openFilterAsync: OpenFilterAsync,
            afterChangeAsync: () => this.AfterViewModelChangedAsync(_contentLayout, waitToApplyMobileChange: false),
            filterLoc: FilterLoc,
            dialogsLoc: DialogsLoc);
    }

    private async Task OnGenAIClickedAsync(TraceSummary summary)
    {
        var trace = TelemetryRepository.GetTrace(summary.TraceId);
        if (trace is null)
        {
            return;
        }

        var firstSpan = trace.Spans.FirstOrDefault(s => GenAIHelpers.HasGenAIAttribute(s.Attributes));
        if (firstSpan == null)
        {
            return;
        }

        await GenAIVisualizerDialog.OpenDialogAsync(
            DialogService,
            firstSpan,
            selectedLogEntryId: null,
            TelemetryRepository,
            ErrorRecorder,
            _resources,
            () =>
            {
                var latestTrace = TelemetryRepository.GetTrace(trace.TraceId);
                if (latestTrace is null)
                {
                    return [];
                }
                return latestTrace.Spans.Where(span => GenAIHelpers.HasGenAIAttribute(span.Attributes)).ToList();
            },
            _cts.Token);
    }

    public class TracesPageViewModel
    {
        public required SelectViewModel<ResourceTypeDetails> SelectedResource { get; set; }
        public required SelectViewModel<SpanType> SelectedSpanType { get; set; }
    }

    public class TracesPageState
    {
        public string? SelectedResource { get; set; }
        public string? SelectedSpanType { get; set; }
        public required IReadOnlyCollection<FieldTelemetryFilter> Filters { get; set; }
    }

    // IComponentWithTelemetry impl
    public ComponentTelemetryContext TelemetryContext { get; } = new(ComponentType.Page, TelemetryComponentIds.Traces);
}
