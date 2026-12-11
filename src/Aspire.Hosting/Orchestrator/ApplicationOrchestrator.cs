// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRERESOURCELIFECYCLE001 // Dependency-wait filters, application-state sources, and start cancellation are experimental.

using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dashboard;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Devcontainers.Codespaces;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Orchestrator;

internal sealed class ApplicationOrchestrator
{
    private readonly IDcpExecutor _dcpExecutor;
    private readonly DistributedApplicationModel _model;
    private readonly ILookup<IResource, IResource> _parentChildLookup;
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be supported until fully removed.
    private readonly IDistributedApplicationLifecycleHook[] _lifecycleHooks;
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be supported until fully removed.
    private readonly ResourceNotificationService _notificationService;
    private readonly ResourceLoggerService _loggerService;
    private readonly ILogger _logger;
    private readonly IDistributedApplicationEventing _eventing;
    private readonly IServiceProvider _serviceProvider;
    private readonly Uri? _dashboardUri;
    private readonly DistributedApplicationExecutionContext _executionContext;
    private readonly ParameterProcessor _parameterProcessor;
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly object _resourceCleanupLock = new();
    private Task<bool>? _resourceCleanupTask;
    private CancellationTokenSource? _resourceCleanupCancellation;
    private int _resourceCleanupWaiterCount;
    private IConfiguration? Configuration => _serviceProvider.GetService<IConfiguration>();

    public ApplicationOrchestrator(DistributedApplicationModel model,
                                   IDcpExecutor dcpExecutor,
                                   DcpExecutorEvents dcpExecutorEvents,
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be supported until fully removed.
                                   IEnumerable<IDistributedApplicationLifecycleHook> lifecycleHooks,
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be supported until fully removed.
                                   ResourceNotificationService notificationService,
                                   ResourceLoggerService loggerService,
                                   IDistributedApplicationEventing eventing,
                                   IServiceProvider serviceProvider,
                                   DistributedApplicationExecutionContext executionContext,
                                   ParameterProcessor parameterProcessor,
                                   IOptions<DashboardOptions> dashboardOptions,
                                   ILogger<ApplicationOrchestrator> logger)
    {
        _dcpExecutor = dcpExecutor;
        _model = model;
        _parentChildLookup = RelationshipEvaluator.GetParentChildLookup(model);
        _lifecycleHooks = lifecycleHooks.ToArray();
        _notificationService = notificationService;
        _loggerService = loggerService;
        _logger = logger;
        _eventing = eventing;
        _serviceProvider = serviceProvider;
        _executionContext = executionContext;
        _parameterProcessor = parameterProcessor;
        var dashboardUrl = dashboardOptions.Value.DashboardUrl?.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        Uri.TryCreate(dashboardUrl, UriKind.Absolute, out _dashboardUri);

        dcpExecutorEvents.Subscribe<OnResourcesPreparedContext>(OnResourcesPrepared);
        dcpExecutorEvents.Subscribe<OnResourceChangedContext>(OnResourceChanged);
        dcpExecutorEvents.Subscribe<OnEndpointsAllocatedContext>(OnEndpointsAllocated);
        dcpExecutorEvents.Subscribe<OnResourceStartingContext>(OnResourceStarting);
        dcpExecutorEvents.Subscribe<OnConnectionStringAvailableContext>(OnConnectionStringAvailable);
        dcpExecutorEvents.Subscribe<OnResourceFailedToStartContext>(OnResourceFailedToStart);
        _notificationService.ApplicationStateUpdatePublished = OnApplicationStateUpdatePublished;

        _eventing.Subscribe<ConnectionStringAvailableEvent>(PublishConnectionStringValue);
        // Implement WaitFor functionality using BeforeResourceStartedEvent.
        _eventing.Subscribe<BeforeResourceStartedEvent>(WaitForInBeforeResourceStartedEvent);
    }

    private async Task PublishConnectionStringValue(ConnectionStringAvailableEvent @event, CancellationToken token)
    {
        if (@event.Resource is IResourceWithConnectionString resourceWithConnectionString)
        {
            var valueContext = ValueProviderContext.ForHost(_executionContext, resourceWithConnectionString);
            var connectionString = await resourceWithConnectionString.GetConnectionStringAsync(valueContext, token).ConfigureAwait(false);
            var connectionProperties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in resourceWithConnectionString.GetConnectionProperties())
            {
                try
                {
                    connectionProperties[property.Key] = await property.Value.GetValueAsync(valueContext, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to resolve connection property {ConnectionPropertyName} for resource {ResourceName}.", property.Key, resourceWithConnectionString.Name);
                }
            }

            await _notificationService.PublishUpdateAsync(resourceWithConnectionString, state => state with
            {
                Properties = state.Properties.SetResourcePropertyRange(
                [
                    new(CustomResourceKnownProperties.ConnectionString, connectionString) { IsSensitive = true },
                    new(CustomResourceKnownProperties.ConnectionProperties, connectionProperties) { IsSensitive = true }
                ])
            })
            .ConfigureAwait(false);
        }
    }

    private async Task WaitForInBeforeResourceStartedEvent(BeforeResourceStartedEvent @event, CancellationToken cancellationToken)
    {
        using var activity = ProfilingTelemetry.StartResourceBeforeStartWait(Configuration, @event.Resource);

        // A resource without wait annotations can never be put into "Waiting", so there is nothing to do.
        // WaitForDependenciesAsync makes the same check, but it has to be repeated here because the watcher
        // below has to be subscribed before that call is made (see below).
        if (!@event.Resource.HasAnnotationOfType<WaitAnnotation>())
        {
            return;
        }

        // An integration that relaunches an instance whose dependencies were satisfied earlier in the run can skip the
        // wait. Otherwise a dependency that ran to completion, such as a database migration, could hold the relaunch
        // forever, because it doesn't run again. Replicas that start together always wait.
        if (@event.ResourceInstanceId is { } instanceId &&
            @event.Resource.TryGetLastAnnotation<ResourceDependencyWaitFilterAnnotation>(out var waitFilter) &&
            !waitFilter.ShouldWait(instanceId))
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Wait for either dependencies to be ready or for someone to move the resource out of a waiting state.
        // This happens when resource start command is run, which forces the status to "Starting".
        //
        // A resource instance has to be observed in "Waiting" first, and then leave it, for a non-"Waiting" state
        // to count as the release signal. WaitForResourceAsync only filters on the model resource name, so this
        // predicate is fed events for every instance, and both halves of the condition matter:
        //   - Without "was seen waiting", the very first replayed event of a resource that never entered
        //     "Waiting" satisfies the predicate, and the resource starts with unmet dependencies.
        //   - Without the per-id scoping, a sibling instance reporting a non-"Waiting" state releases a wait that
        //     nobody asked to be released. The rebuild command relies on this: it moves non-waiting replicas to
        //     "Building" while intentionally leaving waiting replicas alone, precisely so that waiting replicas
        //     don't get unblocked and launch the old binary mid-build (see CommandsConfigurationExtensions).
        //
        // When the event identifies the instance being started, events from all other instances are ignored
        // outright. Otherwise a force-start of one replica would release the wait of a sibling replica that the
        // user never asked to start. ResourceInstanceId is null when the event covers the resource as a whole:
        // either the resource has no instances, or a replicated resource is being started as a group and all of
        // its replicas legitimately share this single wait.
        //
        // Important: call WaitForResourceAsync before WaitForDependenciesAsync, because the latter can complete synchronously
        // if there are no dependencies to wait for, and the transition from Waiting to Starting will be lost.
        var startingInstanceId = @event.ResourceInstanceId;
        var isInstanceStartCanceled = @event.IsInstanceStartCanceled ?? (static _ => false);
        var waitingResourceIds = new HashSet<string>(StringComparers.ResourceName);
        var waitForNonWaitingStateTask = _notificationService.WaitForResourceAsync(
            @event.Resource.Name,
            e =>
            {
                if (startingInstanceId is not null && !StringComparers.ResourceName.Equals(e.ResourceId, startingInstanceId))
                {
                    return false;
                }

                // A Stop that cancels an instance's start before it reaches DCP moves the instance from Waiting to
                // NotStarted. That isn't a request to start: for replicas that start together, it would start the
                // replica's siblings without their dependencies. The check asks this start, not the instance's latest
                // one, because this event can be handled after a newer start of the instance began.
                if (isInstanceStartCanceled(e.ResourceId))
                {
                    _ = waitingResourceIds.Remove(e.ResourceId);
                    return false;
                }

                if (e.Snapshot.State?.Text == KnownResourceStates.Waiting)
                {
                    _ = waitingResourceIds.Add(e.ResourceId);
                    return false;
                }

                return waitingResourceIds.Contains(e.ResourceId);
            },
            cts.Token);

        try
        {
            var waitForDependenciesTask = _notificationService.WaitForDependenciesAsync(
                @event.Resource, isStarting: id => !isInstanceStartCanceled(id), cts.Token);
            if (waitForDependenciesTask.IsCompletedSuccessfully)
            {
                // Nothing to wait for after all, e.g. every dependency is a resource without a lifetime.
                // The finally block below cancels the watcher started above.
                return;
            }

            var completedTask = await Task.WhenAny(waitForDependenciesTask, waitForNonWaitingStateTask).ConfigureAwait(false);
            if (completedTask.IsFaulted)
            {
                // Make error visible from completed task.
                await completedTask.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            activity.SetError(ex);
            throw;
        }
        finally
        {
            // Ensure both wait tasks are cancelled.
            cts.Cancel();
        }
    }

    private Task OnEndpointsAllocated(OnEndpointsAllocatedContext context) =>
        PublishEndpointsAllocatedAsync(context.Events, _eventing, EventDispatchBehavior.BlockingSequential, context.CancellationToken);

    internal async Task PublishEndpointsAllocatedAsync(
        IReadOnlyList<ResourceEndpointsAllocatedEvent> events,
        IDistributedApplicationEventing eventing,
        EventDispatchBehavior dispatchBehavior,
        CancellationToken cancellationToken)
    {
        // Initial DCP allocations form a batch: finalize every resource before observers can
        // resolve another resource's browser origins from an allocation notification.
        foreach (var endpointEvent in events)
        {
            await PublishResourceEndpointUrls(endpointEvent.Resource, cancellationToken).ConfigureAwait(false);
        }

        foreach (var endpointEvent in events)
        {
            await eventing.PublishAsync(endpointEvent, dispatchBehavior, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PublishResourceEndpointUrls(IResource resource, CancellationToken cancellationToken)
    {
        // Process URLs for the resource.
        await ProcessResourceUrlCallbacks(resource, cancellationToken).ConfigureAwait(false);

        // Publish update with URLs.
        var urls = GetResourceUrls(resource);
        await _notificationService.PublishUpdateAsync(resource, s => s with { Urls = [.. urls] }).ConfigureAwait(false);
    }

    private static IEnumerable<UrlSnapshot> GetResourceUrls(IResource resource)
    {
        IEnumerable<UrlSnapshot> urls = [];
        if (resource.TryGetUrls(out var resourceUrls))
        {
            urls = resourceUrls.Select(url => new UrlSnapshot(Name: url.Endpoint?.EndpointName, Url: url.Url, IsInternal: url.DisplayLocation == UrlDisplayLocation.DetailsOnly)
            {
                // Endpoint URLs are inactive (hidden in the dashboard) when published here. It is assumed they will get activated later when the endpoint is considered active
                // by whatever allocated the endpoint in the first place, e.g. for resources controlled by DCP, when DCP detects the endpoint is listening.
                IsInactive = url.Endpoint is not null,
                DisplayProperties = new(url.DisplayText ?? "", url.DisplayOrder ?? 0)
            });
        }
        return urls;
    }

    private async Task OnResourceStarting(OnResourceStartingContext context)
    {
        switch (context.ResourceType)
        {
            case KnownResourceTypes.Project:
            case KnownResourceTypes.Executable:
            // A Tool (e.g. DotnetToolResource) is realized as a DCP Executable and only differs from a plain
            // executable in how the dashboard renders it, so it needs the same Starting-state transition and initial health reports.
            case KnownResourceTypes.Tool:
                await PublishUpdateAsync(_notificationService, context.Resource, context.DcpResourceName, s => s with
                {
                    State = KnownResourceStates.Starting,
                    HealthReports = GetInitialHealthReports(context.Resource)
                })
                .ConfigureAwait(false);

                break;
            case KnownResourceTypes.Container:
                {
                    var (displayName, isHighlighted, sortOrder) = ResourcePropertySnapshotMetadata.Get(KnownResourceTypes.Container, KnownProperties.Container.Image);
                    var imageName = context.Resource.TryGetContainerImageName(out var resolvedImageName) ? resolvedImageName : "";

                    await PublishUpdateAsync(_notificationService, context.Resource, context.DcpResourceName, s => s with
                    {
                        State = KnownResourceStates.Starting,
                        Properties = s.Properties.SetResourceProperty(
                            KnownProperties.Container.Image,
                            imageName,
                            displayName: displayName,
                            isHighlighted: isHighlighted,
                            sortOrder: sortOrder),
                        HealthReports = GetInitialHealthReports(context.Resource)
                    })
                    .ConfigureAwait(false);

                    Debug.Assert(context.DcpResourceName is not null, "Container that is starting should always include the DCP name.");
                    await SetChildResourceAsync(context.Resource, state: KnownResourceStates.Starting, startTimeStamp: null, stopTimeStamp: null, exitCode: null,
                        isCurrent: context.DcpResourceName is { } containerId ? () => !IsStartCanceled(containerId) : null).ConfigureAwait(false);
                    break;
                }
            default:
                break;
        }

        var beforeResourceStartedEvent = new BeforeResourceStartedEvent(context.Resource, _serviceProvider)
        {
            ResourceInstanceId = context.DcpResourceName,
            IsInstanceStartCanceled = context.IsInstanceStartCanceled
        };
        await _eventing.PublishAsync(beforeResourceStartedEvent, context.CancellationToken).ConfigureAwait(false);

        bool IsStartCanceled(string resourceId) => context.IsInstanceStartCanceled?.Invoke(resourceId) == true;

        // An instance whose start a Stop canceled stays NotStarted. For replicas that start together, that's a replica
        // stopped while its siblings start. The check runs inside each update, under the instance's lock: a Stop marks the
        // start canceled before it publishes NotStarted, so an instance that it stopped meanwhile isn't shown as starting.
        async Task PublishUpdateAsync(ResourceNotificationService notificationService, IResource resource, string? resourceId, Func<CustomResourceSnapshot, CustomResourceSnapshot> stateFactory)
        {
            foreach (var instanceId in resourceId is not null ? [resourceId] : resource.GetResolvedResourceNames())
            {
                await notificationService.PublishUpdateAsync(resource, instanceId,
                    s => IsStartCanceled(instanceId) ? s : stateFactory(s)).ConfigureAwait(false);
            }
        }
    }

    private async Task OnResourcesPrepared(OnResourcesPreparedContext context)
    {
        await PublishResourcesInitialStateAsync(context.CancellationToken).ConfigureAwait(false);
    }

    private async Task OnConnectionStringAvailable(OnConnectionStringAvailableContext context)
    {
        await PublishConnectionStringAvailableEvent(context.Resource, context.CancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessResourceUrlCallbacks(IResource resource, CancellationToken cancellationToken)
    {
        var urls = new List<ResourceUrlAnnotation>();
        var resourceEndpoints = resource.Annotations.OfType<EndpointAnnotation>().ToArray();
        EndpointAnnotation? primaryLaunchProfileEndpoint = null;

        try
        {
            // Project endpoints to URLs
            if (resource.TryGetEndpoints(out var endpoints) && resource is IResourceWithEndpoints resourceWithEndpoints)
            {
                foreach (var endpoint in endpoints)
                {
                    // Create a URL for each endpoint
                    Debug.Assert(endpoint.AllocatedEndpoint is not null, "Endpoint should be allocated at this point as we're processing resource endpoint allocation.");
                    if (endpoint.AllocatedEndpoint is not { } allocatedEndpoint)
                    {
                        continue;
                    }

                    if (endpoint.FromLaunchProfile && primaryLaunchProfileEndpoint is null)
                    {
                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace("Setting primary launch profile endpoint to '{EndpointName}' for resource '{ResourceName}'.", endpoint.Name, resource.Name);
                        }
                        primaryLaunchProfileEndpoint = endpoint;
                    }

                    // The allocated endpoint is used for service discovery and is the primary URL displayed to
                    // the user. In general, if valid for a particular service binding, the allocated endpoint
                    // will be "localhost" as that's a valid address for the .NET developer certificate. However,
                    // if a service is bound to a specific IP address, the allocated endpoint will be that same IP
                    // address.
                    var endpointReference = new EndpointReference(resourceWithEndpoints, endpoint, endpoint.DefaultNetworkID);
                    var url = new ResourceUrlAnnotation { Url = allocatedEndpoint.UriString, Endpoint = endpointReference };

                    // In the case that a service is bound to multiple addresses or a *.localhost address, we generate
                    // additional URLs to indicate to the user other ways their service can be reached. If the service
                    // is bound to all interfaces (0.0.0.0, ::, etc.) we use the machine name as the additional
                    // address. If bound to a *.localhost address, we add the originally declared *.localhost address
                    // as an additional URL.
                    var additionalUrl = allocatedEndpoint.BindingMode switch
                    {
                        // The allocated address doesn't match the original target host, so include the target host as
                        // an additional URL.
                        EndpointBindingMode.SingleAddress when !allocatedEndpoint.Address.Equals(endpoint.TargetHost, StringComparison.OrdinalIgnoreCase) => new ResourceUrlAnnotation
                        {
                            Url = $"{allocatedEndpoint.UriScheme}://{endpoint.TargetHost}:{allocatedEndpoint.Port}",
                            Endpoint = endpointReference,
                        },
                        // For other single address bindings ("localhost", specific IP), don't include an additional URL.
                        EndpointBindingMode.SingleAddress => null,
                        // All other cases are binding to some set of all interfaces (IPv4, IPv6, or both), so add the machine
                        // name as an additional URL.
                        _ => new ResourceUrlAnnotation
                        {
                            Url = $"{allocatedEndpoint.UriScheme}://{Environment.MachineName}:{allocatedEndpoint.Port}",
                            Endpoint = endpointReference,
                        },
                    };

                    if (additionalUrl is not null && EndpointHostHelpers.IsLocalhostTld(additionalUrl.Endpoint?.EndpointAnnotation.TargetHost))
                    {
                        // If the additional URL is a *.localhost address we want to highlight that URL in the dashboard
                        additionalUrl.DisplayLocation = UrlDisplayLocation.SummaryAndDetails;
                        url.DisplayLocation = UrlDisplayLocation.DetailsOnly;

                        // Swap so that the *.localhost URL is the primary URL shown in the dashboard and targeted by `WithUrlForEndpoint` calls.
                        (additionalUrl, url) = (url, additionalUrl);
                    }
                    else if ((string.Equals(endpoint.UriScheme, "http", StringComparison.OrdinalIgnoreCase) || string.Equals(endpoint.UriScheme, "https", StringComparison.OrdinalIgnoreCase))
                                && additionalUrl is null && EndpointHostHelpers.IsDevLocalhostTld(_dashboardUri))
                    {
                        // For HTTP endpoints, if the endpoint target host has not already resulted in an additional URL and the dashboard URL is using a *.dev.localhost address,
                        // we want to assign a *.dev.localhost address to every HTTP resource endpoint based on the dashboard URL.
                        // This allows users to access their services from the dashboard using a consistent pattern.
                        var subdomainSuffix = _dashboardUri.Host[.._dashboardUri.Host.IndexOf(".dev.localhost", StringComparison.OrdinalIgnoreCase)];

                        // Strip any "apphost" suffix that might be present on the dashboard name.
                        subdomainSuffix = TrimSuffix(subdomainSuffix, "apphost");

                        // Make the existing localhost URL the additional URL so it's not the primary endpoint URL shown in the dashboard or targeted by `WithUrlForEndpoint` calls.
                        additionalUrl = url;
                        additionalUrl.DisplayLocation = UrlDisplayLocation.DetailsOnly;

                        // Create the new primary URL using the *.dev.localhost pattern.
                        url = new ResourceUrlAnnotation
                        {
                            // <scheme>://<resource-name>-<subdomain-suffix>.dev.localhost:<port>
                            Url = $"{allocatedEndpoint.UriScheme}://{resource.Name.ToLowerInvariant()}-{subdomainSuffix}.dev.localhost:{allocatedEndpoint.Port}",
                            Endpoint = endpointReference,
                            DisplayLocation = UrlDisplayLocation.SummaryAndDetails
                        };

                        static string TrimSuffix(string value, string suffix)
                        {
                            char[] separators = ['-', '_', '.'];
                            Span<char> suffixSpan = stackalloc char[suffix.Length + 1];
                            foreach (var separator in separators)
                            {
                                suffixSpan[0] = separator;
                                suffix.CopyTo(suffixSpan[1..]);
                                if (value.EndsWith(suffixSpan, StringComparison.OrdinalIgnoreCase))
                                {
                                    return value[..^suffixSpan.Length];
                                }
                            }

                            return value;
                        }
                    }

                    urls.Add(url);
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Added URL '{Url}' for endpoint '{EndpointName}' on resource '{ResourceName}'.", url.Url, endpoint.Name, resource.Name);
                    }
                    if (additionalUrl is not null)
                    {
                        urls.Add(additionalUrl);
                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace("Added additional URL '{Url}' for endpoint '{EndpointName}' on resource '{ResourceName}'.", additionalUrl.Url, endpoint.Name, resource.Name);
                        }
                    }
                }
            }

            // Add static URLs
            if (resource.TryGetUrls(out var staticUrls))
            {
                foreach (var staticUrl in staticUrls)
                {
                    urls.Add(staticUrl);
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Added static URL '{Url}' for resource '{ResourceName}'.", staticUrl.Url, resource.Name);
                    }

                    // Remove it from the resource here, we'll add it back later to avoid duplicates.
                    resource.Annotations.Remove(staticUrl);
                }
            }

            // Run the URL callbacks
            if (resource.TryGetAnnotationsOfType<ResourceUrlsCallbackAnnotation>(out var callbacks))
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Running {CallbackCount} URL callbacks for resource '{ResourceName}'.", callbacks.Count(), resource.Name);
                }
                var urlsCallbackContext = new ResourceUrlsCallbackContext(_executionContext, resource, urls, cancellationToken)
                {
                    Logger = _loggerService.GetLogger(resource)
                };
                var index = 0;
                foreach (var callback in callbacks)
                {
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Invoking URL callback '{CallbackIndex}' for resource '{ResourceName}'.", index, resource.Name);
                    }
                    using (new ResourceUrlsCallbackScope(resource))
                    {
                        await callback.Callback(urlsCallbackContext).ConfigureAwait(false);
                    }
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("{UrlCount} URLs after callback '{CallbackIndex}' for resource '{ResourceName}'.", urlsCallbackContext.Urls.Count, index, resource.Name);
                    }
                    index++;
                }
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("{UrlCount} URLs after calling '{CallbackIndex}' callback(s) for resource '{ResourceName}'.", urls.Count, index, resource.Name);
                }
            }

            // Apply path from primary launch profile endpoint URL to additional launch profile endpoint URLs.
            // This needs to happen after running URL callbacks as the application of the launch profile launchUrl happens in a callback.
            if (primaryLaunchProfileEndpoint is not null)
            {
                // Matches URL lookup logic in ProjectResourceBuilderExtensions.WithProjectDefaults
                var primaryUrl = urls.FirstOrDefault(u => string.Equals(u.Endpoint?.EndpointName, primaryLaunchProfileEndpoint.Name, StringComparisons.EndpointAnnotationName));
                if (primaryUrl is not null)
                {
                    Uri.TryCreate(primaryUrl.Url, UriKind.RelativeOrAbsolute, out var primaryUri);
                    var primaryPath = primaryUri?.IsAbsoluteUri == true ? primaryUri.AbsolutePath : primaryUrl.Url;

                    if (primaryPath.StartsWith('/') && primaryPath.Length > 1)
                    {
                        // The primary launch profile endpoint has a path, apply that path to all other non-relative launch profile endpoint URLs.
                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace("Applying path '{Path}' from URL '{Url}' for primary launch profile endpoint '{EndpointName}' to other launch profile endpoints for resource '{ResourceName}'.", primaryPath, primaryUrl.Url, primaryLaunchProfileEndpoint.Name, resource.Name);
                        }
                        foreach (var url in urls)
                        {
                            if (url.Endpoint?.EndpointAnnotation == primaryLaunchProfileEndpoint
                                && !string.Equals(url.Url, primaryUrl.Url, StringComparisons.Url)
                                && Uri.IsWellFormedUriString(url.Url, UriKind.Absolute))
                            {
                                if (_logger.IsEnabled(LogLevel.Trace))
                                {
                                    _logger.LogTrace("Updating URL '{Url}' with path '{Path}' for launch profile endpoint '{EndpointName}' for resource '{ResourceName}'.", url.Url, primaryPath, url.Endpoint.EndpointName, resource.Name);
                                }
                                var uriBuilder = new UriBuilder(url.Url) { Path = primaryPath };
                                url.Url = uriBuilder.Uri.ToString();
                                if (_logger.IsEnabled(LogLevel.Trace))
                                {
                                    _logger.LogTrace("Updated URL to '{Url}' for launch profile endpoint '{EndpointName}' on resource '{ResourceName}'.", url.Url, url.Endpoint.EndpointName, resource.Name);
                                }
                            }
                        }
                    }
                    else
                    {
                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace("URL '{Url}' for primary launch profile endpoint '{EndpointName}' for resource '{ResourceName}' does not have a path to apply to other launch profile endpoints.", primaryUrl.Url, primaryLaunchProfileEndpoint.Name, resource.Name);
                        }
                    }
                }
                else
                {
                    if (_logger.IsEnabled(LogLevel.Trace))
                    {
                        _logger.LogTrace("Could not find URL for primary launch profile endpoint '{EndpointName}' for resource '{ResourceName}'.", primaryLaunchProfileEndpoint.Name, resource.Name);
                    }
                }
            }

            // Convert relative endpoint URLs to absolute URLs
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("Converting relative endpoint URLs to absolute URLs for resource '{ResourceName}'.", resource.Name);
            }
            foreach (var url in urls)
            {
                if (url.Endpoint is { } endpoint)
                {
                    if (url.Url.StartsWith('/') && endpoint.AllocatedEndpoint is { } allocatedEndpoint)
                    {
                        url.Url = allocatedEndpoint.UriString.TrimEnd('/') + url.Url;
                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace("Converted relative URL to absolute URL '{Url}' for endpoint '{EndpointName}' on resource '{ResourceName}'.", url.Url, endpoint.EndpointName, resource.Name);
                        }
                    }
                }
            }

            if (_executionContext.IsRunMode && _serviceProvider.GetService<CodespacesUrlRewriter>() is { } codespacesRewriter)
            {
                foreach (var url in urls)
                {
                    // Details-only endpoint links still participate in browser-origin collections.
                    // Project them too, so those collections never retain Codespace-local addresses.
                    if ((url.Endpoint is not null || !url.IsInternal) &&
                        codespacesRewriter.TryRewriteResourceUrl(url.Url, out var rewrittenUrl))
                    {
                        url.Url = rewrittenUrl;
                    }
                }
            }

            var resourceComparer = new ResourceNameComparer();
            var browserUrls = urls
                .Where(url => url.Endpoint is { } endpoint && resourceComparer.Equals(endpoint.Resource, resource))
                .Select(url => (Annotation: url, Uri: GetBrowserUrl(url)))
                .Where(url => url.Uri is not null)
                .OrderBy(url => url.Annotation.DisplayLocation == UrlDisplayLocation.DetailsOnly)
                .ThenByDescending(url => url.Annotation.DisplayOrder ?? 0)
                .ThenByDescending(url => url.Uri!.Scheme == Uri.UriSchemeHttps)
                .ToArray();
            foreach (var endpoint in resourceEndpoints)
            {
                endpoint.BrowserUrlsSnapshot.SetValue(browserUrls
                    .Where(url => string.Equals(url.Annotation.Endpoint!.EndpointName, endpoint.Name, StringComparisons.EndpointAnnotationName))
                    .Select(url => url.Annotation)
                    .ToArray());
            }

            // Add URLs
            var count = 0;
            foreach (var url in urls)
            {
                resource.Annotations.Add(url);
                count++;
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Added URL annotation '{Url}' to resource '{ResourceName}'.", url.Url, resource.Name);
                }
            }
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("Added total of {UrlCount} URLs to resource '{ResourceName}'", count, resource.Name);
            }
        }
        catch (Exception ex)
        {
            foreach (var endpoint in resourceEndpoints)
            {
                endpoint.BrowserUrlsSnapshot.SetException(ex);
            }

            var resourceLogger = _loggerService.GetLogger(resource);
            resourceLogger.LogError(ex, "An error occurred while processing URLs for resource '{ResourceName}': {Message}", resource.Name, ex.Message);
        }

        Uri? GetBrowserUrl(ResourceUrlAnnotation url)
        {
            if (!Uri.TryCreate(url.Url, UriKind.Absolute, out var uri))
            {
                _loggerService.GetLogger(resource).LogWarning(
                    "URL '{Url}' for resource '{ResourceName}' is not absolute and cannot provide a browser origin.", url.Url, resource.Name);
                return null;
            }

            if (uri.Scheme is not ("http" or "https"))
            {
                return null;
            }

            return uri;
        }
    }

    private async Task OnResourceChanged(OnResourceChangedContext context)
    {
        if (context.IsCurrent is { } isCurrent && !isCurrent())
        {
            return;
        }

        // Capture the exit code from the snapshot that was actually published, so children that follow this
        // resource's lifetime report the same outcome. Without it, a child copies an Exited or Finished state
        // with no exit code, and clients such as `aspire wait` cannot tell whether it completed or failed.
        // The change is checked again inside the update, so that it can't replace newer states of the resource
        // that were published meanwhile (see OnResourceChangedContext.IsCurrent).
        int? exitCode = null;
        var stale = false;
        Func<CustomResourceSnapshot, CustomResourceSnapshot> updateSnapshot = snapshot =>
        {
            if (context.IsCurrent?.Invoke() == false)
            {
                stale = true;
                return snapshot;
            }

            var updated = context.UpdateSnapshot(snapshot);
            exitCode = updated.ExitCode;
            return updated;
        };
        if (context.IsOrchestratorObservation)
        {
            await _notificationService.PublishOrchestratorObservationAsync(context.Resource, context.DcpResourceName, updateSnapshot).ConfigureAwait(false);
        }
        else
        {
            await _notificationService.PublishUpdateAsync(context.Resource, context.DcpResourceName, updateSnapshot).ConfigureAwait(false);
        }

        if (stale)
        {
            return;
        }

        // The children of a container with an application-state source follow its published state, which can differ
        // from what DCP reports; OnApplicationStateUpdatePublished keeps them up to date.
        if (context.ResourceType == KnownResourceTypes.Container && !context.Resource.HasAnnotationOfType<ResourceApplicationStateAnnotation>())
        {
            await SetChildResourceAsync(context.Resource, context.Status.State, context.Status.StartupTimestamp, context.Status.FinishedTimestamp, exitCode, context.IsCurrent).ConfigureAwait(false);
        }

        // Use the previous DCP state from the context, not the published snapshot. A stopped handler
        // can restart the resource and change the snapshot to Waiting or Starting while DCP still
        // reports the same terminal state, which would otherwise fire another stopped event.
        if (context.Status.State is { } state &&
            KnownResourceStates.TerminalStates.Contains(state) &&
            !KnownResourceStates.TerminalStates.Contains(context.PreviousState))
        {
            // Get the current state from notification service after the update
            if (_notificationService.TryGetCurrentState(context.DcpResourceName, out var currentResourceEvent))
            {
                // Resource has transitioned from a non-terminal state to a terminal state - fire ResourceStoppedEvent
                await PublishEventToHierarchy(r => new ResourceStoppedEvent(r, _serviceProvider, currentResourceEvent), context.Resource, context.CancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task OnResourceFailedToStart(OnResourceFailedToStartContext context)
    {
        var stateSnapshot = context.ErrorMessage is not null
            ? new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)
            : new ResourceStateSnapshot(KnownResourceStates.FailedToStart, null);

        if (context.DcpResourceName != null)
        {
            await _notificationService.PublishUpdateAsync(context.Resource, context.DcpResourceName, s => s with { State = stateSnapshot }).ConfigureAwait(false);

            if (context.ResourceType == KnownResourceTypes.Container)
            {
                await SetChildResourceAsync(context.Resource, KnownResourceStates.FailedToStart, startTimeStamp: null, stopTimeStamp: null, exitCode: null, isCurrent: null).ConfigureAwait(false);
            }
        }
        else
        {
            await _notificationService.PublishUpdateAsync(context.Resource, s => s with { State = stateSnapshot }).ConfigureAwait(false);
        }
    }

    public async Task RunApplicationAsync(CancellationToken cancellationToken = default)
    {
        await _dcpExecutor.RunApplicationAsync(cancellationToken).ConfigureAwait(false);

        var afterResourcesCreatedEvent = new AfterResourcesCreatedEvent(_serviceProvider, _model);
        await _eventing.PublishAsync(afterResourcesCreatedEvent, cancellationToken).ConfigureAwait(false);

        foreach (var lifecycleHook in _lifecycleHooks)
        {
            await lifecycleHook.AfterResourcesCreatedAsync(_model, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdownCancellation.Cancel();

        await _dcpExecutor.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the application resources and waits until the orchestrator confirms they were cleaned up.
    /// </summary>
    /// <param name="onCleanupCompleted">
    /// Invoked exactly once, when the shared cleanup completes with any outcome. Only the callback passed by the call
    /// that starts the cleanup is used; callbacks passed by concurrent or later calls are ignored.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops this caller from waiting. The cleanup itself is canceled only when every caller waiting for it has stopped waiting.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the orchestrator confirmed that the application resources were cleaned up.
    /// </returns>
    /// <remarks>
    /// Used when a caller such as <c>aspire stop --wait</c> needs the resources to be gone before the AppHost exits.
    /// The regular shutdown path leaves the cleanup to DCP, which finishes it after the AppHost process has exited.
    /// <para>
    /// Concurrent callers share one cleanup. The executor only performs the first stop request it receives and reports
    /// any later one as unconfirmed, so a second caller that reached the executor directly would get <see langword="false"/>
    /// immediately and could stop the AppHost while the first caller is still waiting for its result.
    /// </para>
    /// </remarks>
    public async Task<bool> StopAndWaitForResourceCleanupAsync(Action onCleanupCompleted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onCleanupCompleted);

        Task<bool> cleanupTask;
        lock (_resourceCleanupLock)
        {
            if (_resourceCleanupTask is null)
            {
                _resourceCleanupCancellation = new CancellationTokenSource();
                var cleanupCancellationToken = _resourceCleanupCancellation.Token;

                // Queue the cleanup instead of starting it inline so that its synchronous part (including the
                // cancellation callbacks run by _shutdownCancellation.Cancel()) does not run under the lock.
                _resourceCleanupTask = Task.Run(() => RunResourceCleanupAsync(onCleanupCompleted, cleanupCancellationToken), CancellationToken.None);
            }

            cleanupTask = _resourceCleanupTask;
            _resourceCleanupWaiterCount++;
        }

        try
        {
            return await cleanupTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_resourceCleanupLock)
            {
                // The cleanup is bounded by its callers: once the last waiter stops waiting, nobody is left to
                // receive its result, so stop it. One waiter giving up while others still wait must not cancel it.
                // _resourceCleanupCancellation is null once the cleanup has completed and disposed it. CancelAsync
                // runs the registered callbacks on the thread pool rather than under this lock.
                if (--_resourceCleanupWaiterCount == 0 && _resourceCleanupCancellation is { } cleanupCancellation)
                {
                    _ = cleanupCancellation.CancelAsync();
                }
            }
        }
    }

    private async Task<bool> RunResourceCleanupAsync(Action onCleanupCompleted, CancellationToken cancellationToken)
    {
        try
        {
            _shutdownCancellation.Cancel();

            return await _dcpExecutor.StopAndWaitForResourceCleanupAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Every waiter stopped waiting, so the cleanup was abandoned before it could be confirmed. Callers that
            // arrive later observe the same unconfirmed result instead of a canceled task.
            return false;
        }
        finally
        {
            lock (_resourceCleanupLock)
            {
                // Disposed under the lock so that a waiter leaving concurrently never cancels a disposed source.
                _resourceCleanupCancellation!.Dispose();
                _resourceCleanupCancellation = null;
            }

            try
            {
                onCleanupCompleted();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while handling the completion of the application resource cleanup.");
            }
        }
    }

    public async Task StartResourceAsync(string resourceName, CancellationToken cancellationToken)
    {
        var resourceReference = _dcpExecutor.GetResource(resourceName);

        // Figure out if the resource is waiting or not using PublishUpdateAsync, and if it is then set the
        // state to "Starting" to force waiting to complete.
        var isWaiting = false;
        await _notificationService.PublishUpdateAsync(
            resourceReference.ModelResource,
            resourceReference.DcpResourceName,
            s =>
            {
                if (s.State?.Text == KnownResourceStates.Waiting)
                {
                    isWaiting = true;
                    return s with { State = KnownResourceStates.Starting };
                }

                return s;
            }).ConfigureAwait(false);

        // A waiting resource is already trying to start up and asking DCP to start it will result in a conflict.
        // We only want to ask the DCP to start the resource if it wasn't.
        if (!isWaiting)
        {
            await _dcpExecutor.StartResourceAsync(resourceReference, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops an instance. A start of it that hasn't reached DCP is canceled instead, and an instance that isn't running
    /// is left as it is. A start that can no longer be canceled and waits for parameter values isn't waited for.
    /// </summary>
    /// <exception cref="TimeoutException">A canceled start of the instance didn't end in time.</exception>
    public async Task<ResourceStopResult> StopResourceAsync(string resourceName, CancellationToken cancellationToken)
    {
        var resourceReference = _dcpExecutor.GetResource(resourceName);
        var pendingStartCancellation = await _dcpExecutor.CancelPendingStartAsync(resourceReference, cancellationToken).ConfigureAwait(false);
        var cancellation = GetStartCancellationResult(resourceReference, pendingStartCancellation);
        switch (cancellation.Status)
        {
            case ResourceStartCancellationStatus.Canceled:
                return ResourceStopResult.StartCanceled;
            case ResourceStartCancellationStatus.NotStarted:
                return ResourceStopResult.NotRunning;
            case ResourceStartCancellationStatus.WaitingForParameters:
                return ResourceStopResult.WaitingForParameters(cancellation.UnresolvedParameters);
        }

        return await _dcpExecutor.StopResourceAsync(resourceReference, cancellationToken).ConfigureAwait(false) switch
        {
            DcpStopOutcome.Stopped => ResourceStopResult.Stopped,
            // DCP stopped an explicit-start object before anything was launched for it. If the Stop canceled a start of
            // it, the instance didn't start; otherwise there was nothing to stop.
            DcpStopOutcome.StoppedBeforeLaunch when pendingStartCancellation == PendingStartCancellation.Committed => ResourceStopResult.StartCanceled,
            _ => ResourceStopResult.NotRunning
        };
    }

    /// <summary>
    /// Cancels the start of an instance if it hasn't reached DCP, and reports whether there's anything left to stop.
    /// </summary>
    /// <exception cref="TimeoutException">A canceled start of the instance didn't end in time.</exception>
    public async Task<ResourceStartCancellationResult> CancelPendingStartAsync(string resourceName, CancellationToken cancellationToken)
    {
        // A resource that Aspire doesn't run as a DCP instance has no start to cancel and nothing to stop here.
        return _dcpExecutor.TryGetResource(resourceName, out var resourceReference)
            ? await CancelPendingStartAsync(resourceReference, cancellationToken).ConfigureAwait(false)
            : ResourceStartCancellationResult.NotStarted;
    }

    private async Task<ResourceStartCancellationResult> CancelPendingStartAsync(IResourceReference resourceReference, CancellationToken cancellationToken) =>
        GetStartCancellationResult(resourceReference, await _dcpExecutor.CancelPendingStartAsync(resourceReference, cancellationToken).ConfigureAwait(false));

    private ResourceStartCancellationResult GetStartCancellationResult(IResourceReference resourceReference, PendingStartCancellation pendingStartCancellation)
    {
        switch (pendingStartCancellation)
        {
            case PendingStartCancellation.Canceled:
                return ResourceStartCancellationResult.Canceled;
            case PendingStartCancellation.Committed:
                // A start past its commit resolves the instance's configuration before it creates the DCP object, and
                // it holds the instance's lock while it waits for parameter values there. A Stop would wait for those
                // values, so report them instead. If they arrive just after this check, the start continues, and a
                // later Stop stops it.
                return _notificationService.GetUnresolvedParameters(resourceReference.DcpResourceName) is { Count: > 0 } unresolvedParameters
                    ? ResourceStartCancellationResult.WaitingForParameters(unresolvedParameters)
                    : ResourceStartCancellationResult.Started;
        }

        // Nothing is pending. Without a DCP object (the instance never started, or its start was canceled or failed
        // before it reached DCP) there's nothing to stop. Otherwise DCP knows the instance, possibly running, even if
        // its published state is NotStarted: for example, a persistent container of an explicit-start resource that DCP
        // found already running, whose notification is still on its way. Whether it runs is DCP's to report, so the
        // object is stopped, and DCP reports what that did (see DcpExecutor.StopResourceAsync).
        return _dcpExecutor.HasDcpObject(resourceReference)
            ? ResourceStartCancellationResult.Started
            : ResourceStartCancellationResult.NotStarted;
    }

    // A container with an application-state source publishes the state that the source reports, so the resources that
    // follow its lifetime follow that published state, on every update of it rather than on DCP's observations only.
    private Task OnApplicationStateUpdatePublished(IResource resource, string resourceId) =>
        resource.IsContainer() ? SetChildResourceFromPublishedStateAsync(resource, resourceId) : Task.CompletedTask;

    private async Task SetChildResourceFromPublishedStateAsync(IResource resource, string parentResourceId)
    {
        foreach (var child in _parentChildLookup[resource].Where(c => c is IResourceWithParent))
        {
            if (ResourceHasOwnLifetime(child))
            {
                continue;
            }

            // Read the parent's state inside the child's update rather than passing it in: updates of the parent are
            // reported after its lock is released, so they can arrive out of order, and the last one must not leave
            // an older state on the child.
            await _notificationService.PublishUpdateAsync(child, s =>
                _notificationService.TryGetCurrentState(parentResourceId, out var parent) && parent.Snapshot.State is { } state
                    ? s with
                    {
                        State = state,
                        StartTimeStamp = parent.Snapshot.StartTimeStamp,
                        StopTimeStamp = parent.Snapshot.StopTimeStamp,
                        ExitCode = parent.Snapshot.ExitCode
                    }
                    : s).ConfigureAwait(false);

            await SetChildResourceFromPublishedStateAsync(child, parentResourceId).ConfigureAwait(false);
        }
    }

    // isCurrent says whether the state still applies; it's checked inside each child's update (see
    // OnResourceChangedContext.IsCurrent). Null means that it always applies.
    private async Task SetChildResourceAsync(IResource resource, string? state, DateTime? startTimeStamp, DateTime? stopTimeStamp, int? exitCode, Func<bool>? isCurrent)
    {
        foreach (var child in _parentChildLookup[resource].Where(c => c is IResourceWithParent))
        {
            // Don't propagate state to resources that have a life of their own.
            if (ResourceHasOwnLifetime(child))
            {
                continue;
            }

            await _notificationService.PublishUpdateAsync(child, s => isCurrent?.Invoke() == false ? s : s with
            {
                State = state,
                StartTimeStamp = startTimeStamp,
                StopTimeStamp = stopTimeStamp,
                ExitCode = exitCode
            }).ConfigureAwait(false);

            // Recurse to set the child resources of the child.
            await SetChildResourceAsync(child, state, startTimeStamp, stopTimeStamp, exitCode, isCurrent)
                .ConfigureAwait(false);
        }
    }

    private async Task PublishResourcesInitialStateAsync(CancellationToken cancellationToken)
    {
        // Initialize all parameter resources up front
        await _parameterProcessor.InitializeParametersAsync(_model.Resources.OfType<ParameterResource>(), waitForResolution: false).ConfigureAwait(false);

        // Publish the initial state of the resources that have a snapshot annotation.
        foreach (var resource in _model.Resources)
        {
            // Process relationships for the resource.
            var relationships = ApplicationModel.ResourceSnapshotBuilder.BuildRelationships(resource);
            var parent = resource is IResourceWithParent hasParent
                ? hasParent.Parent
                : resource.Annotations.OfType<ResourceRelationshipAnnotation>().LastOrDefault(r => r.Type == KnownRelationshipTypes.Parent)?.Resource;
            var urls = GetResourceUrls(resource);

            await _notificationService.PublishUpdateAsync(resource, s =>
            {
                return s with
                {
                    Relationships = relationships,
                    Urls = [.. urls],
                    Properties = parent is null ? s.Properties : s.Properties.SetResourceProperty(KnownProperties.Resource.ParentName, parent.GetResolvedResourceNames()[0]),
                    HealthReports = GetInitialHealthReports(resource)
                };
            }).ConfigureAwait(false);

            // Notify resources that they need to initialize themselves.
            var initializeEvent = new InitializeResourceEvent(resource, _eventing, _loggerService, _notificationService, _serviceProvider);
            await _eventing.PublishAsync(initializeEvent, EventDispatchBehavior.NonBlockingConcurrent, cancellationToken).ConfigureAwait(false);
        }

        // Every model resource, including each DCP replica name allocated during preparation, now has a
        // current state. Backchannel clients such as `aspire wait --all` wait for this before treating a
        // resource listing as the complete inventory.
        _notificationService.MarkInitialStatesPublished();
    }

    private static ImmutableArray<HealthReportSnapshot> GetInitialHealthReports(IResource resource)
    {
        if (!resource.TryGetAnnotationsIncludingAncestorsOfType<HealthCheckAnnotation>(out var annotations))
        {
            return [];
        }

        var reports = annotations.Select(annotation => new HealthReportSnapshot(annotation.Key, null, null, null));
        return [.. reports];
    }

    private async Task PublishConnectionStringAvailableEvent(IResource resource, CancellationToken cancellationToken)
    {
        // If the resource itself has a connection string then publish that the connection string is available.
        if (resource is IResourceWithConnectionString)
        {
            var connectionStringAvailableEvent = new ConnectionStringAvailableEvent(resource, _serviceProvider);
            await _eventing.PublishAsync(connectionStringAvailableEvent, cancellationToken).ConfigureAwait(false);
        }

        // Sometimes the container/executable itself does not have a connection string, and in those cases
        // we need to dispatch the event for the children.
        if (_parentChildLookup[resource] is { } children)
        {
            // only dispatch the event for children that have a connection string and are IResourceWithParent, not parented by annotations.
            foreach (var child in children.OfType<IResourceWithConnectionString>().Where(c => c is IResourceWithParent))
            {
                if (ResourceHasOwnLifetime(child))
                {
                    continue;
                }

                await PublishConnectionStringAvailableEvent(child, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task PublishEventToHierarchy<TEvent>(Func<IResource, TEvent> createEvent, IResource resource, CancellationToken cancellationToken)
        where TEvent : IDistributedApplicationResourceEvent
    {
        // Publish the event to the resource itself.
        await _eventing.PublishAsync(createEvent(resource), cancellationToken).ConfigureAwait(false);

        // Publish the event to all child resources.
        if (_parentChildLookup[resource] is { } children)
        {
            foreach (var child in children.Where(c => c is IResourceWithParent))
            {
                if (ResourceHasOwnLifetime(child))
                {
                    continue;
                }

                await PublishEventToHierarchy(createEvent, child, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // TODO: We need to introduce a formal way to resources to opt into propagating state and events to children.
    // This fixes the immediate problem of not propagating to top-level resources, but there are other
    // resources that may want to have their own lifetime, that this code will be unaware of.
    // The backchannel uses this too, so explicit-start inheritance matches the children that receive state here.
    internal static bool ResourceHasOwnLifetime(IResource resource) =>
        resource.IsContainer() ||
        resource is ProjectResource ||
        resource is ExecutableResource ||
        resource is ParameterResource ||
        resource is ConnectionStringResource ||
        resource is ExternalServiceResource;
}
