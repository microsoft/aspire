// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Dashboard.Resources;

namespace Aspire.Dashboard.Otlp.Model;

public static class OtlpUnits
{
    public static string RemoveAnnotations(string unit)
    {
        // UCUM standard says the curly braces shouldn't be nested:
        // https://ucum.org/ucum#section-Character-Set-and-Lexical-Rules
        // What should happen if they are nested isn't defined.
        // Right now the remove annotations code doesn't attempt to balance multiple start and end braces.
        StringBuilder? sb = null;

        var hasOpenBrace = false;
        var startOpenBraceIndex = 0;
        var lastWriteIndex = 0;

        for (var i = 0; i < unit.Length; i++)
        {
            var c = unit[i];
            if (c == '{')
            {
                if (!hasOpenBrace)
                {
                    hasOpenBrace = true;
                    startOpenBraceIndex = i;
                }
            }
            else if (c == '}')
            {
                if (hasOpenBrace)
                {
                    sb ??= new StringBuilder();
                    sb.Append(unit, lastWriteIndex, startOpenBraceIndex - lastWriteIndex);
                    hasOpenBrace = false;
                    lastWriteIndex = i + 1;
                }
            }
        }

        if (lastWriteIndex == 0)
        {
            return unit;
        }

        sb!.Append(unit, lastWriteIndex, unit.Length - lastWriteIndex);
        return sb.ToString();
    }

    // OTLP metrics use the c/s notation as specified at https://ucum.org/ucum.html
    // (See also https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/metrics/semantic_conventions/README.md#instrument-units)
    // OpenMetrics specification for units: https://github.com/OpenObservability/OpenMetrics/blob/main/specification/OpenMetrics.md#units-and-base-units
    // Returns the MetricUnits resource name for a known unit, or null when it should be shown as written.
    public static string? GetUnitResourceName(ReadOnlySpan<char> unit, bool pluralize)
    {
        (string? One, string? Other) names = unit switch
        {
            // Time
            "d" => (nameof(MetricUnits.UnitDaysOne), nameof(MetricUnits.UnitDaysOther)),
            "h" => (nameof(MetricUnits.UnitHoursOne), nameof(MetricUnits.UnitHoursOther)),
            "min" => (nameof(MetricUnits.UnitMinutesOne), nameof(MetricUnits.UnitMinutesOther)),
            "s" => (nameof(MetricUnits.UnitSecondsOne), nameof(MetricUnits.UnitSecondsOther)),
            "ms" => (nameof(MetricUnits.UnitMillisecondsOne), nameof(MetricUnits.UnitMillisecondsOther)),
            "us" => (nameof(MetricUnits.UnitMicrosecondsOne), nameof(MetricUnits.UnitMicrosecondsOther)),
            "ns" => (nameof(MetricUnits.UnitNanosecondsOne), nameof(MetricUnits.UnitNanosecondsOther)),

            // Bytes
            "By" or "B" => (nameof(MetricUnits.UnitBytesOne), nameof(MetricUnits.UnitBytesOther)),
            "KiBy" => (nameof(MetricUnits.UnitKibibytesOne), nameof(MetricUnits.UnitKibibytesOther)),
            "MiBy" => (nameof(MetricUnits.UnitMebibytesOne), nameof(MetricUnits.UnitMebibytesOther)),
            "GiBy" => (nameof(MetricUnits.UnitGibibytesOne), nameof(MetricUnits.UnitGibibytesOther)),
            "TiBy" => (nameof(MetricUnits.UnitTebibytesOne), nameof(MetricUnits.UnitTebibytesOther)),
            "KBy" or "KB" => (nameof(MetricUnits.UnitKilobytesOne), nameof(MetricUnits.UnitKilobytesOther)),
            "MBy" or "MB" => (nameof(MetricUnits.UnitMegabytesOne), nameof(MetricUnits.UnitMegabytesOther)),
            "GBy" or "GB" => (nameof(MetricUnits.UnitGigabytesOne), nameof(MetricUnits.UnitGigabytesOther)),
            "TBy" or "TB" => (nameof(MetricUnits.UnitTerabytesOne), nameof(MetricUnits.UnitTerabytesOther)),

            // SI
            "m" => (nameof(MetricUnits.UnitMetersOne), nameof(MetricUnits.UnitMetersOther)),
            "V" => (nameof(MetricUnits.UnitVoltsOne), nameof(MetricUnits.UnitVoltsOther)),
            "A" => (nameof(MetricUnits.UnitAmperesOne), nameof(MetricUnits.UnitAmperesOther)),
            "J" => (nameof(MetricUnits.UnitJoulesOne), nameof(MetricUnits.UnitJoulesOther)),
            "W" => (nameof(MetricUnits.UnitWattsOne), nameof(MetricUnits.UnitWattsOther)),
            "g" => (nameof(MetricUnits.UnitGramsOne), nameof(MetricUnits.UnitGramsOther)),

            // Misc
            "Cel" => (nameof(MetricUnits.UnitDegreesCelsiusOne), nameof(MetricUnits.UnitDegreesCelsiusOther)),
            "Hz" => (nameof(MetricUnits.UnitHertzOne), nameof(MetricUnits.UnitHertzOther)),
            "%" => (nameof(MetricUnits.UnitPercentOne), nameof(MetricUnits.UnitPercentOther)),
            "$" => (nameof(MetricUnits.UnitDollarsOne), nameof(MetricUnits.UnitDollarsOther)),
            _ => default,
        };

        return pluralize ? names.Other : names.One;
    }

    // Returns the MetricUnits resource name for the time unit after "per", e.g. "s" -> "PerUnitSecond",
    // or null when the unit should be shown as written.
    public static string? GetPerUnitResourceName(ReadOnlySpan<char> perUnit)
    {
        return perUnit switch
        {
            "s" => nameof(MetricUnits.PerUnitSecond),
            // UCUM "m" is a meter, not a minute. Leave it as written in the denominator.
            "min" => nameof(MetricUnits.PerUnitMinute),
            "h" => nameof(MetricUnits.PerUnitHour),
            "d" => nameof(MetricUnits.PerUnitDay),
            // Preserve the aliases older dashboards expanded alongside the UCUM time units.
            "wk" or "w" => nameof(MetricUnits.PerUnitWeek),
            "mo" => nameof(MetricUnits.PerUnitMonth),
            "a" or "y" => nameof(MetricUnits.PerUnitYear),
            _ => null,
        };
    }
}
