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
        var cluster = AddClusterCore(new YarpCluster(endpoint));
        parent.WithReference(endpoint);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<IResourceWithServiceDiscovery> resource)
    {
        var cluster = AddClusterCore(new YarpCluster(resource.Resource));
        parent.WithReference(resource);
        return cluster;
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<ExternalServiceResource> externalService)
    {
        var cluster = AddClusterCore(new YarpCluster(externalService.Resource));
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

        return AddClusterCore(new YarpCluster(clusterName, destinations));
    }

    internal YarpRoute AddRoute(string path, object destination)
    {
        var cluster = AddCluster(YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(path, destination.ToString()!), [destination]);
        return AddRoute(path, cluster);
    }

    private YarpCluster AddClusterCore(YarpCluster cluster)
    {
        if (configurationPrefix.Length > 0)
        {
            cluster.Configure(config => config with { ClusterId = configurationPrefix + config.ClusterId });
        }

        clusters.Add(cluster);
        return cluster;
    }
}
