// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias WatchHost;

using System.IO.Pipes;
using Microsoft.AspNetCore.InternalTesting;
using WatchHost::Aspire.Hosting.Dotnet.WatchHost;

namespace Aspire.Hosting.Dotnet.Tests.WatchHost;

/// <summary>
/// Plays the watcher's side of the resource pipe for the watch host's <c>proxy</c> command.
/// </summary>
internal sealed class FakeResourceServer
{
    /// <summary>
    /// Gets the pipe name. On Unix, .NET places a bare pipe name's socket in the temporary directory, and a short name
    /// keeps that path within the macOS limit of 104 bytes.
    /// </summary>
    public string PipeName { get; } = $"asp-w-{Guid.NewGuid():N}"[..18];

    /// <summary>
    /// Accepts the next connection and reads its protocol version and launch request.
    /// </summary>
    public async Task<ResourceConnection> AcceptAsync()
    {
        var pipe = new NamedPipeServerStream(
            PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
            await pipe.WaitForConnectionAsync(timeout.Token);
            var version = new byte[1];
            await pipe.ReadExactlyAsync(version, timeout.Token);
            var request = await ResourceProxy.ReadStringAsync(pipe, timeout.Token);
            return new ResourceConnection(pipe, version[0], request);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }
}

/// <summary>
/// One proxy connection, after its launch request.
/// </summary>
internal sealed class ResourceConnection(NamedPipeServerStream pipe, byte version, string request) : IAsyncDisposable
{
    public byte Version => version;

    public string Request => request;

    public async Task AcknowledgeAsync(byte acknowledgement)
    {
        await pipe.WriteAsync(new[] { acknowledgement });
        await pipe.FlushAsync();
    }

    public async Task WriteRecordAsync(byte type, string line)
    {
        await pipe.WriteAsync(new[] { type });
        await ResourceProxy.WriteStringAsync(pipe, line, CancellationToken.None);
        await pipe.FlushAsync();
    }

    /// <summary>
    /// Writes only the type byte of an output record, for a type that the proxy rejects.
    /// </summary>
    /// <remarks>
    /// The proxy ends the connection as soon as it reads a type it does not know, without reading the rest of the record.
    /// On Windows, a write to this pipe completes only once the proxy has read it, because the pipe has the default buffer
    /// quota of zero
    /// (<see href="https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-createnamedpipea#remarks"/>), so
    /// writing the rest of the record would fail with a broken pipe.
    /// </remarks>
    public async Task WriteRecordTypeAsync(byte type)
    {
        await pipe.WriteAsync(new[] { type });
        await pipe.FlushAsync();
    }

    /// <summary>
    /// Waits until the proxy closes its end of the pipe.
    /// </summary>
    public async Task WaitForProxyToDisconnectAsync()
    {
        var buffer = new byte[1];
        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        try
        {
            while (await pipe.ReadAsync(buffer, timeout.Token) > 0)
            {
            }
        }
        catch (IOException)
        {
            // A broken pipe is a disconnect too.
        }
    }

    public ValueTask DisposeAsync() => pipe.DisposeAsync();
}
