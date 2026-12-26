// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Controls;

public partial class MetricTable : ChartBase
{
    private List<MetricViewBase> _metrics = [];
    private List<ChartExemplar> _exemplars = [];
    private string _unitColumnHeader = string.Empty;
    private IJSObjectReference? _jsModule;

    private OtlpInstrumentSummary? _instrument;
    private bool _showCount;
    private string? _displayedSplitTag;
    private bool _hasUpdated;

    protected override TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    private IEnumerable<MetricViewBase> _metricsView => Enumerable.Reverse(_metrics);

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Dialogs> DialogsLoc { get; init; }

    public bool OnlyShowValueChangesInTable { get; set; } = true;

    protected override async Task OnChartUpdatedAsync(List<ChartTrace> traces, List<DateTimeOffset> xValues, List<ChartExemplar> exemplars, string unit, string? splitTag, bool tickUpdate, DateTimeOffset inProgressDataTime, CancellationToken cancellationToken)
    {
        Debug.Assert(_jsModule != null, "The module should be initialized before chart data is sent to control.");

        var showCount = HistogramCountSelected;
        var latestCurrentMetric = _instrument?.GetKey() == InstrumentViewModel.Instrument?.GetKey() &&
            _showCount == showCount && _displayedSplitTag == splitTag && _metrics.Count > 0
            ? _metrics[^1].DateTime
            : (DateTimeOffset?)null;

        // Store local values from view model on data update.
        // This keeps the instrument and data consistent while the view model is updated.
        _instrument = InstrumentViewModel.Instrument;
        _showCount = showCount;
        _displayedSplitTag = splitTag;
        _unitColumnHeader = unit;

        var metrics = splitTag is null ? UpdateMetrics(traces, xValues, exemplars) : CreateSplitRows(traces, xValues);
        _metrics = metrics;
        _exemplars = exemplars;
        // A newly activated table can calculate before its first live tick reaches the current data window.
        // Keep showing the loading state until rows are available or a tick confirms that the window is empty.
        _hasUpdated |= tickUpdate || _metrics.Count > 0;

        // Render the updated rows before delaying their accessibility announcement.
        await InvokeAsync(StateHasChanged);

        if (metrics.Count == 0 || (latestCurrentMetric is { } latest && metrics[^1].DateTime <= latest))
        {
            return;
        }

        // Give the data grid time to render the new rows before announcing their positions to screen readers.
        await Task.Delay(500, cancellationToken);

        if (_metrics != metrics)
        {
            return;
        }

        List<int> indices = [];
        for (var i = metrics.Count - 1; i >= 0 && (latestCurrentMetric is null || metrics[i].DateTime > latestCurrentMetric); i--)
        {
            indices.Add(metrics.Count - 1 - i);
        }

        try
        {
            await _jsModule.InvokeVoidAsync("announceDataGridRows", "metric-table-container", indices);
        }
        catch (ObjectDisposedException)
        {
            // This call happens after a delay. To ensure there is no chance of a race between disposing
            // and using the module, catch and ignore disposed exceptions.
        }
    }

    private async Task OpenExemplarsDialogAsync(MetricViewBase metric)
    {
        var vm = new ExemplarsDialogViewModel
        {
            Exemplars = metric.Exemplars,
            Resources = Resources,
            Instrument = InstrumentViewModel.Instrument!
        };
        var parameters = new DialogParameters
        {
            Title = DialogsLoc[nameof(Dashboard.Resources.Dialogs.ExemplarsDialogTitle)],
            PrimaryAction = DialogsLoc[nameof(Dashboard.Resources.Dialogs.DialogCloseButtonText)],
            SecondaryAction = string.Empty,
            Width = "800px"
        };
        await DialogService.ShowDialogAsync<ExemplarsDialog>(vm, parameters);
    }

    private List<MetricViewBase> CreateSplitRows(List<ChartTrace> traces, List<DateTimeOffset> xValues)
    {
        var rows = new List<MetricViewBase>();
        var previousValues = new double?[traces.Count];

        // The leading bucket is outside the visible window. Build oldest first so each reading
        // can be compared to the previous observation of the same series, even across gaps.
        for (var i = 1; i < xValues.Count; i++)
        {
            // Reverse series order here so the newest-first grid shows ascending tag values for ties.
            for (var series = traces.Count - 1; series >= 0; series--)
            {
                var trace = traces[series];
                if (trace.Values[i] is not { } value)
                {
                    continue;
                }

                var previousValue = previousValues[series];
                var difference = value - previousValue;
                previousValues[series] = value;
                if (OnlyShowValueChangesInTable && DoubleEquals(difference, 0d))
                {
                    continue;
                }

                rows.Add(new MetricValueView
                {
                    DateTime = xValues[i],
                    TagValue = trace.Name,
                    SplitSeriesIndex = trace.SplitSeriesIndex,
                    Value = value,
                    ValueChange = difference is not null ? GetDirectionChange(difference) : null,
                    Exemplars = []
                });
            }
        }

        return rows;
    }

    private List<MetricViewBase> UpdateMetrics(List<ChartTrace> traces, List<DateTimeOffset> xValues, List<ChartExemplar> exemplars)
    {
        var newMetrics = new List<MetricViewBase>();

        for (var i = 0; i < xValues.Count; i++)
        {
            var xValue = xValues[i];
            var previousMetric = newMetrics.LastOrDefault();

            if (IsHistogramInstrument() && !_showCount)
            {
                var iTmp = i;
                var traceValuesByPercentile = traces.ToDictionary(trace => trace.Percentile!.Value, trace => trace.Values[iTmp]);
                var valueDiffs = traceValuesByPercentile.Select(kvp =>
                {
                    var (percentile, traceValue) = kvp;
                    if (traceValue is not null
                        && previousMetric is HistogramMetricView histogramMetricView
                        && histogramMetricView.Percentiles[percentile].Value is { } previousPercentileValue)
                    {
                        return traceValue.Value - previousPercentileValue;
                    }

                    return traceValue;
                }).ToList();

                if (traceValuesByPercentile.Values.All(value => value is null))
                {
                    // Incompatible bounds can leave valid exemplars without percentile values.
                    // Keep their interval visible, but still omit empty chart windows.
                    var startTime = i > 0 ? xValues[i - 1] : (DateTimeOffset?)null;
                    var endTime = i < xValues.Count - 1 ? xValue : (DateTimeOffset?)null;
                    if (!exemplars.Exists(exemplar => IsExemplarInInterval(exemplar, startTime, endTime)))
                    {
                        continue;
                    }
                }

                if (OnlyShowValueChangesInTable && valueDiffs.All(diff => DoubleEquals(diff, 0)))
                {
                    continue;
                }

                newMetrics.Add(CreateHistogramMetricView());

                MetricViewBase CreateHistogramMetricView()
                {
                    var percentiles = new SortedDictionary<int, (string Name, double? Value, ValueDirectionChange? Direction)>();
                    for (var traceIndex = 0; traceIndex < traces.Count; traceIndex++)
                    {
                        var trace = traces[traceIndex];
                        ValueDirectionChange? direction = trace.Values[i] is not null ? GetDirectionChange(valueDiffs[traceIndex]) : null;
                        percentiles.Add(trace.Percentile!.Value, (trace.Name, trace.Values[i], direction));
                    }

                    return new HistogramMetricView
                    {
                        DateTime = xValue,
                        Percentiles = percentiles,
                        Exemplars = []
                    };
                }
            }
            else
            {
                var trace = traces.Single();
                var yValue = trace.Values[i];
                var valueDiff = yValue is not null && (previousMetric as MetricValueView)?.Value is { } previousValue ? yValue - previousValue : yValue;

                if (yValue is null)
                {
                    continue;
                }

                if (OnlyShowValueChangesInTable && DoubleEquals(valueDiff, 0d))
                {
                    continue;
                }

                newMetrics.Add(CreateMetricView());

                MetricViewBase CreateMetricView()
                {
                    return new MetricValueView
                    {
                        DateTime = xValue,
                        Value = yValue,
                        ValueChange = GetDirectionChange(valueDiff),
                        Exemplars = []
                    };
                }
            }
        }

        // Associate exemplars with rows. Need to happen after rows are calculated because they could be skipped (e.g. unchanged data)
        for (var i = newMetrics.Count - 1; i >= 0; i--)
        {
            var current = newMetrics[i];
            var endTime = (i != newMetrics.Count - 1) ? current.DateTime : (DateTimeOffset?)null;
            var startTime = (i > 0) ? newMetrics[i - 1].DateTime : (DateTimeOffset?)null;

            var currentExemplars = exemplars.Where(exemplar => IsExemplarInInterval(exemplar, startTime, endTime)).ToList();
            current.Exemplars.AddRange(currentExemplars);
        }

        Debug.Assert(exemplars.Count == newMetrics.Sum(m => m.Exemplars.Count), $"Expected {exemplars.Count} exemplars but got {newMetrics.Sum(m => m.Exemplars.Count)} exemplars.");
        return newMetrics;
    }

    private static bool IsExemplarInInterval(ChartExemplar exemplar, DateTimeOffset? startTime, DateTimeOffset? endTime)
    {
        return (startTime is null || exemplar.Start >= startTime.Value) &&
            (endTime is null || exemplar.Start < endTime.Value);
    }

    private static bool DoubleEquals(double? a, double? b)
    {
        if (a is not null && b is not null)
        {
            return Math.Abs(a.Value - b.Value) < 0.00002; // arbitrarily small number
        }

        if ((a is null && b is not null) || (a is not null && b is null))
        {
            return false;
        }

        return true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["Components/Controls/Chart/MetricTable.razor.js"]}");
        }

        await base.OnAfterRenderAsync(firstRender);
    }

    // The first data is used to initialize the chart. The module needs to be ready first.
    protected override bool ReadyForData() => _jsModule != null;

    private bool IsHistogramInstrument()
    {
        return _instrument?.Type == OtlpInstrumentType.Histogram;
    }

    private bool ShowPercentiles()
    {
        return IsHistogramInstrument() && !_showCount;
    }

    private Task SettingsChangedAsync()
    {
        RequestDataRefresh();
        return InvokeAsync(StateHasChanged);
    }

    private static ValueDirectionChange GetDirectionChange(double? comparisonResult)
    {
        if (comparisonResult > 0)
        {
            return ValueDirectionChange.Up;
        }

        return comparisonResult < 0 ? ValueDirectionChange.Down : ValueDirectionChange.Constant;
    }

    protected override async ValueTask DisposeAsync(bool disposing)
    {
        await base.DisposeAsync(disposing);

        if (disposing)
        {
            await JSInteropHelpers.SafeDisposeAsync(_jsModule);
        }
    }

    public abstract record MetricViewBase
    {
        public required DateTimeOffset DateTime { get; set; }
        public int? SplitSeriesIndex { get; init; }
        public required List<ChartExemplar> Exemplars { get; set; }
    }

    public record MetricValueView : MetricViewBase
    {
        public string? TagValue { get; init; }
        public required double? Value { get; set; }
        public required ValueDirectionChange? ValueChange { get; init; }
    }

    public record HistogramMetricView : MetricViewBase
    {
        public required SortedDictionary<int, (string Name, double? Value, ValueDirectionChange? Direction)> Percentiles { get; init; }
    }

    private (Icon Icon, string Title)? GetIconAndTitleForDirection(ValueDirectionChange? directionChange)
    {
        return directionChange switch
        {
            ValueDirectionChange.Up => (new Icons.Filled.Size16.ArrowCircleUp().WithColor(Color.Success), Loc[nameof(ControlsStrings.MetricTableValueIncreased)]),
            ValueDirectionChange.Down => (new Icons.Filled.Size16.ArrowCircleDown().WithColor(Color.Warning), Loc[nameof(ControlsStrings.MetricTableValueDecreased)]),
            ValueDirectionChange.Constant => (new Icons.Filled.Size16.ArrowCircleRight().WithColor(Color.Info), Loc[nameof(ControlsStrings.MetricTableValueNoChange)]),
            _ => null
        };
    }

    private static string FormatMetricValue(double? value)
    {
        return value is null ? string.Empty : value.Value.ToString("F3", CultureInfo.CurrentCulture);
    }
}

// Keep this outside the component: Blazor's component preservation includes nested types and
// would otherwise retain Enum.GetValues(Type), which requires dynamic code under Native AOT.
/// <summary>
/// Describes how a metric value changed relative to its previous value.
/// </summary>
public enum ValueDirectionChange
{
    /// <summary>
    /// The value increased.
    /// </summary>
    Up,

    /// <summary>
    /// The value decreased.
    /// </summary>
    Down,

    /// <summary>
    /// The value did not change.
    /// </summary>
    Constant
}
