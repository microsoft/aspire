// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;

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
    // Returns the MetricUnits resource name prefix for a known unit, e.g. "ms" -> "UnitMilliseconds",
    // or null when the unit should be shown as written. Callers append "One" or "Other".
    public static string? GetUnitResourceName(ReadOnlySpan<char> unit)
    {
        return unit switch
        {
            // Time
            "d" => "UnitDays",
            "h" => "UnitHours",
            "min" => "UnitMinutes",
            "s" => "UnitSeconds",
            "ms" => "UnitMilliseconds",
            "us" => "UnitMicroseconds",
            "ns" => "UnitNanoseconds",

            // Bytes
            "By" or "B" => "UnitBytes",
            "KiBy" => "UnitKibibytes",
            "MiBy" => "UnitMebibytes",
            "GiBy" => "UnitGibibytes",
            "TiBy" => "UnitTebibytes",
            "KBy" or "KB" => "UnitKilobytes",
            "MBy" or "MB" => "UnitMegabytes",
            "GBy" or "GB" => "UnitGigabytes",
            "TBy" or "TB" => "UnitTerabytes",

            // SI
            "m" => "UnitMeters",
            "V" => "UnitVolts",
            "A" => "UnitAmperes",
            "J" => "UnitJoules",
            "W" => "UnitWatts",
            "g" => "UnitGrams",

            // Misc
            "Cel" => "UnitDegreesCelsius",
            "Hz" => "UnitHertz",
            "%" => "UnitPercent",
            "$" => "UnitDollars",
            _ => null,
        };
    }

    // Returns the MetricUnits resource name for the time unit after "per", e.g. "s" -> "PerUnitSecond",
    // or null when the unit should be shown as written.
    public static string? GetPerUnitResourceName(ReadOnlySpan<char> perUnit)
    {
        return perUnit switch
        {
            "s" => "PerUnitSecond",
            "m" => "PerUnitMinute",
            "h" => "PerUnitHour",
            "d" => "PerUnitDay",
            "w" => "PerUnitWeek",
            "mo" => "PerUnitMonth",
            "y" => "PerUnitYear",
            _ => null,
        };
    }
}
