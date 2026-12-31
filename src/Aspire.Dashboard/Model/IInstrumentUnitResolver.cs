// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Web;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

public interface IInstrumentUnitResolver
{
    string ResolveDisplayedUnit(OtlpInstrumentSummary instrument, bool capitalize, bool pluralize);

    MetricValueFormat ResolveValueFormat(OtlpInstrumentSummary instrument, double value);

    /// <summary>
    /// Gets a value that's rounded and in the unit that makes it easiest to read, for example 133,472.303 bytes is 133.5 KB.
    /// </summary>
    ReadableMetricValue ResolveReadableValue(OtlpInstrumentSummary instrument, double value);
}

/// <param name="Number">The formatted number, without its unit.</param>
/// <param name="Format">Adds the unit to the number.</param>
/// <param name="HasScale">
/// Whether the unit has larger or smaller units. The unit can change with the value, so show it next to the number.
/// </param>
public readonly record struct ReadableMetricValue(string Number, MetricValueFormat Format, bool HasScale)
{
    public string FormatText() => Format.FormatText(Number);
}

public readonly record struct MetricValueFormat(string Format, string Unit, string? Denominator)
{
    public static MetricValueFormat ForUnit(string unit) => new(unit.Length == 0 ? "{0}" : "{0} {1}", unit, null);

    public string FormatText(string value) => string.Format(CultureInfo.CurrentCulture, Format, value, Unit, Denominator);

    internal MarkupString FormatWithNumberMarkup(MarkupString number)
    {
        return new MarkupString(string.Format(
            CultureInfo.CurrentCulture,
            HttpUtility.HtmlEncode(Format),
            number.Value,
            HttpUtility.HtmlEncode(Unit),
            HttpUtility.HtmlEncode(Denominator)));
    }
}

internal static class InstrumentUnitResolverExtensions
{
    public static bool UsePluralUnit(double? value) => value != 1;

    /// <summary>
    /// Formats a value in the unit it was reported in, for the tooltip of a value from <see cref="IInstrumentUnitResolver.ResolveReadableValue"/>.
    /// </summary>
    public static string FormatOriginalValue(this IInstrumentUnitResolver resolver, OtlpInstrumentSummary instrument, double value)
    {
        // Three decimal places would show a smaller value, such as 0.0004 or 0.0005 seconds, as 0 or 0.001.
        var number = Math.Abs(value) < 0.001
            ? FormatHelpers.FormatNumberWithSignificantDigits(value, MetricUnitScale.SignificantDigits, CultureInfo.CurrentCulture)
            : FormatHelpers.FormatNumberWithOptionalDecimalPlaces(value, maxDecimalPlaces: 3, CultureInfo.CurrentCulture);
        return string.IsNullOrWhiteSpace(instrument.Unit)
            ? number
            : resolver.ResolveValueFormat(instrument, value).FormatText(number);
    }

    /// <summary>
    /// Gets the name of a chart series, which is shown in chart legends and table headers.
    /// </summary>
    /// <remarks>
    /// Dimensionless units such as "1" have no display text. The series still needs a name, so use the
    /// localized "Value" instead of leaving it to the chart, which would show English text.
    /// </remarks>
    public static string ResolveSeriesName(this IInstrumentUnitResolver resolver, OtlpInstrumentSummary instrument, IStringLocalizer<ControlsStrings> loc)
    {
        var unit = resolver.ResolveDisplayedUnit(instrument, capitalize: true, pluralize: true);
        return string.IsNullOrWhiteSpace(unit) ? loc[nameof(ControlsStrings.PlotlyChartValue)] : unit;
    }
}
