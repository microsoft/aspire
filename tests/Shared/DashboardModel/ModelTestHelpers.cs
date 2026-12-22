// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Google.Protobuf.WellKnownTypes;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Tests.Shared.DashboardModel;

public static class ModelTestHelpers
{
    public static ResourceViewModel CreateResource(
        string? resourceName = null,
        KnownResourceState? state = null,
        string? displayName = null,
        ImmutableArray<UrlViewModel>? urls = null,
        Dictionary<string, ResourcePropertyViewModel>? properties = null,
        ImmutableArray<EnvironmentVariableViewModel>? environment = null,
        string? resourceType = null,
        string? stateStyle = null,
        HealthStatus? reportHealthStatus = null,
        bool createNullHealthReport = false,
        ImmutableArray<CommandViewModel>? commands = null,
        ImmutableArray<RelationshipViewModel>? relationships = null,
        bool hidden = false,
        string? iconName = null,
        IconVariant? iconVariant = null,
        ImmutableArray<VolumeViewModel>? volumes = null,
        ImmutableArray<HealthReportViewModel>? healthReports = null,
        string? resourceTypeDisplayName = null,
        DateTime? startTimeStamp = null,
        DateTime? stopTimeStamp = null,
        string? stateText = null,
        bool isStateInProgress = false)
    {
        return new ResourceViewModel
        {
            Name = resourceName ?? "Name!",
            ResourceType = resourceType ?? KnownResourceTypes.Container,
            DisplayName = displayName ?? resourceName ?? "Display name!",
            ResourceTypeDisplayName = resourceTypeDisplayName ?? resourceType ?? KnownResourceTypes.Container,
            Uid = Guid.NewGuid().ToString(),
            ReplicaIndex = 0,
            CreationTimeStamp = DateTime.UtcNow,
            StartTimeStamp = startTimeStamp ?? DateTime.UtcNow,
            StopTimeStamp = stopTimeStamp ?? DateTime.UtcNow,
            Environment = environment ?? [],
            Urls = urls ?? [],
            Volumes = volumes ?? [],
            Properties = properties?.ToImmutableDictionary() ?? ImmutableDictionary<string, ResourcePropertyViewModel>.Empty,
            State = stateText ?? state?.ToString(),
            KnownState = state,
            StateStyle = stateStyle,
            IsStateInProgress = isStateInProgress,
            HealthReports = healthReports ?? (reportHealthStatus is null && !createNullHealthReport ? [] : [new HealthReportViewModel("healthcheck", reportHealthStatus, null, null)]),
            Commands = commands ?? [],
            Relationships = relationships ?? [],
            IsHidden = hidden,
            IconName = iconName,
            IconVariant = iconVariant
        };
    }

    /// <summary>
    /// Creates the per-resource slice properties that the AppHost publishes for resources it knew about at startup.
    /// </summary>
    public static Dictionary<string, ResourcePropertyViewModel> CreateSliceProperties(
        IReadOnlyList<string>? slices = null,
        string? inheritedFrom = null,
        bool explicitStart = false,
        string? exclusion = null)
    {
        var properties = new Dictionary<string, ResourcePropertyViewModel>();
        var traitName = KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice;
        properties[traitName] = CreateProperty(traitName, Value.ForList([.. (slices ?? []).Select(Value.ForString)]));
        if (inheritedFrom is not null)
        {
            properties[KnownProperties.Resource.SliceInheritedFrom] = CreateProperty(KnownProperties.Resource.SliceInheritedFrom, Value.ForString(inheritedFrom));
        }
        if (explicitStart)
        {
            properties[KnownProperties.Resource.SliceExplicitStart] = CreateProperty(KnownProperties.Resource.SliceExplicitStart, Value.ForString("True"));
        }
        if (exclusion is not null)
        {
            properties[KnownProperties.Resource.SliceExclusion] = CreateProperty(KnownProperties.Resource.SliceExclusion, Value.ForString(exclusion));
        }

        return properties;

        static ResourcePropertyViewModel CreateProperty(string name, Value value) =>
            new(name, value, isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false);
    }
}
