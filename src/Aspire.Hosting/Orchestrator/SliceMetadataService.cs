// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice annotations.
#pragma warning disable ASPIRERESOURCETRAITS001 // Slice membership is exposed as a built-in trait.

using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Backchannel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Orchestrator;

/// <summary>
/// Captures the launch decisions made during the before-start pipeline.
/// </summary>
internal sealed class SliceMetadataService(ILogger<SliceMetadataService> logger)
{
    // The .NET build coordinator consumes the public Hosting surface, so it reports
    // decisions through this keyed delegate rather than exposing a new public API.
    // Arguments are resource, initial status (null while pending), persistence, and generated-helper status.
    internal const string BuildPlanReporterKey = "Aspire.Hosting.Slices.BuildPlanReporter";
    internal const string BuildPlanFinalizerKey = "Aspire.Hosting.Slices.BuildPlanFinalizer";
    internal const string BuildPlanStartupKey = "Aspire.Hosting.Slices.BuildPlanStartup";
    internal const string ModelUsesSlicesKey = "Aspire.Hosting.Slices.ModelUsesSlices";
    internal const string HasSelectionKey = "Aspire.Hosting.Slices.HasSelection";

    private readonly Dictionary<IResource, ResourceSelection> _selection = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IResource, (SliceBuildType Type, string? SharedWith)> _builds = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IResource> _generatedBuilds = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<string> _selectedSlices = [];
    private string[]? _slices;
    private GetSlicesResponse? _information;
    private IReadOnlySet<IResource>? _selectedMembers;
    private IReadOnlyDictionary<IResource, EffectiveSliceMembership>? _memberships;

    internal bool HasSelection => _selectedSlices.Count > 0;

    internal void CaptureSelection(IEnumerable<IResource> resources, SliceSelection selection)
    {
        _selectedSlices = selection.Names;
        _selectedMembers = selection.Members;
        _memberships = selection.Memberships;
        _slices = SortSlices(selection.DefinedNames);
        _selection.Clear();
        foreach (var resource in resources)
        {
            CaptureResource(resource);
        }
    }

    internal void ValidateBuildSelection(SliceSelection selection, Func<IResource, bool> hasUserExplicitStart)
    {
        if (_builds.Count == 0)
        {
            return;
        }

        // Slice names are matched case-insensitively, and their order doesn't change membership.
        if (!_selectedSlices.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(selection.Names))
        {
            throw new DistributedApplicationException(
                "The slice selection changed after the coordinated .NET build plan was materialized. " +
                "Set Aspire:Slice before the before-start pipeline runs.");
        }

        if (!HasSelection)
        {
            return;
        }

        foreach (var resource in _builds.Keys)
        {
            if (_generatedBuilds.Contains(resource) || !_selection.TryGetValue(resource, out var previous))
            {
                continue;
            }

            var excludedFromSelection = SliceMembership.IsExcludedFromSelection(resource);
            var exclusionReason = excludedFromSelection
                ? SliceExclusionReason.ExemptFromSelection
                : !selection.Members.Contains(resource)
                    ? SliceExclusionReason.NotInSelectedSlice
                    : SliceExclusionReason.None;
            if (previous.ExplicitStart != hasUserExplicitStart(resource) ||
                previous.ExclusionReason != exclusionReason)
            {
                throw new DistributedApplicationException(
                    $"The launch eligibility for resource '{resource.Name}' changed after the coordinated .NET build plan was materialized. " +
                    "Configure slices and explicit start before the before-start pipeline completes.");
            }
        }
    }

    internal void CaptureResource(IResource resource)
    {
        if (_selection.ContainsKey(resource))
        {
            return;
        }

        var membership = _memberships?.GetValueOrDefault(resource) ?? SliceMembership.GetMembership(resource);
        var excludedFromSelection = SliceMembership.IsExcludedFromSelection(resource);
        _selection.Add(resource, new ResourceSelection(
            Slices: [.. membership.Slices.OrderBy(slice => slice.Name, StringComparer.OrdinalIgnoreCase)],
            InheritedFrom: membership.InheritedFrom,
            ExplicitStart: !_generatedBuilds.Contains(resource) && resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
            ExclusionReason: excludedFromSelection
                ? SliceExclusionReason.ExemptFromSelection
                : HasSelection && _selectedMembers?.Contains(resource) != true
                    ? SliceExclusionReason.NotInSelectedSlice
                    : SliceExclusionReason.None));
    }

    internal void RecordBuild(IResource resource, bool isInitial, bool hasPersistentLifetime, bool isGeneratedBuild, string? sharedWith)
    {
        if (isGeneratedBuild)
        {
            _generatedBuilds.Add(resource);
        }

        CaptureResource(resource);
        var selection = _selection[resource];
        _builds[resource] = isInitial switch
        {
            false => (SliceBuildType.OnFirstStart, null),
            true when HasSelection && (selection.ExplicitStart || selection.ExclusionReason == SliceExclusionReason.NotInSelectedSlice) =>
                hasPersistentLifetime ? (SliceBuildType.AtStartupPersistent, null) : (SliceBuildType.AtStartupShared, sharedWith),
            true => (SliceBuildType.AtStartup, null)
        };
    }

    internal void FinalizeModel(DistributedApplicationModel model)
    {
        var definitions = model.Resources.OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition)
            .ToArray();
        foreach (var resource in model.Resources)
        {
            CaptureResource(resource);
            // FinalizeModel can run again for the same model, so replace earlier snapshot annotations.
            var oldAnnotations = resource.Annotations
                .Where(annotation => annotation is SliceSnapshotAnnotation or TraitAnnotation { Name: KnownResourceTraits.Slice })
                .ToArray();
            foreach (var annotation in oldAnnotations)
            {
                resource.Annotations.Remove(annotation);
            }

            var selection = _selection[resource];
            // Trait values are slice names, which are unique and match the selected slice names.
            foreach (var slice in selection.Slices)
            {
                resource.Annotations.Add(new TraitAnnotation(KnownResourceTraits.Slice, slice.Name));
            }

            var exclusion = selection.ExclusionReason switch
            {
                SliceExclusionReason.NotInSelectedSlice => SliceSnapshotAnnotation.NotInSelectedSlices,
                SliceExclusionReason.ExemptFromSelection => SliceSnapshotAnnotation.ExcludedFromSlices,
                _ => null
            };
            // Builds only differ from a normal run when slices are selected, so the Dashboard shows them only then.
            var build = HasSelection && _builds.TryGetValue(resource, out var recordedBuild) ? recordedBuild : default;
            var buildProperty = build.Type switch
            {
                _ when !HasSelection => null,
                SliceBuildType.AtStartup => SliceSnapshotAnnotation.BuildAtStartup,
                SliceBuildType.AtStartupPersistent => SliceSnapshotAnnotation.BuildAtStartupPersistent,
                SliceBuildType.AtStartupShared => SliceSnapshotAnnotation.BuildAtStartupShared,
                SliceBuildType.OnFirstStart => SliceSnapshotAnnotation.BuildOnFirstStart,
                _ => null
            };
            if (selection.InheritedFrom is not null || selection.ExplicitStart || exclusion is not null || buildProperty is not null)
            {
                resource.Annotations.Add(new SliceSnapshotAnnotation(
                    selection.InheritedFrom,
                    selection.ExplicitStart,
                    exclusion,
                    buildProperty,
                    buildProperty is null ? null : build.SharedWith));
            }
        }

        var slices = _slices ?? SortSlices(definitions.Select(slice => slice.Name));
        var resources = model.Resources
            .Where(resource => resource is not SliceDefinitionResource)
            .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource =>
            {
                var selection = _selection[resource];
                var build = _builds.GetValueOrDefault(resource, (SliceBuildType.NotCoordinated, null));
                return new SliceResourceInfo
                {
                    Name = resource.Name,
                    Slices = [.. selection.Slices.Select(slice => slice.Name)],
                    InheritedFrom = selection.InheritedFrom,
                    ExplicitStart = selection.ExplicitStart,
                    ExclusionReason = selection.ExclusionReason,
                    BuildType = build.Type,
                    BuildSharedWith = build.SharedWith,
                    Hidden = _generatedBuilds.Contains(resource) || IsHiddenHelper(resource)
                };
            })
            .ToArray();

        _information = new GetSlicesResponse
        {
            SelectedSlices = [.. _selectedSlices],
            Slices = slices,
            SliceMetadata = definitions
                .Select(handle => new SliceMetadataInfo
                {
                    Name = handle.Name,
                    Id = handle.Id,
                    DisplayName = handle.DisplayName,
                    Description = handle.Description
                })
                .ToArray() is { Length: > 0 } sliceMetadata
                    ? sliceMetadata
                    : null,
            Resources = resources
        };

        if (HasSelection)
        {
            var localResources = model.Resources
                .Where(SliceService.IsLocalExecutionResource)
                .Where(resource => resource is not IResourceWithParent || ApplicationOrchestrator.ResourceHasOwnLifetime(resource))
                .Where(resource => !_generatedBuilds.Contains(resource))
                .Where(resource => !IsHiddenHelper(resource))
                .Select(resource => resources.Single(info => info.Name == resource.Name))
                .ToArray();
            // Example: Slice 'catalog': starts automatically: api, db; not in slice: web; explicit start: tools.
            // Empty groups are left out.
            var groups = string.Join("; ", new[]
            {
                FormatGroup("starts automatically", localResources.Where(resource => !resource.ExplicitStart && resource.ExclusionReason != SliceExclusionReason.NotInSelectedSlice &&
                    resource.BuildType is not SliceBuildType.OnFirstStart)),
                FormatGroup("not in slice", localResources.Where(resource => resource.ExclusionReason == SliceExclusionReason.NotInSelectedSlice)),
                FormatGroup("explicit start", localResources.Where(resource => resource.ExplicitStart))
            }.OfType<string>());
            logger.LogInformation(
                "{SliceLabel} {Slices}: {Groups}.",
                _selectedSlices.Count == 1 ? "Slice" : "Slices",
                string.Join(", ", _selectedSlices.Select(slice => $"'{slice}'")),
                groups.Length > 0 ? groups : "no local resources");
            // The build plan only differs from a normal run when something waits for its first start.
            // Example: Project builds: at startup: api; on first start: web, worker.
            if (localResources.Any(resource => resource.BuildType is SliceBuildType.OnFirstStart))
            {
                logger.LogInformation(
                    "Project builds: {Builds}.",
                    string.Join("; ", new[]
                    {
                        FormatGroup("at startup", localResources.Where(resource => resource.BuildType is SliceBuildType.AtStartup)),
                        FormatGroup("at startup (persistent)", localResources.Where(resource => resource.BuildType is SliceBuildType.AtStartupPersistent)),
                        FormatGroup("at startup (shared build)", localResources.Where(resource => resource.BuildType is SliceBuildType.AtStartupShared)),
                        FormatGroup("on first start", localResources.Where(resource => resource.BuildType is SliceBuildType.OnFirstStart))
                    }.OfType<string>()));
            }
        }
        else if (slices.Length > 0)
        {
            logger.LogInformation("No slice selected; all resources start normally.");
        }
    }

    internal GetSlicesResponse GetInformation() =>
        _information ?? throw new InvalidOperationException("Slice metadata is not available before the startup plan is finalized.");

    internal GetSlicesResponse? GetInformationOrDefault() => _information;

    private static string[] SortSlices(IEnumerable<string> slices) => slices
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ThenBy(slice => slice, StringComparer.Ordinal)
        .ToArray();

    // Helpers are hidden either by HiddenAnnotation (project rebuilders) or by a hidden initial
    // snapshot (terminal hosts). Both stay out of describe and the dashboard unless revealed.
    private static bool IsHiddenHelper(IResource resource) =>
        resource.Annotations.OfType<HiddenAnnotation>().Any(annotation => annotation.Behavior == HiddenBehavior.Always) ||
        resource.Annotations.OfType<ResourceSnapshotAnnotation>().Any(annotation => annotation.InitialSnapshot.IsHidden);

    private static string? FormatGroup(string label, IEnumerable<SliceResourceInfo> resources)
    {
        var names = resources.Select(resource => resource.Name).ToArray();
        return names.Length == 0 ? null : $"{label}: {string.Join(", ", names)}";
    }

    private sealed record ResourceSelection(
        SliceHandle[] Slices,
        string? InheritedFrom,
        bool ExplicitStart,
        SliceExclusionReason ExclusionReason);
}
