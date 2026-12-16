// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTIONS001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Roles;
using Azure.Provisioning.Sql;
using Azure.Provisioning.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Azure.Provisioning.Expressions.BicepFunction;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding the Azure SQL resources to the application model.
/// </summary>
public static class AzureSqlExtensions
{
    [Obsolete]
    private static IResourceBuilder<SqlServerServerResource> PublishAsAzureSqlDatabase(this IResourceBuilder<SqlServerServerResource> builder, bool useProvisioner)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ApplicationBuilder.AddAzureProvisioning();

        var configureInfrastructure = (AzureResourceInfrastructure infrastructure) =>
        {
            CreateSqlServer(infrastructure, builder.ApplicationBuilder, builder.Resource.Databases);
        };

        var resource = new AzureSqlServerResource(builder.Resource, configureInfrastructure);
        var azureSqlDatabase = builder.ApplicationBuilder.CreateResourceBuilder(resource);
        azureSqlDatabase.WithManifestPublishingCallback(resource.WriteToManifest);

        if (useProvisioner)
        {
            // Used to hold a reference to the azure surrogate for use with the provisioner.
            builder.WithAnnotation(new AzureBicepResourceAnnotation(resource));
            builder.WithConnectionStringRedirection(resource);

            // Remove the container annotation so that DCP doesn't do anything with it.
            if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().SingleOrDefault() is { } containerAnnotation)
            {
                builder.Resource.Annotations.Remove(containerAnnotation);
            }
        }

        return builder;
    }

    /// <summary>
    /// Configures SQL Server resource to be deployed as Azure SQL Database (server).
    /// </summary>
    /// <param name="builder">The builder for the SQL Server resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [Obsolete($"This method is obsolete and will be removed in a future version. Use {nameof(AddAzureSqlServer)} instead to add an Azure SQL server resource.")]
    public static IResourceBuilder<SqlServerServerResource> PublishAsAzureSqlDatabase(this IResourceBuilder<SqlServerServerResource> builder)
        => PublishAsAzureSqlDatabase(builder, useProvisioner: false);

    /// <summary>
    /// Configures SQL Server resource to be deployed as Azure SQL Database (server).
    /// </summary>
    /// <param name="builder">The builder for the SQL Server resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [Obsolete($"This method is obsolete and will be removed in a future version. Use {nameof(AddAzureSqlServer)} instead to add an Azure SQL server resource.")]
    public static IResourceBuilder<SqlServerServerResource> AsAzureSqlDatabase(this IResourceBuilder<SqlServerServerResource> builder)
        => PublishAsAzureSqlDatabase(builder, useProvisioner: true);

    /// <summary>
    /// Adds an Azure SQL Database (server) resource to the application model.
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="name">The name of the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSqlServerResource}"/> builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureSqlServerResource> AddAzureSqlServer(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var configureInfrastructure = (AzureResourceInfrastructure infrastructure) =>
        {
            var azureResource = (AzureSqlServerResource)infrastructure.AspireResource;
            CreateSqlServer(infrastructure, builder, azureResource.AzureSqlDatabases);
        };

        var resource = new AzureSqlServerResource(name, configureInfrastructure);
        var azureSqlServer = builder.AddResource(resource)
            .WithIconName("DatabaseMultiple")
            .WithAnnotation(new DefaultRoleAssignmentsAnnotation(new HashSet<RoleDefinition>()));

        return azureSqlServer;
    }

    /// <summary>
    /// Adds an Azure SQL Database to the application model.
    /// The Free Offer option will be used when deploying the resource in Azure
    /// </summary>
    /// <param name="builder">The builder for the Azure SQL resource.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="databaseName">The name of the database. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureSqlDatabaseResource> AddDatabase(this IResourceBuilder<AzureSqlServerResource> builder, [ResourceName] string name, string? databaseName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Use the resource name as the database name if it's not provided
        databaseName ??= name;

        var azureResource = builder.Resource;
        var azureSqlDatabase = new AzureSqlDatabaseResource(name, databaseName, azureResource);

        builder.Resource.AddDatabase(azureSqlDatabase);

        var databaseBuilder = builder.ApplicationBuilder.AddResource(azureSqlDatabase);
        if (azureResource.InnerResource is not null)
        {
            AttachContainerDatabase(
                builder.ApplicationBuilder.CreateResourceBuilder(azureResource.InnerResource),
                databaseBuilder);
        }

        return databaseBuilder;
    }

    /// <summary>
    /// Configures the Azure SQL Database to be deployed use the default SKU provided by Azure.
    /// Please be aware that the Azure default Sku might not take advantage of the free offer.
    /// </summary>
    /// <param name="builder">The builder for the Azure SQL resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureSqlDatabaseResource> WithDefaultAzureSku(this IResourceBuilder<AzureSqlDatabaseResource> builder)
    {
        builder.Resource.UseDefaultAzureSku = true;
        return builder;
    }

    /// <summary>
    /// Configures an Azure SQL Database (server) resource to run locally in a container.
    /// </summary>
    /// <param name="builder">The builder for the Azure SQL resource.</param>
    /// <param name="configureContainer">Callback that exposes underlying container to allow for customization.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSqlServerResource}"/> builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// The following example creates an Azure SQL Database (server) resource that runs locally in a
    /// SQL Server container and referencing that resource in a .NET project.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var data = builder.AddAzureSqlServer("data")
    ///     .RunAsContainer();
    ///
    /// builder.AddDotnetProject("productservice", "../ProductService/ProductService.csproj")
    ///     .WithReference(data);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureSqlServerResource> RunAsContainer(this IResourceBuilder<AzureSqlServerResource> builder, Action<IResourceBuilder<SqlServerServerResource>>? configureContainer = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var azureResource = builder.Resource;
        return builder.WithContainerProjection(
            DistributedApplicationOperation.Run,
            () =>
            {
                var password = ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(
                    builder.ApplicationBuilder,
                    $"{azureResource.Name}-password",
                    minLower: 1,
                    minUpper: 1,
                    minNumeric: 1);
                return new AzureSqlServerContainerResource(azureResource, password);
            },
            container =>
            {
                if (!container.Resource.IsConfigured)
                {
                    azureResource.SetInnerResource(container.Resource);
                    container.ConfigureSqlServer();

                    foreach (var database in builder.ApplicationBuilder.Resources.GetResourceOwners()
                        .OfType<AzureSqlDatabaseResource>()
                        .Where(database => ReferenceEquals(database.Parent, azureResource)))
                    {
                        AttachContainerDatabase(
                            container,
                            builder.ApplicationBuilder.CreateResourceBuilder(database));
                    }

                    container.Resource.IsConfigured = true;
                }
                else
                {
                    container
                        .ApplySqlServerContainerDefaults()
                        .ApplySqlServerEnvironmentDefaults();
                }

                configureContainer?.Invoke(container);
            });
    }

    /// <summary>
    /// Configures an Azure SQL server resource to run locally using the Azure SQL Database preview container.
    /// </summary>
    /// <param name="builder">The builder for the Azure SQL server resource.</param>
    /// <param name="configureContainer">An optional callback to customize the local container, including its image, password, port, or data volume.</param>
    /// <returns>The resource builder for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Uses the <c>mcr.microsoft.com/mssql/azure-sql-db-server:latest</c> public preview image.
    /// The tag is mutable; use the callback to select an image version or digest for reproducibility.
    /// The container uses SQL authentication and is intended only for development and testing.
    /// </para>
    /// <para>
    /// This method has no effect in publish mode. Azure provisioning remains unchanged.
    /// Unlike <see cref="RunAsContainer"/>, this method runs the Azure SQL Database engine rather than SQL Server.
    /// See <see href="https://learn.microsoft.com/azure/azure-sql/database/azure-sql-database-container-quickstart">the container quickstart</see>
    /// for requirements and preview limitations.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var sql = builder.AddAzureSqlServer("sql")
    ///     .RunAsEmulator();
    /// var database = sql.AddDatabase("appdb");
    /// </code>
    /// </example>
    /// <ats-remarks>
    /// Runs the Azure SQL Database public preview container locally with SQL authentication.
    /// Uses the mutable latest image tag by default. Has no effect when publishing.
    /// </ats-remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureSqlServerResource> RunAsEmulator(this IResourceBuilder<AzureSqlServerResource> builder, Action<IResourceBuilder<SqlServerServerResource>>? configureContainer = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.RunAsContainer(container =>
        {
            container.WithImage(AzureSqlEmulatorContainerImageTags.Image, AzureSqlEmulatorContainerImageTags.Tag)
                .WithImageRegistry(AzureSqlEmulatorContainerImageTags.Registry)
                .WithAnnotation(new EmulatorResourceAnnotation());

            configureContainer?.Invoke(container);
        });
    }

    private static void AttachContainerDatabase(
        IResourceBuilder<SqlServerServerResource> container,
        IResourceBuilder<AzureSqlDatabaseResource> database)
    {
        database.WithResourceProjection(
            DistributedApplicationOperation.Run,
            () => new AzureSqlDatabaseContainerResource(database.Resource, container.Resource),
            projection =>
            {
                container.Resource.AddDatabase(projection.Resource);
                database.Resource.SetInnerResource(projection.Resource);
            });

        string? connectionString = null;
        var healthCheckKey = $"{database.Resource.Name}_check";
        database.ApplicationBuilder.Services.AddHealthChecks().AddSqlServer(
            _ => connectionString ?? throw new InvalidOperationException("Connection string is unavailable"),
            name: healthCheckKey);

        database
            .WithHealthCheck(healthCheckKey)
            .OnConnectionStringAvailable(async (resource, @event, ct) =>
            {
                connectionString = await resource.GetValueProvider<IResourceWithConnectionString>().GetValueAsync(ct).ConfigureAwait(false);

                if (connectionString is null)
                {
                    throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{resource.Name}' resource but the connection string was null.");
                }
            });
    }

    private static void CreateSqlServer(
        AzureResourceInfrastructure infrastructure,
        IDistributedApplicationBuilder distributedApplicationBuilder,
        IReadOnlyDictionary<string, string> databases)
    {
        var sqlServer = CreateSqlServerResourceOnly(infrastructure, distributedApplicationBuilder);

        foreach (var database in databases)
        {
            var sqlDatabase = CreateAzureSQLDatabase(sqlServer, database.Key, database.Value);

            infrastructure.Add(sqlDatabase);
        }
    }

    private static void CreateSqlServer(
        AzureResourceInfrastructure infrastructure,
        IDistributedApplicationBuilder distributedApplicationBuilder,
        IReadOnlyDictionary<string, AzureSqlDatabaseResource> databases)
    {
        var sqlServer = CreateSqlServerResourceOnly(infrastructure, distributedApplicationBuilder);

        foreach (var database in databases)
        {
            var sqlDatabase = CreateAzureSQLDatabase(sqlServer, database.Key, database.Value.DatabaseName);

            // Unless user specifically mention that they want to use the Azure defaults,
            // an Azure SQL DB using the free option will be created
            if (database.Value.UseDefaultAzureSku == false)
            {
                sqlDatabase.Sku = new SqlSku() { Name = AzureSqlDatabaseResource.FREE_DB_SKU };
                sqlDatabase.UseFreeLimit = true;
                sqlDatabase.FreeLimitExhaustionBehavior = FreeLimitExhaustionBehavior.AutoPause;
            }

            infrastructure.Add(sqlDatabase);
        }
    }

    private static SqlDatabase CreateAzureSQLDatabase(SqlServer sqlServer, string databaseKey, string databaseName)
    {
        var bicepIdentifier = Infrastructure.NormalizeBicepIdentifier(databaseKey);

        // Force the api version to the one supporting the free SKU
        // c.f. https://github.com/Azure/azure-sdk-for-net/issues/50281

        var sqlDatabase = new SqlDatabase(bicepIdentifier, "2023-08-01")
        {
            Parent = sqlServer,
            Name = databaseName,
        };

        return sqlDatabase;
    }

    private static SqlServer CreateSqlServerResourceOnly(AzureResourceInfrastructure infrastructure,
        IDistributedApplicationBuilder distributedApplicationBuilder)
    {
        var azureResource = (AzureSqlServerResource)infrastructure.AspireResource;

        // Check if this SQL Server has a private endpoint (via annotation)
        var hasPrivateEndpoint = azureResource.HasAnnotationOfType<PrivateEndpointTargetAnnotation>();
        var isSecuredByPerimeter = azureResource.HasAnnotationOfType<NetworkSecurityPerimeterEnforcedAnnotation>();

        var sqlServer = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(infrastructure,

        (identifier, name) =>
        {
            var resource = SqlServer.FromExisting(identifier);
            resource.Name = name;
            return resource;
        },
        (infrastructure) =>
        {
            // Creating a new SqlServer instance requires an administrator. We create a dedicated user assigned managed identity.
            var adminManagedIdentity = new UserAssignedIdentity("sqlServerAdminManagedIdentity")
            {
                Name = Take(Interpolate($"{azureResource.GetBicepIdentifier()}-admin-{GetUniqueString(GetResourceGroup().Id)}"), 63)
            };

            infrastructure.Add(adminManagedIdentity);

            return new SqlServer(infrastructure.AspireResource.GetBicepIdentifier())
            {
                Administrators = new ServerExternalAdministrator()
                {
                    AdministratorType = SqlAdministratorType.ActiveDirectory,
                    IsAzureADOnlyAuthenticationEnabled = true,
                    Sid = adminManagedIdentity.PrincipalId,
                    // We can't use adminManagedIdentity.Name as it would end up copying the source expression
                    // and be converted to a reference() call in ARM which is not supported.
                    Login = new IdentifierExpression($"{adminManagedIdentity.BicepIdentifier}.name"),
                    TenantId = BicepFunction.GetSubscription().TenantId
                },
                Version = "12.0",
                // An Enforced perimeter association secures the server by perimeter, which still allows
                // Private Link traffic. Otherwise, when using private endpoints, disable public network access.
                PublicNetworkAccess = isSecuredByPerimeter
                    ? ServerNetworkAccessFlag.SecuredByPerimeter
                    : hasPrivateEndpoint
                        ? ServerNetworkAccessFlag.Disabled
                        : ServerNetworkAccessFlag.Enabled,
                MinTlsVersion = SqlMinimalTlsVersion.Tls1_2,
                Tags = { { "aspire-resource-name", infrastructure.AspireResource.Name } }
            };
        });

        // Only add firewall rules when not using private endpoints
        if (!hasPrivateEndpoint)
        {
            infrastructure.Add(new SqlFirewallRule("sqlFirewallRule_AllowAllAzureIps")
            {
                Parent = sqlServer,
                Name = "AllowAllAzureIps",
                StartIPAddress = "0.0.0.0",
                EndIPAddress = "0.0.0.0"
            });

            if (distributedApplicationBuilder.ExecutionContext.IsRunMode)
            {
                infrastructure.Add(new SqlFirewallRule("sqlFirewallRule_AllowAllIps")
                {
                    Parent = sqlServer,
                    Name = "AllowAllIps",
                    StartIPAddress = "0.0.0.0",
                    EndIPAddress = "255.255.255.255"
                });
            }
        }

        infrastructure.Add(new ProvisioningOutput("sqlServerFqdn", typeof(string)) { Value = sqlServer.FullyQualifiedDomainName.ToBicepExpression() });

        // We need to output name to externalize role assignments.
        infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = sqlServer.Name.ToBicepExpression() });

        // Output the resource id for private endpoint support.
        infrastructure.Add(new ProvisioningOutput("id", typeof(string)) { Value = sqlServer.Id.ToBicepExpression() });

        infrastructure.Add(new ProvisioningOutput("sqlServerAdminName", typeof(string)) { Value = sqlServer.Administrators.Login.ToBicepExpression() });

        return sqlServer;
    }

    /// <summary>
    /// Configures the Azure SQL Server to use the specified subnet for deployment script execution.
    /// </summary>
    /// <param name="builder">The Azure SQL Server resource builder.</param>
    /// <param name="subnet">The subnet to delegate for Azure Container Instances used by deployment scripts.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSqlServerResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// When an Azure SQL Server has a private endpoint, deployment scripts that add database role assignments
    /// run inside Azure Container Instances (ACI). This method allows you to provide an explicit subnet for those
    /// containers instead of having one auto-created.
    /// </para>
    /// <para>
    /// The specified subnet will be automatically delegated to <c>Microsoft.ContainerInstance/containerGroups</c>.
    /// Ensure the subnet has outbound network security rules allowing access to Azure Active Directory (port 443)
    /// and SQL (port 443) service tags.
    /// </para>
    /// </remarks>
    /// <example>
    /// Provide a custom ACI subnet for the deployment script:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var peSubnet = vnet.AddSubnet("pe-subnet", "10.0.2.0/24");
    /// var aciSubnet = vnet.AddSubnet("aci-subnet", "10.0.3.0/29");
    ///
    /// var sql = builder.AddAzureSqlServer("sql")
    ///     .WithAdminDeploymentScriptSubnet(aciSubnet);
    /// peSubnet.AddPrivateEndpoint(sql);
    /// </code>
    /// </example>
    [AspireExport]
    [Experimental("ASPIREAZURE003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    public static IResourceBuilder<AzureSqlServerResource> WithAdminDeploymentScriptSubnet(
        this IResourceBuilder<AzureSqlServerResource> builder,
        IResourceBuilder<AzureSubnetResource> subnet)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(subnet);

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            return builder;
        }

        builder.Resource.Annotations.Add(new AdminDeploymentScriptSubnetAnnotation(subnet.Resource));

        return builder;
    }

    /// <summary>
    /// Configures the Azure SQL Server to use the specified storage account for deployment script execution.
    /// </summary>
    /// <param name="builder">The Azure SQL Server resource builder.</param>
    /// <param name="storage">The storage account to use for deployment scripts.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSqlServerResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// When an Azure SQL Server has a private endpoint, deployment scripts require a storage account to upload
    /// scripts and write logs. This method allows you to provide an explicit storage account instead of having
    /// one auto-created.
    /// </para>
    /// <para>
    /// The storage account must have <c>AllowSharedKeyAccess</c> enabled, as deployment scripts need to mount
    /// file shares. If the storage is not an existing resource, this method will automatically configure
    /// <c>AllowSharedKeyAccess = true</c>.
    /// </para>
    /// </remarks>
    /// <example>
    /// Provide a custom storage account for the deployment script:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var peSubnet = vnet.AddSubnet("pe-subnet", "10.0.2.0/24");
    ///
    /// var storage = builder.AddAzureStorage("scriptstorage");
    /// var sql = builder.AddAzureSqlServer("sql")
    ///     .WithAdminDeploymentScriptStorage(storage);
    /// peSubnet.AddPrivateEndpoint(sql);
    /// </code>
    /// </example>
    [AspireExport]
    [Experimental("ASPIREAZURE003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    public static IResourceBuilder<AzureSqlServerResource> WithAdminDeploymentScriptStorage(
        this IResourceBuilder<AzureSqlServerResource> builder,
        IResourceBuilder<AzureStorageResource> storage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(storage);

        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        // Set the user's storage. The BeforeStartEvent handler will remove the
        // original default storage since it no longer matches.
        builder.Resource.DeploymentScriptStorage = storage.Resource;

        // If the storage is not an existing resource, ensure AllowSharedKeyAccess is enabled
        if (!storage.Resource.IsExisting())
        {
            storage.ConfigureInfrastructure(infra =>
            {
                var sa = infra.GetProvisionableResources().OfType<StorageAccount>().SingleOrDefault()
                    ?? throw new InvalidOperationException("Could not find a StorageAccount resource in the infrastructure. Ensure that the provided storage builder creates a StorageAccount resource.");

                sa.AllowSharedKeyAccess = true;
            });
        }

        return builder;
    }
}
