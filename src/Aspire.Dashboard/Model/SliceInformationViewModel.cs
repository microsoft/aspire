// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Contains the slice selection and metadata advertised by the connected AppHost.
/// </summary>
/// <remarks>
/// Per-resource slice facts such as membership and exclusion are read from each resource's own properties.
/// See <see cref="ResourceSliceViewModel"/>.
/// </remarks>
public sealed class SliceInformationViewModel
{
    private SliceInformationViewModel(
        ImmutableArray<string> selectedSlices,
        ImmutableDictionary<string, SliceMetadataViewModel> metadata)
    {
        SelectedSlices = selectedSlices;
        Metadata = metadata;
    }

    internal ImmutableArray<string> SelectedSlices { get; }
    internal ImmutableDictionary<string, SliceMetadataViewModel> Metadata { get; }

    internal IEnumerable<string> SelectedSliceDisplayNames => SelectedSlices.Select(GetDisplayName);

    internal string GetDisplayName(string slice) => Metadata.GetValueOrDefault(slice)?.DisplayName ?? slice;

    // Descriptions are only shown for a single selected slice. Several descriptions don't fit in the banner.
    internal string? SelectedSliceDescription =>
        SelectedSlices is [var slice] ? Metadata.GetValueOrDefault(slice)?.Description : null;

    internal bool IsSelected(string name) => SelectedSlices.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal bool IncludesWorkload(ResourceViewModel resource) =>
        !resource.IsParameter && resource.Slice is { } slice && slice.Slices.Any(IsSelected);

    internal static SliceInformationViewModel Create(SliceInformation information)
    {
        var metadata = ImmutableDictionary.CreateBuilder<string, SliceMetadataViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in information.SliceMetadata)
        {
            metadata[item.Name] = new SliceMetadataViewModel(
                item.Name,
                item.Id.Length > 0 ? item.Id : $"slice:{item.Name}",
                item.HasDisplayName && item.DisplayName.Length > 0 ? item.DisplayName : null,
                item.HasDescription && item.Description.Length > 0 ? item.Description : null);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new SliceInformationViewModel([.. information.SelectedSlices.Where(seen.Add)], metadata.ToImmutable());
    }

    internal static IEnumerable<string> GetMembers(string slice, IEnumerable<ResourceViewModel> resources, bool showHiddenResources)
    {
        return resources
            .GroupBy(resource => resource.DisplayName, StringComparers.ResourceName)
            .Where(replicas => replicas.Any(resource => resource.Slice?.Slices.Contains(slice, StringComparer.OrdinalIgnoreCase) == true) &&
                !replicas.All(resource => resource.IsResourceHidden(showHiddenResources)))
            .Select(replicas => replicas.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets whether the resource was left unstarted because it isn't in any selected slice.
    /// </summary>
    internal static bool IsExcludedFromSelection(ResourceViewModel resource) =>
        resource.Slice is { Exclusion: ResourceSliceViewModel.NotInSelectedSlices };
}

internal sealed record SliceMetadataViewModel(
    string Name,
    string Id,
    string? DisplayName,
    string? Description);

/// <summary>
/// Slice facts read from a resource's own properties.
/// </summary>
/// <remarks>
/// The AppHost publishes these properties for every resource it knew about when the model was finalized.
/// Resources added at runtime don't have them, so they are treated as having no slice and not excluded.
/// </remarks>
internal sealed record ResourceSliceViewModel(
    ImmutableArray<string> Slices,
    string? InheritedFrom,
    bool ExplicitStart,
    string? Exclusion)
{
    internal const string NotInSelectedSlices = "not-in-selected-slices";
    internal const string ExcludedFromSlices = "excluded-from-slices";

    internal static ResourceSliceViewModel? FromProperties(ImmutableDictionary<string, ResourcePropertyViewModel> properties)
    {
        var slices = properties.TryGetValue(KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice, out var sliceProperty) &&
            sliceProperty.Value.KindCase == Value.KindOneofCase.ListValue
                ? sliceProperty.Value.ListValue.Values.Where(v => v.HasStringValue).Select(v => v.StringValue).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray()
                : [];
        var inheritedFrom = GetString(properties, KnownProperties.Resource.SliceInheritedFrom);
        var exclusion = GetString(properties, KnownProperties.Resource.SliceExclusion);
        // The AppHost converts a bool snapshot value to the string "True", so accept that as well as a proto bool.
        var explicitStart = properties.TryGetValue(KnownProperties.Resource.SliceExplicitStart, out var explicitStartProperty) &&
            explicitStartProperty.Value switch
            {
                { KindCase: Value.KindOneofCase.BoolValue } value => value.BoolValue,
                { KindCase: Value.KindOneofCase.StringValue } value => bool.TryParse(value.StringValue, out var parsed) && parsed,
                _ => false
            };

        if (slices.IsEmpty && inheritedFrom is null && exclusion is null && !explicitStart)
        {
            return null;
        }

        return new ResourceSliceViewModel(slices, inheritedFrom, explicitStart, exclusion);

        static string? GetString(ImmutableDictionary<string, ResourcePropertyViewModel> properties, string name) =>
            properties.TryGetValue(name, out var property) && property.Value is { HasStringValue: true, StringValue.Length: > 0 } value
                ? value.StringValue
                : null;
    }
}

internal static class SliceDisplayHelpers
{
    /// <summary>
    /// Gets whether a property is shown through <see cref="ResourceSliceViewModel"/> rather than as a raw property.
    /// </summary>
    internal static bool IsSliceProperty(string propertyName) => propertyName is
        KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice or
        KnownProperties.Resource.SliceInheritedFrom or
        KnownProperties.Resource.SliceExplicitStart or
        KnownProperties.Resource.SliceExclusion;

    internal static string MembershipPropertyKey => KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice;

    internal static IEnumerable<ResourcePropertyViewModel> GetProperties(
        ResourceSliceViewModel? slice,
        SliceInformationViewModel? information,
        IStringLocalizer<Resources.Resources> loc)
    {
        if (slice is null)
        {
            return [];
        }

        var sortOrder = int.MaxValue - 7;
        var properties = new List<ResourcePropertyViewModel>
        {
            CreateProperty(MembershipPropertyKey, nameof(Resources.Resources.ResourceSlicesHeader), GetGroupsText(slice, information, loc), sortOrder++)
        };
        if (slice.InheritedFrom is { Length: > 0 } inheritedFrom)
        {
            properties.Add(CreateProperty(KnownProperties.Resource.SliceInheritedFrom, nameof(Resources.Resources.ResourceSlicesInheritedFrom), inheritedFrom, sortOrder++));
        }
        if (slice.ExplicitStart)
        {
            properties.Add(CreateProperty(KnownProperties.Resource.SliceExplicitStart, nameof(Resources.Resources.ResourceSlicesExplicitStart), loc[nameof(Resources.Resources.ResourceSlicesYes)], sortOrder++));
        }
        return properties;
    }

    private static ResourcePropertyViewModel CreateProperty(string key, string displayNameResourceName, string value, int sortOrder)
    {
        return new ResourcePropertyViewModel(
            name: key,
            value: Value.ForString(value),
            isValueSensitive: false,
            knownProperty: new KnownProperty(key, localizer => localizer[displayNameResourceName]),
            sortOrder: sortOrder,
            displayName: null,
            isHighlighted: false);
    }

    private static string GetGroupsText(
        ResourceSliceViewModel slice,
        SliceInformationViewModel? information,
        IStringLocalizer<Resources.Resources> loc)
    {
        return slice.Slices.IsEmpty
            ? loc[nameof(Resources.Resources.ResourceSlicesNone)]
            : string.Join(", ", slice.Slices.Select(name => information?.GetDisplayName(name) ?? name));
    }
}
