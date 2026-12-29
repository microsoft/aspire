// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;
using k8s.Models;

namespace Aspire.Hosting.Dcp.Model.V2;

internal class ProjectCommonSpec
{
    [JsonPropertyName("rootDirectory")]
    public string RootDirectory { get; set; } = "";

    // Null means true; false permits preparation without starting execution.
    [JsonPropertyName("start")]
    public bool? Start { get; set; }

    [JsonPropertyName("stop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stop { get; set; }
}

internal class ProjectCommonStatus
{
    // Evaluated application inputs for a DAP launch request, not debug adapter configuration.
    [JsonPropertyName("effectiveArgs")]
    public List<string>? EffectiveArgs { get; set; }

    [JsonPropertyName("effectiveEnv")]
    public List<EnvVar>? EffectiveEnv { get; set; }

    [JsonPropertyName("ports")]
    public List<LogicalPortStatus>? Ports { get; set; }

    [JsonPropertyName("debug")]
    public ProjectDebugStatus? Debug { get; set; }

    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    [JsonPropertyName("finishedAt")]
    [JsonConverter(typeof(KubernetesMicroTimeJsonConverter))]
    public DateTime? FinishedAt { get; set; }

    // Only the container's primary adapter supplies this code; ProjectProcess does not own the debuggee.
    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("runtimeLogs")]
    public LogSource? RuntimeLogs { get; set; }

    [JsonPropertyName("sourceDirectory")]
    public string? SourceDirectory { get; set; }

    [JsonPropertyName("conditions")]
    public List<V1Condition>? Conditions { get; set; }
}

internal static class ProjectPhase
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";
    public const string Active = "Active";
    public const string Exited = "Exited";
    public const string Stopping = "Stopping";
    public const string Stopped = "Stopped";
    public const string Unknown = "Unknown";
    public const string Failed = "Failed";
}

internal static class ProjectReason
{
    public const string Preparing = "Preparing";
    public const string Prepared = "Prepared";
    public const string AwaitingStart = "AwaitingStart";
    public const string Completed = "Completed";
    public const string DebugSessionsActive = "DebugSessionsActive";
    public const string Paused = "Paused";
    public const string Stopping = "Stopping";
    public const string Stopped = "Stopped";
    public const string PreparationFailed = "PreparationFailed";
    public const string Missing = "Missing";
    public const string LookupFailed = "LookupFailed";
    public const string DebugAdapterFailed = "DebugAdapterFailed";
}
