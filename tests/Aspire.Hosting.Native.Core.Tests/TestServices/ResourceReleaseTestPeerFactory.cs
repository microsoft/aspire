// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Native.Rpc;
using Aspire.Hosting.Native.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Native.Core.Tests.TestServices;

internal sealed class ResourceReleaseTestPeerFactory(NativeServerOptions options,
    Func<INativeRpcPeer, CancellationToken, Task<JsonNode?>> release) : INativeRpcPeerFactory
{
    public INativeRpcPeer Create(Stream stream) => new ResourceReleaseTestPeer(new NativeRpcPeer(stream, options, NullLogger.Instance), release);

    private sealed class ResourceReleaseTestPeer(INativeRpcPeer peer,
        Func<INativeRpcPeer, CancellationToken, Task<JsonNode?>> release) : INativeRpcPeer
    {
        public CancellationToken Closed => peer.Closed;
        public Task RunAsync(Func<JsonElement, Task<byte[]?>> dispatch, CancellationToken cancellationToken) =>
            peer.RunAsync(dispatch, cancellationToken);
        public Task<JsonNode?> RequestAsync(string method, JsonArray arguments, CancellationToken cancellationToken) =>
            method == "releaseIntegrationResource" ? release(peer, cancellationToken) : peer.RequestAsync(method, arguments, cancellationToken);
        public Task SendAsync(byte[] payload, CancellationToken cancellationToken) => peer.SendAsync(payload, cancellationToken);
        public void Dispose() => peer.Dispose();
    }
}
