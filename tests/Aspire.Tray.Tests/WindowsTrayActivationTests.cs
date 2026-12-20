// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipes;
using System.Runtime.Versioning;

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsTrayActivationTests
{
    public TestContext TestContext { get; set; } = null!;

    public static bool SupportsWindows => OperatingSystem.IsWindows();

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayActivationTests), nameof(SupportsWindows), IgnoreMessage = "The acknowledgement protects Windows pipe buffers.")]
    [SupportedOSPlatform("windows")]
    public async Task InvalidAcknowledgementDoesNotStopTheTrayOrDisableSubsequentRequests()
    {
        var name = $"at-{Guid.NewGuid():N}";
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TrayActivation(name, _ => Task.CompletedTask,
            _ => Task.CompletedTask, () => quit.TrySetResult());
        using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(TestContext.CancellationToken);
            await client.WriteAsync(new byte[] { 2 }, TestContext.CancellationToken);
            var response = new byte[13];
            await client.ReadExactlyAsync(response, TestContext.CancellationToken);
            Assert.AreEqual(1, response[0]);
            await client.WriteAsync(new byte[] { 0 }, TestContext.CancellationToken);
            // EOF acknowledges that the server handled this invalid client before reconnecting.
            Assert.AreEqual(0, await client.ReadAsync(new byte[1], TestContext.CancellationToken));
        }

        Assert.IsFalse(quit.Task.IsCompleted);
        var restored = await TrayActivation.ShowExistingAsync(name, TestContext.CancellationToken);
        Assert.AreEqual(Environment.ProcessId, restored.ProcessId);
        var stopped = await TrayActivation.StopExistingAsync(name, TestContext.CancellationToken);
        Assert.AreEqual(restored, stopped);
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayActivationTests), nameof(SupportsWindows), IgnoreMessage = "The acknowledgement protects Windows pipe buffers.")]
    [SupportedOSPlatform("windows")]
    public async Task StopWaitsForTheClientToConsumeTheProcessIdentityBeforeQuitting()
    {
        var name = $"at-{Guid.NewGuid():N}";
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TrayActivation(name, _ => Task.CompletedTask,
            _ => Task.CompletedTask, () => quit.TrySetResult());
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(TestContext.CancellationToken);
        await client.WriteAsync(new byte[] { 2 }, TestContext.CancellationToken);
        var response = new byte[13];
        await client.ReadExactlyAsync(response, TestContext.CancellationToken);
        Assert.AreEqual(1, response[0]);
        Assert.IsFalse(quit.Task.IsCompleted);

        await client.WriteAsync(new byte[] { 1 }, TestContext.CancellationToken);
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(WindowsTrayActivationTests), nameof(SupportsWindows), IgnoreMessage = "The acknowledgement protects Windows pipe buffers.")]
    [SupportedOSPlatform("windows")]
    public async Task ShutdownCancelsAClientThatNeverAcknowledgesTheReply()
    {
        var name = $"at-{Guid.NewGuid():N}";
        var stopped = false;
        var server = new TrayActivation(name, _ => Task.CompletedTask,
            _ => Task.CompletedTask, () => stopped = true);
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(TestContext.CancellationToken);
            await client.WriteAsync(new byte[] { 2 }, TestContext.CancellationToken);
            var response = new byte[13];
            await client.ReadExactlyAsync(response, TestContext.CancellationToken);
            Assert.AreEqual(1, response[0]);
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            server = null;
            Assert.IsFalse(stopped);
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }
    }
}
