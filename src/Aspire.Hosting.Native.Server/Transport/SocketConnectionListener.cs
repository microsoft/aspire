// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net.Sockets;

namespace Aspire.Hosting.Native.Transport;

/// <summary>Owns bounded concurrent socket connections independently of their application protocol.</summary>
internal static class SocketConnectionListener
{
    public static Task RunAsync(Socket listener, int maximumConnections,
        Func<Stream, CancellationToken, Task> serve, CancellationToken cancellationToken) =>
        RunAsync(listener, maximumConnections, serve, cancellationToken,
            static (socket, token) => socket.AcceptAsync(token));

    internal static async Task RunAsync(Socket listener, int maximumConnections,
        Func<Stream, CancellationToken, Task> serve, CancellationToken cancellationToken,
        Func<Socket, CancellationToken, ValueTask<Socket>> acceptAsync)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(serve);
        ArgumentNullException.ThrowIfNull(acceptAsync);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConnections, 1);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clients = new List<Task>();
        var activeConnections = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await acceptAsync(listener, lifetime.Token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.OperationAborted && lifetime.IsCancellationRequested)
                {
                    // Windows can report an aborted socket operation when shutdown races an accept.
                    break;
                }
                try
                {
                    // Reap after accept: a client may have ended while accept was pending.
                    await Task.WhenAll(clients.Where(client => client.IsCompleted)).ConfigureAwait(false);
                    clients.RemoveAll(client => client.IsCompletedSuccessfully);
                    if (Volatile.Read(ref activeConnections) >= maximumConnections)
                    {
                        socket.Dispose();
                        continue;
                    }
                    Interlocked.Increment(ref activeConnections);
                    clients.Add(ServeAsync(socket));
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(clients).ConfigureAwait(false);
        }

        async Task ServeAsync(Socket socket)
        {
            try
            {
                using var stream = new NetworkStream(socket, ownsSocket: false);
                await serve(stream, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch
            {
                // Surface handler failures even when no further client connects.
                await lifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                // Release capacity before closing: a client that observes the close may reconnect at once,
                // and this task does not complete until after the socket is closed.
                Interlocked.Decrement(ref activeConnections);
                socket.Dispose();
            }
        }
    }
}
