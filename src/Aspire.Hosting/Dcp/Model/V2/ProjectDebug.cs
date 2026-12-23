// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;
using k8s.Models;

namespace Aspire.Hosting.Dcp.Model.V2;

internal class DebugAdapterConfig
{
    [JsonPropertyName("directory")]
    public string Directory { get; set; } = "";

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = [];

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("env")]
    public List<EnvVar>? Env { get; set; }

    // Kubernetes metav1.Duration uses Go strings such as "1m30.5s", not the Kubernetes client's
    // ISO-8601 TimeSpan converter. Preserve the wire value, including sub-tick precision.
    // Omitted or "0s" uses DCP's host/container setup timeout, not a debug-session lifetime limit.
    [JsonPropertyName("connectionTimeout")]
    public string? ConnectionTimeout { get; set; }
}

internal sealed class ContainerDebugAdapterConfig : DebugAdapterConfig
{
    [JsonPropertyName("containerDirectory")]
    public string? ContainerDirectory { get; set; }

    [JsonPropertyName("executableFiles")]
    public List<string>? ExecutableFiles { get; set; }

    [JsonPropertyName("defaultOwner")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DefaultOwner { get; set; }

    [JsonPropertyName("defaultGroup")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DefaultGroup { get; set; }

    [JsonPropertyName("umask")]
    public uint? Umask { get; set; }

    [JsonPropertyName("tcp")]
    public DebugAdapterTCPConfig? Tcp { get; set; }

    [JsonPropertyName("captureOutput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureOutput { get; set; }
}

internal sealed class DebugAdapterTCPConfig
{
    [JsonPropertyName("port")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Port { get; set; }
}

internal static class DebugAdapterMode
{
    public const string Stdio = "stdio";
    public const string TCPConnect = "tcp-connect";
    public const string TCPConnectShared = "tcp-connect-shared";
    public const string TCPCallback = "tcp-callback";
}

// Query options for the debug subresource, not a persisted resource or a DAP launch payload.
internal sealed class ProjectDebugOptions : CustomResource
{
    public const string SubResourceName = "debug";

    [JsonPropertyName("clientSessionID")]
    public string? ClientSessionId { get; set; }
}

internal sealed class ProjectDebugStatus
{
    [JsonPropertyName("executions")]
    public List<ProjectDebugExecutionStatus>? Executions { get; set; }

    [JsonPropertyName("sessions")]
    public List<ProjectDebugSessionStatus>? Sessions { get; set; }

    [JsonPropertyName("clientSessions")]
    public List<ProjectDebugClientSessionStatus>? ClientSessions { get; set; }
}

internal sealed class ProjectDebugClientSessionStatus
{
    // The empty string identifies the default client session group.
    [JsonPropertyName("clientSessionID")]
    public string ClientSessionId { get; set; } = "";

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("finishedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? FinishedAt { get; set; }
}

internal sealed class ProjectDebugExecutionStatus
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("primary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Primary { get; set; }

    [JsonPropertyName("pid")]
    public long? Pid { get; set; }

    [JsonPropertyName("identityTimestamp")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? IdentityTimestamp { get; set; }

    [JsonPropertyName("finishedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? FinishedAt { get; set; }

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("conditions")]
    public List<V1Condition>? Conditions { get; set; }
}

internal sealed class ProjectDebugSessionStatus
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("clientSessionID")]
    public string? ClientSessionId { get; set; }

    [JsonPropertyName("executionID")]
    public string? ExecutionId { get; set; }

    [JsonPropertyName("progress")]
    public ProjectDebugSessionProgress? Progress { get; set; }

    [JsonPropertyName("processes")]
    public List<ProjectDebugProcessStatus>? Processes { get; set; }

    [JsonPropertyName("processTrackingUnconfirmed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProcessTrackingUnconfirmed { get; set; }

    [JsonPropertyName("processTrackingMessage")]
    public string? ProcessTrackingMessage { get; set; }

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("finishedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? FinishedAt { get; set; }

    [JsonPropertyName("conditions")]
    public List<V1Condition>? Conditions { get; set; }
}

internal sealed class ProjectDebugSessionProgress
{
    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("streamsConnected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamsConnected { get; set; }

    [JsonPropertyName("initializeRequested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InitializeRequested { get; set; }

    [JsonPropertyName("launchRequested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LaunchRequested { get; set; }

    [JsonPropertyName("launchSucceeded")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LaunchSucceeded { get; set; }

    [JsonPropertyName("attachRequested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AttachRequested { get; set; }

    [JsonPropertyName("attachSucceeded")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AttachSucceeded { get; set; }

    [JsonPropertyName("adapterInitialized")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdapterInitialized { get; set; }

    [JsonPropertyName("processReported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProcessReported { get; set; }

    [JsonPropertyName("clientTerminating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClientTerminating { get; set; }

    [JsonPropertyName("adapterTerminating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdapterTerminating { get; set; }

    [JsonPropertyName("resourceTerminating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ResourceTerminating { get; set; }

    [JsonPropertyName("debuggeeExited")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DebuggeeExited { get; set; }

    [JsonPropertyName("debuggeeExitCode")]
    public int? DebuggeeExitCode { get; set; }

    [JsonPropertyName("clientDisconnected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClientDisconnected { get; set; }

    [JsonPropertyName("adapterDisconnected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdapterDisconnected { get; set; }

    [JsonPropertyName("clientDisconnectMessage")]
    public string? ClientDisconnectMessage { get; set; }

    [JsonPropertyName("adapterDisconnectMessage")]
    public string? AdapterDisconnectMessage { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal sealed class ProjectDebugProcessStatus
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("pid")]
    public long? Pid { get; set; }

    [JsonPropertyName("attached")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Attached { get; set; }

    [JsonPropertyName("containerID")]
    public string? ContainerId { get; set; }

    [JsonPropertyName("identityTimestamp")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? IdentityTimestamp { get; set; }

    [JsonPropertyName("trackingError")]
    public string? TrackingError { get; set; }

    [JsonPropertyName("observation")]
    public ProjectDebugProcessObservation? Observation { get; set; }
}

internal sealed class ProjectDebugProcessObservation
{
    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    [JsonPropertyName("finishedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? FinishedAt { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal static class ProjectDebugPhase
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Exited = "Exited";
    public const string Failed = "Failed";
}

internal static class ProjectDebugConnectionPhase
{
    public const string Connected = "Connected";
    public const string Terminating = "Terminating";
    public const string Disconnected = "Disconnected";
}

internal static class ProjectDebugProcessPhase
{
    public const string Unknown = "Unknown";
    public const string Running = "Running";
    public const string Exited = "Exited";
}
