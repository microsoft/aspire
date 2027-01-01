// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOCKERFILEBUILDER001
#pragma warning disable ASPIREAZUREFUNCTIONS001 // Internal implementation of the experimental directory-based Functions APIs.
#pragma warning disable ASPIREPROJECTS001 // Reuse the shared integration-authoring endpoint policy.
#pragma warning disable CS0618 // Preserve the independent legacy ProjectResource API and its behavior.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Utils;
using Azure.Provisioning.Storage;

namespace Aspire.Hosting;

/// <summary>
/// Extension methods for Azure Functions resources.
/// </summary>
public static partial class AzureFunctionsProjectResourceExtensions
{
    private const string AzureFunctionsCoreToolsHelpLink = "https://learn.microsoft.com/azure/azure-functions/functions-run-local#install-the-azure-functions-core-tools";
    private const string NodeFunctionsLaunchConfigurationType = "azure-functions-node";
    private const int AzureFunctionsNodeContainerPort = 80;
    private const string AzureFunctionsScriptRoot = "/home/site/wwwroot";

    // Azure Functions custom containers need the Functions host image, not a plain Node image, so
    // trigger discovery and host startup behave like Functions on Azure Container Apps. Microsoft
    // Learn documents custom containers at
    // https://learn.microsoft.com/azure/azure-functions/functions-how-to-custom-container?pivots=azure-functions
    // and the supported language/runtime page currently keeps JavaScript/TypeScript on host runtime
    // 4.x: https://learn.microsoft.com/azure/azure-functions/functions-versions. The MCR tag list
    // checked during this POC exposed 4-node20/22/24 and no 5-node* tag:
    // https://mcr.microsoft.com/v2/azure-functions/node/tags/list.
    private const string DefaultAzureFunctionsNodeImage = "mcr.microsoft.com/azure-functions/node:4-node24";

    private const string DefaultAzureFunctionsNodeBuildContextIgnoreContent = """
        local.settings.json
        local.settings.*.json
        node_modules
        .git
        .gitignore
        .aspire
        aspire-output
        .env
        .env.*
        .npmrc
        npm-debug.log*
        yarn-debug.log*
        yarn-error.log*
        pnpm-debug.log*
        """;

    private const string DefaultAzureFunctionsNodeTypeScriptBuildContextIgnoreContent =
        DefaultAzureFunctionsNodeBuildContextIgnoreContent + "\ndist\n";

    /// <remarks>
    /// The prefix used for configuring the name default Azure Storage account that is used
    /// for Azure Functions bookkeeping. Locally, the name is generated using a combination of this
    /// prefix, a hash of the AppHost project path. During publish mode, the name generated
    /// is a combination of this prefix, a hash of the AppHost project name, and the name of the
    /// resource group associated with the deployment. We want to keep the total number of characters
    /// in the name under 24 characters to avoid truncation by Azure and allow
    /// for unique enough identifiers. The hash is based on the project name (not path) to ensure
    /// stable naming across deployments.
    /// </remarks>
    internal const string DefaultAzureFunctionsHostStorageName = "funcstorage";

    /// <summary>
    /// Adds an Azure Functions project to the distributed application.
    /// </summary>
    /// <typeparam name="TProject">The type of the project metadata, which must implement <see cref="IProjectMetadata"/> and have a parameterless constructor.</typeparam>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to which the Azure Functions project will be added.</param>
    /// <param name="name">The name to be associated with the Azure Functions project. This name will be used for service discovery when referenced in a dependency.</param>
    /// <returns>An <see cref="IResourceBuilder{AzureFunctionsProjectResource}"/> for the added Azure Functions project resource.</returns>
    /// <remarks>
    /// <para>
    /// This overload is not available in polyglot app hosts. Use <see cref="AddAzureFunctionsProject(IDistributedApplicationBuilder, string, string)"/> with a project path instead.
    /// </para>
    /// <para>
    /// When Functions projects are deployed to Azure Container Apps, they are provisioned with the container app <c>kind</c>
    /// property set to <c>functionapp</c>. This enables KEDA auto-scaler rules to be automatically configured based on the
    /// Azure Functions triggers defined in the project.
    /// </para>
    /// <para>
    /// By default, an implicit Azure Storage account is provisioned to be used as host storage for the Functions runtime.
    /// This storage account is required by the Azure Functions runtime for operations such as managing triggers, logging
    /// function executions, and coordinating instances. The implicit storage account is assigned the following roles:
    /// <list type="bullet">
    /// <item><description><see cref="StorageBuiltInRole.StorageBlobDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageTableDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageQueueDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageAccountContributor"/></description></item>
    /// </list>
    /// For more information, see <a href="https://learn.microsoft.com/azure/azure-functions/dotnet-aspire-integration#azure-functions-host-storage">Azure Functions host storage</a>.
    /// </para>
    /// <para>
    /// Use the <c>WithHostStorage</c> method to specify a custom Azure Storage resource as the host storage instead of the
    /// implicit default storage account.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "TProject : IProjectMetadata is a .NET-specific generic constraint not compatible with ATS. Use the project path overload instead.")]
    [Obsolete("Use AddDotnetAzureFunction(name, projectPath) instead. The replacement returns an AzureFunctionsResource using coordinated .NET project builds.")]
    public static IResourceBuilder<AzureFunctionsProjectResource> AddAzureFunctionsProject<TProject>(this IDistributedApplicationBuilder builder, [ResourceName] string name)
        where TProject : IProjectMetadata, new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var resource = new AzureFunctionsProjectResource(name);
        return AddAzureFunctionsProjectCore(builder, resource, new TProject());
    }

    /// <summary>
    /// Adds an Azure Functions project to the distributed application.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to which the Azure Functions project will be added.</param>
    /// <param name="name">The name to be associated with the Azure Functions project. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="projectPath">The path to the Azure Functions project file.</param>
    /// <returns>An <see cref="IResourceBuilder{AzureFunctionsProjectResource}"/> for the added Azure Functions project resource.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This overload of the <see cref="AddAzureFunctionsProject(IDistributedApplicationBuilder, string, string)"/> method adds an Azure Functions project to the application
    /// model using a path to the project file. This allows for projects to be referenced that may not be part of the same solution. If the project
    /// path is not an absolute path then it will be computed relative to the app host directory.
    /// </para>
    /// <para>
    /// When Functions projects are deployed to Azure Container Apps, they are provisioned with the container app <c>kind</c>
    /// property set to <c>functionapp</c>. This enables KEDA auto-scaler rules to be automatically configured based on the
    /// Azure Functions triggers defined in the project.
    /// </para>
    /// <para>
    /// By default, an implicit Azure Storage account is provisioned to be used as host storage for the Functions runtime.
    /// This storage account is required by the Azure Functions runtime for operations such as managing triggers, logging
    /// function executions, and coordinating instances. The implicit storage account is assigned the following roles:
    /// <list type="bullet">
    /// <item><description><see cref="StorageBuiltInRole.StorageBlobDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageTableDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageQueueDataContributor"/></description></item>
    /// <item><description><see cref="StorageBuiltInRole.StorageAccountContributor"/></description></item>
    /// </list>
    /// For more information, see <a href="https://learn.microsoft.com/azure/azure-functions/dotnet-aspire-integration#azure-functions-host-storage">Azure Functions host storage</a>.
    /// </para>
    /// <para>
    /// Use the <c>WithHostStorage</c> method to specify a custom Azure Storage resource as the host storage instead of the
    /// implicit default storage account.
    /// </para>
    /// <example>
    /// Add an Azure Functions project to the app model via a project path.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddAzureFunctionsProject("funcapp", @"..\MyFunctions\MyFunctions.csproj");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    [Obsolete("Use AddDotnetAzureFunction(name, projectPath) instead. The replacement returns an AzureFunctionsResource using coordinated .NET project builds.")]
    public static IResourceBuilder<AzureFunctionsProjectResource> AddAzureFunctionsProject(this IDistributedApplicationBuilder builder, [ResourceName] string name, string projectPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(projectPath);

        projectPath = NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, projectPath));

        var resource = new AzureFunctionsProjectResource(name);
        return AddAzureFunctionsProjectCore(builder, resource, new AzureFunctionsProjectMetadata(projectPath));
    }

    /// <summary>
    /// Adds an Azure Functions app from a source directory to the distributed application.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to which the Azure Functions app will be added.</param>
    /// <param name="name">The name to be associated with the Azure Functions app. This name will be used for service discovery when referenced in a dependency.</param>
    /// <param name="appDirectory">The path to the directory containing the Azure Functions app.</param>
    /// <param name="language">The authoring language used by the Azure Functions app.</param>
    /// <returns>An <see cref="IResourceBuilder{AzureFunctionsAppResource}"/> for the added Azure Functions app resource.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/>, <paramref name="name"/>, or <paramref name="appDirectory"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> or <paramref name="appDirectory"/> is empty.</exception>
    /// <remarks>
    /// <para>
    /// This overload is intended for Azure Functions apps that do not have a .NET project file, such as
    /// TypeScript and JavaScript apps that run on the Node language worker. TypeScript apps are launched
    /// through <c>npm run start</c> so the standard Core Tools generated <c>prestart</c> script can build
    /// the app before the Functions host starts. The <c>start</c> script should resolve Azure Functions
    /// Core Tools from the app's local npm dependencies, for example by depending on the
    /// <c>azure-functions-core-tools</c> package.
    /// </para>
    /// <para>
    /// By default, an implicit Azure Storage account is provisioned to be used as host storage for the Functions runtime.
    /// Use <see cref="WithHostStorage(IResourceBuilder{AzureFunctionsAppResource}, IResourceBuilder{AzureStorageResource})"/>
    /// to specify a custom Azure Storage resource as the host storage instead.
    /// </para>
    /// <example>
    /// Add a TypeScript Azure Functions app to the app model.
    /// <code lang="csharp">
    /// #pragma warning disable ASPIREAZUREFUNCTIONS001
    ///
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddAzureFunctionsApp("funcapp", "../functions", AzureFunctionsLanguage.TypeScript);
    ///
    /// builder.Build().Run();
    ///
    /// #pragma warning restore ASPIREAZUREFUNCTIONS001
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    [Experimental("ASPIREAZUREFUNCTIONS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<AzureFunctionsAppResource> AddAzureFunctionsApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, AzureFunctionsLanguage language)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(appDirectory);

        var normalizedAppDirectory = NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, appDirectory));
        var resource = new AzureFunctionsAppResource(name, GetAzureFunctionsAppCommand(language), normalizedAppDirectory, language);

        return AddAzureFunctionsAppCore(builder, resource);
    }

    private static IResourceBuilder<AzureFunctionsProjectResource> AddAzureFunctionsProjectCore(
        IDistributedApplicationBuilder builder,
        AzureFunctionsProjectResource resource,
        IProjectMetadata projectMetadata)
    {
        var storage = builder.GetOrAddDefaultHostStorage();
        resource.HostStorage = storage;

#pragma warning disable ASPIREEXTENSION001 // WithDebugSupport is experimental
        var functionsBuilder = builder.AddResource(resource)
            .WithIconName("Flash")
            .WithAnnotation(projectMetadata)
            .WithAnnotation(new AzureFunctionsAnnotation())
            .WithAnnotation(new AzureFunctionsHostStorageAnnotation(storage), ResourceAnnotationMutationBehavior.Replace)
            .WithDebugSupport(mode => new AzureFunctionsLaunchConfiguration { ProjectPath = projectMetadata.ProjectPath, Mode = mode }, "azure-functions");
#pragma warning restore ASPIREEXTENSION001

        // Only validate Azure Functions Core Tools in run mode (not during publish)
        if (builder.ExecutionContext.IsRunMode)
        {
            functionsBuilder.WithRequiredCommand("func", AzureFunctionsCoreToolsHelpLink);
        }

        // Add launch profile annotations like regular projects do.
        // This ensures proper VS integration and port handling.
        var appHostDefaultLaunchProfileName = builder.Configuration["AppHost:DefaultLaunchProfileName"]
            ?? builder.Configuration["DOTNET_LAUNCH_PROFILE"];
        if (!string.IsNullOrEmpty(appHostDefaultLaunchProfileName))
        {
            functionsBuilder.WithAnnotation(new DefaultLaunchProfileAnnotation(appHostDefaultLaunchProfileName));
        }

        return functionsBuilder
            .WithFunctionsEnvironment(configureLegacyDefaults: true)
            .WithOtlpExporter()
            .WithFunctionsHttpEndpoint(followEndpointChanges: false);
    }

    private static IResourceBuilder<TResource> WithFunctionsEnvironment<TResource>(
        this IResourceBuilder<TResource> builder,
        bool configureLegacyDefaults)
        where TResource : IAzureFunctionsResource, IResourceWithEnvironment, IResourceWithEndpoints
    {
        return builder.WithEnvironment(context =>
        {
            if (configureLegacyDefaults)
            {
                context.EnvironmentVariables[KnownOtelConfigNames.DotnetExperimentalOtlpRetry] = "in_memory";
            }

            if (configureLegacyDefaults || context.ExecutionContext.IsRunMode || !builder.Resource.HasAnnotationOfType<DisableForwardedHeadersAnnotation>())
            {
                context.EnvironmentVariables["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true";
            }

            context.EnvironmentVariables["FUNCTIONS_WORKER_RUNTIME"] = "dotnet-isolated";
            // Required to enable OpenTelemetry in the Azure Functions host.
            context.EnvironmentVariables["AzureFunctionsJobHost__telemetryMode"] = "OpenTelemetry";
            // Set ASPNETCORE_URLS to use the non-privileged port 8080 when running in publish mode.
            // We can't use the newer ASPNETCORE_HTTP_PORTS environment variables here since the Azure
            // Functions host is still initialized using the classic WebHostBuilder.
            if (context.ExecutionContext.IsPublishMode)
            {
                if (configureLegacyDefaults)
                {
                    var endpoint = builder.Resource.GetEndpoint("http");
                    context.EnvironmentVariables["ASPNETCORE_URLS"] = ReferenceExpression.Create($"http://+:{endpoint.Property(EndpointProperty.TargetPort)}");
                }
                else if (!context.EnvironmentVariables.ContainsKey("ASPNETCORE_URLS") &&
                         AzureFunctionsHostOptions.ResolveHttpEndpoint(builder.Resource) is { } endpoint &&
                         builder.Resource.ShouldInjectEndpointEnvironment(endpoint))
                {
                    context.EnvironmentVariables["ASPNETCORE_URLS"] = ReferenceExpression.Create($"http://+:{endpoint.Property(EndpointProperty.TargetPort)}");
                }
            }

            // Set the storage connection string.
            ((IResourceWithAzureFunctionsConfig)builder.Resource.HostStorage!).ApplyAzureFunctionsConfiguration(context.EnvironmentVariables, "AzureWebJobsStorage");
        });
    }

    private static IResourceBuilder<AzureFunctionsAppResource> AddAzureFunctionsAppCore(
        IDistributedApplicationBuilder builder,
        AzureFunctionsAppResource resource)
    {
        var storage = builder.GetOrAddDefaultHostStorage();
        resource.HostStorage = storage;

        var functionsBuilder = builder.AddResource(resource)
            .WithAnnotation(new AzureFunctionsAnnotation())
            .WithAnnotation(new AzureFunctionsHostStorageAnnotation(storage), ResourceAnnotationMutationBehavior.Replace);

        if (builder.ExecutionContext.IsRunMode)
        {
#pragma warning disable ASPIREEXTENSION001 // WithDebugSupport is experimental
            functionsBuilder.WithDebugSupport(mode => new AzureFunctionsNodeLaunchConfiguration
            {
                Mode = mode,
                AppDirectory = resource.AppDirectory,
                Command = resource.Command,
                Language = GetLanguageName(resource.Language),
                WorkerRuntime = resource.WorkerRuntime
            }, NodeFunctionsLaunchConfigurationType);
#pragma warning restore ASPIREEXTENSION001

            if (resource.Language is AzureFunctionsLanguage.TypeScript)
            {
                functionsBuilder.WithRequiredCommand("npm", "https://docs.npmjs.com/downloading-and-installing-node-js-and-npm");
            }
            else
            {
                functionsBuilder.WithRequiredCommand("func", AzureFunctionsCoreToolsHelpLink);
            }
        }

        return functionsBuilder
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["FUNCTIONS_WORKER_RUNTIME"] = resource.WorkerRuntime;
                // Required to enable OpenTelemetry in the Azure Functions host.
                context.EnvironmentVariables["AzureFunctionsJobHost__telemetryMode"] = "OpenTelemetry";
                ((IResourceWithAzureFunctionsConfig)resource.HostStorage).ApplyAzureFunctionsConfiguration(context.EnvironmentVariables, "AzureWebJobsStorage");
            })
            .WithOtlpExporter()
            .WithFunctionsAppHttpEndpoint()
            .PublishAsAzureFunctionsNodeDockerFile();
    }

    /// <summary>
    /// Configures the Azure Functions project resource to use the specified port as its HTTP endpoint.
    /// This method queries the launch profile of the project to determine the port to
    /// use based on the command line arguments configure in the launch profile,
    /// </summary>
    /// <remarks>
    /// If the Azure Function is running under publish mode, we don't need to map the port
    /// the host should listen on from the launch profile. Instead, we'll use the default
    /// post (8080) used by the .NET container image. The Azure Functions container images
    /// extend the .NET container image and override the default port to 80 for back-compat
    /// purposes. We use the default port (8080) to avoid using privileged ports in the
    /// container image.
    /// </remarks>
    /// <remarks>
    /// /// We provide a custom overload of `WithReference` that allows for the injection of Azure
    /// Functions-specific configuration. The default connection key name that Aspire uses for
    /// resources (ConnectionStrings__{connectionName}) conflicts with Function's expectations
    /// that single-valued config items under the ConnectionStrings prefix must be connection strings.
    /// To work around this, we inject the connection string under the {connectionName} key and
    /// use Aspire's configuration provider model to support the Aspire client integrations.
    /// </remarks>
    /// <param name="builder">The resource builder for the Azure Functions project resource.</param>
    /// <param name="followEndpointChanges">
    /// Whether later configuration resolves the created endpoint by identity, following renames and same-name
    /// replacements, rather than looking it up by its original name.
    /// </param>
    /// <returns>An <see cref="IResourceBuilder{AzureFunctionsProjectResource}"/> for the Azure Functions project resource with the endpoint configured.</returns>
    private static IResourceBuilder<TResource> WithFunctionsHttpEndpoint<TResource>(this IResourceBuilder<TResource> builder, bool followEndpointChanges)
        where TResource : IResourceWithEndpoints, IResourceWithArgs
    {
        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder
                .WithHttpEndpoint(targetPort: 8080)
                .WithHttpsEndpoint(targetPort: 8080);
            if (followEndpointChanges)
            {
                // Both endpoints target the container's single HTTP listener, which ASPNETCORE_URLS
                // configures from the "http" endpoint.
                AzureFunctionsHostOptions.TrackHttpEndpoint(builder, "http", launchProfileOptions: null);
            }

            return builder;
        }

        var launchProfile = builder.Resource.GetEffectiveLaunchProfile();
        int? port = null;
        var useHttps = false;
        if (launchProfile is not null)
        {
            // Core Tools accepts forms such as:
            //   --port 7071
            //   -p=7071
            //   -port 7071
            //   --useHttps false
            // (see AzureFunctionsHostOptions.Parse). Core Tools keeps the first occurrence when an option is repeated,
            // so the app model must use that same value when choosing the endpoint. Legacy
            // AddAzureFunctionsProject resources parse the profile the same way: Core Tools
            // applies these options either way, and an endpoint that disagrees with them
            // would route traffic to a port or scheme the host doesn't listen on.
            var commandLineArgs = CommandLineArgsParser.Parse(launchProfile.LaunchProfile.CommandLineArgs ?? string.Empty);
            var endpointOptions = AzureFunctionsHostOptions.Parse(commandLineArgs);
            port = endpointOptions.Port;
            useHttps = endpointOptions.UseHttps;
        }
        // When a port is defined in the launch profile, Azure Functions will favor that port over
        // the port configured in the `WithArgs` callback when starting the project. To that end
        // we register an endpoint where the target port matches the port the Azure Functions worker
        // is actually configured to listen on and the endpoint is not proxied by DCP.
        var endpointName = useHttps ? "https" : "http";
        if (useHttps)
        {
            builder.WithHttpsEndpoint(port: port, targetPort: port, isProxied: port == null);
        }
        else
        {
            builder.WithHttpEndpoint(port: port, targetPort: port, isProxied: port == null);
        }

        if (followEndpointChanges)
        {
            AzureFunctionsHostOptions.TrackHttpEndpoint(
                builder,
                endpointName,
                new AzureFunctionsHostOptions.LaunchProfileEndpointOptions(port, useHttps));
        }

        return builder.WithArgs(context =>
        {
            // Only pass the --port argument to the functions host if
            // it has not been explicitly defined in the launch profile
            // already. This covers the case where the user has defined
            // a launch profile without a `commandLineArgs` property.
            // We only do this when not in publish mode since the Azure
            // Functions container image overrides the default port to 80.
            if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode
                || port is not null)
            {
                return;
            }

            var targetEndpoint = followEndpointChanges
                ? AzureFunctionsHostOptions.ResolveHttpEndpoint(builder.Resource)
                : builder.Resource.GetEndpoint(endpointName);
            if (targetEndpoint is null)
            {
                // The app removed the Functions endpoint without replacing it, so it owns the host's listening port.
                return;
            }

            context.Args.Add("--port");
            context.Args.Add(targetEndpoint.Property(EndpointProperty.TargetPort));
        });
    }

    private static IResourceBuilder<AzureFunctionsAppResource> WithFunctionsAppHttpEndpoint(this IResourceBuilder<AzureFunctionsAppResource> builder)
    {
        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder.WithHttpEndpoint(targetPort: AzureFunctionsNodeContainerPort);
        }

        builder.WithHttpEndpoint();

        return builder.WithArgs(context =>
        {
            var targetEndpoint = builder.Resource.GetEndpoint("http");

            if (builder.Resource.Language is AzureFunctionsLanguage.TypeScript)
            {
                context.Args.Add("run");
                context.Args.Add("start");
                context.Args.Add("--");
            }
            else
            {
                context.Args.Add("host");
                context.Args.Add("start");
            }

            context.Args.Add("--port");
            context.Args.Add(targetEndpoint.Property(EndpointProperty.TargetPort));
        });
    }

    private static IResourceBuilder<AzureFunctionsAppResource> PublishAsAzureFunctionsNodeDockerFile(this IResourceBuilder<AzureFunctionsAppResource> builder)
    {
        var resource = builder.Resource;

        return builder.PublishAsDockerFile(containerBuilder =>
        {
            if (File.Exists(Path.Combine(resource.AppDirectory, "Dockerfile")))
            {
                return;
            }

            containerBuilder.WithDockerfileBuilder(resource.AppDirectory, dockerfileContext =>
            {
                // `func init --docker-only` is useful as a reference, but Core Tools 4.12.0 writes
                // Dockerfile/.dockerignore into the source directory and its TypeScript build step
                // varied based on exact flags. Aspire publish should be a deterministic model-to-
                // artifacts operation, so we generate the Core Tools-compatible shape ourselves.
                // Core Tools reference docs:
                // https://learn.microsoft.com/azure/azure-functions/functions-run-local#generate-docker-container-files
                var hasPackageJson = File.Exists(Path.Combine(resource.AppDirectory, "package.json"));
                var hasPackageLock = File.Exists(Path.Combine(resource.AppDirectory, "package-lock.json"));

                var dockerfile = dockerfileContext.Builder
                    .From(DefaultAzureFunctionsNodeImage)
                    .WorkDir(AzureFunctionsScriptRoot)
                    .Env("AzureWebJobsScriptRoot", AzureFunctionsScriptRoot)
                    .Env("AzureFunctionsJobHost__Logging__Console__IsEnabled", "true");

                if (hasPackageJson)
                {
                    dockerfile
                        .Copy("package*.json", "./")
                        .RunWithMounts(hasPackageLock ? "npm ci" : "npm install", "type=cache,target=/root/.npm");
                }

                dockerfile.Copy(".", ".");

                if (resource.Language is AzureFunctionsLanguage.TypeScript)
                {
                    dockerfile.Run("npm run build");
                }

                if (hasPackageJson)
                {
                    // Keep build tools available until TypeScript compilation completes, but don't
                    // leave development dependencies such as Core Tools in the deployed app.
                    dockerfile.Run("npm prune --omit=dev");
                }
            });

            if (containerBuilder.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
            {
                dockerfileBuildAnnotation.BuildContextIgnoreContent ??= resource.Language is AzureFunctionsLanguage.TypeScript
                    ? DefaultAzureFunctionsNodeTypeScriptBuildContextIgnoreContent
                    : DefaultAzureFunctionsNodeBuildContextIgnoreContent;
            }
        });
    }

    /// <summary>
    /// Configures the Azure Functions project resource to use the specified Azure Storage resource as its host storage.
    /// </summary>
    /// <param name="builder">The resource builder for the Azure Functions project resource.</param>
    /// <param name="storage">The resource builder for the Azure Storage resource to be used as host storage.</param>
    /// <returns>The resource builder for the Azure Functions project resource, configured with the specified host storage.</returns>
    [AspireExport]
    [Obsolete("Use WithHostStorage on the AzureFunctionsResource returned by AddDotnetAzureFunction instead.")]
    public static IResourceBuilder<AzureFunctionsProjectResource> WithHostStorage(this IResourceBuilder<AzureFunctionsProjectResource> builder, IResourceBuilder<AzureStorageResource> storage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(storage);

        return WithHostStorageCore(builder, storage.Resource);
    }

    /// <summary>
    /// Configures the Azure Functions app resource to use the specified Azure Storage resource as its host storage.
    /// </summary>
    /// <param name="builder">The resource builder for the Azure Functions app resource.</param>
    /// <param name="storage">The resource builder for the Azure Storage resource to be used as host storage.</param>
    /// <returns>The resource builder for the Azure Functions app resource, configured with the specified host storage.</returns>
    [AspireExport("withAzureFunctionsAppHostStorage", MethodName = "withHostStorage")]
    [Experimental("ASPIREAZUREFUNCTIONS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<AzureFunctionsAppResource> WithHostStorage(this IResourceBuilder<AzureFunctionsAppResource> builder, IResourceBuilder<AzureStorageResource> storage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(storage);

        return WithHostStorageCore(builder, storage.Resource);
    }

    private static IResourceBuilder<TResource> WithHostStorageCore<TResource>(IResourceBuilder<TResource> builder, AzureStorageResource storage)
        where TResource : IAzureFunctionsResource
    {
        builder.Resource.HostStorage = storage;

        // PublishAsDockerFile converts directory-based Functions apps to a private ContainerResource
        // that no longer implements IAzureFunctionsResource. Keep host storage as an annotation too
        // so the before-start cleanup/relationship pass still sees it after conversion.
        return builder.WithAnnotation(new AzureFunctionsHostStorageAnnotation(storage), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Injects Azure Functions specific connection information into the environment variables of the Azure Functions
    /// project resource.
    /// </summary>
    /// <typeparam name="TSource">The resource that implements the <see cref="IResourceWithAzureFunctionsConfig"/>.</typeparam>
    /// <param name="destination">The resource where connection information will be injected.</param>
    /// <param name="source">The resource from which to extract the connection string.</param>
    /// <param name="connectionName">An override of the source resource's name for the connection name. The resulting connection name will be connectionName if this is not null.</param>
    /// <remarks>This method is not available in polyglot app hosts. Use the standard <c>withReference</c> method from the base resource builder instead.</remarks>
    [AspireExportIgnore(Reason = "IResourceWithAzureFunctionsConfig is an internal interface constraint not compatible with ATS.")]
    [Obsolete("Use WithReference on the AzureFunctionsResource returned by AddDotnetAzureFunction instead.")]
    public static IResourceBuilder<AzureFunctionsProjectResource> WithReference<TSource>(this IResourceBuilder<AzureFunctionsProjectResource> destination, IResourceBuilder<TSource> source, string? connectionName = null)
        where TSource : IResourceWithConnectionString, IResourceWithAzureFunctionsConfig
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);

        return WithReferenceCore(destination, source, connectionName);
    }

    /// <summary>
    /// Injects Azure Functions specific connection information into the environment variables of the Azure Functions
    /// app resource.
    /// </summary>
    /// <typeparam name="TSource">The resource that implements the <see cref="IResourceWithAzureFunctionsConfig"/>.</typeparam>
    /// <param name="destination">The resource where connection information will be injected.</param>
    /// <param name="source">The resource from which to extract the connection string.</param>
    /// <param name="connectionName">An override of the source resource's name for the connection name. The resulting connection name will be connectionName if this is not null.</param>
    /// <remarks>This method is not available in polyglot app hosts. Use the standard <c>withReference</c> method from the base resource builder instead.</remarks>
    [AspireExportIgnore(Reason = "IResourceWithAzureFunctionsConfig is an internal interface constraint not compatible with ATS.")]
    [Experimental("ASPIREAZUREFUNCTIONS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<AzureFunctionsAppResource> WithReference<TSource>(this IResourceBuilder<AzureFunctionsAppResource> destination, IResourceBuilder<TSource> source, string? connectionName = null)
        where TSource : IResourceWithConnectionString, IResourceWithAzureFunctionsConfig
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);

        return WithReferenceCore(destination, source, connectionName);
    }

    internal static IResourceBuilder<AzureFunctionsProjectResource>? TryWithReference(
        IResourceBuilder<AzureFunctionsProjectResource> destination,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name)
    {
        if (source.Resource is not IResourceWithConnectionString || source.Resource is not IResourceWithAzureFunctionsConfig azureFunctionsConfig)
        {
            return null;
        }

        if (optional)
        {
            throw new InvalidOperationException("Optional references are not supported for Azure Functions resources.");
        }

        if (name is not null)
        {
            throw new InvalidOperationException("Named service references are not supported for Azure Functions resources.");
        }

        return TryWithReferenceCore(destination, source, connectionName, azureFunctionsConfig);
    }

    internal static IResourceBuilder<AzureFunctionsAppResource>? TryWithReference(
        IResourceBuilder<AzureFunctionsAppResource> destination,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name)
    {
        if (source.Resource is not IResourceWithConnectionString || source.Resource is not IResourceWithAzureFunctionsConfig azureFunctionsConfig)
        {
            return null;
        }

        if (optional)
        {
            throw new InvalidOperationException("Optional references are not supported for Azure Functions resources.");
        }

        if (name is not null)
        {
            throw new InvalidOperationException("Named service references are not supported for Azure Functions resources.");
        }

        return TryWithReferenceCore(destination, source, connectionName, azureFunctionsConfig);
    }

    private static IResourceBuilder<TDestination> WithReferenceCore<TDestination, TSource>(
        IResourceBuilder<TDestination> destination,
        IResourceBuilder<TSource> source,
        string? connectionName)
        where TDestination : IResourceWithEnvironment
        where TSource : IResourceWithConnectionString, IResourceWithAzureFunctionsConfig
    {
        destination.WithReferenceRelationship(source.Resource);

        return destination.WithEnvironment(context =>
        {
            connectionName ??= source.Resource.Name;
            source.Resource.ApplyAzureFunctionsConfiguration(context.EnvironmentVariables, connectionName);
        });
    }

    private static IResourceBuilder<TDestination> TryWithReferenceCore<TDestination>(
        IResourceBuilder<TDestination> destination,
        IResourceBuilder<IResource> source,
        string? connectionName,
        IResourceWithAzureFunctionsConfig azureFunctionsConfig)
        where TDestination : IResourceWithEnvironment
    {
        destination.WithReferenceRelationship(source.Resource);

        return destination.WithEnvironment(context =>
        {
            connectionName ??= source.Resource.Name;
            azureFunctionsConfig.ApplyAzureFunctionsConfiguration(context.EnvironmentVariables, connectionName);
        });
    }

    private static AzureStorageResource GetOrAddDefaultHostStorage(this IDistributedApplicationBuilder builder)
    {
        var storageResourceName = builder.CreateDefaultStorageName();
        var storage = builder.Resources
            // Resource enumeration exposes effective projections, but host storage remains a logical owner reference.
            .Select(static resource => resource.GetOwnerOrSelf())
            .OfType<AzureStorageResource>()
            .FirstOrDefault(r => r.Name == storageResourceName);

        if (storage is null)
        {
            storage = builder.AddAzureStorage(storageResourceName)
                // Azure Functions blob triggers require StorageAccountContributor access to the host storage
                // account when deployed. We assign this role to the implicit host storage resource.
                .WithDefaultRoleAssignments(StorageBuiltInRole.GetBuiltInRoleName,
                    StorageBuiltInRole.StorageBlobDataContributor,
                    StorageBuiltInRole.StorageTableDataContributor,
                    StorageBuiltInRole.StorageQueueDataContributor,
                    StorageBuiltInRole.StorageAccountContributor)
                .RunAsEmulator()
                .Resource;
        }

        if (storage.HasAnnotationOfType<AzureFunctionsHostStorageCleanupAnnotation>())
        {
            return storage;
        }

        // All Functions models share this storage resource. Register cleanup once rather than
        // adding one identical relationship pass per app (and duplicating every relationship).
        storage.Annotations.Add(new AzureFunctionsHostStorageCleanupAnnotation());
        builder.OnBeforeStart((data, token) =>
        {
            var removeStorage = true;
            // Look at all of the resources and if none of them use the default storage, then we can remove it.
            // This is because we're unable to cleanly add a resource to the builder from within a callback.
            foreach (var item in data.Model.Resources.GetResourceOwners().OfType<IAzureFunctionsResource>())
            {
                if (item.HostStorage == storage)
                {
                    removeStorage = false;
                }

                if (item.HostStorage is not null)
                {
                    // Add the relationship to the host storage resource.
                    builder.CreateResourceBuilder(item).WithReferenceRelationship(item.HostStorage);
                }
            }

            foreach (var item in data.Model.Resources.GetResourceOwners().Where(r => r is not IAzureFunctionsResource))
            {
                if (!item.TryGetLastAnnotation<AzureFunctionsHostStorageAnnotation>(out var annotation))
                {
                    continue;
                }

                if (annotation.HostStorage == storage)
                {
                    removeStorage = false;
                }

                builder.CreateResourceBuilder(item).WithReferenceRelationship(annotation.HostStorage);
            }

            if (removeStorage)
            {
                data.Model.Resources.Remove(storage);
            }

            return Task.CompletedTask;
        });

        return storage;
    }

    private static string GetAzureFunctionsAppCommand(AzureFunctionsLanguage language) => language switch
    {
        AzureFunctionsLanguage.TypeScript => "npm",
        AzureFunctionsLanguage.JavaScript => "func",
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };

    private static string GetLanguageName(AzureFunctionsLanguage language) => language switch
    {
        AzureFunctionsLanguage.TypeScript => "typescript",
        AzureFunctionsLanguage.JavaScript => "javascript",
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };

    private static string CreateDefaultStorageName(this IDistributedApplicationBuilder builder)
    {
        // Use ProjectNameSha256 for stable naming across deployments regardless of path
        var applicationHash = builder.Configuration["AppHost:ProjectNameSha256"]![..5].ToLowerInvariant();
        return $"{DefaultAzureFunctionsHostStorageName}{applicationHash}";
    }

    private static string NormalizePathForCurrentPlatform(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        // Fix slashes
        path = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

        return Path.GetFullPath(path);
    }

    private sealed class AzureFunctionsProjectMetadata(string projectPath) : IProjectMetadata
    {
        private string? _resolvedProjectPath;

        public string ProjectPath => _resolvedProjectPath ??= ResolveProjectPath(projectPath);

        public bool SuppressBuild => false;

        private static string ResolveProjectPath(string path)
        {
            if (Directory.Exists(path))
            {
                // Path is a directory, assume it's a project directory
                var projectFiles = Directory.GetFiles(path, "*.csproj", new EnumerationOptions
                {
                    MatchCasing = MatchCasing.CaseInsensitive,
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = true
                });

                if (projectFiles.Length != 1)
                {
                    // Either no project files found or multiple project files found,
                    // just let it pass through and be handled later during resource start
                    return path;
                }

                return Path.GetFullPath(projectFiles[0]);
            }

            return path;
        }
    }

    private sealed class AzureFunctionsHostStorageAnnotation(AzureStorageResource hostStorage) : IResourceAnnotation
    {
        public AzureStorageResource HostStorage { get; } = hostStorage;
    }

    private sealed class AzureFunctionsHostStorageCleanupAnnotation : IResourceAnnotation
    {
    }

    /// <summary>
    /// Launch configuration for Azure Functions projects, serialized to JSON for DCP.
    /// Uses type "azure-functions" so the VS Code extension can launch via func host start.
    /// </summary>
    private sealed class AzureFunctionsLaunchConfiguration
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "azure-functions";

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = string.Empty;

        [JsonPropertyName("project_path")]
        public string ProjectPath { get; set; } = string.Empty;
    }

    private sealed class AzureFunctionsNodeLaunchConfiguration
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = NodeFunctionsLaunchConfigurationType;

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = string.Empty;

        [JsonPropertyName("app_directory")]
        public string AppDirectory { get; set; } = string.Empty;

        [JsonPropertyName("command")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("language")]
        public string Language { get; set; } = string.Empty;

        [JsonPropertyName("worker_runtime")]
        public string WorkerRuntime { get; set; } = string.Empty;
    }
}
