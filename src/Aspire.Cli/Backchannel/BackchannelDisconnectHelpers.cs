// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;
using StreamJsonRpc;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Classifies connection loss shared by AppHost backchannel clients and follow commands.
/// </summary>
internal static class BackchannelDisconnectHelpers
{
    private static readonly ChildProcessOptions s_defaultChildProcessOptions = new();

    // StopApplication can close the backchannel before the stop reply is written, so a missing reply
    // usually means the AppHost is already exiting. The run task completes only after the process exits,
    // its redirected output drains, and any helper process (such as a guest AppHost's server) is terminated,
    // so the budget covers all three. A run that outlasts it means the AppHost is still running.
    internal static readonly TimeSpan s_unacknowledgedStopExitTimeout = TimeSpan.FromSeconds(5)
        + s_defaultChildProcessOptions.OutputDrainIdleTimeout
        + s_defaultChildProcessOptions.TerminationTimeout;

    /// <summary>
    /// Requests that the AppHost stop and returns its exit code.
    /// </summary>
    /// <exception cref="ConnectionLostException">
    /// The backchannel closed before the AppHost acknowledged the request, and the AppHost did not exit in time.
    /// </exception>
    internal static async Task<int> StopAndWaitForExitAsync(this IAppHostCliBackchannel backchannel, Task<int> pendingRun, TimeProvider timeProvider, CancellationToken stopToken, CancellationToken cancellationToken)
    {
        var acknowledged = await backchannel.RequestStopAsync(stopToken).ConfigureAwait(false);
        return await WaitForExitAfterStopAsync(pendingRun, acknowledged, timeProvider, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the AppHost exit code after a stop request, bounding the wait when the request was not acknowledged.
    /// </summary>
    /// <exception cref="ConnectionLostException">
    /// The request was not acknowledged and the AppHost did not exit in time.
    /// </exception>
    internal static async Task<int> WaitForExitAfterStopAsync(Task<int> pendingRun, bool acknowledged, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (acknowledged)
        {
            return await pendingRun.ConfigureAwait(false);
        }

        try
        {
            return await pendingRun.WaitAsync(s_unacknowledgedStopExitTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (pendingRun.IsCompleted)
            {
                // The AppHost finished at the deadline. Preserve its actual outcome.
                return await pendingRun.ConfigureAwait(false);
            }

            // The connection was lost while the AppHost kept running. Surface it as a connection loss so
            // commands classify it with the same handling as any other lost connection.
            throw new ConnectionLostException();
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