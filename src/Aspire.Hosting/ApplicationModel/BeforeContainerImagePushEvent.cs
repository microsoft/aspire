// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.Eventing;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Raised in run mode after the image for a <see cref="ContainerImageResource"/> has been built and before it is
/// pushed to its registry.
/// </summary>
/// <remarks>
/// Registry integrations subscribe to this event to authenticate the local container runtime against
/// <see cref="ContainerImageResource.Registry"/> before the push.
/// </remarks>
/// <param name="resource">The <see cref="ContainerImageResource"/> being pushed.</param>
/// <param name="services">The <see cref="IServiceProvider"/> for the app host.</param>
[Experimental("ASPIRECOMPUTE003", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
[AspireExportIgnore(Reason = "Push-only container images are experimental and not yet part of the ATS surface.")]
public sealed class BeforeContainerImagePushEvent(ContainerImageResource resource, IServiceProvider services) : IDistributedApplicationResourceEvent
{
    /// <summary>
    /// Gets the <see cref="ContainerImageResource"/> being pushed.
    /// </summary>
    public ContainerImageResource Resource => resource;

    IResource IDistributedApplicationResourceEvent.Resource => resource;

    /// <inheritdoc />
    public IServiceProvider Services => services;
}
