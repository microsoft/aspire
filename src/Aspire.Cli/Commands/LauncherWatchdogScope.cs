// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting;
using Aspire.Shared;

namespace Aspire.Cli.Commands;

/// <summary>
/// The cancellation scope a long-running CLI command runs under while its launcher is watched. Owns both
/// the linked token source and the monitor, so obtaining the token and starting the watchdog cannot be
/// separated.
/// </summary>
internal sealed class LauncherWatchdogScope : IAsyncDisposable
{
    private readonly CancellationTokenSource _operationCts;
    private readonly CancellationToken _token;
    private readonly ParentProcessLivenessMonitor? _monitor;
    private volatile bool _launcherExited;

    public LauncherWatchdogScope(CancellationToken cancellationToken, IEnvironment environment, TimeProvider timeProvider, IProcessExit processExit)
    {
        _operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Capture the token before disposal so callers can still inspect it while unwinding, which is
        // exactly when cancellation handlers and catch filters run. Reading CancellationTokenSource.Token
        // after Dispose throws ObjectDisposedException.
        _token = _operationCts.Token;

        if (!int.TryParse(environment.GetEnvironmentVariable(KnownConfigNames.CliParentProcessId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var launcherPid))
        {
            return;
        }

        var expectedStartTimeUnix = ParentProcessWatchdog.GetExpectedParentStartTimeUnix(
            environment.GetEnvironmentVariable,
            KnownConfigNames.CliParentProcessStartedStable,
            KnownConfigNames.CliParentProcessStarted,
            out var useRuntimeStartTime);

        // Started last: the monitor can call back before this constructor returns, so every field the
        // callback reads must already be assigned.
        _monitor = ParentProcessLivenessMonitor.Start(
            launcherPid,
            expectedStartTimeUnix,
            stopToken =>
            {
                // Record why the command is about to be cancelled before cancelling it, so code
                // unwinding from that cancellation can already tell it apart from the caller's own.
                _launcherExited = true;
                return ParentProcessWatchdog.CancelAndForceExitAsync(
                    _operationCts,
                    stopToken,
                    ParentProcessWatchdog.ForceExitGracePeriod,
                    processExit.Exit,
                    timeProvider);
            },
            timeProvider,
            useRuntimeStartTime);
    }

    /// <summary>
    /// Gets the token that is cancelled when the caller cancels or the watched launcher disappears.
    /// Every await in the command, including setup before the main loop, must observe this token.
    /// Remains readable after <see cref="DisposeAsync"/>.
    /// </summary>
    public CancellationToken Token => _token;

    /// <summary>
    /// Gets a value indicating whether a launcher is actually being watched.
    /// <see langword="false"/> when no launcher identity was supplied, which means only the caller's
    /// own cancellation can stop the command.
    /// </summary>
    public bool IsWatchingLauncher => _monitor is not null;

    /// <summary>
    /// Gets a value indicating whether the watchdog found the launcher gone. <see cref="Token"/> is linked
    /// to the caller's token, so its cancellation alone does not say who asked the command to stop.
    /// </summary>
    public bool LauncherExited => _launcherExited;

    public async ValueTask DisposeAsync()
    {
        if (_monitor is not null)
        {
            await _monitor.DisposeAsync().ConfigureAwait(false);
        }

        _operationCts.Dispose();
    }
}
