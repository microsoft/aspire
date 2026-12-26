// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Web;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

public interface IInstrumentUnitResolver
{
    string ResolveDisplayedUnit(OtlpInstrumentSummary instrument, bool capitalize, bool pluralize);

    MetricValueFormat ResolveValueFormat(OtlpInstrumentSummary instrument, double value);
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
