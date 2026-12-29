// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;
using k8s.Models;

namespace Aspire.Hosting.Dcp.Model.V2;

internal sealed class LogicalContainerTunnel
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("serverServiceRef")]
    public string ServerServiceRef { get; set; } = "";

    [JsonPropertyName("clientServiceRef")]
    public string ClientServiceRef { get; set; } = "";
}

internal sealed class LogicalContainerTunnelStatus
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("tunnelID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint TunnelId { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("clientProxyAddresses")]
    public List<ServiceAddress>? ClientProxyAddresses { get; set; }

    [JsonPropertyName("timestamp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? Timestamp { get; set; }
}

internal sealed class LogicalContainerTunnelProxySpec
{
    [JsonPropertyName("networkRef")]
    public string NetworkRef { get; set; } = "";

    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; set; }

    // Omission uses DCP's default client base image.
    [JsonPropertyName("baseImage")]
    public string? BaseImage { get; set; }

    [JsonPropertyName("tunnels")]
    public List<LogicalContainerTunnel>? Tunnels { get; set; }
}

internal sealed class LogicalContainerTunnelProxyStatus
{
    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    [JsonPropertyName("physicalContainerRef")]
    public string? PhysicalContainerRef { get; set; }

    [JsonPropertyName("physicalImageRef")]
    public string? PhysicalImageRef { get; set; }

    [JsonPropertyName("containerID")]
    public string? ContainerId { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("pid")]
    public long? Pid { get; set; }

    [JsonPropertyName("tunnelStatuses")]
    public List<LogicalContainerTunnelStatus>? TunnelStatuses { get; set; }

    [JsonPropertyName("tunnelConfigurationVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TunnelConfigurationVersion { get; set; }

    [JsonPropertyName("conditions")]
    public List<V1Condition>? Conditions { get; set; }
}

internal static class LogicalContainerTunnelProxyPhase
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Exited = "Exited";
    public const string Unknown = "Unknown";
    public const string Failed = "Failed";
}

internal static class LogicalContainerTunnelProxyReason
{
    public const string Starting = "Starting";
    public const string Running = "Running";
    public const string Paused = "Paused";
    public const string Stopping = "Stopping";
    public const string Completed = "Completed";
    public const string Stopped = "Stopped";
    public const string FailedToStart = "FailedToStart";
    public const string Missing = "Missing";
    public const string LookupFailed = "LookupFailed";
}

internal static class LogicalContainerTunnelState
{
    public const string Ready = "Ready";
    public const string NotReady = "NotReady";
    public const string Failed = "Failed";
}

internal sealed class LogicalContainerTunnelProxy(LogicalContainerTunnelProxySpec spec)
    : CustomResource<LogicalContainerTunnelProxySpec, LogicalContainerTunnelProxyStatus>(spec), IKubernetesStaticMetadata
{
    public static string ObjectKind => "LogicalContainerTunnelProxy";

    public static LogicalContainerTunnelProxy Create(string name, string namespaceName, string networkRef)
    {
        return new(new() { NetworkRef = networkRef })
        {
            Kind = ObjectKind,
            ApiVersion = Dcp.GroupVersion.ToString(),
            Metadata = new() { Name = name, NamespaceProperty = namespaceName }
        };
    }
}
