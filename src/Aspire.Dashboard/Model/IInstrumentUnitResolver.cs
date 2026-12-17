// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

public interface IInstrumentUnitResolver
{
    string ResolveDisplayedUnit(OtlpInstrumentSummary instrument, bool capitalize, bool pluralize);
}

internal static class InstrumentUnitResolverExtensions
{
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
