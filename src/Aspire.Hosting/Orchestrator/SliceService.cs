// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice membership annotations.
#pragma warning disable ASPIRERESOURCETRAITS001 // Slice membership is exposed as a built-in trait.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.DashboardService.Proto.V1;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Orchestrator;

internal sealed class SliceService(
    IConfiguration configuration,
    DistributedApplicationExecutionContext executionContext,
    ILogger<SliceService> logger)
{
    // The .NET build coordinator uses keyed delegates so Hosting doesn't need to expose a public API for build planning.
    internal const string BuildPlanReporterKey = "Aspire.Hosting.Slices.BuildPlanReporter";
    internal const string BuildPlanFinalizerKey = "Aspire.Hosting.Slices.BuildPlanFinalizer";
    internal const string BuildPlanStartupKey = "Aspire.Hosting.Slices.BuildPlanStartup";
    internal const string ModelUsesSlicesKey = "Aspire.Hosting.Slices.ModelUsesSlices";
    internal const string HasSelectionKey = "Aspire.Hosting.Slices.HasSelection";

    private readonly Dictionary<IResource, ExplicitStartupAnnotation> _selectionAnnotations =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IResource, ProjectBuild> _builds = new(ReferenceEqualityComparer.Instance);
    private SliceSelection? _selection;

    internal bool HasSelection => _selection is { Names.Count: > 0 };
    private readonly TaskCompletionSource _selectionApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the run's slice selection has been applied to the model.
    /// </summary>
    /// <remarks>
    /// Work that <see cref="BeforeStartEvent"/> schedules runs before the selection is final. It awaits this
    /// before deciding whether a resource left outside the selection should still act on startup.
    /// </remarks>
    internal Task SelectionApplied => _selectionApplied.Task;

    internal SliceInformation? DashboardSliceInformation { get; private set; }

    public void Configure(DistributedApplicationModel model)
    {
        try
        {
            ConfigureCore(model);
            _selectionApplied.TrySetResult();
        }
        catch (Exception ex)
        {
            // Fault the gate so work waiting on the selection doesn't proceed as if nothing was excluded.
            _selectionApplied.TrySetException(ex);
            throw;
        }
    }

    private void ConfigureCore(DistributedApplicationModel model)
    {
        if (executionContext.IsPublishMode)
        {
            return;
        }

        var selection = SliceMembership.Resolve(model, configuration);
        ValidateBuildSelection(selection);
        ClearSelectionAnnotations();
        _selection = selection;
        ConfigureDashboard(model, selection);

        if (selection.Names.Count == 0)
        {
            if (model.Resources.OfType<SliceDefinitionResource>().Any())
            {
                logger.LogInformation("No slice selected; all resources start normally.");
            }

            return;
        }

        foreach (var resource in model.Resources)
        {
            if (resource is not SliceDefinitionResource &&
                !SliceMembership.IsExcludedFromSelection(resource) &&
                !resource.HasAnnotationOfType<ExplicitStartupAnnotation>() &&
                !selection.Members.Contains(resource))
            {
                var annotation = new ExplicitStartupAnnotation();
                resource.Annotations.Add(annotation);
                _selectionAnnotations.Add(resource, annotation);
            }
        }

        WarnAboutExcludedReferences(model.Resources, selection.Members);
    }

    internal void RecordBuild(IResource resource, bool isInitial, bool hasPersistentLifetime, bool isGeneratedBuild, string? sharedWith)
    {
        var timing = isInitial switch
        {
            false => SliceSnapshotAnnotation.BuildOnFirstStart,
            true when !isGeneratedBuild && _selection is { Names.Count: > 0 } selection &&
                (HasUserExplicitStart(resource) || IsExcluded(resource, selection.Members)) =>
                hasPersistentLifetime ? SliceSnapshotAnnotation.BuildAtStartupPersistent : SliceSnapshotAnnotation.BuildAtStartupShared,
            true => SliceSnapshotAnnotation.BuildAtStartup
        };

        _builds[resource] = new ProjectBuild(timing, timing == SliceSnapshotAnnotation.BuildAtStartupShared ? sharedWith : null, isGeneratedBuild);
    }

    internal void CompleteBuildPlan(DistributedApplicationModel model)
    {
        if (_selection is not { Names.Count: > 0 } selection)
        {
            return;
        }

        LogStartupSummary(model.Resources, selection);

        foreach (var resource in model.Resources)
        {
            if (!_builds.TryGetValue(resource, out var build))
            {
                continue;
            }

            // Build helpers can be added after slice selection. They are exempt, and their explicit start is coordinator-owned.
            resource.TryGetLastAnnotation<SliceSnapshotAnnotation>(out var snapshot);
            if (snapshot is not null)
            {
                resource.Annotations.Remove(snapshot);
            }

            resource.Annotations.Add(new SliceSnapshotAnnotation(
                snapshot?.InheritedFrom,
                !build.IsGenerated && snapshot?.ExplicitStart == true,
                build.IsGenerated ? SliceSnapshotAnnotation.ExcludedFromSlices : snapshot?.Exclusion,
                build.Timing,
                build.SharedWith));
        }

        var projects = model.Resources
            .Where(IsVisibleLocalExecutionResource)
            .Where(resource => _builds.TryGetValue(resource, out var build) && !build.IsGenerated)
            .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource => (resource.Name, Build: _builds[resource]))
            .ToArray();

        // Only report the plan when it differs from a normal run.
        // Example: Project builds: at startup: api; at startup (shared build): worker (shared with api); on first start: web.
        if (projects.Any(project => project.Build.Timing == SliceSnapshotAnnotation.BuildOnFirstStart))
        {
            var groups = string.Join("; ", new[]
            {
                FormatBuildGroup("at startup", SliceSnapshotAnnotation.BuildAtStartup),
                FormatBuildGroup("at startup (persistent)", SliceSnapshotAnnotation.BuildAtStartupPersistent),
                FormatBuildGroup("at startup (shared build)", SliceSnapshotAnnotation.BuildAtStartupShared),
                FormatBuildGroup("on first start", SliceSnapshotAnnotation.BuildOnFirstStart)
            }.OfType<string>());
            logger.LogInformation("Project builds: {Builds}.", groups);
        }

        string? FormatBuildGroup(string label, string timing) => FormatGroup(label, projects
            .Where(project => project.Build.Timing == timing)
            .Select(project => project.Build.SharedWith is { Length: > 0 } sharedWith
                ? $"{project.Name} (shared with {sharedWith})"
                : project.Name));
    }

    private void ValidateBuildSelection(SliceSelection selection)
    {
        if (_builds.Count == 0)
        {
            return;
        }

        // Order and casing do not change membership.
        var previousNames = _selection?.Names ?? [];
        if (!previousNames.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(selection.Names))
        {
            throw new DistributedApplicationException(
                "The slice selection changed after the coordinated .NET build plan was materialized. " +
                "Set Aspire:Slice before the before-start pipeline runs.");
        }

        if (!HasSelection)
        {
            return;
        }

        foreach (var (resource, build) in _builds)
        {
            if (build.IsGenerated)
            {
                continue;
            }

            resource.TryGetLastAnnotation<SliceSnapshotAnnotation>(out var snapshot);
            if ((snapshot?.ExplicitStart == true) != HasUserExplicitStart(resource) ||
                snapshot?.Exclusion != GetExclusion(resource, selection))
            {
                throw new DistributedApplicationException(
                    $"The launch eligibility for resource '{resource.Name}' changed after the coordinated .NET build plan was materialized. " +
                    "Configure slices and explicit start before the before-start pipeline completes.");
            }
        }
    }

    private void ConfigureDashboard(DistributedApplicationModel model, SliceSelection selection)
    {
        foreach (var resource in model.Resources)
        {
            var oldAnnotations = resource.Annotations
                .Where(annotation => annotation is SliceSnapshotAnnotation or TraitAnnotation { Name: KnownResourceTraits.Slice })
                .ToArray();
            foreach (var annotation in oldAnnotations)
            {
                resource.Annotations.Remove(annotation);
            }

            var membership = selection.Memberships.GetValueOrDefault(resource) ?? SliceMembership.GetMembership(resource);
            foreach (var slice in membership.Slices.OrderBy(slice => slice.Name, StringComparer.OrdinalIgnoreCase))
            {
                resource.Annotations.Add(new TraitAnnotation(KnownResourceTraits.Slice, slice.Name));
            }

            var explicitStart = resource.HasAnnotationOfType<ExplicitStartupAnnotation>();
            var exclusion = GetExclusion(resource, selection);
            if (membership.InheritedFrom is not null || explicitStart || exclusion is not null)
            {
                resource.Annotations.Add(new SliceSnapshotAnnotation(membership.InheritedFrom, explicitStart, exclusion, null, null));
            }
        }

        var information = new SliceInformation();
        information.SelectedSlices.AddRange(selection.Names);
        foreach (var resource in model.Resources.OfType<SliceDefinitionResource>())
        {
            var definition = resource.Definition;
            var metadata = new SliceMetadata { Name = definition.Name, Id = definition.Id };
            if (definition.DisplayName is { } displayName)
            {
                metadata.DisplayName = displayName;
            }
            if (definition.Description is { } description)
            {
                metadata.Description = description;
            }
            information.SliceMetadata.Add(metadata);
        }
        DashboardSliceInformation = information;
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

    private void LogStartupSummary(IEnumerable<IResource> resources, SliceSelection selection)
    {
        var localResources = resources
            .Where(IsVisibleLocalExecutionResource)
            .Where(resource => !_builds.TryGetValue(resource, out var build) || !build.IsGenerated)
            .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource => (resource.Name, ExplicitStart: HasUserExplicitStart(resource), Excluded: IsExcluded(resource, selection.Members)))
            .ToArray();

        // Example: Slice 'catalog': starts automatically: api, db; not in slice: web; explicit start: tools.
        var groups = string.Join("; ", new[]
        {
            FormatGroup("starts automatically", localResources.Where(resource => !resource.ExplicitStart && !resource.Excluded).Select(resource => resource.Name)),
            FormatGroup("not in slice", localResources.Where(resource => resource.Excluded && !resource.ExplicitStart).Select(resource => resource.Name)),
            FormatGroup("explicit start", localResources.Where(resource => resource.ExplicitStart).Select(resource => resource.Name))
        }.OfType<string>());
        logger.LogInformation(
            "{SliceLabel} {Slices}: {Groups}.",
            selection.Names.Count == 1 ? "Slice" : "Slices",
            string.Join(", ", selection.Names.Select(slice => $"'{slice}'")),
            groups.Length > 0 ? groups : "no local resources");
    }

    private static string? FormatGroup(string label, IEnumerable<string> resources)
    {
        var names = resources.ToArray();
        return names.Length == 0 ? null : $"{label}: {string.Join(", ", names)}";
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
                    logger.LogWarning("Resource '{Resource}' references '{ReferencedResource}', but '{ExcludedResource}' isn't in a selected slice. Add it to the slice or start it with 'aspire resource {ExcludedResource} start'.",
                        resource.Name, reference.Resource.Name, owner.Name, owner.Name);
                }
            }
        }
    }

    private static bool IsExcluded(IResource resource, IReadOnlySet<IResource> members) =>
        !members.Contains(resource) && !SliceMembership.IsExcludedFromSelection(resource);

    private static string? GetExclusion(IResource resource, SliceSelection selection) =>
        SliceMembership.IsExcludedFromSelection(resource)
            ? SliceSnapshotAnnotation.ExcludedFromSlices
            : selection.Names.Count > 0 && !selection.Members.Contains(resource)
                ? SliceSnapshotAnnotation.NotInSelectedSlices
                : null;

    private static bool IsVisibleLocalExecutionResource(IResource resource) =>
        IsLocalExecutionResource(resource) &&
        (resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource)) &&
        !resource.Annotations.OfType<HiddenAnnotation>().Any(annotation => annotation.Behavior == HiddenBehavior.Always) &&
        !resource.Annotations.OfType<ResourceSnapshotAnnotation>().Any(annotation => annotation.InitialSnapshot.IsHidden);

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
                throw new DistributedApplicationException(string.Format(CultureInfo.CurrentCulture,
                    MessageStrings.SliceLifetimeOwnerCircularParent, chain[0].Name));
            }

            chain.Add(resource);
        }

        return chain;
    }

    // Custom and cloud resources can initialize independently of DCP, so slice
    // exclusion does not necessarily prevent them from becoming available.
    private static bool IsLocalExecutionResource(IResource resource) =>
        resource is not IResourceWithoutLifetime &&
        (resource.IsContainer() || resource is ProjectResource or ExecutableResource or ContainerExecutableResource);

    private readonly record struct ProjectBuild(string Timing, string? SharedWith, bool IsGenerated);
}
