// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.CognitiveServices;
using Azure.Provisioning.CosmosDB;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.Search;
using Azure.Provisioning.Storage;

namespace Aspire.Hosting.Foundry;

/// <summary>
/// Creates the role assignments that a project identity needs on the resources used by its capability host.
/// </summary>
internal static class CapabilityHostRoleAssignments
{
    /// <summary>
    /// Creates the Azure role assignments that must exist before the capability host is created.
    /// </summary>
    public static IReadOnlyList<RoleAssignment> Create(ProvisionableResource target, BicepValue<string> projectId, BicepValue<Guid> principalId)
    {
        const RoleManagementPrincipalType PrincipalType = RoleManagementPrincipalType.ServicePrincipal;

        return target switch
        {
            StorageAccount storage =>
            [
                WithName(storage.CreateRoleAssignment(StorageBuiltInRole.StorageBlobDataContributor, PrincipalType, principalId), storage.Id)
            ],
            // The Agent Service creates the thread storage database with the project identity, so the identity needs
            // control-plane access to the account before the capability host is created. Data-plane access is granted
            // separately, after the capability host. See:
            // https://learn.microsoft.com/azure/ai-foundry/agents/concepts/standard-agent-setup
            CosmosDBAccount cosmosDb =>
            [
                WithName(cosmosDb.CreateRoleAssignment(CosmosDBBuiltInRole.CosmosDBOperator, PrincipalType, principalId), cosmosDb.Id)
            ],
            SearchService search =>
            [
                WithName(search.CreateRoleAssignment(SearchBuiltInRole.SearchServiceContributor, PrincipalType, principalId), search.Id),
                WithName(search.CreateRoleAssignment(SearchBuiltInRole.SearchIndexDataContributor, PrincipalType, principalId), search.Id)
            ],
            CognitiveServicesAccount openAI =>
            [
                WithName(openAI.CreateRoleAssignment(CognitiveServicesBuiltInRole.CognitiveServicesOpenAIUser, PrincipalType, principalId), openAI.Id)
            ],
            _ => throw new NotSupportedException($"Capability host resource type '{target.GetType()}' is not supported.")
        };

        RoleAssignment WithName(RoleAssignment roleAssignment, BicepValue<string> targetId)
        {
            roleAssignment.Name = BicepFunction.CreateGuid(targetId, projectId, roleAssignment.RoleDefinitionId);
            return roleAssignment;
        }
    }

    /// <summary>
    /// Creates the Cosmos DB data-plane role assignment that must be created after the capability host.
    /// </summary>
    public static CosmosDBSqlRoleAssignment CreateCosmosDBDataContributor(CosmosDBAccount cosmosDb, BicepValue<string> projectId, BicepValue<Guid> principalId)
    {
        // Reading and writing threads needs Cosmos DB's own data-plane role. It isn't an Azure RBAC role, so it can't
        // be granted with a Microsoft.Authorization/roleAssignments resource. The scope is the "enterprise_memory"
        // database, which only exists once the Agent Service has created it for the capability host. See:
        // https://github.com/microsoft-foundry/foundry-samples/blob/main/infrastructure/infrastructure-setup-bicep/41-standard-agent-setup/modules-standard/cosmos-container-role-assignments.bicep
        var roleDefinitionId = BicepFunction.Interpolate($"{cosmosDb.Id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002");
        var roleAssignment = new CosmosDBSqlRoleAssignment($"{cosmosDb.BicepIdentifier}_DataContributor")
        {
            Parent = cosmosDb,
            Scope = BicepFunction.Interpolate($"{cosmosDb.Id}/dbs/enterprise_memory"),
            RoleDefinitionId = roleDefinitionId.Compile(),
            PrincipalId = principalId.Compile()
        };

        // Name is read-only on CosmosDBSqlRoleAssignment, so set the underlying property instead.
        // This can be removed once https://github.com/Azure/azure-sdk-for-net/issues/47979 is fixed.
        var name = BicepFunction.CreateGuid(cosmosDb.Id, projectId, roleDefinitionId);
        ((IBicepValue)name).Self = new BicepValueReference(roleAssignment, nameof(roleAssignment.Name), ["name"]);
        roleAssignment.ProvisionableProperties["name"] = name;
        return roleAssignment;
    }
}
