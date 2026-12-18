// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;
using Aspire.Shared;

namespace Aspire.Hosting.Dcp;

internal interface IDcpDependencyCheckService
{
    Task<DcpInfo?> GetDcpInfoAsync(bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates the DCP installation and version without probing the container runtime.
    /// The returned <see cref="DcpInfo.Containers"/> is only populated if a full <see cref="GetDcpInfoAsync"/> check already succeeded.
    /// </summary>
    Task<DcpInfo?> GetDcpVersionAsync(CancellationToken cancellationToken = default) => GetDcpInfoAsync(cancellationToken: cancellationToken);

    /// <summary>
    /// Gets the DCP information fetched so far, or <see langword="null"/> before the first fetch completes. Never runs
    /// DCP or waits, so callers on latency-sensitive paths can read the runtime orchestration already selected.
    /// </summary>
    DcpInfo? CachedDcpInfo { get; }
}

internal sealed class DcpInfo
{
    [JsonPropertyName("version")]
    public string? VersionString { get; set; }

    [JsonPropertyName("containers")]
    public DcpContainersInfo? Containers { get; set; }

    [JsonIgnore]
    public Version? Version { get; set; }
}

internal sealed class DcpContainersInfo
{
    [JsonPropertyName("runtime")]
    public string? Runtime { get; set; }

    [JsonPropertyName("installed")]
    public bool Installed { get; set; } = false;

    [JsonPropertyName("running")]
    public bool Running { get; set; } = false;

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("hostName")]
    public string? HostName { get; set; }

    // When DCP cannot query the container runtime (for example, the runtime CLI times out), it reports
    // an empty runtime and host name. Treat an empty host name like a missing one so containers still
    // get a usable host address instead of a URL with no host.
    internal string ContainerHostName =>
        !string.IsNullOrEmpty(HostName) ? HostName : Runtime switch
        {
            KnownContainerRuntimes.Podman => "host.containers.internal",
            _ => "host.docker.internal",
        };
}
