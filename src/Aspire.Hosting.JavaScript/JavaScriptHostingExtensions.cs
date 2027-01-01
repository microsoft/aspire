// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001
#pragma warning disable ASPIREEXTENSION001
#pragma warning disable ASPIREDOCKERFILEBUILDER001

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.ApplicationModel.Docker;
using Aspire.Hosting.JavaScript;
using Aspire.Hosting.JavaScript.Internal;
using Aspire.Hosting.JavaScript.Internal.Workspace;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding JavaScript applications to an <see cref="IDistributedApplicationBuilder"/>.
/// </summary>
public static partial class JavaScriptHostingExtensions
{
    private const string BrowserCapability = "browser";
    // Default to the public npm registry so generated Dockerfiles work for customers out of the box.
    // Operators who want an internal mirror can override it at build time via `--build-arg NPM_REGISTRY=...`.
    // See https://github.com/microsoft/aspire/issues/19370.
    private const string DefaultNpmRegistry = "https://registry.npmjs.org/";
    private const string DefaultPnpmVersion = "10.30.1";
    private const string DefaultJavaScriptRunScriptName = "dev";
    // Target for `pnpm deploy` in PackageScript publish mode. Outside /app (the workspace root in the
    // build stage) so the runtime stage can COPY just this self-contained directory.
    private const string PackageScriptDeployPath = "/deploy";
    private const string DefaultYarpImage = Yarp.YarpContainerImageTags.Registry + "/" + Yarp.YarpContainerImageTags.Image + ":" + Yarp.YarpContainerImageTags.Tag;

    // Help links surfaced when a required command is missing, mapped to a command by ResolveHelpLink.
    private const string NodeHelpLink = "https://nodejs.org/en/download/";
    private const string NpmHelpLink = "https://nodejs.org/en/download";
    private const string BunHelpLink = "https://bun.sh/docs/installation";
    private const string DenoHelpLink = "https://docs.deno.com/runtime/getting_started/installation/";
    private const string YarnHelpLink = "https://yarnpkg.com/getting-started/install";
    private const string PnpmHelpLink = "https://pnpm.io/installation";
    private const string DenoDefaultUser = "deno";
    private const string DenoDefaultUserAndGroup = "deno:deno";

    // Deno's dependency store. Pinned to a known path so multi-stage builds can copy it from the
    // build stage into the runtime stage. See https://docs.deno.com/runtime/reference/docker/.
    private const string DenoCacheDirectory = "/deno-dir";

    // npm/yarn/pnpm are Node CLIs: whether they install packages or launch the app's run script, they spawn
    // node, so node must be on PATH too. bun is a full Node replacement and needs no node.
    private static readonly string[] s_nodeBasedPackageManagers = ["npm", "yarn", "pnpm"];

    // This is the order of config files that Vite will look for by default
    // See https://github.com/vitejs/vite/blob/main/packages/vite/src/node/constants.ts#L97
    private static readonly string[] s_defaultConfigFiles = ["vite.config.js", "vite.config.mjs", "vite.config.ts", "vite.config.cjs", "vite.config.mts", "vite.config.cts"];

    // The token to replace with the relative path to the user's Vite config file
    private const string AspireViteConfigPathToken = "%%ASPIRE_VITE_CONFIG_PATH%%";

    // The token to replace with the absolute path to the original Vite config file
    private const string AspireViteAbsoluteConfigToken = "%%ASPIRE_VITE_ABSOLUTE_CONFIG_PATH%%";

    // A template Vite config that loads an existing config provides a default https configuration if one isn't present
    // Uses environment variables to configure a TLS certificate in PFX format and its password if specified
    // The value of %%ASPIRE_VITE_CONFIG_PATH%% is replaced with the relative path to the user's actual Vite config file at runtime
    // Vite only supports module style config files, so we don't have to handle commonjs style imports or exports here
    private const string AspireViteConfig = """
    import { defineConfig } from 'vite'
    import config from '%%ASPIRE_VITE_CONFIG_PATH%%'

    console.log('Applying Aspire specific Vite configuration for HTTPS support.')
    console.log('Found original Vite configuration at "%%ASPIRE_VITE_ABSOLUTE_CONFIG_PATH%%"')

    const aspireHttpsConfig = process.env['TLS_CONFIG_PFX'] ? {
        pfx: process.env['TLS_CONFIG_PFX'],
        passphrase: process.env['TLS_CONFIG_PASSWORD'],
    } : undefined

    const wrapConfig = (innerConfig) => ({
        ...innerConfig,
        server: {
            ...innerConfig.server,
            https: innerConfig.server?.https ?? aspireHttpsConfig,
        }
    })

    let finalConfig = config
    try {
        if (typeof config === 'function') {
            finalConfig = defineConfig((cfg) => {
                let innerConfig = config(cfg)

                return wrapConfig(innerConfig)
            });
        } else if (typeof config === 'object' && config !== null) {
            let innerConfig = config
            finalConfig = defineConfig(wrapConfig(innerConfig))
        } else {
            console.warn('Unexpected Vite config format. Falling back to original configuration without Aspire HTTPS modifications.')
            finalConfig = config
        }
    } catch {
        console.warn('Error applying Aspire Vite configuration. Falling back to original configuration without Aspire HTTPS modifications.')
        finalConfig = config
    }

    export default finalConfig
    """;

    /// <summary>
    /// Adds a node application to the application model. Node should be available on the PATH.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to add the resource to.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="appDirectory">The path to the directory containing the node application.</param>
    /// <param name="scriptPath">The path to the script relative to the app directory to run.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method executes a Node script directly using <c>node script.js</c>. If you want to use a package manager
    /// you can add one and configure the install and run scripts using the provided extension methods.
    ///
    /// If the application directory contains a <c>package.json</c> file, npm will be added as the default package manager.
    ///
    /// The resource receives the standard OpenTelemetry environment variables, such as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// and <c>OTEL_SERVICE_NAME</c>. They only take effect when the app registers an OpenTelemetry SDK: without one, the
    /// app sends no traces, metrics, or logs to the dashboard. A minimal setup installs the
    /// <c>@opentelemetry/auto-instrumentations-node</c> package in the app and loads its <c>register</c> module when Node
    /// starts, for example through <c>NODE_OPTIONS</c>:
    /// <code lang="csharp">
    /// builder.AddNodeApp("frontend", "../frontend", "app.js")
    ///        .WithEnvironment("NODE_OPTIONS", "--require @opentelemetry/auto-instrumentations-node/register");
    /// </code>
    /// See <see href="https://opentelemetry.io/docs/zero-code/js/"/> for other registration options.
    /// </remarks>
    /// <example>
    /// Add a Node app to the application model using yarn and 'yarn run dev' for running during development:
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddNodeApp("frontend", "../frontend", "app.js")
    ///        .WithYarn()
    ///        .WithRunScript("dev");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<NodeAppResource> AddNodeApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string scriptPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        appDirectory = Path.GetFullPath(appDirectory, builder.AppHostDirectory);
        var resource = new NodeAppResource(name, "node", appDirectory);

        var resourceBuilder = builder.CreateNodeAppBuilder(resource, scriptPath);

        if (File.Exists(Path.Combine(appDirectory, "package.json")))
        {
            // Automatically add npm as the package manager if a package.json file exists
            resourceBuilder.WithNpm();
        }

        return resourceBuilder;
    }

    private static IResourceBuilder<NodeAppResource> CreateNodeAppBuilder(
        this IDistributedApplicationBuilder builder,
        NodeAppResource resource,
        string scriptPath)
    {
        var resourceBuilder = builder.AddResource(resource)
            .WithNodeDefaults()
            .WithArgs(c =>
            {
                // If the JavaScriptRunScriptAnnotation is present, use that to run the app
                if (c.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runCommand) &&
                    c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    if (c.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx))
                    {
                        // The workspace resource owns the entire argv (executable + workspace selector +
                        // run + script + args), because the selector placement differs per package manager
                        // (npm's --workspace= is a suffix; yarn/pnpm/bun filter before run). So we don't
                        // reassemble it here. argv[0] is the executable and is set as the resource command in
                        // OnBeforeStart; only argv[1..] are args (see GetWorkspaceRunCommand).
                        foreach (var arg in wsCtx.Workspace.GetRunScriptCommand(wsCtx.WorkspaceProjectName, runCommand.ScriptName, runCommand.Args).Skip(1))
                        {
                            c.Args.Add(arg);
                        }
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(packageManager.ScriptCommand))
                        {
                            c.Args.Add(packageManager.ScriptCommand);
                        }

                        c.Args.Add(runCommand.ScriptName);

                        foreach (var arg in runCommand.Args)
                        {
                            c.Args.Add(arg);
                        }
                    }
                }
                else
                {
                    c.Args.Add(scriptPath);
                }
            })
            .WithIconName("CodeJsRectangle")
            .PublishAsDockerFile(c =>
            {
                // Use workspace root as Docker context if this is a workspace app
                var nodeDockerContextDir = resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsNodeCtx)
                    ? wsNodeCtx.Workspace.WorkingDirectory
                    : resource.WorkingDirectory;

                // Only generate a Dockerfile if one doesn't already exist in the context directory
                if (File.Exists(Path.Combine(nodeDockerContextDir, "Dockerfile")))
                {
                    return;
                }

                c.WithDockerfileBuilder(nodeDockerContextDir, dockerfileContext =>
                {
                    // Fail early (and aggregate all problems) before generating an invalid Dockerfile.
                    ValidateWorkspaceConfiguration(resource, dockerfileContext.Services, isPublishMode: true);

                    // For a workspace member the Docker context is the workspace root, but the Node pin must
                    // be resolved from the member directory first (a per-app .nvmrc / .tool-versions wins)
                    // and only then fall back to the root-level pin. Passing the context dir here would make
                    // the resolver never see the member's own pin.
                    var nodeWorkspaceRoot = wsNodeCtx?.Workspace.WorkingDirectory;
                    var nodeAppDirectory = resource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var wsNodeAppPath)
                        ? wsNodeAppPath.AppDirectory
                        : resource.WorkingDirectory;
                    var defaultBaseImage = new Lazy<string>(() => GetDefaultBaseImage(nodeAppDirectory, "alpine", dockerfileContext.Services, nodeWorkspaceRoot));

                    // Get custom base image from annotation, if present. A caller can configure only a runtime
                    // image, which leaves BuildImage null, so fall back to the package manager's own image
                    // before the Node.js default - bun and deno are absent from the Node.js images.
                    dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out var baseImageAnnotation);
                    resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager);

                    var baseBuildImage = baseImageAnnotation?.BuildImage
                        ?? packageManager?.DefaultBuildImage
                        ?? defaultBaseImage.Value;
                    var builderStage = dockerfileContext.Builder
                        .From(baseBuildImage, "build")
                        .EmptyLine()
                        .WorkDir("/app");

                    if (packageManager is not null)
                    {
                        // Initialize the Docker build stage with package manager-specific setup commands.
                        // This allows package managers to add prerequisite commands (e.g., enabling pnpm via corepack)
                        // before package installation and build steps.
                        packageManager.InitializeDockerBuildStage?.Invoke(builderStage);

                        var copiedAllSource = false;
                        if (resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                        {
                            copiedAllSource = builderStage.CopyPackageFilesForInstall(packageManager);
                            builderStage.AddInstallCommand(resource, packageManager, installCommand);
                        }

                        if (!copiedAllSource)
                        {
                            // Copy application source code after dependencies are installed
                            builderStage.Copy(".", ".");
                        }

                        // Run post-copy finalization (e.g. regenerate Yarn PnP resolution files)
                        packageManager.FinalizeDockerBuildStage?.Invoke(builderStage, resource);

                        resource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildCommand);

                        if (GetWorkspaceDependencyBuildCommand(resource, buildCommand) is { } depBuildCommand)
                        {
                            builderStage.EmptyLine()
                                .RunPackageManagerCommand(resource, depBuildCommand);
                        }

                        if (buildCommand is not null)
                        {
                            builderStage.EmptyLine()
                                .RunPackageManagerCommand(resource, BuildPackageScriptCommand(packageManager, buildCommand, resource));
                        }
                    }
                    else
                    {
                        // No package manager, just copy everything
                        builderStage.Copy(".", ".");
                    }

                    var logger = dockerfileContext.Services.GetService<ILogger<JavaScriptAppResource>>();
                    dockerfileContext.Builder.AddContainerFilesStages(dockerfileContext.Resource, logger);

                    var baseRuntimeImage = baseImageAnnotation?.RuntimeImage ?? defaultBaseImage.Value;
                    var runtimeStage = dockerfileContext.Builder
                        .From(baseRuntimeImage, "runtime")
                            .EmptyLine()
                            .WorkDir("/app")
                            .CopyFrom("build", "/app", "/app")
                            .AddContainerFiles(dockerfileContext.Resource, "/app", logger);

                    var entryPoint = GetPublishedEntryPoint(resource, scriptPath);
                    if (packageManager?.UsesYarnPnP == true && string.Equals(resource.Command, "node", StringComparison.Ordinal))
                    {
                        // Yarn PnP workspaces have no node_modules directory; plain `node` cannot resolve
                        // packages without loading .pnp.cjs / .pnp.loader.mjs. Enable Yarn in the runtime
                        // stage (warming Corepack's cache as the non-root `node` user so container startup
                        // works offline) and launch via `yarn node`, which wires up both CJS and ESM PnP hooks.
                        runtimeStage
                            .Run("corepack enable yarn")
                            .EmptyLine()
                            .Env("NODE_ENV", "production")
                            .EmptyLine()
                            .User("node")
                            .Run("yarn --version")
                            .EmptyLine()
                            .Entrypoint(["yarn", "node", entryPoint]);
                    }
                    else
                    {
                        runtimeStage
                            .EmptyLine()
                            .Env("NODE_ENV", "production")
                            .EmptyLine()
                            .User("node")
                            .EmptyLine()
                            .Entrypoint([resource.Command, entryPoint]);
                    }
                });
            });

        // Configure pipeline to ensure container file sources are built first
        resourceBuilder.WithPipelineConfiguration(context =>
        {
            if (resourceBuilder.Resource.TryGetAnnotationsOfType<ContainerFilesDestinationAnnotation>(out var containerFilesAnnotations))
            {
                var buildSteps = context.GetSteps(resourceBuilder.Resource, WellKnownPipelineTags.BuildCompute);

                foreach (var containerFile in containerFilesAnnotations)
                {
                    buildSteps.DependsOn(context.GetSteps(containerFile.Source, WellKnownPipelineTags.BuildCompute));
                }
            }
        });

        resourceBuilder.WithVSCodeDebugging(scriptPath, "node");

        if (builder.ExecutionContext.IsRunMode)
        {
            builder.OnBeforeStart((_, _) =>
            {
                // set the command to the package manager executable if the JavaScriptRunScriptAnnotation is present
                if (resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out _) &&
                    resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    resourceBuilder.WithCommand(GetRunExecutable(resourceBuilder.Resource, packageManager));
                }

                return Task.CompletedTask;
            });
        }

        return resourceBuilder;
    }

    private static IResourceBuilder<TResource> WithNodeDefaults<TResource>(this IResourceBuilder<TResource> builder) where TResource : JavaScriptAppResource =>
        builder.WithOtlpExporter()
            .WithRequiredCommandsFromPackageManager("node")
            .WithEnvironment("NODE_ENV", builder.ApplicationBuilder.Environment.IsDevelopment() ? "development" : "production")
            .WithCertificateTrustConfiguration((ctx) =>
            {
                if (ctx.Scope == CertificateTrustScope.Append)
                {
                    ctx.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = ctx.CertificateBundlePath;
                }
                else
                {
                    if (ctx.EnvironmentVariables.TryGetValue("NODE_OPTIONS", out var existingOptionsObj))
                    {
                        ctx.EnvironmentVariables["NODE_OPTIONS"] = existingOptionsObj switch
                        {
                            // Attempt to append to existing NODE_OPTIONS if possible, otherwise overwrite
                            string s when !string.IsNullOrEmpty(s) => $"{s} --use-openssl-ca",
                            ReferenceExpression re => ReferenceExpression.Create($"{re} --use-openssl-ca"),
                            _ => "--use-openssl-ca",
                        };
                    }
                    else
                    {
                        ctx.EnvironmentVariables["NODE_OPTIONS"] = "--use-openssl-ca";
                    }
                }

                return Task.CompletedTask;
            });

    // Registers a hook that materializes the resource's required commands just before start. The annotations are
    // added on BeforeStartEvent in every execution context, but they only have an effect in run mode, where
    // RequiredCommandValidationEventingSubscriber validates them against the local PATH on
    // BeforeResourceStartedEvent (which fires after BeforeStartEvent). Resolving them here - rather than eagerly
    // as each With* method runs - lets the package-manager selection settle first, so a later selection fully
    // replaces an earlier one without having to remove stale RequiredCommandAnnotations.
    // See https://github.com/microsoft/aspire/issues/18625.
    //
    // runtimeCommand is the executable the app was created to run with (node for
    // AddNodeApp/AddViteApp/AddJavaScriptApp, bun for AddBunApp); it launches the app whenever the app is not
    // routed through a package-manager run script.
    private static IResourceBuilder<TResource> WithRequiredCommandsFromPackageManager<TResource>(
        this IResourceBuilder<TResource> builder,
        string runtimeCommand) where TResource : JavaScriptAppResource
    {
        var resource = builder.Resource;
        builder.ApplicationBuilder.OnBeforeStart((_, _) =>
        {
            foreach (var (command, helpLink) in ResolveRequiredCommands(resource, runtimeCommand))
            {
                // Idempotent: skip commands already present so an unexpected second publish of BeforeStartEvent
                // cannot add duplicate RequiredCommandAnnotations for the same command.
                if (!resource.Annotations.OfType<RequiredCommandAnnotation>().Any(a => string.Equals(a.Command, command, StringComparison.Ordinal)))
                {
                    resource.Annotations.Add(new RequiredCommandAnnotation(command) { HelpLink = helpLink });
                }
            }

            return Task.CompletedTask;
        });

        return builder;
    }

    // Resolves the executables that must be on PATH for the app to install and run, from how the app is actually
    // launched. Two independent axes:
    //   - Runtime: apps that launch via a named package-manager run script (npm run dev / bun run dev) - which is
    //     every AddViteApp/AddJavaScriptApp, plus AddNodeApp/AddBunApp when WithRunScript is used - are launched by
    //     the package manager, so the package manager is the runtime. Apps that invoke a script file directly
    //     (AddNodeApp "server.js" / AddBunApp "server.ts" with no run script) are launched by their fixed runtime
    //     (node/bun) regardless of any package manager.
    //   - Install: a selected package manager also runs at install time, so it must be on PATH even when a
    //     different runtime launches the app - e.g. AddNodeApp(...).WithBun() runs `node server.js` but installs
    //     with `bun`, so both node and bun are required.
    // npm/yarn/pnpm additionally require node (they are Node CLIs); bun does not. This projection is what fixes
    // https://github.com/microsoft/aspire/issues/18625 (AddViteApp(...).WithBun() requires only bun) without
    // dropping the runtime for direct-script apps.
    private static IEnumerable<(string Command, string? HelpLink)> ResolveRequiredCommands(IResource resource, string runtimeCommand)
    {
        resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager);

        // A package manager only replaces the runtime when the app launches through a run script; otherwise the
        // runtime executes the script file directly.
        var launchesViaRunScript = resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out _);
        var runCommand = launchesViaRunScript && packageManager is not null
            ? packageManager.ExecutableName
            : runtimeCommand;

        var commands = new HashSet<string>(StringComparer.Ordinal) { runCommand };

        if (packageManager is not null)
        {
            commands.Add(packageManager.ExecutableName);
        }

        if (commands.Overlaps(s_nodeBasedPackageManagers))
        {
            commands.Add("node");
        }

        return commands.Select(static command => (command, ResolveHelpLink(command)));
    }

    // Maps a required executable to the install/help link surfaced when the command is missing on PATH.
    private static string? ResolveHelpLink(string command) => command switch
    {
        "node" => NodeHelpLink,
        "npm" => NpmHelpLink,
        "bun" => BunHelpLink,
        "deno" => DenoHelpLink,
        "yarn" => YarnHelpLink,
        "pnpm" => PnpmHelpLink,
        // Unknown/custom package manager: no specific install help link.
        _ => null,
    };

    // The default Docker image used for AddBunApp build and runtime stages.
    // Pinned to the major version tag to keep generated Dockerfiles deterministic
    // while still picking up patch updates. The image provides a non-root `bun` user.
    private const string DefaultBunImage = "oven/bun:1";

    // Default .dockerignore content emitted alongside the generated Bun Dockerfile using
    // BuildKit's per-Dockerfile ignore convention. The runtime stage uses `COPY . .` from the
    // build context so an ignore file is required to keep local node_modules, .git, dotenv
    // files, etc. out of the published image. Mirrors the recommendation at
    // https://bun.com/guides/ecosystem/docker.
    private const string DefaultBunBuildContextIgnoreContent = """
        # Generated by Aspire. Author <contextRoot>/.dockerignore to override.
        node_modules
        .git
        .gitignore
        .DS_Store
        npm-debug.log*
        yarn-debug.log*
        yarn-error.log*
        .pnpm-debug.log*
        .env
        .env.*
        .aspire
        aspire-output
        Dockerfile
        Dockerfile.*
        *.Dockerfile.dockerignore
        .dockerignore
        *.tsbuildinfo

        """;

    /// <summary>
    /// Adds a Bun application to the application model. Bun should be available on the PATH.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to add the resource to.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="appDirectory">The path to the directory containing the Bun application.</param>
    /// <param name="scriptPath">The path to the script (for example, <c>server.ts</c>) relative to <paramref name="appDirectory"/> to run.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method executes the script directly using <c>bun &lt;script&gt;</c>. Bun natively runs JavaScript and TypeScript
    /// files so no transpile step is required.
    ///
    /// If the application directory contains a <c>package.json</c> file, Bun will be added as the default package manager.
    /// When publishing to a container, the default base image is <c>oven/bun:1</c> for both the build and runtime stages.
    ///
    /// The resource receives the standard OpenTelemetry environment variables, such as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// and <c>OTEL_SERVICE_NAME</c>. They only take effect when the app registers an OpenTelemetry SDK: without one, the
    /// app sends no traces, metrics, or logs to the dashboard. See <see href="https://opentelemetry.io/docs/languages/js/"/>
    /// for how to register the OpenTelemetry JavaScript SDK.
    /// </remarks>
    /// <example>
    /// Add a Bun app to the application model:
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddBunApp("api", "../api", "server.ts");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<BunAppResource> AddBunApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string scriptPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        appDirectory = Path.GetFullPath(appDirectory, builder.AppHostDirectory);
        var resource = new BunAppResource(name, "bun", appDirectory);

        var resourceBuilder = builder.CreateBunAppBuilder(resource, scriptPath);

        if (File.Exists(Path.Combine(appDirectory, "package.json")))
        {
            // Automatically add bun as the package manager if a package.json file exists
            resourceBuilder.WithBun();
        }

        return resourceBuilder;
    }

    private static IResourceBuilder<BunAppResource> CreateBunAppBuilder(
        this IDistributedApplicationBuilder builder,
        BunAppResource resource,
        string scriptPath)
    {
        var resourceBuilder = builder.AddResource(resource)
            .WithBunDefaults()
            .WithArgs(c =>
            {
                // If the JavaScriptRunScriptAnnotation is present, use that to run the app
                if (c.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runCommand) &&
                    c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    if (c.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx))
                    {
                        // The workspace resource owns the entire argv. argv[0] is the executable and is set as the
                        // resource command in OnBeforeStart; only argv[1..] are args (see GetWorkspaceRunCommand).
                        foreach (var arg in wsCtx.Workspace.GetRunScriptCommand(wsCtx.WorkspaceProjectName, runCommand.ScriptName, runCommand.Args).Skip(1))
                        {
                            c.Args.Add(arg);
                        }
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(packageManager.ScriptCommand))
                        {
                            c.Args.Add(packageManager.ScriptCommand);
                        }

                        c.Args.Add(runCommand.ScriptName);

                        foreach (var arg in runCommand.Args)
                        {
                            c.Args.Add(arg);
                        }
                    }
                }
                else
                {
                    c.Args.Add(scriptPath);
                }
            })
            .WithIconName("CodeJsRectangle")
            .PublishAsDockerFile(c =>
            {
                // Use workspace root as Docker context if this is a workspace app
                var bunDockerContextDir = resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsBunCtx)
                    ? wsBunCtx.Workspace.WorkingDirectory
                    : resource.WorkingDirectory;

                // Only generate a Dockerfile if one doesn't already exist in the context directory
                if (File.Exists(Path.Combine(bunDockerContextDir, "Dockerfile")))
                {
                    return;
                }

                c.WithDockerfileBuilder(bunDockerContextDir, dockerfileContext =>
                {
                    // Fail early (and aggregate all problems) before generating an invalid Dockerfile.
                    ValidateWorkspaceConfiguration(resource, dockerfileContext.Services, isPublishMode: true);

                    // Get custom base image from annotation, if present
                    dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out var baseImageAnnotation);

                    // Provide a default .dockerignore that publishers emit alongside the generated
                    // Dockerfile using BuildKit's per-Dockerfile ignore convention
                    // (<dockerfile-name>.dockerignore). The runtime stage below copies source
                    // directly from the build context (`COPY . .`), so without an ignore file the
                    // user's local node_modules, .git, etc. would leak into the build context and
                    // into the image. Matches the recommendation at
                    // https://bun.com/guides/ecosystem/docker. The annotation lookup is guarded
                    // because WithDockerfileBuilder always adds a DockerfileBuildAnnotation, but
                    // we want to remain robust if a future refactor changes that.
                    if (dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
                    {
                        dockerfileBuildAnnotation.BuildContextIgnoreContent ??= DefaultBunBuildContextIgnoreContent;
                    }

                    // Bun ships its own runtime, so both stages default to the same Bun image rather than
                    // using a node-based image as in AddNodeApp.
                    var baseBuildImage = baseImageAnnotation?.BuildImage ?? DefaultBunImage;
                    var builderStage = dockerfileContext.Builder
                        .From(baseBuildImage, "build")
                        .EmptyLine()
                        .WorkDir("/app");

                    if (resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                    {
                        // Initialize the Docker build stage with package manager-specific setup commands.
                        packageManager.InitializeDockerBuildStage?.Invoke(builderStage);

                        var copiedAllSource = false;
                        if (resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                        {
                            copiedAllSource = builderStage.CopyPackageFilesForInstall(packageManager);
                            builderStage.AddInstallCommand(resource, packageManager, installCommand);
                        }

                        if (!copiedAllSource)
                        {
                            builderStage.Copy(".", ".");
                        }

                        // Run post-copy finalization (e.g. regenerate Yarn PnP resolution files when a
                        // Bun app is a member of a Yarn workspace). No-op for the default Bun package manager.
                        packageManager.FinalizeDockerBuildStage?.Invoke(builderStage, resource);

                        resource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildCommand);

                        if (GetWorkspaceDependencyBuildCommand(resource, buildCommand) is { } depBuildCommand)
                        {
                            builderStage.EmptyLine()
                                .RunPackageManagerCommand(resource, depBuildCommand);
                        }

                        if (buildCommand is not null)
                        {
                            builderStage.EmptyLine()
                                .RunPackageManagerCommand(resource, BuildPackageScriptCommand(packageManager, buildCommand, resource));
                        }
                    }
                    else
                    {
                        // No package manager, just copy everything
                        builderStage.Copy(".", ".");
                    }

                    var logger = dockerfileContext.Services.GetService<ILogger<JavaScriptAppResource>>();
                    dockerfileContext.Builder.AddContainerFilesStages(dockerfileContext.Resource, logger);

                    // When the package manager exposes production-only install args (e.g. bun's
                    // `--production`), emit a dedicated `prod-deps` stage that installs only the
                    // runtime dependencies. The runtime stage then overlays this stage's
                    // `node_modules` on top of the build output so the final image does not ship
                    // devDependencies. This mirrors the multi-stage pattern recommended at
                    // https://bun.com/guides/ecosystem/docker.
                    JavaScriptPackageManagerAnnotation? prodPackageManager = null;
                    JavaScriptInstallCommandAnnotation? prodInstallCommand = null;
                    var emitProdDepsStage =
                        resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out prodPackageManager) &&
                        resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out prodInstallCommand) &&
                        !string.IsNullOrEmpty(prodInstallCommand.ProductionInstallArgs);

                    if (emitProdDepsStage)
                    {
                        var pm = prodPackageManager!;
                        var install = prodInstallCommand!;
                        var prodDepsStage = dockerfileContext.Builder
                            .From(baseBuildImage, "prod-deps")
                            .EmptyLine()
                            .WorkDir("/app");

                        pm.InitializeDockerBuildStage?.Invoke(prodDepsStage);

                        if (pm.PackageFilesPatterns.Count > 0)
                        {
                            foreach (var packageFilePattern in pm.PackageFilesPatterns)
                            {
                                prodDepsStage.Copy(packageFilePattern.Source, packageFilePattern.Destination);
                            }
                        }
                        else
                        {
                            prodDepsStage.Copy("package.json", "./");
                        }

                        prodDepsStage.RunPackageManagerCommand(resource, BuildProductionInstallCommand(pm, install), pm.CacheMount);
                    }

                    // With a build script, the runtime needs the build stage's output (e.g. dist/index.js), which
                    // a clean checkout copied from the build context does not have. Copying the build stage's /app
                    // as-is would also ship its devDependencies, because COPY --from= merges directories and the
                    // prod-deps overlay cannot remove packages. So derive a stage that drops every node_modules
                    // (root and workspace members) from the build output; the runtime stage copies that, then
                    // overlays the prod-deps stage's /app, which holds only the manifests and the production
                    // node_modules trees.
                    var copyBuildOutput = emitProdDepsStage && resource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out _);
                    if (copyBuildOutput)
                    {
                        dockerfileContext.Builder
                            .From("build", "build-output")
                            .EmptyLine()
                            .WorkDir("/app")
                            .Run("find . -name node_modules -type d -prune -exec rm -rf {} +");
                    }

                    var baseRuntimeImage = baseImageAnnotation?.RuntimeImage ?? DefaultBunImage;
                    var runtimeBuilder = dockerfileContext.Builder
                        .From(baseRuntimeImage, "runtime")
                            .EmptyLine()
                            .WorkDir("/app");

                    if (copyBuildOutput)
                    {
                        runtimeBuilder
                            .CopyFrom("build-output", "/app", "./")
                            .CopyFrom("prod-deps", "/app", "./");
                    }
                    else if (emitProdDepsStage)
                    {
                        if (resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out _))
                        {
                            // In a workspace, Bun's isolated linker places member-specific dependency symlinks
                            // under <member>/node_modules (not only root /app/node_modules). Copy the source
                            // from the build context first (.dockerignore excludes host node_modules) and then
                            // overlay /app from prod-deps so both root and member-level node_modules survive.
                            runtimeBuilder
                                .Copy(".", ".")
                                .CopyFrom("prod-deps", "/app", "./");
                        }
                        else
                        {
                            // Mirror the multi-stage pattern recommended at https://bun.com/guides/ecosystem/docker:
                            // pull node_modules from the production-only install stage and the rest of the app
                            // source from the build context. The build stage exists for validation/caching but
                            // its filesystem is intentionally not copied here, because Docker's COPY --from=
                            // merges directories and would let devDependencies survive the overlay.
                            //
                            // A matching .dockerignore is emitted next to the published Dockerfile via the
                            // DockerfileBuildAnnotation.BuildContextIgnoreContent property (BuildKit's
                            // <dockerfile-name>.dockerignore convention) so local build artifacts
                            // (node_modules, .git, .aspire, etc.) do not leak into the image via COPY . . below.
                            runtimeBuilder
                                .CopyFrom("prod-deps", "/app/node_modules", "./node_modules")
                                .Copy(".", ".");
                        }
                    }
                    else
                    {
                        runtimeBuilder.CopyFrom("build", "/app", "/app");
                    }

                    runtimeBuilder
                        .AddContainerFiles(dockerfileContext.Resource, "/app", logger)
                        .EmptyLine()
                        .Env("NODE_ENV", "production")
                        .EmptyLine()
                        // The official oven/bun images provide a non-root `bun` user (UID 1000).
                        // See https://hub.docker.com/r/oven/bun
                        .User("bun")
                        .EmptyLine()
                        // Resolve the entry point inside the (possibly workspace-scoped) package directory so a
                        // workspace member runs "<packagePath>/<scriptPath>"; a non-workspace app is unchanged.
                        .Entrypoint([resource.Command, GetPublishedEntryPoint(resource, scriptPath)]);
                });
            });

        // Configure pipeline to ensure container file sources are built first
        resourceBuilder.WithPipelineConfiguration(context =>
        {
            if (resourceBuilder.Resource.TryGetAnnotationsOfType<ContainerFilesDestinationAnnotation>(out var containerFilesAnnotations))
            {
                var buildSteps = context.GetSteps(resourceBuilder.Resource, WellKnownPipelineTags.BuildCompute);

                foreach (var containerFile in containerFilesAnnotations)
                {
                    buildSteps.DependsOn(context.GetSteps(containerFile.Source, WellKnownPipelineTags.BuildCompute));
                }
            }
        });

        resourceBuilder.WithVSCodeDebugging(scriptPath, "bun");

        if (builder.ExecutionContext.IsRunMode)
        {
            builder.OnBeforeStart((_, _) =>
            {
                // Set the command to the package manager executable if a WithRunScript was configured.
                // For the default Bun package manager this is a no-op (executable is "bun"), but it correctly
                // handles cases where a user opts into a different package manager (e.g., WithYarn).
                if (resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out _) &&
                    resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    resourceBuilder.WithCommand(GetRunExecutable(resourceBuilder.Resource, packageManager));
                }

                return Task.CompletedTask;
            });
        }

        return resourceBuilder;
    }

    private static IResourceBuilder<TResource> WithBunDefaults<TResource>(this IResourceBuilder<TResource> builder) where TResource : JavaScriptAppResource =>
        builder.WithOtlpExporter()
            .WithRequiredCommandsFromPackageManager("bun")
            // Bun honors NODE_ENV for module resolution and runtime mode the same way Node does.
            // See https://bun.com/docs/runtime/env
            .WithEnvironment("NODE_ENV", builder.ApplicationBuilder.Environment.IsDevelopment() ? "development" : "production")
            .WithCertificateTrustConfiguration((ctx) =>
            {
                // Configure Bun's Node-compatible custom-CA hook for append-scope trust.
                // See https://bun.com/blog/bun-v1.3-nodejs-compatibility#node-extra-ca-certs.
                //
                // Important: Bun 1.3.10 and 1.3.14 still fail to trust Aspire's injected
                // self-signed localhost certificate for outgoing HTTPS requests with
                // UNABLE_TO_VERIFY_LEAF_SIGNATURE, even when NODE_EXTRA_CA_CERTS is set.
                // curl --cacert and Node.js with NODE_EXTRA_CA_CERTS accept the same cert.
                // Track the Bun dependency in https://github.com/microsoft/aspire/issues/17455.
                if (ctx.Scope == CertificateTrustScope.Append)
                {
                    ctx.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = ctx.CertificateBundlePath;
                }
                else
                {
                    // Bun reads NODE_OPTIONS for a subset of Node flags including --use-openssl-ca,
                    // which switches TLS verification to the OS trust store (matching the Override
                    // and System scopes here). See https://bun.com/docs/cli/run#node-options.
                    // This does not work around the Aspire dev-certificate issue above unless that
                    // certificate is trusted by the selected OS/OpenSSL store.
                    if (ctx.EnvironmentVariables.TryGetValue("NODE_OPTIONS", out var existingOptionsObj))
                    {
                        ctx.EnvironmentVariables["NODE_OPTIONS"] = existingOptionsObj switch
                        {
                            string s when !string.IsNullOrEmpty(s) => $"{s} --use-openssl-ca",
                            ReferenceExpression re => ReferenceExpression.Create($"{re} --use-openssl-ca"),
                            _ => "--use-openssl-ca",
                        };
                    }
                    else
                    {
                        ctx.EnvironmentVariables["NODE_OPTIONS"] = "--use-openssl-ca";
                    }
                }

                return Task.CompletedTask;
            });

    // The default Docker image used for AddDenoApp build and runtime stages.
    // Pin to a concrete tag because denoland/deno does not publish floating major tags.
    // The official image provides a non-root `deno` user.
    private const string DefaultDenoImage = "denoland/deno:2.9.0";

    // Default .dockerignore content emitted alongside the generated Deno Dockerfile using
    // BuildKit's per-Dockerfile ignore convention. The runtime stage copies source from the
    // build stage, but an ignore file keeps local .git, dotenv files, and Aspire artifacts out
    // of the build context. Deno can still materialize node_modules for npm compatibility
    // (`--node-modules-dir=auto` or `manual`), so keep local dependency folders out of
    // the build context just like the Bun/Node variants.
    private const string DefaultDenoBuildContextIgnoreContent = """
        # Generated by Aspire. Author <contextRoot>/.dockerignore to override.
        node_modules
        .git
        .gitignore
        .DS_Store
        .env
        .env.*
        .aspire
        aspire-output
        Dockerfile
        Dockerfile.*
        *.Dockerfile.dockerignore
        .dockerignore
        *.tsbuildinfo

        """;

    /// <summary>
    /// Adds a Deno application to the application model. Deno should be available on the PATH.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to add the resource to.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="appDirectory">The path to the directory containing the Deno application.</param>
    /// <param name="scriptPath">The path to the script (for example, <c>main.ts</c>) relative to <paramref name="appDirectory"/> to run.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// In run mode this method executes the script directly using <c>deno run -A &lt;script&gt;</c>. Generated
    /// containers use the more restrictive <c>deno run --allow-net --allow-env &lt;script&gt;</c> default. Deno
    /// natively runs JavaScript and TypeScript files so no transpile step is required. Deno's built-in OpenTelemetry
    /// integration is enabled via the <c>OTEL_DENO</c> environment variable, so traces, metrics, and logs flow to the
    /// Aspire dashboard with no application-level SDK wiring.
    ///
    /// The full Deno flag surface (granular permissions, <c>--config</c>/<c>--import-map</c>/<c>--lock</c>, unstable
    /// features, <c>--watch</c>, inspector flags, script args, and the <c>run</c>/<c>task</c>/<c>serve</c> sub-command
    /// modes) can be configured with the fluent <c>WithDeno*</c> methods (for example <see cref="WithDenoAllow"/>,
    /// <see cref="WithDenoConfig"/>, <see cref="WithDenoUnstable"/>, <see cref="WithDenoServe"/>). Configuring any of
    /// these fully replaces the default arg vector, so a Deno workload never has to fall back to <c>AddExecutable</c>.
    ///
    /// If the application directory contains a <c>package.json</c>, <c>deno.json</c>, or <c>deno.jsonc</c> file, Deno will
    /// be added as the default package manager. When publishing to a container, the default base image is
    /// <c>denoland/deno:2.9.0</c> for both the build and runtime stages.
    /// </remarks>
    /// <example>
    /// Add a Deno app to the application model:
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDenoApp("api", "../api", "main.ts");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<DenoAppResource> AddDenoApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string scriptPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        appDirectory = Path.GetFullPath(appDirectory, builder.AppHostDirectory);
        ValidateDenoScriptPath(scriptPath);
        var resource = new DenoAppResource(name, "deno", appDirectory);

        var resourceBuilder = builder.AddResource(resource)
            .WithDenoDefaults()
            .WithArgs(c =>
            {
                // An explicit Deno command-line annotation (configured via the WithDeno* fluent flag methods)
                // composes with WithRunScript. If no fluent mode method selected run/task/serve explicitly,
                // a run script still launches through `deno task <name>` and the Deno flags that are valid for
                // task launches are preserved.
                if (c.Resource.TryGetLastAnnotation<DenoCommandLineAnnotation>(out var denoCommandLine))
                {
                    var serveEndpointArguments = denoCommandLine.Mode == DenoCommandMode.Serve
                        ? GetDenoServeEndpointArguments(c.Resource, c.ExecutionContext.IsPublishMode)
                        : null;
                    c.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runScript);
                    c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager);
                    foreach (var arg in BuildDenoArgs(
                        denoCommandLine,
                        scriptPath,
                        serveEndpointArguments,
                        runScript: runScript,
                        packageManager: packageManager))
                    {
                        c.Args.Add(arg);
                    }
                }
                // If the JavaScriptRunScriptAnnotation is present, use that to run the app via `deno task <name>`.
                else if (c.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runCommand) &&
                    c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    if (!string.IsNullOrEmpty(packageManager.ScriptCommand))
                    {
                        c.Args.Add(packageManager.ScriptCommand);
                    }

                    c.Args.Add(runCommand.ScriptName);

                    foreach (var arg in runCommand.Args)
                    {
                        c.Args.Add(arg);
                    }
                }
                else
                {
                    // Direct execution differs from Node/Bun: Deno requires the `run` subcommand and, unlike
                    // Node/Bun, runs under a deny-by-default permission model. Aspire injects configuration via
                    // environment variables (PORT, OTLP endpoints, cert paths) and the app reads them with
                    // Deno.env / opens sockets with Deno.serve, both of which throw NotCapable without an explicit
                    // grant. `-A` (allow-all) is used to keep the developer experience on par with Node/Bun, whose
                    // runtimes are permissive by default. Users who want least-privilege can opt out with
                    // WithDenoAllowAll(false) and add explicit permission flags via the WithDeno* methods.
                    c.Args.Add("run");
                    c.Args.Add("-A");
                    c.Args.Add(scriptPath);
                }
            })
            .WithIconName("CodeJsRectangle")
            .PublishAsDockerFile(c =>
            {
                // Only generate a Dockerfile if one doesn't already exist in the app directory
                if (File.Exists(Path.Combine(resource.WorkingDirectory, "Dockerfile")))
                {
                    return;
                }

                c.WithDockerfileBuilder(resource.WorkingDirectory, dockerfileContext =>
                {
                    // Get custom base image from annotation, if present
                    dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out var baseImageAnnotation);

                    // Provide a default .dockerignore emitted alongside the generated Dockerfile using
                    // BuildKit's per-Dockerfile ignore convention (<dockerfile-name>.dockerignore). The
                    // runtime stage copies source from the build stage, so an ignore file keeps the user's
                    // local .git, dotenv files, and Aspire output out of the image.
                    if (dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
                    {
                        dockerfileBuildAnnotation.BuildContextIgnoreContent ??= DefaultDenoBuildContextIgnoreContent;
                    }

                    ThrowIfUnsupportedDenoDockerfileOptions(dockerfileContext.Resource);

                    // Deno ships its own runtime, so both stages default to the same Deno image. Unlike the Bun
                    // variant there is no separate production-dependency install stage: Deno caches remote and
                    // npm dependencies under DENO_DIR. Direct run/serve entrypoints pre-populate that cache in
                    // the build stage and use --cached-only at runtime. Task entrypoints are opaque shell
                    // commands in deno.json, so Aspire cannot safely infer their module graph.
                    var baseBuildImage = baseImageAnnotation?.BuildImage ?? DefaultDenoImage;
                    var buildStage = dockerfileContext.Builder
                        .From(baseBuildImage, "build");

                    // Package-script builds install from the manifest layer before copying the remaining source.
                    // Direct run/serve builds copy the full module graph first, then cache it with the same
                    // resolution and lock flags used by the runtime entrypoint.
                    dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptPublishModeAnnotation>(out var publishMode);
                    if (publishMode?.Mode == JavaScriptPublishMode.PackageScript)
                    {
                        if (!dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager) ||
                            !dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                        {
                            throw new InvalidOperationException("PublishAsPackageScript requires a Deno package manager. Add a deno.json file or call WithDeno().");
                        }

                        buildStage.EmptyLine();
                        packageManager.InitializeDockerBuildStage?.Invoke(buildStage);
                        buildStage
                            .EmptyLine()
                            .WorkDir("/app");

                        var copiedAllSource = buildStage.CopyPackageFilesForInstall(packageManager);
                        buildStage.AddInstallCommand(resource, packageManager, installCommand);

                        if (!copiedAllSource)
                        {
                            buildStage.Copy(".", ".");
                        }
                    }
                    else
                    {
                        var denoCacheCommand = BuildDenoCacheCommand(dockerfileContext.Resource, scriptPath, resource.WorkingDirectory);
                        buildStage
                            .EmptyLine()
                            // Pin DENO_DIR to a deterministic path so the runtime stage can copy the cache
                            // regardless of the base image's own default. The official denoland/deno image
                            // already uses /deno-dir, but a custom build image (WithDockerfileBaseImage) may not.
                            .Env("DENO_DIR", "/deno-dir")
                            .EmptyLine()
                            .WorkDir("/app")
                            .Copy(".", ".")
                            .EmptyLine()
                            .Run(denoCacheCommand);
                    }

                    if (dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildCommand))
                    {
                        if (!dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                        {
                            throw new InvalidOperationException("WithBuildScript requires a Deno package manager. Add a deno.json file or call WithDeno().");
                        }

                        buildStage
                            .EmptyLine()
                            .Run(BuildPackageScriptCommand(packageManager, buildCommand));
                    }

                    var logger = dockerfileContext.Services.GetService<ILogger<JavaScriptAppResource>>();
                    dockerfileContext.Builder.AddContainerFilesStages(dockerfileContext.Resource, logger);

                    var hasCustomRuntimeImage = baseImageAnnotation?.RuntimeImage is not null;
                    var baseRuntimeImage = baseImageAnnotation?.RuntimeImage ?? DefaultDenoImage;
                    var runtimeStage = dockerfileContext.Builder
                        .From(baseRuntimeImage, "runtime")
                            .EmptyLine()
                            // Match the build stage's DENO_DIR so the copied cache is discovered at runtime.
                            .Env("DENO_DIR", "/deno-dir")
                            .EmptyLine()
                            .WorkDir("/app");

                    if (hasCustomRuntimeImage)
                    {
                        runtimeStage
                            .CopyFrom("build", "/app", "/app")
                            // Ship the pre-populated dependency cache so direct run/serve container starts
                            // resolve everything locally instead of re-fetching from the network.
                            .CopyFrom("build", "/deno-dir", "/deno-dir");
                    }
                    else
                    {
                        runtimeStage
                            .CopyFrom("build", "/app", "/app", DenoDefaultUserAndGroup)
                            // Ship the pre-populated dependency cache so direct run/serve container starts
                            // resolve everything locally instead of re-fetching from the network.
                            .CopyFrom("build", "/deno-dir", "/deno-dir", DenoDefaultUserAndGroup);
                    }

                    runtimeStage
                            .AddContainerFiles(dockerfileContext.Resource, "/app", logger)
                            .EmptyLine()
                            // Deno honors NODE_ENV in its Node-compatibility mode (npm: specifiers, package.json
                            // "exports" conditions) exactly as Node/Bun do. Match the Bun publish block.
                            .Env("NODE_ENV", "production")
                            .EmptyLine();

                    if (!hasCustomRuntimeImage)
                    {
                        // The default denoland/deno images provide a non-root `deno` user. Respect custom runtime
                        // images' configured defaults because not every supported Deno variant defines that user
                        // (for example, denoland/deno:2.1-distroless).
                        // See https://github.com/denoland/deno_docker
                        runtimeStage
                            .User(DenoDefaultUser)
                            .EmptyLine();
                    }

                    runtimeStage.Entrypoint(BuildDenoEntrypoint(dockerfileContext.Resource, resource.Command, scriptPath));
                });
            });

        // Configure pipeline to ensure container file sources are built first
        resourceBuilder.WithPipelineConfiguration(context =>
        {
            if (resourceBuilder.Resource.TryGetAnnotationsOfType<ContainerFilesDestinationAnnotation>(out var containerFilesAnnotations))
            {
                var buildSteps = context.GetSteps(resourceBuilder.Resource, WellKnownPipelineTags.BuildCompute);

                foreach (var containerFile in containerFilesAnnotations)
                {
                    buildSteps.DependsOn(context.GetSteps(containerFile.Source, WellKnownPipelineTags.BuildCompute));
                }
            }
        });

        // Automatically add Deno as the package manager if a Deno or npm project manifest exists. Deno projects are
        // commonly configured through deno.json/deno.jsonc (tasks, imports), and Deno also honors package.json in its
        // Node compatibility mode.
        if (File.Exists(Path.Combine(appDirectory, "package.json")) ||
            File.Exists(Path.Combine(appDirectory, "deno.json")) ||
            File.Exists(Path.Combine(appDirectory, "deno.jsonc")))
        {
            resourceBuilder.WithDeno();
        }

        resourceBuilder.WithVSCodeDebugging(scriptPath, "deno");

        if (builder.ExecutionContext.IsRunMode)
        {
            builder.OnBeforeStart((_, _) =>
            {
                ThrowIfDenoOptionsConflictWithPackageManager(resourceBuilder.Resource);

                // Set the command to the package manager executable if a WithRunScript was configured.
                // For the default Deno package manager this is a no-op (executable is "deno"), but it keeps the
                // command consistent if a user opts into a different package manager.
                if (resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out _) &&
                    resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    resourceBuilder.WithCommand(GetRunExecutable(resourceBuilder.Resource, packageManager));
                }

                return Task.CompletedTask;
            });
        }

        return resourceBuilder;
    }

    private static IResourceBuilder<TResource> WithDenoDefaults<TResource>(this IResourceBuilder<TResource> builder) where TResource : JavaScriptAppResource
    {
        // Deno has first-class, built-in OpenTelemetry support. Setting OTEL_DENO=true enables automatic export
        // of traces, metrics, and logs with no application-level SDK required. Enable it only when an OTLP HTTP
        // endpoint is injected; dashboard-free AppHosts remain valid and should not require an observability
        // backend merely because they host a Deno workload.
        //
        // Deno's native exporter sends OTLP as Protobuf over HTTP, so request that dashboard endpoint instead
        // of Aspire's default gRPC preference.
        //
        // No `--unstable-otel` flag is emitted: native OTel is STABLE on the pinned Deno 2.9.0 image.
        // Verified empirically on Deno 2.9.0 (2026-07) — `OTEL_DENO=true`
        // alone activates and exports traces/metrics/logs; `--unstable-otel` is no longer listed by
        // `deno run --help=unstable` and is only a backward-compat no-op. OTEL_DENO accepts only the literal
        // "true"/"false" (not "1"), which is what we emit.
        // See https://docs.deno.com/runtime/fundamentals/open_telemetry/
        builder.WithDenoOtlpExporter()
            .WithRequiredCommandsFromPackageManager("deno")
            // Deno honors NODE_ENV in its Node-compatibility mode (npm: specifier resolution, package.json
            // "exports" conditions) the same way Node/Bun do. Mirror the Bun defaults so npm-compat behaves.
            // See https://docs.deno.com/runtime/reference/env_variables/
            .WithEnvironment("NODE_ENV", builder.ApplicationBuilder.Environment.IsDevelopment() ? "development" : "production")
            .WithCertificateTrustConfiguration((ctx) =>
            {
                if (ctx.Scope is CertificateTrustScope.Append or CertificateTrustScope.Override or CertificateTrustScope.System)
                {
                    // DENO_CERT loads the configured PEM certificate file into Deno's trust store. The optional
                    // DENO_TLS_CA_STORE value below chooses whether that bundle is combined with Deno's Mozilla
                    // store, replaces it, or is combined with the operating system store.
                    // See https://docs.deno.com/runtime/reference/env_variables/#special-environment-variables
                    ctx.EnvironmentVariables["DENO_CERT"] = ctx.CertificateBundlePath;

                    // Deno's built-in OTLP exporter is implemented in Rust and uses the OpenTelemetry certificate
                    // variable rather than DENO_CERT for HTTPS exporter trust.
                    // See https://opentelemetry.io/docs/specs/otel/protocol/exporter/
                    ctx.EnvironmentVariables["OTEL_EXPORTER_OTLP_CERTIFICATE"] = ctx.CertificateBundlePath;

                    if (ctx.Scope == CertificateTrustScope.Override)
                    {
                        ctx.EnvironmentVariables["DENO_TLS_CA_STORE"] = "";
                    }
                    else if (ctx.Scope == CertificateTrustScope.System)
                    {
                        ctx.EnvironmentVariables["DENO_TLS_CA_STORE"] = "system";
                    }
                }

                return Task.CompletedTask;
            });

        return builder;
    }

    private static IResourceBuilder<TResource> WithDenoOtlpExporter<TResource>(this IResourceBuilder<TResource> builder)
        where TResource : IResourceWithEnvironment
    {
        builder.WithOtlpExporterIfEndpointAvailable(OtlpProtocol.HttpProtobuf);

        var exporter = builder.Resource.Annotations.OfType<OtlpExporterAnnotation>().Last();
        builder.Resource.Annotations.Remove(exporter);
        builder.Resource.Annotations.Add(new DenoOtlpExporterAnnotation
        {
            RequiredProtocol = exporter.RequiredProtocol,
        });

        return builder;
    }

    private static void ValidateDenoScriptPath(string scriptPath)
    {
        if (!TryNormalizeDenoContainerRelativePath(scriptPath, out _))
        {
            throw new ArgumentException("The script path must resolve inside the Deno application directory.", nameof(scriptPath));
        }
    }

    private static bool IsWindowsDriveQualifiedPath(string path) =>
        path.Length >= 2 &&
        char.IsAsciiLetter(path[0]) &&
        path[1] == ':';

    /// <summary>
    /// Adds a JavaScript application resource to the distributed application using the specified app directory and
    /// run script.
    /// </summary>
    /// <param name="builder">The distributed application builder to which the JavaScript application resource will be added.</param>
    /// <param name="name">The unique name of the JavaScript application resource. Cannot be null or empty.</param>
    /// <param name="appDirectory">The path to the directory containing the JavaScript application.</param>
    /// <param name="runScriptName">The name of the npm script to run when starting the application. Defaults to "dev". Cannot be null or empty.</param>
    /// <returns>A resource builder for the newly added JavaScript application resource.</returns>
    /// <remarks>
    /// If a Dockerfile does not exist in the application's directory, one will be generated
    /// automatically when publishing. The method configures the resource with Node.js defaults and sets up npm
    /// integration.
    ///
    /// The resource receives the standard OpenTelemetry environment variables, such as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// and <c>OTEL_SERVICE_NAME</c>. They only take effect when the app registers an OpenTelemetry SDK: without one, the
    /// app sends no traces, metrics, or logs to the dashboard. A minimal setup installs the
    /// <c>@opentelemetry/auto-instrumentations-node</c> package in the app and loads its <c>register</c> module when Node
    /// starts, for example through <c>NODE_OPTIONS</c>:
    /// <code lang="csharp">
    /// builder.AddJavaScriptApp("frontend", "../frontend")
    ///        .WithEnvironment("NODE_OPTIONS", "--require @opentelemetry/auto-instrumentations-node/register");
    /// </code>
    /// See <see href="https://opentelemetry.io/docs/zero-code/js/"/> for other registration options.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<JavaScriptAppResource> AddJavaScriptApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string runScriptName = DefaultJavaScriptRunScriptName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(appDirectory);
        ArgumentException.ThrowIfNullOrEmpty(runScriptName);

        appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, appDirectory));
        var resource = new JavaScriptAppResource(name, "npm", appDirectory);

        return builder.CreateDefaultJavaScriptAppBuilder(resource, appDirectory, runScriptName);
    }

    /// <summary>
    /// Configures the JavaScript application to publish as a standalone static website served by YARP.
    /// </summary>
    /// <typeparam name="TResource">The JavaScript resource type.</typeparam>
    /// <param name="builder">The JavaScript resource builder.</param>
    /// <param name="configure">Optional callback to configure <see cref="PublishAsStaticWebsiteOptions"/>.</param>
    /// <returns>The updated resource builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown during generated Dockerfile creation when this method is used with a Deno app added by
    /// <c>AddDenoApp</c>. Use <c>AddJavaScriptApp(...).WithDeno()</c> or provide a custom Dockerfile.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The published container uses a YARP reverse proxy image for static file serving.
    /// To add an API reverse-proxy, use the overload that accepts an <c>apiPath</c> and <c>apiTarget</c>.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Use the polyglot-compatible overload instead.")]
    public static IResourceBuilder<TResource> PublishAsStaticWebsite<TResource>(
        this IResourceBuilder<TResource> builder,
        Action<PublishAsStaticWebsiteOptions>? configure = null)
        where TResource : JavaScriptAppResource
    {
        var options = new PublishAsStaticWebsiteOptions();
        configure?.Invoke(options);
        return PublishAsStaticWebsiteCore(builder, null, null, options);
    }

    /// <summary>
    /// Configures the JavaScript application to publish as a standalone static website served by YARP,
    /// with an API reverse-proxy to the specified resource.
    /// </summary>
    /// <typeparam name="TResource">The JavaScript resource type.</typeparam>
    /// <param name="builder">The JavaScript resource builder.</param>
    /// <param name="apiPath">
    /// A path prefix to reverse-proxy to a backend API. For example, <c>/api</c> proxies all requests
    /// matching <c>/api/{"{**catch-all}"}</c> to the backend resource.
    /// </param>
    /// <param name="apiTarget">
    /// The backend resource to proxy API requests to. YARP uses service discovery to resolve the
    /// appropriate endpoint, preferring HTTPS when available.
    /// </param>
    /// <param name="configure">Optional callback to configure <see cref="PublishAsStaticWebsiteOptions"/>.</param>
    /// <returns>The updated resource builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown during generated Dockerfile creation when this method is used with a Deno app added by
    /// <c>AddDenoApp</c>. Use <c>AddJavaScriptApp(...).WithDeno()</c> or provide a custom Dockerfile.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The published container uses a YARP reverse proxy image for static file serving and API
    /// reverse-proxy. YARP natively supports HTTPS backends and service discovery, so API proxy requests
    /// work correctly across all deployment targets (Docker Compose, Azure App Service, etc.).
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Use the polyglot-compatible overload instead.")]
    public static IResourceBuilder<TResource> PublishAsStaticWebsite<TResource>(
        this IResourceBuilder<TResource> builder,
        string apiPath,
        IResourceBuilder<IResourceWithServiceDiscovery> apiTarget,
        Action<PublishAsStaticWebsiteOptions>? configure = null)
        where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(apiTarget);
        var options = new PublishAsStaticWebsiteOptions();
        configure?.Invoke(options);
        return PublishAsStaticWebsiteCore(builder, apiPath, apiTarget, options);
    }

#pragma warning disable ASPIREEXPORT009 // Polyglot entry point — collision is intentional
    /// <summary>
    /// Publishes the JavaScript application as a standalone static website using YARP.
    /// </summary>
    [AspireExport("publishAsStaticWebsite")]
    internal static IResourceBuilder<TResource> PublishAsStaticWebsitePolyglot<TResource>(
#pragma warning restore ASPIREEXPORT009
        this IResourceBuilder<TResource> builder,
        string? apiPath = null,
        IResourceBuilder<IResourceWithServiceDiscovery>? apiTarget = null,
        string outputPath = "dist",
        bool stripPrefix = false,
        string? targetEndpointName = null)
        where TResource : JavaScriptAppResource
    {
        var options = new PublishAsStaticWebsiteOptions
        {
            OutputPath = outputPath,
            StripPrefix = stripPrefix,
            TargetEndpointName = targetEndpointName
        };
        return PublishAsStaticWebsiteCore(builder, apiPath, apiTarget, options);
    }

    private static IResourceBuilder<TResource> PublishAsStaticWebsiteCore<TResource>(
        IResourceBuilder<TResource> builder,
        string? apiPath,
        IResourceBuilder<IResourceWithServiceDiscovery>? apiTarget,
        PublishAsStaticWebsiteOptions options)
        where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(options.OutputPath);

        if (apiPath is not null && apiTarget is null)
        {
            throw new ArgumentException("apiTarget is required when apiPath is specified.", nameof(apiTarget));
        }

        if (apiTarget is not null && apiPath is null)
        {
            throw new ArgumentException("apiPath is required when apiTarget is specified.", nameof(apiPath));
        }

        if (apiPath is not null && apiTarget is not null)
        {
            if (!apiPath.StartsWith('/'))
            {
                throw new ArgumentException("The apiPath must start with '/'.", nameof(apiPath));
            }

            apiPath = apiPath.TrimEnd('/');

            if (apiPath.Length == 0)
            {
                throw new ArgumentException("The apiPath must not be '/' — it would match all requests and make the static site unreachable.", nameof(apiPath));
            }

            ValidateApiPath(apiPath);
            builder.WithReference(apiTarget);
        }

        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        // YARP listens on port 5000 by default in the base image, so configure an endpoint for that port
        // and set ASPNETCORE_URLS to ensure Kestrel listens on the correct port as well for static file serving and API reverse-proxy to work correctly.
        builder.WithEndpoint("http", e => e.TargetPort = 5000, createIfNotExists: true);

        var annotation = new JavaScriptPublishModeAnnotation(JavaScriptPublishMode.StaticWebsite)
        {
            OutputPath = options.OutputPath,
        };

        builder.WithEnvironment(ctx =>
        {
            ctx.EnvironmentVariables["YARP_ENABLE_STATIC_FILES"] = "true";

            if (apiPath is not null && apiTarget is not null)
            {
                // Resolve the destination address — use a specific endpoint if configured, otherwise service discovery
                var destinationAddress = options.TargetEndpointName is not null
                    ? apiTarget.Resource.GetEndpoint(options.TargetEndpointName)
                    : (object)BuildServiceDiscoveryUrl(apiTarget.Resource);

                ctx.EnvironmentVariables["REVERSEPROXY__ROUTES__api__CLUSTERID"] = "api";
                ctx.EnvironmentVariables["REVERSEPROXY__ROUTES__api__MATCH__PATH"] = $"{apiPath}/{{**catch-all}}";
                ctx.EnvironmentVariables["REVERSEPROXY__CLUSTERS__api__DESTINATIONS__destination1__ADDRESS"] = destinationAddress;

                if (options.StripPrefix)
                {
                    ctx.EnvironmentVariables["REVERSEPROXY__ROUTES__api__TRANSFORMS__0__PATHREMOVEPREFIX"] = apiPath;
                }
            }
        });

        // SourcePath must equal the build-output path the runtime stage copies FROM, because a
        // consuming resource (ContainerFilesDestination) copies the built assets from exactly this
        // path. For a workspace member the output lives under the member's package directory, so
        // use the workspace-aware GetBuildOutputPath (which falls through to the non-workspace
        // "/app/<output>" shape when the resource is not a workspace member). The default-JS-app
        // Dockerfile callback re-resolves this lazily so it stays correct even when PublishAs* ran
        // before the workspace membership was configured.
        builder.WithAnnotation(annotation)
               .ClearContainerFilesSources()
               .WithOtlpExporterIfMissing();
        AddDefaultContainerFilesSource(builder.Resource, GetBuildOutputPath(builder.Resource, options.OutputPath));

        if (builder.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
        {
            dockerfileBuildAnnotation.HasEntrypoint = true;
        }

        return builder;
    }

    /// <summary>
    /// Configures the JavaScript application to publish as a standalone Node.js server that runs a built artifact directly.
    /// </summary>
    /// <typeparam name="TResource">The JavaScript resource type.</typeparam>
    /// <param name="builder">The JavaScript resource builder.</param>
    /// <param name="entryPoint">
    /// The relative path to the Node.js entry point to execute in the published container after the build completes,
    /// such as <c>.output/server/index.mjs</c> or <c>build/index.js</c>.
    /// </param>
    /// <param name="outputPath">
    /// The relative path containing the built runtime files to copy into the published container. Defaults to the application root.
    /// </param>
    /// <returns>The updated resource builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown during generated Dockerfile creation when this method is used with a Deno app added by
    /// <c>AddDenoApp</c>. Use <c>AddJavaScriptApp(...).WithDeno()</c> or provide a custom Dockerfile.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Use this method for frameworks that produce a Node.js server artifact during the build and recommend
    /// running that artifact directly in production rather than invoking a package manager script at runtime.
    /// The application source is still built using the configured package manager and build script; this method
    /// only changes the publish-time runtime container shape.
    /// </para>
    /// <para>
    /// The container files source path is automatically set to <paramref name="outputPath"/> so that only
    /// the built output directory is copied into the runtime container, not the full application source.
    /// </para>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> PublishAsNodeServer<TResource>(this IResourceBuilder<TResource> builder, string entryPoint, string outputPath = ".")
        where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(entryPoint);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);

        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        var annotation = new JavaScriptPublishModeAnnotation(JavaScriptPublishMode.NodeServer)
        {
            EntryPoint = entryPoint,
            OutputPath = outputPath
        };

        // SourcePath must equal the build-output path the runtime stage copies FROM (see
        // PublishAsStaticWebsiteCore). GetBuildOutputPath scopes it under the member package
        // directory for workspace members and falls through to "/app/<output>" otherwise.
        builder.WithAnnotation(annotation)
               .ClearContainerFilesSources()
               .WithOtlpExporterIfMissing()
               .WithEnvironment("HOST", "0.0.0.0")
               .WithEnvironment("HOSTNAME", "0.0.0.0");
        AddDefaultContainerFilesSource(builder.Resource, GetBuildOutputPath(builder.Resource, outputPath));

        if (builder.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
        {
            dockerfileBuildAnnotation.HasEntrypoint = true;
        }

        return builder;
    }

    /// <summary>
    /// Configures the JavaScript application to publish as a server that runs a package manager script at runtime.
    /// </summary>
    /// <typeparam name="TResource">The JavaScript resource type.</typeparam>
    /// <param name="builder">The JavaScript resource builder.</param>
    /// <param name="scriptName">
    /// The name of the script to run in the published container. For Node.js and Bun applications this is a
    /// <c>package.json</c> script; for Deno applications it is a task defined in <c>deno.json</c>.
    /// For example, <c>start</c> invokes the configured package manager's run command for the <c>start</c> script,
    /// such as <c>npm run start</c>, <c>pnpm run start</c>, <c>yarn run start</c>, <c>bun run start</c>, or
    /// <c>deno task start</c>.
    /// </param>
    /// <param name="runScriptArguments">
    /// Optional arguments appended after the script name at runtime,
    /// such as <c>-- --port "$PORT"</c>.
    /// </param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// <para>
    /// Use this method for frameworks where the production server depends on packages resolved at runtime, either
    /// from <c>node_modules</c> or from the Deno dependency cache. The resulting container includes the full
    /// application with its production dependencies already installed.
    /// </para>
    /// <para>
    /// This method is appropriate for frameworks like Nuxt (where <c>useAsyncData</c>/<c>useFetch</c> requires the
    /// full Nitro environment), Remix (where <c>react-router-serve</c> is an npm dependency), and Astro SSR
    /// (where the built entry point imports unbundled <c>@astrojs/*</c> packages).
    /// </para>
    /// <para>
    /// For Deno applications the generated container runs <c>deno task &lt;scriptName&gt;</c> and copies the populated
    /// <c>DENO_DIR</c> cache from the build stage, so whatever the build resolved is already present at runtime.
    /// Unlike the Node.js and Bun package managers there is no separate production install step, because the build
    /// stage runs <c>deno install</c> and <c>DENO_DIR</c> is carried forward as-is rather than being pruned.
    /// </para>
    /// <para>
    /// <c>deno install</c> only resolves the dependencies declared in <c>deno.json</c> or <c>package.json</c>. An
    /// import written as a bare specifier in source, such as <c>import { assert } from "jsr:@std/assert"</c>, is not
    /// declared anywhere the installer can see, so it is fetched on first use and the container needs network access
    /// at startup. The same applies to anything reachable only from inside the build script's own task command, which
    /// Aspire cannot inspect. Add those imports to the <c>imports</c> map in <c>deno.json</c> if the container has to
    /// start without network access.
    /// </para>
    /// <para>
    /// For frameworks that produce a self-contained server artifact that does not require <c>node_modules</c>,
    /// use <see cref="PublishAsNodeServer{TResource}"/> instead for a smaller runtime image.
    /// </para>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> PublishAsPackageScript<TResource>(this IResourceBuilder<TResource> builder, string scriptName = "start", string? runScriptArguments = null)
        where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(scriptName);

        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        var annotation = new JavaScriptPublishModeAnnotation(JavaScriptPublishMode.PackageScript)
        {
            ScriptName = scriptName,
            RunScriptArguments = runScriptArguments
        };

        builder.WithAnnotation(annotation)
               .ClearContainerFilesSources()
               .WithOtlpExporterIfMissing()
               .WithEnvironment("HOST", "0.0.0.0")
               .WithEnvironment("HOSTNAME", "0.0.0.0");

        if (builder.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
        {
            dockerfileBuildAnnotation.HasEntrypoint = true;
        }

        return builder;
    }

    private static bool CopyPackageFilesForInstall(this DockerfileStage builderStage, JavaScriptPackageManagerAnnotation packageManager)
    {
        // deno.json can reference sibling import maps, workspace members, and other files that `deno install`
        // resolves immediately. Copy the complete build context before install because the manifest files alone
        // are not a self-contained dependency description.
        if (packageManager.ExecutableName == "deno")
        {
            builderStage.Copy(".", ".");
            return true;
        }

        if (packageManager.PackageFilesPatterns.Count > 0)
        {
            foreach (var packageFilePattern in packageManager.PackageFilesPatterns)
            {
                builderStage.Copy(packageFilePattern.Source, packageFilePattern.Destination);
            }

            return false;
        }

        builderStage.Copy(".", ".");
        return true;
    }

    private static IResourceBuilder<TResource> WithOtlpExporterIfMissing<TResource>(this IResourceBuilder<TResource> builder)
        where TResource : JavaScriptAppResource
    {
        if (!builder.Resource.Annotations.OfType<OtlpExporterAnnotation>().Any())
        {
            builder.WithOtlpExporter();
        }

        return builder;
    }

    private static void AddInstallCommand(this DockerfileStage builderStage, IResource resource, JavaScriptPackageManagerAnnotation packageManager, JavaScriptInstallCommandAnnotation installCommand)
    {
        // Use BuildKit cache mount for package manager cache if available
        var installCmd = JoinDockerShellCommand([packageManager.ExecutableName, .. installCommand.Args]);
        builderStage.RunPackageManagerCommand(resource, installCmd, packageManager.CacheMount);
    }

    // A private registry is reached through build secrets added to the generated container, for example
    // PublishAsDockerFile(c => c.WithBuildSecret("npmrc", parameter)): BuildKit never sees the host's ~/.npmrc
    // or environment, and a secret mount keeps the value out of every layer
    // (https://docs.docker.com/build/building/secrets/). The project .npmrc stays ordinary source so its
    // settings also apply when the runtime image starts the app.
    //
    // The 'npmrc' secret is mounted as the user-level config, as npm documents for Docker builds
    // (https://docs.npmjs.com/docker-and-private-modules); recent pnpm ignores environment variables in
    // project-level credentials but reads this file. /root assumes the default root build user.
    private const string NpmrcBuildSecretId = "npmrc";

    // Only the id/target options are used, the form documented for both BuildKit and Buildah (Podman):
    // https://docs.docker.com/reference/dockerfile/#run---mounttypesecret and
    // https://github.com/containers/buildah/blob/main/docs/buildah-build.1.md.
    private const string NpmrcBuildSecretMount = $"--mount=type=secret,id={NpmrcBuildSecretId},target=/root/.npmrc";

    /// <summary>
    /// Adds a <c>RUN</c> step that invokes the package manager, with the BuildKit cache mount (when the package
    /// manager has one) and the resource's build secrets: <c>npmrc</c> at <c>/root/.npmrc</c>, every other one
    /// exported under its id when that is a valid variable name, so <c>${NPM_TOKEN}</c> in an <c>.npmrc</c> resolves:
    /// <code>
    /// RUN --mount=type=secret,id=NPM_TOKEN export NPM_TOKEN="$(cat /run/secrets/NPM_TOKEN)" &amp;&amp; npm ci
    /// </code>
    /// </summary>
    private static DockerfileStage RunPackageManagerCommand(this DockerfileStage stage, IResource resource, string command, string? cacheMount = null)
    {
        var mounts = new List<string>();
        var exports = new List<string>();
        if (resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
        {
            foreach (var secretId in dockerfileBuildAnnotation.BuildSecrets.Keys)
            {
                if (string.Equals(secretId, NpmrcBuildSecretId, StringComparison.Ordinal))
                {
                    mounts.Add(NpmrcBuildSecretMount);
                    continue;
                }

                mounts.Add($"--mount=type=secret,id={secretId}");
                if (IsShellVariableName(secretId))
                {
                    exports.Add($"export {secretId}=\"$(cat /run/secrets/{secretId})\" && ");
                }
            }
        }

        if (!string.IsNullOrEmpty(cacheMount))
        {
            mounts.Add($"--mount=type=cache,target={cacheMount}");
        }

        var runCommand = string.Concat(exports) + command;
        return stage.Run(mounts.Count == 0 ? runCommand : $"{string.Join(' ', mounts)} {runCommand}");
    }

    private static bool IsShellVariableName(string name) =>
        name.Length > 0 &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>
    /// Builds the <c>RUN</c> command that executes a package script during the Docker build, for example
    /// <c>npm run build</c> or <c>deno task build</c>.
    /// </summary>
    /// <remarks>
    /// The script name and its arguments are caller-supplied and are each a single logical token, so they are
    /// shell-quoted. A script named <c>build prod</c> would otherwise emit <c>RUN npm run build prod</c>, which
    /// runs the <c>build</c> script with an extra argument instead of the script the caller named.
    /// </remarks>
    private static string BuildPackageScriptCommand(
        JavaScriptPackageManagerAnnotation packageManager,
        JavaScriptBuildScriptAnnotation buildCommand,
        IResource? resource = null)
    {
        List<string> commandArgs;
        if (resource is not null && resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsBuildCtx))
        {
            // The workspace resource owns the entire build argv. This is what carries
            // pnpm's topological "<name>..." filter so a member's workspace dependencies
            // are built first — the single most important publish-mode correctness fix.
            commandArgs = [.. wsBuildCtx.Workspace.GetRunScriptCommand(wsBuildCtx.WorkspaceProjectName, buildCommand.ScriptName, buildCommand.Args)];
        }
        else
        {
            commandArgs = [packageManager.ExecutableName];

            if (!string.IsNullOrEmpty(packageManager.ScriptCommand))
            {
                commandArgs.Add(packageManager.ScriptCommand);
            }
            commandArgs.Add(buildCommand.ScriptName);
            commandArgs.AddRange(buildCommand.Args);
        }

        return JoinDockerShellCommand(commandArgs);
    }

    /// <summary>
    /// Builds the production dependency install command, appending the package manager's production-only flag.
    /// </summary>
    /// <remarks>
    /// <see cref="JavaScriptInstallCommandAnnotation.ProductionInstallArgs"/> is deliberately not quoted. Unlike the
    /// entries in <see cref="JavaScriptInstallCommandAnnotation.Args"/>, which are individual tokens, it is documented
    /// as a pre-formatted flag fragment (for example <c>--omit=dev</c>), so quoting it would break a caller who
    /// supplies more than one flag.
    /// </remarks>
    private static string BuildProductionInstallCommand(JavaScriptPackageManagerAnnotation packageManager, JavaScriptInstallCommandAnnotation installCommand)
        => $"{JoinDockerShellCommand([packageManager.ExecutableName, .. installCommand.Args])} {installCommand.ProductionInstallArgs}";

    /// <summary>
    /// Builds the Dockerfile <c>RUN</c> command that builds a workspace application's workspace dependencies
    /// before the application itself, or returns <see langword="null"/> when there is nothing to build.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Declared dependencies (<see cref="JavaScriptBuildDependencyAnnotation"/>) take precedence: each one is run
    /// through <see cref="JavaScriptWorkspaceResource.GetRunScriptCommand"/> in declaration order. Otherwise the
    /// workspace's automatic step is used (<see cref="JavaScriptWorkspaceResource.GetBuildDependenciesCommand"/>,
    /// e.g. pnpm's <c>--filter &lt;name&gt;^...</c>), which only applies when the application itself has a build
    /// script, since its purpose is to prepare that build.
    /// </para>
    /// <para>
    /// Declared dependencies are joined with <c>&amp;&amp;</c> into ONE <c>RUN</c> step. Separate steps would not
    /// buy layer caching: they all run after <c>COPY . .</c>, so any source change invalidates every one of them.
    /// <c>&amp;&amp;</c> keeps the fail-fast behavior. None of these commands receive the application's build args.
    /// </para>
    /// </remarks>
    private static string? GetWorkspaceDependencyBuildCommand(IResource resource, JavaScriptBuildScriptAnnotation? buildCommand)
    {
        if (!resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx))
        {
            return null;
        }

        if (resource.TryGetAnnotationsOfType<JavaScriptBuildDependencyAnnotation>(out var declaredDependencies))
        {
            return string.Join(" && ", declaredDependencies.Select(dependency =>
                JoinDockerShellCommand(wsCtx.Workspace.GetDeclaredDependencyBuildCommand(dependency.WorkspaceProjectName, dependency.ResolveScriptName(resource)))));
        }

        if (buildCommand is not null &&
            wsCtx.Workspace.GetBuildDependenciesCommand(wsCtx.WorkspaceProjectName, buildCommand.ScriptName) is { } automaticCommand)
        {
            return JoinDockerShellCommand(automaticCommand);
        }

        return null;
    }

    /// <summary>
    /// Resolves the run-mode argv for a workspace member, or <see langword="null"/> when the resource is not a
    /// workspace member with a run script.
    /// </summary>
    /// <remarks>
    /// <see cref="JavaScriptWorkspaceResource.GetRunScriptCommand"/> returns the COMPLETE argv, executable included
    /// (e.g. <c>["pnpm", "--filter", "web", "run", "dev"]</c>). In run mode DCP takes the executable and the args
    /// separately, so callers must use <c>argv[0]</c> as the resource command and only <c>argv[1..]</c> as args.
    /// Emitting the whole argv as args alongside a package-manager command launched <c>pnpm pnpm --filter ...</c>.
    /// Taking the executable from the argv (rather than the package-manager annotation) also lets a workspace
    /// override (e.g. an nx/turbo integration) launch a different executable.
    /// </remarks>
    private static IReadOnlyList<string>? GetWorkspaceRunCommand(IResource resource)
    {
        if (resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx) &&
            resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runCommand))
        {
            var argv = wsCtx.Workspace.GetRunScriptCommand(wsCtx.WorkspaceProjectName, runCommand.ScriptName, runCommand.Args);
            if (argv.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Workspace '{wsCtx.Workspace.Name}' returned an empty run command for member '{wsCtx.WorkspaceProjectName}'.");
            }

            return argv;
        }

        return null;
    }

    /// <summary>
    /// Resolves the run-mode executable: the first element of the workspace run argv for workspace members,
    /// otherwise the package-manager executable. See <see cref="GetWorkspaceRunCommand"/>.
    /// </summary>
    private static string GetRunExecutable(IResource resource, JavaScriptPackageManagerAnnotation packageManager)
        => GetWorkspaceRunCommand(resource) is { } argv ? argv[0] : packageManager.ExecutableName;

    /// <summary>
    /// Joins arguments into a single command string for Dockerfile <c>RUN</c>, quoting each argument so that
    /// values containing spaces or shell metacharacters survive as one token.
    /// </summary>
    private static string JoinDockerShellCommand(IEnumerable<string> args)
        => string.Join(' ', args.Select(QuoteDockerShellArgument));

    /// <summary>
    /// Quotes a single argument for a Dockerfile <c>RUN</c> instruction, which is executed through <c>/bin/sh -c</c>.
    /// </summary>
    /// <remarks>
    /// Uses a fail-closed allowlist: anything outside the set of characters that are unambiguously inert to the shell
    /// is quoted. A denylist would silently pass through any metacharacter nobody enumerated.
    /// </remarks>
    private static string QuoteDockerShellArgument(string value)
    {
        if (value.Length == 0)
        {
            return "''";
        }

        if (value.All(IsUnquotedDockerShellArgumentCharacter))
        {
            return value;
        }

        // Single-quote the argument and use the standard POSIX shell escape sequence for embedded quotes:
        //   import map's.json -> 'import map'"'"'s.json'
        return $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";
    }

    private static bool IsUnquotedDockerShellArgumentCharacter(char c) =>
        c is >= 'a' and <= 'z'
            or >= 'A' and <= 'Z'
            or >= '0' and <= '9'
            or '-'
            or '_'
            or '.'
            or '/'
            or ':'
            or '=';

    private static string GetPackageScriptRuntimeImage(
        string appDirectory,
        IServiceProvider services,
        DockerfileBaseImageAnnotation? baseImageAnnotation,
        JavaScriptPackageManagerAnnotation packageManager,
        string buildImage,
        string? workspaceRoot = null)
    {
        if (!string.IsNullOrEmpty(baseImageAnnotation?.RuntimeImage))
        {
            return baseImageAnnotation.RuntimeImage;
        }

        return packageManager.ResolvePackageScriptRuntimeImage?.Invoke(buildImage)
            ?? GetDefaultBaseImage(appDirectory, "alpine", services, workspaceRoot);
    }

    private static IResourceBuilder<TResource> CreateDefaultJavaScriptAppBuilder<TResource>(
        this IDistributedApplicationBuilder builder,
        TResource resource,
        string appDirectory,
        string runScriptName,
        Action<CommandLineArgsCallbackContext>? argsCallback = null) where TResource : JavaScriptAppResource
    {
        var resourceBuilder = builder.AddResource(resource)
            .WithNodeDefaults()
            .WithArgs(c =>
            {
                if (c.Resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runCommand))
                {
                    if (c.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsCtx))
                    {
                        // The workspace resource owns the entire argv. argv[0] is the executable and is set as the
                        // resource command in OnBeforeStart; only argv[1..] are args (see GetWorkspaceRunCommand).
                        foreach (var arg in wsCtx.Workspace.GetRunScriptCommand(wsCtx.WorkspaceProjectName, runCommand.ScriptName, runCommand.Args).Skip(1))
                        {
                            c.Args.Add(arg);
                        }
                    }
                    else
                    {
                        if (c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager) &&
                            !string.IsNullOrEmpty(packageManager.ScriptCommand))
                        {
                            c.Args.Add(packageManager.ScriptCommand);
                        }

                        c.Args.Add(runCommand.ScriptName);

                        foreach (var arg in runCommand.Args)
                        {
                            c.Args.Add(arg);
                        }
                    }
                }

                argsCallback?.Invoke(c);
            })
            .WithIconName("CodeJsRectangle")
            .PublishAsDockerFile(c =>
            {
                // Use workspace root as Docker context if this is a workspace app
                var dockerContextDir = resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsDockerCtx)
                    ? wsDockerCtx.Workspace.WorkingDirectory
                    : appDirectory;

                // Only generate a Dockerfile if one doesn't already exist in the context directory
                if (File.Exists(Path.Combine(dockerContextDir, "Dockerfile")))
                {
                    return;
                }

                c.WithDockerfileBuilder(dockerContextDir, dockerfileContext =>
                {
                    // Fail early (and aggregate all problems) before generating an invalid Dockerfile.
                    ValidateWorkspaceConfiguration(resource, dockerfileContext.Services, isPublishMode: true);

                    dockerfileContext.Resource.TryGetLastAnnotation<JavaScriptPublishModeAnnotation>(out var publishMode);

                    // Re-resolve the container-files source path here, at generation time, so it
                    // equals the build-output path the runtime stage copies FROM below (via
                    // GetBuildOutputPath). Resolving lazily makes it order-independent: the path is
                    // member-scoped for a workspace member regardless of whether PublishAs* ran
                    // before or after the workspace membership (JavaScriptWorkspaceAppPathAnnotation)
                    // was configured.
                    ResolveWorkspaceAwareContainerFilesSource(dockerfileContext.Resource, publishMode?.OutputPath ?? "dist");

                    // For a workspace member, prefer a root-level Node pin (.nvmrc / .tool-versions); the
                    // workspace root is the same annotation used to pick the Docker context above.
                    var workspaceRoot = wsDockerCtx?.Workspace.WorkingDirectory;

                    if (c.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                    {
                        // Get custom base image from annotation, if present. A caller can configure only a runtime
                        // image, which leaves BuildImage null, so fall back to the package manager's own image
                        // before the Node.js default - bun and deno are absent from the Node.js images.
                        dockerfileContext.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out var baseImageAnnotation);
                        var baseImage = baseImageAnnotation?.BuildImage
                            ?? packageManager.DefaultBuildImage
                            ?? GetDefaultBaseImage(appDirectory, "slim", dockerfileContext.Services, workspaceRoot);

                        var dockerBuilder = publishMode is not null
                            ? dockerfileContext.Builder.From(baseImage, "build").WorkDir("/app")
                            : dockerfileContext.Builder.From(baseImage).WorkDir("/app");

                        // Initialize the Docker build stage with package manager-specific setup commands
                        // for the default JavaScript app builder (used by Vite and other build-less apps).
                        packageManager.InitializeDockerBuildStage?.Invoke(dockerBuilder);

                        var copiedAllSource = dockerBuilder.CopyPackageFilesForInstall(packageManager);

                        if (c.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                        {
                            dockerBuilder.AddInstallCommand(c.Resource, packageManager, installCommand);
                        }

                        if (!copiedAllSource)
                        {
                            // Copy application source code after dependencies are installed
                            dockerBuilder.Copy(".", ".");
                        }

                        // Run post-copy finalization (e.g. regenerate Yarn PnP resolution files)
                        packageManager.FinalizeDockerBuildStage?.Invoke(dockerBuilder, c.Resource);

                        c.Resource.TryGetLastAnnotation<JavaScriptBuildScriptAnnotation>(out var buildCommand);

                        if (GetWorkspaceDependencyBuildCommand(c.Resource, buildCommand) is { } depBuildCommand)
                        {
                            dockerBuilder.RunPackageManagerCommand(c.Resource, depBuildCommand);
                        }

                        if (buildCommand is not null)
                        {
                            dockerBuilder.RunPackageManagerCommand(c.Resource, BuildPackageScriptCommand(packageManager, buildCommand, c.Resource));
                        }

                        switch (publishMode?.Mode)
                        {
                            case JavaScriptPublishMode.StaticWebsite:
                                {
                                    var runtimeImage = baseImageAnnotation?.RuntimeImage ?? DefaultYarpImage;
                                    var distPath = GetBuildOutputPath(c.Resource, publishMode.OutputPath);
                                    dockerfileContext.Builder
                                        .From(runtimeImage, "runtime")
                                        .WorkDir("/app")
                                        .CopyFrom("build", distPath, "/app/wwwroot")
                                        .Entrypoint(["dotnet", "/app/yarp.dll"]);
                                    break;
                                }
                            case JavaScriptPublishMode.NodeServer:
                                {
                                    var runtimeImage = baseImageAnnotation?.RuntimeImage ?? GetDefaultBaseImage(appDirectory, "alpine", dockerfileContext.Services, workspaceRoot);
                                    var outputPath = GetBuildOutputPath(c.Resource, publishMode.OutputPath);

                                    dockerfileContext.Builder
                                        .From(runtimeImage, "runtime")
                                        .WorkDir("/app")
                                        .CopyFrom("build", outputPath, outputPath)
                                        .Env("NODE_ENV", "production")
                                        .User("node")
                                        .Entrypoint(["node", GetPublishedEntryPoint(c.Resource, publishMode.EntryPoint!)]);
                                    break;
                                }
                            case JavaScriptPublishMode.PackageScript:
                                {
                                    var runtimeImage = GetPackageScriptRuntimeImage(appDirectory, dockerfileContext.Services, baseImageAnnotation, packageManager, baseImage, workspaceRoot);

                                    // A workspace member on a package manager with a self-contained deploy (pnpm)
                                    // produces a pruned single-package directory instead of overlaying the whole
                                    // workspace plus a prod-deps node_modules. The member and its workspace deps were
                                    // already built above; deploy copies files (it does not build). The runtime then
                                    // copies just that directory, so the entrypoint runs unfiltered from the package root.
                                    if (c.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsDeployCtx) &&
                                        wsDeployCtx.Workspace.GetDeployCommand(wsDeployCtx.WorkspaceProjectName, PackageScriptDeployPath) is { } deployArgs)
                                    {
                                        dockerBuilder.RunPackageManagerCommand(c.Resource, string.Join(' ', deployArgs));

                                        var deployRunCommand = string.IsNullOrWhiteSpace(publishMode.RunScriptArguments)
                                            ? $"{packageManager.ExecutableName} {packageManager.ScriptCommand ?? "run"} {publishMode.ScriptName}"
                                            : $"{packageManager.ExecutableName} {packageManager.ScriptCommand ?? "run"} {publishMode.ScriptName} {publishMode.RunScriptArguments}";

                                        var deployRuntimeStage = dockerfileContext.Builder
                                            .From(runtimeImage, "runtime")
                                            .WorkDir("/app")
                                            .CopyFrom("build", PackageScriptDeployPath, "/app");

                                        packageManager.InitializeDockerRuntimeStage?.Invoke(deployRuntimeStage);

                                        deployRuntimeStage
                                            .Env("NODE_ENV", "production")
                                            .Entrypoint(["sh", "-c", $"exec {deployRunCommand}"]);
                                        break;
                                    }

                                    // Runtime stage: copy build output then overlay prod deps. For a workspace
                                    // member the runtime copies the whole workspace and WORKDIRs at the root, so
                                    // the entrypoint must be workspace-scoped (e.g. "pnpm --filter <member> run start")
                                    // to find the member's script instead of looking for it in the root package.json.
                                    // ScriptName is non-null in PackageScript mode (PublishAsPackageScript validates it).
                                    var baseRunCommand = c.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var wsRunCtx)
                                        ? string.Join(' ', wsRunCtx.Workspace.GetRunScriptCommand(wsRunCtx.WorkspaceProjectName, publishMode.ScriptName!, []))
                                        : $"{packageManager.ExecutableName} {packageManager.ScriptCommand ?? "run"} {publishMode.ScriptName}";

                                    var runCommand = string.IsNullOrWhiteSpace(publishMode.RunScriptArguments)
                                        ? baseRunCommand
                                        : $"{baseRunCommand} {publishMode.RunScriptArguments}";

                                    if (packageManager.ExecutableName == "deno")
                                    {
                                        var usesDefaultDenoRuntimeImage = string.Equals(runtimeImage, DefaultDenoImage, StringComparison.Ordinal);
                                        var denoRuntimeStage = dockerfileContext.Builder
                                            .From(runtimeImage, "runtime")
                                            .WorkDir("/app");

                                        if (usesDefaultDenoRuntimeImage)
                                        {
                                            denoRuntimeStage.CopyFrom("build", "/app", "/app", DenoDefaultUserAndGroup);
                                        }
                                        else
                                        {
                                            denoRuntimeStage.CopyFrom("build", "/app", "/app");
                                        }

                                        // Carry the populated dependency store across stages so the container does not
                                        // re-download dependencies on first run.
                                        denoRuntimeStage.Env("DENO_DIR", DenoCacheDirectory);
                                        if (usesDefaultDenoRuntimeImage)
                                        {
                                            denoRuntimeStage.CopyFrom("build", DenoCacheDirectory, DenoCacheDirectory, DenoDefaultUserAndGroup);
                                        }
                                        else
                                        {
                                            denoRuntimeStage.CopyFrom("build", DenoCacheDirectory, DenoCacheDirectory);
                                        }

                                        packageManager.InitializeDockerRuntimeStage?.Invoke(denoRuntimeStage);

                                        denoRuntimeStage
                                            .Env("NODE_ENV", "production");

                                        if (usesDefaultDenoRuntimeImage)
                                        {
                                            denoRuntimeStage.User(DenoDefaultUser);
                                        }

                                        // Exec form (no `sh -c`) so the container also works with shell-less Deno
                                        // runtime images such as denoland/deno:*-distroless.
                                        denoRuntimeStage.Entrypoint(BuildDenoPackageScriptEntrypoint(
                                            packageManager.ExecutableName,
                                            packageManager.ScriptCommand ?? "run",
                                            publishMode.ScriptName!,
                                            publishMode.RunScriptArguments));
                                        break;
                                    }

                                    // Production dependencies stage for optimized image
                                    var prodDepsStage = dockerfileContext.Builder
                                        .From(baseImage, "prod-deps")
                                        .WorkDir("/app");

                                    packageManager.InitializeDockerBuildStage?.Invoke(prodDepsStage);

                                    if (packageManager.PackageFilesPatterns.Count > 0)
                                    {
                                        foreach (var packageFilePattern in packageManager.PackageFilesPatterns)
                                        {
                                            prodDepsStage.Copy(packageFilePattern.Source, packageFilePattern.Destination);
                                        }
                                    }
                                    else
                                    {
                                        prodDepsStage.Copy("package*.json", "./");
                                    }

                                    // Install production-only dependencies using the same base install
                                    // command as the build stage (e.g. 'ci' for npm, 'install --frozen-lockfile'
                                    // for pnpm) plus the production-only flag (e.g. '--omit=dev').
                                    var installAnnotation = c.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCmd) ? installCmd : null;
                                    if (string.IsNullOrEmpty(installAnnotation?.ProductionInstallArgs))
                                    {
                                        throw new InvalidOperationException($"Package manager '{packageManager.ExecutableName}' does not have ProductionInstallArgs configured, which is required for PublishAsPackageScript.");
                                    }

                                    prodDepsStage.RunPackageManagerCommand(c.Resource, BuildProductionInstallCommand(packageManager, installAnnotation), packageManager.CacheMount);

                                    // Runtime stage: copy build output then overlay prod deps
                                    var runtimeStage = dockerfileContext.Builder
                                        .From(runtimeImage, "runtime")
                                        .WorkDir("/app")
                                        .CopyFrom("build", "/app", "/app")
                                        .CopyFrom("prod-deps", "/app/node_modules", "./node_modules");

                                    packageManager.InitializeDockerRuntimeStage?.Invoke(runtimeStage);

                                    runtimeStage
                                        .Env("NODE_ENV", "production")
                                        .Entrypoint(["sh", "-c", $"exec {runCommand}"]);
                                    break;
                                }
                            case JavaScriptPublishMode.NextStandalone:
                                {
                                    var runtimeImage = baseImageAnnotation?.RuntimeImage ?? GetDefaultBaseImage(appDirectory, "alpine", dockerfileContext.Services, workspaceRoot);

                                    if (GetNestedWorkspacePackagePath(c.Resource) is { } memberPath)
                                    {
                                        AddNestedWorkspaceNextStandaloneRuntimeStage(dockerfileContext.Builder, runtimeImage, memberPath);
                                        break;
                                    }

                                    // Match the ownership pattern from the official Next.js sample:
                                    // https://github.com/vercel/next.js/blob/canary/examples/with-docker/Dockerfile
                                    dockerfileContext.Builder
                                        .From(runtimeImage, "runtime")
                                        .WorkDir("/app")
                                        .Env("NODE_ENV", "production")
                                        .CopyFrom("build", "/app/public", "./public", "node:node")
                                        .Run("mkdir .next")
                                        .Run("chown node:node .next")
                                        .CopyFrom("build", "/app/.next/standalone", "./", "node:node")
                                        .CopyFrom("build", "/app/.next/static", "./.next/static", "node:node")
                                        .User("node")
                                        .Entrypoint(["node", "server.js"]);
                                    break;
                                }
                        }
                    }
                });

                // JavaScript apps default to build-only publishing unless a standalone runtime is enabled.
                if (resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerFileAnnotation))
                {
                    dockerFileAnnotation.HasEntrypoint =
                        resource.TryGetLastAnnotation<JavaScriptPublishModeAnnotation>(out _);
                }
                else
                {
                    throw new InvalidOperationException("DockerfileBuildAnnotation should exist after calling PublishAsDockerFile.");
                }
            })
            .WithBuildScript("build")
            .WithRunScript(runScriptName);

        // Default build-only container-files source. The Dockerfile callback re-resolves this
        // lazily (see ResolveWorkspaceAwareContainerFilesSource) so it stays member-scoped for
        // workspace members; GetBuildOutputPath falls through to "/app/dist" for non-members.
        AddDefaultContainerFilesSource(resource, GetBuildOutputPath(resource, "dist"));

        // Only default to npm if the app is not part of a workspace (workspace apps inherit their PM)
        if (!resource.Annotations.OfType<JavaScriptWorkspaceContextAnnotation>().Any())
        {
            resourceBuilder.WithNpm();
        }

        if (builder.ExecutionContext.IsPublishMode &&
            builder.TryCreateResourceBuilder<ContainerResource>(resource.Name, out var containerBuilder))
        {
            Task WriteValidatedContainerAsync(ManifestPublishingContext context)
            {
                ValidateExistingDockerfileRunScript(resource, containerBuilder.Resource);
                return context.WriteContainerAsync(containerBuilder.Resource);
            }

            resourceBuilder.WithManifestPublishingCallback(WriteValidatedContainerAsync);
            containerBuilder.WithManifestPublishingCallback(WriteValidatedContainerAsync);
            containerBuilder.AddPublishValidation(
                $"validate-javascript-dockerfile-run-script-{resource.Name}",
                $"Validates that JavaScript app '{resource.Name}' does not publish an ignored run script with an existing Dockerfile.",
                [WellKnownPipelineSteps.Build, WellKnownPipelineSteps.Publish],
                _ => ValidateExistingDockerfileRunScript(resource, containerBuilder.Resource));
        }

        resourceBuilder.WithVSCodeDebugging();

        // ensure the package manager command is set before starting the resource
        if (builder.ExecutionContext.IsRunMode)
        {
            builder.OnBeforeStart((_, _) =>
            {
                if (resourceBuilder.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
                {
                    resourceBuilder.WithCommand(GetRunExecutable(resourceBuilder.Resource, packageManager));
                }

                return Task.CompletedTask;
            });
        }

        return resourceBuilder;
    }

    private static void ValidateExistingDockerfileRunScript(JavaScriptAppResource resource, ContainerResource containerResource)
    {
        if (containerResource.Entrypoint is not null ||
            !containerResource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation) ||
            dockerfileBuildAnnotation.DockerfileFactory is not null ||
            !containerResource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out var runScript))
        {
            return;
        }

        // The user's effective run-script intent is captured by the last annotation: AddJavaScriptApp
        // always adds one with the supplied runScriptName, and any subsequent WithRunScript call
        // appends another. Comparing the last annotation against the default avoids false positives
        // when the user re-states the default explicitly (e.g. .WithRunScript("dev")).
        var hasExplicitRunScript =
            !string.Equals(runScript.ScriptName, DefaultJavaScriptRunScriptName, StringComparison.Ordinal) ||
            runScript.Args is { Length: > 0 };

        if (!hasExplicitRunScript)
        {
            return;
        }

        // Include the args in the message when they are the trigger, so the user can see why
        // a default-named script (e.g. "dev") still produced a conflict.
        var argsClause = runScript.Args is { Length: > 0 }
            ? $" with args [{string.Join(", ", runScript.Args)}]"
            : string.Empty;

        // Existing Dockerfiles are user-authored, so Aspire cannot safely assume that replacing
        // their entrypoint with a package-manager script will work for the image shape.
        // If the user provides an explicit container entrypoint above, honor it; otherwise fail
        // instead of silently publishing an image that ignores the requested run script.
        throw new DistributedApplicationException(
            $"JavaScript app resource '{resource.Name}' is configured to run script '{runScript.ScriptName}'{argsClause}, but publish is using the existing Dockerfile '{dockerfileBuildAnnotation.DockerfilePath}'. " +
            "An existing Dockerfile entrypoint cannot be changed automatically from runScriptName or WithRunScript. " +
            "Remove or rename the Dockerfile so Aspire can generate one, or call PublishAsDockerFile(...) and set the container entrypoint explicitly.");
    }

    /// <summary>
    /// Adds a Vite app to the distributed application builder.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to add the resource to.</param>
    /// <param name="name">The name of the Vite app.</param>
    /// <param name="appDirectory">The path to the directory containing the Vite app.</param>
    /// <param name="runScriptName">The name of the script that runs the Vite app. Defaults to "dev".</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The resource receives the standard OpenTelemetry environment variables, such as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// and <c>OTEL_SERVICE_NAME</c>. They only take effect when the app registers an OpenTelemetry SDK: without one, the
    /// app sends no traces, metrics, or logs to the dashboard. A minimal setup installs the
    /// <c>@opentelemetry/auto-instrumentations-node</c> package in the app and loads its <c>register</c> module when Node
    /// starts, for example through <c>NODE_OPTIONS</c>:
    /// <code lang="csharp">
    /// builder.AddViteApp("frontend", "./frontend")
    ///        .WithEnvironment("NODE_OPTIONS", "--require @opentelemetry/auto-instrumentations-node/register");
    /// </code>
    /// See <see href="https://opentelemetry.io/docs/zero-code/js/"/> for other registration options.
    /// </para>
    /// <example>
    /// The following example creates a Vite app using npm as the package manager.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddViteApp("frontend", "./frontend");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<ViteAppResource> AddViteApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string runScriptName = "dev")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(appDirectory);

        appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, appDirectory));
        var resource = new ViteAppResource(name, "npm", appDirectory);

        return builder.CreateViteAppBuilder(resource, appDirectory, runScriptName);
    }

    /// <summary>
    /// Adds the package manager's script-argument separator (e.g. npm's <c>--</c>) before framework
    /// arguments such as <c>--port</c>, unless the run-script arguments already contain it.
    /// </summary>
    /// <remarks>
    /// A workspace member's run command already places the separator before the user's script args
    /// (<c>npm run dev --workspace=web -- --host</c>, see <c>WorkspaceCommandFactories.Npm</c>), and a
    /// non-workspace app can pass it explicitly through <c>WithRunScript</c>. Adding a second one would
    /// be forwarded verbatim to the framework CLI (<c>vite --host -- --port 5173</c>); Vite and Next stop
    /// parsing options at <c>--</c>, so the allocated port would be silently ignored.
    /// </remarks>
    private static void AddCommandSeparatorIfMissing(CommandLineArgsCallbackContext context)
    {
        if (context.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager) &&
            packageManager.CommandSeparator is string separator &&
            !context.Args.Any(arg => arg is string s && string.Equals(s, separator, StringComparison.Ordinal)))
        {
            context.Args.Add(separator);
        }
    }

    private static IResourceBuilder<ViteAppResource> CreateViteAppBuilder(
        this IDistributedApplicationBuilder builder,
        ViteAppResource resource,
        string appDirectory,
        string runScriptName)
    {
        var appHostId = builder.Configuration["AppHost:Sha256"]![..10].ToLowerInvariant();
        var resourceBuilder = builder.CreateDefaultJavaScriptAppBuilder(
            resource,
            appDirectory,
            runScriptName,
            argsCallback: c =>
            {
                // pnpm does not strip the -- separator and passes it to the script, causing Vite to ignore subsequent arguments.
                // npm and yarn both strip the -- separator before passing arguments to the script.
                // Only add the separator for when necessary.
                AddCommandSeparatorIfMissing(c);

                var targetEndpoint = resource.GetEndpoint("https");
                if (!targetEndpoint.Exists)
                {
                    targetEndpoint = resource.GetEndpoint("http");
                }

                c.Args.Add("--port");
                c.Args.Add(targetEndpoint.Property(EndpointProperty.TargetPort));

                if (!string.IsNullOrEmpty(resource.ViteConfigPath))
                {
                    c.Args.Add("--config");
                    c.Args.Add(resource.ViteConfigPath);
                }
            })
            .WithHttpEndpoint(env: "PORT")
            // Making TLS opt-in for Vite for now
            .WithoutHttpsCertificate()
            .WithHttpsCertificateConfiguration(async ctx =>
            {
                string? configTarget = resource.ViteConfigPath;

                // First we need to determine if there's an existing --config argument specified
                var cfgIndex = ctx.Arguments.IndexOf("--config");
                if (cfgIndex >= 0 && cfgIndex + 1 < ctx.Arguments.Count)
                {
                    configTarget = ctx.Arguments[cfgIndex + 1] switch
                    {
                        string s when !string.IsNullOrEmpty(s) && !s.StartsWith("--", StringComparison.Ordinal) => s,
                        ReferenceExpression re => await re.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false),
                        _ => null,
                    };

                    if (string.IsNullOrEmpty(configTarget))
                    {
                        // Couldn't determine the config target, so don't modify anything
                        return;
                    }

                    // Remove the original --config argument and its value
                    ctx.Arguments.RemoveAt(cfgIndex);
                    ctx.Arguments.RemoveAt(cfgIndex);
                }
                else if (cfgIndex >= 0)
                {
                    // --config argument is present but is missing a value
                    return;
                }

                if (string.IsNullOrEmpty(configTarget))
                {
                    // The user didn't specify a specific vite config file, so we need to look for one of the default config files
                    foreach (var configFile in s_defaultConfigFiles)
                    {
                        var candidatePath = Path.GetFullPath(Path.Join(appDirectory, configFile));
                        if (File.Exists(candidatePath))
                        {
                            configTarget = candidatePath;
                            break;
                        }
                    }
                }

                if (configTarget is not null)
                {
                    try
                    {
                        // Determine the absolute path to the original config file
                        var absoluteConfigPath = Path.GetFullPath(configTarget, appDirectory);

                        // Find the nearest node_modules directory by walking up from the app directory.
                        // This handles package managers that hoist dependencies (e.g. yarn workspaces)
                        // where node_modules lives at the repo root rather than in the app directory.
                        // Writing inside node_modules ensures Node.js module resolution can find
                        // bare imports like 'vite' in the generated wrapper config.
                        var nodeModulesDir = FindNearestNodeModules(appDirectory);
                        if (nodeModulesDir is null)
                        {
                            var resourceLoggerService = ctx.ExecutionContext.Services.GetRequiredService<ResourceLoggerService>();
                            var resourceLogger = resourceLoggerService.GetLogger(resource);
                            resourceLogger.LogWarning("Could not find a node_modules directory in or above '{AppDirectory}' for resource '{ResourceName}'. Automatic HTTPS configuration won't be available. Ensure packages are installed before starting the app.", appDirectory, resource.Name);
                            ctx.Arguments.Add("--config");
                            ctx.Arguments.Add(configTarget);
                            return;
                        }

                        // Use the same per-AppHost discriminator as persistent resource names so concurrent
                        // AppHosts sharing a hoisted node_modules directory cannot overwrite each other's wrappers.
                        var aspireConfigDir = Path.Join(nodeModulesDir, ".aspire", appHostId, resource.Name);
                        Directory.CreateDirectory(aspireConfigDir);

                        // Compute the relative path from the wrapper location to the original config
                        var relativeConfigPath = Path.GetRelativePath(aspireConfigDir, absoluteConfigPath).Replace("\\", "/");

                        // Generate an Aspire specific Vite config file that wraps the user's original config with HTTPS support
                        var aspireConfig = AspireViteConfig
                            .Replace(AspireViteConfigPathToken, relativeConfigPath, StringComparison.Ordinal)
                            .Replace(AspireViteAbsoluteConfigToken, absoluteConfigPath.Replace("\\", "\\\\"), StringComparison.Ordinal);
                        var aspireConfigPath = Path.Join(aspireConfigDir, $"aspire.{Path.GetFileName(configTarget)}");
                        File.WriteAllText(aspireConfigPath, aspireConfig);

                        // Override the path to the Vite config file to use the Aspire generated one
                        ctx.Arguments.Add("--config");
                        ctx.Arguments.Add(aspireConfigPath);

                        ctx.EnvironmentVariables["TLS_CONFIG_PFX"] = ctx.PfxPath;
                        if (ctx.Password is not null)
                        {
                            ctx.EnvironmentVariables["TLS_CONFIG_PASSWORD"] = ctx.Password;
                        }
                    }
                    catch (Exception ex)
                    {
                        var resourceLoggerService = ctx.ExecutionContext.Services.GetRequiredService<ResourceLoggerService>();
                        var resourceLogger = resourceLoggerService.GetLogger(resource);

                        resourceLogger.LogWarning(ex, "Failed to generate Aspire Vite HTTPS config wrapper for resource '{ResourceName}'. Falling back to existing Vite config without Aspire modifications. Automatic HTTPS configuration won't be available", resource.Name);

                        if (!string.IsNullOrEmpty(configTarget))
                        {
                            // Fallback to using the existing config target
                            ctx.Arguments.Add("--config");
                            ctx.Arguments.Add(configTarget);
                        }
                    }
                }
            });

        if (builder.ExecutionContext.IsRunMode)
        {
            // Vite only supports a single endpoint, so we have to modify the existing endpoint to use HTTPS instead of
            // adding a new one. The user explicitly opted into HTTPS via WithHttpsDeveloperCertificate(), so the scheme
            // change is unconditional here.
            resourceBuilder.SubscribeHttpsEndpointsUpdate(ctx =>
            {
                resourceBuilder.WithEndpoint("http", ep => ep.UriScheme = "https");
            });
        }

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a Next.js app to the distributed application builder.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/> to add the resource to.</param>
    /// <param name="name">The name of the Next.js app.</param>
    /// <param name="appDirectory">The path to the directory containing the Next.js app.</param>
    /// <param name="runScriptName">The name of the script that runs the Next.js dev server. Defaults to "dev".</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This method configures the Next.js application for both local development and publishing.
    /// In run mode, it starts the Next.js dev server with the correct port binding.
    /// In publish mode, it generates a multi-stage Dockerfile using Next.js standalone output mode,
    /// which copies <c>public/</c>, <c>.next/standalone/</c>, and <c>.next/static/</c> into a
    /// Node.js runtime container.
    /// </para>
    /// <para>
    /// The Next.js application must have <c>output: "standalone"</c> configured in <c>next.config.ts</c>
    /// and a <c>public/</c> directory (even if empty) for the published container to build correctly.
    /// The standalone output check runs before the container image build during publish and deployment,
    /// including Azure Container Apps and App Service. Resources excluded from publishing are not validated.
    /// Use <see cref="DisableBuildValidation"/> when the configuration cannot be statically inspected.
    /// </para>
    /// <para>
    /// The resource receives the standard OpenTelemetry environment variables, such as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// and <c>OTEL_SERVICE_NAME</c>. They only take effect when the app registers an OpenTelemetry SDK: without one, the
    /// app sends no traces, metrics, or logs to the dashboard. Next.js apps register it in their <c>instrumentation</c>
    /// file; see <see href="https://nextjs.org/docs/app/guides/open-telemetry"/>. For OTLP/HTTP-only SDKs such as
    /// <c>@vercel/otel</c>, select <see cref="OtlpProtocol.HttpProtobuf"/> so Aspire sets
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> to the dashboard's HTTP endpoint and <c>OTEL_EXPORTER_OTLP_PROTOCOL</c> to
    /// <c>http/protobuf</c>.
    /// </para>
    /// <example>
    /// The following example creates a Next.js app configured to use the dashboard's OTLP/HTTP endpoint.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddNextJsApp("frontend", "./frontend")
    ///     .WithOtlpExporter(OtlpProtocol.HttpProtobuf);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<NextJsAppResource> AddNextJsApp(this IDistributedApplicationBuilder builder, [ResourceName] string name, string appDirectory, string runScriptName = "dev")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(appDirectory);

        appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(builder.AppHostDirectory, appDirectory));

        var resource = new NextJsAppResource(name, "npm", appDirectory);

        return builder.CreateNextJsAppBuilder(resource, appDirectory, runScriptName);
    }

    private static IResourceBuilder<NextJsAppResource> CreateNextJsAppBuilder(
            this IDistributedApplicationBuilder builder,
            NextJsAppResource resource,
            string appDirectory,
            string runScriptName)
    {
        var resourceBuilder = builder.CreateDefaultJavaScriptAppBuilder(
            resource,
            appDirectory,
            runScriptName,
            argsCallback: c =>
            {
                AddCommandSeparatorIfMissing(c);

                var targetEndpoint = resource.GetEndpoint("https");
                if (!targetEndpoint.Exists)
                {
                    targetEndpoint = resource.GetEndpoint("http");
                }

                c.Args.Add("-p");
                c.Args.Add(targetEndpoint.Property(EndpointProperty.TargetPort));
            })
            .WithHttpEndpoint(env: "PORT")
            .WithOtlpExporter();

        if (builder.ExecutionContext.IsPublishMode)
        {
            resourceBuilder
                .WithAnnotation(new JavaScriptPublishModeAnnotation(JavaScriptPublishMode.NextStandalone))
                .ClearContainerFilesSources()
                .WithEnvironment("HOSTNAME", "0.0.0.0");

            if (resourceBuilder.Resource.TryGetLastAnnotation<DockerfileBuildAnnotation>(out var dockerfileBuildAnnotation))
            {
                dockerfileBuildAnnotation.HasEntrypoint = true;
            }
        }

        if (builder.ExecutionContext.IsPublishMode &&
            builder.TryCreateResourceBuilder<ContainerResource>(resource.Name, out var containerBuilder))
        {
            var validationStep = containerBuilder.AddPublishValidation(
                $"nextjs-standalone-check-{resource.Name}",
                $"Validates that the Next.js app '{resource.Name}' has output: \"standalone\" configured.",
                [WellKnownPipelineSteps.Build],
                _ =>
                {
                    if (!resourceBuilder.Resource.TryGetLastAnnotation<SuppressPublishValidationAnnotation>(out var suppress))
                    {
                        ValidateNextJsStandaloneOutput(appDirectory);
                    }
                });
            validationStep.DependsOn(WellKnownPipelineSteps.BuildPrereq);
        }

        return resourceBuilder;
    }

    /// <summary>
    /// Disables deploy-time build validation checks for the Next.js application.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The resource builder for chaining.</returns>
    /// <remarks>
    /// By default, <see cref="AddNextJsApp"/> adds publish prerequisite steps that verify
    /// the Next.js configuration (e.g. that <c>output: "standalone"</c> is set). Use this method
    /// to suppress those checks when the configuration is set dynamically or via an external
    /// mechanism that cannot be detected by static file inspection.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<NextJsAppResource> DisableBuildValidation(this IResourceBuilder<NextJsAppResource> builder)
    {
        return builder.WithAnnotation<SuppressPublishValidationAnnotation>(new());
    }

    /// <summary>
    /// Configures the Vite app to use the specified Vite configuration file instead of the default resolution behavior.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="configPath">The path to the Vite configuration file. Relative to the Vite service project root.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// Use this method to specify a specific Vite configuration file if you need to override the default Vite configuration resolution behavior.
    /// </remarks>
    /// <example>
    /// Use a custom Vite configuration file:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var viteApp = builder.AddViteApp("frontend", "./frontend")
    ///     .WithViteConfig("./vite.production.config.js");
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<ViteAppResource> WithViteConfig(this IResourceBuilder<ViteAppResource> builder, string configPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(configPath);

        builder.Resource.ViteConfigPath = configPath;

        return builder;
    }

    /// <summary>
    /// Configures the Node.js resource to use npm as the package manager and optionally installs packages before the application starts.
    /// </summary>
    /// <param name="resource">The NodeAppResource.</param>
    /// <param name="install">When true (default), automatically installs packages before the application starts. When false, only sets the package manager annotation without creating an installer resource.</param>
    /// <param name="installCommand">The install command itself passed to npm to install dependencies.</param>
    /// <param name="installArgs">The command-line arguments passed to npm to install dependencies.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<TResource> WithNpm<TResource>(this IResourceBuilder<TResource> resource, bool install = true, string? installCommand = null, string[]? installArgs = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);

        installCommand ??= GetDefaultNpmInstallCommand(resource);

        resource
            .WithAnnotation(new JavaScriptPackageManagerAnnotation("npm", runScriptCommand: "run", cacheMount: "/root/.npm")
            {
                PackageFilesPatterns = { new CopyFilePattern("package*.json", "./") },
            })
            .WithAnnotation(new JavaScriptInstallCommandAnnotation([installCommand, .. installArgs ?? []])
            {
                ProductionInstallArgs = "--omit=dev"
            });

        AddInstaller(resource, install);
        return resource;
    }

    /// <summary>
    /// Configures the JavaScript resource to use Bun as the package manager and optionally installs packages before the application starts.
    /// </summary>
    /// <param name="resource">The JavaScript application resource builder.</param>
    /// <param name="install">When true (default), automatically installs packages before the application starts. When false, only sets the package manager annotation without creating an installer resource.</param>
    /// <param name="installArgs">Additional command-line arguments passed to "bun install". When null, defaults are applied based on publish mode and lockfile presence.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// Bun forwards script arguments without requiring the <c>--</c> command separator, so this method configures the resource to omit it.
    /// When publishing and a bun lockfile (<c>bun.lock</c> or <c>bun.lockb</c>) is present, <c>--frozen-lockfile</c> is used by default.
    /// Publishing to a container requires Bun to be present in the build image. This method configures a Bun build image when one is not already specified.
    /// <see cref="PublishAsPackageScript{TResource}"/> also uses the Bun image for the runtime stage unless a custom runtime image is configured.
    /// To use a specific Bun version, configure a custom build image (for example, <c>oven/bun:&lt;tag&gt;</c>) using <see cref="ContainerResourceBuilderExtensions.WithDockerfileBaseImage{T}(IResourceBuilder{T}, string?, string?)"/>.
    /// </remarks>
    /// <ats-remarks />
    /// <example>
    /// Run a Vite app using Bun as the package manager:
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddViteApp("frontend", "./frontend")
    ///        .WithBun()
    ///        .WithDockerfileBaseImage(buildImage: "oven/bun:latest"); // To use a specific Bun image
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<TResource> WithBun<TResource>(this IResourceBuilder<TResource> resource, bool install = true, string[]? installArgs = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);

        var workingDirectory = resource.Resource.WorkingDirectory;
        var hasBunLock = File.Exists(Path.Combine(workingDirectory, "bun.lock")) ||
            File.Exists(Path.Combine(workingDirectory, "bun.lockb"));

        installArgs ??= GetDefaultBunInstallArgs(resource, hasBunLock);

        var packageFilesSourcePattern = "package.json";
        if (File.Exists(Path.Combine(workingDirectory, "bun.lock")))
        {
            packageFilesSourcePattern += " bun.lock";
        }
        if (File.Exists(Path.Combine(workingDirectory, "bun.lockb")))
        {
            packageFilesSourcePattern += " bun.lockb";
        }

        resource
            .WithAnnotation(new JavaScriptPackageManagerAnnotation("bun", runScriptCommand: "run", cacheMount: "/root/.bun/install/cache")
            {
                PackageFilesPatterns = { new CopyFilePattern(packageFilesSourcePattern, "./") },
                // bun supports passing script flags without the `--` separator.
                CommandSeparator = null,
                ResolvePackageScriptRuntimeImage = buildImage => buildImage,
                DefaultBuildImage = DefaultBunImage,
            })
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs])
            {
                ProductionInstallArgs = "--production"
            });

        if (!resource.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out _))
        {
            // bun is not available in the default Node.js base images used for publish-mode Dockerfile generation.
            // We override the build image so that the install and build steps can execute with bun.
            resource.WithAnnotation(new DockerfileBaseImageAnnotation
            {
                // Use a constant major version tag to keep builds deterministic.
                BuildImage = "oven/bun:1",
            });
        }

        AddInstaller(resource, install);
        return resource;
    }

    /// <summary>
    /// Configures the JavaScript resource to use Deno as the package manager.
    /// </summary>
    /// <typeparam name="TResource">The type of the JavaScript application resource being configured.</typeparam>
    /// <param name="resource">The JavaScript application resource builder.</param>
    /// <param name="install">
    /// When <see langword="true"/>, creates an installer resource that runs <c>deno install</c> before the application
    /// starts. Defaults to <see langword="false"/>: unlike npm/Bun, Deno does not require a separate install step —
    /// <c>deno run</c> fetches and caches dependencies under <c>DENO_DIR</c> on first use — so no installer is wired by
    /// default. Set to <see langword="true"/> to pre-cache dependencies or to materialize a <c>node_modules</c> folder
    /// for Node compatibility.
    /// </param>
    /// <param name="installArgs">Additional command-line arguments passed to <c>deno install</c>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// Package scripts are run through Deno's task runner (<c>deno task &lt;name&gt;</c>) rather than <c>run</c>.
    /// Publishing to a container requires Deno to be present in the build image. This method configures a Deno build
    /// image (<c>denoland/deno:2.9.0</c>) when one is not already specified.
    /// </remarks>
    /// <ats-remarks />
    /// <example>
    /// Run a Deno app using a <c>deno.json</c> task:
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDenoApp("api", "../api", "main.ts")
    ///        .WithDeno()
    ///        .WithRunScript("dev");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<TResource> WithDeno<TResource>(this IResourceBuilder<TResource> resource, bool install = false, string[]? installArgs = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);

        var workingDirectory = resource.Resource.WorkingDirectory;

        installArgs ??= [];

        // Copy the manifest and lockfile first for better layer caching in publish-mode Dockerfiles.
        var packageFilesSourcePattern = "";
        foreach (var manifest in new[] { "deno.json", "deno.jsonc", "deno.lock", "package.json" })
        {
            if (File.Exists(Path.Combine(workingDirectory, manifest)))
            {
                packageFilesSourcePattern += packageFilesSourcePattern.Length == 0 ? manifest : $" {manifest}";
            }
        }

        var packageManager = new JavaScriptPackageManagerAnnotation("deno", runScriptCommand: "task")
        {
            // Deno's task runner forwards script arguments without requiring the `--` separator.
            CommandSeparator = null,
            ResolvePackageScriptRuntimeImage = buildImage => buildImage,
            DefaultBuildImage = DefaultDenoImage,
            // Deliberately no BuildKit cache mount. For npm/bun/pnpm the mount only holds a download cache
            // while the resolved dependencies still land in /app/node_modules, so discarding the mount at the
            // end of the build is harmless. For Deno, DENO_DIR *is* the dependency store, so mounting it would
            // leave the runtime image with no dependencies and force a re-download on first run. Instead the
            // cache is written into the build stage layer and copied into the runtime stage, which is what
            // Deno's own Docker guidance recommends. See https://docs.deno.com/runtime/reference/docker/.
            InitializeDockerBuildStage = stage => stage.Env("DENO_DIR", DenoCacheDirectory),
        };

        if (packageFilesSourcePattern.Length > 0)
        {
            packageManager.PackageFilesPatterns.Add(new CopyFilePattern(packageFilesSourcePattern, "./"));
        }

        resource
            .WithAnnotation(packageManager)
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs]));

        if (!resource.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out _))
        {
            // Deno is not available in the default Node.js base images used for publish-mode Dockerfile generation.
            // We override the build image so that install/build steps can execute with deno.
            resource.WithAnnotation(new DockerfileBaseImageAnnotation
            {
                // Use a constant major version tag to keep builds deterministic.
                BuildImage = DefaultDenoImage,
            });
        }

        // Deno does not need an install step by default: `deno run` fetches and caches dependencies under DENO_DIR
        // on first use. Only wire an installer resource when the caller explicitly opts in (e.g. to pre-cache deps
        // or materialize node_modules for Node compatibility).
        if (install)
        {
            AddInstaller(resource, install);
        }
        else
        {
            DisableExistingInstaller(resource);
        }

        return resource;
    }

    private static string[] GetDefaultBunInstallArgs(IResourceBuilder<JavaScriptAppResource> resource, bool hasBunLock) =>
        resource.ApplicationBuilder.ExecutionContext.IsPublishMode && hasBunLock
            ? ["--frozen-lockfile"]
            : [];

    private static string GetDefaultNpmInstallCommand(IResourceBuilder<JavaScriptAppResource> resource) =>
        resource.ApplicationBuilder.ExecutionContext.IsPublishMode &&
            File.Exists(Path.Combine(resource.Resource.WorkingDirectory, "package-lock.json"))
            ? "ci"
            : "install";

    /// <summary>
    /// Configures the Node.js resource to use yarn as the package manager and optionally installs packages before the application starts.
    /// </summary>
    /// <param name="resource">The NodeAppResource.</param>
    /// <param name="install">When true (default), automatically installs packages before the application starts. When false, only sets the package manager annotation without creating an installer resource.</param>
    /// <param name="installArgs">The command-line arguments passed to "yarn install".</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<TResource> WithYarn<TResource>(this IResourceBuilder<TResource> resource, bool install = true, string[]? installArgs = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);

        var workingDirectory = resource.Resource.WorkingDirectory;
        var hasYarnLock = File.Exists(Path.Combine(workingDirectory, "yarn.lock"));
        var hasYarnrc = File.Exists(Path.Combine(workingDirectory, ".yarnrc.yml"));
        var hasYarnBerryDir = Directory.Exists(Path.Combine(workingDirectory, ".yarn"));
        var hasYarnBerry = hasYarnrc || hasYarnBerryDir;

        installArgs ??= GetDefaultYarnInstallArgs(resource, hasYarnLock, hasYarnBerry);

        var cacheMount = hasYarnBerry ? ".yarn/cache" : "/root/.cache/yarn";
        var packageManager = new JavaScriptPackageManagerAnnotation("yarn", runScriptCommand: "run", cacheMount)
        {
            // Yarn doesn't require "--" separator
            // Yarn v1 strips the separator automatically but produces the warning suggesting to remove it.
            // Later Yarn versions don't strip the separator and pass it to the script as-is, causing Vite to ignore subsequent arguments.
            CommandSeparator = null,
        };
        var packageFilesSourcePattern = "package.json";
        if (hasYarnLock)
        {
            packageFilesSourcePattern += " yarn.lock";
        }
        if (hasYarnrc)
        {
            packageFilesSourcePattern += " .yarnrc.yml";
        }
        packageManager.PackageFilesPatterns.Add(new CopyFilePattern(packageFilesSourcePattern, "./"));

        if (hasYarnBerryDir)
        {
            packageManager.PackageFilesPatterns.Add(new CopyFilePattern(".yarn", "./.yarn"));
        }

        resource
            .WithAnnotation(packageManager)
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs])
            {
                ProductionInstallArgs = "--production"
            });

        AddInstaller(resource, install);
        return resource;
    }

    private static string[] GetDefaultYarnInstallArgs<TResource>(
        IResourceBuilder<TResource> resource,
        bool hasYarnLock,
        bool hasYarnBerry)
        where TResource : IResource
    {
        if (!resource.ApplicationBuilder.ExecutionContext.IsPublishMode ||
            !hasYarnLock)
        {
            // Not publish mode or no yarn.lock, use default install args
            return [];
        }

        if (hasYarnBerry)
        {
            // Yarn 2+ detected, --frozen-lockfile is deprecated in v2+, use --immutable instead
            return ["--immutable"];
        }

        // Fallback: default to Yarn v1.x behavior
        return ["--frozen-lockfile"];
    }

    /// <summary>
    /// Configures the Node.js resource to use pnpm as the package manager and optionally installs packages before the application starts.
    /// </summary>
    /// <param name="resource">The NodeAppResource.</param>
    /// <param name="install">When true (default), automatically installs packages before the application starts. When false, only sets the package manager annotation without creating an installer resource.</param>
    /// <param name="installArgs">The command-line arguments passed to "pnpm install".</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown when <c>package.json</c> declares an invalid pnpm package manager version or integrity.</exception>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<TResource> WithPnpm<TResource>(this IResourceBuilder<TResource> resource, bool install = true, string[]? installArgs = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);

        var workingDirectory = resource.Resource.WorkingDirectory;
        var hasPnpmLock = File.Exists(Path.Combine(workingDirectory, "pnpm-lock.yaml"));
        var hasPnpmWorkspace = File.Exists(Path.Combine(workingDirectory, "pnpm-workspace.yaml"));
        var pnpmPackageManager = GetPnpmPackageManager(workingDirectory);
        var initializeDockerStage = new Action<DockerfileStage>(stage =>
        {
            stage.Arg("NPM_REGISTRY", DefaultNpmRegistry);
            if (pnpmPackageManager.Integrity is { } integrity)
            {
                stage.Run($"archive=\"$(npm pack --json pnpm@{pnpmPackageManager.Version} --registry \"$NPM_REGISTRY\" | node -e 'const result = JSON.parse(require(\"fs\").readFileSync(0, \"utf8\")); process.stdout.write(result[0].filename)')\" && node -e 'const [algorithm, expected, file] = process.argv.slice(1); const actual = require(\"crypto\").createHash(algorithm).update(require(\"fs\").readFileSync(file)).digest(\"hex\"); if (actual !== expected) {{ console.error(\"Integrity check failed for \" + file); process.exit(1); }}' \"{integrity.Algorithm}\" \"{integrity.Hash}\" \"$archive\" && npm install --global --registry \"$NPM_REGISTRY\" \"./$archive\" && rm \"$archive\"");
            }
            else
            {
                stage.Run($"npm install --global --registry \"$NPM_REGISTRY\" pnpm@{pnpmPackageManager.Version}");
            }
        });

        installArgs ??= GetDefaultPnpmInstallArgs(resource, hasPnpmLock);

        var packageFilesSourcePattern = "package.json";
        if (hasPnpmLock)
        {
            packageFilesSourcePattern += " pnpm-lock.yaml";
        }

        if (hasPnpmWorkspace)
        {
            packageFilesSourcePattern += " pnpm-workspace.yaml";
        }

        resource
            .WithAnnotation(new JavaScriptPackageManagerAnnotation("pnpm", runScriptCommand: "run", cacheMount: "/pnpm/store")
            {
                PackageFilesPatterns = { new CopyFilePattern(packageFilesSourcePattern, "./") },
                // pnpm does not strip the -- separator and passes it to the script, causing Vite to ignore subsequent arguments.
                CommandSeparator = null,
                // pnpm is not included in the Node.js Docker image by default.
                InitializeDockerBuildStage = initializeDockerStage,
                InitializeDockerRuntimeStage = initializeDockerStage,
            })
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs])
            {
                ProductionInstallArgs = "--prod"
            });

        AddInstaller(resource, install);
        return resource;
    }

    private static string[] GetDefaultPnpmInstallArgs<TResource>(IResourceBuilder<TResource> resource, bool hasPnpmLock)
        where TResource : IResource =>
        resource.ApplicationBuilder.ExecutionContext.IsPublishMode && hasPnpmLock
            ? ["--frozen-lockfile"]
            : [];

    private static (string Version, (string Algorithm, string Hash)? Integrity) GetPnpmPackageManager(string workingDirectory)
    {
        var packageJsonPath = Path.Combine(workingDirectory, "package.json");
        if (!File.Exists(packageJsonPath))
        {
            return (DefaultPnpmVersion, null);
        }

        try
        {
            using var packageJson = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (packageJson.RootElement.TryGetProperty("packageManager", out var packageManagerElement) &&
                packageManagerElement.ValueKind == JsonValueKind.String &&
                packageManagerElement.GetString() is { } packageManager &&
                packageManager.StartsWith("pnpm@", StringComparison.Ordinal))
            {
                var version = packageManager.AsSpan("pnpm@".Length);
                ReadOnlySpan<char> integrity = default;
                var hashSeparator = version.IndexOf('+');
                var hasIntegrity = hashSeparator >= 0;
                if (hasIntegrity)
                {
                    integrity = version[(hashSeparator + 1)..];
                    version = version[..hashSeparator];
                }

                if (PnpmVersionRegex().IsMatch(version))
                {
                    var integritySeparator = integrity.IndexOf('.');
                    if (integritySeparator > 0 &&
                        integrity[(integritySeparator + 1)..] is { IsEmpty: false } hash &&
                        hash.IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 &&
                        integrity[..integritySeparator] is "sha224" or "sha256" or "sha384" or "sha512")
                    {
                        return (version.ToString(), (integrity[..integritySeparator].ToString(), hash.ToString().ToLowerInvariant()));
                    }

                    if (!hasIntegrity)
                    {
                        return (version.ToString(), null);
                    }
                }

                // A declared pnpm specification controls the binary installed in the published image.
                // Fail closed instead of silently discarding the requested version and integrity.
                throw new InvalidOperationException(
                    $"The packageManager value '{packageManager}' in '{packageJsonPath}' is invalid. Expected 'pnpm@<version>' or 'pnpm@<version>+<sha224|sha256|sha384|sha512>.<hex hash>'.");
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return (DefaultPnpmVersion, null);
    }

    // Corepack requires packageManager values to use an exact semantic version. node-semver
    // also accepts the ecosystem's conventional leading "v"; integrity metadata is parsed
    // separately after the version's '+' delimiter.
    // See https://github.com/nodejs/corepack/blob/436b358a19f6d2592cff740078db1b06953c3578/sources/specUtils.ts
    [GeneratedRegex("""^v?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?$""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PnpmVersionRegex();

    /// <summary>
    /// Adds a build script annotation to the resource builder using the specified command-line arguments.
    /// </summary>
    /// <typeparam name="TResource">The type of JavaScript application resource being configured.</typeparam>
    /// <param name="resource">The resource builder to which the build script annotation will be added.</param>
    /// <param name="scriptName">The name of the script to be executed when the resource is built.</param>
    /// <param name="args">An array of command-line arguments to use for the build script.</param>
    /// <returns>The same resource builder instance with the build script annotation applied.</returns>
    /// <remarks>
    /// Use this method to specify custom build scripts for JavaScript application resources during
    /// deployment.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> WithBuildScript<TResource>(this IResourceBuilder<TResource> resource, string scriptName, string[]? args = null) where TResource : JavaScriptAppResource
    {
        return resource.WithAnnotation(new JavaScriptBuildScriptAnnotation(scriptName, args));
    }

    /// <summary>
    /// Declares workspace members that must be built, in the given order, before this workspace application is
    /// built in publish mode. Each dependency runs the application's build script name (see
    /// <see cref="WithBuildScript{TResource}(IResourceBuilder{TResource}, string, string[])"/>), or <c>build</c>
    /// when none is set.
    /// </summary>
    /// <typeparam name="TResource">The type of the workspace application resource.</typeparam>
    /// <param name="resource">The workspace application resource builder.</param>
    /// <param name="workspaceProjectNames">The names (package.json <c>name</c>) of the workspace members to build first.</param>
    /// <returns>The same resource builder instance.</returns>
    /// <remarks>
    /// <para>
    /// Use this for package managers with no native "build my workspace dependencies" selector (npm, Yarn, Bun):
    /// Aspire does not compute the workspace dependency graph itself, so the dependencies must be listed. pnpm
    /// builds the dependencies automatically (<c>pnpm --filter &lt;name&gt;^... run build</c>); declaring
    /// dependencies on a pnpm workspace application replaces that automatic step with the declared list.
    /// </para>
    /// <para>
    /// All dependency builds are emitted as a single Dockerfile <c>RUN</c> step before the application's build
    /// step, and never receive the application's build arguments. Calls are additive: each call appends to the
    /// list. Use <see cref="WithBuildDependency{TResource}(IResourceBuilder{TResource}, string, string?)"/> to run
    /// a different script in a specific dependency.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var workspace = builder.AddNpmWorkspace("repo", "./");
    ///
    /// workspace.AddViteApp("web", "web", "apps/web")
    ///     .WithBuildScript("build")
    ///     .WithBuildDependencies("database", "ui");
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">The resource is not a workspace application.</exception>
    /// <exception cref="ArgumentException">A name is empty or refers to the application itself.</exception>
    [AspireExport]
    public static IResourceBuilder<TResource> WithBuildDependencies<TResource>(this IResourceBuilder<TResource> resource, params string[] workspaceProjectNames) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(workspaceProjectNames);

        foreach (var workspaceProjectName in workspaceProjectNames)
        {
            resource.WithBuildDependency(workspaceProjectName);
        }

        return resource;
    }

    /// <summary>
    /// Declares a workspace member that must be built before this workspace application is built in publish mode,
    /// optionally running a specific script in that member.
    /// </summary>
    /// <typeparam name="TResource">The type of the workspace application resource.</typeparam>
    /// <param name="resource">The workspace application resource builder.</param>
    /// <param name="workspaceProjectName">The name (package.json <c>name</c>) of the workspace member to build first.</param>
    /// <param name="scriptName">
    /// The package.json script to run in the dependency. When <see langword="null"/>, the application's build script
    /// name is used, or <c>build</c> when none is set.
    /// </param>
    /// <returns>The same resource builder instance.</returns>
    /// <remarks>
    /// Dependencies are built in declaration order, so this can be combined with
    /// <see cref="WithBuildDependencies{TResource}(IResourceBuilder{TResource}, string[])"/> and called several times,
    /// including for the same member with different scripts (for example a code-generation step followed by a build).
    /// See <see cref="WithBuildDependencies{TResource}(IResourceBuilder{TResource}, string[])"/> for how declared
    /// dependencies interact with the package manager's automatic dependency build.
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// workspace.AddViteApp("web", "web", "apps/web")
    ///     .WithBuildScript("build")
    ///     .WithBuildDependency("database", "generate")
    ///     .WithBuildDependency("ui");
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">The resource is not a workspace application.</exception>
    /// <exception cref="ArgumentException">The name is empty or refers to the application itself.</exception>
    [AspireExport]
    public static IResourceBuilder<TResource> WithBuildDependency<TResource>(this IResourceBuilder<TResource> resource, string workspaceProjectName, string? scriptName = null) where TResource : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);

        if (scriptName is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(scriptName);
        }

        // Fail at the call site rather than at publish time: dependency builds are emitted through the
        // workspace's package-manager filter, which only exists for workspace applications.
        if (!resource.Resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var workspaceContext))
        {
            throw new InvalidOperationException(
                $"Resource '{resource.Resource.Name}' is not a workspace application. Build dependencies can only be declared on applications added to a JavaScript workspace (for example via AddNpmWorkspace(...).AddViteApp(...)).");
        }

        if (string.Equals(workspaceProjectName, workspaceContext.WorkspaceProjectName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Resource '{resource.Resource.Name}' cannot declare its own workspace member '{workspaceProjectName}' as a build dependency.",
                nameof(workspaceProjectName));
        }

        // WithAnnotation's default behavior (Append) is what preserves declaration order, which is the
        // build order.
        return resource.WithAnnotation(new JavaScriptBuildDependencyAnnotation(workspaceProjectName, scriptName));
    }

    /// <summary>
    /// Adds a run script annotation to the specified JavaScript application resource builder, specifying the script to
    /// execute and its arguments during run mode.
    /// </summary>
    /// <typeparam name="TResource">The type of the JavaScript application resource being configured. Must inherit from JavaScriptAppResource.</typeparam>
    /// <param name="resource">The resource builder to which the run script annotation will be added.</param>
    /// <param name="scriptName">The name of the script to be executed when the resource is run.</param>
    /// <param name="args">An array of arguments to pass to the script.</param>
    /// <returns>The same resource builder instance with the run script annotation applied, enabling further configuration.</returns>
    /// <remarks>
    /// Use this method to specify a custom script and its arguments that should be executed when the resource is executed
    /// in RunMode.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> WithRunScript<TResource>(this IResourceBuilder<TResource> resource, string scriptName, string[]? args = null) where TResource : JavaScriptAppResource
    {
        return resource.WithAnnotation(new JavaScriptRunScriptAnnotation(scriptName, args));
    }

    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    internal static IResourceBuilder<T> WithVSCodeDebugging<T>(this IResourceBuilder<T> builder, string scriptPath, string launchConfigType)
        where T : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        var resource = builder.Resource;
        var workingDirectory = Path.GetFullPath(resource.WorkingDirectory);

        return builder.WithDebugSupport(
            context =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                // Compute at run time so the launch config reflects the final annotation state
                var hasRunScript = resource.TryGetLastAnnotation<JavaScriptRunScriptAnnotation>(out _);
                var hasPackageManager = resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var pmAnnotation);
                var denoCommandLine = launchConfigType == "deno" &&
                    resource.TryGetLastAnnotation<DenoCommandLineAnnotation>(out var deno)
                    ? deno
                    : null;
                var isDenoTask = denoCommandLine?.Mode == DenoCommandMode.Task;
                var isExplicitDenoDirectLaunch = denoCommandLine is
                {
                    ModeSet: true,
                    Mode: DenoCommandMode.Run or DenoCommandMode.Serve
                };
                // WithRunScript annotations remain after an explicit Deno mode changes the emitted command.
                // Match BuildDenoArgs precedence so launch metadata describes the final command.
                var isPackageManagerScript = isDenoTask ||
                    (hasRunScript && hasPackageManager && !isExplicitDenoDirectLaunch);
                var effectiveLaunchConfigType = launchConfigType == "deno" && hasRunScript && hasPackageManager
                    ? GetJavaScriptPackageManagerLaunchConfigurationType(pmAnnotation!.ExecutableName)
                    : launchConfigType;

                return Task.FromResult(new JavaScriptLaunchConfiguration(effectiveLaunchConfigType)
                {
                    ScriptPath = Path.GetFullPath(scriptPath, workingDirectory),
                    Mode = context.Mode,
                    RuntimeExecutable = hasRunScript && hasPackageManager ? pmAnnotation!.ExecutableName : launchConfigType,
                    LaunchMethod = isPackageManagerScript ? JavaScriptLaunchConfiguration.LaunchMethodPackageManager : JavaScriptLaunchConfiguration.LaunchMethodDirect,
                    WorkingDirectory = workingDirectory
                });
            },
            launchConfigType);
    }

    private static string GetJavaScriptPackageManagerLaunchConfigurationType(string packageManagerExecutable) => packageManagerExecutable switch
    {
        "bun" => "bun",
        "deno" => "deno",
        _ => "node",
    };

    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    internal static IResourceBuilder<T> WithVSCodeDebugging<T>(this IResourceBuilder<T> builder)
        where T : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        var resource = builder.Resource;
        var workingDirectory = Path.GetFullPath(resource.WorkingDirectory);

        if (resource is BunAppResource)
        {
            throw new InvalidOperationException(
                $"Bun apps cannot be debugged through the Node dev-server debug path. '{resource.Name}' is a {nameof(BunAppResource)}; use {nameof(AddBunApp)}, which wires its own Bun debug support.");
        }

        if (resource is DenoAppResource)
        {
            throw new InvalidOperationException(
                $"Deno apps cannot be debugged through the Node dev-server debug path. '{resource.Name}' is a {nameof(DenoAppResource)}; use {nameof(AddDenoApp)}, which wires its own Deno debug support.");
        }

        return builder.WithDebugSupport(
            mode =>
            {
                // Fall back to "npm" (the default for these frameworks) if no package manager annotation is present.
                var packageManager = "npm";
                if (resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var pmAnnotation))
                {
                    packageManager = pmAnnotation.ExecutableName;
                }

                return new JavaScriptLaunchConfiguration("node")
                {
                    ScriptPath = string.Empty,
                    Mode = mode,
                    RuntimeExecutable = packageManager,
                    LaunchMethod = JavaScriptLaunchConfiguration.LaunchMethodPackageManager,
                    WorkingDirectory = workingDirectory
                };
            },
            "node");
    }

    /// <summary>
    /// Configures a browser debugger for the JavaScript application resource, enabling browser-based debugging
    /// through a child resource that launches when the parent application is ready.
    /// </summary>
    /// <typeparam name="T">The type of the JavaScript application resource.</typeparam>
    /// <param name="builder">The resource builder for the JavaScript application.</param>
    /// <param name="browser">The browser to use for debugging. Defaults to <c>"msedge"</c>. Supported values include <c>"msedge"</c> and <c>"chrome"</c>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining additional configuration.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method creates a child <see cref="BrowserDebuggerResource"/> that waits for the parent JavaScript
    /// application to start, then launches a browser debug session targeting the parent's HTTP or HTTPS endpoint.
    /// The parent resource must have at least one HTTP or HTTPS endpoint configured.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the parent resource does not have an HTTP or HTTPS endpoint, or when the IDE extension
    /// does not support browser debugging.
    /// </exception>
    /// <example>
    /// Add browser debugging to a JavaScript application:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// builder.AddViteApp("frontend", "./frontend")
    ///     .WithBrowserDebugger();
    /// </code>
    /// </example>
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithBrowserDebugger<T>(
        this IResourceBuilder<T> builder,
        string browser = "msedge")
        where T : JavaScriptAppResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Validate that the extension supports browser debugging if we're running in an extension context
        ValidateBrowserCapability(builder);

        var parentResource = builder.Resource;
        var debuggerResourceName = $"{parentResource.Name}-browser";

        var debuggerResource = new BrowserDebuggerResource(debuggerResourceName, browser, parentResource.WorkingDirectory);

        builder.ApplicationBuilder.AddResource(debuggerResource)
            .WithParentRelationship(parentResource)
            .WaitFor(builder)
            .ExcludeFromManifest()
            .WithDebugSupport(
                mode =>
                {
                    // Resolve endpoint at run time so dynamically added endpoints are reflected
                    EndpointAnnotation? endpointAnnotation = null;
                    if (parentResource.TryGetAnnotationsOfType<EndpointAnnotation>(out var endpoints))
                    {
                        endpointAnnotation = endpoints.FirstOrDefault(e => e.UriScheme == "https")
                            ?? endpoints.FirstOrDefault(e => e.UriScheme == "http");
                    }

                    if (endpointAnnotation is null)
                    {
                        throw new InvalidOperationException(
                            $"Resource '{parentResource.Name}' does not have an HTTP or HTTPS endpoint. Browser debugging requires an endpoint to navigate to.");
                    }

                    var endpointReference = parentResource.GetEndpoint(endpointAnnotation.Name);

                    return new BrowserLaunchConfiguration
                    {
                        Mode = mode,
                        Url = endpointReference.Url,
                        WebRoot = parentResource.WorkingDirectory,
                        Browser = browser
                    };
                },
                BrowserCapability);

        return builder;
    }

    private static void ValidateBrowserCapability<T>(IResourceBuilder<T> builder) where T : IResource
    {
        var configuration = builder.ApplicationBuilder.Configuration;

        try
        {
            if (configuration["DEBUG_SESSION_INFO"] is { } debugSessionInfoJson
                && JsonSerializer.Deserialize<DebugSessionCapabilities>(debugSessionInfoJson) is { } info
                && info.SupportedLaunchConfigurations is not null
                && !info.SupportedLaunchConfigurations.Contains(BrowserCapability))
            {
                throw new InvalidOperationException(
                    "This version of the Aspire extension does not support browser debugging. Please update the Aspire extension to use browser debugging support with WithBrowserDebugger().");
            }
        }
        catch (JsonException)
        {
            // If we can't parse the debug session info, skip validation
        }
    }

    private sealed class DebugSessionCapabilities
    {
        [JsonPropertyName("supported_launch_configurations")]
        public string[]? SupportedLaunchConfigurations { get; set; }
    }

    private static void AddInstaller<TResource>(IResourceBuilder<TResource> resource, bool install) where TResource : JavaScriptAppResource
    {
        // Workspace apps use the workspace-level installer, not a per-app one
        if (resource.Resource.Annotations.OfType<JavaScriptWorkspaceContextAnnotation>().Any())
        {
            return;
        }

        // Only install packages if in run mode
        if (resource.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            // Check if the installer resource already exists
            var installerName = $"{resource.Resource.Name}-installer";
            resource.ApplicationBuilder.TryCreateResourceBuilder<JavaScriptInstallerResource>(installerName, out var existingResource);

            if (existingResource is not null)
            {
                // Installer already exists, update its configuration based on install parameter. Package manager
                // methods are composable (for example `.WithDeno(install: false).WithDeno(install: true)`), so the
                // final call has to be able to re-enable a previously disabled installer, not just disable it.
                if (install)
                {
                    EnableInstaller(resource, existingResource);
                }
                else
                {
                    DisableInstaller(resource, existingResource);
                }

                return;
            }

            var installer = new JavaScriptInstallerResource(installerName, resource.Resource.WorkingDirectory);
            installer.Annotations.Add(NameValidationPolicyAnnotation.None);
            var installerBuilder = resource.ApplicationBuilder.AddResource(installer)
                .WithParentRelationship(resource.Resource)
                .ExcludeFromManifest()
                .WithCertificateTrustScope(CertificateTrustScope.None)
                .WithHiddenOnCompletion();

            resource.ApplicationBuilder.OnBeforeStart((_, _) =>
            {
                // set the installer's working directory to match the resource's working directory
                // and set the install command and args based on the resource's annotations
                if (!resource.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager) ||
                    !resource.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                {
                    throw new InvalidOperationException("JavaScriptPackageManagerAnnotation and JavaScriptInstallCommandAnnotation are required when installing packages.");
                }

                installerBuilder
                    .WithCommand(packageManager.ExecutableName)
                    .WithWorkingDirectory(resource.Resource.WorkingDirectory)
                    .WithArgs(installCommand.Args);

                return Task.CompletedTask;
            });

            // An explicitly started app must not start its installer during AppHost startup. WithExplicitStart()
            // can be applied after the package manager method, including from BeforeStartEvent callbacks registered
            // later, so decide in a before-start pipeline step, which runs after every BeforeStartEvent subscriber
            // and lifecycle hook but before DCP creates the installer.
            resource.ApplicationBuilder.Pipeline.AddStep(
                $"{installerName}-defer-with-explicit-start-parent",
                _ =>
                {
                    if (ShouldDeferInstallerWithParent(resource.Resource, installer))
                    {
                        installerBuilder
                            .WithExplicitStart()
                            .WithAnnotation(new InstallerDeferredWithParentAnnotation());
                    }

                    return Task.CompletedTask;
                },
                requiredBy: WellKnownPipelineSteps.BeforeStart);

            var installerStartCommandLock = new SemaphoreSlim(1, 1);
            var installerStartCommandReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var installerStartCommandInProgress = false;
            var installerWaitingStartBypassInProgress = false;
            var parentTriggeredInstallerStart = new AsyncLocal<bool>();
            installerBuilder.OnInitializeResource((_, e, _) =>
            {
                if (!installer.TryGetLastAnnotation<InstallerDeferredWithParentAnnotation>(out _))
                {
                    return Task.CompletedTask;
                }

                var startCommand = installer.Annotations
                    .OfType<ResourceCommandAnnotation>()
                    .Single(command => command.Name == KnownResourceCommands.StartCommand);

                async Task<ExecuteCommandResult> ExecuteInstallerStartCommandAsync(ExecuteCommandContext context, bool parentTriggered)
                {
                    var ownsStartCommand = false;
                    var ownsWaitingStartBypass = false;
                    await installerStartCommandLock.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                    try
                    {
                        var state = e.Notifications.TryGetCurrentState(context.ResourceName, out var currentEvent)
                            ? currentEvent.Snapshot.State?.Text
                            : null;

                        // A manual start must be able to move a waiting installer to Starting even while another
                        // command is waiting for its dependencies. Parent-triggered starts only claim NotStarted.
                        var manualWaitingStart = !parentTriggered && state == KnownResourceStates.Waiting;
                        if (manualWaitingStart)
                        {
                            if (installerWaitingStartBypassInProgress)
                            {
                                return new ExecuteCommandResult { Success = true, Message = "Installer is already starting or started." };
                            }

                            installerWaitingStartBypassInProgress = true;
                            ownsWaitingStartBypass = true;
                        }
                        else
                        {
                            if (parentTriggered && state != KnownResourceStates.NotStarted)
                            {
                                return new ExecuteCommandResult { Success = true, Message = "Installer is already starting or started." };
                            }

                            if (state is null ||
                                state == KnownResourceStates.NotStarted ||
                                (!parentTriggered &&
                                    (state == KnownResourceStates.FailedToStart || state == KnownResourceStates.Exited)))
                            {
                                if (installerStartCommandInProgress)
                                {
                                    return new ExecuteCommandResult { Success = true, Message = "Installer is already starting or started." };
                                }

                                installerStartCommandInProgress = true;
                                ownsStartCommand = true;
                            }
                            else
                            {
                                return new ExecuteCommandResult { Success = true, Message = "Installer is already starting or started." };
                            }
                        }
                    }
                    finally
                    {
                        installerStartCommandLock.Release();
                    }

                    try
                    {
                        ExecuteCommandResult result;
                        try
                        {
                            result = await startCommand.ExecuteCommand(context).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException ex)
                        {
                            result = new ExecuteCommandResult { Success = false, Canceled = true, Message = ex.Message };
                        }
                        catch (Exception ex)
                        {
                            context.Logger.LogError(ex, "Failed to start installer resource '{InstallerName}'.", installer.Name);
                            result = new ExecuteCommandResult { Success = false, Message = ex.Message };
                        }

                        if (!result.Success)
                        {
                            await e.Notifications.PublishUpdateAsync(installer, context.ResourceName, snapshot =>
                                snapshot.State?.Text == KnownResourceStates.NotStarted
                                    ? snapshot with { State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error) }
                                    : snapshot).ConfigureAwait(false);
                        }

                        return result;
                    }
                    finally
                    {
                        if (ownsStartCommand || ownsWaitingStartBypass)
                        {
                            await installerStartCommandLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                if (ownsStartCommand)
                                {
                                    installerStartCommandInProgress = false;
                                }
                                if (ownsWaitingStartBypass)
                                {
                                    installerWaitingStartBypassInProgress = false;
                                }
                            }
                            finally
                            {
                                installerStartCommandLock.Release();
                            }
                        }
                    }
                }

                installerBuilder.WithCommand(
                    startCommand.Name,
                    startCommand.DisplayName,
                    context => ExecuteInstallerStartCommandAsync(context, parentTriggeredInstallerStart.Value),
                    CreateCommandOptions(startCommand));
                installerStartCommandReady.TrySetResult();
                return Task.CompletedTask;
            });

            // When the deferred installer's parent is started, start the installer too so the parent's
            // WaitForCompletion dependency can be satisfied. This watches the parent's state instead of handling
            // BeforeResourceStartedEvent: that event is dispatched to subscribers sequentially, so an earlier
            // subscriber that waits for this installer would block before a handler here could start it. The
            // orchestrator publishes the parent's Starting state before it raises BeforeResourceStartedEvent.
            resource.OnInitializeResource((parent, e, initializationToken) =>
            {
                // The before-start pipeline step has already decided whether the installer is deferred, so only
                // deferred installers need a watcher. Each watcher observes every resource update. An installer the
                // app author made explicit-start, for example with WithNpm(install: false), stays manual.
                if (!installer.TryGetLastAnnotation<InstallerDeferredWithParentAnnotation>(out _))
                {
                    return Task.CompletedTask;
                }

                // Subscribe before initialization returns so the first Starting transition cannot be missed.
                // The initialization token isn't canceled on shutdown, so tie the watcher to the application lifetime.
                var stoppingToken = e.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
                _ = StartDeferredInstallerWithParentAsync(
                    parent,
                    installer,
                    e,
                    installerStartCommandReady.Task,
                    parentTriggeredInstallerStart,
                    stoppingToken);
                return Task.CompletedTask;
            });

            if (install)
            {
                // Make the parent resource wait for the installer to complete
                resource.WaitForCompletion(installerBuilder);
            }
            else
            {
                // Add WithExplicitStart when install is false
                // Note: No need to remove wait annotations here since WaitForCompletion was never called
                installerBuilder.WithExplicitStart();
            }

            resource.WithAnnotation(new JavaScriptPackageInstallerAnnotation(installer));
        }
    }

    private static CommandOptions CreateCommandOptions(ResourceCommandAnnotation command)
    {
#pragma warning disable CS0618 // The obsolete parameter is still part of the command contract.
        return new CommandOptions
        {
            Description = command.DisplayDescription,
            Parameter = command.Parameter,
            Arguments = command.Arguments,
            ValidateArguments = command.ValidateArguments,
            Visibility = command.Visibility,
            ConfirmationMessage = command.ConfirmationMessage,
            IconName = command.IconName,
            IconVariant = command.IconVariant,
            IsHighlighted = command.IsHighlighted,
            UpdateState = command.UpdateState,
            Progress = command.Progress
        };
#pragma warning restore CS0618
    }

    private static async Task StartDeferredInstallerWithParentAsync(
        IResource parent,
        JavaScriptInstallerResource installer,
        InitializeResourceEvent e,
        Task installerStartCommandReady,
        AsyncLocal<bool> parentTriggeredInstallerStart,
        CancellationToken cancellationToken)
    {
        var installerStartLock = new SemaphoreSlim(1, 1);

        try
        {
            await foreach (var executionContext in e.Notifications.WatchResourceStartingAsync(parent, cancellationToken).ConfigureAwait(false))
            {
                if (!ParentWaitsForInstaller(parent, installer))
                {
                    continue;
                }

                // Don't block the watch loop: the installer's own start can wait on prerequisites.
                _ = StartInstallerIfNotStartedAsync(executionContext);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        async Task StartInstallerIfNotStartedAsync(ExecutionContext? parentStartExecutionContext)
        {
            try
            {
                await installerStartLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await installerStartCommandReady.WaitAsync(cancellationToken).ConfigureAwait(false);

                    // Resources are initialized concurrently, so the parent can be started before the installer
                    // publishes its initial state. Wait for that state rather than treating it as already started.
                    var installerEvent = await e.Notifications.WaitForResourceAsync(
                        installer.Name,
                        re => !string.IsNullOrEmpty(re.Snapshot.State?.Text),
                        cancellationToken).ConfigureAwait(false);
                    if (installerEvent.Snapshot.State?.Text != KnownResourceStates.NotStarted)
                    {
                        return;
                    }

                    var installerResourceId = installerEvent.ResourceId;
                    var result = await ExecuteCommandWithExecutionContextAsync(
                        ExecuteParentTriggeredStartAsync,
                        parentStartExecutionContext).ConfigureAwait(false);

                    // Validation can fail before the wrapped command runs. Mark the installer failed in that case
                    // so its parent does not wait forever for a completion notification.
                    if (!result.Success && !cancellationToken.IsCancellationRequested)
                    {
                        await e.Notifications.PublishUpdateAsync(installer, installerResourceId, snapshot =>
                            snapshot.State?.Text == KnownResourceStates.NotStarted
                                ? snapshot with { State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error) }
                                : snapshot).ConfigureAwait(false);

                        if (!result.Canceled)
                        {
                            e.Logger.LogError("Failed to start installer resource '{InstallerName}' for '{ResourceName}': {Message}", installer.Name, parent.Name, result.Message);
                        }
                    }

                    async Task<ExecuteCommandResult> ExecuteParentTriggeredStartAsync()
                    {
                        var previousParentTriggeredValue = parentTriggeredInstallerStart.Value;
                        parentTriggeredInstallerStart.Value = true;
                        try
                        {
                            var commandService = e.Services.GetRequiredService<ResourceCommandService>();
                            var interaction = e.Services.GetRequiredService<IInteractionService>();
                            return await commandService.ExecuteCommandAsync(
                                installerResourceId,
                                KnownResourceCommands.StartCommand,
                                new ResourceCommandExecutionOptions { NonInteractive = !interaction.IsAvailable },
                                cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            parentTriggeredInstallerStart.Value = previousParentTriggeredValue;
                        }
                    }
                }
                finally
                {
                    installerStartLock.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                e.Logger.LogError(ex, "Failed to start installer resource '{InstallerName}' for '{ResourceName}'.", installer.Name, parent.Name);
            }
        }
    }

    private static bool ParentWaitsForInstaller(IResource parent, JavaScriptInstallerResource installer) =>
        parent.Annotations.OfType<WaitAnnotation>().Any(w => w.Resource == installer);

    private static Task<ExecuteCommandResult> ExecuteCommandWithExecutionContextAsync(
        Func<Task<ExecuteCommandResult>> executeCommand,
        ExecutionContext? executionContext)
    {
        if (executionContext is null)
        {
            return executeCommand();
        }

        Task<ExecuteCommandResult>? commandTask = null;
        ExecutionContext.Run(executionContext, _ => commandTask = executeCommand(), null);
        return commandTask ?? throw new InvalidOperationException("The resource start command did not return a task.");
    }

    private static bool ShouldDeferInstallerWithParent(IResource parent, JavaScriptInstallerResource installer) =>
        parent.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _) &&
        ParentWaitsForInstaller(parent, installer) &&
        !installer.TryGetLastAnnotation<ExplicitStartupAnnotation>(out _);

    // Marks an installer that was made explicit-start only because its explicit-start parent waits for it.
    private sealed class InstallerDeferredWithParentAnnotation : IResourceAnnotation;

    private static void DisableExistingInstaller<TResource>(IResourceBuilder<TResource> resource) where TResource : JavaScriptAppResource
    {
        if (!resource.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            return;
        }

        var installerName = $"{resource.Resource.Name}-installer";
        resource.ApplicationBuilder.TryCreateResourceBuilder<JavaScriptInstallerResource>(installerName, out var existingResource);
        if (existingResource is not null)
        {
            DisableInstaller(resource, existingResource);
        }
    }

    private static void DisableInstaller<TResource>(IResourceBuilder<TResource> resource, IResourceBuilder<JavaScriptInstallerResource> installer) where TResource : JavaScriptAppResource
    {
        resource.Resource.Annotations.OfType<WaitAnnotation>()
            .Where(w => w.Resource == installer.Resource)
            .ToList()
            .ForEach(w => resource.Resource.Annotations.Remove(w));

        installer.WithExplicitStart();
    }

    private static void EnableInstaller<TResource>(IResourceBuilder<TResource> resource, IResourceBuilder<JavaScriptInstallerResource> installer) where TResource : JavaScriptAppResource
    {
        // Undo WithExplicitStart so the installer starts automatically again.
        installer.Resource.Annotations.OfType<ExplicitStartupAnnotation>()
            .ToList()
            .ForEach(a => installer.Resource.Annotations.Remove(a));

        // WaitForCompletion adds a new WaitAnnotation each time, so only restore the relationship when the
        // previous disable removed it.
        if (!resource.Resource.Annotations.OfType<WaitAnnotation>().Any(w => w.Resource == installer.Resource))
        {
            resource.WaitForCompletion(installer);
        }
    }

    /// <summary>
    /// Adds a Yarn workspace to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workingDirectory">The working directory of the workspace.</param>
    /// <returns>A resource builder for the Yarn workspace.</returns>
    [AspireExport]
    public static IResourceBuilder<YarnWorkspaceResource> AddYarnWorkspace(this IDistributedApplicationBuilder builder, [ResourceName] string name, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        workingDirectory = Path.GetFullPath(workingDirectory, builder.AppHostDirectory);
        var resource = new YarnWorkspaceResource(name, workingDirectory);

        return builder.AddResource(resource)
            .WithYarnWorkspaceDefaults();
    }

    /// <summary>
    /// Adds a pnpm workspace to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workingDirectory">The working directory of the workspace.</param>
    /// <returns>A resource builder for the pnpm workspace.</returns>
    [AspireExport]
    public static IResourceBuilder<PnpmWorkspaceResource> AddPnpmWorkspace(this IDistributedApplicationBuilder builder, [ResourceName] string name, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        workingDirectory = Path.GetFullPath(workingDirectory, builder.AppHostDirectory);
        var resource = new PnpmWorkspaceResource(name, workingDirectory);

        return builder.AddResource(resource)
            .WithPnpmWorkspaceDefaults();
    }

    /// <summary>
    /// Adds an npm workspace to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workingDirectory">The working directory of the workspace.</param>
    /// <returns>A resource builder for the npm workspace.</returns>
    [AspireExport]
    public static IResourceBuilder<NpmWorkspaceResource> AddNpmWorkspace(this IDistributedApplicationBuilder builder, [ResourceName] string name, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        workingDirectory = Path.GetFullPath(workingDirectory, builder.AppHostDirectory);
        var resource = new NpmWorkspaceResource(name, workingDirectory);

        return builder.AddResource(resource)
            .WithNpmWorkspaceDefaults();
    }

    /// <summary>
    /// Adds a Bun workspace to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workingDirectory">The working directory of the workspace.</param>
    /// <returns>A resource builder for the Bun workspace.</returns>
    [AspireExport]
    public static IResourceBuilder<BunWorkspaceResource> AddBunWorkspace(this IDistributedApplicationBuilder builder, [ResourceName] string name, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        workingDirectory = Path.GetFullPath(workingDirectory, builder.AppHostDirectory);
        var resource = new BunWorkspaceResource(name, workingDirectory);

        return builder.AddResource(resource)
            .WithBunWorkspaceDefaults();
    }

    private static IResourceBuilder<NpmWorkspaceResource> WithNpmWorkspaceDefaults(this IResourceBuilder<NpmWorkspaceResource> builder)
    {
        var workingDirectory = builder.Resource.WorkingDirectory;

        // npm uses `npm ci` for reproducible installs when a package-lock.json is present in publish mode;
        // otherwise it falls back to `npm install` (matching the per-app WithNpm default).
        var installCommand = builder.ApplicationBuilder.ExecutionContext.IsPublishMode &&
            File.Exists(Path.Combine(workingDirectory, "package-lock.json"))
                ? "ci"
                : "install";

        var packageManager = new JavaScriptPackageManagerAnnotation("npm", runScriptCommand: "run", cacheMount: "/root/.npm")
        {
            PackageFilesPatterns = { new CopyFilePattern("package*.json", "./") },
        };

        // Add package.json files from workspace packages so the lockfile matches during install
        ApplyWorkspaceManifestLayer(builder.Resource, packageManager);

        builder
            .WithAnnotation(packageManager)
            // ProductionInstallArgs mirrors the per-app WithNpm default so a workspace member can be
            // published with PublishAsPackageScript (the prod-deps stage requires it). See WithNpm.
            .WithAnnotation(new JavaScriptInstallCommandAnnotation([installCommand]) { ProductionInstallArgs = "--omit=dev" })
            .WithRequiredCommand("npm", "https://docs.npmjs.com/downloading-and-installing-node-js-and-npm");

        AddWorkspaceInstaller(builder);
        return builder;
    }

    private static IResourceBuilder<BunWorkspaceResource> WithBunWorkspaceDefaults(this IResourceBuilder<BunWorkspaceResource> builder)
    {
        var workingDirectory = builder.Resource.WorkingDirectory;
        var hasBunLock = File.Exists(Path.Combine(workingDirectory, "bun.lock")) ||
            File.Exists(Path.Combine(workingDirectory, "bun.lockb"));

        // Use --frozen-lockfile in publish mode when a lockfile is present so the install is reproducible.
        string[] installArgs = builder.ApplicationBuilder.ExecutionContext.IsPublishMode && hasBunLock
            ? ["--frozen-lockfile"]
            : [];

        var packageFilesSourcePattern = "package.json";
        if (File.Exists(Path.Combine(workingDirectory, "bun.lock")))
        {
            packageFilesSourcePattern += " bun.lock";
        }
        if (File.Exists(Path.Combine(workingDirectory, "bun.lockb")))
        {
            packageFilesSourcePattern += " bun.lockb";
        }

        var packageManager = new JavaScriptPackageManagerAnnotation("bun", runScriptCommand: "run", cacheMount: "/root/.bun/install/cache")
        {
            PackageFilesPatterns = { new CopyFilePattern(packageFilesSourcePattern, "./") },
            // bun supports passing script flags without the `--` separator.
            CommandSeparator = null,
            ResolvePackageScriptRuntimeImage = buildImage => buildImage,
        };

        // Add package.json files from workspace packages so the lockfile matches during install
        ApplyWorkspaceManifestLayer(builder.Resource, packageManager);

        builder
            .WithAnnotation(packageManager)
            // ProductionInstallArgs mirrors the per-app WithBun default so a workspace member can be
            // published with PublishAsPackageScript (the prod-deps stage requires it). See WithBun.
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs]) { ProductionInstallArgs = "--production" })
            .WithRequiredCommand("bun", "https://bun.sh/docs/installation");

        if (!builder.Resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out _))
        {
            // bun is not available in the default Node.js base images used for publish-mode Dockerfile generation.
            // We override the build image so that the install and build steps can execute with bun.
            builder.WithAnnotation(new DockerfileBaseImageAnnotation
            {
                // Use a constant major version tag to keep builds deterministic.
                BuildImage = "oven/bun:1",
            });
        }

        AddWorkspaceInstaller(builder);
        return builder;
    }

    private static IResourceBuilder<YarnWorkspaceResource> WithYarnWorkspaceDefaults(this IResourceBuilder<YarnWorkspaceResource> builder)
    {
        var workingDirectory = builder.Resource.WorkingDirectory;
        var hasYarnLock = File.Exists(Path.Combine(workingDirectory, "yarn.lock"));
        var hasYarnrc = File.Exists(Path.Combine(workingDirectory, ".yarnrc.yml"));
        var hasYarnBerryDir = Directory.Exists(Path.Combine(workingDirectory, ".yarn"));
        var hasYarnBerry = hasYarnrc || hasYarnBerryDir;

        var installArgs = GetDefaultYarnInstallArgs(builder, hasYarnLock, hasYarnBerry);

        var hasPnP = File.Exists(Path.Combine(workingDirectory, ".pnp.cjs"));
        var cacheMount = hasYarnBerry ? ".yarn/cache" : "/root/.cache/yarn";
        var packageManager = new JavaScriptPackageManagerAnnotation("yarn", runScriptCommand: "run", cacheMount)
        {
            CommandSeparator = null,
            InitializeDockerBuildStage = stage => stage.Run("corepack enable yarn"),
            // Yarn PnP generates .pnp.cjs with absolute paths during install. The subsequent
            // COPY . . overwrites it with the host version (which has wrong paths for Docker).
            // Re-running install after source copy regenerates .pnp.cjs with correct container paths.
            FinalizeDockerBuildStage = hasPnP
                ? (stage, resource) => stage.RunPackageManagerCommand(resource, "yarn install", cacheMount)
                : null,
            UsesYarnPnP = hasPnP,
        };
        var packageFilesSourcePattern = "package.json";
        if (hasYarnLock)
        {
            packageFilesSourcePattern += " yarn.lock";
        }
        if (hasYarnrc)
        {
            packageFilesSourcePattern += " .yarnrc.yml";
        }
        packageManager.PackageFilesPatterns.Add(new CopyFilePattern(packageFilesSourcePattern, "./"));

        if (hasYarnBerryDir)
        {
            packageManager.PackageFilesPatterns.Add(new CopyFilePattern(".yarn", "./.yarn"));
        }

        // Add package.json files from workspace packages so the lockfile matches during install
        ApplyWorkspaceManifestLayer(builder.Resource, packageManager);

        builder
            .WithAnnotation(packageManager)
            // ProductionInstallArgs mirrors the per-app WithYarn default so a workspace member can be
            // published with PublishAsPackageScript (the prod-deps stage requires it). See WithYarn.
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs]) { ProductionInstallArgs = "--production" })
            .WithRequiredCommand("yarn", "https://yarnpkg.com/getting-started/install");

        AddWorkspaceInstaller(builder);
        return builder;
    }

    private static IResourceBuilder<PnpmWorkspaceResource> WithPnpmWorkspaceDefaults(this IResourceBuilder<PnpmWorkspaceResource> builder)
    {
        var workingDirectory = builder.Resource.WorkingDirectory;
        var hasPnpmLock = File.Exists(Path.Combine(workingDirectory, "pnpm-lock.yaml"));
        var hasPnpmWorkspaceYaml = File.Exists(Path.Combine(workingDirectory, "pnpm-workspace.yaml"));

        var installArgs = GetDefaultPnpmInstallArgs(builder, hasPnpmLock);

        var packageFilesSourcePattern = "package.json";
        if (hasPnpmLock)
        {
            packageFilesSourcePattern += " pnpm-lock.yaml";
        }
        if (hasPnpmWorkspaceYaml)
        {
            packageFilesSourcePattern += " pnpm-workspace.yaml";
        }

        var packageManager = new JavaScriptPackageManagerAnnotation("pnpm", runScriptCommand: "run", cacheMount: "/pnpm/store")
        {
            PackageFilesPatterns = { new CopyFilePattern(packageFilesSourcePattern, "./") },
            CommandSeparator = null,
            InitializeDockerBuildStage = stage => stage.Run("corepack enable pnpm"),
            // PublishAsPackageScript runtime images (node:*-alpine) have no pnpm, but the entrypoint runs
            // `pnpm run <script>`. Enable pnpm during the image build so the first container start does not
            // try to download it. Mirrors the per-app WithPnpm default.
            InitializeDockerRuntimeStage = stage => stage.Run("corepack enable pnpm && pnpm --version"),
        };

        // Add package.json files from workspace packages so the lockfile matches during install
        ApplyWorkspaceManifestLayer(builder.Resource, packageManager);

        builder
            .WithAnnotation(packageManager)
            // ProductionInstallArgs mirrors the per-app WithPnpm default so a workspace member can be
            // published with PublishAsPackageScript (the prod-deps stage requires it). See WithPnpm.
            .WithAnnotation(new JavaScriptInstallCommandAnnotation(["install", .. installArgs]) { ProductionInstallArgs = "--prod" })
            .WithRequiredCommand("pnpm", "https://pnpm.io/installation");

        AddWorkspaceInstaller(builder);
        return builder;
    }

    private static void AddWorkspaceInstaller<TResource>(IResourceBuilder<TResource> workspace) where TResource : JavaScriptWorkspaceResource
    {
        if (workspace.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            var installerName = $"{workspace.Resource.Name}-installer";
            var installer = new JavaScriptInstallerResource(installerName, workspace.Resource.WorkingDirectory);
            var installerBuilder = workspace.ApplicationBuilder.AddResource(installer)
                .WithParentRelationship(workspace.Resource)
                .ExcludeFromManifest()
                .WithCertificateTrustScope(CertificateTrustScope.None)
                .WithHiddenOnCompletion();

            workspace.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((evt, _) =>
            {
                // Validate the workspace configuration once at install start. Multiple member apps share
                // this single installer, so the validator's per-workspace idempotency guard keeps it from
                // re-running. Run mode never reaches the publish Dockerfile callbacks, so this is the only
                // place the aggregated diagnostics surface for `aspire run`.
                var memberApps = evt.Model.Resources
                    .OfType<JavaScriptAppResource>()
                    .Where(r => r.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var ctx) && ReferenceEquals(ctx.Workspace, workspace.Resource))
                    .ToArray();
                WorkspaceConfigurationValidator.Validate(workspace.Resource, memberApps, isPublishMode: false);

                if (!workspace.Resource.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager) ||
                    !workspace.Resource.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCommand))
                {
                    throw new InvalidOperationException("JavaScriptPackageManagerAnnotation and JavaScriptInstallCommandAnnotation are required when installing packages.");
                }

                installerBuilder
                    .WithCommand(packageManager.ExecutableName)
                    .WithWorkingDirectory(workspace.Resource.WorkingDirectory)
                    .WithArgs(installCommand.Args);

                return Task.CompletedTask;
            });

            workspace.WithAnnotation(new JavaScriptPackageInstallerAnnotation(installer));
        }
    }

    /// <summary>
    /// Adds a JavaScript application to a workspace. Reuses the same logic as
    /// <see cref="AddJavaScriptApp(IDistributedApplicationBuilder, string, string, string)"/>
    /// but with workspace-aware installer, run commands, and Docker build context.
    /// </summary>
    /// <typeparam name="TWorkspace">The workspace resource type.</typeparam>
    /// <param name="builder">The workspace resource builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workspaceProjectName">The name of the project in the workspace.</param>
    /// <param name="packagePath">The path to the package directory relative to the workspace root (e.g. "packages/web"). Build output and entry-point paths resolve inside this member directory. When <see langword="null"/>, it is derived from the workspace member whose package.json name matches <paramref name="workspaceProjectName"/>.</param>
    /// <param name="runScriptName">The name of the script to run. Defaults to "dev".</param>
    /// <returns>A resource builder for the JavaScript application.</returns>
    [AspireExport("addJavaScriptAppToWorkspace")]
    public static IResourceBuilder<JavaScriptAppResource> AddJavaScriptApp<TWorkspace>(
        this IResourceBuilder<TWorkspace> builder,
        [ResourceName] string name,
        string workspaceProjectName,
        string? packagePath = null,
        string runScriptName = "dev")
        where TWorkspace : JavaScriptWorkspaceResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);
        ArgumentException.ThrowIfNullOrEmpty(runScriptName);

        var workspace = builder.Resource;
        var resolvedPackagePath = ResolveWorkspacePackagePath(workspace, workspaceProjectName, packagePath);
        var appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(workspace.WorkingDirectory, resolvedPackagePath));
        var resource = new JavaScriptAppResource(name, workspace.Name, workspace.WorkingDirectory);

        ConfigureWorkspaceContext(resource, workspace, workspaceProjectName);

        // The JavaScriptWorkspaceAppPathAnnotation must be added here, eagerly, because the
        // PublishAsDockerFile callback that reads it (via GetBuildOutputPath) runs later and
        // deferred; without the annotation in place the member's build-output/entry-point paths
        // would resolve at the workspace root instead of inside this package directory.
        ConfigureWorkspaceAppPath(resource, appDirectory, resolvedPackagePath);

        var resourceBuilder = builder.ApplicationBuilder
            .CreateDefaultJavaScriptAppBuilder(resource, appDirectory, runScriptName)
            .WithParentRelationship(workspace);

        WireUpWorkspaceInstaller(builder, resourceBuilder);

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a Vite application to a workspace. Reuses the same logic as
    /// <see cref="AddViteApp(IDistributedApplicationBuilder, string, string, string)"/>
    /// but with workspace-aware installer, run commands, and Docker build context.
    /// </summary>
    /// <typeparam name="TWorkspace">The workspace resource type.</typeparam>
    /// <param name="builder">The workspace resource builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workspaceProjectName">The name of the project in the workspace.</param>
    /// <param name="packagePath">The path to the package directory relative to the workspace root (e.g. "packages/web"). Used for Vite config resolution. When <see langword="null"/>, it is derived from the workspace member whose package.json name matches <paramref name="workspaceProjectName"/>.</param>
    /// <param name="runScriptName">The name of the script to run. Defaults to "dev".</param>
    /// <returns>A resource builder for the Vite application.</returns>
    [AspireExport("addViteAppToWorkspace")]
    public static IResourceBuilder<ViteAppResource> AddViteApp<TWorkspace>(
        this IResourceBuilder<TWorkspace> builder,
        [ ResourceName] string name,
        string workspaceProjectName,
        string? packagePath = null,
        string runScriptName = "dev")
        where TWorkspace : JavaScriptWorkspaceResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);

        var workspace = builder.Resource;
        var resolvedPackagePath = ResolveWorkspacePackagePath(workspace, workspaceProjectName, packagePath);
        var appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(workspace.WorkingDirectory, resolvedPackagePath));
        var resource = new ViteAppResource(name, workspace.Name, workspace.WorkingDirectory);

        ConfigureWorkspaceContext(resource, workspace, workspaceProjectName);
        ConfigureWorkspaceAppPath(resource, appDirectory, resolvedPackagePath);

        var resourceBuilder = builder.ApplicationBuilder
            .CreateViteAppBuilder(resource, appDirectory, runScriptName)
            .WithParentRelationship(workspace);

        WireUpWorkspaceInstaller(builder, resourceBuilder);

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a Next.js application to a workspace. Reuses the same logic as
    /// <see cref="AddNextJsApp(IDistributedApplicationBuilder, string, string, string)"/>
    /// but with workspace-aware installer, run commands, and Docker build context.
    /// </summary>
    /// <typeparam name="TWorkspace">The workspace resource type.</typeparam>
    /// <param name="builder">The workspace resource builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workspaceProjectName">The name of the project in the workspace.</param>
    /// <param name="packagePath">The path to the package directory relative to the workspace root (e.g. "packages/web"). Used for Next.js config resolution. When <see langword="null"/>, it is derived from the workspace member whose package.json name matches <paramref name="workspaceProjectName"/>.</param>
    /// <param name="runScriptName">The name of the script to run. Defaults to "dev".</param>
    /// <returns>A resource builder for the Next.js application.</returns>
    [AspireExport("addNextJsAppToWorkspace")]
    public static IResourceBuilder<NextJsAppResource> AddNextJsApp<TWorkspace>(
        this IResourceBuilder<TWorkspace> builder,
        [ResourceName] string name,
        string workspaceProjectName,
        string? packagePath = null,
        string runScriptName = "dev")
        where TWorkspace : JavaScriptWorkspaceResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);

        var workspace = builder.Resource;
        var resolvedPackagePath = ResolveWorkspacePackagePath(workspace, workspaceProjectName, packagePath);
        var appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(workspace.WorkingDirectory, resolvedPackagePath));
        var resource = new NextJsAppResource(name, workspace.Name, workspace.WorkingDirectory);

        ConfigureWorkspaceContext(resource, workspace, workspaceProjectName);
        ConfigureWorkspaceAppPath(resource, appDirectory, resolvedPackagePath);

        var resourceBuilder = builder.ApplicationBuilder
            .CreateNextJsAppBuilder(resource, appDirectory, runScriptName)
            .WithParentRelationship(workspace);

        WireUpWorkspaceInstaller(builder, resourceBuilder);

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a Node.js application to a workspace. In development mode, the app runs via the workspace
    /// package manager. In publish mode, the build uses the workspace package manager but the runtime
    /// entry point is <c>node scriptPath</c>.
    /// </summary>
    /// <typeparam name="TWorkspace">The workspace resource type.</typeparam>
    /// <param name="builder">The workspace resource builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workspaceProjectName">The name of the project in the workspace.</param>
    /// <param name="scriptPath">The path to the script relative to the app directory to run in production.</param>
    /// <param name="packagePath">The path to the app package relative to the workspace root. When <see langword="null"/>, it is derived from the workspace member whose package.json name matches <paramref name="workspaceProjectName"/>.</param>
    /// <param name="runScriptName">The name of the script to run in development. Defaults to "dev".</param>
    /// <returns>A resource builder for the Node.js application.</returns>
    [AspireExport("addNodeAppToWorkspace")]
    public static IResourceBuilder<NodeAppResource> AddNodeApp<TWorkspace>(
        this IResourceBuilder<TWorkspace> builder,
        [ResourceName] string name,
        string workspaceProjectName,
        string scriptPath,
        string? packagePath = null,
        string runScriptName = "dev")
        where TWorkspace : JavaScriptWorkspaceResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        var workspace = builder.Resource;
        var resolvedPackagePath = ResolveWorkspacePackagePath(workspace, workspaceProjectName, packagePath);
        var appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(workspace.WorkingDirectory, resolvedPackagePath));
        var resource = new NodeAppResource(name, "node", workspace.WorkingDirectory);

        // Add workspace context annotation BEFORE any setup so AddInstaller skips per-app installer
        ConfigureWorkspaceContext(resource, workspace, workspaceProjectName);
        ConfigureWorkspaceAppPath(resource, appDirectory, resolvedPackagePath);

        var resourceBuilder = builder.ApplicationBuilder
            .CreateNodeAppBuilder(resource, scriptPath)
            .WithParentRelationship(workspace)
            .WithRunScript(runScriptName);

        WireUpWorkspaceInstaller(builder, resourceBuilder);

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a Bun application to a workspace. In development mode, the app runs via the workspace
    /// package manager. In publish mode, the build uses the workspace package manager but the runtime
    /// entry point is <c>bun scriptPath</c> resolved inside the member's package directory.
    /// </summary>
    /// <typeparam name="TWorkspace">The workspace resource type.</typeparam>
    /// <param name="builder">The workspace resource builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="workspaceProjectName">The name of the project in the workspace.</param>
    /// <param name="scriptPath">The path to the script (for example <c>server.ts</c>) relative to the app directory to run in production.</param>
    /// <param name="packagePath">The path to the app package relative to the workspace root. When <see langword="null"/>, it is derived from the workspace member whose package.json name matches <paramref name="workspaceProjectName"/>.</param>
    /// <param name="runScriptName">The name of the script to run in development. Defaults to "dev".</param>
    /// <returns>A resource builder for the Bun application.</returns>
    [AspireExport("addBunAppToWorkspace")]
    public static IResourceBuilder<BunAppResource> AddBunApp<TWorkspace>(
        this IResourceBuilder<TWorkspace> builder,
        [ResourceName] string name,
        string workspaceProjectName,
        string scriptPath,
        string? packagePath = null,
        string runScriptName = "dev")
        where TWorkspace : JavaScriptWorkspaceResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workspaceProjectName);
        ArgumentException.ThrowIfNullOrEmpty(scriptPath);

        var workspace = builder.Resource;
        var resolvedPackagePath = ResolveWorkspacePackagePath(workspace, workspaceProjectName, packagePath);
        var appDirectory = PathNormalizer.NormalizePathForCurrentPlatform(Path.Combine(workspace.WorkingDirectory, resolvedPackagePath));
        var resource = new BunAppResource(name, "bun", workspace.WorkingDirectory);

        // Add workspace context annotation BEFORE any setup so AddInstaller skips per-app installer
        ConfigureWorkspaceContext(resource, workspace, workspaceProjectName);
        ConfigureWorkspaceAppPath(resource, appDirectory, resolvedPackagePath);

        var resourceBuilder = builder.ApplicationBuilder
            .CreateBunAppBuilder(resource, scriptPath)
            .WithParentRelationship(workspace)
            .WithRunScript(runScriptName);

        WireUpWorkspaceInstaller(builder, resourceBuilder);

        return resourceBuilder;
    }

    /// <summary>
    /// Resolves the member package path. When the caller supplied an explicit <paramref name="packagePath"/> it
    /// is used verbatim; otherwise the path is derived from workspace discovery by matching the member whose
    /// package.json <c>name</c> equals <paramref name="workspaceProjectName"/>. Discovery is cached on the
    /// workspace resource (see <see cref="JavaScriptWorkspaceResource.GetWorkspaceInfo"/>), so this does not
    /// re-walk the filesystem when the manifest layer already ran during <c>Add*Workspace</c>.
    /// </summary>
    private static string ResolveWorkspacePackagePath(JavaScriptWorkspaceResource workspace, string workspaceProjectName, string? packagePath)
    {
        if (!string.IsNullOrEmpty(packagePath))
        {
            return packagePath;
        }

        // The package-manager annotation is added by the Add*Workspace defaults before any member app is added,
        // so it is always present here. It selects where the member declaration is read from (see GetWorkspaceInfo).
        if (!workspace.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var packageManager))
        {
            throw new InvalidOperationException(
                $"Cannot derive the package path for workspace member '{workspaceProjectName}' because workspace '{workspace.Name}' has no package manager configured. Specify the package path explicitly.");
        }

        var workspaceInfo = workspace.GetWorkspaceInfo(packageManager.ExecutableName);
        var member = workspaceInfo.Members.FirstOrDefault(m => string.Equals(m.PackageName, workspaceProjectName, StringComparison.Ordinal));
        if (member is null)
        {
            var discovered = workspaceInfo.Members.Count == 0
                ? "(none discovered)"
                : string.Join(", ", workspaceInfo.Members.Select(m => m.PackageName));
            throw new InvalidOperationException(
                $"Could not find a workspace member named '{workspaceProjectName}' in workspace '{workspace.Name}'. " +
                $"Specify the package path explicitly, or use one of the discovered members: {discovered}.");
        }

        return member.RelativeDir;
    }

    private static void ConfigureWorkspaceContext<TResource>(TResource resource, JavaScriptWorkspaceResource workspace, string workspaceProjectName)
        where TResource : JavaScriptAppResource
    {
        resource.Annotations.Add(new JavaScriptWorkspaceContextAnnotation(workspace, workspaceProjectName));

        // Copy package manager annotation from workspace to app resource
        if (workspace.TryGetLastAnnotation<JavaScriptPackageManagerAnnotation>(out var pm))
        {
            resource.Annotations.Add(pm);
        }

        // Copy install command annotation from workspace to app resource (used in Docker build)
        if (workspace.TryGetLastAnnotation<JavaScriptInstallCommandAnnotation>(out var installCmd))
        {
            resource.Annotations.Add(installCmd);
        }

        // Copy the workspace's build base image to the member app, but only when the member does not
        // already have one. The publish Dockerfile is generated from the MEMBER resource's
        // DockerfileBaseImageAnnotation, so without this a bun workspace member would build on the
        // default node:* image (which has no bun binary) and the install/build steps would fail.
        // This must run before the deferred WithDockerfileBuilder callback reads the annotation.
        if (!resource.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out _) &&
            workspace.TryGetLastAnnotation<DockerfileBaseImageAnnotation>(out var baseImage))
        {
            resource.Annotations.Add(baseImage);
        }
    }

    private static void ConfigureWorkspaceAppPath<TResource>(TResource resource, string appDirectory, string packagePath)
        where TResource : JavaScriptAppResource
    {
        resource.Annotations.Add(new JavaScriptWorkspaceAppPathAnnotation(appDirectory, NormalizeRelativePath(packagePath)));
    }

    private static void WireUpWorkspaceInstaller<TWorkspace, TResource>(
        IResourceBuilder<TWorkspace> workspaceBuilder,
        IResourceBuilder<TResource> appBuilder)
        where TWorkspace : JavaScriptWorkspaceResource
        where TResource : JavaScriptAppResource
    {
        var workspace = workspaceBuilder.Resource;
        if (workspace.TryGetLastAnnotation<JavaScriptPackageInstallerAnnotation>(out var installerAnnotation))
        {
            appBuilder.WaitForCompletion(workspaceBuilder.ApplicationBuilder.CreateResourceBuilder(installerAnnotation.Resource));
        }
    }

    /// <summary>
    /// Discovers workspace manifest files (lockfiles, root configs) plus every member's package.json
    /// and adds them as copy patterns to the Dockerfile manifest layer so that the build environment
    /// matches the workspace configuration during install.
    /// </summary>
    private static void ApplyWorkspaceManifestLayer(JavaScriptWorkspaceResource workspace, JavaScriptPackageManagerAnnotation packageManager)
    {
        // Discover once and cache on the resource so the validator (run at publish/install start)
        // reads the same member set instead of walking the filesystem a second time.
        var workspaceInfo = workspace.GetWorkspaceInfo(packageManager.ExecutableName);

        // The package-manager defaults already seed a copy pattern for the root manifests
        // (e.g. npm's "package*.json", pnpm's "package.json pnpm-lock.yaml pnpm-workspace.yaml").
        // Re-adding those exact files would emit redundant COPY lines, so skip any root file/dir
        // already covered by an existing pattern. The member package.json files added last are never
        // covered by the defaults — they are the whole reason this manifest layer exists.
        var existingSourceTokens = packageManager.PackageFilesPatterns
            .SelectMany(p => p.Source.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

        foreach (var file in workspaceInfo.RootFiles)
        {
            if (IsCoveredBySourceToken(existingSourceTokens, file))
            {
                continue;
            }

            // .npmrc is copied through a single-file glob: a COPY whose wildcard matches nothing is a no-op
            // in BuildKit, so a user-authored .dockerignore that keeps .npmrc out of the build context (for
            // example because it holds a local token) does not fail the build with "not found".
            packageManager.PackageFilesPatterns.Add(string.Equals(file, ".npmrc", StringComparison.Ordinal)
                ? new CopyFilePattern(".npmr[c]", "./")
                : new CopyFilePattern(file, $"./{file}"));
        }
        foreach (var dir in workspaceInfo.RootDirs)
        {
            if (!IsCoveredBySourceToken(existingSourceTokens, dir))
            {
                packageManager.PackageFilesPatterns.Add(new CopyFilePattern(dir, $"./{dir}/"));
            }
        }

        foreach (var dir in workspaceInfo.WorkspaceDirs)
        {
            packageManager.PackageFilesPatterns.Add(new CopyFilePattern($"{dir}/package.json", $"./{dir}/package.json"));
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidate"/> (a root-level file or directory
    /// name) is already copied by one of the existing pattern source tokens. Tokens are either literal
    /// names or the single-<c>*</c> glob the npm default uses (<c>package*.json</c>).
    /// </summary>
    /// <remarks>
    /// Matching mirrors Docker COPY / Go <c>filepath.Match</c> semantics where <c>*</c> does NOT cross a
    /// <c>/</c>: that is critical so a root glob like <c>package*.json</c> is never treated as covering a
    /// member manifest such as <c>packages/api/package.json</c> (which would silently drop it from the
    /// cache-stable layer). Any shape we don't model returns <see langword="false"/>, erring toward an
    /// explicit (harmless) COPY rather than dropping a file.
    /// </remarks>
    private static bool IsCoveredBySourceToken(IReadOnlyList<string> sourceTokens, string candidate)
    {
        foreach (var token in sourceTokens)
        {
            if (string.Equals(token, candidate, StringComparison.Ordinal))
            {
                return true;
            }

            var starIndex = token.IndexOf('*', StringComparison.Ordinal);
            if (starIndex < 0 || token.IndexOf('*', starIndex + 1) >= 0)
            {
                // No star, or more than one star: not a shape we evaluate.
                continue;
            }

            var prefix = token[..starIndex];
            var suffix = token[(starIndex + 1)..];
            if (candidate.Length < prefix.Length + suffix.Length ||
                !candidate.StartsWith(prefix, StringComparison.Ordinal) ||
                !candidate.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            // The span the '*' stands in for must not cross a directory separator.
            var middle = candidate[prefix.Length..(candidate.Length - suffix.Length)];
            if (!middle.Contains('/'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs the aggregated workspace configuration validator for <paramref name="resource"/> when it is a
    /// workspace member. Resolves the workspace from the context annotation and the sibling member apps
    /// from the application model, then defers to <see cref="WorkspaceConfigurationValidator"/> (which is
    /// idempotent per workspace). No-op for non-workspace resources.
    /// </summary>
    private static void ValidateWorkspaceConfiguration(JavaScriptAppResource resource, IServiceProvider services, bool isPublishMode)
    {
        if (!resource.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var context))
        {
            return;
        }

        var workspace = context.Workspace;
        var appModel = services.GetService<DistributedApplicationModel>();

        // All member apps point at the same workspace via the context annotation. We validate them
        // together so the user sees every problem (typos, missing scripts) in one aggregated message.
        // Select members by annotation on any resource type: in publish mode PublishAsDockerFile removes
        // each JavaScriptAppResource from the model and adds a container resource that shares its
        // annotation collection, so filtering on JavaScriptAppResource would find no members.
        IReadOnlyList<IResource> memberApps = appModel is null
            ? [resource]
            : appModel.Resources
                .Where(r => r.TryGetLastAnnotation<JavaScriptWorkspaceContextAnnotation>(out var ctx) && ReferenceEquals(ctx.Workspace, workspace))
                .ToArray();

        WorkspaceConfigurationValidator.Validate(workspace, memberApps, isPublishMode);
    }

    private static string GetDefaultBaseImage(string appDirectory, string defaultSuffix, IServiceProvider serviceProvider, string? workspaceRoot = null)
    {
        var logger = serviceProvider.GetService<ILogger<JavaScriptAppResource>>() ?? NullLogger<JavaScriptAppResource>.Instance;

        // For workspace members the Node version is commonly pinned at the monorepo root rather than per-app, so the resolver inspects the workspace root first and
        // lets an explicit per-app pin still win. The resolver guards root == appDirectory internally.
        var nodeVersion = NodeVersionResolver.ResolveNodeVersion(appDirectory, logger, workspaceRoot);
        return $"node:{nodeVersion}-{defaultSuffix}";
    }

    private static string GetContainerFilesSourcePath(string outputPath)
    {
        var normalizedPath = NormalizeRelativePath(outputPath);
        return string.IsNullOrEmpty(normalizedPath) || normalizedPath == "."
            ? "/app"
            : $"/app/{normalizedPath}";
    }

    private static string GetBuildOutputPath(IResource resource, string outputPath)
    {
        var normalizedOutputPath = NormalizeRelativePath(outputPath);

        if (!resource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var workspaceAppPath) ||
            string.IsNullOrEmpty(workspaceAppPath.PackagePath) ||
            workspaceAppPath.PackagePath == ".")
        {
            return GetContainerFilesSourcePath(normalizedOutputPath);
        }

        var packageRelativeOutputPath = string.IsNullOrEmpty(normalizedOutputPath) || normalizedOutputPath == "."
            ? workspaceAppPath.PackagePath
            : $"{workspaceAppPath.PackagePath}/{normalizedOutputPath}";

        return GetContainerFilesSourcePath(packageRelativeOutputPath);
    }

    // Re-points the integration-owned ContainerFilesSourceAnnotation at the build-output path resolved
    // from the (possibly workspace-scoped) package directory. Called from the Dockerfile callback
    // so the SourcePath a consuming resource copies FROM always equals the runtime stage's CopyFrom
    // source — and stays correct regardless of the order PublishAs* and workspace config ran in.
    // Only the annotation the integration added (tracked by JavaScriptDefaultContainerFilesSourceAnnotation)
    // is touched: caller-supplied sources (e.g. ClearContainerFilesSources().WithContainerFilesSource("/app/build"))
    // are left exactly as configured.
    private static void ResolveWorkspaceAwareContainerFilesSource(IResource resource, string outputPath)
    {
        // The default source may have been removed (e.g. PublishAsPackageScript or the caller cleared it);
        // in that case there is nothing integration-owned left to re-point and no source should be added.
        if (!resource.TryGetLastAnnotation<JavaScriptDefaultContainerFilesSourceAnnotation>(out var defaultSource))
        {
            return;
        }

        var index = resource.Annotations.IndexOf(defaultSource.Source);
        if (index < 0)
        {
            return;
        }

        var resolvedSource = new ContainerFilesSourceAnnotation { SourcePath = GetBuildOutputPath(resource, outputPath) };
        resource.Annotations[index] = resolvedSource;
        defaultSource.Source = resolvedSource;
    }

    // Adds the integration-owned build-output container-files source and records which annotation
    // instance it is, so ResolveWorkspaceAwareContainerFilesSource can later re-resolve only this one.
    private static void AddDefaultContainerFilesSource(IResource resource, string sourcePath)
    {
        var source = new ContainerFilesSourceAnnotation { SourcePath = sourcePath };
        resource.Annotations.Add(source);

        if (resource.TryGetLastAnnotation<JavaScriptDefaultContainerFilesSourceAnnotation>(out var defaultSource))
        {
            defaultSource.Source = source;
        }
        else
        {
            resource.Annotations.Add(new JavaScriptDefaultContainerFilesSourceAnnotation(source));
        }
    }

    /// <summary>
    /// Returns the member's package path relative to the workspace root (e.g. <c>packages/web</c>) when the
    /// resource is a workspace member below the root, or <see langword="null"/> for a non-workspace app or a
    /// member that is the workspace root itself (package path <c>"."</c>).
    /// </summary>
    private static string? GetNestedWorkspacePackagePath(IResource resource)
        => resource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var workspaceAppPath) &&
           !string.IsNullOrEmpty(workspaceAppPath.PackagePath) &&
           workspaceAppPath.PackagePath != "."
            ? workspaceAppPath.PackagePath
            : null;

    /// <summary>
    /// Adds the Next.js standalone runtime stage for a workspace member below the workspace root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Docker context is the workspace root, so the member is built in <c>/app/&lt;member&gt;</c> and Next
    /// writes its output to <c>/app/&lt;member&gt;/.next</c>. In a workspace, Next traces files from the
    /// workspace root (inferred from the lockfile, or set with <c>outputFileTracingRoot</c>) because the
    /// member's dependencies, including <c>next</c> itself, live outside the member directory. The
    /// standalone output then mirrors the workspace layout:
    /// </para>
    /// <code>
    ///   packages/web/.next/standalone/
    ///     node_modules/            traced dependencies
    ///     packages/web/server.js   the entry point, NOT standalone/server.js
    ///     packages/web/.next/      server output
    /// </code>
    /// <para>
    /// Observed with Next 16.5 and pnpm 10; tracing from the member directory instead fails the build there
    /// ("Could not find the Next.js package"). As with a single app, <c>public</c> and <c>.next/static</c>
    /// are not part of the standalone output and are copied next to the nested <c>server.js</c>, which
    /// serves them. This is the documented monorepo shape:
    /// https://turborepo.com/docs/guides/tools/docker and
    /// https://nextjs.org/docs/app/api-reference/config/next-config-js/output#caveats
    /// </para>
    /// </remarks>
    private static void AddNestedWorkspaceNextStandaloneRuntimeStage(DockerfileBuilder builder, string runtimeImage, string memberPath)
    {
        builder
            .From(runtimeImage, "runtime")
            .WorkDir("/app")
            .Env("NODE_ENV", "production")
            // The standalone COPY creates <member>/.next owned by node, so the prerender cache stays writable
            // without the separate mkdir/chown the single-app layout needs.
            .CopyFrom("build", $"/app/{memberPath}/.next/standalone", "./", "node:node")
            .CopyFrom("build", $"/app/{memberPath}/.next/static", $"./{memberPath}/.next/static", "node:node")
            .CopyFrom("build", $"/app/{memberPath}/public", $"./{memberPath}/public", "node:node")
            .User("node")
            .Entrypoint(["node", $"{memberPath}/server.js"]);
    }

    private static string GetPublishedEntryPoint(IResource resource, string entryPoint)
    {
        var normalizedEntryPoint = NormalizeRelativePath(entryPoint);

        if (!resource.TryGetLastAnnotation<JavaScriptWorkspaceAppPathAnnotation>(out var workspaceAppPath) ||
            string.IsNullOrEmpty(workspaceAppPath.PackagePath) ||
            workspaceAppPath.PackagePath == ".")
        {
            return normalizedEntryPoint;
        }

        return NormalizeRelativePath($"{workspaceAppPath.PackagePath}/{normalizedEntryPoint}");
    }

    private static readonly string[] s_nextConfigFileNames = ["next.config.ts", "next.config.js", "next.config.mjs"];

    /// <summary>
    /// Builds a service discovery URL for the given resource, preferring HTTPS when available.
    /// Mirrors the logic in <c>YarpCluster.BuildEndpointUri</c>.
    /// </summary>
    private static string BuildServiceDiscoveryUrl(IResourceWithServiceDiscovery resource)
    {
        var endpoints = resource.GetEndpoints();
        var hasHttpsEndpoint = endpoints.Any(e => e.Exists && e.IsHttps);
        var hasHttpEndpoint = endpoints.Any(e => e.Exists && e.IsHttp);

        var scheme = (hasHttpsEndpoint, hasHttpEndpoint) switch
        {
            (true, true) => "https+http",
            (true, false) => "https",
            (false, true) => "http",
            _ => throw new ArgumentException("Cannot find a http or https endpoint for this resource.", nameof(resource))
        };

        return $"{scheme}://{resource.Name}";
    }

    /// <summary>
    /// Validates that the Next.js config file contains <c>output: "standalone"</c>.
    /// </summary>
    internal static void ValidateNextJsStandaloneOutput(string appDirectory)
    {
        foreach (var configFileName in s_nextConfigFileNames)
        {
            var configPath = Path.Combine(appDirectory, configFileName);
            if (!File.Exists(configPath))
            {
                continue;
            }

            try
            {
                var content = File.ReadAllText(configPath);

                // Check for quoted "standalone" (double or single quotes) to reduce false positives
                if (!content.Contains("\"standalone\"") && !content.Contains("'standalone'"))
                {
                    throw new InvalidOperationException(
                        $"The Next.js config file '{configFileName}' does not contain 'output: \"standalone\"'. " +
                        "AddNextJsApp requires Next.js standalone output mode to generate a working Dockerfile. " +
                        "Add 'output: \"standalone\"' to the nextConfig object in your Next.js config file.");
                }
            }
            catch (IOException)
            {
                // If we can't read the config, skip the check — the Docker build will surface the error.
            }

            return;
        }

        throw new InvalidOperationException(
            "No Next.js configuration file found. AddNextJsApp expects one of: " +
            string.Join(", ", s_nextConfigFileNames));
    }

    private static void ValidateApiPath(string apiPath)
    {
        foreach (var c in apiPath)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '/' and not '-' and not '_')
            {
                throw new ArgumentException($"The apiPath must contain only URL-safe path characters (alphanumeric, '/', '-', '_'). Invalid character: '{c}'", nameof(apiPath));
            }
        }
    }

    /// <summary>
    /// Walks up from <paramref name="startDirectory"/> to find the nearest <c>node_modules</c> directory.
    /// </summary>
    private static string? FindNearestNodeModules(string startDirectory)
    {
        var current = Path.GetFullPath(startDirectory);
        while (current is not null)
        {
            var candidate = Path.Join(current, "node_modules");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent == current)
            {
                break;
            }
            current = parent;
        }

        return null;
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalizedPath = path.Replace('\\', '/');

        if (normalizedPath.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedPath = normalizedPath[2..];
        }

        if (normalizedPath.StartsWith('/'))
        {
            throw new ArgumentException("The path must be a relative path.", nameof(path));
        }

        // Reject path traversal segments. These are virtual Docker container paths (not host
        // filesystem paths), so Path.GetFullPath cannot be used — it produces platform-specific
        // results (e.g. D:\app\dist on Windows). Segment-based validation works correctly
        // cross-platform for container paths.
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment == "..")
            {
                throw new ArgumentException("The path must not contain \"..\" segments.", nameof(path));
            }
        }

        return string.Join('/', segments);
    }

    // Tracks the ContainerFilesSourceAnnotation instance the integration added by default, so lazy
    // workspace-aware re-resolution never rewrites sources a caller configured explicitly.
    private sealed class JavaScriptDefaultContainerFilesSourceAnnotation(ContainerFilesSourceAnnotation source) : IResourceAnnotation
    {
        public ContainerFilesSourceAnnotation Source { get; set; } = source;
    }
}
