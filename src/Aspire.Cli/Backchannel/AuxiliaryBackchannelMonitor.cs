// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Aspire.Cli.Commands;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Git;
using Aspire.Cli.Telemetry;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Background service that monitors the auxiliary backchannel directory and maintains
/// connections to all running AppHost instances.
/// </summary>
internal sealed class AuxiliaryBackchannelMonitor(
    ILogger<AuxiliaryBackchannelMonitor> logger,
    CliExecutionContext executionContext,
    TimeProvider timeProvider,
    ProfilingTelemetry profilingTelemetry,
    FileLoggerProvider fileLoggerProvider) : BackgroundService, IAuxiliaryBackchannelMonitor, IAsyncDisposable
{
    /// <summary>
    /// Identifies the log written on each connect attempt, so tests can observe attempts without
    /// depending on the wording of the message.
    /// </summary>
    internal static EventId ConnectingToSocketEvent { get; } = new(1, nameof(ConnectingToSocketEvent));

    private static readonly TimeSpan s_monitorScanInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_maxRetryElapsed = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_maxRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_initialUnreachableRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_maxUnreachableRetryDelay = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, AppHostAuxiliaryBackchannel> _connectionsBySocketPath = new(StringComparers.FileSystemPath);
    private readonly IReadOnlyList<AppHostSocketDirectory> _socketDirectories = AppHostSocketManager.GetSocketDirectories(executionContext.HomeDirectory.FullName);

    // Track known socket files to detect additions and removals
    private readonly HashSet<string> _knownSocketPaths = new(StringComparers.FileSystemPath);

    // Sockets that exhausted the connect retry budget but that we are not allowed to delete.
    // See MarkUnreachable for why these need a backoff instead of an immediate retry.
    private readonly ConcurrentDictionary<string, UnreachableSocket> _unreachableSockets = new(StringComparers.FileSystemPath);
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    // First connection attempts to newly found sockets, keyed by socket path, which can outlive
    // _scanLock. Guarded by _scanLock.
    private readonly Dictionary<string, Task> _pendingConnects = new(StringComparers.FileSystemPath);
    private readonly TimeProvider _timeProvider = timeProvider;
    private event Action? ConnectionsChanged;

    /// <summary>
    /// Gets all active AppHost connections.
    /// </summary>
    public IEnumerable<IAppHostAuxiliaryBackchannel> Connections =>
        _connectionsBySocketPath.Values;

    public async IAsyncEnumerable<IReadOnlyList<IAppHostAuxiliaryBackchannel>> WatchConnectionsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default, bool readOnly = false)
    {
        if (readOnly)
        {
            // Polling also observes directories created after an initially empty discovery, without
            // creating those directories ourselves. This path owns no detached watcher tasks.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _timeProvider);
            HashSet<IAppHostAuxiliaryBackchannel>? previousConnections = null;
            do
            {
                await ScanAsync(cancellationToken, pruneOrphanedSockets: false, throwOnDiscoveryFailure: true).ConfigureAwait(false);
                var connections = Connections.ToList();
                if (previousConnections is null || !previousConnections.SetEquals(connections))
                {
                    // A new connection for the same AppHost must restart its resource subscription.
                    // Unchanged polls must not trigger another round of dashboard enrichment RPCs.
                    previousConnections = new(connections, ReferenceEqualityComparer.Instance);
                    yield return connections;
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
            yield break;
        }

        var connectionChanges = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions
        {
            SingleReader = true
        });
        void QueueConnectionChange() => connectionChanges.Writer.TryWrite(true);

        ConnectionsChanged += QueueConnectionChange;
        List<PhysicalFileProvider>? fileProviders = null;

        try
        {
            await ProcessDirectoryChangesAsync(cancellationToken, pruneOrphanedSockets: true, throwOnDiscoveryFailure: false).ConfigureAwait(false);
            var initialConnections = Connections.ToList();
            var previousConnections = new HashSet<IAppHostAuxiliaryBackchannel>(initialConnections, ReferenceEqualityComparer.Instance);
            yield return initialConnections;

            fileProviders = CreateFileProviders();

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(
                        fileProviders.Select((fileProvider, index) =>
                            WatchConnectionChangesAsync(fileProvider, _socketDirectories[index].SearchPattern, cancellationToken))).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Expected when the follow command stops.
                }
                finally
                {
                    connectionChanges.Writer.TryComplete();
                }
            }, CancellationToken.None);

            await foreach (var _ in connectionChanges.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var connections = Connections.ToList();

                // The initial scan and a filesystem change can both queue notifications for the
                // same connection set. Suppress them before consumers perform enrichment RPCs,
                // but preserve a replacement connection even when its AppHost path/PID matches.
                if (!previousConnections.SetEquals(connections))
                {
                    previousConnections = new(connections, ReferenceEqualityComparer.Instance);
                    yield return connections;
                }
            }
        }
        finally
        {
            ConnectionsChanged -= QueueConnectionChange;
            connectionChanges.Writer.TryComplete();
            DisposeFileProviders(fileProviders);
        }

        async Task WatchConnectionChangesAsync(IFileProvider fileProvider, string watchPattern, CancellationToken cancellationToken)
        {
            await foreach (var _ in WatchForChangesAsync(fileProvider, watchPattern, cancellationToken).ConfigureAwait(false))
            {
                await UpdateConnectionsAsync(cancellationToken).ConfigureAwait(false);
                QueueConnectionChange();
            }
        }
    }

    private void NotifyConnectionsChanged()
    {
        ConnectionsChanged?.Invoke();
    }

    /// <summary>
    /// Gets or sets the path to the selected AppHost. When set, this AppHost will be used for MCP operations.
    /// </summary>
    public string? SelectedAppHostPath { get; set; }

    /// <summary>
    /// Gets the currently selected AppHost connection based on the selection logic.
    /// </summary>
    public IAppHostAuxiliaryBackchannel? SelectedConnection
    {
        get
        {
            var selectedAppHostPath = SelectedAppHostPath;
            var connection = SelectConnection(Connections, ref selectedAppHostPath);

            // SelectConnection clears the selection when the chosen AppHost is gone.
            SelectedAppHostPath = selectedAppHostPath;
            return connection;
        }
    }

    /// <summary>
    /// Applies the AppHost selection policy: an explicit selection wins, then a single in-scope
    /// connection, then whatever is available.
    /// </summary>
    /// <remarks>
    /// Kept separate from the property so test doubles can reuse the real policy instead of carrying
    /// their own copy of it, which would let the two drift and make selection tests vacuous.
    /// </remarks>
    /// <param name="connections">The currently established connections.</param>
    /// <param name="selectedAppHostPath">
    /// The explicitly selected AppHost path. Set to <see langword="null"/> when it no longer matches
    /// any connection, so the caller stops trying to honor a selection that has gone away.
    /// </param>
    internal static IAppHostAuxiliaryBackchannel? SelectConnection(
        IEnumerable<IAppHostAuxiliaryBackchannel> connections,
        ref string? selectedAppHostPath)
    {
        var candidates = connections.ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        // Check if a specific AppHost was selected
        if (!string.IsNullOrEmpty(selectedAppHostPath))
        {
            var selectedPath = selectedAppHostPath;
            var selectedConnection = candidates.FirstOrDefault(c =>
                c.AppHostInfo?.AppHostPath is { } candidatePath &&
                AppHostPathComparer.PathsEqual(candidatePath, selectedPath));

            if (selectedConnection != null)
            {
                return selectedConnection;
            }

            // Clear the selection since the AppHost is no longer available
            selectedAppHostPath = null;
        }

        // Look for in-scope connections
        var inScopeConnections = candidates.Where(c => c.IsInScope).ToList();

        if (inScopeConnections.Count == 1)
        {
            return inScopeConnections[0];
        }

        // Fall back to the first available connection
        return candidates[0];
    }

    /// <summary>
    /// Gets all connections that are within the scope of the specified working directory.
    /// </summary>
    public IReadOnlyList<IAppHostAuxiliaryBackchannel> GetConnectionsForWorkingDirectory(DirectoryInfo workingDirectory)
    {
        return Connections
            .Where(c => IsAppHostInScopeOfDirectory(c.AppHostInfo?.AppHostPath, workingDirectory.FullName))
            .ToList();
    }

    /// <summary>
    /// Determines whether <paramref name="appHostPath"/> lives within <paramref name="workingDirectory"/>
    /// and in the same git worktree. Nested linked worktrees are out of scope of the primary checkout.
    /// This is the single in-scope implementation shared by <see cref="IsAppHostInScope"/>.
    /// </summary>
    internal static bool IsAppHostInScopeOfDirectory(string? appHostPath, string workingDirectory)
    {
        if (string.IsNullOrEmpty(appHostPath))
        {
            return false;
        }

        // Resolve symlinks and filesystem aliases on both operands. The OS reports a process's
        // current directory in physical form (for example macOS temp dirs under /var -> /private/var),
        // while a file-based AppHost can report its path unresolved, so comparing without filesystem
        // normalization would treat an in-scope AppHost as out of scope.
        var normalizedWorkingDirectory = PathNormalizer.ResolveToFilesystemPath(workingDirectory);
        var normalizedAppHostPath = PathNormalizer.ResolveToFilesystemPath(appHostPath);

        // Check if the AppHost path is within the working directory
        var relativePath = Path.GetRelativePath(normalizedWorkingDirectory, normalizedAppHostPath);
        if (relativePath.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        // Path containment alone treats a nested linked worktree (for example
        // repo/.worktrees/feature) as in-scope of the primary checkout. Stop and ps
        // should stay inside the current worktree unless --apphost/--all is used.
        return GitWorktree.IsSameWorktreeScope(normalizedAppHostPath, normalizedWorkingDirectory);
    }

    /// <summary>
    /// Triggers an immediate scan of the backchannels directory for new/removed AppHosts.
    /// </summary>
    public Task ScanAsync(CancellationToken cancellationToken = default, bool pruneOrphanedSockets = true, bool throwOnDiscoveryFailure = false, bool requireIdentifiedLiveAppHosts = false)
    {
        return ProcessDirectoryChangesAsync(cancellationToken, pruneOrphanedSockets, throwOnDiscoveryFailure, requireIdentifiedLiveAppHosts);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // First-run UI can delay command selection. Wait until selection or shutdown
            // instead of permanently disabling monitoring after an arbitrary timeout.
            var command = await executionContext.CommandSelected.Task.WaitAsync(stoppingToken).ConfigureAwait(false);

            // Only the MCP server commands rely on this service; other commands scan on demand or
            // watch for themselves. Without it an MCP server keeps using the AppHosts it already
            // knows and does not notice on its own when another one starts.
            // 'aspire mcp start' is the legacy spelling of 'aspire agent mcp'.
            if (command is not (AgentMcpCommand or McpStartCommand))
            {
                logger.LogDebug("Current command is not an MCP server command. Auxiliary backchannel monitoring disabled.");
                return;
            }

            logger.LogInformation("Starting auxiliary backchannel monitor for {CommandType}", command.GetType().Name);

            // Poll instead of watching the socket directories. A watcher reports only changes to the
            // set of files, so it misses a socket that appears while it is being armed, and never
            // triggers the retry of a socket whose backoff has expired or whose connection attempt
            // was cancelled. A scan that finds nothing new only lists the directories.
            using var timer = new PeriodicTimer(s_monitorScanInterval, _timeProvider);
            do
            {
                await ProcessDirectoryChangesAsync(stoppingToken, pruneOrphanedSockets: true, throwOnDiscoveryFailure: false).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Auxiliary backchannel monitor stopping");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in auxiliary backchannel monitor");
        }
        finally
        {
            // Clean up all connections in parallel
            var connections = new List<IAppHostAuxiliaryBackchannel>();
            foreach (var socketPath in _connectionsBySocketPath.Keys)
            {
                if (_connectionsBySocketPath.TryRemove(socketPath, out var connection))
                {
                    connections.Add(connection);
                }
            }

            // DisposeAsync awaits ExecuteTask, including this cleanup, if the host's shutdown
            // timeout expires and StopAsync returns before the AppHosts finish closing.
            await Task.WhenAll(connections.Select(DisconnectAsync)).ConfigureAwait(false);
        }
    }

    private async Task UpdateConnectionsAsync(CancellationToken cancellationToken)
    {
        await ProcessDirectoryChangesAsync(cancellationToken, pruneOrphanedSockets: true, throwOnDiscoveryFailure: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a polling file provider for every directory that can contain backchannel sockets.
    /// </summary>
    /// <remarks>
    /// The directories are created first because <see cref="PhysicalFileProvider"/> requires an
    /// existing root, and because sockets from older AppHosts still land in the legacy location.
    /// Polling is enabled because the sockets are created by other processes and native change
    /// notifications for socket files are not reliable across platforms.
    /// </remarks>
    private List<PhysicalFileProvider> CreateFileProviders()
    {
        var fileProviders = new List<PhysicalFileProvider>(_socketDirectories.Count);
        try
        {
            foreach (var socketDirectory in _socketDirectories)
            {
                Directory.CreateDirectory(socketDirectory.DirectoryPath);
                fileProviders.Add(new PhysicalFileProvider(socketDirectory.DirectoryPath)
                {
                    UsePollingFileWatcher = true,
                    UseActivePolling = true
                });
            }
        }
        catch
        {
            // Each provider already constructed owns an active polling timer, and the caller's
            // finally only runs once this method returns a list to assign, so a failure partway
            // through the loop would leak every provider created before it.
            DisposeFileProviders(fileProviders);
            throw;
        }

        return fileProviders;
    }

    /// <summary>
    /// Stops monitoring and closes the connections this monitor owns.
    /// </summary>
    /// <remarks>
    /// One-shot commands such as <c>aspire ps</c> borrow these connections. Closing them here, when the
    /// CLI host is disposed, lets each AppHost observe a clean disconnect instead of a reset at process exit.
    /// </remarks>
    public override void Dispose()
    {
        base.Dispose();

        foreach (var socketPath in _connectionsBySocketPath.Keys)
        {
            if (_connectionsBySocketPath.TryRemove(socketPath, out var connection))
            {
                connection.Dispose();
            }
        }
    }

    /// <summary>
    /// Stops monitoring and closes the monitor-owned connections gracefully, so AppHosts see clean
    /// disconnects when the CLI exits.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        base.Dispose();

        if (ExecuteTask is { } executeTask)
        {
            try
            {
                await executeTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error closing auxiliary backchannel connections during shutdown");
            }
        }

        var connections = new List<AppHostAuxiliaryBackchannel>();
        foreach (var socketPath in _connectionsBySocketPath.Keys)
        {
            if (_connectionsBySocketPath.TryRemove(socketPath, out var connection))
            {
                connections.Add(connection);
            }
        }

        await Task.WhenAll(connections.Select(static connection => connection.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    private static void DisposeFileProviders(List<PhysicalFileProvider>? fileProviders)
    {
        if (fileProviders is null)
        {
            return;
        }

        foreach (var fileProvider in fileProviders)
        {
            fileProvider.Dispose();
        }
    }

    private async Task<IReadOnlyList<Task>> ProcessDirectoryChangesAsync(CancellationToken cancellationToken, bool pruneOrphanedSockets, bool throwOnDiscoveryFailure, bool requireIdentifiedLiveAppHosts = false)
    {
        var connectTasks = new List<Task>();
        List<Task> earlierConnectTasks = [];
        var failedSockets = new ConcurrentBag<string>();
        Exception? discoveryFailure = null;
        IReadOnlyList<IAppHostSocket> currentSockets = [];

        await _scanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            currentSockets = AppHostSocketManager.FindSockets(
                executionContext.HomeDirectory.FullName, Environment.ProcessId, logger,
                throwOnDiscoveryFailure, out var orphanedSockets);
            if (pruneOrphanedSockets)
            {
                foreach (var orphanedSocket in orphanedSockets)
                {
                    TryDeleteStaleSocket(orphanedSocket);
                }
            }

            var currentSocketPaths = currentSockets.Select(socket => socket.SocketPath).ToHashSet(StringComparers.FileSystemPath);

            // Find new sockets (files that exist now but weren't known before), plus previously
            // unreachable sockets whose backoff has expired.
            var newSockets = currentSockets
                .Where(socket => !_knownSocketPaths.Contains(socket.SocketPath) || TryClaimRetry(socket.SocketPath))
                .ToList();
            // A socket becomes known before its connection is established, so an overlapping scan
            // doesn't see it as new. Collect those earlier attempts so this scan can wait for them
            // too, instead of reporting a partial set of AppHosts. Retries of unreachable sockets
            // are left out: they usually fail, and waiting on them would slow every overlapping scan.
            foreach (var completed in _pendingConnects.Where(pending => pending.Value.IsCompleted).Select(pending => pending.Key).ToList())
            {
                _pendingConnects.Remove(completed);
            }
            earlierConnectTasks = _pendingConnects.Values.ToList();

            connectTasks.EnsureCapacity(newSockets.Count);
            foreach (var newSocket in newSockets)
            {
                logger.LogDebug("Socket created: {SocketPath}", newSocket.SocketPath);
                var isFirstAttempt = !_knownSocketPaths.Contains(newSocket.SocketPath);
                var connectTask = TryConnectToSocketAsync(newSocket, failedSockets, pruneOrphanedSockets, cancellationToken);
                if (isFirstAttempt)
                {
                    _pendingConnects[newSocket.SocketPath] = connectTask;
                }
                connectTasks.Add(connectTask);
            }

            // Find removed files (files that were known but no longer exist)
            var removedFiles = _knownSocketPaths.Except(currentSocketPaths, StringComparers.FileSystemPath).ToList();
            foreach (var removedFile in removedFiles)
            {
                logger.LogDebug("Socket deleted: {SocketPath}", removedFile);
                ClearUnreachable(removedFile);
                if (_connectionsBySocketPath.TryRemove(removedFile, out var connection))
                {
                    _ = Task.Run(async () => await DisconnectAsync(connection).ConfigureAwait(false), CancellationToken.None);
                }
            }

            // Update the known files set
            _knownSocketPaths.Clear();
            foreach (var socketPath in currentSocketPaths)
            {
                _knownSocketPaths.Add(socketPath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error processing directory changes");
            if (throwOnDiscoveryFailure)
            {
                discoveryFailure = ex;
            }
        }
        finally
        {
            _scanLock.Release();
        }

        // Wait for connection attempts to complete, then clean up failed sockets
        if (connectTasks.Count > 0)
        {
            await Task.WhenAll(connectTasks).ConfigureAwait(false);
        }

        // Remove failed sockets from known files so they can be retried on next scan. This has to
        // happen before anything below that can throw, or those sockets are never tried again.
        // This reacquires the lock because _knownSocketPaths is a plain HashSet and a concurrent scan
        // (the public ScanAsync or either directory watcher) clears and repopulates it inside the lock.
        if (!failedSockets.IsEmpty)
        {
            // Not cancellable: a cancelled scan must still release the sockets it gave up on.
            await _scanLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var failedSocket in failedSockets)
                {
                    if (_knownSocketPaths.Remove(failedSocket))
                    {
                        logger.LogDebug("Marked failed socket for retry on next scan: {SocketPath}", failedSocket);
                    }
                }
            }
            finally
            {
                _scanLock.Release();
            }
        }

        if (earlierConnectTasks.Count > 0)
        {
            // Only completion matters here. The scan that started an attempt observes its outcome,
            // including cancellation by that scan's token, which must not cancel this one.
            await Task.WhenAny(Task.WhenAll(earlierConnectTasks)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (discoveryFailure is not null)
        {
            ExceptionDispatchInfo.Capture(discoveryFailure).Throw();
        }

        if (requireIdentifiedLiveAppHosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var socket in currentSockets)
            {
                if (socket.ProcessId is { } pid &&
                    (!_connectionsBySocketPath.TryGetValue(socket.SocketPath, out var connection) ||
                     string.IsNullOrWhiteSpace(connection.AppHostInfo?.AppHostPath)) &&
                    BackchannelConstants.ProcessExists(pid))
                {
                    // A socket name identifies a process, but not the install tree it uses.
                    throw new InvalidOperationException($"Could not identify the running AppHost with process ID {pid}. Stop it or wait for it to become reachable, then retry.");
                }
            }
        }

        return connectTasks;
    }

    internal async Task TryConnectToSocketAsync(IAppHostSocket appHostSocket, ConcurrentBag<string> failedSockets, bool pruneOrphanedSockets, CancellationToken cancellationToken)
    {
        var socketPath = appHostSocket.SocketPath;

        // Check if we're already connected to this specific socket
        if (_connectionsBySocketPath.ContainsKey(socketPath))
        {
            logger.LogDebug("Already connected to socket: {SocketPath}", socketPath);
            return;
        }

        var pid = appHostSocket.ProcessId;
        var maxElapsed = s_maxRetryElapsed;
        var delay = TimeSpan.FromMilliseconds(100);
        var maxDelay = s_maxRetryDelay;
        var start = _timeProvider.GetUtcNow();
        var isFirstAttempt = true;
        Socket? socket = null;

        while (_timeProvider.GetUtcNow() - start < maxElapsed)
        {
            try
            {
                if (!isFirstAttempt)
                {
                    // Give the socket a moment to be ready (exponential backoff)
                    await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, maxDelay.TotalMilliseconds));
                }

                if (isFirstAttempt)
                {
                    logger.LogInformation(ConnectingToSocketEvent, "Connecting to auxiliary socket: {SocketPath}", socketPath);
                }
                else
                {
                    logger.LogDebug("Retrying connection to auxiliary socket: {SocketPath}", socketPath);
                }

                // Connect to the Unix socket
                socket = await appHostSocket.ConnectAsync(cancellationToken).ConfigureAwait(false);
                break; // Success - exit retry loop
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                socket?.Dispose();
                socket = null;

                // A refusal on a pidless socket (the pre-9.3 format) carries no ownership information,
                // so age is the only available signal: anything past the bind grace window is treated
                // as stale and reclaimed.
                //
                // A refusal on a PID-qualified socket is retried instead. FindSockets already excluded
                // sockets whose owning process is gone, so reaching here usually means the AppHost is
                // mid-startup. It can also mean the AppHost died and an unrelated process inherited its
                // PID, but a refusal cannot distinguish the two: macOS also reports ECONNREFUSED for a
                // live listener with a full backlog. Deleting a live AppHost's socket would make it
                // undiscoverable for the rest of its lifetime, so the retry budget is spent and the
                // socket is then parked by MarkUnreachable rather than reclaimed.
                // TODO: Remove old format support after 9.3 is widely adopted (target: 10.0 release)
                if (isFirstAttempt && !pid.HasValue)
                {
                    // Old format socket - use file age heuristic for backward compatibility
                    var fileInfo = new FileInfo(socketPath);
                    if (fileInfo.Exists)
                    {
                        var socketAge = _timeProvider.GetUtcNow() - fileInfo.CreationTimeUtc;
                        if (socketAge.TotalMilliseconds < 500)
                        {
                            logger.LogDebug("Socket connection refused but file is new ({Age}ms old), will retry: {SocketPath}", (int)socketAge.TotalMilliseconds, socketPath);
                            isFirstAttempt = false;
                            continue;
                        }
                    }

                    logger.LogDebug("Socket connection refused (stale socket): {SocketPath}", socketPath);
                    if (pruneOrphanedSockets)
                    {
                        // Only age marked this socket stale, so explain successful removals as well.
                        if (TryDeleteStaleSocket(appHostSocket))
                        {
                            fileLoggerProvider.RetainLogFile();
                        }

                        failedSockets.Add(socketPath);
                    }
                    else
                    {
                        // Read-only discovery cannot reclaim legacy sockets, but must retain the
                        // same bounded retry cost as PID-qualified unreachable sockets.
                        MarkUnreachable(socketPath, LogLevel.Debug);
                    }
                    return;
                }

                logger.LogDebug("Socket not ready yet, will retry: {SocketPath}", socketPath);
                isFirstAttempt = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The socket is already known, so without this no later scan would try it again.
                socket?.Dispose();
                logger.LogDebug("Cancelled while connecting to socket: {SocketPath}", socketPath);
                failedSockets.Add(socketPath);
                return;
            }
            catch (Exception ex)
            {
                socket?.Dispose();

                // Persistent failures repeat on every run. For commands that may discard their log,
                // keep the exception only on the first report, as for handshake failures below.
                LogConnectionFailure(ex, socketPath, TryRecordFirstReport(socketPath, LogLevel.Error));
                return;
            }
        }

        if (socket is null || !socket.Connected)
        {
            logger.LogDebug("Socket connection timed out after {ElapsedSeconds} seconds: {SocketPath}", maxElapsed.TotalSeconds, socketPath);
            if (pid is { } pidValue && !BackchannelConstants.ProcessExists(pidValue))
            {
                if (pruneOrphanedSockets)
                {
                    TryDeleteStaleSocket(appHostSocket);
                }
                failedSockets.Add(socketPath);
                return;
            }

            MarkUnreachable(socketPath, LogLevel.Debug);
            return;
        }

        try
        {
            // Determine if this AppHost is in scope of the MCP server's working directory
            // We need to do a quick check before full connection to avoid unnecessary work
            var isInScope = true; // Will be updated after we get appHostInfo

            // Use the centralized factory to create the connection
            // This ensures capabilities are always fetched
            var connection = await AppHostAuxiliaryBackchannel.CreateFromSocketAsync(appHostSocket, isInScope, logger, profilingTelemetry, socket, cancellationToken).ConfigureAwait(false);

            // Update isInScope based on actual appHostInfo now that we have it
            connection.IsInScope = IsAppHostInScope(connection.AppHostInfo?.AppHostPath);

            // Set up disconnect handler
            connection.Rpc!.Disconnected += (sender, args) =>
            {
                logger.LogInformation("Disconnected from AppHost at {SocketPath}: {Reason}", socketPath, args.Reason);
                if (_connectionsBySocketPath.TryRemove(socketPath, out var conn))
                {
                    _ = Task.Run(async () => await DisconnectAsync(conn).ConfigureAwait(false));
                    NotifyConnectionsChanged();
                }
            };

            if (_connectionsBySocketPath.TryAdd(socketPath, connection))
            {
                ClearUnreachable(socketPath);
                logger.LogInformation(
                    "Successfully connected to AppHost at {SocketPath}. " +
                    "AppHost Path: {AppHostPath}, " +
                    "AppHost PID: {AppHostPid}, " +
                    "CLI PID: {CliPid}, " +
                    "In Scope: {InScope}, " +
                    "Supports V2: {SupportsV2}",
                    socketPath,
                    connection.AppHostInfo?.AppHostPath ?? "N/A",
                    connection.AppHostInfo?.ProcessId.ToString(CultureInfo.InvariantCulture) ?? "N/A",
                    connection.AppHostInfo?.CliProcessId?.ToString(CultureInfo.InvariantCulture) ?? "N/A",
                    connection.IsInScope,
                    connection.SupportsV2);

                NotifyConnectionsChanged();
            }
            else
            {
                logger.LogWarning("Failed to add connection for socket {SocketPath}", socketPath);
                await DisconnectAsync(connection).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up, which says nothing about this socket. Leave it unpenalized and let
            // the next scan try it again.
            logger.LogDebug("Cancelled while establishing the backchannel for socket: {SocketPath}", socketPath);
            failedSockets.Add(socketPath);
        }
        catch (Exception ex)
        {
            // The connect succeeded, so the AppHost is listening; only the RPC handshake failed.
            // Back off rather than adding to failedSockets: that would drop the socket from
            // _knownSocketPaths and make it look new again, so every later scan would pay a full
            // connect plus handshake, which is the unbounded-cost shape MarkUnreachable exists to
            // prevent. An AppHost that was merely mid-startup still recovers once the delay expires.
            // Logging an exception keeps the log file, so discardable polling commands report the
            // exception only on the first run that reports this socket.
            LogConnectionFailure(ex, socketPath, MarkUnreachable(socketPath, LogLevel.Error));
        }
    }

    // Only commands that may discard their logs need repeat failures downgraded. Other commands keep
    // their logs anyway and should preserve the full exception, including when console logging is enabled.
    private void LogConnectionFailure(Exception ex, string socketPath, bool isFirstReport)
    {
        if (ShouldReportFailure(isFirstReport))
        {
            logger.LogError(ex, "Failed to connect to socket: {SocketPath}", socketPath);
        }
        else
        {
            logger.LogDebug("Failed to connect to previously reported socket {SocketPath}: {Message}", socketPath, ex.Message);
        }
    }

    // Logging an exception keeps the log file, so a cleanup failure that repeats on every run is
    // reported in full only once for commands that may discard their log.
    private bool TryDeleteStaleSocket(IAppHostSocket socket)
    {
        if (socket.TryDelete(out var failure))
        {
            return true;
        }

        if (failure is null)
        {
            return false;
        }

        if (ShouldReportFailure(
            CanSaveSocketReport(LogLevel.Debug)
                && UnreachableSocketReports.TryRecordFirstCleanupAttempt(executionContext.LogsDirectory.FullName, socket.SocketPath)))
        {
            logger.LogDebug(failure, "Failed to clean up backchannel socket file: {SocketPath}", socket.SocketPath);
        }
        else
        {
            logger.LogDebug("Failed to clean up previously reported backchannel socket file {SocketPath}: {Message}", socket.SocketPath, failure.Message);
        }

        return false;
    }

    // Reports a socket failure at full severity unless it repeats an earlier report and would only
    // make a discardable log worth keeping.
    private bool ShouldReportFailure(bool isFirstReport)
        => isFirstReport || !fileLoggerProvider.MayDiscardLogOnSuccess || executionContext.ConsoleLogLevel is not null;

    private bool IsAppHostInScope(string? appHostPath)
        => IsAppHostInScopeOfDirectory(appHostPath, executionContext.WorkingDirectory.FullName);

    /// <summary>
    /// Claims a due retry for <paramref name="socketPath"/>, deferring it again so that only one scan
    /// retries a given socket at a time.
    /// </summary>
    /// <remarks>
    /// Sockets are selected under <see cref="_scanLock"/>, but the connect attempts are awaited after it
    /// is released and the backoff is only escalated once the retry budget is exhausted. A scan that
    /// overlaps that window would otherwise re-select the same socket and start a second connect loop,
    /// so a single stale socket could still fan out concurrent retries and defeat the backoff. New
    /// sockets need no equivalent claim because <see cref="_knownSocketPaths"/> is repopulated before
    /// the lock is released.
    /// <para>
    /// The delay is carried forward unchanged so that <see cref="MarkUnreachable"/> keeps doubling from
    /// the same point, and the compare-and-swap makes the claim safe even for callers outside the lock.
    /// </para>
    /// </remarks>
    private bool TryClaimRetry(string socketPath)
    {
        if (!_unreachableSockets.TryGetValue(socketPath, out var state))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (now < state.RetryAfter)
        {
            return false;
        }

        return _unreachableSockets.TryUpdate(socketPath, new UnreachableSocket(now + state.Delay, state.Delay), state);
    }

    /// <summary>
    /// Schedules a backed-off retry for a socket we cannot establish a backchannel over but that we
    /// are not permitted to delete.
    /// </summary>
    /// <remarks>
    /// A connect that fails with <see cref="SocketError.ConnectionRefused"/> cannot distinguish an
    /// orphaned socket whose owner's PID has been recycled (so the liveness check wrongly reports the
    /// owner is alive) from a healthy AppHost whose listen backlog is momentarily full. On macOS both
    /// produce ECONNREFUSED. Deleting is therefore unsafe: an AppHost never recreates its socket file,
    /// so removing a live one makes it undiscoverable for the rest of its lifetime, whereas keeping an
    /// orphan only wastes a connect attempt.
    /// <para>
    /// Simply retrying is not viable either. Retry candidates are chosen by diffing against
    /// <see cref="_knownSocketPaths"/>, so re-arming an unreachable socket makes every later scan pay
    /// the full <see cref="s_maxRetryElapsed"/> budget again, indefinitely. Backing off keeps the
    /// recovery path for a transiently saturated AppHost while bounding the cost of an orphan.
    /// </para>
    /// <para>
    /// The delay is measured with <see cref="_timeProvider"/> rather than a monotonic source because a
    /// wall-clock adjustment can only make a retry happen early or late. Unlike comparing timestamps
    /// across processes, it cannot produce a wrong liveness verdict.
    /// </para>
    /// </remarks>
    /// <param name="socketPath">The unreachable socket.</param>
    /// <param name="reportLevel">The level at which the caller reports why the socket is unreachable.</param>
    /// <returns>
    /// <see langword="true"/> when this run keeps its log for the socket: either it is the first to report it, or
    /// an earlier report could not be confirmed because the marker could not be read or written.
    /// </returns>
    private bool MarkUnreachable(string socketPath, LogLevel reportLevel)
    {
        var now = _timeProvider.GetUtcNow();
        var state = _unreachableSockets.AddOrUpdate(
            socketPath,
            _ => new UnreachableSocket(now + s_initialUnreachableRetryDelay, s_initialUnreachableRetryDelay),
            (_, existing) =>
            {
                var delay = TimeSpan.FromTicks(Math.Min(existing.Delay.Ticks * 2, s_maxUnreachableRetryDelay.Ticks));
                return new UnreachableSocket(now + delay, delay);
            });

        // A successful one-shot command such as `aspire ps` omits this socket from its results without
        // saying why, and on most paths only Debug lines record the reason, so keep the log of the first run
        // that reports this socket. Polling commands would otherwise keep a log on every run and evict older
        // retained logs.
        var isFirstReport = TryRecordFirstReport(socketPath, reportLevel);
        if (isFirstReport)
        {
            fileLoggerProvider.RetainLogFile();
        }
        logger.LogDebug(
            "Socket unreachable, deferring retry for {DelaySeconds}s: {SocketPath}",
            state.Delay.TotalSeconds,
            socketPath);
        return isFirstReport;
    }

    // The marker suppresses this report on later runs, so record it only when this run's log can hold the
    // report. Otherwise a filtered `--log-level` run would suppress this socket's report in every later discardable run.
    private bool TryRecordFirstReport(string socketPath, LogLevel reportLevel)
        => CanSaveSocketReport(reportLevel)
            && UnreachableSocketReports.TryRecordFirstReport(executionContext.LogsDirectory.FullName, socketPath);

    private bool CanSaveSocketReport(LogLevel reportLevel)
        => fileLoggerProvider.CanWrite && logger.IsEnabled(reportLevel);

    private void ClearUnreachable(string socketPath) => _unreachableSockets.TryRemove(socketPath, out _);

    private static async Task DisconnectAsync(IAppHostAuxiliaryBackchannel connection)
    {
        try
        {
            if (connection is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                connection.Dispose();
            }
        }
        catch
        {
            // Ignore disposal errors
        }
    }

    /// <summary>
    /// Watches for file changes in the backchannels directory using change tokens.
    /// </summary>
    private static async IAsyncEnumerable<bool> WatchForChangesAsync(IFileProvider fileProvider, string watchPattern, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var changeToken = fileProvider.Watch(watchPattern);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var registration = changeToken.RegisterChangeCallback(state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), tcs);
            using var cancellationRegistration = cancellationToken.Register(() => tcs.TrySetCanceled());

            bool changed;
            try
            {
                changed = await tcs.Task.ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                yield break;
            }

            yield return changed;
        }
    }

    /// <summary>
    /// Backoff state for a socket that could not be reached and cannot safely be deleted.
    /// </summary>
    /// <param name="RetryAfter">The earliest time another connect attempt should be made.</param>
    /// <param name="Delay">The delay that produced <paramref name="RetryAfter"/>, doubled on each successive failure.</param>
    private sealed record UnreachableSocket(DateTimeOffset RetryAfter, TimeSpan Delay);
}
