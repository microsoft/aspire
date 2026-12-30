// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Native.Rpc;
using Aspire.Hosting.Native.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Native.Core.Tests.TestServices;

internal sealed class ResourceReleaseTestPeerFactory(NativeServerOptions options,
    Func<CancellationToken, Task> beforeReleaseWrite) : INativeRpcPeerFactory
{
    public INativeRpcPeer Create(Stream stream) =>
        new NativeRpcPeer(new ResourceReleaseWriteStream(stream, beforeReleaseWrite), options, NullLogger.Instance);

    private sealed class ResourceReleaseWriteStream(Stream stream, Func<CancellationToken, Task> beforeReleaseWrite) : Stream
    {
        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => stream.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => stream.FlushAsync(cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            stream.ReadAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Framing writes its header and JSON payload separately; fail only the release payload.
            if (buffer.Span.IndexOf("\"method\":\"releaseIntegrationResource\""u8) >= 0)
            {
                await beforeReleaseWrite(cancellationToken);
            }
            await stream.WriteAsync(buffer, cancellationToken);
        }
    }
}
