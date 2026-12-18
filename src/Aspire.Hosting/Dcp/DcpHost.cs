// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Aspire.Dashboard.Utils;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Resources;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Dcp;

#pragma warning disable ASPIRECERTIFICATES001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

internal sealed class DcpHost
{
    private const string DcpConPtyPathEnvironmentVariable = "DCP_CONPTY_PATH";
    private const int LoggingSocketConnectionBacklog = 3;

    private readonly DistributedApplicationModel _applicationModel;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly DcpOptions _dcpOptions;
    private readonly IDcpDependencyCheckService _dependencyCheckService;
    private readonly IInteractionService _interactionService;
    private readonly Locations _locations;
    private readonly TimeProvider _timeProvider;
    private readonly IDeveloperCertificateService _developerCertificateService;
    private readonly IConfiguration _configuration;
    private readonly CancellationTokenSource _shutdownCts = new();
    private string? _dcpTlsCertThumbprint;
    private string? _dcpTlsCertFile;
    private string? _dcpTlsKeyFile;
    private Task? _logProcessorTask;

    internal MsBuildNodeReuseIsolation? MsBuildNodeReuseIsolation { get; } = MsBuildNodeReuseIsolation.CreateForCurrentPlatform();

    public DcpHost(
        ILoggerFactory loggerFactory,
        IOptions<DcpOptions> dcpOptions,
        IDcpDependencyCheckService dependencyCheckService,
        IInteractionService interactionService,
        Locations locations,
        DistributedApplicationModel applicationModel,
        TimeProvider timeProvider,
        IDeveloperCertificateService developerCertificateService,
        IConfiguration configuration)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<DcpHost>();
        _dcpOptions = dcpOptions.Value;
        _dependencyCheckService = dependencyCheckService;
        _interactionService = interactionService;
        _locations = locations;
        _applicationModel = applicationModel;
        _timeProvider = timeProvider;
        _developerCertificateService = developerCertificateService;
        _configuration = configuration;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await EnsureDcpContainerRuntimeAsync(cancellationToken).ConfigureAwait(false);
        await EnsureDevelopmentCertificateTrustAsync(cancellationToken).ConfigureAwait(false);
        await PrepareDcpTlsCertificateAsync(cancellationToken).ConfigureAwait(false);
        EnsureDcpHostRunning();
    }

    internal async Task EnsureDcpContainerRuntimeAsync(CancellationToken cancellationToken)
    {
        // If we don't have any resources that need a container then we only need to validate the DCP
        // installation. Probing the container runtime could fail startup when its CLI is unresponsive.
        if (!_applicationModel.Resources.Any(c => c.IsContainer()))
        {
            await _dependencyCheckService.GetDcpVersionAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Ensure DCP is installed and has all required dependencies
        var dcpInfo = await _dependencyCheckService.GetDcpInfoAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        if (dcpInfo is null)
        {
            return;
        }

        bool requireContainerRuntimeInitialization = _dcpOptions.ContainerRuntimeInitializationTimeout > TimeSpan.Zero;
        if (requireContainerRuntimeInitialization)
        {
            using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellation.CancelAfter(_dcpOptions.ContainerRuntimeInitializationTimeout);

            try
            {
                while (dcpInfo is not null && !IsContainerRuntimeHealthy(dcpInfo))
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), timeoutCancellation.Token).ConfigureAwait(false);
                    dcpInfo = await _dependencyCheckService.GetDcpInfoAsync(force: true, cancellationToken: timeoutCancellation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (timeoutCancellation.IsCancellationRequested)
            {
                // Swallow the cancellation exception and let it bubble up as a more helpful error
                // about the container runtime in CheckDcpInfoAndLogErrors.
            }
        }

        if (dcpInfo is not null)
        {
            DcpDependencyCheck.CheckDcpInfoAndLogErrors(_logger, _dcpOptions, dcpInfo, throwIfUnhealthy: requireContainerRuntimeInitialization);

            // Show UI notification if container runtime is unhealthy
            TryShowContainerRuntimeNotification(dcpInfo, cancellationToken);
        }
    }

    internal async Task EnsureDevelopmentCertificateTrustAsync(CancellationToken cancellationToken)
    {
        // If no resources use HTTPS/TLS, there's no need to warn about untrusted dev certificates.
        if (!_applicationModel.Resources.Any(ResourceUsesTls))
        {
            return;
        }

            // Check and warn if no trusted dev certs exist, or if a newer untrusted cert was detected
            var hasNewerUntrustedCert = _developerCertificateService.LatestCertificateIsUntrusted;
            var hasNoTrustedCerts = _developerCertificateService.Certificates.Count == 0;

            if (hasNoTrustedCerts || hasNewerUntrustedCert)
            {
                string title;
                string message;

                if (hasNoTrustedCerts)
                {
                    title = InteractionStrings.NoDeveloperCertificateTrustedTitle;
                    message = string.Format(CultureInfo.CurrentCulture, InteractionStrings.NoDeveloperCertificateTrustedMessage, "https://aka.ms/aspire/devcerts");
                    _logger.LogWarning("No trusted Aspire development certificate was found. See https://aka.ms/aspire/devcerts for more information.");
                }
                else
                {
                    title = InteractionStrings.DeveloperCertificateNotFullyTrustedTitle;
                    message = string.Format(CultureInfo.CurrentCulture, InteractionStrings.DeveloperCertificateNotFullyTrustedMessage, "https://aka.ms/aspire/devcerts");
                    _logger.LogWarning("The most recent development certificate isn't fully trusted. See https://aka.ms/aspire/devcerts for more information.");
                }

                // Check if the interaction service is available (dashboard enabled)
                if (!_interactionService.IsAvailable)
                {
                    return;
                }

                // Send notification to the dashboard
                _ = _interactionService.PromptNotificationAsync(
                    title: title,
                    message: message,
                    options: new NotificationInteractionOptions
                    {
                        Intent = MessageIntent.Error,
                    },
                    cancellationToken: cancellationToken);
            }
    }

    internal async Task PrepareDcpTlsCertificateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // DCP uses the ASP.NET dev cert for TLS by default. The environment variable remains
        // available as an opt-out if users need DCP's ephemeral certificate behavior.
        if (!_configuration.GetBool(KnownConfigNames.DcpDeveloperCertificate, defaultValue: true))
        {
            return;
        }

        using var activity = ProfilingTelemetry.StartDcpPrepareTlsCertificate(_configuration);

        // Check if we have a trusted developer certificate with a private key available
        var certificates = _developerCertificateService.Certificates;
        if (certificates.Count == 0)
        {
            activity.SetDcpTlsCertificateResult(ProfilingTelemetry.Values.DcpTlsCertificateResultNoCertificate);
            return;
        }

        // Use the first (latest/best) certificate that has a private key
        X509Certificate2? certificate = null;
        foreach (var cert in certificates)
        {
            if (cert.HasPrivateKey)
            {
                certificate = cert;
                break;
            }
        }

        if (certificate is null)
        {
            activity.SetDcpTlsCertificateResult(ProfilingTelemetry.Values.DcpTlsCertificateResultNoPrivateKeyCertificate);
            return;
        }

        var thumbprint = certificate.Thumbprint;
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            _logger.LogWarning("Failed to read the developer certificate thumbprint. DCP will use its default certificate.");
            activity.SetDcpTlsCertificateResult(ProfilingTelemetry.Values.DcpTlsCertificateResultMissingThumbprint);
            return;
        }

        _dcpTlsCertThumbprint = thumbprint;

        if (OperatingSystem.IsWindows())
        {
            activity.SetDcpTlsCertificateResult(
                ProfilingTelemetry.Values.DcpTlsCertificateResultPrepared,
                ProfilingTelemetry.Values.DcpTlsCertificateModeThumbprint,
                prepared: true);
            _logger.LogDebug("Prepared DCP TLS certificate thumbprint {Thumbprint}.", thumbprint);
            return;
        }

        var (certificatePath, keyPath, cachedThumbprint) = await DeveloperCertificateService.GetCachedCertificateFilePathsAsync(
            certificate,
            password: null,
            cancellationToken).ConfigureAwait(false);

        if (certificatePath is null || keyPath is null || cachedThumbprint is null)
        {
            _logger.LogWarning("Failed to cache the developer certificate files. DCP will use its default certificate.");
            _dcpTlsCertThumbprint = null;
            activity.SetDcpTlsCertificateResult(ProfilingTelemetry.Values.DcpTlsCertificateResultNoCertificate);
            return;
        }

        _dcpTlsCertThumbprint = cachedThumbprint;
        _dcpTlsCertFile = certificatePath;
        _dcpTlsKeyFile = keyPath;
        activity.SetDcpTlsCertificateResult(
            ProfilingTelemetry.Values.DcpTlsCertificateResultPrepared,
            ProfilingTelemetry.Values.DcpTlsCertificateModeFiles,
            prepared: true);
        _logger.LogDebug("Prepared DCP TLS certificate files for thumbprint {Thumbprint}.", thumbprint);
    }

    public async Task StopAsync()
    {
        _shutdownCts.Cancel();

        await TaskHelpers.WaitIgnoreCancelAsync(_logProcessorTask, _logger, "Error in logging socket processor.").ConfigureAwait(false);
    }

    internal void EnsureDcpHostRunning()
    {
        var dcpProcessSpec = CreateDcpProcessSpec(_locations);

        // Enable Unix Domain Socket based log streaming from DCP
        try
        {
            var loggingSocket = CreateLoggingSocket(_locations.DcpLogSocket);
            loggingSocket.Listen(LoggingSocketConnectionBacklog);

            dcpProcessSpec.EnvironmentVariables.Add("DCP_LOG_SOCKET", _locations.DcpLogSocket);
            if (!string.IsNullOrWhiteSpace(_dcpOptions.LogFileNameSuffix))
            {
                dcpProcessSpec.EnvironmentVariables.Add("DCP_LOG_FILE_NAME_SUFFIX", _dcpOptions.LogFileNameSuffix);
            }

            _logProcessorTask = Task.Run(() => StartLoggingSocketAsync(loggingSocket));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enable orchestration logging.");
        }

        MsBuildNodeReuseIsolation?.StartDcpRun(dcpProcessSpec.EnvironmentVariables);
        var (dcpLauncherResult, _) = ProcessUtil.Run(dcpProcessSpec);

        // DCP now owns DCP_SESSION_FOLDER: the detached apiserver reads the kubeconfig there during its own cleanup,
        // after the AppHost may have shut down, and then deletes the folder. Transfer ownership as soon as the launcher
        // has started so that AppHost disposal never deletes the folder under DCP, even if the AppHost stops early.
        _locations.TransferDcpSessionDirOwnershipToDcp();
        DcpLaunchResultObserved = DeleteDcpSessionDirIfDcpFailedToStartAsync(dcpLauncherResult);
    }

    // Exposed for testing.
    internal Task DcpLaunchResultObserved { get; private set; } = Task.CompletedTask;

    private async Task DeleteDcpSessionDirIfDcpFailedToStartAsync(Task<ProcessResult> dcpLauncherResult)
    {
        // With --detach, the launcher exits with 0 as soon as the detached apiserver has started, and with a non-zero
        // exit code when startup fails. In that case no DCP process will delete the session folder.
        try
        {
            var result = await dcpLauncherResult.ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                _logger.LogDebug("DCP launcher exited with code {ExitCode}. Deleting the DCP session folder.", result.ExitCode);
                _locations.DeleteDcpSessionDir();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to observe the DCP launcher result.");
        }
    }

    public ProcessSpec CreateDcpProcessSpec(Locations locations)
    {
        var dcpExePath = _dcpOptions.CliPath;
        if (!File.Exists(dcpExePath))
        {
            throw new FileNotFoundException($"The Developer Control Plane is not installed at \"{dcpExePath}\". The application cannot be run without it.", dcpExePath);
        }

        var arguments = $"start-apiserver --monitor {Environment.ProcessId} --detach --kubeconfig \"{locations.DcpKubeconfigPath}\"";
        if (!string.IsNullOrEmpty(_dcpOptions.ContainerRuntime))
        {
            arguments += $" --container-runtime \"{_dcpOptions.ContainerRuntime}\"";
        }

        if (!string.IsNullOrWhiteSpace(_dcpTlsCertThumbprint))
        {
            arguments += $" --tls-cert-thumbprint \"{_dcpTlsCertThumbprint}\"";
        }

        if (!string.IsNullOrWhiteSpace(_dcpTlsCertFile) && !string.IsNullOrWhiteSpace(_dcpTlsKeyFile))
        {
            arguments += $" --tls-cert-file \"{_dcpTlsCertFile}\" --tls-key-file \"{_dcpTlsKeyFile}\"";
        }

        var dcpProcessSpec = new ProcessSpec(dcpExePath)
        {
            WorkingDirectory = Directory.GetCurrentDirectory(),
            Arguments = arguments,
            OnOutputData = Console.Out.Write,
            OnErrorData = Console.Error.Write,
            InheritEnv = false,
            // The launcher exit code is observed to decide who deletes DCP_SESSION_FOLDER.
            ThrowOnNonZeroReturnCode = false,
        };

        _logger.LogInformation("Starting DCP with arguments: {Arguments}", dcpProcessSpec.Arguments);

        if (!string.IsNullOrEmpty(_dcpOptions.ExtensionsPath))
        {
            dcpProcessSpec.EnvironmentVariables.Add("DCP_EXTENSIONS_PATH", _dcpOptions.ExtensionsPath);
        }

        // Set an environment variable to contain session info that should be deleted when DCP is done
        // Currently this contains the Unix socket for logging and the kubeconfig
        dcpProcessSpec.EnvironmentVariables.Add("DCP_SESSION_FOLDER", locations.DcpSessionDir);

        var removeMsBuildPaths = ShouldRemoveInheritedMsBuildPaths(_configuration);
        foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            var key = de.Key?.ToString();
            var val = de.Value?.ToString();
            if (key is not null && val is not null && !DcpEnvironmentVariables.IsExcluded(key, removeMsBuildPaths))
            {
                dcpProcessSpec.EnvironmentVariables[key] = val;
            }
        }

        ConfigureBundledConPty(dcpProcessSpec.EnvironmentVariables);

        // DCP intentionally owns DCP_OTEL_* names instead of reading Aspire's ASPIRE_* profiling
        // names. Apply the mapping after copying the AppHost environment so this capture's
        // profiling settings win over any inherited DCP_OTEL_* values.
        SetDcpProfilingEnvironment(dcpProcessSpec.EnvironmentVariables);

        // Set diagnostic log folder if configured (takes precedence over environment variable)
        if (!string.IsNullOrEmpty(_dcpOptions.DiagnosticsLogFolder))
        {
            dcpProcessSpec.EnvironmentVariables["DCP_DIAGNOSTICS_LOG_FOLDER"] = _dcpOptions.DiagnosticsLogFolder;
        }

        // Set diagnostic log level if configured (takes precedence over environment variable)
        if (!string.IsNullOrEmpty(_dcpOptions.DiagnosticsLogLevel))
        {
            dcpProcessSpec.EnvironmentVariables["DCP_DIAGNOSTICS_LOG_LEVEL"] = _dcpOptions.DiagnosticsLogLevel;
        }

        // Set preserve executable logs if configured (takes precedence over environment variable)
        if (_dcpOptions.PreserveExecutableLogs == true)
        {
            dcpProcessSpec.EnvironmentVariables["DCP_PRESERVE_EXECUTABLE_LOGS"] = "1";
        }

        return dcpProcessSpec;
    }

    private static bool ShouldRemoveInheritedMsBuildPaths(IConfiguration configuration)
    {
        DebugSessionInfoParser.TryGetSupportedLaunchConfigurations(
            configuration[KnownConfigNames.DebugSessionInfo],
            out var ideCapabilities);
        return MsBuildPathEnvironmentVariables.ShouldRemoveInherited(
            hasIdeSession: !string.IsNullOrEmpty(configuration[KnownConfigNames.DebugSessionPort]),
            ideCapabilities);
    }

    private void ConfigureBundledConPty(IDictionary<string, string> environmentVariables)
    {
        if (!OperatingSystem.IsWindows() ||
            environmentVariables.Keys.Any(key => string.Equals(key, DcpConPtyPathEnvironmentVariable, StringComparison.OrdinalIgnoreCase)))
        {
            // An explicitly inherited value, including an empty value, is authoritative. DCP treats an empty
            // value as a request to use the inbox provider and reports invalid nonempty paths itself.
            return;
        }

        if (TryGetBundledConPtyPath(
            _dcpOptions.TerminalHostPath,
            RuntimeInformation.ProcessArchitecture,
            RuntimeInformation.OSArchitecture,
            out var conPtyPath))
        {
            environmentVariables[DcpConPtyPathEnvironmentVariable] = conPtyPath;
            _logger.LogDebug("Configured DCP to use the bundled ConPTY provider at '{ConPtyPath}'.", conPtyPath);
        }
        else
        {
            // Older or customized layouts may not contain Hex1b's native payload. Leaving the variable unset
            // preserves DCP's inbox CreatePseudoConsole behavior instead of turning an optional enhancement into
            // an application startup failure.
            _logger.LogDebug("A complete bundled ConPTY provider was not found; DCP will use the inbox Windows provider.");
        }
    }

    internal static bool TryGetBundledConPtyPath(
        string? terminalHostPath,
        Architecture processArchitecture,
        Architecture osArchitecture,
        [NotNullWhen(true)] out string? conPtyPath)
    {
        conPtyPath = null;
        if (string.IsNullOrWhiteSpace(terminalHostPath) ||
            Path.GetDirectoryName(Path.GetFullPath(terminalHostPath)) is not { } directory)
        {
            return false;
        }

        var nativeHostDirectory = osArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };

        var runtimeIdentifier = processArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => null
        };

        if (nativeHostDirectory is null || runtimeIdentifier is null)
        {
            return false;
        }

        // Shipped CLI bundles flatten the selected RID's native assets into terminalhost/ and retain the ConPTY
        // provider in managed/ for compatibility launches. Repo-local portable builds
        // keep every RID under runtimes/<rid>/native. In both layouts conpty.dll must match the DCP/AppHost process
        // architecture, while OpenConsole.exe must match the native Windows architecture (for example, an x64
        // process running under emulation on ARM64 Windows uses win-x64/conpty.dll with arm64/OpenConsole.exe).
        string[] candidates =
        [
            directory,
            Path.Combine(directory, "runtimes", runtimeIdentifier, "native")
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "conpty.dll")) &&
                File.Exists(Path.Combine(candidate, nativeHostDirectory, "OpenConsole.exe")))
            {
                conPtyPath = candidate;
                return true;
            }
        }

        return false;
    }

    private void SetDcpProfilingEnvironment(IDictionary<string, string> environmentVariables)
    {
        if (_configuration.GetBool(KnownConfigNames.ProfilingEnabled, KnownConfigNames.Legacy.StartupProfilingEnabled) is { } profilingEnabled)
        {
            environmentVariables[KnownConfigNames.DcpOtelStartupProfilingEnabled] = profilingEnabled ? "true" : "false";
        }

        SetDcpProfilingEnvironmentValue(
            environmentVariables,
            KnownConfigNames.DcpOtelStartupTraceParent,
            KnownConfigNames.ProfilingTraceParent,
            KnownConfigNames.Legacy.StartupTraceParent);
        SetDcpProfilingEnvironmentValue(
            environmentVariables,
            KnownConfigNames.DcpOtelStartupTraceState,
            KnownConfigNames.ProfilingTraceState,
            KnownConfigNames.Legacy.StartupTraceState);
        SetDcpProfilingEnvironmentValue(
            environmentVariables,
            KnownConfigNames.DcpOtelProfilingSessionId,
            KnownConfigNames.ProfilingSessionId,
            KnownConfigNames.Legacy.StartupOperationId);
    }

    private void SetDcpProfilingEnvironmentValue(
        IDictionary<string, string> environmentVariables,
        string dcpKey,
        string primaryKey,
        string secondaryKey)
    {
        var value = _configuration.GetString(primaryKey, secondaryKey, fallbackOnEmpty: true);
        if (!string.IsNullOrWhiteSpace(value))
        {
            environmentVariables[dcpKey] = value;
        }
    }

    internal static Socket CreateLoggingSocket(string socketPath)
    {
        // This directory was allocated for the DCP session, not supplied as a socket override.
        SocketPermissionHelper.CreateDirectory(Path.GetDirectoryName(socketPath)!, repairExisting: true);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            SocketPermissionHelper.Bind(socket, socketPath);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task StartLoggingSocketAsync(Socket socket)
    {
        List<Task> outputLoggers = [];
        while (!_shutdownCts.IsCancellationRequested)
        {
            try
            {
                var acceptedSocket = await socket.AcceptAsync(_shutdownCts.Token).ConfigureAwait(false);
                outputLoggers.Add(Task.Run(() => LogSocketOutputAsync(acceptedSocket, _shutdownCts.Token)));
            }
            catch
            {
                // Suppress exceptions reading logs from DCP controllers
            }
        }

        await Task.WhenAll(outputLoggers).ConfigureAwait(false);
        socket.Dispose();
    }

    private async Task LogSocketOutputAsync(Socket socket, CancellationToken cancellationToken)
    {
        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var _ = cancellationToken.Register(s => ((NetworkStream)s!).Close(), stream);
        var reader = PipeReader.Create(stream);

        // Logger cache to avoid creating a new string per log line, for a few categories
        var loggerCache = new Dictionary<int, ILogger>();

        (ILogger, LogLevel, string message) GetLogInfo(ReadOnlySpan<byte> line)
        {
            if (!DcpLogParser.TryParseDcpLog(line, out var parsedMessage, out var logLevel, out var category))
            {
                // If parsing fails, return a default logger and the line as-is
                return (_logger, LogLevel.Debug, Encoding.UTF8.GetString(line));
            }

            var hash = new HashCode();
            hash.AddBytes(Encoding.UTF8.GetBytes(category));
            var hashValue = hash.ToHashCode();

            if (!loggerCache.TryGetValue(hashValue, out var logger))
            {
                // loggerFactory.CreateLogger internally caches, but we may as well cache the logger as well as the string
                // for the lifetime of this socket
                loggerCache[hashValue] = logger = _loggerFactory.CreateLogger($"Aspire.Hosting.Dcp.{category}");
            }

            // Map DCP log levels to Debug/Trace to reduce noise in AppHost output.
            // DCP errors are now flowing to resources and can be hidden from output,
            // so we log them at Debug or Trace level instead of using the original DCP log level.
            var appHostLogLevel = logLevel == LogLevel.Trace ? LogLevel.Trace : LogLevel.Debug;

            return (logger, appHostLogLevel, parsedMessage);
        }

        try
        {
            void LogLines(in ReadOnlySequence<byte> buffer, out SequencePosition position)
            {
                var seq = new SequenceReader<byte>(buffer);
                while (seq.TryReadTo(out ReadOnlySpan<byte> line, (byte)'\n'))
                {
                    var (logger, logLevel, message) = GetLogInfo(line);

                    logger.Log(logLevel, 0, message, null, static (value, ex) => value);
                }

                position = seq.Position;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);

                if (result.IsCompleted || result.IsCanceled)
                {
                    break;
                }

                LogLines(result.Buffer, out var position);

                reader.AdvanceTo(position, result.Buffer.End);
            }
        }
        catch
        {
            // Suppress exceptions reading logs from DCP controllers
        }
        finally
        {
            reader.Complete();
        }
    }

    private void TryShowContainerRuntimeNotification(DcpInfo dcpInfo, CancellationToken cancellationToken)
    {
        // Check if the interaction service is available (dashboard enabled)
        if (!_interactionService.IsAvailable)
        {
            return;
        }

        var containerRuntime = _dcpOptions.ContainerRuntime;
        if (string.IsNullOrEmpty(containerRuntime))
        {
            // Default runtime is Docker
            containerRuntime = KnownContainerRuntimes.Docker;
        }

        var installed = dcpInfo.Containers?.Installed ?? false;
        var running = dcpInfo.Containers?.Running ?? false;

        // Early check: if container runtime is not installed, show notification and return immediately (no polling)
        if (!installed)
        {
            string title = InteractionStrings.ContainerRuntimeNotInstalledTitle;
            string message = string.Format(CultureInfo.CurrentCulture, InteractionStrings.ContainerRuntimeNotInstalledMessage, "https://aka.ms/aspire/containers");

            var options = new NotificationInteractionOptions
            {
                Intent = MessageIntent.Error,
                LinkText = InteractionStrings.ContainerRuntimeLinkText,
                LinkUrl = "https://aka.ms/aspire/containers"
            };

            // Show notification without polling (non-auto-dismiss)
            _ = _interactionService.PromptNotificationAsync(title, message, options, cancellationToken);
            return;
        }

        // Only show notification if container runtime is installed but not running
        // If not installed, that's usually a more fundamental setup issue that would be addressed differently
        if (installed && !running)
        {
            string title = InteractionStrings.ContainerRuntimeUnhealthyTitle;
            var (message, linkUrl) = DcpDependencyCheck.BuildContainerRuntimeUnhealthyMessage(containerRuntime);

            var options = new NotificationInteractionOptions
            {
                Intent = MessageIntent.Error,
                LinkText = linkUrl is not null ? InteractionStrings.ContainerRuntimeLinkText : null,
                LinkUrl = linkUrl
            };

            // Create a cancellation token source that can be cancelled when runtime becomes healthy
            var notificationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);

            // Single background task to show notification and poll for health updates
            _ = Task.Run(async () =>
            {
                try
                {
                    // First, show the notification
                    var notificationTask = _interactionService.PromptNotificationAsync(title, message, options, notificationCts.Token);

                    // Then poll for container runtime health updates every 5 seconds
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), _timeProvider);
                    while (await timer.WaitForNextTickAsync(notificationCts.Token).ConfigureAwait(false))
                    {
                        try
                        {
                            var dcpInfo = await _dependencyCheckService.GetDcpInfoAsync(force: true, cancellationToken: notificationCts.Token).ConfigureAwait(false);

                            if (dcpInfo is not null && IsContainerRuntimeHealthy(dcpInfo))
                            {
                                // Container runtime is now healthy, exit the polling loop
                                break;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected when cancellation is requested
                            break;
                        }
                        catch (Exception ex)
                        {
                            // Log but continue polling
                            _logger.LogDebug(ex, "Error while polling container runtime health for notification");
                        }
                    }

                    // Cancel the notification at the end of the loop
                    notificationCts.Cancel();

                    // Wait for notification task to complete
                    try
                    {
                        await notificationTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when notification is cancelled
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected when cancellation is requested
                }
                catch (Exception ex)
                {
                    // Log but don't propagate notification errors
                    _logger.LogDebug(ex, "Failed to show container runtime notification or poll for health");
                }
                finally
                {
                    notificationCts.Dispose();
                }
            }, cancellationToken);
        }
    }

    private static bool IsContainerRuntimeHealthy(DcpInfo dcpInfo)
    {
        var installed = dcpInfo.Containers?.Installed ?? false;
        var running = dcpInfo.Containers?.Running ?? false;
        return installed && running;
    }

    /// <summary>
    /// Determines whether a resource uses HTTPS/TLS by checking for HTTPS endpoint annotations
    /// or active HTTPS certificate configuration callbacks that haven't been disabled.
    /// </summary>
    private static bool ResourceUsesTls(IResource resource)
    {
        // Check if the resource has any HTTPS endpoints
        if (resource.Annotations.OfType<EndpointAnnotation>().Any(e => e.UriScheme is "https"))
        {
            return true;
        }

        // Check if the resource has an HTTPS certificate configuration callback that hasn't been
        // disabled via WithoutHttpsCertificate(). HttpsCertificateAnnotation has no effect without
        // HttpsCertificateConfigurationCallbackAnnotation, so it's only checked as a filter here.
        if (resource.Annotations.OfType<HttpsCertificateConfigurationCallbackAnnotation>().Any())
        {
            // The callback is present. Check if it's been disabled by WithoutHttpsCertificate()
            // which sets UseDeveloperCertificate = false and Certificate = null.
            if (resource.TryGetLastAnnotation<HttpsCertificateAnnotation>(out var certAnnotation)
                && certAnnotation.UseDeveloperCertificate is false or null
                && certAnnotation.Certificate is null)
            {
                return false;
            }

            return true;
        }

        return false;
    }
}
