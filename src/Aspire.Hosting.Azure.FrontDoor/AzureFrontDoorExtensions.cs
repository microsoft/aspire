// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable AZPROVISION001 // Type is for evaluation purposes only and is subject to change or removal in future updates.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.Cdn;
using Azure.Provisioning.Expressions;

namespace Aspire.Hosting;

/// <summary>
/// Extension methods for adding Azure Front Door resources to an Aspire application.
/// </summary>
public static class AzureFrontDoorExtensions
{
    /// <summary>
    /// Adds an Azure Front Door resource to the application model.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Azure Front Door is a global, scalable entry point that uses the Microsoft global edge network to create
    /// fast, secure, and widely scalable web applications. Use <see cref="WithOrigin"/> to add origins
    /// (backends) to the Front Door resource. Each origin gets its own Front Door endpoint, origin group,
    /// and route, so each backend app is independently routable via its own <c>*.azurefd.net</c> hostname.
    /// </para>
    /// <para>
    /// For advanced scenarios (shared origin groups, path-based routing, custom routes), use
    /// <see cref="AzureProvisioningResourceExtensions.ConfigureInfrastructure{T}"/> to customize the
    /// generated infrastructure directly.
    /// </para>
    /// <para>
    /// To reach apps in Azure Container Apps or Azure App Service over Private Link instead of the public Internet, see
    /// <see cref="AzureFrontDoorPrivateLinkExtensions.WithAzureFrontDoorPrivateLink"/>.
    /// </para>
    /// <example>
    /// Add an Azure Front Door resource with origins:
    /// <code lang="C#">
    /// var api = builder.AddDotnetProject("api", "../Api/Api.csproj")
    ///     .WithExternalHttpEndpoints();
    /// var web = builder.AddDotnetProject("web", "../Web/Web.csproj")
    ///     .WithExternalHttpEndpoints();
    /// var frontDoor = builder.AddAzureFrontDoor("frontdoor")
    ///     .WithOrigin(api)
    ///     .WithOrigin(web);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<AzureFrontDoorResource> AddAzureFrontDoor(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var configureInfrastructure = static (AzureResourceInfrastructure infrastructure) =>
        {
            var azureResource = (AzureFrontDoorResource)infrastructure.AspireResource;

            // Create the CDN profile (Front Door)
            var profile = new CdnProfile(infrastructure.AspireResource.GetBicepIdentifier())
            {
                SkuName = CdnSkuName.StandardAzureFrontDoor,
                Location = new AzureLocation("Global"),
                Tags = { { "aspire-resource-name", infrastructure.AspireResource.Name } }
            };
            infrastructure.Add(profile);

            infrastructure.Add(new ProvisioningOutput("id", typeof(string))
            {
                Value = profile.Id
            });

            // Create a separate endpoint → origin group → origin → route per WithOrigin call.
            // This gives each backend app its own Front Door hostname.
            var originAnnotations = azureResource.Annotations.OfType<AzureFrontDoorOriginAnnotation>().ToList();
            var privateLink = new PrivateLinkConfigurator(infrastructure, azureResource);
            foreach (var originAnnotation in originAnnotations)
            {
                var originResource = originAnnotation.Resource;
                var originBicepId = Infrastructure.NormalizeBicepIdentifier(originResource.Name);

                var endpointReference = GetOriginEndpoint(originResource);

                // Use health probe settings from the resource's probe annotations if available
                var (probePath, probeProtocol) = GetProbeSettings(originResource);

                // Resolve the hostname via the origin resource's compute environment
                var computeEnv = GetEffectiveComputeEnvironment(originResource);
                var hostExpression = computeEnv.GetHostAddressExpression(endpointReference);
                var hostParam = hostExpression.AsProvisioningParameter(infrastructure, $"{originBicepId}_host");

                // Endpoint
                var endpoint = new FrontDoorEndpoint($"{originBicepId}Endpoint")
                {
                    Parent = profile,
                    Location = new AzureLocation("Global")
                };
                infrastructure.Add(endpoint);

                // Origin group — LoadBalancingSettings is required by ARM even with a single origin.
                var originGroup = new FrontDoorOriginGroup($"{originBicepId}OriginGroup")
                {
                    Parent = profile,
                    HealthProbeSettings = new HealthProbeSettings
                    {
                        ProbeProtocol = probeProtocol,
                        ProbePath = probePath
                    },
                    LoadBalancingSettings = new LoadBalancingSettings()
                    {
                        SampleSize = 4,
                        SuccessfulSamplesRequired = 3,
                        AdditionalLatencyInMilliseconds = 50
                    }
                };
                infrastructure.Add(originGroup);

                var origin = new FrontDoorOrigin($"{originBicepId}Origin")
                {
                    Parent = originGroup,
                    HostName = hostParam,
                    OriginHostHeader = hostParam
                };
                // The same Aspire resource can resolve to a different backend hostname between deployments.
                // Include the hostname in the resource-group-scoped hash so a backend change creates a new
                // origin instead of reusing the existing origin's Azure identity.
                origin.Name = BicepFunction.Take(
                    BicepFunction.Interpolate($"{originBicepId.Replace('_', '-')}Origin-{BicepFunction.GetUniqueString(BicepFunction.GetResourceGroup().Id, hostParam)}"),
                    origin.GetResourceNameRequirements().MaxLength);
                infrastructure.Add(origin);

                // Reach origins in an environment connected through Private Link over the private endpoint.
                privateLink.ConfigureOrigin(computeEnv, originResource, origin);

                // Route
                var route = new FrontDoorRoute($"{originBicepId}Route")
                {
                    Parent = endpoint,
                    OriginGroupId = originGroup.Id,
                    PatternsToMatch = ["/*"],
                    ForwardingProtocol = ForwardingProtocol.HttpsOnly,
                    LinkToDefaultDomain = LinkToDefaultDomain.Enabled,
                    HttpsRedirect = HttpsRedirect.Enabled
                };
                // Route must wait for origin to be created — without this, ARM deploys
                // the route in parallel and fails because the origin group has no origins yet.
                route.DependsOn.Add(origin);
                infrastructure.Add(route);

                // Output the endpoint URL for this origin
                infrastructure.Add(new ProvisioningOutput($"{originBicepId}_endpointUrl", typeof(string))
                {
                    Value = BicepFunction.Interpolate($"https://{endpoint.HostName}")
                });
                infrastructure.Add(new ProvisioningOutput($"{originBicepId}_endpointId", typeof(string))
                {
                    Value = endpoint.Id
                });
            }

            privateLink.Complete(profile);
        };

        var resource = new AzureFrontDoorResource(name, configureInfrastructure);

        resource.Annotations.Add(new PipelineStepAnnotation(_ => new PipelineStep
        {
            Name = $"prepare-frontdoor-endpoint-urls-{name}",
            Description = $"Resolves public endpoint URLs for Azure Front Door {name}.",
            RequiredBySteps = [AzureEnvironmentResource.PrepareResourcesStepName],
            Action = _ =>
            {
                // Resolve after model construction, but before Azure dependency discovery can cache
                // a template using the direct compute URL. Origin resolution above remains separate.
                foreach (var origin in resource.Annotations.OfType<AzureFrontDoorOriginAnnotation>())
                {
                    // Front Door exposes a single public HTTPS endpoint per origin, and the origin's external
                    // http and https endpoints share one backend host on Container Apps and App Service. A
                    // callback on any of them is therefore served by the same Front Door URL, regardless of
                    // which endpoint GetOriginEndpoint picked to resolve the backend host.
                    var frontedEndpointNames = origin.Resource.GetEndpoints()
                        .Where(e => e.EndpointAnnotation.IsExternal && e.EndpointAnnotation.UriScheme is "http" or "https")
                        .Select(e => e.EndpointName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    // Different Front Door profiles can prepare in parallel for the same app.
                    lock (origin.Resource.Annotations)
                    {
                        var annotations = origin.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>()
                            .Where(a => frontedEndpointNames.Contains(a.EndpointName))
                            .ToList();
                        foreach (var annotation in annotations)
                        {
                            // A caller can select any output, including another origin on this profile.
                            // Only two profiles inferring a URL for the same endpoint are ambiguous.
                            var existing = annotation.Url;
                            if (existing is null)
                            {
                                var url = resource.GetEndpointUrl(origin.Resource.Name);
                                annotation.Url = url;
                                origin.Resource.Annotations.Add(new InferredFrontDoorUrlAnnotation(annotation, url));
                            }
                            else if (existing.Resource != resource &&
                                origin.Resource.Annotations.OfType<InferredFrontDoorUrlAnnotation>().Any(a => a.Matches(annotation)))
                            {
                                throw new InvalidOperationException(
                                    $"Endpoint '{annotation.EndpointName}' on resource '{origin.Resource.Name}' already has a deployed URL supplied by '{existing.Resource.Name}'. Configure the callback with an explicit URL instead of assigning multiple ingress resources to the same endpoint.");
                            }
                        }
                    }
                }

                return Task.CompletedTask;
            }
        }));

        return builder.ExecutionContext.IsPublishMode
            ? builder.AddResource(resource).WithIconName("GlobeArrowForward")
            : builder.CreateResourceBuilder(resource);
    }

    /// <summary>
    /// Adds an origin (backend) to the Azure Front Door resource.
    /// Each origin gets its own Front Door endpoint with a distinct <c>*.azurefd.net</c> hostname,
    /// its own origin group, and a default route.
    /// </summary>
    /// <typeparam name="T">The type of the resource with endpoints.</typeparam>
    /// <param name="builder">The Azure Front Door resource builder.</param>
    /// <param name="resource">The resource to add as an origin (e.g., a project, container, or other compute resource with endpoints).</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Add multiple origins (each gets its own Front Door endpoint):
    /// <code lang="C#">
    /// var frontDoor = builder.AddAzureFrontDoor("frontdoor")
    ///     .WithOrigin(api)
    ///     .WithOrigin(web);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureFrontDoorResource> WithOrigin<T>(
        this IResourceBuilder<AzureFrontDoorResource> builder,
        IResourceBuilder<T> resource) where T : IComputeResource, IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);

        if (builder.Resource.Annotations
            .OfType<AzureFrontDoorOriginAnnotation>()
            .Any(a => a.Resource.Name == resource.Resource.Name))
        {
            throw new InvalidOperationException(
                $"Origin resource '{resource.Resource.Name}' has already been added to Azure Front Door resource '{builder.Resource.Name}'. " +
                "Each origin can only be added once.");
        }

        // The reference relationship lets resources that call the Front Door endpoint (such as Web PubSub
        // event handlers) discover, and wait for, the origin app's deployment.
        return builder.WithAnnotation(new AzureFrontDoorOriginAnnotation(resource.Resource))
            .WithReferenceRelationship(resource.Resource);
    }

    private static IComputeEnvironmentResource GetEffectiveComputeEnvironment(IResource resource)
    {
        if (ComputeEnvironmentEndpointResolver.TryGetEffectiveComputeEnvironment(resource, out var computeEnvironment))
        {
            return computeEnvironment;
        }

        throw new InvalidOperationException(
            $"Resource '{resource.Name}' does not have a compute environment. " +
            "Ensure a compute environment (e.g., Azure Container Apps, Azure App Service) is configured in the application model.");
    }

    private static EndpointReference GetOriginEndpoint(IResourceWithEndpoints resource)
    {
        var externalHttpEndpoint = resource.GetEndpoints()
            .Where(e => e.EndpointAnnotation.UriScheme is "http" or "https")
            .FirstOrDefault(e => e.EndpointAnnotation.IsExternal);

        if (externalHttpEndpoint is not null)
        {
            return externalHttpEndpoint;
        }

        throw new InvalidOperationException(
            $"Resource '{resource.Name}' does not have an external HTTP or HTTPS endpoint. " +
            "Azure Front Door requires an origin to expose an external HTTP or HTTPS endpoint. " +
            "Call .WithExternalHttpEndpoints() on the resource before adding it as an origin.");
    }

    private static (string Path, HealthProbeProtocol Protocol) GetProbeSettings(IResourceWithEndpoints resource)
    {
        // Use settings from EndpointProbeAnnotation if available (set by WithHttpProbe).
        // Prefer liveness probes, matching the pattern used by App Service.
        var probeAnnotation = resource.Annotations
            .OfType<EndpointProbeAnnotation>()
            .OrderBy(p => p.Type == ProbeType.Liveness ? 0 : 1)
            .FirstOrDefault();

        if (probeAnnotation is not null)
        {
            var protocol = probeAnnotation.EndpointReference.Scheme == "http"
                ? HealthProbeProtocol.Http
                : HealthProbeProtocol.Https;
            return (probeAnnotation.Path, protocol);
        }

        return ("/", HealthProbeProtocol.Https);
    }

    private sealed class InferredFrontDoorUrlAnnotation(AzureDeployedEndpointUrlAnnotation endpoint, BicepOutputReference url) : IResourceAnnotation
    {
        // A later explicit assignment can reference the same output, so compare the instance we assigned.
        public bool Matches(AzureDeployedEndpointUrlAnnotation annotation) =>
            ReferenceEquals(endpoint, annotation) && ReferenceEquals(url, annotation.Url);
    }

    // Converts the origins of one Front Door template that run in a compute environment connected with
    // WithAzureFrontDoorPrivateLink into Private Link origins.
    private sealed class PrivateLinkConfigurator(AzureResourceInfrastructure infrastructure, AzureFrontDoorResource frontDoor)
    {
        // Container Apps origins share an environment target; App Service origins each target their own website.
        // Keyed by the output's resource and name rather than the reference, because a target can return a new reference per call.
        private readonly Dictionary<(string Resource, string Output), (ProvisioningParameter ResourceId, BicepValue<string> Location)> _targets = [];
        private readonly HashSet<string> _parameterNames = [];
        private readonly HashSet<AzureFrontDoorPrivateLinkAnnotation> _usedConnections = [];

        private ProvisioningVariable? _regions;

        // Converts the origin into a Private Link origin when it runs in a connected environment.
        public void ConfigureOrigin(
            IComputeEnvironmentResource computeEnvironment,
            IResource originResource,
            FrontDoorOrigin origin)
        {
            if (computeEnvironment is not IAzureCdnPrivateLinkTarget environment ||
                !environment.Annotations.OfType<PrivateEndpointTargetAnnotation>().Any(annotation => annotation.PrivateEndpointResource is AzureFrontDoorResource))
            {
                return;
            }

            var connection = frontDoor.Annotations
                .OfType<AzureFrontDoorPrivateLinkAnnotation>()
                .FirstOrDefault(annotation => ReferenceEquals(annotation.Environment, environment));
            if (connection is null)
            {
                // The environment refuses public traffic, so a Front Door that isn't connected to it can't reach the origin.
                throw new InvalidOperationException(
                    $"Origin '{originResource.Name}' of Azure Front Door '{frontDoor.Name}' runs in compute environment '{environment.Name}', " +
                    $"which is connected to another Azure Front Door through Private Link and has public network access disabled. " +
                    $"Call {nameof(AzureFrontDoorPrivateLinkExtensions.WithAzureFrontDoorPrivateLink)} on '{environment.Name}' with '{frontDoor.Name}' to connect it.");
            }

            var resourceId = environment.GetPrivateLinkResourceId(originResource);
            var key = (resourceId.Resource.Name, resourceId.Name);
            if (!_targets.TryGetValue(key, out var target))
            {
                target = CreateTarget(resourceId, environment.GetPrivateLinkLocation(originResource));
                _targets.Add(key, target);
            }
            _usedConnections.Add(connection);

            // The compute environment routes requests by host name, so the origin host header must be the app's own host name,
            // which AddAzureFrontDoor already sets. The certificate name check must stay on for a Private Link origin.
            origin.EnforceCertificateNameCheck = true;
            origin.SharedPrivateLinkResource = new SharedPrivateLinkResourceProperties
            {
                PrivateLinkId = target.ResourceId,
                PrivateLinkLocation = target.Location,
                GroupId = connection.Environment.PrivateLinkGroupId,
                RequestMessage = connection.RequestMessage,
            };
        }

        // Finishes the template after every origin is added: Private Link needs the Premium SKU, and a connection
        // that no origin uses is a mistake, because Front Door would never request it.
        public void Complete(CdnProfile profile)
        {
            foreach (var connection in frontDoor.Annotations.OfType<AzureFrontDoorPrivateLinkAnnotation>())
            {
                if (!_usedConnections.Contains(connection))
                {
                    throw new InvalidOperationException(
                        $"Azure Front Door '{frontDoor.Name}' is connected to compute environment '{connection.Environment.Name}' through Private Link, " +
                        $"but none of its origins run in that environment. Add apps in '{connection.Environment.Name}' with " +
                        $"{nameof(WithOrigin)}, or remove the {nameof(AzureFrontDoorPrivateLinkExtensions.WithAzureFrontDoorPrivateLink)} call.");
                }
            }

            if (_targets.Count > 0)
            {
                // Private Link isn't supported for origins of a Standard profile.
                // https://learn.microsoft.com/azure/frontdoor/private-link
                profile.SkuName = CdnSkuName.PremiumAzureFrontDoor;
            }
        }

        private (ProvisioningParameter ResourceId, BicepValue<string> Location) CreateTarget(
            BicepOutputReference resourceId,
            BicepOutputReference location)
        {
            var targetIdentifier = Infrastructure.NormalizeBicepIdentifier(resourceId.Resource.Name);

            // Distinct outputs of one module, such as per-origin IDs, must not share a parameter, because the parameter
            // name identifies the binding and a repeated name would replace the earlier one. The fallback names can
            // collide too, so keep probing with a numeric suffix until a name is reserved.
            var baseIdentifier = targetIdentifier;
            if (!_parameterNames.Add($"{targetIdentifier}_environment_id"))
            {
                targetIdentifier = Infrastructure.NormalizeBicepIdentifier($"{baseIdentifier}_{resourceId.Name}");
                for (var i = 2; !_parameterNames.Add($"{targetIdentifier}_environment_id"); i++)
                {
                    targetIdentifier = Infrastructure.NormalizeBicepIdentifier($"{baseIdentifier}_{resourceId.Name}_{i}");
                }
            }

            var targetId = resourceId.AsProvisioningParameter(infrastructure, $"{targetIdentifier}_environment_id");

            // The environment's region is an output of the environment module, so it is only known at deployment. The output
            // is already the programmatic region name, such as 'westus2'. Front Door Private Link isn't available in every
            // region, so the private endpoint goes to the supported region in the same geography when there is one.
            var environmentLocation = location.AsProvisioningParameter(infrastructure, $"{targetIdentifier}_location");

            if (_regions is null)
            {
                _regions = new ProvisioningVariable(FrontDoorPrivateLinkRegions.BicepVariableName, typeof(object))
                {
                    Value = FrontDoorPrivateLinkRegions.CreateBicepObject()
                };
                infrastructure.Add(_regions);
            }

            return (targetId, FrontDoorPrivateLinkRegions.CreateLookup(_regions.BicepIdentifier, environmentLocation.BicepIdentifier));
        }
    }
}
