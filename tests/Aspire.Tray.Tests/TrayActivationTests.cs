// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayActivationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RepeatedStartsRestoreTheExistingInstanceAndWaitForUiAcknowledgement()
    {
        var name = PipeName();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var server = new TrayActivation(name, async cancellationToken =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await restored.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }, _ => Task.CompletedTask, UnexpectedStop);
        await using var lifetime = server.ConfigureAwait(true);

        var first = TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(first.IsCompleted);
        restored.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        await TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        Assert.AreEqual(2, Volatile.Read(ref calls));
    }

    [TestMethod]
    public async Task FailedNativeRestorationIsNotReportedAsSuccess()
    {
        var name = PipeName();
        var server = new TrayActivation(name, _ => throw new InvalidOperationException("Native operation failed."),
            _ => Task.CompletedTask, UnexpectedStop);
        await using var lifetime = server.ConfigureAwait(true);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken));
        Assert.AreEqual("The running tray could not restore its icon.", error.Message);
    }

    [TestMethod]
    public async Task UnsupportedRequestsAreRejectedWithoutTouchingTheUi()
    {
        var name = PipeName();
        var calls = 0;
        var server = new TrayActivation(name, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, _ => Task.CompletedTask, UnexpectedStop);
        await using var lifetime = server.ConfigureAwait(true);
        using (var client = ConnectClient(name))
        {
            await client.ConnectAsync(TestContext.CancellationToken);
            await client.WriteAsync(new byte[] { 99 }, TestContext.CancellationToken);
            var response = new byte[13];
            await client.ReadExactlyAsync(response, TestContext.CancellationToken);
            Assert.AreEqual(0, response[0]);
            using var process = Process.GetCurrentProcess();
            Assert.AreEqual(process.Id, BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(1)));
            Assert.AreEqual(process.StartTime.ToUniversalTime().Ticks, BinaryPrimitives.ReadInt64LittleEndian(response.AsSpan(5)));
            if (OperatingSystem.IsWindows())
            {
                await client.WriteAsync(new byte[] { 1 }, TestContext.CancellationToken);
            }
        }
        Assert.AreEqual(0, Volatile.Read(ref calls));
        await TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        Assert.AreEqual(1, Volatile.Read(ref calls));
    }

    [TestMethod]
    public async Task AClientThatDisconnectsWithoutARequestDoesNotBreakTheListener()
    {
        var name = PipeName();
        var server = new TrayActivation(name, _ => Task.CompletedTask, _ => Task.CompletedTask, UnexpectedStop);
        await using var lifetime = server.ConfigureAwait(true);
        using (var client = ConnectClient(name))
        {
            await client.ConnectAsync(TestContext.CancellationToken);
        }

        await TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ASlowClientCannotKeepTheOnlyConnectionForever()
    {
        var name = PipeName();
        var calls = 0;
        var server = new TrayActivation(name, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, _ => Task.CompletedTask, UnexpectedStop, TimeSpan.FromSeconds(1));
        await using var lifetime = server.ConfigureAwait(true);
        using var stalled = ConnectClient(name);
        await stalled.ConnectAsync(TestContext.CancellationToken);
        var buffer = new byte[1];
        Assert.AreEqual(0, await stalled.ReadAsync(buffer, TestContext.CancellationToken));
        Assert.AreEqual(0, Volatile.Read(ref calls));

        await TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        Assert.AreEqual(1, Volatile.Read(ref calls));
    }

    [TestMethod]
    public async Task ShutdownCancelsAnActivationWaitingForTheUi()
    {
        var name = PipeName();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new TrayActivation(name, async cancellationToken =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                cancelled.TrySetResult();
            }
        }, _ => Task.CompletedTask, UnexpectedStop);
        var request = TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        }
        finally
        {
            await server.DisposeAsync();
        }
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => request);
    }

    [TestMethod]
    public async Task MissingListenerHonorsCancellationInsteadOfStartingAnotherTray()
    {
        using var cancellation = new CancellationTokenSource();
        var request = TrayActivation.ShowExistingAsync(PipeName(), cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => request);
    }

    [TestMethod]
    public async Task ListenerCanShutDownWithoutAnyClients()
    {
        var server = new TrayActivation(PipeName(), _ => Task.CompletedTask, _ => Task.CompletedTask, UnexpectedStop);
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ReadinessWaitsForTheUiWithoutRestoringPlacement()
    {
        var name = PipeName();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = false;
        var server = new TrayActivation(name, _ =>
        {
            restored = true;
            return Task.CompletedTask;
        }, token =>
        {
            entered.TrySetResult();
            return ready.Task.WaitAsync(token);
        }, UnexpectedStop);
        await using var lifetime = server.ConfigureAwait(true);

        var request = TrayActivation.WaitUntilReadyAsync(name, TestContext.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(request.IsCompleted);
        ready.SetResult();
        var identity = await request.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        using var process = Process.GetCurrentProcess();
        Assert.AreEqual(new(process.Id, process.StartTime.ToUniversalTime().Ticks), identity);
        Assert.IsFalse(restored);
    }

    [TestMethod]
    public async Task StopReturnsTheExactTrayIdentityAndRequestsQuit()
    {
        var name = PipeName();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = false;
        var server = new TrayActivation(name, _ =>
        {
            restored = true;
            return Task.CompletedTask;
        }, _ => Task.CompletedTask, () => stopped.TrySetResult());
        await using var lifetime = server.ConfigureAwait(true);

        var identity = await TrayActivation.StopExistingAsync(name, TestContext.CancellationToken);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        using var process = Process.GetCurrentProcess();
        Assert.AreEqual(new(process.Id, process.StartTime.ToUniversalTime().Ticks), identity);
        Assert.IsFalse(restored);
    }

    [TestMethod]
    public async Task AFailedReadinessCheckDoesNotRequestQuit()
    {
        var name = PipeName();
        var stopped = false;
        var server = new TrayActivation(name, _ => Task.CompletedTask,
            _ => throw new InvalidOperationException("UI unavailable."), () => stopped = true);
        await using var lifetime = server.ConfigureAwait(true);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            TrayActivation.StopExistingAsync(name, TestContext.CancellationToken));
        Assert.AreEqual("The running tray could not accept the stop request.", error.Message);
        Assert.IsFalse(stopped);
    }

    [TestMethod]
    public async Task StopAcknowledgementSurvivesImmediateListenerShutdown()
    {
        var name = PipeName();
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new TrayActivation(name, _ => Task.CompletedTask,
            _ => Task.CompletedTask, () => quit.TrySetResult());
        var shutdown = ShutdownAsync();
        try
        {
            var identity = await TrayActivation.StopExistingAsync(name, TestContext.CancellationToken);
            Assert.AreEqual(Environment.ProcessId, identity.ProcessId);
        }
        finally
        {
            quit.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        }

        async Task ShutdownAsync()
        {
            await quit.Task.ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task AnInvalidProcessIdentityIsRejected()
    {
        var name = PipeName();
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var request = TrayActivation.StopExistingAsync(name, TestContext.CancellationToken);
        await server.WaitForConnectionAsync(TestContext.CancellationToken);
        var command = new byte[1];
        await server.ReadExactlyAsync(command, TestContext.CancellationToken);
        Assert.AreEqual(2, command[0]);
        var response = new byte[13];
        response[0] = 1;
        await server.WriteAsync(response, TestContext.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            // The Windows control protocol requires the peer to consume the [1] reply
            // acknowledgement; otherwise the client can block before validating the identity.
            var acknowledgement = new byte[1];
            await server.ReadExactlyAsync(acknowledgement, TestContext.CancellationToken);
            Assert.AreEqual(1, acknowledgement[0]);
        }

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => request);
    }

    [TestMethod]
    public async Task ExitWaitNeverTargetsAReusedProcessId()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new TrayProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks + 1);
        await identity.WaitForExitAsync(TestContext.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(process.HasExited);
    }

    private static void UnexpectedStop() => throw new InvalidOperationException("Unexpected stop request.");

    // macOS includes its long per-user temporary directory in the 104-byte socket limit.
    private static string PipeName() => $"at-{Guid.NewGuid():N}";

    private static NamedPipeClientStream ConnectClient(string name)
        => new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}
