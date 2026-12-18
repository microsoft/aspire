// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias WatchHost;

using Microsoft.AspNetCore.InternalTesting;
using WatchHost::Aspire.Hosting.Dotnet.WatchHost;

namespace Aspire.Hosting.Dotnet.Tests.WatchHost;

public class LaunchGateTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task AdmitsOneLaunchUntilTheProjectHasLaunched()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");

        using var first = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(first);
        Assert.True(IsHeldByAnotherOwner(marker));
        var second = LaunchGate.EnterAsync(marker, CancellationToken.None);
        var release = first.ReleaseAfterLaunchAsync(new TaskCompletionSource().Task);

        // A marker that appears by rename raises no created-file notification; the gate polls for it.
        var staged = Path.Combine(workspace.Path, "staged");
        await File.WriteAllBytesAsync(staged, []);
        File.Move(staged, marker);

        await release.DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.Null(await second.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Null(await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration));
    }

    [Fact]
    public async Task PassesOnWhenTheLaunchConnectionEnds()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");
        using var first = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(first);
        var second = LaunchGate.EnterAsync(marker, CancellationToken.None);
        var connection = new TaskCompletionSource();
        var release = first.ReleaseAfterLaunchAsync(connection.Task);

        connection.SetResult();

        await release.DefaultTimeout(TestConstants.LongTimeoutDuration);
        using var next = await second.DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(next);
        Assert.True(IsHeldByAnotherOwner(marker));
    }

    [Fact]
    public async Task CanceledWaitHandsTheGateOn()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");
        var first = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(first);
        using var cancellation = new CancellationTokenSource();
        var canceled = LaunchGate.EnterAsync(marker, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled).DefaultTimeout(TestConstants.LongTimeoutDuration);

        // The canceled waiter still gets the mutex once the first holder releases it, and must pass it on at once.
        first.Dispose();
        using var next = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task AbandonedGatePassesOn()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");

        // A holder whose thread ends without releasing the mutex, as when a proxy is killed during its launch.
        Mutex? abandoned = null;
        var holder = new Thread(() =>
        {
            abandoned = new Mutex(LaunchGate.GetMutexName(marker), LaunchGate.MutexOptions);
            abandoned.WaitOne();
        });
        holder.Start();
        holder.Join();
        using var abandonedMutex = abandoned;

        using var gate = await LaunchGate.EnterAsync(marker, CancellationToken.None).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(gate);
    }

    [Fact]
    public async Task GateIsSharedWithOtherProcesses()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "launched-api");
        var server = new FakeResourceServer();
        using var proxy = WatchHostProcess.Start(["proxy", "--server", server.PipeName, "--entrypoint", "/src/Api/Api.csproj", "--launch-gate", marker]);

        Task<LaunchGate?> waiting;
        await using (var connection = await server.AcceptAsync())
        {
            // The proxy connects only after it has entered the gate, so its mutex is held in another process now.
            Assert.True(IsHeldByAnotherOwner(marker));
            waiting = LaunchGate.EnterAsync(marker, CancellationToken.None);
            await connection.AcknowledgeAsync(1);
        }

        // The watcher closed the pipe without the project having launched, so the proxy passes the gate on.
        using var gate = await waiting.DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(gate);
        Assert.Equal(75, await proxy.WaitForExitAsync());
    }

    // Returns whether another thread or process holds the gate's mutex. The check runs on the calling thread, which
    // releases the mutex at once if it gets it.
    private static bool IsHeldByAnotherOwner(string marker)
    {
        if (!Mutex.TryOpenExisting(LaunchGate.GetMutexName(marker), LaunchGate.MutexOptions, out var mutex))
        {
            return false;
        }

        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(0))
                {
                    return true;
                }
            }
            catch (AbandonedMutexException)
            {
                // The holder ended without releasing the mutex, and this thread owns it now.
            }

            mutex.ReleaseMutex();
            return false;
        }
    }
}
