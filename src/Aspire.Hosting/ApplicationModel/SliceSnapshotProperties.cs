// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Records the slice selection facts for a resource that the Dashboard reads from its snapshot properties.
/// </summary>
internal sealed class SliceSnapshotAnnotation(
    string? inheritedFrom,
    bool explicitStart,
    string? exclusion,
    string? build,
    string? buildSharedWith) : IResourceAnnotation
{
    internal const string NotInSelectedSlices = "not-in-selected-slices";
    internal const string ExcludedFromSlices = "excluded-from-slices";

    // Values of the resource.sliceBuild property. They match the JSON names used by `aspire describe --slices`.
    internal const string BuildAtStartup = "at-startup";
    internal const string BuildAtStartupPersistent = "at-startup-persistent";
    internal const string BuildAtStartupShared = "at-startup-shared";
    internal const string BuildOnFirstStart = "on-first-start";

    public string? InheritedFrom { get; } = inheritedFrom;

    // True only when the app model authored explicit start. Selection-driven explicit start is reported through Exclusion.
    public bool ExplicitStart { get; } = explicitStart;

    public string? Exclusion { get; } = exclusion;

    // When Aspire builds the resource's .NET project in a sliced run. Null when Aspire doesn't build it.
    public string? Build { get; } = build;

    // The selected resource whose startup build also builds this one. Only set with BuildAtStartupShared.
    public string? BuildSharedWith { get; } = buildSharedWith;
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
            KnownProperties.Resource.SliceExclusion or
            KnownProperties.Resource.SliceBuild or
            KnownProperties.Resource.SliceBuildSharedWith)).ToImmutableArray();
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
        if (slice.Build is { } build)
        {
            result = result.Add(new ResourcePropertySnapshot(KnownProperties.Resource.SliceBuild, build));
        }
        if (slice.BuildSharedWith is { } buildSharedWith)
        {
            result = result.Add(new ResourcePropertySnapshot(KnownProperties.Resource.SliceBuildSharedWith, buildSharedWith));
        }

        return result;
    }
}
