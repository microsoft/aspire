// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Contains the slice metadata advertised by the connected AppHost.
/// </summary>
public sealed class SliceInformationViewModel
{
    private SliceInformationViewModel(
        string? selectedSlice,
        string? selectedTag,
        ImmutableArray<string> slices,
        ImmutableDictionary<string, SliceMetadataViewModel> metadata,
        ImmutableDictionary<string, ResourceSliceViewModel> resources)
    {
        SelectedSlice = selectedSlice;
        SelectedTag = selectedTag;
        Slices = slices;
        Metadata = metadata;
        Resources = resources;
    }

    internal string? SelectedSlice { get; }
    internal string? SelectedTag { get; }
    internal ImmutableArray<string> Slices { get; }
    internal ImmutableDictionary<string, SliceMetadataViewModel> Metadata { get; }
    internal ImmutableDictionary<string, ResourceSliceViewModel> Resources { get; }
    internal SliceMetadataViewModel? SelectedSliceMetadata =>
        SelectedSlice is { } selectedSlice ? Metadata.GetValueOrDefault(selectedSlice) : null;
    internal string? SelectedSliceDisplayName => SelectedSliceMetadata?.DisplayName ?? SelectedSlice;
    internal string? SelectedSliceDescription => SelectedSliceMetadata?.Description;

    internal static SliceInformationViewModel Create(SliceInformation information)
    {
        var selectedSlice = information.HasSelectedSlice ? information.SelectedSlice : null;
        var selectedTag = information.HasSelectedTag ? information.SelectedTag : null;
        var resources = ImmutableDictionary.CreateBuilder<string, ResourceSliceViewModel>(StringComparers.ResourceName);
        var metadata = ImmutableDictionary.CreateBuilder<string, SliceMetadataViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in information.Resources)
        {
            resources[resource.Name] = new ResourceSliceViewModel(
                selectedSlice,
                DistinctNames(resource.Slices),
                resource.HasInheritedFrom ? resource.InheritedFrom : null,
                resource.ExplicitStart,
                resource.ExclusionReason,
                resource.BuildType)
            {
                SelectedTag = selectedTag
            };
        }
        foreach (var item in information.SliceMetadata)
        {
            metadata[item.Name] = new SliceMetadataViewModel(
                item.Name,
                item.Id.Length > 0 ? item.Id : $"slice:{item.Name}",
                item.DisplayName.Length > 0 ? item.DisplayName : null,
                item.Description.Length > 0 ? item.Description : null,
                [.. item.Tags]);
        }

        return new SliceInformationViewModel(
            selectedSlice,
            selectedTag,
            DistinctNames(information.Slices),
            metadata.ToImmutable(),
            resources.ToImmutable());
    }

    internal ResourceSliceViewModel? FindResource(string displayName)
    {
        return Resources.GetValueOrDefault(displayName);
    }

    internal IEnumerable<string> GetMembers(string slice, IEnumerable<ResourceViewModel> resources, bool showHiddenResources)
    {
        var hiddenNames = resources
            .GroupBy(resource => resource.DisplayName, StringComparers.ResourceName)
            .Where(replicas => replicas.All(resource => resource.IsResourceHidden(showHiddenResources)))
            .Select(replicas => replicas.Key)
            .ToHashSet(StringComparers.ResourceName);

        return Resources
            .Where(resource => resource.Value.Slices.Contains(slice, StringComparer.OrdinalIgnoreCase) && !hiddenNames.Contains(resource.Key))
            .Select(resource => resource.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal);
    }

    internal void ApplyToResource(ResourceViewModel resource)
    {
        resource.Slice = FindResource(resource.DisplayName);
    }

    internal ConcurrentDictionary<string, bool> CreateVisibility()
    {
        var visibility = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in Slices)
        {
            visibility.TryAdd(group, true);
        }

        foreach (var resource in Resources.Values)
        {
            if (resource.Slices.IsEmpty)
            {
                visibility.TryAdd(string.Empty, true);
            }
            else
            {
                foreach (var group in resource.Slices)
                {
                    visibility.TryAdd(group, true);
                }
            }
        }

        return visibility;
    }

    internal static void AddVisibility(SliceInformationViewModel? information, ConcurrentDictionary<string, bool> visibility)
    {
        if (information is null)
        {
            return;
        }

        foreach (var (group, visible) in information.CreateVisibility())
        {
            visibility.TryAdd(group, visible);
        }
    }

    internal static void ReconcileVisibility(
        SliceInformationViewModel? information,
        ConcurrentDictionary<string, bool> visibility,
        IEnumerable<string> hiddenGroups)
    {
        var current = information?.CreateVisibility() ?? new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var hidden = hiddenGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Add or update current keys before removing stale ones. Resource updates and rendering can run concurrently,
        // so clearing first would expose a partially rebuilt filter and make valid slice options briefly disappear.
        foreach (var group in current.Keys)
        {
            visibility[group] = !hidden.Contains(group);
        }

        foreach (var group in visibility.Keys)
        {
            if (!current.ContainsKey(group))
            {
                visibility.TryRemove(group, out _);
            }
        }
    }

    internal static void SetHiddenGroups(ConcurrentDictionary<string, bool> visibility, IEnumerable<string> hiddenGroups)
    {
        var hidden = hiddenGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in visibility.Keys)
        {
            // Stale stored keys are ignored because only current visibility keys are updated.
            visibility[group] = !hidden.Contains(group);
        }
    }

    internal static bool IsVisible(ResourceViewModel resource, IReadOnlyDictionary<string, bool> visibility)
    {
        if (resource.Slice is not { } slice || visibility.Count == 0)
        {
            // Older AppHosts and resources omitted from the additive metadata retain the default visibility.
            return true;
        }

        if (slice.Slices.IsEmpty)
        {
            return !visibility.TryGetValue(string.Empty, out var visible) || visible;
        }

        return slice.Slices.Any(group => !visibility.TryGetValue(group, out var visible) || visible);
    }

    internal static bool IsExcludedFromSelection(ResourceViewModel resource) =>
        resource.Slice is { ExclusionReason: SliceExclusionReason.NotInSelectedSlice };

    internal static IEnumerable<string> GetFilterKeys(ResourceViewModel resource)
    {
        return resource.Slice switch
        {
            null => [],
            { Slices.IsEmpty: true } => [string.Empty],
            { } slice => slice.Slices
        };
    }

    private static ImmutableArray<string> DistinctNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. names.Where(seen.Add)];
    }
}

internal sealed record SliceMetadataViewModel(
    string Name,
    string Id,
    string? DisplayName,
    string? Description,
    ImmutableArray<string> Tags);

internal sealed record ResourceSliceViewModel(
    string? SelectedSlice,
    ImmutableArray<string> Slices,
    string? InheritedFrom,
    bool ExplicitStart,
    SliceExclusionReason ExclusionReason,
    SliceBuildType BuildType)
{
    internal string? SelectedTag { get; init; }
}

internal static class SliceDisplayHelpers
{
    internal const string EffectiveMembershipPropertyKey = "resource-slice-effective-membership";

    internal static IEnumerable<ResourcePropertyViewModel> GetProperties(ResourceSliceViewModel? slice, IStringLocalizer<Resources.Resources> loc)
    {
        if (slice is null)
        {
            return [];
        }

        var sortOrder = int.MaxValue - 7;
        var properties = new List<ResourcePropertyViewModel>
        {
            CreateProperty(EffectiveMembershipPropertyKey, nameof(Resources.Resources.ResourceSlicesEffectiveMembership), GetGroupsText(slice, loc), sortOrder++)
        };
        if (slice.InheritedFrom is { Length: > 0 } inheritedFrom)
        {
            properties.Add(CreateProperty("resource-slice-inherited-from", nameof(Resources.Resources.ResourceSlicesInheritedFrom), inheritedFrom, sortOrder++));
        }
        if (slice.ExplicitStart)
        {
            properties.Add(CreateProperty("resource-slice-explicit-start", nameof(Resources.Resources.ResourceSlicesExplicitStart), loc[nameof(Resources.Resources.ResourceSlicesYes)], sortOrder++));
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

    internal static string GetGroupsText(ResourceSliceViewModel slice, IStringLocalizer<Resources.Resources> loc)
    {
        return slice.Slices.IsEmpty
            ? loc[nameof(Resources.Resources.ResourceSlicesUngrouped)]
            : string.Join(", ", slice.Slices);
    }
}
