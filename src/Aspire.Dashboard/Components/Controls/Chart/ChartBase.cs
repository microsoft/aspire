// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;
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
    private OtlpInstrumentKey? _renderedInstrument;
    private string? _renderedInstrumentUnit;
    private OtlpInstrumentType? _renderedInstrumentType;
    private bool _renderedInstrumentIsMonotonic;
    private string? _renderedTheme;
    private bool _renderedShowCount;
    private bool _renderedShowRunningTotal;
    private string? _renderedSplitTag;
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
        _currentDataStartTime = GetCurrentDataTime(out _);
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

        var inProgressDataTime = GetCurrentDataTime(out var isTimeFrozen);

        // Keep the time axis stable for historical data and while live data is paused.
        if (!isTimeFrozen)
        {
            while (_currentDataStartTime.Add(_tickDuration) < inProgressDataTime)
            {
                _currentDataStartTime = _currentDataStartTime.Add(_tickDuration);
            }
        }

        var dimensionAttributes = InstrumentViewModel.MatchedDimensions.Select(d => d.Attributes).ToList();
        var splitTag = ActiveSplitTag;
        if (_renderedSplitTag != splitTag || _renderedInstrument != InstrumentViewModel.Instrument.GetKey())
        {
            _splitSeriesIndices.Clear();
        }
        // The instrument key only has the meter and instrument names. Switching resources can show an instrument
        // with the same key and dimensions but a different unit, type or monotonicity. Trace names come from the unit
        // and whether the instrument is a monotonic counter, and the type decides which traces are drawn. Only a full
        // initialization replaces them in the chart.
        if (_refreshRequested || _renderedInstrument is null || _renderedInstrument != InstrumentViewModel.Instrument.GetKey() ||
            _renderedInstrumentUnit != InstrumentViewModel.Instrument.Unit ||
            _renderedInstrumentType != InstrumentViewModel.Instrument.Type ||
            _renderedInstrumentIsMonotonic != InstrumentViewModel.Instrument.IsMonotonic ||
            _renderedDimensionAttributes is null || !DimensionAttributesEqual(_renderedDimensionAttributes, dimensionAttributes) ||
            _renderedTheme != InstrumentViewModel.Theme ||
            _renderedShowCount != InstrumentViewModel.ShowCount ||
            _renderedShowRunningTotal != InstrumentViewModel.ShowRunningTotal ||
            _renderedSplitTag != splitTag)
        {
            // Dimensions (or entire chart) has changed. Re-render the entire chart.
            _refreshRequested = false;
            _renderedInstrument = InstrumentViewModel.Instrument.GetKey();
            _renderedInstrumentUnit = InstrumentViewModel.Instrument.Unit;
            _renderedInstrumentType = InstrumentViewModel.Instrument.Type;
            _renderedInstrumentIsMonotonic = InstrumentViewModel.Instrument.IsMonotonic;
            _renderedDimensionAttributes = dimensionAttributes;
            _renderedTheme = InstrumentViewModel.Theme;
            _renderedShowCount = InstrumentViewModel.ShowCount;
            _renderedShowRunningTotal = InstrumentViewModel.ShowRunningTotal;
            _renderedSplitTag = splitTag;
            await UpdateChartAsync(tickUpdate: false, inProgressDataTime, splitTag).ConfigureAwait(false);
            _lastUpdateTime = TimeProvider.GetUtcNow();
            // Derived components can update Blazor-rendered state during OnAfterRenderAsync.
            await InvokeAsync(StateHasChanged);
        }
        else if (_lastUpdateTime.Add(UpdateInterval) < TimeProvider.GetUtcNow())
        {
            // Throttle how often the chart is updated.
            _lastUpdateTime = TimeProvider.GetUtcNow();
            var previousSummary = MetricSummary;
            await UpdateChartAsync(tickUpdate: true, inProgressDataTime, splitTag);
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
            _currentDataStartTime = GetCurrentDataTime(out _);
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

    private async Task UpdateChartAsync(bool tickUpdate, DateTimeOffset inProgressDataTime, string? splitTag)
    {
        var dimensions = InstrumentViewModel.MatchedDimensions;
        var instrument = InstrumentViewModel.Instrument;
        Debug.Assert(dimensions is not null && instrument is not null);

        var summaryInstrument = SummaryInstrument;
        var showCount = HistogramCountSelected;
        var unit = showCount
            ? Loc[nameof(ControlsStrings.PlotlyChartCount)]
            : InstrumentUnitResolver.ResolveSeriesName(instrument, Loc);

        var showCounterSummary = summaryInstrument is not null && ChartDataCalculator.IsMonotonicCounter(instrument);
        var showRate = showCounterSummary && !InstrumentViewModel.ShowRunningTotal;
        if (showRate)
        {
            unit = string.Format(CultureInfo.CurrentCulture, Loc[nameof(ControlsStrings.ChartContainerUnitPerSecond)], unit);
        }

        var calculator = new ChartDataCalculator(GraphPointCount, Duration);
        ChartData data;
        (double? PrimaryValue, double? SecondaryValue) summary = default;

        if (ShowHistogramSummary)
        {
            data = CalculateHistogramSummaryData(calculator, unit, showCount, out summary);
        }
        else if (instrument.Type != OtlpInstrumentType.Histogram || showCount)
        {
            data = calculator.CalculateChartValues(dimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset, unit);

            // TODO: Exemplars on non-histogram charts doesn't work well. Don't display for now.
            data.Exemplars.Clear();

            if (showCounterSummary)
            {
                var trace = data.Traces.Single();
                var (totals, rates) = calculator.CalculateCounterSeries(
                    dimensions, _currentDataStartTime, instrument.AggregationTemporality, trace.Values);
                // A cumulative total is a current value, like a level. A delta total comes from the graph, whose final point
                // extends the line to the edge but represents an unfinished bucket.
                var total = instrument.AggregationTemporality == OtlpAggregationTemporality.Delta
                    ? totals.Take(totals.Count - 1).LastOrDefault(value => value is not null)
                    : calculator.FindLatestLevel(dimensions, GetLatestLevelTime());
                summary = (total, GetLatestCompletedValue(data, rates));
                if (showRate || !ReferenceEquals(totals, trace.Values))
                {
                    ReplaceTraceValues(trace, showRate ? rates : totals);
                }
            }
            else if (summaryInstrument is not null)
            {
                summary = (calculator.FindLatestLevel(dimensions, GetLatestLevelTime()), null);
            }
        }
        else
        {
            data = calculator.CalculateHistogramValues(dimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset, unit);
        }

        if (splitTag is not null)
        {
            // Keep the aggregate summary and time axis, replacing just the displayed traces.
            data.Traces.Clear();
            data.Exemplars.Clear();
            AddSplitTraces(data.Traces, calculator, dimensions, instrument, splitTag, showRate);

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

        await OnChartUpdatedAsync(data.Traces, data.XValues, data.Exemplars, unit, splitTag, tickUpdate, inProgressDataTime, CancellationToken);
    }

    private void AddSplitTraces(List<ChartTrace> traces, ChartDataCalculator calculator, List<DimensionScope> dimensions, OtlpInstrumentSummary instrument, string tag, bool showRate)
    {
        // Known limitation: there is no limit on the number of series, and every series is sent to the browser on each
        // update. The graph is slow to draw when a tag has a very large number of values, such as 1,000. That isn't
        // addressed because tags with so many values are unlikely, and people can use the filters to reduce them to a
        // manageable set. Only dimensions that match the filters are split.
        foreach (var group in dimensions.GroupBy(dimension => Array.Find(dimension.Attributes, attribute => attribute.Key == tag).Value, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var groupDimensions = group.ToList();
            var name = group.Key switch
            {
                null => Loc[nameof(ControlsStrings.LabelValueUnset)],
                { Length: 0 } => Loc[nameof(ControlsStrings.LabelEmpty)],
                _ => group.Key
            };
            var trace = calculator.CalculateChartValues(groupDimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset, name, checkHistogramBounds: false).Traces.Single();
            if (ChartDataCalculator.IsMonotonicCounter(instrument))
            {
                var (totals, rates) = calculator.CalculateCounterSeries(groupDimensions, _currentDataStartTime, instrument.AggregationTemporality, trace.Values);
                if (showRate)
                {
                    ReplaceTraceValues(trace, rates);
                }
                else if (instrument.AggregationTemporality == OtlpAggregationTemporality.Delta)
                {
                    ReplaceTraceValues(trace, KeepObservationGaps(totals, rates));
                }
            }
            else if (instrument.Type == OtlpInstrumentType.Histogram && instrument.AggregationTemporality == OtlpAggregationTemporality.Delta)
            {
                ReplaceTraceValues(trace, KeepObservationGaps(ChartDataCalculator.AccumulateWindowTotals(trace.Values), trace.Values));
            }

            // A leading bucket is fetched for rate calculations, but isn't part of the visible window.
            if (!trace.Values.Skip(1).Any(value => value is not null))
            {
                continue;
            }

            var key = ValueTuple.Create<string?>(group.Key);
            if (!_splitSeriesIndices.TryGetValue(key, out var index))
            {
                index = _splitSeriesIndices.Count;
                _splitSeriesIndices.Add(key, index);
            }
            trace.SplitSeriesIndex = index;
            traces.Add(trace);
        }
    }

    private static List<double?> KeepObservationGaps(List<double?> totals, List<double?> observations) =>
        [.. totals.Select((total, index) => observations[index] is not null ? total : null)];

    private ChartData CalculateHistogramSummaryData(
        ChartDataCalculator calculator, string unit, bool showCount, out (double? PrimaryValue, double? SecondaryValue) summary)
    {
        Debug.Assert(InstrumentViewModel.Instrument is not null && InstrumentViewModel.MatchedDimensions is not null);
        var dimensions = InstrumentViewModel.MatchedDimensions;
        var percentiles = showCount
            ? null
            : calculator.CalculateHistogramValues(dimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset, unit);
        var counts = calculator.CalculateChartValues(dimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset,
            Loc[nameof(ControlsStrings.PlotlyChartCount)], checkHistogramBounds: percentiles is null);
        var trace = counts.Traces.Single();
        var totals = InstrumentViewModel.Instrument.AggregationTemporality == OtlpAggregationTemporality.Delta
            ? ChartDataCalculator.AccumulateWindowTotals(trace.Values)
            : trace.Values;

        var p50 = percentiles is not null
            ? GetLatestCompletedValue(percentiles, percentiles.GetSummaryTrace().Values)
            : calculator.FindLatestHistogramP50(dimensions, _currentDataStartTime);
        summary = (totals.Take(totals.Count - 1).LastOrDefault(value => value is not null), p50);
        if (showCount && !ReferenceEquals(totals, trace.Values))
        {
            ReplaceTraceValues(trace, totals);
        }

        return percentiles ?? counts;
    }

    private double? GetLatestCompletedValue(ChartData data, List<double?> values)
    {
        // The first point's bucket ends at the left edge, so its values are from before the selected range.
        return data.GetValuesThrough(values, _currentDataStartTime).Skip(1).LastOrDefault(value => value is not null);
    }

    private static void ReplaceTraceValues(ChartTrace trace, List<double?> values)
    {
        trace.Values.Clear();
        trace.Values.AddRange(values);
        trace.DiffValues.Clear();
        trace.DiffValues.AddRange(values);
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

    private DateTimeOffset GetCurrentDataTime(out bool isTimeFrozen)
    {
        if (DataEndTime is { } dataEndTime)
        {
            isTimeFrozen = true;
            return dataEndTime;
        }

        if (PauseManager.AreMetricsPaused(out var pausedAt))
        {
            isTimeFrozen = true;
            return pausedAt.Value;
        }

        isTimeFrozen = false;
        // Compensate for delay in receiving metrics from services.
        return TimeProvider.GetUtcNow().Subtract(TimeSpan.FromSeconds(1));
    }

    // The current level or cumulative total doesn't wait for an interval to finish or allow for delayed metrics, unlike the graph.
    private DateTimeOffset GetLatestLevelTime()
    {
        var dataTime = GetCurrentDataTime(out var isTimeFrozen);
        return isTimeFrozen ? dataTime : TimeProvider.GetUtcNow();
    }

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
}
