// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Backchannel;

internal sealed class FailedToConnectBackchannelConnection(
    string message,
    Exception innerException,
    int? exitCode,
    bool requiresProcessOutputDrain) : Exception(message, innerException)
{
    /// <summary>
    /// Gets the exit code of the AppHost process that exited before the connection was established, when known.
    /// </summary>
    public int? ExitCode { get; } = exitCode;

    /// <summary>
    /// Gets whether the owning process task must complete before captured output is complete.
    /// </summary>
    public bool RequiresProcessOutputDrain { get; } = requiresProcessOutputDrain;
}
