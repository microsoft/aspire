// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Web;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Controls.Chart;

public partial class MetricChartSummary
{
    [Inject]
    public required IStringLocalizer<ControlsStrings> Loc { get; init; }

    [Inject]
    public required IInstrumentUnitResolver InstrumentUnitResolver { get; init; }

    [Parameter, EditorRequired]
    public required OtlpInstrumentSummary Instrument { get; set; }

    [Parameter, EditorRequired]
    public required (double? PrimaryValue, double? SecondaryValue) Values { get; set; }

    [Parameter]
    public bool? ShowRunningTotal { get; set; }

    [Parameter]
    public EventCallback<bool> TotalChanged { get; set; }

    [Parameter]
    public RenderFragment? AdditionalActions { get; set; }

    private bool IsHistogram => Instrument.Type == OtlpInstrumentType.Histogram;

    private bool ShowCurrentValue => !IsHistogram && !ChartDataCalculator.IsMonotonicCounter(Instrument);

    private string GetCurrentValueLabel()
    {
        var unit = InstrumentUnitResolver.ResolveDisplayedUnit(Instrument, capitalize: false,
            pluralize: InstrumentUnitResolverExtensions.UsePluralUnit(Values.PrimaryValue));
        return string.IsNullOrWhiteSpace(unit)
            ? Loc[nameof(ControlsStrings.ChartContainerCurrentValue)]
            : Loc[nameof(ControlsStrings.ChartContainerCurrentValueWithUnit), unit];
    }

    private string GetTotalLabel()
    {
        var pluralize = InstrumentUnitResolverExtensions.UsePluralUnit(Values.PrimaryValue);
        var unit = IsHistogram
            ? GetHistogramObservationUnit(Instrument.Name, pluralize)
            : string.IsNullOrWhiteSpace(Instrument.Unit)
                ? string.Empty
                : InstrumentUnitResolver.ResolveDisplayedUnit(Instrument, capitalize: false, pluralize);
        var isWindowTotal = Instrument.AggregationTemporality == OtlpAggregationTemporality.Delta;
        if (string.IsNullOrWhiteSpace(unit))
        {
            return Loc[isWindowTotal ? nameof(ControlsStrings.ChartContainerCounterWindowTotal) : nameof(ControlsStrings.ChartContainerCounterTotal)];
        }

        return Loc[isWindowTotal ? nameof(ControlsStrings.ChartContainerCounterWindowTotalWithUnit) : nameof(ControlsStrings.ChartContainerCounterTotalWithUnit), unit];
    }

    // The sample unit (e.g. "s") does not identify what was counted. Recognize only exact OTel metric names.
    // https://opentelemetry.io/docs/specs/semconv/http/http-metrics/
    // https://opentelemetry.io/docs/specs/semconv/rpc/rpc-metrics/
    // https://opentelemetry.io/docs/specs/semconv/db/database-metrics/
    private string GetHistogramObservationUnit(string name, bool pluralize) => Loc[name switch
    {
        "http.server.request.duration" or "http.client.request.duration" => pluralize ? nameof(ControlsStrings.ChartContainerHistogramRequests) : nameof(ControlsStrings.ChartContainerHistogramRequest),
        "rpc.server.call.duration" or "rpc.client.call.duration" => pluralize ? nameof(ControlsStrings.ChartContainerHistogramCalls) : nameof(ControlsStrings.ChartContainerHistogramCall),
        "db.client.operation.duration" => pluralize ? nameof(ControlsStrings.ChartContainerHistogramOperations) : nameof(ControlsStrings.ChartContainerHistogramOperation),
        _ => pluralize ? nameof(ControlsStrings.ChartContainerHistogramObservations) : nameof(ControlsStrings.ChartContainerHistogramObservation)
    }];

    private MarkupString FormatSecondarySummary()
    {
        var value = Values.SecondaryValue;
        var number = HttpUtility.HtmlEncode(FormatSummaryNumber(value));
        var numberMarkup = new MarkupString(value is null ? number : $"<strong>{number}</strong>");
        // Use the plural unit for a missing value, but keep the dash as the displayed value.
        var formattedValue = string.IsNullOrWhiteSpace(Instrument.Unit)
            ? numberMarkup
            : InstrumentUnitResolver.ResolveValueFormat(Instrument, value ?? 0).FormatWithNumberMarkup(numberMarkup);
        var format = Loc[IsHistogram ? nameof(ControlsStrings.ChartContainerHistogramP50Value) : nameof(ControlsStrings.ChartContainerCounterRateValue)];
        return new MarkupString(string.Format(CultureInfo.CurrentCulture, HttpUtility.HtmlEncode(format.Value), formattedValue.Value));
    }

    private static string FormatSummaryNumber(double? value) => value is { } number
        ? FormatHelpers.FormatNumberWithOptionalDecimalPlaces(number, maxDecimalPlaces: 3, CultureInfo.CurrentCulture)
        : "\u2014";
}
