// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREPROJECTS001

using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Docker;

/// <summary>
/// Represents a compute resource for Docker Compose with strongly-typed properties.
/// </summary>
[AspireExport(ExposeProperties = true)]
public class DockerComposeServiceResource : Resource, IResourceWithParent<DockerComposeEnvironmentResource>
{
    /// <inheritdoc/>
    public override string ResourceTypeDisplayName => "Docker Compose Service";

    private readonly IResource _targetResource;
    private readonly DockerComposeEnvironmentResource _composeEnvironmentResource;

    /// <summary>
    /// Initializes a new instance of the <see cref="DockerComposeServiceResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="resource">The target resource.</param>
    /// <param name="composeEnvironmentResource">The Docker Compose environment resource.</param>
    public DockerComposeServiceResource(string name, IResource resource, DockerComposeEnvironmentResource composeEnvironmentResource) : base(name)
    {
        _targetResource = resource;
        _composeEnvironmentResource = composeEnvironmentResource;

        // Add pipeline step annotation to display endpoints after deployment
        Annotations.Add(new PipelineStepAnnotation(_ =>
        {
            var steps = new List<PipelineStep>();

            var printResourceSummary = new PipelineStep
            {
                Name = $"print-{_targetResource.Name}-summary",
                Action = async ctx => await PrintEndpointsAsync(ctx, _composeEnvironmentResource).ConfigureAwait(false),
                Tags = ["print-summary"],
                RequiredBySteps = [WellKnownPipelineSteps.Deploy]
            };

            steps.Add(printResourceSummary);

            return steps;
        }));
    }
    /// <summary>
    /// Most common shell executables used as container entrypoints in Linux containers.
    /// These are used to identify when a container's entrypoint is a shell that will execute commands.
    /// </summary>
    private static readonly HashSet<string> s_shellExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "/bin/sh",
            "/bin/bash",
            "/sh",
            "/bash",
            "sh",
            "bash",
            "/usr/bin/sh",
            "/usr/bin/bash"
        };

    internal bool IsShellExec { get; private set; }

    internal record struct EndpointMapping(
        IResource Resource,
        string Scheme,
        string Host,
        string InternalPort,
        int? ExposedPort,
        bool IsExternal,
        string EndpointName,
        ProtocolType Protocol);

    /// <summary>
    /// Gets the resource that is the target of this Docker Compose service.
    /// </summary>
    internal IResource TargetResource => _targetResource;

    /// <summary>
    /// Gets the collection of environment variables for the Docker Compose service.
    /// </summary>
    internal Dictionary<string, object> EnvironmentVariables { get; } = [];

    /// <summary>
    /// Gets the collection of commands to be executed by the Docker Compose service.
    /// </summary>
    internal List<object> Args { get; } = [];

    /// <summary>
    /// Gets the collection of volumes for the Docker Compose service.
    /// </summary>
    internal List<Volume> Volumes { get; } = [];

    /// <summary>
    /// Gets the mapping of endpoint names to their configurations.
    /// </summary>
    internal Dictionary<string, EndpointMapping> EndpointMappings { get; } = [];

    /// <inheritdoc/>
    public DockerComposeEnvironmentResource Parent => _composeEnvironmentResource;

    internal async Task<Service> BuildComposeServiceAsync(IConfiguration configuration)
    {
        var composeService = new Service
        {
            Name = TargetResource.Name.ToLowerInvariant(),
        };

        if (TryGetContainerImageName(TargetResource, out var containerImageName))
        {
            SetContainerImage(containerImageName, composeService);
        }

        SetContainerName(composeService);
        SetEntryPoint(composeService);
        SetPullPolicy(composeService);
        await AddEnvironmentVariablesAndCommandLineArgsAsync(composeService, configuration).ConfigureAwait(false);
        AddPorts(composeService);
        AddVolumes(composeService);
        SetDependsOn(composeService);
        return composeService;
    }

    private bool TryGetContainerImageName(IResource resourceInstance, out string? containerImageName)
    {
        // If the resource has a Dockerfile build annotation, we don't have the image name
        // it will come as a parameter
        if (resourceInstance.RequiresImageBuild())
        {
            containerImageName = this.AsContainerImagePlaceholder();
            return true;
        }

        return resourceInstance.TryGetContainerImageName(out containerImageName);
    }

    private void SetContainerName(Service composeService)
    {
        if (TargetResource.TryGetLastAnnotation<ContainerNameAnnotation>(out var containerNameAnnotation))
        {
            composeService.ContainerName = containerNameAnnotation.Name;
        }
    }

    private void SetEntryPoint(Service composeService)
    {
        if (TargetResource is ContainerResource { Entrypoint: { } entrypoint })
        {
            composeService.Entrypoint.Add(entrypoint);

            if (s_shellExecutables.Contains(entrypoint))
            {
                IsShellExec = true;
            }
        }
    }

    private void SetPullPolicy(Service composeService)
    {
        if (TargetResource.TryGetLastAnnotation<ContainerImagePullPolicyAnnotation>(out var pullPolicyAnnotation))
        {
            composeService.PullPolicy = pullPolicyAnnotation.ImagePullPolicy switch
            {
                ImagePullPolicy.Always => "always",
                ImagePullPolicy.Missing => "missing",
                ImagePullPolicy.Never => "never",
                // Default means use the runtime's default, so we don't set it
                _ => null
            };
        }
    }

    private void SetDependsOn(Service composeService)
    {
        if (TargetResource.TryGetAnnotationsOfType<WaitAnnotation>(out var waitAnnotations))
        {
            foreach (var waitAnnotation in waitAnnotations)
            {
                // We can only wait on other compose services
                if (waitAnnotation.Resource.SupportsDotnetProgramPublishing() || waitAnnotation.Resource.IsContainer())
                {
                    // https://docs.docker.com/compose/how-tos/startup-order/#control-startup
                    composeService.DependsOn[waitAnnotation.Resource.Name.ToLowerInvariant()] = new()
                    {
                        Condition = waitAnnotation.WaitType switch
                        {
                            // REVIEW: This only works if the target service has health checks,
                            // revisit this when we have a way to add health checks to the compose service
                            // WaitType.WaitUntilHealthy => "service_healthy",
                            WaitType.WaitForCompletion => "service_completed_successfully",
                            _ => "service_started",
                        },
                    };
                }
            }
        }
    }

    private static void SetContainerImage(string? containerImageName, Service composeService)
    {
        if (containerImageName is not null)
        {
            composeService.Image = containerImageName;
        }
    }

    private async Task AddEnvironmentVariablesAndCommandLineArgsAsync(Service composeService, IConfiguration configuration)
    {
        var env = new Dictionary<string, string>();

        foreach (var kv in EnvironmentVariables)
        {
            var value = await this.ProcessValueAsync(kv.Value, configuration).ConfigureAwait(false);

            env[kv.Key] = value?.ToString() ?? string.Empty;
        }

        if (env.Count > 0)
        {
            foreach (var variable in env)
            {
                composeService.AddEnvironmentalVariable(variable.Key, variable.Value);
            }
        }

        var args = new List<string>();

        foreach (var arg in Args)
        {
            var value = await this.ProcessValueAsync(arg, configuration).ConfigureAwait(false);

            if (value is not string str)
            {
                throw new NotSupportedException("Command line args must be strings");
            }

            args.Add(str);
        }

        if (args.Count > 0)
        {
            if (IsShellExec)
            {
                var sb = new StringBuilder();
                foreach (var command in args)
                {
                    // Escape any environment variables expressions in the command
                    // to prevent them from being interpreted by the docker compose CLI
                    EnvVarEscaper.EscapeUnescapedEnvVars(command, sb);
                    composeService.Command.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                composeService.Command.AddRange(args);
            }
        }
    }

    private void AddPorts(Service composeService)
    {
        if (EndpointMappings.Count == 0)
        {
            return;
        }

        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, mapping) in EndpointMappings)
        {
            // Resolve the internal port for the endpoint mapping
            var internalPort = mapping.InternalPort;

            // Compose uses TCP unless the port says otherwise
            if (mapping.Protocol == ProtocolType.Udp)
            {
                internalPort += "/udp";
            }

            if (mapping.IsExternal)
            {
                var exposedPort = mapping.ExposedPort?.ToString(CultureInfo.InvariantCulture);

                // No explicit exposed port, let docker compose assign a random port
                if (exposedPort is null)
                {
                    ports.Add(internalPort);
                }
                else
                {
                    // Explicit exposed port, map it to the internal port
                    ports.Add($"{exposedPort}:{internalPort}");
                }
            }
            else
            {
                // Internal endpoints use expose with just internalPort
                expose.Add(internalPort);
            }
        }

        composeService.Ports.AddRange(ports);
        composeService.Expose.AddRange(expose);
    }

    private void AddVolumes(Service composeService)
    {
        if (Volumes.Count == 0)
        {
            return;
        }

        foreach (var volume in Volumes)
        {
            composeService.AddVolume(volume);
        }
    }

    private async Task PrintEndpointsAsync(PipelineStepContext context, DockerComposeEnvironmentResource environment)
    {
        // Compose customizations can publish the dashboard browser port even when its AppHost endpoint is internal.
        var externalEndpointMappings = EndpointMappings.Values
            .Where(m => m.IsExternal || TargetResource is DockerComposeAspireDashboardResource)
            .ToList();
        if (externalEndpointMappings.Count == 0)
        {
            context.ReportingStep.Log(LogLevel.Information,
                new MarkdownString($"Successfully deployed **{TargetResource.Name}** to Docker Compose environment **{environment.Name}**. No public endpoints were configured."));
            context.Summary.Add(TargetResource.Name, "No public endpoints");
            return;
        }

        // Query the running containers for published ports
        var runtime = await context.Services.GetRequiredService<IContainerRuntimeResolver>().ResolveAsync(context.CancellationToken).ConfigureAwait(false);
        var composeContext = environment.CreateComposeOperationContext(context);
        var services = await runtime.ComposeListServicesAsync(composeContext, context.CancellationToken).ConfigureAwait(false);

        var endpoints = services is not null
            ? ParseServiceEndpoints(services, externalEndpointMappings, endpointName: null)
            : [];

        if (endpoints.Count > 0)
        {
            var endpointList = string.Join(", ", endpoints.Select(e => $"[{e}]({e})"));
            context.ReportingStep.Log(LogLevel.Information, new MarkdownString($"Successfully deployed **{TargetResource.Name}** to {endpointList}."));
            context.Summary.Add(TargetResource.Name, string.Join(", ", endpoints));

            // OTLP endpoints also use HTTP, but only the primary endpoint serves the login page.
            var dashboardEndpoint = TargetResource is DockerComposeAspireDashboardResource && services is not null
                ? ParseServiceEndpoints(services, externalEndpointMappings, endpointName: "http").FirstOrDefault()
                : null;
            if (dashboardEndpoint is not null)
            {
                // Include the output directory and existing env file because Podman's Compose provider
                // can require the project files even when reading logs from an existing deployment.
                var envFileArgument = File.Exists(composeContext.EnvFilePath)
                    ? $" --env-file \"{Path.GetFileName(composeContext.EnvFilePath)}\""
                    : string.Empty;
                var command = $"{runtime.Name.ToLowerInvariant()} compose --file docker-compose.yaml{envFileArgument} --project-name {composeContext.ProjectName} logs --follow {TargetResource.Name.ToLowerInvariant()}";
                var dashboardLink = $"[{dashboardEndpoint}]({dashboardEndpoint})";
                var settings = environment.PublishedDashboardLoginSettings ?? new(DashboardLoginMode.Unknown, false);
                var instructions = new MarkdownString(settings.Mode switch
                {
                    DashboardLoginMode.BrowserToken when settings.TokenAvailableInLogs is false => $"The dashboard uses browser-token authentication, but its login token is unavailable from the container logs because token output or container logging is disabled. Configure `DASHBOARD__FRONTEND__BROWSERTOKEN` with a known token, redeploy, and enter that token at {dashboardLink}.",
                    DashboardLoginMode.BrowserToken when settings.TokenAvailableInLogs is null => $"The dashboard uses browser-token authentication. If token output and container logging are enabled at runtime, run `{command}` from `{composeContext.WorkingDirectory}` and wait for its login URL. Copy the token (the `t` query value) into the login page at {dashboardLink}; the URL in the container logs uses the container port. Press Ctrl+C to stop following logs.",
                    DashboardLoginMode.BrowserToken => $"The dashboard uses browser-token authentication. Run `{command}` from `{composeContext.WorkingDirectory}`, wait for the login URL, copy its login token (the `t` query value), and paste it into the login page at {dashboardLink}. The URL in the logs uses the container port. Press Ctrl+C to stop following logs.",
                    DashboardLoginMode.OpenIdConnect => $"The dashboard uses OpenID Connect authentication. Open {dashboardLink} and sign in with your identity provider.",
                    DashboardLoginMode.Anonymous => $"The dashboard allows anonymous access. Open {dashboardLink}; no login token is needed.",
                    _ => $"Open {dashboardLink} and sign in using the configured authentication method. If browser-token authentication is enabled and token output and container logging are available, run `{command}` from `{composeContext.WorkingDirectory}` and wait for its login URL. Copy the token (the `t` query value) into the published login page; the URL in the container logs uses the container port. Press Ctrl+C to stop following logs."
                });
                context.ReportingStep.Log(LogLevel.Information, instructions);
                context.Summary.Add($"{TargetResource.Name} login", instructions);
            }
        }
        else
        {
            // No published ports found in compose output.
            var noEndpoints = EndpointMappings.Values.Any(m => m.IsExternal) ? string.Empty : " No public endpoints were configured.";
            context.ReportingStep.Log(LogLevel.Information,
                new MarkdownString($"Successfully deployed **{TargetResource.Name}** to Docker Compose environment **{environment.Name}**.{noEndpoints}"));
            context.Summary.Add(TargetResource.Name, "No public endpoints");
        }
    }

    /// <summary>
    /// Determines the dashboard frontend authentication mode from the generated Compose service, which
    /// includes <c>PublishAsDockerComposeService</c> and <c>ConfigureComposeFile</c> customizations.
    /// </summary>
    /// <remarks>
    /// Mirrors the dashboard's own resolution: allowing anonymous access wins over
    /// <c>DASHBOARD__FRONTEND__AUTHMODE</c>, and the mode defaults to browser-token authentication.
    /// Any setting the AppHost cannot see (Compose interpolation such as <c>${AUTH_MODE}</c>, env files,
    /// command overrides, or dashboard config files) makes the mode unknown.
    /// </remarks>
    internal static DashboardLoginSettings GetDashboardLoginSettings(Service? service)
    {
        // Mounts can supply appsettings.json or environment-specific configuration without an
        // explicit dashboard config-path setting. Their contents are opaque at publish time.
        if (service is null ||
            service.EnvFile.Count > 0 || service.Entrypoint.Count > 0 || service.Command.Count > 0 ||
            service.Volumes.Count > 0 || service.Configs.Count > 0 || service.Secrets.Count > 0)
        {
            return new(DashboardLoginMode.Unknown, null);
        }

        string[] externalConfigNames =
        [
            KnownConfigNames.DashboardConfigFilePath,
            KnownConfigNames.Legacy.DashboardConfigFilePath,
            KnownConfigNames.DashboardFileConfigDirectory,
            KnownConfigNames.Legacy.DashboardFileConfigDirectory
        ];
        if (externalConfigNames.Any(name => TryGetSetting(service, name, out var value) && value is not ""))
        {
            return new(DashboardLoginMode.Unknown, false);
        }

        // Without a driver, the service inherits the runtime's default. Remote drivers can
        // also depend on runtime settings, such as whether the dual-logging cache is enabled.
        // https://docs.docker.com/engine/logging/configure/
        // https://docs.docker.com/engine/logging/dual-logging/
        bool? loggingAvailable = service.Logging?.Driver switch
        {
            "none" => false,
            "json-file" or "local" or "journald" => true,
            _ => null
        };
        bool? suppressToken = TryGetSetting(service, KnownConfigNames.DashboardSuppressBrowserTokenInOutput, out var suppress)
            ? suppress is null ? null : ParseBool(suppress) ?? false
            : false;
        // Literal invalid values default to false in the dashboard. Compose interpolation such as
        // "${SUPPRESS_TOKEN}" is different: its value is unknown until deployment.
        bool? tokenAvailableInLogs = loggingAvailable is false || suppressToken is true
            ? false
            : loggingAvailable is null || suppressToken is null ? null : true;
        // The login URL is an Information message. Filters such as
        // "Logging__Console__LogLevel__Default=None" can hide it independently of token suppression.
        // https://learn.microsoft.com/aspnet/core/fundamentals/logging/#how-filtering-rules-are-applied
        if (tokenAvailableInLogs is true && service.Environment.Keys
            .Select(NormalizeKey)
            .Any(key => (key.StartsWith("Logging:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("DOTNET_Logging:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ASPNETCORE_Logging:", StringComparison.OrdinalIgnoreCase)) &&
                key.Contains(":LogLevel:", StringComparison.OrdinalIgnoreCase)))
        {
            tokenAvailableInLogs = null;
        }

        // GetBool falls back to the legacy key for invalid literals, but interpolated or duplicate
        // settings (for example "${ALLOW_ANONYMOUS}") cannot be resolved until Compose starts.
        bool? anonymous = null;
        foreach (var name in new[] { KnownConfigNames.DashboardUnsecuredAllowAnonymous, KnownConfigNames.Legacy.DashboardUnsecuredAllowAnonymous })
        {
            if (TryGetSetting(service, name, out var allowAnonymous))
            {
                if (allowAnonymous is null)
                {
                    return new(DashboardLoginMode.Unknown, tokenAvailableInLogs);
                }

                anonymous = ParseBool(allowAnonymous);
                if (anonymous.HasValue)
                {
                    break;
                }
            }
        }

        if (anonymous is true)
        {
            return new(DashboardLoginMode.Anonymous, tokenAvailableInLogs);
        }

        var mode = !TryGetSetting(service, DashboardConfigNames.DashboardFrontendAuthModeName.EnvVarName, out var authMode)
            ? DashboardLoginMode.BrowserToken
            : authMode?.ToLowerInvariant() switch
        {
            "browsertoken" => DashboardLoginMode.BrowserToken,
            "openidconnect" => DashboardLoginMode.OpenIdConnect,
            "unsecured" => DashboardLoginMode.Anonymous,
            _ => DashboardLoginMode.Unknown
        };

        return new(mode, tokenAvailableInLogs);
    }

    private static bool TryGetSetting(Service service, string name, out string? value)
    {
        // WebApplication host configuration is the fallback to application environment variables.
        // https://learn.microsoft.com/aspnet/core/breaking-changes/7/environment-variable-precedence
        return TryGetExactSetting(name, out value) ||
            TryGetExactSetting($"DOTNET_{name}", out value) ||
            TryGetExactSetting($"ASPNETCORE_{name}", out value);

        bool TryGetExactSetting(string key, out string? setting)
        {
            // .NET environment configuration treats "__" and ":" as the same key separator, so
            // "DASHBOARD__FRONTEND__AUTHMODE" and "Dashboard:Frontend:AuthMode" set the same setting.
            // https://learn.microsoft.com/aspnet/core/fundamentals/configuration/#naming-of-environment-variables
            var normalizedName = NormalizeKey(key);
            var matches = service.Environment.Where(e => string.Equals(NormalizeKey(e.Key), normalizedName, StringComparison.OrdinalIgnoreCase)).ToList();
            // Duplicate spellings or values Compose interpolates at startup (for example
            // "${AUTH_MODE}") cannot be resolved here, so report them as present with no known value.
            setting = matches is [var match] && !match.Value.Contains('$') ? match.Value : null;
            return matches.Count > 0;
        }
    }

    private static string NormalizeKey(string key) => key.Replace("__", ":", StringComparison.Ordinal);

    // Accepts the same values as the dashboard's configuration GetBool: "true"/"false" or an integer.
    private static bool? ParseBool(string? value) => value switch
    {
        null => null,
        _ when bool.TryParse(value, out var result) => result,
        _ when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number != 0,
        _ => null
    };

    /// <summary>
    /// Extracts endpoint URLs from compose service info, matching against configured external endpoint mappings.
    /// </summary>
    private HashSet<string> ParseServiceEndpoints(
        IReadOnlyList<ComposeServiceInfo> services,
        List<EndpointMapping> externalEndpointMappings,
        string? endpointName)
    {
        var endpoints = new HashSet<string>(StringComparers.EndpointAnnotationName);
        var serviceName = TargetResource.Name.ToLowerInvariant();

        foreach (var serviceInfo in services)
        {
            // Skip if not our service
            if (serviceInfo.Service is null ||
                !string.Equals(serviceInfo.Service, serviceName, StringComparisons.ResourceName))
            {
                continue;
            }

            // Skip if no published ports
            if (serviceInfo.Publishers is not { Count: > 0 })
            {
                continue;
            }

            foreach (var publisher in serviceInfo.Publishers)
            {
                // Skip ports that aren't actually published (port 0 or null means not exposed)
                if (publisher.PublishedPort is not > 0)
                {
                    continue;
                }

                // Try to find a matching external endpoint to get the scheme
                var targetPortStr = publisher.TargetPort?.ToString(CultureInfo.InvariantCulture);
                // The same port can be published over both TCP and UDP. A missing protocol means TCP.
                var protocol = string.Equals(publisher.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? ProtocolType.Udp : ProtocolType.Tcp;
                // A host port can equal another endpoint's container port, so match the container port first.
                var endpointMapping = externalEndpointMappings.FirstOrDefault(m => m.InternalPort == targetPortStr && m.Protocol == protocol);
                if (endpointMapping.EndpointName is null && endpointName is null)
                {
                    endpointMapping = externalEndpointMappings.FirstOrDefault(m => m.ExposedPort == publisher.TargetPort && m.Protocol == protocol);
                }

                if (endpointName is not null && !StringComparers.EndpointAnnotationName.Equals(endpointMapping.EndpointName, endpointName))
                {
                    continue;
                }

                var scheme = endpointMapping.Scheme ?? "http";
                // A port number match alone does not make a UDP publisher a dashboard HTTP(S) endpoint.
                if (TargetResource is DockerComposeAspireDashboardResource && scheme is ("http" or "https") &&
                    !string.IsNullOrEmpty(publisher.Protocol) && !string.Equals(publisher.Protocol, "tcp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (endpointMapping.IsExternal || scheme is "http" or "https")
                {
                    var host = publisher.HostAddress is null or "" or "0.0.0.0" or "::" or "[::]"
                        ? "localhost"
                        : publisher.HostAddress;
                    if (host.Contains(':') && !host.StartsWith('['))
                    {
                        host = $"[{host}]";
                    }

                    var endpoint = $"{scheme}://{host}:{publisher.PublishedPort}";
                    endpoints.Add(endpoint);
                }
            }
        }

        return endpoints;
    }

    internal readonly record struct DashboardLoginSettings(DashboardLoginMode Mode, bool? TokenAvailableInLogs);

    internal enum DashboardLoginMode
    {
        Unknown,
        BrowserToken,
        OpenIdConnect,
        Anonymous
    }
}
