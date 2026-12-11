// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using StreamJsonRpc;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Classifies connection loss shared by AppHost backchannel clients and follow commands.
/// </summary>
internal static class BackchannelDisconnectHelpers
{
    /// <summary>
    /// Identifies exceptions caused by a closed backchannel rather than a failed RPC.
    /// </summary>
    internal static bool IsExpectedDisconnect(Exception ex)
    {
        return ex is ConnectionLostException
            || ex is ObjectDisposedException
            || ex is OperationCanceledException { InnerException: ConnectionLostException };
    }

    /// <summary>
    /// Identifies a closed backchannel that wasn't caused by the caller cancelling.
    /// </summary>
    /// <remarks>
    /// Cancelling also tears down the connection, so a disconnect after cancellation is left for the caller's
    /// cancellation handling rather than reported as the AppHost going away.
    /// </remarks>
    internal static bool IsDisconnectWithoutCancellation(Exception ex, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested && IsExpectedDisconnect(ex);
    }
}
