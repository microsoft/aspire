// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;

namespace Aspire.Hosting;

// IYarpConfigurationBuilder is re-declared here on purpose. The members below hide the base class
// members with 'new', so without re-implementing the interface, calls made through
// IYarpConfigurationBuilder (as WithConfiguration callbacks do) would bind to the base
// YarpProjectConfigurationBuilder members and never add routes or clusters to the YarpResource.
internal sealed class YarpConfigurationBuilder(IResourceBuilder<YarpResource> parent) : YarpProjectConfigurationBuilder(parent), IYarpConfigurationBuilder
{
    private readonly IResourceBuilder<YarpResource> _parent = parent;

    /// <inheritdoc/>
    public new YarpRoute AddRoute(string path, YarpCluster cluster)
    {
        // Route IDs must be unique across every WithConfiguration call on the resource, so they are
        // derived from the resource's routes rather than this builder's local list.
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
    public new YarpCluster AddCluster(EndpointReference endpoint)
    {
        var destination = base.AddCluster(endpoint);
        _parent.Resource.Clusters.Add(destination);
        return destination;
    }

    /// <inheritdoc/>
    public new YarpCluster AddCluster(IResourceBuilder<IResourceWithServiceDiscovery> resource)
    {
        var destination = base.AddCluster(resource);
        _parent.Resource.Clusters.Add(destination);
        return destination;
    }

    /// <inheritdoc/>
    public new YarpCluster AddCluster(IResourceBuilder<ExternalServiceResource> externalService)
    {
        var destination = base.AddCluster(externalService);
        _parent.Resource.Clusters.Add(destination);
        return destination;
    }

    /// <inheritdoc/>
    public new YarpCluster AddCluster(string clusterName, object[] destinations)
    {
        var destination = base.AddCluster(clusterName, destinations);
        _parent.Resource.Clusters.Add(destination);
        return destination;
    }

    internal new YarpRoute AddRoute(string path, object destination)
    {
        var cluster = AddCluster(YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(path, destination.ToString()!), [destination]);
        return AddRoute(path, cluster);
    }
}