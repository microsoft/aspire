// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Resources;
using StreamJsonRpc;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Classifies connection loss shared by AppHost backchannel clients and follow commands.
/// </summary>
internal static class BackchannelDisconnectHelpers
{
    internal static readonly TimeSpan s_stopDisconnectGracePeriod = TimeSpan.FromSeconds(5);

    internal static async Task<int> StopAndWaitForExitAsync(this IAppHostCliBackchannel backchannel, Task<int> pendingRun, TimeProvider timeProvider, CancellationToken stopToken, CancellationToken cancellationToken)
    {
        var acknowledged = await backchannel.RequestStopAsync(stopToken).ConfigureAwait(false);
        return await backchannel.WaitForExitAfterStopAsync(pendingRun, acknowledged, timeProvider, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> WaitForExitAfterStopAsync(this IAppHostCliBackchannel backchannel, Task<int> pendingRun, bool acknowledged, TimeProvider timeProvider, CancellationToken cancellationToken)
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

        using var deadline = new CancellationTokenSource(s_stopDisconnectGracePeriod, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await pendingRun.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == linked.Token && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (pendingRun.IsCompleted)
            {
                // The process may have finished at the deadline. Preserve its actual outcome.
                return await pendingRun.ConfigureAwait(false);
            }
            throw new AppHostStopUnconfirmedException(ex);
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
