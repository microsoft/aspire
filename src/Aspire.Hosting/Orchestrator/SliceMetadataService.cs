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
    private readonly Dictionary<IResource, ResourceSelection> _selection = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<string> _selectedSlices = [];
    private GetSlicesResponse? _information;

    private bool HasSelection => _selectedSlices.Count > 0;

    internal void CaptureSelection(IEnumerable<IResource> resources, SliceSelection selection)
    {
        _selectedSlices = selection.Names;
        _selection.Clear();
        foreach (var resource in resources)
        {
            var membership = selection.Memberships.GetValueOrDefault(resource) ?? SliceMembership.GetMembership(resource);
            var excludedFromSelection = SliceMembership.IsExcludedFromSelection(resource);
            _selection.Add(resource, new ResourceSelection(
                Slices: [.. membership.Slices.OrderBy(slice => slice.Name, StringComparer.OrdinalIgnoreCase)],
                InheritedFrom: membership.InheritedFrom,
                ExplicitStart: resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                ExclusionReason: excludedFromSelection
                    ? SliceExclusionReason.ExemptFromSelection
                    : HasSelection && !selection.Members.Contains(resource)
                        ? SliceExclusionReason.NotInSelectedSlice
                        : SliceExclusionReason.None));
        }
    }

    internal void FinalizeModel(DistributedApplicationModel model)
    {
        var definitions = model.Resources.OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition)
            .ToArray();
        var slices = SortSlices(definitions.Select(slice => slice.Name));
        var resources = model.Resources
            .Where(resource => resource is not SliceDefinitionResource)
            .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource =>
            {
                var selection = _selection[resource];
                return new SliceResourceInfo
                {
                    Name = resource.Name,
                    Slices = [.. selection.Slices.Select(slice => slice.Name)],
                    InheritedFrom = selection.InheritedFrom,
                    ExplicitStart = selection.ExplicitStart,
                    ExclusionReason = selection.ExclusionReason,
                    Hidden = IsHiddenHelper(resource)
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
                .Where(resource => !IsHiddenHelper(resource))
                .Select(resource => resources.Single(info => info.Name == resource.Name))
                .ToArray();
            // Example: Slice 'catalog': starts automatically: api, db; not in slice: web; explicit start: tools.
            // Empty groups are left out.
            var groups = string.Join("; ", new[]
            {
                FormatGroup("starts automatically", localResources.Where(resource => !resource.ExplicitStart && resource.ExclusionReason != SliceExclusionReason.NotInSelectedSlice)),
                FormatGroup("not in slice", localResources.Where(resource => resource.ExclusionReason == SliceExclusionReason.NotInSelectedSlice)),
                FormatGroup("explicit start", localResources.Where(resource => resource.ExplicitStart))
            }.OfType<string>());
            logger.LogInformation(
                "{SliceLabel} {Slices}: {Groups}.",
                _selectedSlices.Count == 1 ? "Slice" : "Slices",
                string.Join(", ", _selectedSlices.Select(slice => $"'{slice}'")),
                groups.Length > 0 ? groups : "no local resources");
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
