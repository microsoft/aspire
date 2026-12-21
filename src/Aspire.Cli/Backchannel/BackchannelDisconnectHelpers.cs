// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using StreamJsonRpc;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Classifies connection loss shared by AppHost backchannel clients and follow commands.
/// </summary>
internal static class BackchannelDisconnectHelpers
{
    internal static readonly TimeSpan s_stopDisconnectGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly ChildProcessOptions s_defaultChildProcessOptions = new();
    internal static readonly TimeSpan s_unconfirmedStopCleanupBudget = RunCommand.s_gracefulShutdownBudget
        + s_defaultChildProcessOptions.TerminationTimeout + s_defaultChildProcessOptions.OutputDrainIdleTimeout;

    internal static async Task<int> StopAndWaitForExitAsync(this IAppHostCliBackchannel backchannel, Task<int> pendingRun, TimeProvider timeProvider, CancellationToken stopToken, CancellationToken cancellationToken, Func<Task>? onStopDeadlineExpired = null, ILogger? drainLogger = null)
    {
        var acknowledged = await backchannel.RequestStopAsync(stopToken).ConfigureAwait(false);
        return await backchannel.WaitForExitAfterStopAsync(pendingRun, acknowledged, timeProvider, cancellationToken, onStopDeadlineExpired, drainLogger).ConfigureAwait(false);
    }

    internal static async Task<int> WaitForExitAfterStopAsync(this IAppHostCliBackchannel backchannel, Task<int> pendingRun, bool acknowledged, TimeProvider timeProvider, CancellationToken cancellationToken, Func<Task>? onStopDeadlineExpired = null, ILogger? drainLogger = null)
    {
        if (acknowledged)
        {
            return await pendingRun.ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (backchannel.RunCompletesOnDisconnect)
        {
            // The extension owns the process. Its run task reports success on disconnect
            // regardless of the OS exit status, so it cannot confirm an unacknowledged stop.
            throw new AppHostStopUnconfirmedException();
        }

        var exitCode = await WaitForUnacknowledgedExitAsync(backchannel, pendingRun, timeProvider, cancellationToken, onStopDeadlineExpired).ConfigureAwait(false);
        if (drainLogger is not null)
        {
            await ObserveRunAfterStopAsync(pendingRun, drainLogger).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return exitCode;
    }

    private static async Task<int> WaitForUnacknowledgedExitAsync(IAppHostCliBackchannel backchannel, Task<int> pendingRun, TimeProvider timeProvider, CancellationToken cancellationToken, Func<Task>? onStopDeadlineExpired)
    {
        var exit = pendingRun;
        if (backchannel is IAppHostRootExitBackchannel { RootExitTask: { } rootExit })
        {
            exit = rootExit;
            // A timeout or cancellation can end the command before the run task finishes.
            _ = pendingRun.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        using var deadline = new CancellationTokenSource(s_stopDisconnectGracePeriod, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await exit.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == linked.Token && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (exit.IsCompleted)
            {
                // The process may have finished at the deadline. Preserve its actual outcome.
                return await exit.ConfigureAwait(false);
            }

            if (!pendingRun.IsCompleted && onStopDeadlineExpired is not null)
            {
                await onStopDeadlineExpired().ConfigureAwait(false);
            }

            throw new AppHostStopUnconfirmedException(ex);
        }
    }

    internal static async Task CancelAndDrainAfterStopDeadlineAsync(CancellationTokenSource launchCancellation, Task<int> pendingRun, TimeProvider timeProvider, ILogger logger)
    {
        // Observe both tasks even if the cleanup budget expires before they complete.
        var cleanup = Task.WhenAll(ObserveCleanupAsync(launchCancellation.CancelAsync()), ObserveCleanupAsync(pendingRun));
        try
        {
            await cleanup.WaitAsync(s_unconfirmedStopCleanupBudget, timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Timed out waiting for AppHost cleanup after an unconfirmed stop.");
        }

        async Task ObserveCleanupAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (task.IsCanceled)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "AppHost cleanup failed after an unconfirmed stop.");
            }
        }
    }

    private static async Task ObserveRunAfterStopAsync(Task<int> pendingRun, ILogger logger)
    {
        try
        {
            await pendingRun.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Cleanup can fail after the AppHost's exit code is already known.
            logger.LogWarning(ex, "AppHost run cleanup failed after process exit.");
        }
    }

    /// <summary>
    /// Identifies exceptions caused by a closed backchannel rather than a failed RPC.
    /// </summary>
    internal static bool IsExpectedDisconnect(Exception ex)
    {
        return ex is ConnectionLostException
            || ex is ObjectDisposedException
            || ex is OperationCanceledException { InnerException: ConnectionLostException };
    }
}

internal sealed class AppHostStopUnconfirmedException(Exception? innerException = null)
    : Exception(InteractionServiceStrings.AppHostConnectionLostGeneric, innerException);
