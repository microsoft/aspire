// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Backchannel;

internal sealed class FailedToConnectBackchannelConnection(string message, Exception innerException, int? exitCode) : Exception(message, innerException)
{
    /// <summary>
    /// Gets the exit code of the AppHost process that exited before the connection was established, when known.
    /// </summary>
    public int? ExitCode { get; } = exitCode;
}
