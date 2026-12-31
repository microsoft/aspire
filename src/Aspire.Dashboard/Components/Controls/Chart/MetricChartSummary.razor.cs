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
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Controls.Chart;

public partial class MetricChartSummary
{
    private const string MissingValue = "\u2014";

    // Null for histograms, whose total counts observations instead of using the instrument's unit.
    private ReadableMetricValue? _primaryValue;

    [Inject]
    public required IStringLocalizer<ControlsStrings> Loc { get; init; }

    [Inject]
    public required IInstrumentUnitResolver InstrumentUnitResolver { get; init; }

    [Parameter, EditorRequired]
    public required OtlpInstrumentSummary Instrument { get; set; }

    [Parameter, EditorRequired]
    public required (double? PrimaryValue, double? SecondaryValue) Values { get; set; }

    [Parameter]
    public bool ShowRunningTotal { get; set; }

    [Parameter]
    public EventCallback<bool> TotalChanged { get; set; }

    [Parameter]
    public string? SplitTag { get; set; }

    [Parameter]
    public EventCallback<string?> SplitTagChanged { get; set; }

    [Parameter]
    public IReadOnlyList<DimensionFilterViewModel> SplitOptions { get; set; } = [];

    private string SplitButtonText => SplitTag is { } tag
        ? Loc[nameof(ControlsStrings.ChartContainerSplitWithTag), tag]
        : Loc[nameof(ControlsStrings.ChartContainerSplit)];

    private MarkupString? SplitButtonMarkup => SplitTag is { } tag
        ? new MarkupString(string.Format(CultureInfo.CurrentCulture,
            HttpUtility.HtmlEncode(Loc[nameof(ControlsStrings.ChartContainerSplitWithTag)].Value),
            $"<strong>{HttpUtility.HtmlEncode(tag)}</strong>"))
        : null;

    private IList<MenuButtonItem> GetSplitMenuItems()
    {
        List<MenuButtonItem> items =
        [
            new()
            {
                Text = Loc[nameof(ControlsStrings.ChartContainerSplitNone)],
                Class = "metric-split-menu-option",
                Role = MenuItemRole.Radio,
                Checked = SplitTag is null,
                OnClick = () => SplitTagChanged.InvokeAsync(null)
            },
            new() { IsDivider = true }
        ];
        items.AddRange(SplitOptions.Select(filter => new MenuButtonItem
        {
            Text = filter.Name,
            Class = "metric-split-menu-option",
            Count = filter.Values.Count,
            Role = MenuItemRole.Radio,
            Checked = filter.Name == SplitTag,
            RenderKey = filter.Name,
            OnClick = () => SplitTagChanged.InvokeAsync(filter.Name)
        }));
        return items;
    }

    protected override void OnParametersSet()
    {
        // A missing value is resolved as zero because its label still needs to know whether the unit can scale.
        _primaryValue = IsHistogram ? null : InstrumentUnitResolver.ResolveReadableValue(Instrument, Values.PrimaryValue ?? 0);
    }

    private bool IsHistogram => Instrument.Type == OtlpInstrumentType.Histogram;

    private bool ShowCurrentValue => !IsHistogram && !ChartDataCalculator.IsMonotonicCounter(Instrument);

    // The unit of a value that can scale is next to the number, because it changes with the value.
    private bool ShowUnitInValue => _primaryValue is { HasScale: true };

    private string FormatPrimaryValue()
    {
        if (Values.PrimaryValue is not { } value)
        {
            return MissingValue;
        }

        if (_primaryValue is not { } readable)
        {
            return FormatHelpers.FormatNumberWithOptionalDecimalPlaces(value, maxDecimalPlaces: 3, CultureInfo.CurrentCulture);
        }

        return readable.HasScale ? readable.FormatText() : readable.Number;
    }

    // Observation counts are whole numbers, so they aren't rounded and don't need a tooltip.
    private string? GetPrimaryTooltip() => !IsHistogram && Values.PrimaryValue is { } value
        ? InstrumentUnitResolver.FormatOriginalValue(Instrument, value)
        : null;

    private string GetLabelUnit() => ShowUnitInValue
        ? string.Empty
        : InstrumentUnitResolver.ResolveDisplayedUnit(Instrument, capitalize: false,
            pluralize: InstrumentUnitResolverExtensions.UsePluralUnit(Values.PrimaryValue));

    private string GetCurrentValueLabel()
    {
        var unit = GetLabelUnit();
        return string.IsNullOrWhiteSpace(unit)
            ? Loc[nameof(ControlsStrings.ChartContainerCurrentValue)]
            : Loc[nameof(ControlsStrings.ChartContainerCurrentValueWithUnit), unit];
    }

    private string GetTotalLabel()
    {
        var unit = IsHistogram
            ? Loc[InstrumentUnitResolverExtensions.UsePluralUnit(Values.PrimaryValue)
                ? nameof(ControlsStrings.ChartContainerHistogramObservations)
                : nameof(ControlsStrings.ChartContainerHistogramObservation)]
            : string.IsNullOrWhiteSpace(Instrument.Unit) ? string.Empty : GetLabelUnit();
        var isWindowTotal = Instrument.AggregationTemporality == OtlpAggregationTemporality.Delta;
        if (string.IsNullOrWhiteSpace(unit))
        {
            return Loc[isWindowTotal ? nameof(ControlsStrings.ChartContainerCounterWindowTotal) : nameof(ControlsStrings.ChartContainerCounterTotal)];
        }

        return Loc[isWindowTotal ? nameof(ControlsStrings.ChartContainerCounterWindowTotalWithUnit) : nameof(ControlsStrings.ChartContainerCounterTotalWithUnit), unit];
    }

    private string SecondaryFormat => Loc[IsHistogram ? nameof(ControlsStrings.ChartContainerHistogramP50Value) : nameof(ControlsStrings.ChartContainerCounterRateValue)];

    private MarkupString FormatSecondarySummary()
    {
        // Use the plural unit for a missing value, but keep the dash as the displayed value.
        var readable = InstrumentUnitResolver.ResolveReadableValue(Instrument, Values.SecondaryValue ?? 0);
        var numberMarkup = new MarkupString(Values.SecondaryValue is null ? MissingValue : $"<strong>{HttpUtility.HtmlEncode(readable.Number)}</strong>");
        var formattedValue = string.IsNullOrWhiteSpace(Instrument.Unit)
            ? numberMarkup
            : readable.Format.FormatWithNumberMarkup(numberMarkup);
        return new MarkupString(string.Format(CultureInfo.CurrentCulture, HttpUtility.HtmlEncode(SecondaryFormat), formattedValue.Value));
    }

    private string? GetSecondaryTooltip() => Values.SecondaryValue is { } value
        ? string.Format(CultureInfo.CurrentCulture, SecondaryFormat, InstrumentUnitResolver.FormatOriginalValue(Instrument, value))
        : null;
}
