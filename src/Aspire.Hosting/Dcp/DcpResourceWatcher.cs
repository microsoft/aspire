// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dashboard;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Dcp.Model;
using Aspire.Shared.ConsoleLogs;
using k8s;
using k8s.Autorest;
using Microsoft.Extensions.Logging;
using Polly;

namespace Aspire.Hosting.Dcp;

/// <summary>
/// Watches for DCP resource changes (Executables, Containers, ContainerExecs, Services, Endpoints),
/// updates resource state maps, publishes snapshot updates, and manages log streaming lifecycle.
/// </summary>
internal sealed class DcpResourceWatcher : IConsoleLogsService, IAsyncDisposable
{
    private static readonly TimeSpan s_defaultTerminalLogFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly IKubernetesService _kubernetesService;
    private readonly ResourceLoggerService _loggerService;
    private readonly DcpExecutorEvents _executorEvents;
    private readonly ILogger _logger;
    private readonly ProfilingTelemetry _profilingTelemetry;
    private readonly CancellationToken _shutdownToken;
    private TimeSpan _terminalLogFlushTimeout = s_defaultTerminalLogFlushTimeout;

    private readonly DcpResourceState _resourceState;
    private readonly ResourceSnapshotBuilder _snapshotBuilder;

    private readonly ConcurrentDictionary<string, LogStreamState> _logStreams = new();
    private readonly Dictionary<string, PendingFollowLogDeduplication> _pendingFollowLogDeduplications = [];
    private readonly object _pendingFollowLogDeduplicationsLock = new();

    // Last identity and resource version seen for each DCP object, keyed by (object kind, object name).
    // The stable key avoids retaining stale entries when a delete is missed, while the UID distinguishes
    // a recreated object from an unchanged watch replay. See ProcessResourceChange.
    private readonly ConcurrentDictionary<(string Kind, string Name), ObservedResource> _observedResources = new();
    // Service and endpoint watches can read this map while a resource restart marks another kind.
    // Only the immediately previous UID is retained. An event delayed across multiple serialized
    // restarts could therefore be accepted, but retaining every historical UID would grow this map
    // for the lifetime of the AppHost. DCP watches normally deliver deletion events promptly enough
    // that this bounded tradeoff is preferable.
    private readonly ConcurrentDictionary<(string Kind, string Name), string> _supersededResourceUids = new();
    private readonly object _incarnationLock = new();
    private readonly SemaphoreSlim _outputSemaphore = new(1);

    // Holds names of resources that reached terminal state and logs have already been flushed for them.
    // Prevents re-reading DCP's log store every time an already-terminal resource is reported again.
    // Point-in-time FailedToStart reads and incomplete attempts are intentionally not recorded so a later changed
    // terminal notification can retry them. Unchanged watch replays are suppressed before reaching this path.
    private readonly ConcurrentDictionary<string, bool> _allLogsFlushed = new();
    private Task? _resourceWatchTask;

    private readonly record struct LogInformationEntry(string ResourceName, bool? LogsAvailable, bool? HasSubscribers, bool ShouldStartStream);
    private readonly Channel<LogInformationEntry> _logInformationChannel = Channel.CreateUnbounded<LogInformationEntry>(
        new UnboundedChannelOptions { SingleReader = true });

    // Internal for testing.
    internal ResiliencePipeline WatchResourceRetryPipeline { get; set; }

    internal ResourceSnapshotBuilder SnapshotBuilder => _snapshotBuilder;

    // Internal for testing.
    internal Task? GetLogStreamTask(string resourceName)
    {
        return _logStreams.TryGetValue(resourceName, out var logStream) ? logStream.Task : null;
    }

    // Internal for testing.
    internal bool HasLogStreamPendingDeduplication(string resourceName)
    {
        lock (_pendingFollowLogDeduplicationsLock)
        {
            return _logStreams.TryGetValue(resourceName, out var logStream) &&
                logStream.PendingDeduplication is not null;
        }
    }

    // Internal for testing.
    internal Func<string?, ValueTask>? BeforeLogBatchDeliveryAsync { get; set; }

    // Internal for testing. Invoked with the resource name and subscriber state before the log information
    // loop processes an update, so tests can hold open the window between a subscriber change and the
    // resulting log stream start or cancellation.
    internal Func<string, bool?, ValueTask>? BeforeLogInformationProcessedAsync { get; set; }

    internal void MarkPreviousIncarnationSuperseded(string kind, string name, string? uid)
    {
        // Resource-stopped callbacks run under the watcher's output semaphore and may restart
        // their resource. Only synchronize UID state here, not the callbacks that publish it.
        lock (_incarnationLock)
        {
            var key = (kind, name);
            if (string.IsNullOrEmpty(uid) && _observedResources.TryGetValue(key, out var previous))
            {
                uid = previous.Uid;
            }

            if (string.IsNullOrEmpty(uid))
            {
                return;
            }

            // Deleting a DCP object does not drain its watch. A final status update from the
            // old UID may arrive after the replacement's Starting state was published.
            _supersededResourceUids[key] = uid;
        }
    }

    public DcpResourceWatcher(
        ILogger logger,
        IKubernetesService kubernetesService,
        ResourceLoggerService loggerService,
        DcpExecutorEvents executorEvents,
        DistributedApplicationModel model,
        DcpAppResourceStore appResources,
        ProfilingTelemetry profilingTelemetry,
        CancellationToken shutdownToken)
    {
        _kubernetesService = kubernetesService;
        _loggerService = loggerService;
        _executorEvents = executorEvents;
        _logger = logger;
        _profilingTelemetry = profilingTelemetry;
        _shutdownToken = shutdownToken;

        _resourceState = new(model.Resources.ToDictionary(r => r.Name), appResources.Get());
        _snapshotBuilder = new(_resourceState);
        WatchResourceRetryPipeline = DcpPipelineBuilder.BuildWatchResourcePipeline(logger);
    }

    // Internal for testing.
    internal TimeSpan TerminalLogFlushTimeout
    {
        get => _terminalLogFlushTimeout;
        set
        {
            _terminalLogFlushTimeout = value > TimeSpan.Zero ? value : s_defaultTerminalLogFlushTimeout;
        }
    }

    public void Start()
    {
        var cancellationToken = _shutdownToken;
        var watchResourcesTask = Task.Run(async () =>
        {
            using (_outputSemaphore)
            {
                await Task.WhenAll(
                    Task.Run(() => WatchKubernetesResourceAsync<Executable>((t, r) => ProcessResourceChange(t, r, _resourceState.ExecutablesMap, Model.Dcp.ExecutableKind, (e, s) => _snapshotBuilder.ToSnapshot(e, s)))),
                    Task.Run(() => WatchKubernetesResourceAsync<Container>((t, r) => ProcessResourceChange(t, r, _resourceState.ContainersMap, Model.Dcp.ContainerKind, (c, s) => _snapshotBuilder.ToSnapshot(c, s)))),
                    Task.Run(() => WatchKubernetesResourceAsync<ContainerExec>((t, r) => ProcessResourceChange(t, r, _resourceState.ContainerExecsMap, Model.Dcp.ContainerExecKind, (c, s) => _snapshotBuilder.ToSnapshot(c, s)))),
                    Task.Run(() => WatchKubernetesResourceAsync<Service>(ProcessServiceChange)),
                    Task.Run(() => WatchKubernetesResourceAsync<Endpoint>(ProcessEndpointChange))).ConfigureAwait(false);
            }
        });

        _loggerService.SetConsoleLogsService(this);

        var watchSubscribersTask = Task.Run(async () =>
        {
            await foreach (var subscribers in _loggerService.WatchAnySubscribersAsync(cancellationToken).ConfigureAwait(false))
            {
                _logInformationChannel.Writer.TryWrite(new(subscribers.Name, LogsAvailable: null, subscribers.AnySubscribers, ShouldStartStream: true));
            }
        });

        // Listen to the "log information channel" - which contains updates when resources have logs available and when they have subscribers.
        // A resource needs both logs available and subscribers before it starts streaming its logs.
        // We only want to start the log stream for resources when they have subscribers.
        // And when there are no more subscribers, we want to stop the stream.
        var watchInformationChannelTask = Task.Run(async () =>
        {
            var resourceLogState = new Dictionary<string, (bool logsAvailable, bool hasSubscribers)>();

            await foreach (var entry in _logInformationChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (BeforeLogInformationProcessedAsync is { } beforeLogInformationProcessedAsync)
                {
                    await beforeLogInformationProcessedAsync(entry.ResourceName, entry.HasSubscribers).ConfigureAwait(false);
                }

                var logsAvailable = false;
                var hasSubscribers = false;
                if (resourceLogState.TryGetValue(entry.ResourceName, out (bool, bool) stateEntry))
                {
                    (logsAvailable, hasSubscribers) = stateEntry;
                }

                // LogsAvailable can only go from false => true. Once it is true, it can never go back to false.
                Debug.Assert(!entry.LogsAvailable.HasValue || entry.LogsAvailable.Value, "entry.LogsAvailable should never be 'false'");

                logsAvailable = entry.LogsAvailable ?? logsAvailable;
                hasSubscribers = entry.HasSubscribers ?? hasSubscribers;

                if (logsAvailable)
                {
                    if (hasSubscribers)
                    {
                        if (entry.ShouldStartStream)
                        {
                            if (_resourceState.ContainersMap.TryGetValue(entry.ResourceName, out var container))
                            {
                                StartLogStream(container);
                            }
                            else if (_resourceState.ExecutablesMap.TryGetValue(entry.ResourceName, out var executable))
                            {
                                StartLogStream(executable);
                            }
                            else if (_resourceState.ContainerExecsMap.TryGetValue(entry.ResourceName, out var containerExec))
                            {
                                StartLogStream(containerExec);
                            }
                        }
                    }
                    else
                    {
                        CancelLogStream(entry.ResourceName);
                    }
                }

                resourceLogState[entry.ResourceName] = (logsAvailable, hasSubscribers);
            }
        });

        _resourceWatchTask = Task.WhenAll(watchResourcesTask, watchSubscribersTask, watchInformationChannelTask);

        async Task WatchKubernetesResourceAsync<T>(Func<WatchEventType, T, Task> handler) where T : CustomResource, IKubernetesStaticMetadata
        {
            try
            {
                _logger.LogDebug("Watching over DCP {ResourceType} resources.", typeof(T).Name);
                await WatchResourceRetryPipeline.ExecuteAsync(async (pipelineCancellationToken) =>
                {
                    await foreach (var (eventType, resource) in _kubernetesService.WatchAsync<T>(cancellationToken: pipelineCancellationToken).ConfigureAwait<(global::k8s.WatchEventType, T)>(false))
                    {
                        await _outputSemaphore.WaitAsync(pipelineCancellationToken).ConfigureAwait(false);

                        try
                        {
                            await handler(eventType, resource).ConfigureAwait(false);
                        }
                        finally
                        {
                            _outputSemaphore.Release();
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown requested.
                _logger.LogDebug("Cancellation received while watching {ResourceType} resources.", typeof(T).Name);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Watch task over Kubernetes {ResourceType} resources terminated unexpectedly.", typeof(T).Name);
            }
            finally
            {
                _logger.LogDebug("Stopped watching {ResourceType} resources.", typeof(T).Name);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var tasks = new List<Task>();
        if (_resourceWatchTask is { } resourceTask)
        {
            tasks.Add(resourceTask);
        }

        foreach (var (_, logStream) in _logStreams)
        {
            logStream.Cancel();
            tasks.Add(logStream.Task);
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "One or more monitoring tasks terminated with an error.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await StopAsync(cts.Token).ConfigureAwait(false);
    }

    private async Task ProcessResourceChange<T>(WatchEventType watchEventType, T resource, ConcurrentDictionary<string, T> resourceByName, string resourceKind, Func<T, CustomResourceSnapshot, CustomResourceSnapshot> snapshotFactory) where T : CustomResource, IKubernetesStaticMetadata
    {
        // Read the DCP state before replacing the cached object. The published snapshot can
        // already say Waiting or Starting if a stopped handler has requested a restart.
        var previousState = resourceByName.TryGetValue(resource.Metadata.Name, out var previousResource)
            ? GetResourceStatus(previousResource).State
            : null;
        ResourceChangeResult resourceChange;
        lock (_incarnationLock)
        {
            resourceChange = ProcessResourceChange(resourceByName, watchEventType, resource);
        }
        if (resourceChange != ResourceChangeResult.Ignored)
        {
            if (resourceChange is ResourceChangeResult.Deleted or ResourceChangeResult.Replaced)
            {
                ResetResourceLogState(resource.Metadata.Name);
            }

            UpdateAssociatedServicesMap();

            var changeType = watchEventType switch
            {
                WatchEventType.Added or WatchEventType.Modified => ResourceSnapshotChangeType.Upsert,
                WatchEventType.Deleted => ResourceSnapshotChangeType.Delete,
                _ => throw new System.ComponentModel.InvalidEnumArgumentException($"Cannot convert {nameof(WatchEventType)} with value {watchEventType} into enum of type {nameof(ResourceSnapshotChangeType)}.")
            };

            // Find the associated application model resource and update it.
            var resourceName = resource.AppModelResourceName;

            if (resourceName is not null &&
                _resourceState.ApplicationModel.TryGetValue(resourceName, out var appModelResource))
            {
                if (changeType == ResourceSnapshotChangeType.Delete)
                {
                    // TODO: Handle resource deletion
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Deleting application model resource {AppResourceName} with {ResourceKind} resource {DcpResourceName}", appModelResource.Name, resourceKind, resource.Metadata.Name);
                    }
                }
                else
                {
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Updating application model resource {AppResourceName} with {ResourceKind} resource {DcpResourceName}", appModelResource.Name, resourceKind, resource.Metadata.Name);
                    }

                    var resourceType = DcpExecutor.GetResourceType(resource, appModelResource);
                    var status = GetResourceStatus(resource);
                    AddDcpResourceObservedEvent(resource, appModelResource, resourceKind, status);

                    // DCP resource watches and DCP log streams are independent. For a fast-failing
                    // resource the terminal resource event can arrive before the existing follow log
                    // stream has delivered the final stderr/stdout batches. Publishing that terminal
                    // state unblocks WaitForResourceAsync, and tests often inspect forwarded ILogger
                    // output immediately after the wait completes. Flush here to create a best-effort
                    // happens-before edge between terminal notification and synchronous log subscribers.
                    //
                    // Only do this when a subscriber is active. Without subscribers there is no caller
                    // depending on the ordering, and GetAllAsync can still query DCP's external log
                    // store later without this extra read on every terminal transition. If a subscriber
                    // attaches later, the subscriber information path starts the normal DCP follow stream.
                    //
                    // A successfully completed follow stream needs to run only once per terminal period.
                    // The flush is awaited while holding the watcher's single output semaphore, so repeating
                    // a completed flush would stall all resource watches. A later changed terminal notification
                    // can retry point-in-time FailedToStart reads and incomplete attempts because they are not
                    // recorded as complete. The marker is cleared below if the resource is restarted.
                    var logsAvailable = HasLogsAvailable(resource);
                    var isTerminal = status.State is not null && KnownResourceStates.TerminalStates.Contains(status.State);
                    if (isTerminal)
                    {
                        if (logsAvailable &&
                            _loggerService.HasActiveSubscribers(resource.Metadata.Name) &&
                            !_allLogsFlushed.ContainsKey(resource.Metadata.Name))
                        {
                            var completed = await FlushCurrentLogsAsync(resource, status, _shutdownToken).ConfigureAwait(false);
                            if (completed)
                            {
                                _allLogsFlushed.TryAdd(resource.Metadata.Name, true);
                            }
                        }
                    }
                    else
                    {
                        _allLogsFlushed.TryRemove(resource.Metadata.Name, out _);
                    }

                    Task publishTask;
                    lock (_incarnationLock)
                    {
                        // Log flushing can yield while a restart supersedes this UID. PublishAsync
                        // updates the snapshot synchronously before invoking resource-stopped callbacks,
                        // so keep that publication atomic with marking the old UID.
                        if (IsSuperseded(resourceKind, resource.Metadata.Name, resource.Metadata.Uid))
                        {
                            return;
                        }

                        publishTask = _executorEvents.PublishAsync(new OnResourceChangedContext(_shutdownToken, resourceType, appModelResource, resource.Metadata.Name, status,
                            resourceChange == ResourceChangeResult.Replaced ? null : previousState,
                            s => snapshotFactory(resource, s)));
                    }

                    await publishTask.ConfigureAwait(false);

                    if (logsAvailable)
                    {
                        // Avoid opening a second follow stream only after a terminal follow flush completed. Timed-out
                        // flushes and point-in-time FailedToStart reads leave the normal stream startable so an existing
                        // subscriber can receive later logs without another subscriber change or resource notification.
                        // A replacement still needs its own stream after its old registration was reset.
                        var shouldStartStream =
                            resourceChange == ResourceChangeResult.Replaced ||
                            !_allLogsFlushed.ContainsKey(resource.Metadata.Name);
                        _logInformationChannel.Writer.TryWrite(new(resource.Metadata.Name, LogsAvailable: true, HasSubscribers: null, ShouldStartStream: shouldStartStream));
                    }
                }
            }
            else
            {
                // No application model resource found for the DCP resource.
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("No application model resource found for {ResourceKind} resource {ResourceName}", resourceKind, resource.Metadata.Name);
                }
            }
        }

        void UpdateAssociatedServicesMap()
        {
            // We keep track of associated services for the resource
            // So whenever we get the service we can figure out if the service can generate endpoint for the resource
            if (watchEventType == WatchEventType.Deleted)
            {
                _resourceState.ResourceAssociatedServicesMap.Remove((resourceKind, resource.Metadata.Name), out _);
            }
            else if (resource.Metadata.Annotations?.TryGetValue(CustomResource.ServiceProducerAnnotation, out var servicesProducedAnnotationJson) == true)
            {
                var serviceProducerAnnotations = JsonSerializer.Deserialize<ServiceProducerAnnotation[]>(servicesProducedAnnotationJson);
                if (serviceProducerAnnotations is not null)
                {
                    _resourceState.ResourceAssociatedServicesMap[(resourceKind, resource.Metadata.Name)]
                        = serviceProducerAnnotations.Select(e => e.ServiceName).ToList();
                }
            }
        }
    }

    private void ResetResourceLogState(string resourceName)
    {
        var logStream = CancelLogStream(resourceName);

        lock (_pendingFollowLogDeduplicationsLock)
        {
            _pendingFollowLogDeduplications.Remove(resourceName);
            logStream?.PendingDeduplication = null;
        }

        _allLogsFlushed.TryRemove(resourceName, out _);
    }

    private LogStreamState? CancelLogStream(string resourceName)
    {
        if (_logStreams.TryGetValue(resourceName, out var logStream))
        {
            // Keep this registration until cancellation has synchronized with any synchronous batch
            // delivery. Otherwise another stream can claim the same name while the old stream is
            // still publishing a batch that ResourceLogSource yielded before cancellation.
            logStream.Cancel();
            _logStreams.TryRemove(new(resourceName, logStream));
            return logStream;
        }

        return null;
    }

    private async Task<bool> FlushCurrentLogsAsync<T>(T resource, ResourceStatus status, CancellationToken cancellationToken)
        where T : CustomResource, IKubernetesStaticMetadata
    {
        var logEntries = new List<LogEntry>();
        // Parallel to logEntries: the DCP source each flushed entry came from.
        var streamTypes = new List<string?>();
        LogStreamState? liveLogStream = null;
        Dictionary<string, long>? skipLineCounts = null;
        var follow = status.State != KnownResourceStates.FailedToStart;
        var completed = false;

        // The resource watcher serializes all resource-change handling through one semaphore in
        // Start(). A follow stream gives the strongest DCP guarantee for terminal logs, but it is
        // still an external stream: if DCP stalls or the resource disappears mid-stream, waiting
        // forever would block unrelated Container/Executable/Service/Endpoint notifications.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_terminalLogFlushTimeout);

        try
        {
            // Fast-failing resources can publish their terminal state before the follow stream has
            // drained stderr/stdout. Open a follow stream before publishing the terminal state
            // because DCP only completes follow streams after all logs for the resource are known
            // to have been delivered. A non-follow stream is only a point-in-time snapshot and can
            // race with DCP's own cleanup/log-drain work.
            //
            // FailedToStart is different: the process never starts, so there may be no completing
            // process log stream to follow. Use a current snapshot there to avoid blocking terminal
            // state publication indefinitely. A later changed terminal notification retries the
            // snapshot because, unlike a completed follow stream, it cannot prove all logs were drained.
            //
            // When this resource already has a live follow stream (the usual case, because the flush only
            // runs for resources with active subscribers), every line it has delivered is already visible
            // to subscribers. Skip those lines so the flush reads only the undelivered tail instead of the
            // resource's entire log. Without this, the flush cost grows with total log size, and because it
            // runs under the output semaphore, stopping N chatty resources serializes N full log re-reads.
            // See https://github.com/microsoft/aspire/issues/22757.
            //
            // Lines the live stream has read but not yet delivered are not counted, so the flush reads them
            // again. That overlap is the same one the pending follow-log deduplication below already handles.
            //
            // The counts are only valid while the resource logger's subscriber generation is unchanged. When
            // the last subscriber leaves, the backlog is cleared, but the old stream is cancelled later on the
            // subscriber-change loop. A new subscriber in that window must not inherit the old cursor, or the
            // flush would skip lines the new subscriber never received.
            var subscriberGeneration = _loggerService.GetSubscriberGeneration(resource.Metadata.Name);
            if (_logStreams.TryGetValue(resource.Metadata.Name, out var candidateLogStream) &&
                HasSameResourceIdentity(candidateLogStream.ResourceUid, resource.Metadata.Uid) &&
                candidateLogStream.SubscriberGeneration == subscriberGeneration)
            {
                var deliveredLineCounts = candidateLogStream.GetDeliveredLineCounts();

                // Re-check after the snapshot so every counted line was delivered while the generation was
                // unchanged.
                if (_loggerService.GetSubscriberGeneration(resource.Metadata.Name) == subscriberGeneration)
                {
                    liveLogStream = candidateLogStream;
                    skipLineCounts = deliveredLineCounts;
                }
            }

            var logSource = new ResourceLogSource<T>(_logger, _kubernetesService, resource, follow: follow, skipLineCounts: skipLineCounts);

            // Treat the flush as best-effort: logs collected before the timeout are still forwarded
            // below, then the terminal notification is allowed to proceed.
            await foreach (var batch in logSource.WithCancellation(timeoutCts.Token).ConfigureAwait(false))
            {
                logEntries.AddRange(CreateLogEntries(batch));
                streamTypes.AddRange(batch.Select(entry => entry.StreamType));
            }

            // ResourceLogSource treats cancellation as an expected stream shutdown, so explicitly
            // distinguish that from DCP completing every follow stream.
            timeoutCts.Token.ThrowIfCancellationRequested();
            completed = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            _logger.LogDebug("Current log flush for {ResourceName} timed out after {Timeout}.", resource.Metadata.Name, _terminalLogFlushTimeout);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _logger.LogDebug("Current log flush for {ResourceName} ended because the resource was deleted.", resource.Metadata.Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error flushing current logs for {ResourceName}.", resource.Metadata.Name);
        }

        // These logs came from DCP's external log store, not in-process ILogger. Do not store
        // them as in-memory entries; otherwise GetAllAsync would replay them before querying
        // the same DCP log source again.
        if (liveLogStream is not null && skipLineCounts is not null)
        {
            // The flushed entries start exactly at the delivered cursor, so none of them can already be in
            // the backlog unless the follow stream published it after the cursor was taken. Comparing
            // content against the whole backlog would wrongly drop a legitimately repeated line on the
            // far side of the skipped prefix. Instead, remove the lines the follow stream has accepted
            // since the cursor, by position, atomically with installing the pending deduplication that
            // covers lines it has read but not yet accepted.
            List<LogEntry> tailEntries;
            Dictionary<string, long> acceptedLineCounts;
            lock (_pendingFollowLogDeduplicationsLock)
            {
                tailEntries = RemoveLinesAcceptedByFollowStream(liveLogStream, skipLineCounts, logEntries, streamTypes);
                SetPendingFollowLogDeduplication(resource.Metadata.Name, resource.Metadata.Uid, tailEntries);
                acceptedLineCounts = new(liveLogStream.AcceptedLineCounts, StringComparer.Ordinal);
            }

            // Lines removed above may belong to a follow batch that has been accepted but is still being
            // published. Publishing the tail (and then the terminal state) before that batch would reorder
            // the log and could let a subscriber that stops at the terminal state miss those lines. Wait for
            // the in-flight delivery, bounded by the same flush timeout so a blocked subscriber callback
            // cannot hold the watcher's output semaphore indefinitely.
            try
            {
                await liveLogStream.WaitForDeliveryAsync(acceptedLineCounts, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                _logger.LogDebug("Timed out waiting for in-flight log delivery for {ResourceName} before publishing the terminal log tail.", resource.Metadata.Name);
            }

            _loggerService.AddLogEntries(resource.Metadata.Name, tailEntries, inMemorySource: false, skipExisting: false);
        }
        else
        {
            SetPendingFollowLogDeduplication(resource.Metadata.Name, resource.Metadata.Uid, logEntries);
            _loggerService.AddLogEntries(resource.Metadata.Name, logEntries, inMemorySource: false, skipExisting: true);
        }

        // Only normal completion of a follow stream proves DCP has no more logs to deliver.
        return follow && completed;
    }

    private List<LogEntry> RemoveLinesAcceptedByFollowStream(
        LogStreamState liveLogStream,
        Dictionary<string, long> skipLineCounts,
        List<LogEntry> logEntries,
        List<string?> streamTypes)
    {
        Debug.Assert(Monitor.IsEntered(_pendingFollowLogDeduplicationsLock));
        Debug.Assert(logEntries.Count == streamTypes.Count);

        // For each source, the follow stream has accepted lines [0, accepted) and the flush read lines
        // [skip, ...). Accepted is never below skip because lines are accepted before they are delivered.
        Dictionary<string, long>? remainingOverlap = null;
        foreach (var (streamType, acceptedCount) in liveLogStream.AcceptedLineCounts)
        {
            var overlap = acceptedCount - skipLineCounts.GetValueOrDefault(streamType);
            if (overlap > 0)
            {
                remainingOverlap ??= new(StringComparer.Ordinal);
                remainingOverlap[streamType] = overlap;
            }
        }

        if (remainingOverlap is null)
        {
            return logEntries;
        }

        var result = new List<LogEntry>(logEntries.Count);
        for (var i = 0; i < logEntries.Count; i++)
        {
            if (streamTypes[i] is { } streamType &&
                remainingOverlap.TryGetValue(streamType, out var overlap) &&
                overlap > 0)
            {
                remainingOverlap[streamType] = overlap - 1;
                continue;
            }

            result.Add(logEntries[i]);
        }

        return result;
    }

    private static bool HasLogsAvailable(CustomResource resource)
    {
        return resource is Container { LogsAvailable: true } ||
               resource is Executable { LogsAvailable: true } ||
               resource is ContainerExec { LogsAvailable: true };
    }

    internal static ResourceStatus GetResourceStatus(CustomResource resource)
    {
        if (resource is Container container)
        {
            if (container.Spec.Start == false && (container.Status?.State == null || container.Status?.State == ContainerState.Pending))
            {
                // If the resource is set for delay start, treat pending states as NotStarted.
                return new(KnownResourceStates.NotStarted, null, null);
            }

            return new(container.Status?.State, container.Status?.StartupTimestamp?.ToUniversalTime(), container.Status?.FinishTimestamp?.ToUniversalTime());
        }
        if (resource is Executable executable)
        {
            if (executable.Spec.Start == false && IsNotStartedExecutableState(executable.Status?.State))
            {
                // If the resource is set for delay start, treat not-yet-started states as NotStarted.
                return new(KnownResourceStates.NotStarted, null, null);
            }

            return new(executable.Status?.State, executable.Status?.StartupTimestamp?.ToUniversalTime(), executable.Status?.FinishTimestamp?.ToUniversalTime());
        }
        if (resource is ContainerExec containerExec)
        {
            return new(containerExec.Status?.State, containerExec.Status?.StartupTimestamp?.ToUniversalTime(), containerExec.Status?.FinishTimestamp?.ToUniversalTime());
        }

        return new(null, null, null);
    }

    private void AddDcpResourceObservedEvent(CustomResource resource, IResource appModelResource, string resourceKind, ResourceStatus status)
    {
        using var activity = _profilingTelemetry.StartDcpResourceObserved(
            appModelResource,
            resourceKind,
            resource.Metadata.Name,
            status.State,
            status.StartupTimestamp,
            status.FinishedTimestamp,
            resource.Metadata.Annotations);
    }

    private static bool IsNotStartedExecutableState(string? state)
    {
        return string.IsNullOrEmpty(state) || state == ExecutableState.Unknown;
    }

    public async IAsyncEnumerable<IReadOnlyList<LogEntry>> GetAllLogsAsync(string resourceName, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerable<IReadOnlyList<ResourceLogEntry>>? enumerable = null;
        if (_resourceState.ContainersMap.TryGetValue(resourceName, out var container))
        {
            enumerable = new ResourceLogSource<Container>(_logger, _kubernetesService, container, follow: false, skipLineCounts: null);
        }
        else if (_resourceState.ExecutablesMap.TryGetValue(resourceName, out var executable))
        {
            enumerable = new ResourceLogSource<Executable>(_logger, _kubernetesService, executable, follow: false, skipLineCounts: null);
        }
        else if (_resourceState.ContainerExecsMap.TryGetValue(resourceName, out var containerExec))
        {
            enumerable = new ResourceLogSource<ContainerExec>(_logger, _kubernetesService, containerExec, follow: false, skipLineCounts: null);
        }

        if (enumerable != null)
        {
            await foreach (var batch in enumerable.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var logs = new List<LogEntry>();
                foreach (var logEntry in CreateLogEntries(batch))
                {
                    logs.Add(logEntry);
                }

                yield return logs;
            }
        }
    }

    private static IEnumerable<LogEntry> CreateLogEntries(IReadOnlyList<ResourceLogEntry> batch)
    {
        foreach (var entry in batch)
        {
            var timestamp = entry.Timestamp;
            var resolvedContent = entry.Content;

            if (timestamp is null && TimestampParser.TryParseConsoleTimestamp(resolvedContent, out var result))
            {
                resolvedContent = result.Value.ModifiedText;
                timestamp = result.Value.Timestamp.UtcDateTime;
            }

            yield return LogEntry.Create(timestamp, resolvedContent, entry.RawContent ?? entry.Content, entry.IsErrorMessage, resourcePrefix: null);
        }
    }

    private void StartLogStream<T>(T resource) where T : CustomResource, IKubernetesStaticMetadata
    {
        IAsyncEnumerable<IReadOnlyList<ResourceLogEntry>>? enumerable = resource switch
        {
            Container c when c.LogsAvailable => new ResourceLogSource<T>(_logger, _kubernetesService, resource, follow: true, skipLineCounts: null),
            Executable e when e.LogsAvailable => new ResourceLogSource<T>(_logger, _kubernetesService, resource, follow: true, skipLineCounts: null),
            ContainerExec e when e.LogsAvailable => new ResourceLogSource<T>(_logger, _kubernetesService, resource, follow: true, skipLineCounts: null),
            _ => null
        };

        // No way to get logs for this resource as yet
        if (enumerable is null)
        {
            return;
        }

        var resourceName = resource.Metadata.Name;
        var logStream = new LogStreamState(resource.Metadata.Uid, _loggerService.GetSubscriberGeneration(resourceName));
        var cancellationToken = logStream.CancellationToken;

        try
        {
            // Registration and pending-state observation must be atomic with cleanup. Otherwise a
            // canceled stream can remove the pending state after this stream registers but before it
            // adopts that state, allowing replayed terminal-flush lines through.
            lock (_pendingFollowLogDeduplicationsLock)
            {
                if (!_logStreams.TryAdd(resourceName, logStream))
                {
                    logStream.Dispose();
                    return;
                }

                ObservePendingFollowLogDeduplication(resourceName, logStream);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Starting log streaming for {ResourceName}.", resourceName);
                    }

                    await foreach (var batch in enumerable.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        var logEntries = CreateLogEntries(batch).ToList();
                        if (BeforeLogBatchDeliveryAsync is { } beforeLogBatchDeliveryAsync)
                        {
                            await beforeLogBatchDeliveryAsync(logStream.ResourceUid).ConfigureAwait(false);
                        }

                        logStream.TryDeliver(batch, () =>
                        {
                            logEntries = DeduplicateFollowBatch(resourceName, logStream, batch, logEntries);
                            _loggerService.AddLogEntries(resourceName, logEntries, inMemorySource: false, skipExisting: false);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // Ignore
                    _logger.LogDebug("Log streaming for {ResourceName} was cancelled.", resourceName);
                }
                catch (HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // Resource was deleted — this is expected for short-lived resources like rebuilders.
                    _logger.LogDebug("Log streaming for {ResourceName} ended because the resource was deleted.", resourceName);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error streaming logs for {ResourceName}.", resourceName);
                }
                finally
                {
                    try
                    {
                        try
                        {
                            RemovePendingFollowLogDeduplication(resourceName, logStream);
                        }
                        finally
                        {
                            // Remove only this registration. A canceled stream can finish after a
                            // replacement stream has registered under the same resource name.
                            // LogStreamState intentionally retains reference equality so this
                            // KeyValuePair overload performs an atomic identity-based removal.
                            _logStreams.TryRemove(new(resourceName, logStream));
                        }
                    }
                    finally
                    {
                        logStream.Dispose();
                    }
                }
            });
        }
        catch
        {
            _logStreams.TryRemove(new(resourceName, logStream));
            logStream.Dispose();
            throw;
        }
    }

    private void SetPendingFollowLogDeduplication(string resourceName, string? resourceUid, IReadOnlyList<LogEntry> flushedLogEntries)
    {
        if (flushedLogEntries.Count == 0)
        {
            lock (_pendingFollowLogDeduplicationsLock)
            {
                if (_pendingFollowLogDeduplications.TryGetValue(resourceName, out var pendingDeduplication) &&
                    HasSameResourceIdentity(pendingDeduplication.ResourceUid, resourceUid))
                {
                    RemovePendingFollowLogDeduplication(resourceName, pendingDeduplication);
                }
            }

            return;
        }

        // The terminal flush reads from the same external DCP log store as the normal follow stream.
        // The next follow batch can therefore replay entries that were just flushed. Keep occurrence
        // counts for the flushed entries only; using counts rather than a set preserves legitimate
        // repeated lines while skipping only the overlapping copies.
        var counts = new Dictionary<LogEntryKey, int>();
        DateTime? latestTimestamp = null;
        var remainingCount = 0;

        foreach (var logEntry in flushedLogEntries)
        {
            var key = LogEntryKey.Create(logEntry);
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
            remainingCount++;

            if (logEntry.Timestamp is { } timestamp &&
                (latestTimestamp is null || timestamp > latestTimestamp.Value))
            {
                latestTimestamp = timestamp;
            }
        }

        var newPendingDeduplication = new PendingFollowLogDeduplication(resourceUid, counts, latestTimestamp, remainingCount);
        lock (_pendingFollowLogDeduplicationsLock)
        {
            _pendingFollowLogDeduplications[resourceName] = newPendingDeduplication;
            if (_logStreams.TryGetValue(resourceName, out var logStream) &&
                HasSameResourceIdentity(logStream.ResourceUid, resourceUid))
            {
                logStream.PendingDeduplication = newPendingDeduplication;
            }
        }
    }

    private void ObservePendingFollowLogDeduplication(string resourceName, LogStreamState logStream)
    {
        Debug.Assert(Monitor.IsEntered(_pendingFollowLogDeduplicationsLock));

        if (_pendingFollowLogDeduplications.TryGetValue(resourceName, out var pendingDeduplication) &&
            HasSameResourceIdentity(pendingDeduplication.ResourceUid, logStream.ResourceUid))
        {
            logStream.PendingDeduplication = pendingDeduplication;
        }
    }

    private List<LogEntry> DeduplicateFollowBatch(string resourceName, LogStreamState logStream, IReadOnlyList<ResourceLogEntry> batch, List<LogEntry> logEntries)
    {
        lock (_pendingFollowLogDeduplicationsLock)
        {
            // Record ownership of these source positions under the same lock a terminal flush uses to
            // decide which skipped-tail lines the follow stream has already taken.
            LogStreamState.IncrementLineCounts(logStream.AcceptedLineCounts, batch);

            if (!_pendingFollowLogDeduplications.TryGetValue(resourceName, out var pendingDeduplication) ||
                !HasSameResourceIdentity(pendingDeduplication.ResourceUid, logStream.ResourceUid))
            {
                return logEntries;
            }

            logStream.PendingDeduplication = pendingDeduplication;

            List<LogEntry>? addedEntries = null;
            foreach (var logEntry in logEntries)
            {
                // Consume at most one pending occurrence per matching entry. If a flushed snapshot
                // contained the same line twice, the follow stream must replay it twice before both
                // copies are treated as overlap.
                var key = LogEntryKey.Create(logEntry);
                if (pendingDeduplication.Counts.TryGetValue(key, out var count) && count > 0)
                {
                    pendingDeduplication.Counts[key] = count - 1;
                    pendingDeduplication.RemainingCount--;
                    continue;
                }

                addedEntries ??= [];
                addedEntries.Add(logEntry);
            }

            // Terminal-state snapshots can overlap with the follow stream, but only around the flush.
            // Deduplicate against the flushed snapshot itself instead of rebuilding the full backlog
            // for every follow batch for the lifetime of a chatty resource. DCP log timestamps are
            // monotonic enough for this boundary: once the follow stream yields a newer timestamp, it
            // has moved past the overlap window. Timestamp-less entries cannot establish that boundary,
            // so drop the pending state after the first such batch to avoid suppressing future repeated
            // messages that happen to have the same content.
            if (pendingDeduplication.LatestTimestamp is null ||
                pendingDeduplication.RemainingCount == 0 ||
                logEntries.Any(entry => entry.Timestamp is null || entry.Timestamp > pendingDeduplication.LatestTimestamp.Value))
            {
                RemovePendingFollowLogDeduplication(resourceName, pendingDeduplication);
            }

            return addedEntries ?? [];
        }
    }

    private void RemovePendingFollowLogDeduplication(string resourceName, LogStreamState logStream)
    {
        lock (_pendingFollowLogDeduplicationsLock)
        {
            if (logStream.PendingDeduplication is { } pendingDeduplication)
            {
                // A new same-UID stream can adopt the same pending object after cancellation removes
                // this stream from _logStreams but before this cleanup runs. In that case ownership has
                // transferred, so the canceled stream must detach without removing the shared state.
                var handedOffToCurrentStream =
                    _logStreams.TryGetValue(resourceName, out var currentLogStream) &&
                    !ReferenceEquals(currentLogStream, logStream) &&
                    ReferenceEquals(currentLogStream.PendingDeduplication, pendingDeduplication);

                if (!handedOffToCurrentStream)
                {
                    RemovePendingFollowLogDeduplication(resourceName, pendingDeduplication);
                }

                logStream.PendingDeduplication = null;
            }
        }
    }

    private void RemovePendingFollowLogDeduplication(string resourceName, PendingFollowLogDeduplication pendingDeduplication)
    {
        Debug.Assert(Monitor.IsEntered(_pendingFollowLogDeduplicationsLock));

        // Remove only the exact state observed by this stream. A canceled stream from a previous object
        // incarnation can finish after its replacement has already installed new deduplication state.
        if (_pendingFollowLogDeduplications.TryGetValue(resourceName, out var currentDeduplication) &&
            ReferenceEquals(currentDeduplication, pendingDeduplication))
        {
            _pendingFollowLogDeduplications.Remove(resourceName);
        }

        // The dictionary owns the deduplication state. The current stream retains the same reference
        // so exact-object removal can clear both places without affecting a newer terminal flush.
        if (_logStreams.TryGetValue(resourceName, out var logStream) &&
            ReferenceEquals(logStream.PendingDeduplication, pendingDeduplication))
        {
            logStream.PendingDeduplication = null;
        }
    }

    private async Task ProcessEndpointChange(WatchEventType watchEventType, Endpoint endpoint)
    {
        if (ProcessResourceChange(_resourceState.EndpointsMap, watchEventType, endpoint) == ResourceChangeResult.Ignored)
        {
            return;
        }

        if (endpoint.Metadata.OwnerReferences is not null)
        {
            foreach (var ownerReference in endpoint.Metadata.OwnerReferences)
            {
                await TryRefreshResource(ownerReference.Kind, ownerReference.Name).ConfigureAwait(false);
            }
        }

        // A resource can display a URL for an endpoint owned by a different resource (see
        // ResourceUrlAnnotation.Endpoint and the cross-resource URL handling in ResourceSnapshotBuilder.GetUrls).
        // The refresh above only covers the endpoint's owning resource, so resources that merely reference the
        // endpoint would otherwise never learn that it became active/inactive and their URL would get stuck.
        await RefreshResourcesReferencingEndpoint(endpoint).ConfigureAwait(false);
    }

    private async Task RefreshResourcesReferencingEndpoint(Endpoint endpoint)
    {
        // Resolved from AppResources rather than ServicesMap: AppResources is built synchronously from the app
        // model before the resource watcher starts, so it can't race against the separate Service watch loop
        // that populates ServicesMap.
        var service = endpoint.Spec.ServiceName is { } serviceName
            ? _resourceState.AppResources.OfType<ServiceWithModelResource>().Select(s => s.Service).FirstOrDefault(s => s.Metadata.Name == serviceName)
            : null;

        if (service is null ||
            service.AppModelResourceName is not { } endpointOwnerResourceName ||
            service.EndpointName is not { } endpointName)
        {
            return;
        }

        foreach (var (resourceName, resource) in _resourceState.ApplicationModel)
        {
            if (StringComparers.ResourceName.Equals(resourceName, endpointOwnerResourceName))
            {
                // The owning resource was already refreshed above.
                continue;
            }

            if (!resource.TryGetUrls(out var urls) ||
                !urls.Any(u => u.Endpoint is { } e &&
                    StringComparers.ResourceName.Equals(e.Resource.Name, endpointOwnerResourceName) &&
                    string.Equals(e.EndpointName, endpointName, StringComparisons.EndpointAnnotationName)))
            {
                continue;
            }

            foreach (var appResource in _resourceState.AppResources)
            {
                if (appResource is IResourceReference reference &&
                    reference is not ServiceWithModelResource &&
                    StringComparers.ResourceName.Equals(reference.ModelResource.Name, resourceName))
                {
                    await TryRefreshResource(appResource.DcpResourceKind, appResource.DcpResourceName).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ProcessServiceChange(WatchEventType watchEventType, Service service)
    {
        if (ProcessResourceChange(_resourceState.ServicesMap, watchEventType, service) == ResourceChangeResult.Ignored)
        {
            return;
        }

        if (watchEventType is WatchEventType.Added or WatchEventType.Modified)
        {
            DcpModelUtilities.ApplyServiceAddressToEndpoint(service, _resourceState.AppResources);
        }

        foreach (var ((resourceKind, resourceName), _) in _resourceState.ResourceAssociatedServicesMap.Where(e => e.Value.Contains(service.Metadata.Name)))
        {
            await TryRefreshResource(resourceKind, resourceName).ConfigureAwait(false);
        }
    }

    private async ValueTask TryRefreshResource(string resourceKind, string resourceName)
    {
        CustomResource? cr = resourceKind switch
        {
            "Container" => _resourceState.ContainersMap.TryGetValue(resourceName, out var container) ? container : null,
            "ContainerExec" => _resourceState.ContainerExecsMap.TryGetValue(resourceName, out var containerExec) ? containerExec : null,
            "Executable" => _resourceState.ExecutablesMap.TryGetValue(resourceName, out var executable) ? executable : null,
            _ => null
        };

        if (cr is not null)
        {
            var appModelResourceName = cr.AppModelResourceName;

            if (appModelResourceName is not null &&
                _resourceState.ApplicationModel.TryGetValue(appModelResourceName, out var appModelResource))
            {
                Task publishTask;
                lock (_incarnationLock)
                {
                    // An endpoint or service change can refresh a cached workload after its UID
                    // was superseded but before the workload watch receives its delete event.
                    if (IsSuperseded(resourceKind, resourceName, cr.Metadata.Uid))
                    {
                        return;
                    }

                    var status = GetResourceStatus(cr);
                    publishTask = _executorEvents.PublishAsync(new OnResourceChangedContext(_shutdownToken, resourceKind, appModelResource, resourceName, status, status.State, s =>
                    {
                        if (cr is Container container)
                        {
                            return _snapshotBuilder.ToSnapshot(container, s);
                        }
                        else if (cr is Executable exe)
                        {
                            return _snapshotBuilder.ToSnapshot(exe, s);
                        }
                        else if (cr is ContainerExec containerExec)
                        {
                            return _snapshotBuilder.ToSnapshot(containerExec, s);
                        }
                        return s;
                    }));
                }

                await publishTask.ConfigureAwait(false);
            }
        }
    }

    private ResourceChangeResult ProcessResourceChange<T>(ConcurrentDictionary<string, T> map, WatchEventType watchEventType, T resource)
            where T : CustomResource, IKubernetesStaticMetadata
    {
        var resourceKey = (T.ObjectKind, resource.Metadata.Name);

        if (IsSuperseded(resourceKey.ObjectKind, resourceKey.Name, resource.Metadata.Uid))
        {
            // A delete for the old object still cleans up its cached state, unless the
            // replacement has already been observed under the same name.
            if (watchEventType != WatchEventType.Deleted ||
                (_observedResources.TryGetValue(resourceKey, out var current) &&
                 !string.Equals(current.Uid, resource.Metadata.Uid, StringComparison.Ordinal)))
            {
                return ResourceChangeResult.Ignored;
            }
        }

        switch (watchEventType)
        {
            case WatchEventType.Added:
            case WatchEventType.Modified:
                // DCP watches are torn down and re-established every few minutes (see
                // KubernetesService.WatchAsync, which wraps the watch in PeriodicRestartAsyncEnumerable).
                // A watch is backed by a list-and-watch request, so each fresh watch re-delivers every
                // object that currently exists, and those replays are indistinguishable from real
                // updates. Without this check a resource that never changes again - a container stuck
                // in FailedToStart, for example - keeps producing snapshot versions and keeps re-reading
                // DCP's log store for as long as the AppHost runs.
                // See https://github.com/microsoft/aspire/issues/18869.
                //
                // resourceVersion is the standard mechanism for detecting this: the server changes it
                // whenever the stored object changes and leaves it alone otherwise, so a replay of an
                // unchanged object carries the version we have already seen.
                // https://kubernetes.io/docs/reference/using-api/api-concepts/#resource-versions
                //
                // A delete can occur while the watch is disconnected, so the replacement Added event
                // can arrive without a preceding Deleted event. Kubernetes UIDs identify object
                // incarnations and let that replacement through even if its opaque resource version
                // happens to equal the value recorded for the previous object.
                // https://kubernetes.io/docs/concepts/overview/working-with-objects/names/#uids
                var resourceUid = resource.Metadata.Uid;
                var resourceVersion = resource.Metadata.ResourceVersion;
                var hasPreviousObservation = _observedResources.TryGetValue(resourceKey, out var previousObservation);
                var isSameResource = !hasPreviousObservation || HasSameResourceIdentity(previousObservation.Uid, resourceUid);

                // The value is opaque, so it is only compared for equality; ordering is explicitly not defined. 
                // An empty value means the server did not supply one, which is treated as "cannot tell", 
                // so the event is processed rather than risk suppressing a real change.
                if (isSameResource &&
                    !string.IsNullOrEmpty(resourceVersion) &&
                    string.Equals(previousObservation.ResourceVersion, resourceVersion, StringComparison.Ordinal))
                {
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Ignoring {ResourceKind} resource {ResourceName} reported by the DCP watch because its resource version {ResourceVersion} is unchanged.", T.ObjectKind, resource.Metadata.Name, resourceVersion);
                    }

                    return ResourceChangeResult.Ignored;
                }

                var isReplacement = hasPreviousObservation &&
                    !string.IsNullOrEmpty(previousObservation.Uid) &&
                    !string.IsNullOrEmpty(resourceUid) &&
                    !isSameResource;

                // Added is treated like Modified rather than using TryAdd. A watch restart replays
                // existing objects as Added, and if such an object changed while the watch was down,
                // keeping the stale instance would leave the map disagreeing with both the version
                // recorded here and the snapshot published to subscribers.
                _observedResources[resourceKey] = new(resourceUid, resourceVersion);
                map[resource.Metadata.Name] = resource;
                return isReplacement ? ResourceChangeResult.Replaced : ResourceChangeResult.Updated;

            case WatchEventType.Deleted:
                // A delete can reach this watcher before StartResourceAsync receives NotFound
                // from the API, leaving no observed UID for that path to mark later.
                if (!string.IsNullOrEmpty(resource.Metadata.Uid))
                {
                    _supersededResourceUids[resourceKey] = resource.Metadata.Uid;
                }
                _observedResources.TryRemove(resourceKey, out _);
                map.Remove(resource.Metadata.Name, out _);
                return ResourceChangeResult.Deleted;

            default:
                return ResourceChangeResult.Ignored;
        }
    }

    private bool IsSuperseded(string kind, string name, string? uid)
    {
        return _supersededResourceUids.TryGetValue((kind, name), out var supersededUid) &&
            string.Equals(supersededUid, uid, StringComparison.Ordinal);
    }

    private static bool HasSameResourceIdentity(string? previousUid, string? resourceUid)
    {
        return string.Equals(previousUid, resourceUid, StringComparison.Ordinal) ||
            (string.IsNullOrEmpty(previousUid) && string.IsNullOrEmpty(resourceUid));
    }

    private readonly record struct ObservedResource(string? Uid, string? ResourceVersion);

    private enum ResourceChangeResult
    {
        Ignored,
        Updated,
        Replaced,
        Deleted
    }

    private sealed class LogStreamState(string? resourceUid, long subscriberGeneration) : IDisposable
    {
        private readonly object _lock = new();
        // Guards only _deliveredLineCounts. It is separate from _lock because TryDeliver holds _lock while
        // synchronously invoking subscribers; a terminal flush must not wait on subscriber callbacks
        // before its own timeout starts protecting the watcher's output semaphore.
        private readonly object _countsLock = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Number of lines delivered to subscribers from each DCP log source, keyed by stream type.
        // The live stream reads every source from the start of its capture file, so these are also
        // the line offsets a later read of the same resource incarnation can skip.
        private readonly Dictionary<string, long> _deliveredLineCounts = new(StringComparer.Ordinal);
        // Guarded by _countsLock. Lets a terminal flush wait for an in-flight delivery without taking _lock.
        private bool _delivering;
        private TaskCompletionSource _deliveryProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;

        // Resource logger subscriber generation observed when this stream started. Delivered line counts
        // only describe what current subscribers have seen while this generation is unchanged.
        public long SubscriberGeneration { get; } = subscriberGeneration;

        // Number of lines from each DCP log source that the follow path has accepted for publication
        // (counted when deduplication runs, before the batch is published). Access is guarded by the
        // owning DcpResourceWatcher's pending-deduplication lock so a terminal flush can determine,
        // atomically with installing its pending deduplication, which skipped-tail lines the follow
        // path has already taken ownership of.
        public Dictionary<string, long> AcceptedLineCounts { get; } = new(StringComparer.Ordinal);

        public CancellationToken CancellationToken
        {
            get
            {
                lock (_lock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return _cancellation.Token;
                }
            }
        }

        public Task Task => _completion.Task;

        public string? ResourceUid { get; } = resourceUid;

        // Access is guarded by the owning DcpResourceWatcher's pending-deduplication lock.
        public PendingFollowLogDeduplication? PendingDeduplication { get; set; }

        public bool TryDeliver(IReadOnlyList<ResourceLogEntry> batch, Action deliver)
        {
            lock (_lock)
            {
                if (_disposed || _cancellation.IsCancellationRequested)
                {
                    return false;
                }

                lock (_countsLock)
                {
                    _delivering = true;
                }

                var delivered = false;
                TaskCompletionSource deliveryProgress;
                try
                {
                    // Cancellation takes this same lock, so reset cannot free the resource-name slot
                    // until a delivery that already started has finished publishing synchronously.
                    deliver();
                    delivered = true;
                }
                finally
                {
                    // Count after delivery so a terminal flush never skips a line that subscribers have not
                    // received yet. Entries removed by follow-log deduplication still count: the count is a
                    // position in DCP's capture file, not a number of lines added to the backlog.
                    lock (_countsLock)
                    {
                        if (delivered)
                        {
                            IncrementLineCounts(_deliveredLineCounts, batch);
                        }

                        _delivering = false;
                        deliveryProgress = _deliveryProgress;
                        _deliveryProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    deliveryProgress.TrySetResult();
                }

                return true;
            }
        }

        public Dictionary<string, long> GetDeliveredLineCounts()
        {
            lock (_countsLock)
            {
                return new(_deliveredLineCounts, StringComparer.Ordinal);
            }
        }

        // Completes once every line counted in acceptedLineCounts has been delivered, or once no delivery is
        // in flight (a delivery that threw will never be counted, so there is nothing more to wait for).
        public async Task WaitForDeliveryAsync(IReadOnlyDictionary<string, long> acceptedLineCounts, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task deliveryProgress;
                lock (_countsLock)
                {
                    if (!_delivering || acceptedLineCounts.All(pair => _deliveredLineCounts.GetValueOrDefault(pair.Key) >= pair.Value))
                    {
                        return;
                    }

                    deliveryProgress = _deliveryProgress.Task;
                }

                await deliveryProgress.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public static void IncrementLineCounts(Dictionary<string, long> counts, IReadOnlyList<ResourceLogEntry> batch)
        {
            foreach (var entry in batch)
            {
                if (entry.StreamType is { } streamType)
                {
                    counts[streamType] = counts.GetValueOrDefault(streamType) + 1;
                }
            }
        }

        public void Cancel()
        {
            lock (_lock)
            {
                if (!_disposed)
                {
                    _cancellation.Cancel();
                }
            }
        }

        public void Dispose()
        {
            try
            {
                lock (_lock)
                {
                    if (!_disposed)
                    {
                        _cancellation.Dispose();
                        _disposed = true;
                    }
                }
            }
            finally
            {
                _completion.TrySetResult();
            }
        }
    }

    private sealed class PendingFollowLogDeduplication(
        string? resourceUid,
        Dictionary<LogEntryKey, int> counts,
        DateTime? latestTimestamp,
        int remainingCount)
    {
        public string? ResourceUid { get; } = resourceUid;

        public Dictionary<LogEntryKey, int> Counts { get; } = counts;

        public DateTime? LatestTimestamp { get; } = latestTimestamp;

        public int RemainingCount { get; set; } = remainingCount;
    }
}
