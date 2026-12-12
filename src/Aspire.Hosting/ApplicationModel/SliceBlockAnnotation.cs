// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>Identifies potential blockers and resolves the paths that are still pending.</summary>
internal sealed record SliceBlockAnnotation(
    IReadOnlyList<SliceBlocker> Blockers,
    Func<Func<IResource, IResource, WaitType, bool>, Func<IResource, bool>, IReadOnlyList<SliceBlocker>> ResolvePending) : IResourceAnnotation;

/// <summary>Describes a manually started dependency and how a waiting resource reaches it.</summary>
internal sealed record SliceBlocker(IResource Resource, bool Excluded, IReadOnlyList<SliceBlockerHop> Hops, IResource FirstHop)
{
    public string Path => string.Concat(Hops.Select(hop => hop.Edge is null ? hop.Resource.Name : $" --{hop.Edge}--> {hop.Resource.Name}"));
}

/// <summary>A resource and the edge used to reach it, or no edge for the root.</summary>
internal sealed record SliceBlockerHop(IResource Resource, string? Edge);
