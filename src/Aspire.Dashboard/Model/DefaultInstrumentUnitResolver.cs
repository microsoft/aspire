// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Humanizer;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

public sealed class DefaultInstrumentUnitResolver(IStringLocalizer<ControlsStrings> loc, IStringLocalizer<MetricUnits> unitsLoc) : IInstrumentUnitResolver
{
    public string ResolveDisplayedUnit(OtlpInstrumentSummary instrument, bool capitalize, bool pluralize)
    {
        if (instrument.Unit is { Length: > 0 } rawUnit)
        {
            // A standalone annotation like "{match_attempts}" is a count label, unlike "mV{peak}".
            var isCountLabel = rawUnit.Length >= 2 && rawUnit[0] == '{' && rawUnit[^1] == '}' &&
                rawUnit.AsSpan(1, rawUnit.Length - 2).IndexOfAny('{', '}') < 0;
            string unit;
            bool isWord;
            if (isCountLabel)
            {
                // Count labels are text from the app's telemetry, so they're shown as written, in English
                // grammar: Humanizer only inflects English. For example, "{match_attempt}" -> "match attempts".
                unit = rawUnit[1..^1].Replace('_', ' ').ToLowerInvariant();
                if (pluralize)
                {
                    unit = unit.Pluralize();
                }
                isWord = true;
            }
            else
            {
                (unit, isWord) = ResolveUnit(OtlpUnits.RemoveAnnotations(rawUnit), pluralize);
            }

            // Only capitalize words, not symbols like "mV".
            if (capitalize && unit.Length > 0 && isWord)
            {
                unit = (isCountLabel ? char.ToUpperInvariant(unit[0]) : char.ToUpper(unit[0], CultureInfo.CurrentCulture)) + unit[1..];
            }

            return unit;
        }

        // Hard code for instrument names that don't have units
        // but have a descriptive name that lets us infer the unit.
        if (instrument.Name.EndsWith(".count", StringComparison.Ordinal))
        {
            return FormatLocalizedUnit(loc[nameof(ControlsStrings.PlotlyChartCount)], capitalize);
        }
        else if (instrument.Name.EndsWith(".length", StringComparison.Ordinal))
        {
            return FormatLocalizedUnit(loc[nameof(ControlsStrings.PlotlyChartLength)], capitalize);
        }
        else
        {
            return FormatLocalizedUnit(loc[nameof(ControlsStrings.PlotlyChartValue)], capitalize);
        }

        static string FormatLocalizedUnit(string value, bool capitalize) =>
            capitalize ? value : value.ToLower(CultureInfo.CurrentCulture);
    }

    // Expands UCUM units to localized words, e.g. "ms" -> "milliseconds" and "By/s" -> "bytes per second".
    // Unknown units such as "mV" are kept as written. Dimensionless "1" has no text.
    // OpenTelemetry's unit conversion rules:
    // https://github.com/open-telemetry/opentelemetry-specification/blob/b2f923fb1650dde1f061507908b834035506a796/specification/compatibility/prometheus_and_openmetrics.md#L237-L240
    private (string Unit, bool IsWord) ResolveUnit(string unit, bool pluralize)
    {
        if (unit == "1")
        {
            return (string.Empty, false);
        }

        var slashIndex = unit.IndexOf('/');
        if (slashIndex >= 0 && slashIndex < unit.Length - 1)
        {
            // A rate such as "bytes per second" is never inflected by its value.
            var numerator = unit.AsSpan(0, slashIndex);
            var perName = OtlpUnits.GetPerUnitResourceName(unit.AsSpan(slashIndex + 1));
            var perText = perName is not null ? unitsLoc[perName].Value : unit[(slashIndex + 1)..];
            if (numerator is "1" or "")
            {
                return (string.Format(CultureInfo.CurrentCulture, unitsLoc[nameof(MetricUnits.UnitDimensionlessRateFormat)], perText), true);
            }

            var numeratorName = OtlpUnits.GetUnitResourceName(numerator);
            var numeratorText = numeratorName is not null ? unitsLoc[numeratorName + "Other"].Value : numerator.ToString();
            return (string.Format(CultureInfo.CurrentCulture, unitsLoc[nameof(MetricUnits.UnitRateFormat)], numeratorText, perText), numeratorName is not null);
        }

        var name = OtlpUnits.GetUnitResourceName(unit);
        return name is not null
            ? (unitsLoc[name + (pluralize ? "Other" : "One")], true)
            : (unit, false);
    }
}
