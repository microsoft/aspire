// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTS001 // ProjectLaunchDefaultsAnnotation is experimental.
#pragma warning disable ASPIRERESOURCELIFECYCLE001 // Lifecycle-command overrides and application-state sources are experimental.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApplicationModel;

internal static class CommandsConfigurationExtensions
{
    private const string BuildLogPrefix = "[build] ";

    // The lifecycle-command overrides that each resource had when its lifecycle commands were created. An override
    // added later has no effect, so publication reports it (see ReportLateLifecycleCommandOverrides).
    private static readonly ConditionalWeakTable<IResource, AppliedLifecycleCommandOverrides> s_appliedOverrides = new();

    internal static void AddLifeCycleCommands(this IResource resource)
    {
        if (resource.TryGetLastAnnotation<ExcludeLifecycleCommandsAnnotation>(out _))
        {
            return;
        }

        var overrides = resource.Annotations.OfType<ResourceLifecycleCommandOverrideAnnotation>().ToArray();
        ValidateApplicationStateSourceOverrides(resource, overrides);
        s_appliedOverrides.AddOrUpdate(resource, new AppliedLifecycleCommandOverrides(overrides));

        AddLifecycleCommand(resource, overrides, new ResourceCommandAnnotation(
            name: KnownResourceCommands.StartCommand,
            displayName: CommandStrings.StartName,
            executeCommand: async context =>
            {
                var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();

                await orchestrator.StartResourceAsync(context.ResourceName, context.CancellationToken).ConfigureAwait(false);
                return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStarted, resource.GetResolvedDisplayResourceName(context.ResourceName)) };
            },
            updateState: context =>
            {
                var state = context.ResourceSnapshot.State?.Text;
                if (IsStarting(state) || IsBuilding(state) || IsRuntimeUnhealthy(state) || HasNoState(state))
                {
                    return ResourceCommandState.Disabled;
                }
                else if (IsStopped(state) || IsWaiting(state))
                {
                    return ResourceCommandState.Enabled;
                }
                else
                {
                    return ResourceCommandState.Hidden;
                }
            },
            displayDescription: CommandStrings.StartDescription,
            arguments: null,
            confirmationMessage: null,
            iconName: "Play",
            iconVariant: IconVariant.Filled,
            isHighlighted: true));

        AddLifecycleCommand(resource, overrides, new ResourceCommandAnnotation(
            name: KnownResourceCommands.StopCommand,
            displayName: CommandStrings.StopName,
            executeCommand: async context =>
            {
                var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();
                var displayName = resource.GetResolvedDisplayResourceName(context.ResourceName);

                ResourceStopResult result;
                try
                {
                    result = await orchestrator.StopResourceAsync(context.ResourceName, context.CancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return new ExecuteCommandResult { Success = false, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStopTimedOut, displayName) };
                }

                return result.Status switch
                {
                    ResourceStopStatus.StartCanceled => new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStartCanceled, displayName) },
                    ResourceStopStatus.NotRunning => new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceNotRunning, displayName) },
                    // The start continues once the values are set, so the Stop didn't do what was asked. The CLI and MCP
                    // show a failure's message, which tells the caller what the resource is waiting for.
                    ResourceStopStatus.WaitingForParameters => CreateWaitingForParametersResult(displayName, result.UnresolvedParameters),
                    _ => new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStopped, displayName) }
                };
            },
            updateState: context =>
            {
                var state = context.ResourceSnapshot.State?.Text;
                if (IsStopping(state))
                {
                    return ResourceCommandState.Disabled;
                }
                // A waiting resource hasn't been launched yet: Stop cancels its start.
                else if (IsWaiting(state) || !IsStopped(state) && !IsStarting(state) && !IsBuilding(state) && !IsRuntimeUnhealthy(state) && !HasNoState(state))
                {
                    return ResourceCommandState.Enabled;
                }
                else
                {
                    return ResourceCommandState.Hidden;
                }
            },
            displayDescription: CommandStrings.StopDescription,
            arguments: null,
            confirmationMessage: null,
            iconName: "Stop",
            iconVariant: IconVariant.Filled,
            isHighlighted: true));

        // Use a more detailed description for .NET projects to help AI understand
        // that source code changes won't take effect until rebuilding the project.
        var restartDescription = resource.HasAnnotationOfType<ProjectLaunchDefaultsAnnotation>()
            ? CommandStrings.RestartProjectDescription
            : CommandStrings.RestartDescription;

        AddLifecycleCommand(resource, overrides, new ResourceCommandAnnotation(
            name: KnownResourceCommands.RestartCommand,
            displayName: CommandStrings.RestartName,
            executeCommand: async context =>
            {
                var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();
                var cancellationToken = GetCommandCancellationToken(context, resource);
                var displayName = resource.GetResolvedDisplayResourceName(context.ResourceName);

                ResourceStopResult stopResult;
                try
                {
                    stopResult = await orchestrator.StopResourceAsync(context.ResourceName, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return new ExecuteCommandResult { Success = false, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStopTimedOut, displayName) };
                }

                // A start that waits for parameter values holds the instance, so a new start would wait behind it.
                if (stopResult.Status == ResourceStopStatus.WaitingForParameters)
                {
                    return CreateWaitingForParametersResult(displayName, stopResult.UnresolvedParameters);
                }

                await orchestrator.StartResourceAsync(context.ResourceName, cancellationToken).ConfigureAwait(false);
                return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceRestarted, displayName) };
            },
            updateState: context =>
            {
                var state = context.ResourceSnapshot.State?.Text;
                if (IsStarting(state) || IsStopping(state) || IsStopped(state) || IsWaiting(state) || IsBuilding(state) || IsRuntimeUnhealthy(state) || HasNoState(state))
                {
                    return ResourceCommandState.Disabled;
                }
                else
                {
                    return ResourceCommandState.Enabled;
                }
            },
            displayDescription: restartDescription,
            arguments: null,
            confirmationMessage: null,
            iconName: "ArrowCounterclockwise",
            iconVariant: IconVariant.Regular,
            isHighlighted: false));

        if (resource.HasAnnotationOfType<ProjectLaunchDefaultsAnnotation>())
        {
            AddRebuildCommand(resource, overrides);
        }

        // Treat "Unknown" as stopped so the command to start the resource is available when "Unknown".
        // There is a situation where a container can be stopped with this state: https://github.com/microsoft/aspire/issues/5977
        static bool IsStopped(string? state) => KnownResourceStates.TerminalStates.Contains(state) || state == KnownResourceStates.NotStarted || state == "Unknown";
        static bool IsStopping(string? state) => state == KnownResourceStates.Stopping;
        static bool IsStarting(string? state) => state == KnownResourceStates.Starting || state == KnownResourceStates.UnresolvedParameters;
        static bool IsWaiting(string? state) => state == KnownResourceStates.Waiting;
        static bool IsBuilding(string? state) => state == KnownResourceStates.Building;
        static bool IsRuntimeUnhealthy(string? state) => state == KnownResourceStates.RuntimeUnhealthy;
        static bool HasNoState(string? state) => string.IsNullOrEmpty(state);
    }

    private static void AddRebuildCommand(IResource projectResource, ResourceLifecycleCommandOverrideAnnotation[] overrides)
    {
        // When a resource has replicas, the command framework invokes the handler
        // once per replica in parallel. We use a shared task so only a single build
        // runs and every replica handler awaits the same result.
        Task<ExecuteCommandResult>? activeRebuildTask = null;
        var rebuildLock = new object();

        AddLifecycleCommand(projectResource, overrides, new ResourceCommandAnnotation(
            name: KnownResourceCommands.RebuildCommand,
            displayName: CommandStrings.RebuildName,
            executeCommand: context =>
            {
                lock (rebuildLock)
                {
                    activeRebuildTask ??= ExecuteRebuildAndResetAsync(context);
                    return activeRebuildTask;
                }
            },
            updateState: context =>
            {
                var state = context.ResourceSnapshot.State?.Text;
                return state is not null && KnownResourceStates.BuildableStates.Contains(state)
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Disabled;
            },
            displayDescription: CommandStrings.RebuildDescription,
            arguments: null,
            confirmationMessage: null,
            iconName: "ArrowSync",
            iconVariant: IconVariant.Regular,
            isHighlighted: false));

        async Task<ExecuteCommandResult> ExecuteRebuildAndResetAsync(ExecuteCommandContext context)
        {
            try
            {
                return await ExecuteRebuildAsync(context, projectResource).ConfigureAwait(false);
            }
            finally
            {
                lock (rebuildLock)
                {
                    activeRebuildTask = null;
                }
            }
        }
    }

    private static ExecuteCommandResult CreateWaitingForParametersResult(string displayName, IReadOnlyList<string> unresolvedParameters) =>
        new()
        {
            Success = false,
            Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceWaitingForParameters, displayName, string.Join(", ", unresolvedParameters))
        };

    private static void AddLifecycleCommand(IResource resource, ResourceLifecycleCommandOverrideAnnotation[] overrides, ResourceCommandAnnotation command)
    {
        // Overrides compose in annotation order, so independent integrations can each wrap the command they receive.
        foreach (var lifecycleOverride in overrides)
        {
            if (!string.Equals(lifecycleOverride.CommandName, command.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var replacement = lifecycleOverride.Factory(command);
            if (replacement is null || !string.Equals(replacement.Name, command.Name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"A {nameof(ResourceLifecycleCommandOverrideAnnotation)} for the '{command.Name}' command of resource " +
                    $"'{resource.Name}' must return a command named '{command.Name}'.");
            }

            command = replacement;
        }

        resource.Annotations.Add(command);
    }

    private static void ValidateApplicationStateSourceOverrides(IResource resource, ResourceLifecycleCommandOverrideAnnotation[] overrides)
    {
        if (!resource.HasAnnotationOfType<ResourceApplicationStateAnnotation>())
        {
            return;
        }

        // The built-in commands decide from the published state, which an application-state source replaces with the
        // application's state. For example, an application that reports Finished while its process still runs would
        // hide Stop and enable a Start that deletes and recreates the process. The owner of the source must therefore
        // replace every lifecycle command that the resource gets.
        string[] requiredCommands = resource.HasAnnotationOfType<ProjectLaunchDefaultsAnnotation>()
            ? [KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand, KnownResourceCommands.RebuildCommand]
            : [KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand];
        var missingCommands = requiredCommands
            .Where(commandName => !overrides.Any(o => string.Equals(o.CommandName, commandName, StringComparison.Ordinal)))
            .ToArray();
        if (missingCommands.Length > 0)
        {
            throw new DistributedApplicationException(
                $"Resource '{resource.Name}' reports its state with a {nameof(ResourceApplicationStateAnnotation)}, so it " +
                $"must replace the built-in lifecycle commands, but it has no {nameof(ResourceLifecycleCommandOverrideAnnotation)} " +
                $"for these commands: {string.Join(", ", missingCommands)}.");
        }
    }

    /// <summary>
    /// Logs a warning for each lifecycle-command override that was added after the resource's lifecycle commands were
    /// created, once per resource and command.
    /// </summary>
    internal static void ReportLateLifecycleCommandOverrides(IResource resource, ILogger logger)
    {
        if (!s_appliedOverrides.TryGetValue(resource, out var appliedOverrides))
        {
            return;
        }

        foreach (var lifecycleOverride in resource.Annotations.OfType<ResourceLifecycleCommandOverrideAnnotation>())
        {
            if (appliedOverrides.ShouldReport(lifecycleOverride))
            {
                logger.LogWarning(
                    "The lifecycle-command override for the '{CommandName}' command of resource '{ResourceName}' was added " +
                    "after Aspire created the resource's lifecycle commands, so it has no effect. Add lifecycle-command " +
                    "overrides before the application starts.",
                    lifecycleOverride.CommandName,
                    resource.Name);
            }
        }
    }

    private static async Task<ExecuteCommandResult> ExecuteRebuildAsync(ExecuteCommandContext context, IResource projectResource)
    {
        var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();
        var resourceNotificationService = context.Services.GetRequiredService<ResourceNotificationService>();
        var loggerService = context.Services.GetRequiredService<ResourceLoggerService>();
        var model = context.Services.GetRequiredService<DistributedApplicationModel>();
        var cancellationToken = GetCommandCancellationToken(context, projectResource);

        var rebuilderResource = model.Resources.OfType<ProjectRebuilderResource>().FirstOrDefault(r => r.Parent == projectResource);
        if (rebuilderResource is null)
        {
            return new ExecuteCommandResult { Success = false, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.RebuilderResourceNotFound, projectResource.Name) };
        }

        var mainLogger = loggerService.GetLogger(projectResource);
        var replicaNames = projectResource.GetResolvedResourceNames();
        using var buildOutput = new BuildOutputCollector();

        // Capture each replica's state before rebuild so we can restore inactive replicas.
        var preRebuildStates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in replicaNames)
        {
            if (resourceNotificationService.TryGetCurrentState(name, out var evt))
            {
                preRebuildStates[name] = evt.Snapshot.State?.Text;
            }
        }

        // Replicas waiting for dependencies or parameters are still in their startup pipeline.
        // They may not have a DCP executable yet, and stopping can wait for their blocked startup operation.
        var replicasToStop = replicaNames.Where(name =>
            !preRebuildStates.TryGetValue(name, out var state)
            || !IsWaitingForStartup(state));

        LogBuildInformation(mainLogger, buildOutput, "Stopping resource for rebuild...");
        await Task.WhenAll(replicasToStop.Select(name => orchestrator.StopResourceAsync(name, cancellationToken))).ConfigureAwait(false);

        // Keep startup-waiting replicas unchanged: leaving Waiting would unblock dependency checks,
        // and replacing UnresolvedParameters would discard the state restored when the parameter resolves.
        // The state each replica reached after stopping is captured in the same update that replaces it with
        // Building, so a terminal state published concurrently by the DCP watcher (e.g. Finished after Stopping)
        // is the one later restored.
        var postStopStates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in replicaNames)
        {
            await resourceNotificationService.PublishUpdateAsync(projectResource, name, s =>
            {
                postStopStates[name] = s.State?.Text;
                return IsWaitingForStartup(s.State?.Text)
                    ? s
                    : s with { State = new ResourceStateSnapshot(KnownResourceStates.Building, KnownResourceStateStyles.Info) };
            }).ConfigureAwait(false);
        }

        // Start forwarding logs from the rebuilder to the main resource's console.
        using var logCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var rebuilderInstanceName = rebuilderResource.GetResolvedResourceNames()[0];
        var logForwardTask = ForwardLogsAsync(loggerService, rebuilderInstanceName, mainLogger, buildOutput, logCts.Token);
        var logForwardingStopped = false;

        async Task<ExecuteCommandResult> FinishAsync(ExecuteCommandResult result)
        {
            if (!logForwardingStopped)
            {
                await StopLogForwardingAsync(logCts, logForwardTask).ConfigureAwait(false);
                logForwardingStopped = true;
            }

            return AttachBuildOutput(result, buildOutput.GetOutput());
        }

        try
        {
            int? exitCode = null;
            using var buildTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            buildTimeoutCts.CancelAfter(TimeSpan.FromMinutes(10));

            try
            {
                LogBuildInformation(mainLogger, buildOutput, "Building project...");
                await orchestrator.StartResourceAsync(rebuilderInstanceName, cancellationToken).ConfigureAwait(false);

                // StartResourceAsync publishes Starting before returning, replacing the previous
                // build's terminal snapshot. WatchAsync then replays either that state or the
                // new build's terminal state if it exited before this subscription.
                // The DCP watcher ignores late events from the deleted executable's UID.
                var terminalEvent = await resourceNotificationService.WaitForResourceAsync(rebuilderResource.Name,
                    evt => IsRebuildComplete(evt, rebuilderInstanceName),
                    buildTimeoutCts.Token).ConfigureAwait(false);

                if (terminalEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart)
                {
                    const string failureMessage = "Build failed to start.";
                    LogBuildError(mainLogger, buildOutput, failureMessage);
                    await resourceNotificationService.PublishUpdateAsync(projectResource, s => s with
                    {
                        State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)
                    }).ConfigureAwait(false);
                    return await FinishAsync(new ExecuteCommandResult { Success = false, Message = failureMessage }).ConfigureAwait(false);
                }

                exitCode = terminalEvent.Snapshot.ExitCode;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Build timed out.
                LogBuildError(mainLogger, buildOutput, "Build timed out.");

                await resourceNotificationService.PublishUpdateAsync(projectResource, s => s with
                {
                    State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)
                }).ConfigureAwait(false);
                return await FinishAsync(new ExecuteCommandResult { Success = false, Message = "Build timed out." }).ConfigureAwait(false);
            }

            if (exitCode == 0)
            {
                // Restart replicas that were Running or Starting before the rebuild.
                // Startup-waiting replicas will launch the freshly-built binary automatically
                // when their dependencies and parameters are ready.
                LogBuildInformation(mainLogger, buildOutput, "Build succeeded. Restarting resource...");
                foreach (var name in replicaNames)
                {
                    preRebuildStates.TryGetValue(name, out var priorState);
                    switch (GetReplicaActionAfterRebuild(preRebuildStates.ContainsKey(name), priorState))
                    {
                        case RebuildReplicaAction.LeaveWaiting:
                            LogBuildInformation(mainLogger, buildOutput, "Build succeeded. Resource will start with the updated binary when dependencies and parameters are ready.");
                            break;

                        case RebuildReplicaAction.Restart:
                            await resourceNotificationService.PublishUpdateAsync(projectResource, name, s => s with
                            {
                                State = new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info)
                            }).ConfigureAwait(false);

                            await orchestrator.StartResourceAsync(name, cancellationToken).ConfigureAwait(false);
                            break;

                        case RebuildReplicaAction.RestorePriorState:
                            // The replica was not running before the rebuild (e.g. it was stopped). Restore its
                            // state so it doesn't stay stuck in "Building", regardless of whether sibling replicas
                            // were restarted.
                            postStopStates.TryGetValue(name, out var postStopState);
                            var restoredState = GetRestoredStateAfterRebuild(priorState!, postStopState);
                            await resourceNotificationService.PublishUpdateAsync(projectResource, name,
                                s => RestoreIfStillBuilding(s, restoredState)).ConfigureAwait(false);
                            break;
                    }
                }

                return await FinishAsync(new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceRebuilt, projectResource.Name) }).ConfigureAwait(false);
            }
            else
            {
                var failureMessage = $"Build failed with exit code {exitCode}.";
                buildOutput.Append(failureMessage);
                mainLogger.LogError(BuildLogPrefix + "Build failed with exit code {ExitCode}.", exitCode);
                await resourceNotificationService.PublishUpdateAsync(projectResource, s => s with
                {
                    State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)
                }).ConfigureAwait(false);
                return await FinishAsync(new ExecuteCommandResult { Success = false, Message = failureMessage }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The command was cancelled (e.g. user navigated away or the dashboard closed).
            // The replicas were already stopped for the rebuild, so set them to Exited.
            LogBuildWarning(mainLogger, buildOutput, "Rebuild was cancelled.");
            await resourceNotificationService.PublishUpdateAsync(projectResource, s => s with
            {
                State = new ResourceStateSnapshot(KnownResourceStates.Finished, KnownResourceStateStyles.Info)
            }).ConfigureAwait(false);
            return await FinishAsync(new ExecuteCommandResult { Success = false, Message = "Rebuild was cancelled." }).ConfigureAwait(false);
        }
        finally
        {
            if (!logForwardingStopped)
            {
                await StopLogForwardingAsync(logCts, logForwardTask).ConfigureAwait(false);
            }
        }
    }

    private static bool IsWaitingForStartup(string? state) =>
        state == KnownResourceStates.Waiting || state == KnownResourceStates.UnresolvedParameters;

    // A replica that was starting (e.g. restarted by a previous rebuild moments ago) was stopped for this
    // rebuild just like a Running one, so it must be started again rather than restored to a stale state.
    // A freshly re-created DCP resource has no state text until DCP reports one, which also means it is starting.
    internal static bool ShouldRestartAfterRebuild(string? preRebuildState) =>
        preRebuildState == KnownResourceStates.Running
        || preRebuildState == KnownResourceStates.Starting
        || string.IsNullOrEmpty(preRebuildState);

    // Each replica is handled independently so a restarted sibling never prevents an inactive replica
    // from being restored out of "Building".
    internal static RebuildReplicaAction GetReplicaActionAfterRebuild(bool hasPreRebuildState, string? preRebuildState)
    {
        if (!hasPreRebuildState)
        {
            return RebuildReplicaAction.None;
        }

        if (IsWaitingForStartup(preRebuildState))
        {
            // Replicas normally share parameter dependencies and values, so a parameter-blocked replica
            // resuming during a running sibling's rebuild is not a realistic startup scenario. Different
            // waits would require custom per-invocation configuration rather than ordinary replica startup.
            return RebuildReplicaAction.LeaveWaiting;
        }

        return ShouldRestartAfterRebuild(preRebuildState)
            ? RebuildReplicaAction.Restart
            : RebuildReplicaAction.RestorePriorState;
    }

    // Prefer the terminal state a replica reached after being stopped for the rebuild over a transient
    // pre-rebuild state such as Stopping.
    internal static string GetRestoredStateAfterRebuild(string preRebuildState, string? postStopState) =>
        postStopState is not null && KnownResourceStates.TerminalStates.Contains(postStopState)
            ? postStopState
            : preRebuildState;

    // Only replace the Building state published by the rebuild. If the replica was started (or reached a new
    // state) while the build ran, its newer snapshot must not be overwritten with the pre-rebuild state.
    internal static CustomResourceSnapshot RestoreIfStillBuilding(CustomResourceSnapshot snapshot, string restoredState) =>
        snapshot.State?.Text == KnownResourceStates.Building
            ? snapshot with { State = new ResourceStateSnapshot(restoredState, KnownResourceStateStyles.Info) }
            : snapshot;

    internal enum RebuildReplicaAction
    {
        None,
        LeaveWaiting,
        Restart,
        RestorePriorState
    }

    internal static bool IsRebuildComplete(ResourceEvent resourceEvent, string rebuilderInstanceName)
    {
        var state = resourceEvent.Snapshot.State?.Text;
        return resourceEvent.ResourceId == rebuilderInstanceName &&
            (state == KnownResourceStates.FailedToStart ||
             (KnownResourceStates.TerminalStates.Contains(state) && resourceEvent.Snapshot.ExitCode is not null));
    }

    internal static CancellationToken GetCommandCancellationToken(ExecuteCommandContext context, IResource resource)
    {
        // When the dashboard initiates its own restart or rebuild, stopping its project closes
        // the connection that carries the command. That cancels context.CancellationToken before
        // the dashboard can be started again. Use the AppHost shutdown token so the command
        // survives this expected disconnect, but still stops when the AppHost shuts down.
        // Other resources leave the dashboard connected and retain request cancellation.
        if (string.Equals(resource.Name, KnownResourceNames.AspireDashboard, StringComparisons.ResourceName) &&
            resource.HasAnnotationOfType<ProjectLaunchDefaultsAnnotation>())
        {
            return context.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        }

        return context.CancellationToken;
    }

    private static ExecuteCommandResult AttachBuildOutput(ExecuteCommandResult result, string output)
    {
        if (result.Data is not null || string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        return new ExecuteCommandResult
        {
            Success = result.Success,
            Canceled = result.Canceled,
            Message = result.Message,
            Data = new CommandResultData
            {
                Value = output,
                Format = CommandResultFormat.Text
            }
        };
    }

    private static async Task StopLogForwardingAsync(CancellationTokenSource logCts, Task logForwardTask)
    {
        await logCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await logForwardTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelling the log forwarder.
        }
    }

    private static void LogBuildInformation(ILogger logger, BuildOutputCollector buildOutput, string message)
    {
        buildOutput.Append(message);
        logger.LogInformation(BuildLogPrefix + "{Message}", message);
    }

    private static void LogBuildWarning(ILogger logger, BuildOutputCollector buildOutput, string message)
    {
        buildOutput.Append(message);
        logger.LogWarning(BuildLogPrefix + "{Message}", message);
    }

    private static void LogBuildError(ILogger logger, BuildOutputCollector buildOutput, string message)
    {
        buildOutput.Append(message);
        logger.LogError(BuildLogPrefix + "{Message}", message);
    }

    private static async Task ForwardLogsAsync(ResourceLoggerService loggerService, string sourceResourceName, ILogger targetLogger, BuildOutputCollector buildOutput, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var batch in loggerService.WatchAsync(sourceResourceName).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var line in batch)
                {
                    buildOutput.Append(line.Content);

                    if (line.IsErrorMessage)
                    {
                        targetLogger.LogWarning(BuildLogPrefix + "{Content}", line.Content);
                    }
                    else
                    {
                        targetLogger.LogInformation(BuildLogPrefix + "{Content}", line.Content);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the log forwarding is cancelled.
        }
    }

    private sealed class BuildOutputCollector : IDisposable
    {
        private const int MaxBuildOutputLineCount = 10_000;

        private readonly object _lock = new();
        private readonly Queue<string> _lines = new();
        private int _droppedLineCount;

        public void Append(string content)
        {
            var lines = content
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');

            lock (_lock)
            {
                foreach (var line in lines)
                {
                    AppendLine(line);
                }
            }
        }

        private void AppendLine(string content)
        {
            if (_lines.Count == MaxBuildOutputLineCount)
            {
                _lines.Dequeue();
                _droppedLineCount++;
            }

            _lines.Enqueue(BuildLogPrefix + content);
        }

        public string GetOutput()
        {
            lock (_lock)
            {
                var builder = new StringBuilder();
                if (_droppedLineCount > 0)
                {
                    builder
                        .Append(BuildLogPrefix)
                        .Append("Output truncated to last ")
                        .Append(MaxBuildOutputLineCount)
                        .Append(" lines. ")
                        .Append(_droppedLineCount)
                        .AppendLine(" earlier lines omitted.");
                }

                foreach (var line in _lines)
                {
                    builder.AppendLine(line);
                }

                return builder.ToString().TrimEnd();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _lines.Clear();
                _droppedLineCount = 0;
            }
        }
    }

    private sealed class AppliedLifecycleCommandOverrides(ResourceLifecycleCommandOverrideAnnotation[] appliedOverrides)
    {
        private readonly HashSet<ResourceLifecycleCommandOverrideAnnotation> _appliedOverrides = new(appliedOverrides, ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _reportedCommandNames = new(StringComparer.Ordinal);

        public bool ShouldReport(ResourceLifecycleCommandOverrideAnnotation lifecycleOverride)
        {
            // Replicas publish concurrently, each under its own instance lock.
            lock (_reportedCommandNames)
            {
                return !_appliedOverrides.Contains(lifecycleOverride) && _reportedCommandNames.Add(lifecycleOverride.CommandName);
            }
        }
    }
}
