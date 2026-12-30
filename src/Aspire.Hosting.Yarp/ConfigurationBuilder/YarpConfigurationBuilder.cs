// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;

namespace Aspire.Hosting;

internal class YarpConfigurationBuilder(IResourceBuilder<YarpResource> parent) : IYarpConfigurationBuilder
{
    private readonly IResourceBuilder<YarpResource> _parent = parent;

    /// <inheritdoc/>
    public YarpRoute AddRoute(string path, YarpCluster cluster)
    {
        var routeId = $"route{_parent.Resource.Routes.Count}";
        var route = new YarpRoute(cluster, routeId);
        if (path != null)
        {
            route.WithMatchPath(path);
        }
        _parent.Resource.Routes.Add(route);
        return route;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(EndpointReference endpoint)
    {
        var cluster = AddClusterCore(endpoint.Resource.Name, [endpoint], allowGeneratedId: true);
        _parent.WithReference(endpoint);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<IResourceWithServiceDiscovery> resource)
    {
        var cluster = AddClusterCore(resource.Resource.Name, [resource.Resource], allowGeneratedId: true);
        _parent.WithReference(resource);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<ExternalServiceResource> externalService)
    {
        var cluster = AddClusterCore(externalService.Resource.Name, [externalService.Resource], allowGeneratedId: true);
        _parent.WithReference(externalService);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(string clusterName, object[] destinations)
    {
        ArgumentNullException.ThrowIfNull(clusterName);
        ValidateDestinations(destinations);

        return AddClusterCore(clusterName, destinations, allowGeneratedId: false);
    }

    internal YarpRoute AddRoute(string path, object destination)
    {
        object[] destinations = [destination];
        ValidateDestinations(destinations);

        var name = YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(path, destination.ToString()!);
        var cluster = AddClusterCore(name, destinations, allowGeneratedId: true);
        return AddRoute(path, cluster);
    }

    private static void ValidateDestinations(object[] destinations)
    {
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
    }

    private YarpCluster AddClusterCore(string name, object[] targets, bool allowGeneratedId)
    {
        var clusterId = AllocateClusterId(name, allowGeneratedId);
        var cluster = new YarpCluster(name, targets);
        cluster.Configure(config => config with { ClusterId = clusterId });
        _parent.Resource.Clusters.Add(cluster);
        return cluster;
    }

    // Cluster IDs become configuration keys (CLUSTERS__<id>), so two clusters with the same ID would
    // silently merge their destinations. Resource-derived clusters (for example, two named endpoints on
    // the same resource) fall back to a generated ID; explicitly named clusters fail fast instead.
    // The set lives on the resource so that it is shared across multiple WithConfiguration calls.
    private string AllocateClusterId(string name, bool allowGeneratedId)
    {
        var clusterIds = _parent.Resource.ClusterIds;
        var clusterId = $"cluster_{name}";

        if (clusterIds.Add(clusterId))
        {
            return clusterId;
        }

        if (!allowGeneratedId)
        {
            throw new InvalidOperationException($"Duplicate YARP cluster ID '{clusterId}'.");
        }

        var index = _parent.Resource.Clusters.Count;
        do
        {
            clusterId = $"aspire_generated_cluster{index++}";
        }
        while (!clusterIds.Add(clusterId));

        return clusterId;
    }
}
