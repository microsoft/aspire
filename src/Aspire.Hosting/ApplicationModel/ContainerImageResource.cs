// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents a container image that is built from another resource and pushed to a container registry
/// instead of being run or deployed as a service.
/// </summary>
/// <remarks>
/// A <see cref="ContainerImageResource"/> is created by calling
/// <see cref="ContainerImageResourceBuilderExtensions.AsContainerImage{TSource, TContainerRegistry}(IResourceBuilder{TSource}, IResourceBuilder{TContainerRegistry}, string?)"/>
/// on a .NET project or Dockerfile-backed resource. The source resource is no longer launched by <c>aspire run</c> or
/// deployed as a compute resource by <c>aspire deploy</c>; instead its image is built and pushed to <see cref="Registry"/>.
/// Other resources consume the pushed image reference with
/// <see cref="ContainerImageResourceBuilderExtensions.WithReference{TDestination}(IResourceBuilder{TDestination}, IResourceBuilder{ContainerImageResource}, string?)"/>.
/// </remarks>
[Experimental("ASPIRECOMPUTE003", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
[AspireExportIgnore(Reason = "Push-only container images are experimental and not yet part of the ATS surface.")]
public sealed class ContainerImageResource : Resource, IResourceWithWaitSupport
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ContainerImageResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="source">The resource whose container image is built and pushed.</param>
    /// <param name="registry">The container registry the image is pushed to.</param>
    public ContainerImageResource(string name, IResource source, IContainerRegistry registry) : base(name)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(registry);

        Source = source;
        Registry = registry;
        Image = new ContainerImageReference(source);
    }

    /// <summary>
    /// Gets the resource whose container image is built and pushed.
    /// </summary>
    public IResource Source { get; }

    /// <summary>
    /// Gets the container registry the image is pushed to.
    /// </summary>
    public IContainerRegistry Registry { get; }

    /// <summary>
    /// Gets the fully qualified remote image reference (for example <c>myregistry.azurecr.io/worker:tag</c>)
    /// that the image is pushed to.
    /// </summary>
    public ContainerImageReference Image { get; }
}
