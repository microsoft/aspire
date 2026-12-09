// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Resolves slice membership without mutating the application model.
/// </summary>
internal static class SliceResolver
{
    private const string DefinitionsKey = "Aspire:Slices";
    private const string SelectionKey = "Aspire:Slice";

    internal static SliceSelection Resolve(IEnumerable<IResource> resources, IConfiguration configuration)
    {
        var configuredSlices = configuration.GetSection(DefinitionsKey);
        if (configuredSlices.Value is not null)
        {
            throw new DistributedApplicationException($"{DefinitionsKey} must be an array of slice names.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in configuredSlices.GetChildren())
        {
            if (!int.TryParse(entry.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                throw new DistributedApplicationException($"{DefinitionsKey} must be an array of slice names.");
            }

            if (entry.Value is not { } name)
            {
                throw new DistributedApplicationException($"{DefinitionsKey} configuration entry '{entry.Key}' must be a slice name.");
            }

            names.Add(SliceAnnotation.ValidateName(name, DefinitionsKey));
        }

        var selection = configuration.GetSection(SelectionKey);
        // Reject arrays such as "Slice": ["catalog", "basket"] even if another provider supplied a scalar.
        if (selection.GetChildren().Any())
        {
            throw new DistributedApplicationException($"{SelectionKey} must be a single slice name.");
        }

        var selectedSlice = string.IsNullOrEmpty(selection.Value) ? null : selection.Value;
        var hasConfiguredSlices = names.Count > 0;
        var members = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        foreach (var resource in resources)
        {
            var source = GetEffectiveSource(resource);
            if (source is null)
            {
                continue;
            }

            foreach (var membership in source.Annotations.OfType<SliceAnnotation>())
            {
                if (hasConfiguredSlices && !names.Contains(membership.SliceName))
                {
                    throw new DistributedApplicationException($"Resource '{resource.Name}' belongs to undefined slice '{membership.SliceName}'.");
                }

                if (!hasConfiguredSlices)
                {
                    names.Add(membership.SliceName);
                }

                if (StringComparer.OrdinalIgnoreCase.Equals(membership.SliceName, selectedSlice))
                {
                    members.Add(resource);
                }
            }
        }

        if (selectedSlice is not null && !names.Contains(selectedSlice))
        {
            var availableSlices = names.Count == 0
                ? "No slices have been defined."
                : $"Select one of: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.";
            throw new DistributedApplicationException($"Slice '{selectedSlice}' is invalid. {availableSlices}");
        }

        return new SliceSelection(selectedSlice, names, members);
    }

    internal static bool IsMember(IResource resource, string slice) =>
        GetEffectiveSource(resource)?.Annotations.OfType<SliceAnnotation>()
            .Any(annotation => StringComparer.OrdinalIgnoreCase.Equals(annotation.SliceName, slice)) ?? false;

    internal static IResource? GetEffectiveSource(IResource resource)
    {
        var current = resource;
        HashSet<IResource>? visited = null;
        while (true)
        {
            if (current.HasAnnotationOfType<SliceAnnotation>())
            {
                return current;
            }

            if (current is not IResourceWithParent child)
            {
                return null;
            }

            visited ??= new HashSet<IResource>(ReferenceEqualityComparer.Instance);
            if (!visited.Add(current))
            {
                throw new DistributedApplicationException(
                    $"A circular structural parent chain prevents determining slice membership for resource '{resource.Name}'.");
            }

            current = child.Parent;
        }
    }
}

internal sealed record SliceSelection(string? Name, IReadOnlySet<string> DefinedNames, IReadOnlySet<IResource> Members);
