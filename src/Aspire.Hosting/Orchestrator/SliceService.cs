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

    public void Configure(DistributedApplicationModel model)
    {
        if (executionContext.IsPublishMode)
        {
            return;
        }

        var selection = SliceResolver.Resolve(model.Resources, configuration);
        metadata.ValidateBuildSelection(selection.Name, HasUserExplicitStart);
        if (selection.Name is { } selectedSlice)
        {
            ValidateSelectedSliceDependencies(model.Resources, selectedSlice, selection.Members);
        }

        ClearSelectionAnnotations();
        // Keep user-requested explicit start distinct from the annotation applied by selection.
        metadata.CaptureSelection(model.Resources, selection.Name, selection.DefinedNames, selection.Tag);

        if (selection.Name is null)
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

    private void ValidateSelectedSliceDependencies(IEnumerable<IResource> resources, string selectedSlice, IReadOnlySet<IResource> members)
    {
        var resourceList = resources.ToArray();
        var automaticStartResources = new HashSet<IResource>(
            resourceList.Where(resource => !HasUserExplicitStart(resource) &&
                (members.Contains(resource) || resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>())),
            ReferenceEqualityComparer.Instance);
        var roots = resourceList
            .Where(automaticStartResources.Contains)
            .Where(IsLocalExecutionResource)
            .Where(resource => resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))
            .ToArray();
        var rootSet = new HashSet<IResource>(roots, ReferenceEqualityComparer.Instance);
        var referencedRoots = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var scanned = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IResource>(roots);

        // Prefer entry points over resources they depend on so diagnostics retain
        // the complete path even when an intermediate resource was registered first.
        while (pending.TryPop(out var current))
        {
            if (!scanned.Add(current))
            {
                continue;
            }

            foreach (var edge in GetDependencies(current))
            {
                if (rootSet.Contains(edge.Target) && !ReferenceEquals(current, edge.Target))
                {
                    referencedRoots.Add(edge.Target);
                }

                pending.Push(edge.Target);
            }
        }

        foreach (var resource in roots.OrderBy(referencedRoots.Contains))
        {
            ValidateDependencies(
                resource,
                resource,
                selectedSlice,
                automaticStartResources,
                new HashSet<IResource>(ReferenceEqualityComparer.Instance),
                []);
        }
    }

    private void ValidateDependencies(
        IResource root,
        IResource current,
        string selectedSlice,
        HashSet<IResource> automaticStartResources,
        HashSet<IResource> visited,
        List<DependencyEdge> path)
    {
        if (!visited.Add(current))
        {
            return;
        }

        foreach (var edge in GetDependencies(current))
        {
            var dependency = edge.Target;
            var lifetimeChain = GetLifetimeChain(dependency);
            var lifetimeOwner = lifetimeChain[^1];
            path.Add(edge);
            if (IsLocalExecutionResource(lifetimeOwner) &&
                !automaticStartResources.Contains(lifetimeOwner))
            {
                for (var index = 1; index < lifetimeChain.Count; index++)
                {
                    path.Add(new DependencyEdge(lifetimeChain[index - 1], lifetimeChain[index], DependencyKind.LifetimeOwner));
                }

                var explicitStart = HasUserExplicitStart(lifetimeOwner);
                var reason = explicitStart
                    ? "is marked for explicit start"
                    : $"is not included in slice '{selectedSlice}'";
                var dependencyDescription = ReferenceEquals(dependency, lifetimeOwner)
                    ? $"local resource '{lifetimeOwner.Name}'"
                    : $"local resource '{lifetimeOwner.Name}' (the lifetime owner of '{dependency.Name}')";
                var remedy = explicitStart
                    ? $"Remove explicit start from '{lifetimeOwner.Name}' and ensure it is included in slice '{selectedSlice}'."
                    : $"Add '{lifetimeOwner.Name}' to slice '{selectedSlice}'.";

                // WaitFor on a passive child can target its server. Making the child reference
                // optional does not remove a wait or redirection to that same lifetime owner.
                var waitDependency = current.Annotations.OfType<WaitAnnotation>()
                    .Where(annotation => annotation.Resource is not IResourceWithoutLifetime)
                    .Select(annotation => annotation.Resource)
                    .FirstOrDefault(resource => ReferenceEquals(GetLifetimeOwner(resource), lifetimeOwner));
                var redirectDependency = current.Annotations.OfType<ConnectionStringRedirectAnnotation>()
                    .Select(annotation => annotation.Resource)
                    .FirstOrDefault(resource => ReferenceEquals(GetLifetimeOwner(resource), lifetimeOwner));
                if (waitDependency is not null)
                {
                    remedy += $" The wait from '{current.Name}' to '{waitDependency.Name}' requires automatic startup.";
                }
                if (redirectDependency is not null)
                {
                    remedy += $" The connection string redirection from '{current.Name}' to '{redirectDependency.Name}' requires automatic startup.";
                }
                if (waitDependency is null && redirectDependency is null && edge.Kind.HasFlag(DependencyKind.Reference))
                {
                    remedy += $" If the reference from '{current.Name}' to '{dependency.Name}' is optional, mark it with " +
                        $"{nameof(SliceExtensions.WithOptionalSliceReference)}.";
                }

                var names = string.Join(" -> ", path.Select(item => item.Source.Name).Append(path[^1].Target.Name));
                var edges = string.Join("; ", path.Select(item => $"{item.Source.Name} --{DescribeDependencyKind(item.Kind)}--> {item.Target.Name}"));
                throw new DistributedApplicationException(
                    $"Resource '{root.Name}' requires {dependencyDescription}, which {reason}. " +
                    $"Dependency path: {names}. Edges: {edges}. {remedy}");
            }

            ValidateDependencies(root, dependency, selectedSlice, automaticStartResources, visited, path);
            path.RemoveAt(path.Count - 1);
        }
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
                dependencies.Add(new DependencyEdge(current, target, kind));
            }
            else
            {
                dependencies[index] = dependencies[index] with { Kind = dependencies[index].Kind | kind };
            }
        }

        foreach (var annotation in current.Annotations.OfType<ResourceRelationshipAnnotation>())
        {
            if (annotation.Type == KnownRelationshipTypes.Reference && !optionalReferences.Contains(annotation.Resource))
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
                Add(annotation.Resource, DependencyKind.Wait);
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

    private static IResource GetLifetimeOwner(IResource resource) => GetLifetimeChain(resource)[^1];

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
        LifetimeOwner = 8
    }

    private readonly record struct DependencyEdge(IResource Source, IResource Target, DependencyKind Kind);
}
