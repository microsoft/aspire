// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.CognitiveServices;
using Azure.Provisioning.CosmosDB;

namespace Aspire.Hosting.Foundry;

/// <summary>
/// Splits a capability host out of its project's module when it uses resources in another resource group or subscription.
/// </summary>
/// <remarks>
/// Bicep only allows a role assignment in a module with the same scope as its target (BCP139, BCP165). The roles must
/// also be granted after the project exists, because they need its identity, but before the capability host is created.
/// A single module can't do both, so the deployment becomes:
/// <code>
/// project -> role assignments, one module per cross-scope resource -> capability host -> Cosmos DB data access
/// </code>
/// </remarks>
internal static class CrossScopeCapabilityHostPreparer
{
    public static void AddResources(DistributedApplicationModel model, AzureCognitiveServicesProjectResource project)
    {
        var config = project.CapabilityHostConfiguration!;
        config.Validate(project.Name);

        var capabilityHost = new AzureProvisioningResource($"{project.Name}-caphost", infra => ConfigureCapabilityHostModule(infra, project));
        // The project is referenced by its literal name, so there's no output reference to order the deployments.
        capabilityHost.References.Add(project);

        foreach (var target in config.GetResources().Where(CapabilityHostConfiguration.IsCrossScope))
        {
            var roles = new AzureRoleAssignmentResource(
                $"{project.Name}-caphost-roles-{target.Name}",
                target,
                ownerResource: null,
                identityResource: null,
                infra =>
                {
                    var targetResource = target.AddAsExistingResource(infra);
                    foreach (var roleAssignment in CapabilityHostRoleAssignments.Create(
                        targetResource,
                        project.Id.AsProvisioningParameter(infra),
                        project.PrincipalId.AsProvisioningParameter(infra)))
                    {
                        infra.Add(roleAssignment);
                    }
                });

            AddResource(model, roles, project);
            capabilityHost.References.Add(roles);
        }

        AddResource(model, capabilityHost, project);

        if (CapabilityHostConfiguration.IsCrossScope(config.CosmosDB!))
        {
            // Taking the project ID from the capability host's module deploys this one after it.
            var projectId = new BicepOutputReference("projectId", capabilityHost);
            var dataAccess = new AzureRoleAssignmentResource(
                $"{project.Name}-caphost-data-{config.CosmosDB!.Name}",
                config.CosmosDB,
                ownerResource: null,
                identityResource: null,
                infra => infra.Add(CapabilityHostRoleAssignments.CreateCosmosDBDataContributor(
                    (CosmosDBAccount)config.CosmosDB.AddAsExistingResource(infra),
                    projectId.AsProvisioningParameter(infra),
                    project.PrincipalId.AsProvisioningParameter(infra))));

            AddResource(model, dataAccess, project);
        }
    }

    private static void ConfigureCapabilityHostModule(AzureResourceInfrastructure infra, AzureCognitiveServicesProjectResource aspireProject)
    {
        // The project's "name" output is "{account}/{project}", but connection and capability host names are built from
        // the project name alone. Declare the project as a child of its account to keep the short name.
        var project = CognitiveServicesProject.FromExisting(aspireProject.GetBicepIdentifier());
        project.Parent = aspireProject.Parent.AddAsExistingResource(infra);
        if (!AzureProvisioningResource.TryApplyExistingResourceAnnotation(aspireProject, infra, project))
        {
            project.Name = aspireProject.Name;
        }
        infra.Add(project);

        AzureCognitiveServicesProjectExtensions.ConfigureCapabilityHost(
            infra,
            aspireProject,
            project,
            aspireProject.KeyVaultConn?.AddAsExistingResource(infra));

        infra.Add(new ProvisioningOutput("projectId", typeof(string)) { Value = project.Id });
    }

    private static void AddResource(DistributedApplicationModel model, AzureProvisioningResource resource, AzureCognitiveServicesProjectResource project)
    {
        if (model.Resources.TryGetByName(resource.Name, out _))
        {
            throw new DistributedApplicationException(
                $"Cannot create '{resource.Name}' for the capability host of Microsoft Foundry project '{project.Name}' because a resource with that name already exists. Rename the existing resource.");
        }

        model.Resources.Add(resource);
    }
}
