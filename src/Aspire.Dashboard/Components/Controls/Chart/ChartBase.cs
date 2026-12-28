// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Controls.Chart;

public abstract class ChartBase : ComponentBase, IAsyncDisposable
{
    private const int GraphPointCount = 30;

    private readonly CancellationTokenSource _cts = new();
    protected CancellationToken CancellationToken { get; private set; }

    private TimeSpan _tickDuration;
    private DateTimeOffset _lastUpdateTime;
    private DateTimeOffset _currentDataStartTime;
    private List<KeyValuePair<string, string>[]>? _renderedDimensionAttributes;
    private RenderedChartState? _renderedState;
    private readonly Dictionary<ValueTuple<string?>, int> _splitSeriesIndices = new();
    private int?[] _renderedSplitSeries = [];
    private DateTimeOffset? _previousDataEndTime;
    private bool? _renderedHasOverflow;
    private bool _refreshRequested;

    // Full updates always run. This interval only throttles recurring tick updates.
    protected virtual TimeSpan UpdateInterval => TimeSpan.FromSeconds(0.2);
    protected bool CanSplit => SummaryInstrument is { } instrument &&
        (instrument.Type != OtlpInstrumentType.Histogram || HistogramCountSelected) &&
        DimensionFilters.Count > 0;
    protected string? ActiveSplitTag =>
        CanSplit && DimensionFilters.Any(filter => filter.Name == SplitTag) ? SplitTag : null;
    protected bool ShowHistogramSummary => SummaryInstrument is { Type: OtlpInstrumentType.Histogram };
    protected bool HistogramCountSelected => ShowHistogramSummary ? InstrumentViewModel.ShowRunningTotal : InstrumentViewModel.ShowCount;
    protected OtlpInstrumentSummary? SummaryInstrument =>
        EnableSummary && InstrumentViewModel.Instrument is { Type: OtlpInstrumentType.Gauge or OtlpInstrumentType.Sum or OtlpInstrumentType.Histogram } instrument
            ? instrument
            : null;
    protected (double? PrimaryValue, double? SecondaryValue) MetricSummary => InstrumentViewModel.MetricSummary;

    [Inject]
    public required IStringLocalizer<ControlsStrings> Loc { get; init; }

    [Inject]
    public required IInstrumentUnitResolver InstrumentUnitResolver { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    public ITelemetryRepository TelemetryRepository => DataSource.TelemetryRepository;

    [Inject]
    public required PauseManager PauseManager { get; init; }

    [Parameter, EditorRequired]
    public required InstrumentViewModel InstrumentViewModel { get; set; }

    [Parameter, EditorRequired]
    public required TimeSpan Duration { get; set; }

    [Parameter]
    public required List<OtlpResource> Resources { get; set; }

    [Parameter]
    public DateTimeOffset? DataEndTime { get; set; }

    [Parameter]
    public bool EnableSummary { get; set; }

    [Parameter]
    public EventCallback<bool> TotalChanged { get; set; }

    [Parameter]
    public string? SplitTag { get; set; }

    [Parameter]
    public EventCallback<string?> SplitTagChanged { get; set; }

    [Parameter]
    public IReadOnlyList<DimensionFilterViewModel> DimensionFilters { get; set; } = [];

    /// <summary>
    /// Gets or sets the callback reporting changes to instrument warnings.
    /// </summary>
    [Parameter]
    public EventCallback InstrumentChanged { get; set; }

    // Stores a cache of the last set of spans returned as exemplars.
    // This dictionary is replaced each time the chart is updated.
    private Dictionary<SpanKey, OtlpSpan> _currentCache = new Dictionary<SpanKey, OtlpSpan>();
    private Dictionary<SpanKey, OtlpSpan> _newCache = new Dictionary<SpanKey, OtlpSpan>();

    protected override void OnInitialized()
    {
        // Copy the token so there is no chance it is accessed on CTS after it is disposed.
        CancellationToken = _cts.Token;
        _currentDataStartTime = GetDataTime().GraphEnd;
        InstrumentViewModel.AddDataUpdateSubscription(OnInstrumentDataUpdate);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (CancellationToken.IsCancellationRequested ||
            InstrumentViewModel.Instrument is null ||
            InstrumentViewModel.MatchedDimensions is null ||
            !ReadyForData())
        {
            return;
        }

        var dataTime = GetDataTime();
        var inProgressDataTime = dataTime.GraphEnd;

        // Keep the time axis stable for historical data and while live data is paused.
        if (!dataTime.IsFrozen)
        {
            while (_currentDataStartTime.Add(_tickDuration) < inProgressDataTime)
            {
                _currentDataStartTime = _currentDataStartTime.Add(_tickDuration);
            }
        }

        var dimensionAttributes = InstrumentViewModel.MatchedDimensions.Select(d => d.Attributes).ToList();
        var splitTag = ActiveSplitTag;
        var instrument = InstrumentViewModel.Instrument;
        var state = new RenderedChartState(
            instrument.GetKey(),
            instrument.Unit,
            instrument.Type,
            instrument.IsMonotonic,
            InstrumentViewModel.Theme,
            InstrumentViewModel.ShowCount,
            InstrumentViewModel.ShowRunningTotal,
            splitTag);
        if (_renderedState?.SplitTag != state.SplitTag || _renderedState?.Instrument != state.Instrument)
        {
            _splitSeriesIndices.Clear();
        }
        if (_refreshRequested || _renderedState != state ||
            _renderedDimensionAttributes is null || !DimensionAttributesEqual(_renderedDimensionAttributes, dimensionAttributes))
        {
            // Dimensions (or entire chart) has changed. Re-render the entire chart.
            _refreshRequested = false;
            _renderedState = state;
            _renderedDimensionAttributes = dimensionAttributes;
            await UpdateChartAsync(tickUpdate: false, dataTime, splitTag).ConfigureAwait(false);
            _lastUpdateTime = TimeProvider.GetUtcNow();
            // Derived components can update Blazor-rendered state during OnAfterRenderAsync.
            await InvokeAsync(StateHasChanged);
        }
        else if (_lastUpdateTime.Add(UpdateInterval) < TimeProvider.GetUtcNow())
        {
            // Throttle how often the chart is updated.
            _lastUpdateTime = TimeProvider.GetUtcNow();
            var previousSummary = MetricSummary;
            await UpdateChartAsync(tickUpdate: true, dataTime, splitTag);
            if (previousSummary != MetricSummary)
            {
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    protected override void OnParametersSet()
    {
        _tickDuration = Duration / GraphPointCount;
        if (_previousDataEndTime != DataEndTime)
        {
            _currentDataStartTime = GetDataTime().GraphEnd;
            _previousDataEndTime = DataEndTime;
        }
    }

    // Compares attribute values, not array references. Refreshing instrument data merges it into new
    // DimensionScope instances with new attribute arrays even when the dimensions are unchanged. Comparing
    // references made every refresh look like a dimension change, so the chart was fully re-initialized
    // about every second under traffic: it flickered, lost hover state and could reset the page's scroll.
    private static bool DimensionAttributesEqual(List<KeyValuePair<string, string>[]> left, List<KeyValuePair<string, string>[]> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!MetricInstrumentDataCache.AttributesEqual(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private Task OnInstrumentDataUpdate()
    {
        return CancellationToken.IsCancellationRequested ? Task.CompletedTask : InvokeAsync(StateHasChanged);
    }

    private async Task UpdateChartAsync(bool tickUpdate, MetricDataTime dataTime, string? splitTag)
    {
        var dimensions = InstrumentViewModel.MatchedDimensions;
        var instrument = InstrumentViewModel.Instrument;
        Debug.Assert(dimensions is not null && instrument is not null);

        var summaryInstrument = SummaryInstrument;
        var showCount = HistogramCountSelected;
        var unit = showCount
            ? Loc[nameof(ControlsStrings.PlotlyChartCount)]
            : InstrumentUnitResolver.ResolveSeriesName(instrument, Loc);

        var showRate = summaryInstrument is not null && ChartDataCalculator.IsMonotonicCounter(instrument) && !InstrumentViewModel.ShowRunningTotal;
        if (showRate)
        {
            unit = string.Format(CultureInfo.CurrentCulture, Loc[nameof(ControlsStrings.ChartContainerUnitPerSecond)], unit);
        }

        var view = instrument.Type == OtlpInstrumentType.Histogram
            ? showCount ? MetricChartView.Count : MetricChartView.Percentiles
            : showRate ? MetricChartView.Rate : MetricChartView.Values;
        var builder = new MetricChartBuilder(
            instrument, dimensions, GraphPointCount, Duration, _currentDataStartTime, dataTime.Latest, TimeProvider.ToLocalDateTimeOffset);
        var (data, summary) = summaryInstrument is not null ? builder.BuildChartWithSummary(view, unit) : (builder.BuildChart(view, unit), default);

        if (splitTag is not null)
        {
            // Keep the aggregate summary and time axis, replacing just the displayed traces.
            data.Traces.Clear();
            data.Exemplars.Clear();
            foreach (var (tagValue, trace) in builder.BuildSplitTraces(splitTag, view, GetTagValueText))
            {
                trace.SplitSeriesIndex = GetSplitSeriesIndex(tagValue);
                data.Traces.Add(trace);
            }

            // Values can age out of the window without the underlying dimension set changing.
            // Plotly updates by position, so replace the chart when its series change.
            var series = data.Traces.Select(trace => trace.SplitSeriesIndex).ToArray();
            tickUpdate &= _renderedSplitSeries.AsSpan().SequenceEqual(series);
            _renderedSplitSeries = series;
        }

        if (summaryInstrument is not null)
        {
            InstrumentViewModel.MetricSummary = summary;
        }

        var instrumentChanged = InstrumentViewModel.HasIncompatibleHistogramBounds != data.HasIncompatibleHistogramBounds ||
            _renderedHasOverflow != InstrumentViewModel.HasOverflow;
        InstrumentViewModel.HasIncompatibleHistogramBounds = data.HasIncompatibleHistogramBounds;
        _renderedHasOverflow = InstrumentViewModel.HasOverflow;

        if (instrumentChanged)
        {
            await InstrumentChanged.InvokeAsync();
        }

        // Resolve exemplar spans using the telemetry repository and span cache.
        ResolveExemplarSpans(data.Exemplars);

        // Replace cache for next update.
        _currentCache = _newCache;
        _newCache = new Dictionary<SpanKey, OtlpSpan>();

        await OnChartUpdatedAsync(data.Traces, data.XValues, data.Exemplars, unit, splitTag, tickUpdate, dataTime.GraphEnd, CancellationToken);
    }

    private string GetTagValueText(string? value) => value switch
    {
        null => Loc[nameof(ControlsStrings.LabelValueUnset)],
        { Length: 0 } => Loc[nameof(ControlsStrings.LabelEmpty)],
        _ => value
    };

    // A series keeps its index, which decides its color, when other series come and go.
    private int GetSplitSeriesIndex(string? tagValue)
    {
        var key = ValueTuple.Create(tagValue);
        if (!_splitSeriesIndices.TryGetValue(key, out var index))
        {
            index = _splitSeriesIndices.Count;
            _splitSeriesIndices.Add(key, index);
        }

        return index;
    }

    private void ResolveExemplarSpans(List<ChartExemplar> exemplars)
    {
        for (var i = 0; i < exemplars.Count; i++)
        {
            var exemplar = exemplars[i];
            var key = new SpanKey(exemplar.TraceId, exemplar.SpanId);

            // Try to find span in the local cache first.
            // This is done to avoid scanning a potentially large trace collection in repository.
            if (!_currentCache.TryGetValue(key, out var span))
            {
                span = TelemetryRepository.GetSpan(exemplar.TraceId, exemplar.SpanId);
            }
            if (span != null)
            {
                _newCache[key] = span;
                // ChartExemplar properties are init-only, so replace with a new instance.
                exemplars[i] = new ChartExemplar
                {
                    TimeUnixNano = exemplar.TimeUnixNano,
                    Value = exemplar.Value,
                    TraceId = exemplar.TraceId,
                    SpanId = exemplar.SpanId,
                    Span = span
                };
            }
        }
    }

    private MetricDataTime GetDataTime() => MetricDataTime.Get(DataEndTime, PauseManager, TimeProvider);

    protected void RequestDataRefresh() => _refreshRequested = true;

    protected abstract Task OnChartUpdatedAsync(List<ChartTrace> traces, List<DateTimeOffset> xValues, List<ChartExemplar> exemplars, string unit, string? splitTag, bool tickUpdate, DateTimeOffset inProgressDataTime, CancellationToken cancellationToken);

    protected abstract bool ReadyForData();

    public ValueTask DisposeAsync() => DisposeAsync(disposing: true);

    protected virtual ValueTask DisposeAsync(bool disposing)
    {
        _cts.Cancel();
        InstrumentViewModel.RemoveDataUpdateSubscription(OnInstrumentDataUpdate);
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }

    // The values that a tick update can't change in an existing chart. Changing any of them initializes the chart again.
    //
    // The instrument key only has the meter and instrument names. Switching resources can show an instrument
    // with the same key and dimensions but a different unit, type or monotonicity. Trace names come from the unit
    // and whether the instrument is a monotonic counter, and the type decides which traces are drawn.
    private sealed record RenderedChartState(
        OtlpInstrumentKey Instrument,
        string Unit,
        OtlpInstrumentType Type,
        bool IsMonotonic,
        string? Theme,
        bool ShowCount,
        bool ShowRunningTotal,
        string? SplitTag);
}
