// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;

namespace Aspire.Tray;

/// <summary>Refreshes optional checkout metadata without blocking AppHost actions or publication.</summary>
/// <remarks>
/// Each path is read when it is first tracked, so groups are ready when the flyout opens. After
/// that, metadata is only polled between <see cref="SetPolling"/> calls that turn it on and off.
/// </remarks>
internal sealed class TrayGitCheckoutCache : IAsyncDisposable
{
    internal static TimeSpan RefreshInterval => TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly Func<string, TrayGitCheckout?> _read;
    // Holds null for a path that was read and has no metadata, so only a missing key means unread.
    private readonly Dictionary<string, TrayGitCheckout?> _entries = new(TrayAppHostPath.Comparer);
    // In-flight reads by path. The value is true once the path was removed while its read was
    // running: that read began against a checkout the tray no longer tracks, so its result must
    // not be published, even when the path is tracked again by the time the read completes.
    private readonly Dictionary<string, bool> _reads = new(TrayAppHostPath.Comparer);
    private HashSet<string> _paths = new(TrayAppHostPath.Comparer);
    private readonly Channel<byte> _refresh = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });
    private readonly CancellationTokenSource _shutdown = new();
    // Requests a refresh on each tick. Idle, rather than ignored, while nothing polls.
    private readonly ITimer _timer;
    // Whether the next refresh reads every path, rather than only those never read.
    private bool _refreshAll;
    private bool _polling;
    private Task? _worker;
    private Task? _disposeTask;
    private bool _disposed;

    public TrayGitCheckoutCache(TimeProvider timeProvider) : this(timeProvider, TrayGitCheckoutReader.Read)
    {
    }

    internal TrayGitCheckoutCache(TimeProvider timeProvider, Func<string, TrayGitCheckout?> read)
    {
        _read = read;
        _timer = timeProvider.CreateTimer(_ => RequestRefreshAll(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // Invoked outside the cache lock: consumers may publish state and read the cache again.
    public event Action? Changed;

    public TrayGitCheckout? Get(string appHostPath)
    {
        var path = TrayAppHostPath.Normalize(appHostPath);
        lock (_gate)
        {
            return _entries.GetValueOrDefault(path);
        }
    }

    public void SetPaths(IEnumerable<string> appHostPaths)
    {
        var paths = appHostPaths.Select(TrayAppHostPath.Normalize).ToHashSet(TrayAppHostPath.Comparer);
        lock (_gate)
        {
            // The controller can still publish the outcome of an action that races with quitting.
            if (_disposed || _paths.SetEquals(paths))
            {
                return;
            }
            _paths = paths;
            // Removal invalidates metadata immediately, even if the path is re-added
            // before the worker runs. Keep in-flight reads reserved until they finish.
            foreach (var path in _entries.Keys.Where(path => !paths.Contains(path)).ToArray())
            {
                _entries.Remove(path);
            }
            foreach (var path in _reads.Keys.Where(path => !paths.Contains(path)).ToArray())
            {
                _reads[path] = true;
            }
            _refresh.Writer.TryWrite(0);
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_worker is not null)
            {
                throw new InvalidOperationException("The checkout cache is already started.");
            }
            _worker = Task.Run(RefreshAsync);
        }
    }

    /// <summary>
    /// Turns polling on or off. Ref changes need not produce discovery updates, especially for
    /// offline entries, so they are polled for while someone can see the labels. The tray runs all
    /// day with its flyout closed, and polling then would keep network shares and sleeping disks busy.
    /// </summary>
    public void SetPolling(bool enabled)
    {
        lock (_gate)
        {
            // Closing the flyout can race with quitting.
            if (_disposed)
            {
                return;
            }
            _polling = enabled;
            // Catch up on changes made while nothing polled, without waiting for a tick. A flyout
            // that closes again before the worker wakes leaves nobody to refresh for.
            _refreshAll = enabled;
            if (enabled)
            {
                _refresh.Writer.TryWrite(0);
            }
            var interval = enabled ? RefreshInterval : Timeout.InfiniteTimeSpan;
            _timer.Change(interval, interval);
        }
    }

    private void RequestRefreshAll()
    {
        lock (_gate)
        {
            // A tick can already be queued when polling is turned off.
            if (!_polling)
            {
                return;
            }
            _refreshAll = true;
        }
        _refresh.Writer.TryWrite(0);
    }

    private async Task RefreshAsync()
    {
        var cancellationToken = _shutdown.Token;
        try
        {
            while (await _refresh.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_refresh.Reader.TryRead(out _))
                {
                }
                string[] paths;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    var all = _refreshAll;
                    _refreshAll = false;
                    // An AppHost that starts or stops while the flyout is closed must not touch the
                    // other checkouts, which may be on a sleeping disk or a network share.
                    // One in-flight read per path, even across removal and re-addition.
                    // Refresh ticks cannot accumulate duplicate IO against a stalled share.
                    paths = _paths.Where(path => (all || !_entries.ContainsKey(path)) && _reads.TryAdd(path, false)).ToArray();
                }
                foreach (var path in paths)
                {
                    // Publish independently. A stalled path cannot hold up other checkouts or
                    // disposal; reads may outlive shutdown but cannot update a disposed cache.
                    _ = Task.Run(() => RefreshPath(path, cancellationToken));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void RefreshPath(string path, CancellationToken cancellationToken)
    {
        TrayGitCheckout? checkout;
        try
        {
            checkout = cancellationToken.IsCancellationRequested ? null : _read(path);
        }
        catch (Exception ex)
        {
            // Optional enrichment must not terminate discovery or expose local paths.
            Console.Error.WriteLine($"Git metadata refresh failed ({ex.GetType().Name}).");
            checkout = null;
        }
        lock (_gate)
        {
            _reads.Remove(path, out var invalidated);
            if (_disposed || !_paths.Contains(path))
            {
                return;
            }
            if (invalidated)
            {
                // The path was removed and added again during this read. Drop the result and read
                // again now that the reservation is released, rather than waiting for the next tick.
                _refresh.Writer.TryWrite(0);
                return;
            }
            var previous = _entries.GetValueOrDefault(path);
            _entries[path] = checkout;
            if (previous == checkout)
            {
                return;
            }
        }
        Changed?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            await _timer.DisposeAsync().ConfigureAwait(false);
            await (_worker ?? Task.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            _shutdown.Dispose();
        }
    }
}
