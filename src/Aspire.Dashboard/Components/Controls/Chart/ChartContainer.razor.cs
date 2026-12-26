// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components;

public partial class ChartContainer : ComponentBase, IAsyncDisposable
{
    private static readonly TimeSpan s_chartUpdateInterval = TimeSpan.FromSeconds(0.2);
    private static readonly TimeSpan s_dataFetchInterval = TimeSpan.FromSeconds(1);

    private readonly object _instrumentUpdateLock = new();
    private OtlpInstrumentData? _instrument;
    private readonly CancellationTokenSource _disposeCts = new();
    private Task? _tickTask;
    private IDisposable? _themeChangedSubscription;
    private bool _isDisposing;
    private readonly InstrumentViewModel _instrumentViewModel = new InstrumentViewModel();
    private (ResourceKey ResourceKey, string MeterName, string InstrumentName)? _dataEndTimeKey;
    private (ResourceKey ResourceKey, string MeterName, string InstrumentName, TimeSpan Duration)? _instrumentRequestKey;
    private DateTimeOffset? _dataEndTime;
    private long _lastDataFetchTimestamp = -1;
    private long _instrumentUpdateVersion;
    private long? _pendingSelectionVersion;
    private OtlpInstrumentKey? _dimensionFiltersKey;
    private int _disposed;
    private Pages.Metrics.MetricViewKind _activeView;

    [Parameter, EditorRequired]
    public required ResourceKey ResourceKey { get; set; }

    [Parameter, EditorRequired]
    public required string MeterName { get; set; }

    [Parameter, EditorRequired]
    public required string InstrumentName { get; set; }

    [Parameter, EditorRequired]
    public required TimeSpan Duration { get; set; }

    [Parameter, EditorRequired]
    public required Pages.Metrics.MetricViewKind ActiveView { get; set; }

    [Parameter, EditorRequired]
    public required Func<Pages.Metrics.MetricViewKind, Task> OnViewChangedAsync { get; set; }

    [Parameter, EditorRequired]
    public required List<OtlpResource> Resources { get; set; }

    [Parameter]
    public bool ShowResourceLabel { get; set; }

    /// <summary>
    /// Gets or sets the names of the resources that pinning the instrument applies to: those of the current selection.
    /// </summary>
    [Parameter, EditorRequired]
    public required IReadOnlyList<string> PinResourceNames { get; set; }

    /// <summary>
    /// Gets or sets whether a counter or histogram graph shows its total. Also controls the counter table's total.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool ShowRunningTotal { get; set; }

    /// <summary>
    /// Raised when the user switches the graph's total mode or the counter table's total, so the page can keep the choice in the URL.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<bool, Task> OnShowRunningTotalChangedAsync { get; set; }

    [Parameter]
    public string? SplitTag { get; set; }

    [Parameter]
    public EventCallback<string?> SplitTagChanged { get; set; }

    /// <summary>
    /// Gets or sets whether the graph and table offer modern summaries and mode controls.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool UseModernMetricOptions { get; set; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> Loc { get; init; }

    public ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    [Inject]
    public required ILogger<ChartContainer> Logger { get; init; }

    [Inject]
    public required ThemeManager ThemeManager { get; init; }

    [Inject]
    public required PauseManager PauseManager { get; init; }

    [Inject]
    public required DashboardActivitySource DashboardActivitySource { get; init; }

    [Inject]
    public required TimeProvider TimeProvider { get; init; }

    public ImmutableList<DimensionFilterViewModel> DimensionFilters { get; set; } = [];

    private IReadOnlyList<IconToggleOption<Pages.Metrics.MetricViewKind>> ViewOptions =>
    [
        new(Pages.Metrics.MetricViewKind.Graph, new Icons.Regular.Size24.DataArea(), Loc[nameof(ControlsStrings.ChartContainerGraphTab)]),
        new(Pages.Metrics.MetricViewKind.Table, new Icons.Regular.Size24.Table(), Loc[nameof(ControlsStrings.ChartContainerTableTab)])
    ];

    protected override async Task OnInitializedAsync()
    {
        await ThemeManager.EnsureInitializedAsync();

        if (!TelemetryRepository.IsReadOnly)
        {
            // Update the graph every 200ms. This displays the latest data and moves time forward.
            var cancellationToken = _disposeCts.Token;
            // Don't suppress the execution context because graph updates use the current culture for formatting.
            _tickTask = Task.Run(() => UpdateDataAsync(cancellationToken));
        }
        _themeChangedSubscription = ThemeManager.OnThemeChanged(async () =>
        {
            _instrumentViewModel.Theme = ThemeManager.EffectiveTheme;
            await InvokeAsync(StateHasChanged);
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isDisposing = true;

        lock (_instrumentUpdateLock)
        {
            _instrumentUpdateVersion++;
        }

        _themeChangedSubscription?.Dispose();
        _disposeCts.Cancel();

        // Wait for UpdateData to complete.
        if (_tickTask is { } t)
        {
            await t;
        }

        _disposeCts.Dispose();
    }

    private async Task UpdateDataAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(s_chartUpdateInterval, TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var lastDataFetchTimestamp = Volatile.Read(ref _lastDataFetchTimestamp);
                var isFetchDue = lastDataFetchTimestamp < 0 || TimeProvider.GetElapsedTime(lastDataFetchTimestamp) >= s_dataFetchInterval;

                // A tick's fetch would supersede a slow selection fetch and discard its result. Keep redrawing the
                // current data and fetch again once the selection has loaded.
                if (isFetchDue && TryBeginFetch(isSelection: false, out var updateVersion, out var baseInstrument))
                {
                    using var activity = DashboardActivitySource.ActivitySource.StartActivity("Update metric chart data from tick");

                    var result = await GetInstrumentAsync(updateVersion, baseInstrument, cancellationToken).ConfigureAwait(false);
                    if (!TryPublishInstrument(result, out var previousInstrument))
                    {
                        continue;
                    }

                    // The tick usually only pushes new data points to the chart, which doesn't need a render.
                    // It must render when it publishes a different instrument than the markup was built from, such as
                    // an instrument that wasn't available when it was selected. Otherwise the component stays on the
                    // "unable to display" branch, because nothing else renders it.
                    var hasInstrumentIdentityChanged = !IsSameInstrument(previousInstrument, result.Instrument);
                    var shouldUpdateDimensionFilters = result.Instrument is not null &&
                        (hasInstrumentIdentityChanged || HaveDimensionFilterValuesChanged(result.Instrument));
                    if (hasInstrumentIdentityChanged || shouldUpdateDimensionFilters)
                    {
                        await InvokeAsync(() =>
                        {
                            if (shouldUpdateDimensionFilters)
                            {
                                UpdateDimensionFilters();
                            }

                            StateHasChanged();
                        });
                    }
                }

                if (_instrument == null || PauseManager.AreMetricsPaused(out _))
                {
                    continue;
                }

                await UpdateInstrumentDataAsync(_instrument);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unexpected error in UpdateDataAsync");
        }
    }

    public async Task DimensionValuesChangedAsync(DimensionFilterViewModel dimensionViewModel)
    {
        if (!await TryLoadSelectionAsync().ConfigureAwait(false))
        {
            return;
        }

        if (_instrument is null)
        {
            return;
        }

        await UpdateInstrumentDataAsync(_instrument);
    }

    private Task UpdateInstrumentDataAsync(OtlpInstrumentData instrument)
    {
        // Keep data and the shared summary on the renderer, even when the background tick publishes an update.
        return InvokeAsync(() => _instrumentViewModel.UpdateDataAsync(instrument.Summary, instrument.Dimensions, instrument.HasOverflow));
    }

    private Task<ILookup<string?, double>> GetDimensionBadgeValuesAsync(string dimensionName, CancellationToken cancellationToken)
    {
        var endTime = GetMetricWindowEnd(ResourceKey, MeterName, InstrumentName);
        return TelemetryRepository.GetMetricDimensionValuesAsync(new GetInstrumentRequest
        {
            ResourceKey = ResourceKey,
            MeterName = MeterName,
            InstrumentName = InstrumentName,
            StartTime = endTime.Subtract(Duration),
            EndTime = endTime,
            DimensionFilters = GetActiveDimensionFilters(excludedDimension: dimensionName)
        }, dimensionName, cancellationToken);
    }

    private Dictionary<string, IReadOnlyList<string?>> GetActiveDimensionFilters(string? excludedDimension) =>
        DimensionFilters
            .Where(filter => filter.Name != excludedDimension && filter.AreAllValuesSelected is not true)
            .ToDictionary(
                filter => filter.Name,
                filter => (IReadOnlyList<string?>)filter.SelectedValues.Select(value => value.Value).ToArray());

    private DateTime GetMetricWindowEnd(ResourceKey resourceKey, string meterName, string instrumentName)
    {
        if (TelemetryRepository.IsReadOnly)
        {
            EnsureDataEndTime(resourceKey, meterName, instrumentName);
            return _dataEndTime?.UtcDateTime ?? DateTime.UtcNow;
        }

        // Keep data and filter counts in the paused window when metrics are paused.
        return PauseManager.AreMetricsPaused(out var pausedAt) ? pausedAt.Value : DateTime.UtcNow;
    }

    private async Task ChangeTotalAsync(bool showRunningTotal)
    {
        if (_instrumentViewModel.ShowRunningTotal == showRunningTotal)
        {
            return;
        }

        // Update the chart right away rather than waiting for the URL round trip through the page.
        _instrumentViewModel.ShowRunningTotal = showRunningTotal;
        if (_instrument is not null)
        {
            await UpdateInstrumentDataAsync(_instrument);
        }

        await OnShowRunningTotalChangedAsync(showRunningTotal);
    }

    private async Task ShowCountChangedAsync(bool showCount)
    {
        if (_instrumentViewModel.ShowCount == showCount)
        {
            return;
        }

        _instrumentViewModel.ShowCount = showCount;
        if (_instrument is not null)
        {
            await UpdateInstrumentDataAsync(_instrument);
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        _activeView = ActiveView;

        // The URL owns this choice, so a link or back navigation restores it.
        if (_instrumentViewModel.ShowRunningTotal != ShowRunningTotal)
        {
            _instrumentViewModel.ShowRunningTotal = ShowRunningTotal;
            if (_instrument is not null)
            {
                await UpdateInstrumentDataAsync(_instrument);
            }
        }

        var requestKey = (ResourceKey, MeterName, InstrumentName, Duration);
        if (_instrumentRequestKey != requestKey)
        {
            _instrumentRequestKey = requestKey;
            await RefreshChartAsync();
        }
    }

    private async Task RefreshChartAsync()
    {
        if (!await TryLoadSelectionAsync().ConfigureAwait(false))
        {
            return;
        }

        if (_instrument == null)
        {
            return;
        }

        UpdateDimensionFilters();

        await UpdateInstrumentDataAsync(_instrument);
    }

    private async Task<bool> TryLoadSelectionAsync()
    {
        TryBeginFetch(isSelection: true, out var updateVersion, out _);
        try
        {
            var result = await GetInstrumentAsync(updateVersion, baseInstrument: null, _disposeCts.Token).ConfigureAwait(false);
            return TryPublishInstrument(result);
        }
        finally
        {
            lock (_instrumentUpdateLock)
            {
                // A newer selection owns the pending version once it starts, so only clear our own.
                if (_pendingSelectionVersion == updateVersion)
                {
                    _pendingSelectionVersion = null;
                }
            }
        }
    }

    private bool TryBeginFetch(bool isSelection, out long updateVersion, out OtlpInstrumentData? baseInstrument)
    {
        // Check for a pending selection, stamp the version and capture the base instrument under one lock. Otherwise a
        // tick could claim a newer version than a selection that has just started, discarding the selection's result and
        // merging the previously selected instrument's series into the newly selected one.
        lock (_instrumentUpdateLock)
        {
            baseInstrument = _instrument;
            if (!isSelection && _pendingSelectionVersion is not null)
            {
                updateVersion = 0;
                return false;
            }

            updateVersion = ++_instrumentUpdateVersion;
            if (isSelection)
            {
                // Replaces any older pending selection. Its result can't be published, so ticks don't wait for it.
                _pendingSelectionVersion = updateVersion;
            }

            return true;
        }
    }

    private async Task<(long UpdateVersion, OtlpInstrumentData? Instrument)> GetInstrumentAsync(long updateVersion, OtlpInstrumentData? baseInstrument, CancellationToken cancellationToken)
    {
        var resourceKey = ResourceKey;
        var meterName = MeterName;
        var instrumentName = InstrumentName;
        var duration = Duration;
        var dimensionFilters = GetActiveDimensionFilters(excludedDimension: null);

        var instrumentSummary = TelemetryRepository.GetInstrumentSummary(resourceKey, meterName, instrumentName);
        if (instrumentSummary is null)
        {
            Logger.LogDebug(
                "Unable to find instrument. ResourceKey: {ResourceKey}, MeterName: {MeterName}, InstrumentName: {InstrumentName}",
                resourceKey,
                meterName,
                instrumentName);
            return (updateVersion, Instrument: null);
        }

        var endDate = GetMetricWindowEnd(resourceKey, meterName, instrumentName);

        var dataPointInterval = MetricDataPointInterval.Get(duration);
        var includeExemplars = instrumentSummary.Type == OtlpInstrumentType.Histogram;

        // Histogram graphs need one preceding rollup to calculate bucket count changes at the beginning of the chart.
        var historyDuration = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, dataPointInterval.Ticks));
        var startDate = endDate.Subtract(duration + historyDuration);
        var cursors = baseInstrument is not null
            ? MetricInstrumentDataCache.CreateCursors(baseInstrument, historyDuration, dataPointInterval)
            : [];

        var refreshedInstrument = await TelemetryRepository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = meterName,
            InstrumentName = instrumentName,
            StartTime = startDate,
            EndTime = endDate,
            DataPointInterval = dataPointInterval,
            IncludeExemplars = includeExemplars,
            PopulateExemplarAttributes = false,
            DimensionCursors = cursors,
            DimensionFilters = dimensionFilters
        }, cancellationToken).ConfigureAwait(false);
        Debug.Assert(refreshedInstrument is not null);

        lock (_instrumentUpdateLock)
        {
            if (updateVersion != _instrumentUpdateVersion)
            {
                return (updateVersion, Instrument: null);
            }

            Volatile.Write(ref _lastDataFetchTimestamp, TimeProvider.GetTimestamp());
        }

        var instrument = baseInstrument is not null && cursors.Count > 0
            ? MetricInstrumentDataCache.Merge(baseInstrument, refreshedInstrument, cursors, startDate)
            : refreshedInstrument;
        return (updateVersion, instrument);
    }

    private bool TryPublishInstrument((long UpdateVersion, OtlpInstrumentData? Instrument) result) =>
        TryPublishInstrument(result, out _);

    private bool TryPublishInstrument((long UpdateVersion, OtlpInstrumentData? Instrument) result, out OtlpInstrumentData? previousInstrument)
    {
        lock (_instrumentUpdateLock)
        {
            // Read the replaced instrument under the publishing lock. Reading _instrument before calling this
            // method would let a concurrent publish slip in between, and the caller would compare against the
            // wrong instrument when deciding whether to render.
            previousInstrument = _instrument;
            if (result.UpdateVersion != _instrumentUpdateVersion)
            {
                return false;
            }

            _instrument = result.Instrument;
            return true;
        }
    }

    private static bool IsSameInstrument(OtlpInstrumentData? previous, OtlpInstrumentData? current)
    {
        if (previous is null || current is null)
        {
            return previous is null && current is null;
        }

        // Compare by key rather than by reference: every fetch builds a new OtlpInstrumentData, so a reference
        // check would render the whole component on every data refresh instead of only pushing data to the chart.
        return previous.Summary.GetKey() == current.Summary.GetKey() &&
            previous.Summary.ResourceView.ResourceKey == current.Summary.ResourceView.ResourceKey;
    }

    private void EnsureDataEndTime(ResourceKey resourceKey, string meterName, string instrumentName)
    {
        var key = (resourceKey, meterName, instrumentName);
        if (_dataEndTimeKey == key)
        {
            return;
        }

        var latestEndTime = TelemetryRepository.GetInstrumentLatestEndTime(resourceKey, meterName, instrumentName);
        _dataEndTime = latestEndTime is not null ? new DateTimeOffset(latestEndTime.Value) : null;
        _dataEndTimeKey = key;
    }

    private List<DimensionFilterViewModel> CreateUpdatedFilters(bool hasInstrumentChanged)
    {
        var filters = new List<DimensionFilterViewModel>();
        if (_instrument != null)
        {
            foreach (var item in _instrument.KnownAttributeValues.OrderBy(kvp => kvp.Key))
            {
                var dimensionModel = new DimensionFilterViewModel
                {
                    Name = item.Key
                };

                dimensionModel.Values.AddRange(item.Value.Select(v =>
                {
                    var text = v switch
                    {
                        null => Loc[nameof(ControlsStrings.LabelValueUnset)],
                        { Length: 0 } => Loc[nameof(ControlsStrings.LabelEmpty)],
                        _ => v
                    };
                    return new DimensionValueViewModel
                    {
                        Text = text,
                        Value = v,
                    };
                }));

                filters.Add(dimensionModel);
            }

            foreach (var item in filters)
            {
                if (hasInstrumentChanged)
                {
                    // Select all by default.
                    item.SetSelectedValues(item.Values);
                }
                else
                {
                    var existing = DimensionFilters.SingleOrDefault(m => m.Name == item.Name);
                    if (existing != null)
                    {
                        // Select previously selected.
                        // Automatically select new incoming values if existing values are all selected.
                        var newSelectedValues = (existing.AreAllValuesSelected ?? false)
                            ? item.Values
                            : item.Values.Where(newValue => existing.SelectedValues.Any(existingValue => existingValue.Value == newValue.Value));

                        item.SetSelectedValues(newSelectedValues);
                    }
                    else
                    {
                        // New filter. Select all by default.
                        item.SetSelectedValues(item.Values);
                    }
                }
            }
        }

        return filters;
    }

    private bool UpdateDimensionFilters()
    {
        // A selection and a tick can update filters on different threads. Hold the publishing lock throughout so the key
        // and filters describe the same instrument, and an update for a replaced instrument can't overwrite a newer one.
        lock (_instrumentUpdateLock)
        {
            // Compare with the instrument the filters were built from, not the previous selection. A selection can be
            // replaced before it loads, and the one that loads must still reset the old instrument's filters.
            var instrumentKey = _instrument?.Summary.GetKey();
            var hasInstrumentChanged = _dimensionFiltersKey != instrumentKey;
            _dimensionFiltersKey = instrumentKey;

            var updatedFilters = ImmutableList.Create(CollectionsMarshal.AsSpan(CreateUpdatedFilters(hasInstrumentChanged)));
            if (HaveSameDimensionFilterContent(DimensionFilters, updatedFilters))
            {
                return false;
            }

            // Filters can be accessed from a background task, so replace the immutable collection atomically.
            DimensionFilters = updatedFilters;
            return true;
        }
    }

    private bool HaveDimensionFilterValuesChanged(OtlpInstrumentData instrument)
    {
        if (instrument.KnownAttributeValues.Count != DimensionFilters.Count)
        {
            return true;
        }

        var index = 0;
        foreach (var attribute in instrument.KnownAttributeValues.OrderBy(attribute => attribute.Key))
        {
            var filter = DimensionFilters[index++];
            if (filter.Name != attribute.Key ||
                !filter.Values.Select(value => value.Value).SequenceEqual(attribute.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HaveSameDimensionFilterContent(
        ImmutableList<DimensionFilterViewModel> currentFilters,
        ImmutableList<DimensionFilterViewModel> updatedFilters)
    {
        if (currentFilters.Count != updatedFilters.Count)
        {
            return false;
        }

        for (var filterIndex = 0; filterIndex < currentFilters.Count; filterIndex++)
        {
            var currentFilter = currentFilters[filterIndex];
            var updatedFilter = updatedFilters[filterIndex];
            if (currentFilter.Name != updatedFilter.Name || currentFilter.Values.Count != updatedFilter.Values.Count)
            {
                return false;
            }

            for (var valueIndex = 0; valueIndex < currentFilter.Values.Count; valueIndex++)
            {
                var currentValue = currentFilter.Values[valueIndex];
                var updatedValue = updatedFilter.Values[valueIndex];
                if (currentValue.Text != updatedValue.Text ||
                    currentValue.Value != updatedValue.Value ||
                    currentFilter.SelectedValues.Contains(currentValue) != updatedFilter.SelectedValues.Contains(updatedValue))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private Task ChangeViewAsync(Pages.Metrics.MetricViewKind viewKind)
    {
        if (_isDisposing || _activeView == viewKind)
        {
            return Task.CompletedTask;
        }

        _activeView = viewKind;
        return OnViewChangedAsync(viewKind);
    }
}
