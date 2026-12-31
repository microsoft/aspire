// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Frozen;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;

namespace Aspire.Dashboard.Otlp.Model;

/// <summary>
/// Picks the unit that makes a metric value easiest to read, for example 0.0005 seconds is 500 microseconds.
/// </summary>
internal static class MetricUnitScale
{
    public const int SignificantDigits = 4;

    private static readonly FrozenDictionary<string, (ScaleUnit[] Family, int Index)> s_units = CreateUnits();

    /// <summary>
    /// Converts a value to the largest unit where it's at least 1, and rounds it for display.
    /// </summary>
    /// <param name="unit">A UCUM unit without annotations, such as "By" or "ms".</param>
    /// <param name="value">The value in <paramref name="unit"/>.</param>
    public static ScaledMetricValue Scale(string unit, double value)
    {
        var hasScale = s_units.TryGetValue(unit, out var match);
        // Zero is the same in every unit, and gauges can report infinity.
        if (!hasScale || value == 0 || !double.IsFinite(value))
        {
            return new ScaledMetricValue(FormatHelpers.RoundToSignificantDigits(value, SignificantDigits), Unit: null, hasScale);
        }

        var (family, unitIndex) = match;
        for (var i = family.Length - 1; ; i--)
        {
            // Compare the rounded value, so that 999,960 bytes is 1 MB instead of 1,000 KB.
            var scaledValue = FormatHelpers.RoundToSignificantDigits(value * (family[unitIndex].Factor / family[i].Factor), SignificantDigits);
            // Very small values use the smallest unit.
            if (Math.Abs(scaledValue) >= 1 || i == 0)
            {
                return new ScaledMetricValue(scaledValue, i == unitIndex ? null : family[i], HasScale: true);
            }
        }
    }

    private static FrozenDictionary<string, (ScaleUnit[] Family, int Index)> CreateUnits()
    {
        var units = new Dictionary<string, (ScaleUnit[] Family, int Index)>(StringComparer.Ordinal);

        // Minutes are "min" instead of the "m" in trace durations, because "m" is meters in metrics.
        AddFamily([
            .. CreatePrefixedUnits("s", "num "),
            new("min", 60, "min"),
            new("h", 60 * 60, "h"),
            new("d", 24 * 60 * 60, "d")]);

        // Bytes use decimal units, so they can be compared with the exact value in tooltips.
        // Binary units are only used by instruments that report them. Unlike SI symbols, byte symbols are translated,
        // for example a megabyte is "Mo" in French.
        var bytes = new ScaleUnit("By", 1, null);
        AddFamily(
            bytes,
            new("KiBy", 1L << 10, null, nameof(MetricUnits.UnitKibibytesSymbol)),
            new("MiBy", 1L << 20, null, nameof(MetricUnits.UnitMebibytesSymbol)),
            new("GiBy", 1L << 30, null, nameof(MetricUnits.UnitGibibytesSymbol)),
            new("TiBy", 1L << 40, null, nameof(MetricUnits.UnitTebibytesSymbol)));
        AddFamily(
            bytes,
            new("KBy", 1e3, null, nameof(MetricUnits.UnitKilobytesSymbol)),
            new("MBy", 1e6, null, nameof(MetricUnits.UnitMegabytesSymbol)),
            new("GBy", 1e9, null, nameof(MetricUnits.UnitGigabytesSymbol)),
            new("TBy", 1e12, null, nameof(MetricUnits.UnitTerabytesSymbol)));
        // UCUM's prefix for a thousand is a lowercase k. The others are common in telemetry that doesn't follow UCUM.
        foreach (var (alias, unit) in new[] { ("B", "By"), ("kBy", "KBy"), ("KB", "KBy"), ("MB", "MBy"), ("GB", "GBy"), ("TB", "TBy") })
        {
            units[alias] = units[unit];
        }

        // Only use the prefixes that people use with a unit. For example, 1,500 kg isn't written as 1.5 Mg.
        AddFamily(CreatePrefixedUnits("m", "num k"));
        AddFamily(CreatePrefixedUnits("g", "num k"));
        AddFamily(CreatePrefixedUnits("V", "num kMGT"));
        AddFamily(CreatePrefixedUnits("A", "num kMGT"));
        AddFamily(CreatePrefixedUnits("W", "num kMGT"));
        AddFamily(CreatePrefixedUnits("J", "num kMGT"));
        AddFamily(CreatePrefixedUnits("Hz", " kMGT"));
        AddFamily(CreatePrefixedUnits("bit", " kMGT"));

        return units.ToFrozenDictionary(StringComparer.Ordinal);

        // The prefixes are in ascending order. A space is the unit without a prefix.
        static ScaleUnit[] CreatePrefixedUnits(string unit, string prefixes) => [.. prefixes.Select(prefix =>
        {
            var prefixedUnit = prefix == ' ' ? unit : prefix + unit;
            var factor = prefix switch
            {
                'n' => 1e-9,
                'u' => 1e-6,
                'm' => 1e-3,
                ' ' => 1,
                'k' => 1e3,
                'M' => 1e6,
                'G' => 1e9,
                'T' => 1e12,
                _ => throw new ArgumentOutOfRangeException(nameof(prefixes), prefix, "Unexpected prefix.")
            };
            // UCUM writes micro as "u".
            return new ScaleUnit(prefixedUnit, factor, prefix == 'u' ? $"\u03bc{unit}" : prefixedUnit);
        })];

        // A later family replaces units that are also in an earlier one, so bytes scale to decimal units.
        void AddFamily(params ScaleUnit[] family)
        {
            for (var i = 0; i < family.Length; i++)
            {
                units[family[i].Unit] = (family, i);
            }
        }
    }
}

/// <param name="Value">The rounded value, in <paramref name="Unit"/>.</param>
/// <param name="Unit">The unit to show, or null when the value stays in the unit it was reported in.</param>
/// <param name="HasScale">Whether the reported unit has larger or smaller units. Counts, percentages and unknown units don't.</param>
internal readonly record struct ScaledMetricValue(double Value, ScaleUnit? Unit, bool HasScale);

/// <param name="Unit">The UCUM unit.</param>
/// <param name="Factor">The size of the unit, relative to the family's base unit.</param>
/// <param name="Symbol">The symbol to show, or null when it's translated.</param>
/// <param name="SymbolResourceName">The <see cref="MetricUnits"/> resource name of a translated symbol. When there's no symbol either, the unit is shown as a word.</param>
internal sealed record ScaleUnit(string Unit, double Factor, string? Symbol, string? SymbolResourceName = null);
