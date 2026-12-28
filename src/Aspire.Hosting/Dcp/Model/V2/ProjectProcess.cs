// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;

namespace Aspire.Hosting.Dcp.Model.V2;

internal sealed class ProjectProcessTemplate : LogicalProcessConfig
{
    [JsonPropertyName("ports")]
    public List<LogicalProcessPort>? Ports { get; set; }
}

internal sealed class ProjectProcessSpec : ProjectCommonSpec
{
    [JsonPropertyName("process")]
    public ProjectProcessTemplate Process { get; set; } = new();

    [JsonPropertyName("debugAdapter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DebugAdapterConfig? DebugAdapter { get; set; }
}

internal sealed class ProjectProcessStatus : ProjectCommonStatus
{
}

internal sealed class ProjectProcess(ProjectProcessSpec spec) : CustomResource<ProjectProcessSpec, ProjectProcessStatus>(spec), IKubernetesStaticMetadata
{
    public static string ObjectKind => "ProjectProcess";

    public static ProjectProcess Create(string name, string namespaceName, string rootDirectory)
    {
        return new(new() { RootDirectory = rootDirectory })
        {
            Kind = ObjectKind,
            ApiVersion = Dcp.GroupVersion.ToString(),
            Metadata = new() { Name = name, NamespaceProperty = namespaceName }
        };
    }
}
