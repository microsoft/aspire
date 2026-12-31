// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Web;
using Aspire.Dashboard.Components.Controls.Chart;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components;

public partial class PlotlyChart : ChartBase
{
    private static int s_nextChartId;

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required NavigationManager NavigationManager { get; init; }

    [Inject]
    public required DashboardDialogService DialogService { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Dialogs> DialogsLoc { get; init; }

    public string ChartDivId { get; } = $"plotly-chart-container-{Interlocked.Increment(ref s_nextChartId)}";

    [CascadingParameter]
    public required ViewportInformation ViewportInformation { get; set; }

    private DotNetObjectReference<ChartInterop>? _chartInteropReference;
    private IJSObjectReference? _jsModule;

    private PlotlyTooltip FormatExemplarTooltip(string title, double yValue, DateTimeOffset xValue)
    {
        var formattedValue = FormatHelpers.FormatNumberWithOptionalDecimalPlaces(yValue, maxDecimalPlaces: 3, CultureInfo.CurrentCulture);
        if (InstrumentViewModel?.Instrument is { } instrument && View != MetricChartView.Count)
        {
            formattedValue = InstrumentUnitResolver.ResolveValueFormat(instrument, yValue).FormatText(formattedValue);
        }

        return new PlotlyTooltip(title, [new(Loc[nameof(ControlsStrings.PlotlyChartValue)], formattedValue), FormatTooltipTime(xValue)]);
    }

    private PlotlyTooltipRow FormatTooltipTime(DateTimeOffset time) =>
        new(Loc[nameof(ControlsStrings.PlotlyChartTime)], FormatHelpers.FormatTime(TimeProvider, time));

    private static PlotlyTooltipRow FormatTooltipValue(string label, double value) =>
        new(label, FormatHelpers.FormatNumberWithOptionalDecimalPlaces(value, maxDecimalPlaces: 3, CultureInfo.CurrentCulture));

    private List<PlotlyTooltip?> CreateTooltips(ChartTrace trace, List<ChartTrace> traces, List<DateTimeOffset> xValues, string unit, string? splitTag)
    {
        var tooltips = new List<PlotlyTooltip?>(xValues.Count);
        for (var i = 0; i < xValues.Count; i++)
        {
            if (trace.Values[i] is not { } value)
            {
                tooltips.Add(null);
                continue;
            }

            var timeRow = FormatTooltipTime(xValues[i]);
            if (trace.Percentile is not null)
            {
                // Group coincident lines by their actual readings, not their rounded tooltip text.
                var rows = new List<PlotlyTooltipRow>(traces.Count + 1);
                foreach (var percentileTrace in traces)
                {
                    if (percentileTrace.Values[i] == value)
                    {
                        rows.Add(FormatTooltipValue(percentileTrace.Name, value));
                    }
                }

                rows.Add(timeRow);
                tooltips.Add(new PlotlyTooltip(Title: null, [.. rows]));
                continue;
            }

            var valueRow = FormatTooltipValue(splitTag is null ? trace.Name : unit, value);
            tooltips.Add(new PlotlyTooltip(Title: null, splitTag is not null
                ? [new PlotlyTooltipRow(splitTag, trace.Name), valueRow, timeRow]
                : [valueRow, timeRow]));
        }

        return tooltips;
    }

    private protected override async Task OnChartUpdatedAsync(ChartData data, string unit, string? splitTag, bool tickUpdate, DateTimeOffset inProgressDataTime, CancellationToken cancellationToken)
    {
        Debug.Assert(_jsModule != null, "The module should be initialized before chart data is sent to control.");

        var graphEnd = TimeProvider.ToLocalDateTimeOffset(inProgressDataTime);
        var traces = data.Traces;
        var traceDtos = traces.Select((t, i) =>
        {
            var traceXValues = GetTraceXValues(t, data.XValues, graphEnd);
            return new PlotlyTrace
            {
                // Plotly renders HTML in legend text, so encode names here. The traces themselves keep plain text
                // because the metrics table shows the same names as Blazor text.
                Name = HttpUtility.HtmlEncode(t.Name),
                SplitSeriesIndex = t.SplitSeriesIndex,
                Y = GetStackedValues(t, i > 0 ? traces[i - 1] : null),
                X = traceXValues,
                Tooltips = CreateTooltips(t, traces, traceXValues, unit, splitTag),
                TraceData = []
            };
        }).ToArray();

        var exemplarTraceDto = CalculateExemplarsTrace(data.XValues, data.Exemplars);

        if (!tickUpdate)
        {
            // The chart mostly shows numbers but some localization is needed for displaying time ticks.
            var is24Hour = BrowserTimeProvider.Is24HourFormat(TimeProvider.ResolvedTimeFormat);
            // Plotly uses d3-time-format https://d3js.org/d3-time-format
            var time = is24Hour ? "%H:%M:%S" : "%-I:%M:%S %p";
            var formatInfo = GetGregorianFormatInfo(CultureInfo.CurrentCulture);
            var userLocale = new PlotlyUserLocale
            {
                Periods = [formatInfo.AMDesignator, formatInfo.PMDesignator],
                Time = time,
                Days = [.. formatInfo.DayNames],
                ShortDays = [.. formatInfo.AbbreviatedDayNames],
                // .NET month name arrays have a 13th entry, which is empty for Gregorian calendars. Plotly expects exactly 12 names.
                Months = [.. formatInfo.MonthNames.Take(12)],
                ShortMonths = [.. formatInfo.AbbreviatedMonthNames.Take(12)],
                Decimal = NumberFormatInfo.CurrentInfo.NumberDecimalSeparator,
                Thousands = NumberFormatInfo.CurrentInfo.NumberGroupSeparator
            };

            _chartInteropReference?.Dispose();
            _chartInteropReference = DotNetObjectReference.Create(new ChartInterop(this));

            await _jsModule.InvokeVoidAsync(
                "initializeChart",
                ChartDivId,
                traceDtos,
                exemplarTraceDto,
                TimeProvider.ToLocal(inProgressDataTime),
                TimeProvider.ToLocal(inProgressDataTime - Duration).ToLocalTime(),
                userLocale,
                _chartInteropReference).ConfigureAwait(false);
        }
        else
        {
            await _jsModule.InvokeVoidAsync(
                "updateChart",
                ChartDivId,
                traceDtos,
                exemplarTraceDto,
                TimeProvider.ToLocal(inProgressDataTime),
                TimeProvider.ToLocal(inProgressDataTime - Duration)).ConfigureAwait(false);
        }
    }

    // Points are at the end of their interval, so the unfinished interval's point is past the end of the graph. Usually the
    // line leading to it is still visible. A split series has no line across a gap, so nothing shows that it has started
    // reporting until the interval finishes, which takes 24 minutes in a 12 hour graph. Show the point at the end of the graph
    // instead. It isn't moved when there is a line to it, because that would make the drop to its partial value steeper.
    //
    // A rate has no partial value. Its last point is the rate up to the end of the graph, so that's always where it's shown.
    private List<DateTimeOffset> GetTraceXValues(ChartTrace trace, List<DateTimeOffset> xValues, DateTimeOffset graphEnd) =>
        xValues[^1] > graphEnd &&
        (View == MetricChartView.Rate ? trace.Values[^1] is not null : trace.SplitSeriesIndex is not null && trace.Values is [.., null, not null])
            ? [.. xValues[..^1], graphEnd]
            : xValues;

    // Percentiles are drawn as stacked areas, so each one is sent as its distance above the percentile below it.
    // The lifted operator gives null when either value is missing, which keeps the gap in the graph.
    internal static List<double?> GetStackedValues(ChartTrace trace, ChartTrace? previousTrace) =>
        trace.Percentile is not null && previousTrace is not null
            ? [.. trace.Values.Select((value, i) => value - previousTrace.Values[i])]
            : trace.Values;

    private PlotlyTrace CalculateExemplarsTrace(List<DateTimeOffset> xValues, List<ChartExemplar> exemplars)
    {
        // In local development there is no sampling of traces. There could be a very high number.
        // Too many points on the graph will impact browser performance, and is not useful anyway as they will
        // draw on top of each other and can't be used. Fix both of these problems by enforcing a maximum limit.
        //
        // Displaying up to a maximum number of exemplars per tick will display a continuous number of ticks across the graph.
        const int MaxExemplarsPerTick = 20;

        // Group exemplars into ticks based on xValues.
        var exemplarGroups = new Dictionary<ExemplarGroupKey, List<ChartExemplar>>();
        for (var i = 0; i <= xValues.Count; i++)
        {
            var start = i > 0 ? xValues[i - 1] : (DateTimeOffset?)null;
            var end = i < xValues.Count ? xValues[i] : (DateTimeOffset?)null;
            var g = new ExemplarGroupKey(start, end);

            var groupExemplars = exemplars.Where(e => (e.Start >= g.Start || g.Start == null) && (e.Start < g.End || g.End == null)).ToList();

            // When exemplars exceeds the limit then sample the exemplars to reduce data to the limit.
            if (groupExemplars.Count > MaxExemplarsPerTick)
            {
                var step = (double)groupExemplars.Count / MaxExemplarsPerTick;

                var sampledList = new List<ChartExemplar>(MaxExemplarsPerTick);
                for (var j = 0; j < MaxExemplarsPerTick; j++)
                {
                    // Calculate the index to take from the original list
                    var index = (int)Math.Floor(j * step);
                    sampledList.Add(groupExemplars[index]);
                }

                groupExemplars = sampledList;
            }

            exemplarGroups.Add(g, groupExemplars);
        }

        var exemplarTraceDto = new PlotlyTrace
        {
            Name = HttpUtility.HtmlEncode(Loc[nameof(ControlsStrings.PlotlyChartExemplars)]),
            Y = new List<double?>(),
            X = new List<DateTimeOffset>(),
            Tooltips = [],
            TraceData = []
        };

        foreach (var exemplar in exemplarGroups.SelectMany(g => g.Value))
        {
            string title;
            if (exemplar.Span != null)
            {
                title = SpanWaterfallViewModel.GetTitle(exemplar.Span, Resources);
            }
            else if (!string.IsNullOrEmpty(exemplar.TraceId))
            {
                // Exemplar has trace information but isn't matched to a span in the system.
                title = $"{Loc[nameof(ControlsStrings.PlotlyChartTrace)]}: {OtlpHelpers.ToShortenedId(exemplar.TraceId)}";
            }
            else
            {
                // Exemplar has no span information. Use generic title.
                title = Loc[nameof(ControlsStrings.PlotlyChartExemplar)];
            }

            var tooltip = FormatExemplarTooltip(title, exemplar.Value, exemplar.Start);

            exemplarTraceDto.X.Add(TimeProvider.ToLocalDateTimeOffset(exemplar.Start));
            exemplarTraceDto.Y.Add(exemplar.Value);
            exemplarTraceDto.Tooltips.Add(tooltip);
            exemplarTraceDto.TraceData.Add(new PlotlyTraceData(exemplar.TraceId, exemplar.SpanId));
        }

        return exemplarTraceDto;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", $"/{Assets["js/app-metrics.js"]}");
        }

        await base.OnAfterRenderAsync(firstRender);
    }

    // The first data is used to initialize the chart. The module needs to be ready first.
    protected override bool ReadyForData() => _jsModule != null;

    protected override async ValueTask DisposeAsync(bool disposing)
    {
        await base.DisposeAsync(disposing);

        if (disposing)
        {
            _chartInteropReference?.Dispose();
            await JSInteropHelpers.SafeDisposeAsync(_jsModule);
        }
    }

    // Plotly formats JavaScript dates, which are always Gregorian. Some cultures default to another calendar.
    // For example, ar-SA uses Umm al-Qura, where the first month is "محرم", so take names from the culture's
    // Gregorian calendar when it has one.
    internal static DateTimeFormatInfo GetGregorianFormatInfo(CultureInfo culture)
    {
        if (culture.DateTimeFormat.Calendar is GregorianCalendar)
        {
            return culture.DateTimeFormat;
        }

        var gregorian = culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault();
        if (gregorian is null)
        {
            return culture.DateTimeFormat;
        }

        var formatInfo = (DateTimeFormatInfo)culture.DateTimeFormat.Clone();
        formatInfo.Calendar = gregorian;
        return formatInfo;
    }

    /// <summary>
    /// Handle user clicking on a trace point in the browser.
    /// </summary>
    private sealed class ChartInterop
    {
        private readonly PlotlyChart _plotlyChart;

        public ChartInterop(PlotlyChart plotlyChart)
        {
            _plotlyChart = plotlyChart;
        }

        [JSInvokable]
        public async Task ViewSpan(string traceId, string spanId)
        {
            var available = await TraceLinkHelpers.WaitForSpanToBeAvailableAsync(
                traceId,
                spanId,
                _plotlyChart.TelemetryRepository.GetSpan,
                _plotlyChart.DialogService,
                _plotlyChart.InvokeAsync,
                _plotlyChart.DialogsLoc,
                _plotlyChart.CancellationToken).ConfigureAwait(false);

            if (available)
            {
                await _plotlyChart.InvokeAsync(() =>
                {
                    _plotlyChart.NavigationManager.NavigateTo(DashboardUrls.TraceDetailUrl(traceId, spanId));
                });
            }
        }
    }

    private readonly record struct ExemplarGroupKey(DateTimeOffset? Start, DateTimeOffset? End);
}
