// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTS001 // The stable Functions factory uses experimental integration-authoring infrastructure.
#pragma warning disable ASPIREEXTENSION001 // Functions owns its IDE launch contract.

using System.Globalization;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;
using Aspire.Shared;

namespace Aspire.Hosting;

public static partial class AzureFunctionsProjectResourceExtensions
{
    internal const string FunctionsExternalBuildLaunchConfigurationType = "azure-functions-with-external-build.v1";
    private const string FunctionsLaunchConfigurationType = "azure-functions";
    // Aspire VS Code sessions advertise this capability (see DebugSupportExtensions.AspireExtensionBaselineCapability).
    private const string AspireExtensionBaselineCapability = "baseline.v1";

    /// <summary>
    /// Adds an SDK-style Azure Functions project to the distributed application.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The resource name used for service discovery.</param>
    /// <param name="projectPath">The project file or directory, relative to the AppHost directory unless absolute.</param>
    /// <param name="options">Options that select or exclude the launch profile, or <see langword="null"/> to use the default launch profile.</param>
    /// <returns>The Azure Functions resource builder for additional configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="name"/>, or <paramref name="projectPath"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="projectPath"/> is empty.</exception>
    /// <exception cref="DistributedApplicationException">
    /// The path is a file-based C# app rather than a project, or the project's launch settings don't define the launch
    /// profile named in <paramref name="options"/>, including when the project has no launch settings file.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Aspire builds the project and starts Azure Functions Core Tools using the project's SDK-selected
    /// invocation. C# isolated-worker projects are the validated workload. SDK-style project path resolution
    /// is shared with <c>AddDotnetProject</c>; directories must contain exactly one supported project.
    /// File-based C# apps are not supported. Core Tools runs from the build output directory selected by the
    /// Functions SDK, so <c>WithWorkingDirectory</c> is not supported and fails when the application starts.
    /// </para>
    /// <para>
    /// The launch profile selected here configures the Functions HTTP endpoint, the Core Tools options such as
    /// <c>--port</c> and <c>--useHttps</c>, and the profile's environment variables. Use <paramref name="options"/>
    /// to select a different launch profile or to run without one. The application fails when it starts if launch
    /// profile annotations added later, including in before-start callbacks, such as
    /// <see cref="ExcludeLaunchProfileAnnotation"/>, change that selection. The endpoint keeps the port and scheme that
    /// the profile's <c>--port</c> and <c>--useHttps</c> options set when this method runs, so after those options
    /// change in the project's launch settings, the resource fails to start until the AppHost restarts. The profile's
    /// other Core Tools arguments are read for each launch, so changes to them apply when the resource restarts.
    /// Multiple replicas of a profile that sets the port keep the profile arguments captured when the application
    /// started instead, so they ignore later changes to the profile until the AppHost restarts. The profile's
    /// environment variables are read when this method runs, as they are for other .NET project resources, so changes
    /// to them apply after the AppHost restarts.
    /// </para>
    /// <para>
    /// An implicit Azure Storage resource is shared by Functions apps for host bookkeeping.
    /// Use <c>WithHostStorage</c> to select a different storage resource. <c>WithReference</c> calls on the
    /// returned builder configure both trigger bindings and Aspire client integrations. C# selects that overload by
    /// the builder's declared type, so a builder held as a base type, such as
    /// <c>IResourceBuilder&lt;DotnetProjectResource&gt;</c>, gets ordinary connection strings instead.
    /// SDK container publishing is enabled, and Azure Container Apps uses the <c>functionapp</c> kind.
    /// </para>
    /// <para>
    /// IDEs supporting <c>azure-functions-with-external-build.v1</c> launch Aspire's build output.
    /// Older compatible IDEs build the project themselves. Build-only environment customization is
    /// rejected, as are non-Debug configurations when the legacy Functions launcher cannot represent them.
    /// Compatible fallbacks wait for other coordinated initial builds before launching.
    /// Updating the IDE integration or running outside an IDE uses Aspire-owned initial builds.
    /// </para>
    /// </remarks>
    /// <example>
    /// Add a C# isolated-worker Functions project:
    /// <code lang="csharp">
    /// var storage = builder.AddAzureStorage("storage").RunAsEmulator();
    /// builder.AddDotnetAzureFunction("functions", "../Functions/Functions.csproj")
    ///     .WithBuildEnvironment("BUILD_FLAVOR", "local")
    ///     .WithHostStorage(storage)
    ///     .WithReference(storage.AddQueues("queue"));
    /// </code>
    /// Run a Functions project without its launch profile, so Aspire allocates the host port:
    /// <code lang="csharp">
    /// builder.AddDotnetAzureFunction("functions", "../Functions/Functions.csproj",
    ///     new DotnetAzureFunctionOptions { ExcludeLaunchProfile = true });
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureFunctionsResource> AddDotnetAzureFunction(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        string projectPath,
        DotnetAzureFunctionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(projectPath);

        var fullPath = NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, projectPath));
        if (string.Equals(Path.GetExtension(fullPath), ".cs", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(fullPath))
        {
            throw new DistributedApplicationException("Azure Functions requires an SDK-style project. File-based C# apps are not supported.");
        }

        return builder.AddDotnetProject(
            name,
            projectPath,
            static (resourceName, workingDirectory) => new AzureFunctionsResource(resourceName, workingDirectory),
            FunctionsExternalBuildLaunchConfigurationType,
            functionsBuilder =>
            {
                functionsBuilder.WithDotnetBaseDefaults(new ProjectResourceOptions
                {
                    LaunchProfileName = options?.LaunchProfileName,
                    ExcludeLaunchProfile = options?.ExcludeLaunchProfile ?? false
                });
                RejectUnresolvedLaunchProfile(functionsBuilder.Resource, options);

                var storage = builder.GetOrAddDefaultHostStorage();
                functionsBuilder.Resource.HostStorage = storage;
                functionsBuilder
                    .WithIconName("Flash")
                    .WithAnnotation(new AzureFunctionsAnnotation())
                    .WithAnnotation(new AzureFunctionsHostStorageAnnotation(storage), ResourceAnnotationMutationBehavior.Replace)
                    // The Functions worker SDK's build tasks keep the compiled assembly open after they run, which makes
                    // the next build of the project fail on Windows when MSBuild processes are reused. Remove this once
                    // the SDK releases the assembly: https://github.com/Azure/azure-functions-dotnet-worker/issues/3536
                    .WithAnnotation(new DisableMSBuildNodeReuseAnnotation())
                    .WithFunctionsEnvironment(configureLegacyDefaults: false)
                    .WithFunctionsHttpEndpoint(followEndpointChanges: true);

                if (builder.ExecutionContext.IsRunMode)
                {
                    functionsBuilder.WithRequiredCommand("func", AzureFunctionsCoreToolsHelpLink);
                    // These checks and the replica reconciliation are final actions of the before-start pipeline step.
                    // They run in registration order, after every BeforeStartEvent subscriber, lifecycle hook, and
                    // before-start step, so they see changes that before-start callbacks make, and before DCP creates the
                    // resource. The launch profile check runs before ConfigureReplicas, which excludes the launch profile
                    // itself for replicated fixed-port launches.
                    RejectLaunchProfileChanges(functionsBuilder);
                    AzureFunctionsHostOptions.ConfigureReplicas(functionsBuilder);
                    ConfigureFunctionsDebugSupport(functionsBuilder);
                    RejectExplicitWorkingDirectory(functionsBuilder);
                }
            },
            AzureFunctionsHostOptions.NormalizeSdkRunArguments);
    }

    /// <summary>
    /// Configures the Azure Storage resource used for Functions host bookkeeping.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="storage">The storage resource to use instead of implicit host storage.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="storage"/> is null.</exception>
    /// <remarks>
    /// When <paramref name="storage"/> is provisioned in Azure, the Functions app's identity receives its default role
    /// assignments, which for <c>AddAzureStorage</c> are the Storage Blob, Queue, and Table Data Contributor roles. The
    /// implicit host storage also grants Storage Account Contributor, which Blob storage bindings require on host storage.
    /// Use <c>WithRoleAssignments</c> on the Functions resource to grant other roles that the host and its bindings need.
    /// Explicit role assignments replace the storage resource's default role assignments for this app, so include every
    /// required role. For the roles that each binding requires, see
    /// <see href="https://learn.microsoft.com/azure/azure-functions/manage-connections#grant-permissions-to-an-identity">Grant permissions to an identity</see>.
    /// </remarks>
    [AspireExport("withAzureFunctionsHostStorage", MethodName = "withHostStorage")]
    public static IResourceBuilder<AzureFunctionsResource> WithHostStorage(
        this IResourceBuilder<AzureFunctionsResource> builder,
        IResourceBuilder<AzureStorageResource> storage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(storage);

        return WithHostStorageCore(builder, storage.Resource);
    }

    /// <summary>
    /// Configures a connection reference, preserving Functions binding settings for supported Azure resources.
    /// </summary>
    /// <param name="destination">The Azure Functions resource builder.</param>
    /// <param name="source">The connection-string resource to reference.</param>
    /// <param name="connectionName">The connection name, or the source resource name when null.</param>
    /// <param name="optional">Whether a missing connection string is allowed for an ordinary reference. Functions binding references do not support optional connections.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> or <paramref name="source"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="optional"/> is true for a Functions binding reference.</exception>
    /// <remarks>
    /// This overload also handles source builders stored as <see cref="IResourceWithConnectionString"/>.
    /// Resources without Functions-specific settings retain ordinary connection-string reference behavior.
    /// C# selects this overload by the declared type of <paramref name="destination"/>, so call it on the
    /// <c>IResourceBuilder&lt;AzureFunctionsResource&gt;</c> that <see cref="AddDotnetAzureFunction"/> returns.
    /// A builder held as a base type, such as <c>IResourceBuilder&lt;DotnetProjectResource&gt;</c>, including in a
    /// generic helper, uses the standard <c>WithReference</c> instead. That sets an ordinary
    /// <c>ConnectionStrings__{name}</c> value rather than the Functions binding settings.
    /// Polyglot AppHosts use the standard <c>withReference</c> dispatcher.
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the standard withReference dispatcher, which preserves Functions binding settings.")]
    public static IResourceBuilder<AzureFunctionsResource> WithReference(
        this IResourceBuilder<AzureFunctionsResource> destination,
        IResourceBuilder<IResourceWithConnectionString> source,
        string? connectionName = null,
        bool optional = false)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);

        return TryWithReference(destination, source, connectionName, optional, name: null)
            ?? ResourceBuilderExtensions.WithReference(destination, source, connectionName, optional);
    }

    /// <summary>
    /// Adds an environment variable used only while building the Functions project.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="name">The build environment variable name.</param>
    /// <param name="value">The build environment variable value.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="name"/>, or <paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <remarks>
    /// This does not set the host or worker runtime environment. Do not use build environment variables for
    /// secrets; they are carried in IDE launch metadata and can appear in build diagnostics.
    /// </remarks>
    [AspireExport("withAzureFunctionsBuildEnvironment", MethodName = "withBuildEnvironment")]
    public static IResourceBuilder<AzureFunctionsResource> WithBuildEnvironment(
        this IResourceBuilder<AzureFunctionsResource> builder,
        string name,
        string value)
    {
        DotnetProjectHostingExtensions.WithBuildEnvironment(builder, name, value);
        return builder;
    }

    /// <summary>
    /// Adds a callback that configures build-only environment variables for the Functions project.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="callback">The build environment callback.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="callback"/> is null.</exception>
    /// <remarks>Values are not added to the host or worker environment. They are not a secret transport.</remarks>
    [AspireExportIgnore(Reason = "Raw Action callbacks use the .NET build environment context; polyglot AppHosts use the name/value overload.")]
    public static IResourceBuilder<AzureFunctionsResource> WithBuildEnvironment(
        this IResourceBuilder<AzureFunctionsResource> builder,
        Action<EnvironmentCallbackContext> callback)
    {
        DotnetProjectHostingExtensions.WithBuildEnvironment(builder, callback);
        return builder;
    }

    /// <summary>
    /// Adds an asynchronous callback that configures build-only environment variables for the Functions project.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="callback">The asynchronous build environment callback.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="callback"/> is null.</exception>
    /// <remarks>Values are not added to the host or worker environment. They are not a secret transport.</remarks>
    [AspireExportIgnore(Reason = "Raw Func callbacks use the .NET build environment context; polyglot AppHosts use the name/value overload.")]
    public static IResourceBuilder<AzureFunctionsResource> WithBuildEnvironment(
        this IResourceBuilder<AzureFunctionsResource> builder,
        Func<EnvironmentCallbackContext, Task> callback)
    {
        DotnetProjectHostingExtensions.WithBuildEnvironment(builder, callback);
        return builder;
    }

    /// <summary>
    /// Configures the number of Functions host replicas.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="replicas">The number of replicas.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    /// <remarks>
    /// During local execution, multiple replicas use the launch profile's port as the public proxy port
    /// and receive independently allocated listener ports. A final replica count of one retains the
    /// direct profile port. Other profile arguments and environment settings are preserved.
    /// Persistent resources do not support multiple replicas.
    /// </remarks>
    [AspireExport("withAzureFunctionsReplicas", MethodName = "withReplicas")]
    public static IResourceBuilder<AzureFunctionsResource> WithReplicas(this IResourceBuilder<AzureFunctionsResource> builder, int replicas)
    {
        DotnetProjectHostingExtensions.WithReplicas(builder, replicas);
        return builder;
    }

    /// <summary>
    /// Disables automatic forwarded-header configuration when publishing the Functions project.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    [AspireExport("disableAzureFunctionsForwardedHeaders", MethodName = "disableForwardedHeaders")]
    public static IResourceBuilder<AzureFunctionsResource> DisableForwardedHeaders(this IResourceBuilder<AzureFunctionsResource> builder)
    {
        DotnetProjectHostingExtensions.DisableForwardedHeaders(builder);
        return builder;
    }

    /// <summary>
    /// Configures which endpoints contribute environment variables for the Functions project.
    /// </summary>
    /// <param name="builder">The Azure Functions resource builder.</param>
    /// <param name="filter">The filter selecting endpoints whose environment variables should be injected.</param>
    /// <returns>The same Azure Functions resource builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="filter"/> is null.</exception>
    /// <remarks>
    /// Filters compose: an endpoint is included only when every filter accepts it. In publish mode, this
    /// controls automatic <c>ASPNETCORE_URLS</c> configuration without removing endpoints or changing ingress.
    /// It does not change Core Tools run arguments or explicit environment values. When suppressing automatic
    /// configuration, supply a listening address appropriate for the deployed Functions host. Automatic configuration
    /// follows the Functions endpoint if it is renamed.
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses Func<EndpointAnnotation, bool>; polyglot AppHosts use the endpoint-name dispatcher.")]
    public static IResourceBuilder<AzureFunctionsResource> WithEndpointsInEnvironment(
        this IResourceBuilder<AzureFunctionsResource> builder,
        Func<EndpointAnnotation, bool> filter)
    {
        DotnetProjectHostingExtensions.WithEndpointsInEnvironment(builder, filter);
        return builder;
    }

    /// <summary>
    /// Configures endpoint environment-variable injection for Functions projects in polyglot AppHosts.
    /// </summary>
    [AspireExport("withAzureFunctionsEndpointsInEnvironment", MethodName = "withEndpointsInEnvironment")]
    internal static IResourceBuilder<AzureFunctionsResource> WithFunctionsEndpointsInEnvironmentForPolyglot(
        this IResourceBuilder<AzureFunctionsResource> builder,
        string[] endpointNames)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpointNames);

        var names = endpointNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return builder.WithEndpointsInEnvironment(endpoint => names.Contains(endpoint.Name));
    }

    internal static IResourceBuilder<AzureFunctionsResource>? TryWithReference(
        IResourceBuilder<AzureFunctionsResource> destination,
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

    private static void ConfigureFunctionsDebugSupport(IResourceBuilder<AzureFunctionsResource> builder)
    {
        var applicationBuilder = builder.ApplicationBuilder;
        var buildConfiguration = applicationBuilder.Configuration["AppHost:BuildConfiguration"];
        DebugSessionInfoParser.TryGetSupportedLaunchConfigurations(
            applicationBuilder.Configuration["DEBUG_SESSION_INFO"],
            out var supportedLaunchConfigurations);

        var launchConfigurationType = supportedLaunchConfigurations switch
        {
            { } supported when supported.Contains(FunctionsExternalBuildLaunchConfigurationType) => FunctionsExternalBuildLaunchConfigurationType,
            { } supported when supported.Contains(FunctionsLaunchConfigurationType) => FunctionsLaunchConfigurationType,
            // Visual Studio launches and debugs Functions projects loaded in its solution through its native project
            // system. Older versions advertise no capabilities, and Visual Studio 2026 advertises only "project".
            // Aspire VS Code sessions include "baseline.v1" in their list, which makes it authoritative: without a
            // Functions launch type, the generic project launcher must not replace the Core Tools host startup.
            { } supported when supported.Contains(KnownLaunchConfigurationTypes.Project)
                && !supported.Contains(AspireExtensionBaselineCapability) => KnownLaunchConfigurationTypes.Project,
            null when !string.IsNullOrEmpty(applicationBuilder.Configuration["DEBUG_SESSION_PORT"]) => KnownLaunchConfigurationTypes.Project,
            _ => FunctionsExternalBuildLaunchConfigurationType
        };

        builder.WithDebugSupport(
            (mode, cancellationToken) => CreateFunctionsLaunchConfigurationAsync(builder, mode, launchConfigurationType, buildConfiguration, cancellationToken),
            launchConfigurationType);

        applicationBuilder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            if (context.Model.Resources.Contains(builder.Resource)
                && builder.Resource.SupportsDebugging(applicationBuilder.Configuration, out var annotation)
                && annotation.LaunchConfigurationType is FunctionsLaunchConfigurationType or KnownLaunchConfigurationTypes.Project)
            {
                ValidateLegacyFunctionsBuildConfiguration(builder.Resource, annotation.LaunchConfigurationType, buildConfiguration);
            }

            return Task.CompletedTask;
        });
    }

    private static void RejectExplicitWorkingDirectory(IResourceBuilder<AzureFunctionsResource> builder)
    {
        // Core Tools serves the function app in its working directory, which the Functions SDK sets to the build
        // output (RunWorkingDirectory is $(OutDir)). IDE launchers always start the host there, so an explicit
        // directory would apply only to process launches and would not run the coordinated build output.
        // AzureFunctionsResource inherits WithWorkingDirectory from ExecutableResource, so reject it before startup.
        builder.ApplicationBuilder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            if (context.Model.Resources.Contains(builder.Resource)
                && builder.Resource.Annotations.OfType<ExecutableAnnotation>().LastOrDefault() is { WorkingDirectoryExplicitlySet: true })
            {
                throw new DistributedApplicationException(
                    $"Azure Functions resource '{builder.Resource.Name}' does not support WithWorkingDirectory. " +
                    "The Functions host runs from the build output directory selected by the Functions SDK.");
            }

            return Task.CompletedTask;
        });
    }

    private static void RejectUnresolvedLaunchProfile(AzureFunctionsResource resource, DotnetAzureFunctionOptions? options)
    {
        // The shared lookup rejects a named profile that the launch settings don't define, but it treats a project
        // without launch settings as having no profiles and ignores the name. The Functions endpoint, the Core Tools
        // port and HTTPS options, and the profile environment all come from this selection, so ignoring it would run
        // the host on a different port or scheme than the application asked for. Like the shared missing-profile
        // check, this applies in publish mode too, so the same AppHost doesn't fail in one mode and not the other.
        if (options is { ExcludeLaunchProfile: false, LaunchProfileName: { Length: > 0 } launchProfileName } &&
            resource.GetEffectiveLaunchProfile() is null)
        {
            throw new DistributedApplicationException(
                $"Azure Functions resource '{resource.Name}' selects launch profile '{launchProfileName}', but the project's launch settings don't define it. " +
                $"Add the profile to the project's Properties/launchSettings.json file, or set {nameof(DotnetAzureFunctionOptions.ExcludeLaunchProfile)} instead to run without a launch profile.");
        }
    }

    private static void RejectLaunchProfileChanges(IResourceBuilder<AzureFunctionsResource> builder)
    {
        // The Functions endpoint, whether Aspire passes its own --port, and the profile's environment variables come from
        // the launch profile as AddDotnetAzureFunction reads it. The profile's Core Tools arguments, in contrast, are read
        // from the project's launch settings again for every launch, including restarts. A launch profile annotation added
        // afterwards, or an edit to the profile's --port or --useHttps options, would leave the endpoint on a port or
        // scheme that Core Tools doesn't use. For example, excluding a profile with "--port 9000" keeps the endpoint fixed
        // at 9000 while Core Tools listens on its default port.
        var resource = builder.Resource;
        var selectedLaunchProfileName = resource.SelectLaunchProfileName();
        var selectedOptions = AzureFunctionsHostOptions.GetTrackedLaunchProfileEndpointOptions(resource)
            ?? throw new InvalidOperationException(
                $"Azure Functions resource '{resource.Name}' must create its Functions endpoint from the launch profile before its launch profile is validated.");
        builder.ApplicationBuilder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            if (!context.Model.Resources.Contains(resource))
            {
                return Task.CompletedTask;
            }

            var finalLaunchProfileName = resource.SelectLaunchProfileName();
            if (!string.Equals(selectedLaunchProfileName, finalLaunchProfileName, StringComparison.Ordinal))
            {
                throw new DistributedApplicationException(
                    $"Azure Functions resource '{resource.Name}' was added with {DescribeLaunchProfile(selectedLaunchProfileName)}, " +
                    $"but its launch profile annotations now select {DescribeLaunchProfile(finalLaunchProfileName)}. " +
                    $"Select or exclude the launch profile with the {nameof(DotnetAzureFunctionOptions)} passed to AddDotnetAzureFunction instead.");
            }

            RejectLaunchProfileEndpointChanges(resource, selectedLaunchProfileName, selectedOptions);
            return Task.CompletedTask;
        });

        // Replicated launches don't read the launch profile: replica reconciliation excludes it and passes the arguments it
        // captured when the application started, so later edits to the profile don't reach Core Tools.
        builder.OnBeforeResourceStarted((_, _, _) =>
        {
            if (!AzureFunctionsHostOptions.HasReplicatedLaunchProfile(resource))
            {
                RejectLaunchProfileEndpointChanges(resource, selectedLaunchProfileName, selectedOptions);
            }

            return Task.CompletedTask;
        });

        static string DescribeLaunchProfile(string? launchProfileName) =>
            launchProfileName is null ? "no launch profile" : $"launch profile '{launchProfileName}'";
    }

    private static void RejectLaunchProfileEndpointChanges(
        AzureFunctionsResource resource,
        string? selectedLaunchProfileName,
        AzureFunctionsHostOptions.LaunchProfileEndpointOptions selectedOptions)
    {
        // The launch settings can change after the application starts, for example when the project's
        // Properties/launchSettings.json is edited. Compare the profile that a launch would use now with the one the
        // endpoint was created from. Only the options that shape the endpoint matter here. Edits to the profile's other
        // Core Tools arguments apply when the resource restarts, because each launch reads them. Its environment
        // variables, like those of other .NET project resources, are read once when AddDotnetAzureFunction runs, so
        // edits to them apply only after the AppHost restarts.
        var launchProfile = resource.GetEffectiveLaunchProfile();
        var currentOptions = AzureFunctionsHostOptions.LaunchProfileEndpointOptions.FromLaunchProfile(launchProfile?.LaunchProfile);
        var sameLaunchProfile = string.Equals(selectedLaunchProfileName, launchProfile?.Name, StringComparison.Ordinal);
        if (sameLaunchProfile && currentOptions == selectedOptions)
        {
            return;
        }

        var change = sameLaunchProfile
            ? $"that profile now has {DescribeOptions(currentOptions)}"
            : $"the project's launch settings now select {Describe(launchProfile?.Name, currentOptions)}";
        throw new DistributedApplicationException(
            $"Azure Functions resource '{resource.Name}' was added with {Describe(selectedLaunchProfileName, selectedOptions)}, but {change}. " +
            "The Functions endpoint keeps the port and scheme it was created with, so restart the AppHost to apply launch profile changes.");

        static string Describe(string? launchProfileName, AzureFunctionsHostOptions.LaunchProfileEndpointOptions options) =>
            launchProfileName is null ? "no launch profile" : $"launch profile '{launchProfileName}' ({DescribeOptions(options)})";

        static string DescribeOptions(AzureFunctionsHostOptions.LaunchProfileEndpointOptions options) =>
            $"{(options.Port is int port ? $"port {port.ToString(CultureInfo.InvariantCulture)}" : "no port")}, HTTPS {(options.UseHttps ? "on" : "off")}";
    }

    private static void ValidateLegacyFunctionsBuildConfiguration(AzureFunctionsResource resource, string launchConfigurationType, string? buildConfiguration)
    {
        // The legacy Functions DTO has only a project path; its launcher builds Debug by default.
        // The generic project contract, in contrast, carries an explicit build configuration.
        if (launchConfigurationType == FunctionsLaunchConfigurationType
            && buildConfiguration is { Length: > 0 } configuration
            && !string.Equals(configuration, "Debug", StringComparison.OrdinalIgnoreCase))
        {
            throw new DistributedApplicationException(
                $"Azure Functions resource '{resource.Name}' requests build configuration '{configuration}', which the legacy " +
                $"'{FunctionsLaunchConfigurationType}' launch contract cannot honor. Use an IDE that advertises " +
                $"'{FunctionsExternalBuildLaunchConfigurationType}', run outside the IDE, or use the Debug configuration.");
        }
    }

    private static async Task<object> CreateFunctionsLaunchConfigurationAsync(
        IResourceBuilder<AzureFunctionsResource> builder,
        string mode,
        string launchConfigurationType,
        string? buildConfiguration,
        CancellationToken cancellationToken)
    {
        var resource = builder.Resource;
        if (launchConfigurationType == FunctionsExternalBuildLaunchConfigurationType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!resource.TryGetLastAnnotation<DotnetProgramBuildCompletionAnnotation>(out var completion))
            {
                throw InvalidBuildMetadata();
            }

            // Launch metadata can be requested before DCP starts the resource. Await the shared build
            // barrier here as well, so pending or failed builds cannot expose incomplete or stale output.
            await completion.Callback(builder.ApplicationBuilder.ExecutionContext.Services, cancellationToken).ConfigureAwait(false);
        }

        var metadata = resource.GetProjectMetadata();
        if (launchConfigurationType is FunctionsLaunchConfigurationType or KnownLaunchConfigurationTypes.Project)
        {
            ValidateLegacyFunctionsBuildConfiguration(resource, launchConfigurationType, buildConfiguration);
        }

        if (launchConfigurationType == FunctionsLaunchConfigurationType)
        {
            return new AzureFunctionsLaunchConfiguration { Mode = mode, ProjectPath = metadata.ProjectPath };
        }

        if (launchConfigurationType == KnownLaunchConfigurationTypes.Project)
        {
            return new ProjectLaunchConfiguration
            {
                Mode = mode,
                ProjectPath = metadata.ProjectPath,
                BuildConfiguration = buildConfiguration,
                SuppressBuild = false,
                DisableLaunchProfile = resource.HasAnnotationOfType<ExcludeLaunchProfileAnnotation>(),
                LaunchProfile = resource.GetEffectiveLaunchProfile()?.Name ?? string.Empty
            };
        }

        if (!metadata.SuppressBuild || string.IsNullOrEmpty(metadata.BuildWorkingDirectory))
        {
            throw InvalidBuildMetadata();
        }

        return new AzureFunctionsExternalBuildLaunchConfiguration
        {
            Mode = mode,
            ProjectPath = metadata.ProjectPath,
            BuildConfiguration = buildConfiguration,
            BuildEnvironment = metadata.BuildEnvironment.Count == 0 ? null : metadata.BuildEnvironment.ToDictionary(),
            BuildWorkingDirectory = metadata.BuildWorkingDirectory,
            LaunchProfilePort = AzureFunctionsHostOptions.GetReplicatedProfilePort(resource)
        };

        InvalidOperationException InvalidBuildMetadata() => new(
            $"Azure Functions resource '{resource.Name}' requires completed external-build metadata for '{FunctionsExternalBuildLaunchConfigurationType}'.");
    }

    private sealed class AzureFunctionsExternalBuildLaunchConfiguration
    {
        [JsonPropertyName("type")]
        public string Type { get; } = FunctionsExternalBuildLaunchConfigurationType;

        [JsonPropertyName("mode")]
        public required string Mode { get; init; }

        [JsonPropertyName("project_path")]
        public required string ProjectPath { get; init; }

        [JsonPropertyName("build_configuration")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BuildConfiguration { get; init; }

        [JsonPropertyName("build_environment")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? BuildEnvironment { get; init; }

        // This launch type always describes Aspire's coordinated build, which runs through DCP. DCP doesn't pass on the
        // MSBuild path variables when the IDE advertises build-environment-suppress.v1 (see
        // MsBuildPathEnvironmentVariables), which Aspire VS Code extensions advertise together with this launch type.
        [JsonPropertyName("build_environment_suppress")]
        public string[] BuildEnvironmentSuppress { get; } = [.. MsBuildPathEnvironmentVariables.Names];

        [JsonPropertyName("build_working_directory")]
        public required string BuildWorkingDirectory { get; init; }

        [JsonPropertyName("suppress_build")]
        public bool SuppressBuild { get; } = true;

        [JsonPropertyName("launch_profile_port")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? LaunchProfilePort { get; init; }
    }
}
