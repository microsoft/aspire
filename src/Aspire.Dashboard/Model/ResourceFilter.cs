// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Dashboard.Model;

internal sealed class ResourceFilter
{
    public const string RunningUnhealthyStateKey = $"{nameof(KnownResourceState.Running)}:Unhealthy";
    public const string ExitedNonZeroStateKey = $"{nameof(KnownResourceState.Exited)}:NonZero";
    public const string FinishedNonZeroStateKey = $"{nameof(KnownResourceState.Finished)}:NonZero";
    private const string CustomSuccessSuffix = ":Success";
    private const string CustomInProgressSuffix = ":InProgress";

    public enum CustomStateKind
    {
        None,
        Success,
        InProgress
    }

    public string TextFilter { get; set; } = "";
    public bool ShowHiddenResources { get; set; }
    public ConcurrentDictionary<string, bool> ResourceTypesToVisibility { get; } = new(StringComparers.ResourceName);
    public ConcurrentDictionary<string, bool> ResourceStatesToVisibility { get; } = new(StringComparers.ResourceState);
    public ConcurrentDictionary<string, bool> ResourceTagsToVisibility { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ResourceTagsByResource { get; set; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparers.ResourceName);

    public bool Matches(ResourceViewModel resource) => Matches(resource, TextFilter);

    // Grouped views pass an empty text filter when they also need to match against the group name.
    public bool Matches(ResourceViewModel resource, string textFilter, bool ignoreResourceType = false)
    {
        return (ignoreResourceType || IsKeyValueTrue(resource.ResourceType, ResourceTypesToVisibility))
               && IsKeyValueTrue(GetStateKey(resource), ResourceStatesToVisibility)
               && IsResourceTagVisible(resource)
               && (textFilter.Length == 0 || resource.MatchesFilter(textFilter))
               && !resource.IsResourceHidden(ShowHiddenResources);
    }

    // Reserve the suffix after the last ':' for classification. A state label can itself contain colons.
    public static string GetStateKey(ResourceViewModel resource) =>
        GetDerivedStateKey(resource) ?? (GetCustomStateKind(resource) switch
        {
            CustomStateKind.Success => $"{resource.State}{CustomSuccessSuffix}",
            CustomStateKind.InProgress => $"{resource.State}{CustomInProgressSuffix}",
            _ => $"{resource.State}:"
        });

    public static string? GetDerivedStateKey(ResourceViewModel resource) =>
        resource.KnownState switch
        {
            KnownResourceState.Running when resource.HealthStatus == HealthStatus.Unhealthy => RunningUnhealthyStateKey,
            KnownResourceState.Exited when resource.TryGetNonZeroExitCode(out _) => ExitedNonZeroStateKey,
            KnownResourceState.Finished when resource.TryGetNonZeroExitCode(out _) => FinishedNonZeroStateKey,
            _ => null
        };

    public static bool IsDerivedAttentionStateKey(string key) =>
        key is RunningUnhealthyStateKey or ExitedNonZeroStateKey or FinishedNonZeroStateKey;

    public static CustomStateKind GetCustomStateKind(ResourceViewModel resource) => resource switch
    {
        { KnownState: not null } or { StateStyle: KnownResourceStateStyles.Error or KnownResourceStateStyles.Warning } => CustomStateKind.None,
        { StateStyle: KnownResourceStateStyles.Success } => CustomStateKind.Success,
        { IsStateInProgress: true } => CustomStateKind.InProgress,
        _ => CustomStateKind.None
    };

    public static CustomStateKind GetCustomStateKind(string key) =>
        key.EndsWith(CustomSuccessSuffix, StringComparison.Ordinal) ? CustomStateKind.Success :
        key.EndsWith(CustomInProgressSuffix, StringComparison.Ordinal) ? CustomStateKind.InProgress : CustomStateKind.None;

    public static string GetStateName(string key) => key[..key.LastIndexOf(':')];

    private bool IsResourceTagVisible(ResourceViewModel resource)
    {
        if (ResourceTagsToVisibility.IsEmpty)
        {
            return true;
        }

        if (!ResourceTagsByResource.TryGetValue(resource.DisplayName, out var tags) || tags.Count == 0)
        {
            return IsKeyValueTrue(string.Empty, ResourceTagsToVisibility);
        }

        return tags.Any(tag => IsKeyValueTrue(tag, ResourceTagsToVisibility));
    }

    private static bool IsKeyValueTrue(string key, IDictionary<string, bool> dictionary) =>
        dictionary.TryGetValue(key, out var value) && value;
}
