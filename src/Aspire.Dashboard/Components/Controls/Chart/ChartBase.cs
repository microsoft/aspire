// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Web;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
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
    private DateTimeOffset? _previousDataEndTime;
    private bool? _renderedHasOverflow;

    // Full updates always run. This interval only throttles recurring tick updates.
    protected virtual TimeSpan UpdateInterval => TimeSpan.FromSeconds(0.2);
    protected virtual bool UseRunningTotalForHistogram => false;
    protected bool ShowHistogramSummary => SummaryInstrument is { Type: OtlpInstrumentType.Histogram };
    protected OtlpInstrumentSummary? SummaryInstrument =>
        EnableSummary && InstrumentViewModel.Instrument is { Type: OtlpInstrumentType.Gauge or OtlpInstrumentType.Sum or OtlpInstrumentType.Histogram } instrument
            ? instrument
            : null;
    protected (double? PrimaryValue, double? SecondaryValue) MetricSummary { get; private set; }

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
        // The instrument key only has the meter and instrument names. Switching resources can show an instrument
        // with the same key and dimensions but a different unit, type or monotonicity. Trace names come from the unit
        // and whether the instrument is a monotonic counter, and the type decides which traces are drawn. Only a full
        // initialization replaces them in the chart.
        if (_renderedInstrument is null || _renderedInstrument != InstrumentViewModel.Instrument.GetKey() ||
            _renderedInstrumentUnit != InstrumentViewModel.Instrument.Unit ||
            _renderedInstrumentType != InstrumentViewModel.Instrument.Type ||
            _renderedInstrumentIsMonotonic != InstrumentViewModel.Instrument.IsMonotonic ||
            _renderedDimensionAttributes is null || !DimensionAttributesEqual(_renderedDimensionAttributes, dimensionAttributes) ||
            _renderedTheme != InstrumentViewModel.Theme ||
            _renderedShowCount != InstrumentViewModel.ShowCount ||
            _renderedShowRunningTotal != InstrumentViewModel.ShowRunningTotal)
        {
            // Dimensions (or entire chart) has changed. Re-render the entire chart.
            _renderedInstrument = InstrumentViewModel.Instrument.GetKey();
            _renderedInstrumentUnit = InstrumentViewModel.Instrument.Unit;
            _renderedInstrumentType = InstrumentViewModel.Instrument.Type;
            _renderedInstrumentIsMonotonic = InstrumentViewModel.Instrument.IsMonotonic;
            _renderedDimensionAttributes = dimensionAttributes;
            _renderedTheme = InstrumentViewModel.Theme;
            _renderedShowCount = InstrumentViewModel.ShowCount;
            _renderedShowRunningTotal = InstrumentViewModel.ShowRunningTotal;
            await UpdateChartAsync(tickUpdate: false, inProgressDataTime).ConfigureAwait(false);
            _lastUpdateTime = TimeProvider.GetUtcNow();
            // Derived components can update Blazor-rendered state during OnAfterRenderAsync.
            await InvokeAsync(StateHasChanged);
        }
        else if (_lastUpdateTime.Add(UpdateInterval) < TimeProvider.GetUtcNow())
        {
            // Throttle how often the chart is updated.
            _lastUpdateTime = TimeProvider.GetUtcNow();
            var previousSummary = MetricSummary;
            await UpdateChartAsync(tickUpdate: true, inProgressDataTime).ConfigureAwait(false);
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

    private string FormatTooltip(string name, double yValue, DateTimeOffset xValue)
    {
        var value = FormatHelpers.FormatNumberWithOptionalDecimalPlaces(yValue, maxDecimalPlaces: 6, CultureInfo.CurrentCulture);
        return $"<b>{HttpUtility.HtmlEncode(InstrumentViewModel.Instrument?.Name)}</b><br />{FormatTooltipField(name, value)}<br />{FormatTooltipTime(xValue)}";
    }

    protected string FormatTooltipField(string label, string value) =>
        HttpUtility.HtmlEncode(string.Format(CultureInfo.CurrentCulture, Loc[nameof(ControlsStrings.PlotlyChartTooltipFieldFormat)], label, value));

    protected string FormatTooltipTime(DateTimeOffset time) =>
        FormatTooltipField(Loc[nameof(ControlsStrings.PlotlyChartTime)], FormatHelpers.FormatTime(TimeProvider, time));

    private async Task UpdateChartAsync(bool tickUpdate, DateTimeOffset inProgressDataTime)
    {
        var dimensions = InstrumentViewModel.MatchedDimensions;
        var instrument = InstrumentViewModel.Instrument;
        Debug.Assert(dimensions is not null && instrument is not null);

        var summaryInstrument = SummaryInstrument;
        var showHistogramSummary = summaryInstrument?.Type == OtlpInstrumentType.Histogram;
        var showCount = showHistogramSummary && UseRunningTotalForHistogram
            ? InstrumentViewModel.ShowRunningTotal
            : InstrumentViewModel.ShowCount;
        var unit = showCount
            ? Loc[nameof(ControlsStrings.PlotlyChartCount)]
            : InstrumentUnitResolver.ResolveSeriesName(instrument, Loc);

        var isCounter = ChartDataCalculator.IsMonotonicCounter(instrument);
        var showCounterSummary = isCounter && summaryInstrument is not null;
        var showChange = isCounter && !InstrumentViewModel.ShowRunningTotal;
        if (showChange)
        {
            unit = string.Format(CultureInfo.CurrentCulture, Loc[showCounterSummary
                ? nameof(ControlsStrings.ChartContainerUnitPerSecond)
                : nameof(ControlsStrings.ChartContainerUnitPerInterval)], unit);
        }

        var calculator = new ChartDataCalculator(GraphPointCount, Duration);
        ChartData data;
        MetricSummary = default;

        if (showHistogramSummary)
        {
            data = CalculateHistogramSummaryData(calculator, unit, showCount);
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
                // The final point extends the line to the edge of the graph but represents an unfinished bucket.
                MetricSummary = (totals.Take(totals.Count - 1).LastOrDefault(value => value is not null), GetLatestCompletedValue(data, rates));
                if (showChange || !ReferenceEquals(totals, trace.Values))
                {
                    ReplaceTraceValues(trace, showChange ? rates : totals);
                }
            }
            else if (summaryInstrument is not null)
            {
                MetricSummary = (GetLatestCompletedValue(data, data.GetSummaryTrace().Values), null);
            }

            if (showChange && !showCounterSummary)
            {
                // A counter reports a running total. Convert it to the increase in each interval, using the same
                // calculation as the counter's card.
                var trace = data.Traces.Single();
                var increases = calculator.CalculateCounterIncreaseValues(dimensions, _currentDataStartTime, instrument.AggregationTemporality);
                ReplaceTraceValues(trace, increases);
            }
        }
        else
        {
            data = calculator.CalculateHistogramValues(dimensions, _currentDataStartTime, TimeProvider.ToLocalDateTimeOffset, unit);
        }

        var instrumentChanged = InstrumentViewModel.HasIncompatibleHistogramBounds != data.HasIncompatibleHistogramBounds ||
            _renderedHasOverflow != InstrumentViewModel.HasOverflow;
        InstrumentViewModel.HasIncompatibleHistogramBounds = data.HasIncompatibleHistogramBounds;
        _renderedHasOverflow = InstrumentViewModel.HasOverflow;

        if (instrumentChanged)
        {
            await InstrumentChanged.InvokeAsync();
        }

        // Add tooltips to traces. The calculator produces values and diff values
        // but omits tooltips to keep it free of UI/localization concerns.
        // Tooltips are added before encoding trace names because FormatTooltip
        // encodes the name parameter internally.
        foreach (var trace in data.Traces)
        {
            for (var i = 0; i < data.XValues.Count; i++)
            {
                if (trace.Percentile is not null)
                {
                    // Histogram: show tooltip only when diff is positive.
                    if (trace.DiffValues[i] > 0)
                    {
                        trace.Tooltips.Add(FormatTooltip(trace.Name, trace.Values[i].GetValueOrDefault(), data.XValues[i]));
                    }
                    else
                    {
                        trace.Tooltips.Add(null);
                    }
                }
                else
                {
                    // Non-histogram: show tooltip when value exists.
                    if (trace.Values[i] is not null)
                    {
                        trace.Tooltips.Add(FormatTooltip(trace.Name, trace.Values[i]!.Value, data.XValues[i]));
                    }
                    else
                    {
                        trace.Tooltips.Add(null);
                    }
                }
            }
        }

        // Resolve exemplar spans using the telemetry repository and span cache.
        ResolveExemplarSpans(data.Exemplars);

        // Replace cache for next update.
        _currentCache = _newCache;
        _newCache = new Dictionary<SpanKey, OtlpSpan>();

        await OnChartUpdatedAsync(data.Traces, data.XValues, data.Exemplars, tickUpdate, inProgressDataTime, CancellationToken);
    }

    private ChartData CalculateHistogramSummaryData(ChartDataCalculator calculator, string unit, bool showCount)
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
        MetricSummary = (totals.Take(totals.Count - 1).LastOrDefault(value => value is not null), p50);
        if (showCount && UseRunningTotalForHistogram && !ReferenceEquals(totals, trace.Values))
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

    protected abstract Task OnChartUpdatedAsync(List<ChartTrace> traces, List<DateTimeOffset> xValues, List<ChartExemplar> exemplars, bool tickUpdate, DateTimeOffset inProgressDataTime, CancellationToken cancellationToken);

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
