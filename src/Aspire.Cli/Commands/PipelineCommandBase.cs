// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Exceptions;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Secrets;
using Aspire.Shared.UserSecrets;
using Aspire.Cli.Utils;
using Aspire.Cli.Utils.Markdown;
using Aspire.Dashboard.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Semver;
using Spectre.Console;
using StreamJsonRpc;

namespace Aspire.Cli.Commands;

internal abstract class PipelineCommandBase : BaseCommand
{
    protected override bool UpdateNotificationsEnabled => true;

    private const string CustomChoiceValue = "__CUSTOM_CHOICE";
    private const string ListStepsCapability = "pipeline-steps.v2";
    private const string InvalidListStepsFormatMessage = "The --format option requires either 'table' or 'json'.";
    private const string LegacyInspectOperationError = "Invalid operation specified. Valid operations are 'publish' or 'run'.";
    private const string ListStepsIncompatibleMessage = "The AppHost does not support --list-steps. Update the AppHost to a newer version of Aspire.";
    private const int MinimumHostingMajorVersionForListSteps = 13;
    private const int MinimumHostingMinorVersionForListSteps = 6;

    // A closed backchannel normally means the AppHost process is already exiting. This bounds how long
    // the command waits to observe the exit code before treating the AppHost as still running.
    private static readonly TimeSpan s_connectionLostAppHostExitTimeout = TimeSpan.FromSeconds(5);

    // Pipeline commands have no graceful shutdown budget, so cancelling the launch terminates the AppHost
    // immediately. This bounds the wait for that termination and the redirected output drain that follows.
    private static readonly TimeSpan s_launchCleanupTimeout = GetLaunchCleanupTimeout();

    private bool _terminalProgressBarStarted;

    protected readonly IDotNetCliRunner _runner;
    protected readonly IProjectLocator _projectLocator;
    protected readonly IAppHostProjectFactory _projectFactory;

    private readonly IConfiguration _configuration;
    private readonly IFeatures _features;
    private readonly ICliHostEnvironment _hostEnvironment;
    private readonly AspireSecretsStoreResolver _aspireSecretsStoreResolver;
    private readonly IEnvironment _environment;
    private readonly ILogger _logger;
    private readonly IAnsiConsole _ansiConsole;
    private readonly TimeProvider _timeProvider;

    protected static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", PublishCommandStrings.ProjectArgumentDescription);

    private readonly Option<string?> _outputPathOption;

    protected static readonly Option<string?> s_pipelineLogLevelOption = new("--pipeline-log-level")
    {
        Description = SharedCommandStrings.PipelineLogLevelOptionDescription
    };

    protected static readonly Option<bool> s_includeExceptionDetailsOption = new("--include-exception-details")
    {
        Description = SharedCommandStrings.PipelineIncludeExceptionDetailsOptionDescription
    };

    protected static readonly Option<string?> s_environmentOption = new("--environment", "-e")
    {
        Description = SharedCommandStrings.PipelineEnvironmentOptionDescription
    };

    protected static readonly Option<bool> s_noBuildOption = new("--no-build")
    {
        Description = PublishCommandStrings.NoBuildArgumentDescription
    };

    protected static readonly Option<bool> s_listStepsOption = new("--list-steps")
    {
        Description = SharedCommandStrings.PipelineListStepsOptionDescription
    };

    protected static readonly Option<OutputFormat> s_listStepsFormatOption = new("--format")
    {
        Description = SharedCommandStrings.PipelineFormatOptionDescription,
        CustomParser = result =>
        {
            // Enum binding also accepts numbers ("1") and composite names ("table,json").
            // Use the same name-only parsing as forwarding commands' unmatched --format tokens.
            if (result.Tokens.Count != 1 ||
                !TryExtractListStepsFormat(["--format", result.Tokens[0].Value], out var format, out _))
            {
                result.AddError(InvalidListStepsFormatMessage);
                return OutputFormat.Table;
            }

            return format;
        }
    };

    protected abstract string OperationCompletedPrefix { get; }
    protected abstract string OperationFailedPrefix { get; }

    private static bool IsCompletionStateComplete(string completionState) =>
        completionState is CompletionStates.Completed or CompletionStates.CompletedWithWarning or CompletionStates.CompletedWithError;

    private static bool IsCompletionStateError(string completionState) =>
        completionState == CompletionStates.CompletedWithError;

    private static bool IsCompletionStateWarning(string completionState) =>
        completionState == CompletionStates.CompletedWithWarning;

    protected PipelineCommandBase(string name, string description, IDotNetCliRunner runner, IProjectLocator projectLocator, IFeatures features, ICliHostEnvironment hostEnvironment, IAppHostProjectFactory projectFactory, IConfiguration configuration, IEnvironment environment, AspireSecretsStoreResolver aspireSecretsStoreResolver, ILogger logger, IAnsiConsole ansiConsole, CommonCommandServices services)
        : base(name, description, services)
    {
        _runner = runner;
        _projectLocator = projectLocator;
        _hostEnvironment = hostEnvironment;
        _configuration = configuration;
        _features = features;
        _projectFactory = projectFactory;
        _aspireSecretsStoreResolver = aspireSecretsStoreResolver;
        _environment = environment;
        _logger = logger;
        _ansiConsole = ansiConsole;
        _timeProvider = services.TimeProvider;

        _outputPathOption = new Option<string?>("--output-path", "-o")
        {
            Description = GetOutputPathDescription()
        };

        Options.Add(s_appHostOption);
        Options.Add(_outputPathOption);
        Options.Add(s_pipelineLogLevelOption);
        Options.Add(s_environmentOption);
        Options.Add(s_includeExceptionDetailsOption);
        Options.Add(s_noBuildOption);
        Options.Add(s_listStepsOption);

        // In the publish and deploy commands we forward all unrecognized tokens
        // through to the underlying tooling when we launch the app host.
        TreatUnmatchedTokensAsErrors = false;
    }

    protected abstract string GetOutputPathDescription();
    protected abstract Task<string[]> GetRunArgumentsAsync(string? fullyQualifiedOutputPath, string[] unmatchedTokens, string? targetStep, ParseResult parseResult, CancellationToken cancellationToken);
    protected abstract string GetProgressMessage(ParseResult parseResult);

    protected virtual string? GetMinimumHostingVersionRequired(ParseResult parseResult) => null;

    protected bool SupportsInteractiveInput => _hostEnvironment.SupportsInteractiveInput;

    /// <summary>
    /// Gets the target pipeline step name for this invocation.
    /// In list mode, a null target shows all steps.
    /// </summary>
    protected virtual string? GetTargetStepName(ParseResult parseResult) => null;

    /// <summary>
    /// Gets command-specific arguments to forward when starting a debug session from the extension context.
    /// Subclasses should override to include their specific positional arguments.
    /// Unmatched tokens are always included automatically.
    /// </summary>
    protected virtual string[] GetCommandArgs(ParseResult parseResult) => [];

    protected override bool IsJsonFormatRequested(ParseResult parseResult)
    {
        return base.IsJsonFormatRequested(parseResult) ||
            (parseResult.GetValue(s_listStepsOption) &&
             TryResolveListStepsInvocation(parseResult, out var outputFormat, out _, out _) &&
             outputFormat is OutputFormat.Json);
    }

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        // If running in the extension context (Aspire terminal) without a debug session,
        // intercept and tell VS Code to start a proper debug session for this command.
        var passedAppHostProjectFile = parseResult.GetValue(s_appHostOption);
        var explicitAppHost = passedAppHostProjectFile is not null;
        var listSteps = parseResult.GetValue(s_listStepsOption);
        var unmatchedTokens = parseResult.UnmatchedTokens.ToArray();
        var targetStep = GetTargetStepName(parseResult);
        var outputFormat = OutputFormat.Table;
        if (listSteps && !TryResolveListStepsInvocation(parseResult, out outputFormat, out targetStep, out unmatchedTokens))
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, InvalidListStepsFormatMessage);
        }

        if (!parseResult.GetValue(RootCommand.NonInteractiveOption)
            && ExtensionHelper.IsExtensionHost(InteractionService, out var extensionInteractionService, out _)
            && string.IsNullOrEmpty(_configuration[KnownConfigNames.ExtensionDebugSessionId])
            && !listSteps)
        {
            // Resolve the apphost project interactively before starting the debug session,
            // so the user is prompted if needed and we can pass it along.
            if (passedAppHostProjectFile is null)
            {
                var multipleAppHostBehavior = _hostEnvironment.SupportsInteractiveInput
                    ? MultipleAppHostProjectsFoundBehavior.Prompt
                    : MultipleAppHostProjectsFoundBehavior.Throw;
                var searchResult = await _projectLocator.UseOrFindAppHostProjectFileAsync(passedAppHostProjectFile, multipleAppHostBehavior, createSettingsFile: true, cancellationToken);
                passedAppHostProjectFile = searchResult.SelectedProjectFile;

                if (passedAppHostProjectFile is null)
                {
                    return CommandResult.Failure(CliExitCodes.FailedToFindProject);
                }
            }

            var forwardedArguments = ParseResultHelper.GetForwardedArguments(
                parseResult,
                s_appHostOption.InnerOption,
                s_appHostOption.LegacyOption,
                _outputPathOption);
            var outputPath = parseResult.GetValue(_outputPathOption);
            if (outputPath is not null)
            {
                // The extension may launch from the AppHost directory, so resolve this CLI-owned
                // relative path against the original CLI working directory before forwarding it.
                forwardedArguments.InsertCliOption(
                    "--output-path",
                    Path.GetFullPath(outputPath, ExecutionContext.WorkingDirectory.FullName));
            }

            var commandArgs = GetCommandArgs(parseResult).Concat(forwardedArguments.Tokens).ToArray();

            extensionInteractionService.DisplayConsolePlainText($"Detected aspire {Name} inside the Aspire extension, starting a debug session in VS Code...");
            await extensionInteractionService.StartDebugSessionAsync(
                ExecutionContext.WorkingDirectory.FullName,
                passedAppHostProjectFile?.FullName,
                debug: true,
                new DebugSessionOptions
                {
                    Command = Name,
                    Args = commandArgs.Length > 0 ? commandArgs : null,
                    AppHostSelectionOrigin = explicitAppHost
                        ? DebugSessionOptions.ExplicitCliAppHostSelectionOrigin
                        : DebugSessionOptions.DefaultDiscoveryAppHostSelectionOrigin,
                    EnvironmentVariables = new Dictionary<string, string>
                    {
                        [KnownConfigNames.AspireHome] = ExecutionContext.AspireHomeDirectory.FullName
                    }
                });
            return CommandResult.Success();
        }

        var debugMode = parseResult.GetValue(RootCommand.DebugOption);
        var waitForDebugger = parseResult.GetValue(RootCommand.WaitForDebuggerOption);
        var noBuild = parseResult.GetValue(s_noBuildOption);
        var startDebugSession = ExtensionHelper.IsExtensionHost(InteractionService, out _, out _) && parseResult.GetValue(RootCommand.StartDebugSessionOption);

        Task<int>? pendingRun = null;
        PublishContext? publishContext = null;

        // Set once the command asks the AppHost to stop. From then on a lost stop reply can leave the AppHost
        // running with no client, so it must be terminated. A connection lost before any stop request leaves
        // the AppHost running instead: CliOrphanDetector shuts it down gracefully once the CLI exits, which
        // lets in-progress work such as Azure deployments cancel cleanly rather than being killed.
        var stopLaunchOnExit = false;

        // Machine-readable output must not contain terminal control sequences.
        if (!listSteps || outputFormat is not OutputFormat.Json)
        {
            StartTerminalProgressBar();
        }

        using var launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            using var activity = Telemetry.StartDiagnosticActivity(this.Name);

            var multipleAppHostBehavior = _hostEnvironment.SupportsInteractiveInput
                ? MultipleAppHostProjectsFoundBehavior.Prompt
                : MultipleAppHostProjectsFoundBehavior.Throw;
            var searchResult = await _projectLocator.UseOrFindAppHostProjectFileAsync(passedAppHostProjectFile, multipleAppHostBehavior, createSettingsFile: true, cancellationToken);
            var effectiveAppHostFile = searchResult.SelectedProjectFile;

            if (effectiveAppHostFile is null)
            {
                // Send terminal progress bar stop sequence
                StopTerminalProgressBar();
                return CommandResult.Failure(CliExitCodes.FailedToFindProject);
            }

            var project = _projectFactory.GetProject(effectiveAppHostFile);
            if (GetMinimumHostingVersionRequired(parseResult) is { } minimumHostingVersion)
            {
                var hostingVersion = await project.GetAspireHostingVersionAsync(effectiveAppHostFile, cancellationToken);
                if (!SemVersion.TryParse(hostingVersion, SemVersionStyles.Any, out var parsedHostingVersion) ||
                    !SemVersion.TryParse(minimumHostingVersion, SemVersionStyles.Any, out var parsedMinimumVersion) ||
                    parsedHostingVersion.ComparePrecedenceTo(parsedMinimumVersion) < 0)
                {
                    var message = string.Format(
                        CultureInfo.CurrentCulture,
                        DeployCommandStrings.ClearCacheRequiresNewerAppHost,
                        hostingVersion ?? StopCommandStrings.UnknownAspireHostingVersion,
                        minimumHostingVersion);
                    throw new AppHostIncompatibleException(
                        message,
                        requiredCapability: "deployment-state-clear-cache-consent",
                        aspireHostingVersion: hostingVersion);
                }
            }

            if (listSteps)
            {
                var aspireHostingVersion = await project.GetAspireHostingVersionAsync(effectiveAppHostFile, cancellationToken);
                if (IsKnownIncompatibleWithListSteps(aspireHostingVersion))
                {
                    throw new AppHostIncompatibleException(
                        ListStepsIncompatibleMessage,
                        ListStepsCapability,
                        aspireHostingVersion);
                }
            }

            var env = new Dictionary<string, string>
            {
                [KnownConfigNames.AspireHome] = ExecutionContext.AspireHomeDirectory.FullName
            };

            // Set interactivity enabled based on host environment capabilities
            if (!_hostEnvironment.SupportsInteractiveInput)
            {
                env[KnownConfigNames.InteractivityEnabled] = "false";
            }

            if (waitForDebugger)
            {
                env[KnownConfigNames.WaitForDebugger] = "true";
            }

            var outputPath = parseResult.GetValue(_outputPathOption);
            var fullyQualifiedOutputPath = outputPath != null ? Path.GetFullPath(outputPath) : null;

            var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>();

            var runArguments = await GetRunArgumentsAsync(fullyQualifiedOutputPath, unmatchedTokens, targetStep, parseResult, cancellationToken);

            if (listSteps)
            {
                runArguments = [.. runArguments, "--operation", "inspect", "--list-steps", "true"];
            }
            await AddAspireSecretsFileEnvironmentVariableAsync(effectiveAppHostFile, project, env, runArguments, cancellationToken);

            // Create the publish context and delegate to IAppHostProject
            publishContext = new PublishContext
            {
                AppHostFile = effectiveAppHostFile,
                OutputPath = fullyQualifiedOutputPath,
                EnvironmentVariables = env,
                Arguments = runArguments,
                BackchannelCompletionSource = backchannelCompletionSource,
                WorkingDirectory = ExecutionContext.WorkingDirectory,
                Debug = debugMode,
                StartDebugSession = startDebugSession,
                NoBuild = noBuild
            };

            var runTask = project.PublishAsync(publishContext, launchCancellation.Token);
            pendingRun = runTask;

            // If we use the --wait-for-debugger option we print out the process ID
            // of the apphost so that the user can attach to it.
            if (waitForDebugger)
            {
                InteractionService.DisplayMessage(KnownEmojis.Bug, InteractionServiceStrings.WaitingForDebuggerToAttachToAppHost);
            }

            var backchannel = await InteractionService.ShowStatusAsync(
                GetProgressMessage(parseResult),
                (Func<Task<IAppHostCliBackchannel>>)(() => WaitForBackchannelAsync(backchannelCompletionSource.Task, runTask, cancellationToken)),
                emoji: KnownEmojis.HammerAndWrench);

            // If --list-steps was specified, get pipeline steps and print them instead of executing
            if (listSteps)
            {
                StopTerminalProgressBar();
                var inspectionSucceeded = false;
                var inspectionExitCode = CliExitCodes.FailedToBuildArtifacts;

                try
                {
                    // Check that the AppHost supports this capability before calling
                    var capabilities = await backchannel.GetCapabilitiesAsync(cancellationToken);
                    if (!capabilities.Contains(ListStepsCapability))
                    {
                        throw new AppHostIncompatibleException(
                            ListStepsIncompatibleMessage,
                            ListStepsCapability);
                    }

                    var response = await backchannel.GetPipelineStepsAsync(targetStep, cancellationToken);
                    if (outputFormat is OutputFormat.Json)
                    {
                        var json = JsonSerializer.Serialize(response.Steps, JsonSourceGenerationContext.RelaxedEscaping.PipelineStepInfoArray);
                        InteractionService.DisplayRawText(json, ConsoleOutput.Standard);
                    }
                    else
                    {
                        PrintPipelineSteps(response.Steps);
                    }

                    inspectionSucceeded = true;
                }
                finally
                {
                    try
                    {
                        stopLaunchOnExit = true;
                        inspectionExitCode = await backchannel.StopAndWaitForExitAsync(runTask, _timeProvider, CancellationToken.None, cancellationToken).ConfigureAwait(false);
                    }
                    // When inspection already failed, that failure is the actionable result. A secondary
                    // shutdown failure (stop RPC fault, lost connection, etc.) is logged instead of
                    // replacing it. After a successful inspection, shutdown failures still surface.
                    catch (Exception ex) when (!inspectionSucceeded)
                    {
                        _logger.LogWarning(ex, "AppHost shutdown failed after pipeline step inspection failed.");
                    }
                }

                return CommandResult.FromExitCode(inspectionExitCode);
            }

            var publishingActivities = backchannel.GetPublishingActivitiesAsync(cancellationToken);

            // Check if debug or trace logging is enabled
            var logLevel = parseResult.GetValue(s_pipelineLogLevelOption);
            var isDebugOrTraceLoggingEnabled = logLevel?.Equals("debug", StringComparison.OrdinalIgnoreCase) == true ||
                                                 logLevel?.Equals("trace", StringComparison.OrdinalIgnoreCase) == true;

            var noFailuresReported = debugMode switch
            {
                true => await ProcessPublishingActivitiesDebugAsync(publishingActivities, backchannel, cancellationToken),
                false => await ProcessAndDisplayPublishingActivitiesAsync(publishingActivities, backchannel, isDebugOrTraceLoggingEnabled, cancellationToken),
            };

            // Send terminal progress bar stop sequence
            StopTerminalProgressBar();

            stopLaunchOnExit = true;
            var exitCode = await backchannel.StopAndWaitForExitAsync(runTask, _timeProvider, cancellationToken, cancellationToken).ConfigureAwait(false);

            // If the apphost returned a non-zero exit code, use it directly.
            // This ensures we properly propagate apphost failures (e.g., exceptions, crashes).
            if (exitCode != 0)
            {
                if (debugMode && publishContext?.OutputCollector is { } outputCollector)
                {
                    InteractionService.DisplayLines(outputCollector.GetLines());
                }
                return CommandResult.FromExitCode(exitCode);
            }

            // If the apphost exited successfully (0) but reported failures via backchannel,
            // return a failure exit code.
            if (!noFailuresReported)
            {
                return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
            }

            // Both apphost exit code and backchannel indicate success
            return CommandResult.Success();
        }
        catch (ExtensionOperationCanceledException)
        {
            // BaseCommand handles extension prompt dismissal without displaying an error notification.
            StopTerminalProgressBar();
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // Send terminal progress bar stop sequence on cancellation
            StopTerminalProgressBar();
            _logger.LogDebug(ex, "Operation was cancelled.");
            // Pipeline cancellation uses the build-artifact failure exit code for compatibility.
            return CommandResult.Cancelled(CliExitCodes.FailedToBuildArtifacts);
        }
        catch (ProjectLocatorException ex)
        {
            // Send terminal progress bar stop sequence on exception
            StopTerminalProgressBar();
            return HandleProjectLocatorException(ex);
        }
        catch (DotNetSdkNotInstalledException)
        {
            // SDK not installed - message already displayed by EnsureSdkInstalledAsync
            StopTerminalProgressBar();
            return CommandResult.Failure(CliExitCodes.SdkNotInstalled);
        }
        catch (AppHostIncompatibleException ex)
        {
            // Send terminal progress bar stop sequence on exception
            StopTerminalProgressBar();
            Telemetry.RecordError($"AppHost is incompatible. Required capability: {ex.RequiredCapability}", ex);
            return CommandResult.Failure(CliExitCodes.AppHostIncompatible, ex.Message);
        }
        catch (NonInteractiveException)
        {
            StopTerminalProgressBar();
            return CommandResult.Failure(CliExitCodes.MissingRequiredArgument);
        }
        catch (Exception ex) when (listSteps && HasLegacyInspectOperationError(publishContext?.OutputCollector))
        {
            StopTerminalProgressBar();
            Telemetry.RecordError($"AppHost is incompatible. Required capability: {ListStepsCapability}", ex);
            return CommandResult.Failure(CliExitCodes.AppHostIncompatible, ListStepsIncompatibleMessage);
        }
        catch (AppHostCodeGenerationException ex)
        {
            // GuestAppHostProject already renders the actionable code-generation diagnostic.
            // Record telemetry here without showing the generic pipeline error a second time.
            StopTerminalProgressBar();
            Telemetry.RecordError("AppHost code generation failed.", ex);
            return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
        }
        catch (AppHostStartupException ex)
        {
            // The AppHost failed before the backchannel handshake. Report the failed phase once:
            // the captured build/AppHost output is the actionable detail, so display it before
            // the error that BaseCommand displays from the command result.
            StopTerminalProgressBar();
            Telemetry.RecordError($"The AppHost failed during startup. Phase: {ex.Phase}, exit code: {ex.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.", ex);
            if (publishContext?.OutputCollector is { } outputCollector)
            {
                InteractionService.DisplayLines(outputCollector.GetLines());
            }
            return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts, GetAppHostStartupErrorMessage(ex));
        }
        catch (Exception ex) when (ex is ConnectionLostException ||
            (cancellationToken.IsCancellationRequested && BackchannelDisconnectHelpers.IsExpectedDisconnect(ex)))
        {
            StopTerminalProgressBar();

            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "AppHost connection closed after cancellation was requested.");
                return CommandResult.Cancelled(CliExitCodes.FailedToBuildArtifacts);
            }

            // Report the interruption before waiting for the AppHost. With --debug the wait is unbounded, and
            // the user needs to know the pipeline stopped even if they cancel the wait.
            var errorMessage = string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.AppHostConnectionLost, ex.Message);
            InteractionService.DisplayError(errorMessage);

            int? appHostExitCode;
            var observedExit = ObserveAppHostExitAsync(pendingRun);

            // A lost stop reply has already been given time for the AppHost to exit, so only check whether it has.
            // Waiting again, or without a timeout under --debug, would keep the CLI waiting on an AppHost that
            // isn't exiting.
            var appHostExitTimeout = stopLaunchOnExit ? TimeSpan.Zero : s_connectionLostAppHostExitTimeout;
            try
            {
                try
                {
                    appHostExitCode = await observedExit.WaitAsync(appHostExitTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    appHostExitCode = null;
                }

                cancellationToken.ThrowIfCancellationRequested();

                // An extension-owned launch can return success without observing the AppHost process exit.
                var appHostExited = appHostExitCode is { } exitCode
                    && !(exitCode == CliExitCodes.Success && ExtensionHelper.IsExtensionHost(InteractionService, out _, out _));
                if (appHostExited)
                {
                    _logger.LogDebug(ex, "AppHost connection closed because the AppHost exited with code {ExitCode}.", appHostExitCode);
                }
                else
                {
                    Telemetry.RecordError("Connection to AppHost was lost unexpectedly.", ex);
                }

                // Debugging can keep the AppHost alive long after the pipeline was interrupted. Classify
                // the disconnect first, then keep waiting for the actual process exit without a timeout.
                if (debugMode && !stopLaunchOnExit && appHostExitCode is null)
                {
                    appHostExitCode = await observedExit.WaitAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Cancellation was requested while waiting for the AppHost to exit after the connection was lost.");
                return CommandResult.Cancelled(CliExitCodes.FailedToBuildArtifacts);
            }

            if (publishContext?.OutputCollector is { } outputCollector)
            {
                InteractionService.DisplayLines(outputCollector.GetLines());
            }

            return CommandResult.FromExitCode(appHostExitCode switch
            {
                { } code when debugMode => code,
                { } code and not CliExitCodes.Success => code,
                _ => CliExitCodes.FailedToBuildArtifacts
            });
        }
        catch (Exception ex)
        {
            // Send terminal progress bar stop sequence on exception
            StopTerminalProgressBar();
            Telemetry.RecordError("An unexpected error occurred during pipeline execution.", ex);
            var errorMessage = string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.UnexpectedErrorOccurred, ex.Message);
            InteractionService.DisplayError(errorMessage);
            if (publishContext?.OutputCollector is { } outputCollector)
            {
                InteractionService.DisplayLines(outputCollector.GetLines());
            }
            return CommandResult.Failure(CliExitCodes.FailedToBuildArtifacts);
        }
        finally
        {
            // A stop that wasn't confirmed can leave the AppHost running. Terminate it rather than leaving it
            // running after the CLI exits. On cancellation the launch was already cancelled through the
            // linked token.
            if (stopLaunchOnExit && pendingRun is { IsCompleted: false } && !cancellationToken.IsCancellationRequested)
            {
                await CancelLaunchAsync(launchCancellation, pendingRun).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan GetLaunchCleanupTimeout()
    {
        var defaults = new ChildProcessOptions();
        return defaults.TerminationTimeout + defaults.OutputDrainIdleTimeout;
    }

    private async Task CancelLaunchAsync(CancellationTokenSource launchCancellation, Task<int> pendingRun)
    {
        try
        {
            await launchCancellation.CancelAsync().ConfigureAwait(false);
            await ObserveAppHostExitAsync(pendingRun).WaitAsync(s_launchCleanupTimeout, _timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The AppHost did not exit within {Timeout} after its launch was cancelled.", s_launchCleanupTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel the AppHost launch.");
        }
    }

    /// <summary>
    /// Waits for the AppHost backchannel, converting each way the AppHost can fail before the handshake
    /// into an <see cref="AppHostStartupException"/> that identifies the failed phase.
    /// </summary>
    private async Task<IAppHostCliBackchannel> WaitForBackchannelAsync(
        Task<IAppHostCliBackchannel> backchannelTask,
        Task<int> pendingRun,
        CancellationToken cancellationToken)
    {
        await Task.WhenAny(backchannelTask, pendingRun);

        // When the AppHost process exits before the handshake, the run task and the backchannel
        // connection loop race to observe it. Prefer the backchannel result whenever it is available
        // so failures the project already classified (such as a build failure) are reported as-is,
        // and so both outcomes of the race below produce the same failure and exit code.
        if (!backchannelTask.IsCompleted)
        {
            // Awaiting rethrows a faulted or canceled run as-is, e.g. DotNetSdkNotInstalledException.
            var exitCode = await pendingRun;
            cancellationToken.ThrowIfCancellationRequested();

            // When running in extension context, the extension takes over apphost management.
            // DotNetCliRunner returns Success immediately after delegating to LaunchAppHostAsync,
            // so pendingRun completes before the backchannel is established. In this case,
            // continue waiting for the backchannel rather than failing.
            if (exitCode != CliExitCodes.Success || !ExtensionHelper.IsExtensionHost(InteractionService, out _, out _))
            {
                throw new AppHostStartupException(AppHostStartupPhase.ProcessExited, exitCode, innerException: null);
            }
        }

        try
        {
            return await backchannelTask;
        }
        catch (FailedToConnectBackchannelConnection ex)
        {
            if (ex.RequiresProcessOutputDrain)
            {
                // This flag is set only when a local .NET AppHost process exited. Its run task also
                // drains redirected output; guest/helper failures and extension-owned processes do
                // not set it because their run tasks may still be active.
                await pendingRun;
                cancellationToken.ThrowIfCancellationRequested();
            }

            throw new AppHostStartupException(AppHostStartupPhase.ProcessExited, ex.ExitCode, ex);
        }
        catch (TimeoutException ex)
        {
            throw new AppHostStartupException(AppHostStartupPhase.ConnectionTimeout, exitCode: null, ex);
        }
    }

    /// <summary>
    /// Observes the AppHost run task once, even if the bounded classification wait times out.
    /// </summary>
    private async Task<int?> ObserveAppHostExitAsync(Task<int>? pendingRun)
    {
        if (pendingRun is null)
        {
            return null;
        }

        try
        {
            return await pendingRun.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A faulted run task means the CLI failed to run or monitor the AppHost, so there is no AppHost
            // exit code to report. Treat the state as unknown so the connection loss is recorded as a CLI error.
            _logger.LogDebug(ex, "AppHost run task faulted after the backchannel connection was lost.");
            return null;
        }
    }

    private static string GetAppHostStartupErrorMessage(AppHostStartupException ex) => ex switch
    {
        { Phase: AppHostStartupPhase.Build } => InteractionServiceStrings.PipelineAppHostBuildFailed,
        { Phase: AppHostStartupPhase.DependencyInstall } => InteractionServiceStrings.PipelineAppHostDependencyInstallFailed,
        { Phase: AppHostStartupPhase.ProcessExited, ExitCode: { } exitCode } => string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.PipelineAppHostExitedWithExitCode, exitCode),
        { Phase: AppHostStartupPhase.ProcessExited } => InteractionServiceStrings.PipelineAppHostExited,
        { Phase: AppHostStartupPhase.ConnectionTimeout } => InteractionServiceStrings.PipelineAppHostConnectionTimedOut,
        _ => ex.Message
    };

    private async Task AddAspireSecretsFileEnvironmentVariableAsync(
        FileInfo appHostFile,
        IAppHostProject project,
        IDictionary<string, string> environmentVariables,
        string[] args,
        CancellationToken cancellationToken)
    {
        // Pipeline commands run deployment-oriented operations, so default to Production while still
        // honoring environment values supplied by the command line or ambient process. This keeps the
        // CLI-selected Aspire secrets file aligned with the environment the AppHost will observe.
        var effectiveEnvironment = AppHostEnvironmentDefaults.ResolveEffectiveEnvironment(
            environmentVariables,
            AppHostEnvironmentDefaults.ProductionEnvironmentName,
            _environment.GetEnvironmentVariables().ToDictionary(pair => pair.Name, pair => pair.Value),
            args);

        // Keep existing custom host environments working, even if secret commands
        // cannot address them. An explicit file also takes precedence over automatic selection.
        environmentVariables.TryGetValue(KnownConfigNames.AspireSecretsFile, out var explicitSecretsFile);
        explicitSecretsFile ??= _environment.GetEnvironmentVariable(KnownConfigNames.AspireSecretsFile);
        if (!string.IsNullOrWhiteSpace(explicitSecretsFile))
        {
            environmentVariables[KnownConfigNames.AspireSecretsFile] = explicitSecretsFile;
            return;
        }

        if (!AspireSecretsPathHelper.IsValidEnvironmentName(effectiveEnvironment))
        {
            return;
        }

        var result = await _aspireSecretsStoreResolver.ResolveAsync(appHostFile, project, effectiveEnvironment, cancellationToken);
        if (result is not null)
        {
            // The secrets file may not exist yet; deployment parameter prompts can create it later.
            // Passing the path up front lets the AppHost and any deployment steps share the same store.
            environmentVariables[KnownConfigNames.AspireSecretsFile] = result.AspireSecretsFilePath;
        }
    }

    private static bool IsKnownIncompatibleWithListSteps(string? aspireHostingVersion)
    {
        if (string.IsNullOrWhiteSpace(aspireHostingVersion) ||
            !SemVersion.TryParse(aspireHostingVersion, SemVersionStyles.Any, out var version))
        {
            return false;
        }

        return version.Major < MinimumHostingMajorVersionForListSteps ||
            (version.Major == MinimumHostingMajorVersionForListSteps &&
             version.Minor < MinimumHostingMinorVersionForListSteps);
    }

    private static bool TryExtractListStepsFormat(
        IReadOnlyList<string> unmatchedTokens,
        out OutputFormat format,
        out string[] remainingTokens)
    {
        format = OutputFormat.Table;
        var remaining = new List<string>(unmatchedTokens.Count);

        for (var i = 0; i < unmatchedTokens.Count; i++)
        {
            var token = unmatchedTokens[i];
            string value;

            if (token == "--format")
            {
                if (++i >= unmatchedTokens.Count)
                {
                    remainingTokens = [];
                    return false;
                }

                value = unmatchedTokens[i];
            }
            else if (token.StartsWith("--format=", StringComparison.Ordinal))
            {
                value = token["--format=".Length..];
            }
            else
            {
                remaining.Add(token);
                continue;
            }

            if (value.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                format = OutputFormat.Json;
            }
            else if (value.Equals("table", StringComparison.OrdinalIgnoreCase))
            {
                format = OutputFormat.Table;
            }
            else
            {
                remainingTokens = [];
                return false;
            }
        }

        remainingTokens = [.. remaining];
        return true;
    }

    private bool TryResolveListStepsInvocation(
        ParseResult parseResult,
        out OutputFormat outputFormat,
        out string? targetStep,
        out string[] unmatchedTokens)
    {
        targetStep = GetTargetStepName(parseResult);
        unmatchedTokens = parseResult.UnmatchedTokens.ToArray();

        // System.CommandLine can bind the unregistered --format token to `do`'s optional step.
        // Put it back before parsing the list-only option, then recover the actual positional step
        // from the tokens that remain after the format pair is removed.
        var formatTokenParsedAsTarget = targetStep is not null && IsFormatToken(targetStep);
        if (formatTokenParsedAsTarget)
        {
            unmatchedTokens = [targetStep!, .. unmatchedTokens];
            targetStep = null;
        }

        if (!TryExtractListStepsFormat(unmatchedTokens, out outputFormat, out unmatchedTokens))
        {
            return false;
        }

        // Strict commands register --format so the parser can reject other unknown arguments.
        // Forwarding commands leave it unmatched for the list-only extraction above.
        if (parseResult.GetResult(s_listStepsFormatOption) is not null)
        {
            outputFormat = parseResult.GetValue(s_listStepsFormatOption);
        }

        if (formatTokenParsedAsTarget)
        {
            targetStep = ExtractPositionalTarget(unmatchedTokens, out unmatchedTokens);
        }

        return true;
    }

    private static bool IsFormatToken(string token) =>
        token == "--format" || token.StartsWith("--format=", StringComparison.Ordinal);

    private static string? ExtractPositionalTarget(string[] tokens, out string[] remainingTokens)
    {
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!tokens[i].StartsWith("-", StringComparison.Ordinal))
            {
                remainingTokens = [.. tokens[..i], .. tokens[(i + 1)..]];
                return tokens[i];
            }
        }

        remainingTokens = tokens;
        return null;
    }

    private static bool HasLegacyInspectOperationError(OutputCollector? outputCollector) =>
        outputCollector?.GetLines().Any(line =>
            line.Line.Contains(LegacyInspectOperationError, StringComparison.Ordinal)) == true;

    /// <summary>
    /// Prints pipeline steps in a numbered tree format showing dependencies and tags.
    /// </summary>
    internal void PrintPipelineSteps(PipelineStepInfo[] steps)
    {
        if (steps.Length == 0)
        {
            _ansiConsole.MarkupLine("[dim]No pipeline steps found.[/]");
            return;
        }

        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];

            _ansiConsole.MarkupLine($"[bold green]{i + 1}.[/] [cyan]{step.Name.EscapeMarkup()}[/]");

            var hasDeps = step.DependsOn.Length > 0;
            var hasTags = step.Tags.Length > 0;

            if (!hasDeps && !hasTags)
            {
                _ansiConsole.MarkupLine("[dim]   └─ No dependencies[/]");
            }
            else
            {
                if (hasDeps)
                {
                    var connector = hasTags ? "├" : "└";
                    var continuation = hasTags ? "│" : " ";
                    var firstLinePrefix = $"   {connector}─ [blue]Depends on:[/] ";
                    // Build continuation prefix that aligns wrapped items under the first dep value.
                    // Replace the connector with the continuation char and pad the rest with spaces.
                    var visibleWidth = StripMarkup(firstLinePrefix).Length;
                    var continuationPrefix = "   " + continuation + new string(' ', visibleWidth - 4);
                    var wrappedDeps = FormatWithHangingIndent(step.DependsOn, firstLinePrefix, continuationPrefix);
                    _ansiConsole.MarkupLine(wrappedDeps);
                }

                if (hasTags)
                {
                    var tagsText = string.Join(", ", step.Tags);
                    _ansiConsole.MarkupLine($"   └─ [yellow]Tags:[/] {tagsText.EscapeMarkup()}");
                }
            }

            if (i < steps.Length - 1)
            {
                _ansiConsole.WriteLine();
            }
        }
    }

    /// <summary>
    /// Formats a list of items with a prefix on the first line and hanging indent on continuation lines.
    /// Items are comma-separated and wrapped so each line stays readable.
    /// </summary>
    private static string FormatWithHangingIndent(string[] items, string firstLinePrefix, string continuationPrefix, int maxLineLength = 100)
    {
        if (items.Length == 0)
        {
            return firstLinePrefix;
        }

        var sb = new StringBuilder();
        sb.Append(firstLinePrefix);

        // Track visible length (without markup tags) for line wrapping
        var visiblePrefixLength = StripMarkup(firstLinePrefix).Length;
        var currentLineLength = visiblePrefixLength;

        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i].EscapeMarkup();
            var separator = i < items.Length - 1 ? ", " : "";
            var chunk = item + separator;

            if (i > 0 && currentLineLength + chunk.Length > maxLineLength)
            {
                sb.AppendLine();
                sb.Append(continuationPrefix);
                currentLineLength = StripMarkup(continuationPrefix).Length;
            }

            sb.Append(chunk);
            currentLineLength += chunk.Length;
        }

        return sb.ToString();
    }

    private static string StripMarkup(string text)
    {
        // Remove Spectre markup tags like [bold], [/], [blue], etc.
        return System.Text.RegularExpressions.Regex.Replace(text, @"\[/?[^\]]*\]", "");
    }

    /// <summary>
    /// Conditionally converts markdown to Spectre markup based on the EnableMarkdown flag in the activity data.
    /// </summary>
    /// <param name="text">The text to convert.</param>
    /// <param name="activityData">The publishing activity data containing the EnableMarkdown flag.</param>
    /// <returns>The converted text if markdown is enabled, otherwise the original text.</returns>
    private static string ConvertTextWithMarkdownFlag(string text, PublishingActivityData activityData)
    {
        return activityData.EnableMarkdown ? MarkdownToSpectreConverter.ConvertToSpectre(text) : text.EscapeMarkup();
    }

    public async Task<bool> ProcessPublishingActivitiesDebugAsync(IAsyncEnumerable<PublishingActivity> publishingActivities, IAppHostCliBackchannel backchannel, CancellationToken cancellationToken)
    {
        var stepCounter = 1;
        var steps = new Dictionary<string, string>();
        PublishingActivity? publishingActivity = null;

        await foreach (var activity in publishingActivities.WithCancellation(cancellationToken))
        {
            StartTerminalProgressBar();
            if (activity.Type == PublishingActivityTypes.PublishComplete)
            {
                publishingActivity = activity;
                break;
            }
            else if (activity.Type == PublishingActivityTypes.Step)
            {
                if (!steps.TryGetValue(activity.Data.Id, out var stepStatus))
                {
                    // New step - log it
                    var statusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                    InteractionService.DisplaySubtleMessage($"[[DEBUG]] Step {stepCounter++}: {statusText}", allowMarkup: true);
                    steps[activity.Data.Id] = activity.Data.CompletionState;
                }
                else if (IsCompletionStateComplete(activity.Data.CompletionState))
                {
                    // Step completed - log completion
                    var status = IsCompletionStateError(activity.Data.CompletionState) ? "FAILED" :
                        IsCompletionStateWarning(activity.Data.CompletionState) ? "WARNING" : "COMPLETED";
                    var statusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                    InteractionService.DisplaySubtleMessage($"[[DEBUG]] Step {activity.Data.Id}: {status} - {statusText}", allowMarkup: true);
                    steps[activity.Data.Id] = activity.Data.CompletionState;
                }
            }
            else if (activity.Type == PublishingActivityTypes.Prompt)
            {
                await HandlePromptActivityAsync(activity, backchannel, cancellationToken);
            }
            else if (activity.Type == PublishingActivityTypes.Log)
            {
                // Log activity - display the log message
                var (parsedLogLevel, logPrefix) = ParseLogLevel(activity.Data.LogLevel);
                var message = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                var timestamp = activity.Data.Timestamp?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? DateTimeOffset.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

                // Make debug and trace logs more subtle
                var formattedMessage = parsedLogLevel switch
                {
                    LogLevel.Debug or LogLevel.Trace => $"[[{timestamp}]] [dim][[{logPrefix}]] {message}[/]",
                    _ => $"[[{timestamp}]] [[{logPrefix}]] {message}"
                };

                InteractionService.DisplaySubtleMessage(formattedMessage, allowMarkup: true);
            }
            else
            {
                // Task activity - log it
                var stepId = activity.Data.StepId;
                if (IsCompletionStateComplete(activity.Data.CompletionState))
                {
                    var status = IsCompletionStateError(activity.Data.CompletionState) ? "FAILED" :
                        IsCompletionStateWarning(activity.Data.CompletionState) ? "WARNING" : "COMPLETED";
                    var statusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                    InteractionService.DisplaySubtleMessage($"[[DEBUG]] Task {activity.Data.Id} ({stepId}): {status} - {statusText}", allowMarkup: true);
                    if (!string.IsNullOrEmpty(activity.Data.CompletionMessage))
                    {
                        var completionMessage = ConvertTextWithMarkdownFlag(activity.Data.CompletionMessage, activity.Data);
                        InteractionService.DisplaySubtleMessage($"[[DEBUG]]   {completionMessage}", allowMarkup: true);
                    }
                }
                else
                {
                    var statusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                    InteractionService.DisplaySubtleMessage($"[[DEBUG]] Task {activity.Data.Id} ({stepId}): {statusText}", allowMarkup: true);
                }
            }
        }

        var hasErrors = publishingActivity is not null && IsCompletionStateError(publishingActivity.Data.CompletionState);
        var hasWarnings = publishingActivity is not null && IsCompletionStateWarning(publishingActivity.Data.CompletionState);

        if (publishingActivity is not null)
        {
            var status = hasErrors ? "FAILED" : hasWarnings ? "WARNING" : "COMPLETED";
            var statusText = ConvertTextWithMarkdownFlag(publishingActivity.Data.StatusText, publishingActivity.Data);
            InteractionService.DisplaySubtleMessage($"[[DEBUG]] {OperationCompletedPrefix}: {status} - {statusText}", allowMarkup: true);

            // Send visual bell notification when operation is complete
            Console.Write("\a");
            Console.Out.Flush();
        }

        return !hasErrors;
    }

    public async Task<bool> ProcessAndDisplayPublishingActivitiesAsync(IAsyncEnumerable<PublishingActivity> publishingActivities, IAppHostCliBackchannel backchannel, bool isDebugOrTraceLoggingEnabled, CancellationToken cancellationToken)
    {
        var stepCounter = 1;
        var steps = new Dictionary<string, StepInfo>();
        var logger = new ConsoleActivityLogger(_ansiConsole, _hostEnvironment, isDebugOrTraceLoggingEnabled);
        logger.StartSpinner();
        PublishingActivity? publishingActivity = null;

        try
        {
            await foreach (var activity in publishingActivities.WithCancellation(cancellationToken))
            {
                StartTerminalProgressBar();
                if (activity.Type == PublishingActivityTypes.PublishComplete)
                {
                    publishingActivity = activity;
                    break;
                }
                else if (activity.Type == PublishingActivityTypes.Step)
                {
                    if (!steps.TryGetValue(activity.Data.Id, out var stepInfo))
                    {
                        var title = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                        stepInfo = new StepInfo
                        {
                            Id = activity.Data.Id,
                            Title = title,
                            Number = stepCounter++,
                            StartTime = DateTime.UtcNow,
                            CompletionState = activity.Data.CompletionState,
                            ParentStepId = activity.Data.ParentStepId,
                            HierarchyLevel = activity.Data.HierarchyLevel ?? 0
                        };

                        steps[activity.Data.Id] = stepInfo;
                        // Use the stable step Id for logger state tracking (prevents duplicate counting when titles repeat)
                        logger.StartTask(stepInfo.Id, stepInfo.Title, $"Starting {stepInfo.Title}...");
                    }
                    else if (IsCompletionStateComplete(activity.Data.CompletionState))
                    {
                        stepInfo.ParentStepId ??= activity.Data.ParentStepId;
                        stepInfo.HierarchyLevel = activity.Data.HierarchyLevel ?? stepInfo.HierarchyLevel;
                        stepInfo.CompletionState = activity.Data.CompletionState;
                        stepInfo.CompletionText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                        stepInfo.EndTime = DateTime.UtcNow;

                        // A task that never completed must not keep its status on the spinner row after its step finished.
                        foreach (var taskId in stepInfo.Tasks.Keys)
                        {
                            logger.ClearTaskStatus(taskId);
                        }

                        if (IsCompletionStateError(stepInfo.CompletionState))
                        {
                            logger.Failure(stepInfo.Id, stepInfo.CompletionText);
                        }
                        else if (IsCompletionStateWarning(stepInfo.CompletionState))
                        {
                            logger.Warning(stepInfo.Id, stepInfo.CompletionText);
                        }
                        else
                        {
                            logger.Success(stepInfo.Id, stepInfo.CompletionText);
                        }
                    }
                }
                else if (activity.Type == PublishingActivityTypes.Prompt)
                {
                    await logger.StopSpinnerAsync();
                    await HandlePromptActivityAsync(activity, backchannel, cancellationToken);
                    logger.StartSpinner();
                }
                else if (activity.Type == PublishingActivityTypes.Log)
                {
                    // Log activity - display through logger based on log level
                    var stepId = activity.Data.StepId;
                    if (stepId != null && steps.TryGetValue(stepId, out var stepInfo))
                    {
                        var (parsedLogLevel, logPrefix) = ParseLogLevel(activity.Data.LogLevel);
                        var message = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);

                        var prefixedMessage = $"[[{logPrefix}]] {message}";

                        switch (parsedLogLevel)
                        {
                            case LogLevel.Error:
                            case LogLevel.Critical:
                                logger.Failure(stepInfo.Id, prefixedMessage);
                                break;
                            case LogLevel.Warning:
                                logger.Warning(stepInfo.Id, prefixedMessage);
                                break;
                            case LogLevel.Debug:
                            case LogLevel.Trace:
                                logger.Info(stepInfo.Id, prefixedMessage, dim: true);
                                break;
                            case LogLevel.Information:
                            default:
                                logger.Info(stepInfo.Id, prefixedMessage);
                                break;
                        }
                    }
                }
                else
                {
                    var stepId = activity.Data.StepId;
                    Debug.Assert(stepId != null, "Activity data should have a StepId for task activities.");

                    if (!steps.TryGetValue(stepId, out var stepInfo))
                    {
                        throw new InvalidOperationException($"Step '{stepId}' not found for task '{activity.Data.Id}'");
                    }

                    var tasks = stepInfo.Tasks;

                    if (!tasks.TryGetValue(activity.Data.Id, out var task))
                    {
                        var statusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                        task = new TaskInfo
                        {
                            Id = activity.Data.Id,
                            StatusText = statusText,
                            StartTime = DateTime.UtcNow,
                            CompletionState = activity.Data.CompletionState
                        };

                        tasks[activity.Data.Id] = task;
                        logger.Progress(stepInfo.Id, statusText);
                    }

                    var updatedStatusText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
                    var statusTextChanged = !string.Equals(task.StatusText, updatedStatusText, StringComparison.Ordinal);
                    task.StatusText = updatedStatusText;
                    task.CompletionState = activity.Data.CompletionState;

                    if (IsCompletionStateComplete(activity.Data.CompletionState))
                    {
                        logger.ClearTaskStatus(task.Id);

                        task.CompletionMessage = !string.IsNullOrEmpty(activity.Data.CompletionMessage)
                            ? ConvertTextWithMarkdownFlag(activity.Data.CompletionMessage, activity.Data)
                            : null;

                        var duration = DateTime.UtcNow - task.StartTime;
                        var durationStr = $"({duration.TotalSeconds:F1}s)";

                        var message = !string.IsNullOrEmpty(task.CompletionMessage)
                            ? $"{task.CompletionMessage} {durationStr}"
                            : $"{task.StatusText} {durationStr}";

                        if (IsCompletionStateError(task.CompletionState))
                        {
                            logger.Failure(stepInfo.Id, message);
                        }
                        else if (IsCompletionStateWarning(task.CompletionState))
                        {
                            logger.Warning(stepInfo.Id, message);
                        }
                        else
                        {
                            logger.Success(stepInfo.Id, message);
                        }

                        // If this task caused the step to fail, record a candidate failure reason if not already set.
                        if (IsCompletionStateError(task.CompletionState) && string.IsNullOrEmpty(stepInfo.FailureReason))
                        {
                            stepInfo.FailureReason = task.CompletionMessage ?? task.StatusText;
                        }
                    }
                    else if (statusTextChanged)
                    {
                        logger.UpdateTaskStatus(stepInfo.Id, task.Id, task.StatusText);
                    }
                }
            }

            if (publishingActivity is not null)
            {
                var hasErrors = IsCompletionStateError(publishingActivity.Data.CompletionState);
                var hasWarnings = IsCompletionStateWarning(publishingActivity.Data.CompletionState);
                // Determine first failed step (if any) for failure detail.
                string? failedStepTitle = null;
                string? failedStepMessage = null;
                if (hasErrors)
                {
                    var failedStep = steps.Values.FirstOrDefault(s => IsCompletionStateError(s.CompletionState));
                    if (failedStep is not null)
                    {
                        failedStepTitle = failedStep.Title;
                        failedStepMessage = failedStep.FailureReason ?? failedStep.CompletionText;
                    }
                }

                // Build duration breakdown, ordered by step sequence
                var now = DateTime.UtcNow;
                var earliestStartTime = steps.Count > 0
                    ? steps.Values.Min(s => s.StartTime)
                    : now;
                var durationRecords = steps.Values.Select(s =>
                {
                    var end = s.EndTime ?? now;
                    var state = s.CompletionState switch
                    {
                        var cs when IsCompletionStateError(cs) => ConsoleActivityLogger.ActivityState.Failure,
                        var cs when IsCompletionStateWarning(cs) => ConsoleActivityLogger.ActivityState.Warning,
                        var cs when cs == CompletionStates.Completed => ConsoleActivityLogger.ActivityState.Success,
                        _ => ConsoleActivityLogger.ActivityState.InProgress
                    };
                    return new ConsoleActivityLogger.StepDurationRecord(
                        s.Id,
                        s.Title,
                        state,
                        end - s.StartTime,
                        s.FailureReason,
                        s.ParentStepId,
                        s.HierarchyLevel,
                        s.Number,
                        s.StartTime - earliestStartTime,
                        end - earliestStartTime);
                })
                .OrderBy(r => r.Sequence)
                .ToList();
                logger.SetStepDurations(durationRecords);

                // Provide final result to logger and print its structured summary.
                // Pass the pipeline summary if available for successful pipelines
                var pipelineSummary = !hasErrors ? publishingActivity.Data.PipelineSummary : null;
                logger.SetFinalResult(!hasErrors, pipelineSummary);
                logger.WriteSummary();

                // Visual bell
                Console.Write("\a");
                Console.Out.Flush();
                return !hasErrors;
            }

            return true;
        }
        finally
        {
            await logger.StopSpinnerAsync();
        }
    }

    private static string BuildPromptText(PublishingPromptInput input, int inputCount, string statusText, PublishingActivityData activityData)
    {
        if (inputCount > 1)
        {
            // Multi-input: just show the label with markdown conversion
            var labelText = ConvertTextWithMarkdownFlag($"{input.Label}: ", activityData);
            return labelText;
        }

        // Single-input: show both StatusText and Label
        var header = statusText ?? string.Empty;
        var label = input.Label ?? string.Empty;

        // If StatusText equals Label (case-insensitive), show only the label once
        if (header.Equals(label, StringComparison.OrdinalIgnoreCase))
        {
            return $"[bold]{ConvertTextWithMarkdownFlag(label, activityData)}[/]";
        }

        // Show StatusText as header (converted from markdown), then Label on new line
        var convertedHeader = ConvertTextWithMarkdownFlag(header, activityData);
        var convertedLabel = ConvertTextWithMarkdownFlag(label, activityData);
        return $"[bold]{convertedHeader}[/]\n{convertedLabel}: ";
    }

    private async Task HandlePromptActivityAsync(PublishingActivity activity, IAppHostCliBackchannel backchannel, CancellationToken cancellationToken)
    {
        if (activity.Data.IsComplete)
        {
            // Prompt is already completed, nothing to do
            return;
        }

        // Check if we have input information
        if (activity.Data.Inputs is not { Count: > 0 } inputs)
        {
            throw new InvalidOperationException("Prompt provided without input data.");
        }

        // Check for validation errors. If there are errors then this isn't the first time the user has been prompted.
        var hasValidationErrors = inputs.Any(input => input.ValidationErrors is { Count: > 0 });

        // For multiple inputs, display the activity status text as a header.
        // Don't display if there are validation errors. Validation errors means the header has already been displayed.
        if (!hasValidationErrors && inputs.Count > 1)
        {
            var headerText = ConvertTextWithMarkdownFlag(activity.Data.StatusText, activity.Data);
            AnsiConsole.MarkupLine($"[bold]{headerText}[/]");
        }

        // Handle multiple inputs
        var answers = new PublishingPromptInputAnswer[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];

            string? result;

            // Get prompt for input if there are no validation errors (first time we've asked)
            // or there are validation errors and this input has an error.
            if (!hasValidationErrors || input.ValidationErrors is { Count: > 0 })
            {
                // Build the prompt text based on number of inputs
                var promptText = BuildPromptText(input, inputs.Count, activity.Data.StatusText, activity.Data);

                result = await HandleSingleInputAsync(input, promptText, backchannel, activity.Data.Id, cancellationToken);
            }
            else
            {
                result = input.Value;
            }

            answers[i] = new PublishingPromptInputAnswer
            {
                Name = input.Name,
                Value = result
            };
        }

        // Send all results as an array
        await backchannel.CompletePromptResponseAsync(activity.Data.Id, answers, cancellationToken);
    }

    private async Task<string?> HandleSingleInputAsync(PublishingPromptInput input, string promptText, IAppHostCliBackchannel backchannel, string interactionId, CancellationToken cancellationToken)
    {
        // The wire format uses hyphens (e.g. "secret-text") but the enum uses PascalCase (SecretText).
        var normalizedType = input.InputType.Replace("-", "", StringComparison.Ordinal);
        if (!Enum.TryParse<InputType>(normalizedType, ignoreCase: true, out var inputType))
        {
            throw new InvalidOperationException($"Unsupported input type: {input.InputType}");
        }

        // Display any validation errors.
        if (input.ValidationErrors is { Count: > 0 } errors)
        {
            foreach (var error in errors)
            {
                InteractionService.DisplayError(error);
            }
        }

        var result = inputType switch
        {
            InputType.Text => await InteractionService.PromptForStringAsync(
                promptText,
                binding: CreateInputDefaultBinding(input, input.Value),
                required: input.Required,
                cancellationToken: cancellationToken),

            InputType.SecretText => await InteractionService.PromptForStringAsync(
                promptText,
                binding: CreateInputDefaultBinding(input, input.Value),
                isSecret: true,
                required: input.Required,
                cancellationToken: cancellationToken),

            InputType.Choice => await HandleSelectInputAsync(input, promptText, cancellationToken),

            InputType.Boolean => (await InteractionService.PromptConfirmAsync(promptText, binding: CreateInputDefaultBinding(input, ParseBooleanValue(input.Value)), cancellationToken: cancellationToken)).ToString().ToLowerInvariant(),

            InputType.Number => await HandleNumberInputAsync(input, promptText, cancellationToken),

            InputType.File => await HandleFileInputAsync(input, promptText, backchannel, interactionId, cancellationToken),

            _ => throw new InvalidOperationException($"Unsupported input type: {input.InputType}"),
        };

        return result;
    }

    // When no prompt can be shown (for example playground mode with stdout redirected, or an
    // extension that hands secret prompts to such a console), prompts answer with the input's
    // default. If the AppHost rejected the previous answer it sends the input back with validation
    // errors, and answering with the same value again would loop forever. Keep the value as an
    // interactive prefill only, so whichever service answers reports the prompt can't be shown.
    internal static PromptBinding<T> CreateInputDefaultBinding<T>(PublishingPromptInput input, T defaultValue) =>
        input.ValidationErrors is { Count: > 0 }
            ? PromptBinding.CreateInteractiveDefault(defaultValue)
            : PromptBinding.CreateDefault(defaultValue);

    private async Task<string?> HandleSelectInputAsync(PublishingPromptInput input, string promptText, CancellationToken cancellationToken)
    {
        if (input.Options is null || input.Options.Count == 0)
        {
            return await InteractionService.PromptForStringAsync(promptText, binding: CreateInputDefaultBinding(input, input.Value), required: input.Required, cancellationToken: cancellationToken);
        }

        // If AllowCustomChoice is enabled then add an "Other" option to the list.
        // CLI doesn't support custom values directly in selection prompts. Instead an "Other" option is added.
        // If "Other" is selected then the user is prompted to enter a custom value as text.
        var options = input.Options.ToList();
        if (input.AllowCustomChoice)
        {
            options.Add(KeyValuePair.Create(CustomChoiceValue, InteractionServiceStrings.CustomChoiceLabel));
        }

        // For Choice inputs, we can't directly set a default in PromptForSelectionAsync,
        // but we can reorder the options to put the default first or use a different approach
        var (value, displayText) = await InteractionService.PromptForSelectionAsync(
            promptText,
            options,
            choice => choice.Value.EscapeMarkup(),
            cancellationToken: cancellationToken);

        if (value == CustomChoiceValue)
        {
            return await InteractionService.PromptForStringAsync(promptText, binding: CreateInputDefaultBinding(input, input.Value), required: input.Required, cancellationToken: cancellationToken);
        }

        AnsiConsole.MarkupLine($"{promptText} {displayText.EscapeMarkup()}");

        return value;
    }

    private async Task<string?> HandleNumberInputAsync(PublishingPromptInput input, string promptText, CancellationToken cancellationToken)
    {
        static ValidationResult Validator(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !double.TryParse(value, out _))
            {
                return ValidationResult.Error("Please enter a valid number.");
            }

            return ValidationResult.Success();
        }

        return await InteractionService.PromptForStringAsync(
            promptText,
            binding: CreateInputDefaultBinding(input, input.Value),
            validator: Validator,
            required: input.Required,
            cancellationToken: cancellationToken);
    }

    private async Task<string?> HandleFileInputAsync(PublishingPromptInput input, string promptText, IAppHostCliBackchannel backchannel, string interactionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(input.Name))
        {
            throw new InvalidOperationException("File prompt input is missing a name.");
        }
        var inputName = input.Name;

        ValidationResult Validator(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return ValidationResult.Success();
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return ValidationResult.Error("Please enter a valid file path.");
            }

            if (!File.Exists(fullPath))
            {
                return ValidationResult.Error("File does not exist.");
            }

            if (input.MaxFileSize is { } maxSize)
            {
                var fileInfo = new FileInfo(fullPath);
                if (fileInfo.Length > maxSize)
                {
                    return ValidationResult.Error($"'{Path.GetFileName(fullPath)}' exceeds the maximum size of {FormatHelpers.FormatFileSize(maxSize)}.");
                }
            }

            if (!string.IsNullOrEmpty(input.FileFilter))
            {
                var fileName = Path.GetFileName(fullPath);
                var filters = input.FileFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                // Only validate against extension filters (e.g. ".pem", ".tar.gz"), skip MIME type patterns (e.g. "image/*").
                var extensionFilters = filters.Where(f => f.StartsWith('.'));
                if (extensionFilters.Any() && !extensionFilters.Any(f => fileName.EndsWith(f, StringComparison.OrdinalIgnoreCase)))
                {
                    return ValidationResult.Error($"'{Path.GetFileName(fullPath)}' does not match the accepted file types ({input.FileFilter}).");
                }
            }

            return ValidationResult.Success();
        }

        if (input.AllowMultipleFiles)
        {
            // Prompt for files repeatedly until the user provides an empty value.
            var filePaths = new List<string>();

            while (true)
            {
                var filePrompt = filePaths.Count == 0
                    ? promptText
                    : $"{promptText} (enter to finish)";

                var value = await InteractionService.PromptForFilePathAsync(
                    filePrompt,
                    validator: Validator,
                    required: filePaths.Count == 0 && input.Required,
                    cancellationToken: cancellationToken);

                if (string.IsNullOrWhiteSpace(value))
                {
                    break;
                }

                filePaths.Add(Path.GetFullPath(value));
            }

            return await UploadFilesAsync(filePaths, backchannel, interactionId, inputName, cancellationToken);
        }

        var singleValue = await InteractionService.PromptForFilePathAsync(
            promptText,
            binding: CreateInputDefaultBinding(input, input.Value),
            validator: Validator,
            required: input.Required,
            cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(singleValue))
        {
            return string.Empty;
        }

        return await UploadFilesAsync([Path.GetFullPath(singleValue)], backchannel, interactionId, inputName, cancellationToken);
    }

    private static async Task<string> UploadFilesAsync(List<string> filePaths, IAppHostCliBackchannel backchannel, string interactionId, string inputName, CancellationToken cancellationToken)
    {
        if (filePaths.Count == 0)
        {
            return string.Empty;
        }
        if (!int.TryParse(interactionId, CultureInfo.InvariantCulture, out var interactionIdValue))
        {
            throw new InvalidOperationException($"Prompt ID '{interactionId}' is not a valid interaction ID.");
        }

        var fileRefs = new List<FileReferenceDto>(filePaths.Count);

        foreach (var filePath in filePaths)
        {
            var fullPath = Path.GetFullPath(filePath);
            var fileName = Path.GetFileName(fullPath);

            // Upload the file to the AppHost and collect the reference.
            // Matching the same format the dashboard uses: [{"Id":"...","Name":"..."}]
            var uploadResponse = await backchannel.UploadFileAsync(fullPath, fileName, interactionIdValue, inputName, cancellationToken);
            fileRefs.Add(new FileReferenceDto { Id = uploadResponse.FileId, Name = fileName });
        }

        return JsonSerializer.Serialize(fileRefs.ToArray(), BackchannelJsonSerializerContext.Default.FileReferenceDtoArray);
    }

    private static bool ParseBooleanValue(string? value)
    {
        return bool.TryParse(value, out var result) && result;
    }

    private static (LogLevel Level, string Prefix) ParseLogLevel(string? logLevel) => logLevel?.ToUpperInvariant() switch
    {
        "TRACE" => (LogLevel.Trace, "TRC"),
        "DEBUG" => (LogLevel.Debug, "DBG"),
        "INFORMATION" or "INFO" => (LogLevel.Information, "INF"),
        "WARNING" or "WARN" => (LogLevel.Warning, "WRN"),
        "ERROR" => (LogLevel.Error, "ERR"),
        "CRITICAL" => (LogLevel.Critical, "CRT"),
        null or _ => (LogLevel.Information, "INF")
    };

    private class StepInfo
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int Number { get; set; }
        public string? ParentStepId { get; set; }
        public int HierarchyLevel { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public string CompletionState { get; set; } = CompletionStates.InProgress;
        public string CompletionText { get; set; } = string.Empty;
        public string? FailureReason { get; set; }
        public Dictionary<string, TaskInfo> Tasks { get; } = [];
    }

    private class TaskInfo
    {
        public string Id { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
        public DateTime StartTime { get; set; }
        public string CompletionState { get; set; } = CompletionStates.InProgress;
        public string? CompletionMessage { get; set; }
    }

    // Removed legacy PublishingOutputRenderer and ProgressContextInfo (spinner & step coloring now handled by ConsoleActivityLogger).

    /// <summary>
    /// Starts the terminal infinite progress bar.
    /// </summary>
    private void StartTerminalProgressBar()
    {
        // Skip terminal progress bar in non-interactive environments
        if (!_hostEnvironment.SupportsInteractiveOutput)
        {
            return;
        }
        _terminalProgressBarStarted = true;
        Console.Write("\u001b]9;4;3\u001b\\");
    }

    /// <summary>
    /// Stops the terminal progress bar.
    /// </summary>
    private void StopTerminalProgressBar()
    {
        if (!_terminalProgressBarStarted)
        {
            return;
        }
        _terminalProgressBarStarted = false;
        Console.Write("\u001b]9;4;0\u001b\\");
    }
}
