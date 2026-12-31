// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Controls.Chart;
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
    internal static readonly TimeSpan s_dataFetchInterval = TimeSpan.FromSeconds(1);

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
    /// Gets or sets whether a counter or histogram shows its total.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool ShowRunningTotal { get; set; }

    /// <summary>
    /// Raised when the user switches between the total and the alternative view, so the page can keep the choice in the URL.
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
            // A chart opened while paused loads the data up to the pause itself. Get the pause before that load and before the
            // task starts, so a later pause isn't missed.
            PauseManager.AreMetricsPaused(out var initialPauseTime);
            _tickTask = Task.Run(() => UpdateDataAsync(initialPauseTime, cancellationToken));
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

    /// <param name="shownPauseTime">The time of the pause that the chart already shows the final data of.</param>
    /// <param name="cancellationToken">A token to stop updating.</param>
    private async Task UpdateDataAsync(DateTime? shownPauseTime, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(s_chartUpdateInterval, TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var lastDataFetchTimestamp = Volatile.Read(ref _lastDataFetchTimestamp);
                var isFetchDue = lastDataFetchTimestamp < 0 || TimeProvider.GetElapsedTime(lastDataFetchTimestamp) >= s_dataFetchInterval;

                // Get the pause before fetching, so metrics that are paused during the fetch are fetched again.
                PauseManager.AreMetricsPaused(out var fetchPauseTime);
                var hasFetched = false;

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

                    hasFetched = true;

                    // The tick usually only pushes new data points to the chart, which doesn't need a render.
                    // It must render when it publishes a different instrument than the markup was built from, such as
                    // an instrument that wasn't available when it was selected. Otherwise the component stays on the
                    // "unable to display" branch, because nothing else renders it.
                    var hasInstrumentIdentityChanged = !IsSameInstrument(previousInstrument, result.Instrument);
                    await InvokeAsync(() =>
                    {
                        var hasFiltersChanged = UpdateDimensionFilters();
                        if (hasInstrumentIdentityChanged || hasFiltersChanged)
                        {
                            StateHasChanged();
                        }
                    });
                }

                if (_instrument == null)
                {
                    continue;
                }

                if (PauseManager.AreMetricsPaused(out var pauseTime))
                {
                    // Show the data up to the pause once. Without this the chart stays on data from before the last fetch,
                    // while a filter that's opened later reads values up to the pause.
                    if (!hasFetched || pauseTime != fetchPauseTime || pauseTime == shownPauseTime)
                    {
                        continue;
                    }

                    shownPauseTime = pauseTime;
                }

                await UpdateInstrumentDataAsync();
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

    private Task UpdateInstrumentDataAsync()
    {
        // Keep data and the shared summary on the renderer, even when the background tick publishes an update.
        return _instrument is { } instrument
            ? InvokeAsync(() => _instrumentViewModel.UpdateDataAsync(instrument.Summary, instrument.Dimensions, instrument.HasOverflow))
            : Task.CompletedTask;
    }

    /// <param name="dimensionName">The name of the filter to get readings for. Its own selection is ignored.</param>
    /// <param name="previous">The filter's previous readings for the same instrument, duration and other filters.</param>
    /// <param name="cancellationToken">A token to cancel reading.</param>
    private async Task<MetricFilterReadings> GetFilterReadingsAsync(string dimensionName, MetricFilterReadings? previous, CancellationToken cancellationToken)
    {
        var duration = Duration;
        var time = GetMetricDataTime();

        // The chart's data can't be used because it's missing the values that aren't selected in this filter.
        var instrument = await ReadInstrumentAsync(time, excludedDimension: dimensionName, includeExemplars: false, previous?.Data, cancellationToken).ConfigureAwait(false);
        var values = instrument is not null
            ? new MetricChartBuilder(instrument.Summary, instrument.Dimensions, ChartBase.GraphPointCount, duration, ChartBase.GetGraphEnd(time, duration), time, static t => t).GetTagReadings(dimensionName)
            : Enumerable.Empty<double>().ToLookup(_ => (string?)null);
        return new MetricFilterReadings(values, instrument);
    }

    private MetricDataTime GetMetricDataTime()
    {
        var key = (ResourceKey, MeterName, InstrumentName);
        if (TelemetryRepository.IsReadOnly && _dataEndTimeKey != key)
        {
            var latestEndTime = TelemetryRepository.GetInstrumentLatestEndTime(ResourceKey, MeterName, InstrumentName);
            _dataEndTime = latestEndTime is not null ? new DateTimeOffset(latestEndTime.Value) : null;
            _dataEndTimeKey = key;
        }

        // Keep data and filter readings in the paused window when metrics are paused.
        return MetricDataTime.Get(_dataEndTime, PauseManager, TimeProvider);
    }

    private async Task ChangeTotalAsync(bool showRunningTotal)
    {
        if (_instrumentViewModel.ShowRunningTotal == showRunningTotal)
        {
            return;
        }

        // Update the chart right away rather than waiting for the URL round trip through the page.
        _instrumentViewModel.ShowRunningTotal = showRunningTotal;
        await UpdateInstrumentDataAsync();
        await OnShowRunningTotalChangedAsync(showRunningTotal);
    }

    private async Task ShowCountChangedAsync(bool showCount)
    {
        if (_instrumentViewModel.ShowCount == showCount)
        {
            return;
        }

        _instrumentViewModel.ShowCount = showCount;
        await UpdateInstrumentDataAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        _activeView = ActiveView;

        // The URL owns this choice, so a link or back navigation restores it.
        if (_instrumentViewModel.ShowRunningTotal != ShowRunningTotal)
        {
            _instrumentViewModel.ShowRunningTotal = ShowRunningTotal;
            await UpdateInstrumentDataAsync();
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
        // Stay on the renderer. A filter that's changed there while its values are updated on another thread could lose the change.
        if (await TryLoadSelectionAsync())
        {
            UpdateDimensionFilters();
            await UpdateInstrumentDataAsync();
        }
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
        var time = GetMetricDataTime();
        var instrument = await ReadInstrumentAsync(time, excludedDimension: null, includeExemplars: true, baseInstrument, cancellationToken).ConfigureAwait(false);
        if (instrument is null)
        {
            return (updateVersion, Instrument: null);
        }

        lock (_instrumentUpdateLock)
        {
            if (updateVersion != _instrumentUpdateVersion)
            {
                return (updateVersion, Instrument: null);
            }

            Volatile.Write(ref _lastDataFetchTimestamp, TimeProvider.GetTimestamp());
        }

        return (updateVersion, instrument);
    }

    /// <summary>
    /// Reads the instrument for the current parameters and filters. Only new data is read when <paramref name="baseInstrument"/>
    /// has an earlier read.
    /// </summary>
    private async Task<OtlpInstrumentData?> ReadInstrumentAsync(
        MetricDataTime time, string? excludedDimension, bool includeExemplars, OtlpInstrumentData? baseInstrument, CancellationToken cancellationToken)
    {
        var resourceKey = ResourceKey;
        var meterName = MeterName;
        var instrumentName = InstrumentName;
        var duration = Duration;
        ImmutableList<DimensionFilterViewModel> currentFilters;
        lock (_instrumentUpdateLock)
        {
            // The filters aren't reset until a newly selected instrument has loaded. Until then they're the previous
            // instrument's, and using them would leave out series that the new instrument's filters show as selected.
            currentFilters = _dimensionFiltersKey == new OtlpInstrumentKey(meterName, instrumentName) ? DimensionFilters : [];
        }
        var dimensionFilters = MetricDimensionFilters.GetRequestFilters(currentFilters, excludedDimension);

        var instrumentSummary = TelemetryRepository.GetInstrumentSummary(resourceKey, meterName, instrumentName);
        if (instrumentSummary is null)
        {
            Logger.LogDebug(
                "Unable to find instrument. ResourceKey: {ResourceKey}, MeterName: {MeterName}, InstrumentName: {InstrumentName}",
                resourceKey,
                meterName,
                instrumentName);
            return null;
        }

        var readRange = MetricReadRange.Create(ChartBase.GetGraphEnd(time, duration), time.Latest, duration);
        var cursors = baseInstrument is not null
            ? MetricInstrumentDataCache.CreateCursors(baseInstrument, readRange.HistoryDuration, readRange.DataPointInterval)
            : [];

        var refreshedInstrument = await TelemetryRepository.GetInstrumentAsync(new GetInstrumentRequest
        {
            ResourceKey = resourceKey,
            MeterName = meterName,
            InstrumentName = instrumentName,
            StartTime = readRange.StartTime,
            EndTime = readRange.EndTime,
            DataPointInterval = readRange.DataPointInterval,
            IncludeExemplars = includeExemplars && instrumentSummary.Type == OtlpInstrumentType.Histogram,
            PopulateExemplarAttributes = false,
            DimensionCursors = cursors,
            DimensionFilters = dimensionFilters
        }, cancellationToken).ConfigureAwait(false);

        // The instrument can be cleared between finding it and reading it.
        return refreshedInstrument is not null && baseInstrument is not null && cursors.Count > 0
            ? MetricInstrumentDataCache.Merge(baseInstrument, refreshedInstrument, cursors, readRange.StartTime)
            : refreshedInstrument;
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

    /// <summary>
    /// Updates the filters to the values of the current instrument. Returns whether the filters changed.
    /// </summary>
    private bool UpdateDimensionFilters()
    {
        // A selection and a tick can update filters on different threads. Hold the publishing lock throughout so the key
        // and filters describe the same instrument, and an update for a replaced instrument can't overwrite a newer one.
        lock (_instrumentUpdateLock)
        {
            if (_instrument is null)
            {
                return false;
            }

            // Compare with the instrument the filters were built from, not the previous selection. A selection can be
            // replaced before it loads, and the one that loads must still reset the old instrument's filters.
            var instrumentKey = _instrument.Summary.GetKey();
            var hasInstrumentChanged = _dimensionFiltersKey != instrumentKey;
            _dimensionFiltersKey = instrumentKey;

            // Filters can be accessed from a background task, so replace the immutable collection atomically.
            var previousFilters = DimensionFilters;
            DimensionFilters = MetricDimensionFilters.Update(previousFilters, _instrument.KnownAttributeValues, hasInstrumentChanged, Loc);
            return DimensionFilters != previousFilters;
        }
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
