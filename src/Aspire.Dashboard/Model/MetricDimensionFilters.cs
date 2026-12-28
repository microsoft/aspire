// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Resources;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Creates and compares the filters for an instrument's dimensions.
/// </summary>
internal static class MetricDimensionFilters
{
    /// <summary>
    /// Creates filters for the known dimension values. Returns <paramref name="current"/> if nothing has changed.
    /// </summary>
    /// <param name="current">The filters whose selected values are kept.</param>
    /// <param name="knownValues">The known values of each dimension.</param>
    /// <param name="resetSelection">Whether to select all values instead of keeping the selected values.</param>
    /// <param name="loc">The localizer for the text of missing and empty values.</param>
    public static ImmutableList<DimensionFilterViewModel> Update(
        ImmutableList<DimensionFilterViewModel> current,
        Dictionary<string, List<string?>> knownValues,
        bool resetSelection,
        IStringLocalizer<ControlsStrings> loc)
    {
        var updated = knownValues.OrderBy(attribute => attribute.Key).Select(attribute =>
        {
            var filter = new DimensionFilterViewModel { Name = attribute.Key };
            filter.Values.AddRange(attribute.Value.Select(value => new DimensionValueViewModel { Text = GetValueText(value, loc), Value = value }));

            var existing = resetSelection ? null : current.SingleOrDefault(f => f.Name == filter.Name);
            if (existing is null or { AreAllValuesSelected: true })
            {
                // Select all values by default, including values added since they were all selected.
                filter.SetSelectedValues(filter.Values);
            }
            else
            {
                var selectedValues = existing.SelectedValues.Select(value => value.Value).ToHashSet();
                filter.SetSelectedValues(filter.Values.Where(value => selectedValues.Contains(value.Value)));
            }

            return filter;
        }).ToImmutableList();

        return current.Count == updated.Count && current.Zip(updated).All(pair => HasSameContent(pair.First, pair.Second))
            ? current
            : updated;
    }

    /// <summary>
    /// Gets whether the known dimension values are different from the values in the filters.
    /// </summary>
    public static bool HaveValuesChanged(ImmutableList<DimensionFilterViewModel> filters, Dictionary<string, List<string?>> knownValues) =>
        filters.Count != knownValues.Count ||
        filters.Zip(knownValues.OrderBy(attribute => attribute.Key)).Any(pair =>
            pair.First.Name != pair.Second.Key ||
            !pair.First.Values.Select(value => value.Value).SequenceEqual(pair.Second.Value));

    /// <summary>
    /// Gets the selected values of the filters that exclude data, for use in a telemetry request.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<string?>> GetRequestFilters(ImmutableList<DimensionFilterViewModel> filters, string? excludedDimension) =>
        filters
            .Where(filter => filter.Name != excludedDimension && filter.AreAllValuesSelected is not true)
            .ToDictionary(
                filter => filter.Name,
                filter => (IReadOnlyList<string?>)filter.SelectedValues.Select(value => value.Value).ToArray());

    /// <summary>
    /// Gets the display text of a dimension value.
    /// </summary>
    public static string GetValueText(string? value, IStringLocalizer<ControlsStrings> loc) => value switch
    {
        null => loc[nameof(ControlsStrings.LabelValueUnset)],
        { Length: 0 } => loc[nameof(ControlsStrings.LabelEmpty)],
        _ => value
    };

    private static bool HasSameContent(DimensionFilterViewModel current, DimensionFilterViewModel updated)
    {
        return current.Name == updated.Name && GetContent(current).SequenceEqual(GetContent(updated));

        static IEnumerable<(string? Value, bool IsSelected)> GetContent(DimensionFilterViewModel filter)
        {
            var selectedValues = filter.SelectedValues;
            return filter.Values.Select(value => (value.Value, selectedValues.Contains(value)));
        }
    }
}
