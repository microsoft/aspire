// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Cli.Bundles;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;
using Aspire.Cli.Layout;
using Aspire.Cli.Processes;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Aspire.Shared.Recording;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Commands;

/// <summary>
/// Records OTLP telemetry to a file with a headless dashboard: <c>aspire otel record</c>.
/// </summary>
/// <remarks>
/// The recorder is the bundled dashboard in recording mode. It runs the OTLP endpoints and the dashboard's SQLite
/// store, but no UI. When it stops, it writes the store to the output directory as OTLP JSON Lines files, one per
/// signal (traces.jsonl, logs.jsonl, metrics.jsonl), which tools such as DuckDB's otlp extension can query directly. The CLI and the recorder communicate
/// through a state file in <c>~/.aspire/recordings</c>: the recorder publishes its resolved endpoints and control
/// key there when it's ready, and its final status when it has written the output.
/// </remarks>
internal sealed class TelemetryRecordCommand : BaseCommand
{
    private const string DefaultMaxSize = "200MB";
    private const string DefaultOtlpGrpcUrl = "http://localhost:4317";
    private const string DefaultOtlpHttpUrl = "http://localhost:4318";

    // Bundle extraction has already completed by the time the recorder starts, so it only has to bind its endpoints
    // and create its store.
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan s_startupPollInterval = TimeSpan.FromMilliseconds(100);

    // After Ctrl+C, how long a recorded command has to exit on its own before it's killed. A terminal delivers Ctrl+C
    // to the command too, and stopping it gracefully lets its OpenTelemetry SDK flush what it hasn't exported yet.
    private static readonly TimeSpan s_commandStopTimeout = TimeSpan.FromSeconds(30);

    private readonly IBundleService _bundleService;
    private readonly LayoutProcessRunner _layoutProcessRunner;
    private readonly FileLoggerProvider _fileLoggerProvider;
    private readonly IProcessTreeGracefulShutdownSignaler _gracefulShutdownSignaler;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TelemetryRecordCommand> _logger;

    private static readonly Option<string?> s_outputOption = new("--output", "-o")
    {
        Description = TelemetryCommandStrings.RecordOutputOptionDescription
    };

    private static readonly Option<string> s_maxSizeOption = new("--max-size")
    {
        Description = TelemetryCommandStrings.RecordMaxSizeOptionDescription,
        DefaultValueFactory = _ => DefaultMaxSize
    };

    private static readonly Option<RecordingWhenFullOption> s_whenFullOption = new("--when-full")
    {
        Description = TelemetryCommandStrings.RecordWhenFullOptionDescription,
        DefaultValueFactory = _ => RecordingWhenFullOption.Rolling
    };

    private static readonly Option<string> s_otlpGrpcUrlOption = new("--otlp-grpc-url")
    {
        Description = TelemetryCommandStrings.RecordOtlpGrpcUrlOptionDescription,
        DefaultValueFactory = _ => DefaultOtlpGrpcUrl
    };

    private static readonly Option<string> s_otlpHttpUrlOption = new("--otlp-http-url")
    {
        Description = TelemetryCommandStrings.RecordOtlpHttpUrlOptionDescription,
        DefaultValueFactory = _ => DefaultOtlpHttpUrl
    };

    private static readonly Option<bool> s_detachOption = new("--detach")
    {
        Description = TelemetryCommandStrings.RecordDetachOptionDescription
    };

    private static readonly Option<OutputFormat> s_formatOption = new("--format")
    {
        Description = TelemetryCommandStrings.RecordFormatOptionDescription
    };

    // `aspire otel record [options] -- <command> [args...]`. Tokens after `--` are never parsed as options, so the
    // command's own options (for example `dotnet test --filter x`) pass through unchanged.
    private static readonly ForwardedCommandArgument s_commandArgument = new("command")
    {
        Description = TelemetryCommandStrings.RecordCommandArgumentDescription,
        Arity = ArgumentArity.ZeroOrMore
    };

    public TelemetryRecordCommand(
        TelemetryRecordStopCommand stopCommand,
        IBundleService bundleService,
        LayoutProcessRunner layoutProcessRunner,
        FileLoggerProvider fileLoggerProvider,
        IProcessTreeGracefulShutdownSignaler gracefulShutdownSignaler,
        TimeProvider timeProvider,
        ILogger<TelemetryRecordCommand> logger,
        CommonCommandServices services)
        : base("record", TelemetryCommandStrings.RecordDescription, services)
    {
        _bundleService = bundleService;
        _layoutProcessRunner = layoutProcessRunner;
        _fileLoggerProvider = fileLoggerProvider;
        _gracefulShutdownSignaler = gracefulShutdownSignaler;
        _timeProvider = timeProvider;
        _logger = logger;

        Options.Add(s_outputOption);
        Options.Add(s_maxSizeOption);
        Options.Add(s_whenFullOption);
        Options.Add(s_otlpGrpcUrlOption);
        Options.Add(s_otlpHttpUrlOption);
        Options.Add(s_detachOption);
        Options.Add(s_formatOption);
        Arguments.Add(s_commandArgument);

        Subcommands.Add(stopCommand);
    }

    internal override HelpGroup HelpGroup => HelpGroup.Monitoring;

    protected override string CancellationMessage => TelemetryCommandStrings.RecordingStopping;

    // Stopping an attached recording writes the output, which takes as long as the recording is large. The wait for the
    // recorder has its own limit, on time without progress (see TelemetryRecordHelpers.FinalizeTimeout), so this one
    // only has to be longer than any real recording needs. A second Ctrl+C still abandons the recording immediately.
    protected override TimeSpan GracefulShutdownBudget => TimeSpan.FromDays(1);

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        var detach = parseResult.GetValue(s_detachOption);
        var format = parseResult.GetValue(s_formatOption);
        if (format == OutputFormat.Json && !detach)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordFormatRequiresDetach, "--format", "--detach"));
        }

        RecordedCommand? recordedCommand = null;
        if (parseResult.GetValue(s_commandArgument) is { Length: > 0 } command)
        {
            // Without the separator, options this command also has, such as -o or --format, are parsed as its own and
            // silently removed from the command: `aspire otel record dotnet publish -o out` would run `dotnet publish`
            // and record to `out`. Don't echo the command in the error, as its arguments can hold secrets.
            var forwardedTokenCount = parseResult.Tokens.SkipWhile(token => token.Type != TokenType.DoubleDash).Skip(1).Count();
            if (forwardedTokenCount != command.Length)
            {
                return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandWithoutSeparator, "--", "aspire otel record -- dotnet test"));
            }

            if (detach)
            {
                return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandWithDetach, "--detach"));
            }

            // Resolve before starting the recorder so a typo fails fast instead of producing an empty recording.
            // A path (rather than a bare command name) is returned as given without being checked, so check it here.
            var pathExtensions = OperatingSystem.IsWindows() ? PathLookupHelper.GetWindowsPathExtensions(Environment.GetEnvironmentVariable("PATHEXT")) : null;
            if (!PathLookupHelper.TryResolveExecutablePath(command[0], out var resolvedPath) ||
                TelemetryRecordHelpers.FindExecutableFile(resolvedPath, pathExtensions, File.Exists) is not { } executablePath)
            {
                return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandNotFound, command[0]));
            }

            recordedCommand = RecordedCommand.Create(executablePath, command);
        }

        var outputPath = TelemetryRecordHelpers.NormalizeOutputPath(
            parseResult.GetValue(s_outputOption) ?? string.Create(CultureInfo.InvariantCulture, $"aspire-recording-{_timeProvider.GetLocalNow():yyyyMMdd-HHmmss}"),
            ExecutionContext.WorkingDirectory.FullName);

        // The recording is a directory. An empty directory is fine (the user may have created it); anything else would
        // mix the recording with unrelated files or overwrite an earlier recording.
        if (File.Exists(outputPath) || (Directory.Exists(outputPath) && Directory.EnumerateFileSystemEntries(outputPath).Any()))
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordOutputExists, outputPath));
        }

        var maxSizeText = parseResult.GetValue(s_maxSizeOption);
        if (!TelemetryRecordHelpers.TryParseSize(maxSizeText, out var maxSizeBytes) || maxSizeBytes < 1024 * 1024)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordInvalidMaxSize, maxSizeText));
        }

        try
        {
            TelemetryRecordHelpers.EnsureOutputCanBeWritten(outputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingFailed, outputPath, ex.Message));
        }

        using var layoutLease = await DashboardRunCommand.EnsureDashboardBundleAsync(_bundleService, InteractionService, cancellationToken).ConfigureAwait(false);
        var dashboardPath = layoutLease?.Layout.GetDashboardPath();
        if (dashboardPath is null || !File.Exists(dashboardPath))
        {
            return CommandResult.Failure(CliExitCodes.DashboardFailure, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordBundleLayoutNotFound, "aspire otel record", "aspire setup --force"));
        }

        var recordingsDirectory = TelemetryRecordHelpers.GetRecordingsDirectory(ExecutionContext.AspireHomeDirectory.FullName);
        // The state files hold each recorder's control key.
        OwnerOnlyDirectory.Create(recordingsDirectory);
        var stateFilePath = Path.Combine(recordingsDirectory, TelemetryRecordHelpers.CreateStateFileName(_timeProvider));

        var environmentVariables = new Dictionary<string, string>
        {
            // Recorder output is captured in the CLI log when attached, so include debug details.
            ["Logging__LogLevel__Default"] = LogLevel.Debug.ToString(),
            [DashboardConfigNames.DashboardLaunchContextName.EnvVarName] = KnownDashboardLaunchContexts.Cli,
            // The frontend endpoint only serves the recording control endpoint. Keep it on loopback with a dynamic
            // port; the recorder reports the port it got in the state file.
            [KnownAspNetCoreConfigNames.Urls] = "http://127.0.0.1:0",
            [KnownConfigNames.DashboardOtlpGrpcEndpointUrl] = parseResult.GetValue(s_otlpGrpcUrlOption)!,
            [KnownConfigNames.DashboardOtlpHttpEndpointUrl] = parseResult.GetValue(s_otlpHttpUrlOption)!,
            [DashboardConfigNames.RecordingEnabledName.EnvVarName] = "true",
            [DashboardConfigNames.RecordingOutputPathName.EnvVarName] = outputPath,
            [DashboardConfigNames.RecordingMaxSizeBytesName.EnvVarName] = maxSizeBytes.ToString(CultureInfo.InvariantCulture),
            [DashboardConfigNames.RecordingWhenFullName.EnvVarName] = parseResult.GetValue(s_whenFullOption).ToString(),
            // Passed through the environment, not arguments, so the key doesn't appear in process listings.
            [DashboardConfigNames.RecordingControlApiKeyName.EnvVarName] = TokenGenerator.GenerateToken(),
            [DashboardConfigNames.RecordingStateFilePathName.EnvVarName] = stateFilePath
        };
        layoutLease!.AddEnvironment(environmentVariables);

        return detach
            ? await ExecuteDetachedAsync(dashboardPath, environmentVariables, stateFilePath, format, cancellationToken).ConfigureAwait(false)
            : await ExecuteAttachedAsync(dashboardPath, environmentVariables, stateFilePath, outputPath, recordedCommand, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CommandResult> ExecuteAttachedAsync(
        string dashboardPath,
        Dictionary<string, string> environmentVariables,
        string stateFilePath,
        string outputPath,
        RecordedCommand? recordedCommand,
        CancellationToken cancellationToken)
    {
        // Mark this CLI as the owner of the state file, so `aspire otel record stop` in another terminal doesn't delete it
        // before this CLI reads the recorder's final status.
        environmentVariables[DashboardConfigNames.RecordingLauncherProcessIdName.EnvVarName] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

        var outputCollector = new OutputCollector(_fileLoggerProvider, CliLogFormat.Categories.Dashboard);
        var options = new ChildProcessOptions
        {
            StandardOutputCallback = outputCollector.AppendOutput,
            StandardErrorCallback = outputCollector.AppendError,
            // On Windows, keep the recorder out of this console so Ctrl+C reaches only the CLI. The CLI then stops the
            // recorder through its control endpoint and waits for it to write the output.
            IsolateConsole = true,
            EnvironmentVariableFilter = TelemetryRecordHelpers.IsRemovedFromRecorderEnvironment
        };

        IChildProcess process;
        try
        {
            // The recorder is bound to this CLI: if the CLI is killed, the recorder is killed too rather than left
            // recording in the background. Use --detach for a recorder that outlives the CLI.
            process = await _layoutProcessRunner.StartAsync(dashboardPath, [], environmentVariables: environmentVariables, options: options, killOnParentExit: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start the recorder: {DashboardPath}", dashboardPath);
            return CommandResult.Failure(CliExitCodes.DashboardFailure, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecorderFailedToStart, ex.Message));
        }

        await using var _ = process;
        try
        {
            var state = await WaitForStartAsync(process, stateFilePath, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                return StartupFailed(process);
            }

            RenderSummary(state);
            InteractionService.DisplayEmptyLine();

            // Don't pass the command's token to WaitForExitAsync: cancelling that wait kills the process, and on Ctrl+C
            // the recorder must be allowed to finish writing its output.
            var exitTask = process.WaitForExitAsync(CancellationToken.None);
            int? commandExitCode = null;
            if (recordedCommand is null)
            {
                InteractionService.DisplayMessage(KnownEmojis.BarChart, TelemetryCommandStrings.RecordingInProgress);
                await Task.WhenAny(exitTask, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)).ConfigureAwait(false);
            }
            else
            {
                InteractionService.DisplayMessage(KnownEmojis.BarChart, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingCommand, recordedCommand.DisplayName));
                InteractionService.DisplayEmptyLine();
                try
                {
                    commandExitCode = await RunRecordedCommandAsync(recordedCommand, state, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    _logger.LogError(ex, "Failed to start the recorded command: {Command}", recordedCommand.DisplayName);
                    InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordCommandFailedToStart, recordedCommand.DisplayName, ex.Message));
                    commandExitCode = CliExitCodes.InvalidCommand;
                }

                InteractionService.DisplayEmptyLine();
            }

            if (!exitTask.IsCompleted)
            {
                // Ctrl+C or, with a command, the command exited. Ask the recorder to stop, then wait for it to write the
                // output. If the terminal also delivered Ctrl+C to the recorder, it's already stopping and the request
                // is redundant. The command's telemetry has already arrived: OTLP exporters wait for each export's
                // response, and SDKs flush pending telemetry when the app shuts down.
                using var httpClient = TelemetryRecordHelpers.CreateControlClient();
                var exited = await InteractionService.ShowStatusAsync(
                    TelemetryCommandStrings.RecordingWritingOutput,
                    async () =>
                    {
                        var (stopRequest, isStopping) = await TelemetryRecordHelpers.StopLaunchedRecorderAsync(
                            httpClient,
                            state,
                            TelemetryRecordHelpers.StopRequestTimeout,
                            token => _gracefulShutdownSignaler.RequestProcessTreeGracefulShutdownAsync(process.ProcessId, process.StartTime, includeStartTimeForDcp: false, token),
                            _logger).ConfigureAwait(false);
                        if (!isStopping && !exitTask.IsCompleted)
                        {
                            InteractionService.DisplayError(string.Format(
                                CultureInfo.CurrentCulture,
                                TelemetryCommandStrings.RecordStopRejected,
                                state.OutputPath,
                                stopRequest.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "-"));
                            return false;
                        }

                        return await TelemetryRecordHelpers.WaitForRecorderExitAsync(exitTask, stateFilePath, TelemetryRecordHelpers.FinalizeTimeout, _timeProvider).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                if (!exited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            var finalState = RecordingStateFile.TryRead(stateFilePath) is { Status: not RecordingConstants.StatusRecording } s ? s : null;
            var saved = TelemetryRecordHelpers.DisplayResult(InteractionService, finalState, outputPath, recordedCommand?.DisplayName, out var errorMessage);

            // With a command, its exit code is the result, so `aspire otel record -- dotnet test` fails a CI step
            // when the tests fail. A recording that couldn't be saved still fails a successful command.
            return (commandExitCode, saved) switch
            {
                (null or 0, true) => CommandResult.Success(),
                (null or 0, false) => CommandResult.Failure(CliExitCodes.DashboardFailure, errorMessage),
                ({ } code, _) => CommandResult.Failure(code, errorMessage)
            };
        }
        finally
        {
            TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
        }
    }

    private async Task<CommandResult> ExecuteDetachedAsync(string dashboardPath, Dictionary<string, string> environmentVariables, string stateFilePath, OutputFormat format, CancellationToken cancellationToken)
    {
        var options = new ChildProcessOptions
        {
            Detached = true,
            IsolateConsole = true,
            // A detached recorder must outlive this CLI, so this also drops any inherited parent identity that would make
            // the dashboard's parent-liveness watchdog stop it when that process exits.
            EnvironmentVariableFilter = TelemetryRecordHelpers.IsRemovedFromRecorderEnvironment
        };

        IChildProcess process;
        try
        {
            process = await _layoutProcessRunner.StartAsync(dashboardPath, [], environmentVariables: environmentVariables, options: options).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start the recorder: {DashboardPath}", dashboardPath);
            return CommandResult.Failure(CliExitCodes.DashboardFailure, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecorderFailedToStart, ex.Message));
        }

        // The process handle is intentionally not disposed on success: disposing it stops a process that is still
        // running, and the detached recorder must keep running after this command returns.
        RecordingState? state;
        try
        {
            state = await WaitForStartAsync(process, stateFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C before the recorder was ready. The user never saw it start, so nothing would stop it later: stop it
            // now instead of leaving a recorder running in the background with the OTLP ports bound.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.DisposeAsync().ConfigureAwait(false);
            TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            throw;
        }

        if (state is null)
        {
            var result = StartupFailed(process);
            await process.DisposeAsync().ConfigureAwait(false);
            TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            return result;
        }

        if (format == OutputFormat.Json)
        {
            var info = new RecordingDetachInfo(state.OutputPath, state.ProcessId, state.OtlpGrpcUrl, state.OtlpHttpUrl);
            InteractionService.DisplayRawText(JsonSerializer.Serialize(info, RecordingDetachJsonContext.Default.RecordingDetachInfo), ConsoleOutput.Standard);
        }
        else
        {
            RenderSummary(state);
            InteractionService.DisplayEmptyLine();
            InteractionService.DisplayMessage(KnownEmojis.Information, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordingDetached, "aspire otel record stop"));
        }

        return CommandResult.Success();
    }

    /// <summary>
    /// Runs the recorded command with its OpenTelemetry exporters pointed at the recorder.
    /// </summary>
    /// <remarks>
    /// The command inherits this console (its output isn't captured), so interactive tools and colored output work as
    /// they do without recording. It runs in the CLI's working directory with the CLI's environment.
    /// </remarks>
    /// <returns>The command's exit code.</returns>
    private async Task<int> RunRecordedCommandAsync(RecordedCommand command, RecordingState state, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            WorkingDirectory = ExecutionContext.WorkingDirectory.FullName
        };

        // On Windows, PATH lookup can resolve a command such as `npm` to a `npm.cmd` shim, which CreateProcess can't
        // start directly. The helper runs .cmd and .bat files through cmd.exe with their arguments safely quoted.
        ProcessStartInfoHelper.SetCommand(startInfo, command.ExecutablePath, command.Arguments, OperatingSystem.IsWindows());

        TelemetryRecordHelpers.ApplyOtlpEnvironment(startInfo.Environment, state);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"The process '{command.ExecutablePath}' didn't start.");
        var exitTask = process.WaitForExitAsync(CancellationToken.None);
        await Task.WhenAny(exitTask, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)).ConfigureAwait(false);

        if (!exitTask.IsCompleted)
        {
            // Ctrl+C. In a terminal the command received it too, so let it stop on its own and flush its telemetry. If
            // only this CLI was signaled, or the command ignores Ctrl+C, kill it so the recording can still be saved.
            var stopTimeout = Task.Delay(s_commandStopTimeout, _timeProvider, CancellationToken.None);
            if (await Task.WhenAny(exitTask, stopTimeout).ConfigureAwait(false) != exitTask)
            {
                process.Kill(entireProcessTree: true);
                await exitTask.ConfigureAwait(false);
            }
        }

        return process.ExitCode;
    }

    /// <summary>
    /// Waits for the recorder to publish its state file, which it does once its endpoints are listening.
    /// </summary>
    /// <returns>The state, or <see langword="null"/> when the recorder exited or didn't start in time.</returns>
    private async Task<RecordingState?> WaitForStartAsync(IChildProcess process, string stateFilePath, CancellationToken cancellationToken)
    {
        return await InteractionService.ShowStatusAsync(TelemetryCommandStrings.RecordingStarting, async () =>
        {
            var deadline = _timeProvider.GetUtcNow() + s_startupTimeout;
            while (_timeProvider.GetUtcNow() < deadline && !process.HasExited)
            {
                if (RecordingStateFile.TryRead(stateFilePath) is { Status: RecordingConstants.StatusRecording } state)
                {
                    return state;
                }

                await Task.Delay(s_startupPollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }).ConfigureAwait(false);
    }

    private static CommandResult StartupFailed(IChildProcess process)
    {
        var message = process.HasExited
            ? TelemetryRecordHelpers.GetRecorderExitCodeMessage(process.ExitCode)
            : TelemetryCommandStrings.RecordingStartTimedOut;
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        return CommandResult.Failure(CliExitCodes.DashboardFailure, message);
    }

    private void RenderSummary(RecordingState state)
    {
        InteractionService.DisplayEmptyLine();

        var rows = new List<(string Label, IRenderable Value)>
        {
            (TelemetryCommandStrings.RecordingOutputLabel, new Markup(MarkupHelpers.SafeFileLink(InteractionService, state.OutputPath))),
            (TelemetryCommandStrings.RecordingLimitLabel, new Text(string.Format(
                CultureInfo.CurrentCulture,
                state.WhenFull == nameof(RecordingWhenFullOption.Rolling) ? TelemetryCommandStrings.RecordingLimitRolling : TelemetryCommandStrings.RecordingLimitStop,
                TelemetryRecordHelpers.FormatSize(state.MaxSizeBytes))))
        };
        if (state.OtlpGrpcUrl is { } grpcUrl)
        {
            rows.Add((DashboardCommandStrings.OtlpGrpcLabel, new Text(grpcUrl)));
        }
        if (state.OtlpHttpUrl is { } httpUrl)
        {
            rows.Add((DashboardCommandStrings.OtlpHttpLabel, new Text(httpUrl)));
        }

        var grid = new Grid();
        grid.AddColumn();
        grid.AddColumn();
        grid.Columns[0].Width = rows.Max(row => row.Label.Length) + 1;
        foreach (var (label, value) in rows)
        {
            grid.AddRow(new Align(new Markup($"[bold green]{label.EscapeMarkup()}[/]:"), HorizontalAlignment.Right), value);
        }

        InteractionService.DisplayRenderable(new Padder(grid, new Padding(3, 0)));
    }
}

/// <summary>
/// A command run and recorded by <c>aspire otel record -- &lt;command&gt;</c>.
/// </summary>
/// <param name="ExecutablePath">The command's executable, resolved from PATH.</param>
/// <param name="Arguments">The command's arguments.</param>
/// <param name="DisplayName">
/// The program's file name (for example <c>dotnet</c>), the only part of the command shown in messages and logs. The
/// arguments are never shown: the shell has already expanded them, so <c>-- curl -H "Authorization: $TOKEN"</c> would
/// otherwise print the secret to the terminal, CI logs and the CLI log file. The path is left out too, as it adds
/// nothing a user doesn't already know and can contain user names.
/// </param>
internal sealed record RecordedCommand(string ExecutablePath, string[] Arguments, string DisplayName)
{
    /// <summary>
    /// Creates a recorded command from the tokens after <c>--</c>.
    /// </summary>
    /// <param name="executablePath">The resolved path of the program, <paramref name="command"/>[0].</param>
    /// <param name="command">The program as typed, followed by its arguments.</param>
    public static RecordedCommand Create(string executablePath, string[] command) =>
        new(executablePath, command[1..], Path.GetFileName(command[0]));
}

/// <summary>
/// The <c>--when-full</c> values of <c>aspire otel record</c>. The names match the dashboard's <c>RecordingWhenFull</c>.
/// </summary>
internal enum RecordingWhenFullOption
{
    Rolling,
    Stop
}

/// <summary>
/// The output of <c>aspire otel record --detach --format json</c>.
/// </summary>
internal sealed record RecordingDetachInfo(string OutputPath, int ProcessId, string? OtlpGrpcUrl, string? OtlpHttpUrl);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(RecordingDetachInfo))]
internal sealed partial class RecordingDetachJsonContext : JsonSerializerContext;
