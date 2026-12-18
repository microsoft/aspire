// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Resources;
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
        // Read the launcher's selection outside configuration so AppHost arguments can't override it.
        if (Environment.GetEnvironmentVariable(KnownConfigNames.SliceSelection) is { } selection)
        {
            var slices = ParseSliceNames(selection);
            if (slices.Count == 0)
            {
                throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceSelectionEmptyEnvironmentVariable, KnownConfigNames.SliceSelection, "catalog basket"));
            }

            return ResolveMembership(model, slices);
        }

        return ResolveMembership(model, ReadSliceNames(configuration.GetSection(SelectionKey)));
    }

    // Accepts one string and splits it on whitespace and commas:
    //   Aspire:Slice = "catalog basket"  -> [catalog, basket]
    //   Aspire:Slice = "catalog,basket"  -> [catalog, basket]
    // Empty values select nothing, so a profile can clear an inherited selection with Aspire__Slice="".
    // Names keep their first casing and duplicates are removed case-insensitively.
    // Child keys are rejected rather than merged. Configuration providers override a key one path
    // at a time, so a scalar override such as Aspire__Slice="" cannot remove array entries such as
    // Aspire:Slice:0 that come from appsettings.json or another environment variable.
    internal static IReadOnlyList<string> ReadSliceNames(IConfigurationSection section)
    {
        if (section.GetChildren().Any())
        {
            throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                MessageStrings.SliceSelectionInvalidConfiguration, section.Path, "catalog basket",
                $"{section.Path}:0", $"{section.Path.Replace(":", "__", StringComparison.Ordinal)}__0"));
        }

        return ParseSliceNames(section.Value);
    }

    internal static IReadOnlyList<string> ParseSliceNames(string? value)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return names;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in value.Split(s_separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    internal static SliceSelection ResolveMembership(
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
                throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceMembershipUndeclared, resource.Name, invalid.Name));
            }

            memberships.Add(resource, membership);
        }

        var unknown = selectedSlices.Where(name => !names.Contains(name)).ToArray();
        if (unknown.Length > 0)
        {
            var available = names.Count == 0
                ? MessageStrings.SliceSelectionNoDefinitions
                : string.Format(CultureInfo.CurrentCulture, MessageStrings.SliceSelectionAvailableNames,
                    string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase)));
            var invalid = unknown.Length == 1
                ? string.Format(CultureInfo.CurrentCulture, MessageStrings.SliceSelectionInvalidName, unknown[0])
                : string.Format(CultureInfo.CurrentCulture, MessageStrings.SliceSelectionInvalidNames,
                    string.Join(", ", unknown.Select(name => $"'{name}'")));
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
                throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceMembershipCircularParent, resource.Name));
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

    // ExcludeFromSlices() flows down the same structural and display parents as slice membership,
    // so helpers such as a JavaScript app's installer start automatically with their exempt parent.
    internal static bool IsExcludedFromSelection(IResource resource)
    {
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<IResource>();
        pending.Enqueue(resource);
        while (pending.TryDequeue(out var source))
        {
            if (!visited.Add(source))
            {
                continue;
            }

            if (source.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>())
            {
                return true;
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

        return false;
    }
}

internal sealed record EffectiveSliceMembership(IReadOnlySet<SliceHandle> Slices, string? InheritedFrom);

internal sealed record SliceSelection(
    IReadOnlyList<string> Names,
    IReadOnlySet<IResource> Members,
    IReadOnlyDictionary<IResource, EffectiveSliceMembership> Memberships);
