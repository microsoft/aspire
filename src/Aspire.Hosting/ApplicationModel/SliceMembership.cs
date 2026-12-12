// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using Aspire.Dashboard.Model;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Resolves the selected slices and their effective resource membership.
/// </summary>
internal static class SliceMembership
{
    private const string SelectionKey = "Aspire:Slice";
    private const string SelectionTagKey = "Aspire:SliceTag";

    internal static SliceSelection Resolve(DistributedApplicationModel model, IConfiguration configuration)
    {
        var cliSlice = configuration[KnownConfigNames.CliSlice];
        var cliTag = configuration[KnownConfigNames.CliSliceTag];
        var hasCliSelection = !string.IsNullOrEmpty(cliSlice) || !string.IsNullOrEmpty(cliTag);
        var selectedSlice = hasCliSelection ? cliSlice : configuration[SelectionKey];
        var selectedTag = hasCliSelection ? cliTag : configuration[SelectionTagKey];
        if (string.IsNullOrEmpty(selectedSlice))
        {
            selectedSlice = null;
        }
        if (string.IsNullOrEmpty(selectedTag))
        {
            selectedTag = null;
        }
        var selectionSection = configuration.GetSection(SelectionKey);
        if (!hasCliSelection && selectionSection.GetChildren().Any())
        {
            throw new DistributedApplicationException("Aspire:Slice must be a single slice name.");
        }
        var tagSection = configuration.GetSection(SelectionTagKey);
        if (!hasCliSelection && tagSection.GetChildren().Any())
        {
            throw new DistributedApplicationException("Aspire:SliceTag must be a single tag name.");
        }
        return ResolveMembership(model, selectedSlice, selectedTag);
    }

    internal static SliceSelection ResolveMembership(
        DistributedApplicationModel model,
        string? selectedSlice,
        string? selectedTag)
    {
        if (selectedSlice is not null && selectedTag is not null)
        {
            throw new DistributedApplicationException("Aspire:Slice and Aspire:SliceTag cannot be used together.");
        }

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

        if (selectedSlice is not null && !names.Contains(selectedSlice))
        {
            var available = names.Count == 0
                ? "No slices have been defined."
                : $"Select one of: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.";
            throw new DistributedApplicationException($"Slice '{selectedSlice}' is invalid. {available}");
        }

        var selectedSlices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selectedSlice is not null)
        {
            selectedSlices.Add(selectedSlice);
        }
        else if (selectedTag is not null)
        {
            selectedSlices.UnionWith(definitions
                .Where(definition => definition.Tags.Contains(selectedTag, StringComparer.OrdinalIgnoreCase))
                .Select(definition => definition.Name));
            if (selectedSlices.Count == 0)
            {
                var tags = definitions.SelectMany(definition => definition.Tags)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var available = tags.Length == 0
                    ? "No tags have been defined."
                    : $"Valid tags: {string.Join(", ", tags)}.";
                throw new DistributedApplicationException($"Unknown slice tag '{selectedTag}'. {available}");
            }
        }

        var members = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        if (selectedSlices.Count > 0)
        {
            foreach (var (resource, membership) in memberships)
            {
                if (membership.Slices.Any(slice => selectedSlices.Contains(slice.Name)))
                {
                    members.Add(resource);
                }
            }
        }

        return new SliceSelection(selectedSlice, selectedTag, names, members, memberships);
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

            foreach (var slice in source.Annotations.OfType<SliceHandle>())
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
    string? Name,
    string? Tag,
    IReadOnlySet<string> DefinedNames,
    IReadOnlySet<IResource> Members,
    IReadOnlyDictionary<IResource, EffectiveSliceMembership> Memberships);
