// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Native.Server;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Native.Rpc;

internal sealed class NativeRpcPeerFactory(NativeServerOptions options, ILogger logger) : INativeRpcPeerFactory
{
    public INativeRpcPeer Create(Stream stream) => new NativeRpcPeer(stream, options, logger);
}

/// <summary>Multiplexes bounded requests and responses over one caller-owned duplex stream.</summary>
internal sealed class NativeRpcPeer(Stream stream, NativeServerOptions options, ILogger logger) : INativeRpcPeer
{
    // HRESULT_FROM_WIN32(ERROR_BROKEN_PIPE / ERROR_NO_DATA / ERROR_PIPE_NOT_CONNECTED).
    private const int BrokenPipeHResult = unchecked((int)0x8007006D);
    private const int PipeClosingHResult = unchecked((int)0x800700E8);
    private const int PipeNotConnectedHResult = unchecked((int)0x800700E9);
    private const int IoHResult = unchecked((int)0x80131620);

    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _writes = new(1);
    private readonly SemaphoreSlim _outbound = new(options.MaximumConcurrentRequests);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingRelease> _pendingReleases = new(StringComparer.Ordinal);
    private readonly Lock _outcomeGate = new();
    private long _nextId;
    private int _running;
    private StopCause _closeCause;
    private long _closedAt;
    public CancellationToken Closed => _closed.Token;

    public async Task<JsonNode?> RequestAsync(string method, JsonArray arguments, CancellationToken cancellationToken)
    {
        var id = $"native:{Interlocked.Increment(ref _nextId)}";
        var release = method == NativeRpcProtocol.ReleaseIntegrationResourceMethod;
        if (!_outbound.Wait(0, cancellationToken))
        {
            if (release)
            {
                lock (_outcomeGate)
                {
                    if (_closeCause == StopCause.Disconnected)
                    {
                        throw new OperationCanceledException(_closed.Token);
                    }
                    if (_closeCause != StopCause.None)
                    {
                        throw RpcFault.ProviderFailed("The peer cannot complete the release request.");
                    }
                }
            }
            throw RpcFault.RpcBusy("The peer request limit was reached.");
        }
        try
        {
            return release
                ? await RequestReleaseAsync(id, arguments, cancellationToken).ConfigureAwait(false)
                : await RequestCoreAsync(id, method, arguments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _outbound.Release();
        }
    }

    private async Task<JsonNode?> RequestCoreAsync(string id, string method, JsonArray arguments, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.TryAdd(id, completion);
        try
        {
            using var deadline = new CancellationTokenSource(options.ProviderInvocationTimeout, options.TimeProvider);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token, deadline.Token);
            var payload = CreateRequestPayload(id, method, arguments);
            try
            {
                await WriteAsync(payload, null, isResponse: false, lifetime.Token).ConfigureAwait(false);
                return await completion.Task.WaitAsync(lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_closed.IsCancellationRequested)
            {
                throw RpcFault.ProviderTimeout("The provider invocation deadline was reached.");
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task<JsonNode?> RequestReleaseAsync(string id, JsonArray arguments, CancellationToken cancellationToken)
    {
        var pending = new PendingRelease(id, options.TimeProvider.GetTimestamp());
        var completion = pending.Completion;
        try
        {
            using var lifetime = new CancellationTokenSource();
            var writeFinished = false;
            var writeStopCause = StopCause.None;
            Task? cancelWrite = null;
            using var callerStopped = cancellationToken.Register(() => Stop(StopCause.CallerCanceled));
            using var peerStopped = _closed.Token.Register(() => Stop(StopCause.Disconnected));
            await using var deadline = options.TimeProvider.CreateTimer(_ => Stop(StopCause.TimedOut), null,
                options.ProviderInvocationTimeout, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            var payload = CreateRequestPayload(id, NativeRpcProtocol.ReleaseIntegrationResourceMethod, arguments);
            RequestOutcome? writeFailure = null;
            try
            {
                // The deadline covers both a blocked write and the provider reply.
                await WriteAsync(payload, pending, isResponse: false, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                lock (_outcomeGate)
                {
                    var cause = writeStopCause != StopCause.None
                        ? writeStopCause
                        : GetStopCause(pending.StartedAt, StopCause.None);
                    // Acknowledgment of a complete frame can survive a disconnect
                    // during flush, but not a deadline canceling the unfinished write.
                    if (!completion.Task.IsCompleted || pending.ReleaseAcknowledged &&
                        (!pending.PayloadWritten || cause is not (StopCause.None or StopCause.Disconnected)))
                    {
                        if (cause == StopCause.None)
                        {
                            throw;
                        }
                        writeFailure = new(Cause: cause);
                    }
                }
            }
            finally
            {
                Task? cancellation;
                lock (_outcomeGate)
                {
                    writeFinished = true;
                    cancellation = cancelWrite;
                }
                if (cancellation is not null)
                {
                    await cancellation.ConfigureAwait(false);
                }
            }

            var outcome = writeFailure ?? await completion.Task.ConfigureAwait(false);
            var flushStopCause = writeStopCause == StopCause.None && pending.FlushTimedOut ? StopCause.TimedOut : writeStopCause;
            if (pending.ReleaseAcknowledged && outcome.Cause == StopCause.None &&
                flushStopCause is not (StopCause.None or StopCause.Disconnected))
            {
                outcome = new(Cause: flushStopCause);
            }
            // EOF can arrive before a local write or flush reports failure,
            // with or without a buffered acknowledgment.
            if (pending.LocalWriteFailed && (outcome.Cause == StopCause.Disconnected ||
                outcome.Cause == StopCause.None && pending.ReleaseAcknowledged))
            {
                outcome = new(Cause: StopCause.WriteFailure);
            }
            return outcome.Cause switch
            {
                StopCause.CallerCanceled => throw new OperationCanceledException(cancellationToken),
                StopCause.ProtocolFailure => throw RpcFault.ProviderFailed("The peer sent an invalid RPC message."),
                StopCause.ReadFailure => throw RpcFault.ProviderFailed("The peer could not read from the connection."),
                StopCause.WriteFailure => throw RpcFault.ProviderFailed("A local failure interrupted the release request."),
                StopCause.LocalShutdown => throw RpcFault.ProviderFailed("The peer closed locally before the release completed."),
                StopCause.Disconnected => throw new OperationCanceledException(_closed.Token),
                StopCause.TimedOut => throw RpcFault.ProviderTimeout("The provider invocation deadline was reached."),
                _ => outcome.Fault is { } fault ? throw fault : outcome.Result
            };

            void Stop(StopCause cause)
            {
                // Close publishes its cause before notifying any request. A
                // deadline firing during that fan-out cannot replace it.
                lock (_outcomeGate)
                {
                    var stopCause = GetStopCause(pending.StartedAt, cause);
                    completion.TrySetResult(new(Cause: stopCause));
                    if (!writeFinished && !pending.FrameFlushed && cancelWrite is null)
                    {
                        // Keep the write CTS alive until its callbacks finish,
                        // even if the request outcome was already available.
                        writeStopCause = stopCause;
                        cancelWrite = lifetime.CancelAsync();
                    }
                }
            }
        }
        finally
        {
            _pendingReleases.TryRemove(id, out _);
        }
    }

    private byte[] CreateRequestPayload(string id, string method, JsonArray arguments)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = arguments.DeepClone()
        }, NativeRpcMessageJsonContext.Default.JsonNode);
        if (payload.Length > options.MaximumRequestBytes)
        {
            throw RpcFault.RequestTooLarge("The request exceeds the size limit.");
        }

        return payload;
    }

    public async Task RunAsync(Func<JsonElement, Task<byte[]?>> dispatch, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("The RPC peer is already running.");
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var framing = new NativeRpcFraming(stream, options.MaximumRequestBytes);
        var requests = new List<Task>();
        try
        {
            while (await framing.ReadAsync(lifetime.Token).ConfigureAwait(false) is { } payload)
            {
                JsonDocument? document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
                try
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidDataException("An RPC envelope must be an object.");
                    }
                    var reply = ReadReply(document.RootElement);
                    if (reply is { } envelope)
                    {
                        AcceptResponse(envelope);
                        continue;
                    }
                    for (var index = requests.Count - 1; index >= 0; index--)
                    {
                        if (requests[index].IsCompleted)
                        {
                            await requests[index].ConfigureAwait(false);
                            requests.RemoveAt(index);
                        }
                    }
                    if (requests.Count >= options.MaximumConcurrentRequests)
                    {
                        throw new InvalidDataException("The connection response backlog exceeds the limit.");
                    }
                    // Dispatch borrows the parsed envelope across awaits. Transfer
                    // disposal to the response task rather than cloning or reparsing it.
                    requests.Add(RespondAsync(document));
                    document = null;
                }
                finally
                {
                    document?.Dispose();
                }
            }
            Close(StopCause.Disconnected);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or RpcFault)
        {
            Close(StopCause.ProtocolFailure);
            logger.LogWarning("Native connection closed: {ErrorType}.", exception.GetType().Name);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            Close(IsTransportLoss(exception) ? StopCause.Disconnected : StopCause.ReadFailure);
            logger.LogWarning("Native connection closed: {ErrorType}.", exception.GetType().Name);
        }
        catch (OperationCanceledException canceled) when (IsCancellationFrom(canceled, lifetime.Token))
        {
        }
        catch (OperationCanceledException)
        {
            Close(StopCause.ReadFailure);
            throw;
        }
        finally
        {
            Dispose();
            await Task.WhenAll(requests).ConfigureAwait(false);
        }

        async Task RespondAsync(JsonDocument document)
        {
            using var envelope = document;
            try
            {
                var response = await dispatch(envelope.RootElement).ConfigureAwait(false);
                if (response is null || lifetime.IsCancellationRequested)
                {
                    return;
                }
                await WriteAsync(response, null, isResponse: true, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The writer already classified transport errors. Local
                // cancellation or dispatch failure is not a remote disconnect.
                Close(exception is OperationCanceledException canceled && IsCancellationFrom(canceled, lifetime.Token)
                    ? StopCause.LocalShutdown
                    : StopCause.WriteFailure);
            }
        }
    }

    private static NativeRpcResponseEnvelope? ReadReply(JsonElement envelope)
    {
        try
        {
            NativeRpcProtocol.ValidateUniqueProperties(envelope);
            // JSON-RPC is bidirectional: {"id":"native:1","result":...} is a
            // reply, not an inbound call. Peer-supplied IDs never select authority.
            return envelope.TryGetProperty("method", out _) ? null : NativeRpcProtocol.ParseResponse(envelope);
        }
        catch (InvalidOperationException exception)
        {
            // JsonDocument defers decoding property names and string values.
            throw new InvalidDataException("The RPC envelope contains invalidly encoded text.", exception);
        }
    }

    private void AcceptResponse(NativeRpcResponseEnvelope envelope)
    {
        if (_pending.TryRemove(envelope.Id, out var ordinary))
        {
            RequestOutcome ordinaryOutcome;
            try
            {
                ordinaryOutcome = DecodeResponse(envelope);
            }
            catch (InvalidDataException)
            {
                ordinary.TrySetCanceled();
                throw;
            }
            if (ordinaryOutcome.Fault is { } fault)
            {
                ordinary.TrySetException(fault);
                // The initiating caller may have stopped waiting during the write.
                _ = ordinary.Task.Exception;
            }
            else
            {
                ordinary.TrySetResult(ordinaryOutcome.Result);
            }
            return;
        }

        lock (_outcomeGate)
        {
            if (!_pendingReleases.TryGetValue(envelope.Id, out var pending) || pending.Completion.Task.IsCompleted)
            {
                return;
            }
            var outcome = DecodeResponse(envelope);
            var cause = GetStopCause(pending.StartedAt, StopCause.None);
            pending.ReleaseAcknowledged = cause == StopCause.None &&
                outcome.Result is JsonValue value && value.TryGetValue<bool>(out var released) && released;
            pending.Completion.TrySetResult(cause == StopCause.None ? outcome : new(Cause: cause));
        }
    }

    private static RequestOutcome DecodeResponse(NativeRpcResponseEnvelope envelope)
    {
        if (envelope.Error is { } error)
        {
            NativeRpcProtocol.ValidateResponseError(error);

            return new(Fault: RpcFault.ProviderFailed("The provider rejected the invocation."));
        }

        return new(Result: NativeRpcProtocol.ToNode(envelope.Result));
    }

    private StopCause GetStopCause(long startedAt, StopCause cause)
    {
        // Use the time closure started, not the time its callback reached this
        // request. This also covers a deadline whose timer callback is delayed.
        var stoppedAt = _closeCause == StopCause.None ? options.TimeProvider.GetTimestamp() : _closedAt;
        if (options.TimeProvider.GetElapsedTime(startedAt, stoppedAt) >= options.ProviderInvocationTimeout)
        {
            return StopCause.TimedOut;
        }

        return _closeCause == StopCause.None ? cause : _closeCause;
    }

    public Task SendAsync(byte[] payload, CancellationToken cancellationToken) => WriteAsync(payload, null, isResponse: false, cancellationToken);

    private async Task WriteAsync(byte[] payload, PendingRelease? pending, bool isResponse, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        var notifyClosed = false;
        try
        {
            if (pending is null)
            {
                lock (_outcomeGate)
                {
                    if (_closeCause != StopCause.None)
                    {
                        throw new OperationCanceledException(_closed.Token);
                    }
                }
                await NativeRpcFraming.WriteAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                lock (_outcomeGate)
                {
                    if (pending.Completion.Task.IsCompleted)
                    {
                        return;
                    }
                    var cause = GetStopCause(pending.StartedAt, StopCause.None);
                    if (cause != StopCause.None)
                    {
                        pending.Completion.TrySetResult(new(Cause: cause));
                        return;
                    }
                }
                await NativeRpcFraming.WriteFrameAsync(stream, payload, () => _pendingReleases.TryAdd(pending.Id, pending),
                    cancellationToken).ConfigureAwait(false);
                pending.PayloadWritten = true;
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                lock (_outcomeGate)
                {
                    pending.FrameFlushed = true;
                    // The timer callback can be delayed past the actual deadline.
                    if (GetStopCause(pending.StartedAt, StopCause.None) == StopCause.TimedOut)
                    {
                        pending.FlushTimedOut = true;
                        pending.Completion.TrySetResult(new(Cause: StopCause.TimedOut));
                    }
                }
            }
        }
        catch (Exception error) when ((pending is not null || isResponse) &&
            (error is IOException or SocketException or ObjectDisposedException ||
             error is OperationCanceledException canceled && !IsCancellationFrom(canceled, cancellationToken)))
        {
            // Record the loss before a deadline or the next writer can observe
            // a still-open peer. Notify callbacks outside the write slot.
            var disconnected = IsTransportLoss(error);
            pending?.LocalWriteFailed = !disconnected;
            notifyClosed = RecordClose(disconnected ? StopCause.Disconnected : StopCause.WriteFailure);
            throw;
        }
        catch (OperationCanceledException) when (pending is { PayloadWritten: false })
        {
            // A canceled frame may already have written a header or partial payload.
            notifyClosed = RecordClose(StopCause.WriteFailure);
            throw;
        }
        finally
        {
            _writes.Release();
            if (notifyClosed)
            {
                NotifyClosed();
            }
        }
    }

    public void Dispose() => Close(StopCause.LocalShutdown);

    // A concurrent close can cancel our token without causing the I/O failure.
    private static bool IsCancellationFrom(OperationCanceledException error, CancellationToken token) =>
        error.CancellationToken == token && token.IsCancellationRequested;

    private void Close(StopCause cause)
    {
        if (RecordClose(cause))
        {
            NotifyClosed();
        }
    }

    private bool IsTransportLoss(Exception error) =>
        error is ObjectDisposedException or EndOfStreamException ||
        error is IOException { HResult: BrokenPipeHResult or PipeClosingHResult or PipeNotConnectedHResult } ||
        // The built-in named pipe can throw a plain IOException from its broken-state guard,
        // while native I/O errors carry their Win32 HRESULT or wrap a SocketException.
        (stream is NamedPipeServerStream { IsConnected: false } or NamedPipeClientStream { IsConnected: false } &&
            error is IOException { HResult: IoHResult, InnerException: null }) ||
        (error is IOException ? error.InnerException : error) is SocketException
        {
            SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or
                SocketError.NetworkReset or SocketError.NotConnected or SocketError.Shutdown
        };

    private void NotifyClosed()
    {
        try
        {
            _closed.Cancel();
        }
        finally
        {
            foreach (var (id, completion) in _pending)
            {
                if (_pending.TryRemove(id, out _))
                {
                    completion.TrySetCanceled(_closed.Token);
                }
            }
        }
    }

    private bool RecordClose(StopCause cause)
    {
        lock (_outcomeGate)
        {
            // Only the caller that records the cause can notify and drain.
            // Another close must not drain requests during its callbacks.
            if (_closeCause != StopCause.None)
            {
                return false;
            }
            _closedAt = options.TimeProvider.GetTimestamp();
            _closeCause = cause;

            return true;
        }
    }

    private readonly record struct RequestOutcome(JsonNode? Result = null, RpcFault? Fault = null, StopCause Cause = StopCause.None);

    private sealed class PendingRelease(string id, long startedAt)
    {
        public string Id { get; } = id;
        public long StartedAt { get; } = startedAt;
        public bool PayloadWritten { get; set; }
        public bool FrameFlushed { get; set; }
        public bool FlushTimedOut { get; set; }
        public bool LocalWriteFailed { get; set; }
        public bool ReleaseAcknowledged { get; set; }
        public TaskCompletionSource<RequestOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private enum StopCause
    {
        None,
        CallerCanceled,
        Disconnected,
        ProtocolFailure,
        ReadFailure,
        WriteFailure,
        LocalShutdown,
        TimedOut
    }
}
