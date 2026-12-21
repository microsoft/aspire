// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;

namespace Aspire.Hosting;

internal sealed class YarpConfigurationBuilder(
    IResourceBuilder<IResourceWithEnvironment> parent,
    List<YarpRoute> routes,
    List<YarpCluster> clusters,
    string configurationPrefix) : IYarpConfigurationBuilder
{
    /// <inheritdoc/>
    public YarpRoute AddRoute(string path, YarpCluster cluster)
    {
        var routeId = $"{configurationPrefix}route{routes.Count}";
        var route = new YarpRoute(cluster, routeId);
        if (path != null)
        {
            route.WithMatchPath(path);
        }
        routes.Add(route);
        return route;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(EndpointReference endpoint)
    {
        var cluster = AddClusterCore(new YarpCluster(endpoint), generatedFromResource: true);
        parent.WithReference(endpoint);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<IResourceWithServiceDiscovery> resource)
    {
        var cluster = AddClusterCore(new YarpCluster(resource.Resource), generatedFromResource: true);
        parent.WithReference(resource);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<ExternalServiceResource> externalService)
    {
        var cluster = AddClusterCore(new YarpCluster(externalService.Resource), generatedFromResource: true);
        parent.WithReference(externalService);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(string clusterName, object[] destinations)
    {
        ArgumentNullException.ThrowIfNull(clusterName);
        ArgumentNullException.ThrowIfNull(destinations);

        if (destinations.Length == 0)
        {
            throw new ArgumentException("At least one destination must be provided.", nameof(destinations));
        }

        // Validate that each destination is a supported type
        foreach (var dest in destinations)
        {
            if (dest is not (IValueProvider or string or Uri))
            {
                throw new ArgumentException(
                    $"Destination must be an IValueProvider, string, or Uri. Got: {dest?.GetType().FullName ?? "null"}",
                    nameof(destinations));
            }
        }

        return AddClusterCore(new YarpCluster(clusterName, destinations), generatedFromResource: false);
    }

    internal YarpRoute AddRoute(string path, object destination)
    {
        var cluster = AddCluster(YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(path, destination.ToString()!), [destination]);
        return AddRoute(path, cluster);
    }

    private YarpCluster AddClusterCore(YarpCluster cluster, bool generatedFromResource)
    {
        if (configurationPrefix.Length > 0)
        {
            // Named clusters use the cluster_ prefix. Keep generated resource IDs disjoint
            // and assign one per cluster, not per target or route.
            var clusterId = generatedFromResource
                ? $"{configurationPrefix}resource_cluster{clusters.Count}"
                : configurationPrefix + cluster.ClusterConfig.ClusterId;
            cluster.Configure(config => config with { ClusterId = clusterId });
        }

        clusters.Add(cluster);
        return cluster;
    }
}
