// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Orchestrator;

/// <summary>What a Stop of a resource instance did.</summary>
internal enum ResourceStopStatus
{
    /// <summary>DCP stopped what ran for the instance, such as what its start launched.</summary>
    Stopped,

    /// <summary>The instance's start was canceled before it reached DCP, so the instance didn't start.</summary>
    StartCanceled,

    /// <summary>The instance wasn't running and no start of it was pending, so there was nothing to stop.</summary>
    /// <remarks>
    /// For an explicit-start persistent resource this is what DCP reported when the Stop reached it. DCP can find a
    /// workload for the resource shortly afterwards, such as a container that an earlier run of the AppHost left
    /// running. DCP stops that workload too, and the resource's log says so.
    /// </remarks>
    NotRunning,

    /// <summary>
    /// The instance's start can't be canceled anymore, and it's waiting for parameter values, so the Stop didn't wait
    /// for them. The instance starts once they're set.
    /// </summary>
    WaitingForParameters,
}

/// <summary>The result of a Stop of a resource instance.</summary>
/// <param name="Status">What the Stop did.</param>
/// <param name="UnresolvedParameters">
/// The parameters whose values the instance's start waits for, when <paramref name="Status"/> is
/// <see cref="ResourceStopStatus.WaitingForParameters"/>.
/// </param>
internal sealed record ResourceStopResult(ResourceStopStatus Status, IReadOnlyList<string> UnresolvedParameters)
{
    public static ResourceStopResult Stopped { get; } = new(ResourceStopStatus.Stopped, []);

    public static ResourceStopResult StartCanceled { get; } = new(ResourceStopStatus.StartCanceled, []);

    public static ResourceStopResult NotRunning { get; } = new(ResourceStopStatus.NotRunning, []);

    public static ResourceStopResult WaitingForParameters(IReadOnlyList<string> unresolvedParameters) =>
        new(ResourceStopStatus.WaitingForParameters, unresolvedParameters);
}
