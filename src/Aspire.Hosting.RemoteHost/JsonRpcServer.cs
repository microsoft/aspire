// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Aspire.Hosting.RemoteHost.CodeGeneration;
using Aspire.Hosting.RemoteHost.Diagnostics;
using Aspire.Hosting.RemoteHost.Language;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StreamJsonRpc;

namespace Aspire.Hosting.RemoteHost;

internal sealed class JsonRpcServer : BackgroundService
{
    private readonly string _socketPath;
    private readonly bool _useDefaultSocketPath;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<JsonRpcServer> _logger;
    private readonly RemoteHostProfilingTelemetry _profilingTelemetry;
    private readonly HashSet<Task> _clientTasks = [];
    private Socket? _listenSocket;
    private bool _disposed;
    private int _activeClientCount;
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public JsonRpcServer(
        IConfiguration configuration,
        IServiceScopeFactory scopeFactory,
        ILogger<JsonRpcServer> logger,
        RemoteHostProfilingTelemetry profilingTelemetry,
        ITemporaryStorage temporaryStorage)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _profilingTelemetry = profilingTelemetry;

        var socketPath = configuration["REMOTE_APP_HOST_SOCKET_PATH"];
        _useDefaultSocketPath = string.IsNullOrEmpty(socketPath);
        if (string.IsNullOrEmpty(socketPath) && OperatingSystem.IsWindows())
        {
            socketPath = Path.Combine(temporaryStorage.GetTempPath(), "aspire", "remote-app-host.sock");
        }
        else if (string.IsNullOrEmpty(socketPath))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                throw new InvalidOperationException("Cannot determine the user profile for the remote AppHost socket.");
            }
            // Reuse the per-user backchannel directory so the standalone fallback has
            // the same directory permissions as CLI-managed launches. The CLI normally
            // supplies its own randomized socket path.
            socketPath = Path.Combine(home, SocketDirectoryNames.Aspire, SocketDirectoryNames.Cli, SocketDirectoryNames.Backchannels, "remote-app-host.sock");
        }
        _socketPath = socketPath;
    }

    /// <summary>
    /// Completes once a client connection attempt can succeed. Faults or cancels if the server stops first.
    /// </summary>
    /// <remarks>
    /// <see cref="BackgroundService"/> runs <see cref="ExecuteAsync"/> asynchronously, so the host can finish
    /// starting before the named pipe or socket exists.
    /// </remarks>
    internal Task Listening => _listening.Task;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        ObserveExecuteTask();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (ExecuteTask is { IsCompleted: false } && cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Server shutdown was canceled before accepted client cleanup completed.");
        }
    }

    private void ObserveExecuteTask()
    {
        // ExecuteAsync may never run (for example, when already canceled), so observe ExecuteTask
        // to ensure Listening completes on every exit path.
        _ = ExecuteTask?.ContinueWith(
            static (task, state) =>
            {
                var listening = (TaskCompletionSource)state!;
                if (task.IsFaulted)
                {
                    listening.TrySetException(task.Exception!.InnerExceptions);
                    // ExecuteTask carries the failure; avoid a second UnobservedTaskException if nobody awaits Listening.
                    _ = listening.Task.Exception;
                }
                else
                {
                    listening.TrySetCanceled();
                }
            },
            _listening,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Starting RemoteAppHost JsonRpc Server on {SocketPath}...", _socketPath);
        var transport = OperatingSystem.IsWindows()
            ? RemoteHostProfilingTelemetry.Values.NamedPipe
            : RemoteHostProfilingTelemetry.Values.UnixDomainSocket;
        using var activity = _profilingTelemetry.StartJsonRpcListen(transport);
        using var clientCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                await StartNamedPipeServerAsync(activity, clientCancellation.Token).ConfigureAwait(false);
            }
            else
            {
                await StartUnixSocketServerAsync(activity, clientCancellation.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
        finally
        {
            // Close accepted connections even if the accept loop faults. Snapshot only after
            // accepting has ended, so no client scope can be added behind the shutdown join.
            // Each client task logs its own failure (see StartClientStreamHandler), so the join
            // doesn't rethrow it, which would also replace an exception from the accept loop.
            await clientCancellation.CancelAsync().ConfigureAwait(false);
            Task[] clientTasks;
            lock (_clientTasks)
            {
                clientTasks = _clientTasks.ToArray();
            }
            await Task.WhenAll(clientTasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _logger.LogInformation("Server stopped");
        _logger.LogInformation("Goodbye!");
    }

    private void StartClientStreamHandler(Stream clientStream, CancellationToken cancellationToken)
    {
        Task clientTask;
        try
        {
            // Accept transfers ownership even when shutdown races the queued work. Do not
            // pass the stopping token to Task.Run: canceling scheduling would leak the stream.
            clientTask = Task.Run(() => HandleClientStreamAsync(clientStream, ownsStream: true, cancellationToken), CancellationToken.None);
        }
        catch
        {
            clientStream.Dispose();
            throw;
        }

        lock (_clientTasks)
        {
            _clientTasks.Add(clientTask);
        }
        _ = clientTask.ContinueWith(
            static (task, state) =>
            {
                var server = (JsonRpcServer)state!;
                if (task.Exception is { } exception)
                {
                    server._logger.LogError(exception, "Accepted client cleanup failed.");
                }
                lock (server._clientTasks)
                {
                    server._clientTasks.Remove(task);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [SupportedOSPlatform("windows")]
    private async Task StartNamedPipeServerAsync(RemoteHostProfilingTelemetry.ActivityScope listenActivity, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting JsonRpc server on named pipe: {SocketPath}", _socketPath);

        // Create pipe security that only allows the current user to connect
        // This is equivalent to the Unix socket permission (owner read/write only)
        var pipeSecurity = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User ?? throw new UnauthorizedAccessException("The current Windows user has no security identifier.");
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            currentUser,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipeServer = null;
            try
            {
                _logger.LogDebug("Waiting for client connection...");

                // Create a new named pipe server for each connection with security restrictions
                pipeServer = NamedPipeServerStreamAcl.Create(
                    _socketPath,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity);

                listenActivity.AddJsonRpcServerListening();
                _listening.TrySetResult();
                await pipeServer.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                _logger.LogDebug("Client connected");
                var activeClientCount = Interlocked.Increment(ref _activeClientCount);
                listenActivity.AddJsonRpcClientConnected(activeClientCount);

                // Handle the connection in a separate task - pipe stream is owned by handler
                StartClientStreamHandler(pipeServer, cancellationToken);
                pipeServer = null;
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Server shutdown requested");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in server loop, retrying in 1 second...");
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Until a client handler owns the pipe, a canceled or failed accept must close it.
                pipeServer?.Dispose();
            }
        }
    }

    private async Task StartUnixSocketServerAsync(RemoteHostProfilingTelemetry.ActivityScope listenActivity, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting JsonRpc server on Unix domain socket: {SocketPath}", _socketPath);

        SocketPermissionHelper.CreateDirectory(Path.GetDirectoryName(_socketPath)!, repairExisting: _useDefaultSocketPath);

        // Delete existing socket file if it exists
        if (File.Exists(_socketPath))
        {
            File.Delete(_socketPath);
        }

        _listenSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        SocketPermissionHelper.Bind(_listenSocket, _socketPath);

        _listenSocket.Listen(10);
        listenActivity.AddJsonRpcServerListening();
        _listening.TrySetResult();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _logger.LogDebug("Waiting for client connection...");

                var clientSocket = await _listenSocket.AcceptAsync(cancellationToken).ConfigureAwait(false);

                _logger.LogDebug("Client connected");
                var activeClientCount = Interlocked.Increment(ref _activeClientCount);
                listenActivity.AddJsonRpcClientConnected(activeClientCount);

                // Handle the connection in a separate task - NetworkStream owns the socket
                NetworkStream stream;
                try
                {
                    stream = new NetworkStream(clientSocket, ownsSocket: true);
                }
                catch
                {
                    clientSocket.Dispose();
                    throw;
                }
                StartClientStreamHandler(stream, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Server shutdown requested");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in server loop, retrying in 1 second...");
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientStreamAsync(Stream clientStream, bool ownsStream, CancellationToken cancellationToken)
    {
        var clientId = Guid.NewGuid().ToString("N")[..8]; // Short client identifier
        var disconnectReason = "unknown";
        using var activity = _profilingTelemetry.StartJsonRpcConnection();

        try
        {
            // Service activation must stay inside the connection ownership boundary so setup
            // failures are logged and close the accepted stream instead of stranding the client.
            _logger.LogDebug("Creating DI scope for client {ClientId}", clientId);
            var scope = _scopeFactory.CreateAsyncScope();
            await using var _ = scope.ConfigureAwait(false);
            var clientService = scope.ServiceProvider.GetRequiredService<RemoteAppHostService>();
            var codeGenerationService = scope.ServiceProvider.GetRequiredService<CodeGenerationService>();
            var languageService = scope.ServiceProvider.GetRequiredService<LanguageService>();

            // Use System.Text.Json formatter instead of the default Newtonsoft.Json formatter
            var formatter = new SystemTextJsonFormatter();
            var handler = new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter);
            using var jsonRpc = new JsonRpc(handler, clientService)
            {
                ActivityTracingStrategy = new ActivityTracingStrategy()
            };

            // Allow concurrent message dispatch so cross-connection calls don't deadlock.
            // Without this, the default NonConcurrentSynchronizationContext serializes all
            // message processing per-connection, which deadlocks when one connection's
            // handler awaits a call on another connection's JsonRpc instance.
            jsonRpc.SynchronizationContext = null;

            // Keep wire tracing quiet unless trace logging is explicitly enabled. StreamJsonRpc
            // invokes trace listeners for every frame at Verbose, before ILogger can filter it.
            jsonRpc.TraceSource.Switch.Level = _logger.IsEnabled(LogLevel.Trace)
                ? System.Diagnostics.SourceLevels.Verbose
                : System.Diagnostics.SourceLevels.Warning;
            jsonRpc.TraceSource.Listeners.Add(new JsonRpcTraceListener(_logger, clientId));

            // Add the shared CodeGenerationService as an additional target for generateCode method
            jsonRpc.AddLocalRpcTarget(codeGenerationService);

            // Add the shared LanguageService as an additional target for language support methods
            jsonRpc.AddLocalRpcTarget(languageService);

            // Initialize the connection before dispatching requests: a host can register
            // immediately, and registration and callbacks both require this connection.
            clientService.SetClientConnection(jsonRpc);

            jsonRpc.StartListening();
            activity.AddJsonRpcListening();

            _logger.LogDebug("JsonRpc connection established for client {ClientId} (bidirectional)", clientId);

            // Wait for the connection to be closed by the client, an error, or cancellation
            using var registration = cancellationToken.Register(() =>
            {
                disconnectReason = "server shutdown";
                try { jsonRpc.Dispose(); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to close JsonRpc for client {ClientId} during server shutdown.", clientId);
                }
            });

            try
            {
                await jsonRpc.Completion.ConfigureAwait(false);
                disconnectReason = "graceful disconnect";
                _logger.LogDebug("Client {ClientId}: {DisconnectReason}", clientId, disconnectReason);
            }
            catch (ConnectionLostException ex)
            {
                disconnectReason = "connection lost (client disconnected unexpectedly)";
                _logger.LogDebug(ex, "Client {ClientId}: {DisconnectReason}", clientId, disconnectReason);
            }
            catch (ObjectDisposedException)
            {
                // This happens when server shutdown causes jsonRpc.Dispose()
                disconnectReason ??= "server shutdown";
                _logger.LogDebug("Client {ClientId}: {DisconnectReason}", clientId, disconnectReason);
            }
            catch (IOException ex)
            {
                disconnectReason = "stream closed (client terminated)";
                _logger.LogDebug(ex, "Client {ClientId}: {DisconnectReason}", clientId, disconnectReason);
            }
        }
        catch (IOException ex)
        {
            disconnectReason = "I/O error";
            activity.SetError(ex);
            _logger.LogWarning(ex, "Client {ClientId} I/O error", clientId);
        }
        catch (Exception ex)
        {
            disconnectReason = "unexpected error";
            activity.SetError(ex);
            _logger.LogError(ex, "Client {ClientId} unexpected error", clientId);
        }
        finally
        {
            // Clean up stream if we own it
            if (ownsStream)
            {
                try
                {
                    clientStream.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to close stream for client {ClientId}.", clientId);
                }
            }

            _logger.LogDebug("Connection cleanup completed for client {ClientId}", clientId);
            activity.AddJsonRpcConnectionClosed(disconnectReason);

            // Decrement active client count
            var remaining = Interlocked.Decrement(ref _activeClientCount);
            _logger.LogDebug("Active clients remaining: {RemainingClients}", remaining);
        }
    }

    public override void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;

            _listenSocket?.Dispose();

            // Only a filesystem listener that passed directory validation can own a socket file.
            if (_listenSocket is not null && File.Exists(_socketPath))
            {
                try
                {
                    File.Delete(_socketPath);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete socket file: {SocketPath}", _socketPath);
                }
            }

            _logger.LogDebug("JsonRpcServer disposed");
        }

        base.Dispose();
    }
}

/// <summary>
/// Forwards StreamJsonRpc trace output to ILogger for wire-level debugging.
/// </summary>
file sealed class JsonRpcTraceListener : System.Diagnostics.TraceListener
{
    private readonly ILogger _logger;
    private readonly string _clientId;

    public JsonRpcTraceListener(ILogger logger, string clientId)
    {
        _logger = logger;
        _clientId = clientId;
    }

    public override void Write(string? message) => _logger.LogDebug("[JsonRpc:{ClientId}] {Message}", _clientId, message);
    public override void WriteLine(string? message) => _logger.LogDebug("[JsonRpc:{ClientId}] {Message}", _clientId, message);

    public override void TraceEvent(System.Diagnostics.TraceEventCache? eventCache, string source, System.Diagnostics.TraceEventType eventType, int id, string? message)
    {
        _logger.LogDebug("[JsonRpc:{ClientId}:{EventType}] {Message}", _clientId, eventType, message);
    }

    public override void TraceEvent(System.Diagnostics.TraceEventCache? eventCache, string source, System.Diagnostics.TraceEventType eventType, int id, string? format, params object?[]? args)
    {
        if (format is not null && args is not null)
        {
            _logger.LogDebug("[JsonRpc:{ClientId}:{EventType}] {Message}", _clientId, eventType, string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
        }
    }
}
