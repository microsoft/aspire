// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting;
using Aspire.Shared;

namespace Aspire.Managed.Tests;

public class ParentProcessWatchdogTests
{
    [Fact]
    public void GetExpectedParentStartTimeUnix_PrefersStableValue()
    {
        var environment = new Dictionary<string, string?>
        {
            [KnownConfigNames.CliProcessStarted] = "1000",
            [KnownConfigNames.CliProcessStartedStable] = "1001"
        };

        var startTime = ParentProcessWatchdog.GetExpectedParentStartTimeUnix(environment.GetValueOrDefault, out var useRuntimeStartTime);

        Assert.Equal(1001, startTime);
        Assert.False(useRuntimeStartTime);
    }

    [Fact]
    public void GetExpectedParentStartTimeUnix_UsesRuntimeComparisonForLegacyValue()
    {
        var environment = new Dictionary<string, string?>
        {
            [KnownConfigNames.CliProcessStarted] = "1000"
        };

        var startTime = ParentProcessWatchdog.GetExpectedParentStartTimeUnix(environment.GetValueOrDefault, out var useRuntimeStartTime);

        Assert.Equal(1000, startTime);
        Assert.True(useRuntimeStartTime);
    }

    [Fact]
    public void GetExpectedParentStartTimeUnix_UsesLegacyValueWhenNoStableVariableIsConfigured()
    {
        // A caller that configures no stable variable gets the legacy seconds value and its comparison.
        var environment = new Dictionary<string, string?>
        {
            [KnownConfigNames.CliParentProcessStarted] = "1000"
        };

        var startTime = ParentProcessWatchdog.GetExpectedParentStartTimeUnix(
            environment.GetValueOrDefault,
            stableStartVariable: null,
            KnownConfigNames.CliParentProcessStarted,
            out var useRuntimeStartTime);

        Assert.Equal(1000, startTime);
        Assert.True(useRuntimeStartTime);
    }

    [Fact]
    public void GetExpectedParentStartTimeUnix_FallsBackToPidOnlyWhenNoStartTimeIsConfigured()
    {
        var environment = new Dictionary<string, string?>();

        var startTime = ParentProcessWatchdog.GetExpectedParentStartTimeUnix(
            environment.GetValueOrDefault,
            stableStartVariable: null,
            legacyStartVariable: null,
            out var useRuntimeStartTime);

        Assert.Null(startTime);
        Assert.True(useRuntimeStartTime);
    }

    [Fact]
    public async Task ParentExitedCallback_StillForceExitsWhenCancellationCallbackThrows()
    {
        using var operationCts = new CancellationTokenSource();
        using var registration = operationCts.Token.Register(static () => throw new InvalidOperationException("simulated cancellation callback failure"));
        int? exitCode = null;

        await ParentProcessWatchdog.CancelAndForceExitAsync(
            operationCts,
            CancellationToken.None,
            forceExitGracePeriod: TimeSpan.Zero,
            exit: code => exitCode = code);

        Assert.True(operationCts.IsCancellationRequested);
        Assert.Equal(124, exitCode);
    }

    [Fact]
    public async Task CancellationBackstopFiresWhenCancellationCallbackBlocks()
    {
        using var operationCts = new CancellationTokenSource();
        using var callbackStarted = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        using var registration = operationCts.Token.Register(() =>
        {
            callbackStarted.Set();
            releaseCallback.Wait();
        });
        var exitCode = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cancellationTask = Task.Run(() => ParentProcessWatchdog.CancelAndForceExitAsync(
            operationCts,
            CancellationToken.None,
            forceExitGracePeriod: TimeSpan.FromMilliseconds(50),
            exit: code => exitCode.TrySetResult(code)));

        try
        {
            Assert.True(callbackStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(124, await exitCode.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            releaseCallback.Set();
        }

        await cancellationTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CancellationBackstopSurvivesDisarmWhileCancellationCallbackBlocks()
    {
        // A command can finish and dispose the monitor while a cancellation callback is still blocked.
        // Disposal cancels stopToken and waits for the callback, so only the force-exit can end that wait.
        using var operationCts = new CancellationTokenSource();
        using var stopCts = new CancellationTokenSource();
        using var callbackStarted = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        using var registration = operationCts.Token.Register(() =>
        {
            callbackStarted.Set();
            releaseCallback.Wait();
        });
        var exitCode = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cancellationTask = Task.Run(() => ParentProcessWatchdog.CancelAndForceExitAsync(
            operationCts,
            stopCts.Token,
            forceExitGracePeriod: TimeSpan.FromMilliseconds(500),
            exit: code => exitCode.TrySetResult(code)));

        try
        {
            Assert.True(callbackStarted.Wait(TimeSpan.FromSeconds(10)));
            await stopCts.CancelAsync();
            Assert.Equal(124, await exitCode.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            releaseCallback.Set();
        }

        await cancellationTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CancellationBackstopIsDisarmedOnceCancellationCompletes()
    {
        using var operationCts = new CancellationTokenSource();
        using var stopCts = new CancellationTokenSource();
        int? exitCode = null;

        var cancellationTask = ParentProcessWatchdog.CancelAndForceExitAsync(
            operationCts,
            stopCts.Token,
            forceExitGracePeriod: TimeSpan.FromMinutes(5),
            exit: code => exitCode = code);

        await stopCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellationTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(exitCode);
    }

    [Fact]
    public async Task StartCliParentScope_WithoutLauncherIdentity_IsNotWatchingButStillLinked()
    {
        var environment = CreateLauncherEnvironment(null);
        using var callerCts = new CancellationTokenSource();

        await using var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });

        // No launcher identity means nothing to watch, but the scope must still exist so callers have a
        // single code path. Only the caller's own cancellation can end the command.
        Assert.False(scope.IsWatchingLauncher);
        Assert.False(scope.Token.IsCancellationRequested);

        await callerCts.CancelAsync();
        Assert.True(scope.Token.IsCancellationRequested);
        Assert.False(scope.LauncherExited);
    }

    [Fact]
    public async Task StartCliParentScope_WithLauncherIdentity_IsWatchingAndCancelsWhenLauncherIsGone()
    {
        var environment = CreateLauncherEnvironment(GetExitedProcessId());
        using var callerCts = new CancellationTokenSource();

        await using var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });

        Assert.True(scope.IsWatchingLauncher);

        // The monitor probes once before its first tick, so an already-dead launcher cancels promptly.
        await WaitForCancellationAsync(scope.Token);
        Assert.True(scope.LauncherExited);
        Assert.False(callerCts.IsCancellationRequested);
    }

    [Fact]
    public async Task StartCliParentScope_ForceExitsThroughSuppliedActionWhenOperationOutlivesGracePeriod()
    {
        var environment = CreateLauncherEnvironment(GetExitedProcessId());
        using var callerCts = new CancellationTokenSource();
        var exitCode = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The scope is deliberately left undisposed past the grace period, as by a command that ignores
        // cancellation.
        await using var scope = ParentProcessWatchdog.StartCliParentScope(
            callerCts.Token,
            environment.GetValueOrDefault,
            pollInterval: null,
            forceExit: code => exitCode.TrySetResult(code));

        Assert.Equal(124, await exitCode.Task.WaitAsync(ParentProcessWatchdog.ForceExitGracePeriod + TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task StartCliParentScope_DisposeStopsWatchingWithoutCancellingToken()
    {
        var environment = CreateLauncherEnvironment(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var callerCts = new CancellationTokenSource();

        var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });
        Assert.True(scope.IsWatchingLauncher);

        // Disposing the scope disarms the monitor; it must not manufacture a cancellation on the way out,
        // because the command may be completing normally.
        await scope.DisposeAsync();

        Assert.False(scope.Token.IsCancellationRequested);
        Assert.False(callerCts.IsCancellationRequested);
    }

    [Fact]
    public async Task StartCliParentScope_CancelAsync_DoesNotCancelCallerToken()
    {
        var environment = CreateLauncherEnvironment(null);
        using var callerCts = new CancellationTokenSource();

        await using var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });

        await scope.CancelAsync();

        // Cancelling the scope is how a command stops its own background work; it must not look like the
        // user pressed Ctrl+C, so the caller's token stays untouched.
        Assert.True(scope.Token.IsCancellationRequested);
        Assert.False(callerCts.IsCancellationRequested);
    }

    [Fact]
    public async Task StartCliParentScope_DisposeIsIdempotent()
    {
        var environment = CreateLauncherEnvironment(null);
        using var callerCts = new CancellationTokenSource();

        var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });

        await scope.DisposeAsync();
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task StartCliParentScope_TokenAndCancelRemainUsableAfterDispose()
    {
        var environment = CreateLauncherEnvironment(null);
        using var callerCts = new CancellationTokenSource();

        var scope = ParentProcessWatchdog.StartCliParentScope(callerCts.Token, environment.GetValueOrDefault, pollInterval: null, forceExit: static _ => { });
        await scope.DisposeAsync();

        // Cancellation handlers and catch filters run while the scope is being disposed, so inspecting
        // the token then must not throw ObjectDisposedException.
        Assert.False(scope.Token.IsCancellationRequested);
        await scope.CancelAsync();
        Assert.False(scope.Token.IsCancellationRequested);
    }

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    // The monitor probes the launcher immediately, so an already-exited PID is detected without waiting a
    // full poll interval. Output is not redirected: nothing reads it, and an undrained redirected pipe
    // could block the child before it exits.
    private static string GetExitedProcessId()
    {
        using var exited = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? "dotnet",
            ArgumentList = { "--info" },
            UseShellExecute = false,
        })!;
        exited.WaitForExit();

        return exited.Id.ToString(CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string?> CreateLauncherEnvironment(string? processId)
        => new() { [KnownConfigNames.CliParentProcessId] = processId };
}
