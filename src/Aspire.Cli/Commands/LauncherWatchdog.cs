// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Commands;

/// <summary>
/// Watches the host application that launched a long-running CLI command
/// (<c>ps --follow</c>, <c>describe --follow</c>) so a force-killed launcher (for example the VS Code
/// extension host) cannot leave the command running forever.
/// </summary>
internal sealed class LauncherWatchdog(IEnvironment environment, TimeProvider timeProvider, IProcessExit processExit)
{
    /// <summary>
    /// Returns the cancellation scope a command must run under. The scope's token is cancelled when the
    /// caller cancels or the launcher disappears. When no valid launcher PID is supplied, no monitor is
    /// created and only the caller's own cancellation ends the command.
    /// </summary>
    /// <remarks>
    /// A command that resolves a connection, performs an RPC handshake, or loads initial state before
    /// the watchdog starts can stall in that setup forever after the launcher is force-killed, because
    /// nothing is watching yet. <see cref="BaseCommand"/> calls this before <c>ExecuteAsync</c> for
    /// commands that opt in via <see cref="BaseCommand.RunsUnderLauncherWatchdog"/>.
    /// </remarks>
    public LauncherWatchdogScope StartScope(CancellationToken cancellationToken)
        => new(cancellationToken, environment, timeProvider, processExit);
}
