// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIRECERTIFICATES001 // HTTPS certificate APIs are experimental
#pragma warning disable ASPIRECONNECT001 // The emulator declares how to reach its gateway from the host.

using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.CosmosDB;
using Azure.Provisioning;
using Azure.Provisioning.CosmosDB;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.KeyVault;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting;

/// <summary>
/// Extension methods for adding Azure Cosmos DB resources to the application model.
/// </summary>
public static class AzureCosmosExtensions
{
    private const string EmulatorHealthEndpointName = "emulatorhealth";

    /// <summary>
    /// Adds an Azure Cosmos DB connection to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBResource> AddAzureCosmosDB(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var resource = new AzureCosmosDBResource(name, ConfigureCosmosDBInfrastructure);
        return builder.AddResource(resource)
            .WithIconName("DatabaseMultiple")
            .WithAnnotation(new DefaultRoleAssignmentsAnnotation(new HashSet<RoleDefinition>()));
    }

    /// <summary>
    /// Configures an Azure Cosmos DB resource to be emulated using the Azure Cosmos DB Linux-based (vNext) emulator with the NoSQL API. This resource requires an <see cref="AzureCosmosDBResource"/> to be added to the application model.
    /// For more information on the Azure Cosmos DB emulator, see <a href="https://learn.microsoft.com/azure/cosmos-db/emulator-linux"></a>.
    /// </summary>
    /// <ats-summary>Configures the Azure Cosmos DB resource to run using the local Linux-based (vNext) emulator</ats-summary>
    /// <param name="builder">The Azure Cosmos DB resource builder.</param>
    /// <param name="configureContainer">Callback that exposes underlying container used for emulation to allow for customization.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This version of the package defaults to the <inheritdoc cref="CosmosDBEmulatorContainerImageTags.Tag"/> tag of the <inheritdoc cref="CosmosDBEmulatorContainerImageTags.Registry"/>/<inheritdoc cref="CosmosDBEmulatorContainerImageTags.Image"/> container image.
    /// </remarks>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureCosmosDBResource> RunAsEmulator(this IResourceBuilder<AzureCosmosDBResource> builder, Action<IResourceBuilder<AzureCosmosDBEmulatorResource>>? configureContainer = null)
        => RunAsEmulator(builder, configureContainer, useVNext: true);

    /// <summary>
    /// Configures an Azure Cosmos DB resource to be emulated using the Azure Cosmos DB Linux-based (vNext) emulator with the NoSQL API.
    /// </summary>
    /// <ats-summary>Configures the Azure Cosmos DB resource to run using the local Linux-based (vNext) emulator. Use runAsEmulator instead.</ats-summary>
    /// <param name="builder">The Azure Cosmos DB resource builder.</param>
    /// <param name="configureContainer">Callback that exposes underlying container used for emulation to allow for customization.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    [Obsolete($"Use {nameof(RunAsEmulator)} instead.")]
    public static IResourceBuilder<AzureCosmosDBResource> RunAsPreviewEmulator(this IResourceBuilder<AzureCosmosDBResource> builder, Action<IResourceBuilder<AzureCosmosDBEmulatorResource>>? configureContainer = null)
        => RunAsEmulator(builder, configureContainer);

    /// <summary>
    /// Configures an Azure Cosmos DB resource to be emulated using the classic Azure Cosmos DB emulator with the NoSQL API. This resource requires an <see cref="AzureCosmosDBResource"/> to be added to the application model.
    /// For more information on the Azure Cosmos DB emulator, see <a href="https://learn.microsoft.com/azure/cosmos-db/emulator#authentication"></a>.
    /// </summary>
    /// <ats-summary>Configures the Azure Cosmos DB resource to run using the classic emulator</ats-summary>
    /// <param name="builder">The Azure Cosmos DB resource builder.</param>
    /// <param name="configureContainer">Callback that exposes underlying container used for emulation to allow for customization.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// When using the classic Azure Cosmos DB emulator, the container requires a TLS/SSL certificate.
    /// For more information, see <a href="https://learn.microsoft.com/azure/cosmos-db/how-to-develop-emulator?tabs=docker-linux#export-the-emulators-tlsssl-certificate"></a>.
    /// This version of the package defaults to the <inheritdoc cref="CosmosDBEmulatorContainerImageTags.ClassicTag"/> tag of the <inheritdoc cref="CosmosDBEmulatorContainerImageTags.Registry"/>/<inheritdoc cref="CosmosDBEmulatorContainerImageTags.Image"/> container image.
    /// </remarks>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureCosmosDBResource> RunAsClassicEmulator(this IResourceBuilder<AzureCosmosDBResource> builder, Action<IResourceBuilder<AzureCosmosDBEmulatorResource>>? configureContainer = null)
        => RunAsEmulator(builder, configureContainer, useVNext: false);

    private static IResourceBuilder<AzureCosmosDBResource> RunAsEmulator(this IResourceBuilder<AzureCosmosDBResource> builder, Action<IResourceBuilder<AzureCosmosDBEmulatorResource>>? configureContainer, bool useVNext)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        builder.Resource.IsVNextEmulator = useVNext;

        // Mark this resource as an emulator for consistent resource identification and tooling support
        builder.WithAnnotation(new EmulatorResourceAnnotation());

        var scheme = useVNext ? "http" : null;
        builder.WithEndpoint(name: "emulator", scheme: scheme, targetPort: 8081)
               .WithAnnotation(new ContainerImageAnnotation
               {
                   Registry = CosmosDBEmulatorContainerImageTags.Registry,
                   Image = CosmosDBEmulatorContainerImageTags.Image,
                   Tag = useVNext ? CosmosDBEmulatorContainerImageTags.Tag : CosmosDBEmulatorContainerImageTags.ClassicTag
               });

        CosmosClient? cosmosClient = null;
        builder.OnConnectionStringAvailable(async (cosmosDb, @event, ct) =>
        {
            var connectionString = await cosmosDb.ConnectionStringExpression.GetValueAsync(
                ValueProviderContext.ForHost(builder.ApplicationBuilder.ExecutionContext, cosmosDb), ct).ConfigureAwait(false);

            if (connectionString == null)
            {
                throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{builder.Resource.Name}' resource but the connection string was null.");
            }

            cosmosClient = CreateCosmosClient(connectionString);
        })
        .OnResourceReady(async (cosmosDb, @event, ct) =>
        {
            if (cosmosClient is null)
            {
                throw new InvalidOperationException("CosmosClient is not initialized.");
            }

            await cosmosClient.ReadAccountAsync().WaitAsync(ct).ConfigureAwait(false);

            foreach (var database in cosmosDb.Databases)
            {
                var db = (await cosmosClient.CreateDatabaseIfNotExistsAsync(database.DatabaseName, cancellationToken: ct).ConfigureAwait(false)).Database;

                foreach (var container in database.Containers)
                {
                    var containerProperties = container.ContainerProperties;

                    await db.CreateContainerIfNotExistsAsync(containerProperties, cancellationToken: ct).ConfigureAwait(false);
                }
            }
        });

        if (useVNext)
        {
            builder.WithHttpEndpoint(name: EmulatorHealthEndpointName, targetPort: 8080)
                .WithEndpoint(EmulatorHealthEndpointName, e => e.ExcludeReferenceEndpoint = true)
                .WithHttpHealthCheck(endpointName: EmulatorHealthEndpointName, path: "/ready")
                .WithUrlForEndpoint(EmulatorHealthEndpointName, u => u.DisplayLocation = UrlDisplayLocation.DetailsOnly);

            // Configure the vNext emulator to use an Aspire-managed HTTPS certificate.
            // Use a surrogate builder since AzureCosmosDBResource doesn't implement IResourceWithEnvironment/IResourceWithArgs
            // but AzureCosmosDBEmulatorResource (which extends ContainerResource) does. The surrogate's Annotations
            // delegate to the inner resource, so the annotation ends up on the correct resource.
            var emulatorSurrogate = new AzureCosmosDBEmulatorResource(builder.Resource);
            var emulatorSurrogateBuilder = builder.ApplicationBuilder.CreateResourceBuilder(emulatorSurrogate);

            // Wire the Aspire dashboard's OTLP endpoint into the emulator and tell the emulator to use it.
            // WithOtlpExporter injects the OTLP endpoint address; ENABLE_OTLP_EXPORTER activates the
            // emulator's built-in exporter so it forwards its own traces and metrics to that endpoint.
            emulatorSurrogateBuilder.WithOtlpExporter()
                .WithEnvironment("ENABLE_OTLP_EXPORTER", "true");

            // The vNext image enables the Data Explorer by default (ENABLE_EXPLORER=true). That runs an
            // otherwise-unused Node process and, because the emulator's readiness probe is
            // "ready = postgres && gateway && (explorer || !ENABLE_EXPLORER)" (the vNext emulator uses
            // PostgreSQL internally as its storage engine), it makes /ready wait on the explorer even when
            // it is never exposed. Disable it by default; WithDataExplorer re-enables it later through
            // configureContainer (environment callbacks are last-write-wins).
            emulatorSurrogateBuilder.WithEnvironment("ENABLE_EXPLORER", "false");

            // VNext cosmosdb sets a default CERT_SECRET environment variable for the default emulator certificate and we can't
            // remove it, so we need to provide "some" secret value to avoid issues with our provided certificate. This simply sets the
            // dev cert used by cosmos to have a stable passphrase. Users can override by calling `WithHttpsDeveloperCertificate` again
            // with a custom passphrase (or with a passphrase omitted).
            var password = ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder.ApplicationBuilder, $"{builder.Resource.Name}-certificate-passphrase");
            emulatorSurrogateBuilder.WithHttpsDeveloperCertificate(password: builder.ApplicationBuilder.CreateResourceBuilder(password));

            emulatorSurrogateBuilder.WithHttpsCertificateConfiguration(ctx =>
            {
                // Enable HTTPS for both the emulator endpoint and the data explorer endpoint (if enabled) by setting environment variables used by the emulator to configure its certificate.
                ctx.EnvironmentVariables["PROTOCOL"] = "https";
                ctx.EnvironmentVariables["EXPLORER_PROTOCOL"] = "https";
                ctx.EnvironmentVariables["CERT_PATH"] = ctx.PfxPath;
                if (ctx.Password is not null)
                {
                    ctx.EnvironmentVariables["CERT_SECRET"] = ctx.Password;
                }

                return Task.CompletedTask;
            });

            emulatorSurrogateBuilder.WithCertificateTrustConfiguration(ctx =>
            {
                ctx.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = ctx.CertificateBundlePath;

                return Task.CompletedTask;
            });

            // Switch the emulator endpoint from HTTP to HTTPS when a certificate is available.
            // The connection string and URI expressions use EndpointProperty.Url which will
            // automatically reflect the updated scheme.
            builder.SubscribeHttpsEndpointsUpdate(ctx =>
            {
                builder.WithEndpoint("emulator", ep =>
                {
                    ep.UriScheme = "https";
                });
            });

            // The emulator image has no client. Its gateway serves HTTPS on the documented HTTP port once Aspire
            // provides a certificate, so the command uses the endpoint URL, which reflects the current scheme. curl
            // verifies that certificate against the host's trust store, not the trust configured in the container. The
            // command keeps verification on rather than passing -k; the note tells users how to supply a certificate
            // the host does not trust, such as a custom self-signed one from WithHttpsCertificate. Keep the note within
            // 256 characters: the MCP resource listing truncates longer descriptive text.
            builder.WithDefaultConnectCommandLine(
                "curl",
                ConnectCommandLineLocation.Host,
                ReferenceExpression.Create($"curl -sS {builder.Resource.GetEndpoint("emulator")}/"),
                append: "<curl options>, for example -i",
                note: "Reaches the emulator gateway. If the host does not trust its HTTPS certificate, such as a custom self-signed one, append --cacert <certificate file>. Data requests need signed authorization headers, so use an SDK or the Data Explorer to query data.");
        }
        else
        {
            var healthCheckKey = $"{builder.Resource.Name}_check";
            builder.ApplicationBuilder.Services.AddHealthChecks().AddAzureCosmosDB(
                sp => cosmosClient ?? throw new InvalidOperationException("CosmosClient is not initialized."),
                name: healthCheckKey
            );

            builder.WithHealthCheck(healthCheckKey);
        }

        if (configureContainer != null)
        {
            var surrogate = new AzureCosmosDBEmulatorResource(builder.Resource);
            var surrogateBuilder = builder.ApplicationBuilder.CreateResourceBuilder(surrogate);
            configureContainer(surrogateBuilder);
        }

        return builder;
    }

    // Creates a CosmosClient from a connection string or an absolute account endpoint URI.
    // Internal (rather than a local function) so it can be unit-tested directly: the emulator code path
    // always passes an emulator connection string, so the absolute-URI and non-emulator branches would
    // otherwise be unreachable from tests.
    internal static CosmosClient CreateCosmosClient(string connectionString)
    {
        var clientOptions = new CosmosClientOptions();
        clientOptions.CosmosClientTelemetryOptions.DisableDistributedTracing = true;

        if (Uri.TryCreate(connectionString, UriKind.Absolute, out var uri))
        {
            return new CosmosClient(uri.OriginalString, AzureCredentialHelper.CreateDefaultAzureCredential(), clientOptions);
        }
        else
        {
            if (CosmosUtils.IsEmulatorConnectionString(connectionString))
            {
                clientOptions.ConnectionMode = ConnectionMode.Gateway;
                clientOptions.LimitToEndpoint = true;
            }

            return new CosmosClient(connectionString, clientOptions);
        }
    }

    /// <summary>
    /// Adds a named volume for the data folder to an Azure Cosmos DB emulator resource.
    /// </summary>
    /// <param name="builder">The builder for the <see cref="AzureCosmosDBEmulatorResource"/>.</param>
    /// <param name="name">The name of the volume. Defaults to an auto-generated name based on the application and resource names.</param>
    /// <returns>A builder for the <see cref="AzureCosmosDBEmulatorResource"/>.</returns>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBEmulatorResource> WithDataVolume(this IResourceBuilder<AzureCosmosDBEmulatorResource> builder, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var isVNext = builder.Resource.InnerResource.IsVNextEmulator;

        // The vNext (Linux-based) emulator persists to /data and turns on persistence implicitly when a
        // volume is mounted there; it does not read AZURE_COSMOS_EMULATOR_ENABLE_DATA_PERSISTENCE (that
        // variable is only honored by the classic emulator, which persists to /tmp/cosmos/appdata).
        var dataPath = isVNext ? "/data" : "/tmp/cosmos/appdata";

        if (!isVNext)
        {
            builder.WithEnvironment("AZURE_COSMOS_EMULATOR_ENABLE_DATA_PERSISTENCE", "true");
        }

        return builder.WithVolume(name ?? VolumeNameGenerator.Generate(builder, "data"), dataPath, isReadOnly: false);
    }

    /// <summary>
    /// Configures the gateway port for the Azure Cosmos DB emulator.
    /// </summary>
    /// <param name="builder">Builder for the Cosmos emulator container</param>
    /// <param name="port">Host port to bind to the emulator gateway port.</param>
    /// <returns>Cosmos emulator resource builder.</returns>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBEmulatorResource> WithGatewayPort(this IResourceBuilder<AzureCosmosDBEmulatorResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint("emulator", endpoint =>
        {
            endpoint.Port = port;
        });
    }

    /// <summary>
    /// Configures the partition count for the Azure Cosmos DB emulator.
    /// </summary>
    /// <param name="builder">Builder for the Cosmos emulator container</param>
    /// <param name="count">Desired partition count.</param>
    /// <returns>Cosmos emulator resource builder.</returns>
    /// <remarks>Not calling this method will result in the default of 10 partitions. The actual started partitions is always one more than specified.
    /// See <a href="https://learn.microsoft.com/azure/cosmos-db/emulator-windows-arguments#change-the-number-of-default-containers">this documentation</a> about setting the partition count.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBEmulatorResource> WithPartitionCount(this IResourceBuilder<AzureCosmosDBEmulatorResource> builder, int count)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Resource.InnerResource.IsVNextEmulator)
        {
            throw new NotSupportedException($"'{nameof(WithPartitionCount)}' does not work when using the Linux-based (vNext) Azure Cosmos DB emulator.");
        }

        if (count < 1 || count > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be between 1 and 250.");
        }

        return builder.WithEnvironment("AZURE_COSMOS_EMULATOR_PARTITION_COUNT", count.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Adds a database to the associated Cosmos DB account resource.
    /// </summary>
    /// <param name="builder">AzureCosmosDB resource builder.</param>
    /// <param name="databaseName">Name of database.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use <see cref="AddCosmosDatabase"/> instead.</remarks>
    [AspireExportIgnore(Reason = "Obsolete API with incorrect return type. Use AddCosmosDatabase instead.")]
    [Obsolete($"This method is obsolete because it has the wrong return type and will be removed in a future version. Use {nameof(AddCosmosDatabase)} instead to add a Cosmos DB database.")]
    public static IResourceBuilder<AzureCosmosDBResource> AddDatabase(this IResourceBuilder<AzureCosmosDBResource> builder, string databaseName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(databaseName);

        builder.AddCosmosDatabase(databaseName);

        return builder;
    }

    /// <summary>
    /// Adds a database to the associated Cosmos DB account resource.
    /// </summary>
    /// <param name="builder">AzureCosmosDB resource builder.</param>
    /// <param name="name">The name of the database resource.</param>
    /// <param name="databaseName">The name of the database. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBDatabaseResource> AddCosmosDatabase(this IResourceBuilder<AzureCosmosDBResource> builder, [ResourceName] string name, string? databaseName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Use the resource name as the database name if it's not provided
        databaseName ??= name;

        var database = new AzureCosmosDBDatabaseResource(name, databaseName, builder.Resource);
        builder.Resource.Databases.Add(database);

        return builder.ApplicationBuilder.AddResource(database)
            .WithIconName("Database");
    }

    /// <summary>
    /// Adds a container to the associated Cosmos DB database resource.
    /// </summary>
    /// <param name="builder">CosmosDBDatabase resource builder.</param>
    /// <param name="name">Name of container resource.</param>
    /// <param name="partitionKeyPath">Partition key path for the container.</param>
    /// <param name="containerName">The name of the container. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addContainer dispatcher export.")]
    public static IResourceBuilder<AzureCosmosDBContainerResource> AddContainer(this IResourceBuilder<AzureCosmosDBDatabaseResource> builder, [ResourceName] string name, string partitionKeyPath, string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(partitionKeyPath);

        // Use the resource name as the container name if it's not provided
        containerName ??= name;

        var container = new AzureCosmosDBContainerResource(name, containerName, partitionKeyPath, builder.Resource);
        builder.Resource.Containers.Add(container);

        return builder.ApplicationBuilder.AddResource(container)
            .WithIconName("Box");
    }

    /// <summary>
    /// Adds an Azure Cosmos DB container resource
    /// </summary>
    [AspireExport("addContainer")]
    internal static IResourceBuilder<AzureCosmosDBContainerResource> AddContainerForPolyglot(
        this IResourceBuilder<AzureCosmosDBDatabaseResource> builder,
        [ResourceName] string name,
        [AspireUnion(typeof(string), typeof(IEnumerable<string>))] object partitionKeyPaths,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(partitionKeyPaths);

        return partitionKeyPaths switch
        {
            string partitionKeyPath => builder.AddContainer(name, partitionKeyPath, containerName),
            IEnumerable<string> partitionKeyPathCollection => builder.AddContainer(name, partitionKeyPathCollection, containerName),
            _ => throw new ArgumentException("Partition key paths must be a string or a string collection.", nameof(partitionKeyPaths))
        };
    }

    /// <summary>
    /// Adds a container to the associated Cosmos DB database resource with hierarchical partition keys.
    /// </summary>
    /// <param name="builder">CosmosDBDatabase resource builder.</param>
    /// <param name="name">Name of container resource.</param>
    /// <param name="partitionKeyPaths">Hierarchical partition key paths for the container.</param>
    /// <param name="containerName">The name of the container. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addContainer dispatcher export.")]
    public static IResourceBuilder<AzureCosmosDBContainerResource> AddContainer(this IResourceBuilder<AzureCosmosDBDatabaseResource> builder, [ResourceName] string name, IEnumerable<string> partitionKeyPaths, string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(partitionKeyPaths);
        var partitionKeyPathsArray = partitionKeyPaths.ToArray();
        if (partitionKeyPathsArray.Length == 0)
        {
            throw new ArgumentException("At least one partition key path should be provided.", nameof(partitionKeyPaths));
        }

        if (partitionKeyPathsArray.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException("Partition key paths cannot contain null or empty strings.", nameof(partitionKeyPaths));
        }

        // Use the resource name as the container name if it's not provided
        containerName ??= name;

        var container = new AzureCosmosDBContainerResource(name, containerName, partitionKeyPaths, builder.Resource);

        builder.Resource.Containers.Add(container);

        return builder.ApplicationBuilder.AddResource(container)
            .WithIconName("Box");
    }

    /// <summary>
    /// Configures the Azure Cosmos DB resource to be deployed use the default SKU provided by Azure.
    /// </summary>
    /// <param name="builder">The builder for the Azure Cosmos DB resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBResource> WithDefaultAzureSku(this IResourceBuilder<AzureCosmosDBResource> builder)
    {
        builder.Resource.UseDefaultAzureSku = true;
        return builder;
    }

    /// <summary>
    /// Configures the Azure Cosmos DB Linux-based (vNext) emulator to expose the Data Explorer endpoint.
    /// </summary>
    /// <param name="builder">Builder for the Cosmos emulator container</param>
    /// <param name="port">Optional host port to bind the Data Explorer to.</param>
    /// <returns>Cosmos emulator resource builder.</returns>
    /// <remarks>
    /// The separate Data Explorer endpoint configured by this method is only available with <see cref="RunAsEmulator(IResourceBuilder{AzureCosmosDBResource}, Action{IResourceBuilder{AzureCosmosDBEmulatorResource}})"/>.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureCosmosDBEmulatorResource> WithDataExplorer(this IResourceBuilder<AzureCosmosDBEmulatorResource> builder, int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!builder.Resource.InnerResource.IsVNextEmulator)
        {
            throw new NotSupportedException($"The Data Explorer endpoint is only available when using the Linux-based (vNext) Azure Cosmos DB emulator. Call '{nameof(RunAsEmulator)}' instead.");
        }

        // The vNext image enables the Data Explorer by default, but set ENABLE_EXPLORER explicitly so that
        // exposing this endpoint does not silently depend on the image's default remaining "true".
        builder.WithEnvironment("ENABLE_EXPLORER", "true");

        const string dataExplorerEndpointName = "data-explorer";

        var result = builder.WithEndpoint(endpointName: dataExplorerEndpointName, endpoint =>
            {
                endpoint.UriScheme = "http";
                endpoint.TargetPort = 1234;
                endpoint.Port = port;
            })
            .WithUrlForEndpoint(dataExplorerEndpointName, c =>
            {
                c.DisplayText = "Manage";
                c.DisplayOrder = 1;
            });

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            builder.SubscribeHttpsEndpointsUpdate(ctx =>
            {
                builder.WithEndpoint(dataExplorerEndpointName, ep =>
                {
                    ep.UriScheme = "https";
                });
            });
        }

        return result;
    }

    /// <summary>
    /// Configures the resource to use access key authentication with Azure Cosmos DB.
    /// </summary>
    /// <param name="builder">The Azure Cosmos DB resource builder.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> builder.</returns>
    /// <remarks>
    /// <example>
    /// The following example creates an Azure Cosmos DB resource that uses access key authentication.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var cosmosdb = builder.AddAzureCosmosDB("cache")
    ///     .WithAccessKeyAuthentication();
    ///
    /// builder.AddDotnetProject("productservice", "../ProductService/ProductService.csproj")
    ///     .WithReference(cosmosdb);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withAccessKeyAuthentication dispatcher export.")]
    public static IResourceBuilder<AzureCosmosDBResource> WithAccessKeyAuthentication(this IResourceBuilder<AzureCosmosDBResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var kv = builder.ApplicationBuilder.AddAzureKeyVault($"{builder.Resource.Name}-kv")
                                           .WithParentRelationship(builder.Resource);

        // remove the KeyVault from the model if the emulator is used during run mode.
        // need to do this later in case builder becomes an emulator after this method is called.
        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            builder.ApplicationBuilder.OnBeforeStart((data, _) =>
            {
                if (builder.Resource.IsEmulator)
                {
                    data.Model.Resources.Remove(kv.Resource);
                }
                return Task.CompletedTask;
            });
        }

        return builder.WithAccessKeyAuthentication(kv);
    }

    /// <summary>
    /// Configures Azure Cosmos DB to use access key authentication
    /// </summary>
    [AspireExport("withAccessKeyAuthentication")]
    internal static IResourceBuilder<AzureCosmosDBResource> WithAccessKeyAuthenticationForPolyglot(
        this IResourceBuilder<AzureCosmosDBResource> builder,
        IResourceBuilder<IAzureKeyVaultResource>? keyVaultBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return keyVaultBuilder is null
            ? builder.WithAccessKeyAuthentication()
            : builder.WithAccessKeyAuthentication(keyVaultBuilder);
    }

    /// <summary>
    /// Configures the resource to use access key authentication with Azure Cosmos DB.
    /// </summary>
    /// <param name="builder">The Azure Cosmos DB resource builder.</param>
    /// <param name="keyVaultBuilder">The Azure Key Vault resource builder where the connection string used to connect to this AzureCosmosDBResource will be stored.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> builder.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withAccessKeyAuthentication dispatcher export.")]
    public static IResourceBuilder<AzureCosmosDBResource> WithAccessKeyAuthentication(this IResourceBuilder<AzureCosmosDBResource> builder, IResourceBuilder<IAzureKeyVaultResource> keyVaultBuilder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var azureResource = builder.Resource;
        azureResource.ConnectionStringSecretOutput = keyVaultBuilder.Resource.GetSecret($"connectionstrings--{azureResource.Name}");
        azureResource.PrimaryAccessKeySecretOutput = keyVaultBuilder.Resource.GetSecret($"primaryaccesskey--{azureResource.Name}");

        // Set the secret owner to this resource
        azureResource.ConnectionStringSecretOutput.SecretOwner = azureResource;
        azureResource.PrimaryAccessKeySecretOutput.SecretOwner = azureResource;

        // remove role assignment annotations when using access key authentication so an empty roles bicep module isn't generated
        var roleAssignmentAnnotations = azureResource.Annotations.OfType<DefaultRoleAssignmentsAnnotation>().ToArray();
        foreach (var annotation in roleAssignmentAnnotations)
        {
            azureResource.Annotations.Remove(annotation);
        }

        return builder;
    }

    private static void ConfigureCosmosDBInfrastructure(AzureResourceInfrastructure infrastructure)
    {
        var azureResource = (AzureCosmosDBResource)infrastructure.AspireResource;
        bool disableLocalAuth = !azureResource.UseAccessKeyAuthentication;

        // Check if this CosmosDB has a private endpoint (via annotation)
        var hasPrivateEndpoint = azureResource.HasAnnotationOfType<PrivateEndpointTargetAnnotation>();
        var isSecuredByPerimeter = azureResource.HasAnnotationOfType<NetworkSecurityPerimeterEnforcedAnnotation>();

        var cosmosAccount = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(infrastructure,
            (identifier, name) =>
            {
                var resource = CosmosDBAccount.FromExisting(identifier);
                resource.Name = name;
                return resource;
            },
            (infrastructure) =>
            {
                var account = new CosmosDBAccount(infrastructure.AspireResource.GetBicepIdentifier())
                {
                    Kind = CosmosDBAccountKind.GlobalDocumentDB,
                    Capabilities = azureResource.UseDefaultAzureSku ? [] : new BicepList<CosmosDBAccountCapability>
                    {
                        new CosmosDBAccountCapability { Name = CosmosConstants.EnableServerlessCapability }
                    },
                    ConsistencyPolicy = new ConsistencyPolicy()
                    {
                        DefaultConsistencyLevel = DefaultConsistencyLevel.Session
                    },
                    DatabaseAccountOfferType = CosmosDBAccountOfferType.Standard,
                    Locations =
                    {
                        new CosmosDBAccountLocation
                        {
                            LocationName = new IdentifierExpression("location"),
                            FailoverPriority = 0
                        }
                    },
                    DisableLocalAuth = disableLocalAuth,
                    Tags = { { "aspire-resource-name", infrastructure.AspireResource.Name } }
                };

                // An Enforced perimeter association secures the account by perimeter, which still allows
                // Private Link traffic. Otherwise, when using private endpoints, disable public network access.
                if (isSecuredByPerimeter)
                {
                    account.PublicNetworkAccess = CosmosDBPublicNetworkAccess.SecuredByPerimeter;
                }
                else if (hasPrivateEndpoint)
                {
                    account.PublicNetworkAccess = CosmosDBPublicNetworkAccess.Disabled;
                }

                return account;
            });

        foreach (var database in azureResource.Databases)
        {
            var cosmosSqlDatabase = new CosmosDBSqlDatabase(Infrastructure.NormalizeBicepIdentifier(database.Name))
            {
                Parent = cosmosAccount,
                Name = database.DatabaseName,
                Resource = new CosmosDBSqlDatabaseResourceInfo()
                {
                    DatabaseName = database.DatabaseName
                }
            };
            infrastructure.Add(cosmosSqlDatabase);

            foreach (var container in database.Containers)
            {
                var cosmosContainer = new CosmosDBSqlContainer(Infrastructure.NormalizeBicepIdentifier(container.Name))
                {
                    Parent = cosmosSqlDatabase,
                    Name = container.ContainerName,
                    Resource = new CosmosDBSqlContainerResourceInfo()
                    {
                        ContainerName = container.ContainerName,
                        PartitionKey = new CosmosDBContainerPartitionKey
                        {
                            Paths = [.. container.PartitionKeyPaths],
                            Kind = container.PartitionKeyPaths.Count > 1 ? CosmosDBPartitionKind.MultiHash : CosmosDBPartitionKind.Hash,
                        }
                    }
                };

                if (container.ContainerProperties.PartitionKeyDefinitionVersion is { } version)
                {
                    cosmosContainer.Resource.PartitionKey.Version = (int)version;
                }

                infrastructure.Add(cosmosContainer);
            }
        }

        if (azureResource.UseAccessKeyAuthentication)
        {
            var kvNameParam = azureResource.ConnectionStringSecretOutput.Resource.NameOutputReference.AsProvisioningParameter(infrastructure);

            var keyVault = KeyVaultService.FromExisting("keyVault");
            keyVault.Name = kvNameParam;
            infrastructure.Add(keyVault);

            var secret = new KeyVaultSecret("connectionString")
            {
                Parent = keyVault,
                Name = $"connectionstrings--{azureResource.Name}",
                Properties = new SecretProperties
                {
                    Value = BicepFunction.Interpolate($"AccountEndpoint={cosmosAccount.DocumentEndpoint};AccountKey={cosmosAccount.GetKeys().PrimaryMasterKey}")
                }
            };
            infrastructure.Add(secret);

            var primaryAccessKey = new KeyVaultSecret("primaryAccessKey")
            {
                Parent = keyVault,
                Name = $"primaryaccesskey--{azureResource.Name}",
                Properties = new SecretProperties
                {
                    Value = BicepFunction.Interpolate($"{cosmosAccount.GetKeys().PrimaryMasterKey}")
                }
            };
            infrastructure.Add(primaryAccessKey);

            foreach (var database in azureResource.Databases)
            {
                var dbSecret = new KeyVaultSecret(Infrastructure.NormalizeBicepIdentifier(database.Name + "_connectionString"))
                {
                    Parent = keyVault,
                    Name = AzureCosmosDBResource.GetKeyValueSecretName(database.Name),
                    Properties = new SecretProperties
                    {
                        Value = BicepFunction.Interpolate($"AccountEndpoint={cosmosAccount.DocumentEndpoint};AccountKey={cosmosAccount.GetKeys().PrimaryMasterKey};Database={database.DatabaseName}")
                    }
                };
                infrastructure.Add(dbSecret);

                foreach (var container in database.Containers)
                {
                    var containerSecret = new KeyVaultSecret(Infrastructure.NormalizeBicepIdentifier(container.Name + "_connectionString"))
                    {
                        Parent = keyVault,
                        Name = AzureCosmosDBResource.GetKeyValueSecretName(container.Name),
                        Properties = new SecretProperties
                        {
                            Value = BicepFunction.Interpolate($"AccountEndpoint={cosmosAccount.DocumentEndpoint};AccountKey={cosmosAccount.GetKeys().PrimaryMasterKey};Database={database.DatabaseName};Container={container.ContainerName}")
                        }
                    };
                    infrastructure.Add(containerSecret);
                }
            }
        }
        else
        {
            // use managed identity

            infrastructure.Add(new ProvisioningOutput("connectionString", typeof(string))
            {
                Value = cosmosAccount.DocumentEndpoint.ToBicepExpression()
            });
        }

        // We need to output name to externalize role assignments.
        infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = cosmosAccount.Name.ToBicepExpression() });

        // Output the resource id for private endpoint support.
        infrastructure.Add(new ProvisioningOutput("id", typeof(string)) { Value = cosmosAccount.Id.ToBicepExpression() });
    }

    internal static void AddContributorRoleAssignment(AzureResourceInfrastructure infra, CosmosDBAccount cosmosAccount, BicepValue<Guid> principalId)
    {
        var roleDefinition = CosmosDBSqlRoleDefinition_Derived.FromExisting(cosmosAccount.BicepIdentifier + "_roleDefinition");
        roleDefinition.Parent = cosmosAccount;
        roleDefinition.NameOverride = "00000000-0000-0000-0000-000000000002"; // data plane contributor role
        infra.Add(roleDefinition);

        infra.Add(new CosmosDBSqlRoleAssignment_Derived(cosmosAccount.BicepIdentifier + "_roleAssignment")
        {
            NameOverride = BicepFunction.CreateGuid(principalId, roleDefinition.Id, cosmosAccount.Id),
            Parent = cosmosAccount,
            Scope = cosmosAccount.Id,
            RoleDefinitionId = roleDefinition.Id,
            PrincipalId = principalId
        });
    }
}

// The following classes are working around https://github.com/Azure/azure-sdk-for-net/issues/47979 and can be removed once the issue is fixed.

internal class CosmosDBSqlRoleDefinition_Derived : CosmosDBSqlRoleDefinition
{
    private BicepValue<string>? _nameOverride;

    public CosmosDBSqlRoleDefinition_Derived(string name) : base(name)
    {
    }

    public static CosmosDBSqlRoleDefinition_Derived FromExisting(string bicepIdentifier)
    {
        return new CosmosDBSqlRoleDefinition_Derived(bicepIdentifier)
        {
            IsExistingResource = true
        };
    }

    public BicepValue<string> NameOverride
    {
        get
        {
            Initialize();
            return _nameOverride!;
        }
        set
        {
            Initialize();
            _nameOverride!.Assign(value);
        }
    }

    protected override void DefineProvisionableProperties()
    {
        base.DefineProvisionableProperties();

        _nameOverride = DefineProperty<string>("Name", new string[1] { "name" });
    }
}

internal class CosmosDBSqlRoleAssignment_Derived : CosmosDBSqlRoleAssignment
{
    private BicepValue<string>? _nameOverride;

    public CosmosDBSqlRoleAssignment_Derived(string name) : base(name)
    {
    }

    public BicepValue<string> NameOverride
    {
        get
        {
            Initialize();
            return _nameOverride!;
        }
        set
        {
            Initialize();
            _nameOverride!.Assign(value);
        }
    }

    protected override void DefineProvisionableProperties()
    {
        base.DefineProvisionableProperties();

        _nameOverride = DefineProperty<string>("Name", new string[1] { "name" });
    }
}
