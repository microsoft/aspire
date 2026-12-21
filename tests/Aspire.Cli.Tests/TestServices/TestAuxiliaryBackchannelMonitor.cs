// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Aspire.Cli.Backchannel;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class TestAuxiliaryBackchannelMonitor : IAuxiliaryBackchannelMonitor
{
    private readonly ConcurrentDictionary<string, IAppHostAuxiliaryBackchannel> _connectionsBySocketPath = new(StringComparers.FileSystemPath);
    private readonly Channel<bool> _connectionChanges = Channel.CreateUnbounded<bool>();

    public IEnumerable<IAppHostAuxiliaryBackchannel> Connections =>
        _connectionsBySocketPath.Values;

    public string? SelectedAppHostPath { get; set; }

    /// <summary>
    /// Gets the number of times ScanAsync was called.
    /// </summary>
    public int ScanCallCount { get; private set; }

    public bool? LastPruneOrphanedSockets { get; private set; }
    public bool? LastThrowOnDiscoveryFailure { get; private set; }
    public bool? LastRequireIdentifiedLiveAppHosts { get; private set; }
    public bool? LastWatchReadOnly { get; private set; }
    public Func<CancellationToken, IAsyncEnumerable<IReadOnlyList<IAppHostAuxiliaryBackchannel>>>? WatchConnectionsHandler { get; set; }

    public Func<CancellationToken, Task>? ScanAsyncCallback { get; set; }

    /// <summary>
    /// Triggers an immediate scan. In the test implementation, this just increments ScanCallCount.
    /// </summary>
    public Task ScanAsync(CancellationToken cancellationToken = default, bool pruneOrphanedSockets = true, bool throwOnDiscoveryFailure = false, bool requireIdentifiedLiveAppHosts = false)
    {
        ScanCallCount++;
        LastPruneOrphanedSockets = pruneOrphanedSockets;
        LastThrowOnDiscoveryFailure = throwOnDiscoveryFailure;
        LastRequireIdentifiedLiveAppHosts = requireIdentifiedLiveAppHosts;
        return ScanAsyncCallback?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    public async IAsyncEnumerable<IReadOnlyList<IAppHostAuxiliaryBackchannel>> WatchConnectionsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default, bool readOnly = false)
    {
        LastWatchReadOnly = readOnly;
        if (WatchConnectionsHandler is not null)
        {
            await foreach (var connections in WatchConnectionsHandler(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return connections;
            }
            yield break;
        }

        await ScanAsync(cancellationToken, pruneOrphanedSockets: !readOnly, throwOnDiscoveryFailure: readOnly).ConfigureAwait(false);
        yield return Connections.ToList();

        await foreach (var _ in _connectionChanges.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await ScanAsync(cancellationToken, pruneOrphanedSockets: !readOnly, throwOnDiscoveryFailure: readOnly).ConfigureAwait(false);
            yield return Connections.ToList();
        }
    }

    public void NotifyConnectionsChanged()
    {
        _connectionChanges.Writer.TryWrite(true);
    }

    public IAppHostAuxiliaryBackchannel? SelectedConnection
    {
        get
        {
            // Delegates to the production policy so this fake cannot drift from the behavior
            // selection tests are meant to be asserting on.
            var selectedAppHostPath = SelectedAppHostPath;
            var connection = AuxiliaryBackchannelMonitor.SelectConnection(Connections, ref selectedAppHostPath);
            SelectedAppHostPath = selectedAppHostPath;
            return connection;
        }
    }

    public IReadOnlyList<IAppHostAuxiliaryBackchannel> GetConnectionsForWorkingDirectory(DirectoryInfo workingDirectory)
    {
        return Connections
            .Where(c => AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(c.AppHostInfo?.AppHostPath, workingDirectory.FullName))
            .ToList();
    }

    public void AddConnection(string socketPath, IAppHostAuxiliaryBackchannel connection)
    {
        _connectionsBySocketPath[socketPath] = connection;
    }

    public void AddConnection(string hash, string socketPath, IAppHostAuxiliaryBackchannel connection)
    {
        _ = hash;
        AddConnection(socketPath, connection);
    }

    public void RemoveConnection(string socketPath)
    {
        _connectionsBySocketPath.TryRemove(socketPath, out _);
    }

    public void RemoveConnection(string hash, string socketPath)
    {
        _ = hash;
        RemoveConnection(socketPath);
    }

    public void ClearConnections()
    {
        _connectionsBySocketPath.Clear();
    }
}
