// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Model.ResourceGraph;

/// <summary>
/// The resources that one trace involved, to draw as a resource graph.
/// </summary>
internal sealed class TraceGraph
{
    public required IReadOnlyList<ResourceDto> Resources { get; init; }

    /// <summary>
    /// Gets the nodes of the graph by the resource that traces name, to match the calls of the trace with.
    /// </summary>
    public required IReadOnlyDictionary<ResourceKey, ResourceGraphFlowNode> Nodes { get; init; }
}

internal static class TraceGraphMapper
{
    /// <summary>
    /// Gets the resources that recorded the spans of a trace and the uninstrumented peers that its spans name, in the
    /// order that the trace reached them.
    /// </summary>
    public static IReadOnlyList<OtlpResource> GetInvolvedResources(OtlpTrace trace)
    {
        var resources = new List<OtlpResource>();
        var seen = new HashSet<ResourceKey>();
        foreach (var span in trace.Spans)
        {
            AddResource(span.Source.Resource);
            if (span.UninstrumentedPeer is { } peer)
            {
                AddResource(peer);
            }
        }

        return resources;

        void AddResource(OtlpResource resource)
        {
            if (seen.Add(resource.ResourceKey))
            {
                resources.Add(resource);
            }
        }
    }

    /// <summary>
    /// Creates the resources of the graph of a trace. A resource of the app host is drawn as it is on the resource
    /// graph. What the dashboard has no resource for, such as a source of telemetry without an app host or a peer that
    /// isn't instrumented, is drawn with its name only.
    /// </summary>
    /// <param name="involvedResources">The resources that the trace involved.</param>
    /// <param name="telemetryResources">Every resource that telemetry came from or went to, to tell apart the names that replicas share.</param>
    /// <param name="dashboardResources">The resources of the app host.</param>
    /// <param name="columnsLoc">The strings of the state that a resource of the app host shows.</param>
    /// <param name="iconResolver">The icons of the resources.</param>
    public static TraceGraph Create(
        IReadOnlyList<OtlpResource> involvedResources,
        IReadOnlyList<OtlpResource> telemetryResources,
        IEnumerable<ResourceViewModel> dashboardResources,
        IStringLocalizer<Resources.Columns> columnsLoc,
        IconResolver iconResolver)
    {
        var resourcesByName = dashboardResources.ToDictionary(resource => resource.Name, StringComparers.ResourceName);

        // Composite names aren't unique: ("api-a", "1") and ("api", "a-1") both map to "api-a-1". Leave ambiguous
        // names unmatched rather than drawing a resource of the app host for another source.
        var ambiguousNames = telemetryResources
            .GroupBy(resource => resource.ResourceKey.GetCompositeName(), StringComparers.ResourceName)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparers.ResourceName);

        var resources = new List<ResourceDto>();
        var nodes = new Dictionary<ResourceKey, ResourceGraphFlowNode>();
        foreach (var involved in involvedResources)
        {
            var compositeName = involved.ResourceKey.GetCompositeName();
            var dto = !ambiguousNames.Contains(compositeName) && resourcesByName.TryGetValue(compositeName, out var dashboardResource)
                // The graph of a trace has no relationships between resources, only the calls of the trace.
                ? WithoutEndpoint(ResourceGraphMapper.MapResource(dashboardResource, graphResources: [], resourcesByName, columnsLoc, showHiddenResources: true, iconResolver, tags: []))
                : CreateTelemetryResource(involved, telemetryResources, iconResolver);

            resources.Add(dto);
            nodes[involved.ResourceKey] = new ResourceGraphFlowNode(dto.Name, dto.DisplayName);
        }

        return new TraceGraph { Resources = resources, Nodes = nodes };
    }

    // What a resource is reached at says nothing about a trace, and a resource that the app host doesn't have has none, so
    // the graph of a trace draws every resource the same way.
    private static ResourceDto WithoutEndpoint(ResourceDto resource) => new()
    {
        Name = resource.Name,
        ResourceType = resource.ResourceType,
        DisplayName = resource.DisplayName,
        Uid = resource.Uid,
        ResourceIcon = resource.ResourceIcon,
        StateIcon = resource.StateIcon,
        EndpointUrl = null,
        EndpointText = null,
        ReferencedNames = resource.ReferencedNames,
        Tags = resource.Tags,
        IsHidden = resource.IsHidden
    };

    private static ResourceDto CreateTelemetryResource(OtlpResource resource, IReadOnlyList<OtlpResource> telemetryResources, IconResolver iconResolver)
    {
        var displayName = OtlpHelpers.GetResourceName(resource, telemetryResources);

        // An uninstrumented peer is something that the app calls but that sends no telemetry, such as a database or a web
        // service.
        var icon = iconResolver.ResolveIconName(resource.UninstrumentedPeer ? "GlobeArrowForward" : "Apps", IconSize.Size24, IconVariant.Filled)
            ?? throw new InvalidOperationException($"Couldn't resolve the resource icon for {displayName}.");

        // The name isn't the name of a resource of the app host so it can't clash with one: those don't contain ':'. It
        // carries the instance so that resources with the same composite name stay apart.
        var name = $"telemetry:{resource.ResourceName}:{resource.InstanceId}";

        return new ResourceDto
        {
            Name = name,
            ResourceType = string.Empty,
            DisplayName = displayName,
            Uid = name,
            ResourceIcon = new IconDto
            {
                Path = ResourceGraphMapper.GetIconPathData(icon),
                Color = ColorGenerator.Instance.GetColorVariableByKey(displayName),
                Tooltip = null
            },
            // The dashboard doesn't know the state of a resource that isn't one of the app host. The graph draws no
            // status badge for an empty icon.
            StateIcon = new IconDto
            {
                Path = string.Empty,
                Color = string.Empty,
                Tooltip = null
            },
            EndpointUrl = null,
            EndpointText = null,
            ReferencedNames = [],
            Tags = [],
            IsHidden = false
        };
    }
}
