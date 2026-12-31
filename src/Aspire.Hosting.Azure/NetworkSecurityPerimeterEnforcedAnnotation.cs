// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// An annotation that indicates a resource is associated with a Network Security Perimeter in Enforced access mode.
/// </summary>
/// <remarks>
/// When this annotation is present, the annotated resource should set its public network access to
/// <c>SecuredByPerimeter</c> if the service supports it. This locks the resource down from creation so it isn't
/// publicly reachable before the perimeter association deploys, or if the association is later removed.
/// </remarks>
/// <param name="networkSecurityPerimeterResource">The Network Security Perimeter resource the annotated Azure resource is associated with.</param>
[Experimental("ASPIREAZURE003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
public sealed class NetworkSecurityPerimeterEnforcedAnnotation(AzureProvisioningResource networkSecurityPerimeterResource) : IResourceAnnotation
{
    /// <summary>
    /// Gets the Network Security Perimeter resource the annotated Azure resource is associated with.
    /// </summary>
    public AzureProvisioningResource NetworkSecurityPerimeterResource { get; } = networkSecurityPerimeterResource ?? throw new ArgumentNullException(nameof(networkSecurityPerimeterResource));
}
