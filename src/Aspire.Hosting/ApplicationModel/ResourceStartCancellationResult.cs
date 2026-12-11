// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// What <see cref="ResourceCommandService.CancelPendingStartAsync(string, CancellationToken)"/> found for a resource
/// instance.
/// </summary>
/// <remarks>
/// This is an experimental feature and may change in future releases.
/// </remarks>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public enum ResourceStartCancellationStatus
{
    /// <summary>
    /// A start of the instance was canceled before the instance was launched, for example while it waited for its
    /// dependencies. The instance is <see cref="KnownResourceStates.NotStarted"/>, unless a start of it that began after
    /// the cancellation determines its state.
    /// </summary>
    Canceled,

    /// <summary>
    /// No start of the instance was pending, and the instance has nothing that could run, so there's nothing to stop.
    /// </summary>
    NotStarted,

    /// <summary>
    /// The instance was launched, or its start can no longer be canceled, or it has something that may run although no
    /// start of it was launched, such as a persistent container that was already running. Stopping the instance stops
    /// whatever runs.
    /// </summary>
    Started,

    /// <summary>
    /// The start of the instance can no longer be canceled, and it's waiting for the values of the parameters in
    /// <see cref="ResourceStartCancellationResult.UnresolvedParameters"/>. The instance starts once they're set; stopping
    /// it before then would wait for them.
    /// </summary>
    WaitingForParameters,
}

/// <summary>
/// The result of <see cref="ResourceCommandService.CancelPendingStartAsync(string, CancellationToken)"/>.
/// </summary>
/// <remarks>
/// This is an experimental feature and may change in future releases.
/// </remarks>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class ResourceStartCancellationResult
{
    private ResourceStartCancellationResult(ResourceStartCancellationStatus status, IReadOnlyList<string> unresolvedParameters)
    {
        Status = status;
        UnresolvedParameters = unresolvedParameters;
    }

    /// <summary>
    /// Gets what the cancellation found.
    /// </summary>
    public ResourceStartCancellationStatus Status { get; }

    /// <summary>
    /// Gets the names of the parameters whose values the start waits for when <see cref="Status"/> is
    /// <see cref="ResourceStartCancellationStatus.WaitingForParameters"/>; otherwise, an empty list.
    /// </summary>
    public IReadOnlyList<string> UnresolvedParameters { get; }

    internal static ResourceStartCancellationResult Canceled { get; } = new(ResourceStartCancellationStatus.Canceled, []);

    internal static ResourceStartCancellationResult NotStarted { get; } = new(ResourceStartCancellationStatus.NotStarted, []);

    internal static ResourceStartCancellationResult Started { get; } = new(ResourceStartCancellationStatus.Started, []);

    internal static ResourceStartCancellationResult WaitingForParameters(IReadOnlyList<string> unresolvedParameters) =>
        new(ResourceStartCancellationStatus.WaitingForParameters, unresolvedParameters);
}
