// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Git;
using Aspire.Cli.Interaction;
using Aspire.Cli.Processes;
using Aspire.Cli.Profiling;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

/// <summary>
/// Encapsulates the logic for launching an AppHost in detached (background) mode.
/// Used by both RunCommand (--detach) and StartCommand (no resource).
/// When adding new launch options, add them here and wire them in both commands.
/// </summary>
internal sealed class AppHostLauncher(
    IProjectLocator projectLocator,
    IAppHostProjectFactory projectFactory,
    CliExecutionContext executionContext,
    IInteractionService interactionService,
    IAuxiliaryBackchannelMonitor backchannelMonitor,
    ICliHostEnvironment hostEnvironment,
    AspireCliTelemetry telemetry,
    ProfilingTelemetry profilingTelemetry,
    FileLoggerProvider fileLoggerProvider,
    IAppHostStopper processShutdownService,
    IChildProcessFactory childProcessFactory,
    ITemporaryStorage temporaryStorage,
    IConfiguration configuration,
    ILogger<AppHostLauncher> logger,
    TimeProvider timeProvider)
{
    private const string DefaultDiscoverySelectionOrigin = "default-discovery";
    private const string UserSelectionOrigin = "user-selection";
    private const int MaxDisplayedChildLogLines = 80;
    private const int MaxParentLogReplayLines = 200;
    private static readonly TimeSpan s_legacyDetachedStartupStabilityWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_legacyDetachedStartupProbeInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Shared option for the AppHost project file path.
    /// </summary>
    internal static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);

    /// <summary>
    /// Shared option for output format (JSON or table) in detached AppHost mode.
    /// </summary>
    internal static readonly Option<OutputFormat> s_formatOption = new("--format")
    {
        Description = SharedCommandStrings.FormatOptionDescription
    };

    /// <summary>
    /// Shared option for isolated AppHost mode.
    /// </summary>
    internal static readonly Option<bool> s_isolatedOption = new("--isolated")
    {
        Description = SharedCommandStrings.IsolatedOptionDescription
    };

    /// <summary>
    /// Shared option for selecting the AppHost launch profile.
    /// </summary>
    internal static readonly Option<string?> s_launchProfileOption = new("--launch-profile", "-lp")
    {
        Description = SharedCommandStrings.LaunchProfileOptionDescription
    };

    // Accepts several names per token so all of these select the same union:
    //   --slice catalog basket   --slice catalog --slice basket   --slice "catalog basket"
    // Because run and start forward unmatched tokens to the AppHost, use '--' before AppHost
    // arguments that follow --slice, for example: aspire run --slice catalog -- --my-arg
    internal static readonly Option<string[]> s_sliceOption = new("--slice")
    {
        Description = SharedCommandStrings.SliceOptionDescription,
        // A required value can consume the next option, e.g. --slice --launch-profile.
        // Validate that each occurrence has a value without consuming other options.
        Arity = ArgumentArity.ZeroOrMore,
        AllowMultipleArgumentsPerToken = true
    };

    private static readonly char[] s_sliceSeparators = [',', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// Adds the detached launch options to a command so they appear in --help.
    /// Called by both RunCommand and StartCommand to keep options in sync.
    /// </summary>
    internal static void AddLaunchOptions(Command command)
    {
        command.Options.Add(s_appHostOption);
        command.Options.Add(s_formatOption);
        command.Options.Add(s_isolatedOption);
        command.Options.Add(s_launchProfileOption);
        AddSliceOptions(command, s_sliceOption);
    }

    /// <summary>
    /// Adds a multi-name <c>--slice</c> option and its validation to a command.
    /// </summary>
    internal static void AddSliceOptions(Command command, Option<string[]> sliceOption)
    {
        command.Options.Add(sliceOption);
        command.Validators.Add(result =>
        {
            if (result.GetResult(sliceOption) is { Implicit: false } optionResult &&
                (optionResult.Tokens.Count == 0 ||
                    optionResult.Tokens.Any(token => token.Value.Contains(';') || SplitSliceNames(token.Value).Length == 0)))
            {
                result.AddError(GetInvalidSliceNameError(sliceOption));
            }
        });
    }

    internal static string GetInvalidSliceNameError(Option<string[]> sliceOption) =>
        string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.InvalidSliceName, sliceOption.Name);

    internal static bool HasMissingSliceValue(ParseResult parseResult, Option<string[]> sliceOption)
    {
        if (parseResult.GetResult(sliceOption) is not { Implicit: false, IdentifierTokenCount: > 1 } sliceResult)
        {
            return false;
        }

        // System.CommandLine aggregates the values across occurrences. In
        // "--slice catalog orders --slice", two values still leave the second option empty.
        var values = new HashSet<Token>(sliceResult.Tokens, ReferenceEqualityComparer.Instance);
        var tokens = parseResult.Tokens;
        for (var i = 0; i < tokens.Count && tokens[i].Type != TokenType.DoubleDash; i++)
        {
            if (tokens[i] is { Type: TokenType.Option } token && token.Value == sliceOption.Name &&
                (i + 1 == tokens.Count || !values.Contains(tokens[i + 1])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the selected slice names in the order given, split on whitespace and commas, without
    /// case-insensitive duplicates. Returns an empty list when <c>--slice</c> is not specified.
    /// </summary>
    internal static IReadOnlyList<string> GetSlices(ParseResult parseResult)
        => GetSlices(parseResult, s_sliceOption);

    /// <summary>
    /// Gets the selected slice names for <paramref name="sliceOption"/> in the order given, split on
    /// whitespace and commas, without case-insensitive duplicates.
    /// </summary>
    internal static IReadOnlyList<string> GetSlices(ParseResult parseResult, Option<string[]> sliceOption)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in parseResult.GetValue(sliceOption) ?? [])
        {
            foreach (var name in SplitSliceNames(value))
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    // Validation and selection must split the same way. Otherwise a value such as "\u00A0" passes
    // validation as one name and then trims to nothing, which reads as no --slice at all.
    private static string[] SplitSliceNames(string value) =>
        value.Split(s_sliceSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Gets the explicitly supplied isolated option value, or <see langword="null"/> when omitted.
    /// </summary>
    internal static bool? GetExplicitIsolated(ParseResult parseResult)
    {
        return parseResult.GetResult(s_isolatedOption) is { Implicit: false }
            ? parseResult.GetValue(s_isolatedOption)
            : null;
    }

    /// <summary>
    /// Gets the isolated option value to propagate to another CLI invocation.
    /// </summary>
    internal static bool? ResolveIsolatedOption(bool? explicitIsolated)
    {
        return explicitIsolated;
    }

    /// <summary>
    /// Resolves whether the AppHost should run isolated from the explicit CLI option or linked-worktree policy.
    /// </summary>
    internal static bool ResolveIsolated(
        ParseResult parseResult,
        FileInfo appHostFile,
        IFeatures features)
    {
        if (ResolveIsolatedOption(GetExplicitIsolated(parseResult)) is { } explicitIsolated)
        {
            return explicitIsolated;
        }

        var metadata = KnownFeatures.GetFeatureMetadata(KnownFeatures.GitWorktreeIsolationEnabled)
            ?? throw new InvalidOperationException($"Feature metadata for '{KnownFeatures.GitWorktreeIsolationEnabled}' was not found.");
        var automaticIsolationEnabled = features.IsFeatureEnabled(
            KnownFeatures.GitWorktreeIsolationEnabled,
            metadata.DefaultValue);
        var appHostDirectory = appHostFile.Directory
            ?? throw new InvalidOperationException($"AppHost path '{appHostFile.FullName}' does not have a parent directory.");

        return automaticIsolationEnabled &&
            GitWorktree.TryGetLinkedWorktreeRoot(appHostDirectory.FullName) is not null;
    }

    /// <summary>
    /// Launches an AppHost in detached mode, waits for the backchannel, and displays the result.
    /// </summary>
    /// <param name="passedAppHostProjectFile">The project file passed via --project, or null to auto-discover.</param>
    /// <param name="format">The output format (JSON or table).</param>
    /// <param name="isolated">The explicitly supplied isolated option value, or <see langword="null"/> when omitted.</param>
    /// <param name="launchProfile">The explicitly selected launch profile, or <see langword="null"/> when omitted.</param>
    /// <param name="isExtensionHost">Whether running inside VS Code extension.</param>
    /// <param name="waitForDebugger">Whether the AppHost is waiting for a debugger to attach.</param>
    /// <param name="timeoutSeconds">The maximum number of seconds to wait for AppHost startup.</param>
    /// <param name="globalArgs">Global CLI args to forward to child process.</param>
    /// <param name="additionalArgs">Additional unmatched args to forward.</param>
    /// <param name="stopAfterLaunchDelay">Optional delay after launch before stopping the AppHost.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="CommandResult"/> indicating success or failure.</returns>
    public async Task<CommandResult> LaunchDetachedAsync(
        FileInfo? passedAppHostProjectFile,
        OutputFormat? format,
        bool? isolated,
        string? launchProfile,
        bool isExtensionHost,
        bool waitForDebugger,
        int timeoutSeconds,
        IEnumerable<string> globalArgs,
        IEnumerable<string> additionalArgs,
        TimeSpan? stopAfterLaunchDelay,
        CancellationToken cancellationToken)
    {
        // In JSON mode or non-interactive mode, avoid interactive prompts.
        var multipleAppHostBehavior = format == OutputFormat.Json || !hostEnvironment.SupportsInteractiveInput
            ? MultipleAppHostProjectsFoundBehavior.Throw
            : MultipleAppHostProjectsFoundBehavior.Prompt;

        // Failure mode 1: Project not found
        AppHostProjectSearchResult searchResult;
        try
        {
            searchResult = await projectLocator.UseOrFindAppHostProjectFileAsync(
                passedAppHostProjectFile,
                multipleAppHostBehavior,
                createSettingsFile: false,
                cancellationToken);
        }
        catch (ProjectLocatorException ex)
        {
            return BaseCommand.HandleProjectLocatorException(ex, telemetry, logger);
        }

        var effectiveAppHostFile = searchResult.SelectedProjectFile;

        if (effectiveAppHostFile is null)
        {
            return CommandResult.Failure(CliExitCodes.FailedToFindProject);
        }

        if (!string.IsNullOrEmpty(launchProfile))
        {
            var project = projectFactory.TryGetProject(effectiveAppHostFile);
            if (project is null)
            {
                return CommandResult.Failure(CliExitCodes.FailedToFindProject, "Unrecognized app host type.");
            }

            if (GetLaunchProfileValidationError(project, launchProfile) is { } launchProfileError)
            {
                return CommandResult.Failure(CliExitCodes.InvalidCommand, launchProfileError);
            }
        }

        // The detached child receives the selected file rather than the directory that caused the
        // prompt, so carry the prompt provenance explicitly to persist the user's choice.
        var appHostSelectionOrigin = searchResult.WasExplicitDirectorySelectionPrompted
            ? UserSelectionOrigin
            : configuration[KnownConfigNames.CliAppHostSelectionOrigin];
        if (string.IsNullOrEmpty(appHostSelectionOrigin) && passedAppHostProjectFile is null)
        {
            appHostSelectionOrigin = DefaultDiscoverySelectionOrigin;
        }

        logger.LogDebug("Starting AppHost in background: {AppHostPath}", effectiveAppHostFile.FullName);

        var isolatedOption = ResolveIsolatedOption(isolated);

        // Check for running instance and stop it if found (same behavior as regular run)
        await StopExistingInstancesAsync(effectiveAppHostFile, cancellationToken);

        // Build child process arguments
        var childLogFile = AutomaticLogFiles.GenerateDetachedChildLogFilePath(executionContext.LogsDirectory.FullName, timeProvider);
        executionContext.AppHostCliLogFilePath = childLogFile;
        var (executablePath, childArgs) = BuildChildProcessArgs(effectiveAppHostFile, childLogFile, isolatedOption, globalArgs, additionalArgs);

        // If --wait-for-debugger is active, show a message so the user knows the AppHost
        // is paused. In detached mode we don't have the AppHost PID (stdout is suppressed),
        // so we show a generic message without a PID.
        if (waitForDebugger)
        {
            interactionService.DisplayMessage(
                KnownEmojis.Bug,
                InteractionServiceStrings.WaitingForDebuggerToAttachToAppHost);
        }

        // Start the child process and wait for the backchannel
        LaunchResult launchResult;
        try
        {
            launchResult = await interactionService.ShowDynamicStatusAsync(
                RunCommandStrings.StartingAppHostInBackground,
                async (updateStatus, _) =>
                {
                    // Mirror the child's own statuses (restore, build, launch) so a long startup shows
                    // what it is waiting on rather than only "starting in background".
                    await using var statusForwarder = new DetachedStartupStatusForwarder(temporaryStorage, text => updateStatus(text), logger);
                    statusForwarder.Start(timeProvider);
                    return await LaunchAndWaitForBackchannelAsync(executablePath, childArgs, effectiveAppHostFile.FullName, appHostSelectionOrigin, statusForwarder.StatusFilePath, TimeSpan.FromSeconds(timeoutSeconds), statusForwarder.SetStatus, cancellationToken).ConfigureAwait(false);
                },
                showElapsedTime: true);
        }
        catch (OperationCanceledException)
        {
            return CommandResult.Cancelled(CliExitCodes.Success);
        }

        // Handle failure cases
        if (launchResult.Backchannel is null || launchResult.ChildProcess is null)
        {
            return HandleLaunchFailure(launchResult, childLogFile, timeoutSeconds);
        }

        // Display results
        DisplayLaunchResult(launchResult, effectiveAppHostFile, childLogFile, format, isExtensionHost);

        if (stopAfterLaunchDelay is not null)
        {
            await StopLaunchedAppHostAsync(launchResult, stopAfterLaunchDelay.Value, cancellationToken).ConfigureAwait(false);
        }

        return CommandResult.Success();
    }

    internal static string? GetLaunchProfileValidationError(IAppHostProject project, string? launchProfile)
    {
        if (string.IsNullOrEmpty(launchProfile))
        {
            return null;
        }

        if (!project.SupportsLaunchProfiles)
        {
            return string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileNotSupported, project.DisplayName);
        }

        // Missing or malformed launch settings must reach `dotnet run`, which owns the authoritative
        // discovery and diagnostic behavior for explicit profiles.
        return null;
    }

    private async Task StopLaunchedAppHostAsync(LaunchResult result, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        if (result.Backchannel is not null)
        {
            // Reuse the shared "RPC stop + wait for termination" flow so capture mode follows the
            // same teardown path as socket-discovered running-instance stops.
            var manager = new RunningInstanceManager(logger, interactionService, timeProvider, profilingTelemetry);
            await manager.StopAndMonitorAsync(result.Backchannel, cancellationToken).ConfigureAwait(false);
        }

        if (result.ChildProcess is { HasExited: false } childProcess)
        {
            // Safety net for the hidden capture path: if the RPC stop did not bring the spawned
            // child CLI down within the grace period, terminate the process tree so we never
            // leave an orphaned AppHost behind.
            try
            {
                await childProcess.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                childProcess.Kill(entireProcessTree: true);
            }
            catch (OperationCanceledException) when (!childProcess.HasExited)
            {
                childProcess.Kill(entireProcessTree: true);
                throw;
            }
        }
    }

    private async Task StopExistingInstancesAsync(FileInfo effectiveAppHostFile, CancellationToken cancellationToken)
    {
        var existingSockets = AppHostSocketManager.FindSockets(
            effectiveAppHostFile.FullName,
            executionContext.HomeDirectory.FullName,
            Environment.ProcessId,
            logger);

        if (existingSockets.Count > 0)
        {
            logger.LogDebug("Found {Count} running instance(s) for this AppHost, stopping them first.", existingSockets.Count);
            var manager = new RunningInstanceManager(logger, interactionService, timeProvider, profilingTelemetry);
            var stopTasks = existingSockets.Select(socket =>
                manager.StopRunningInstanceAsync(socket, cancellationToken));
            await Task.WhenAll(stopTasks).ConfigureAwait(false);
        }
    }

    private (string ExecutablePath, List<string> ChildArgs) BuildChildProcessArgs(
        FileInfo effectiveAppHostFile,
        string childLogFile,
        bool? isolated,
        IEnumerable<string> globalArgs,
        IEnumerable<string> additionalArgs)
    {
        var args = new List<string>
        {
            "run",
            "--non-interactive",
            s_appHostOption.Name,
            effectiveAppHostFile.FullName,
            "--log-file",
            childLogFile
        };

        args.AddRange(globalArgs);

        if (isolated is not null)
        {
            args.Add(s_isolatedOption.Name);
            if (!isolated.Value)
            {
                args.Add("false");
            }
        }

        foreach (var token in additionalArgs)
        {
            args.Add(token);
        }

        var dotnetPath = Environment.ProcessPath ?? "dotnet";
        var isDotnetHost = dotnetPath.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) ||
                           dotnetPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase);

        var entryAssemblyPath = Environment.GetCommandLineArgs().FirstOrDefault();

        var childArgs = new List<string>();
        if (isDotnetHost && !string.IsNullOrEmpty(entryAssemblyPath) && entryAssemblyPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            childArgs.Add(entryAssemblyPath);
        }

        childArgs.AddRange(args);

        // childArgs ends with the caller's "-- <appHostArgs>" tail, which is user-supplied AppHost
        // input rather than CLI options, so it must not be written to the log verbatim.
        logger.LogDebug("Spawning child CLI: {Executable} (isDotnetHost={IsDotnetHost}) with args: {Args}",
            dotnetPath, isDotnetHost, AppHostArgumentRedactor.RedactToString(childArgs));
        logger.LogDebug("Working directory: {WorkingDirectory}", executionContext.WorkingDirectory.FullName);

        return (dotnetPath, childArgs);
    }

    /// <summary>
    /// Prefix for environment variables that configure extension-host mode.
    /// Any environment variable starting with this prefix is removed from
    /// detached child processes to prevent them from entering extension mode.
    /// Keep the DEBUG_SESSION_* and DCP session variables intact because the launched AppHost
    /// still relies on them for IDE execution and dashboard integration.
    /// </summary>
    internal const string ExtensionEnvironmentVariablePrefix = "ASPIRE_EXTENSION_";

    /// <summary>
    /// Returns <see langword="true"/> if the specified environment variable name
    /// should be removed from detached child CLI processes.
    /// </summary>
    internal static bool IsExtensionEnvironmentVariable(string name) =>
        name.StartsWith(ExtensionEnvironmentVariablePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the environment for the detached child CLI.
    /// </summary>
    /// <param name="activity">The spawn activity whose profiling context the child should join.</param>
    /// <param name="appHostSelectionOrigin">
    /// How this invocation's AppHost target was selected (<see cref="KnownConfigNames.CliAppHostSelectionOrigin"/>),
    /// or <see langword="null"/> when nothing selected it explicitly. The detached child continues
    /// the same invocation, so it must make the same workspace-default persistence decision.
    /// </param>
    internal static Dictionary<string, string> CreateDetachedChildEnvironment(Activity? activity, string? appHostSelectionOrigin)
    {
        var environment = new Dictionary<string, string>
        {
            [KnownConfigNames.CliRunDetached] = "true"
        };

        // Record the foreground launcher's identity (PID + start time) so the detached child can watch
        // it during startup and tear the AppHost tree down if the launcher is killed before the app
        // reaches readiness. Without this, killing `aspire start`/`aspire run --detach` mid-start (for
        // example a test runner timing it out) leaks the AppHost + dashboard as orphaned processes.
        OrphanDetectionEnvironment.ApplyCurrentProcess(environment, KnownConfigNames.CliLauncherProcessId, KnownConfigNames.CliLauncherProcessStarted);

        if (!string.IsNullOrEmpty(appHostSelectionOrigin))
        {
            environment[KnownConfigNames.CliAppHostSelectionOrigin] = appHostSelectionOrigin;
        }

        ProfilingTelemetry.AddActivityContextToEnvironment(activity, environment);
        ProfileCaptureEnvironment.AddCurrentToEnvironment(environment);
        return environment;
    }

    private record LaunchResult(IChildProcess? ChildProcess, IAppHostAuxiliaryBackchannel? Backchannel, DashboardUrlsState? DashboardUrls, bool ChildExitedEarly, int ChildExitCode, DateTimeOffset? ChildStartedAt = null);

    private async Task<LaunchResult> LaunchAndWaitForBackchannelAsync(
        string executablePath,
        List<string> childArgs,
        string appHostPath,
        string? appHostSelectionOrigin,
        string? startupStatusFile,
        TimeSpan timeout,
        Action<string> updateStatus,
        CancellationToken cancellationToken)
    {
        IChildProcess? childProcess = null;

        using (var spawnActivity = profilingTelemetry.StartDetachedSpawnChild(executablePath, childArgs, "run"))
        {
            try
            {
                var childEnvironment = CreateDetachedChildEnvironment(Activity.Current, appHostSelectionOrigin);
                childEnvironment[KnownConfigNames.CliStartupStatusFile] = startupStatusFile ?? string.Empty;
                childProcess = childProcessFactory.Create(
                    new ProcessStartInfo(executablePath, childArgs) { WorkingDirectory = executionContext.WorkingDirectory.FullName },
                    new ChildProcessOptions
                    {
                        Detached = true,
                        IsolateConsole = true,
                        EnvironmentVariableFilter = IsExtensionEnvironmentVariable,
                        EnvironmentVariables = childEnvironment
                    });

                await childProcess.StartAsync(cancellationToken).ConfigureAwait(false);
                spawnActivity.SetProcessId(childProcess.ProcessId);
            }
            catch (OperationCanceledException)
            {
                await DisposeAfterFailedStartAsync(childProcess).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await DisposeAfterFailedStartAsync(childProcess).ConfigureAwait(false);
                spawnActivity.SetError(ex.Message);
                logger.LogError(ex, "Failed to start child CLI process");
                return new LaunchResult(null, null, null, false, 0);
            }
        }

        if (childProcess is null)
        {
            throw new InvalidOperationException("Failed to create child CLI process execution.");
        }

        var childStartedAt = childProcess.StartTime;

        // Captured in the stable PID-identity clock domain so it can be compared against the
        // CliStableStartedAt an AppHost reports. Not interchangeable with childStartedAt above,
        // which comes from Process.StartTime and drifts across processes on Linux.
        var childStableStartedAt = ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(childProcess.ProcessId);
        logger.LogDebug("Child CLI process started with PID: {PID}", childProcess.ProcessId);

        // The detached child publishes its backchannel only after restore/build succeeds. Start this
        // fallback readiness budget after the connection appears so the launcher cannot time out first
        // while the child is still building.
        DateTimeOffset? readinessStartTime = null;
        var canonicalAppHostPath = PathNormalizer.ResolveToFilesystemPath(appHostPath);
        using var waitForBackchannelActivity = profilingTelemetry.StartDetachedWaitForBackchannel(childProcess.ProcessId);
        var scanCount = 0;
        IAppHostAuxiliaryBackchannel? connection = null;
        DashboardUrlsState? dashboardUrls = null;
        string? launchFailureMessage = null;
        var childExitTask = childProcess.WaitForExitAsync(CancellationToken.None);
        ObserveFaults(childExitTask);

        try
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (childProcess.HasExited)
                {
                    return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                }

                await backchannelMonitor.ScanAsync(cancellationToken).ConfigureAwait(false);
                scanCount++;

                connection ??= backchannelMonitor.Connections.FirstOrDefault(
                    candidate => IsLaunchedByChildCli(candidate, childProcess.ProcessId, childStableStartedAt));
                connection ??= backchannelMonitor.Connections.FirstOrDefault(
                    candidate => IsUnattributedAppHostAtPath(candidate, canonicalAppHostPath, childProcess.ProcessId, childStableStartedAt));
                if (connection is not null)
                {
                    readinessStartTime ??= timeProvider.GetUtcNow();
                    waitForBackchannelActivity.SetBackchannelScanCount(scanCount);
                    waitForBackchannelActivity.AddStartAppHostBackchannelConnectedEvent();
                    if (dashboardUrls is null)
                    {
                        using var getDashboardUrlsActivity = profilingTelemetry.StartDetachedGetDashboardUrls();
                        try
                        {
                            dashboardUrls = await connection.GetDashboardUrlsAsync(cancellationToken).ConfigureAwait(false);
                            getDashboardUrlsActivity.SetAppHostDashboardUrls(dashboardUrls);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            getDashboardUrlsActivity.SetError(ex.Message);
                            logger.LogDebug(ex, "Failed to retrieve dashboard URLs from backchannel connection. Continuing without dashboard URLs.");
                        }
                    }

                    var remainingTimeout = timeout - (timeProvider.GetUtcNow() - readinessStartTime.Value);
                    if (remainingTimeout <= TimeSpan.Zero)
                    {
                        break;
                    }
                    using var readinessCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var readinessTask = WaitForAppHostReadyAsync(connection, readinessCts.Token);
                    var timeoutTask = Task.Delay(remainingTimeout, timeProvider, cancellationToken);

                    var completedTask = await Task.WhenAny(readinessTask, childExitTask, timeoutTask).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (completedTask == readinessTask)
                    {
                        bool? appHostReady;
                        try
                        {
                            appHostReady = await readinessTask.ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            launchFailureMessage = "Failed while waiting for AppHost startup readiness.";
                            logger.LogDebug(ex, "Failed while waiting for AppHost startup readiness from auxiliary backchannel.");
                            if (childProcess.HasExited)
                            {
                                return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                            }

                            updateStatus(RunCommandStrings.AppHostConnectionLostWaitingForExit);
                            await childExitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                            return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                        }

                        if (appHostReady is null)
                        {
                            logger.LogDebug(
                                "AppHost does not support startup readiness RPC. Probing legacy startup state for {StabilityWindow} before detaching.",
                                s_legacyDetachedStartupStabilityWindow);

                            if (!await WaitForLegacyDetachedStartupStabilityAsync(connection, childExitTask, remainingTimeout, timeProvider, cancellationToken).ConfigureAwait(false))
                            {
                                await childExitTask.ConfigureAwait(false);
                                return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                            }

                            return new LaunchResult(childProcess, connection, dashboardUrls, false, 0, childStartedAt);
                        }

                        if (appHostReady == true)
                        {
                            return new LaunchResult(childProcess, connection, dashboardUrls, false, 0, childStartedAt);
                        }
                    }
                    else
                    {
                        readinessCts.Cancel();
                        ObserveFaults(readinessTask);

                        if (completedTask == childExitTask)
                        {
                            await childExitTask.ConfigureAwait(false);
                            return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                        }

                        break;
                    }
                }

                var waitTask = Task.Delay(TimeSpan.FromMilliseconds(500), timeProvider, cancellationToken);
                var completedWaitTask = await Task.WhenAny(childExitTask, waitTask).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (completedWaitTask == childExitTask)
                {
                    await childExitTask.ConfigureAwait(false);
                    return CreateChildExitedLaunchResult(childProcess, waitForBackchannelActivity, childStartedAt);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await RequestGracefulShutdownThenForceKillAsync(childProcess, childStartedAt).ConfigureAwait(false);
            throw;
        }

        waitForBackchannelActivity.SetBackchannelScanCount(scanCount);
        waitForBackchannelActivity.SetError(launchFailureMessage ?? "Timed out waiting for AppHost startup readiness.");
        await RequestGracefulShutdownThenForceKillAsync(childProcess, childStartedAt).ConfigureAwait(false);
        return new LaunchResult(childProcess, null, dashboardUrls, false, 0, childStartedAt);
    }

    private async ValueTask DisposeAfterFailedStartAsync(IChildProcess? childProcess)
    {
        if (childProcess is null)
        {
            return;
        }

        try
        {
            await childProcess.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to dispose child CLI process execution after start failure.");
        }
    }

    private Task RequestGracefulShutdownThenForceKillAsync(IChildProcess childProcess, DateTimeOffset? childStartedAt)
    {
        return processShutdownService.StopProcessTreeAsync(
            childProcess.ProcessId,
            childStartedAt,
            includeStartTimeForDcp: true,
            CancellationToken.None);
    }

    /// <summary>
    /// Determines whether <paramref name="candidate"/> is the AppHost launched by the child CLI we just started.
    /// </summary>
    /// <remarks>
    /// A PID on its own is not an identity. An AppHost outlives the CLI that launched it and keeps
    /// reporting that CLI's PID, so once the OS recycles the PID onto our child, a stale orphan would
    /// match and we would adopt an unrelated AppHost. <c>CliStableStartedAt</c> is stamped from the
    /// same stable clock domain as <see cref="ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(int)"/>,
    /// so the two are directly comparable and a recycled PID is rejected. AppHosts launched by older
    /// CLIs do not report it; those keep the PID-only match rather than becoming undiscoverable.
    /// </remarks>
    internal static bool IsLaunchedByChildCli(IAppHostAuxiliaryBackchannel candidate, int childProcessId, long? childStableStartedAt)
    {
        if (candidate.AppHostInfo is not { CliProcessId: int cliProcessId } appHostInfo || cliProcessId != childProcessId)
        {
            return false;
        }

        if (appHostInfo.CliStableStartedAt is not { } cliStableStartedAt || childStableStartedAt is not { } childStableStarted)
        {
            return true;
        }

        return ProcessStartTimeHelper.AreCloseMilliseconds(cliStableStartedAt.ToUnixTimeMilliseconds(), childStableStarted);
    }

    /// <summary>
    /// Determines whether <paramref name="candidate"/> is an AppHost at the path we are launching that
    /// cannot be attributed to a different CLI, used as a fallback when the child CLI's PID does not
    /// identify any connection.
    /// </summary>
    /// <remarks>
    /// The path alone is not sufficient. A previously launched AppHost at the same path may still be
    /// running: <see cref="StopExistingInstancesAsync"/> only finds sockets keyed on a spelling derived
    /// from the caller's path, whereas this match canonicalizes the AppHost's self-reported path, so it
    /// can see instances that were never stopped. It would also usually win the race, because a stale
    /// AppHost is already listening while the one we just spawned is still starting. Adopting it would
    /// report the wrong dashboard and leave the newly spawned AppHost running unattended.
    ///
    /// Two facts narrow the candidates without resorting to a heuristic. An AppHost that names a
    /// different launching CLI was definitively not launched by our child, and an AppHost our child
    /// launched cannot have started before our child. AppHosts reporting neither field are old enough
    /// that the path match is all we have; they keep it rather than becoming unlaunchable.
    /// </remarks>
    internal static bool IsUnattributedAppHostAtPath(
        IAppHostAuxiliaryBackchannel candidate,
        string canonicalAppHostPath,
        int childProcessId,
        long? childStableStartedAt)
    {
        if (candidate.AppHostInfo is not { } appHostInfo)
        {
            return false;
        }

        if (appHostInfo.CliProcessId is { } cliProcessId && cliProcessId != childProcessId)
        {
            return false;
        }

        // StableStartedAt and childStableStartedAt are both in the stable PID-identity clock domain,
        // so this ordering comparison is exact rather than a cross-domain guess. The tolerance only
        // absorbs the tick rounding described on StableStartTimeMatchTolerance.
        if (appHostInfo.StableStartedAt is { } stableStartedAt &&
            childStableStartedAt is { } childStableStarted &&
            stableStartedAt.ToUnixTimeMilliseconds() <
                childStableStarted - (long)ProcessStartTimeHelper.StableStartTimeMatchTolerance.TotalMilliseconds)
        {
            return false;
        }

        return StringComparers.FileSystemPath.Equals(
            PathNormalizer.ResolveToFilesystemPath(appHostInfo.AppHostPath),
            canonicalAppHostPath);
    }

    private LaunchResult CreateChildExitedLaunchResult(IChildProcess childProcess, ProfilingTelemetry.ActivityScope waitForBackchannelActivity, DateTimeOffset? childStartedAt)
    {
        var exitCode = childProcess.ExitCode;
        waitForBackchannelActivity.SetProcessExitCode(exitCode);

        if (IsSuccessfulDetachedEarlyExit(exitCode))
        {
            logger.LogInformation("Child CLI process exited successfully before AppHost readiness was observed.");
        }
        else
        {
            waitForBackchannelActivity.SetError($"Child CLI exited with code {exitCode}.");
            logger.LogWarning("Child CLI process exited with code {ExitCode}", exitCode);
        }

        return new LaunchResult(childProcess, null, null, true, exitCode, ChildStartedAt: childStartedAt);
    }

    internal static async Task<bool?> WaitForAppHostReadyAsync(IAppHostAuxiliaryBackchannel connection, CancellationToken cancellationToken)
    {
        var startupState = await connection.WaitForAppHostReadyAsync(cancellationToken).ConfigureAwait(false);
        return startupState?.IsReady;
    }

    internal static async Task<bool> WaitForLegacyDetachedStartupStabilityAsync(
        IAppHostAuxiliaryBackchannel connection,
        Task childExitTask,
        TimeSpan remainingTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var stabilityWindow = remainingTimeout < s_legacyDetachedStartupStabilityWindow
            ? remainingTimeout
            : s_legacyDetachedStartupStabilityWindow;

        if (connection.SupportsV2)
        {
            return await WaitForLegacyDetachedStartupResourceSnapshotProbeAsync(
                connection,
                childExitTask,
                stabilityWindow,
                timeProvider,
                cancellationToken).ConfigureAwait(false);
        }

        var completedTask = await Task.WhenAny(
            childExitTask,
            Task.Delay(stabilityWindow, timeProvider, cancellationToken)).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return completedTask != childExitTask;
    }

    private static async Task<bool> WaitForLegacyDetachedStartupResourceSnapshotProbeAsync(
        IAppHostAuxiliaryBackchannel connection,
        Task childExitTask,
        TimeSpan stabilityWindow,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // Older AppHosts do not expose the explicit readiness RPC. Resource snapshots are the
        // best available V2 probe because this call depends on the AppHost model/notification
        // services being available, unlike dashboard URL or process-info calls that can succeed
        // as soon as the auxiliary server socket is listening.
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeoutTask = Task.Delay(stabilityWindow, timeProvider, cancellationToken);

        while (true)
        {
            Task<List<ResourceSnapshot>> probeTask;
            try
            {
                probeTask = connection.GetResourceSnapshotsAsync(includeHidden: false, probeCts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                probeTask = Task.FromException<List<ResourceSnapshot>>(ex);
            }

            var completedTask = await Task.WhenAny(probeTask, childExitTask, timeoutTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (completedTask == childExitTask)
            {
                probeCts.Cancel();
                ObserveFaults(probeTask);
                return false;
            }

            if (completedTask == timeoutTask)
            {
                probeCts.Cancel();
                ObserveFaults(probeTask);
                return true;
            }

            try
            {
                await probeTask.ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                var delayTask = Task.Delay(s_legacyDetachedStartupProbeInterval, timeProvider, cancellationToken);
                completedTask = await Task.WhenAny(delayTask, childExitTask, timeoutTask).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (completedTask == childExitTask)
                {
                    return false;
                }

                if (completedTask == timeoutTask)
                {
                    return true;
                }
            }
        }
    }

    private static void ObserveFaults(Task task)
    {
        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private CommandResult HandleLaunchFailure(LaunchResult result, string childLogFile, int timeoutSeconds)
    {
        if (result.ChildProcess is null)
        {
            interactionService.DisplayError(RunCommandStrings.FailedToStartAppHost);
            return CommandResult.Failure(CliExitCodes.FailedToDotnetRunAppHost);
        }

        if (result.ChildExitedEarly && IsSuccessfulDetachedEarlyExit(result.ChildExitCode))
        {
            return CommandResult.Success();
        }

        string? failureMessage;
        if (result.ChildExitedEarly)
        {
            failureMessage = GetDetachedFailureMessage(result.ChildExitCode);
        }
        else
        {
            failureMessage = string.Format(CultureInfo.CurrentCulture, RunCommandStrings.TimeoutWaitingForAppHost, timeoutSeconds, CliConfigNames.AppHostStartupTimeout);
        }

        interactionService.DisplayError(RunCommandStrings.FailedToStartAppHost);
        DisplayChildLogTail(childLogFile, result.ChildProcess.ProcessId);
        if (failureMessage is not null && !string.Equals(failureMessage, RunCommandStrings.FailedToStartAppHost, StringComparison.Ordinal))
        {
            interactionService.DisplayError(failureMessage);
        }

        return CommandResult.Failure(CliExitCodes.FailedToDotnetRunAppHost);
    }

    private void DisplayChildLogTail(string childLogFile, int childProcessId)
    {
        IReadOnlyList<CliLogFormat.FileLogEntry> replayEntries;
        IReadOnlyList<string> displayLines;
        try
        {
            replayEntries = ReadChildLogReplayTail(childLogFile, MaxParentLogReplayLines);
            displayLines = ReadChildLogTail(childLogFile, MaxDisplayedChildLogLines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to read child CLI log file {ChildLogFile}", childLogFile);
            return;
        }

        if (replayEntries.Count == 0 && displayLines.Count == 0)
        {
            return;
        }

        if (displayLines.Count > 0)
        {
            interactionService.DisplayMessage(KnownEmojis.Information, $"{RunCommandStrings.RecentAppHostStartupOutput}:");
            interactionService.DisplayLines(displayLines.Select(line => (OutputLineStream.StdOut, line)));
        }

        if (replayEntries.Count > 0)
        {
            ReplayChildLogTailToParentLog(childLogFile, childProcessId, replayEntries);
        }
    }

    private void ReplayChildLogTailToParentLog(string childLogFile, int childProcessId, IReadOnlyList<CliLogFormat.FileLogEntry> entries)
    {
        fileLoggerProvider.WriteLog(
            timeProvider.GetUtcNow(),
            LogLevel.Information,
            nameof(AppHostLauncher),
            $"Begin detached AppHost startup log excerpt from child process {childProcessId}.");

        foreach (var entry in entries)
        {
            if (CliLogFormat.TryGetLogLevelFromFileToken(entry.Level, out var logLevel))
            {
                fileLoggerProvider.WriteLog(timeProvider.GetUtcNow(), logLevel, CliLogFormat.GetDetachedAppHostCategory(entry.Category), entry.Message);
            }
        }

        fileLoggerProvider.WriteLog(
            timeProvider.GetUtcNow(),
            LogLevel.Information,
            nameof(AppHostLauncher),
            $"End detached AppHost startup log excerpt. Child log: {childLogFile}");
    }

    private void DisplayLaunchResult(
        LaunchResult result,
        FileInfo effectiveAppHostFile,
        string childLogFile,
        OutputFormat? format,
        bool isExtensionHost)
    {
        var appHostInfo = result.Backchannel!.AppHostInfo;
        var dashboardUrls = result.DashboardUrls;
        var pid = appHostInfo?.ProcessId ?? result.ChildProcess!.ProcessId;

        if (format == OutputFormat.Json)
        {
            var jsonResult = new DetachOutputInfo(
                effectiveAppHostFile.FullName,
                pid,
                result.ChildProcess!.ProcessId,
                dashboardUrls?.BaseUrlWithLoginToken,
                childLogFile);
            var json = JsonSerializer.Serialize(jsonResult, RunCommandJsonContext.RelaxedEscaping.DetachOutputInfo);
            interactionService.DisplayRawText(json, ConsoleOutput.Standard);
        }
        else
        {
            var appHostRelativePath = Path.GetRelativePath(executionContext.WorkingDirectory.FullName, effectiveAppHostFile.FullName);
            RunCommand.RenderAppHostSummary(
                interactionService,
                appHostRelativePath,
                dashboardUrls?.BaseUrlWithLoginToken,
                codespacesUrl: null,
                childLogFile,
                isExtensionHost,
                pid);
            interactionService.DisplayEmptyLine();

            interactionService.DisplaySuccess(RunCommandStrings.AppHostStartedSuccessfully);
        }
    }

    /// <summary>
    /// Creates a user-facing error message for detached child process failures.
    /// </summary>
    internal static string GetDetachedFailureMessage(int childExitCode)
    {
        return childExitCode switch
        {
            CliExitCodes.FailedToBuildArtifacts => RunCommandStrings.AppHostFailedToBuild,
            _ => string.Format(CultureInfo.CurrentCulture, RunCommandStrings.AppHostExitedWithCode, childExitCode)
        };
    }

    internal static bool IsSuccessfulDetachedEarlyExit(int childExitCode)
        => childExitCode == CliExitCodes.Success;

    internal static IReadOnlyList<string> ReadChildLogTail(string childLogFile, int maxLines = 80)
    {
        if (maxLines <= 0 || !File.Exists(childLogFile))
        {
            return [];
        }

        var lines = new Queue<string>(maxLines);
        var guestCommandLines = new Queue<string>(maxLines);
        IReadOnlyList<string>? failedGuestCommandLines = null;
        var trackingGuestCommand = false;
        using var reader = File.OpenText(childLogFile);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!CliLogFormat.TryParseFileLogLine(line, out var entry))
            {
                continue;
            }

            if (IsGuestCommandStart(entry))
            {
                trackingGuestCommand = true;
                guestCommandLines.Clear();
                continue;
            }

            if (trackingGuestCommand && TryFormatGuestCommandOutputForDisplay(entry, out var guestCommandLine))
            {
                EnqueueBounded(guestCommandLines, guestCommandLine, maxLines);
                continue;
            }

            if (IsGuestAppHostExit(entry))
            {
                if (trackingGuestCommand && guestCommandLines.Count > 0)
                {
                    failedGuestCommandLines = guestCommandLines.ToArray();
                }

                trackingGuestCommand = false;
                guestCommandLines.Clear();
                continue;
            }

            if (!TryFormatChildLogEntryForDisplay(entry, out var displayLine))
            {
                continue;
            }

            EnqueueBounded(lines, displayLine, maxLines);
        }

        if (failedGuestCommandLines is not null)
        {
            return failedGuestCommandLines;
        }

        if (trackingGuestCommand && guestCommandLines.Count > 0)
        {
            return guestCommandLines.ToArray();
        }

        return lines.ToArray();
    }

    internal static IReadOnlyList<CliLogFormat.FileLogEntry> ReadChildLogReplayTail(string childLogFile, int maxLines = 200)
    {
        if (maxLines <= 0 || !File.Exists(childLogFile))
        {
            return [];
        }

        var entries = new Queue<CliLogFormat.FileLogEntry>(maxLines);
        using var reader = File.OpenText(childLogFile);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!TryParseChildLogLineForReplay(line, out var entry))
            {
                continue;
            }

            if (entries.Count == maxLines)
            {
                entries.Dequeue();
            }

            entries.Enqueue(entry);
        }

        return entries.ToArray();
    }

    private static bool TryParseChildLogLineForReplay(string line, out CliLogFormat.FileLogEntry entry)
    {
        if (!CliLogFormat.TryParseFileLogLine(line, out entry))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.Message))
        {
            return false;
        }

        if (entry.Category is CliLogFormat.Categories.Stdout or CliLogFormat.Categories.Stderr)
        {
            return false;
        }

        if (entry.Category is CliLogFormat.Categories.Build or CliLogFormat.Categories.AppHost || entry.Category.StartsWith(CliLogFormat.Categories.AppHostPrefix, StringComparison.Ordinal))
        {
            return true;
        }

        if (entry.Category is CliLogFormat.Categories.GuestAppHostProject
            && entry.Message.StartsWith(CliLogFormat.MessagePrefixes.Executing, StringComparison.Ordinal))
        {
            return true;
        }

        if (entry.Level is CliLogFormat.FileLevelTokens.Warning or CliLogFormat.FileLevelTokens.Error or CliLogFormat.FileLevelTokens.Critical
            && entry.Category is not CliLogFormat.Categories.AspireCliTelemetry)
        {
            return true;
        }

        return false;
    }

    private static bool TryFormatChildLogEntryForDisplay(CliLogFormat.FileLogEntry entry, out string displayLine)
    {
        displayLine = string.Empty;

        if (string.IsNullOrWhiteSpace(entry.Message))
        {
            return false;
        }

        if (entry.Category is CliLogFormat.Categories.Stdout or CliLogFormat.Categories.Stderr)
        {
            return false;
        }

        if (entry.Category is CliLogFormat.Categories.Build or CliLogFormat.Categories.AppHost || entry.Category.StartsWith(CliLogFormat.Categories.AppHostPrefix, StringComparison.Ordinal))
        {
            displayLine = entry.Message;
            return true;
        }

        if (entry.Category is CliLogFormat.Categories.GuestAppHostProject
            && entry.Message.StartsWith("AppHost server process has exited.", StringComparison.Ordinal))
        {
            return false;
        }

        if (entry.Level is CliLogFormat.FileLevelTokens.Warning or CliLogFormat.FileLevelTokens.Error or CliLogFormat.FileLevelTokens.Critical
            && entry.Category is not CliLogFormat.Categories.AspireCliTelemetry)
        {
            displayLine = $"{entry.Category}: {entry.Message}";
            return true;
        }

        return false;
    }

    private static bool TryFormatGuestCommandOutputForDisplay(CliLogFormat.FileLogEntry entry, out string displayLine)
    {
        displayLine = string.Empty;

        if (string.IsNullOrWhiteSpace(entry.Message))
        {
            return false;
        }

        if (entry.Category is CliLogFormat.Categories.AppHost)
        {
            displayLine = entry.Message;
            return true;
        }

        return false;
    }

    private static bool IsGuestCommandStart(CliLogFormat.FileLogEntry entry)
        => entry.Category is CliLogFormat.Categories.GuestAppHostProject
            && entry.Level is CliLogFormat.FileLevelTokens.Debug
            && entry.Message.StartsWith(CliLogFormat.MessagePrefixes.Executing, StringComparison.Ordinal);

    private static bool IsGuestAppHostExit(CliLogFormat.FileLogEntry entry)
        => entry.Category is CliLogFormat.Categories.GuestAppHostProject
            && entry.Message.Contains(" apphost exited with code ", StringComparison.Ordinal);

    private static void EnqueueBounded(Queue<string> lines, string line, int maxLines)
    {
        if (lines.Count == maxLines)
        {
            lines.Dequeue();
        }

        lines.Enqueue(line);
    }

}
