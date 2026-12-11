// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.Dcp;

namespace Aspire.Hosting.Tests.Utils;

internal sealed class TestDcpExecutor : IDcpExecutor
{
    private readonly Dictionary<string, IResourceReference> _resources = new(StringComparers.ResourceName);
    private readonly ConcurrentQueue<string> _startedResources = new();
    private readonly ConcurrentQueue<string> _stoppedResources = new();

    /// <summary>
    /// DCP resource names passed to <see cref="StartResourceAsync"/>, in the order they were requested.
    /// </summary>
    /// <remarks>
    /// <c>ApplicationOrchestrator.StartResourceAsync</c> only forwards to the executor when it decides the resource
    /// is not already starting, so this is how a test tells "the start reached DCP" apart from "the start was
    /// swallowed because the snapshot claimed the resource was already on its way up".
    /// </remarks>
    public IReadOnlyCollection<string> StartedResources => _startedResources;

    /// <summary>
    /// Registers a resource so that <see cref="GetResource"/> can resolve it, mimicking a DCP resource that was
    /// created for <paramref name="modelResource"/> under the DCP name <paramref name="dcpResourceName"/>.
    /// </summary>
    public void AddResource(IResource modelResource, string dcpResourceName)
    {
        _resources[dcpResourceName] = new TestResourceReference(modelResource, dcpResourceName);
    }

    public IResourceReference GetResource(string resourceName)
    {
        return _resources.TryGetValue(resourceName, out var resource)
            ? resource
            : throw new InvalidOperationException($"Resource '{resourceName}' not found.");
    }

    public bool TryGetResource(string resourceName, [NotNullWhen(true)] out IResourceReference? resourceReference) =>
        _resources.TryGetValue(resourceName, out resourceReference);

    public Task RunApplicationAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartResourceAsync(IResourceReference resourceReference, CancellationToken cancellationToken)
    {
        _startedResources.Enqueue(resourceReference.DcpResourceName);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Handles <see cref="StopAndWaitForResourceCleanupAsync"/>. Defaults to reporting that the resources were cleaned up.
    /// </summary>
    /// <remarks>
    /// Tests replace it to hold the cleanup open, for example by returning a task they complete later.
    /// </remarks>
    public Func<CancellationToken, Task<bool>> OnStopAndWaitForResourceCleanupAsync { get; set; } = _ => Task.FromResult(true);

    public Task<bool> StopAndWaitForResourceCleanupAsync(CancellationToken cancellationToken) => OnStopAndWaitForResourceCleanupAsync(cancellationToken);

    /// <summary>
    /// DCP resource names passed to <see cref="StopResourceAsync"/>, in the order they were requested.
    /// </summary>
    public IReadOnlyCollection<string> StoppedResources => _stoppedResources;

    /// <summary>
    /// What <see cref="StopResourceAsync"/> reports that DCP did. Defaults to <see cref="DcpStopOutcome.Stopped"/>.
    /// </summary>
    public DcpStopOutcome StopOutcome { get; set; } = DcpStopOutcome.Stopped;

    public Task<DcpStopOutcome> StopResourceAsync(IResourceReference resource, CancellationToken cancellationToken)
    {
        _stoppedResources.Enqueue(resource.DcpResourceName);
        return Task.FromResult(StopOutcome);
    }

    /// <summary>
    /// Handles <see cref="CancelPendingStartAsync"/>. Defaults to reporting that no start of the instance was pending.
    /// </summary>
    public Func<IResourceReference, CancellationToken, Task<PendingStartCancellation>> OnCancelPendingStartAsync { get; set; } =
        (_, _) => Task.FromResult(PendingStartCancellation.None);

    public Task<PendingStartCancellation> CancelPendingStartAsync(IResourceReference resourceReference, CancellationToken cancellationToken) =>
        OnCancelPendingStartAsync(resourceReference, cancellationToken);

    /// <summary>
    /// Whether instances have a DCP object that a Stop can act on. Defaults to <see langword="true"/>.
    /// </summary>
    public bool InstancesHaveDcpObjects { get; set; } = true;

    public bool HasDcpObject(IResourceReference resourceReference) => InstancesHaveDcpObjects;

    private sealed class TestResourceReference(IResource modelResource, string dcpResourceName) : IResourceReference
    {
        public IResource ModelResource { get; } = modelResource;

        public string DcpResourceName { get; } = dcpResourceName;
    }
}
