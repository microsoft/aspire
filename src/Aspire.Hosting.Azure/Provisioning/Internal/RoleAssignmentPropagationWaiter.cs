// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Azure;
using Azure.Core;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Azure.Provisioning.Internal;

/// <summary>
/// Waits for role assignments created by a freshly deployed Bicep resource to become visible to Azure RBAC
/// before the resource is reported as provisioned.
/// </summary>
/// <remarks>
/// ARM reports a role assignment deployment as succeeded before the assignment is guaranteed to be visible to
/// the services that authorize against it. Workloads released at that moment can fail their first image pull or
/// data-plane call. Listing the assignments for the principal at the target scope until every granted role
/// shows up narrows that window. This is best effort: when the assignments stay invisible the wait logs a
/// warning and lets provisioning continue rather than failing a deployment that would usually recover.
/// </remarks>
internal sealed class RoleAssignmentPropagationWaiter(TimeProvider timeProvider)
{
    internal const string PrincipalIdOutputName = "principalId";
    internal const string ResourceIdOutputName = "id";
    internal const string ContainerRegistryManagedIdentityIdOutputName = "AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID";

    // Built-in AcrPull role. Aspire.Hosting.Azure doesn't reference Azure.Provisioning.ContainerRegistry, which
    // defines ContainerRegistryBuiltInRole.AcrPull with this ID.
    // https://learn.microsoft.com/azure/role-based-access-control/built-in-roles/containers#acrpull
    internal const string AcrPullRoleId = "7f951dda-4ed3-4680-a7ca-43fe172d538d";

    // The first probe is immediate, so the default budget is five 10 second delays.
    internal int MaxAttempts { get; set; } = 6;

    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Waits for every role assignment <paramref name="resource"/> deployed to become visible.
    /// </summary>
    public async Task WaitAsync(AzureBicepResource resource, ProvisioningContext provisioningContext, ILogger logger, CancellationToken cancellationToken)
    {
        foreach (var grant in await GetGrantsAsync(resource, provisioningContext, logger, cancellationToken).ConfigureAwait(false))
        {
            await WaitForGrantAsync(resource.Name, grant, provisioningContext, logger, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<List<Grant>> GetGrantsAsync(AzureBicepResource resource, ProvisioningContext provisioningContext, ILogger logger, CancellationToken cancellationToken)
    {
        var grants = new List<Grant>();

        if (resource is AzureRoleAssignmentResource roleAssignmentResource && roleAssignmentResource.Roles.Count > 0)
        {
            // Targeted grants go to the owner's managed identity. Grants without an identity resource bind the
            // principal through the principalId parameter instead: BicepProvisioner fills it with the deploying
            // principal for global grants, and the existing AKS kubelet grant binds it to the cluster's output.
            var principalId = roleAssignmentResource.IdentityResource is { } identity
                ? GetOutput(identity, PrincipalIdOutputName)
                : await GetPrincipalIdParameterAsync(roleAssignmentResource, provisioningContext, cancellationToken).ConfigureAwait(false);

            AddGrant(grants, principalId, GetOutput(roleAssignmentResource.TargetAzureResource, ResourceIdOutputName), roleAssignmentResource.Roles.Select(role => role.Id));
        }

        // Compute environments grant their image pull identity AcrPull inside their own module (or expect the user
        // to have granted it when they supplied the identity), so no AzureRoleAssignmentResource represents the
        // grant. Every such environment exports the identity's resource ID under the same output name, and its
        // workloads pull images with that identity as soon as the environment is provisioned. Hold the
        // environment until the identity can pull from its registry.
        //
        // The output is usually a user-assigned identity resource ID such as
        //   /subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.ManagedIdentity/userAssignedIdentities/<name>
        // but Foundry projects pull with their system-assigned identity and export its principal ID (a GUID)
        // under the same name, so accept either shape.
        if (resource is IAzureComputeEnvironmentResource { ContainerRegistry: AzureBicepResource registry } &&
            GetOutput(resource, ContainerRegistryManagedIdentityIdOutputName) is { Length: > 0 } pullIdentity)
        {
            var principalId = Guid.TryParse(pullIdentity, out _)
                ? pullIdentity
                : ResourceIdentifier.TryParse(pullIdentity, out _)
                    ? await GetIdentityPrincipalIdAsync(resource, pullIdentity, provisioningContext, logger, cancellationToken).ConfigureAwait(false)
                    : null;
            AddGrant(grants, principalId, GetOutput(registry, ResourceIdOutputName), [AcrPullRoleId]);
        }

        return grants;
    }

    private static async Task<string?> GetIdentityPrincipalIdAsync(AzureBicepResource resource, string identityResourceId, ProvisioningContext provisioningContext, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await provisioningContext.ArmClient.GetUserAssignedIdentityPrincipalIdAsync(identityResourceId, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            // Not knowing the principal only means this grant can't be checked; it must not fail the deployment.
            logger.LogDebug(ex, "Could not resolve the principal of identity {IdentityResourceId} granted roles by {ResourceName}.", identityResourceId, resource.Name);
            return null;
        }
    }

    private static void AddGrant(List<Grant> grants, string? principalId, string? scope, IEnumerable<string> roleIds)
    {
        // Missing or malformed inputs mean this grant can't be checked, for example when an output is absent
        // because the deployment state predates it. Skip instead of polling for something that can't match.
        if (!Guid.TryParse(principalId, out var principal) ||
            string.IsNullOrEmpty(scope) ||
            !ResourceIdentifier.TryParse(scope, out var scopeId) ||
            scopeId is null)
        {
            return;
        }

        var expectedRoleIds = roleIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (expectedRoleIds.Count > 0)
        {
            grants.Add(new Grant(principal, scopeId, expectedRoleIds));
        }
    }

    private async Task WaitForGrantAsync(string resourceName, Grant grant, ProvisioningContext provisioningContext, ILogger logger, CancellationToken cancellationToken)
    {
        var collection = provisioningContext.ArmClient.GetRoleAssignments(grant.Scope);

        // OData filter documented at https://learn.microsoft.com/rest/api/authorization/role-assignments/list-for-scope
        var filter = $"principalId eq '{grant.PrincipalId:D}'";

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await foreach (var assignment in collection.GetAllAsync(filter, cancellationToken).ConfigureAwait(false))
                {
                    // RoleDefinitionId is the full ARM ID, for example
                    //   /subscriptions/<sub>/providers/Microsoft.Authorization/roleDefinitions/7f951dda-4ed3-4680-a7ca-43fe172d538d
                    // and its last segment is the role ID that RoleDefinition.Id holds.
                    if (assignment.Data.RoleDefinitionId?.Name is { } roleId)
                    {
                        visible.Add(roleId);
                    }
                }

                if (grant.RoleIds.IsSubsetOf(visible))
                {
                    return;
                }
            }
            catch (RequestFailedException ex)
            {
                logger.LogDebug(ex, "Role assignment readiness check failed on attempt {Attempt}/{MaxAttempts} for {ResourceName}.", attempt, MaxAttempts, resourceName);
            }

            if (attempt < MaxAttempts)
            {
                await Task.Delay(PollInterval, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        logger.LogWarning(
            "Timed out waiting for role assignment {ResourceName} to become visible to Azure RBAC after {Attempts} attempts. Proceeding anyway; dependent resources may transiently fail to authenticate until the assignment finishes propagating.",
            resourceName,
            MaxAttempts);
    }

    private static string? GetOutput(AzureBicepResource resource, string name) =>
        resource.Outputs.TryGetValue(name, out var value) ? value?.ToString() : null;

    private static async Task<string?> GetPrincipalIdParameterAsync(AzureBicepResource resource, ProvisioningContext provisioningContext, CancellationToken cancellationToken)
    {
        if (!resource.Parameters.TryGetValue(AzureBicepResource.KnownParameters.PrincipalId, out var value))
        {
            return null;
        }

        // Resolve the value the same way BicepUtilities.SetParametersAsync does when it builds the ARM
        // parameters, so the principal checked here is the one ARM received.
        if (value is Func<object?> deferred)
        {
            value = deferred();
        }

        try
        {
            var principalId = value switch
            {
                null => null,
                IValueProvider provider => await provider.GetValueAsync(
                    new ValueProviderContext { ExecutionContext = provisioningContext.ExecutionContext, Caller = resource },
                    cancellationToken).ConfigureAwait(false),
                _ => value.ToString()
            };

            // A null principalId is filled with the deploying principal when BicepProvisioner creates the
            // deployment. It can still be null here when an earlier run's deployment was adopted instead of
            // created, so fall back to the principal the provisioner would have bound.
            return principalId ?? provisioningContext.Principal.Id.ToString();
        }
        catch (InvalidOperationException)
        {
            // An output-backed parameter whose output is missing can't be resolved; treat it as unknown.
            return null;
        }
    }

    private sealed record Grant(Guid PrincipalId, ResourceIdentifier Scope, HashSet<string> RoleIds);
}
