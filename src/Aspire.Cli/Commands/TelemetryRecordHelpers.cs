// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Hosting;
using Aspire.Shared.Recording;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

/// <summary>
/// Helpers shared by <c>aspire otel record</c> and <c>aspire otel record stop</c>.
/// </summary>
internal static class TelemetryRecordHelpers
{
    // The recorder writes its output while it shuts down, and reports progress in its state file as it does. This is how
    // long it can go without progress before it's given up on, not a limit on the whole write: --max-size has no upper
    // bound, so a recording of many gigabytes can take longer than any fixed limit.
    internal static TimeSpan FinalizeTimeout { get; } = TimeSpan.FromMinutes(10);

    // The recorder only has to start shutting down before it answers, so a request that takes longer isn't going to be
    // answered. HttpClient's own default (100 seconds) would keep the user waiting for nothing.
    internal static TimeSpan StopRequestTimeout { get; } = TimeSpan.FromSeconds(10);

    private const int MaxStopRequestAttempts = 3;

    private static readonly TimeSpan s_stopRequestRetryDelay = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(200);

    // The recorder records its start time a moment after its process starts. Allow generous slack for a slow start.
    private static readonly TimeSpan s_startTimeTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets the directory that holds the state files of running recordings.
    /// </summary>
    /// <remarks>
    /// State files hold each recorder's control key, so the directory is created with owner-only permissions.
    /// </remarks>
    internal static string GetRecordingsDirectory(string aspireHomeDirectory) => Path.Combine(aspireHomeDirectory, "recordings");

    /// <summary>
    /// Resolves a recording's output directory to the form stored in its state file.
    /// </summary>
    /// <remarks>
    /// <see cref="Path.GetFullPath(string, string)"/> keeps a trailing separator, so <c>./recording/</c> and
    /// <c>./recording</c> would otherwise name the same directory differently. The recorder places its staging
    /// directory next to this path and <c>aspire otel record stop --output</c> compares it, so both need one spelling.
    /// </remarks>
    internal static string NormalizeOutputPath(string path, string workingDirectory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, workingDirectory));

    /// <summary>
    /// Parses a size such as <c>200MB</c>, <c>1.5GB</c>, <c>512KB</c> or <c>1048576</c> (bytes).
    /// </summary>
    /// <remarks>
    /// Units are binary (1KB = 1024 bytes), case-insensitive, and may be separated from the number by spaces.
    /// A trailing <c>B</c> is optional (<c>200M</c> is <c>200MB</c>).
    /// </remarks>
    internal static bool TryParseSize(string? value, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim().ToUpperInvariant();
        var unitStart = text.Length;
        while (unitStart > 0 && char.IsLetter(text[unitStart - 1]))
        {
            unitStart--;
        }

        var multiplier = text[unitStart..] switch
        {
            "" or "B" => 1L,
            "K" or "KB" => 1024L,
            "M" or "MB" => 1024L * 1024,
            "G" or "GB" => 1024L * 1024 * 1024,
            _ => 0L
        };

        if (multiplier == 0 ||
            !double.TryParse(text[..unitStart].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
            number <= 0)
        {
            return false;
        }

        var result = number * multiplier;
        if (result >= long.MaxValue)
        {
            return false;
        }

        bytes = (long)result;
        return bytes > 0;
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"),
        >= 1024L * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
        >= 1024L => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes} B")
    };

    /// <summary>
    /// Determines whether the recorder described by <paramref name="state"/> is still running.
    /// </summary>
    /// <remarks>
    /// Process IDs are reused, so a live process with the recorded ID isn't enough: a recorder that was killed leaves
    /// a state file whose ID can later belong to an unrelated process. The recorder starts before it writes
    /// <see cref="RecordingState.StartedAt"/>, so a process that started after that time is a different process.
    /// </remarks>
    internal static bool IsRecorderRunning(RecordingState state)
    {
        try
        {
            using var process = Process.GetProcessById(state.ProcessId);
            if (process.HasExited)
            {
                return false;
            }

            try
            {
                return process.StartTime.ToUniversalTime() <= state.StartedAt.UtcDateTime + s_startTimeTolerance;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // The start time can't be read (for example, access is denied). Assume the recorder is running rather
                // than discard the state file of a recording that may still need to be stopped and saved.
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // GetProcessById throws ArgumentException when no process has the ID.
            return false;
        }
    }

    /// <summary>
    /// Determines whether an inherited environment variable is removed from the recorder's environment.
    /// </summary>
    /// <remarks>
    /// The recorder is the dashboard, so it would otherwise read the user's own dashboard settings from the
    /// environment. Some break recording: <c>ASPIRE_DASHBOARD_PERSISTENCE_MODE=Run</c> fails validation,
    /// <c>DASHBOARD__OTLP__AUTHMODE=ApiKey</c> rejects the recorded app's exports, and a config file or Kestrel
    /// settings can add endpoints or change the store, and a resource service URL without its client settings fails
    /// validation. The CLI supplies every setting the recorder needs, so inherited
    /// dashboard and Kestrel settings are dropped. Telemetry opt-outs are kept: dropping them would turn usage
    /// telemetry back on. Inherited CLI parent identity is dropped too, so the recorder's parent-liveness watchdog
    /// never watches another CLI process, which would stop a detached recorder when that process exits.
    /// OTLP exporter settings are dropped because the dashboard traces its own requests and SQL statements when an
    /// exporter endpoint is set. The endpoint is often the recorder's own, so the recording would fill with spans
    /// about recording it.
    /// </remarks>
    internal static bool IsRemovedFromRecorderEnvironment(string name)
    {
        if (string.Equals(name, KnownConfigNames.DashboardTelemetryOptOut, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, DashboardConfigNames.Legacy.DebugSessionTelemetryOptOutName.EnvVarName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.StartsWith("ASPIRE_DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("DOTNET_DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("DASHBOARD__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Kestrel__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("OTEL_EXPORTER_OTLP_", StringComparison.OrdinalIgnoreCase) ||
            // The resource service URL has no dashboard prefix. Left in place without its client settings (dropped
            // above), it would make the recorder fail validation for an unconfigured resource service client.
            string.Equals(name, KnownConfigNames.ResourceServiceEndpointUrl, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, KnownConfigNames.Legacy.ResourceServiceEndpointUrl, StringComparison.OrdinalIgnoreCase) ||
            name is KnownConfigNames.CliProcessId or KnownConfigNames.CliProcessStarted or KnownConfigNames.CliProcessStartedStable;
    }

    /// <summary>
    /// Determines whether an attached <c>aspire otel record</c> still owns the recording's state file.
    /// </summary>
    /// <remarks>
    /// An attached CLI reads the recorder's final status from the state file after the recorder exits, then deletes
    /// it. Deleting it from another CLI process first would make the attached CLI report a saved recording as lost.
    /// </remarks>
    internal static bool IsOwnedByRunningLauncher(RecordingState state) =>
        state.LauncherProcessId is { } launcherProcessId && IsProcessRunning(launcherProcessId);

    internal static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // GetProcessById throws ArgumentException when no process has the ID.
            return false;
        }
    }

    /// <summary>
    /// Creates the handler for requests to a recorder's control endpoint.
    /// </summary>
    /// <remarks>
    /// The control endpoint is on this machine's loopback address. The default handler follows <c>HTTP_PROXY</c> and
    /// only skips loopback addresses that <c>NO_PROXY</c> lists, so on a machine with a proxy the request would be sent
    /// there and never reach the recorder.
    /// </remarks>
    internal static SocketsHttpHandler CreateControlHandler() => new() { UseProxy = false };

    internal static HttpClient CreateControlClient() => new(CreateControlHandler());

    /// <summary>
    /// Asks a recorder to stop. It writes its output and exits.
    /// </summary>
    /// <remarks>
    /// A timeout or a server error can be temporary, for example while the recorder is busy ingesting, so the request
    /// is repeated a few times. Asking a recorder that is already stopping again is harmless.
    /// </remarks>
    /// <param name="httpClient">The client to send the request with. See <see cref="CreateControlClient"/>.</param>
    /// <param name="state">The recorder's state.</param>
    /// <param name="requestTimeout">How long to wait for the response to each attempt.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    internal static async Task<StopRequestResult> RequestStopAsync(HttpClient httpClient, RecordingState state, TimeSpan requestTimeout, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await SendStopRequestAsync(httpClient, state, requestTimeout, cancellationToken).ConfigureAwait(false);
            var isTemporary = result.Outcome == StopRequestOutcome.TimedOut || result is { Outcome: StopRequestOutcome.Rejected, StatusCode: >= 500 };
            if (!isTemporary || attempt == MaxStopRequestAttempts)
            {
                return result;
            }

            await Task.Delay(s_stopRequestRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops a recorder this CLI launched: asks it to stop, and signals its process when the request doesn't work.
    /// </summary>
    /// <param name="httpClient">The client to send the request with. See <see cref="CreateControlClient"/>.</param>
    /// <param name="state">The recorder's state.</param>
    /// <param name="requestTimeout">How long to wait for the response to each stop request.</param>
    /// <param name="signalAsync">Sends the recorder's process a graceful shutdown signal, on which it also saves the recording.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>
    /// The result of the stop request, and whether the recorder is expected to stop. When it isn't, waiting for it to
    /// save the recording is pointless.
    /// </returns>
    internal static async Task<(StopRequestResult Request, bool IsStopping)> StopLaunchedRecorderAsync(
        HttpClient httpClient,
        RecordingState state,
        TimeSpan requestTimeout,
        Func<CancellationToken, Task<bool>> signalAsync,
        ILogger logger)
    {
        // Not cancellable: this runs after Ctrl+C, when the command's token is already cancelled.
        var request = await RequestStopAsync(httpClient, state, requestTimeout, CancellationToken.None).ConfigureAwait(false);
        if (request.Outcome is StopRequestOutcome.Accepted or StopRequestOutcome.Unreachable)
        {
            return (request, IsStopping: true);
        }

        logger.LogWarning("The recorder didn't accept the stop request ({Outcome}, status {StatusCode}). Signaling its process instead.", request.Outcome, request.StatusCode);
        try
        {
            return (request, await signalAsync(CancellationToken.None).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            // How a process is signaled depends on the platform, and so does how it fails. Whatever the reason, the
            // caller must still report that the recorder can't be stopped instead of failing with an unrelated error.
            logger.LogError(ex, "Failed to signal the recorder process {ProcessId}.", state.ProcessId);
            return (request, IsStopping: false);
        }
    }

    private static async Task<StopRequestResult> SendStopRequestAsync(HttpClient httpClient, RecordingState state, TimeSpan requestTimeout, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(state.ControlUrl) || string.IsNullOrEmpty(state.ControlApiKey))
        {
            return StopRequestResult.Rejected(statusCode: null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(state.ControlUrl), RecordingConstants.StopPath));
        request.Headers.Add(RecordingConstants.ControlApiKeyHeaderName, state.ControlApiKey);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(requestTimeout);
        try
        {
            using var response = await httpClient.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? StopRequestResult.Accepted : StopRequestResult.Rejected((int)response.StatusCode);
        }
        catch (HttpRequestException)
        {
            // The recorder may already be stopping (for example after it received the terminal's own Ctrl+C), in
            // which case its server no longer accepts connections. Waiting for it to exit is still right.
            return StopRequestResult.Unreachable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StopRequestResult.TimedOut;
        }
    }

    /// <summary>
    /// Finds the program of a command given as an explicit path, with the extension rules of the Windows shells.
    /// </summary>
    /// <remarks>
    /// <see cref="PathLookupHelper.TryResolveExecutablePath"/> applies <c>PATHEXT</c> only to names it searches on PATH
    /// and returns paths as given. A Windows shell also runs <c>.\build</c> as <c>build.cmd</c>, so the same path must
    /// work here. As in the PATH lookup, a file with an extension is preferred over one without: tools such as npm
    /// install both a Unix shell script (<c>npm</c>) and a Windows one (<c>npm.cmd</c>), and only the second runs.
    /// </remarks>
    /// <param name="path">The path of the program.</param>
    /// <param name="pathExtensions">The executable extensions to try, or <see langword="null"/> when the platform has none.</param>
    /// <param name="fileExists">Checks whether a file exists.</param>
    /// <returns>The path of the file to run, or <see langword="null"/> when there is none.</returns>
    internal static string? FindExecutableFile(string path, string[]? pathExtensions, Func<string, bool> fileExists)
    {
        if (pathExtensions is not null && !pathExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var extension in pathExtensions)
            {
                if (fileExists(path + extension))
                {
                    return path + extension;
                }
            }
        }

        return fileExists(path) ? path : null;
    }

    /// <summary>
    /// Checks that a recording can be written, by creating and removing the directory it's staged in.
    /// </summary>
    /// <remarks>
    /// The recorder only writes its output when it stops, and its store is temporary. Without this check, an output
    /// location that can't be written would be discovered after hours of recording, with everything lost.
    /// </remarks>
    /// <exception cref="IOException">The directory can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The user can't write to the location.</exception>
    internal static void EnsureOutputCanBeWritten(string outputPath)
    {
        var probePath = RecordingStagingDirectory.GetPath(outputPath);

        // Creating the probe also creates missing parent directories. Remove those again, so a recording that then fails
        // to start leaves nothing behind.
        var createdDirectories = new List<string>();
        for (var directory = probePath; directory is not null && !Directory.Exists(directory); directory = Path.GetDirectoryName(directory))
        {
            createdDirectories.Add(directory);
        }

        try
        {
            OwnerOnlyDirectory.Create(probePath);
        }
        finally
        {
            foreach (var directory in createdDirectories)
            {
                try
                {
                    // Not recursive: if another program put something in it meanwhile, it isn't ours to delete.
                    Directory.Delete(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // It wasn't created, or is in use. An empty directory left behind doesn't prevent recording.
                }
            }
        }
    }

    /// <summary>
    /// Determines whether a recorder that is saving its recording has gone too long without progress.
    /// </summary>
    /// <param name="state">The recorder's latest state, or <see langword="null"/> when it can't be read.</param>
    /// <param name="waitStartedAt">When the wait for the recorder began.</param>
    /// <param name="now">The current time.</param>
    /// <param name="timeout">How long the recorder can go without progress.</param>
    internal static bool HasStalled(RecordingState? state, DateTimeOffset waitStartedAt, DateTimeOffset now, TimeSpan timeout)
    {
        var lastProgressAt = state?.SavingProgressAt is { } progressAt && progressAt > waitStartedAt ? progressAt : waitStartedAt;
        return now - lastProgressAt >= timeout;
    }

    /// <summary>
    /// Waits for a recorder this CLI launched to exit, for as long as it makes progress saving the recording.
    /// </summary>
    /// <returns><see langword="true"/> when the recorder exited, or <see langword="false"/> when it stalled.</returns>
    internal static async Task<bool> WaitForRecorderExitAsync(Task exitTask, string stateFilePath, TimeSpan timeout, TimeProvider timeProvider)
    {
        var waitStartedAt = timeProvider.GetUtcNow();
        while (await Task.WhenAny(exitTask, Task.Delay(s_pollInterval, timeProvider, CancellationToken.None)).ConfigureAwait(false) != exitTask)
        {
            if (HasStalled(RecordingStateFile.TryRead(stateFilePath), waitStartedAt, timeProvider.GetUtcNow(), timeout))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets the message for a recorder that exited before it was ready. The recorder is the dashboard binary and
    /// uses the dashboard's exit codes, but users ran <c>aspire otel record</c>, so the messages name the recorder.
    /// </summary>
    internal static string GetRecorderExitCodeMessage(int exitCode) => exitCode switch
    {
        DashboardExitCodes.UnexpectedError => TelemetryCommandStrings.RecorderExitedUnexpectedError,
        DashboardExitCodes.ValidationFailure => TelemetryCommandStrings.RecorderExitedValidationFailure,
        DashboardExitCodes.AddressInUse => TelemetryCommandStrings.RecorderExitedAddressInUse,
        _ => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecorderExitedWithError, exitCode)
    };

    /// <summary>
    /// Waits for a recorder to report a final status in its state file, or to exit without one.
    /// </summary>
    /// <exception cref="TimeoutException">The recorder made no progress for <paramref name="timeout"/>.</exception>
    /// <returns>The final state, or <see langword="null"/> when the recorder exited without writing its output.</returns>
    internal static async Task<RecordingState?> WaitForCompletionAsync(string stateFilePath, int processId, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var waitStartedAt = timeProvider.GetUtcNow();
        while (true)
        {
            var state = RecordingStateFile.TryRead(stateFilePath);
            if (state is { Status: RecordingConstants.StatusCompleted or RecordingConstants.StatusFailed })
            {
                return state;
            }

            if (!IsProcessRunning(processId))
            {
                // Read once more: the recorder writes its final state just before it exits.
                state = RecordingStateFile.TryRead(stateFilePath);
                return state is { Status: RecordingConstants.StatusCompleted or RecordingConstants.StatusFailed } ? state : null;
            }

            if (HasStalled(state, waitStartedAt, timeProvider.GetUtcNow(), timeout))
            {
                throw new TimeoutException();
            }

            await Task.Delay(s_pollInterval, timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lists the state files of recordings started by this user.
    /// </summary>
    internal static List<(string StateFilePath, RecordingState State)> ListRecordings(string recordingsDirectory)
    {
        var recordings = new List<(string, RecordingState)>();
        if (!Directory.Exists(recordingsDirectory))
        {
            return recordings;
        }

        foreach (var path in Directory.EnumerateFiles(recordingsDirectory, "*.json"))
        {
            if (RecordingStateFile.TryRead(path) is { } state)
            {
                recordings.Add((path, state));
            }
        }

        return recordings;
    }

    internal static void DeleteStateFile(string stateFilePath)
    {
        try
        {
            File.Delete(stateFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort. A leftover state file of a finished recording is ignored by `aspire otel record stop`.
        }
    }

    /// <summary>
    /// Shows the result of a recording that has stopped.
    /// </summary>
    /// <returns><see langword="true"/> when the recording was written.</returns>
    /// <param name="interactionService">The interaction service.</param>
    /// <param name="state">The recorder's final state, or <see langword="null"/> when it exited without one.</param>
    /// <param name="outputPath">The recording directory.</param>
    /// <param name="recordedCommand">The program name of a recorded command (never its arguments), or <see langword="null"/> when the recording wasn't of a command.</param>
    /// <param name="errorMessage">The error to report when the recording wasn't saved.</param>
    internal static bool DisplayResult(IInteractionService interactionService, RecordingState? state, string outputPath, string? recordedCommand, [NotNullWhen(false)] out string? errorMessage)
    {
        if (state is null)
        {
            errorMessage = string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingExitedWithoutOutput, outputPath);
            return false;
        }

        if (state.Status != RecordingConstants.StatusCompleted)
        {
            errorMessage = string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingFailed, state.OutputPath, state.Error);
            return false;
        }

        interactionService.DisplaySuccess(string.Format(
            CultureInfo.CurrentCulture,
            TelemetryCommandStrings.RecordingSaved,
            state.OutputPath,
            FormatSize(state.OutputSizeBytes ?? 0)));

        // An empty recording usually means the app isn't instrumented, doesn't read the standard OTLP exporter
        // variables, or has its export turned off. Say so instead of leaving an empty recording unexplained. The
        // check is on what reached the recorder, so it applies to any app or tool, whatever the reason.
        if (state.Statistics is { ReceivedSpans: 0, ReceivedLogs: 0, ReceivedMetricPoints: 0 })
        {
            interactionService.DisplayWarning(recordedCommand is not null
                ? string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingNoTelemetryFromCommand, recordedCommand, "OTEL_EXPORTER_OTLP_*")
                : TelemetryCommandStrings.RecordingNoTelemetry);
            errorMessage = null;
            return true;
        }

        interactionService.DisplaySubtleMessage(string.Format(
            CultureInfo.CurrentCulture,
            TelemetryCommandStrings.RecordingSavedHint,
            $"aspire dashboard run --file \"{state.OutputPath}\"",
            // SQL string literals escape a single quote by doubling it.
            $"read_otlp_traces('{Path.Combine(state.OutputPath, RecordingConstants.TracesFileName).Replace("'", "''", StringComparison.Ordinal)}')"));

        if (state.Statistics is { Truncated: true } statistics)
        {
            // Rolling recordings lose traces, or the first spans of a large trace, from the start; stop recordings lose
            // individual spans at the end.
            var message = state.WhenFull == "Rolling"
                ? string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingTruncatedRolling,
                    FormatSize(state.MaxSizeBytes), statistics.EvictedTraces, statistics.EvictedLogs, statistics.EvictedMetricPoints, statistics.EvictedSpans)
                : string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingTruncatedStop,
                    FormatSize(state.MaxSizeBytes), statistics.DroppedSpans, statistics.DroppedLogs, statistics.DroppedMetricPoints);
            interactionService.DisplayWarning(message);
        }

        // Separate from the size limit: raising --max-size wouldn't have kept these.
        if (state.Statistics is { } counts && (counts.RejectedSpans > 0 || counts.RejectedLogs > 0 || counts.RejectedMetricPoints > 0))
        {
            interactionService.DisplayWarning(string.Format(
                CultureInfo.CurrentCulture,
                TelemetryCommandStrings.RecordingRejected,
                counts.RejectedSpans,
                counts.RejectedLogs,
                counts.RejectedMetricPoints));
        }

        errorMessage = null;
        return true;
    }

    /// <summary>
    /// Points a command's OpenTelemetry exporters at the recorder.
    /// </summary>
    /// <remarks>
    /// OpenTelemetry SDKs read the standard exporter variables, so any instrumented app the command starts, and its
    /// children, which inherit the environment, sends to the recorder.
    /// See https://opentelemetry.io/docs/specs/otel/protocol/exporter/.
    /// <list type="bullet">
    ///   <item>gRPC is used unless the environment already asks for an HTTP protocol (http/protobuf or http/json),
    ///   because SDKs differ in which protocol they default to.</item>
    ///   <item>Signal-specific endpoint and protocol variables take precedence over the general ones, so they are
    ///   removed. Otherwise that signal would bypass the recorder.</item>
    /// </list>
    /// </remarks>
    internal static void ApplyOtlpEnvironment(IDictionary<string, string?> environment, RecordingState state)
    {
        environment.TryGetValue(KnownOtelConfigNames.ExporterOtlpProtocol, out var protocol);
        var wantsHttp = protocol?.StartsWith("http/", StringComparison.OrdinalIgnoreCase) == true;

        if ((wantsHttp || state.OtlpGrpcUrl is null) && state.OtlpHttpUrl is not null)
        {
            environment[KnownOtelConfigNames.ExporterOtlpEndpoint] = state.OtlpHttpUrl;
            if (!wantsHttp)
            {
                environment[KnownOtelConfigNames.ExporterOtlpProtocol] = "http/protobuf";
            }
        }
        else
        {
            environment[KnownOtelConfigNames.ExporterOtlpEndpoint] = state.OtlpGrpcUrl;
            environment[KnownOtelConfigNames.ExporterOtlpProtocol] = "grpc";
        }

        foreach (var signal in (string[])["TRACES", "METRICS", "LOGS"])
        {
            environment.Remove($"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT");
            environment.Remove($"OTEL_EXPORTER_OTLP_{signal}_PROTOCOL");
        }
    }

    internal static string CreateStateFileName(TimeProvider timeProvider) =>
        string.Create(CultureInfo.InvariantCulture, $"{timeProvider.GetUtcNow():yyyyMMddTHHmmssfff}-{TokenGenerator.GenerateToken()[..8]}.json");
}

/// <summary>
/// The outcome of asking a recorder to stop.
/// </summary>
/// <param name="Outcome">Whether the recorder accepted the request, refused it, didn't answer in time, or couldn't be reached.</param>
/// <param name="StatusCode">The HTTP status code of a refused request, or <see langword="null"/> when none was received.</param>
internal sealed record StopRequestResult(StopRequestOutcome Outcome, int? StatusCode)
{
    public static StopRequestResult Accepted { get; } = new(StopRequestOutcome.Accepted, StatusCode: null);

    public static StopRequestResult Unreachable { get; } = new(StopRequestOutcome.Unreachable, StatusCode: null);

    public static StopRequestResult TimedOut { get; } = new(StopRequestOutcome.TimedOut, StatusCode: null);

    public static StopRequestResult Rejected(int? statusCode) => new(StopRequestOutcome.Rejected, statusCode);
}

internal enum StopRequestOutcome
{
    Accepted,

    // The recorder answered but refused, for example with a wrong control key: it won't stop on its own.
    Rejected,

    // The recorder didn't answer in time. It may or may not be stopping.
    TimedOut,

    // The recorder doesn't accept connections, which usually means it's already stopping.
    Unreachable
}
