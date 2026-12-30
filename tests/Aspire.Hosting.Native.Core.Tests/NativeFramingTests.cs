// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.Native.Core.Tests.TestServices;
using Aspire.Hosting.Native.Rpc;
using Aspire.Hosting.Native.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Native.Core.Tests;

public class NativeFramingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PeerIgnoresReplyArrivingAfterTimeoutWhileWriteCompletes(bool callerDeadline)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(callerDeadline ? timeout : Timeout.InfiniteTimeSpan, clock);
        using var incoming = new MemoryStream();
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","id":"native:1","result":true}"""u8.ToArray(), cancellationToken);
        using var stream = new PausedFlushStream(incoming.ToArray(), observesCancellation: false);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = callerDeadline ? timeout * 2 : timeout
        }, NullLogger.Instance);
        var request = peer.RequestAsync("releaseIntegrationResource", [], deadline.Token);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            clock.Advance(timeout);
            await peer.RunAsync(_ => throw new InvalidOperationException("Expected a reply, not a request."), cancellationToken);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        if (callerDeadline)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(deadline.Token, canceled.CancellationToken);
        }
        else
        {
            var fault = await Assert.ThrowsAsync<RpcFault>(() => request);
            Assert.Equal(RpcFault.ProviderTimeoutCode, fault.FaultCode);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(16)]
    public async Task HeaderAndBodyFragmentationPreservesTheNextCoalescedFrame(int maximumReadBytes)
    {
        using var stream = new FragmentedReadStream(
            "Content-Length: 4\r\nContent-Type: application/json\r\n\r\n\"\u00e9\"Content-Length: 2\r\n\r\n{}"u8.ToArray(),
            maximumReadBytes);
        var framing = new NativeRpcFraming(stream);
        Assert.Equal("\"\u00e9\"", Encoding.UTF8.GetString((await framing.ReadAsync(TestContext.Current.CancellationToken))!));
        Assert.Equal("{}", Encoding.UTF8.GetString((await framing.ReadAsync(TestContext.Current.CancellationToken))!));
        Assert.Null(await framing.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactHeaderLimitIsAcceptedButAnExtraByteIsRejected(bool overflow)
    {
        const string prefix = "Content-Type: ";
        const string suffix = "\r\nContent-Length: 2\r\n\r\n";
        var header = prefix + new string('x', NativeRpcFrameProtocol.MaximumHeaderBytes - prefix.Length - suffix.Length + (overflow ? 1 : 0)) + suffix;
        using var stream = new FragmentedReadStream(Encoding.ASCII.GetBytes(header + "{}"), 7);
        var framing = new NativeRpcFraming(stream);
        if (overflow)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => framing.ReadAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal("{}", Encoding.UTF8.GetString((await framing.ReadAsync(TestContext.Current.CancellationToken))!));
        }
    }

    [Fact]
    public async Task PeerPreservesElapsedDeadlineEvenWhenClosePrecedesTimerCallback()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        using var stream = new PausedFlushStream([]);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = TimeSpan.FromSeconds(5)
        }, NullLogger.Instance);
        var request = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            clock.TimestampOffset = 6 * clock.TimestampFrequency;
            await peer.RunAsync(_ => throw new InvalidOperationException("Expected end of stream."), cancellationToken);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        var fault = await Assert.ThrowsAsync<RpcFault>(() => request);
        Assert.Equal(RpcFault.ProviderTimeoutCode, fault.FaultCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerKeepsSuccessfulReplyAcrossDisconnectButNotLocalFlushFailure(bool flushFails)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var incoming = new MemoryStream();
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","id":"native:1","result":true}"""u8.ToArray(), cancellationToken);
        if (flushFails)
        {
            await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","method":"readBarrier"}"""u8.ToArray(), cancellationToken);
        }
        using var stream = new PausedFlushStream(incoming.ToArray())
        {
            KeepReadOpen = flushFails,
            FlushFailure = flushFails ? new IOException("Local flush failed.") : null
        };
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions(), NullLogger.Instance);
        var replyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
        Task run;
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            run = peer.RunAsync(_ =>
            {
                Assert.True(flushFails);
                replyRead.SetResult();
                return Task.FromResult<byte[]?>(null);
            }, cancellationToken);
            await (flushFails ? replyRead.Task : run).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        if (flushFails)
        {
            var fault = await Assert.ThrowsAsync<RpcFault>(() => request.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.Equal("PROVIDER_FAILED", fault.FaultCode);
            await run.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        else
        {
            Assert.True((await request)!.GetValue<bool>());
        }
    }

    [Fact]
    public async Task PeerIgnoresReplyForQueuedRequest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var incoming = new MemoryStream();
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","id":"native:2","result":true}"""u8.ToArray(), cancellationToken);
        using var stream = new PausedFlushStream(incoming.ToArray());
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions(), NullLogger.Instance);
        var first = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
        Task<JsonNode?> second;
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            second = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
            await peer.RunAsync(_ => throw new InvalidOperationException("Expected a reply, not a request."), cancellationToken);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        var firstCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var secondCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(peer.Closed, firstCanceled.CancellationToken);
        Assert.Equal(peer.Closed, secondCanceled.CancellationToken);
    }

    [Fact]
    public async Task PeerCancelsPendingOrdinaryRequestBeforeProcessingBufferedReply()
    {
        var token = TestContext.Current.CancellationToken;
        using var incoming = new MemoryStream();
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","method":"close"}"""u8.ToArray(), token);
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","id":"native:1","result":true}"""u8.ToArray(), token);
        using var stream = new PausedFlushStream(incoming.ToArray(), observesCancellation: false);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions(), NullLogger.Instance);
        var request = peer.RequestAsync("handleExternalCapability", [], token);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await peer.RunAsync(_ =>
            {
                peer.Dispose();
                return Task.FromResult<byte[]?>(null);
            }, token);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5), token));
    }

    [Fact]
    public async Task SaturatedPeerRejectsReleaseAsBusyOnlyWhileOpen()
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new PausedFlushStream([]);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions { MaximumConcurrentRequests = 1 }, NullLogger.Instance);
        var request = peer.RequestAsync("releaseIntegrationResource", [], token);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var busy = await Assert.ThrowsAsync<RpcFault>(() => peer.RequestAsync("releaseIntegrationResource", [], token));
            Assert.Equal("RPC_BUSY", busy.FaultCode);
            peer.Dispose();
            var disconnected = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.RequestAsync("releaseIntegrationResource", [], token));
            Assert.Equal(peer.Closed, disconnected.CancellationToken);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5), token));
    }

    [Theory]
    [InlineData(unchecked((int)0x8007006D), true)] // ERROR_BROKEN_PIPE
    [InlineData(unchecked((int)0x800700E8), true)] // ERROR_NO_DATA
    [InlineData(unchecked((int)0x80070005), false)] // ERROR_ACCESS_DENIED
    [InlineData(0, false)] // Cancellation of the partial frame on deadline.
    public async Task PeerDoesNotWriteQueuedCallsAfterFailedRelease(int writeHResult, bool disconnected)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);
        var writingRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeClose = new ManualResetEventSlim();
        using var stream = new PausedFlushStream([])
        {
            BeforeWrite = async (write, cancellationToken) =>
            {
                if (write == 2)
                {
                    writingRelease.SetResult();
                    await failWrite.Task.WaitAsync(cancellationToken);
                    throw new IOException("Simulated named-pipe write failure.", writeHResult);
                }
            }
        };
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = timeout
        }, NullLogger.Instance);
        var release = peer.RequestAsync("releaseIntegrationResource", [], token);
        await writingRelease.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var stagger = TimeSpan.FromSeconds(1);
        clock.Advance(stagger);
        var queued = peer.RequestAsync("handleExternalCapability", [], token);
        using var pauseClose = peer.Closed.Register(() => resumeClose.Wait(TimeSpan.FromSeconds(10), token));
        try
        {
            if (writeHResult == 0)
            {
                clock.Advance(timeout - stagger);
            }
            else
            {
                failWrite.SetResult();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(2, stream.Writes);
        }
        finally
        {
            resumeClose.Set();
            stream.ResumeFlush.TrySetResult();
        }

        if (disconnected)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(peer.Closed, canceled.CancellationToken);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<RpcFault>(() => release.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(writeHResult == 0 ? RpcFault.ProviderTimeoutCode : "PROVIDER_FAILED", failure.FaultCode);
        }
    }

    [Fact]
    public async Task PeerRecognizesBrokenNamedPipeBeforeReceiveLoopRecordsClosure()
    {
        var token = TestContext.Current.CancellationToken;
        var pipeName = $"aspire-native-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            var connecting = pipe.WaitForConnectionAsync(token);
            await client.ConnectAsync(5000, token);
            await connecting.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        using var peer = new NativeRpcPeer(pipe, new NativeServerOptions(), NullLogger.Instance);
        // Let the pipe observe EOF without running the peer's receive loop.
        Assert.Equal(0, await pipe.ReadAsync(new byte[1], token));
        Assert.False(peer.Closed.IsCancellationRequested);
        var disconnected = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            peer.RequestAsync("releaseIntegrationResource", [], token).WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(peer.Closed, disconnected.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PeerOnlyKeepsRejectionWhenPayloadWriteFails(bool acknowledgment)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);
        using var incoming = new MemoryStream();
        await NativeRpcFraming.WriteAsync(incoming, acknowledgment
            ? """{"jsonrpc":"2.0","id":"native:1","result":true}"""u8.ToArray()
            : """{"jsonrpc":"2.0","id":"native:1","error":{"code":-1,"message":"rejected"}}"""u8.ToArray(), cancellationToken);
        await NativeRpcFraming.WriteAsync(incoming, """{"jsonrpc":"2.0","method":"readBarrier"}"""u8.ToArray(), cancellationToken);
        var payloadWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new PausedFlushStream(incoming.ToArray())
        {
            KeepReadOpen = true,
            BeforeWrite = async (write, token) =>
            {
                if (write == 2)
                {
                    payloadWriting.SetResult();
                    await failWrite.Task.WaitAsync(token);
                    throw new SocketException((int)SocketError.ConnectionReset);
                }
            }
        };
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = timeout
        }, NullLogger.Instance);
        var request = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
        // Run the deadline callback during close, before the request is notified.
        using var race = peer.Closed.Register(() => clock.Advance(timeout));
        var replyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await payloadWriting.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        var run = peer.RunAsync(_ =>
        {
            replyRead.SetResult();

            return Task.FromResult<byte[]?>(null);
        }, cancellationToken);
        try
        {
            await replyRead.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.False(peer.Closed.IsCancellationRequested);
            failWrite.SetResult();
            if (acknowledgment)
            {
                var disconnected = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    request.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
                Assert.Equal(peer.Closed, disconnected.CancellationToken);
            }
            else
            {
                var rejected = await Assert.ThrowsAsync<RpcFault>(() => request.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
                Assert.Equal("PROVIDER_FAILED", rejected.FaultCode);
            }
        }
        finally
        {
            peer.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    [Fact]
    public async Task PeerDoesNotWriteQueuedReleasePastDeadline()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);
        using var stream = new PausedFlushStream([]);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = timeout
        }, NullLogger.Instance);
        var send = peer.SendAsync("{}"u8.ToArray(), cancellationToken);
        Task<JsonNode?> release;
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            release = peer.RequestAsync("releaseIntegrationResource", [], cancellationToken);
            clock.TimestampOffset = 5 * clock.TimestampFrequency;
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        await send.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        var fault = await Assert.ThrowsAsync<RpcFault>(() => release.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
        Assert.Equal(RpcFault.ProviderTimeoutCode, fault.FaultCode);
        Assert.Equal(2, stream.Writes);
    }

    [Fact]
    public async Task NonAsciiHeaderValuesRemainInvalid()
    {
        using var stream = new FragmentedReadStream("Content-Type: \u00e9\r\nContent-Length: 2\r\n\r\n{}"u8.ToArray(), 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => new NativeRpcFraming(stream).ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PeerKeepsBorrowedEnvelopeAliveUntilAsyncDispatchCompletes()
    {
        using var stream = new MemoryStream();
        await NativeRpcFraming.WriteAsync(stream,
            """{"jsonrpc":"2.0","id":1,"method":"pending","params":{"value":"retained"}}"""u8.ToArray(), CancellationToken.None);
        await NativeRpcFraming.WriteAsync(stream,
            """{"jsonrpc":"2.0","id":2,"method":"next"}"""u8.ToArray(), CancellationToken.None);
        stream.Position = 0;
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions(), NullLogger.Instance);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = 0;
        var run = peer.RunAsync(async envelope =>
        {
            Interlocked.Increment(ref dispatched);
            if (envelope.GetProperty("method").GetString() == "pending")
            {
                await resume.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal("retained", envelope.GetProperty("params").GetProperty("value").GetString());
                Assert.Equal(1, envelope.GetProperty("id").GetInt32());
            }
            return null;
        }, TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal(2, dispatched);
            Assert.True(peer.Closed.IsCancellationRequested);
            Assert.False(run.IsCompleted);
        }
        finally
        {
            resume.TrySetResult();
            await run.WaitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":"native:1","error":{"code":-1}}""", false, true)]
    [InlineData("""{"jsonrpc":"2.0","id":"native:1"}""", false, true)]
    [InlineData("""{"jsonrpc":"2.0","id":"native:1","result":true,"!":null}""", true, true)]
    [InlineData("""{"jsonrpc":"2.0","id":"native:1","result":true,"\uD800":null}""", false, true)]
    [InlineData("""{"jsonrpc":"2.0","id":"\uD800","result":true}""", false, true)]
    [InlineData("""{"jsonrpc":"2.0","id":"native:1","error":{"code":-1}}""", false, false)]
    public async Task PeerPreservesProtocolFailureForReleaseWhenMalformedReplyClosesConnection(string reply, bool invalidUtf8, bool release)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var incoming = new MemoryStream();
        var payload = Encoding.UTF8.GetBytes(reply);
        if (invalidUtf8)
        {
            payload[Array.IndexOf(payload, (byte)'!')] = 0xff;
        }
        await NativeRpcFraming.WriteAsync(incoming, payload, cancellationToken);
        using var stream = new PausedFlushStream(incoming.ToArray());
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions(), NullLogger.Instance);
        var request = peer.RequestAsync(release ? "releaseIntegrationResource" : "handleExternalCapability", [], cancellationToken);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await peer.RunAsync(_ => throw new InvalidOperationException("Expected a reply, not a request."), cancellationToken);
            Assert.True(peer.Closed.IsCancellationRequested);
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        if (release)
        {
            var fault = await Assert.ThrowsAsync<RpcFault>(() => request);
            Assert.Equal("PROVIDER_FAILED", fault.FaultCode);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PeerPreservesFirstStopCauseWhenTimeoutAndDisconnectBothOccur(bool disconnectFirst, bool callerDeadline)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new AdjustableFakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(callerDeadline ? timeout : Timeout.InfiniteTimeSpan, clock);
        using var stream = new PausedFlushStream([]);
        using var peer = new NativeRpcPeer(stream, new NativeServerOptions
        {
            TimeProvider = clock,
            ProviderInvocationTimeout = callerDeadline ? timeout * 2 : timeout
        }, NullLogger.Instance);

        var request = peer.RequestAsync("releaseIntegrationResource", [], deadline.Token);
        try
        {
            await stream.Flushing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (disconnectFirst)
            {
                // Cancellation callbacks run in LIFO order. Fire the deadline
                // after closure starts but before this request is notified.
                using var race = peer.Closed.Register(() => clock.Advance(timeout));
                await peer.RunAsync(_ => throw new InvalidOperationException("Expected end of stream."), cancellationToken);
            }
            else
            {
                clock.Advance(timeout);
                await peer.RunAsync(_ => throw new InvalidOperationException("Expected end of stream."), cancellationToken);
            }
        }
        finally
        {
            stream.ResumeFlush.TrySetResult();
        }

        if (disconnectFirst || callerDeadline)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(disconnectFirst ? peer.Closed : deadline.Token, canceled.CancellationToken);
        }
        else
        {
            var fault = await Assert.ThrowsAsync<RpcFault>(() => request);
            Assert.Equal(RpcFault.ProviderTimeoutCode, fault.FaultCode);
        }
    }

    [Theory]
    [InlineData("content-length:\t2 \r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n{}")]
    [InlineData("Content-Type: application/json\r\nContent-Length: 2\r\n\r\n{}")]
    public async Task ReusedHeaderBufferPreservesCaseWhitespaceAndOptionalContentType(string frame)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(frame + "Content-Length: 4\r\n\r\nnull"));
        var reader = new NativeRpcFraming(stream);
        Assert.Equal("{}", Encoding.UTF8.GetString((await reader.ReadAsync(CancellationToken.None))!));
        Assert.Equal("null", Encoding.UTF8.GetString((await reader.ReadAsync(CancellationToken.None))!));
        Assert.Null(await reader.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CoalescedFramesPreserveUtf8ByteLengthsAndTheNextMessage()
    {
        using var stream = new MemoryStream();
        await NativeRpcFraming.WriteAsync(stream, Encoding.UTF8.GetBytes("{\"message\":\"caf\u00e9\"}"), CancellationToken.None);
        await NativeRpcFraming.WriteAsync(stream, "{}"u8.ToArray(), CancellationToken.None);
        stream.Position = 0;
        var reader = new NativeRpcFraming(stream);
        Assert.Equal("{\"message\":\"caf\u00e9\"}", Encoding.UTF8.GetString((await reader.ReadAsync(CancellationToken.None))!));
        Assert.Equal("{}", Encoding.UTF8.GetString((await reader.ReadAsync(CancellationToken.None))!));
        Assert.Null(await reader.ReadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("Content-Length: 262145\r\n\r\n")]
    [InlineData("Content-Length: 1\r\nContent-Length: 1\r\n\r\n")]
    [InlineData("Content-Length: -1\r\n\r\n")]
    [InlineData("Content-Length: invalid\r\n\r\n")]
    [InlineData("Content-Type: application/json\r\n\r\n")]
    [InlineData("Content-Length: 0\nContent-Type: application/json\r\n\r\n")]
    [InlineData("Content-Length: 0\r\nUnknown: value\r\n\r\n")]
    [InlineData("Content-Length: 0\r\ncontent-length: 0\r\n\r\n")]
    public async Task InvalidLengthsAreRejectedBeforeReadingThePayload(string header)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(header));
        var reader = new NativeRpcFraming(stream);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("Content-Length: 10\r\n")]
    [InlineData("Content-Length: 10\r\n\r\n{}")]
    public async Task TruncatedFramesAreNotTreatedAsCompletedRequests(string frame)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(frame));
        var reader = new NativeRpcFraming(stream);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadAsync(CancellationToken.None));
    }
}
