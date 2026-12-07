// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.PackageManagement;

internal interface IPackageExecutableResolver
{
    /// <summary>
    /// Restores (if needed) and resolves the runnable asset of a package executable resource.
    /// </summary>
    /// <param name="resource">The package executable resource.</param>
    /// <param name="targetRuntimeIdentifier">
    /// The runtime identifier (for example <c>linux-x64</c>) that RID-specific package assets are selected for, or
    /// <see langword="null"/> to select assets for the app host's own runtime. Publish passes the container's RID because
    /// the selected assets run inside a Linux container rather than on the app host machine.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task<PackageExecutableResolutionResult> ResolveAsync(PackageExecutableResource resource, string? targetRuntimeIdentifier, CancellationToken cancellationToken);
}