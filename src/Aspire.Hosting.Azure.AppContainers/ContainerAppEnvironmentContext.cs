// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.AppContainers;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Azure;

internal sealed class ContainerAppEnvironmentContext(
    ILogger logger,
    DistributedApplicationExecutionContext executionContext,
    AzureContainerAppEnvironmentResource environment,
    IServiceProvider serviceProvider)
{
    public ILogger Logger => logger;

    public DistributedApplicationExecutionContext ExecutionContext => executionContext;

    public AzureContainerAppEnvironmentResource Environment => environment;

    public IServiceProvider Services => serviceProvider;

    private readonly Dictionary<IResource, BaseContainerAppContext> _containerApps = new(new ResourceNameComparer());
    private readonly List<(string ResourceName, string[] EndpointNames)> _upgradedEndpoints = [];
    private bool _hasLoggedHttpsUpgrade;

    /// <summary>
    /// Records HTTP endpoints that were upgraded to HTTPS for a resource.
    /// </summary>
    public void RecordHttpsUpgrade(string resourceName, string[] endpointNames)
    {
        if (endpointNames.Length > 0)
        {
            _upgradedEndpoints.Add((resourceName, endpointNames));
        }
    }

    /// <summary>
    /// Logs a single message about all HTTP endpoints that were upgraded to HTTPS.
    /// </summary>
    public void LogHttpsUpgradeIfNeeded()
    {
        if (_hasLoggedHttpsUpgrade || _upgradedEndpoints.Count == 0)
        {
            return;
        }

        _hasLoggedHttpsUpgrade = true;

        var details = string.Join(", ", _upgradedEndpoints.Select(x =>
            x.EndpointNames.Length == 1
                ? $"{x.ResourceName}:{x.EndpointNames[0]}"
                : $"{x.ResourceName}:{{{string.Join(", ", x.EndpointNames)}}}"));

        if (Environment.IsExpress)
        {
            Logger.LogInformation(
                "HTTP endpoints will use HTTPS (port 443) in Azure Container Apps Express: {Details}. " +
                "Express requires HTTPS ingress.",
                details);
        }
        else
        {
            Logger.LogInformation(
                "HTTP endpoints will use HTTPS (port 443) in Azure Container Apps: {Details}. " +
                "To opt out, use .WithHttpsUpgrade(false) on the container app environment.",
                details);
        }
    }

    public BaseContainerAppContext GetContainerAppContext(IResource resource)
    {
        if (!_containerApps.TryGetValue(resource, out var context))
        {
            throw new InvalidOperationException($"Container app context not found for resource {resource.Name}.");
        }

        return context;
    }

    public async Task<AzureBicepResource> CreateContainerAppAsync(IResource resource, AzureProvisioningOptions provisioningOptions, CancellationToken cancellationToken)
    {
        if (!_containerApps.TryGetValue(resource, out var context))
        {
            _containerApps[resource] = context = CreateContainerAppContext(resource);
            await context.ProcessResourceAsync(cancellationToken).ConfigureAwait(false);

            // Azure Container Apps has no equivalent of runtime container labels, so tell the user
            // instead of dropping them silently. Evaluate the labels rather than looking for annotations, so
            // labels that are suppressed or only set in run mode don't cause a warning.
            var labels = await resource.GetContainerLabelsAsync(ExecutionContext, Logger, cancellationToken).ConfigureAwait(false);
            if (labels.Count > 0)
            {
                Logger.LogWarning(
                    "Container labels on resource '{ResourceName}' aren't supported by Azure Container Apps and won't be applied.",
                    resource.Name);
            }
        }

        var provisioningResource = new AzureContainerAppResource(resource.Name + "-containerapp", context.BuildContainerApp, resource)
        {
            ProvisioningBuildOptions = provisioningOptions.ProvisioningBuildOptions
        };

        // Add references to any prerequisite resources to ensure they are provisioned first
        if (resource.TryGetAnnotationsOfType<DeploymentPrerequisitesAnnotation>(out var prereqs))
        {
            foreach (var prereq in prereqs.SelectMany(p => p.Resources))
            {
                provisioningResource.References.Add(prereq);
            }
        }

        return provisioningResource;
    }

    private BaseContainerAppContext CreateContainerAppContext(IResource resource)
    {
        bool hasJobCustomization = resource.HasAnnotationOfType<AzureContainerAppJobCustomizationAnnotation>();
        bool hasAppCustomization = resource.HasAnnotationOfType<AzureContainerAppCustomizationAnnotation>();

        if (hasJobCustomization && hasAppCustomization)
        {
            throw new InvalidOperationException($"Resource '{resource.Name}' cannot have both AzureContainerAppCustomizationAnnotation and AzureContainerAppJobCustomizationAnnotation.");
        }

        if (hasJobCustomization)
        {
            return new ContainerAppJobContext(resource, this);
        }

        return new ContainerAppContext(resource, this);
    }
}
