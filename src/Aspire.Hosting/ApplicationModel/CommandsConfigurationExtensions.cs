// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTS001 // ProjectLaunchDefaultsAnnotation is experimental.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Aspire.Hosting.Dcp.Model;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApplicationModel;

internal static class CommandsConfigurationExtensions
{
    private const string BuildLogPrefix = "[build] ";
    internal static void AddLifeCycleCommands(this IResource resource)
    {
        if (resource.TryGetLastAnnotation<ExcludeLifecycleCommandsAnnotation>(out _))
        {
            return;
        }

        resource.Annotations.Add(new ResourceCommandAnnotation(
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

        resource.Annotations.Add(new ResourceCommandAnnotation(
            name: KnownResourceCommands.StopCommand,
            displayName: CommandStrings.StopName,
            executeCommand: async context =>
            {
                var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();

                await orchestrator.StopResourceAsync(context.ResourceName, context.CancellationToken).ConfigureAwait(false);
                return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceStopped, resource.GetResolvedDisplayResourceName(context.ResourceName)) };
            },
            updateState: context =>
            {
                var state = context.ResourceSnapshot.State?.Text;
                if (IsStopping(state))
                {
                    return ResourceCommandState.Disabled;
                }
                else if (!IsStopped(state) && !IsStarting(state) && !IsWaiting(state) && !IsBuilding(state) && !IsRuntimeUnhealthy(state) && !HasNoState(state))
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

        resource.Annotations.Add(new ResourceCommandAnnotation(
            name: KnownResourceCommands.RestartCommand,
            displayName: CommandStrings.RestartName,
            executeCommand: async context =>
            {
                var orchestrator = context.Services.GetRequiredService<ApplicationOrchestrator>();
                var cancellationToken = GetCommandCancellationToken(context, resource);

                await orchestrator.StopResourceAsync(context.ResourceName, cancellationToken).ConfigureAwait(false);
                await orchestrator.StartResourceAsync(context.ResourceName, cancellationToken).ConfigureAwait(false);
                return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceRestarted, resource.GetResolvedDisplayResourceName(context.ResourceName)) };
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
            AddRebuildCommand(resource);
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

    private static void AddRebuildCommand(IResource projectResource)
    {
        // When a resource has replicas, the command framework invokes the handler
        // once per replica in parallel. We use a shared task so only a single build
        // runs and every replica handler awaits the same result.
        Task<ExecuteCommandResult>? activeRebuildTask = null;
        var rebuildLock = new object();

        projectResource.Annotations.Add(new ResourceCommandAnnotation(
            name: KnownResourceCommands.RebuildCommand,
            displayName: CommandStrings.RebuildName,
            executeCommand: context =>
            {
                lock (rebuildLock)
                {
                    if (activeRebuildTask is null or { IsCompleted: true })
                    {
                        activeRebuildTask = ExecuteRebuildAsync(context, projectResource);
                    }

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
        var preRebuildStates = replicaNames.ToDictionary(name => name, name => GetCurrentState(resourceNotificationService, name), StringComparer.Ordinal);

        // Replicas without a process aren't stopped: one that was never started may not have a DCP executable yet.
        // The same goes for replicas waiting for dependencies or parameters, which are still in their startup pipeline.
        // Stopping one of those can also wait for its blocked startup operation.
        var replicasToStop = replicaNames.Where(name => IsActiveForRebuild(preRebuildStates[name])).ToArray();
        if (replicasToStop.Length > 0)
        {
            LogBuildInformation(mainLogger, buildOutput, "Stopping resource for rebuild...");
        }

        // The snapshot of each replica when it was marked as Building.
        var postStopSnapshots = new ConcurrentDictionary<string, CustomResourceSnapshot>(StringComparer.Ordinal);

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

        async Task<ExecuteCommandResult> FailAsync(string failureMessage)
        {
            LogBuildError(mainLogger, buildOutput, failureMessage);
            await PublishUnsuccessfulStateAsync(new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)).ConfigureAwait(false);
            return await FinishAsync(new ExecuteCommandResult { Success = false, Message = failureMessage }).ConfigureAwait(false);
        }

        async Task PublishUnsuccessfulStateAsync(ResourceStateSnapshot unsuccessfulState)
        {
            foreach (var (name, postStopSnapshot) in postStopSnapshots)
            {
                await resourceNotificationService.PublishUpdateAsync(projectResource, name,
                    s => GetSnapshotAfterUnsuccessfulRebuild(s, preRebuildStates[name], postStopSnapshot, unsuccessfulState)).ConfigureAwait(false);
            }
        }

        // Marks the replica as Building right after its own stop, without waiting for slower siblings. It can be started
        // again in the meantime, and Building would hide that.
        async Task StopAndMarkAsBuildingAsync(string name)
        {
            if (replicasToStop.Contains(name))
            {
                await orchestrator.StopResourceAsync(name, cancellationToken).ConfigureAwait(false);
            }

            await resourceNotificationService.PublishUpdateAsync(projectResource, name, s =>
            {
                // Captured in the same update that replaces the state with Building, so a terminal state published
                // concurrently by the DCP watcher (e.g. Finished after Stopping) is the one later restored.
                postStopSnapshots[name] = s;
                return ShouldShowBuilding(preRebuildStates[name], s.State?.Text)
                    ? s with { State = new ResourceStateSnapshot(KnownResourceStates.Building, KnownResourceStateStyles.Info) }
                    : s;
            }).ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(replicaNames.Where(name => !IsWaitingForStartup(preRebuildStates[name])).Select(StopAndMarkAsBuildingAsync)).ConfigureAwait(false);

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
                    return await FailAsync("Build failed to start.").ConfigureAwait(false);
                }

                exitCode = terminalEvent.Snapshot.ExitCode;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return await FailAsync("Build timed out.").ConfigureAwait(false);
            }

            if (exitCode == 0)
            {
                var replicaActions = replicaNames
                    .Select(name => (Name: name, Action: GetReplicaActionAfterRebuild(preRebuildStates[name])))
                    .ToArray();

                // Restore first: the reported actions are based on the replicas' current states.
                await RestoreStoppedReplicasAsync(resourceNotificationService, projectResource, replicaActions, preRebuildStates, postStopSnapshots).ConfigureAwait(false);

                var reportedActions = GetReportedActions(resourceNotificationService, replicaActions, preRebuildStates);
                foreach (var message in GetRebuildSucceededMessages(reportedActions))
                {
                    LogBuildInformation(mainLogger, buildOutput, message);
                }

                await RestartReplicasAsync(orchestrator, resourceNotificationService, projectResource, replicaActions, postStopSnapshots, cancellationToken).ConfigureAwait(false);

                var successMessageFormat = RemainsStoppedAfterRebuild(reportedActions)
                    ? CommandStrings.ResourceRebuiltRemainsStopped
                    : CommandStrings.ResourceRebuilt;
                return await FinishAsync(new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, successMessageFormat, projectResource.Name) }).ConfigureAwait(false);
            }
            else
            {
                return await FailAsync($"Build failed with exit code {exitCode}.").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The command was cancelled (e.g. user navigated away or the dashboard closed).
            // The replicas that were stopped for the rebuild are not restarted, so set them to Finished.
            LogBuildWarning(mainLogger, buildOutput, "Rebuild was cancelled.");
            await PublishUnsuccessfulStateAsync(new ResourceStateSnapshot(KnownResourceStates.Finished, KnownResourceStateStyles.Info)).ConfigureAwait(false);
            return await FinishAsync(new ExecuteCommandResult { Success = false, Canceled = true, Message = "Rebuild was cancelled." }).ConfigureAwait(false);
        }
        catch
        {
            // E.g. DCP failed to start the rebuilder or a replica. Don't leave replicas in Building, where the dashboard
            // offers no way to recover them.
            await PublishUnsuccessfulStateAsync(new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!logForwardingStopped)
            {
                await StopLogForwardingAsync(logCts, logForwardTask).ConfigureAwait(false);
            }
        }
    }

    // Moves the replicas that stay stopped out of "Building", whether or not sibling replicas are restarted.
    private static async Task RestoreStoppedReplicasAsync(
        ResourceNotificationService resourceNotificationService,
        IResource projectResource,
        (string Name, RebuildReplicaAction Action)[] replicaActions,
        Dictionary<string, string?> preRebuildStates,
        ConcurrentDictionary<string, CustomResourceSnapshot> postStopSnapshots)
    {
        foreach (var (name, _) in replicaActions.Where(r => r.Action == RebuildReplicaAction.RestorePriorState))
        {
            var restoredState = GetRestoredStateAfterRebuild(preRebuildStates[name]!, postStopSnapshots[name].State?.Text);
            await resourceNotificationService.PublishUpdateAsync(projectResource, name,
                s => RestoreIfStillBuilding(s, restoredState)).ConfigureAwait(false);
        }
    }

    // A stopped or waiting replica can be started (e.g. by the start command) while the build runs, so only the
    // actions that still match the replicas' current states are reported.
    private static RebuildReplicaAction[] GetReportedActions(
        ResourceNotificationService resourceNotificationService,
        (string Name, RebuildReplicaAction Action)[] replicaActions,
        Dictionary<string, string?> preRebuildStates)
    {
        return replicaActions
            .Select(r => GetReportedActionAfterRebuild(r.Action, preRebuildStates[r.Name], GetCurrentState(resourceNotificationService, r.Name)))
            .ToArray();
    }

    // Skips a replica that was started again while the build ran and now waits for startup: it launches the new binary by
    // itself, and leaving Waiting would release its dependency wait.
    private static async Task RestartReplicasAsync(
        ApplicationOrchestrator orchestrator,
        ResourceNotificationService resourceNotificationService,
        IResource projectResource,
        (string Name, RebuildReplicaAction Action)[] replicaActions,
        ConcurrentDictionary<string, CustomResourceSnapshot> postStopSnapshots,
        CancellationToken cancellationToken)
    {
        foreach (var (name, _) in replicaActions.Where(r => r.Action == RebuildReplicaAction.Restart))
        {
            var isWaiting = false;
            await resourceNotificationService.PublishUpdateAsync(projectResource, name, s =>
            {
                isWaiting = IsWaitingForStartup(s.State?.Text);
                return isWaiting
                    ? s
                    : s with { State = new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info) };
            }).ConfigureAwait(false);

            if (!isWaiting)
            {
                await orchestrator.StartResourceAsync(name, cancellationToken).ConfigureAwait(false);

                // The replica is no longer stopped for the rebuild. If restarting a sibling fails, this one keeps its
                // state, even if it has already exited.
                postStopSnapshots.TryRemove(name, out _);
            }
        }
    }

    private static string? GetCurrentState(ResourceNotificationService resourceNotificationService, string replicaName) =>
        resourceNotificationService.TryGetCurrentState(replicaName, out var evt) ? evt.Snapshot.State?.Text : null;

    private static bool IsWaitingForStartup(string? state) =>
        state == KnownResourceStates.Waiting || state == KnownResourceStates.UnresolvedParameters;

    // A replica that was starting (e.g. restarted by a previous rebuild moments ago) was stopped for this
    // rebuild just like a Running one, so it must be started again rather than restored to a stale state.
    // A replica without a state is starting too: either nothing has been published for it yet, or its DCP resource was
    // just re-created and DCP hasn't reported a state.
    internal static bool ShouldRestartAfterRebuild(string? preRebuildState) =>
        preRebuildState == KnownResourceStates.Running
        || preRebuildState == KnownResourceStates.Starting
        || string.IsNullOrEmpty(preRebuildState);

    // Running and starting replicas are restarted, waiting ones launch the new binary by themselves once their
    // dependencies and parameters are ready, and stopped ones stay stopped. Each replica is handled independently so a
    // restarted sibling never prevents an inactive replica from being restored out of "Building".
    internal static RebuildReplicaAction GetReplicaActionAfterRebuild(string? preRebuildState)
    {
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

    // Whether stopping the replica for the rebuild may stop a live process. States known to have none are listed, rather
    // than the active ones, because an AppHost can publish a custom state (e.g. "Degraded") for a running project.
    internal static bool IsActiveForRebuild(string? preRebuildState) =>
        !(HasNoProcess(preRebuildState)
            || preRebuildState == KnownResourceStates.Building
            || IsWaitingForStartup(preRebuildState));

    // Keeps startup-waiting replicas unchanged: leaving Waiting would unblock dependency checks, and replacing
    // UnresolvedParameters would discard the state restored when the parameter resolves. Also keeps a replica that the
    // rebuild didn't stop, but that was started while its siblings were being stopped.
    internal static bool ShouldShowBuilding(string? preRebuildState, string? currentState) =>
        !IsWaitingForStartup(currentState)
        && (IsActiveForRebuild(preRebuildState) || !IsActiveForRebuild(currentState));

    // States of a replica that has no process. Terminated (killed by DCP) is passed through from DCP and isn't in
    // KnownResourceStates.TerminalStates. Unknown isn't listed: DCP lost track of the process, so it may still run.
    private static bool HasNoProcess(string? state) =>
        KnownResourceStates.TerminalStates.Contains(state)
        || state == KnownResourceStates.NotStarted
        || state == KnownResourceStates.RuntimeUnhealthy
        || state == ExecutableState.Terminated;

    // Corrects an action that would be reported wrongly. A replica that waits for startup now, even if it was started
    // while the build ran, will launch the new binary. "Remains stopped" needs the replica to be stopped both before and
    // after the rebuild: one in a custom state (e.g. "Degraded") may have been running until the rebuild stopped it.
    // The current state is checked, rather than whether "Building" was replaced, because the DCP watcher can publish the
    // stop's terminal state late, over "Building".
    internal static RebuildReplicaAction GetReportedActionAfterRebuild(RebuildReplicaAction action, string? preRebuildState, string? currentState) =>
        action switch
        {
            _ when IsWaitingForStartup(currentState) => RebuildReplicaAction.LeaveWaiting,
            RebuildReplicaAction.RestorePriorState when !WasStopped(preRebuildState) || !IsStoppedOrStopping(currentState) => RebuildReplicaAction.None,
            RebuildReplicaAction.LeaveWaiting => RebuildReplicaAction.None,
            _ => action
        };

    // The rebuild waits for a replica that is Stopping, so it is stopped even if its terminal state is still pending.
    private static bool IsStoppedOrStopping(string? state) => HasNoProcess(state) || state == KnownResourceStates.Stopping;

    // "Building" means that an earlier rebuild already stopped the replica.
    private static bool WasStopped(string? preRebuildState) =>
        IsStoppedOrStopping(preRebuildState) || preRebuildState == KnownResourceStates.Building;

    // Messages logged after a successful build, one per outcome that applies to at least one replica.
    // The whole-resource "remains stopped" wording is only used when every replica stays stopped; otherwise the
    // stopped ones are named as replicas, so the message doesn't contradict a restart or a waiting replica.
    // The wording doesn't say that nothing was running, because the rebuild may have stopped a replica it doesn't
    // restart (e.g. one that was already Stopping).
    internal static IReadOnlyList<string> GetRebuildSucceededMessages(IEnumerable<RebuildReplicaAction> replicaActions)
    {
        var actions = replicaActions.ToHashSet();
        var messages = new List<string>();

        if (actions.Contains(RebuildReplicaAction.Restart))
        {
            messages.Add("Build succeeded. Restarting resource...");
        }

        if (actions.Contains(RebuildReplicaAction.LeaveWaiting))
        {
            messages.Add("Build succeeded. Resource will start with the updated binary when dependencies and parameters are ready.");
        }

        if (actions.Contains(RebuildReplicaAction.RestorePriorState))
        {
            messages.Add(RemainsStoppedAfterRebuild(actions)
                ? "Build succeeded. Resource remains stopped. Start it to run the updated binary."
                : "Build succeeded. Some replicas remain stopped.");
        }

        // No replica has an outcome to report (e.g. each one was started while the build ran), but the build still
        // succeeded.
        if (messages.Count == 0)
        {
            messages.Add("Build succeeded.");
        }

        return messages;
    }

    // True when every replica stays stopped after the rebuild.
    internal static bool RemainsStoppedAfterRebuild(IReadOnlyCollection<RebuildReplicaAction> replicaActions) =>
        replicaActions.Count > 0 && replicaActions.All(action => action == RebuildReplicaAction.RestorePriorState);

    // Prefer the stopped state a replica reached after being stopped for the rebuild over a transient
    // pre-rebuild state such as Stopping.
    internal static string GetRestoredStateAfterRebuild(string preRebuildState, string? postStopState) =>
        postStopState is not null && HasNoProcess(postStopState)
            ? postStopState
            : preRebuildState;

    // Only replace the Building state published by the rebuild. If the replica was started (or reached a new
    // state) while the build ran, its newer snapshot must not be overwritten with the pre-rebuild state.
    internal static CustomResourceSnapshot RestoreIfStillBuilding(CustomResourceSnapshot snapshot, string restoredState) =>
        snapshot.State?.Text == KnownResourceStates.Building
            ? snapshot with { State = new ResourceStateSnapshot(restoredState, restoredState == KnownResourceStates.FailedToStart ? KnownResourceStateStyles.Error : KnownResourceStateStyles.Info) }
            : snapshot;

    // Replaces the state of a replica only if the rebuild stopped it and it is still stopped. A replica that was already
    // stopped before gets its earlier state back, and one that has started in the meantime keeps its newer state.
    internal static CustomResourceSnapshot GetSnapshotAfterUnsuccessfulRebuild(CustomResourceSnapshot snapshot, string? preRebuildState, CustomResourceSnapshot postStopSnapshot, ResourceStateSnapshot unsuccessfulState)
    {
        if (preRebuildState is not null && IsStoppedOrStopping(preRebuildState))
        {
            return RestoreIfStillBuilding(snapshot, GetRestoredStateAfterRebuild(preRebuildState, postStopSnapshot.State?.Text));
        }

        if (snapshot.State?.Text == KnownResourceStates.Building)
        {
            return snapshot with { State = unsuccessfulState };
        }

        // The DCP watcher can publish the stop's states late, over Building, so those count as still stopped too. A
        // different creation time means that they belong to a process started since, which has already exited by itself.
        return IsStoppedOrStopping(snapshot.State?.Text) && snapshot.CreationTimeStamp == postStopSnapshot.CreationTimeStamp
            ? snapshot with { State = unsuccessfulState }
            : snapshot;
    }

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
}
