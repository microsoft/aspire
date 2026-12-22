// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Records the slice selection facts for a resource that the Dashboard reads from its snapshot properties.
/// </summary>
internal sealed class SliceSnapshotAnnotation(string? inheritedFrom, bool explicitStart, string? exclusion) : IResourceAnnotation
{
    internal const string NotInSelectedSlices = "not-in-selected-slices";
    internal const string ExcludedFromSlices = "excluded-from-slices";

    public string? InheritedFrom { get; } = inheritedFrom;

    // True only when the app model authored explicit start. Selection-driven explicit start is reported through Exclusion.
    public bool ExplicitStart { get; } = explicitStart;

    public string? Exclusion { get; } = exclusion;
}

internal static class SliceSnapshotProperties
{
    public static ImmutableArray<ResourcePropertySnapshot> AddSliceProperties(IResource resource, ImmutableArray<ResourcePropertySnapshot> properties)
    {
        if (!resource.TryGetLastAnnotation<SliceSnapshotAnnotation>(out var slice))
        {
            return properties;
        }

        // Slice membership itself is published as the Aspire_Slice trait. These properties carry the remaining
        // per-resource facts so the Dashboard never needs an app-wide resource list to explain a resource.
        var result = properties.Where(p => p.Name is not (KnownProperties.Resource.SliceInheritedFrom or
            KnownProperties.Resource.SliceExplicitStart or
            KnownProperties.Resource.SliceExclusion)).ToImmutableArray();
        if (slice.InheritedFrom is { } inheritedFrom)
        {
            result = result.Add(new ResourcePropertySnapshot(KnownProperties.Resource.SliceInheritedFrom, inheritedFrom));
        }
        if (slice.ExplicitStart)
        {
            result = result.Add(new ResourcePropertySnapshot(KnownProperties.Resource.SliceExplicitStart, true));
        }
        if (slice.Exclusion is { } exclusion)
        {
            result = result.Add(new ResourcePropertySnapshot(KnownProperties.Resource.SliceExclusion, exclusion));
        }

        return result;
    }
}
