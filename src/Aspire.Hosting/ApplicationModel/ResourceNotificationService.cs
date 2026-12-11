// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ContainerState = Aspire.Hosting.Dcp.Model.ContainerState;
using ExecutableState = Aspire.Hosting.Dcp.Model.ExecutableState;

#pragma warning disable ASPIRERESOURCELIFECYCLE001 // Application-state sources and lifecycle-command overrides are experimental.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// A service that allows publishing and subscribing to changes in the state of a resource.
/// </summary>
public class ResourceNotificationService : IDisposable
{
    // Resource state is keyed by the unique name of the resource. This could be the name of the resource, or a replica ID.
    private readonly ConcurrentDictionary<string, ResourceNotificationState> _resourceNotificationStates = new();
    private readonly ILogger<ResourceNotificationService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly CancellationTokenSource _disposing = new();
    private readonly ResourceLoggerService _resourceLoggerService;
    private readonly TaskCompletionSource _initialStatesPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Action<ResourceEvent, string?>? OnResourceUpdated { get; set; }

    /// <summary>
    /// Called after an update of an instance of a resource with a <see cref="ResourceApplicationStateAnnotation"/> is
    /// published, outside the instance's lock. Its published state can change without an orchestrator observation, so
    /// the orchestrator uses this to keep the resources that follow the instance's lifetime up to date.
    /// </summary>
    internal Func<IResource, string, Task>? ApplicationStateUpdatePublished { get; set; }
    private IConfiguration? Configuration => _serviceProvider.GetService<IConfiguration>();

    // This is for testing
    internal WaitBehavior DefaultWaitBehavior { get; set; }

    /// <summary>
    /// Creates a new instance of <see cref="ResourceNotificationService"/>.
    /// </summary>
    /// <remarks>
    /// Obsolete. Use the constructor that accepts an <see cref="ILogger{ResourceNotificationService}"/>, <see cref="IHostApplicationLifetime"/> and <see cref="IServiceProvider"/>.<br/>
    /// This constructor will be removed in the next major version of Aspire.
    /// </remarks>
    /// <param name="logger">The logger.</param>
    /// <param name="hostApplicationLifetime">The host application lifetime.</param>
    [Obsolete($"""
        {nameof(ResourceNotificationService)} now requires an {nameof(IServiceProvider)} and {nameof(ResourceLoggerService)}.
        Use the constructor that accepts an {nameof(ILogger)}<{nameof(ResourceNotificationService)}>, {nameof(IHostApplicationLifetime)}, {nameof(IServiceProvider)} and {nameof(ResourceLoggerService)}.
        This constructor will be removed in the next major version of Aspire.
        """)]
    public ResourceNotificationService(ILogger<ResourceNotificationService> logger, IHostApplicationLifetime hostApplicationLifetime)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _serviceProvider = new NullServiceProvider();
        _resourceLoggerService = new ResourceLoggerService();
        DefaultWaitBehavior = WaitBehavior.StopOnResourceUnavailable;
    }

    /// <summary>
    /// Creates a new instance of <see cref="ResourceNotificationService"/>.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="hostApplicationLifetime">The host application lifetime.</param>
    /// <param name="resourceLoggerService">The resource logger service.</param>
    /// <param name="serviceProvider">The service provider.</param>
    public ResourceNotificationService(
        ILogger<ResourceNotificationService> logger,
        IHostApplicationLifetime hostApplicationLifetime,
        IServiceProvider serviceProvider,
        ResourceLoggerService resourceLoggerService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _serviceProvider = serviceProvider;
        _resourceLoggerService = resourceLoggerService ?? throw new ArgumentNullException(nameof(resourceLoggerService));
        DefaultWaitBehavior = serviceProvider.GetService<IOptions<ResourceNotificationServiceOptions>>()?.Value.DefaultWaitBehavior ?? WaitBehavior.StopOnResourceUnavailable;

        // The IHostApplicationLifetime parameter is not used anymore, but we keep it for backwards compatibility.
        // Notification updates will be cancelled when the service is disposed.
    }

    private class NullServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    /// <summary>
    /// Records that every resource in the application model has published its initial snapshot.
    /// </summary>
    internal void MarkInitialStatesPublished() => _initialStatesPublished.TrySetResult();

    /// <summary>
    /// Waits until every resource in the application model has published its initial snapshot.
    /// </summary>
    /// <remarks>
    /// Before this completes, <see cref="TryGetCurrentState"/> can miss resources that have not published yet,
    /// so a client that lists resources early would see a partial inventory.
    /// </remarks>
    internal Task WaitForInitialStatesPublishedAsync(CancellationToken cancellationToken) =>
        _initialStatesPublished.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Waits for a resource to reach the specified state. See <see cref="KnownResourceStates"/> for common states.
    /// </summary>
    /// <remarks>
    /// This method returns a task that will complete when the resource reaches the specified target state. If the resource
    /// is already in the target state, the method will return immediately without logging wait or completion messages.<br/>
    /// If the resource doesn't reach one of the target states before <paramref name="cancellationToken"/> is signaled, this method
    /// will throw <see cref="OperationCanceledException"/>.
    /// </remarks>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="targetState">The state to wait for the resource to transition to. See <see cref="KnownResourceStates"/> for common states.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/>.</param>
    /// <returns>A <see cref="Task"/> representing the wait operation.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters",
                                                     Justification = "targetState(s) parameters are mutually exclusive.")]
    public Task WaitForResourceAsync(string resourceName, string? targetState = null, CancellationToken cancellationToken = default)
    {
        string[] targetStates = !string.IsNullOrEmpty(targetState) ? [targetState] : [KnownResourceStates.Running];
        return WaitForResourceAsync(resourceName, targetStates, cancellationToken);
    }

    /// <summary>
    /// Waits for a resource to reach one of the specified states. See <see cref="KnownResourceStates"/> for common states.
    /// </summary>
    /// <remarks>
    /// This method returns a task that will complete when the resource reaches one of the specified target states. If the resource
    /// is already in the target state, the method will return immediately without logging wait or completion messages.<br/>
    /// If the resource doesn't reach one of the target states before <paramref name="cancellationToken"/> is signaled, this method
    /// will throw <see cref="OperationCanceledException"/>.
    /// </remarks>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="targetStates">The set of states to wait for the resource to transition to one of. See <see cref="KnownResourceStates"/> for common states.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the wait operation when signaled.</param>
    /// <returns>A <see cref="Task{String}"/> representing the wait operation and which of the target states the resource reached.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters",
                                                     Justification = "targetState(s) parameters are mutually exclusive.")]
    public async Task<string> WaitForResourceAsync(string resourceName, IEnumerable<string> targetStates, CancellationToken cancellationToken = default)
    {
        var waitTask = WaitForResourceCoreAsync(
            resourceName,
            re => re.Snapshot.State?.Text is { Length: > 0 } stateText && targetStates.Contains(stateText, StringComparers.ResourceState),
            $"Resource '{resourceName}' failed to reach one of the target states: [{string.Join(", ", targetStates)}] before the operation was cancelled.",
            cancellationToken);
        var loggedWait = !waitTask.IsCompletedSuccessfully;
        if (loggedWait && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Waiting for resource '{ResourceName}' to enter one of the target state: {TargetStates}", resourceName, string.Join(", ", targetStates));
        }

        var resourceEvent = await waitTask.ConfigureAwait(false);
        var finalState = resourceEvent.Snapshot.State!.Text!;
        if (loggedWait)
        {
            _logger.LogDebug("Finished waiting for resource '{ResourceName}'. Resource state is '{State}'.", resourceName, finalState);
        }

        return finalState;
    }

    private async Task WaitUntilHealthyAsync(IResource resource, IResource dependency, WaitBehavior waitBehavior, CancellationToken cancellationToken, Func<string, Task>? onDependencyReady = null)
    {
        using var activity = ProfilingTelemetry.StartResourceWaitForDependency(Configuration, resource, dependency, WaitType.WaitUntilHealthy, waitBehavior);

        try
        {
            await WaitUntilStateAsync(resource, dependency, waitBehavior, async (resourceLogger, displayName, resourceId, resourceEvent) =>
            {
                // If our dependency resource has health check annotations we want to wait until they turn healthy
                // otherwise we don't care about their health status.
                if (dependency.TryGetAnnotationsOfType<HealthCheckAnnotation>(out var _))
                {
                    resourceLogger.LogInformation("Waiting for resource '{ResourceName}' to become healthy.", displayName);
                    await WaitForResourceCoreAsync(
                        dependency.Name,
                        re => re.ResourceId == resourceId && re.Snapshot.HealthStatus == HealthStatus.Healthy,
                        $"Resource '{displayName}' failed to become healthy before the operation was cancelled.",
                        waitCondition: "healthy",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                // Now wait for the resource ready event to be executed.
                resourceLogger.LogInformation("Waiting for resource ready to execute for '{ResourceName}'.", displayName);
                resourceEvent = await WaitForResourceCoreAsync(
                    dependency.Name,
                    re => re.ResourceId == resourceId && re.Snapshot.ResourceReadyEvent is not null,
                    $"Resource '{displayName}' failed to execute the resource ready event before the operation was cancelled.",
                    waitCondition: "resource_ready",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                // Observe the result of the resource ready event task
                await resourceEvent.Snapshot.ResourceReadyEvent!.EventTask.WaitAsync(cancellationToken).ConfigureAwait(false);

                resourceLogger.LogInformation("Finished waiting for resource '{ResourceName}'.", displayName);
            }, cancellationToken, onDependencyReady).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
    }

    /// <summary>
    /// Waits for a resource to become healthy.
    /// </summary>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// <para>
    /// This method returns a task that will complete with the resource is healthy. A resource
    /// without <see cref="HealthCheckAnnotation"/> annotations will be considered healthy once
    /// it reaches a <see cref="KnownResourceStates.Running"/> state.
    /// </para>
    /// <para>
    /// If the resource enters an unavailable state such as <see cref="KnownResourceStates.FailedToStart"/> then
    /// this method will continue to wait to enable scenarios where a resource could be restarted and recover. To
    /// control this behavior use <see cref="WaitForResourceHealthyAsync(string, WaitBehavior, CancellationToken)"/>
    /// or configure the default behavior with <see cref="ResourceNotificationServiceOptions.DefaultWaitBehavior"/>.
    /// </para>
    /// </remarks>
    public async Task<ResourceEvent> WaitForResourceHealthyAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        return await WaitForResourceHealthyAsync(
            resourceName,
            DefaultWaitBehavior,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for a resource to become healthy.
    /// </summary>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="waitBehavior">The wait behavior.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// <para>
    /// This method returns a task that will complete with the resource is healthy. A resource
    /// without <see cref="HealthCheckAnnotation"/> annotations will be considered healthy once
    /// it reaches a <see cref="KnownResourceStates.Running"/> state. The
    /// <see cref="WaitBehavior"/> controls how the wait operation behaves when the resource
    /// enters an unavailable state such as <see cref="KnownResourceStates.FailedToStart"/>.
    /// </para>
    /// <para>
    /// When <see cref="WaitBehavior.WaitOnResourceUnavailable"/> is specified the wait operation
    /// will continue to wait until the resource reaches a <see cref="KnownResourceStates.Running"/> state.
    /// </para>
    /// <para>
    /// When <see cref="WaitBehavior.StopOnResourceUnavailable"/> is specified the wait operation
    /// will throw a <see cref="DistributedApplicationException"/> if the resource enters an
    /// unavailable state.
    /// </para>
    /// </remarks>
    public async Task<ResourceEvent> WaitForResourceHealthyAsync(string resourceName, WaitBehavior waitBehavior, CancellationToken cancellationToken = default)
    {
        if (waitBehavior == WaitBehavior.StopOnResourceUnavailable && !TryGetCurrentState(resourceName, out _))
        {
            // TryGetCurrentState returns false both when a resource doesn't exist and when it exists
            // but hasn't published its first event yet. Check the app model to distinguish the two:
            // only throw if the resource is definitively absent from the model. When the model is
            // unavailable (e.g. the obsolete constructor path) we skip the check to preserve
            // backward compatibility.
            var appModel = _serviceProvider.GetService<DistributedApplicationModel>();
            if (appModel is not null && !appModel.Resources.Any(r => string.Equals(r.Name, resourceName, StringComparisons.ResourceName)))
            {
                _logger.LogError("Stopped waiting for resource '{ResourceName}' to become healthy because it does not exist in the application model.", resourceName);
                throw new DistributedApplicationException($"Stopped waiting for resource '{resourceName}' to become healthy because it does not exist in the application model.");
            }
        }

        var healthyTask = WaitForResourceCoreAsync(
            resourceName,
            re => ShouldYieldHealthyWait(waitBehavior, re.Snapshot),
            $"Resource '{resourceName}' failed to become healthy before the operation was cancelled.",
            waitCondition: "healthy",
            cancellationToken: cancellationToken);
        // WatchAsync replays the current snapshot synchronously. Skip wait logs when the
        // resource is already healthy, as repeated dashboard URL requests hit this path.
        var loggedWait = !healthyTask.IsCompletedSuccessfully;
        if (loggedWait)
        {
            _logger.LogDebug("Waiting for resource '{ResourceName}' to enter the '{State}' state.", resourceName, HealthStatus.Healthy);
        }

        var resourceEvent = await healthyTask.ConfigureAwait(false);

        if (resourceEvent.Snapshot.HealthStatus != HealthStatus.Healthy)
        {
            _logger.LogError("Stopped waiting for resource '{ResourceName}' to become healthy because it failed to start.", resourceName);
            throw new DistributedApplicationException($"Stopped waiting for resource '{resourceName}' to become healthy because it failed to start.");
        }

        // Now wait for the resource ready event to be executed (matching behavior of WaitUntilHealthyAsync).
        var readyTask = WaitForResourceCoreAsync(
            resourceName,
            re => re.ResourceId == resourceEvent.ResourceId && re.Snapshot.ResourceReadyEvent is not null,
            $"Resource '{resourceName}' failed to execute the resource ready event before the operation was cancelled.",
            waitCondition: "resource_ready",
            cancellationToken: cancellationToken);
        if (loggedWait || !readyTask.IsCompletedSuccessfully)
        {
            _logger.LogDebug("Waiting for resource ready to execute for '{ResourceName}'.", resourceName);
            loggedWait = true;
        }

        resourceEvent = await readyTask.ConfigureAwait(false);

        // Observe the result of the resource ready event task
        var eventTask = resourceEvent.Snapshot.ResourceReadyEvent!.EventTask;
        if (!eventTask.IsCompletedSuccessfully && !loggedWait)
        {
            _logger.LogDebug("Waiting for resource ready to execute for '{ResourceName}'.", resourceName);
            loggedWait = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await eventTask.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (loggedWait)
        {
            _logger.LogDebug("Finished waiting for resource '{ResourceName}'.", resourceName);
        }

        return resourceEvent;
    }

    internal static bool ShouldYieldHealthyWait(WaitBehavior waitBehavior, CustomResourceSnapshot snapshot) =>
        waitBehavior switch
        {
            WaitBehavior.WaitOnResourceUnavailable => snapshot.HealthStatus == HealthStatus.Healthy,
            WaitBehavior.StopOnResourceUnavailable => snapshot.HealthStatus == HealthStatus.Healthy ||
                                                  snapshot.State?.Text == KnownResourceStates.Finished ||
                                                  snapshot.State?.Text == KnownResourceStates.Exited ||
                                                  snapshot.State?.Text == KnownResourceStates.FailedToStart ||
                                                  snapshot.State?.Text == KnownResourceStates.RuntimeUnhealthy,
            _ => throw new DistributedApplicationException($"Unexpected wait behavior: {waitBehavior}")
        };

    private async Task WaitUntilCompletionAsync(IResource resource, IResource dependency, int exitCode, CancellationToken cancellationToken, Func<string, Task>? onDependencyReady = null)
    {
        using var activity = ProfilingTelemetry.StartResourceWaitForDependency(Configuration, resource, dependency, WaitType.WaitForCompletion, waitBehavior: null);
        activity.SetResourceWaitExpectedExitCode(exitCode);

        var names = dependency.GetResolvedResourceNames();
        var tasks = new Task[names.Length];

        var resourceLogger = _resourceLoggerService.GetLogger(resource);
        resourceLogger.LogInformation("Waiting for resource '{ResourceName}' to complete.", dependency.Name);

        for (var i = 0; i < names.Length; i++)
        {
            var displayName = names.Length > 1 ? names[i] : dependency.Name;
            tasks[i] = Core(displayName, names[i]);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }

        async Task Core(string displayName, string resourceId)
        {
            var resourceEvent = await WaitForResourceCoreAsync(
                dependency.Name,
                re => re.ResourceId == resourceId && IsKnownTerminalState(re.Snapshot),
                $"Resource '{displayName}' failed to reach a terminal state before the operation was cancelled.",
                waitCondition: "terminal",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var snapshot = resourceEvent.Snapshot;

            if (snapshot.State?.Text == KnownResourceStates.FailedToStart)
            {
                resourceLogger.LogError(
                    "Dependency resource '{ResourceName}' failed to start.",
                    displayName
                    );

                throw new DistributedApplicationException($"Resource '{resource.Name}' stopped waiting for dependency resource '{displayName}' because it failed to start.");
            }
            else if ((snapshot.State!.Text == KnownResourceStates.Finished || snapshot.State!.Text == KnownResourceStates.Exited) && snapshot.ExitCode is not null && snapshot.ExitCode != exitCode)
            {
                resourceLogger.LogError(
                    "Resource '{ResourceName}' has entered the '{State}' state with exit code '{ExitCode}' expected '{ExpectedExitCode}'.",
                    displayName,
                    snapshot.State.Text,
                    snapshot.ExitCode,
                    exitCode
                    );

                throw new DistributedApplicationException(
                    $"Resource '{resource.Name}' stopped waiting for dependency resource '{displayName}' because it entered the '{snapshot.State.Text}' state with exit code '{snapshot.ExitCode}', expected '{exitCode}'."
                    );
            }

            resourceLogger.LogInformation("Finished waiting for resource '{ResourceName}'.", displayName);

            if (onDependencyReady is not null)
            {
                await onDependencyReady(resourceId).ConfigureAwait(false);
            }

            static bool IsKnownTerminalState(CustomResourceSnapshot snapshot) =>
                KnownResourceStates.TerminalStates.Contains(snapshot.State?.Text) ||
                snapshot.ExitCode is not null;
        }
    }

    private async Task WaitUntilStateAsync(IResource resource, IResource dependency, WaitBehavior waitBehavior,
        Func<ILogger, string, string, ResourceEvent, Task> postRunningAction, CancellationToken cancellationToken, Func<string, Task>? onDependencyReady = null)
    {
        var resourceLogger = _resourceLoggerService.GetLogger(resource);
        resourceLogger.LogInformation("Waiting for resource '{ResourceName}' to enter the '{State}' state.", dependency.Name, KnownResourceStates.Running);

        var names = dependency.GetResolvedResourceNames();
        var tasks = new Task[names.Length];

        for (var i = 0; i < names.Length; i++)
        {
            var displayName = names.Length > 1 ? names[i] : dependency.Name;
            tasks[i] = Core(displayName, names[i]);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task Core(string displayName, string resourceId)
        {
            var resourceEvent = await WaitForResourceCoreAsync(
                dependency.Name,
                re => re.ResourceId == resourceId && IsContinuableState(waitBehavior, re.Snapshot),
                $"Resource '{displayName}' failed to reach the 'Running' state before the operation was cancelled.",
                waitCondition: "running",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var snapshot = resourceEvent.Snapshot;

            if (waitBehavior == WaitBehavior.StopOnResourceUnavailable)
            {
                if (snapshot.State?.Text == KnownResourceStates.FailedToStart)
                {
                    resourceLogger.LogError(
                        "Dependency resource '{ResourceName}' failed to start.",
                        displayName
                        );

                    throw new DistributedApplicationException($"Resource '{resource.Name}' stopped waiting for dependency resource '{displayName}' because it failed to start.");
                }
                else if (snapshot.State!.Text == KnownResourceStates.Finished ||
                         snapshot.State.Text == KnownResourceStates.Exited ||
                         snapshot.State.Text == KnownResourceStates.RuntimeUnhealthy)
                {
                    resourceLogger.LogError(
                        "Resource '{ResourceName}' has entered the '{State}' state prematurely.",
                        displayName,
                        snapshot.State.Text
                        );

                    throw new DistributedApplicationException(
                        $"Resource '{resource.Name}' stopped waiting for dependency resource '{displayName}' because it entered the '{snapshot.State.Text}' state prematurely."
                        );
                }
            }

            // Execute the post-running action specific to the wait type
            await postRunningAction(resourceLogger, displayName, resourceId, resourceEvent).ConfigureAwait(false);

            if (onDependencyReady is not null)
            {
                await onDependencyReady(resourceId).ConfigureAwait(false);
            }

            static bool IsContinuableState(WaitBehavior waitBehavior, CustomResourceSnapshot snapshot) =>
                waitBehavior switch
                {
                    WaitBehavior.WaitOnResourceUnavailable => snapshot.State?.Text == KnownResourceStates.Running,
                    WaitBehavior.StopOnResourceUnavailable => snapshot.State?.Text == KnownResourceStates.Running ||
                                                            snapshot.State?.Text == KnownResourceStates.Finished ||
                                                            snapshot.State?.Text == KnownResourceStates.Exited ||
                                                            snapshot.State?.Text == KnownResourceStates.FailedToStart ||
                                                            snapshot.State?.Text == KnownResourceStates.RuntimeUnhealthy,
                    _ => throw new DistributedApplicationException($"Unexpected wait behavior: {waitBehavior}")
                };
        }
    }

    private async Task WaitUntilStartedAsync(IResource resource, IResource dependency, WaitBehavior waitBehavior, CancellationToken cancellationToken, Func<string, Task>? onDependencyReady = null)
    {
        using var activity = ProfilingTelemetry.StartResourceWaitForDependency(Configuration, resource, dependency, WaitType.WaitUntilStarted, waitBehavior);

        try
        {
            await WaitUntilStateAsync(resource, dependency, waitBehavior, (resourceLogger, displayName, resourceId, resourceEvent) =>
            {
                // Unlike WaitUntilHealthyAsync, we don't wait for health checks here.
                // We only wait for the resource to reach the Running state.
                resourceLogger.LogInformation("Finished waiting for resource '{ResourceName}' to start.", displayName);
                return Task.CompletedTask;
            }, cancellationToken, onDependencyReady).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
    }

    /// <summary>
    /// Waits for all dependencies of the resource to be ready.
    /// </summary>
    /// <param name="resource">The resource with dependencies to wait for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="DistributedApplicationException"></exception>
    public async Task WaitForDependenciesAsync(IResource resource, CancellationToken cancellationToken)
    {
        await WaitForDependenciesAsync(resource, isStarting: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for all dependencies of the resource to be ready, showing <see cref="KnownResourceStates.Waiting"/> on the
    /// instances that <paramref name="isStarting"/> selects.
    /// </summary>
    /// <param name="resource">The resource with dependencies to wait for.</param>
    /// <param name="isStarting">
    /// Selects the instances whose start waits, or <see langword="null"/> for all of them. An instance whose start was
    /// canceled while its sibling replicas keep waiting must stay as the cancellation left it.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    internal async Task WaitForDependenciesAsync(IResource resource, Func<string, bool>? isStarting, CancellationToken cancellationToken)
    {
        if (!resource.TryGetAnnotationsOfType<WaitAnnotation>(out var waitAnnotations))
        {
            return;
        }

        var waitAnnotationList = waitAnnotations.ToArray();
        if (waitAnnotationList.Length == 0)
        {
            return;
        }

        using var activity = ProfilingTelemetry.StartResourceWaitForDependencies(Configuration, resource, waitAnnotationList.Length);

        try
        {
            // WaitFor on a child resource also adds a wait for its parent, so waiting on several children
            // of the same parent (or calling WaitFor repeatedly) produces equivalent annotations. Waiting on
            // each of them again only duplicates the wait and its log messages, so collapse them first.
            var waitAnnotationsToProcess = waitAnnotationList
                .Where(static waitAnnotation => waitAnnotation.Resource is not IResourceWithoutLifetime)
                .DistinctBy(waitAnnotation => (
                    waitAnnotation.Resource,
                    waitAnnotation.WaitType,
                    waitAnnotation.WaitType == WaitType.WaitForCompletion ? waitAnnotation.ExitCode : 0,
                    waitAnnotation.WaitType == WaitType.WaitForCompletion ? (WaitBehavior?)null : waitAnnotation.WaitBehavior ?? DefaultWaitBehavior))
                .ToArray();

            if (waitAnnotationsToProcess.Length == 0)
            {
                return;
            }

            var pendingDependencyCounts = waitAnnotationsToProcess
                .SelectMany(static waitAnnotation => waitAnnotation.Resource.GetResolvedResourceNames())
                .GroupBy(static dependencyName => dependencyName, StringComparers.ResourceName)
                .ToDictionary(static group => group.Key, static group => group.Count(), StringComparers.ResourceName);

            if (pendingDependencyCounts.Count == 0)
            {
                return;
            }

            await PublishWaitingForDependenciesAsync(resource, pendingDependencyCounts.Keys, isStarting).ConfigureAwait(false);

            using var pendingDependencyLock = new SemaphoreSlim(1, 1);

            async Task OnDependencyReadyAsync(string dependencyName)
            {
                await pendingDependencyLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (!pendingDependencyCounts.TryGetValue(dependencyName, out var pendingCount))
                    {
                        return;
                    }

                    if (pendingCount == 1)
                    {
                        pendingDependencyCounts.Remove(dependencyName);
                    }
                    else
                    {
                        pendingDependencyCounts[dependencyName] = pendingCount - 1;
                    }

                    var waitingFor = pendingDependencyCounts.Keys.ToArray();

                    if (waitingFor.Length > 0)
                    {
                        await PublishWaitingForDependenciesAsync(resource, waitingFor, isStarting).ConfigureAwait(false);
                    }
                    else
                    {
                        await ClearWaitingForDependenciesAsync(resource).ConfigureAwait(false);
                    }
                }
                finally
                {
                    pendingDependencyLock.Release();
                }
            }

            var pendingDependencies = waitAnnotationsToProcess
                .Select(waitAnnotation => waitAnnotation.WaitType switch
                {
                    WaitType.WaitUntilHealthy => WaitUntilHealthyAsync(resource, waitAnnotation.Resource, waitAnnotation.WaitBehavior ?? DefaultWaitBehavior, cancellationToken, OnDependencyReadyAsync),
                    WaitType.WaitForCompletion => WaitUntilCompletionAsync(resource, waitAnnotation.Resource, waitAnnotation.ExitCode, cancellationToken, OnDependencyReadyAsync),
                    WaitType.WaitUntilStarted => WaitUntilStartedAsync(resource, waitAnnotation.Resource, waitAnnotation.WaitBehavior ?? DefaultWaitBehavior, cancellationToken, OnDependencyReadyAsync),
                    _ => throw new DistributedApplicationException($"Unexpected wait type: {waitAnnotation.WaitType}")
                })
                .ToArray();

            var allDependencies = Task.WhenAll(pendingDependencies);
            try
            {
                await allDependencies.ConfigureAwait(false);
            }
            catch (Exception) when (GetDependencyFailures(allDependencies) is { Length: > 1 } failures)
            {
                // Awaiting Task.WhenAll only rethrows the first failure, so report every failed dependency.
                throw new AggregateException($"Resource '{resource.Name}' failed waiting for {failures.Length} dependencies.", failures);
            }

            var clearRemainingDependencies = false;
            await pendingDependencyLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                clearRemainingDependencies = pendingDependencyCounts.Count > 0;
                pendingDependencyCounts.Clear();
            }
            finally
            {
                pendingDependencyLock.Release();
            }

            if (clearRemainingDependencies)
            {
                await ClearWaitingForDependenciesAsync(resource).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            activity.SetError(ex);

            var errorMessage = BuildCancellationErrorMessage(
                $"Resource '{resource.Name}' failed to wait for dependencies before the operation was cancelled.",
                resource.Name);

            throw new OperationCanceledException(errorMessage, ex, ex.CancellationToken);
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
    }

    private static Exception[] GetDependencyFailures(Task allDependencies) =>
        allDependencies.Exception?.InnerExceptions.Where(static ex => ex is not OperationCanceledException).ToArray() ?? [];

    private async Task PublishWaitingForDependenciesAsync(IResource resource, IEnumerable<string> dependencyNames, Func<string, bool>? isStarting)
    {
        var waitingFor = dependencyNames
            .Where(static dependencyName => !string.IsNullOrWhiteSpace(dependencyName))
            .Distinct(StringComparers.ResourceName)
            .ToArray();

        // Explicit-start resources should not auto-transition to Waiting even if they have dependencies
        // (they should be considered Waiting only after an attempt is made to start them).
        // Resources with no instances managed by Aspire do not "start" from Aspire's perspective, 
        // so they are always allowed to transition to Waiting if they are waiting on dependencies.
        var allowNotStarted = !resource.HasAnnotationOfType<ExplicitStartupAnnotation>() || !resource.TryGetInstances(out _);

        foreach (var resourceId in resource.GetResolvedResourceNames())
        {
            // Checked inside the update, under the instance's lock: a Stop that cancels the instance's start marks it
            // canceled before it publishes NotStarted, so this update can't put a stopped instance back into Waiting.
            await PublishUpdateAsync(resource, resourceId, s =>
                (isStarting?.Invoke(resourceId) ?? true) && CanTransitionToWaiting(s.State?.Text, allowNotStarted)
                    ? s with
                    {
                        State = KnownResourceStates.Waiting,
                        Properties = s.Properties.SetResourceProperty(KnownProperties.Resource.WaitingFor, waitingFor)
                    }
                    : s).ConfigureAwait(false);
        }
    }

    private static bool CanTransitionToWaiting(string? state, bool allowNotStarted) =>
        state is null
        || (allowNotStarted && state == KnownResourceStates.NotStarted)
        || state == KnownResourceStates.Starting
        || state == KnownResourceStates.UnresolvedParameters
        || state == KnownResourceStates.Waiting;

    private Task ClearWaitingForDependenciesAsync(IResource resource)
    {
        return PublishUpdateAsync(resource, s => s with
        {
            Properties = s.Properties.RemoveResourceProperty(KnownProperties.Resource.WaitingFor)
        });
    }

    /// <summary>
    /// Waits until a resource satisfies the specified predicate.
    /// </summary>
    /// <remarks>
    /// This method returns a task that will complete when the specified predicate returns <see langword="true" />.<br/>
    /// If the predicate matches a current resource snapshot, the method will return immediately without logging wait or completion messages.<br/>
    /// If the predicate isn't satisfied before <paramref name="cancellationToken"/> is signaled, this method
    /// will throw <see cref="OperationCanceledException"/>.
    /// </remarks>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="predicate">A predicate which is evaluated for each <see cref="ResourceEvent"/> for the selected resource.</param>
    /// <param name="cancellationToken">A cancellation token that cancels the wait operation when signaled.</param>
    /// <returns>A <see cref="Task{ResourceEvent}"/> representing the wait operation and which of the target states the resource reached.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters",
                                                     Justification = "predicate and targetState(s) parameters are mutually exclusive.")]
    public async Task<ResourceEvent> WaitForResourceAsync(string resourceName, Func<ResourceEvent, bool> predicate, CancellationToken cancellationToken = default)
    {
        var waitTask = WaitForResourceCoreAsync(
            resourceName,
            predicate,
            $"Resource '{resourceName}' failed to meet the predicate condition before the operation was cancelled.",
            cancellationToken);
        var loggedWait = !waitTask.IsCompletedSuccessfully;
        if (loggedWait)
        {
            _logger.LogDebug("Waiting for resource '{ResourceName}' to match predicate.", resourceName);
        }

        var resourceEvent = await waitTask.ConfigureAwait(false);
        if (loggedWait)
        {
            _logger.LogDebug("Finished waiting for resource '{ResourceName}'.", resourceName);
        }

        return resourceEvent;
    }

    private async Task<ResourceEvent> WaitForResourceCoreAsync(string resourceName, Func<ResourceEvent, bool> predicate, string cancellationMessage, CancellationToken cancellationToken = default, string waitCondition = "predicate")
    {
        // Waits can run under non-profiling activities; don't attach high-cardinality
        // resource wait tags/events unless profiling was explicitly enabled.
        var activity = ProfilingTelemetry.CurrentActivity(Configuration);
        activity.SetResourceWaitTarget(resourceName, waitCondition);

        try
        {
            using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token, cancellationToken);
            var watchToken = watchCts.Token;
            await foreach (var resourceEvent in WatchAsync(watchToken).ConfigureAwait(false))
            {
                if (!string.Equals(resourceName, resourceEvent.Resource.Name, StringComparisons.ResourceName))
                {
                    continue;
                }

                activity.AddResourceWaitObserved(resourceEvent, waitCondition);

                if (predicate(resourceEvent))
                {
                    activity.AddResourceWaitCompleted(resourceEvent, waitCondition);
                    return resourceEvent;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            activity.AddResourceWaitCancelled(resourceName, waitCondition);

            var errorMessage = BuildCancellationErrorMessage(cancellationMessage, resourceName);
            throw new OperationCanceledException(errorMessage, ex, ex.CancellationToken);
        }

        throw new OperationCanceledException(BuildCancellationErrorMessage(cancellationMessage, resourceName));
    }
    private readonly object _onResourceUpdatedLock = new();

    /// <summary>
    /// Gets the current state of each instance of a resource.
    /// </summary>
    /// <param name="resource">The resource whose instances' states are requested.</param>
    /// <returns>
    /// A <see cref="ResourceEvent"/> with the last published snapshot of each instance, or an empty list before Aspire
    /// publishes any.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The states are read one instance at a time, not as an atomic snapshot of all instances. When Aspire runs
    /// instances of the resource, only its current instances are included; otherwise, the method returns the states
    /// published for the resource itself. Each <see cref="ResourceEvent.ResourceId"/> identifies an instance.
    /// </para>
    /// <para>
    /// This is an experimental feature and may change in future releases.
    /// </para>
    /// </remarks>
    [Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public IReadOnlyList<ResourceEvent> GetCurrentStates(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var instanceNames = resource.TryGetInstances(out var instances)
            ? instances.Select(static instance => instance.Name).ToHashSet(StringComparers.ResourceName)
            : null;
        var states = new List<ResourceEvent>();
        foreach (var (resourceId, state) in _resourceNotificationStates)
        {
            if (ReferenceEquals(state.Resource, resource) &&
                (instanceNames is null || instanceNames.Contains(resourceId)) &&
                state.LastSnapshot is { } snapshot)
            {
                states.Add(new ResourceEvent(resource, resourceId, snapshot));
            }
        }

        return states;
    }

    /// <summary>
    /// Gets the names of the parameters whose values an instance is waiting for, in the order that its
    /// <see cref="KnownProperties.Resource.UnresolvedParameters"/> property lists them.
    /// </summary>
    internal IReadOnlyList<string> GetUnresolvedParameters(string resourceId)
    {
        if (!_resourceNotificationStates.TryGetValue(resourceId, out var notificationState))
        {
            return [];
        }

        lock (notificationState)
        {
            return notificationState.ParameterWaits is { Count: > 0 } waits
                ? [.. waits.Keys.Order(StringComparers.ResourceName)]
                : [];
        }
    }

    /// <summary>
    /// Attempts to retrieve the current state of a resource by resourceId.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A resource id can be either the unique id of the resource or the displayed resource name.
    /// </para>
    /// <para>
    /// Projects, executables and containers typically have a unique id that combines the display name and a unique suffix. For example, a resource named <c>cache</c> could have a resource id of <c>cache-abcdwxyz</c>.
    /// This id is used to uniquely identify the resource in the app host.
    /// </para>
    /// <para>
    /// The resource name can be also be used to retrieve the resource state, but it must be unique. If there are multiple resources with the same name, then this method will not return a match.
    /// For example, if a resource named <c>cache</c> has multiple replicas, then specifing <c>cache</c> won't return a match.
    /// </para>
    /// </remarks>
    /// <param name="resourceId">The resource id. This id can either exactly match the unique id of the resource or the displayed resource name if the resource name doesn't have duplicates (i.e. replicas).</param>
    /// <param name="resourceEvent">When this method returns, contains the <see cref="ResourceEvent"/> for the specified resource id, if found; otherwise, <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if specified resource id was found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetCurrentState(string resourceId, [NotNullWhen(true)] out ResourceEvent? resourceEvent)
    {
        // Find exact match.
        if (_resourceNotificationStates.TryGetValue(resourceId, out var state))
        {
            if (state.LastSnapshot is { } snapshot)
            {
                resourceEvent = new ResourceEvent(state.Resource, resourceId, snapshot);
                return true;
            }
        }

        // Fallback to finding match on resource name. If there are multiple resources with the same name (e.g. replicas) then don't match.
        KeyValuePair<string, ResourceNotificationState>? nameMatch = null;
        foreach (var matchingResource in _resourceNotificationStates.Where(s => string.Equals(s.Value.Resource.Name, resourceId, StringComparisons.ResourceName)))
        {
            if (nameMatch == null)
            {
                nameMatch = matchingResource;
            }
            else
            {
                // Second match found, so we can't return a match based on the name.
                nameMatch = null;
                break;
            }
        }

        if (nameMatch is { } m && m.Value.LastSnapshot != null)
        {
            resourceEvent = new ResourceEvent(m.Value.Resource, m.Key, m.Value.LastSnapshot);
            return true;
        }

        // No match.
        resourceEvent = null;
        return false;
    }

    /// <summary>
    /// Watch for changes to the state for all resources.
    /// </summary>
    public async IAsyncEnumerable<ResourceEvent> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<ResourceEvent>();

        void WriteToChannel(ResourceEvent resourceEvent, string? _) =>
            channel.Writer.TryWrite(resourceEvent);

        lock (_onResourceUpdatedLock)
        {
            OnResourceUpdated += WriteToChannel;
        }

        try
        {
            // Subscribe before replaying snapshots so updates cannot be missed. Keep the
            // replay inside try so early disposal also removes the event subscription.
            var versionsSeen = new Dictionary<string, long>();

            foreach (var state in _resourceNotificationStates)
            {
                var resourceId = state.Key;

                if (state.Value.LastSnapshot is { } snapshot)
                {
                    versionsSeen[resourceId] = snapshot.Version;

                    yield return new ResourceEvent(state.Value.Resource, resourceId, snapshot);
                }
            }

            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // Skip events that are older than the max version we have seen so far. This avoids duplicates.
                if (versionsSeen.TryGetValue(item.ResourceId, out var maxVersionSeen) && item.Snapshot.Version <= maxVersionSeen)
                {
                    // We can remove the version from the seen list since we have seen it already.
                    // We only care about events we have returned to the caller
                    versionsSeen.Remove(item.ResourceId);
                    continue;
                }

                yield return item;
            }
        }
        finally
        {
            lock (_onResourceUpdatedLock)
            {
                OnResourceUpdated -= WriteToChannel;
            }

            channel.Writer.TryComplete();
        }
    }

    internal async IAsyncEnumerable<ExecutionContext?> WatchResourceStartingAsync(
        IResource resource, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<ExecutionContext?>();

        void OnUpdate(ResourceEvent resourceEvent, string? previousState)
        {
            if (resourceEvent.Resource == resource &&
                string.Equals(resourceEvent.Snapshot.State?.Text, KnownResourceStates.Starting, StringComparisons.ResourceState) &&
                !string.Equals(previousState, KnownResourceStates.Starting, StringComparisons.ResourceState))
            {
                // Capture on the publishing thread so a delayed consumer still sees the caller's interaction scope.
                channel.Writer.TryWrite(ExecutionContext.Capture());
            }
        }

        lock (_onResourceUpdatedLock)
        {
            OnResourceUpdated += OnUpdate;
        }

        try
        {
            await foreach (var executionContext in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return executionContext;
            }
        }
        finally
        {
            lock (_onResourceUpdatedLock)
            {
                OnResourceUpdated -= OnUpdate;
            }

            channel.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Updates the snapshot of the <see cref="CustomResourceSnapshot"/> for a resource.
    /// </summary>
    /// <param name="resource">The resource to update</param>
    /// <param name="resourceId"> The id of the resource.</param>
    /// <param name="stateFactory">A factory that creates the new state based on the previous state.</param>
    /// <remarks>
    /// If the resulting snapshot has the same content as the current snapshot, the update is not
    /// published and the snapshot version is not incremented.
    /// </remarks>
    public Task PublishUpdateAsync(IResource resource, string resourceId, Func<CustomResourceSnapshot, CustomResourceSnapshot> stateFactory)
    {
        return PublishUpdateCoreAsync(resource, resourceId, stateFactory, isOrchestratorObservation: false);
    }

    /// <summary>
    /// Publishes an update that reports what the orchestrator observed for the process or container of a resource
    /// instance. For a resource with a <see cref="ResourceApplicationStateAnnotation"/>, Aspire records the observed
    /// state for the instance and ends its own Starting and Building states.
    /// </summary>
    internal Task PublishOrchestratorObservationAsync(IResource resource, string resourceId, Func<CustomResourceSnapshot, CustomResourceSnapshot> stateFactory)
    {
        return PublishUpdateCoreAsync(resource, resourceId, stateFactory, isOrchestratorObservation: true);
    }

    private Task PublishUpdateCoreAsync(IResource resource, string resourceId, Func<CustomResourceSnapshot, CustomResourceSnapshot> stateFactory, bool isOrchestratorObservation)
    {
        var notificationState = GetResourceNotificationState(resourceId, resource);
        var applicationStatePublished = false;

        lock (notificationState)
        {
            var previousState = GetCurrentSnapshot(resource, notificationState);

            resource.TryGetLastAnnotation<ResourceApplicationStateAnnotation>(out var applicationStateSource);
            var applicationStateTracking = applicationStateSource is null
                ? null
                : notificationState.ApplicationStateTracking ?? ApplicationStateTracking.Initial;

            // A resource with an application-state source publishes its URLs as inactive while it isn't Running, and the
            // process ID that the source reports. Give the update the URLs and process ID that would otherwise be
            // published, so it doesn't build on the source's values. For example, a container's snapshot keeps the
            // properties of the previous one, so an orchestrator observation would otherwise record the source's
            // process ID as the container's.
            var factoryInput = applicationStateTracking?.UnmaskedUrls is { } unmaskedUrls
                ? previousState with
                {
                    Urls = unmaskedUrls,
                    Properties = SetProcessId(previousState.Properties, applicationStateTracking.UnmaskedProcessId)
                }
                : previousState;
            var proposedState = stateFactory(factoryInput);
            if (applicationStateTracking is not null)
            {
                applicationStateTracking = applicationStateTracking.Update(factoryInput, proposedState, isOrchestratorObservation);
            }

            var (newState, stateBeforeParameterWait, isParameterWaitStateActive) =
                UpdateParameterWaitState(notificationState, proposedState);

            if (applicationStateSource is not null)
            {
                newState = ApplyApplicationState(resource, resourceId, applicationStateSource, applicationStateTracking!, notificationState, newState);
            }

            if (!string.Equals(newState.State?.Text, KnownResourceStates.Waiting, StringComparisons.ResourceState))
            {
                newState = newState with
                {
                    Properties = newState.Properties.RemoveResourceProperty(KnownProperties.Resource.WaitingFor)
                };
            }

            newState = UpdateCommands(resource, newState);

            CommandsConfigurationExtensions.ReportLateLifecycleCommandOverrides(resource, _logger);

            newState = UpdateIcons(resource, newState);

            if (resource.TryGetLastAnnotation<ResourceTypeDisplayNameAnnotation>(out var resourceTypeDisplayNameAnnotation))
            {
                newState = newState with { ResourceTypeDisplayName = resourceTypeDisplayNameAnnotation.ResourceTypeDisplayName };
            }
            else if (!newState.HasResourceTypeDisplayName() && resource is Resource modelResource &&
                modelResource.ResourceTypeDisplayName != resource.GetResourceType())
            {
                // Keep the snapshot's own resource type as the fallback for custom snapshot producers.
                newState = newState with { ResourceTypeDisplayName = modelResource.ResourceTypeDisplayName };
            }

            newState = UpdateDashboardVisibility(resource, newState);

            if (resource.TryGetAnnotationsOfType<ExcludeFromMcpAnnotation>(out _))
            {
                newState = newState with
                {
                    Properties = newState.Properties.SetResourceProperty(KnownProperties.Resource.ExcludeFromMcp, true)
                };
            }

            // Command-state callbacks can throw. Commit restoration metadata and discard empty wait
            // bookkeeping only after snapshot construction succeeds, so failed publications can retry.
            var unchanged = notificationState.LastSnapshot is { } lastSnapshot && lastSnapshot.ContentEquals(newState);
            notificationState.StateBeforeParameterWait = stateBeforeParameterWait;
            notificationState.IsParameterWaitStateActive = isParameterWaitStateActive;
            if (notificationState.ParameterWaits is { Count: 0 })
            {
                notificationState.ParameterWaits = null;
            }

            // Record the orchestrator's observation even when the published snapshot doesn't change.
            if (applicationStateTracking is not null)
            {
                notificationState.ApplicationStateTracking = applicationStateTracking;
            }

            // Producers can recompute a snapshot that is identical to the one already published. DCP is
            // the common case: its watches are periodically torn down and re-established, and each fresh
            // watch replays every object that exists, so a resource that never changes again keeps
            // arriving here. Publishing those would bump the version and wake every subscriber without
            // anything having changed. Subscribers that start watching later are still seeded from
            // LastSnapshot, so suppressing here cannot cost anyone an update.
            // See https://github.com/microsoft/aspire/issues/18869.
            if (unchanged)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Resource {ResourceName}/{ResourceId} update skipped because the snapshot is unchanged.", resource.Name, resourceId);
                }

                return Task.CompletedTask;
            }

            // Increment the snapshot version, this is a per resource version.
            newState = newState with { Version = notificationState.GetNextVersion() };
            applicationStatePublished = applicationStateSource is not null;

            var previousPublishedState = notificationState.LastSnapshot?.State?.Text;
            notificationState.LastSnapshot = newState;

            RecordResourceLifecycleMilestones(resource, resourceId, notificationState, previousState, newState);

            OnResourceUpdated?.Invoke(new ResourceEvent(resource, resourceId, newState), previousPublishedState);

            if (_logger.IsEnabled(LogLevel.Debug) && newState.State?.Text is { Length: > 0 } newStateText && !string.IsNullOrWhiteSpace(newStateText))
            {
                var previousStateText = previousState?.State?.Text;
                if (!string.IsNullOrWhiteSpace(previousStateText) && !string.Equals(previousStateText, newStateText, StringComparison.OrdinalIgnoreCase))
                {
                    // The state text has changed from the previous state
                    _logger.LogDebug("Resource {ResourceName}/{ResourceId} changed state: {PreviousState} -> {NewState}", resource.Name, resourceId, previousStateText, newStateText);
                }
                else if (string.IsNullOrWhiteSpace(previousStateText))
                {
                    // There was no previous state text so just log the new state
                    _logger.LogDebug("Resource {ResourceName}/{ResourceId} changed state: {NewState}", resource.Name, resourceId, newStateText);
                }
            }

            if (_logger.IsEnabled(LogLevel.Trace))
            {
                // This is all logged on a single line so that logs have a single event on a single line, which
                // makes them more easily analyzed in a text editor
                _logger.LogTrace(
                    "Version: {Version} " +
                    "Resource {ResourceName}/{ResourceId} update published: " +
                    "ResourceType = {ResourceType}, " +
                    "CreationTimeStamp = {CreationTimeStamp:s}, " +
                    "State = {{ Text = {StateText}, Style = {StateStyle} }}, " +
                    "IsHidden = {IsHidden}, " +
                    "HeathStatus = {HealthStatus}, " +
                    "ResourceReady = {ResourceReady}, " +
                    "ExitCode = {ExitCode}, " +
                    "Urls = {{ {Urls} }}, " +
                    "EnvironmentVariables = {{ {EnvironmentVariables} }}, " +
                    "Properties = {{ {Properties} }}, " +
                    "HealthReports = {{ {HealthReports} }}, " +
                    "Commands = {{ {Commands} }}",
                    newState.Version,
                    resource.Name,
                    resourceId,
                    newState.ResourceType,
                    newState.CreationTimeStamp,
                    newState.State?.Text,
                    newState.State?.Style,
                    newState.IsHidden,
                    newState.HealthStatus,
                    newState.ResourceReadyEvent is not null,
                    newState.ExitCode,
                    string.Join(" ", newState.Urls.Select(u => $"{u.Name} = {u.Url}")),
                    string.Join(" ", newState.EnvironmentVariables.Where(e => e.IsFromSpec).Select(e => $"{e.Name} = {e.Value}")),
                    string.Join(" ", newState.Properties.Select(p => $"{p.Name} = {Stringify(p.Value)}")),
                    string.Join(" ", newState.HealthReports.Select(p => $"{p.Name} = {Stringify(p.Status)}")),
                    string.Join(" ", newState.Commands.Select(c => $"{c.Name} ({c.DisplayName}) = {Stringify(c.State)}")));

                static string Stringify(object? o) => o switch
                {
                    IEnumerable<int> ints => string.Join(", ", ints.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                    IEnumerable<string> strings => string.Join(", ", strings.Select(s => s)),
                    null => "(null)",
                    _ => o.ToString()!
                };
            }
        }

        return applicationStatePublished && ApplicationStateUpdatePublished is { } applicationStateUpdatePublished
            ? applicationStateUpdatePublished(resource, resourceId)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Exposes pending initialization parameter reads on the instance selected for manual start.
    /// </summary>
    internal async Task WaitForInitializationOnManualStartAsync(IResource resource, string resourceId, Task initialization, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = GetResourceNotificationState(resourceId, resource);
        lock (state)
        {
            state.ManualStartsWaitingForInitialization++;
        }

        try
        {
            await PublishUpdateAsync(resource, resourceId, static snapshot => snapshot).ConfigureAwait(false);
            await initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (state)
            {
                state.ManualStartsWaitingForInitialization--;
            }

            await PublishUpdateAsync(resource, resourceId, static snapshot => snapshot).ConfigureAwait(false);
        }
    }

    internal async ValueTask<string?> WaitForParameterAsync(IResource resource, ParameterResource parameter, ValueTask<string?> valueTask)
    {
        // Known limitation: the caller identifies a model resource, not a specific replica,
        // so a parameter read is attributed to every replica.

        // Capture instance IDs once so cancellation removes waits from the instances that registered
        // them, even if the resource's replica set changes in the meantime.
        var resourceIds = resource.GetResolvedResourceNames();
        var registeredResourceIds = new List<string>(resourceIds.Length);
        try
        {
            foreach (var resourceId in resourceIds)
            {
                try
                {
                    var state = GetResourceNotificationState(resourceId, resource);
                    lock (state)
                    {
                        var waits = state.ParameterWaits ??= new(StringComparers.ResourceName);
                        waits.TryGetValue(parameter.Name, out var count);
                        waits[parameter.Name] = count + 1;
                        registeredResourceIds.Add(resourceId);
                    }

                    // Track registrations independently of publication: user callbacks can throw,
                    // but reporting failures must not change the parameter read's outcome.
                    await PublishUpdateAsync(resource, resourceId, snapshot => snapshot).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to report resource {ResourceName}/{ResourceId} waiting for parameter {ParameterName}.", resource.Name, resourceId, parameter.Name);
                }
            }

            return await valueTask.ConfigureAwait(false);
        }
        finally
        {
            foreach (var resourceId in registeredResourceIds)
            {
                try
                {
                    var state = GetResourceNotificationState(resourceId, resource);
                    lock (state)
                    {
                        var waits = state.ParameterWaits!;
                        var count = waits[parameter.Name];
                        if (count == 1)
                        {
                            waits.Remove(parameter.Name);
                        }
                        else
                        {
                            waits[parameter.Name] = count - 1;
                        }
                    }

                    await PublishUpdateAsync(resource, resourceId, snapshot => snapshot).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clear parameter {ParameterName} wait for resource {ResourceName}/{ResourceId}.", parameter.Name, resource.Name, resourceId);
                }
            }
        }
    }

    private static (CustomResourceSnapshot Snapshot, ResourceStateSnapshot? StateBeforeParameterWait, bool IsParameterWaitStateActive) UpdateParameterWaitState(
        ResourceNotificationState notificationState, CustomResourceSnapshot snapshot)
    {
        var stateBeforeParameterWait = notificationState.StateBeforeParameterWait;
        var isParameterWaitStateActive = notificationState.IsParameterWaitStateActive;
        if (notificationState.ParameterWaits is null)
        {
            return (snapshot, stateBeforeParameterWait, isParameterWaitStateActive);
        }

        // If the last Start request left initialization, the initialization read may still be
        // pending (for example, if the request was canceled). Don't keep displaying that wait.
        var manualStartPending = notificationState.ManualStartsWaitingForInitialization > 0;
        if (!manualStartPending && stateBeforeParameterWait?.Text == KnownResourceStates.NotStarted &&
            snapshot.State?.Text == KnownResourceStates.UnresolvedParameters)
        {
            snapshot = snapshot with { State = stateBeforeParameterWait };
        }

        // Custom resources also use Waiting during initialization. Dependency annotations remain after
        // dependencies are ready, so use the pending list to identify active dependency waits.
        // Leaving Waiting during an active dependency wait would release WaitFor prematurely.
        // URL callbacks can resolve parameters before a resource has a state.
        if (snapshot.State is null || snapshot.State.Text == KnownResourceStates.Starting ||
            (manualStartPending && snapshot.State.Text == KnownResourceStates.NotStarted) ||
            (snapshot.State?.Text == KnownResourceStates.Waiting && !TryGetWaitingForDependencies(snapshot.Properties, out _)))
        {
            stateBeforeParameterWait = snapshot.State;
            isParameterWaitStateActive = true;
        }
        else if (snapshot.State?.Text != KnownResourceStates.UnresolvedParameters)
        {
            return (snapshot with { Properties = snapshot.Properties.RemoveResourceProperty(KnownProperties.Resource.UnresolvedParameters) }, null, false);
        }

        if (notificationState.ParameterWaits is { Count: > 0 } waits)
        {
            return (snapshot with
            {
                State = new(KnownResourceStates.UnresolvedParameters, KnownResourceStateStyles.Warn),
                Properties = snapshot.Properties.SetResourceProperty(
                    KnownProperties.Resource.UnresolvedParameters, waits.Keys.Order(StringComparers.ResourceName).ToArray())
            }, stateBeforeParameterWait, isParameterWaitStateActive);
        }

        var restoredState = isParameterWaitStateActive
            ? stateBeforeParameterWait
            : snapshot.State;

        return (snapshot with
        {
            State = restoredState,
            Properties = snapshot.Properties.RemoveResourceProperty(KnownProperties.Resource.UnresolvedParameters)
        }, null, false);
    }

    private CustomResourceSnapshot ApplyApplicationState(
        IResource resource,
        string resourceId,
        ResourceApplicationStateAnnotation applicationStateSource,
        ApplicationStateTracking tracking,
        ResourceNotificationState notificationState,
        CustomResourceSnapshot snapshot)
    {
        // Aspire's own states always win: the states that a source can't report, and the Starting, Building, and
        // FailedToStart that Aspire published, while that phase lasts. An orchestrator observation that doesn't end
        // Aspire's FailedToStart can carry another state, so restore Aspire's.
        if (IsStateOnlyAspireReports(snapshot.State?.Text))
        {
            return MaskUrlsUnlessRunning(snapshot);
        }

        if (tracking.AspirePhase is { } aspirePhase)
        {
            return MaskUrlsUnlessRunning(snapshot.State == aspirePhase ? snapshot : snapshot with { State = aspirePhase });
        }

        ResourceApplicationState? applicationState;
        try
        {
            applicationState = applicationStateSource.GetApplicationState(new ResourceApplicationStateContext
            {
                ResourceInstanceId = resourceId,
                OrchestratorState = tracking.OrchestratorState,
                Snapshot = snapshot
            });

            if (applicationState is not null &&
                (string.IsNullOrWhiteSpace(applicationState.State?.Text) || IsStateOnlyAspireReports(applicationState.State.Text)))
            {
                throw new InvalidOperationException(
                    $"An application-state source can't report the '{applicationState.State?.Text}' state.");
            }
        }
        catch (Exception ex)
        {
            if (!notificationState.ApplicationStateFailureReported)
            {
                notificationState.ApplicationStateFailureReported = true;
                _logger.LogWarning(
                    ex,
                    "The application-state source of resource {ResourceName}/{ResourceId} failed. The resource shows the state of its process or container instead.",
                    resource.Name,
                    resourceId);
            }

            applicationState = null;
        }

        // Without an application state, the instance shows what the orchestrator last observed for its process or
        // container.
        if ((applicationState ?? tracking.OrchestratorState) is { } state)
        {
            snapshot = snapshot with
            {
                State = state.State,
                ExitCode = state.ExitCode,
                StartTimeStamp = state.StartTimeStamp,
                StopTimeStamp = state.StopTimeStamp,
                Properties = SetProcessId(snapshot.Properties, state.ProcessId)
            };
        }

        return MaskUrlsUnlessRunning(snapshot);

        static CustomResourceSnapshot MaskUrlsUnlessRunning(CustomResourceSnapshot snapshot)
        {
            if (string.Equals(snapshot.State?.Text, KnownResourceStates.Running, StringComparisons.ResourceState) ||
                snapshot.Urls.All(static url => url.IsInactive))
            {
                return snapshot;
            }

            return snapshot with { Urls = [.. snapshot.Urls.Select(static url => url.IsInactive ? url : url with { IsInactive = true })] };
        }
    }

    // States that only Aspire publishes, whatever an application-state source reports.
    private static bool IsStateOnlyAspireReports(string? state) =>
        string.Equals(state, KnownResourceStates.NotStarted, StringComparisons.ResourceState) ||
        string.Equals(state, KnownResourceStates.Waiting, StringComparisons.ResourceState) ||
        string.Equals(state, KnownResourceStates.UnresolvedParameters, StringComparisons.ResourceState) ||
#pragma warning disable CS0618 // The orchestrator still reports hidden resources with the Hidden state.
        string.Equals(state, KnownResourceStates.Hidden, StringComparisons.ResourceState);
#pragma warning restore CS0618

    private void RecordResourceLifecycleMilestones(
        IResource resource,
        string resourceId,
        ResourceNotificationState notificationState,
        CustomResourceSnapshot? previousSnapshot,
        CustomResourceSnapshot snapshot)
    {
        var configuration = Configuration;
        if (!ProfilingTelemetry.IsEnabled(configuration))
        {
            return;
        }

        // This method runs while the per-resource notification state lock is held. Keep the locked
        // work to timestamp bookkeeping; the potentially async resource-ready work is observed below
        // without blocking the notification publisher.
        var observedAt = DateTimeOffset.UtcNow;
        var startupEvents = notificationState.GetOrCreateStartupEvents();
        if (notificationState.FirstObservedAt is null)
        {
            // The first notification is the earliest point where the orchestrator has an observable
            // state for this resource, so use it as the resource startup span's start timestamp.
            notificationState.FirstObservedAt = observedAt;
            startupEvents.Add(new ResourceStartupEvent(
                ResourceStartupEventKind.Observed,
                observedAt,
                snapshot,
                PreviousState: null,
                PreviousHealthStatus: null));
        }

        var firstObservedAt = notificationState.FirstObservedAt.Value;

        // Snapshots can change for reasons that are not useful in startup profiles, such as version
        // bumps or property updates. Record only user-visible state text transitions.
        var previousState = previousSnapshot?.State?.Text;
        var newState = snapshot.State?.Text;
        if (!string.IsNullOrWhiteSpace(newState) && !string.Equals(previousState, newState, StringComparison.Ordinal))
        {
            startupEvents.Add(new ResourceStartupEvent(
                ResourceStartupEventKind.StateChanged,
                observedAt,
                snapshot,
                PreviousState: previousState,
                PreviousHealthStatus: null));
        }

        // Health transitions are tracked separately from state text because health is often what
        // explains why a resource was delayed even when its textual state did not change.
        var previousHealthStatus = previousSnapshot?.HealthStatus?.ToString();
        var newHealthStatus = snapshot.HealthStatus?.ToString();
        if (newHealthStatus is not null && !string.Equals(previousHealthStatus, newHealthStatus, StringComparison.Ordinal))
        {
            startupEvents.Add(new ResourceStartupEvent(
                ResourceStartupEventKind.HealthChanged,
                observedAt,
                snapshot,
                PreviousState: null,
                PreviousHealthStatus: previousHealthStatus));
        }

        // ResourceReadyEvent carries the task that represents ready-event subscriber work. Snapshot
        // the milestones seen so far and finish the startup activity after that task completes so
        // resource startup includes user callbacks that run as part of becoming ready.
        if (notificationState.ReadyAt is null &&
            snapshot.ResourceReadyEvent is { } resourceReadyEvent)
        {
            notificationState.ReadyAt = observedAt;
            startupEvents.Add(new ResourceStartupEvent(
                ResourceStartupEventKind.Ready,
                observedAt,
                snapshot,
                PreviousState: null,
                PreviousHealthStatus: null));
            var startupEventsSnapshot = startupEvents.ToArray();
            _ = RecordResourceStartupAsync(
                configuration,
                resource,
                resourceId,
                firstObservedAt,
                snapshot,
                startupEventsSnapshot,
                resourceReadyEvent.EventTask);
        }
    }

    private static async Task RecordResourceStartupAsync(
        IConfiguration? configuration,
        IResource resource,
        string resourceId,
        DateTimeOffset firstObservedAt,
        CustomResourceSnapshot readySnapshot,
        ResourceStartupEvent[] startupEvents,
        Task readyEventTask)
    {
        try
        {
            await readyEventTask.ConfigureAwait(false);
            using var activity = ProfilingTelemetry.StartResourceStartup(configuration, resource, resourceId, readySnapshot, firstObservedAt);
            AddResourceStartupEvents(activity, startupEvents);
        }
        catch (Exception ex)
        {
            using var activity = ProfilingTelemetry.StartResourceStartup(configuration, resource, resourceId, readySnapshot, firstObservedAt);
            AddResourceStartupEvents(activity, startupEvents);
            activity.SetError(ex);
        }
    }

    private static void AddResourceStartupEvents(
        ProfilingTelemetry.ActivityScope activity,
        ResourceStartupEvent[] startupEvents)
    {
        foreach (var startupEvent in startupEvents)
        {
            switch (startupEvent.Kind)
            {
                case ResourceStartupEventKind.Observed:
                    activity.AddResourceStartupObserved(startupEvent.Snapshot, startupEvent.Timestamp);
                    break;
                case ResourceStartupEventKind.StateChanged:
                    activity.AddResourceStartupStateChanged(startupEvent.Snapshot, startupEvent.Timestamp, startupEvent.PreviousState);
                    break;
                case ResourceStartupEventKind.HealthChanged:
                    activity.AddResourceStartupHealthChanged(startupEvent.Snapshot, startupEvent.Timestamp, startupEvent.PreviousHealthStatus);
                    break;
                case ResourceStartupEventKind.Ready:
                    activity.AddResourceStartupReady(startupEvent.Snapshot, startupEvent.Timestamp);
                    break;
            }
        }
    }

    /// <summary>
    /// Use command annotations to update resource snapshot.
    /// </summary>
    private CustomResourceSnapshot UpdateCommands(IResource resource, CustomResourceSnapshot previousState)
    {
        ImmutableArray<ResourceCommandSnapshot>.Builder? builder = null;

        foreach (var annotation in resource.Annotations.OfType<ResourceCommandAnnotation>())
        {
            var existingCommand = FindByName(previousState.Commands, annotation.Name);

            if (existingCommand == null)
            {
                if (builder == null)
                {
                    builder = ImmutableArray.CreateBuilder<ResourceCommandSnapshot>(previousState.Commands.Length);
                    builder.AddRange(previousState.Commands);
                }

                // Command doesn't exist in snapshot. Create from annotation.
                builder.Add(CreateCommandFromAnnotation(annotation, previousState, _serviceProvider));
            }
            else
            {
                // Command already exists in snapshot. Update its state based on annotation callback.
                var newState = annotation.UpdateState(new UpdateCommandStateContext { ResourceSnapshot = previousState, Services = _serviceProvider });

                if (existingCommand.State != newState)
                {
                    if (builder == null)
                    {
                        builder = ImmutableArray.CreateBuilder<ResourceCommandSnapshot>(previousState.Commands.Length);
                        builder.AddRange(previousState.Commands);
                    }

                    var newCommand = existingCommand with
                    {
                        State = newState
                    };

                    builder.Replace(existingCommand, newCommand);
                }
            }
        }

        // Commands are unchanged. Return unchanged state.
        if (builder == null)
        {
            return previousState;
        }

        return previousState with { Commands = builder.ToImmutable() };

        static ResourceCommandSnapshot? FindByName(ImmutableArray<ResourceCommandSnapshot> commands, string name)
        {
            for (var i = 0; i < commands.Length; i++)
            {
                if (commands[i].Name == name)
                {
                    return commands[i];
                }
            }

            return null;
        }

        static ResourceCommandSnapshot CreateCommandFromAnnotation(ResourceCommandAnnotation annotation, CustomResourceSnapshot previousState, IServiceProvider serviceProvider)
        {
            var state = annotation.UpdateState(new UpdateCommandStateContext { ResourceSnapshot = previousState, Services = serviceProvider });

#pragma warning disable CS0618 // Parameter is obsolete but still flowed for compatibility.
            return new ResourceCommandSnapshot(annotation.Name, state, annotation.DisplayName, annotation.DisplayDescription, annotation.Parameter, annotation.ConfirmationMessage, annotation.IconName, annotation.IconVariant, annotation.IsHighlighted)
            {
                Arguments = annotation.Arguments,
                Visibility = annotation.Visibility
            };
#pragma warning restore CS0618
        }
    }

    /// <summary>
    /// Use icon annotations to update resource snapshot.
    /// </summary>
    private static CustomResourceSnapshot UpdateIcons(IResource resource, CustomResourceSnapshot previousState)
    {
        if (!resource.TryGetLastAnnotation<ResourceIconAnnotation>(out var iconAnnotation))
        {
            // No icon annotation, keep existing icon information
            return previousState;
        }

        // Only update icon information if not already set
        var newIconName = string.IsNullOrEmpty(previousState.IconName) ? iconAnnotation.IconName : previousState.IconName;
        var newIconVariant = previousState.IconVariant ?? iconAnnotation.IconVariant;

        // Only create new snapshot if there are changes
        if (previousState.IconName == newIconName && previousState.IconVariant == newIconVariant)
        {
            return previousState;
        }

        return previousState with
        {
            IconName = newIconName,
            IconVariant = newIconVariant
        };
    }

    /// <summary>
    /// Use dashboard visibility annotations to update resource snapshot.
    /// </summary>
    private static CustomResourceSnapshot UpdateDashboardVisibility(IResource resource, CustomResourceSnapshot previousState)
    {
        if (!resource.TryGetLastAnnotation<HiddenAnnotation>(out var annotation))
        {
            return previousState;
        }

        var isHidden = annotation.Behavior switch
        {
            HiddenBehavior.Always => true,
            HiddenBehavior.OnCompletion => IsCompletionState(previousState.State?.Text)
                && previousState.ExitCode is not null
                && annotation.SuccessfulExitCodes.Contains(previousState.ExitCode.Value),
            _ => previousState.IsHidden
        };

        return previousState with { IsHidden = isHidden };

        static bool IsCompletionState(string? state) =>
            state == KnownResourceStates.Finished || state == KnownResourceStates.Exited;
    }

    /// <summary>
    /// Updates the snapshot of the <see cref="CustomResourceSnapshot"/> for a resource.
    /// </summary>
    /// <param name="resource">The resource to update</param>
    /// <param name="stateFactory">A factory that creates the new state based on the previous state.</param>
    /// <remarks>
    /// If the resulting snapshot has the same content as the current snapshot, the update is not
    /// published and the snapshot version is not incremented.
    /// </remarks>
    public async Task PublishUpdateAsync(IResource resource, Func<CustomResourceSnapshot, CustomResourceSnapshot> stateFactory)
    {
        var resourceNames = resource.GetResolvedResourceNames();
        foreach (var resourceName in resourceNames)
        {
            await PublishUpdateAsync(resource, resourceName, stateFactory).ConfigureAwait(false);
        }
    }

    private static CustomResourceSnapshot GetCurrentSnapshot(IResource resource, ResourceNotificationState notificationState)
    {
        var previousState = notificationState.LastSnapshot;

        if (previousState is null)
        {
            if (resource.Annotations.OfType<ResourceSnapshotAnnotation>().LastOrDefault() is { } annotation)
            {
                previousState = annotation.InitialSnapshot;
            }

            // If there is no initial snapshot, create an empty one.
            previousState ??= new CustomResourceSnapshot()
            {
                ResourceType = resource.GetResourceType(),
                Properties = [],
                Relationships = ResourceSnapshotBuilder.BuildRelationships(resource)
            };

            previousState = previousState with
            {
                SupportsDetailedTelemetry = IsMicrosoftOpenType(resource.GetType())
            };
        }

        return previousState;
    }

    private ResourceNotificationState GetResourceNotificationState(string resourceId, IResource resource)
    {
        var state = _resourceNotificationStates.GetOrAdd(resourceId, _ => new ResourceNotificationState(resource));
        if (state.Resource != resource)
        {
            throw new InvalidOperationException($"Resource instance doesn't match resource previously registered with specified resource id '{resourceId}'.");
        }

        return state;
    }

    private string BuildCancellationErrorMessage(string cancellationMessage, string resourceName)
    {
        var error = new System.Text.StringBuilder()
            .AppendLine(cancellationMessage);

        void WriteValue(string label, object? value)
        {
            error.Append("- ")
                .Append(label)
                .Append(": ")
                .AppendLine(value?.ToString() ?? "(null)");
        }

        void WriteValueIfNotNull(string label, object? value)
        {
            if (value != null)
            {
                WriteValue(label, value);
            }
        }

        if (TryGetCurrentState(resourceName, out var evt) && evt.Snapshot != null)
        {
            var snapshot = evt.Snapshot;

            WriteValue("Current State", snapshot.State?.Text);
            WriteValue("Creation Time", snapshot.CreationTimeStamp);
            WriteValueIfNotNull("Start Time", snapshot.StartTimeStamp);
            WriteValueIfNotNull("Stop Time", snapshot.StopTimeStamp);
            WriteValueIfNotNull("Exit Code", snapshot.ExitCode);
            WriteValue("Current Health", snapshot.HealthStatus);

            if (snapshot.HealthReports.Length > 0)
            {
                error.AppendLine("- Health Reports:");
                foreach (var report in snapshot.HealthReports)
                {
                    error.Append(CultureInfo.InvariantCulture, $"  - {report.Name}: {report.Status?.ToString() ?? "Unknown"}");
                    if (report.LastRunAt.HasValue)
                    {
                        error.Append(CultureInfo.InvariantCulture, $" @ {report.LastRunAt.Value:yyyy-MM-dd HH:mm:ss}");
                    }
                    error.AppendLine();

                    if (!string.IsNullOrEmpty(report.ExceptionText))
                    {
                        // Indent the exception text
                        var lines = report.ExceptionText.Split('\n');
                        foreach (var line in lines)
                        {
                            error.AppendLine(CultureInfo.InvariantCulture, $"    {line.TrimEnd()}");
                        }
                    }
                }
            }

            if (TryGetWaitingForDependencies(snapshot.Properties, out var waitingFor))
            {
                error.AppendLine("- Waiting For:");
                foreach (var dependencyName in waitingFor)
                {
                    if (TryGetCurrentState(dependencyName, out var dependencyEvent))
                    {
                        error.Append(CultureInfo.InvariantCulture, $"  - {dependencyName}: State = {dependencyEvent.Snapshot.State?.Text ?? "(null)"}");
                        error.Append(CultureInfo.InvariantCulture, $", Health = {dependencyEvent.Snapshot.HealthStatus?.ToString() ?? "(null)"}");
                        if (dependencyEvent.Snapshot.ExitCode is { } exitCode)
                        {
                            error.Append(CultureInfo.InvariantCulture, $", Exit Code = {exitCode}");
                        }
                        error.AppendLine();
                    }
                    else
                    {
                        error.AppendLine(CultureInfo.InvariantCulture, $"  - {dependencyName}: Unable to retrieve current state.");
                    }
                }
            }
        }
        else
        {
            error.AppendLine(CultureInfo.InvariantCulture, $"Unable to retrieve current state for resource '{resourceName}'.");
        }

        return error.ToString().TrimEnd();
    }

    private static bool TryGetWaitingForDependencies(ImmutableArray<ResourcePropertySnapshot> properties, [NotNullWhen(true)] out string[]? dependencies)
    {
        foreach (var property in properties)
        {
            if (string.Equals(property.Name, KnownProperties.Resource.WaitingFor, StringComparisons.ResourcePropertyName))
            {
                if (property.Value is IEnumerable<string> dependencyNames)
                {
                    dependencies = dependencyNames
                        .Where(static dependencyName => !string.IsNullOrWhiteSpace(dependencyName))
                        .Distinct(StringComparers.ResourceName)
                        .ToArray();

                    return dependencies.Length > 0;
                }

                break;
            }
        }

        dependencies = null;
        return false;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _disposing.Cancel();
    }

    /// <summary>
    /// The annotation that allows publishing and subscribing to changes in the state of a resource.
    /// </summary>
    private sealed class ResourceNotificationState(IResource resource)
    {
        private long _lastVersion = 1;
        public long GetNextVersion() => _lastVersion++;
        public CustomResourceSnapshot? LastSnapshot { get; set; }
        public IResource Resource { get; } = resource;
        public Dictionary<string, int>? ParameterWaits { get; set; }
        public int ManualStartsWaitingForInitialization { get; set; }
        public ResourceStateSnapshot? StateBeforeParameterWait { get; set; }
        // Null is a valid pre-start state, not an indication that no state was captured.
        public bool IsParameterWaitStateActive { get; set; }
        // These profiling fields stay unset unless startup profiling is enabled. Keep the event list
        // lazy so normal resource notifications do not allocate milestone storage for every resource.
        public DateTimeOffset? FirstObservedAt { get; set; }
        public DateTimeOffset? ReadyAt { get; set; }
        private List<ResourceStartupEvent>? StartupEvents { get; set; }

        public List<ResourceStartupEvent> GetOrCreateStartupEvents() => StartupEvents ??= [];

        // Set only for resources with an application-state source.
        public ApplicationStateTracking? ApplicationStateTracking { get; set; }
        public bool ApplicationStateFailureReported { get; set; }
    }

    /// <summary>
    /// What Aspire tracks for an instance of a resource with an application-state source, apart from the snapshot that
    /// it publishes.
    /// </summary>
    /// <param name="OrchestratorState">The state that the orchestrator last observed for the process or container.</param>
    /// <param name="AspirePhase">
    /// The Starting, Building, or FailedToStart state that Aspire published, while that phase lasts.
    /// </param>
    /// <param name="UnmaskedUrls">The URLs as they would be published without the application-state source.</param>
    /// <param name="UnmaskedProcessId">The process ID as it would be published without the application-state source.</param>
    private sealed record ApplicationStateTracking(
        ResourceApplicationState? OrchestratorState,
        ResourceStateSnapshot? AspirePhase,
        ImmutableArray<UrlSnapshot>? UnmaskedUrls,
        int? UnmaskedProcessId)
    {
        private static readonly string[] s_launchedStates =
        [
            ContainerState.Starting,
            ContainerState.Running,
            ContainerState.Paused,
            ContainerState.Stopping,
            ContainerState.Exited,
            ExecutableState.Finished,
            ExecutableState.Terminated
        ];

        public static ApplicationStateTracking Initial { get; } = new(null, null, null, null);

        public ApplicationStateTracking Update(CustomResourceSnapshot input, CustomResourceSnapshot proposed, bool isOrchestratorObservation)
        {
            var orchestratorState = OrchestratorState;
            var aspirePhase = AspirePhase;
            if (isOrchestratorObservation)
            {
                orchestratorState = proposed.State is { } state
                    ? new ResourceApplicationState(state)
                    {
                        ExitCode = proposed.ExitCode,
                        StartTimeStamp = proposed.StartTimeStamp,
                        StopTimeStamp = proposed.StopTimeStamp,
                        ProcessId = GetProcessId(proposed.Properties)
                    }
                    : null;

                // Aspire's Starting and Building last until the orchestrator next reports the process or container. Its
                // FailedToStart lasts until the orchestrator reports a process or container that it launched: a start can
                // fail after the orchestrator created the object, for example when a connection-string handler that runs
                // after the creation throws, and the process or container then runs anyway.
                if (aspirePhase is not null &&
                    (!string.Equals(aspirePhase.Text, KnownResourceStates.FailedToStart, StringComparisons.ResourceState) ||
                        IsLaunchedState(proposed.State?.Text)))
                {
                    aspirePhase = null;
                }
            }
            else if (!ReferenceEquals(proposed.State, input.State))
            {
                // An update that sets the state begins or ends one of Aspire's phases. Updates that don't set it keep
                // the input's state instance.
                aspirePhase = IsAspirePhase(proposed.State?.Text) ? proposed.State : null;
            }

            return new(orchestratorState, aspirePhase, proposed.Urls, GetProcessId(proposed.Properties));

            static bool IsAspirePhase(string? state) =>
                string.Equals(state, KnownResourceStates.Starting, StringComparisons.ResourceState) ||
                string.Equals(state, KnownResourceStates.Building, StringComparisons.ResourceState) ||
                string.Equals(state, KnownResourceStates.FailedToStart, StringComparisons.ResourceState);

            // The orchestrator's states for a process or container that it launched or is launching. Not Pending or
            // NotStarted (not started), Building (a container's image is built before the container is created),
            // FailedToStart, RuntimeUnhealthy (the start waits for the container runtime), or Unknown.
            static bool IsLaunchedState(string? state) =>
                state is not null && s_launchedStates.Contains(state, StringComparers.ResourceState);

        }
    }

    private static int? GetProcessId(ImmutableArray<ResourcePropertySnapshot> properties)
    {
        foreach (var property in properties)
        {
            if (string.Equals(property.Name, KnownProperties.Executable.Pid, StringComparisons.ResourcePropertyName))
            {
                return property.Value as int?;
            }
        }

        return null;
    }

    private static ImmutableArray<ResourcePropertySnapshot> SetProcessId(ImmutableArray<ResourcePropertySnapshot> properties, int? processId)
    {
        // Keep the property's display metadata; only the value belongs to the reported state.
        for (var i = 0; i < properties.Length; i++)
        {
            if (string.Equals(properties[i].Name, KnownProperties.Executable.Pid, StringComparisons.ResourcePropertyName))
            {
                return Equals(properties[i].Value, processId) ? properties : properties.SetItem(i, properties[i] with { Value = processId });
            }
        }

        return processId is null ? properties : properties.Add(new ResourcePropertySnapshot(KnownProperties.Executable.Pid, processId));
    }

    private sealed record ResourceStartupEvent(
        ResourceStartupEventKind Kind,
        DateTimeOffset Timestamp,
        CustomResourceSnapshot Snapshot,
        string? PreviousState,
        string? PreviousHealthStatus);

    private enum ResourceStartupEventKind
    {
        Observed,
        StateChanged,
        HealthChanged,
        Ready
    }

    internal static bool IsMicrosoftOpenType(Type type)
    {
        var microsoftOpenPublicKey = new byte[]
        {
            0, 36, 0, 0, 4, 128, 0, 0, 148, 0, 0, 0, 6, 2, 0, 0, 0, 36, 0, 0, 82, 83, 65, 49, 0, 4, 0, 0, 1, 0, 1,
            0, 75, 134, 196, 203, 120, 84, 155, 52, 186, 182, 26, 59, 24, 0, 226, 59, 254, 181, 179, 236, 57, 0,
            116, 4, 21, 54, 167, 227, 203, 217, 127, 95, 4, 207, 15, 133, 113, 85, 168, 146, 142, 170, 41, 235, 253,
            17, 207, 187, 173, 59, 167, 14, 254, 167, 189, 163, 34, 108, 106, 141, 55, 10, 76, 211, 3, 247, 20, 72,
            107, 110, 188, 34, 89, 133, 166, 56, 71, 30, 110, 245, 113, 204, 146, 164, 97, 60, 0, 184, 250, 101,
            214, 28, 206, 224, 203, 229, 243, 99, 48, 201, 160, 31, 65, 131, 85, 159, 27, 239, 36, 204, 41, 23, 198,
            217, 19, 227, 165, 65, 51, 58, 29, 5, 217, 190, 210, 43, 56, 203
        };

        var publicKey = type.Assembly.GetName().GetPublicKey();
        return publicKey is not null && microsoftOpenPublicKey.SequenceEqual(publicKey);
    }
}

/// <summary>
/// Represents a change in the state of a resource.
/// </summary>
/// <param name="resource">The resource associated with the event.</param>
/// <param name="resourceId">The unique id of the resource.</param>
/// <param name="snapshot">The snapshot of the resource state.</param>
public class ResourceEvent(IResource resource, string resourceId, CustomResourceSnapshot snapshot)
{
    /// <summary>
    /// The resource associated with the event.
    /// </summary>
    public IResource Resource { get; } = resource;

    /// <summary>
    /// The unique id of the resource.
    /// </summary>
    public string ResourceId { get; } = resourceId;

    /// <summary>
    /// The snapshot of the resource state.
    /// </summary>
    public CustomResourceSnapshot Snapshot { get; } = snapshot;
}

/// <summary>
/// Options for the <see cref="ResourceNotificationService"/>.
/// </summary>
public sealed class ResourceNotificationServiceOptions
{
    /// <summary>
    /// The default behavior to use when waiting for dependencies.
    /// </summary>
    public WaitBehavior DefaultWaitBehavior { get; set; }
}
