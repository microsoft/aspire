// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Internal use of slice annotations.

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

    private readonly Dictionary<IResource, ResourceSelection> _selection = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IResource, SliceBuildType> _builds = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IResource> _generatedBuilds = new(ReferenceEqualityComparer.Instance);
    private string? _selectedSlice;
    private string[]? _slices;
    private GetSlicesResponse? _information;
    private string? _selectedTag;
    private IReadOnlySet<IResource>? _selectedMembers;

    private bool HasSelection => _selectedSlice is not null || _selectedTag is not null;

    internal void CaptureSelection(IEnumerable<IResource> resources, SliceSelection selection)
    {
        _selectedSlice = selection.Name;
        _selectedTag = selection.Tag;
        _selectedMembers = selection.Members;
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

        if (!StringComparer.OrdinalIgnoreCase.Equals(_selectedSlice, selection.Name) ||
            !StringComparer.OrdinalIgnoreCase.Equals(_selectedTag, selection.Tag))
        {
            throw new DistributedApplicationException(
                "The slice selection changed after the coordinated .NET build plan was materialized. " +
                "Set Aspire:Slice or Aspire:SliceTag before the before-start pipeline runs.");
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

            var excludedFromSelection = resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>();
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

        var slices = SortSlices(SliceResolver.GetEffectiveMembership(resource));
        var source = SliceResolver.GetEffectiveSource(resource);
        var excludedFromSelection = resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>();
        _selection.Add(resource, new ResourceSelection(
            Slices: slices,
            InheritedFrom: source is not null && !ReferenceEquals(source, resource) ? source.Name : null,
            ExplicitStart: !_generatedBuilds.Contains(resource) && resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
            ExclusionReason: excludedFromSelection
                ? SliceExclusionReason.ExemptFromSelection
                : HasSelection && _selectedMembers?.Contains(resource) != true
                    ? SliceExclusionReason.NotInSelectedSlice
                    : SliceExclusionReason.None));
    }

    internal void RecordBuild(IResource resource, bool? isInitial, bool hasPersistentLifetime, bool isGeneratedBuild)
    {
        if (isGeneratedBuild)
        {
            _generatedBuilds.Add(resource);
        }

        CaptureResource(resource);
        var selection = _selection[resource];
        _builds[resource] = isInitial switch
        {
            null => SliceBuildType.Pending,
            false => SliceBuildType.Deferred,
            true when HasSelection && (selection.ExplicitStart || selection.ExclusionReason == SliceExclusionReason.NotInSelectedSlice) =>
                hasPersistentLifetime ? SliceBuildType.InitialPersistent : SliceBuildType.InitialShared,
            true => SliceBuildType.Initial
        };
    }

    internal void FinalizeModel(DistributedApplicationModel model)
    {
        foreach (var resource in model.Resources)
        {
            CaptureResource(resource);
        }

        var slices = _slices ?? SortSlices(_selection.Values.SelectMany(selection => selection.Slices));
        var resources = model.Resources
            .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource =>
            {
                var selection = _selection[resource];
                return new SliceResourceInfo
                {
                    Name = resource.Name,
                    Slices = selection.Slices,
                    InheritedFrom = selection.InheritedFrom,
                    ExplicitStart = selection.ExplicitStart,
                    ExclusionReason = selection.ExclusionReason,
                    BuildType = _builds.GetValueOrDefault(resource, SliceBuildType.NotCoordinated)
                };
            })
            .ToArray();

        _information = new GetSlicesResponse
        {
            SelectedSlice = _selectedSlice,
            SelectedTag = _selectedTag,
            Slices = slices,
            SliceMetadata = model.Resources
                .OfType<SliceDefinitionResource>()
                .Select(resource => resource.Definition)
                .Select(handle => new SliceMetadataInfo
                {
                    Name = handle.Name,
                    Id = handle.Id,
                    DisplayName = handle.DisplayName,
                    Description = handle.Description,
                    Tags = handle.Tags.ToArray()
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
                .Where(resource => !resource.Annotations.OfType<HiddenAnnotation>().Any(annotation => annotation.Behavior == HiddenBehavior.Always))
                .Select(resource => resources.Single(info => info.Name == resource.Name))
                .ToArray();
            logger.LogInformation(
                "Slice '{Slice}' (visible resources): eligible for automatic startup: {Eligible}; excluded by slice: {Excluded}; explicit start: {Explicit}.",
                _selectedSlice ?? _selectedTag,
                FormatNames(localResources.Where(resource => !resource.ExplicitStart && resource.ExclusionReason != SliceExclusionReason.NotInSelectedSlice &&
                    resource.BuildType is not SliceBuildType.Deferred)),
                FormatNames(localResources.Where(resource => resource.ExclusionReason == SliceExclusionReason.NotInSelectedSlice)),
                FormatNames(localResources.Where(resource => resource.ExplicitStart)));
            logger.LogInformation(
                "Coordinated builds: initial: {Initial}; eager for persistent resources: {Persistent}; shared with initial builds: {Shared}; deferred: {Deferred}. AppHost project-reference builds may also run eagerly.",
                FormatNames(localResources.Where(resource => resource.BuildType is SliceBuildType.Initial)),
                FormatNames(localResources.Where(resource => resource.BuildType is SliceBuildType.InitialPersistent)),
                FormatNames(localResources.Where(resource => resource.BuildType is SliceBuildType.InitialShared)),
                FormatNames(localResources.Where(resource => resource.BuildType is SliceBuildType.Deferred)));
        }
        else if (slices.Length > 0)
        {
            logger.LogInformation("No slice is selected; normal automatic startup applies.");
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

    private static string FormatNames(IEnumerable<SliceResourceInfo> resources)
    {
        var names = resources.Select(resource => resource.Name).ToArray();
        return names.Length == 0 ? "(none)" : string.Join(", ", names);
    }

    private sealed record ResourceSelection(
        string[] Slices,
        string? InheritedFrom,
        bool ExplicitStart,
        SliceExclusionReason ExclusionReason);
}
