// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Layout;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Processes;

/// <summary>
/// Coordinates graceful process-tree shutdown requests, termination monitoring, and force-kill
/// fallback. Shared by both the detached <c>aspire stop</c> path and the in-process <c>aspire run</c>
/// shutdown ladders, the latter reaching it through <see cref="IProcessTreeGracefulShutdownSignaler"/>.
/// </summary>
internal sealed class ProcessTreeGracefulShutdownService(
    ILayoutDiscovery layoutDiscovery,
    IBundleService bundleService,
    LayoutProcessRunner layoutProcessRunner,
    CliExecutionContext executionContext,
    IEnvironment environment,
    ILogger<ProcessTreeGracefulShutdownService> logger,
    TimeProvider timeProvider) : IProcessTreeGracefulShutdownSignaler, IAppHostStopper
{
    private static readonly TimeSpan s_processTerminationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_processTerminationPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_shutdownHandleGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_shutdownHandleSignalDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Stops only the connected AppHost, without signalling its launcher or escalating to process-tree cleanup.
    /// </summary>
    public async Task<bool> StopAppHostByConnectionAsync(
        AppHostInformation appHostInfo,
        Func<CancellationToken, Task<bool>> requestRpcStopAsync,
        CancellationToken cancellationToken)
    {
        var process = CreateAppHostProcessTarget(appHostInfo);

        // Keep instance-targeted stops bound to the original RPC connection. A shared launcher
        // or a reconnect by project path could stop sibling instances, and PID reuse must not
        // redirect a failed RPC to another process. Only observe exit after the request succeeds.
        return await TryRequestRpcStopAsync(requestRpcStopAsync, cancellationToken).ConfigureAwait(false) &&
            await MonitorProcessesForTerminationAsync([process], cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> StopProcessTreeAsync(
        int pid,
        DateTimeOffset? startTime,
        bool includeStartTimeForDcp,
        CancellationToken cancellationToken)
    {
        var processTarget = new ProcessTarget(pid, startTime, UseRuntimeStartTime: false);
        return StopProcessesAsync(
            [processTarget],
            token => RequestProcessTreeGracefulShutdownAsync(processTarget, includeStartTimeForDcp, token),
            cancellationToken);
    }

    public async Task<bool> StopAppHostAsync(
        AppHostInformation? appHostInfo,
        Func<CancellationToken, Task<bool>>? requestRpcStopAsync,
        CancellationToken cancellationToken)
    {
        if (appHostInfo is null)
        {
            return requestRpcStopAsync is not null && await TryRequestRpcStopAsync(requestRpcStopAsync, cancellationToken).ConfigureAwait(false);
        }

        var appHostProcess = CreateAppHostProcessTarget(appHostInfo);
        var processesToForceKill = new List<ProcessTarget> { appHostProcess };
        if (appHostInfo.CliProcessId is int cliPid)
        {
            // The CLI process is a shutdown handle, not the success condition. On Unix it can remain
            // observable until its parent reaps it after the AppHost has already stopped.
            //
            // AppHostInfo.CliStartedAt comes from ASPIRE_CLI_STARTED, which is intentionally stamped
            // from Process.StartTime for released-AppHost compatibility. Keep that shutdown handle in
            // the legacy/runtime clock domain. AppHost StartedAt can also be legacy/runtime metadata
            // when talking to released AppHosts; current AppHosts send StableStartedAt so their primary
            // process target uses the exact verifier.
            processesToForceKill.Add(new ProcessTarget(cliPid, appHostInfo.CliStartedAt, UseRuntimeStartTime: true));
        }

        return await StopProcessesAsync(
            processesToMonitor: [appHostProcess],
            processesToForceKill,
            token => RequestAppHostGracefulShutdownAsync(appHostInfo, requestRpcStopAsync, token),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> StopProcessesAsync(
        IReadOnlyCollection<ProcessTarget> processesToMonitorAndKill,
        Func<CancellationToken, Task<bool>> requestGracefulShutdownAsync,
        CancellationToken cancellationToken)
    {
        return await StopProcessesAsync(
            processesToMonitorAndKill,
            processesToMonitorAndKill,
            requestGracefulShutdownAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StopProcessesAsync(
        IReadOnlyCollection<ProcessTarget> processesToMonitor,
        IReadOnlyCollection<ProcessTarget> processesToForceKill,
        Func<CancellationToken, Task<bool>> requestGracefulShutdownAsync,
        CancellationToken cancellationToken)
    {
        var gracefulShutdownRequested = await TryRequestGracefulShutdownAsync(requestGracefulShutdownAsync, cancellationToken).ConfigureAwait(false);
        if (gracefulShutdownRequested && await MonitorProcessesForTerminationAsync(processesToMonitor, cancellationToken).ConfigureAwait(false))
        {
            // The wait removes handles from this list as it observes them exit, so the cleanup below
            // only targets processes that were last seen running.
            var remainingShutdownHandles = processesToForceKill.Except(processesToMonitor).ToList();
            try
            {
                await WaitForShutdownHandlesToExitAsync(remainingShutdownHandles, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Cleanup must run even when the wait is cancelled. Otherwise a cancelled `aspire stop`
                // can leak the launcher process tree. The cancellation still propagates after the kill.
                //
                // Handles observed exiting are deliberately not killed: their PIDs are free and could
                // be reused. A handle can still exit between its last liveness check and this kill
                // (for example during the final poll delay). This kill, like the SIGTERM sent during
                // the wait, re-resolves the PID and checks its recorded start time. That identity
                // check uses the legacy CliStartedAt (whole seconds, ±1 s tolerance), so in theory an
                // unrelated process could be signalled. That requires the PID to be reused within a
                // single poll interval AND the new process to report a start time within a second of
                // the original launcher's, which in practice is very unlikely.
                ForceKillRemainingProcesses(remainingShutdownHandles, afterTimeout: false);
            }

            return true;
        }

        ForceKillRemainingProcesses(processesToForceKill, afterTimeout: true);

        return await MonitorProcessesForTerminationAsync(processesToMonitor, cancellationToken).ConfigureAwait(false);
    }

    private void ForceKillRemainingProcesses(IEnumerable<ProcessTarget> processes, bool afterTimeout)
    {
        // On Windows DCP is normally an in-tree descendant of the AppHost, so the success path
        // (afterTimeout: false, which only mops up leftover shutdown-handle processes after a
        // graceful stop succeeded) must NOT tree-kill — that would tear DCP down mid-cleanup.
        // But once graceful shutdown has failed/timed out (afterTimeout: true) the whole point of
        // this escalation is a guaranteed teardown, so we tree-kill on Windows too; otherwise the
        // root PID dies while orphaned descendants (DCP, tsx/node, the guest) keep running. On Unix
        // we always tree-kill.
        var killEntireProcessTree = afterTimeout || !environment.IsWindows();

        foreach (var process in processes.Distinct())
        {
            if (afterTimeout)
            {
                logger.LogWarning("Process {Pid} did not stop gracefully within timeout. Forcing process to terminate.", process.Pid);
            }
            else
            {
                logger.LogDebug("Forcing remaining shutdown handle process {Pid} to terminate.", process.Pid);
            }

            // Resolve the pid against its expected start time and hard-kill. This path never requests
            // graceful shutdown — the graceful attempt already happened (or was intentionally skipped),
            // so we go straight to the kill that the shared shutdown helper's force mode also performs.
            ForceKill(process, killEntireProcessTree);
        }
    }

    private async Task<bool> RequestAppHostGracefulShutdownAsync(
        AppHostInformation appHostInfo,
        Func<CancellationToken, Task<bool>>? requestRpcStopAsync,
        CancellationToken cancellationToken)
    {
        if (!environment.IsWindows())
        {
            // Signal the AppHost directly with SIGTERM. The AppHost catches SIGTERM via
            // Microsoft.Extensions.Hosting and invokes IHostApplicationLifetime.StopApplication,
            // which gives DCP and all in-process resources the orderly shutdown they expect.
            //
            // Routing the graceful signal through the launcher CLI (CliProcessId) cascades via
            // `dotnet run`'s child kill. That walk depends on the AppHost being visible in /proc
            // as a descendant of the `dotnet` process at the moment of the walk, and on the
            // AppHost being reaped by its parent rather than orphaned. When either of those races
            // misfires the AppHost is left running (or lingering as a zombie reparented to PID 1)
            // and the StopCommand monitor then times out reporting "Failed to stop apphost".
            // Targeting the AppHost PID directly avoids the cascade entirely.
            logger.LogDebug("Sending graceful shutdown to AppHost PID {Pid}", appHostInfo.ProcessId);
            return await RequestProcessTreeGracefulShutdownAsync(CreateAppHostProcessTarget(appHostInfo), includeStartTimeForDcp: false, cancellationToken).ConfigureAwait(false);
        }

        // On Windows DCP is an in-tree descendant of the AppHost, so we cannot tree-kill the
        // AppHost without also taking DCP down. Instead, run the graceful shutdown against the
        // launcher CLI's process tree (DCP performs `stop-process-tree --skip-descendants`),
        // which signals the AppHost via DCP without disrupting the descendant cleanup DCP is
        // responsible for.
        if (appHostInfo.CliProcessId is int cliPid)
        {
            logger.LogDebug("Requesting AppHost process tree shutdown via root CLI PID {Pid}", cliPid);
            // CliStartedAt is recorded in the legacy Process.StartTime clock domain and with
            // second-level precision, so validate it locally with the runtime verifier instead of
            // passing it to DCP's millisecond-precision process-start-time option.
            return await RequestProcessTreeGracefulShutdownAsync(
                new ProcessTarget(cliPid, appHostInfo.CliStartedAt, UseRuntimeStartTime: true),
                includeStartTimeForDcp: false,
                cancellationToken).ConfigureAwait(false);
        }

        if (requestRpcStopAsync is not null && await TryRequestRpcStopAsync(requestRpcStopAsync, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        logger.LogDebug("RPC stop not available, requesting shutdown via AppHost PID {Pid}", appHostInfo.ProcessId);
        return await RequestProcessTreeGracefulShutdownAsync(CreateAppHostProcessTarget(appHostInfo), includeStartTimeForDcp: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryRequestGracefulShutdownAsync(
        Func<CancellationToken, Task<bool>> requestGracefulShutdownAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            return await requestGracefulShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to request graceful process shutdown.");
            return false;
        }
    }

    private async Task<bool> TryRequestRpcStopAsync(Func<CancellationToken, Task<bool>> requestRpcStopAsync, CancellationToken cancellationToken)
    {
        try
        {
            return await requestRpcStopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to send stop signal via RPC");
            return false;
        }
    }

    /// <summary>
    /// Issues an OS-correct graceful shutdown signal to the entire process tree rooted at <paramref name="pid"/>:
    /// on Windows, shells out to DCP's <c>stop-process-tree</c> (which performs the AttachConsole +
    /// GenerateConsoleCtrlEvent dance against a child running in its own console group);
    /// on Unix, sends SIGTERM via <see cref="ProcessSignaler"/>. This method does NOT wait for exit or
    /// escalate to <c>Kill</c> — callers are expected to own that ladder (bounded by a central graceful
    /// shutdown budget) and force-kill on escalation. Used by both the detached <c>aspire stop</c> path
    /// and the in-process <c>aspire run</c> shutdown ladders for AppHost server + guest siblings.
    /// </summary>
    public async Task<bool> RequestProcessTreeGracefulShutdownAsync(
        int pid,
        DateTimeOffset? startTime,
        bool includeStartTimeForDcp,
        CancellationToken cancellationToken)
    {
        return await RequestProcessTreeGracefulShutdownAsync(
            new ProcessTarget(pid, startTime, UseRuntimeStartTime: false),
            includeStartTimeForDcp,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RequestProcessTreeGracefulShutdownAsync(
        ProcessTarget target,
        bool includeStartTimeForDcp,
        CancellationToken cancellationToken)
    {
        using var process = TryGetRunningProcess(target);
        if (process is null)
        {
            return true;
        }

        if (environment.IsWindows())
        {
            return await TryStopProcessTreeWithDcpAsync(target, includeStartTimeForDcp, cancellationToken).ConfigureAwait(false);
        }

        logger.LogDebug("Sending stop signal to process {Pid}", target.Pid);
        if (target.UseRuntimeStartTime && target.StartTime is { } runtimeStartTime)
        {
            ProcessSignaler.RequestGracefulShutdownWithRuntimeStartTime(target.Pid, runtimeStartTime, ProcessStartTimeHelper.LegacyStartTimeMatchTolerance, logger);
        }
        else
        {
            ProcessSignaler.RequestGracefulShutdown(target.Pid, target.StartTime, logger);
        }
        return true;
    }

    internal async Task<bool> TryStopProcessTreeWithDcpAsync(int pid, DateTimeOffset? startTime, bool includeStartTime, CancellationToken cancellationToken)
    {
        return await TryStopProcessTreeWithDcpAsync(
            new ProcessTarget(pid, startTime, UseRuntimeStartTime: false),
            includeStartTime,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryStopProcessTreeWithDcpAsync(ProcessTarget target, bool includeStartTime, CancellationToken cancellationToken)
    {
        using var process = TryGetRunningProcess(target);
        if (process is null)
        {
            return true;
        }

        using var dcpExecutable = await DcpExecutableResolver.TryGetDcpExecutableAsync(
            layoutDiscovery,
            bundleService,
            executionContext,
            "dcp-stop-process-tree",
            cancellationToken).ConfigureAwait(false);
        if (dcpExecutable is null)
        {
            logger.LogWarning("Could not find DCP executable in the Aspire layout.");
            return false;
        }

        // Ensure we only stop the target process and not all children to allow DCP to avoid accidentally killing the child DCP instance.
        var arguments = new List<string>
        {
            "stop-process-tree",
            "--skip-descendants",
            "--pid",
            target.Pid.ToString(CultureInfo.InvariantCulture)
        };

        if (includeStartTime && target.StartTime is not null && (!target.UseRuntimeStartTime || environment.IsWindows()))
        {
            // Runtime-domain start times are whole-second legacy metadata on Linux/macOS, while DCP
            // compares the platform start time with millisecond precision. On Windows the AppHost
            // fallback also uses Process.StartTime, so keep the PID-reuse guard for that DCP path.
            arguments.Add("--process-start-time");
            arguments.Add(FormatDcpProcessStartTime(target.StartTime.Value));
        }

        var (exitCode, output, error) = await layoutProcessRunner.RunAsync(
            dcpExecutable.ExecutablePath,
            arguments,
            workingDirectory: executionContext.WorkingDirectory.FullName,
            ct: cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(output))
        {
            logger.LogDebug("DCP stop-process-tree stdout: {Output}", output.Trim());
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            logger.LogDebug("DCP stop-process-tree stderr: {Error}", error.Trim());
        }

        if (exitCode != 0)
        {
            logger.LogWarning("DCP stop-process-tree exited with code {ExitCode}.", exitCode);
            return false;
        }

        return true;
    }

    private async Task<bool> MonitorProcessesForTerminationAsync(IReadOnlyCollection<ProcessTarget> processes, CancellationToken cancellationToken)
    {
        var startTime = timeProvider.GetUtcNow();
        while (timeProvider.GetUtcNow() - startTime < s_processTerminationTimeout)
        {
            if (processes.All(IsProcessStopped))
            {
                return true;
            }

            await Task.Delay(s_processTerminationPollInterval, timeProvider, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Gives the remaining shutdown handles (notably the launcher CLI identified by
    /// <see cref="AppHostInformation.CliProcessId"/>) a short, bounded window to exit before the caller
    /// force-kills whatever is left. On Unix, killing the launcher's process tree as soon as the AppHost
    /// exits sends SIGKILL before <c>aspire run</c> can finish its own cleanup and telemetry (and can
    /// leave the terminal cursor hidden). The launcher is a shutdown handle, not the success condition,
    /// so it must never extend the wait past this grace period. Handles observed exiting are removed
    /// from <paramref name="shutdownHandles"/>; on return it contains only handles last seen running.
    /// Windows keeps its existing behavior because its success path intentionally does not tree-kill.
    /// See https://github.com/microsoft/aspire/issues/23093.
    /// </summary>
    private async Task WaitForShutdownHandlesToExitAsync(List<ProcessTarget> shutdownHandles, CancellationToken cancellationToken)
    {
        if (environment.IsWindows())
        {
            return;
        }

        // Use the provider's monotonic timestamp rather than wall-clock time: GetUtcNow() can jump
        // backwards (clock adjustment) and make the grace window exceed its bound.
        var startTimestamp = timeProvider.GetTimestamp();
        var shutdownRequested = false;
        while (timeProvider.GetElapsedTime(startTimestamp) < s_shutdownHandleGracePeriod)
        {
            shutdownHandles.RemoveAll(IsProcessStopped);
            if (shutdownHandles.Count == 0)
            {
                return;
            }

            // Cap the final poll so the wait never overshoots the grace period. The liveness probe
            // above can cross the deadline, in which case there is no time left to wait.
            var elapsed = timeProvider.GetElapsedTime(startTimestamp);
            var remaining = s_shutdownHandleGracePeriod - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            // The Unix graceful request SIGTERMs the AppHost directly, so the launcher is never told to
            // stop. A normal launcher exits on its own once its AppHost is gone, but a watch-mode
            // launcher waits on `dotnet watch`, which stays alive waiting for a file change and could
            // restart the AppHost before the kill. If the launcher hasn't exited after a short delay,
            // SIGTERM it so `aspire run` cancels, stops its children, and exits cleanly. Signalling only
            // after the AppHost has exited avoids the `dotnet run` cascade race described in
            // RequestAppHostGracefulShutdownAsync.
            if (!shutdownRequested && elapsed >= s_shutdownHandleSignalDelay)
            {
                shutdownRequested = true;
                foreach (var shutdownHandle in shutdownHandles)
                {
                    logger.LogDebug("Shutdown handle process {Pid} is still running. Requesting graceful shutdown.", shutdownHandle.Pid);
                    await TryRequestGracefulShutdownAsync(
                        token => RequestProcessTreeGracefulShutdownAsync(shutdownHandle, includeStartTimeForDcp: false, token),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            await Task.Delay(
                remaining < s_processTerminationPollInterval ? remaining : s_processTerminationPollInterval,
                timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsProcessStopped(ProcessTarget process)
    {
        using var runningProcess = TryGetRunningProcess(process);
        return runningProcess is null;
    }

    internal static ProcessTarget CreateAppHostProcessTarget(AppHostInformation appHostInfo)
    {
        if (appHostInfo.StableStartedAt is { } stableStartedAt)
        {
            return new ProcessTarget(appHostInfo.ProcessId, stableStartedAt, UseRuntimeStartTime: false);
        }

        // Released AppHosts only report StartedAt, and that value was produced from Process.StartTime.
        // Keep those mixed-version stop paths in the runtime clock domain; current AppHosts also send
        // StableStartedAt above so they retain exact /proc-based PID-reuse protection.
        return new ProcessTarget(appHostInfo.ProcessId, appHostInfo.StartedAt, UseRuntimeStartTime: appHostInfo.StartedAt is not null);
    }

    private Process? TryGetRunningProcess(ProcessTarget target)
    {
        if (!target.UseRuntimeStartTime || target.StartTime is null)
        {
            return ProcessSignaler.TryGetRunningProcess(target.Pid, target.StartTime, logger);
        }

        return ProcessSignaler.TryGetRunningProcessWithRuntimeStartTime(target.Pid, target.StartTime.Value, ProcessStartTimeHelper.LegacyStartTimeMatchTolerance, logger);
    }

    private void ForceKill(ProcessTarget target, bool killEntireProcessTree)
    {
        using var process = TryGetRunningProcess(target);
        if (process is null)
        {
            return;
        }

        logger.LogDebug("Killing process {Pid} (entireProcessTree={EntireProcessTree})...", target.Pid, killEntireProcessTree);
        try
        {
            process.Kill(entireProcessTree: killEntireProcessTree);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
    }

    internal static string FormatDcpProcessStartTime(DateTimeOffset startTime)
    {
        return startTime.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    internal readonly record struct ProcessTarget(int Pid, DateTimeOffset? StartTime, bool UseRuntimeStartTime);
}
