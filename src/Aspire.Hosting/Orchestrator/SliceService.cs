// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.

using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Orchestrator;

internal sealed class SliceService(
    IConfiguration configuration,
    DistributedApplicationExecutionContext executionContext,
    SliceMetadataService metadata)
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

        var selection = SliceResolver.Resolve(model.Resources, configuration);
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
            if (!resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>() &&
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
        var blockedResources = resources
            .Where(resource => members.Contains(resource) || resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>())
            .Where(IsLocalExecutionResource)
            .Where(resource => resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))
            .Select(resource => (Resource: resource, Blockers: FindSliceBlockers(resource, members)))
            .Where(item => item.Blockers.Count > 0)
            .ToArray();

        foreach (var (resource, blockers) in blockedResources)
        {
            var annotations = new List<IResourceAnnotation>();
            foreach (var blocker in blockers)
            {
                // An authored health or completion wait is stronger than a synthetic start wait.
                if (resource.Annotations.OfType<WaitAnnotation>().Any(wait => ReferenceEquals(wait.Resource, blocker.Resource)))
                {
                    continue;
                }

                annotations.Add(new WaitAnnotation(blocker.Resource, WaitType.WaitUntilStarted)
                {
                    WaitBehavior = WaitBehavior.WaitOnResourceUnavailable
                });
            }

            annotations.Add(new SliceBlockAnnotation(blockers));
            foreach (var annotation in annotations)
            {
                resource.Annotations.Add(annotation);
            }
            _dependencyAnnotations.Add(resource, annotations);
        }
    }

    private List<SliceBlocker> FindSliceBlockers(IResource root, IReadOnlySet<IResource> members)
    {
        var blockers = new Dictionary<IResource, SliceBlocker>(ReferenceEqualityComparer.Instance);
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

                    var blocker = new SliceBlocker(lifetimeOwner, excluded, path);
                    blockers.TryAdd(lifetimeOwner, blocker);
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
