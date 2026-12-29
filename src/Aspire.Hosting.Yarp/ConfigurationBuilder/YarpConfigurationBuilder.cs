// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Yarp;
using Yarp.ReverseProxy.Configuration;

namespace Aspire.Hosting;

internal sealed class YarpConfigurationBuilder(
    IResourceBuilder<IResourceWithEnvironment> parent,
    List<YarpRoute> routes,
    List<YarpCluster> clusters,
    string configurationPrefix,
    object? syncRoot = null) : IYarpConfigurationBuilder
{
    /// <inheritdoc/>
    public YarpRoute AddRoute(string path, YarpCluster cluster)
    {
        if (syncRoot is null)
        {
            return AddRouteCore();
        }

        lock (syncRoot)
        {
            return AddRouteCore();
        }

        YarpRoute AddRouteCore()
        {
            var route = new YarpRoute(cluster, $"{configurationPrefix}route{routes.Count}", path, syncRoot);
            routes.Add(route);
            return route;
        }
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(EndpointReference endpoint) =>
        AddClusterCore(endpoint.Resource.Name, [endpoint], "resource_cluster", () => parent.WithReference(endpoint));

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<IResourceWithServiceDiscovery> resource)
    {
        var target = resource.Resource;
        return AddClusterCore(target.Name, [target], "resource_cluster", () => parent.WithReference(resource));
    }

    /// <inheritdoc/>
    public YarpCluster AddCluster(IResourceBuilder<ExternalServiceResource> externalService)
    {
        var target = externalService.Resource;
        return AddClusterCore(target.Name, [target], "resource_cluster", () => parent.WithReference(externalService));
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

        // Project callbacks can overlap on different threads, so the builder must own its collections.
        var targets = syncRoot is null ? destinations : destinations.ToArray();
        foreach (var dest in targets)
        {
            if (dest is not (IValueProvider or string or Uri))
            {
                throw new ArgumentException(
                    $"Destination must be an IValueProvider, string, or Uri. Got: {dest?.GetType().FullName ?? "null"}",
                    nameof(destinations));
            }
        }

        return AddClusterCore(clusterName, targets);
    }

    internal YarpRoute AddRoute(string path, string destination)
    {
        var name = syncRoot is null ? YarpConfigurationBuilderHelpers.CreateSyntheticClusterName(path, destination) : null;
        var cluster = AddClusterCore(name, [destination], "destination_cluster");
        return AddRoute(path, cluster);
    }

    internal (List<YarpRoute> Routes, List<YarpCluster> Clusters) GetSnapshot()
    {
        RouteConfig[] routeConfigs;
        (ClusterConfig Config, object[] Targets)[] clusterConfigs;
        lock (syncRoot ?? throw new InvalidOperationException("Snapshots are only supported for project-hosted YARP."))
        {
            routeConfigs = [.. routes.Select(route => route.RouteConfig)];
            clusterConfigs = [.. clusters.Select(cluster => (cluster.ClusterConfig, cluster.TargetSources))];
        }

        // Published project configs are replaced, not edited in place, so their collections can be copied outside the lock.
        return (routeConfigs.Select(config => new YarpRoute(CopyRoute(config))).ToList(),
            clusterConfigs.Select(cluster => new YarpCluster(CopyCluster(cluster.Config), [.. cluster.Targets])).ToList());
    }

    internal static IReadOnlyDictionary<string, string>? CopyMetadata(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is null ? null : new Dictionary<string, string>(metadata, StringComparer.Ordinal);

    private static RouteConfig CopyRoute(RouteConfig config) => config with
    {
        Match = YarpRouteExtensions.CopyMatch(config.Match),
        Metadata = CopyMetadata(config.Metadata),
        Transforms = YarpRouteExtensions.CopyTransforms(config.Transforms),
    };

    private static ClusterConfig CopyCluster(ClusterConfig config) => config with
    {
        Metadata = CopyMetadata(config.Metadata),
        Destinations = config.Destinations?.ToDictionary(
            pair => pair.Key,
            pair => pair.Value with { Metadata = CopyMetadata(pair.Value.Metadata) },
            StringComparer.OrdinalIgnoreCase),
    };

    private YarpCluster AddClusterCore(string? name, object[] targets, string? generatedIdPrefix = null, Action? addReference = null)
    {
        if (syncRoot is null)
        {
            return AddCluster();
        }

        lock (syncRoot)
        {
            return AddCluster();
        }

        YarpCluster AddCluster()
        {
            var clusterId = AllocateClusterId(name, generatedIdPrefix);
            var cluster = new YarpCluster(clusterId, targets, syncRoot);
            clusters.Add(cluster);
            addReference?.Invoke();
            return cluster;
        }
    }

    private string AllocateClusterId(string? name, string? generatedIdPrefix)
    {
        var clusterIds = (parent.Resource as YarpResource)?.ClusterIds;
        var clusterId = clusterIds is null && generatedIdPrefix is not null
            ? $"{configurationPrefix}{generatedIdPrefix}{clusters.Count}"
            : $"{configurationPrefix}cluster_{name}";

        if (clusterIds is null || clusterIds.Add(clusterId))
        {
            return clusterId;
        }

        if (generatedIdPrefix is null)
        {
            throw new InvalidOperationException($"Duplicate YARP cluster ID '{clusterId}'.");
        }

        var index = clusters.Count;
        do
        {
            clusterId = $"aspire_generated_cluster{index++}";
        }
        while (!clusterIds.Add(clusterId));

        return clusterId;
    }
}
