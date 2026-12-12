// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Dashboard.Otlp.Storage;

/// <summary>
/// The calls between resources that traces recorded in a time window, summarized for each pair of resources.
/// </summary>
public sealed class GetResourceFlowResponse
{
    public required IReadOnlyList<ResourceFlowEdge> Edges { get; init; }

    /// <summary>
    /// Gets a value indicating whether the window had more calls than were summarized. The oldest calls were left out.
    /// </summary>
    public required bool IsTruncated { get; init; }
}

/// <summary>
/// The calls from one resource to another that traces recorded in a time window.
/// </summary>
/// <remarks>
/// A call is either a request that reached another resource's telemetry (a span whose parent belongs to a different
/// resource), or a request to a resource that doesn't send telemetry (an uninstrumented peer such as a database).
/// </remarks>
public sealed class ResourceFlowEdge
{
    public required OtlpResource Source { get; init; }
    public required OtlpResource Target { get; init; }
    public required int CallCount { get; init; }
    public required int ErrorCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether the calls are messages, which the caller doesn't wait for.
    /// </summary>
    public required bool IsAsync { get; init; }

    /// <summary>
    /// Gets how many calls per minute were made over the time the summarized calls cover.
    /// </summary>
    public required double CallsPerMinute { get; init; }

    /// <summary>
    /// Gets the durations of the calls as the caller experienced them: until the response arrived, or for messages how
    /// long the receiver took to process them.
    /// </summary>
    public required TimeSpan AverageDuration { get; init; }
    public required TimeSpan MedianDuration { get; init; }
    public required TimeSpan P95Duration { get; init; }
    public required TimeSpan MaxDuration { get; init; }

    /// <summary>
    /// Gets the UTC start of the latest call.
    /// </summary>
    public required DateTime LastCallTime { get; init; }

    /// <summary>
    /// Gets the trace of the latest call.
    /// </summary>
    public required string LatestTraceId { get; init; }

    /// <summary>
    /// Gets the trace of the latest call that failed, or <see langword="null"/> when none did.
    /// </summary>
    public string? LatestFailedTraceId { get; init; }
}
