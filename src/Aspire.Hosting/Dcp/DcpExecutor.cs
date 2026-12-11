// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001

using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Dcp.Model;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Utils;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;

namespace Aspire.Hosting.Dcp;

internal sealed class DcpExecutor : IDcpExecutor, IDcpObjectFactory, IAsyncDisposable
{
    internal const string DebugSessionPortVar = "DEBUG_SESSION_PORT";

    // Disposal of the DcpExecutor means shutting down watches and log streams,
    // and asking DCP to start the shutdown process. If we cannot complete these tasks within 10 seconds,
    // it probably means DCP crashed and there is no point trying further.
    private static readonly TimeSpan s_disposeTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger<DistributedApplication> _distributedApplicationLogger;
    private readonly IKubernetesService _kubernetesService;
    private readonly IConfiguration _configuration;
    private readonly ResourceLoggerService _loggerService;
    private readonly IDcpDependencyCheckService _dcpDependencyCheckService;
    private readonly DcpNameGenerator _nameGenerator;
    private readonly ILogger<DcpExecutor> _logger;
    private readonly DistributedApplicationModel _model;
    private readonly IDistributedApplicationEventing _distributedApplicationEventing;
    private readonly IOptions<DcpOptions> _options;
    private readonly DistributedApplicationExecutionContext _executionContext;
    private readonly DcpAppResourceStore _appResources;

    // Has an entry if we raised ResourceEndpointsAllocatedEvent for a resource with a given name.
    // We want to ensure we raise the event only once for each app model resource.
    // There may be multiple physical replicas of the same app model resource
    // which can result in the event being raised multiple times if we are not careful.
    private readonly HashSet<string> _endpointsAdvertised = new(StringComparers.ResourceName);
    private readonly HashSet<string> _connectionStringsAdvertised = new(StringComparers.ResourceName);

    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly DcpExecutorEvents _executorEvents;
    private readonly DcpResourceWatcher _resourceWatcher;
    private readonly PendingStartRegistry _pendingStarts = new();

    private readonly ExecutableCreator _executableCreator;
    private readonly ContainerCreator _containerCreator;
    private readonly ContainerNetworkEndpointProvisioner _containerNetworkEndpointProvisioner;
    private readonly PersistentPortAllocator _persistentPortAllocator;

    // Preserve the application-run endpoint context so explicit-start workloads use the same
    // container-network prerequisites and shared provisioning lifetime as initial workloads.
    private readonly TaskCompletionSource<ContainerNetworkEndpointContext> _containerNetworkEndpointContextSource;

    // Internal for testing.
    internal ResiliencePipeline<bool> DeleteResourceRetryPipeline { get; set; }

    private DcpInfo? _dcpInfo;
    private int _stopped;

    public DcpExecutor(ILogger<DcpExecutor> logger,
                       ILogger<DistributedApplication> distributedApplicationLogger,
                       DistributedApplicationModel model,
                       IKubernetesService kubernetesService,
                       IConfiguration configuration,
                       IDistributedApplicationEventing distributedApplicationEventing,
                       IOptions<DcpOptions> options,
                       DistributedApplicationExecutionContext executionContext,
                       ResourceLoggerService loggerService,
                       IDcpDependencyCheckService dcpDependencyCheckService,
                       DcpNameGenerator nameGenerator,
                        DcpExecutorEvents executorEvents,
                        DcpAppResourceStore appResources,
                        ExecutableCreator executableCreator,
                        ContainerCreator containerCreator,
                        ContainerNetworkEndpointProvisioner containerNetworkEndpointProvisioner,
                        ProfilingTelemetry profilingTelemetry,
                        PersistentPortAllocator persistentPortAllocator)
    {
        _distributedApplicationLogger = distributedApplicationLogger;
        _kubernetesService = kubernetesService;
        _configuration = configuration;
        _loggerService = loggerService;
        _dcpDependencyCheckService = dcpDependencyCheckService;
        _nameGenerator = nameGenerator;
        _executorEvents = executorEvents;
        _logger = logger;
        _model = model;
        _distributedApplicationEventing = distributedApplicationEventing;
        _options = options;
        _executionContext = executionContext;
        _appResources = appResources;

        _resourceWatcher = new DcpResourceWatcher(logger, kubernetesService, loggerService, executorEvents, model, _appResources, profilingTelemetry, _shutdownCancellation.Token);

        DeleteResourceRetryPipeline = DcpPipelineBuilder.BuildDeleteRetryPipeline(logger);

        _containerNetworkEndpointContextSource = new TaskCompletionSource<ContainerNetworkEndpointContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        _executableCreator = executableCreator;
        _containerCreator = containerCreator;
        _containerNetworkEndpointProvisioner = containerNetworkEndpointProvisioner;
        _persistentPortAllocator = persistentPortAllocator;
    }

    // Internal for testing.
    internal DcpResourceWatcher ResourceWatcher => _resourceWatcher;

    private string ContainerHostName => _configuration["AppHost:ContainerHostname"] ??
        (_options.Value.EnableAspireContainerTunnel ? KnownHostNames.DefaultContainerTunnelHostName : _dcpInfo?.Containers?.ContainerHostName ?? KnownHostNames.DockerDesktopHostBridge);

    public async Task RunApplicationAsync(CancellationToken ct = default)
    {
        using var activity = ProfilingTelemetry.StartDcpRunApplication(_configuration, _model.Resources.Count);

        // Container runtime details are only needed when the model has containers.
        _dcpInfo = _model.Resources.Any(r => r.IsContainer())
            ? await _dcpDependencyCheckService.GetDcpInfoAsync(cancellationToken: ct).ConfigureAwait(false)
            : await _dcpDependencyCheckService.GetDcpVersionAsync(ct).ConfigureAwait(false);

        Debug.Assert(_dcpInfo is not null, "DCP info should not be null at this point");

        // TODO: in the current Aspire implementation there a requirement that Executables and Containers backing Aspire resources
        // must be created only we created all AllocatedEndpoints these resource needed (e.g. for resolving environment variable values etc)
        // This is why we create objects in very specific order here.
        //
        // In future we should be able to make the model more flexible and streamline the DCP object creation logic by:
        // 1. Asynchronously publish AllocatedEndpoints as the Services associated with them transition to Ready state.
        // 2. Asynchronously create Executables and Containers as soon as all their dependencies are ready.

        try
        {
            _containerNetworkEndpointProvisioner.PrepareContainerNetwork();
            var containerVolumes = _containerCreator.PrepareContainerVolumes();

            using (var prepareServicesActivity = ProfilingTelemetry.StartDcpPrepareServices(_configuration))
            {
                try
                {
                    PrepareServices();
                }
                catch (Exception ex)
                {
                    prepareServicesActivity.SetError(ex);
                    throw;
                }
            }

            RenderedModelResource<Container>[] containers;
            RenderedModelResource<Executable>[] executables;
            using (var prepareResourcesActivity = ProfilingTelemetry.StartDcpPrepareResources(_configuration))
            {
                try
                {
                    containers = _containerCreator.PrepareObjects().ToArray();
                    _containerCreator.PrepareContainerExecutables();
                    executables = _executableCreator.PrepareObjects(ct).ToArray();
                    AllocateExecutableTargetPorts(executables);

                    prepareResourcesActivity.SetDcpPreparedResourceCounts(containers.Length, executables.Length);
                }
                catch (Exception ex)
                {
                    prepareResourcesActivity.SetError(ex);
                    throw;
                }
            }

            // Resources, and their commands, are visible from here on, before the startup begins to start them.
            _pendingStarts.AwaitStartup(
                containers.Where(c => !IsDelayedStart(c.DcpResource)).Select(c => c.DcpResourceName)
                    .Concat(executables.Where(e => !IsDelayedStart(e.DcpResource)).Select(e => e.DcpResourceName)));

            await _executorEvents.PublishAsync(new OnResourcesPreparedContext(ct)).ConfigureAwait(false);

            _resourceWatcher.Start();

            var createServices = Task.Run(() => CreateAllDcpObjectsAsync<Service>(ct), ct);

            var getProxyAddresses = Task.Run(async () =>
            {
                await createServices.ConfigureAwait(false);

                var proxiedWithNoAddress = _appResources.Get().OfType<AppResource<Service>>().Select(r => r.DcpResource)
                .Where(sr => !sr.HasCompleteAddress && sr.Spec.AddressAllocationMode != AddressAllocationModes.Proxyless);

                await UpdateWithEffectiveAddressInfo(proxiedWithNoAddress, ct, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }, ct);

            var createContainerNetworks = Task.Run(() => CreateAllDcpObjectsAsync<ContainerNetwork>(ct), ct);

            var createContainerVolumes = Task.Run(async () =>
            {
                await CreateDcpObjectsAsync(containerVolumes, ct).ConfigureAwait(false);
                var observedVolumes = await WaitForStateAsync(
                    containerVolumes,
                    volume => volume.Status?.State,
                    [ContainerVolumeState.Ready],
                    TimeSpan.FromMinutes(1),
                    ct).ConfigureAwait(false);
                EnsureContainerVolumesReady(observedVolumes);
            }, ct);

            var createWorkloadEndpoints = Task.Run(async () =>
            {
                await Task.WhenAll([getProxyAddresses, createContainerNetworks]).WaitAsync(ct).ConfigureAwait(false);

                List<IResource> endpointAllocatedResources = [];
                foreach (var executable in executables)
                {
                    if (DcpModelUtilities.TryAddWorkloadAllocatedEndpoints(
                        executable,
                        _options.Value.EnableAspireContainerTunnel,
                        ContainerHostName))
                    {
                        endpointAllocatedResources.Add(executable.ModelResource);
                    }
                }

                foreach (var container in containers)
                {
                    if (DcpModelUtilities.TryAddWorkloadAllocatedEndpoints(
                        container,
                        _options.Value.EnableAspireContainerTunnel,
                        ContainerHostName))
                    {
                        endpointAllocatedResources.Add(container.ModelResource);
                    }
                }

                // Allocate every endpoint that is known before workload creation before publishing any
                // resource-specific endpoint events. URL callbacks can reference endpoints on other
                // resources, so publishing per-resource while another resource is still allocating can
                // make a valid cross-resource callback observe an unallocated endpoint.
                var endpointEvents = new List<ResourceEndpointsAllocatedEvent>();
                lock (_endpointsAdvertised)
                {
                    foreach (var resource in endpointAllocatedResources.Distinct())
                    {
                        if (_endpointsAdvertised.Add(resource.Name))
                        {
                            endpointEvents.Add(new ResourceEndpointsAllocatedEvent(resource, _executionContext.Services));
                        }
                    }
                }

                // Finalize the entire allocated batch before notifying observers so a handler can resolve
                // another resource's browser URLs without waiting for a later notification.
                await _executorEvents.PublishAsync(new OnEndpointsAllocatedContext(ct, endpointEvents)).ConfigureAwait(false);

            }, ct);

            // Container creation and executable configuration may both require endpoints expressed within the container network.
            var endpointContext = new ContainerNetworkEndpointContext(
                createContainerNetworks,
                createWorkloadEndpoints,
                _shutdownCancellation.Token);
            _containerNetworkEndpointContextSource.SetResult(endpointContext);

            var createExecutables = Task.Run(async () =>
            {
                await createWorkloadEndpoints.ConfigureAwait(false);

                await CreateRenderedResourcesAsync(_executableCreator, executables, endpointContext, ct).ConfigureAwait(false);
            }, ct);

            var createContainers = Task.Run(async () =>
            {
                await Task.WhenAll(createWorkloadEndpoints, createContainerVolumes).ConfigureAwait(false);

                await CreateRenderedResourcesAsync(_containerCreator, containers, endpointContext, ct).ConfigureAwait(false);
            }, ct);

            // Now wait for all "leaf" creations to complete.
            await Task.WhenAll(createExecutables, createContainers).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            _shutdownCancellation.Cancel();
            _containerNetworkEndpointContextSource.TrySetException(ex);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return StopCoreAsync(_options.Value.WaitForResourceCleanup, cancellationToken);
    }

    public Task<bool> StopAndWaitForResourceCleanupAsync(CancellationToken cancellationToken)
    {
        return StopCoreAsync(waitForResourceCleanup: true, cancellationToken);
    }

    /// <returns>
    /// <see langword="true"/> when DCP confirmed that the application resources were cleaned up before this method returned.
    /// </returns>
    private async Task<bool> StopCoreAsync(bool waitForResourceCleanup, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _stopped, 1, 0) != 0)
        {
            // Already stopped/stop in progress. That stop may not wait for resource cleanup, so it cannot be confirmed here.
            return false;
        }

        _shutdownCancellation.Cancel();

        try
        {
            await _resourceWatcher.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "One or more monitoring tasks terminated with an error.");
        }

        var resourcesCleanedUp = false;
        try
        {
            if (waitForResourceCleanup)
            {
                // DCP reports cleanup failures itself, through its logs, which reach the AppHost through the DCP
                // log stream.
                await _kubernetesService.CleanupResourcesAsync(cancellationToken).ConfigureAwait(false);
                resourcesCleanedUp = true;
            }

            // The app orchestrator (represented by kubernetesService here) will perform a resource cleanup
            // (if not done already) when the app host process exits.
            // This is just a perf optimization, so we do not care that much if this call fails.
            // There is not much difference for single app run, but for tests that tend to launch multiple instances
            // of app host from the same process, the gain from programmatic orchestrator shutdown is significant
            // See https://github.com/microsoft/aspire/issues/6561 for more info.
            await _kubernetesService.StopServerAsync(Model.ResourceCleanup.Full, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Application orchestrator could not be stopped programmatically.");
        }

        return resourcesCleanedUp;
    }

    public async ValueTask DisposeAsync()
    {
        var disposeCts = new CancellationTokenSource();
        disposeCts.CancelAfter(s_disposeTimeout);
        await StopAsync(disposeCts.Token).ConfigureAwait(false);
        foreach (var ar in _appResources.Get())
        {
            ar.Dispose();
        }
    }

    internal static string GetResourceType<T>(T resource, IResource appModelResource) where T : CustomResource
    {
        return resource switch
        {
            Container => KnownResourceTypes.Container,
            Executable => appModelResource.GetResourceType(),
            ContainerExec => KnownResourceTypes.ContainerExec,
            _ => throw new InvalidOperationException($"Unknown resource type {resource.GetType().Name}")
        };
    }

    Task IDcpObjectFactory.UpdateWithEffectiveAddressInfo(IEnumerable<Service> services, CancellationToken cancellationToken, TimeSpan? timeout)
        => UpdateWithEffectiveAddressInfo(services, cancellationToken, timeout);

    // Watches DCP object updates via a Kubernetes watch wrapped in the supplied retry pipeline,
    // till all objects reach desired state or a timeout occurs.
    // Returns names of objects that did not reach the desired state.
    private async Task<HashSet<string>> WatchUntilDesiredStateAsync<TDcpResource>(
        IEnumerable<TDcpResource> objects,
        Func<TDcpResource, TDcpResource, bool> isInDesiredState,
        ResiliencePipeline pipeline,
        CancellationToken cancellationToken)
        where TDcpResource : CustomResource, IKubernetesStaticMetadata
    {
        var objectsByName = new Dictionary<string, TDcpResource>(StringComparer.Ordinal);
        var pending = new HashSet<string>(StringComparer.Ordinal);

        foreach (var o in objects)
        {
            var name = o.Metadata.Name;
            objectsByName[name] = o;
            pending.Add(name);
        }

        if (pending.Count == 0)
        {
            return pending;
        }

        try
        {
            await pipeline.ExecuteAsync(async (attemptCancellationToken) =>
            {
                // Note: a Kubernetes watch, when started, will return at least one event per existing object,
                // so we won't miss any state already present at the time the watch starts.
                var changeEnumerator = _kubernetesService.WatchAsync<TDcpResource>(cancellationToken: attemptCancellationToken);
                await foreach (var (evt, observed) in changeEnumerator.ConfigureAwait(false))
                {
                    if (evt == WatchEventType.Bookmark)
                    {
                        // Bookmarks do not contain any data.
                        continue;
                    }

                    if (!objectsByName.TryGetValue(observed.Metadata.Name, out var original))
                    {
                        // Not one of the objects we are tracking.
                        continue;
                    }

                    if (pending.Contains(observed.Metadata.Name) && isInDesiredState(original, observed))
                    {
                        pending.Remove(observed.Metadata.Name);
                    }

                    if (pending.Count == 0)
                    {
                        return; // We are done.
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutRejectedException) { }

        // Best-effort final direct query for any still-pending objects in case the watch missed updates.
        foreach (var name in pending.ToArray())
        {
            var original = objectsByName[name];
            try
            {
                var fetched = await _kubernetesService.GetAsync<TDcpResource>(name, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (isInDesiredState(original, fetched))
                {
                    pending.Remove(name);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Failed to fetch latest state for {Kind} '{Name}' during DCP watch fallback.", original.Kind, name);
            }
        }

        return pending;
    }

    // Waits till provided set of Services have their addresses allocated by the orchestrator
    // and updates them with the allocated address information.
    private async Task UpdateWithEffectiveAddressInfo(IEnumerable<Service> services, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var needAddressAllocated = services.Where(s => !s.HasCompleteAddress).ToArray();
        if (needAddressAllocated.Length == 0)
        {
            return;
        }

        var createServicePipeline = DcpPipelineBuilder.BuildObjectWatchRetryPipeline(_options.Value, _logger, timeout);
        var initialServiceCount = needAddressAllocated.Length;
        HashSet<string> stillPending = [.. needAddressAllocated.Select(s => s.Metadata.Name)];
        using var activity = ProfilingTelemetry.StartDcpAllocateServiceAddresses(_configuration, initialServiceCount);

        try
        {
            stillPending = await WatchUntilDesiredStateAsync(
                needAddressAllocated,
                isInDesiredState: (original, observed) =>
                {
                    if (!observed.HasCompleteAddress)
                    {
                        return false;
                    }

                    original.ApplyAddressInfoFrom(observed);
                    activity.AddDcpServiceAddressAllocated(original.Metadata.Name);
                    return true;
                },
                createServicePipeline,
                cancellationToken).ConfigureAwait(false);

            // For services that still don't have an address, log a warning and emit a failure event.
            foreach (var sar in needAddressAllocated)
            {
                if (stillPending.Contains(sar.Metadata.Name))
                {
                    _distributedApplicationLogger.LogWarning("Unable to allocate a network port for service '{ServiceName}'; service may be unreachable and its clients may not work properly.", sar.Metadata.Name);
                    activity.AddDcpServiceAddressAllocationFailed(sar.Metadata.Name);
                }
            }

            if (_options.Value.EnableAspireContainerTunnel)
            {
                // Tunnel endpoints will be enabled (and get their endpoints) on as-needed basis. We are done for now.
                return;
            }

            // Container services are services that "mirror" their primary (host) service counterparts, but expose addresses usable from container network.
            // Without the tunnel we rely on Docker Desktop host.docker.internal bridge,
            // which means we just need to update their ports from primary services, changing the address to container host.
            var containerServices = _appResources.Get().OfType<AppResource<Service>>().Select(r => (
                Service: r.DcpResource,
                PrimaryServiceName: r.DcpResource.Metadata.Annotations?.TryGetValue(CustomResource.PrimaryServiceNameAnnotation, out var psn) == true ? psn : null)
            )
            .Where(cs => !string.IsNullOrEmpty(cs.PrimaryServiceName) && cs.Service?.HasCompleteAddress is not true);

            foreach (var cs in containerServices)
            {
                var primaryService = _appResources.Get().OfType<ServiceWithModelResource>().Select(sar => sar.Service)
                    .First(svc => svc.Metadata.Name.Equals(cs.PrimaryServiceName));
                cs.Service!.ApplyAddressInfoFrom(primaryService);
                cs.Service!.Status!.EffectiveAddress = ContainerHostName;
            }
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
        finally
        {
            activity.SetDcpServiceAllocatedCount(initialServiceCount - stillPending.Count);
        }
    }

    internal static void EnsureContainerVolumesReady(IEnumerable<ContainerVolume> volumes)
    {
        var unreadyVolumes = volumes
            .Where(volume => !string.Equals(volume.Status?.State, ContainerVolumeState.Ready, StringComparison.Ordinal))
            .ToArray();
        if (unreadyVolumes.Length == 0)
        {
            return;
        }

        var details = string.Join(
            ", ",
            unreadyVolumes.Select(volume =>
                $"'{volume.Spec.Name ?? volume.Metadata.Name}': current state is '{volume.Status?.State ?? "(unknown)"}'"));
        throw new DistributedApplicationException($"One or more container volumes did not become ready: {details}");
    }

    // Waits until each provided object reports a state that is in finalStates, or until timeout elapses.
    // Returns the latest observed instance for each input object so callers can inspect Status.
    public async Task<IReadOnlyList<TDcpResource>> WaitForStateAsync<TDcpResource>(
        IEnumerable<TDcpResource> objects,
        Func<TDcpResource, string?> stateSelector,
        IReadOnlyCollection<string> finalStates,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where TDcpResource : CustomResource, IKubernetesStaticMetadata
    {
        // Latest observed instance per object name. Seeded with the inputs so that if no events arrive
        // we still return something meaningful (with whatever Status was on the input).
        var allItems = objects.ToArray();
        var latest = new Dictionary<string, TDcpResource>(StringComparer.Ordinal);
        foreach (var obj in allItems)
        {
            latest[obj.Metadata.Name] = obj;
        }

        var pending = allItems.Where(o => !IsInFinalState(stateSelector(o), finalStates)).ToArray();
        if (pending.Length > 0)
        {
            var pipeline = DcpPipelineBuilder.BuildObjectWatchRetryPipeline(_options.Value, _logger, timeout);

            await WatchUntilDesiredStateAsync(
                pending,
                isInDesiredState: (_, observed) =>
                {
                    latest[observed.Metadata.Name] = observed;
                    return IsInFinalState(stateSelector(observed), finalStates);
                },
                pipeline,
                cancellationToken).ConfigureAwait(false);
        }

        return latest.Values.ToArray();

        static bool IsInFinalState(string? state, IReadOnlyCollection<string> finalStates)
        {
            if (state is null)
            {
                return false;
            }

            return finalStates.Any(fs => string.Equals(state, fs, StringComparison.Ordinal));
        }
    }

    private Task CreateAllDcpObjectsAsync<RT>(CancellationToken cancellationToken) where RT : CustomResource, IKubernetesStaticMetadata
    {
        var objects = _appResources.Get().OfType<AppResource<RT>>().Select(ar => ar.DcpResource);
        return CreateDcpObjectsAsync(objects, cancellationToken);
    }

    Task IDcpObjectFactory.CreateDcpObjectsAsync<T>(IEnumerable<T> objects, CancellationToken cancellationToken)
        => CreateDcpObjectsAsync(objects, cancellationToken);

    Task<T> IDcpObjectFactory.PatchDcpObjectAsync<T>(T obj, Action<T> change, CancellationToken cancellationToken)
        => PatchDcpObjectAsync(obj, change, cancellationToken);

    private async Task<T> PatchDcpObjectAsync<T>(T obj, Action<T> change, CancellationToken cancellationToken)
        where T : CustomResource, IKubernetesStaticMetadata
    {
        var patch = CreatePatch(obj, change);
        var result = await _kubernetesService.PatchAsync(obj, patch, cancellationToken).ConfigureAwait(false);
        change(obj);

        return result;
    }

    private async Task CreateDcpObjectsAsync<RT>(IEnumerable<RT> objects, CancellationToken cancellationToken) where RT : CustomResource, IKubernetesStaticMetadata
    {
        var toCreate = objects.ToImmutableArray();
        if (toCreate.Length == 0)
        {
            return;
        }

        try
        {
            using var currentActivity = ProfilingTelemetry.CurrentActivity(_configuration);
            var tasks = new List<Task>();
            foreach (var rtc in toCreate)
            {
                currentActivity.AnnotateTraceContext(rtc.Annotate);
                tasks.Add(Task.Run(async () =>
                {
                    await _kubernetesService.CreateAsync(rtc, cancellationToken).ConfigureAwait(false);
                }, cancellationToken));
            }
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            // We catch and suppress the OperationCancelledException because the user may CTRL-C
            // during start up of the resources.
            _logger.LogDebug(ex, "Cancellation during creation of resources.");
        }
    }

    /// <summary>
    /// Creates DCP Service objects that represent services exposed by resources in the model via endpoints (EndpointAnnotations).
    /// </summary>
    private void PrepareServices()
    {
        _logger.LogDebug("Preparing services. Ports randomized: {RandomizePorts}", _options.Value.RandomizePorts);

        var serviceProducers = _model.Resources
            .Select(r => (ModelResource: r, Endpoints: r.Annotations.OfType<EndpointAnnotation>().ToArray()))
            .Where(sp => sp.Endpoints.Any())
            .ToArray();

        // Resolve endpoint behavior before any dynamic allocation.
        foreach (var sp in serviceProducers)
        {
            foreach (var endpoint in sp.Endpoints)
            {
                endpoint.SetResolvedIsProxied(GetEffectiveIsProxied(sp.ModelResource, endpoint, _options.Value.RandomizePorts));
                DcpModelUtilities.ValidateEndpointPorts(sp.ModelResource, endpoint);
            }
        }

        // Create DCP services after known ports are excluded, allocating missing proxyless public ports as needed.
        foreach (var sp in serviceProducers)
        {
            var endpoints = sp.Endpoints;

            foreach (var endpoint in endpoints)
            {
                var (serviceName, isNew) = _nameGenerator.GetServiceName(sp.ModelResource, endpoint, endpoint.DefaultNetworkID);
                if (!isNew)
                {
                    _logger.LogWarning("Encountered the same service-endpoint combination more than once for {EndpointName} on resource {ResourceName} when creating default endpoint services. This should never happen.", endpoint.Name, sp.ModelResource.Name);
                    continue;
                }

                var svc = Service.Create(serviceName);

                EnsureProxylessEndpointPort(sp.ModelResource, endpoint);

                if (DcpModelUtilities.TryGetEffectiveFixedPublicPort(sp.ModelResource, endpoint, _options.Value.RandomizePorts, out var fixedPublicPort))
                {
                    svc.Spec.Port = fixedPublicPort;
                }
                else if (endpoint.IsProxied && _persistentPortAllocator.PersistenceEnabled)
                {
                    var portKey = GetPersistentPublicPortKey(sp.ModelResource, endpoint);
                    svc.Spec.Port = _persistentPortAllocator.GetOrAllocatePersistentPort(
                        portKey,
                        endpoint.Protocol);
                }

                svc.Spec.Protocol = PortProtocol.FromProtocolType(endpoint.Protocol);
                if (string.Equals(KnownHostNames.Localhost, endpoint.TargetHost, StringComparison.OrdinalIgnoreCase))
                {
                    svc.Spec.Address = KnownHostNames.Localhost;
                }
                else
                {
                    svc.Spec.Address = endpoint.TargetHost;
                }

                if (!endpoint.IsProxied)
                {
                    svc.Spec.AddressAllocationMode = AddressAllocationModes.Proxyless;
                }

                // So we can associate the service with the resource that produced it and the endpoint it represents.
                svc.Annotate(CustomResource.ResourceNameAnnotation, sp.ModelResource.Name);
                svc.Annotate(CustomResource.EndpointNameAnnotation, endpoint.Name);

                var smr = new ServiceWithModelResource(sp.ModelResource, svc, endpoint);
                _appResources.Add(smr);
            }
        }

        var containers = _model.Resources.Where(r => r.IsContainer());
        if (!containers.Any())
        {
            return; // No container resources--no need bother with container-to-host connections.
        }

        if (_options.Value.EnableAspireContainerTunnel)
        {
            // Tunnel services and tunnel configuration is set up together with containers, dynamically.
            return;
        }

        // Legacy (no tunnel) mode: we are going to just proxy all host endpoint into the container network.
        var hostResources = _model.Resources.Select(HostResourceWithEndpoints.Create).OfType<HostResourceWithEndpoints>().ToList();

        foreach (var re in hostResources)
        {
            var containerNetworkServices = _containerNetworkEndpointProvisioner.CreateContainerNetworkServices(re);
            _appResources.AddRange(containerNetworkServices.Select(cns => cns.ServiceResource));
        }
    }

    private static bool GetEffectiveIsProxied(IResource resource, EndpointAnnotation endpoint, bool randomizePorts)
    {
        if (!resource.SupportsProxy())
        {
            return false;
        }

        if (endpoint.IsExplicitlyProxied is bool isProxied)
        {
            return isProxied;
        }

        if (randomizePorts)
        {
            return true;
        }

        return !resource.HasPersistentLifetime();
    }

    private void AllocateExecutableTargetPorts(IEnumerable<RenderedModelResource<Executable>> executables)
    {
        // Allocate per rendered executable so replicas receive distinct target ports.
        foreach (var executable in executables)
        {
            if (!executable.DcpResource.TryGetAnnotationAsObjectList<ServiceProducerAnnotation>(
                CustomResource.ServiceProducerAnnotation,
                out var serviceProducerAnnotations))
            {
                continue;
            }

            var annotationsByServiceName = serviceProducerAnnotations.ToDictionary(a => a.ServiceName, StringComparer.Ordinal);
            var annotationsChanged = false;

            foreach (var serviceProducer in executable.ServicesProduced)
            {
                var endpoint = serviceProducer.EndpointAnnotation;
                if (!endpoint.IsProxied ||
                    EndpointAnnotation.NormalizePort(endpoint.TargetPort) is not null)
                {
                    continue;
                }

                var annotation = annotationsByServiceName[serviceProducer.Service.Metadata.Name];

                // DCP's dynamic producer-port allocation probes an ephemeral port, releases it, and
                // later passes it to the child process. Allocate from Aspire's non-ephemeral range
                // instead so unrelated outbound connections cannot claim the port during that gap.
                annotation.Port = _persistentPortAllocator.AllocateTransientPort(endpoint.Protocol);
                annotationsChanged = true;
            }

            if (annotationsChanged)
            {
                // Annotation lists are deserialized copies, so persist the allocated ports back to the DCP resource.
                executable.DcpResource.SetAnnotationAsObjectList(
                    CustomResource.ServiceProducerAnnotation,
                    serviceProducerAnnotations);
            }
        }
    }

    private void EnsureProxylessEndpointPort(IResource resource, EndpointAnnotation endpoint)
    {
        if (endpoint.IsProxied ||
            !DcpModelUtilities.NeedsGeneratedPublicPort(resource, endpoint, randomizePorts: false))
        {
            return;
        }

        var portKey = GetPersistentPublicPortKey(resource, endpoint);
        var publicPort = _persistentPortAllocator.GetOrAllocatePersistentPort(
            portKey,
            endpoint.Protocol);
        _logger.LogDebug("Allocated public port {Port} for proxyless endpoint '{EndpointName}' on resource '{ResourceName}'.", publicPort, endpoint.Name, resource.Name);

        endpoint.Port = publicPort;
        if (!resource.IsContainer())
        {
            endpoint.TargetPort = publicPort;
        }
    }

    private static PersistentPortAllocationKey GetPersistentPublicPortKey(IResource resource, EndpointAnnotation endpoint)
    {
        return new PersistentPortAllocationKey(resource.Name, endpoint.Name);
    }

    internal static void SetInitialResourceState(IResource resource, IAnnotationHolder annotationHolder)
    {
        // Store the initial state of the resource
        if (resource.TryGetLastAnnotation<ResourceSnapshotAnnotation>(out var initial) &&
            initial.InitialSnapshot.State?.Text is string state && !string.IsNullOrEmpty(state))
        {
            annotationHolder.Annotate(CustomResource.ResourceStateAnnotation, state);
        }
    }

    public async Task CreateRenderedResourcesAsync<TDcpResource, TContext>(
       IObjectCreator<TDcpResource, TContext> creator,
       IEnumerable<RenderedModelResource<TDcpResource>> resources,
       TContext context,
       CancellationToken cancellationToken)
       where TDcpResource : CustomResource, IKubernetesStaticMetadata
    {
        if (!resources.Any())
        {
            return;
        }
        var allResources = resources.ToArray();

        var allResourceKinds = allResources.Select(r => r.DcpResourceKind).Distinct();
        if (allResourceKinds.Count() != 1)
        {
            throw new ArgumentException($"All resources should be of the same kind when calling CreateRenderedResourcesAsync. Found resource kinds: {string.Join(", ", allResourceKinds)}");
        }

        var tasks = new List<Task>();

        foreach (var group in allResources.GroupBy(e => e.ModelResource))
        {
            var groupList = group.ToList();
            var groupKey = group.Key;
            tasks.Add(Task.Run(() => CreateResourceReplicasAsync(groupKey, groupList, creator, context, cancellationToken), cancellationToken));
        }
        await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates DCP resource replicas for a single Aspire model resource, handling all lifecycle events uniformly.
    /// This is the unified creation path for all resource types (Executable, Container, ContainerExec).
    /// </summary>
    private async Task CreateResourceReplicasAsync<TDcpResource, TContext>(
        IResource modelResource,
        IEnumerable<RenderedModelResource<TDcpResource>> replicaResources,
        IObjectCreator<TDcpResource, TContext> creator,
        TContext context,
        CancellationToken cancellationToken)
        where TDcpResource : CustomResource, IKubernetesStaticMetadata
    {
        var resourceLogger = _loggerService.GetLogger(modelResource);
        var resourceType = GetResourceType(replicaResources.First().DcpResource, modelResource);
        Debug.Assert(replicaResources.Any());
        var replicas = replicaResources.ToArray();
        using var activity = ProfilingTelemetry.StartResourceCreate(_configuration, modelResource, resourceType, replicas.Length);
        PendingStartGroup? pending = null;

        try
        {
            // No concurrent start/stop operations on the same resource.
            using var _ = await ConcurrencyUtils.AcquireAllAsync(replicas.Select(r => r.SerializedOpSemaphore), cancellationToken).ConfigureAwait(false);

            // Publish snapshots built from DCP resources. Do this now to populate more values from DCP (source) to ensure they're
            // available if the resource isn't immediately started because it's waiting or is configured for explicit start.
            foreach (var r in replicas)
            {
                var snapshotBuild = BuildSnapshotFunc(r.DcpResource);

                await _executorEvents.PublishAsync(new OnResourceChangedContext(
                    _shutdownCancellation.Token, resourceType, modelResource,
                    r.DcpResourceName, new ResourceStatus(null, null, null),
                    PreviousState: null,
                    snapshotBuild)
                ).ConfigureAwait(false);
            }

            // Note: DcpExecutor contract allows SOME replicas to be ready while others are not,
            // but the Aspire model does not allow this today.

            var allReady = replicas.All(r => creator.IsReadyToCreate(r, context));
            if (!allReady)
            {
                // Resource uses explicit startup and is not ready to create yet.
                // Publish NotStarted state; the resource will be created later via StartResourceAsync.
                foreach (var r in replicas)
                {
                    await _executorEvents.PublishAsync(new OnResourceChangedContext(
                        cancellationToken, resourceType, modelResource,
                        r.DcpResource.Metadata.Name,
                        new ResourceStatus(KnownResourceStates.NotStarted, null, null),
                        PreviousState: null,
                        s => s with
                        {
                            State = new ResourceStateSnapshot(KnownResourceStates.NotStarted, null)
                        })
                    ).ConfigureAwait(false);
                }
                return;
            }

            if (replicas.All(r => IsDelayedStart(r.DcpResource)))
            {
                // DCP resources with Spec.Start=false are created now so they are visible to DCP and the dashboard,
                // but their process/container is not actually started until StartResourceAsync flips Spec.Start to true.
                // Keep BeforeResourceStartedEvent tied to the actual start operation rather than object creation.
                foreach (var r in replicas)
                {
                    await _executorEvents.PublishAsync(new OnResourceChangedContext(
                        cancellationToken, resourceType, modelResource,
                        r.DcpResource.Metadata.Name,
                        new ResourceStatus(KnownResourceStates.NotStarted, null, null),
                        PreviousState: null,
                        s => s with
                        {
                            State = new ResourceStateSnapshot(KnownResourceStates.NotStarted, null)
                        })
                    ).ConfigureAwait(false);
                }

                foreach (var er in replicas)
                {
                    // Once the object exists without starting the instance, a Stop acts on it, for example on a persistent
                    // container that DCP found already running. Until then (creation can wait for parameter values) DCP
                    // knows nothing to stop, and a Stop only cancels the starts that wait for the creation.
                    await CreateReplicaAsync(er, () => _pendingStarts.ObjectCreated(er.DcpResourceName)).ConfigureAwait(false);
                }

                return;
            }

            // Until a replica reaches DCP, a Stop can cancel its start, also before it begins here. The replicas share one
            // wait, so a canceled replica only stays out of it; the wait itself is canceled once every replica is (see
            // PendingStartRegistry).
            pending = _pendingStarts.BeginStartup([.. replicas.Select(r => r.DcpResourceName)], cancellationToken);
            foreach (var replica in replicas)
            {
                pending.HoldsInstanceLock(replica.DcpResourceName);
            }
            try
            {
                pending.Token.ThrowIfCancellationRequested();
                await PublishConnectionStringAvailableEventAsync(modelResource, pending.Token).ConfigureAwait(false);

                // For single-replica resources (e.g. containers), include the DCP resource name in the starting event.
                // For multi-replica resources (e.g. projects with replicas), the starting event applies to the group, so DcpResourceName is null.
                var startingDcpName = replicas.Length == 1 ? replicas[0].DcpResourceName : null;
                await _executorEvents.PublishAsync(new OnResourceStartingContext(pending.Token, resourceType, modelResource, startingDcpName) { IsInstanceStartCanceled = pending.IsStartCanceled }).ConfigureAwait(false);

                foreach (var er in replicas)
                {
                    if (!pending.TryCommit(er.DcpResourceName))
                    {
                        if (pending.IsCanceled(er.DcpResourceName))
                        {
                            // Stopped while its siblings waited. Publish again: the starting event may have overwritten
                            // the state that the Stop published.
                            await PublishStartCanceledAsync(er).ConfigureAwait(false);
                            continue;
                        }

                        // The run is stopping.
                        pending.Token.ThrowIfCancellationRequested();
                    }

                    await CreateReplicaAsync(er, created: null).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (replicas.All(r => pending.IsCanceled(r.DcpResourceName)) && !_shutdownCancellation.IsCancellationRequested)
            {
                // Every replica was stopped before it reached DCP. Nothing was launched, so this isn't a failure, even when
                // code that the start waited for failed in response to the cancellation.
                if (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "The canceled start of '{ResourceName}' ended with an exception.", modelResource.Name);
                }

                foreach (var er in replicas)
                {
                    await PublishStartCanceledAsync(er).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            resourceLogger.LogError(ex, "Failed to create resource {ResourceName}", modelResource.Name);
            // A replica that was stopped before it reached DCP stays NotStarted; only the others failed to start. Ask the
            // startup's own start: a replica stopped and then started again isn't canceled anymore, but the startup still
            // didn't start it.
            var canceled = replicas.Where(r => pending?.IsCanceled(r.DcpResourceName) ?? _pendingStarts.IsCanceled(r.DcpResourceName)).ToArray();
            if (canceled.Length == 0)
            {
                await _executorEvents.PublishAsync(new OnResourceFailedToStartContext(cancellationToken, resourceType, modelResource, DcpResourceName: null)).ConfigureAwait(false);
            }
            else
            {
                foreach (var er in replicas.Except(canceled))
                {
                    await _executorEvents.PublishAsync(new OnResourceFailedToStartContext(cancellationToken, resourceType, modelResource, er.DcpResourceName)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // Also when the startup failed before it began the replicas' start, so that a later Stop doesn't take a start
            // of them for the startup's.
            _pendingStarts.EndStartup(replicas.Select(r => r.DcpResourceName));
            foreach (var r in replicas)
            {
                r.MarkInitialized();
            }

            // A Start command waits for the replicas to be initialized, so end these starts only now. Otherwise a Stop in
            // between would find just the queued Start, cancel it, and report that the replica didn't start while the
            // replica that reached DCP here keeps running.
            pending?.Dispose();
        }

        Func<CustomResourceSnapshot, CustomResourceSnapshot> BuildSnapshotFunc(CustomResource dcpResource)
        {
            return dcpResource switch
            {
                Container container => s => _resourceWatcher.SnapshotBuilder.ToSnapshot(container, s),
                Executable exe => s => _resourceWatcher.SnapshotBuilder.ToSnapshot(exe, s),
                ContainerExec containerExec => s => _resourceWatcher.SnapshotBuilder.ToSnapshot(containerExec, s),
                _ => throw new NotImplementedException($"Does not support snapshots for resources of type '{dcpResource.Kind}'")
            };
        }

        async Task CreateReplicaAsync(RenderedModelResource<TDcpResource> er, Action? created)
        {
            try
            {
                await creator.CreateObjectAsync(er, context, resourceLogger, this, cancellationToken).ConfigureAwait(false);
                created?.Invoke();
                await PublishConnectionStringAvailableEventAsync(er.ModelResource, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (FailedToApplyEnvironmentException ex)
            {
                // For this exception we don't want the noise of the stack trace, we've already
                // provided more detail where we detected the issue (e.g. envvar name). To get
                // more diagnostic information reduce logging level for DCP log category to Debug.
                await _executorEvents.PublishAsync(new OnResourceFailedToStartContext(cancellationToken, resourceType, er.ModelResource, er.DcpResource.Metadata.Name, ex.Message)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                resourceLogger.LogError(ex, "Failed to create resource {ResourceName}", er.ModelResource.Name);
                await _executorEvents.PublishAsync(new OnResourceFailedToStartContext(cancellationToken, resourceType, er.ModelResource, er.DcpResource.Metadata.Name)).ConfigureAwait(false);
            }
        }
    }

    private static bool IsDelayedStart(CustomResource resource) =>
        resource is Container { Spec.Start: false } or Executable { Spec.Start: false };

    /// <summary>
    /// Gets information about the resource's DCP instance. ReplicaInstancesAnnotation is added in BeforeStartEvent.
    /// </summary>
    internal static DcpInstance GetDcpInstance(IResource resource, int instanceIndex)
    {
        if (!resource.TryGetInstances(out var instances))
        {
            throw new DistributedApplicationException($"Couldn't find required {nameof(DcpInstancesAnnotation)} annotation on resource {resource.Name}.");
        }

        foreach (var instance in instances)
        {
            if (instance.Index == instanceIndex)
            {
                return instance;
            }
        }

        throw new DistributedApplicationException($"Couldn't find required instance ID for index {instanceIndex} on resource {resource.Name}.");
    }

    /// <summary>
    /// Create a patch update using the specified resource.
    /// A copy is taken of the resource to avoid permanently changing it.
    /// </summary>
    private static V1Patch CreatePatch<T>(T obj, Action<T> change) where T : CustomResource
    {
        // This method isn't very efficient.
        // If mass or frequent patches are required then we may want to create patches manually.
        var current = JsonSerializer.SerializeToNode(obj);

        var copy = JsonSerializer.Deserialize<T>(current)!;
        change(copy);

        var changed = JsonSerializer.SerializeToNode(copy);

        var jsonPatch = JsonPatch.Create(current, changed);
        return new V1Patch(jsonPatch, V1Patch.PatchType.JsonPatch);
    }

    public IResourceReference GetResource(string resourceName)
    {
        if (!TryGetResource(resourceName, out var matchingResource))
        {
            throw new InvalidOperationException($"Resource '{resourceName}' not found.");
        }

        return matchingResource;
    }

    public bool TryGetResource(string resourceName, [NotNullWhen(true)] out IResourceReference? resourceReference)
    {
        resourceReference = _appResources.Get()
            .Where(r => r.DcpResource is not Service)
            .Where(r => string.Equals(r.DcpResource.Metadata.Name, resourceName, StringComparisons.ResourceName))
            .OfType<IResourceReference>().FirstOrDefault();
        return resourceReference is not null;
    }

    public async Task<DcpStopOutcome> StopResourceAsync(IResourceReference resourceReference, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping resource '{ResourceName}'...", resourceReference.DcpResourceName);
        var appResource = (IAppResource)resourceReference;
        bool stopped = false;
        var stoppedBeforeLaunch = false;

        using var activity = ProfilingTelemetry.StartResourceStop(_configuration, resourceReference.ModelResource, appResource.DcpResourceKind, appResource.DcpResourceName);
        try
        {
            // No concurrent start/stop operations on the same resource. Must wait for initialization to complete.
            await appResource.Initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var _ = await ConcurrencyUtils.AcquireAllAsync([appResource.SerializedOpSemaphore], cancellationToken).ConfigureAwait(false);

            if (!await DcpObjectExistsAsync(appResource.DcpResource, cancellationToken).ConfigureAwait(false))
            {
                // There's nothing to stop, for example because the creation after the start reached DCP failed. Starts and
                // stops of the instance are serialized, so a start can't create the object meanwhile.
                _pendingStarts.ObjectDeleted(resourceReference.DcpResourceName);
                return DcpStopOutcome.NotFound;
            }

            // DCP decides what the stop does. For an object that the AppHost created without starting it, DCP stops a
            // workload that it found running, such as a persistent container, also one that it finds only after the
            // stop; if it has launched nothing, it reports no state, and never a terminal one, so the stop is done (see
            // DcpModelUtilities.IsStoppedBeforeLaunch).
            stopped = await DeleteResourceRetryPipeline.ExecuteAsync(async (resourceName, attemptCancellationToken) =>
            {
                V1Patch patch;
                switch (appResource.DcpResource)
                {
                    case Container c:
                        patch = CreatePatch(c, obj => obj.Spec.Stop = true);
                        await _kubernetesService.PatchAsync(c, patch, attemptCancellationToken).ConfigureAwait(false);
                        _pendingStarts.ObjectStopped(resourceReference.DcpResourceName);
                        var cu = await _kubernetesService.GetAsync<Container>(c.Metadata.Name, cancellationToken: attemptCancellationToken).ConfigureAwait(false);
                        // DCP reports FailedToStart (terminal) when the stop arrives before the container was launched.
                        if (cu.Status?.State is ContainerState.Exited or ContainerState.FailedToStart)
                        {
                            _logger.LogDebug("Container '{ResourceName}' was stopped.", resourceReference.DcpResourceName);
                            return true;
                        }
                        else if (DcpModelUtilities.IsStoppedBeforeLaunch(cu))
                        {
                            _logger.LogDebug("Container '{ResourceName}' was stopped before it was launched.", resourceReference.DcpResourceName);
                            stoppedBeforeLaunch = true;
                            return true;
                        }
                        else
                        {
                            _logger.LogDebug("Container '{ResourceName}' is still running; trying again to stop it...", resourceReference.DcpResourceName);
                            return false;
                        }

                    case Executable e:
                        patch = CreatePatch(e, obj => obj.Spec.Stop = true);
                        await _kubernetesService.PatchAsync(e, patch, attemptCancellationToken).ConfigureAwait(false);
                        _pendingStarts.ObjectStopped(resourceReference.DcpResourceName);
                        var eu = await _kubernetesService.GetAsync<Executable>(e.Metadata.Name, cancellationToken: attemptCancellationToken).ConfigureAwait(false);
                        // DCP reports FailedToStart (terminal) when the stop arrives before the process was launched,
                        // e.g. when a resource is stopped right after a restart re-created it.
                        if (eu.Status?.State is ExecutableState.Finished or ExecutableState.Terminated or ExecutableState.FailedToStart)
                        {
                            _logger.LogDebug("Executable '{ResourceName}' was stopped.", resourceReference.DcpResourceName);
                            return true;
                        }
                        else if (DcpModelUtilities.IsStoppedBeforeLaunch(eu))
                        {
                            _logger.LogDebug("Executable '{ResourceName}' was stopped before it was launched.", resourceReference.DcpResourceName);
                            stoppedBeforeLaunch = true;
                            return true;
                        }
                        else
                        {
                            _logger.LogDebug("Executable '{ResourceName}' is still running; trying again to stop it...", resourceReference.DcpResourceName);
                            return false;
                        }

                    default:
                        throw new InvalidOperationException($"Unexpected resource type: {appResource.DcpResourceKind}");
                }
            }, resourceReference.DcpResourceName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
        finally
        {
            activity.SetResourceStopped(stopped);
        }

        if (!stopped)
        {
            throw new InvalidOperationException($"Failed to stop resource '{resourceReference.DcpResourceName}'.");
        }

        return stoppedBeforeLaunch ? DcpStopOutcome.StoppedBeforeLaunch : DcpStopOutcome.Stopped;
    }

    private async Task<bool> DcpObjectExistsAsync(CustomResource resource, CancellationToken cancellationToken)
    {
        try
        {
            switch (resource)
            {
                case Container c:
                    await _kubernetesService.GetAsync<Container>(c.Metadata.Name, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case Executable e:
                    await _kubernetesService.GetAsync<Executable>(e.Metadata.Name, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
            }

            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task StartResourceAsync(IResourceReference resourceReference, CancellationToken cancellationToken)
    {
        var appResource = (IAppResource)resourceReference;
        var resourceType = GetResourceType(appResource.DcpResource, resourceReference.ModelResource);
        var resourceLogger = _loggerService.GetLogger(resourceReference.DcpResourceName);
        using var activity = ProfilingTelemetry.StartResourceStart(_configuration, resourceReference.ModelResource, appResource.DcpResourceKind, appResource.DcpResourceName, resourceType);
        // Until the start reaches DCP, a Stop or the caller can cancel it, and the instance then doesn't start
        // (see PendingStartRegistry). Everything before the commit waits with pending.Token.
        using var pending = _pendingStarts.Begin([appResource.DcpResourceName], cancellationToken);
        // A Stop doesn't interrupt the deletion of the object that the start replaces, so a failed deletion is a failure
        // of the start even when a Stop canceled it meanwhile.
        var deleting = false;

        try
        {
            _logger.LogDebug("Starting {ResourceType} '{ResourceName}'.", appResource.DcpResourceKind, resourceReference.DcpResourceName);

            // No concurrent start/stop operations on the same resource. Must wait for initialization to complete.
            if (!appResource.Initialized.IsCompleted &&
                IsDelayedStart(appResource.DcpResource) &&
                resourceReference.ModelResource.GetLifetimeType() == Lifetime.Persistent)
            {
                // Persistent resources can be waiting for parameters while DCP registers them without starting them.
                var notifications = _executionContext.Services.GetRequiredService<ResourceNotificationService>();
                await notifications.WaitForInitializationOnManualStartAsync(
                    resourceReference.ModelResource, resourceReference.DcpResourceName, appResource.Initialized, pending.Token).ConfigureAwait(false);
            }
            else
            {
                await appResource.Initialized.WaitAsync(pending.Token).ConfigureAwait(false);
            }

            using var _ = await ConcurrencyUtils.AcquireAllAsync([appResource.SerializedOpSemaphore], pending.Token).ConfigureAwait(false);
            // The starts that this one waited behind launched what it replaces. If this start is canceled after it deletes
            // that object, it reports that the instance didn't start.
            pending.HoldsInstanceLock(appResource.DcpResourceName);

            // For resources that need delete/recreate startup, raise the starting event after deletion. This is required because
            // deleting the existing DCP object temporarily overrides the status with a terminal state, such as "Exited".
            switch (resourceReference)
            {
                // We need to handle explicit start persistent resources specially on first launch as they may already be running, so we need to register them with DCP to discover their status.
                // A Stop that set Spec.Stop on such an object leaves it unable to start, because Spec.Stop never goes back
                // to false; the start then replaces the object, like any other restart.
                case RenderedModelResource<Container> { DcpResource.Spec.Start: false } cr when !DcpModelUtilities.ShouldDeferCreateForExplicitStart(cr.ModelResource, cr.DcpResource.Spec.Start) && !_pendingStarts.IsStopped(cr.DcpResourceName):
                    await PublishStartingStateAsync().ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(cr.ModelResource, pending.Token).ConfigureAwait(false);
                    await _executorEvents.PublishAsync(new OnResourceStartingContext(pending.Token, resourceType, cr.ModelResource, cr.DcpResourceName) { IsInstanceStartCanceled = pending.IsStartCanceled }).ConfigureAwait(false);
                    CommitOrThrow(pending, cr.DcpResourceName);
                    await PatchDcpObjectAsync(cr.DcpResource, static c => c.Spec.Start = true, cancellationToken).ConfigureAwait(false);
                    break;

                case RenderedModelResource<Executable> { DcpResource.Spec.Start: false } er when !DcpModelUtilities.ShouldDeferCreateForExplicitStart(er.ModelResource, er.DcpResource.Spec.Start) && !_pendingStarts.IsStopped(er.DcpResourceName):
                    await PublishStartingStateAsync().ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(er.ModelResource, pending.Token).ConfigureAwait(false);
                    await _executorEvents.PublishAsync(new OnResourceStartingContext(pending.Token, resourceType, er.ModelResource, er.DcpResourceName) { IsInstanceStartCanceled = pending.IsStartCanceled }).ConfigureAwait(false);
                    CommitOrThrow(pending, er.DcpResourceName);
                    await PatchDcpObjectAsync(er.DcpResource, static e => e.Spec.Start = true, cancellationToken).ConfigureAwait(false);
                    break;

                case RenderedModelResource<Container> cr:
                    // A cancellation doesn't interrupt the deletion: the start checks for it once the old object is gone.
                    deleting = true;
                    await EnsureResourceDeletedAsync<Container>(resourceReference, pending, cancellationToken).ConfigureAwait(false);
                    deleting = false;
                    pending.Token.ThrowIfCancellationRequested();

                    // Ensure we explicitly start the container even if original container was created in "delay-start" mode.
                    cr.DcpResource.Spec.Start = true;

                    await PublishStartingStateAsync().ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(resourceReference.ModelResource, pending.Token).ConfigureAwait(false);
                    await _executorEvents.PublishAsync(new OnResourceStartingContext(pending.Token, resourceType, resourceReference.ModelResource, resourceReference.DcpResourceName) { IsInstanceStartCanceled = pending.IsStartCanceled }).ConfigureAwait(false);
                    var containerEndpointContext = await _containerNetworkEndpointContextSource.Task.WaitAsync(pending.Token).ConfigureAwait(false);
                    CommitOrThrow(pending, cr.DcpResourceName);
                    await _containerCreator.CreateObjectAsync(cr, containerEndpointContext, resourceLogger, this, cancellationToken).ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(resourceReference.ModelResource, cancellationToken).ConfigureAwait(false);
                    break;
                case RenderedModelResource<Executable> er:
                    // A cancellation doesn't interrupt the deletion: the start checks for it once the old object is gone.
                    deleting = true;
                    await EnsureResourceDeletedAsync<Executable>(resourceReference, pending, cancellationToken).ConfigureAwait(false);
                    deleting = false;
                    pending.Token.ThrowIfCancellationRequested();

                    // Ensure we explicitly start the executable even if original executable was created in "delay-start" mode.
                    er.DcpResource.Spec.Start = true;

                    await PublishStartingStateAsync().ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(resourceReference.ModelResource, pending.Token).ConfigureAwait(false);
                    await _executorEvents.PublishAsync(new OnResourceStartingContext(pending.Token, resourceType, resourceReference.ModelResource, resourceReference.DcpResourceName) { IsInstanceStartCanceled = pending.IsStartCanceled }).ConfigureAwait(false);
                    var executableEndpointContext = await _containerNetworkEndpointContextSource.Task.WaitAsync(pending.Token).ConfigureAwait(false);
                    CommitOrThrow(pending, er.DcpResourceName);
                    await _executableCreator.CreateObjectAsync(er, executableEndpointContext, resourceLogger, this, cancellationToken).ConfigureAwait(false);
                    await PublishConnectionStringAvailableEventAsync(resourceReference.ModelResource, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    throw new InvalidOperationException($"Unexpected resource type: {appResource.DcpResourceKind}");
            }
        }
        catch (OperationCanceledException) when (IsCanceledBeforeDcp(pending, appResource.DcpResourceName))
        {
            // Nothing was launched, so the instance simply doesn't start: it's NotStarted rather than FailedToStart, and
            // the caller sees the cancellation. A Stop already reported it in the resource's log.
            if (pending.TryEndCanceled(appResource.DcpResourceName))
            {
                if (!pending.IsCanceled(appResource.DcpResourceName))
                {
                    resourceLogger.LogInformation("The start was canceled before the resource was launched.");
                }

                await PublishStartCanceledAsync(resourceReference).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !deleting && IsStoppedBeforeDcp(pending, appResource.DcpResourceName))
        {
            // A Stop canceled the start, and code that the start waited for failed in response, for example with an
            // exception that wraps the cancellation. Nothing was launched, so the start was canceled all the same.
            _logger.LogDebug(ex, "The canceled start of '{ResourceName}' ended with an exception.", appResource.DcpResourceName);
            if (pending.TryEndCanceled(appResource.DcpResourceName))
            {
                await PublishStartCanceledAsync(resourceReference).ConfigureAwait(false);
            }

            throw new OperationCanceledException(
                $"The start of '{appResource.DcpResourceName}' was canceled before the resource was launched.", ex, pending.Token);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            if (ex is not FailedToApplyEnvironmentException)
            {
                // FailedToApplyEnvironmentException is logged with actionable details where it is detected,
                // so avoid duplicating that entry with a generic stack trace.
                _logger.LogError(ex, "Failed to start resource {ResourceName}", resourceReference.ModelResource.Name);
            }

            await _executorEvents.PublishAsync(new OnResourceFailedToStartContext(cancellationToken, resourceType, resourceReference.ModelResource, resourceReference.DcpResourceName, ex.Message)).ConfigureAwait(false);
            throw;
        }

        Task PublishStartingStateAsync()
        {
            // Mark only this instance active before connection-string callbacks can block on parameters.
            // Keep OnResourceStartingContext later so BeforeResourceStartedEvent ordering is unchanged.
            return _executorEvents.PublishAsync(new OnResourceChangedContext(
                cancellationToken,
                resourceType,
                resourceReference.ModelResource,
                resourceReference.DcpResourceName,
                new ResourceStatus(KnownResourceStates.Starting, null, null),
                PreviousState: null,
                UpdateSnapshot: static snapshot => snapshot with { State = KnownResourceStates.Starting }));
        }
    }

    /// <summary>
    /// Cancels the starts of the instance that haven't reached DCP, and waits until the canceled starts have ended.
    /// </summary>
    public async Task<PendingStartCancellation> CancelPendingStartAsync(IResourceReference resourceReference, CancellationToken cancellationToken)
    {
        // Other starts create the instance's object only when they reach DCP, or remove the old one before they wait for
        // the instance's dependencies, so a Stop that cancels them leaves nothing running. The first start of an
        // explicit-start persistent resource instead keeps the object that the AppHost created without starting it, and
        // DCP may have found that resource already running. Whether it did is DCP's to report, and asking first would
        // race with that report, so the Stop doesn't ask: it stops the object, and DCP stops whatever it finds for it,
        // also after the Stop (see StopResourceAsync). Spec.Start only ever changes from false to true, when a start
        // launches or replaces the object, and that start's own progress then decides what the Stop does, so reading
        // it here, without the instance's lock, is safe.
        var stopsObject = IsDelayedStart(((IAppResource)resourceReference).DcpResource) &&
            _pendingStarts.HasObject(resourceReference.DcpResourceName);
        var outcome = _pendingStarts.Cancel(resourceReference.DcpResourceName, stopsObject, out var groupsToCancel, out var unwound, out var replacement);
        var groupsCanceled = Task.CompletedTask;
        try
        {
            if (outcome == PendingStartCancellation.Canceled && replacement is null)
            {
                // Report the stop at once. A replica whose siblings share its startup wait stays out of that wait, which
                // ends only when their dependencies are ready, so its start doesn't end sooner. The starting event tells
                // that wait which replicas this start leaves out, so leaving Waiting this way doesn't release it.
                LogStartCanceled();
                await PublishStartCanceledAsync(resourceReference).ConfigureAwait(false);
            }
        }
        finally
        {
            // The canceled starts must end even if reporting the stop failed. Canceling runs the callbacks registered on
            // the starts' token, and the continuations of code that awaits it, on the calling thread. Run them on the
            // thread pool so that the bounded wait below covers them too: code that blocks there mustn't hold the Stop
            // beyond the timeout.
            if (groupsToCancel.Length > 0)
            {
                groupsCanceled = Task.Run(() => CancelGroups(groupsToCancel, resourceReference.DcpResourceName), CancellationToken.None);
            }
        }

        try
        {
            // A start ends once the code that it waits for observes the cancellation. Code that ignores it mustn't hold
            // the Stop forever.
            await Task.WhenAll(groupsCanceled, unwound).WaitAsync(CanceledStartUnwindTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"The canceled start of '{resourceReference.DcpResourceName}' didn't end within {CanceledStartUnwindTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds.",
                ex);
        }

        if (replacement is not null)
        {
            // The canceled start was deleting the object that it replaces, which the cancellation doesn't interrupt, and it
            // reported the instance's state when it ended. If the deletion failed, the object may still run, and the
            // caller has to stop it, unless a newer start of the instance took over: that start replaces the object, and
            // stopping it would stop that start's instance. A Start that begins after this check, as the caller stops the
            // object, can still take the instance's lock first; the caller then stops what that Start launched. Like a
            // Stop and a Start sent at the same moment, the two aren't ordered.
            if (replacement.LeftObjectToStop())
            {
                return PendingStartCancellation.Committed;
            }

            LogStartCanceled();
        }

        return outcome;

        void LogStartCanceled() =>
            _loggerService.GetLogger(resourceReference.DcpResourceName).LogInformation("Stopped before the resource was launched; its start was canceled.");
    }

    // How long a Stop waits for a start that it canceled to end.
    internal TimeSpan CanceledStartUnwindTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private void CancelGroups(PendingStartGroup[] groups, string dcpResourceName)
    {
        foreach (var group in groups)
        {
            try
            {
                group.Cancel();
            }
            catch (Exception ex)
            {
                // A cancellation callback threw. The other callbacks still ran, and the start ends on its own, so the
                // exception doesn't change the Stop's outcome; it must not go unobserved on the thread pool either.
                _logger.LogWarning(ex, "A cancellation callback of the canceled start of '{ResourceName}' threw an exception.", dcpResourceName);
            }
        }
    }

    public bool HasDcpObject(IResourceReference resourceReference) => _pendingStarts.HasObject(resourceReference.DcpResourceName);

    /// <summary>Whether the most recent start of the instance was canceled before it reached DCP, and it hasn't started since.</summary>
    internal bool IsStartCanceled(string dcpResourceName) => _pendingStarts.IsCanceled(dcpResourceName);

    private static void CommitOrThrow(PendingStartGroup pending, string dcpResourceName)
    {
        if (!pending.TryCommit(dcpResourceName))
        {
            throw new OperationCanceledException(
                $"The start of '{dcpResourceName}' was canceled before the resource was launched.", pending.Token);
        }
    }

    /// <summary>
    /// Whether a canceled start ended before it reached DCP because a Stop canceled it, or its caller did (for example, a
    /// Start command whose client disconnected). A start that the stopping AppHost canceled fails as before.
    /// </summary>
    private bool IsCanceledBeforeDcp(PendingStartGroup pending, string dcpResourceName) =>
        !pending.IsCommitted(dcpResourceName) &&
        !_shutdownCancellation.IsCancellationRequested &&
        (pending.IsCanceled(dcpResourceName) || pending.Token.IsCancellationRequested);

    /// <summary>Whether a Stop canceled the start before it reached DCP, while the AppHost isn't stopping.</summary>
    private bool IsStoppedBeforeDcp(PendingStartGroup pending, string dcpResourceName) =>
        pending.IsCanceled(dcpResourceName) &&
        !pending.IsCommitted(dcpResourceName) &&
        !_shutdownCancellation.IsCancellationRequested;

    /// <summary>
    /// Publishes the state of an instance whose start was canceled before it reached DCP, unless a newer start of the
    /// instance began since: that start determines the instance's state.
    /// </summary>
    private Task PublishStartCanceledAsync(IResourceReference resourceReference)
    {
        var appResource = (IAppResource)resourceReference;
        var dcpResourceName = resourceReference.DcpResourceName;
        // A start clears the instance's cancellation when it begins. IsCurrent repeats the check in the updates of the
        // resource and its children, so that a report can't replace the states that a start which began meanwhile
        // publishes: leaving Waiting would release that start's dependency wait.
        if (!_pendingStarts.IsCanceled(dcpResourceName))
        {
            return Task.CompletedTask;
        }

        var resourceType = GetResourceType(appResource.DcpResource, resourceReference.ModelResource);
        return _executorEvents.PublishAsync(new OnResourceChangedContext(
            _shutdownCancellation.Token, resourceType, resourceReference.ModelResource, dcpResourceName,
            new ResourceStatus(KnownResourceStates.NotStarted, null, null),
            PreviousState: null,
            s => s with { State = new ResourceStateSnapshot(KnownResourceStates.NotStarted, null), ExitCode = null })
        {
            IsCurrent = () => _pendingStarts.IsCanceled(dcpResourceName)
        });
    }

    private async Task EnsureResourceDeletedAsync<T>(IResourceReference resource, PendingStartGroup pending, CancellationToken cancellationToken) where T : CustomResource, IKubernetesStaticMetadata
    {
        _logger.LogDebug("Ensuring '{ResourceName}' is deleted.", resource.DcpResourceName);

        // The start replaces the object from here on: a Stop that cancels it leaves nothing running once this deletion,
        // which the Stop doesn't interrupt, completes. Until here, a Stop must stop the object itself, and it still has
        // to if the deletion fails. A Stop that canceled the start earlier found the object to stop, so leave it.
        using var deletion = pending.TryBeginDeletion(resource.DcpResourceName) ?? throw new OperationCanceledException(
            $"The start of '{resource.DcpResourceName}' was canceled before the resource was launched.", pending.Token);

        // Reset cached callback results so they are re-evaluated on restart.
        ForgetCachedCallbackResults(resource.ModelResource);
        ForgetConnectionStringAvailableEvent(resource.ModelResource);

        // The delete watch can clear its observation while the API deletion is still being polled.
        string? deletedUid = null;
        var result = await DeleteResourceRetryPipeline.ExecuteAsync(async (resourceName, attemptCancellationToken) =>
        {
            string? uid = null;

            // Make deletion part of the retry loop--we have seen cases during test execution when
            // the deletion request completed with success code, but it was never "acted upon" by DCP.

            try
            {
                var r = await _kubernetesService.DeleteAsync<T>(resourceName, cancellationToken: attemptCancellationToken).ConfigureAwait(false);
                uid = r.Uid();
                deletedUid = uid;

                _logger.LogDebug("Delete request for '{ResourceName}' successfully completed. Resource to delete has UID '{Uid}'.", resourceName, uid);
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("Delete request for '{ResourceName}' returned NotFound.", resourceName);

                // Not found means the resource is truly gone from the API server, which is our goal. Report success.
                return true;
            }

            // Ensure resource is deleted. DeleteAsync returns before the resource is completely deleted so we must poll
            // to discover when it is safe to recreate the resource. This is required because the resources share the same name.
            // Deleting a resource might take a while (more than 10 seconds), because DCP tries to gracefully shut it down first
            // before resorting to more extreme measures.

            try
            {
                _logger.LogDebug("Polling DCP to check if '{ResourceName}' is deleted...", resourceName);
                var r = await _kubernetesService.GetAsync<T>(resourceName, cancellationToken: attemptCancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Get request for '{ResourceName}' returned resource with UID '{Uid}'.", resourceName, uid);

                return false;
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("Get request for '{ResourceName}' returned NotFound.", resourceName);

                // Success.
                return true;
            }
        }, resource.DcpResourceName, cancellationToken).ConfigureAwait(false);

        if (!result)
        {
            throw new DistributedApplicationException($"Failed to delete '{resource.DcpResourceName}' successfully before restart.");
        }

        deletion.Complete();

        // Do not suppress updates from an object whose deletion failed.
        _resourceWatcher.MarkPreviousIncarnationSuperseded(T.ObjectKind, resource.DcpResourceName, deletedUid);
    }

    /// <summary>
    /// Clears cached callback results on resource annotations so they are re-evaluated on restart.
    /// </summary>
    private static void ForgetCachedCallbackResults(IResource resource)
    {
        if (resource.TryGetEnvironmentVariables(out var envCallbacks))
        {
            foreach (var callback in envCallbacks)
            {
                ((ICallbackResourceAnnotation<EnvironmentCallbackContext, Dictionary<string, object>>)callback).ForgetCachedResult();
            }
        }

        if (resource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsCallbacks))
        {
            foreach (var callback in argsCallbacks)
            {
                ((ICallbackResourceAnnotation<CommandLineArgsCallbackContext, IList<object>>)callback).ForgetCachedResult();
            }
        }

        if (resource.TryGetAnnotationsOfType<LaunchToolArgsCallbackAnnotation>(out var launchToolArgsCallbacks))
        {
            foreach (var callback in launchToolArgsCallbacks)
            {
                ((ICallbackResourceAnnotation<CommandLineArgsCallbackContext, IList<object>>)callback).ForgetCachedResult();
            }
        }
    }

    private void ForgetConnectionStringAvailableEvent(IResource resource)
    {
        lock (_connectionStringsAdvertised)
        {
            _connectionStringsAdvertised.Remove(resource.Name);
        }
    }

    private async Task PublishConnectionStringAvailableEventAsync(IResource resource, CancellationToken ct)
    {
        if (!DcpModelUtilities.AreResourceEndpointsAllocated(resource))
        {
            return;
        }

        lock (_connectionStringsAdvertised)
        {
            if (!_connectionStringsAdvertised.Add(resource.Name))
            {
                return;
            }
        }

        await _executorEvents.PublishAsync(new OnConnectionStringAvailableContext(ct, resource)).ConfigureAwait(false);
    }
}
