// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting;

internal static class KnownConfigNames
{
    public const string AspireEnvironmentVariablePrefix = "ASPIRE_";
    public const string AllowUnsecuredTransport = "ASPIRE_ALLOW_UNSECURED_TRANSPORT";
    public const string VersionCheckDisabled = "ASPIRE_VERSION_CHECK_DISABLED";
    public const string DashboardOtlpGrpcEndpointUrl = "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL";
    public const string DashboardOtlpHttpEndpointUrl = "ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL";
    public const string DashboardFrontendBrowserToken = "ASPIRE_DASHBOARD_FRONTEND_BROWSERTOKEN";
    public const string DashboardSuppressBrowserTokenInOutput = "ASPIRE_DASHBOARD_SUPPRESS_BROWSER_TOKEN_IN_OUTPUT";
    public const string DashboardResourceServiceClientApiKey = "ASPIRE_DASHBOARD_RESOURCESERVICE_APIKEY";
    public const string DashboardUnsecuredAllowAnonymous = "ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS";
    public const string DashboardCorsAllowedOrigins = "ASPIRE_DASHBOARD_CORS_ALLOWED_ORIGINS";
    public const string DashboardConfigFilePath = "ASPIRE_DASHBOARD_CONFIG_FILE_PATH";
    public const string DashboardFileConfigDirectory = "ASPIRE_DASHBOARD_FILE_CONFIG_DIRECTORY";
    public const string DashboardApiEnabled = "ASPIRE_DASHBOARD_API_ENABLED";
    public const string DashboardApiDisabled = "ASPIRE_DASHBOARD_API_DISABLED";
    public const string DashboardForwardedHeadersEnabled = "ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED";
    public const string DashboardTelemetryOptOut = "ASPIRE_DASHBOARD_TELEMETRY_OPTOUT";

    public const string ShowDashboardResources = "ASPIRE_SHOW_DASHBOARD_RESOURCES";
    public const string ResourceServiceEndpointUrl = "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL";
    public const string PersistPortsInIsolatedMode = "ASPIRE_PERSIST_PORTS_IN_ISOLATED_MODE";

    public const string ContainerRuntime = "ASPIRE_CONTAINER_RUNTIME";
    public const string ContainerTunnelBaseImage = "ASPIRE_CONTAINER_TUNNEL_BASE_IMAGE";
    public const string DependencyCheckTimeout = "ASPIRE_DEPENDENCY_CHECK_TIMEOUT";
    public const string ProxylessEndpointPortRange = "ASPIRE_PROXYLESS_ENDPOINT_PORT_RANGE";
    public const string ServiceStartupWatchTimeout = "ASPIRE_SERVICE_STARTUP_WATCH_TIMEOUT";
    public const string WaitForDebugger = "ASPIRE_WAIT_FOR_DEBUGGER";
    public const string WaitForDebuggerTimeout = "ASPIRE_DEBUGGER_TIMEOUT";
    public const string UnixSocketPath = "ASPIRE_BACKCHANNEL_PATH";
    public const string RemoteAppHostToken = "ASPIRE_REMOTE_APPHOST_TOKEN";
    public const string IntegrationHostBootstrap = "ASPIRE_INTEGRATION_HOST_BOOTSTRAP";
    public const string IntegrationHostsEnabled = "ASPIRE_INTEGRATION_HOSTS_ENABLED";
    public const string TestOutputPath = "ASPIRE_TEST_OUTPUT_PATH";

    // Identifies the RemoteHost server's parent (the CLI process that launched aspire-managed server).
    // Paired with RemoteAppHostProcessStarted so the RemoteHost orphan detector can verify PID + start
    // time and avoid acting on a recycled PID.
    public const string RemoteAppHostProcessId = "REMOTE_APP_HOST_PID";
    public const string RemoteAppHostProcessStarted = "REMOTE_APP_HOST_STARTED";

    public const string CliProcessId = "ASPIRE_CLI_PID";
    public const string CliProcessStarted = "ASPIRE_CLI_STARTED";
    public const string CliProcessStartedStable = "ASPIRE_CLI_STARTED_STABLE";

    // Identity of the host application that launched a long-running CLI command, such as the VS Code
    // extension host running `aspire ps --follow`. The command watches this process and exits when it
    // disappears, so a host that is force-killed without running its own cleanup cannot leave the
    // command behind as an orphan. This is separate from CliProcessId, which is the CLI's own identity
    // as reported to the AppHosts it launches.
    public const string CliParentProcessId = "ASPIRE_CLI_PARENT_PID";
    public const string CliParentProcessStarted = "ASPIRE_CLI_PARENT_STARTED";
    // The parent's identity in the ProcessStartTimeHelper.TryGetProcessStartTime domain (milliseconds),
    // which on Linux counts from boot rather than the Unix epoch. CliParentProcessStarted carries whole
    // Unix seconds, so a launcher that only knows boot-relative time must use this variable instead.
    public const string CliParentProcessStartedStable = "ASPIRE_CLI_PARENT_STARTED_STABLE";

    // Direct AppHost owner of an aspire-managed terminalhost process. The terminal host watches
    // this identity so it can shut down and unlink its sockets if the AppHost disappears.
    public const string TerminalHostParentProcessId = "ASPIRE_TERMINAL_HOST_PARENT_PID";
    public const string TerminalHostParentProcessStartedStable = "ASPIRE_TERMINAL_HOST_PARENT_STARTED_STABLE";
    public const string TerminalHostTelemetryEnabled = "ASPIRE_TERMINAL_HOST_TELEMETRY_ENABLED";
    public const string TerminalWatchBufferCapacity = "ASPIRE_TERMINAL_WATCH_BUFFER_CAPACITY";

    // Identity (PID + start time) of the foreground CLI that spawned a detached `aspire start` /
    // `aspire run --detach` child. The detached child watches this during startup and tears the
    // AppHost tree down if the launcher dies before the app reaches readiness, preventing leaked
    // aspire-managed processes when the foreground is killed mid-start.
    public const string CliLauncherProcessId = "ASPIRE_LAUNCHER_PID";
    public const string CliLauncherProcessStarted = "ASPIRE_LAUNCHER_STARTED";

    public const string CliLogFilePath = "ASPIRE_CLI_LOG_FILE";
    public const string CliRunDetached = "ASPIRE_CLI_RUN_DETACHED";

    // File the detached `aspire start` child appends its startup status lines to. The launcher
    // tails it so the foreground spinner shows what the child is doing (restoring packages,
    // building, waiting for the AppHost) instead of a single generic "starting" message.
    public const string CliStartupStatusFile = "ASPIRE_CLI_STARTUP_STATUS_FILE";
    public const string CliGenerateHttpsCertificate = "ASPIRE_CLI_GENERATE_HTTPS_CERTIFICATE";
    public const string SuppressCliRunHook = "ASPIRE_SUPPRESS_CLI_RUN_HOOK";
    public const string IntegrationLibsPath = "ASPIRE_INTEGRATION_LIBS_PATH";
    public const string IntegrationProbeManifestPath = "ASPIRE_INTEGRATION_PROBE_MANIFEST_PATH";

    public const string ForceRichConsole = "ASPIRE_FORCE_RICH_CONSOLE";
    public const string AppHostLogLevel = "ASPIRE_APPHOST_LOGLEVEL";
    public const string AspireLogLevel = "ASPIRE_LOGLEVEL";

    public const string SliceSelection = "ASPIRE_SLICE_SELECTION";
    public const string SliceConfigurationKey = "Aspire:Slice";
    public const string TestingDisableHttpClient = "ASPIRE_TESTING_DISABLE_HTTP_CLIENT";
    public const string InteractivityEnabled = "ASPIRE_INTERACTIVITY_ENABLED";
    public const string EnableContainerTunnel = "ASPIRE_ENABLE_CONTAINER_TUNNEL";
    public const string AspireHome = "ASPIRE_HOME";
    public const string AspireUserSecretsId = "ASPIRE_USER_SECRETS_ID";
    public const string AspireSecretsFile = "ASPIRE_SECRETS_FILE";
    public const string MaxFileUploadSize = "ASPIRE_MAX_FILE_UPLOAD_SIZE";

    public const string LocaleOverride = "ASPIRE_LOCALE_OVERRIDE";
    public const string DotnetCliUiLanguage = "DOTNET_CLI_UI_LANGUAGE";
    public const string DotnetCliTelemetryOptOut = "DOTNET_CLI_TELEMETRY_OPTOUT";
    public const string DotnetCliWorkloadUpdateNotifyDisable = "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE";
    // Set by official .NET container images.
    // https://learn.microsoft.com/dotnet/core/tools/dotnet-environment-variables#dotnet_running_in_container-and-dotnet_running_in_containers
    public const string DotnetRunningInContainer = "DOTNET_RUNNING_IN_CONTAINER";
    public const string MsBuildTerminalLogger = "MSBUILDTERMINALLOGGER";

    // Enables Aspire's local profiling telemetry. This is diagnostic telemetry used to correlate
    // CLI, AppHost, DCP, and child-process spans, and is separate from customer telemetry.
    public const string ProfilingEnabled = "ASPIRE_PROFILING_ENABLED";

    // Stable identifier shared by every process participating in one profiling capture.
    public const string ProfilingSessionId = "ASPIRE_PROFILING_SESSION_ID";

    // W3C trace context propagated from the launching process to child processes so their spans
    // attach to the same profiling trace.
    public const string ProfilingTraceParent = "traceparent";

    // Optional W3C tracestate companion value for traceparent.
    public const string ProfilingTraceState = "tracestate";

    // When set, the CLI adds MSBuild binary log arguments to supported dotnet commands and records
    // the emitted binlog path on the profiling span.
    public const string CliDotnetBinlogDirectory = "ASPIRE_CLI_DOTNET_BINLOG_DIR";
    public const string CliBackchannelConnectTimeoutSeconds = "ASPIRE_CLI_BACKCHANNEL_CONNECT_TIMEOUT_SECONDS";

    // Internal extension-to-CLI handoff used to preserve AppHost selection ownership.
    public const string CliAppHostSelectionOrigin = "ASPIRE_CLI_APPHOST_SELECTION_ORIGIN";

    // DCP owns these profiling variables. Aspire maps its profiling state to these names when
    // spawning DCP because DCP intentionally does not read ASPIRE_* configuration names.
    public const string DcpOtelStartupProfilingEnabled = "DCP_OTEL_STARTUP_PROFILING_ENABLED";
    public const string DcpOtelStartupTraceParent = "DCP_OTEL_STARTUP_TRACEPARENT";
    public const string DcpOtelStartupTraceState = "DCP_OTEL_STARTUP_TRACESTATE";
    public const string DcpOtelProfilingSessionId = "DCP_OTEL_PROFILING_SESSION_ID";

    public const string ExtensionEndpoint = "ASPIRE_EXTENSION_ENDPOINT";
    public const string ExtensionPromptEnabled = "ASPIRE_EXTENSION_PROMPT_ENABLED";
    public const string ExtensionToken = "ASPIRE_EXTENSION_TOKEN";
    public const string ExtensionCert = "ASPIRE_EXTENSION_CERT";
    public const string ExtensionDebugSessionId = "ASPIRE_EXTENSION_DEBUG_SESSION_ID";
    public const string ExtensionDebugRunMode = "ASPIRE_EXTENSION_DEBUG_RUN_MODE";
    public const string ExtensionCapabilities = "ASPIRE_EXTENSION_CAPABILITIES";

    public const string DeveloperCertificateDefaultTrust = "ASPIRE_DEVELOPER_CERTIFICATE_DEFAULT_TRUST";
    public const string DeveloperCertificateDefaultHttpsTermination = "ASPIRE_DEVELOPER_CERTIFICATE_DEFAULT_HTTPS_TERMINATION";
    public const string DcpDeveloperCertificate = "ASPIRE_DCP_USE_DEVELOPER_CERTIFICATE";

    public const string DebugSessionInfo = "DEBUG_SESSION_INFO";
    public const string DebugSessionRunMode = "DEBUG_SESSION_RUN_MODE";
    public const string DebugSessionPort = "DEBUG_SESSION_PORT";
    public const string DebugSessionToken = "DEBUG_SESSION_TOKEN";
    public const string DebugSessionServerCertificate = "DEBUG_SESSION_SERVER_CERTIFICATE";
    public const string DcpInstanceIdPrefix = "DCP_INSTANCE_ID_PREFIX";
    public const string DcpWorkloadId = "DCP_WORKLOAD_ID";

    /// <summary>Matches the slice configuration key or a child key, such as Aspire__Slice__0 or Aspire:Slice:0.</summary>
    internal static bool IsSliceConfigurationKey(string name) => IsNormalizedSliceConfigurationKey(NormalizeConfigurationKey(name));

    /// <summary>Matches environment variables that configure slice defaults, including host provider prefixes.</summary>
    internal static bool IsSliceEnvironmentVariable(string name) => GetSliceEnvironmentConfigurationKey(name) is not null;

    /// <summary>Gets the configuration key of a slice default environment variable.</summary>
    internal static string? GetSliceEnvironmentConfigurationKey(string name)
    {
        var key = NormalizeConfigurationKey(name);
        // Match the unprefixed form before stripping a prefix: Aspire__Slice also starts with ASPIRE_.
        if (IsNormalizedSliceConfigurationKey(key))
        {
            return key;
        }

        const string dotnetPrefix = "DOTNET_";
        if (key.StartsWith(AspireEnvironmentVariablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            key = key[AspireEnvironmentVariablePrefix.Length..];
        }
        else if (key.StartsWith(dotnetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            key = key[dotnetPrefix.Length..];
        }
        else
        {
            return null;
        }

        return IsNormalizedSliceConfigurationKey(key) ? key : null;
    }

    private static bool IsNormalizedSliceConfigurationKey(string key) =>
        key.Equals(SliceConfigurationKey, StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith(SliceConfigurationKey + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>Normalizes the environment variable separator used for hierarchical configuration keys.</summary>
    internal static string NormalizeConfigurationKey(string name) => name.Replace("__", ":", StringComparison.Ordinal);

    public static class Legacy
    {
        public const string DashboardOtlpGrpcEndpointUrl = "DOTNET_DASHBOARD_OTLP_ENDPOINT_URL";
        public const string DashboardOtlpHttpEndpointUrl = "DOTNET_DASHBOARD_OTLP_HTTP_ENDPOINT_URL";
        public const string DashboardFrontendBrowserToken = "DOTNET_DASHBOARD_FRONTEND_BROWSERTOKEN";
        public const string DashboardResourceServiceClientApiKey = "DOTNET_DASHBOARD_RESOURCESERVICE_APIKEY";
        public const string DashboardUnsecuredAllowAnonymous = "DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS";
        public const string DashboardCorsAllowedOrigins = "DOTNET_DASHBOARD_CORS_ALLOWED_ORIGINS";
        public const string DashboardConfigFilePath = "DOTNET_DASHBOARD_CONFIG_FILE_PATH";
        public const string DashboardFileConfigDirectory = "DOTNET_DASHBOARD_FILE_CONFIG_DIRECTORY";

        public const string ShowDashboardResources = "DOTNET_SHOW_DASHBOARD_RESOURCES";
        public const string ResourceServiceEndpointUrl = "DOTNET_RESOURCE_SERVICE_ENDPOINT_URL";

        public const string ContainerRuntime = "DOTNET_ASPIRE_CONTAINER_RUNTIME";
        public const string DependencyCheckTimeout = "DOTNET_ASPIRE_DEPENDENCY_CHECK_TIMEOUT";
        public const string ServiceStartupWatchTimeout = "DOTNET_ASPIRE_SERVICE_STARTUP_WATCH_TIMEOUT";

        // Legacy startup-profiling names are still read and written during the profiling
        // transition so older Aspire tools and AppHosts can correlate startup spans.
        public const string StartupProfilingEnabled = "ASPIRE_STARTUP_PROFILING_ENABLED";

        // Legacy profiling session identifier, formerly named for startup-only profiling.
        public const string StartupOperationId = "ASPIRE_STARTUP_OPERATION_ID";

        // Startup-named W3C trace context propagated to DCP for resource lifecycle correlation.
        public const string StartupTraceParent = "ASPIRE_STARTUP_TRACEPARENT";
        public const string StartupTraceState = "ASPIRE_STARTUP_TRACESTATE";
    }
}
