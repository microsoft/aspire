// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.TerminalHost.Tests;

public class DcpUpstreamAdapterTests
{
    [Fact]
    public async Task ResizeContendingWithConnectionPublicationIsSent()
    {
        using var producerOutput = new MemoryStream([0x03, 1, 0, 0, 0, (byte)'x']);
        using var transport = new GatedResizeStream(producerOutput);
        transport.ReleaseWrite();
        var connection = new TaskCompletionSource<Stream>();
        await using var adapter = new DcpUpstreamAdapter(_ => connection.Task, NullLogger<DcpUpstreamAdapter>.Instance);
        var output = adapter.ReadOutputAsync().AsTask();

        // Hold the real gate without adding a test hook to the adapter. Complete the
        // factory inline on the gate owner so startup can enter the gate reentrantly
        // while the resize thread is still waiting for it.
        var gateField = typeof(DcpUpstreamAdapter).GetField("_pendingResizeGate", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(gateField);
        var gate = Assert.IsType<object>(gateField.GetValue(adapter));
        var resize = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resizeThread = new Thread(() => resize.SetResult(adapter.ResizeAsync(120, 35).AsTask())) { IsBackground = true };
        try
        {
            await Task.Run(() =>
            {
                lock (gate)
                {
                    resizeThread.Start();
                    Assert.True(SpinWait.SpinUntil(
                        () => (resizeThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        TestConstants.DefaultTimeoutTimeSpan));

                    connection.SetResult(transport);
                    Assert.True(adapter.ConnectedTask.IsCompletedSuccessfully);
                }
            }).DefaultTimeout();
        }
        finally
        {
            connection.TrySetResult(transport);
        }

        await resize.Task.Unwrap().DefaultTimeout();
        await output.DefaultTimeout();
        Assert.Equal([0x05, 8, 0, 0, 0, 120, 0, 0, 0, 35, 0, 0, 0], transport.ToArray());
    }

    [Fact]
    public async Task CachedResizeIsSentBeforeLiveResizeWithoutBlockingStartup()
    {
        // HMP output header (type 0x03, one byte of payload), followed by the output byte.
        using var producerOutput = new MemoryStream([0x03, 1, 0, 0, 0, (byte)'x']);
        using var transport = new GatedResizeStream(producerOutput);
        var connection = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var adapter = new DcpUpstreamAdapter(connection.Task.WaitAsync, NullLogger<DcpUpstreamAdapter>.Instance);
        var output = adapter.ReadOutputAsync().AsTask();

        await adapter.ResizeAsync(80, 24).DefaultTimeout();
        await adapter.ResizeAsync(100, 25).DefaultTimeout();

        var liveResize = ResizeOnConnectAsync();
        connection.SetResult(transport);
        try
        {
            var firstResize = await transport.FirstResize.DefaultTimeout();
            Assert.Equal([100, 0, 0, 0, 25, 0, 0, 0], firstResize);
            var firstOutput = await output.DefaultTimeout();
            Assert.Equal([(byte)'x'], firstOutput.Span);

            using var resizeCancellation = new CancellationTokenSource();
            var canceledResize = adapter.ResizeAsync(110, 30, resizeCancellation.Token).AsTask();
            await resizeCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledResize).DefaultTimeout();
        }
        finally
        {
            transport.ReleaseWrite();
            await Task.WhenAll(output, liveResize).DefaultTimeout();
        }

        // Each HMP resize is a 0x05 frame with two little-endian 32-bit dimensions.
        Assert.Equal(
            [
                0x05, 8, 0, 0, 0, 100, 0, 0, 0, 25, 0, 0, 0,
                0x05, 8, 0, 0, 0, 120, 0, 0, 0, 35, 0, 0, 0
            ],
            transport.ToArray());

        async Task ResizeOnConnectAsync()
        {
            await adapter.ConnectedTask;
            await adapter.ResizeAsync(120, 35);
        }
    }

    private sealed class GatedResizeStream(Stream producerOutput) : MemoryStream
    {
        private readonly TaskCompletionSource<byte[]> _firstResize = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<byte[]> FirstResize => _firstResize.Task;

        public void ReleaseWrite() => _releaseWrite.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await producerOutput.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Block before returning a ValueTask to catch synchronous I/O on the connection path.
            if (buffer.Length == 2 * sizeof(int) && _firstResize.TrySetResult(buffer.ToArray()))
            {
                _releaseWrite.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
            }

            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
