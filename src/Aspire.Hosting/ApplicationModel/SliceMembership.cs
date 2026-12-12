// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using System.Globalization;
using Aspire.Dashboard.Model;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Resolves the selected slices and their effective resource membership.
/// </summary>
internal static class SliceMembership
{
    private const string SelectionKey = "Aspire:Slice";
    private static readonly char[] s_separators = [',', ' ', '\t', '\r', '\n'];

    internal static SliceSelection Resolve(DistributedApplicationModel model, IConfiguration configuration)
    {
        // A CLI selection replaces the AppHost's configured selection rather than adding to it.
        var selectedSlices = ReadSliceNames(configuration.GetSection(KnownConfigNames.CliSlice));
        if (selectedSlices.Count == 0)
        {
            selectedSlices = ReadSliceNames(configuration.GetSection(SelectionKey));
        }

        return ResolveMembership(model, selectedSlices);
    }

    // Accepts a single value or a configuration array, and splits each value on whitespace and commas:
    //   Aspire:Slice = "catalog basket"          -> [catalog, basket]
    //   Aspire:Slice = "catalog,basket"          -> [catalog, basket]
    //   Aspire:Slice:0 = "catalog", :1 = "basket" -> [catalog, basket]
    // Empty values select nothing, so a profile can clear an inherited selection with Aspire__Slice="".
    // Names keep their first casing and duplicates are removed case-insensitively.
    // Objects and nested arrays are rejected so a mistyped shape does not silently select nothing.
    internal static IReadOnlyList<string> ReadSliceNames(IConfigurationSection section)
    {
        var values = new List<string?> { section.Value };
        foreach (var child in section.GetChildren())
        {
            if (!int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _) || child.GetChildren().Any())
            {
                throw new DistributedApplicationException($"{section.Path} must be a slice name, a list of slice names, or an array of slice names.");
            }

            values.Add(child.Value);
        }

        return ParseSliceNames(values);
    }

    internal static IReadOnlyList<string> ParseSliceNames(IEnumerable<string?> values)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var name in value.Split(s_separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    private static SliceSelection ResolveMembership(
        DistributedApplicationModel model,
        IReadOnlyList<string> selectedSlices)
    {
        var definitions = model.Resources.OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition)
            .ToHashSet();
        var names = definitions.Select(definition => definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var memberships = new Dictionary<IResource, EffectiveSliceMembership>(ReferenceEqualityComparer.Instance);

        foreach (var resource in model.Resources.Where(resource => resource is not SliceDefinitionResource))
        {
            var membership = GetMembership(resource);
            if (!membership.Slices.IsSubsetOf(definitions))
            {
                var invalid = membership.Slices.First(slice => !definitions.Contains(slice));
                throw new DistributedApplicationException($"Resource '{resource.Name}' belongs to slice '{invalid.Name}', which is not declared in this application.");
            }

            memberships.Add(resource, membership);
        }

        var unknown = selectedSlices.Where(name => !names.Contains(name)).ToArray();
        if (unknown.Length > 0)
        {
            var available = names.Count == 0
                ? "No slices have been defined."
                : $"Select one of: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.";
            var invalid = unknown.Length == 1
                ? $"Slice '{unknown[0]}' is invalid."
                : $"Slices {string.Join(", ", unknown.Select(name => $"'{name}'"))} are invalid.";
            throw new DistributedApplicationException($"{invalid} {available}");
        }

        var selected = selectedSlices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var members = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        if (selected.Count > 0)
        {
            foreach (var (resource, membership) in memberships)
            {
                if (membership.Slices.Any(slice => selected.Contains(slice.Name)))
                {
                    members.Add(resource);
                }
            }
        }

        return new SliceSelection(selectedSlices, members, memberships);
    }

    internal static EffectiveSliceMembership GetMembership(IResource resource)
    {
        // A structural cycle is also invalid for lifetime resolution, regardless of which node
        // declares a slice. Keep that diagnostic distinct from revisiting a display relationship.
        var structuralAncestors = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { resource };
        var current = resource;
        while (current is IResourceWithParent child)
        {
            current = child.Parent;
            if (!structuralAncestors.Add(current))
            {
                throw new DistributedApplicationException(
                    $"A circular structural parent chain prevents determining slice membership for resource '{resource.Name}'.");
            }
        }

        var slices = new HashSet<SliceHandle>();
        string? inheritedFrom = null;
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<IResource>();
        pending.Enqueue(resource);
        while (pending.TryDequeue(out var source))
        {
            if (!visited.Add(source))
            {
                continue;
            }

            foreach (var slice in source.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice))
            {
                if (slices.Add(slice) && !ReferenceEquals(source, resource))
                {
                    inheritedFrom ??= source.Name;
                }
            }

            if (source is IResourceWithParent structuralChild)
            {
                pending.Enqueue(structuralChild.Parent);
            }

            var displayParent = source.Annotations.OfType<ResourceRelationshipAnnotation>()
                .LastOrDefault(relationship => relationship.Type == KnownRelationshipTypes.Parent);
            if (displayParent is not null)
            {
                pending.Enqueue(displayParent.Resource);
            }
        }

        return new EffectiveSliceMembership(slices, inheritedFrom);
    }
}

internal sealed record EffectiveSliceMembership(IReadOnlySet<SliceHandle> Slices, string? InheritedFrom);

internal sealed record SliceSelection(
    IReadOnlyList<string> Names,
    IReadOnlySet<IResource> Members,
    IReadOnlyDictionary<IResource, EffectiveSliceMembership> Memberships);
