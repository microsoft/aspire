// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using Aspire.Dashboard.Api;
using Aspire.Dashboard.Authentication;
using Aspire.Dashboard.Authentication.Connection;
using Aspire.Dashboard.Authentication.OpenIdConnect;
using Aspire.Dashboard.Authentication.OtlpApiKey;
using Aspire.Dashboard.Components;
using Aspire.Dashboard.Components.Layout;
using Aspire.Shared;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp;
using Aspire.Dashboard.Otlp.Grpc;
using Aspire.Dashboard.Otlp.Http;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Recording;
using Aspire.Dashboard.Serialization;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Terminal;
using Aspire.Dashboard.Utils;
using Aspire.Hosting;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Server.Kestrel;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenIdConnectOptions = Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions;

namespace Aspire.Dashboard;

public sealed class DashboardWebApplication : IAsyncDisposable
{
    /// <summary>
    /// Exit code returned for unexpected startup errors.
    /// </summary>
    public const int ExitCodeUnexpectedError = DashboardExitCodes.UnexpectedError;

    /// <summary>
    /// Exit code returned when dashboard configuration is invalid.
    /// </summary>
    public const int ExitCodeValidationFailure = DashboardExitCodes.ValidationFailure;

    /// <summary>
    /// Exit code returned when the configured address is already in use.
    /// </summary>
    public const int ExitCodeAddressInUse = DashboardExitCodes.AddressInUse;

    private const string DashboardAntiForgeryCookieNamePrefix = ".Aspire.Dashboard.Antiforgery";
    private const string OtlpExporterEndpointConfigurationKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string DefaultOtlpServiceName = "aspire-dashboard";
    // Blazor discovers routed pages and layouts as Type values, then activates them and assigns
    // component parameters and [Inject] properties through reflection.
    // The explicit DynamicDependency annotations below can probably be removed once Blazor is
    // fully annotated for trimming and Native AOT.
    private const DynamicallyAccessedMemberTypes RuntimeActivatedComponentMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors |
        DynamicallyAccessedMemberTypes.PublicProperties |
        DynamicallyAccessedMemberTypes.NonPublicProperties;
    private readonly WebApplication _app;
    private readonly ILogger<DashboardWebApplication> _logger;
    private readonly IOptionsMonitor<DashboardOptions> _dashboardOptionsMonitor;
    private readonly IReadOnlyList<string> _validationFailures;
    private readonly List<Func<ResolvedEndpointInfo>> _frontendEndPointAccessor = new();
    private Func<ResolvedEndpointInfo>? _otlpServiceGrpcEndPointAccessor;
    private Func<ResolvedEndpointInfo>? _otlpServiceHttpEndPointAccessor;

    public List<Func<ResolvedEndpointInfo>> FrontendEndPointsAccessor
    {
        get
        {
            if (_frontendEndPointAccessor.Count == 0)
            {
                throw new InvalidOperationException("WebApplication not started yet.");
            }

            return _frontendEndPointAccessor;
        }
    }

    public Func<ResolvedEndpointInfo> FrontendSingleEndPointAccessor
    {
        get
        {
            if (_frontendEndPointAccessor.Count == 0)
            {
                throw new InvalidOperationException("WebApplication not started yet.");
            }
            else if (_frontendEndPointAccessor.Count > 1)
            {
                throw new InvalidOperationException("Multiple frontend endpoints.");
            }

            return _frontendEndPointAccessor[0];
        }
    }

    public Func<ResolvedEndpointInfo> OtlpServiceGrpcEndPointAccessor
    {
        get => _otlpServiceGrpcEndPointAccessor ?? throw new InvalidOperationException("WebApplication not started yet.");
    }

    public Func<ResolvedEndpointInfo> OtlpServiceHttpEndPointAccessor
    {
        get => _otlpServiceHttpEndPointAccessor ?? throw new InvalidOperationException("WebApplication not started yet.");
    }

    public IOptionsMonitor<DashboardOptions> DashboardOptionsMonitor => _dashboardOptionsMonitor;

    public IReadOnlyList<string> ValidationFailures => _validationFailures;

    public IServiceProvider Services { get; }

    /// <summary>
    /// Create a new instance of the <see cref="DashboardWebApplication"/> class.
    /// </summary>
    /// <param name="preConfigureBuilder">Configuration for the internal app builder *before* normal dashboard configuration is done. This is for unit testing.</param>
    /// <param name="options">Environment configuration for the internal app builder. This is for unit testing</param>
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Components.Layout.MainLayout))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Components.Layout.ResourcesLayout))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(ConsoleLogs))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Error))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Components.Pages.Extensions))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(GraphRedirect))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Home))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Login))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Metrics))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(NotFound))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Overview))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(ParametersRedirect))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(StructuredLogs))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Components.Pages.Terminals))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(TerminalWindow))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(TraceDetail))]
    [DynamicDependency(RuntimeActivatedComponentMembers, typeof(Traces))]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "AddRazorComponents and AddInteractiveServerComponents still warn that Blazor does not support trimming. Routed components and MainLayout are explicitly preserved, and circuit serialization uses generated Dashboard and Fluent UI contexts. Remove when Blazor supports trimming: https://aka.ms/aspnet/nativeaot.")]
    public DashboardWebApplication(
        Action<WebApplicationBuilder>? preConfigureBuilder = null,
        WebApplicationOptions? options = null)
    {
        DashboardExperienceComponents.PreserveLegacyComponents();

        var startupTimestamp = Stopwatch.GetTimestamp();

        // Workaround MaxItemCount regression. In .NET 8 the value is set via AppContext.
        // The issue doesn't appear to impact .NET 8, but setting this value ensures the dashbaord is always run with a consistent MaxItemCount value.
        AppContext.SetData("Microsoft.AspNetCore.Components.Web.Virtualization.Virtualize.MaxItemCount", 10_000);

        var builder = options is not null ? WebApplication.CreateBuilder(options) : WebApplication.CreateBuilder();

        // WebApplication.CreateBuilder already enables static web assets in the Development environment
        // using Environment.ApplicationName. The dashboard also needs its runtime static web assets
        // manifest in non-Development environments and when hosted under a different ApplicationName
        // (e.g. in tests or custom hosts). This is a no-op when published because the runtime manifest
        // does not exist.
        var dashboardAssemblyName = typeof(DashboardWebApplication).Assembly.GetName().Name;
        var isDefaultDashboardDevHost = builder.Environment.IsDevelopment() &&
            string.Equals(builder.Environment.ApplicationName, dashboardAssemblyName, StringComparison.Ordinal);
        if (!isDefaultDashboardDevHost && string.IsNullOrEmpty(builder.Configuration[WebHostDefaults.StaticWebAssetsKey]))
        {
            var runtimeManifestPath = ResolveStaticAssetsManifestPath(builder.Environment.ContentRootPath, AppContext.BaseDirectory, "runtime");
            if (runtimeManifestPath is not null)
            {
                var staticWebAssetsConfig = new ConfigurationBuilder()
                    .AddInMemoryCollection([new KeyValuePair<string, string?>(WebHostDefaults.StaticWebAssetsKey, runtimeManifestPath)])
                    .Build();
                StaticWebAssetsLoader.UseStaticWebAssets(builder.Environment, staticWebAssetsConfig);
            }
            else if (!builder.Environment.IsDevelopment())
            {
                builder.WebHost.UseStaticWebAssets();
            }
        }
        else if (!builder.Environment.IsDevelopment())
        {
            builder.WebHost.UseStaticWebAssets();
        }

        preConfigureBuilder?.Invoke(builder);

#if !DEBUG
        builder.Logging.AddFilter("Default", LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // Suppress TokenDeserializeException error log from anti-forgery.
        // When dashboard is upgrade or run in a container the old anti-forgery cookie is no longer valid on first request.
        // Silently ignore and allow anti-forgery to automatically create a new valid cookie.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Antiforgery.DefaultAntiforgery", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        builder.Logging.AddFilter("Microsoft.Extensions.Localization", LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.None);
#else

        // Log more when running the dashboard as debug.
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddFilter("Aspire.Dashboard", LogLevel.Debug);

        // Don't log routine dashboard HTTP request info or static file access
        // These logs generate a lot of noise when locally debugging.
        builder.Logging.AddFilter("Grpc", LogLevel.Information);
        builder.Logging.AddFilter("Aspire.Dashboard.Authentication", LogLevel.Information);
        builder.Logging.AddFilter("Aspire.Dashboard.Otlp", LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.Extensions.Localization", LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Cors", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.StaticAssets", LogLevel.Warning);
#endif

        // Allow for a user specified JSON config file on disk. Throw an error if the specified file doesn't exist.
        if (builder.Configuration.GetString(DashboardConfigNames.DashboardConfigFilePathName.ConfigKey,
                                            DashboardConfigNames.Legacy.DashboardConfigFilePathName.ConfigKey, fallbackOnEmpty: true) is { } configFilePath)
        {
            builder.Configuration.AddJsonFile(configFilePath, optional: false, reloadOnChange: true);
        }

        // Allow for a user specified config directory on disk (e.g. for Docker secrets). Throw an error if the specified directory doesn't exist.
        if (builder.Configuration.GetString(DashboardConfigNames.DashboardFileConfigDirectoryName.ConfigKey,
                                            DashboardConfigNames.Legacy.DashboardFileConfigDirectoryName.ConfigKey, fallbackOnEmpty: true) is { } fileConfigDirectory)
        {
            builder.Configuration.AddKeyPerFile(directoryPath: fileConfigDirectory, optional: false, reloadOnChange: true);
        }

        var dashboardConfigSection = builder.Configuration.GetSection("Dashboard");
        builder.Services.AddOptions<DashboardOptions>()
            .Bind(dashboardConfigSection)
            .ValidateOnStart();
        builder.Services.AddSingleton<IPostConfigureOptions<DashboardOptions>, PostConfigureDashboardOptions>();
        builder.Services.AddSingleton<IValidateOptions<DashboardOptions>, ValidateDashboardOptions>();

        // Telemetry must be available before options validation so failed startup attempts
        // can be recorded even though the host never starts.
        builder.Services.TryAddScoped<ComponentTelemetryContextProvider>();
        builder.Services.TryAddSingleton(new DashboardExperienceAvailability(DashboardExperienceComponents.IsLegacyAvailable));
        builder.Services.TryAddSingleton<DashboardTelemetryService>();
        builder.Services.TryAddSingleton(services => DashboardTelemetryConfiguration.Create(
            services.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<DashboardTelemetryManager>();
        builder.Services.AddHostedService(services => services.GetRequiredService<DashboardTelemetryManager>());
        builder.Services.AddSingleton<ILoggerProvider, TelemetryLoggerProvider>();
        builder.Services.AddSingleton<ITelemetryErrorRecorder, TelemetryErrorRecorder>();
        if (!string.IsNullOrWhiteSpace(builder.Configuration[OtlpExporterEndpointConfigurationKey]))
        {
            builder.Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing
                    // Diagnostic identity must not flow into product usage logs.
                    .ConfigureResource(resource => resource
                        .AddService(DefaultOtlpServiceName, autoGenerateServiceInstanceId: false)
                        // Reapply the detector after the fallback so OTEL_SERVICE_NAME and OTEL_RESOURCE_ATTRIBUTES
                        // from the application's IConfiguration retain their precedence.
                        .AddEnvironmentVariableDetector())
                    .AddAspNetCoreInstrumentation()
                    .AddSource(DashboardActivitySource.ActivitySourceName)
                    .AddSource(TracingSqliteConnection.ActivitySourceName)
                    .AddOtlpExporter());
        }

        var validDashboardOptions = TryGetDashboardOptions(builder, dashboardConfigSection, out var dashboardOptions, out var failureMessages);
        // Use the bound snapshot even when validation fails. Resolving options through DI
        // would throw instead of allowing startup failure telemetry to be recorded.
        builder.Services.TryAddSingleton(services => new DashboardStartupTelemetry(
            services.GetRequiredService<DashboardTelemetryService>(),
            dashboardOptions,
            startupTimestamp));

        if (!validDashboardOptions)
        {
            // The options have validation failures. Write them out to the user and return a non-zero exit code.
            // We don't want to start the app, but we need to build the app to access the logger to log the errors.
            _app = builder.Build();
            _dashboardOptionsMonitor = _app.Services.GetRequiredService<IOptionsMonitor<DashboardOptions>>();
            _validationFailures = failureMessages.ToList();
            _logger = GetLogger();
            Services = _app.Services;
            WriteVersion(_logger);
            WriteValidationFailures(_logger, _validationFailures);
            return;
        }
        else
        {
            _validationFailures = Array.Empty<string>();
        }

        // Recording mode (`aspire otel record`) runs the OTLP collector and storage without the UI. The frontend
        // endpoint still exists, but it only serves the recording control endpoint, health checks and telemetry API.
        var isRecording = dashboardOptions.Recording.Enabled;

        ConfigureKestrelEndpoints(builder, dashboardOptions);

        var browserHttpsPort = dashboardOptions.Frontend.GetEndpointAddresses().FirstOrDefault(IsHttpsOrNull)?.Port;
        var isAllHttps = browserHttpsPort is not null && IsHttpsOrNull(dashboardOptions.Otlp.GetGrpcEndpointAddress()) && IsHttpsOrNull(dashboardOptions.Otlp.GetHttpEndpointAddress());
        if (isAllHttps)
        {
            // Explicitly configure the HTTPS redirect port as we're possibly listening on multiple HTTPS addresses
            // if the dashboard OTLP URL is configured to use HTTPS too
            builder.Services.Configure<HttpsRedirectionOptions>(options => options.HttpsPort = browserHttpsPort);
        }

        builder.Services.AddSingleton<IPolicyEvaluator, AspirePolicyEvaluator>();

        ConfigureAuthentication(builder, dashboardOptions);

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, DashboardJsonSerializerContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(1, OtlpJsonSerializerContext.Default);
        });

        // Add services to the container.
        builder.Services.AddRazorComponents().AddInteractiveServerComponents(options =>
        {
#pragma warning disable FLUENTUI0001 // Fluent UI Native AOT serialization support is experimental.
#pragma warning disable ASPNETCORE9004 // Native AOT resolver composition is experimental in .NET 11.
            options.JsonTypeInfoResolvers.Add(FluentUIJsonSerializerContext.Default);
            options.JsonTypeInfoResolvers.Add(DashboardJsonSerializerContext.Default);
#pragma warning restore ASPNETCORE9004
#pragma warning restore FLUENTUI0001
        });
        // Browser storage reads return protected dashboard customizations over the Blazor hub.
        builder.Services.AddServerSideBlazor().AddHubOptions(options => options.MaximumReceiveMessageSize = 64 * 1024);
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            // Limit to compressing static text assets to mitigate user supplied data being compressed over HTTPS
            // See https://learn.microsoft.com/aspnet/core/performance/response-compression#compression-with-https for more information
            options.MimeTypes = ["text/javascript", "application/javascript", "text/css", "image/svg+xml"];
        });
        builder.Services.AddHealthChecks();
        if (dashboardOptions.Otlp.Cors.IsCorsEnabled)
        {
            builder.Services.AddCors(options =>
            {
                options.AddPolicy(OtlpHttpEndpointsBuilder.CorsPolicyName, builder =>
                {
                    var corsOptions = dashboardOptions.Otlp.Cors;

                    builder.WithOrigins(corsOptions.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    builder.SetIsOriginAllowedToAllowWildcardSubdomains();

                    // By default, allow headers in the implicit safelist and X-Requested-With. This matches OTLP collector CORS behavior.
                    // Implicit safelist: https://developer.mozilla.org/en-US/docs/Glossary/CORS-safelisted_request_header
                    // OTLP collector: https://github.com/open-telemetry/opentelemetry-collector/blob/685625abb4703cb2e45a397f008127bbe2ba4c0e/config/confighttp/README.md#server-configuration
                    var allowedHeaders = !string.IsNullOrEmpty(corsOptions.AllowedHeaders)
                        ? corsOptions.AllowedHeaders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : ["X-Requested-With"];
                    builder.WithHeaders(allowedHeaders);

                    // Hardcode to allow only POST methods. OTLP is always sent in POST request bodies.
                    builder.WithMethods(HttpMethods.Post);
                });
            });
        }

        // Add Forwarded Headers support so that the dashboard can be run behind a reverse proxy.
        // Verify they are enabled by looking at the value of ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED
        if (builder.Configuration.GetBool(DashboardConfigNames.ForwardedHeaders.ConfigKey) ?? false)
        {
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto;

                // Only loopback proxies are allowed by default. Clear that restriction because forwarders are
                // being enabled by explicit configuration.
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            });
        }

        // Data from the server.
        builder.Services.TryAddSingleton<DashboardActivitySource>();
        builder.Services.TryAddSingleton<DashboardClient>();
        // Interactions must remain connected to the live AppHost while historical data is selected, so resolve this
        // keyed service from DashboardClient rather than the scoped SelectedDashboardClient.
        builder.Services.AddKeyedSingleton<IDashboardClient>(DashboardClient.LiveAppHostServiceKey,
            (services, _) => services.GetRequiredService<DashboardClient>());
        builder.Services.AddSingleton<DashboardDataSourcePool>();
        builder.Services.AddHostedService<DashboardDataSourceInitializer>();
        builder.Services.AddScoped<DashboardDataSource>();
        builder.Services.AddScoped<IDashboardRunSelection>(services => services.GetRequiredService<DashboardDataSource>());
        // TryAdd, so a preConfigureBuilder callback can substitute the client. That callback runs before this method,
        // and the last registration wins, so a plain AddScoped here would silently override the substitute. The
        // Playwright fixture relies on this to serve a mock AppHost.
        builder.Services.TryAddScoped<IDashboardClient, SelectedDashboardClient>();

        builder.Services.TryAddSingleton<Aspire.Dashboard.Model.INotificationService, Aspire.Dashboard.Model.NotificationService>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddScoped<DashboardCommandExecutor>();

        builder.Services.AddSingleton<PauseManager>();

        // OTLP services.
        builder.Services.AddGrpc();
        builder.Services.AddRequestDecompression();
        builder.Services.TryAddSingleton<ITemporaryStorage, TemporaryStorage>();
        builder.Services.AddSingleton<DashboardRunStore>();
        builder.Services.AddSingleton<IDashboardRunStore>(services => services.GetRequiredService<DashboardRunStore>());
        // Tags, resource display preferences and pinned metrics are kept in the browser's local storage, so each circuit loads its own.
        builder.Services.AddSingleton<LocalStorageLocks>();
        builder.Services.AddScoped<ResourceTagStore>();
        builder.Services.AddScoped<ResourceDisplayStore>();
        builder.Services.AddScoped<MetricPinStore>();
        // TryAdd for the same reason as IDashboardClient above: the factory decides which resource repository the
        // dashboard reads from, so a substituted client is only actually reachable if its factory survives too.
        builder.Services.TryAddSingleton<IRepositoryFactory, RepositoryFactory>();
        builder.Services.AddSingleton(services => services.GetRequiredService<DashboardDataSourcePool>().Current.TelemetryRepository);
        // OTLP ingestion and telemetry mutations always target the current dashboard run, even when a browser circuit selects a historical run.
        builder.Services.AddSingleton<ITelemetryRepositoryWriter>(services =>
            (ITelemetryRepositoryWriter)services.GetRequiredService<ITelemetryRepository>());
        builder.Services.AddSingleton(services => services.GetRequiredService<DashboardDataSourcePool>().Current.ResourceRepository);
        builder.Services.AddSingleton<IResourceRepositoryWriter>(services =>
            (IResourceRepositoryWriter)services.GetRequiredService<IResourceRepository>());
        builder.Services.AddTransient<StructuredLogsViewModel>();

        builder.Services.AddTransient<OtlpLogsService>();
        builder.Services.AddTransient<OtlpTraceService>();
        builder.Services.AddTransient<OtlpMetricsService>();

        // Telemetry API.
        builder.Services.AddSingleton<TelemetryApiService>();

        builder.Services.AddTransient<TracesViewModel>();
        builder.Services.AddSingleton<IOutgoingPeerResolver, ResourceOutgoingPeerResolver>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IOutgoingPeerResolver, DashboardSqliteOutgoingPeerResolver>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IOutgoingPeerResolver, BrowserLinkOutgoingPeerResolver>());

        builder.Services.AddFluentUIComponents();
        builder.Services.AddScoped<NavigationDialogService>();
        builder.Services.AddScoped<IDialogService>(services => services.GetRequiredService<NavigationDialogService>());

        builder.Services.AddSingleton<IconResolver>();
        builder.Services.AddSingleton<IVolumePathLauncher, VolumePathLauncher>();

        builder.Services.AddScoped<IThemeResolver, BrowserThemeResolver>();
        builder.Services.AddScoped<ThemeManager>();
        // ShortcutManager is scoped because we want shortcuts to apply one browser window.
        builder.Services.AddScoped<ShortcutManager>();
        builder.Services.AddScoped<ConsoleLogsManager>();
        builder.Services.AddScoped<ConsoleLogsFetcher>();
        builder.Services.AddScoped<TelemetryExportService>();
        builder.Services.AddScoped<TelemetryImportService>();
        builder.Services.AddSingleton<IInstrumentUnitResolver, DefaultInstrumentUnitResolver>();

        // Time zone is set by the browser.
        builder.Services.AddScoped<BrowserTimeProvider>();
        builder.Services.AddScoped<ILocalStorage, LocalBrowserStorage>();
        builder.Services.AddScoped<ISessionStorage, SessionBrowserStorage>();

        builder.Services.AddSingleton<IKnownPropertyLookup, KnownPropertyLookup>();

        // Resolves per-replica HMP v1 producer streams server-side from the live
        // resource snapshot stream. Default impl looks up by display name and
        // replica index in IDashboardClient and connects to the consumer UDS
        // path the AppHost stamped onto the snapshot.
        builder.Services.TryAddSingleton<Aspire.Dashboard.Terminal.ITerminalConnectionResolver>(services =>
            new Aspire.Dashboard.Terminal.DefaultTerminalConnectionResolver(services.GetRequiredService<DashboardClient>()));
        builder.Services.TryAddSingleton<TerminalViewSessionRegistry>();

        builder.Services.AddScoped<DimensionManager>();
        builder.Services.AddScoped<DashboardDialogService>();
        builder.Services.AddSingleton(new OtlpEndpointInfo(
            () => _otlpServiceGrpcEndPointAccessor?.Invoke(),
            () => _otlpServiceHttpEndPointAccessor?.Invoke()));
        builder.Services.AddScoped<DashboardMessageBarService>();
        if (isRecording)
        {
            builder.Services.AddSingleton<RecordingSession>();
            builder.Services.AddHostedService<RecordingHostedService>();

            // The recording is written to its output while the host stops. The default 30 second shutdown timeout is
            // too short for a large recording, and the work can't be resumed if it's abandoned.
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(10));
        }
        else if (!string.IsNullOrEmpty(dashboardOptions.Import.FilePath))
        {
            // Registered after DashboardDataSourceInitializer so the current run's schema exists before importing.
            builder.Services.AddHostedService<StartupImportHostedService>();
        }
        builder.Services.AddScoped<ParameterInteractionState>();
        builder.Services.AddScoped<ResourceMenuBuilder>();
        builder.Services.AddScoped<ResourcePaneState>();
        builder.Services.AddScoped<TerminalDockState>();
        builder.Services.AddScoped<DashboardViewPreferences>();
        builder.Services.AddScoped<StructuredLogMenuBuilder>();
        builder.Services.AddScoped<SpanMenuBuilder>();
        builder.Services.AddScoped<TraceMenuBuilder>();

        builder.Services.AddLocalization();

        builder.Services.AddAntiforgery(options =>
        {
            var applicationNameKey = DashboardApplicationNameKey.Create(dashboardOptions.GetApplicationNameOrDefault());
            options.Cookie.Name = $"{DashboardAntiForgeryCookieNamePrefix}.{applicationNameKey}";
        });

        _app = builder.Build();

        _dashboardOptionsMonitor = _app.Services.GetRequiredService<IOptionsMonitor<DashboardOptions>>();

        Services = _app.Services;
        _logger = GetLogger();

        var supportedCultureNames = GlobalizationHelpers.ExpandedLocalizedCultures
            .SelectMany(kvp => kvp.Value)
            .Select(c => c.Name)
            .ToArray();

        _app.UseRequestLocalization(new RequestLocalizationOptions()
            .AddSupportedCultures(supportedCultureNames)
            .AddSupportedUICultures(supportedCultureNames));

        WriteVersion(_logger);

        _app.Lifetime.ApplicationStarted.Register(() =>
        {
            Services.GetRequiredService<DashboardStartupTelemetry>().RecordSuccess();

            ResolvedEndpointInfo? frontendEndpointInfo = null;
            if (_frontendEndPointAccessor.Count > 0)
            {
                if (dashboardOptions.Otlp.Cors.IsCorsEnabled)
                {
                    var corsOptions = _app.Services.GetRequiredService<IOptions<CorsOptions>>().Value;

                    // Default policy allows the dashboard's origins.
                    // This is added so CORS middleware doesn't report failure for dashboard browser requests that include an origin header.
                    // Needs to be added once app is started so the resolved frontend endpoint can be used.
                    corsOptions.AddDefaultPolicy(builder =>
                    {
                        builder.WithOrigins(_frontendEndPointAccessor.Select(accessor => accessor().GetResolvedAddress()).ToArray());
                        builder.AllowAnyHeader();
                        builder.AllowAnyMethod();
                    });
                }

                frontendEndpointInfo = _frontendEndPointAccessor[0]();
                _logger.LogInformation("Now listening on: {DashboardUri}", frontendEndpointInfo.GetResolvedAddress());
            }

            if (_otlpServiceGrpcEndPointAccessor != null)
            {
                // This isn't used by dotnet watch but still useful to have for debugging
                _logger.LogInformation("OTLP/gRPC listening on: {OtlpEndpointUri}", _otlpServiceGrpcEndPointAccessor().GetResolvedAddress());
            }
            if (_otlpServiceHttpEndPointAccessor != null)
            {
                // This isn't used by dotnet watch but still useful to have for debugging
                _logger.LogInformation("OTLP/HTTP listening on: {OtlpEndpointUri}", _otlpServiceHttpEndPointAccessor().GetResolvedAddress());
            }
            // Only show OTLP security warning if OTLP endpoints are configured
            if ((_otlpServiceGrpcEndPointAccessor != null || _otlpServiceHttpEndPointAccessor != null) &&
                _dashboardOptionsMonitor.CurrentValue.Otlp.AuthMode == OtlpAuthMode.Unsecured)
            {
                _logger.LogWarning("OTLP server is unsecured. Untrusted apps can send telemetry to the dashboard. For more information, visit https://go.microsoft.com/fwlink/?linkid=2267030");
            }

            _logger.LogDebug("Dashboard API disabled: {ApiDisabled}", _dashboardOptionsMonitor.CurrentValue.Api.Disabled.GetValueOrDefault());

            // Only show API security warning if API is enabled and unsecured
            // API runs on the frontend endpoint (no separate accessor needed)
            if (!_dashboardOptionsMonitor.CurrentValue.Api.Disabled.GetValueOrDefault() &&
                _dashboardOptionsMonitor.CurrentValue.Api.AuthMode == ApiAuthMode.Unsecured)
            {
                _logger.LogWarning("Dashboard API is unsecured. Untrusted apps can access sensitive telemetry data.");
            }

            if (isRecording)
            {
                PrintRecordingSummary();
            }
            else
            {
                PrintSummary(frontendEndpointInfo);
            }

        });

        // Redirect standalone app-model requests to the overview, or to structured logs for the legacy UI.
        // This is done to avoid immediately navigating in the Blazor app.
        // Only redirect frontend requests. OTLP-only endpoints don't serve the UI, so a redirect there points to a 404.
        if (!isRecording)
        {
            UseFrontendRedirects(_app);
        }

        if (!string.IsNullOrEmpty(dashboardOptions.Otlp.Cors.AllowedOrigins))
        {
            // Only add CORS middleware when there is CORS configuration.
            // The default policy only allows the dashboard origin. Certain endpoints expose CORS for external origins, e.g. OTLP HTTP endpoints.
            _app.UseCors();
        }

        // Use Forwarded Headers middleware if configured. This must run before token validation because sign-in cookie
        // behavior depends on the normalized request scheme.
        if (builder.Configuration.GetBool(DashboardConfigNames.ForwardedHeaders.ConfigKey) ?? false)
        {
            _app.UseForwardedHeaders();
        }

        if (isRecording)
        {
            ConfigureRecordingPipeline(_app, dashboardOptions, isAllHttps);
        }
        else
        {
            ConfigureFrontendPipeline(dashboardOptions, isAllHttps);
        }
    }

    private static void UseFrontendRedirects(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.IsFrontendConnection() &&
                context.Request.Path.Value is { } requestPath &&
                TargetLocationInterceptor.GetStandaloneLocation(requestPath) is { } standaloneLocation)
            {
                var client = context.RequestServices.GetRequiredService<IDashboardClient>();
                if (!client.IsEnabled)
                {
                    context.Response.Redirect(standaloneLocation);
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Configures the request pipeline for recording mode: OTLP ingestion, the telemetry API, health checks and the
    /// recording control endpoint. Nothing that serves or protects the browser UI is mapped.
    /// </summary>
    private static void ConfigureRecordingPipeline(WebApplication app, DashboardOptions dashboardOptions, bool isAllHttps)
    {
        if (isAllHttps)
        {
            app.UseHttpsRedirection();
        }

        app.UseAuthorization();

        // Malformed compressed bodies can return 500 instead of 400 on endpoints that don't handle decoder exceptions.
        // OTLP/HTTP handles these exceptions in its request reader.
        app.UseRequestDecompression();

        app.MapHttpOtlpApi(dashboardOptions.Otlp);
        app.MapGrpcService<OtlpGrpcMetricsService>();
        app.MapGrpcService<OtlpGrpcTraceService>();
        app.MapGrpcService<OtlpGrpcLogsService>();

        app.MapTelemetryApi(dashboardOptions);
        app.MapRecordingApi();
        app.MapDashboardHealthChecks();
    }

    private void ConfigureFrontendPipeline(DashboardOptions dashboardOptions, bool isAllHttps)
    {
        _app.UseMiddleware<ValidateTokenMiddleware>();
        _app.UseMiddleware<DashboardExperienceRedirectMiddleware>();

        // Configure the HTTP request pipeline.
        if (!_app.Environment.IsDevelopment())
        {
            _app.UseExceptionHandler("/error");
            if (isAllHttps)
            {
                _app.UseHsts();
            }
        }

        _app.UseResponseCompression();

        _app.UseStatusCodePagesWithReExecute("/error/{0}");

        if (isAllHttps)
        {
            _app.UseHttpsRedirection();
        }

        _app.UseAuthorization();

        // Malformed compressed bodies can return 500 instead of 400 on endpoints that don't handle decoder exceptions.
        // OTLP/HTTP handles these exceptions in its request reader.
        _app.UseRequestDecompression();

        _app.UseMiddleware<BrowserSecurityHeadersMiddleware>();
        _app.UseAntiforgery();
        _app.UseWebSockets();

        // Browsers don't apply CORS restrictions to WebSocket upgrades. Only the
        // dashboard frontend should establish a Blazor circuit, so reject cross-site
        // upgrades before SignalR allocates a connection or circuit.
        _app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/_blazor", StringComparisons.UrlPath) &&
                context.WebSockets.IsWebSocketRequest &&
                !WebSocketOriginValidator.IsSameOrigin(context, out var originLogValue))
            {
                _logger.LogWarning("Rejecting Blazor WebSocket upgrade with disallowed Origin '{Origin}'.", originLogValue);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Origin not allowed.").ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        var staticAssetsManifestPath = ResolveStaticAssetsManifestPath(_app.Environment.ContentRootPath, AppContext.BaseDirectory);
        _app.MapStaticAssets(staticAssetsManifestPath);

        _app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options =>
            {
                options.DisableWebSocketCompression = dashboardOptions.Frontend.DisableWebSocketCompression;
            })
            .WithStaticAssets(staticAssetsManifestPath);

        // Terminal WebSocket proxy
        _app.MapTerminalWebSocket();

        // OTLP HTTP services.
        _app.MapHttpOtlpApi(dashboardOptions.Otlp);

        // OTLP gRPC services.
        _app.MapGrpcService<OtlpGrpcMetricsService>();
        _app.MapGrpcService<OtlpGrpcTraceService>();
        _app.MapGrpcService<OtlpGrpcLogsService>();

        _app.MapTelemetryApi(dashboardOptions);
        _app.MapDashboardApi(dashboardOptions);
        _app.MapDashboardHealthChecks();
    }

    internal static string? ResolveStaticAssetsManifestPath(string contentRootPath, string baseDirectory, string manifestKind = "endpoints")
    {
        var manifestFileName = $"{typeof(DashboardWebApplication).Assembly.GetName().Name}.staticwebassets.{manifestKind}.json";
        var baseDirectoryPath = Path.Combine(baseDirectory, manifestFileName);
        if (File.Exists(baseDirectoryPath))
        {
            return baseDirectoryPath;
        }

        var contentRootManifestPath = Path.Combine(contentRootPath, manifestFileName);
        if (File.Exists(contentRootManifestPath))
        {
            return contentRootManifestPath;
        }

        return null;
    }

    private void PrintRecordingSummary()
    {
        // In recording mode the frontend endpoint is the control endpoint: it serves the stop endpoint, not a UI.
        var controlAddress = _frontendEndPointAccessor.Count > 0
            ? _frontendEndPointAccessor[0]().GetResolvedAddress(replaceIPAnyWithLocalhost: true)
            : null;
        var otlpGrpcAddress = _otlpServiceGrpcEndPointAccessor?.Invoke().GetResolvedAddress(replaceIPAnyWithLocalhost: true);
        var otlpHttpAddress = _otlpServiceHttpEndPointAccessor?.Invoke().GetResolvedAddress(replaceIPAnyWithLocalhost: true);

        Services.GetRequiredService<RecordingSession>().OnStarted(controlAddress, otlpGrpcAddress, otlpHttpAddress);
    }

    private void PrintSummary(ResolvedEndpointInfo? frontendEndpointInfo)
    {
        var options = _app.Services.GetRequiredService<IOptionsMonitor<DashboardOptions>>().CurrentValue;
        var suppressBrowserToken = _app.Configuration.GetBool(KnownConfigNames.DashboardSuppressBrowserTokenInOutput) ?? false;
        var token = !suppressBrowserToken && options.Frontend.AuthMode == FrontendAuthMode.BrowserToken
            ? options.Frontend.BrowserToken
            : null;
        var frontendAddress = frontendEndpointInfo?.GetResolvedAddress(replaceIPAnyWithLocalhost: true);
        var otlpGrpcAddress = _otlpServiceGrpcEndPointAccessor?.Invoke().GetResolvedAddress(replaceIPAnyWithLocalhost: true);
        var otlpHttpAddress = _otlpServiceHttpEndPointAccessor?.Invoke().GetResolvedAddress(replaceIPAnyWithLocalhost: true);

        var isContainer = _app.Configuration.GetBool(KnownConfigNames.DotnetRunningInContainer) ?? false;

        LoggingHelpers.WriteDashboardSummary(
            _logger,
            frontendAddress,
            otlpGrpcAddress,
            otlpHttpAddress,
            token,
            isContainer);
    }

    private ILogger<DashboardWebApplication> GetLogger()
    {
        return _app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<DashboardWebApplication>();
    }

    private static void WriteValidationFailures(ILogger<DashboardWebApplication> logger, IReadOnlyList<string> validationFailures)
    {
        logger.LogError("Failed to start the dashboard due to {Count} configuration error(s).", validationFailures.Count);
        foreach (var message in validationFailures)
        {
            logger.LogError("{ErrorMessage}", message);
        }
    }

    private static void WriteVersion(ILogger<DashboardWebApplication> logger)
    {
        if (AssemblyVersionHelper.GetInformationalVersion(typeof(DashboardWebApplication).Assembly) is { Length: > 0 } informationalVersion)
        {
            // Write version at info level so it's written to the console by default. Help us debug user issues.
            // Display version and commit like 8.0.0-preview.2.23619.3+17dd83f67c6822954ec9a918ef2d048a78ad4697
            logger.LogInformation("Aspire dashboard version: {Version}", informationalVersion);
        }
    }

    /// <summary>
    /// Load <see cref="DashboardOptions"/> from configuration without using DI. This performs
    /// the same steps as getting the options from DI but without the need for a service provider.
    /// </summary>
    private static bool TryGetDashboardOptions(WebApplicationBuilder builder, IConfigurationSection dashboardConfigSection, out DashboardOptions dashboardOptions, out IEnumerable<string> failureMessages)
    {
        dashboardOptions = new DashboardOptions();
        dashboardConfigSection.Bind(dashboardOptions);
        new PostConfigureDashboardOptions(builder.Configuration).PostConfigure(name: string.Empty, dashboardOptions);
        var result = new ValidateDashboardOptions().Validate(name: string.Empty, dashboardOptions);
        if (result.Failed)
        {
            failureMessages = result.Failures;
            return false;
        }
        else
        {
            failureMessages = Array.Empty<string>();
            return true;
        }
    }

    // Kestrel endpoints are loaded from configuration. This is done so that advanced configuration of endpoints is
    // possible from the caller. e.g., using environment variables to configure each endpoint's TLS certificate.
    private void ConfigureKestrelEndpoints(WebApplicationBuilder builder, DashboardOptions dashboardOptions)
    {
        var endpoints = new List<EndpointInfo>();
        var frontendAddresses = dashboardOptions.Frontend.GetEndpointAddresses();
        for (var i = 0; i < frontendAddresses.Count; i++)
        {
            var fontendUrl = frontendAddresses[i];
            var name = $"Browser{i}";
            EndpointInfo.TryAddEndpoint(endpoints, fontendUrl, name, httpProtocols: null, requireCertificate: false, connectionType: ConnectionType.Frontend);
        }
        EndpointInfo.TryAddEndpoint(endpoints, dashboardOptions.Otlp.GetGrpcEndpointAddress(), "OtlpGrpc", httpProtocols: HttpProtocols.Http2, requireCertificate: dashboardOptions.Otlp.AuthMode == OtlpAuthMode.ClientCertificate, connectionType: ConnectionType.OtlpGrpc);
        EndpointInfo.TryAddEndpoint(endpoints, dashboardOptions.Otlp.GetHttpEndpointAddress(), "OtlpHttp", httpProtocols: HttpProtocols.Http1AndHttp2, requireCertificate: dashboardOptions.Otlp.AuthMode == OtlpAuthMode.ClientCertificate, connectionType: ConnectionType.OtlpHttp);

        var initialValues = new Dictionary<string, string?>();
        foreach (var (address, addressEndpoints) in EndpointInfo.GroupEndpointsByAddress(endpoints))
        {
            // If endpoint uses HTTPS then OR protocols.
            // If endpoint doesn't use HTTPs then AND protocols together. If an endpoint is combined with OTLP GRPC then it will be H2 only.
            var isHttps = address.Scheme == "https";
            var notNullProtocols = addressEndpoints.Select(m => m.HttpProtocols).OfType<HttpProtocols>().ToList();
            var protocol = notNullProtocols.Count == 0
                    ? (HttpProtocols?)null
                    : notNullProtocols.Aggregate((acc, p) => !isHttps ? acc & p : acc | p);

            AddEndpointConfiguration(
                initialValues,
                string.Join("-", addressEndpoints.Select(m => m.Name)),
                address.ToString(),
                protocol,
                addressEndpoints.Any(m => m.RequireCertificate));
        }

        static void AddEndpointConfiguration(Dictionary<string, string?> values, string endpointName, string url, HttpProtocols? protocols = null, bool requiredClientCertificate = false)
        {
            values[$"Kestrel:Endpoints:{endpointName}:Url"] = url;

            if (protocols != null)
            {
                values[$"Kestrel:Endpoints:{endpointName}:Protocols"] = protocols.ToString();
            }

            if (requiredClientCertificate && IsHttpsOrNull(BindingAddress.Parse(url)))
            {
                values[$"Kestrel:Endpoints:{endpointName}:ClientCertificateMode"] = ClientCertificateMode.RequireCertificate.ToString();
            }
        }

        builder.Configuration.AddInMemoryCollection(initialValues);

        // Use ConfigurationLoader to augment the endpoints that Kestrel created from configuration
        // with extra settings. e.g., UseOtlpConnection for the OTLP endpoint.
        builder.WebHost.ConfigureKestrel((context, serverOptions) =>
        {
            var logger = serverOptions.ApplicationServices.GetRequiredService<ILogger<DashboardWebApplication>>();

            var kestrelSection = context.Configuration.GetSection("Kestrel");
            var configurationLoader = serverOptions.Configure(kestrelSection);
            var groupedEndpoints = EndpointInfo.GroupEndpointsByAddress(endpoints);

            foreach (var (address, addressEndpoints) in groupedEndpoints)
            {
                var name = string.Join("-", addressEndpoints.Select(m => m.Name));
                var connectionTypes = addressEndpoints.Select(m => m.ConnectionType).ToList();

                configurationLoader.Endpoint(name, endpointConfiguration =>
                {
                    endpointConfiguration.ListenOptions.UseConnectionTypes(connectionTypes);

                    logger.LogTrace(
                        """
                        Endpoint {Name}:
                        - Listening on {Url}
                        - Connection types: {ConnectionTypes}
                        - IsHttps: {IsHttps}
                        - HttpProtocols: {HttpProtocols}
                        """, name, address, string.Join(", ", connectionTypes), endpointConfiguration.IsHttps, endpointConfiguration.ListenOptions.Protocols);

                    if (!endpointConfiguration.IsHttps && connectionTypes.Contains(ConnectionType.Frontend) && endpointConfiguration.ListenOptions.Protocols == HttpProtocols.Http2)
                    {
                        logger.LogWarning(
                            "The dashboard is configured with a shared endpoint for browser access and the OTLP service. " +
                            "The endpoint doesn't use TLS so browser access is only possible via a TLS terminating proxy.");
                    }

                    foreach (var connectionType in connectionTypes)
                    {
                        switch (connectionType)
                        {
                            case ConnectionType.Frontend:
                                // Only the last endpoint is accessible. Tests should only need one but
                                // this will need to be improved if that changes.
                                _frontendEndPointAccessor.Add(CreateEndPointAccessor(endpointConfiguration));
                                break;
                            case ConnectionType.OtlpGrpc:
                                _otlpServiceGrpcEndPointAccessor ??= CreateEndPointAccessor(endpointConfiguration);
                                break;
                            case ConnectionType.OtlpHttp:
                                _otlpServiceHttpEndPointAccessor ??= CreateEndPointAccessor(endpointConfiguration);
                                break;
                        }
                    }

                    if (endpointConfiguration.HttpsOptions.ClientCertificateMode == ClientCertificateMode.RequireCertificate)
                    {
                        // Allow invalid certificates when creating the connection. Certificate validation is done in the auth middleware.
                        endpointConfiguration.HttpsOptions.ClientCertificateValidation = (certificate, chain, sslPolicyErrors) =>
                        {
                            return true;
                        };
                    }
                });
            }
        });

        static Func<ResolvedEndpointInfo> CreateEndPointAccessor(EndpointConfiguration endpointConfiguration)
        {
            // We want to provide a way for someone to get the IP address of an endpoint.
            // However, if a dynamic port is used, the port is not known until the server is started.
            // Instead of returning the ListenOption's endpoint directly, we provide a func that returns the endpoint.
            // The endpoint on ListenOptions is updated after binding, so accessing it via the func after the server
            // has started returns the resolved port.
            var address = BindingAddress.Parse(endpointConfiguration.ConfigSection["Url"]!);
            return () =>
            {
                var endpoint = endpointConfiguration.ListenOptions.IPEndPoint!;

                return new ResolvedEndpointInfo(address, endpoint, endpointConfiguration.IsHttps);
            };
        }
    }

    private static void ConfigureAuthentication(WebApplicationBuilder builder, DashboardOptions dashboardOptions)
    {
        var authentication = builder.Services
            .AddAuthentication(o => o.DefaultScheme = ConfigureDefaultAuthScheme(dashboardOptions))
            .AddScheme<FrontendCompositeAuthenticationHandlerOptions, FrontendCompositeAuthenticationHandler>(FrontendCompositeAuthenticationDefaults.AuthenticationScheme, o => { })
            .AddScheme<OtlpCompositeAuthenticationHandlerOptions, OtlpCompositeAuthenticationHandler>(OtlpCompositeAuthenticationDefaults.AuthenticationScheme, o => { })
            .AddScheme<OtlpApiKeyAuthenticationHandlerOptions, OtlpApiKeyAuthenticationHandler>(OtlpApiKeyAuthenticationDefaults.AuthenticationScheme, o => { })
            .AddScheme<ApiAuthenticationHandlerOptions, ApiAuthenticationHandler>(ApiAuthenticationHandler.AuthenticationScheme, o => { })
            .AddScheme<ConnectionTypeAuthenticationHandlerOptions, ConnectionTypeAuthenticationHandler>(ConnectionTypeAuthenticationDefaults.AuthenticationSchemeFrontend, o => o.RequiredConnectionTypes = [ConnectionType.Frontend])
            .AddScheme<ConnectionTypeAuthenticationHandlerOptions, ConnectionTypeAuthenticationHandler>(ConnectionTypeAuthenticationDefaults.AuthenticationSchemeOtlp, o => o.RequiredConnectionTypes = [ConnectionType.OtlpGrpc, ConnectionType.OtlpHttp])
            .AddCertificate(options =>
            {
                BindCertificateAuthenticationOptions(
                    builder.Configuration.GetSection("Dashboard:Otlp:CertificateAuthOptions"),
                    options);

                options.Events = new CertificateAuthenticationEvents
                {
                    OnCertificateValidated = context =>
                    {
                        var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<DashboardOptions>>().Value;
                        if (options.Otlp.AllowedCertificates is { Count: > 0 } allowList)
                        {
                            string? certThumbprint = null;

                            var allowed = false;
                            foreach (var rule in allowList)
                            {
                                certThumbprint ??= context.ClientCertificate.GetCertHashString(HashAlgorithmName.SHA256);

                                // Thumbprint is hexadecimal and is case-insensitive.
                                if (string.Equals(rule.Thumbprint, certThumbprint, StringComparison.OrdinalIgnoreCase))
                                {
                                    allowed = true;
                                    break;
                                }
                            }

                            if (!allowed)
                            {
                                context.Fail("Certificate doesn't match allow list.");
                                return Task.CompletedTask;
                            }
                        }

                        var claims = new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier,
                                context.ClientCertificate.Subject,
                                ClaimValueTypes.String, context.Options.ClaimsIssuer),
                            new Claim(ClaimTypes.Name,
                                context.ClientCertificate.Subject,
                                ClaimValueTypes.String, context.Options.ClaimsIssuer)
                        };

                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, context.Scheme.Name));
                        context.Success();

                        return Task.CompletedTask;
                    }
                };
            });

        var (authCookieName, httpAuthCookieName) = DashboardAuthenticationCookieNames.Create(dashboardOptions.GetApplicationNameOrDefault());

        switch (dashboardOptions.Frontend.AuthMode)
        {
            case FrontendAuthMode.OpenIdConnect:
                authentication.AddPolicyScheme(FrontendAuthenticationDefaults.AuthenticationSchemeOpenIdConnect, displayName: FrontendAuthenticationDefaults.AuthenticationSchemeOpenIdConnect, o =>
                {
                    // The frontend authentication scheme just redirects to OpenIdConnect and Cookie schemes, as appropriate.
                    o.ForwardDefault = CookieAuthenticationDefaults.AuthenticationScheme;
                    o.ForwardChallenge = OpenIdConnectDefaults.AuthenticationScheme;
                });

                authentication.AddCookie(options =>
                {
                    options.Cookie.Name = authCookieName;
                    options.CookieManager = new AspireDashboardCookieManager(httpAuthCookieName);
                });

                authentication.AddOpenIdConnect(options =>
                {
                    // Use authorization code flow so clients don't see access tokens.
                    options.ResponseType = OpenIdConnectResponseType.Code;

                    options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;

                    // Scopes "openid" and "profile" are added by default, but need to be re-added
                    // in case configuration exists for Authentication:Schemes:OpenIdConnect:Scope.
                    if (!options.Scope.Contains(OpenIdConnectScope.OpenId))
                    {
                        options.Scope.Add(OpenIdConnectScope.OpenId);
                    }

                    if (!options.Scope.Contains("profile"))
                    {
                        options.Scope.Add("profile");
                    }

                    // Redirect to resources upon sign-in.
                    options.CallbackPath = TargetLocationInterceptor.ResourcesPath;

                    // Avoid "message.State is null or empty" due to use of CallbackPath above.
                    options.SkipUnrecognizedRequests = true;

                    // Configure additional ClaimActions
                    var claimActions = dashboardOptions.Frontend.OpenIdConnect.ClaimActions;
                    if (claimActions.Count > 0)
                    {
                        foreach (var claimAction in claimActions)
                        {
                            var configureAction = GetOidcClaimActionConfigure(claimAction);
                            configureAction(options);
                        }
                    }
                });
                break;
            case FrontendAuthMode.BrowserToken:
                authentication.AddPolicyScheme(FrontendAuthenticationDefaults.AuthenticationSchemeBrowserToken, displayName: FrontendAuthenticationDefaults.AuthenticationSchemeBrowserToken, o =>
                {
                    o.ForwardDefault = CookieAuthenticationDefaults.AuthenticationScheme;
                });

                authentication.AddCookie(options =>
                {
                    options.LoginPath = "/login";
                    options.ReturnUrlParameter = "returnUrl";
                    options.ExpireTimeSpan = TimeSpan.FromDays(3);
                    options.Events.OnSigningIn = context =>
                    {
                        // Add claim when signing in with cookies from browser token.
                        // Authorization requires this claim. This prevents an identity from another auth scheme from being allow.
                        var claimsIdentity = (ClaimsIdentity)context.Principal!.Identity!;
                        claimsIdentity.AddClaim(new Claim(FrontendAuthorizationDefaults.BrowserTokenClaimName, bool.TrueString));
                        return Task.CompletedTask;
                    };
                    options.Cookie.Name = authCookieName;
                    options.CookieManager = new AspireDashboardCookieManager(httpAuthCookieName);
                });
                break;
            case FrontendAuthMode.Unsecured:
                authentication.AddScheme<AuthenticationSchemeOptions, UnsecuredAuthenticationHandler>(FrontendAuthenticationDefaults.AuthenticationSchemeUnsecured, o => { });
                break;
        }

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(
                name: OtlpAuthorization.PolicyName,
                policy: new AuthorizationPolicyBuilder(OtlpCompositeAuthenticationDefaults.AuthenticationScheme)
                    .RequireClaim(OtlpAuthorization.OtlpClaimName, [bool.TrueString])
                    .Build());

            options.AddPolicy(
                name: ApiAuthenticationHandler.PolicyName,
                policy: new AuthorizationPolicyBuilder(ApiAuthenticationHandler.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .Build());

            switch (dashboardOptions.Frontend.AuthMode)
            {
                case FrontendAuthMode.OpenIdConnect:
                    options.AddPolicy(
                        name: FrontendAuthorizationDefaults.PolicyName,
                        policy: new AuthorizationPolicyBuilder(FrontendCompositeAuthenticationDefaults.AuthenticationScheme)
                            .RequireOpenIdClaims(options: dashboardOptions.Frontend.OpenIdConnect)
                            .Build());
                    break;
                case FrontendAuthMode.BrowserToken:
                    options.AddPolicy(
                        name: FrontendAuthorizationDefaults.PolicyName,
                        policy: new AuthorizationPolicyBuilder(FrontendCompositeAuthenticationDefaults.AuthenticationScheme)
                            .RequireClaim(FrontendAuthorizationDefaults.BrowserTokenClaimName)
                            .Build());
                    break;
                case FrontendAuthMode.Unsecured:
                    options.AddPolicy(
                        name: FrontendAuthorizationDefaults.PolicyName,
                        policy: new AuthorizationPolicyBuilder(FrontendCompositeAuthenticationDefaults.AuthenticationScheme)
                            .RequireClaim(FrontendAuthorizationDefaults.UnsecuredClaimName)
                            .Build());
                    break;
                default:
                    throw new NotSupportedException($"Unexpected {nameof(FrontendAuthMode)} enum member: {dashboardOptions.Frontend.AuthMode}");
            }
        });

        // ASP.NET Core authentication needs to have the correct default scheme for the configured frontend auth.
        // This is required for ASP.NET Core/SignalR/Blazor to flow the authenticated user from the request and into the dashboard app.
        static string ConfigureDefaultAuthScheme(DashboardOptions dashboardOptions)
        {
            return dashboardOptions.Frontend.AuthMode switch
            {
                FrontendAuthMode.Unsecured => FrontendAuthenticationDefaults.AuthenticationSchemeUnsecured,
                _ => CookieAuthenticationDefaults.AuthenticationScheme
            };
        }
    }

    internal static void BindCertificateAuthenticationOptions(
        IConfigurationSection configuration,
        CertificateAuthenticationOptions options)
    {
        // Binding the entire options object produces SYSLIB1100/SYSLIB1101 even for scalar-only config:
        // TimeProvider has no public constructor, and CustomTrustStore contains unsupported certificate
        // types. Generated certificate bindings also access obsolete APIs. Bind supported scalars explicitly
        // rather than suppressing these diagnostics or falling back to reflection under Native AOT.
        // https://learn.microsoft.com/dotnet/fundamentals/syslib-diagnostics/syslib1100
        options.AllowedCertificateTypes = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.AllowedCertificateTypes),
            options.AllowedCertificateTypes);
        options.ChainTrustValidationMode = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ChainTrustValidationMode),
            options.ChainTrustValidationMode);
        options.RevocationFlag = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.RevocationFlag),
            options.RevocationFlag);
        options.RevocationMode = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.RevocationMode),
            options.RevocationMode);
        options.ValidateCertificateUse = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ValidateCertificateUse),
            options.ValidateCertificateUse);
        options.ValidateValidityPeriod = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ValidateValidityPeriod),
            options.ValidateValidityPeriod);
        options.ClaimsIssuer = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ClaimsIssuer),
            options.ClaimsIssuer);
        options.ForwardAuthenticate = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardAuthenticate),
            options.ForwardAuthenticate);
        options.ForwardChallenge = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardChallenge),
            options.ForwardChallenge);
        options.ForwardDefault = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardDefault),
            options.ForwardDefault);
        options.ForwardForbid = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardForbid),
            options.ForwardForbid);
        options.ForwardSignIn = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardSignIn),
            options.ForwardSignIn);
        options.ForwardSignOut = configuration.GetValue(
            nameof(CertificateAuthenticationOptions.ForwardSignOut),
            options.ForwardSignOut);
    }

    internal static Action<OpenIdConnectOptions> GetOidcClaimActionConfigure(ClaimAction action)
    {
        Action<OpenIdConnectOptions> configureAction = (action.SubKey is null, action.IsUnique) switch
        {
            (true, true) => options => options.ClaimActions.MapUniqueJsonKey(action.ClaimType, action.JsonKey, action.ValueType ?? ClaimValueTypes.String),
            (true, _) => options => options.ClaimActions.MapJsonKey(action.ClaimType, action.JsonKey, action.ValueType ?? ClaimValueTypes.String),
            (false, _) => options => options.ClaimActions.MapJsonSubKey(action.ClaimType, action.JsonKey, action.SubKey!, action.ValueType ?? ClaimValueTypes.String)
        };

        return configureAction;
    }

    public int Run()
    {
        if (_validationFailures.Count > 0)
        {
            RecordStartupFailure(KnownDashboardStartupFailureReasons.ConfigurationValidation);
            return ExitCodeValidationFailure;
        }

        try
        {
            StartAsync().GetAwaiter().GetResult();
            _app.WaitForShutdown();
            return 0;
        }
        catch (IOException ex) when (ContainsAddressInUse(ex))
        {
            RecordStartupFailure(KnownDashboardStartupFailureReasons.AddressInUse);
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ExitCodeAddressInUse;
        }
        catch (Exception ex)
        {
            RecordStartupFailure(ex.GetType().FullName ?? ex.GetType().Name);
            // Include the full exception (type, stack trace, inner exceptions)
            // so that a "dashboard silently died" report has enough breadcrumbs
            // to find the root cause from the AppHost log alone, without
            // requiring a debugger attach.
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(ex.ToString());
            return ExitCodeUnexpectedError;
        }
    }

    /// <summary>
    /// Runs the dashboard until it shuts down or <paramref name="cancellationToken"/> is cancelled.
    /// Cancellation triggers a graceful host shutdown.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that can be used to request the dashboard to stop.</param>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (_validationFailures.Count > 0)
        {
            RecordStartupFailure(KnownDashboardStartupFailureReasons.ConfigurationValidation);
            return ExitCodeValidationFailure;
        }

        try
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
            await _app.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is the watchdog's normal shutdown signal (or a start-time race), not a failure.
            RecordStartupFailure(KnownDashboardStartupFailureReasons.Canceled);
            return 0;
        }
        catch (IOException ex) when (ContainsAddressInUse(ex))
        {
            RecordStartupFailure(KnownDashboardStartupFailureReasons.AddressInUse);
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ExitCodeAddressInUse;
        }
        catch (Exception ex)
        {
            RecordStartupFailure(ex.GetType().FullName ?? ex.GetType().Name);
            // Include the full exception (type, stack trace, inner exceptions)
            // so that a "dashboard silently died" report has enough breadcrumbs
            // to find the root cause from the AppHost log alone, without
            // requiring a debugger attach.
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(ex.ToString());
            return ExitCodeUnexpectedError;
        }
    }

    private static bool ContainsAddressInUse(Exception ex)
    {
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
            {
                return true;
            }
        }

        return false;
    }

    private void RecordStartupFailure(string errorType)
    {
        Services.GetRequiredService<DashboardTelemetryManager>().Initialize();
        Services.GetRequiredService<DashboardStartupTelemetry>().RecordFailure(errorType);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        Debug.Assert(_validationFailures.Count == 0, "Validation failures: " + Environment.NewLine + string.Join(Environment.NewLine, _validationFailures));
        try
        {
            await _app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordStartupFailure(GetStartupFailureReason(ex, cancellationToken));
            throw;
        }
    }

    internal static string GetStartupFailureReason(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return KnownDashboardStartupFailureReasons.Canceled;
        }

        return exception is IOException && ContainsAddressInUse(exception)
            ? KnownDashboardStartupFailureReasons.AddressInUse
            : exception.GetType().FullName ?? exception.GetType().Name;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Debug.Assert(_validationFailures.Count == 0, "Validation failures: " + Environment.NewLine + string.Join(Environment.NewLine, _validationFailures));
        return _app.StopAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return _app.DisposeAsync();
    }

    private static bool IsHttpsOrNull(BindingAddress? address) => address == null || string.Equals(address.Scheme, "https", StringComparison.Ordinal);
}
