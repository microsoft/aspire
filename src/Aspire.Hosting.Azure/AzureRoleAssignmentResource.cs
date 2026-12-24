// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents a set of Azure role assignments granted on a target Azure resource.
/// </summary>
/// <remarks>
/// When <see cref="OwnerResource"/> is non-<see langword="null"/>, the role assignments are granted to
/// the managed identity (<see cref="IdentityResource"/>) owned by that Aspire resource. When
/// <see cref="OwnerResource"/> is <see langword="null"/>, the principal is supplied by
/// <paramref name="configureInfrastructure"/>, for example the deployment principal or an externally owned identity.
/// </remarks>
/// <param name="name">The name of the resource in the distributed application model.</param>
/// <param name="targetAzureResource">The Azure resource that the roles are assigned on.</param>
/// <param name="ownerResource">The Aspire resource that owns this set of role assignments, or <see langword="null"/> when the principal is supplied by the infrastructure callback.</param>
/// <param name="identityResource">The user-assigned managed identity whose principal receives the role assignments, or <see langword="null"/> when the principal is supplied by the infrastructure callback.</param>
/// <param name="configureInfrastructure">Callback to configure the Azure role assignment resources.</param>
public sealed class AzureRoleAssignmentResource(
    string name,
    AzureProvisioningResource targetAzureResource,
    IResource? ownerResource,
    AzureUserAssignedIdentityResource? identityResource,
    Action<AzureResourceInfrastructure> configureInfrastructure)
    : AzureProvisioningResource(name, configureInfrastructure)
{
    /// <summary>
    /// Gets the Azure resource that the roles are assigned on.
    /// </summary>
    public AzureProvisioningResource TargetAzureResource { get; } = targetAzureResource ?? throw new ArgumentNullException(nameof(targetAzureResource));

    /// <summary>
    /// Gets the role definitions granted to the principal by this resource.
    /// </summary>
    /// <remarks>
    /// Used after ARM deployment to confirm the assignment has actually propagated through Azure
    /// RBAC (not just that the ARM record was created) before dependent resources that rely on the
    /// grant — such as a Container App pulling its image via <c>AcrPull</c> — are allowed to deploy.
    /// See <see href="https://github.com/microsoft/aspire/issues/19658"/>.
    /// </remarks>
    internal IReadOnlySet<RoleDefinition> Roles { get; init; } = ImmutableHashSet<RoleDefinition>.Empty;

    /// <summary>
    /// Gets the Aspire resource that owns this set of role assignments,
    /// or <see langword="null"/> when the principal is supplied by the infrastructure callback.
    /// </summary>
    /// <remarks>
    /// This is the resource on which <c>WithRoleAssignments</c> was called. Its managed identity
    /// is exposed via <see cref="IdentityResource"/>.
    /// When <c>WithRoleAssignments</c> is called using an <see cref="AzureUserAssignedIdentityResource"/>,
    /// OwnerResource and IdentityResource are the same.
    /// </remarks>
    public IResource? OwnerResource { get; } = ValidateOwnerAndIdentity(ownerResource, identityResource);

    /// <summary>
    /// Gets the user-assigned managed identity whose principal receives the role assignments,
    /// or <see langword="null"/> when the principal is supplied by the infrastructure callback.
    /// </summary>
    public AzureUserAssignedIdentityResource? IdentityResource { get; } = identityResource;

    private static IResource? ValidateOwnerAndIdentity(IResource? ownerResource, AzureUserAssignedIdentityResource? identityResource)
    {
        if ((ownerResource is null) != (identityResource is null))
        {
            throw new ArgumentException(
                $"'{nameof(ownerResource)}' and '{nameof(identityResource)}' must both be null (for global role assignments) or both be non-null (for targeted role assignments).",
                ownerResource is null ? nameof(ownerResource) : nameof(identityResource));
        }

        return ownerResource;
    }
}
