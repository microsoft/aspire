// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dcp.Model;

internal struct GroupVersion
{
    public string Group { get; set; }
    public string Version { get; set; }

    public override string ToString() => $"{Group}/{Version}";
}

internal static class Dcp
{
    public const string GroupName = "usvc-dev.developer.microsoft.com";

    public static GroupVersion GroupVersion { get; } = new GroupVersion
    {
        Group = GroupName,
        Version = "v1"
    };

    public static readonly Schema Schema = new();

    public static string ExecutableKind { get; } = "Executable";
    public static string ContainerKind { get; } = "Container";
    public static string ContainerExecKind { get; } = "ContainerExec";
    public static string ContainerNetworkKind { get; } = "ContainerNetwork";
    public static string ServiceKind { get; } = "Service";
    public static string EndpointKind { get; } = "Endpoint";
    public static string ExecutableReplicaSetKind { get; } = "ExecutableReplicaSet";
    public static string ContainerVolumeKind { get; } = "ContainerVolume";
    public static string ContainerNetworkTunnelProxyKind { get; } = "ContainerNetworkTunnelProxy";

    static Dcp()
    {
        Schema.Add<Executable>(ExecutableKind, "executables");
        Schema.Add<Container>(ContainerKind, "containers");
        Schema.Add<ContainerNetwork>(ContainerNetworkKind, "containernetworks");
        Schema.Add<Service>(ServiceKind, "services");
        Schema.Add<Endpoint>(EndpointKind, "endpoints");
        Schema.Add<ExecutableReplicaSet>(ExecutableReplicaSetKind, "executablereplicasets");
        Schema.Add<ContainerVolume>(ContainerVolumeKind, "containervolumes");
        Schema.Add<ContainerExec>(ContainerExecKind, "containerexecs");
        Schema.Add<ContainerNetworkTunnelProxy>(ContainerNetworkTunnelProxyKind, "containernetworktunnelproxies");
        Schema.Add<V2.Namespace>(V2.Dcp.GroupVersion, V2.Namespace.ObjectKind, "namespaces", isNamespaced: false);
        Schema.Add<V2.LogicalService>(V2.Dcp.GroupVersion, V2.LogicalService.ObjectKind, "logicalservices", isNamespaced: true);
        Schema.Add<V2.LogicalContainerNetwork>(V2.Dcp.GroupVersion, V2.LogicalContainerNetwork.ObjectKind, "logicalcontainernetworks", isNamespaced: true);
        Schema.Add<V2.LogicalContainer>(V2.Dcp.GroupVersion, V2.LogicalContainer.ObjectKind, "logicalcontainers", isNamespaced: true);
        Schema.Add<V2.LogicalProcess>(V2.Dcp.GroupVersion, V2.LogicalProcess.ObjectKind, "logicalprocesses", isNamespaced: true);
        Schema.Add<V2.LogicalContainerExec>(V2.Dcp.GroupVersion, V2.LogicalContainerExec.ObjectKind, "logicalcontainerexecs", isNamespaced: true);
        Schema.Add<V2.ServiceEndpoint>(V2.Dcp.GroupVersion, V2.ServiceEndpoint.ObjectKind, "serviceendpoints", isNamespaced: true);
        Schema.Add<V2.PhysicalContainerVolume>(V2.Dcp.GroupVersion, V2.PhysicalContainerVolume.ObjectKind, "physicalcontainervolumes", isNamespaced: true);
        Schema.Add<V2.LogicalContainerTunnelProxy>(V2.Dcp.GroupVersion, V2.LogicalContainerTunnelProxy.ObjectKind, "logicalcontainertunnelproxies", isNamespaced: true);
        Schema.Add<V2.ProjectProcess>(V2.Dcp.GroupVersion, V2.ProjectProcess.ObjectKind, "projectprocesses", isNamespaced: true);
        Schema.Add<V2.ProjectContainer>(V2.Dcp.GroupVersion, V2.ProjectContainer.ObjectKind, "projectcontainers", isNamespaced: true);
    }
}
