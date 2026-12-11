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
    private readonly Dictionary<IResource, List<IResourceAnnotation>> _dependencyAnnotations =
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
        ClearDependencyAnnotations();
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

        AddSliceDependencyWaits(model.Resources, selection.Members);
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

    private void ClearDependencyAnnotations()
    {
        foreach (var (resource, annotations) in _dependencyAnnotations)
        {
            foreach (var annotation in annotations)
            {
                resource.Annotations.Remove(annotation);
            }
        }

        _dependencyAnnotations.Clear();
    }

    private void AddSliceDependencyWaits(IEnumerable<IResource> resources, IReadOnlySet<IResource> members)
    {
        var modelResources = resources.ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
        var blockedResources = resources
            .Where(resource => members.Contains(resource) || resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>())
            .Where(IsLocalExecutionResource)
            .Where(resource => resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))
            .Select(resource => (Resource: resource, Blockers: FindSliceBlockers(resource, members, modelResources)))
            .Where(item => item.Blockers.Count > 0)
            .ToArray();

        foreach (var (resource, candidates) in blockedResources)
        {
            var annotations = new List<IResourceAnnotation>();
            var blockers = new List<SliceBlocker>();
            foreach (var (blocker, dependencyWaits) in candidates)
            {
                // Keep the root's authored wait when it already expresses the dependency.
                if (resource.Annotations.OfType<WaitAnnotation>().Any(wait => ReferenceEquals(wait.Resource, blocker.Resource)))
                {
                    blockers.Add(blocker);
                    continue;
                }

                // Selection must not change what an explicit start authored by the user waits for.
                if (HasUserExplicitStart(resource))
                {
                    continue;
                }

                if (DependsOnByWait(blocker.Resource, resource))
                {
                    logger.LogWarning("Skipping an inferred slice wait because it would create a dependency cycle: {Path}. '{Blocker}' already waits for '{Resource}'.",
                        blocker.Path, blocker.Resource.Name, resource.Name);
                    continue;
                }

                // A setup job can have finished before the root begins waiting. Waiting for
                // Running instead of honoring the transitive completion check would then hang.
                WaitAnnotation[] waits = dependencyWaits.Length > 0
                    ? dependencyWaits
                    : [new WaitAnnotation(blocker.Resource, WaitType.WaitUntilStarted) { WaitBehavior = WaitBehavior.WaitOnResourceUnavailable }];
                foreach (var wait in waits)
                {
                    resource.Annotations.Add(wait);
                    annotations.Add(wait);
                }
                blockers.Add(blocker);
            }

            if (blockers.Count > 0)
            {
                var annotation = new SliceBlockAnnotation(blockers);
                resource.Annotations.Add(annotation);
                annotations.Add(annotation);
                _dependencyAnnotations.Add(resource, annotations);
            }
        }
    }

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

    private List<(SliceBlocker Blocker, WaitAnnotation[] DependencyWaits)> FindSliceBlockers(
        IResource root,
        IReadOnlySet<IResource> members,
        IReadOnlySet<IResource> modelResources)
    {
        var blockers = new Dictionary<IResource, (SliceBlocker Blocker, WaitAnnotation[] DependencyWaits)>(ReferenceEqualityComparer.Instance);
        var visited = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { root };
        var pending = new Queue<(IResource Resource, string Path)>();
        pending.Enqueue((root, root.Name));

        while (pending.TryDequeue(out var item))
        {
            foreach (var edge in GetDependencies(item.Resource))
            {
                var lifetimeChain = GetLifetimeChain(edge.Target);
                var lifetimeOwner = lifetimeChain[^1];
                var path = $"{item.Path} --{DescribeDependencyKind(edge.Kind)}--> {edge.Target.Name}";
                var excluded = !members.Contains(lifetimeOwner) &&
                    !lifetimeOwner.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>();
                if (!ReferenceEquals(lifetimeOwner, root) && IsLocalExecutionResource(lifetimeOwner) &&
                    (excluded || HasUserExplicitStart(lifetimeOwner)))
                {
                    for (var index = 1; index < lifetimeChain.Count; index++)
                    {
                        path += $" --lifetime owner--> {lifetimeChain[index].Name}";
                    }

                    if (!modelResources.Contains(lifetimeOwner))
                    {
                        throw new DistributedApplicationException(
                            $"The slice dependency path '{path}' requires '{lifetimeOwner.Name}', which is not registered in the application model.");
                    }

                    var dependencyWaits = item.Resource.Annotations.OfType<WaitAnnotation>()
                        .Where(wait => ReferenceEquals(wait.Resource, lifetimeOwner))
                        .ToArray();
                    // A shorter reference-only path must not replace an authored condition.
                    // For example, waiting for Running would hang if a setup job already completed.
                    if (!blockers.TryGetValue(lifetimeOwner, out var existing) ||
                        (existing.DependencyWaits.Length == 0 && dependencyWaits.Length > 0))
                    {
                        blockers[lifetimeOwner] = (new SliceBlocker(lifetimeOwner, excluded, path), dependencyWaits);
                    }
                    continue;
                }

                if (visited.Add(edge.Target))
                {
                    pending.Enqueue((edge.Target, path));
                }
            }
        }

        return [.. blockers.Values];
    }

    private static List<DependencyEdge> GetDependencies(IResource current)
    {
        var optionalReferences = current.Annotations
            .OfType<OptionalSliceDependencyAnnotation>()
            .Select(annotation => annotation.Resource)
            .ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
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

        foreach (var annotation in current.Annotations.OfType<ResourceRelationshipAnnotation>())
        {
            if (annotation.Type == KnownRelationshipTypes.Reference &&
                annotation.Resource is not ParameterResource &&
                !optionalReferences.Contains(annotation.Resource))
            {
                Add(annotation.Resource, DependencyKind.Reference);
            }
        }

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
        if (kind.HasFlag(DependencyKind.Reference))
        {
            parts.Add("reference");
        }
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
        Reference = 1,
        Wait = 2,
        Redirect = 4,
        LifetimeOwner = 8,
        HealthWait = 16,
        CompletionWait = 32
    }

    private readonly record struct DependencyEdge(IResource Target, DependencyKind Kind);
}
