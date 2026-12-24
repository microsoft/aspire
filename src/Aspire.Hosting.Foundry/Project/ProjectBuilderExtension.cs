// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Foundry;
using Azure.Provisioning;
using Azure.Provisioning.ApplicationInsights;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.CognitiveServices;
using Azure.Provisioning.ContainerRegistry;
using Azure.Provisioning.CosmosDB;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.KeyVault;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.Resources;
using Azure.Provisioning.Roles;
using Azure.Provisioning.Search;
using Azure.Provisioning.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting;

/// <summary>
/// Extension methods for adding Microsoft Foundry project resources to the distributed application model.
/// </summary>
public static class AzureCognitiveServicesProjectExtensions
{
    /// <summary>
    /// Adds a Microsoft Foundry project resource to the application model.
    ///
    /// This will also attach the project as a deployment target for agents.
    /// </summary>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/> for the parent Microsoft Foundry account resource.</param>
    /// <param name="name">The name of the Microsoft Foundry project resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for the Microsoft Foundry project resource.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureCognitiveServicesProjectResource> AddProject(
        this IResourceBuilder<FoundryResource> builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (builder.Resource.IsEmulator)
        {
            throw new InvalidOperationException(FoundryExtensions.LocalProjectsNotSupportedMessage);
        }

        builder.ApplicationBuilder.Services.Configure<AzureProvisioningOptions>(o => o.SupportsTargetedRoleAssignments = true);

        var project = builder.ApplicationBuilder.AddResource(new AzureCognitiveServicesProjectResource(name, ConfigureInfrastructure, builder.Resource));
        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            project.Resource.DefaultContainerRegistry = CreateDefaultRegistry(builder.ApplicationBuilder, $"{name}-acr");
        }

        return project;
    }

    /// <summary>
    /// Adds a reference to a Microsoft Foundry project resource to the destination resource.
    /// </summary>
    /// <remarks>This overload is not available in polyglot app hosts. Use the standard <c>WithReference</c> overload instead.</remarks>
    [AspireExportIgnore(Reason = "The standard WithReference export already covers this polyglot scenario.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, IResourceBuilder<AzureCognitiveServicesProjectResource> project)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(project);

        // Add standard references and environment variables
        ResourceBuilderExtensions.WithReference(builder, project);

        if (builder is IResourceBuilder<IResourceWithWaitSupport> waitableBuilder)
        {
            waitableBuilder.WaitFor(project);
        }
        return builder;
    }

    /// <summary>
    /// Adds a Key Vault connection to the Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="keyVault">The Key Vault resource to associate with the project.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="InvalidOperationException">Thrown when the project already has a Key Vault connection configured.</exception>
    [AspireExport]
    public static IResourceBuilder<AzureCognitiveServicesProjectResource> WithKeyVault(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<AzureKeyVaultResource> keyVault)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(keyVault);
        if (builder.Resource.KeyVaultConn is not null)
        {
            throw new InvalidOperationException($"Azure Cognitive Services project resource '{builder.Resource.Name}' already has a Key Vault connection configured.");
        }

        var conn = builder.AddConnection(keyVault);
        // We need to keep a reference to the connection resource for dependency tracking
        builder.Resource.KeyVaultConn = conn.Resource;
        return builder.WithRoleAssignments(keyVault, KeyVaultBuiltInRole.KeyVaultSecretsOfficer);
    }

    /// <summary>
    /// Adds an Application Insights resource to the Microsoft Foundry project,
    /// overriding the default (which is to create a new Application Insights resource).
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="appInsights">The Application Insights resource to associate with the project.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureCognitiveServicesProjectResource> WithAppInsights(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<AzureApplicationInsightsResource> appInsights)
    {
        builder.Resource.AppInsights = appInsights.Resource;
        return builder;
    }

    /// <summary>
    /// Adds a capability host to the Microsoft Foundry project, enabling agent capabilities
    /// with external Azure resources such as CosmosDB, Storage, and Search.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="name">The name of the capability host.</param>
    /// <returns>A <see cref="CapabilityHostBuilder"/> for fluent configuration of the capability host resources.</returns>
    /// <example>
    /// <code lang="csharp">
    /// project.AddCapabilityHost("cap-host")
    ///     .WithCosmosDB(cosmosDb)
    ///     .WithStorage(storage)
    ///     .WithSearch(search)
    ///     .WithAzureOpenAI(foundry);
    /// </code>
    /// </example>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "CapabilityHostBuilder is not ATS-compatible.")]
    public static CapabilityHostBuilder AddCapabilityHost(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var config = CreateCapabilityHostConfiguration(builder, name);
        return new CapabilityHostBuilder(builder, config);
    }

    /// <summary>
    /// Adds a capability host to the Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="name">The name of the capability host.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExport("addCapabilityHostProject", MethodName = "addCapabilityHost")]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> AddCapabilityHostExport(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        CreateCapabilityHostConfiguration(builder, name);
        return builder;
    }

    /// <summary>
    /// Configures the Cosmos DB resource for the capability host on a Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="cosmosDb">The Cosmos DB resource builder.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot withCapabilityHost overload instead.")]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> WithCapabilityHostCosmosDB(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<AzureCosmosDBResource> cosmosDb)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(cosmosDb);

        GetCapabilityHostConfiguration(builder).CosmosDB = cosmosDb.Resource;
        return builder;
    }

    /// <summary>
    /// Configures the Storage resource for the capability host on a Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="storage">The Storage resource builder.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot withCapabilityHost overload instead.")]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> WithCapabilityHostStorage(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<AzureStorageResource> storage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(storage);

        GetCapabilityHostConfiguration(builder).Storage = storage.Resource;
        return builder;
    }

    /// <summary>
    /// Configures the Azure Search resource for the capability host on a Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="search">The Azure Search resource builder.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot withCapabilityHost overload instead.")]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> WithCapabilityHostSearch(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<AzureSearchResource> search)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(search);

        GetCapabilityHostConfiguration(builder).Search = search.Resource;
        return builder;
    }

    /// <summary>
    /// Configures the Microsoft Foundry resource used for Azure OpenAI model calls by the capability host.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="openAI">The Microsoft Foundry resource builder.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot withCapabilityHost overload instead.")]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> WithCapabilityHostAzureOpenAI(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        IResourceBuilder<FoundryResource> openAI)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(openAI);

        GetCapabilityHostConfiguration(builder).AzureOpenAI = openAI.Resource;
        return builder;
    }

    /// <summary>
    /// Associates a supported resource with a capability host on a Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">The resource builder for the Microsoft Foundry project.</param>
    /// <param name="resource">The supported capability host resource.</param>
    /// <returns>A reference to the project builder for chaining capability host configuration.</returns>
    [AspireExport]
    internal static IResourceBuilder<AzureCognitiveServicesProjectResource> WithCapabilityHost(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [AspireUnion(
            typeof(IResourceBuilder<AzureCosmosDBResource>),
            typeof(IResourceBuilder<AzureStorageResource>),
            typeof(IResourceBuilder<AzureSearchResource>),
            typeof(IResourceBuilder<FoundryResource>))] object resource)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);

        return resource switch
        {
            IResourceBuilder<AzureCosmosDBResource> cosmosDb => builder.WithCapabilityHostCosmosDB(cosmosDb),
            IResourceBuilder<AzureStorageResource> storage => builder.WithCapabilityHostStorage(storage),
            IResourceBuilder<AzureSearchResource> search => builder.WithCapabilityHostSearch(search),
            IResourceBuilder<FoundryResource> openAI => builder.WithCapabilityHostAzureOpenAI(openAI),
            _ => throw new ArgumentException("Resource must be a supported capability host resource.", nameof(resource))
        };
    }

    /// <summary>
    /// Adds a model deployment to the parent Microsoft Foundry resource of the Microsoft Foundry project.
    /// </summary>
    /// <param name="builder">Aspire resource builder for a project</param>
    /// <param name="name">Name to give the model deployment</param>
    /// <param name="model">The <see cref="FoundryModel"/> to deploy.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for the deployment resource.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addModelDeployment dispatcher export.")]
    public static IResourceBuilder<FoundryDeploymentResource> AddModelDeployment(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [ResourceName] string name,
        FoundryModel model)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return builder.ApplicationBuilder.CreateResourceBuilder(builder.Resource.Parent).AddDeployment(name, model);
    }

    /// <summary>
    /// Adds a model deployment to the parent Microsoft Foundry resource.
    /// </summary>
    [AspireExport("addModelDeployment")]
    internal static IResourceBuilder<FoundryDeploymentResource> AddModelDeploymentForPolyglot(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [ResourceName] string name,
        [AspireUnion(typeof(FoundryModel), typeof(string))] object model,
        string? modelVersion = null,
        string? format = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrEmpty(name);

        return model switch
        {
            FoundryModel foundryModel when modelVersion is null && format is null => builder.AddModelDeployment(name, foundryModel),
            FoundryModel => throw new ArgumentException("Model version and format must be omitted when using a FoundryModel.", nameof(modelVersion)),
            string modelName when modelVersion is not null && format is not null => builder.AddModelDeployment(name, modelName, modelVersion, format),
            string => throw new ArgumentException("Model version and format are required when the model is provided as a string.", nameof(modelVersion)),
            _ => throw new ArgumentException("Model must be a FoundryModel or a string model name.", nameof(model))
        };
    }

    /// <summary>
    /// Adds a model deployment to the parent Microsoft Foundry resource of the Microsoft Foundry project.
    /// </summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addModelDeployment dispatcher export.")]
    public static IResourceBuilder<FoundryDeploymentResource> AddModelDeployment(
        this IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        [ResourceName] string name,
        string modelName,
        string modelVersion,
        string format)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return builder.ApplicationBuilder.CreateResourceBuilder(builder.Resource.Parent).AddDeployment(name, modelName, modelVersion, format);
    }

    private static bool RequiresContainerRegistryProvisioning(AzureCognitiveServicesProjectResource project)
    {
        return project.HasAnnotationOfType<RequiresHostedAgentRegistryAnnotation>()
            || project.HasAnnotationOfType<ContainerRegistryReferenceAnnotation>();
    }

    internal static void ConfigureInfrastructure(AzureResourceInfrastructure infra)
    {
        var prefix = infra.AspireResource.Name;
        var aspireResource = (AzureCognitiveServicesProjectResource)infra.AspireResource;
        var tags = new ProvisioningParameter("tags", typeof(object))
        {
            Value = new BicepDictionary<string>()
        };
        infra.Add(tags);

        // This tells azd to avoid creating infrastructure
        var userPrincipalId = new ProvisioningParameter(AzureBicepResource.KnownParameters.UserPrincipalId, typeof(string)) { Value = new BicepValue<string>(string.Empty) };
        infra.Add(userPrincipalId);

        /*
         * Create managed identity
         */

        ManagedServiceIdentity managedIdentity;
        if (aspireResource.TryGetAppIdentityResource(out var idResource) && idResource is AzureUserAssignedIdentityResource identityResource)
        {
            managedIdentity = new ManagedServiceIdentity()
            {
                ManagedServiceIdentityType = ManagedServiceIdentityType.UserAssigned,
                // We hack in this dictionary because the CDK doesn't take BicepValues as
                // keys.
                UserAssignedIdentities =
                {
                    { ((UserAssignedIdentity)identityResource.AddAsExistingResource(infra)).Id.Compile().ToString(), new UserAssignedIdentityDetails() }
                }
            };
        }
        else
        {
            managedIdentity = new ManagedServiceIdentity()
            {
                ManagedServiceIdentityType = ManagedServiceIdentityType.SystemAssigned
            };
        }
        var account = aspireResource.Parent.AddAsExistingResource(infra);

        /*
         * Create the project
         */

        var project = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(
            infra,
            (identifier, resourceName) =>
            {
                var resource = aspireResource.FromExisting(identifier);
                resource.Parent = account;
                resource.Name = resourceName;
                return resource;
            },
            infra =>
            {
                var resource = new CognitiveServicesProject(infra.AspireResource.GetBicepIdentifier())
                {
                    Parent = account,
                    Name = aspireResource.Name,
                    Identity = managedIdentity,
                    Properties = new CognitiveServicesProjectProperties
                    {
                        DisplayName = aspireResource.Name
                    },
                    Tags = { { "aspire-resource-name", infra.AspireResource.Name } }
                };
                return resource;
            });
        var projectPrincipalId = project.Identity.PrincipalId;
        infra.Add(new ProvisioningOutput("id", typeof(string))
        {
            Value = project.Id
        });
        infra.Add(new ProvisioningOutput("name", typeof(string)) { Value = BicepFunction.Interpolate($"{account.Name}/{project.Name}") });
        infra.Add(new ProvisioningOutput("endpoint", typeof(string))
        {
            Value = (BicepValue<string>)new IndexExpression((BicepExpression)project.Properties.Endpoints!, "AI Foundry API")
        });
        // The project URL includes /api/projects/<name>. Browser origins must contain only
        // scheme and authority, so expose that portion as a deployed output for consumers.
        var projectEndpoint = new IndexExpression((BicepExpression)project.Properties.Endpoints!, "AI Foundry API");
        var endpointOrigin = new FunctionCallExpression(new IdentifierExpression("join"),
            new FunctionCallExpression(new IdentifierExpression("take"),
                new FunctionCallExpression(new IdentifierExpression("split"), projectEndpoint, new StringLiteralExpression("/")),
                new IntLiteralExpression(3)),
            new StringLiteralExpression("/"));
        infra.Add(new ProvisioningOutput("endpointOrigin", typeof(string)) { Value = (BicepValue<string>)endpointOrigin });
        infra.Add(new ProvisioningOutput("principalId", typeof(string))
        {
            Value = projectPrincipalId
        });

        /*
         * Container registry for hosted agents
         *
         * Only provision registry dependencies when the project will publish a hosted agent
         * or when the user has explicitly supplied a registry override.
         */
        if (RequiresContainerRegistryProvisioning(aspireResource))
        {
            AzureProvisioningResource? registry = null;
            if (aspireResource.TryGetLastAnnotation<ContainerRegistryReferenceAnnotation>(out var registryReferenceAnnotation) && registryReferenceAnnotation.Registry is AzureProvisioningResource r)
            {
                registry = r;
            }
            else if (aspireResource.DefaultContainerRegistry is not null)
            {
                registry = aspireResource.DefaultContainerRegistry;
            }
            else
            {
                throw new InvalidOperationException($"No container registry configured for Azure Cognitive Services project resource '{aspireResource.Name}'. A container registry is required to publish hosted agents.");
            }

            var containerRegistry = (ContainerRegistryService)registry.AddAsExistingResource(infra);
            infra.Add(containerRegistry);

            // Project needs this to pull hosted agent images during hosted-agent deployment.
            var pullRa = containerRegistry.CreateRoleAssignment(ContainerRegistryBuiltInRole.AcrPull, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
            // There's a bug in the CDK, see https://github.com/Azure/azure-sdk-for-net/issues/47265
            pullRa.Name = BicepFunction.CreateGuid(containerRegistry.Id, project.Id, pullRa.RoleDefinitionId);
            infra.Add(pullRa);
            infra.Add(containerRegistry);
            infra.Add(new ProvisioningOutput("AZURE_CONTAINER_REGISTRY_ENDPOINT", typeof(string))
            {
                Value = containerRegistry.LoginServer
            });
            infra.Add(new ProvisioningOutput("AZURE_CONTAINER_REGISTRY_NAME", typeof(string))
            {
                Value = containerRegistry.Name
            });
            infra.Add(new ProvisioningOutput("AZURE_CONTAINER_REGISTRY_MANAGED_IDENTITY_ID", typeof(string))
            {
                Value = projectPrincipalId
            });
        }

        // Implicit dependencies for capability hosts
        List<ProvisionableResource> capHostDeps = [];

        var keyVaultConn = aspireResource.KeyVaultConn?.AddAsExistingResource(infra);

        /*
         * Application Insights for telemetry
         */

        ApplicationInsightsComponent appInsights;
        if (aspireResource.AppInsights is not null && !aspireResource.AppInsights.IsEmulator())
        {
            appInsights = (ApplicationInsightsComponent)aspireResource.AppInsights.AddAsExistingResource(infra);
        }
        else
        {
            appInsights = new ApplicationInsightsComponent(Infrastructure.NormalizeBicepIdentifier($"{prefix}-ai"))
            {
                ApplicationType = ApplicationInsightsApplicationType.Web,
                Name = $"{aspireResource.Name}-ai",
                Kind = "web",
                Tags = tags
            };
            infra.Add(appInsights);
        }
        var pubRoleRa = appInsights.CreateRoleAssignment(ApplicationInsightsBuiltInRole.MonitoringMetricsPublisher, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
        pubRoleRa.Name = BicepFunction.CreateGuid(appInsights.Id, project.Id, pubRoleRa.RoleDefinitionId);
        infra.Add(pubRoleRa);
        // This is for passing into hosted agent application code
        infra.Add(new ProvisioningOutput("APPLICATION_INSIGHTS_CONNECTION_STRING", typeof(string))
        {
            Value = appInsights.ConnectionString
        });
        // Project needs a connection to send server-side telemetry
        var appInsightsConn = new CognitiveServicesProjectConnection($"{aspireResource.GetBicepIdentifier()}_ai_conn", AzureCognitiveServicesProjectConnectionResource.ResourceVersion)
        {
            Parent = project,
            Name = $"{aspireResource.Name}-ai-conn",
            Properties = new AppInsightsConnectionProperties()
            {
                Target = appInsights.Id,
                IsSharedToAll = false,
                CredentialsKey = appInsights.ConnectionString,
                Metadata =
                {
                    { "ApiType", "Azure" },
                    { "ResourceId", appInsights.Id },
                    { "location", appInsights.Location }
                }
            }
        };
        if (keyVaultConn is not null)
        {
            appInsightsConn.DependsOn.Add(keyVaultConn);
        }
        infra.Add(appInsightsConn);

        /*
         * Capability host for BYO resources.
         * These resources are all-or-nothing (except for Azure OpenAI), and will replace the public hosting
         * caphost.
         * TODO: private network
         */

        if (aspireResource.CapabilityHostConfiguration is null)
        {
            return;
        }

        aspireResource.CapabilityHostConfiguration.Validate(aspireResource.Name);

        var capHostConfig = aspireResource.CapabilityHostConfiguration;

        var capHostProps = new PublicHostingCognitiveServicesCapabilityHostProperties()
        {
            CapabilityHostKind = CapabilityHostKind.Agents
        };

        /*
        * Storage
        */

        var storage = (StorageAccount)capHostConfig.Storage!.AddAsExistingResource(infra);
        var storageConn = new CognitiveServicesProjectConnection($"{aspireResource.GetBicepIdentifier()}_storage_conn", AzureCognitiveServicesProjectConnectionResource.ResourceVersion)
        {
            Parent = project,
            Name = BicepFunction.Interpolate($"{project.Name}-{storage.Name}"),
            Properties = new AzureStorageAccountConnectionProperties()
            {
                Target = capHostConfig.Storage!.BlobEndpoint.AsProvisioningParameter(infra),
                Metadata =
                {
                    { "ApiType", "Azure" },
                    { "ResourceId", storage.Id },
                    { "location", storage.Location }
                }
            }
        };
        if (keyVaultConn is not null)
        {
            storageConn.DependsOn.Add(keyVaultConn);
        }
        infra.Add(storageConn);
        var storageRoleRa = storage.CreateRoleAssignment(StorageBuiltInRole.StorageBlobDataContributor, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
        storageRoleRa.Name = BicepFunction.CreateGuid(storage.Id, project.Id, storageRoleRa.RoleDefinitionId);
        infra.Add(storageRoleRa);
        capHostDeps.Add(storage);
        capHostDeps.Add(storageRoleRa);
        capHostProps.StorageConnections = [storageConn.Name];

        /*
        * CosmosDB
        */

        var cosmosDb = (CosmosDBAccount)capHostConfig.CosmosDB!.AddAsExistingResource(infra);
        var cosmosDbConn = new CognitiveServicesProjectConnection($"{aspireResource.GetBicepIdentifier()}_cosmosdb_conn", AzureCognitiveServicesProjectConnectionResource.ResourceVersion)
        {
            Parent = project,
            Name = BicepFunction.Interpolate($"{project.Name}-{cosmosDb.Name}"),
            Properties = new AadAuthTypeConnectionProperties()
            {
                Category = CognitiveServicesConnectionCategory.CosmosDB,
                // This is the document endpoint
                Target = capHostConfig.CosmosDB!.ConnectionStringOutput.AsProvisioningParameter(infra),
                Metadata =
                {
                    { "ApiType", "Azure" },
                    { "ResourceId", cosmosDb.Id },
                    { "location", cosmosDb.Location }
                }
            }
        };
        if (keyVaultConn is not null)
        {
            cosmosDbConn.DependsOn.Add(keyVaultConn);
        }
        infra.Add(cosmosDbConn);
        // The Agent Service creates the thread storage database with the project identity, so the identity needs
        // control-plane access to the account before the capability host is created. Data-plane access is granted
        // separately, after the capability host. See:
        // https://learn.microsoft.com/azure/ai-foundry/agents/concepts/standard-agent-setup
        var cosmosDbRoleRa = cosmosDb.CreateRoleAssignment(CosmosDBBuiltInRole.CosmosDBOperator, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
        cosmosDbRoleRa.Name = BicepFunction.CreateGuid(cosmosDb.Id, project.Id, cosmosDbRoleRa.RoleDefinitionId);
        infra.Add(cosmosDbRoleRa);
        capHostDeps.Add(cosmosDb);
        capHostDeps.Add(cosmosDbRoleRa);
        capHostProps.ThreadStorageConnections = [cosmosDbConn.Name];

        /*
        * Azure Search
        */

        var searchService = (SearchService)capHostConfig.Search!.AddAsExistingResource(infra);
        var searchConn = new CognitiveServicesProjectConnection($"{aspireResource.GetBicepIdentifier()}_search_conn", AzureCognitiveServicesProjectConnectionResource.ResourceVersion)
        {
            Parent = project,
            Name = BicepFunction.Interpolate($"{project.Name}-{searchService.Name}"),
            Properties = new AadAuthTypeConnectionProperties()
            {
                Category = CognitiveServicesConnectionCategory.CognitiveSearch,
                Target = BicepFunction.Interpolate($"https://{searchService.Name}.search.windows.net"),
                Metadata =
                {
                    { "ApiType", "Azure" },
                    { "ResourceId", searchService.Id },
                    { "location", searchService.Location }
                }
            }
        };
        if (keyVaultConn is not null)
        {
            searchConn.DependsOn.Add(keyVaultConn);
        }
        infra.Add(searchConn);
        var contributor = searchService.CreateRoleAssignment(SearchBuiltInRole.SearchServiceContributor, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
        contributor.Name = BicepFunction.CreateGuid(searchService.Id, project.Id, contributor.RoleDefinitionId);
        infra.Add(contributor);
        var indexDataContrib = searchService.CreateRoleAssignment(SearchBuiltInRole.SearchIndexDataContributor, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
        indexDataContrib.Name = BicepFunction.CreateGuid(searchService.Id, project.Id, indexDataContrib.RoleDefinitionId);
        infra.Add(indexDataContrib);
        capHostDeps.Add(searchService);
        capHostDeps.Add(contributor);
        capHostDeps.Add(indexDataContrib);
        capHostProps.VectorStoreConnections = [searchConn.Name];

        /*
        * Azure OpenAI Account (optional)
        */

        CognitiveServicesProjectConnection? aoaiConn = null;
        if (capHostConfig.AzureOpenAI is not null)
        {
            var aoaiAccount = capHostConfig.AzureOpenAI.AddAsExistingResource(infra);
            aoaiConn = new CognitiveServicesProjectConnection($"{aspireResource.GetBicepIdentifier()}_aoai_conn", AzureCognitiveServicesProjectConnectionResource.ResourceVersion)
            {
                Parent = project,
                Name = BicepFunction.Interpolate($"{project.Name}-{aoaiAccount.Name}"),
                Properties = new AadAuthTypeConnectionProperties()
                {
                    Category = CognitiveServicesConnectionCategory.AzureOpenAI,
                    Target = aoaiAccount.Properties.Endpoint,
                    Metadata =
                    {
                        { "ApiType", "Azure" },
                        { "ResourceId", aoaiAccount.Id },
                        { "location", aoaiAccount.Location }
                    }
                }
            };
            if (keyVaultConn is not null)
            {
                aoaiConn.DependsOn.Add(keyVaultConn);
            }
            infra.Add(aoaiConn);
            var aoaiRoleRa = aoaiAccount.CreateRoleAssignment(CognitiveServicesBuiltInRole.CognitiveServicesOpenAIUser, RoleManagementPrincipalType.ServicePrincipal, projectPrincipalId);
            aoaiRoleRa.Name = BicepFunction.CreateGuid(aoaiAccount.Id, project.Id, aoaiRoleRa.RoleDefinitionId);
            infra.Add(aoaiRoleRa);
            capHostDeps.Add(aoaiAccount);
            capHostDeps.Add(aoaiRoleRa);
            capHostProps.AiServicesConnections = [aoaiConn.Name];
        }

        // Necesssary to have parameter enablePublicHostingEnvironment
        var capHost = new CognitiveServicesProjectCapabilityHost(Infrastructure.NormalizeBicepIdentifier($"{prefix}-caphost"), "2025-10-01-preview")
        {
            Parent = project,
            Name = BicepFunction.Interpolate($"{project.Name}-ch"),
            Properties = capHostProps,
        };
        if (keyVaultConn is not null)
        {
            capHost.DependsOn.Add(keyVaultConn);
        }
        foreach (var dep in capHostDeps)
        {
            capHost.DependsOn.Add(dep);
        }
        infra.Add(capHost);

        // Reading and writing threads needs Cosmos DB's own data-plane role. It isn't an Azure RBAC role, so it can't
        // be granted with a Microsoft.Authorization/roleAssignments resource. The scope is the "enterprise_memory"
        // database, which only exists once the Agent Service has created it for the capability host. See:
        // https://github.com/microsoft-foundry/foundry-samples/blob/main/infrastructure/infrastructure-setup-bicep/41-standard-agent-setup/modules-standard/cosmos-container-role-assignments.bicep
        var cosmosDbDataContributorId = BicepFunction.Interpolate($"{cosmosDb.Id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002");
        var cosmosDbDataRa = new CosmosDBSqlRoleAssignment($"{cosmosDb.BicepIdentifier}_DataContributor")
        {
            Parent = cosmosDb,
            Scope = BicepFunction.Interpolate($"{cosmosDb.Id}/dbs/enterprise_memory"),
            RoleDefinitionId = cosmosDbDataContributorId.Compile(),
            PrincipalId = projectPrincipalId.Compile()
        };
        // Name is read-only on CosmosDBSqlRoleAssignment, so set the underlying property instead.
        // This can be removed once https://github.com/Azure/azure-sdk-for-net/issues/47979 is fixed.
        var cosmosDbDataRaName = BicepFunction.CreateGuid(cosmosDb.Id, project.Id, cosmosDbDataContributorId);
        ((IBicepValue)cosmosDbDataRaName).Self = new BicepValueReference(cosmosDbDataRa, nameof(cosmosDbDataRa.Name), ["name"]);
        cosmosDbDataRa.ProvisionableProperties["name"] = cosmosDbDataRaName;
        cosmosDbDataRa.DependsOn.Add(capHost);
        infra.Add(cosmosDbDataRa);
    }

    private static AzureContainerRegistryResource CreateDefaultRegistry(IDistributedApplicationBuilder builder, string name)
    {
        var resource = new AzureContainerRegistryResource(name, ContainerRegistryInfrastructure.ConfigureContainerRegistry);
        builder.AddResource(resource).WithIconName("Archive");
        return resource;
    }

    private static CapabilityHostConfiguration CreateCapabilityHostConfiguration(
        IResourceBuilder<AzureCognitiveServicesProjectResource> builder,
        string name)
    {
        var config = new CapabilityHostConfiguration(name);
        builder.Resource.CapabilityHostConfiguration = config;
        return config;
    }

    private static CapabilityHostConfiguration GetCapabilityHostConfiguration(IResourceBuilder<AzureCognitiveServicesProjectResource> builder)
        => builder.Resource.CapabilityHostConfiguration
            ?? throw new InvalidOperationException($"Microsoft Foundry project resource '{builder.Resource.Name}' does not have a capability host configured. Call addCapabilityHost first.");
}
