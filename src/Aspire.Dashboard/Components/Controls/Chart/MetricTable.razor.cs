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
    private DateTimeOffset? _latestRateEnd;
    private bool _hasUpdated;

    protected override TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    // Known limitation: the grid copies all of the rows each time it loads a page of them, not only the rows it shows.
    //
    // This isn't addressed because the copy is cheap compared with rendering a page. It copies references, and there is at
    // most one row for each point and tag value, so 100 tag values is about 3,000 references. The dashboard's other
    // in-memory grids load pages the same way, and avoiding the copy would need a separate items provider for this table.
    private IEnumerable<MetricViewBase> _metricsView => Enumerable.Reverse(_metrics);

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Dialogs> DialogsLoc { get; init; }

    public bool OnlyShowValueChangesInTable { get; set; } = true;

    private protected override async Task OnChartUpdatedAsync(ChartData data, string unit, string? splitTag, bool tickUpdate, DateTimeOffset inProgressDataTime, CancellationToken cancellationToken)
    {
        Debug.Assert(_jsModule != null, "The module should be initialized before chart data is sent to control.");

        var showCount = View == MetricChartView.Count;
        var previousMetrics = _instrument?.GetKey() == InstrumentViewModel.Instrument?.GetKey() &&
            _showCount == showCount && _displayedSplitTag == splitTag
            ? _metrics
            : [];

        // Store local values from view model on data update.
        // This keeps the instrument and data consistent while the view model is updated.
        _instrument = InstrumentViewModel.Instrument;
        _showCount = showCount;
        _displayedSplitTag = splitTag;
        _unitColumnHeader = unit;
        _latestRateEnd = View == MetricChartView.Rate ? inProgressDataTime : null;

        var metrics = ShowPercentiles()
            ? MetricTableRows.CreatePercentileRows(data.Traces, data.XValues, data.Exemplars, OnlyShowValueChangesInTable)
            : MetricTableRows.CreateValueRows(data.Traces, data.XValues, isSplit: splitTag is not null, OnlyShowValueChangesInTable);
        _metrics = metrics;
        _exemplars = data.Exemplars;
        // A newly activated table can calculate before its first live tick reaches the current data window.
        // Keep showing the loading state until rows are available or a tick confirms that the window is empty.
        // Imported and paused data has no ticks, and its window doesn't move, so the first calculation confirms it.
        _hasUpdated |= tickUpdate || _metrics.Count > 0 || DataEndTime is not null || PauseManager.AreMetricsPaused(out _);

        // Render the updated rows before delaying their accessibility announcement.
        await InvokeAsync(StateHasChanged);

        var indices = GetNewRowIndices(previousMetrics, metrics);
        if (indices.Count == 0)
        {
            return;
        }

        // Give the data grid time to render the new rows before announcing their positions to screen readers.
        await Task.Delay(500, cancellationToken);

        if (_metrics != metrics)
        {
            return;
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

    // A row's time is the end of its interval, which is in the future for the unfinished one. Its rate is only up to the end
    // of the graph, so show that time, like the graph does. Other values are partial until the interval finishes, so they
    // keep its end. The row's own time doesn't change because it identifies the row, and the graph's end moves constantly.
    private DateTimeOffset GetDisplayTime(MetricViewBase metric) =>
        _latestRateEnd is { } rateEnd && metric.DateTime > rateEnd ? rateEnd : metric.DateTime;

    /// <summary>
    /// Gets the positions in the grid, which shows the newest row first, of the rows added since the previous update.
    /// </summary>
    private static List<int> GetNewRowIndices(List<MetricViewBase> previousMetrics, List<MetricViewBase> metrics)
    {
        // Series can export at different times, so one can get a row at a time that another already has one for. Earlier
        // times are ignored because their rows can appear when the value that they're compared with leaves the window.
        var latestTime = previousMetrics.Count > 0 ? previousMetrics[^1].DateTime : DateTimeOffset.MinValue;
        var latestSeries = previousMetrics.Where(metric => metric.DateTime == latestTime).Select(metric => metric.SplitSeriesIndex).ToHashSet();

        return
        [
            .. Enumerable.Reverse(metrics)
                .Index()
                .Where(row => row.Item.DateTime > latestTime || (row.Item.DateTime == latestTime && !latestSeries.Contains(row.Item.SplitSeriesIndex)))
                .Select(row => row.Index)
        ];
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

    protected override async ValueTask DisposeAsync(bool disposing)
    {
        await base.DisposeAsync(disposing);

        if (disposing)
        {
            await JSInteropHelpers.SafeDisposeAsync(_jsModule);
        }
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

    private string FormatMetricValue(MetricValueView metric)
    {
        if (_latestRateEnd is not null)
        {
            return FormatHelpers.FormatNumberWithOptionalDecimalPlaces(metric.Value, maxDecimalPlaces: 3, CultureInfo.CurrentCulture);
        }

        return metric.Value.ToString(metric.ValueChange is null ? "F3" : null, CultureInfo.CurrentCulture);
    }
}
