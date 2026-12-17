// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Otlp.Storage;

/// <summary>
/// Selects the calls between resources that traces recorded in a time window.
/// </summary>
public sealed class GetResourceFlowRequest
{
    /// <summary>
    /// Gets the exact resource identities allowed at both ends of a call. An empty list matches no calls.
    /// </summary>
    public required IReadOnlyList<ResourceKey> ResourceKeys { get; init; }

    /// <summary>
    /// Gets the inclusive UTC start of the window.
    /// </summary>
    public required DateTime StartTime { get; init; }

    /// <summary>
    /// Gets the exclusive UTC end of the window.
    /// </summary>
    public required DateTime EndTime { get; init; }

    /// <summary>
    /// Gets the maximum number of matching calls to summarize. The newest calls are kept first.
    /// </summary>
    public required int MaxCallCount { get; init; }

    /// <summary>
    /// Gets the ID of the only trace whose calls are summarized, or <see langword="null"/> for the calls of every trace
    /// in the window.
    /// </summary>
    public string? TraceId { get; init; }
}
