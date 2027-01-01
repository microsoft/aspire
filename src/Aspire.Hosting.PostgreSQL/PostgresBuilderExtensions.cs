// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRETERMINAL001
#pragma warning disable ASPIREPERSISTENCE001 // Persistence annotation APIs are experimental.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Postgres;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding PostgreSQL resources to an <see cref="IDistributedApplicationBuilder"/>.
/// </summary>
public static partial class PostgresBuilderExtensions
{
    private const string UserEnvVarName = "POSTGRES_USER";
    private const string PasswordEnvVarName = "POSTGRES_PASSWORD";
    private const string PostgresMcpDatabaseUriEnvVarName = "DATABASE_URI";
    private const string InitDbArgs = "--auth-host=scram-sha-256 --auth-local=scram-sha-256";

    /// <summary>
    /// Adds a PostgreSQL resource to the application model. A container is used for local development.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="userName">The parameter used to provide the user name for the PostgreSQL resource. If <see langword="null"/> a default value will be used.</param>
    /// <param name="password">The parameter used to provide the administrator password for the PostgreSQL resource. If <see langword="null"/> a random password will be generated.</param>
    /// <param name="port">The host port used when launching the container. If null a random port will be assigned.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This resource includes built-in health checks. When this resource is referenced as a dependency
    /// using the <see cref="ResourceBuilderExtensions.WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/>
    /// extension method then the dependent resource will wait until the Postgres resource is able to service
    /// requests.
    /// </para>
    /// This version of the package defaults to the <inheritdoc cref="PostgresContainerImageTags.Tag"/> tag of the <inheritdoc cref="PostgresContainerImageTags.Image"/> container image.
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> AddPostgres(this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource>? userName = null,
        IResourceBuilder<ParameterResource>? password = null,
        int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var passwordParameter = password?.Resource ?? ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, $"{name}-password");

        var postgresServer = new PostgresServerResource(name, userName?.Resource, passwordParameter);

        string? connectionString = null;

        builder.Eventing.Subscribe<ConnectionStringAvailableEvent>(postgresServer, async (@event, ct) =>
        {
            connectionString = await postgresServer.GetConnectionStringAsync(
                ValueProviderContext.ForHost(builder.ExecutionContext, postgresServer), ct).ConfigureAwait(false);

            if (connectionString == null)
            {
                throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{postgresServer.Name}' resource but the connection string was null.");
            }
        });

        builder.Eventing.Subscribe<ResourceReadyEvent>(postgresServer, async (@event, ct) =>
        {
            if (connectionString is null)
            {
                throw new DistributedApplicationException($"ResourceReadyEvent was published for the '{postgresServer.Name}' resource but the connection string was null.");
            }

            // Non-database scoped connection string
            using var npgsqlConnection = new NpgsqlConnection(connectionString + ";Database=postgres;");

            await npgsqlConnection.OpenAsync(ct).ConfigureAwait(false);

            if (npgsqlConnection.State != System.Data.ConnectionState.Open)
            {
                throw new InvalidOperationException($"Could not open connection to '{postgresServer.Name}'");
            }

            foreach (var name in postgresServer.Databases.Keys)
            {
                if (builder.Resources.FirstOrDefault(n => string.Equals(n.Name, name, StringComparisons.ResourceName)) is PostgresDatabaseResource postgreDatabase)
                {
                    await CreateDatabaseAsync(npgsqlConnection, postgreDatabase, @event.Services, ct).ConfigureAwait(false);
                }
            }
        });

        var healthCheckKey = $"{name}_check";
        builder.Services.AddHealthChecks().AddNpgSql(sp => connectionString ?? throw new InvalidOperationException("Connection string is unavailable"), name: healthCheckKey, configure: (connection) =>
        {
            // HACK: The Npgsql client defaults to using the username in the connection string if the database is not specified. Here
            //       we override this default behavior because we are working with a non-database scoped connection string. The Aspirified
            //       package doesn't have to deal with this because it uses a datasource from DI which doesn't have this issue:
            //
            //       https://github.com/npgsql/npgsql/blob/c3b31c393de66a4b03fba0d45708d46a2acb06d2/src/Npgsql/NpgsqlConnection.cs#L445
            //
            connection.ConnectionString += ";Database=postgres;";
        });

        return builder.AddResource(postgresServer)
                      .WithEndpoint(port: port, targetPort: 5432, name: PostgresServerResource.PrimaryEndpointName) // Internal port is always 5432.
                      .WithImage(PostgresContainerImageTags.Image, PostgresContainerImageTags.Tag)
                      .WithImageRegistry(PostgresContainerImageTags.Registry)
                      .WithIconName("DatabaseMultiple")
                      .WithEnvironment("POSTGRES_HOST_AUTH_METHOD", "scram-sha-256")
                      .WithEnvironment(context =>
                      {
                          // initdb fsyncs the whole data directory before the server starts. When the data
                          // directory is discarded with the container, that durability buys nothing and
                          // roughly doubles the time until the server accepts connections.
                          context.EnvironmentVariables["POSTGRES_INITDB_ARGS"] = context.ExecutionContext.IsRunMode
                              ? new InitDbArgsValueProvider(postgresServer, context.EnvironmentVariables)
                              : InitDbArgs;
                      })
                      .WithEnvironment(context =>
                      {
                          context.EnvironmentVariables[UserEnvVarName] = postgresServer.UserNameReference;
                          context.EnvironmentVariables[PasswordEnvVarName] = postgresServer.PasswordParameter;
                      })
                      .WithHealthCheck(healthCheckKey);
    }

    /// <summary>
    /// Adds a REPL command that opens an authenticated PostgreSQL shell in the dashboard terminal dock.
    /// </summary>
    /// <param name="builder">The PostgreSQL server resource builder.</param>
    /// <returns>The resource builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    /// <remarks>
    /// This command is opt-in and available only in run mode. Dashboard users who can execute resource commands
    /// can run commands with the resource's configured credentials. Enable it only for trusted dashboard users,
    /// especially when sharing the dashboard through a tunnel or remote development environment.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.AddPostgres("postgres").WithRepl();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithRepl(this IResourceBuilder<PostgresServerResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithReplCommand(ct => CreateReplOptionsAsync(builder.Resource, ct));
    }

    internal static async Task<TerminalLaunchOptions> CreateReplOptionsAsync(PostgresServerResource resource, CancellationToken cancellationToken)
    {
        var port = resource.PrimaryEndpoint.TargetPort ?? throw new DistributedApplicationException("The PostgreSQL REPL port is not available.");
        var username = await resource.UserNameReference.GetValueAsync(cancellationToken).ConfigureAwait(false);
        var password = await resource.PasswordParameter.GetValueAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            throw new DistributedApplicationException("The PostgreSQL REPL credentials are not available.");
        }

        return new TerminalLaunchOptions
        {
            Title = $"psql ({resource.Name})",
            Executable = "psql",
            Arguments = ["--username", username, "--dbname", "postgres", "--no-password", "--port", port.ToString(CultureInfo.InvariantCulture)],
            EnvironmentVariables = { ["PGPASSWORD"] = password }
        };
    }

    /// <summary>
    /// Adds a PostgreSQL database to the application model.
    /// </summary>
    /// <param name="builder">The PostgreSQL server resource builder.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="databaseName">The name of the database. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This resource includes built-in health checks. When this resource is referenced as a dependency
    /// using the <see cref="ResourceBuilderExtensions.WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/>
    /// extension method then the dependent resource will wait until the Postgres database is available.
    /// </para>
    /// <para>
    /// Note that calling <see cref="AddDatabase(IResourceBuilder{PostgresServerResource}, string, string?)"/>
    /// will result in the database being created on the Postgres server when the server becomes ready.
    /// The database creation happens automatically as part of the resource lifecycle.
    /// </para>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<PostgresDatabaseResource> AddDatabase(this IResourceBuilder<PostgresServerResource> builder, [ResourceName] string name, string? databaseName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Use the resource name as the database name if it's not provided
        databaseName ??= name;

        var postgresDatabase = new PostgresDatabaseResource(name, databaseName, builder.Resource);

        builder.Resource.AddDatabase(postgresDatabase.Name, postgresDatabase.DatabaseName);

        string? connectionString = null;

        builder.ApplicationBuilder.Eventing.Subscribe<ConnectionStringAvailableEvent>(postgresDatabase, async (@event, ct) =>
        {
            connectionString = await postgresDatabase.ConnectionStringExpression.GetValueAsync(
                ValueProviderContext.ForHost(builder.ApplicationBuilder.ExecutionContext, postgresDatabase), ct).ConfigureAwait(false);

            if (connectionString == null)
            {
                throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{name}' resource but the connection string was null.");
            }
        });

        var healthCheckKey = $"{name}_check";
        builder.ApplicationBuilder.Services.AddHealthChecks().AddNpgSql(sp => connectionString ?? throw new InvalidOperationException("Connection string is unavailable"), name: healthCheckKey);

        return builder.ApplicationBuilder
            .AddResource(postgresDatabase)
            .WithIconName("Database")
            .WithHealthCheck(healthCheckKey);
    }

    /// <summary>
    /// Adds a pgAdmin 4 administration and development platform for PostgreSQL to the application model.
    /// </summary>
    /// <remarks>
    /// This version of the package defaults to the <inheritdoc cref="PostgresContainerImageTags.PgAdminTag"/> tag of the <inheritdoc cref="PostgresContainerImageTags.PgAdminImage"/> container image.
    /// </remarks>
    /// <param name="builder">The PostgreSQL server resource builder.</param>
    /// <param name="configureContainer">Callback to configure PgAdmin container resource.</param>
    /// <param name="containerName">The name of the container (Optional).</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<T> WithPgAdmin<T>(this IResourceBuilder<T> builder, Action<IResourceBuilder<PgAdminContainerResource>>? configureContainer = null, string? containerName = null)
        where T : PostgresServerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.ApplicationBuilder.Resources.OfType<PgAdminContainerResource>().SingleOrDefault() is { } existingPgAdminResource)
        {
            var builderForExistingResource = builder.ApplicationBuilder.CreateResourceBuilder(existingPgAdminResource);
            configureContainer?.Invoke(builderForExistingResource);
            return builder;
        }
        else
        {
            containerName ??= "pgadmin";

            var pgAdminContainer = new PgAdminContainerResource(containerName);
            var pgAdminContainerBuilder = builder.ApplicationBuilder.AddResource(pgAdminContainer)
                                                 .WithImage(PostgresContainerImageTags.PgAdminImage, PostgresContainerImageTags.PgAdminTag)
                                                 .WithImageRegistry(PostgresContainerImageTags.PgAdminRegistry)
                                                 .WithIconName("WindowDatabase")
                                                 .WithHttpEndpoint(targetPort: 80, name: PgAdminContainerResource.PrimaryEndpointName)
                                                 .WithEnvironment(SetPgAdminEnvironmentVariables)
                                                 .WithHttpHealthCheck("/browser")
                                                 .ExcludeFromManifest();

            pgAdminContainerBuilder.WithContainerFiles(
                destinationPath: "/pgadmin4",
                callback: async (context, cancellationToken) =>
                {
                    var appModel = context.Services.GetRequiredService<DistributedApplicationModel>();
                    var postgresInstances = builder.ApplicationBuilder.Resources.OfType<PostgresServerResource>();

                    return [
                        new ContainerFile
                        {
                            Name = "servers.json",
                            Contents = await WritePgAdminServerJson(postgresInstances, new ValueProviderContext { ExecutionContext = builder.ApplicationBuilder.ExecutionContext, Caller = context.Model }, cancellationToken).ConfigureAwait(false),
                        },
                    ];
                });

            AddManagementLinks(pgAdminContainerBuilder, pgAdminContainer.PrimaryEndpoint, "Manage (pgAdmin)");

            configureContainer?.Invoke(pgAdminContainerBuilder);

            pgAdminContainerBuilder.WithRelationship(builder.Resource, KnownRelationshipTypes.Manages);

            return builder;
        }
    }

    /// <summary>
    /// Configures the host port that the PGAdmin resource is exposed on instead of using randomly assigned port.
    /// </summary>
    /// <param name="builder">The resource builder for PGAdmin.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    /// <returns>The resource builder for PGAdmin.</returns>
    [AspireExport("withPgAdminHostPort", MethodName = "withHostPort")]
    public static IResourceBuilder<PgAdminContainerResource> WithHostPort(this IResourceBuilder<PgAdminContainerResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint("http", endpoint =>
        {
            endpoint.Port = port;
        });
    }

    /// <summary>
    /// Configures the host port that the pgweb resource is exposed on instead of using randomly assigned port.
    /// </summary>
    /// <param name="builder">The resource builder for pgweb.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    /// <returns>The resource builder for pgweb.</returns>
    [AspireExport("withPgWebHostPort", MethodName = "withHostPort")]
    public static IResourceBuilder<PgWebContainerResource> WithHostPort(this IResourceBuilder<PgWebContainerResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint("http", endpoint =>
        {
            endpoint.Port = port;
        });
    }

    /// <summary>
    /// Adds an administration and development platform for PostgreSQL to the application model using pgweb.
    /// </summary>
    /// <remarks>
    /// This version of the package defaults to the <inheritdoc cref="PostgresContainerImageTags.PgWebTag"/> tag of the <inheritdoc cref="PostgresContainerImageTags.PgWebImage"/> container image.
    /// </remarks>
    /// <param name="builder">The Postgres server resource builder.</param>
    /// <param name="configureContainer">Configuration callback for pgweb container resource.</param>
    /// <param name="containerName">The name of the container (Optional).</param>
    /// <remarks>
    /// <example>
    /// Use in application host with a Postgres resource
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var postgres = builder.AddPostgres("postgres")
    ///    .WithPgWeb();
    /// var db = postgres.AddDatabase("db");
    ///
    /// var api = builder.AddDotnetProject("api", "../Api/Api.csproj")
    ///   .WithReference(db);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<PostgresServerResource> WithPgWeb(this IResourceBuilder<PostgresServerResource> builder, Action<IResourceBuilder<PgWebContainerResource>>? configureContainer = null, string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.ApplicationBuilder.Resources.OfType<PgWebContainerResource>().SingleOrDefault() is { } existingPgWebResource)
        {
            var builderForExistingResource = builder.ApplicationBuilder.CreateResourceBuilder(existingPgWebResource);
            configureContainer?.Invoke(builderForExistingResource);
            return builder;
        }
        else
        {
            containerName ??= "pgweb";

            var pgwebContainer = new PgWebContainerResource(containerName);
            var pgwebContainerBuilder = builder.ApplicationBuilder.AddResource(pgwebContainer)
                                               .WithImage(PostgresContainerImageTags.PgWebImage, PostgresContainerImageTags.PgWebTag)
                                               .WithImageRegistry(PostgresContainerImageTags.PgWebRegistry)
                                               .WithIconName("WindowDatabase")
                                               .WithHttpEndpoint(targetPort: 8081, name: PgWebContainerResource.PrimaryEndpointName)
                                               .WithArgs("--bookmarks-dir=/.pgweb/bookmarks")
                                               .WithArgs("--sessions")
                                               .ExcludeFromManifest();

            AddManagementLinks(pgwebContainerBuilder, pgwebContainer.PrimaryEndpoint, "Manage (pgweb)");

            configureContainer?.Invoke(pgwebContainerBuilder);

            pgwebContainerBuilder.WithRelationship(builder.Resource, KnownRelationshipTypes.Manages);

            pgwebContainerBuilder.WithHttpHealthCheck();

            pgwebContainerBuilder.WithContainerFiles(
                destinationPath: "/",
                callback: async (context, ct) =>
                {
                    var appModel = context.Services.GetRequiredService<DistributedApplicationModel>();
                    var postgresInstances = builder.ApplicationBuilder.Resources.OfType<PostgresDatabaseResource>();

                    // Add the bookmarks to the pgweb container
                    return [
                        new ContainerDirectory
                        {
                            Name = ".pgweb",
                            Entries = [
                                new ContainerDirectory
                                {
                                    Name = "bookmarks",
                                    Entries = await WritePgWebBookmarks(postgresInstances, new ValueProviderContext { ExecutionContext = builder.ApplicationBuilder.ExecutionContext, Caller = context.Model }, ct).ConfigureAwait(false)
                                },
                            ],
                        },
                    ];
                });

            return builder;
        }
    }

    /// <summary>
    /// Adds a Postgres MCP server container and configures it to connect to the database represented by <paramref name="builder"/>.
    /// </summary>
    /// <param name="builder">The Postgres database resource builder.</param>
    /// <param name="configureContainer">Configuration callback for the Postgres MCP container resource.</param>
    /// <param name="containerName">The name of the container (optional).</param>
    /// <remarks>
    /// The Postgres MCP server is configured to use SSE transport and will expose an HTTP endpoint.
    /// This version of the package defaults to the <inheritdoc cref="PostgresContainerImageTags.PostgresMcpTag"/> tag of the <inheritdoc cref="PostgresContainerImageTags.PostgresMcpImage"/> container image.
    /// </remarks>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    [Experimental("ASPIREPOSTGRES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<PostgresDatabaseResource> WithPostgresMcp(
        this IResourceBuilder<PostgresDatabaseResource> builder,
        Action<IResourceBuilder<PostgresMcpContainerResource>>? configureContainer = null,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        containerName ??= $"{builder.Resource.Name}-mcp";

        if (builder.ApplicationBuilder.Resources.TryGetByName(containerName, out var existingResource) && existingResource is PostgresMcpContainerResource existing)
        {
            var existingBuilder = builder.ApplicationBuilder.CreateResourceBuilder(existing);
            configureContainer?.Invoke(existingBuilder);
            return builder;
        }

        var mcpContainer = new PostgresMcpContainerResource(containerName);
        var mcpContainerBuilder = builder.ApplicationBuilder.AddResource(mcpContainer)
            .WithImage(PostgresContainerImageTags.PostgresMcpImage, PostgresContainerImageTags.PostgresMcpTag)
            .WithImageRegistry(PostgresContainerImageTags.PostgresMcpRegistry)
            .WithHttpEndpoint(targetPort: 8000, name: PostgresMcpContainerResource.PrimaryEndpointName)
            .WithArgs("--access-mode=unrestricted")
            .WithArgs("--transport=sse")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables[PostgresMcpDatabaseUriEnvVarName] = builder.Resource.UriExpression;
            })
            .WithMcpServer("/sse", endpointName: PostgresMcpContainerResource.PrimaryEndpointName)
            .WithIconName("BrainCircuit") // Show a BrainCircuit icon for MCP resources in the dashboard
            .WaitFor(builder);

        configureContainer?.Invoke(mcpContainerBuilder);

        mcpContainerBuilder.WithParentRelationship(builder.Resource);

        return builder;
    }

    /// <summary>
    /// Hides <paramref name="resourceBuilder"/> and adds a "Manage" URL pointing at its <paramref name="endpoint"/>
    /// endpoint to every <see cref="PostgresServerResource"/> in the app.
    /// </summary>
    private static void AddManagementLinks<T>(IResourceBuilder<T> resourceBuilder, EndpointReference endpoint, string displayText)
        where T : IResourceWithEndpoints
    {
        resourceBuilder.WithHidden();

        resourceBuilder.ApplicationBuilder.OnBeforeStart((@event, ct) =>
        {
            foreach (var postgresResource in @event.Model.Resources.OfType<PostgresServerResource>())
            {
                resourceBuilder.WithRelationship(postgresResource, KnownRelationshipTypes.Manages);

                resourceBuilder.ApplicationBuilder.CreateResourceBuilder(postgresResource).WithUrlForEndpoint(endpoint, url =>
                {
                    url.DisplayText = displayText;
                    url.DisplayOrder = 1;
                });
            }

            return Task.CompletedTask;
        });
    }

    private static void SetPgAdminEnvironmentVariables(EnvironmentCallbackContext context)
    {
        // Disables pgAdmin authentication.
        context.EnvironmentVariables["PGADMIN_CONFIG_MASTER_PASSWORD_REQUIRED"] = "False";
        context.EnvironmentVariables["PGADMIN_CONFIG_SERVER_MODE"] = "False";

        // You need to define the PGADMIN_DEFAULT_EMAIL and PGADMIN_DEFAULT_PASSWORD or PGADMIN_DEFAULT_PASSWORD_FILE environment variables.
        context.EnvironmentVariables["PGADMIN_DEFAULT_EMAIL"] = "admin@domain.com";
        context.EnvironmentVariables["PGADMIN_DEFAULT_PASSWORD"] = "admin";

        // When running in the context of Codespaces we need to set some additional environment
        // variables so that PGAdmin will trust the forwarded headers that Codespaces port
        // forwarding will send.
        var config = context.ExecutionContext.Services.GetRequiredService<IConfiguration>();
        if (context.ExecutionContext.IsRunMode && config.GetValue<bool>("CODESPACES", false))
        {
            context.EnvironmentVariables["PGADMIN_CONFIG_PROXY_X_HOST_COUNT"] = "1";
            context.EnvironmentVariables["PGADMIN_CONFIG_PROXY_X_PREFIX_COUNT"] = "1";
        }
    }

    /// <summary>
    /// Adds a named volume for the data folder to a PostgreSQL container resource.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the volume. Defaults to an auto-generated name based on the application and resource names.</param>
    /// <param name="isReadOnly">A flag that indicates if this is a read-only volume.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The data directory location varies by PostgreSQL version:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>PostgreSQL 17 and earlier: <c>/var/lib/postgresql/data</c></description></item>
    ///   <item><description>PostgreSQL 18 and later: <c>/var/lib/postgresql</c></description></item>
    /// </list>
    /// <para>
    /// This method selects the path based on the configured container image tag. For PostgreSQL 18+
    /// tags on the <c>postgres</c> and <c>pgvector/pgvector</c> images that previously selected the legacy
    /// mount, that mount is retained and <c>PGDATA</c> defaults to that path to preserve existing volumes.
    /// Other images are not assigned an automatic <c>PGDATA</c> override because they may use a different
    /// data directory. An explicitly configured <c>PGDATA</c> takes precedence.
    /// </para>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithDataVolume(this IResourceBuilder<PostgresServerResource> builder, string? name = null, bool isReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var dataPath = GetPostgresDataDirectoryPath(builder);

        ConfigureLegacyPgData(builder, dataPath);

        return builder.WithVolume(name ?? VolumeNameGenerator.Generate(builder, "data"),
            dataPath, isReadOnly);
    }

    /// <summary>
    /// Adds a bind mount for the data folder to a PostgreSQL container resource.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">The source directory on the host to mount into the container.</param>
    /// <param name="isReadOnly">A flag that indicates if this is a read-only mount.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The data directory location varies by PostgreSQL version:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>PostgreSQL 17 and earlier: <c>/var/lib/postgresql/data</c></description></item>
    ///   <item><description>PostgreSQL 18 and later: <c>/var/lib/postgresql</c></description></item>
    /// </list>
    /// <para>
    /// This method selects the path based on the configured container image tag. For PostgreSQL 18+
    /// tags on the <c>postgres</c> and <c>pgvector/pgvector</c> images that previously selected the legacy
    /// mount, that mount is retained and <c>PGDATA</c> defaults to that path to preserve existing bind mounts.
    /// Other images are not assigned an automatic <c>PGDATA</c> override because they may use a different
    /// data directory. An explicitly configured <c>PGDATA</c> takes precedence.
    /// </para>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithDataBindMount(this IResourceBuilder<PostgresServerResource> builder, string source, bool isReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(source);

        var dataPath = GetPostgresDataDirectoryPath(builder);

        ConfigureLegacyPgData(builder, dataPath);

        return builder.WithBindMount(source, dataPath, isReadOnly);
    }

    /// <summary>
    /// Adds a bind mount for the init folder to a PostgreSQL container resource.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">The source directory on the host to mount into the container.</param>
    /// <param name="isReadOnly">A flag that indicates if this is a read-only mount.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use <see cref="WithInitFiles"/> instead.</remarks>
    [AspireExportIgnore(Reason = "Obsolete. Use WithInitFiles instead.")]
    [Obsolete("Use WithInitFiles instead.")]
    public static IResourceBuilder<PostgresServerResource> WithInitBindMount(this IResourceBuilder<PostgresServerResource> builder, string source, bool isReadOnly = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(source);

        return builder.WithBindMount(source, "/docker-entrypoint-initdb.d", isReadOnly);
    }

    /// <summary>
    /// Copies init files to a PostgreSQL container resource.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">The source directory or files on the host to copy into the container.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithInitFiles(this IResourceBuilder<PostgresServerResource> builder, string source)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(source);

        const string initPath = "/docker-entrypoint-initdb.d";

        var importFullPath = Path.GetFullPath(source, builder.ApplicationBuilder.AppHostDirectory);

        return builder.WithContainerFiles(initPath, importFullPath);
    }

    /// <summary>
    /// Defines the SQL script used to create the database.
    /// </summary>
    /// <param name="builder">The builder for the <see cref="PostgresDatabaseResource"/>.</param>
    /// <param name="script">The SQL script used to create the database.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The script can only contain SQL statements applying to the default database like CREATE DATABASE. Custom statements like table creation
    /// and data insertion are not supported since they require a distinct connection to the newly created database.
    /// <value>Default script is <code>CREATE DATABASE "&lt;QUOTED_DATABASE_NAME&gt;"</code></value>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<PostgresDatabaseResource> WithCreationScript(this IResourceBuilder<PostgresDatabaseResource> builder, string script)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(script);

        builder.WithAnnotation(new PostgresCreateDatabaseScriptAnnotation(script));

        return builder;
    }

    /// <summary>
    /// Configures the password that the PostgreSQL resource is used.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="password">The parameter used to provide the password for the PostgreSQL resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithPassword(this IResourceBuilder<PostgresServerResource> builder, IResourceBuilder<ParameterResource> password)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(password);

        builder.Resource.PasswordParameter = password.Resource;
        return builder;
    }

    /// <summary>
    /// Configures the user name that the PostgreSQL resource is used.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="userName">The parameter used to provide the user name for the PostgreSQL resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<PostgresServerResource> WithUserName(this IResourceBuilder<PostgresServerResource> builder, IResourceBuilder<ParameterResource> userName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(userName);

        builder.Resource.UserNameParameter = userName.Resource;
        return builder;
    }

    /// <summary>
    /// Configures the host port that the PostgreSQL resource is exposed on instead of using randomly assigned port.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withPostgresHostPort", MethodName = "withHostPort")]
    public static IResourceBuilder<PostgresServerResource> WithHostPort(this IResourceBuilder<PostgresServerResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithEndpoint(PostgresServerResource.PrimaryEndpointName, endpoint =>
        {
            endpoint.Port = port;
        });
    }

    private static async Task<IEnumerable<ContainerFileSystemItem>> WritePgWebBookmarks(IEnumerable<PostgresDatabaseResource> postgresInstances, ValueProviderContext context, CancellationToken cancellationToken)
    {
        var bookmarkFiles = new List<ContainerFileSystemItem>();

        foreach (var postgresDatabase in postgresInstances)
        {
            var user = postgresDatabase.Parent.UserNameParameter is null
            ? "postgres"
            : await postgresDatabase.Parent.UserNameParameter.GetValueAsync(context, cancellationToken).ConfigureAwait(false);

            var password = await postgresDatabase.Parent.PasswordParameter.GetValueAsync(context, cancellationToken).ConfigureAwait(false) ?? "password";

            // PgAdmin assumes Postgres is being accessed over a default Aspire container network and hardcodes the resource address
            // This will need to be refactored once updated service discovery APIs are available
            var fileContent = $"""
                    host = "{postgresDatabase.Parent.Name}"
                    port = {postgresDatabase.Parent.PrimaryEndpoint.TargetPort}
                    user = "{user}"
                    password = "{password}"
                    database = "{postgresDatabase.DatabaseName}"
                    sslmode = "disable"
                    """;

            bookmarkFiles.Add(new ContainerFile
            {
                Name = $"{postgresDatabase.Name}.toml",
                Contents = fileContent,
            });
        }

        return bookmarkFiles;
    }

    private static async Task<string> WritePgAdminServerJson(IEnumerable<PostgresServerResource> postgresInstances, ValueProviderContext context, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        writer.WriteStartObject();
        writer.WriteStartObject("Servers");

        var serverIndex = 1;

        foreach (var postgresInstance in postgresInstances)
        {
            var endpoint = postgresInstance.PrimaryEndpoint;
            var userName = postgresInstance.UserNameParameter is null
                ? "postgres"
                : await postgresInstance.UserNameParameter.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
            var password = await postgresInstance.PasswordParameter.GetValueAsync(context, cancellationToken).ConfigureAwait(false);

            writer.WriteStartObject($"{serverIndex}");
            writer.WriteString("Name", postgresInstance.Name);
            writer.WriteString("Group", "Servers");
            // PgAdmin assumes Postgres is being accessed over a default Aspire container network and hardcodes the resource address
            // This will need to be refactored once updated service discovery APIs are available
            writer.WriteString("Host", endpoint.Resource.Name);
            writer.WriteNumber("Port", (int)endpoint.TargetPort!);
            writer.WriteString("Username", userName);
            writer.WriteString("SSLMode", "prefer");
            writer.WriteString("MaintenanceDB", "postgres");
            writer.WriteString("PasswordExecCommand", $"echo '{password}'"); // HACK: Generating a pass file and playing around with chmod is too painful.
            writer.WriteEndObject();

            serverIndex++;
        }

        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.Flush();

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Determines whether the server's data directory is discarded together with the container: no volume or
    /// bind mount covers it and the container is not kept across application host runs.
    /// </summary>
    internal static bool IsDataDirectoryEphemeral(PostgresServerResource resource, IReadOnlyDictionary<string, object> environmentVariables)
    {
        // The official image honors a custom PGDATA, which can point at a mount outside /var/lib/postgresql.
        // Keep initdb's sync rather than trying to resolve and match that path.
        if (environmentVariables.ContainsKey("PGDATA") ||
            resource.Annotations.OfType<PersistenceAnnotation>().Any() ||
            resource.Annotations.OfType<ContainerLifetimeAnnotation>().LastOrDefault() is { Lifetime: ContainerLifetime.Persistent })
        {
            return false;
        }

        // The data directory lives under /var/lib/postgresql for every image version (see GetPostgresDataDirectoryPath),
        // so any mount at, above, or below that path may hold data that outlives the container.
        const string dataRoot = "/var/lib/postgresql/";
        return !resource.Annotations.OfType<ContainerMountAnnotation>().Any(mount =>
        {
            var target = mount.Target.TrimEnd('/') + "/";
            return dataRoot.StartsWith(target, StringComparison.Ordinal) || target.StartsWith(dataRoot, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// Gets the appropriate PostgreSQL data directory path based on the image version.
    /// </summary>
    /// <remarks>
    /// PostgreSQL 18+ changed the data directory from /var/lib/postgresql/data to /var/lib/postgresql.
    /// See https://github.com/docker-library/postgres/pull/1259 for more information.
    /// </remarks>
    internal static string GetPostgresDataDirectoryPath(IResourceBuilder<PostgresServerResource> builder)
    {
        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { } imageAnnotation)
        {
            var tag = imageAnnotation.Tag ?? PostgresContainerImageTags.Tag;
            // Keep the historical mount choice even when a pg-prefixed version is now recognized.
            // Changing the target would hide existing data at the root of a named volume or bind mount.
            if (TryParseNumericPostgresMajorVersion(tag, out var majorVersion) && majorVersion >= 18)
            {
                return "/var/lib/postgresql";
            }
        }

        return "/var/lib/postgresql/data";
    }

    private static void ConfigureLegacyPgData(IResourceBuilder<PostgresServerResource> builder, string dataPath)
    {
        var image = builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault();
        var tag = image?.Tag ?? PostgresContainerImageTags.Tag;
        var hasKnownPostgresDataLayout = image?.Image is "postgres" or "pgvector/pgvector";
        if (hasKnownPostgresDataLayout &&
            dataPath == "/var/lib/postgresql/data" &&
            TryParsePostgresMajorVersion(tag, out var majorVersion) && majorVersion >= 18)
        {
            // Dockerfile-defined PGDATA is not available in the AppHost model, so only override it for
            // images with a known layout; custom images can use a different writable data directory.
            builder.WithEnvironment(context => context.EnvironmentVariables.TryAdd("PGDATA", dataPath));
        }
    }

    /// <summary>
    /// Attempts to parse the PostgreSQL major version from an image tag.
    /// </summary>
    /// <param name="tag">The image tag (e.g., "17.6", "18.1", "18-alpine", "latest").</param>
    /// <param name="majorVersion">The parsed major version number, if successful.</param>
    /// <returns><see langword="true"/> if the major version was successfully parsed; otherwise, <see langword="false"/>.</returns>
    internal static bool TryParsePostgresMajorVersion(string tag, out int majorVersion)
    {
        majorVersion = 0;

        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        // Tags can include a pg-prefixed version such as "pg18-trixie" or "pg18.7-ts2.32.2".
        var match = PostgresMajorVersionPgPrefixedRegex().Match(tag);
        if (match.Success && int.TryParse(match.Groups[1].Value, out majorVersion) && majorVersion > 0)
        {
            return true;
        }

        return TryParseNumericPostgresMajorVersion(tag, out majorVersion);
    }

    private static bool TryParseNumericPostgresMajorVersion(string tag, out int majorVersion)
    {
        // Handle tags like "18.1-alpine", "17.6-bookworm", etc.
        var versionPart = tag.Split('-')[0];

        // Handle tags like "18.1", "17", etc.
        var parts = versionPart.Split('.');

        return int.TryParse(parts[0], out majorVersion) && majorVersion > 0;
    }

    [GeneratedRegex("(?:^|-)pg([0-9]{2})(?:[.][0-9]+)?(?:-|$)")]
    private static partial Regex PostgresMajorVersionPgPrefixedRegex();

    private static async Task CreateDatabaseAsync(NpgsqlConnection npgsqlConnection, PostgresDatabaseResource npgsqlDatabase, IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        var scriptAnnotation = npgsqlDatabase.Annotations.OfType<PostgresCreateDatabaseScriptAnnotation>().LastOrDefault();

        var logger = serviceProvider.GetRequiredService<ResourceLoggerService>().GetLogger(npgsqlDatabase.Parent);
        logger.LogDebug("Creating database '{DatabaseName}'", npgsqlDatabase.DatabaseName);

        try
        {
            var quotedDatabaseIdentifier = new NpgsqlCommandBuilder().QuoteIdentifier(npgsqlDatabase.DatabaseName);
            using var command = npgsqlConnection.CreateCommand();
            var commandText = scriptAnnotation?.Script ?? $"CREATE DATABASE {quotedDatabaseIdentifier}";
            command.CommandText = commandText;

            if (scriptAnnotation?.Script is not null)
            {
                logger.LogInformation("Executing custom creation script for database '{DatabaseName}'", npgsqlDatabase.DatabaseName);
            }

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (scriptAnnotation?.Script is not null)
            {
                // ADO.NET returns -1 for DDL statements (CREATE DATABASE, etc.) because they don't affect data rows.
                // Only include the rows-affected count when it carries meaningful information.
                if (rowsAffected >= 0)
                {
                    logger.LogInformation("Completed custom creation script for database '{DatabaseName}' ({RowsAffected} rows affected)", npgsqlDatabase.DatabaseName, rowsAffected);
                }
                else
                {
                    logger.LogInformation("Completed custom creation script for database '{DatabaseName}'", npgsqlDatabase.DatabaseName);
                }
            }

            logger.LogDebug("Database '{DatabaseName}' created successfully", npgsqlDatabase.DatabaseName);
        }
        catch (PostgresException p) when (IsDatabaseAlreadyExists(p))
        {
            // Ignore the error if the database already exists.
            logger.LogDebug("Database '{DatabaseName}' already exists", npgsqlDatabase.DatabaseName);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to create database '{DatabaseName}'", npgsqlDatabase.DatabaseName);
        }
    }

    // PostgreSQL reports an existing database in two ways:
    // - 42P04 (duplicate_database) when CREATE DATABASE finds the name already in pg_database.
    // - 23505 (unique_violation) on pg_database_datname_index when another session creates the same
    //   database concurrently: both pass the duplicate check, and the second insert into pg_database
    //   then fails on the unique index.
    // See https://www.postgresql.org/docs/current/errcodes-appendix.html
    internal static bool IsDatabaseAlreadyExists(PostgresException exception) =>
        exception.SqlState == PostgresErrorCodes.DuplicateDatabase ||
        exception is
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "pg_database_datname_index"
        };

    /// <summary>
    /// Resolves initdb arguments after all environment callbacks have run, so a PGDATA override added later in the
    /// AppHost is still visible when deciding whether to skip initdb's sync.
    /// </summary>
    private sealed class InitDbArgsValueProvider(PostgresServerResource resource, IReadOnlyDictionary<string, object> environmentVariables) : IValueProvider
    {
        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<string?>(IsDataDirectoryEphemeral(resource, environmentVariables) ? $"{InitDbArgs} --nosync" : InitDbArgs);
    }
}
