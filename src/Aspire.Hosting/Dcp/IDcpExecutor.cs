// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.Dcp;

internal interface IDcpExecutor
{
    Task RunApplicationAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops the application and waits until DCP reports that its resources were cleaned up.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when DCP confirmed the cleanup; <see langword="false"/> when the cleanup could not be
    /// confirmed, for example because a stop was already in progress or the wait was canceled.
    /// </returns>
    Task<bool> StopAndWaitForResourceCleanupAsync(CancellationToken cancellationToken);

    IResourceReference GetResource(string resourceName);

    /// <summary>Gets a DCP resource instance by its DCP name.</summary>
    /// <returns><see langword="false"/> if no instance has the name, for example because Aspire doesn't run the resource.</returns>
    bool TryGetResource(string resourceName, [NotNullWhen(true)] out IResourceReference? resourceReference);

    Task StartResourceAsync(IResourceReference resourceReference, CancellationToken cancellationToken);

    /// <summary>Stops the instance's DCP object.</summary>
    Task<DcpStopOutcome> StopResourceAsync(IResourceReference resourceReference, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels the starts of an instance that haven't reached DCP (see <see cref="PendingStartRegistry"/>), and waits
    /// until the canceled starts have ended.
    /// </summary>
    /// <exception cref="TimeoutException">A canceled start didn't end in time.</exception>
    Task<PendingStartCancellation> CancelPendingStartAsync(IResourceReference resourceReference, CancellationToken cancellationToken);

    /// <summary>Whether the instance has a DCP object, which a Stop can act on.</summary>
    bool HasDcpObject(IResourceReference resourceReference);
}

/// <summary>What stopping an instance's DCP object did; see <see cref="IDcpExecutor.StopResourceAsync"/>.</summary>
internal enum DcpStopOutcome
{
    /// <summary>The instance had no DCP object to stop.</summary>
    NotFound,

    /// <summary>DCP stopped what ran for the instance.</summary>
    Stopped,

    /// <summary>
    /// The object was created without starting the instance, and DCP had launched nothing for it when it was stopped. If
    /// DCP then finds a workload for it that is already running, such as a persistent container, DCP stops that workload
    /// (see <see cref="DcpModelUtilities.IsStoppedBeforeLaunch(Model.Container)"/>), and the resource watcher records it
    /// in the resource's log.
    /// </summary>
    StoppedBeforeLaunch,
}
