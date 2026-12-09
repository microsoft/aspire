// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Compatibility wrapper for the shared slice membership resolver.
/// </summary>
internal static class SliceResolver
{
    private const string SelectionKey = "Aspire:Slice";
    private const string SelectionTagKey = "Aspire:SliceTag";

    internal static SliceSelection Resolve(IEnumerable<IResource> resources, IConfiguration configuration)
    {
        var model = new DistributedApplicationModel(resources);
        var configuredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var definitions = configuration.GetSection("Aspire:Slices");
        if (definitions.Value is not null)
        {
            throw new DistributedApplicationException("Aspire:Slices must be an array of slice names.");
        }
        foreach (var entry in definitions.GetChildren())
        {
            if (!int.TryParse(entry.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                entry.Value is not { } name)
            {
                throw new DistributedApplicationException("Aspire:Slices must be an array of slice names.");
            }
            configuredNames.Add(SliceAnnotation.ValidateName(name, "Aspire:Slices"));
        }

        var selectedSlice = configuration[SelectionKey];
        var selectedTag = configuration[SelectionTagKey];
        if (string.IsNullOrEmpty(selectedSlice))
        {
            selectedSlice = null;
        }
        if (string.IsNullOrEmpty(selectedTag))
        {
            selectedTag = null;
        }
        var selectionSection = configuration.GetSection(SelectionKey);
        if (selectionSection.GetChildren().Any())
        {
            throw new DistributedApplicationException("Aspire:Slice must be a single slice name.");
        }
        var tagSection = configuration.GetSection(SelectionTagKey);
        if (tagSection.GetChildren().Any())
        {
            throw new DistributedApplicationException("Aspire:SliceTag must be a single tag name.");
        }
        if (selectedSlice is not null && selectedTag is not null)
        {
            throw new DistributedApplicationException("Aspire:Slice and Aspire:SliceTag cannot be used together.");
        }

        if (selectedSlice is not null)
        {
            return ResolveName(model, selectedSlice, selectedTag, configuredNames);
        }
        if (selectedTag is not null)
        {
            return SliceMembership.Resolve(model, null, selectedTag, configuredNames);
        }
        return ResolveName(model, null, null, configuredNames);
    }

    private static SliceSelection ResolveName(
        DistributedApplicationModel model,
        string? selectedSlice,
        string? selectedTag,
        HashSet<string> configuredNames)
    {
        var names = new HashSet<string>(configuredNames, StringComparer.OrdinalIgnoreCase);
        var resources = model.Resources.Where(resource => resource is not SliceDefinitionResource).ToArray();

        foreach (var resource in resources)
        {
            var source = GetEffectiveSource(resource);
            if (source is null)
            {
                continue;
            }

            foreach (var membership in source.Annotations.OfType<SliceAnnotation>())
            {
                if (configuredNames.Count > 0 && !configuredNames.Contains(membership.SliceName))
                {
                    throw new DistributedApplicationException(
                        $"Resource '{resource.Name}' belongs to undefined slice '{membership.SliceName}'.");
                }

                if (configuredNames.Count == 0)
                {
                    names.Add(membership.SliceName);
                }
            }
        }

        if (selectedSlice is not null && !names.Contains(selectedSlice))
        {
            var available = names.Count == 0
                ? "No slices have been defined."
                : $"Select one of: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.";
            throw new DistributedApplicationException($"Slice '{selectedSlice}' is invalid. {available}");
        }

        var members = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        if (selectedSlice is not null)
        {
            foreach (var resource in resources)
            {
                if (GetEffectiveMembership(resource)
                    .Contains(selectedSlice))
                {
                    members.Add(resource);
                }
            }
        }

        var definitions = model.Resources.OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition)
            .ToArray();
        return new SliceSelection(selectedSlice, selectedTag, selectedSlice is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>([selectedSlice], StringComparer.OrdinalIgnoreCase), names, members, definitions);
    }

    internal static bool IsMember(IResource resource, string slice) =>
        resource.Annotations.OfType<SliceAnnotation>()
            .Any(annotation => StringComparer.OrdinalIgnoreCase.Equals(annotation.SliceName, slice));

    internal static IResource? GetEffectiveSource(IResource resource)
    {
        var explicitSource = resource.Annotations.OfType<SliceAnnotation>().Any()
            ? resource
            : null;
        if (explicitSource is not null)
        {
            return explicitSource;
        }

        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { resource };
        var current = resource;
        while (current is IResourceWithParent child)
        {
            current = child.Parent;
            if (!visited.Add(current))
            {
                throw new DistributedApplicationException(
                    $"A circular structural parent chain prevents determining slice membership for resource '{resource.Name}'.");
            }
            if (current.Annotations.OfType<SliceAnnotation>().Any())
            {
                return current;
            }
        }

        return null;
    }

    internal static IReadOnlySet<string> GetEffectiveMembership(IResource resource)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var current = resource;
        while (visited.Add(current))
        {
            foreach (var annotation in current.Annotations.OfType<SliceAnnotation>())
            {
                result.Add(annotation.SliceName);
            }

            if (current is not IResourceWithParent child)
            {
                break;
            }

            current = child.Parent;
        }

        return result;
    }
}
