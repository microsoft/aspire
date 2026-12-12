// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Orchestrator;

internal sealed class SliceService(
    IConfiguration configuration,
    DistributedApplicationExecutionContext executionContext,
    SliceMetadataService metadata,
    ILogger<SliceService> logger)
{
    private readonly Dictionary<IResource, ExplicitStartupAnnotation> _selectionAnnotations =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IResource, SliceBlockAnnotation> _blockAnnotations =
        new(ReferenceEqualityComparer.Instance);

    public void Configure(DistributedApplicationModel model)
    {
        if (executionContext.IsPublishMode)
        {
            return;
        }

        var selection = SliceMembership.Resolve(model, configuration);
        metadata.ValidateBuildSelection(selection, HasUserExplicitStart);
        ClearSelectionAnnotations();
        ClearBlockAnnotations();
        // Keep user-requested explicit start distinct from the annotation applied by selection.
        metadata.CaptureSelection(model.Resources, selection);

        if (selection.Name is null && selection.Tag is null)
        {
            return;
        }

        foreach (var resource in model.Resources)
        {
            if (resource is not SliceDefinitionResource &&
                !resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>() &&
                !resource.HasAnnotationOfType<ExplicitStartupAnnotation>() &&
                !selection.Members.Contains(resource))
            {
                var annotation = new ExplicitStartupAnnotation();
                resource.Annotations.Add(annotation);
                _selectionAnnotations.Add(resource, annotation);
            }
        }

        AddSliceBlockAnnotations(model.Resources, selection.Members);
        WarnAboutExcludedReferences(model.Resources, selection.Members);
    }

    private void ClearSelectionAnnotations()
    {
        foreach (var (resource, annotation) in _selectionAnnotations)
        {
            resource.Annotations.Remove(annotation);
        }

        _selectionAnnotations.Clear();
    }

    private bool HasUserExplicitStart(IResource resource)
    {
        _selectionAnnotations.TryGetValue(resource, out var selectionAnnotation);
        return resource.Annotations.OfType<ExplicitStartupAnnotation>()
            .Any(annotation => !ReferenceEquals(annotation, selectionAnnotation));
    }

    private void ClearBlockAnnotations()
    {
        foreach (var (resource, annotation) in _blockAnnotations)
        {
            resource.Annotations.Remove(annotation);
        }

        _blockAnnotations.Clear();
    }

    private void AddSliceBlockAnnotations(IEnumerable<IResource> resources, IReadOnlySet<IResource> members)
    {
        var modelResources = resources.ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
        var blockedResources = resources
            .Where(IsLocalExecutionResource)
            .Where(resource => resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))
            .Select(resource => (Resource: resource, Blockers: FindSliceBlockers(resource, members, modelResources)))
            .Where(item => item.Blockers.Count > 0)
            .ToArray();

        foreach (var (resource, blockers) in blockedResources)
        {
            var annotation = new SliceBlockAnnotation(blockers, (isPending, isBlockerEndpoint) =>
                FindSliceBlockers(resource, members, modelResources, isPending, isBlockerEndpoint));
            resource.Annotations.Add(annotation);
            _blockAnnotations.Add(resource, annotation);
        }
    }

    private void WarnAboutExcludedReferences(IEnumerable<IResource> resources, IReadOnlySet<IResource> members)
    {
        var localResources = resources.Where(IsLocalExecutionResource).ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
        foreach (var resource in localResources.Where(resource => !resource.HasAnnotationOfType<ExplicitStartupAnnotation>() &&
            (resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))))
        {
            var warnedOwners = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
            foreach (var reference in resource.Annotations.OfType<ResourceRelationshipAnnotation>().Where(r => r.Type == KnownRelationshipTypes.Reference))
            {
                var owner = GetLifetimeChain(reference.Resource)[^1];
                if (localResources.Contains(owner) && IsExcluded(owner, members) &&
                    !DependsOnByWait(resource, owner) && !DependsOnByWait(resource, reference.Resource) && warnedOwners.Add(owner))
                {
                    logger.LogWarning("Resource '{Resource}' references '{ReferencedResource}', but '{ExcludedResource}' is outside the selected slice. Add it to the slice or run 'aspire resource {ExcludedResource} start' before connecting.",
                        resource.Name, reference.Resource.Name, owner.Name, owner.Name);
                }
            }
        }
    }

    private static bool IsExcluded(IResource resource, IReadOnlySet<IResource> members) =>
        !members.Contains(resource) && !resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>();

    private static bool DependsOnByWait(IResource resource, IResource dependency)
    {
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IResource>();
        pending.Push(resource);
        while (pending.TryPop(out var current))
        {
            if (ReferenceEquals(current, dependency))
            {
                return true;
            }

            if (visited.Add(current))
            {
                foreach (var wait in current.Annotations.OfType<WaitAnnotation>().Where(wait => wait.Resource is not IResourceWithoutLifetime))
                {
                    pending.Push(wait.Resource);
                }
            }
        }

        return false;
    }

    private List<SliceBlocker> FindSliceBlockers(
        IResource root,
        IReadOnlySet<IResource> members,
        IReadOnlySet<IResource> modelResources,
        Func<IResource, IResource, WaitType, bool>? isPending = null,
        Func<IResource, bool>? isBlockerEndpoint = null)
    {
        var blockers = new List<SliceBlocker>();
        var pending = new Queue<(IResource Resource, IReadOnlyList<SliceBlockerHop> Hops, IResource? FirstHop)>();
        var visitedByFirstHop = new Dictionary<IResource, HashSet<IResource>>(ReferenceEqualityComparer.Instance);
        pending.Enqueue((root, [new SliceBlockerHop(root, null)], null));

        while (pending.TryDequeue(out var item))
        {
            foreach (var edge in GetDependencies(item.Resource))
            {
                const DependencyKind waitKinds = DependencyKind.Wait | DependencyKind.HealthWait | DependencyKind.CompletionWait;
                var kind = edge.Kind;
                if (isPending is not null)
                {
                    if ((kind & DependencyKind.Wait) != 0 && !isPending(item.Resource, edge.Target, WaitType.WaitUntilStarted))
                    {
                        kind &= ~DependencyKind.Wait;
                    }
                    if ((kind & DependencyKind.HealthWait) != 0 && !isPending(item.Resource, edge.Target, WaitType.WaitUntilHealthy))
                    {
                        kind &= ~DependencyKind.HealthWait;
                    }
                    if ((kind & DependencyKind.CompletionWait) != 0 && !isPending(item.Resource, edge.Target, WaitType.WaitForCompletion))
                    {
                        kind &= ~DependencyKind.CompletionWait;
                    }
                }
                if (kind == 0 || (item.FirstHop is null && (kind & waitKinds) == 0))
                {
                    continue;
                }

                var firstHop = item.FirstHop ?? edge.Target;
                if (!visitedByFirstHop.TryGetValue(firstHop, out var visited))
                {
                    visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { root };
                    visitedByFirstHop.Add(firstHop, visited);
                }

                var lifetimeChain = GetLifetimeChain(edge.Target);
                var lifetimeOwner = lifetimeChain[^1];
                IReadOnlyList<SliceBlockerHop> hops = [.. item.Hops, new SliceBlockerHop(edge.Target, DescribeDependencyKind(kind))];
                var excluded = IsExcluded(lifetimeOwner, members);
                if (!ReferenceEquals(lifetimeOwner, root) && IsLocalExecutionResource(lifetimeOwner) &&
                    (excluded || HasUserExplicitStart(lifetimeOwner)) && (isBlockerEndpoint?.Invoke(lifetimeOwner) ?? true))
                {
                    var blocker = new SliceBlocker(lifetimeOwner, excluded,
                        [.. hops, .. lifetimeChain.Skip(1).Select(owner => new SliceBlockerHop(owner, "lifetime owner"))], firstHop);

                    if (!modelResources.Contains(lifetimeOwner))
                    {
                        throw new DistributedApplicationException(
                            $"The slice dependency path '{blocker.Path}' requires '{lifetimeOwner.Name}', which is not registered in the application model.");
                    }

                    if (!ReferenceEquals(firstHop, lifetimeOwner))
                    {
                        if (DependsOnByWait(lifetimeOwner, root))
                        {
                            if (isPending is null)
                            {
                                logger.LogWarning("Skipping a transitive slice blocker that already waits for '{Resource}': {Path}.",
                                    root.Name, blocker.Path);
                            }
                            continue;
                        }
                    }

                    // Keep the shortest path for each first hop so another authored wait
                    // can still report this blocker after the first path is no longer waiting.
                    if (!blockers.Any(existing => ReferenceEquals(existing.Resource, lifetimeOwner) && ReferenceEquals(existing.FirstHop, firstHop)))
                    {
                        blockers.Add(blocker);
                    }

                    continue;
                }

                if (visited.Add(edge.Target))
                {
                    pending.Enqueue((edge.Target, hops, firstHop));
                }
            }
        }

        return blockers;
    }

    private static List<DependencyEdge> GetDependencies(IResource current)
    {
        var dependencies = new List<DependencyEdge>();

        void Add(IResource target, DependencyKind kind)
        {
            var index = dependencies.FindIndex(edge => ReferenceEquals(edge.Target, target));
            if (index < 0)
            {
                dependencies.Add(new DependencyEdge(target, kind));
            }
            else
            {
                dependencies[index] = dependencies[index] with { Kind = dependencies[index].Kind | kind };
            }
        }

        // References only wire configuration. Only authored waits hold a resource in Waiting.
        // ResourceNotificationService ignores waits on resources without a lifetime.
        // WaitFor and WaitForStart can also record a separate wait on the parent.
        foreach (var annotation in current.Annotations.OfType<WaitAnnotation>())
        {
            if (annotation.Resource is not IResourceWithoutLifetime)
            {
                Add(annotation.Resource, annotation.WaitType switch
                {
                    WaitType.WaitUntilHealthy => DependencyKind.HealthWait,
                    WaitType.WaitForCompletion => DependencyKind.CompletionWait,
                    _ => DependencyKind.Wait
                });
            }
        }

        foreach (var annotation in current.Annotations.OfType<ConnectionStringRedirectAnnotation>())
        {
            Add(annotation.Resource, DependencyKind.Redirect);
        }

        if (!ApplicationOrchestrator.ResourceHasOwnLifetime(current) && current is IResourceWithParent child)
        {
            Add(child.Parent, DependencyKind.LifetimeOwner);
        }

        return dependencies;
    }

    private static string DescribeDependencyKind(DependencyKind kind)
    {
        var parts = new List<string>();
        if (kind.HasFlag(DependencyKind.Wait))
        {
            parts.Add("wait");
        }
        if (kind.HasFlag(DependencyKind.HealthWait))
        {
            parts.Add("health wait");
        }
        if (kind.HasFlag(DependencyKind.CompletionWait))
        {
            parts.Add("wait-for-completion");
        }
        if (kind.HasFlag(DependencyKind.Redirect))
        {
            parts.Add("redirect");
        }
        if (kind.HasFlag(DependencyKind.LifetimeOwner))
        {
            parts.Add("lifetime owner");
        }

        return string.Join("/", parts);
    }

    private static List<IResource> GetLifetimeChain(IResource resource)
    {
        // Only passive children share their parent's lifetime. Executable children have
        // their own lifetime even when they inherit slice membership.
        var chain = new List<IResource> { resource };
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { resource };
        while (!ApplicationOrchestrator.ResourceHasOwnLifetime(resource) &&
            resource is IResourceWithParent child)
        {
            resource = child.Parent;
            if (!visited.Add(resource))
            {
                throw new DistributedApplicationException(
                    $"A circular structural parent chain prevents determining the lifetime owner of resource '{chain[0].Name}'.");
            }

            chain.Add(resource);
        }

        return chain;
    }

    // Custom and cloud resources can initialize independently of DCP, so slice
    // exclusion does not necessarily prevent them from becoming available.
    internal static bool IsLocalExecutionResource(IResource resource) =>
        resource is not IResourceWithoutLifetime &&
        (resource.IsContainer() || resource is ProjectResource or ExecutableResource or ContainerExecutableResource);

    [Flags]
    private enum DependencyKind
    {
        Wait = 2,
        Redirect = 4,
        LifetimeOwner = 8,
        HealthWait = 16,
        CompletionWait = 32
    }

    private readonly record struct DependencyEdge(IResource Target, DependencyKind Kind);
}
