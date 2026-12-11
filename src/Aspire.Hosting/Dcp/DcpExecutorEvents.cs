// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Dcp;

internal record ResourceStatus(string? State, DateTime? StartupTimestamp, DateTime? FinishedTimestamp);
internal record OnEndpointsAllocatedContext(CancellationToken CancellationToken, IReadOnlyList<ResourceEndpointsAllocatedEvent> Events);
internal record OnResourceStartingContext(CancellationToken CancellationToken, string ResourceType, IResource Resource, string? DcpResourceName)
{
    /// <summary>
    /// Whether a Stop canceled the start of the given instance before it reached DCP, or null when nothing can cancel it.
    /// For an instance that this start starts, it describes this start: when a stopped replica is started again, the
    /// replicas that start with it here still leave it out of their shared wait. For another instance, it describes
    /// that instance's most recent start, so a stopped sibling stays as the Stop left it.
    /// </summary>
    public Func<string, bool>? IsInstanceStartCanceled { get; init; }
}
internal record OnConnectionStringAvailableContext(CancellationToken CancellationToken, IResource Resource);
internal record OnResourcesPreparedContext(CancellationToken CancellationToken);
internal record OnResourceChangedContext(CancellationToken CancellationToken, string ResourceType, IResource Resource, string DcpResourceName, ResourceStatus Status, string? PreviousState, Func<CustomResourceSnapshot, CustomResourceSnapshot> UpdateSnapshot)
{
    /// <summary>
    /// Whether the change reports what DCP observed for the instance's process or container. Changes that Aspire makes
    /// itself, such as the Starting of a manual start or the NotStarted of a canceled start, aren't observations.
    /// </summary>
    public bool IsOrchestratorObservation { get; init; }

    /// <summary>
    /// Whether the change still applies, checked inside each state update that it makes. For example, a canceled start's
    /// NotStarted doesn't once a newer start of the instance began. Null means that it always applies.
    /// </summary>
    public Func<bool>? IsCurrent { get; init; }
}
internal record OnResourceFailedToStartContext(CancellationToken CancellationToken, string ResourceType, IResource Resource, string? DcpResourceName, string? ErrorMessage = null);

internal sealed class DcpExecutorEvents
{
    private readonly ConcurrentDictionary<Type, Func<object, Task>> _eventSubscriptionListLookup = new();

    public void Subscribe<T>(Func<T, Task> callback) where T : notnull
    {
        var success = _eventSubscriptionListLookup.TryAdd(typeof(T), (obj) => callback((T)obj));
        if (!success)
        {
            throw new InvalidOperationException($"Failed to add subscription for event type {typeof(T)} because a subscription already exists.");
        }
    }

    public async Task PublishAsync<T>(T context) where T : notnull
    {
        if (_eventSubscriptionListLookup.TryGetValue(typeof(T), out var callback))
        {
            await callback(context).ConfigureAwait(false);
        }
    }
}
