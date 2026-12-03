// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private const int MaxWatcherSnapshotCount = 10_000;

    private readonly object _subscriptionLock = new();
    private readonly List<Subscription> _resourceSubscriptions = [];
    private readonly List<Subscription> _logSubscriptions = [];
    private readonly List<Subscription> _metricsSubscriptions = [];
    private readonly List<Subscription> _tracesSubscriptions = [];
    private readonly Dictionary<ResourceKey, int> _resourceUnviewedErrorLogs = [];
    private TimeSpan _subscriptionMinExecuteInterval = CallbackThrottler.DefaultMinExecuteInterval;

    private readonly object _watchersLock = new();
    private List<SpanWatcher>? _spanWatchers;
    private List<LogWatcher>? _logWatchers;

    internal TimeSpan SubscriptionMinExecuteInterval
    {
        set => _subscriptionMinExecuteInterval = value;
    }

    /// <summary>
    /// Gets the number of active trace subscriptions.
    /// </summary>
    internal int TraceSubscriptionCount
    {
        get
        {
            lock (_subscriptionLock)
            {
                return _tracesSubscriptions.Count;
            }
        }
    }

    public bool HasDisplayedMaxLogLimitMessage { get; set; }
    public DashboardMessageBarReference? MaxLogLimitMessage { get; set; }
    public bool HasDisplayedMaxTraceLimitMessage { get; set; }
    public DashboardMessageBarReference? MaxTraceLimitMessage { get; set; }

    public Dictionary<ResourceKey, int> GetResourceUnviewedErrorLogsCount()
    {
        lock (_subscriptionLock)
        {
            return _resourceUnviewedErrorLogs.ToDictionary();
        }
    }

    public void MarkViewedErrorLogs(ResourceKey? key)
    {
        var changed = false;
        lock (_subscriptionLock)
        {
            if (key is null)
            {
                changed = _resourceUnviewedErrorLogs.Count > 0;
                _resourceUnviewedErrorLogs.Clear();
            }
            else if (key.Value.InstanceId is null)
            {
                changed = _resourceUnviewedErrorLogs.Keys
                    .Where(resourceKey => string.Equals(resourceKey.Name, key.Value.Name, StringComparisons.ResourceName))
                    .ToList()
                    .Aggregate(false, (removed, resourceKey) => _resourceUnviewedErrorLogs.Remove(resourceKey) || removed);
            }
            else
            {
                changed = _resourceUnviewedErrorLogs.Remove(key.Value);
            }
        }

        if (changed)
        {
            RaiseSubscriptionChanged(_logSubscriptions);
        }
    }

    private void ClearUnviewedErrorCounts(ResourceKey? key)
    {
        lock (_subscriptionLock)
        {
            if (key is null)
            {
                _resourceUnviewedErrorLogs.Clear();
                return;
            }

            foreach (var resourceKey in _resourceUnviewedErrorLogs.Keys
                .Where(resourceKey => key.Value.InstanceId is null
                    ? string.Equals(resourceKey.Name, key.Value.Name, StringComparisons.ResourceName)
                    : resourceKey == key.Value)
                .ToList())
            {
                _resourceUnviewedErrorLogs.Remove(resourceKey);
            }
        }
    }

    private void ClearUnviewedErrorCounts(Dictionary<string, HashSet<AspireDataType>> selectedResources)
    {
        lock (_subscriptionLock)
        {
            foreach (var resourceKey in _resourceUnviewedErrorLogs.Keys.ToList())
            {
                if (selectedResources.TryGetValue(resourceKey.GetCompositeName(), out var dataTypes) &&
                    (dataTypes.Contains(AspireDataType.StructuredLogs) || dataTypes.Contains(AspireDataType.Resource)))
                {
                    _resourceUnviewedErrorLogs.Remove(resourceKey);
                }
            }
        }
    }

    public Subscription OnNewResources(Func<Task> callback) =>
        AddSubscription(nameof(OnNewResources), null, SubscriptionType.Read, callback, _resourceSubscriptions);

    public Subscription OnNewLogs(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback) =>
        AddSubscription(nameof(OnNewLogs), resourceKey, subscriptionType, callback, _logSubscriptions);

    public Subscription OnNewMetrics(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback) =>
        AddSubscription(nameof(OnNewMetrics), resourceKey, subscriptionType, callback, _metricsSubscriptions);

    public Subscription OnNewTraces(ResourceKey? resourceKey, SubscriptionType subscriptionType, Func<Task> callback) =>
        AddSubscription(nameof(OnNewTraces), resourceKey, subscriptionType, callback, _tracesSubscriptions);

    private Subscription AddSubscription(
        string name,
        ResourceKey? resourceKey,
        SubscriptionType subscriptionType,
        Func<Task> callback,
        List<Subscription> subscriptions)
    {
        Subscription? subscription = null;
        subscription = new Subscription(name, resourceKey, subscriptionType, callback, () =>
        {
            lock (_subscriptionLock)
            {
                subscriptions.Remove(subscription!);
            }
        }, ExecutionContext.Capture(), _otlpContext.Logger, _subscriptionMinExecuteInterval);

        lock (_subscriptionLock)
        {
            subscriptions.Add(subscription);
        }

        return subscription;
    }

    private void RaiseSubscriptionChanged(List<Subscription> subscriptions)
    {
        Subscription[] snapshot;
        lock (_subscriptionLock)
        {
            snapshot = subscriptions.ToArray();
        }

        foreach (var subscription in snapshot)
        {
            subscription.Execute();
        }
    }

    private void NotifyLogsAdded(List<OtlpLogEntry> logs)
    {
        lock (_subscriptionLock)
        {
            foreach (var log in logs)
            {
                if (!log.IsError || _logSubscriptions.Any(subscription =>
                    subscription.SubscriptionType == SubscriptionType.Read &&
                    (subscription.ResourceKey is null || subscription.ResourceKey == log.ResourceView.ResourceKey)))
                {
                    continue;
                }

                _resourceUnviewedErrorLogs.TryGetValue(log.ResourceView.ResourceKey, out var count);
                _resourceUnviewedErrorLogs[log.ResourceView.ResourceKey] = count + 1;
            }
        }

        PushLogsToWatchers(logs);
        RaiseSubscriptionChanged(_logSubscriptions);
        RaiseSubscriptionChanged(_resourceSubscriptions);
    }

    private void NotifySpansAdded(List<OtlpSpan> spans)
    {
        PushSpansToWatchers(spans);
        RaiseSubscriptionChanged(_tracesSubscriptions);
        RaiseSubscriptionChanged(_resourceSubscriptions);
    }

    private void NotifyPeersChanged()
    {
        RaiseSubscriptionChanged(_tracesSubscriptions);
        RaiseSubscriptionChanged(_resourceSubscriptions);
    }

    private void NotifyMetricsAdded()
    {
        RaiseSubscriptionChanged(_metricsSubscriptions);
        RaiseSubscriptionChanged(_resourceSubscriptions);
    }

    public async Task<TelemetryWatch<OtlpSpan>> WatchSpansAsync(WatchSpansRequest request, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<OtlpSpan>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        var watcher = new SpanWatcher(request, channel);
        lock (_watchersLock)
        {
            _spanWatchers ??= [];
            _spanWatchers.Add(watcher);
        }

        // The snapshot query runs before the watch is returned so query errors are thrown to the caller before it starts streaming.
        try
        {
            var existingSpans = await GetSpansAsync(new GetSpansRequest
            {
                ResourceKeys = request.ResourceKeys,
                StartIndex = 0,
                Count = MaxWatcherSnapshotCount,
                Filters = request.Filters,
                TraceId = request.TraceId,
                HasError = request.HasError,
                TextFragments = request.TextFragments
            }, cancellationToken).ConfigureAwait(false);
            return new TelemetryWatch<OtlpSpan>(ReadAllAsync(existingSpans.PagedResult.Items, CancellationToken.None), Unregister);
        }
        catch
        {
            Unregister();
            throw;
        }

        async IAsyncEnumerable<OtlpSpan> ReadAllAsync(IEnumerable<OtlpSpan> existingSpans, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var seenSpans = new HashSet<(string TraceId, string SpanId)>();
            foreach (var span in existingSpans.OrderBy(span => span.StartTime))
            {
                seenSpans.Add((span.TraceId, span.SpanId));
                yield return span;
            }
            while (channel.Reader.TryRead(out var pendingSpan))
            {
                if (seenSpans.Add((pendingSpan.TraceId, pendingSpan.SpanId)))
                {
                    yield return pendingSpan;
                }
            }

            await foreach (var span in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return span;
            }
        }

        void Unregister()
        {
            lock (_watchersLock)
            {
                _spanWatchers?.Remove(watcher);
            }
            channel.Writer.TryComplete();
        }
    }

    public async Task<TelemetryWatch<OtlpLogEntry>> WatchLogsAsync(WatchLogsRequest request, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<OtlpLogEntry>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        var watcher = new LogWatcher(request, channel);
        lock (_watchersLock)
        {
            _logWatchers ??= [];
            _logWatchers.Add(watcher);
        }

        // The snapshot query runs before the watch is returned so query errors are thrown to the caller before it starts streaming.
        try
        {
            var existingLogs = await GetLogsAsync(new GetLogsContext
            {
                ResourceKeys = request.ResourceKeys,
                StartIndex = 0,
                Count = MaxWatcherSnapshotCount,
                Filters = request.Filters,
                TextFragments = request.TextFragments
            }, cancellationToken).ConfigureAwait(false);
            return new TelemetryWatch<OtlpLogEntry>(ReadAllAsync(existingLogs.Items, CancellationToken.None), Unregister);
        }
        catch
        {
            Unregister();
            throw;
        }

        async IAsyncEnumerable<OtlpLogEntry> ReadAllAsync(IEnumerable<OtlpLogEntry> existingLogs, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            long maxYieldedLogId = 0;
            foreach (var log in existingLogs)
            {
                maxYieldedLogId = Math.Max(maxYieldedLogId, log.InternalId);
                yield return log;
            }
            while (channel.Reader.TryRead(out var pendingLog))
            {
                if (pendingLog.InternalId > maxYieldedLogId)
                {
                    maxYieldedLogId = pendingLog.InternalId;
                    yield return pendingLog;
                }
            }

            await foreach (var log in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (log.InternalId > maxYieldedLogId)
                {
                    maxYieldedLogId = log.InternalId;
                    yield return log;
                }
            }
        }

        void Unregister()
        {
            lock (_watchersLock)
            {
                _logWatchers?.Remove(watcher);
            }
            channel.Writer.TryComplete();
        }
    }

    private void PushSpansToWatchers(List<OtlpSpan> spans)
    {
        SpanWatcher[] watchers;
        lock (_watchersLock)
        {
            watchers = _spanWatchers?.ToArray() ?? [];
        }

        var spanIdentities = spans.Select(span => (span.TraceId, span.SpanId)).ToArray();
        foreach (var watcher in watchers)
        {
            var request = watcher.Request;
            var matchingIdentities = new HashSet<(string TraceId, string SpanId)>();
            foreach (var identityBatch in spanIdentities.Chunk(MaxSpanDetailBatchSize))
            {
                matchingIdentities.UnionWith(GetMatchingSpanIdentitiesFromDatabase(new GetSpansRequest
                {
                    ResourceKeys = request.ResourceKeys,
                    StartIndex = 0,
                    Count = identityBatch.Length,
                    Filters = request.Filters,
                    TraceId = request.TraceId,
                    HasError = request.HasError,
                    TextFragments = request.TextFragments,
                    SpanIdentities = identityBatch
                }));
            }
            foreach (var span in spans)
            {
                if (matchingIdentities.Contains((span.TraceId, span.SpanId)))
                {
                    watcher.Channel.Writer.TryWrite(span);
                }
            }
        }
    }

    private void PushLogsToWatchers(List<OtlpLogEntry> logs)
    {
        LogWatcher[] watchers;
        lock (_watchersLock)
        {
            watchers = _logWatchers?.ToArray() ?? [];
        }

        var logIds = logs.Select(log => log.InternalId).ToArray();
        foreach (var watcher in watchers)
        {
            var request = watcher.Request;
            var matchingIds = new HashSet<long>();
            foreach (var logIdBatch in logIds.Chunk(MaxLogAttributeReadBatchSize))
            {
                matchingIds.UnionWith(GetMatchingLogIdsFromDatabase(new GetLogsContext
                {
                    ResourceKeys = request.ResourceKeys,
                    StartIndex = 0,
                    Count = logIdBatch.Length,
                    Filters = request.Filters,
                    TextFragments = request.TextFragments,
                    LogIds = logIdBatch
                }));
            }
            foreach (var log in logs)
            {
                if (matchingIds.Contains(log.InternalId))
                {
                    watcher.Channel.Writer.TryWrite(log);
                }
            }
        }
    }

    private void DisposeWatchers()
    {
        lock (_watchersLock)
        {
            foreach (var watcher in _spanWatchers ?? [])
            {
                watcher.Channel.Writer.TryComplete();
            }
            foreach (var watcher in _logWatchers ?? [])
            {
                watcher.Channel.Writer.TryComplete();
            }
            _spanWatchers?.Clear();
            _logWatchers?.Clear();
        }
    }

    private sealed class SpanWatcher(WatchSpansRequest request, Channel<OtlpSpan> channel)
    {
        public WatchSpansRequest Request => request;
        public Channel<OtlpSpan> Channel => channel;
    }

    private sealed class LogWatcher(WatchLogsRequest request, Channel<OtlpLogEntry> channel)
    {
        public WatchLogsRequest Request => request;
        public Channel<OtlpLogEntry> Channel => channel;
    }
}
