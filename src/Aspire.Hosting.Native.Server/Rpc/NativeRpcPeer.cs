// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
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
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _writes = new(1);
    private readonly SemaphoreSlim _outbound = new(options.MaximumConcurrentRequests);
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly Lock _outcomeGate = new();
    private long _nextId;
    private int _running;
    private StopCause _closeCause;
    private long _closedAt;
    public CancellationToken Closed => _closed.Token;

    public async Task<JsonNode?> RequestAsync(string method, JsonArray arguments, CancellationToken cancellationToken)
    {
        var id = $"native:{Interlocked.Increment(ref _nextId)}";
        if (!_outbound.Wait(0, cancellationToken))
        {
            throw RpcFault.RpcBusy("The peer request limit was reached.");
        }
        var pending = new PendingRequest(options.TimeProvider.GetTimestamp());
        var completion = pending.Completion;
        _pending.TryAdd(id, pending);
        try
        {
            using var lifetime = new CancellationTokenSource();
            var writeFinished = false;
            Task? cancelWrite = null;
            using var callerStopped = cancellationToken.Register(() => Stop(StopCause.CallerCanceled));
            using var peerStopped = _closed.Token.Register(() => Stop(StopCause.Disconnected));
            await using var deadline = options.TimeProvider.CreateTimer(_ => Stop(StopCause.TimedOut), null,
                options.ProviderInvocationTimeout, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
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
            try
            {
                // The deadline covers both a blocked write and the provider reply.
                await WriteAsync(payload, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                lock (_outcomeGate)
                {
                    if (!completion.Task.IsCompleted)
                    {
                        var cause = GetStopCause(pending.StartedAt, StopCause.None);
                        if (cause == StopCause.None)
                        {
                            throw;
                        }
                        completion.TrySetResult(new(Cause: cause));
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

            var outcome = await completion.Task.ConfigureAwait(false);
            return outcome.Cause switch
            {
                StopCause.CallerCanceled => throw new OperationCanceledException(cancellationToken),
                StopCause.Disconnected => throw new OperationCanceledException(_closed.Token),
                StopCause.ProtocolFailure => throw RpcFault.ProviderFailed("The peer sent an invalid RPC message."),
                StopCause.TimedOut => throw RpcFault.ProviderTimeout("The provider invocation deadline was reached."),
                _ => outcome.Fault is { } fault ? throw fault : outcome.Result
            };

            void Stop(StopCause cause)
            {
                // Close publishes its cause before notifying any request. A
                // deadline firing during that fan-out cannot replace it.
                lock (_outcomeGate)
                {
                    completion.TrySetResult(new(Cause: GetStopCause(pending.StartedAt, cause)));
                    if (!writeFinished)
                    {
                        // Keep the write CTS alive until its callbacks finish,
                        // even if the request outcome was already available.
                        cancelWrite ??= lifetime.CancelAsync();
                    }
                }
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _outbound.Release();
        }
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
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or RpcFault)
        {
            Close(StopCause.ProtocolFailure);
            logger.LogWarning("Native connection closed: {ErrorType}.", exception.GetType().Name);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            Close(StopCause.Disconnected);
            logger.LogWarning("Native connection closed: {ErrorType}.", exception.GetType().Name);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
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
                await WriteAsync(response, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                Dispose();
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
        // Late replies after local cancellation are ignored, never treated as calls.
        if (!_pending.TryRemove(envelope.Id, out var pending))
        {
            return;
        }
        RequestOutcome outcome;
        if (envelope.Error is { } error)
        {
            NativeRpcProtocol.ValidateResponseError(error);
            outcome = new(Fault: RpcFault.ProviderFailed("The provider rejected the invocation."));
        }
        else
        {
            outcome = new(Result: NativeRpcProtocol.ToNode(envelope.Result));
        }
        lock (_outcomeGate)
        {
            var cause = GetStopCause(pending.StartedAt, StopCause.None);
            pending.Completion.TrySetResult(cause == StopCause.None ? outcome : new(Cause: cause));
        }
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

    public Task SendAsync(byte[] payload, CancellationToken cancellationToken) => WriteAsync(payload, cancellationToken);

    private async Task WriteAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await NativeRpcFraming.WriteAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public void Dispose() => Close(StopCause.Disconnected);

    private void Close(StopCause cause)
    {
        lock (_outcomeGate)
        {
            if (_closeCause != StopCause.None)
            {
                return;
            }
            _closedAt = options.TimeProvider.GetTimestamp();
            _closeCause = cause;
        }
        _closed.Cancel();
    }

    private readonly record struct RequestOutcome(JsonNode? Result = null, RpcFault? Fault = null, StopCause Cause = StopCause.None);

    private sealed class PendingRequest(long startedAt)
    {
        public long StartedAt { get; } = startedAt;
        public TaskCompletionSource<RequestOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private enum StopCause
    {
        None,
        CallerCanceled,
        Disconnected,
        ProtocolFailure,
        TimedOut
    }
}
