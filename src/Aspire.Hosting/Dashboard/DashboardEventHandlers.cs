// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001 // Type is for evaluation purposes only
#pragma warning disable ASPIREPROJECTS001 // ProjectLaunchDefaultsAnnotation is experimental.
#pragma warning disable ASPIREEXTENSION001 // Watch must preserve coordinated-build metadata.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Devcontainers.Codespaces;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Aspire.Shared.ConsoleLogs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Dashboard;

internal sealed class DashboardEventHandlers(IConfiguration configuration,
                                             IOptions<DashboardOptions> dashboardOptions,
                                             ILogger<DistributedApplication> distributedApplicationLogger,
                                             IDashboardEndpointProvider dashboardEndpointProvider,
                                             DistributedApplicationExecutionContext executionContext,
                                             ResourceNotificationService resourceNotificationService,
                                             ResourceLoggerService resourceLoggerService,
                                             ILoggerFactory loggerFactory,
                                             DcpNameGenerator nameGenerator,
                                             IHostApplicationLifetime hostApplicationLifetime,
                                             IDistributedApplicationEventing eventing,
                                             CodespacesUrlRewriter codespaceUrlRewriter
                                             ) : IDistributedApplicationEventingSubscriber, IAsyncDisposable
{
    private static readonly HashSet<string> s_suppressAutomaticConfigurationCopy = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        KnownConfigNames.DashboardCorsAllowedOrigins // Set on the dashboard's Dashboard:Otlp:Cors type
    };

    private static readonly EventId s_dashboardStoppedUnexpectedlyEventId = new(1, BackchannelLogEventNames.DashboardStoppedUnexpectedly);

    private Task? _dashboardLogsTask;
    private CancellationTokenSource? _dashboardLogsCts;

    public Task OnBeforeStartAsync(BeforeStartEvent @event, CancellationToken cancellationToken)
    {
        Debug.Assert(executionContext.IsRunMode, "Dashboard resource should only be added in run mode");

        if (@event.Model.Resources.SingleOrDefault(r => string.Equals(r.Name, KnownResourceNames.AspireDashboard, StringComparisons.ResourceName)) is { } dashboardResource)
        {
            ConfigureAspireDashboardResource(dashboardResource);

            // Make the dashboard first in the list so it starts as fast as possible.
            @event.Model.Resources.Remove(dashboardResource);
            @event.Model.Resources.Insert(0, dashboardResource);
        }
        else
        {
            AddDashboardResource(@event.Model);
        }

        // Stop watching logs from the dashboard when the app host is stopping. Part of the app host shutdown is tearing down the dashboard service.
        // Dashboard services are killed while the dashboard is using them and will cause the dashboard to report an error accessing data.
        // By stopping here we prevent the app host from printing errors from the dashboard caused by shutdown.
        _dashboardLogsCts = CancellationTokenSource.CreateLinkedTokenSource(hostApplicationLifetime.ApplicationStopping);

        _dashboardLogsTask = WatchDashboardLogsAsync(_dashboardLogsCts.Token);

        return Task.CompletedTask;
    }

    private static string ResolveDashboardRuntimeConfig(string dashboardPath)
    {
        // Find the dashboard runtimeconfig.json
        string originalRuntimeConfig;

        if (string.Equals(".dll", Path.GetExtension(dashboardPath), StringComparison.OrdinalIgnoreCase))
        {
            // Dashboard path is already a DLL
            originalRuntimeConfig = Path.ChangeExtension(dashboardPath, ".runtimeconfig.json");
        }
        else
        {
            // For executables, the runtime config is named after the base executable name
            // Handle both Windows (.exe) and Unix (no extension) executables
            var directory = Path.GetDirectoryName(dashboardPath)!;
            var fileName = Path.GetFileName(dashboardPath);
            var baseName = Path.GetExtension(fileName) switch
            {
                ".exe" => Path.GetFileNameWithoutExtension(fileName), // Windows: remove .exe
                _ => fileName // Unix or other: use full filename as base
            };
            originalRuntimeConfig = Path.Combine(directory, $"{baseName}.runtimeconfig.json");
        }

        if (!File.Exists(originalRuntimeConfig))
        {
            throw new DistributedApplicationException(
                $"Dashboard runtime config was not found at '{originalRuntimeConfig}'. Reinstall or rebuild the Dashboard.");
        }

        // The Dashboard can target a newer runtime than the AppHost. Rewriting this file with the
        // AppHost's framework versions can make a net11 Dashboard launch on a net8 runtime.
        return originalRuntimeConfig;
    }

    private void AddDashboardResource(DistributedApplicationModel model)
    {
        if (dashboardOptions.Value.DashboardPath is not { } dashboardPath)
        {
            throw new DistributedApplicationException("Dashboard path empty or file does not exist.");
        }

        var fullyQualifiedDashboardPath = Path.GetFullPath(dashboardPath);
        var dashboardWorkingDirectory = Path.GetDirectoryName(fullyQualifiedDashboardPath);

        ExecutableResource dashboardResource;

        if (BundleDiscovery.IsAspireManagedBinary(fullyQualifiedDashboardPath))
        {
            // aspire-managed is self-contained, run directly with "dashboard" subcommand
            dashboardResource = new ExecutableResource(KnownResourceNames.AspireDashboard, fullyQualifiedDashboardPath, dashboardWorkingDirectory ?? "");

            dashboardResource.Annotations.Add(new CommandLineArgsCallbackAnnotation(args =>
            {
                args.Insert(0, "dashboard");
            }));
        }
        else if (GetManagedDashboardAssemblyPath(fullyQualifiedDashboardPath) is null)
        {
            // Native AOT publishes only the platform executable. There is no managed assembly or
            // runtimeconfig to rewrite, and launching through dotnet would bypass the native image.
            dashboardResource = new ExecutableResource(
                KnownResourceNames.AspireDashboard,
                fullyQualifiedDashboardPath,
                dashboardWorkingDirectory ?? "");
        }
        else
        {
            // Non-bundle: run via dotnet exec with the Dashboard's runtime config. The Dashboard can
            // target a newer runtime than the AppHost, so its framework versions must be preserved.
            var dashboardRuntimeConfigPath = ResolveDashboardRuntimeConfig(fullyQualifiedDashboardPath);
            var dashboardDll = GetManagedDashboardAssemblyPath(fullyQualifiedDashboardPath)!;

            dashboardResource = new ExecutableResource(KnownResourceNames.AspireDashboard, "dotnet", dashboardWorkingDirectory ?? "");

            dashboardResource.Annotations.Add(new CommandLineArgsCallbackAnnotation(args =>
            {
                args.Add("exec");
                args.Add("--runtimeconfig");
                args.Add(dashboardRuntimeConfigPath);
                args.Add(dashboardDll);
            }));
        }

        nameGenerator.EnsureDcpInstancesPopulated(dashboardResource);

        ConfigureAspireDashboardResource(dashboardResource);
        // Make the dashboard first in the list so it starts as fast as possible.
        model.Resources.Insert(0, dashboardResource);
    }

    /// <summary>
    /// Runs a dashboard supplied as a .NET project (as the repository playground AppHosts do with
    /// <c>AddDotnetProject(KnownResourceNames.AspireDashboard, ".../Aspire.Dashboard.csproj")</c>) under
    /// <c>dotnet watch</c>, so edits rebuild and restart the dashboard while the AppHost keeps
    /// supplying the resource service, OTLP endpoints, URLs and auth through the environment.
    /// </summary>
    private void ConfigureDashboardProjectWatch(IResource dashboardResource)
    {
        if (dashboardResource is not ExecutableResource ||
            !dashboardResource.TryGetLastAnnotation<IProjectMetadata>(out var projectMetadata) ||
            projectMetadata.IsFileBasedApp ||
            !(configuration.GetBool(KnownConfigNames.DashboardWatch) ?? true))
        {
            return;
        }

        // Use the owner of the SDK-selected `dotnet run` invocation so an IDE debug launch, which runs
        // the built dashboard itself, withholds these arguments exactly like the default ones. IDEs
        // provide their own hot reload, so `dotnet watch` is only used for process launches.
        var launchToolArgsCallbacks = dashboardResource.Annotations.OfType<LaunchToolArgsCallbackAnnotation>().ToArray();
        if (launchToolArgsCallbacks.Length != 1)
        {
            // A later WithLaunchToolArgs callback intentionally replaces the SDK launch command.
            // Do not replace that custom command with the watcher.
            return;
        }

        var existing = launchToolArgsCallbacks[0];
        var owningLaunchConfigurationType = existing.OwningLaunchConfigurationType;
        var buildConfiguration = configuration["AppHost:BuildConfiguration"];

        // The last launch-tool annotation wins, so this replaces the default `dotnet run` invocation.
        dashboardResource.Annotations.Add(new LaunchToolArgsCallbackAnnotation(
            async ctx =>
            {
                // The SDK callback waits for the coordinated build and resolves its output identity.
                // Keep those side effects even when replacing its final invocation with the watcher.
                await existing.Callback(ctx).ConfigureAwait(false);

                if (dashboardResource.SupportsDebugging(configuration, out var debugSupport) &&
                    debugSupport.LaunchConfigurationType == owningLaunchConfigurationType)
                {
                    return;
                }

                if (projectMetadata.BuildEnvironment.Count > 0)
                {
                    // Watch rebuilds independently and cannot reproduce build-only environment overrides
                    // without exposing them to the application. Retain the SDK's original launch instead.
                    ctx.Logger.LogInformation("Dashboard live reload is disabled because the project has build-only environment overrides.");
                    return;
                }

                var executable = dashboardResource.Annotations.OfType<ExecutableAnnotation>().Last();
                executable.Command = "dotnet";
                if (!executable.WorkingDirectoryExplicitlySet && projectMetadata.BuildWorkingDirectory is { } workingDirectory)
                {
                    executable.WorkingDirectory = workingDirectory;
                }

                ctx.Args.Clear();
                ctx.Args.Add("watch");
                // Roslyn EnC in SDK 11.0.100 can crash while emitting deltas for structural Razor
                // edits (DeletedPEMethodDefinition duplicate keys). Restart-based live reload avoids
                // delta emission; --non-interactive alone only handles recognized rude edits.
                // https://learn.microsoft.com/dotnet/core/tools/dotnet-watch#hot-reload
                ctx.Args.Add("--no-hot-reload");
                ctx.Args.Add("--project");
                ctx.Args.Add(projectMetadata.ProjectPath);
                // DCP attaches no console, so never wait for keyboard input (for example the rude-edit
                // restart prompt); restart the dashboard automatically instead.
                ctx.Args.Add("--non-interactive");

                if (!string.IsNullOrEmpty(buildConfiguration))
                {
                    ctx.Args.Add("--configuration");
                    ctx.Args.Add(buildConfiguration);
                }

                // The AppHost supplies the dashboard configuration through environment variables, and a
                // launch profile would override them.
                ctx.Args.Add("--no-launch-profile");
                // Ordinary WithArgs/launch-profile arguments follow this replaceable tool prefix.
                ctx.Args.Add("--");
            },
            owningLaunchConfigurationType,
            showInCommandLine: true));

        dashboardResource.Annotations.Add(new EnvironmentCallbackAnnotation(context =>
        {
            // The AppHost already prints or opens the dashboard URL.
            context.EnvironmentVariables["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = "1";
        }));
    }

    /// <summary>
    /// Gets the level for a non-JSON line the dashboard process wrote to stderr.
    /// </summary>
    /// <remarks>
    /// A project-resource dashboard runs under <c>dotnet watch</c>, which writes its own status to stderr, e.g.
    /// <c>dotnet watch 🔥 C# and Razor changes applied in 955ms.</c>, <c>dotnet watch ⚠ ...</c> or
    /// <c>dotnet watch ❌ An unexpected error occurred: ...</c>. Use its emoji severity so routine hot reload
    /// status isn't reported as an error. Unknown or emoji-suppressed output stays an error.
    /// </remarks>
    internal static LogLevel GetNonJsonErrorLogLevel(string content)
    {
        const string dotnetWatchPrefix = "dotnet watch ";
        if (!content.StartsWith(dotnetWatchPrefix, StringComparison.Ordinal))
        {
            return LogLevel.Error;
        }

        var message = content.AsSpan(dotnetWatchPrefix.Length);
        return message switch
        {
            _ when message.StartsWith("❌", StringComparison.Ordinal) => LogLevel.Error,
            _ when message.StartsWith("⚠", StringComparison.Ordinal) => LogLevel.Warning,
            _ when message.StartsWith("⌚", StringComparison.Ordinal) &&
                   message["⌚".Length..].TrimStart().StartsWith("Fix the error to continue", StringComparison.OrdinalIgnoreCase) => LogLevel.Error,
            _ when message.StartsWith("🔥", StringComparison.Ordinal) ||
                   message.StartsWith("🔧", StringComparison.Ordinal) ||
                   message.StartsWith("🚀", StringComparison.Ordinal) ||
                   message.StartsWith("⌚", StringComparison.Ordinal) ||
                   message.StartsWith("⏳", StringComparison.Ordinal) => LogLevel.Information,
            _ => LogLevel.Error
        };
    }

    private static string? GetManagedDashboardAssemblyPath(string dashboardPath)
    {
        if (string.Equals(".dll", Path.GetExtension(dashboardPath), StringComparison.OrdinalIgnoreCase))
        {
            return dashboardPath;
        }

        var directory = Path.GetDirectoryName(dashboardPath)!;
        var fileName = Path.GetFileName(dashboardPath);
        var baseName = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;
        var assemblyPath = Path.Combine(directory, $"{baseName}.dll");

        return File.Exists(assemblyPath) ? assemblyPath : null;
    }

    private void ConfigureAspireDashboardResource(IResource dashboardResource)
    {
        // The built-in dashboard can be visible during development. Prevent it from stopping itself,
        // but preserve lifecycle and rebuild commands when the dashboard is supplied as a .NET project.
        if (!dashboardResource.HasAnnotationOfType<ProjectLaunchDefaultsAnnotation>())
        {
            dashboardResource.Annotations.Add(new ExcludeLifecycleCommandsAnnotation());
        }

        // Add the ContentView icon to the dashboard resource
        dashboardResource.Annotations.Add(new ResourceIconAnnotation("ContentView"));

        ConfigureDashboardProjectWatch(dashboardResource);

        // Remove endpoint annotations because we are directly configuring
        // the dashboard app.
        var endpointAnnotations = dashboardResource.Annotations.OfType<EndpointAnnotation>().ToList();
        foreach (var endpointAnnotation in endpointAnnotations)
        {
            dashboardResource.Annotations.Remove(endpointAnnotation);
        }

        // Add the dashboard endpoints as non-proxied
        var options = dashboardOptions.Value;

        var dashboardUrls = options.DashboardUrl;
        var otlpGrpcEndpointUrl = options.OtlpGrpcEndpointUrl;
        var otlpHttpEndpointUrl = options.OtlpHttpEndpointUrl;
        var allowUnsecureTransport = configuration.GetBool(KnownConfigNames.AllowUnsecuredTransport) ?? false;

        // Build endpoint generation context from dashboard URLs so OTLP endpoints
        // use the same target host as the frontend when no explicit URL is configured.
        var endpointContext = new EndpointGenerationContext { Scheme = allowUnsecureTransport ? "http" : "https" };

        if (string.IsNullOrWhiteSpace(dashboardUrls))
        {
            var endpointName = allowUnsecureTransport ? "http" : "https";
            dashboardResource.Annotations.Add(new EndpointAnnotation(ProtocolType.Tcp, name: endpointName, uriScheme: endpointContext.Scheme, isProxied: true));
            LogEndpointAdded(endpointName, scheme: endpointContext.Scheme, host: "localhost", port: null);

            eventing.Subscribe<BeforeResourceStartedEvent>(dashboardResource, (@event, _) =>
            {
                var dcpOptions = @event.Services.GetRequiredService<IOptions<DcpOptions>>();
                if (!dcpOptions.Value.RandomizePorts)
                {
                    distributedApplicationLogger.LogInformation("Generating a dynamic url for dashboard.  If you want a consistent url, configure `ASPNETCORE_URLS`");
                }
                return Task.CompletedTask;
            });
        }
        else
        {
            foreach (var d in dashboardUrls.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var address = BindingAddress.Parse(d.Trim());

                dashboardResource.Annotations.Add(new EndpointAnnotation(ProtocolType.Tcp, uriScheme: address.Scheme, port: address.Port, isProxied: true)
                {
                    TargetHost = address.Host
                });
                LogEndpointAdded(address.Scheme, scheme: address.Scheme, host: address.Host, port: address.Port);

                if (string.Equals(address.Scheme, endpointContext.Scheme, StringComparison.OrdinalIgnoreCase))
                {
                    endpointContext.TargetHost = address.Host;
                }
            }
        }

        // When neither OTLP endpoint is configured, create both dynamic defaults so server-side
        // and browser telemetry work without requiring explicit launch profile configuration.
        if (otlpHttpEndpointUrl is not null || otlpGrpcEndpointUrl is null)
        {
            AddDashboardOtlpEndpoint(dashboardResource, otlpHttpEndpointUrl, KnownEndpointNames.OtlpHttpEndpointName, endpointContext);
        }

        if (otlpGrpcEndpointUrl is not null || otlpHttpEndpointUrl is null)
        {
            AddDashboardOtlpEndpoint(dashboardResource, otlpGrpcEndpointUrl, KnownEndpointNames.OtlpGrpcEndpointName, endpointContext, transport: "http2");
        }

        // Determine whether any HTTPS endpoints are configured
        var hasHttpsEndpoint = dashboardResource.TryGetAnnotationsOfType<EndpointAnnotation>(out var endpoints) && endpoints.Any(e => e.UriScheme is "https");

        if (hasHttpsEndpoint &&
            !dashboardResource.HasAnnotationOfType<HttpsCertificateConfigurationCallbackAnnotation>())
        {
            // If the dashboard has an HTTPS endpoint and we haven't already applied an HTTPS certificate configuration (no HttpsCertificateConfigurationCallbackAnnotation),
            // apply a default configuration with a valid trusted dev cert instance.
            var developerCertificateService = executionContext.Services.GetRequiredService<IDeveloperCertificateService>();
            var trustDeveloperCertificate = developerCertificateService.TrustCertificate;
            if (dashboardResource.TryGetLastAnnotation<CertificateAuthorityCollectionAnnotation>(out var certificateAuthorityAnnotation))
            {
                trustDeveloperCertificate = certificateAuthorityAnnotation.TrustDeveloperCertificates.GetValueOrDefault(trustDeveloperCertificate);
            }

            if (trustDeveloperCertificate)
            {
                dashboardResource.Annotations.Add(new HttpsCertificateConfigurationCallbackAnnotation(ctx =>
                {
                    // Ensure we use a trusted developer certificate (Kestrel selects the latest certificate, which may not be trusted after an SDK update).
                    // There can be issues referencing an exported PEM key pair on MacOS, so we the PFX version of the certificate here.
                    ctx.EnvironmentVariables[KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPath] = ctx.PfxPath;
                    if (ctx.Password is not null)
                    {
                        ctx.EnvironmentVariables[KnownAspNetCoreConfigNames.KestrelCertificatesDefaultPassword] = ctx.Password;
                    }

                    return Task.CompletedTask;
                }));
            }
        }

        dashboardResource.Annotations.Add(new ResourceUrlsCallbackAnnotation(c =>
        {
            var browserToken = options.DashboardToken;

            foreach (var url in c.Urls)
            {
                if (url.Endpoint is { } endpoint)
                {
                    if (endpoint.EndpointName is "http" or "https")
                    {
                        // Other endpoints are for the dashboard UI. There are typically dashboard UI endpoints for http and https.
                        // Order these before non-browser usable endpoints.
                        url.DisplayText = $"Dashboard ({endpoint.EndpointName})";
                        url.DisplayOrder = 1;

                        // Append the browser token to the URL as a query string parameter if token is configured
                        if (!string.IsNullOrEmpty(browserToken))
                        {
                            url.Url = $"{url.Url}/login?t={browserToken}";
                        }
                    }
                    else
                    {
                        url.DisplayText = endpoint.EndpointName;
                    }
                }
            }
        }));

        var showDashboardResources = configuration.GetBool(KnownConfigNames.ShowDashboardResources, KnownConfigNames.Legacy.ShowDashboardResources);
        var hideDashboard = !(showDashboardResources ?? false);

        var snapshot = new CustomResourceSnapshot
        {
            Properties = [],
            ResourceType = dashboardResource.GetResourceType()
        };

        dashboardResource.Annotations.Add(new ResourceSnapshotAnnotation(snapshot));

        if (hideDashboard)
        {
            dashboardResource.Annotations.Add(new HiddenAnnotation(HiddenBehavior.Always));
        }

        dashboardResource.Annotations.Add(new EnvironmentCallbackAnnotation(ConfigureEnvironmentVariables));

        // Print dashboard URL details when started.
        eventing.Subscribe<ResourceReadyEvent>(dashboardResource, DashboardStarted);
    }

    private async Task DashboardStarted(ResourceReadyEvent @event, CancellationToken cancellationToken)
    {
        var options = dashboardOptions.Value;
        var browserToken = options.DashboardToken;
        var dashboardResource = @event.Resource as IResourceWithEndpoints;

        if (dashboardResource is null)
        {
            // Should never happen.
            return;
        }

        var dashboardUrl = await ResolveUrlAsync(async () =>
        {
            // Try HTTPS first, then HTTP
            var httpsEndpoint = dashboardResource.GetEndpoint("https");
            var httpEndpoint = dashboardResource.GetEndpoint("http");

            var endpoint = httpsEndpoint.Exists ? httpsEndpoint : httpEndpoint;
            return endpoint.Exists
                ? await EndpointHostHelpers.GetUrlWithTargetHostAsync(endpoint, cancellationToken).ConfigureAwait(false)
                : null;
        }, options.DashboardUrl).ConfigureAwait(false);

        if (dashboardUrl is null)
        {
            // Should never happen.
            return;
        }

        distributedApplicationLogger.LogInformation("Now listening on: {DashboardUrl}", dashboardUrl.TrimEnd('/'));

        var otlpGrpcUrl = await ResolveUrlAsync(
            () => GetEndpointUrlAsync(dashboardResource, KnownEndpointNames.OtlpGrpcEndpointName, cancellationToken),
            options.OtlpGrpcEndpointUrl).ConfigureAwait(false);

        var otlpHttpUrl = await ResolveUrlAsync(
            () => GetEndpointUrlAsync(dashboardResource, KnownEndpointNames.OtlpHttpEndpointName, cancellationToken),
            options.OtlpHttpEndpointUrl).ConfigureAwait(false);

        // Withholding the token drops the login URL from the summary and the separate "Login to the dashboard at"
        // line, leaving the dashboard and OTLP endpoints. Testing sets this because its token is a live
        // credential for a dashboard the test already has a supported accessor for, and the AppHost logger in
        // that mode is test and CI output.
        var summaryToken = options.SuppressLoginUrlInStartupSummary ? null : browserToken;

        LoggingHelpers.WriteDashboardSummary(distributedApplicationLogger, dashboardUrl, otlpGrpcUrl, otlpHttpUrl, summaryToken, isContainer: false);
    }

    private async ValueTask<string?> ResolveUrlAsync(Func<ValueTask<string?>> resolveCallback, string? configuredUrl)
    {
        var url = await resolveCallback().ConfigureAwait(false);

        if (string.IsNullOrEmpty(url) && StringUtils.TryGetUriFromDelimitedString(configuredUrl, ";", out var firstUrl))
        {
            url = firstUrl.GetLeftPart(UriPartial.Authority);
        }

        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        return codespaceUrlRewriter.RewriteUrl(url);
    }

    private static async ValueTask<string?> GetEndpointUrlAsync(IResourceWithEndpoints? resourceWithEndpoints, string endpointName, CancellationToken cancellationToken)
    {
        if (resourceWithEndpoints is null)
        {
            return null;
        }

        var endpoint = resourceWithEndpoints.GetEndpoint(endpointName);
        return endpoint.Exists
            ? await EndpointHostHelpers.GetUrlWithTargetHostAsync(endpoint, cancellationToken).ConfigureAwait(false)
            : null;
    }

    internal async Task ConfigureEnvironmentVariables(EnvironmentCallbackContext context)
    {
        // Automatically copy all configuration that starts with ASPIRE_DASHBOARD to the dashboard.
        // Do this first so there is no chance to overwrite any explicit configuration.
        // Some values are skipped because they're mapped to the Dashboard option type.
        foreach (var (name, value) in configuration.AsEnumerable())
        {
            if (name.StartsWith("ASPIRE_DASHBOARD_", StringComparison.OrdinalIgnoreCase) &&
                value != null &&
                !s_suppressAutomaticConfigurationCopy.Contains(name))
            {
                context.EnvironmentVariables[name] = value;
            }
        }

        var options = dashboardOptions.Value;

        var environment = options.AspNetCoreEnvironment;
        var browserToken = options.DashboardToken;
        var otlpApiKey = options.OtlpApiKey;
        var apiKey = options.ApiKey;

        var resourceServiceUrl = await dashboardEndpointProvider.GetResourceServiceUriAsync(context.CancellationToken).ConfigureAwait(false);

        context.EnvironmentVariables[KnownAspNetCoreConfigNames.Environment] = environment;
        context.EnvironmentVariables[DashboardConfigNames.ResourceServiceUrlName.EnvVarName] = resourceServiceUrl;
        context.EnvironmentVariables[DashboardConfigNames.DashboardLaunchContextName.EnvVarName] = KnownDashboardLaunchContexts.AppHost;
        SetEnvironmentVariableWithFallback(
            context,
            DashboardConfigNames.DashboardApplicationName,
            "AppHost:DashboardApplicationName",
            transform: DashboardService.GetDashboardApplicationName);
        SetEnvironmentVariableWithFallback(
            context,
            DashboardConfigNames.DashboardDataDirectoryName,
            DashboardConfigNames.DashboardDataDirectoryName.ConfigKey);
        ResolveDashboardDataDirectory(context);
        SetEnvironmentVariableWithFallback(
            context,
            DashboardConfigNames.DashboardPersistenceModeName,
            "Aspire:Dashboard:PersistenceMode",
            defaultValue: "Run");

        PopulateDashboardUrls(context);

        var otlpHttp = ((IResourceWithEndpoints)context.Resource).GetEndpoint(KnownEndpointNames.OtlpHttpEndpointName, KnownNetworkIdentifiers.LocalhostNetwork);
        if (otlpHttp.Exists)
        {
            // Use explicitly defined allowed origins if configured.
            var allowedOrigins = configuration.GetString(KnownConfigNames.DashboardCorsAllowedOrigins, KnownConfigNames.Legacy.DashboardCorsAllowedOrigins);

            // If allowed origins are not configured then calculate allowed origins from endpoints.
            if (string.IsNullOrEmpty(allowedOrigins))
            {
                var model = context.ExecutionContext.Services.GetRequiredService<DistributedApplicationModel>();
                allowedOrigins = GetAllowedOriginsFromResourceEndpoints(model);
            }

            if (!string.IsNullOrEmpty(allowedOrigins))
            {
                context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpCorsAllowedOriginsKeyName.EnvVarName] = allowedOrigins;
                context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpCorsAllowedHeadersKeyName.EnvVarName] = "*";
            }
        }

        // Configure frontend browser token
        if (!string.IsNullOrEmpty(browserToken))
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardFrontendAuthModeName.EnvVarName] = "BrowserToken";
            context.EnvironmentVariables[DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName] = browserToken;
        }
        else
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardFrontendAuthModeName.EnvVarName] = "Unsecured";
        }

        // Configure resource service API key
        if (string.Equals(configuration["AppHost:ResourceService:AuthMode"], nameof(ResourceServiceAuthMode.ApiKey), StringComparison.OrdinalIgnoreCase)
            && configuration["AppHost:ResourceService:ApiKey"] is { Length: > 0 } resourceServiceApiKey)
        {
            context.EnvironmentVariables[DashboardConfigNames.ResourceServiceClientAuthModeName.EnvVarName] = nameof(ResourceServiceAuthMode.ApiKey);
            context.EnvironmentVariables[DashboardConfigNames.ResourceServiceClientApiKeyName.EnvVarName] = resourceServiceApiKey;
        }
        else
        {
            context.EnvironmentVariables[DashboardConfigNames.ResourceServiceClientAuthModeName.EnvVarName] = nameof(ResourceServiceAuthMode.Unsecured);
        }

        // Configure OTLP API key
        if (!string.IsNullOrEmpty(otlpApiKey))
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpAuthModeName.EnvVarName] = "ApiKey";
            context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.EnvVarName] = otlpApiKey;
        }
        else
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpAuthModeName.EnvVarName] = "Unsecured";
        }

        // Configure API key (for Telemetry API).
        if (!string.IsNullOrEmpty(apiKey))
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardApiAuthModeName.EnvVarName] = "ApiKey";
            context.EnvironmentVariables[DashboardConfigNames.DashboardApiPrimaryApiKeyName.EnvVarName] = apiKey;
        }
        else
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardApiAuthModeName.EnvVarName] = "Unsecured";
        }

        // Enable dashboard API
        context.EnvironmentVariables[DashboardConfigNames.DashboardAspireApiEnabledName.EnvVarName] = "true";

        // Change the dashboard formatter to use JSON so we can parse the logs and render them in the
        // via the ILogger.
        context.EnvironmentVariables["LOGGING__CONSOLE__FORMATTERNAME"] = "json";

        // Details for contacting AspireServer in an IDE debug session.
        if (configuration["DEBUG_SESSION_PORT"] is { Length: > 0 } sessionPort)
        {
            // DEBUG_SESSION_PORT env var is in the format localhost:port.
            // We assume the address is localhost and only want the port value.
            if (sessionPort.Split(':') is { Length: 2 } parts &&
                int.TryParse(parts[1], CultureInfo.InvariantCulture, out var port))
            {
                context.EnvironmentVariables[DashboardConfigNames.Legacy.DebugSessionPortName.EnvVarName] = port;
            }
            else
            {
                throw new InvalidOperationException($"Unexpected DEBUG_SESSION_PORT value. Expected localhost:port, got '{sessionPort}'.");
            }
        }
        if (configuration["DEBUG_SESSION_TOKEN"] is { Length: > 0 } sessionToken)
        {
            context.EnvironmentVariables[DashboardConfigNames.Legacy.DebugSessionTokenName.EnvVarName] = sessionToken;
        }
        if (configuration[KnownConfigNames.DcpInstanceIdPrefix] is { Length: > 0 } sessionDcpInstanceIdPrefix)
        {
            // DCP_INSTANCE_ID_PREFIX is a prefix, not a complete instance id. Use a
            // stable dashboard-specific suffix so dashboard telemetry can use the
            // same scoped DCP authorization path as other IDE endpoint requests.
            var separator = sessionDcpInstanceIdPrefix.EndsWith('-') ? string.Empty : "-";
            context.EnvironmentVariables[DashboardConfigNames.Legacy.DebugSessionDcpInstanceIdName.EnvVarName] = sessionDcpInstanceIdPrefix + separator + "dashboard";
        }
        if (configuration["DEBUG_SESSION_SERVER_CERTIFICATE"] is { Length: > 0 } sessionCertificate)
        {
            context.EnvironmentVariables[DashboardConfigNames.Legacy.DebugSessionServerCertificateName.EnvVarName] = sessionCertificate;
        }
        if (options.TelemetryOptOut is { } optOutValue)
        {
            context.EnvironmentVariables[DashboardConfigNames.Legacy.DebugSessionTelemetryOptOutName.EnvVarName] = optOutValue;
        }
    }

    // The dashboard process runs with its own install directory as the working directory, so a relative
    // data directory (from either the config key or the forwarded environment alias) is resolved against
    // the AppHost directory. Otherwise data would be written under the dashboard bundle, which may be read-only.
    private void ResolveDashboardDataDirectory(EnvironmentCallbackContext context)
    {
        if (configuration["AppHost:Directory"] is not { Length: > 0 } appHostDirectory)
        {
            return;
        }

        // Automatic forwarding preserves the configured key's spelling, so match it case-insensitively.
        var envVarName = DashboardConfigNames.DashboardDataDirectoryName.EnvVarName;
        foreach (var name in context.EnvironmentVariables.Keys.ToList())
        {
            if (string.Equals(name, envVarName, StringComparison.OrdinalIgnoreCase) &&
                context.EnvironmentVariables[name] is string dataDirectory &&
                !string.IsNullOrWhiteSpace(dataDirectory) &&
                !Path.IsPathFullyQualified(dataDirectory))
            {
                context.EnvironmentVariables[name] = Path.GetFullPath(dataDirectory, appHostDirectory);
            }
        }
    }

    private void SetEnvironmentVariableWithFallback(
        EnvironmentCallbackContext context,
        ConfigName configName,
        string fallbackConfigurationKey,
        string? defaultValue = null,
        Func<string, string>? transform = null)
    {
        if (!string.IsNullOrWhiteSpace(configuration[configName.EnvVarName]))
        {
            return;
        }

        var value = configuration[fallbackConfigurationKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            value = defaultValue;
        }
        else if (transform is not null)
        {
            value = transform(value);
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            context.EnvironmentVariables[configName.EnvVarName] = value;
        }
    }

    private class EndpointGenerationContext
    {
        public required string Scheme { get; init; }
        public string TargetHost { get; set; } = "localhost";
    }

    private void AddDashboardOtlpEndpoint(IResource dashboardResource, string? endpointUrl, string endpointName, EndpointGenerationContext context, string? transport = null)
    {
        EndpointAnnotation annotation;

        if (string.IsNullOrWhiteSpace(endpointUrl))
        {
            annotation = new EndpointAnnotation(ProtocolType.Tcp, name: endpointName, uriScheme: context.Scheme, isProxied: true, transport: transport)
            {
                TargetHost = context.TargetHost
            };
            LogEndpointAdded(endpointName, scheme: context.Scheme, host: context.TargetHost, port: null);
        }
        else
        {
            var address = BindingAddress.Parse(endpointUrl);
            annotation = new EndpointAnnotation(ProtocolType.Tcp, name: endpointName, uriScheme: address.Scheme, port: address.Port, isProxied: true, transport: transport)
            {
                TargetHost = address.Host
            };
            LogEndpointAdded(endpointName, scheme: address.Scheme, host: address.Host, port: address.Port);
        }

        dashboardResource.Annotations.Add(annotation);
    }

    /// <summary>
    /// Logs a debug message when a dashboard endpoint is added, indicating whether it was
    /// configured from an explicit URL or generated dynamically with a random port.
    /// </summary>
    private void LogEndpointAdded(string endpointName, string scheme, string host, int? port)
    {
        if (port is not null)
        {
            distributedApplicationLogger.LogDebug("Dashboard endpoint '{EndpointName}' configured: {Scheme}://{Host}:{Port}", endpointName, scheme, host, port);
        }
        else
        {
            distributedApplicationLogger.LogDebug("Dashboard endpoint '{EndpointName}' generated dynamically: {Scheme}://{Host}:<random> (no configured URL).", endpointName, scheme, host);
        }
    }

    private static void PopulateDashboardUrls(EnvironmentCallbackContext context)
    {
        var dashboardResource = (IResourceWithEndpoints)context.Resource;

        // We want to resolve the "target" URL for the dashboard to listen on.
        static ReferenceExpression GetTargetUrlExpression(EndpointReference e) =>
            ReferenceExpression.Create($"{e.Property(EndpointProperty.Scheme)}://{e.EndpointAnnotation.TargetHost}:{e.Property(EndpointProperty.TargetPort)}");

        var otlpGrpc = dashboardResource.GetEndpoint(KnownEndpointNames.OtlpGrpcEndpointName, KnownNetworkIdentifiers.LocalhostNetwork);
        if (otlpGrpc.Exists)
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpGrpcUrlName.EnvVarName] = GetTargetUrlExpression(otlpGrpc);
        }

        var otlpHttp = dashboardResource.GetEndpoint(KnownEndpointNames.OtlpHttpEndpointName, KnownNetworkIdentifiers.LocalhostNetwork);
        if (otlpHttp.Exists)
        {
            context.EnvironmentVariables[DashboardConfigNames.DashboardOtlpHttpUrlName.EnvVarName] = GetTargetUrlExpression(otlpHttp);
        }

        var frontendEndpoints = dashboardResource.GetEndpoints(KnownNetworkIdentifiers.LocalhostNetwork).ToList();
        var aspnetCoreUrls = new ReferenceExpressionBuilder();
        var first = true;

        // Turn http and https endpoints into a single ASPNETCORE_URLS environment variable.
        foreach (var e in frontendEndpoints.Where(e => e.EndpointName is "http" or "https"))
        {
            if (!first)
            {
                aspnetCoreUrls.AppendLiteral(";");
            }

            aspnetCoreUrls.Append($"{e.Property(EndpointProperty.Scheme)}://{e.EndpointAnnotation.TargetHost}:{e.Property(EndpointProperty.TargetPort)}");
            first = false;
        }

        if (!aspnetCoreUrls.IsEmpty)
        {
            // The URL that the dashboard binds to is proxied. We need to set the public URL to the proxied URL.
            // This lets the dashboard provide the correct URL to clients.
            // Prefer https endpoint for public URL if it exists.
            var publicEndpoint = frontendEndpoints.FirstOrDefault(e => e.EndpointName is "https") ?? frontendEndpoints.First(e => e.EndpointName is "http");
            if (publicEndpoint.Exists)
            {
                context.EnvironmentVariables[DashboardConfigNames.DashboardFrontendPublicUrlName.EnvVarName] = publicEndpoint.Url;
            }

            // Combine into a single expression
            context.EnvironmentVariables[DashboardConfigNames.DashboardFrontendUrlName.EnvVarName] = aspnetCoreUrls.Build();
        }
    }

    private static string? GetAllowedOriginsFromResourceEndpoints(DistributedApplicationModel model)
    {
        var allResourceEndpoints = model.Resources
            .Where(r => !string.Equals(r.Name, KnownResourceNames.AspireDashboard, StringComparisons.ResourceName))
            .SelectMany(r => r.Annotations)
            .OfType<EndpointAnnotation>()
            .ToList();

        var corsOrigins = new HashSet<string>(StringComparers.UrlHost);
        foreach (var endpoint in allResourceEndpoints)
        {
            if (endpoint.UriScheme is "http" or "https")
            {
                // Prefer allocated endpoint over EndpointAnnotation.Port.
                var origin = endpoint.AllocatedEndpoint?.UriString;
                var targetOrigin = (endpoint.TargetPort != null)
                    ? $"{endpoint.UriScheme}://localhost:{endpoint.TargetPort}"
                    : null;

                if (origin != null)
                {
                    corsOrigins.Add(origin);
                }
                if (targetOrigin != null)
                {
                    corsOrigins.Add(targetOrigin);
                }
            }
        }

        if (corsOrigins.Count > 0)
        {
            return string.Join(',', corsOrigins);
        }

        return null;
    }

    private async Task WatchDashboardLogsAsync(CancellationToken cancellationToken)
    {
        var loggerCache = new ConcurrentDictionary<string, ILogger>(StringComparer.Ordinal);
        var defaultDashboardLogger = loggerFactory.CreateLogger("Aspire.Hosting.Dashboard");

        var dashboardResourceTasks = new Dictionary<string, Task>();
        var runningDashboardResourceIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            await foreach (var notification in resourceNotificationService.WatchAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!string.Equals(notification.Resource.Name, KnownResourceNames.AspireDashboard, StringComparisons.ResourceName))
                {
                    continue;
                }

                // Track all dashboard resources and start watching their logs.
                // TODO: In the future when resources can restart, we should handle purging the taskCache.
                if (!dashboardResourceTasks.ContainsKey(notification.ResourceId))
                {
                    dashboardResourceTasks[notification.ResourceId] = WatchResourceLogsAsync(notification.ResourceId, loggerCache, defaultDashboardLogger, resourceLoggerService, loggerFactory, cancellationToken);
                }

                ReportUnexpectedDashboardExit(notification, runningDashboardResourceIds, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the application is shutting down.
        }
        catch (Exception ex)
        {
            defaultDashboardLogger.LogError(ex, "Error reading dashboard logs.");
        }

        // The watch task should already be logging exceptions, so we don't need to log them here.
        await Task.WhenAll(dashboardResourceTasks.Values).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void ReportUnexpectedDashboardExit(ResourceEvent notification, HashSet<string> runningDashboardResourceIds, CancellationToken cancellationToken)
    {
        // A dashboard with lifecycle commands (a project-backed dashboard) can be stopped or restarted on purpose,
        // which is indistinguishable from a crash here, and the user can restart it without restarting the AppHost.
        if (!notification.Resource.HasAnnotationOfType<ExcludeLifecycleCommandsAnnotation>())
        {
            return;
        }

        var state = notification.Snapshot.State?.Text;
        if (string.Equals(state, KnownResourceStates.Running, StringComparison.Ordinal))
        {
            runningDashboardResourceIds.Add(notification.ResourceId);
            return;
        }

        // Failures before the dashboard ever ran are already reported while waiting for it to start, and the
        // dashboard is expected to stop while the AppHost shuts down (which cancels this watch).
        if (state is not null &&
            KnownResourceStates.TerminalStates.Contains(state) &&
            runningDashboardResourceIds.Remove(notification.ResourceId) &&
            !cancellationToken.IsCancellationRequested)
        {
            distributedApplicationLogger.LogWarning(
                s_dashboardStoppedUnexpectedlyEventId,
                "The Aspire dashboard stopped unexpectedly (state: {State}, exit code: {ExitCode}). The dashboard is no longer available; restart the AppHost to restore it.",
                state,
                notification.Snapshot.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown");
        }
    }

    private static async Task WatchResourceLogsAsync(string dashboardResourceId,
                                                     ConcurrentDictionary<string, ILogger> loggerCache,
                                                     ILogger defaultDashboardLogger,
                                                     ResourceLoggerService resourceLoggerService,
                                                     ILoggerFactory loggerFactory,
                                                     CancellationToken cancellationToken)
    {
        try
        {
            // We turned on the JSON formatter for the logger, so we can log the log lines as JSON.
            await foreach (var batch in resourceLoggerService.WatchAsync(dashboardResourceId).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var logLine in batch)
                {
                    DashboardLogMessage? logMessage = null;
                    var content = logLine.Content;

                    try
                    {
                        if (TimestampParser.TryParseConsoleTimestamp(content, out var result))
                        {
                            content = result.Value.ModifiedText;
                        }

                        logMessage = JsonSerializer.Deserialize(content, DashboardLogMessageContext.Default.DashboardLogMessage);
                    }
                    catch (JsonException)
                    {
                        if (defaultDashboardLogger.IsEnabled(LogLevel.Debug))
                        {
                            defaultDashboardLogger.LogDebug("Failed to parse dashboard log line as JSON: {LogLine}", logLine.Content);
                        }

                        // Failed to parse, it's not JSON, just log the content as is.
                        var level = logLine.IsErrorMessage ? GetNonJsonErrorLogLevel(content) : LogLevel.Information;
                        defaultDashboardLogger.Log(level, 0, logLine.Content, null, (s, _) => s);
                    }

                    if (logMessage is not null)
                    {
                        LogMessage(loggerFactory, loggerCache, logMessage);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the application is shutting down.
        }
        catch (Exception ex)
        {
            defaultDashboardLogger.LogError(ex, "Error reading dashboard logs.");
        }
        finally
        {
            if (defaultDashboardLogger.IsEnabled(LogLevel.Debug))
            {
                defaultDashboardLogger.LogDebug("Stopped reading dashboard logs.");
            }
        }
    }

    private static void LogMessage(ILoggerFactory loggerFactory, ConcurrentDictionary<string, ILogger> loggerCache, DashboardLogMessage logMessage)
    {
        var logger = loggerCache.GetOrAdd(logMessage.Category, static (string category, ILoggerFactory loggerFactory) =>
        {
            // Dashboard logs arrive with their original category. Aspire's own categories start with
            // "Aspire.Dashboard." — trim that prefix so the resulting logger category reads naturally
            // (e.g. Aspire.Hosting.Dashboard.Model.IconResolver). Third-party categories (e.g.
            // Microsoft.AspNetCore.Server.Kestrel) get a "ThirdParty" segment so they can be filtered
            // with a single rule on "Aspire.Hosting.Dashboard.ThirdParty".
            if (category.StartsWith("Aspire.Dashboard.", StringComparison.Ordinal))
            {
                var categoryTrimmed = category["Aspire.Dashboard.".Length..];
                return loggerFactory.CreateLogger($"Aspire.Hosting.Dashboard.{categoryTrimmed}");
            }

            return loggerFactory.CreateLogger($"Aspire.Hosting.Dashboard.ThirdParty.{category}");
        },
        loggerFactory);

        if (logger.IsEnabled(logMessage.LogLevel))
        {
            // TODO: We should log the state as well.
            logger.Log(
                logMessage.LogLevel,
                logMessage.EventId,
                logMessage.Message,
                null,
                (s, _) => (logMessage.Exception is { } e) ? s + Environment.NewLine + e : s);
        }
    }

    public Task SubscribeAsync(IDistributedApplicationEventing eventing, DistributedApplicationExecutionContext execContext, CancellationToken cancellationToken)
    {
        if (execContext.IsRunMode)
        {
            eventing.Subscribe<BeforeStartEvent>(OnBeforeStartAsync);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        // Stop listening to logs if the lifecycle hook is disposed without the app being shutdown.
        _dashboardLogsCts?.Cancel();

        if (_dashboardLogsTask is not null)
        {
            try
            {
                await _dashboardLogsTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the application is shutting down.
            }
            catch (Exception ex)
            {
                distributedApplicationLogger.LogError(ex, "Unexpected error while watching dashboard logs.");
            }
        }

    }
}

internal sealed class DashboardLogMessage
{
    public string Timestamp { get; set; } = string.Empty;
    public int EventId { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter<LogLevel>))]
    public LogLevel LogLevel { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }
    public JsonObject? State { get; set; }
}

[JsonSerializable(typeof(DashboardLogMessage))]
internal sealed partial class DashboardLogMessageContext : JsonSerializerContext
{

}
