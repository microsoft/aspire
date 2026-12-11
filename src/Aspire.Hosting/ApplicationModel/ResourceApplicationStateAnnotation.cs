// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Supplies the state that Aspire publishes for each instance of a resource whose running process or container hosts
/// an application that reports its own state, instead of the state of the process or container itself.
/// </summary>
/// <remarks>
/// <para>
/// Aspire calls the callback of the last annotation of this type on every update of a resource instance, after the
/// update and the display of missing parameter values are applied, and publishes the returned state. Aspire's own
/// states always take precedence, and the callback isn't called for them: <see cref="KnownResourceStates.NotStarted"/>,
/// <see cref="KnownResourceStates.Waiting"/>, <see cref="KnownResourceStates.UnresolvedParameters"/>, and
/// <see cref="KnownResourceStates.Hidden"/>, which the callback can't report, and the
/// <see cref="KnownResourceStates.Starting"/>, <see cref="KnownResourceStates.Building"/>, and
/// <see cref="KnownResourceStates.FailedToStart"/> states that Aspire publishes for a start, a rebuild, or a failed
/// start. Aspire's <see cref="KnownResourceStates.Starting"/> and <see cref="KnownResourceStates.Building"/> last until
/// the next state that Aspire observes for the process or container. Its
/// <see cref="KnownResourceStates.FailedToStart"/> lasts until the instance starts again, or until Aspire observes that
/// the process or container was launched anyway, for example because the start failed after the container was created.
/// </para>
/// <para>
/// Otherwise, the returned state replaces the published state and its style, the exit code, the start and stop
/// timestamps, and the process ID property. When the callback returns <see langword="null"/>, Aspire publishes the
/// state that it last observed for the process or container. When the callback throws, or returns one of the states
/// that it can't report, Aspire publishes that observed state instead and logs one warning for the instance.
/// </para>
/// <para>
/// Readers of the published state, such as <c>WaitFor</c>, health checks, and the dashboard, follow the returned state,
/// so the callback is responsible for its accuracy. The URLs of the resource are active only while the published state
/// is <see cref="KnownResourceStates.Running"/>. Because the built-in Start, Stop, Restart, and Rebuild commands decide
/// from the published state, a resource with this annotation must replace each of them that Aspire adds by using
/// <see cref="ResourceLifecycleCommandOverrideAnnotation"/>; otherwise the application fails to start.
/// </para>
/// <para>
/// The callback runs synchronously under the lock that serializes the instance's updates. It must not block, publish
/// updates, or change the application model.
/// </para>
/// <para>
/// This is an experimental feature and may change in future releases.
/// </para>
/// </remarks>
/// <param name="getApplicationState">
/// The callback that returns the application's state for an instance, or <see langword="null"/> to publish the state
/// of the process or container.
/// </param>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class ResourceApplicationStateAnnotation(
    Func<ResourceApplicationStateContext, ResourceApplicationState?> getApplicationState) : IResourceAnnotation
{
    /// <summary>
    /// Gets the callback that returns the application's state for an instance of the resource.
    /// </summary>
    public Func<ResourceApplicationStateContext, ResourceApplicationState?> GetApplicationState { get; } =
        getApplicationState ?? throw new ArgumentNullException(nameof(getApplicationState));
}

/// <summary>
/// Provides the information that a <see cref="ResourceApplicationStateAnnotation"/> callback uses to report the state
/// of a resource instance.
/// </summary>
/// <remarks>
/// This is an experimental feature and may change in future releases.
/// </remarks>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class ResourceApplicationStateContext
{
    /// <summary>
    /// Gets the identifier of the resource instance, as reported by <see cref="ResourceEvent.ResourceId"/>.
    /// </summary>
    public required string ResourceInstanceId { get; init; }

    /// <summary>
    /// Gets the state that Aspire last observed for the instance's process or container, or <see langword="null"/>
    /// before Aspire has observed it.
    /// </summary>
    public required ResourceApplicationState? OrchestratorState { get; init; }

    /// <summary>
    /// Gets the snapshot that Aspire publishes for the instance unless the callback returns a state.
    /// </summary>
    public required CustomResourceSnapshot Snapshot { get; init; }
}

/// <summary>
/// Describes the state of a resource instance: the state with its style, the exit code, the start and stop timestamps,
/// and the process ID.
/// </summary>
/// <remarks>
/// This is an experimental feature and may change in future releases.
/// </remarks>
/// <param name="State">The state and its style, using the values of <see cref="KnownResourceStates"/> or a custom state.</param>
[Experimental("ASPIRERESOURCELIFECYCLE001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed record ResourceApplicationState(ResourceStateSnapshot State)
{
    /// <summary>
    /// Gets the exit code, or <see langword="null"/> if the instance hasn't exited.
    /// </summary>
    public int? ExitCode { get; init; }

    /// <summary>
    /// Gets the time, in UTC, when the instance started, if known.
    /// </summary>
    public DateTime? StartTimeStamp { get; init; }

    /// <summary>
    /// Gets the time, in UTC, when the instance stopped, if known.
    /// </summary>
    public DateTime? StopTimeStamp { get; init; }

    /// <summary>
    /// Gets the ID of the process that hosts the instance, if known.
    /// </summary>
    public int? ProcessId { get; init; }
}
