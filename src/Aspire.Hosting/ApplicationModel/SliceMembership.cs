// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;

#pragma warning disable ASPIRESLICES001 // The shared slice API is experimental.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Resolves declared slices and resource membership for local application runs.
/// </summary>
internal static class SliceMembership
{
    /// <summary>
    /// Resolves slice membership for the supplied model and selection.
    /// </summary>
    internal static SliceSelection Resolve(
        DistributedApplicationModel model,
        string? selectedSlice,
        string? selectedTag,
        IEnumerable<string>? configuredNames = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (selectedSlice is not null && selectedTag is not null)
        {
            throw new DistributedApplicationException("Aspire:Slice and Aspire:SliceTag cannot be used together.");
        }

        var resources = model.Resources.Where(resource => resource is not SliceDefinitionResource).ToArray();
        var definitions = model.Resources
            .OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition)
            .GroupBy(handle => handle.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (configuredNames is not null)
        {
            foreach (var configuredName in configuredNames)
            {
                names.Add(configuredName);
            }
        }
        foreach (var handle in definitions)
        {
            names.Add(handle.Name);
        }

        foreach (var resource in resources)
        {
            foreach (var annotation in resource.Annotations.OfType<SliceAnnotation>())
            {
                names.Add(annotation.SliceName);
            }
        }

        if (configuredNames is { } explicitNames && explicitNames.Any())
        {
            foreach (var resource in model.Resources)
            {
                foreach (var annotation in resource.Annotations.OfType<SliceAnnotation>())
                {
                    if (!explicitNames.Contains(annotation.SliceName))
                    {
                        throw new DistributedApplicationException(
                            $"Resource '{resource.Name}' belongs to undefined slice '{annotation.SliceName}'.");
                    }
                }
            }
        }

        IReadOnlySet<string> selectedSlices;
        if (selectedSlice is not null)
        {
            if (!names.Contains(selectedSlice))
            {
                throw UnknownSelection("slice", selectedSlice, names);
            }
            selectedSlices = new HashSet<string>([selectedSlice], StringComparer.OrdinalIgnoreCase);
        }
        else if (selectedTag is not null)
        {
            var tagged = definitions
                .Where(handle => handle.Tags.Contains(selectedTag, StringComparer.OrdinalIgnoreCase))
                .Select(handle => handle.Name)
                .ToArray();
            if (tagged.Length == 0)
            {
                var tags = definitions.SelectMany(handle => handle.Tags)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                throw UnknownSelection("tag", selectedTag, tags);
            }
            selectedSlices = new HashSet<string>(tagged, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            selectedSlices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var members = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        if (selectedSlices.Count > 0)
        {
            var explicitMembership = new Dictionary<IResource, HashSet<string>>(ReferenceEqualityComparer.Instance);
            foreach (var resource in resources)
            {
                explicitMembership.Add(
                    resource,
                    resource.Annotations.OfType<SliceAnnotation>()
                        .Select(annotation => annotation.SliceName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase));
            }

            foreach (var resource in resources)
            {
                var effective = new HashSet<string>(explicitMembership[resource], StringComparer.OrdinalIgnoreCase);
                var parentMembership = GetInheritedMembership(resource, explicitMembership, new HashSet<IResource>(ReferenceEqualityComparer.Instance));
                effective.UnionWith(parentMembership);

                if (effective.Overlaps(selectedSlices))
                {
                    members.Add(resource);
                }
            }

            // Explicit membership and structural children add membership; downward inheritance
            // and relationship-based parents are both cycle-safe.
            foreach (var selected in selectedSlices)
            {
                var roots = resources.Where(resource =>
                    explicitMembership[resource].Contains(selected)).ToArray();
                foreach (var root in roots)
                {
                    AddDescendants(root, selected, resources, members, new HashSet<IResource>(ReferenceEqualityComparer.Instance));
                }
            }
        }

        return new SliceSelection(
            selectedSlice,
            selectedTag,
            selectedSlices,
            names,
            members,
            definitions);
    }

    private static HashSet<string> GetInheritedMembership(
        IResource resource,
        IReadOnlyDictionary<IResource, HashSet<string>> explicitMembership,
        HashSet<IResource> visited)
    {
        if (!visited.Add(resource))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        if (resource is IResourceWithParent child)
        {
            if (explicitMembership.TryGetValue(child.Parent, out var parentMembership))
            {
                var result = new HashSet<string>(parentMembership, StringComparer.OrdinalIgnoreCase);
                result.UnionWith(GetInheritedMembership(child.Parent, explicitMembership, visited));
                return result;
            }
        }

        foreach (var annotation in resource.Annotations.OfType<ResourceRelationshipAnnotation>())
        {
            if (annotation.Type == KnownRelationshipTypes.Parent &&
                explicitMembership.TryGetValue(annotation.Resource, out var parentMembership))
            {
                var result = new HashSet<string>(parentMembership, StringComparer.OrdinalIgnoreCase);
                result.UnionWith(GetInheritedMembership(annotation.Resource, explicitMembership, visited));
                return result;
            }
        }

        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static void AddDescendants(
        IResource root,
        string selectedSlice,
        IReadOnlyList<IResource> resources,
        HashSet<IResource> members,
        HashSet<IResource> visited)
    {
        if (!visited.Add(root))
        {
            return;
        }

        members.Add(root);
        foreach (var child in resources)
        {
            var structuralChild = child is IResourceWithParent parent && ReferenceEquals(parent.Parent, root);
            var relationshipChild = child.Annotations.OfType<ResourceRelationshipAnnotation>()
                .Any(annotation => annotation.Type == KnownRelationshipTypes.Parent && ReferenceEquals(annotation.Resource, root));
            if (structuralChild || relationshipChild)
            {
                AddDescendants(child, selectedSlice, resources, members, visited);
            }
        }
    }

    private static DistributedApplicationException UnknownSelection(string kind, string value, IReadOnlyCollection<string> valid)
    {
        var available = valid.Count == 0
            ? $"No {kind}s have been defined."
            : $"Valid {kind}s: {string.Join(", ", valid.Order(StringComparer.OrdinalIgnoreCase))}.";
        return new DistributedApplicationException($"Unknown slice {kind} '{value}'. {available}");
    }
}

internal sealed record SliceSelection(
    string? Name,
    string? Tag,
    IReadOnlySet<string> SelectedSlices,
    IReadOnlySet<string> DefinedNames,
    IReadOnlySet<IResource> Members,
    IReadOnlyList<SliceHandle> Definitions);
