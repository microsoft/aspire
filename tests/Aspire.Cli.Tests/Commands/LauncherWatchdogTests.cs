// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Commands;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Commands;

public class LauncherWatchdogTests
{
    [Fact]
    public async Task StartScope_WithoutLauncherIdentity_IsNotWatchingButStillLinked()
    {
        using var callerCts = new CancellationTokenSource();

        await using var scope = CreateWatchdog(new TestEnvironment()).StartScope(callerCts.Token);

        // No launcher identity means nothing to watch, but the scope must still exist so callers have a
        // single code path. Only the caller's own cancellation can end the command.
        Assert.False(scope.IsWatchingLauncher);
        Assert.False(scope.Token.IsCancellationRequested);

        await callerCts.CancelAsync();
        Assert.True(scope.Token.IsCancellationRequested);
        Assert.False(scope.LauncherExited);
    }

    [Fact]
    public async Task StartScope_WithExitedLauncher_CancelsWithoutWaitingForPoll()
    {
        using var callerCts = new CancellationTokenSource();

        // The fake clock is never advanced, so only the immediate probe can find the launcher gone.
        await using var scope = CreateWatchdog(TestLauncher.CreateExitedEnvironment()).StartScope(callerCts.Token);

        Assert.True(scope.IsWatchingLauncher);
        await WaitForCancellationAsync(scope.Token);
        Assert.True(scope.LauncherExited);
        Assert.False(callerCts.IsCancellationRequested);
    }

    [Fact]
    public async Task StartScope_ForceExitsWhenOperationOutlivesGracePeriod()
    {
        var timeProvider = new FakeTimeProvider();
        var processExit = new TestProcessExit();

        // The scope is deliberately left undisposed past the grace period, as by a command that ignores
        // cancellation.
        await using var scope = CreateWatchdog(TestLauncher.CreateExitedEnvironment(), timeProvider, processExit)
            .StartScope(CancellationToken.None);

        // The grace-period timer is created before the token is cancelled, so advancing from here is safe.
        await WaitForCancellationAsync(scope.Token);
        timeProvider.Advance(ParentProcessWatchdog.ForceExitGracePeriod - TimeSpan.FromMilliseconds(1));
        Assert.False(processExit.ExitCode.IsCompleted);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(124, await processExit.ExitCode.DefaultTimeout());
    }

    [Fact]
    public async Task StartScope_DisposeStopsWatchingWithoutCancellingToken()
    {
        using var launcher = new TestLauncher();
        var scope = CreateWatchdog(TestLauncher.CreateEnvironment(launcher.Id)).StartScope(CancellationToken.None);
        Assert.True(scope.IsWatchingLauncher);

        // Disposing the scope disarms the monitor; it must not manufacture a cancellation on the way out,
        // because the command may be completing normally.
        await scope.DisposeAsync();

        Assert.False(scope.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task StartScope_DisposeIsIdempotentAndTokenRemainsReadable()
    {
        using var launcher = new TestLauncher();
        var scope = CreateWatchdog(TestLauncher.CreateEnvironment(launcher.Id)).StartScope(CancellationToken.None);

        await scope.DisposeAsync();
        await scope.DisposeAsync();

        // Cancellation handlers and catch filters run while the scope is being disposed, so inspecting
        // the token then must not throw ObjectDisposedException.
        Assert.False(scope.Token.IsCancellationRequested);
    }

    private static LauncherWatchdog CreateWatchdog(TestEnvironment environment, TimeProvider? timeProvider = null, TestProcessExit? processExit = null)
        => new(environment, timeProvider ?? new FakeTimeProvider(), processExit ?? new TestProcessExit());

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.DefaultTimeout();
    }
}
