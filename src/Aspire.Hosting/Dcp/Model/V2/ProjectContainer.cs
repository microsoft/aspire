// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;

namespace Aspire.Hosting.Dcp.Model.V2;

internal sealed class ProjectContainerTemplate : LogicalContainerConfig
{
    [JsonPropertyName("ports")]
    public List<LogicalContainerPort>? Ports { get; set; }
}

internal sealed class ProjectContainerSpec : ProjectCommonSpec
{
    [JsonPropertyName("container")]
    public ProjectContainerTemplate Container { get; set; } = new();

    [JsonPropertyName("debugAdapter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ContainerDebugAdapterConfig? DebugAdapter { get; set; }

    [JsonPropertyName("source")]
    public ProjectContainerSource? Source { get; set; }
}

internal sealed class ProjectContainerSource
{
    [JsonPropertyName("containerDirectory")]
    public string ContainerDirectory { get; set; } = "";

    [JsonPropertyName("bind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bind { get; set; }

    [JsonPropertyName("readOnly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadOnly { get; set; }
}

internal sealed class ProjectContainerStatus : ProjectCommonStatus
{
    [JsonPropertyName("physicalContainerRef")]
    public string? PhysicalContainerRef { get; set; }

    [JsonPropertyName("containerRuntime")]
    public string? ContainerRuntime { get; set; }

    [JsonPropertyName("debugAdapterPort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DebugAdapterPort { get; set; }

    [JsonPropertyName("debugAdapterAddress")]
    public string? DebugAdapterAddress { get; set; }

    [JsonPropertyName("imageRef")]
    public string? ImageRef { get; set; }

    [JsonPropertyName("containerID")]
    public string? ContainerId { get; set; }

    [JsonPropertyName("containerName")]
    public string? ContainerName { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("createdAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? CreatedAt { get; set; }

    [JsonPropertyName("startedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? StartedAt { get; set; }

    [JsonPropertyName("portMappings")]
    public List<PhysicalContainerPortMapping>? PortMappings { get; set; }

    [JsonPropertyName("startupLogs")]
    public LogSource? StartupLogs { get; set; }
}

internal sealed class ProjectContainer(ProjectContainerSpec spec) : CustomResource<ProjectContainerSpec, ProjectContainerStatus>(spec), IKubernetesStaticMetadata
{
    public static string ObjectKind => "ProjectContainer";

    public static ProjectContainer Create(string name, string namespaceName, string rootDirectory)
    {
        return new(new() { RootDirectory = rootDirectory })
        {
            Kind = ObjectKind,
            ApiVersion = Dcp.GroupVersion.ToString(),
            Metadata = new() { Name = name, NamespaceProperty = namespaceName }
        };
    }
}
