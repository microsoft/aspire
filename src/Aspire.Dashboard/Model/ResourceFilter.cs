// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Dashboard.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Dashboard.Model;

// Keep this enum outside the component so Blazor's OpenComponent does not preserve its
// inherited Enum.GetValues(Type), which requires dynamic code under Native AOT.
public enum HealthBucket
{
    Running,
    Pending,
    Attention,
    Finished,
    NotStarted,
    Unknown
}

internal sealed class ResourceFilter
{
    // State keys have the form "{State}:{Variant}", for example "Running:" or "Initializing: Azure:InProgress".
    // The variant separates resources with the same state text that the Overview counts under different statuses,
    // and degraded resources, which it counts as Running but which need their own checkbox to be found or hidden.
    // It follows the last ':' because a state label can itself contain colons. Only known states have no variant:
    // the state dictionary ignores case, so a custom state such as "running" must not share the known "Running:" key.
    private const string UnhealthyVariant = "Unhealthy";
    private const string DegradedVariant = "Degraded";
    private const string NonZeroVariant = "NonZero";
    private const string SuccessVariant = "Success";
    private const string InProgressVariant = "InProgress";
    private const string AttentionVariant = "Attention";
    private const string CustomVariant = "Custom";

    public const string RunningUnhealthyStateKey = $"{nameof(KnownResourceState.Running)}:{UnhealthyVariant}";
    public const string RunningDegradedStateKey = $"{nameof(KnownResourceState.Running)}:{DegradedVariant}";
    public const string ExitedNonZeroStateKey = $"{nameof(KnownResourceState.Exited)}:{NonZeroVariant}";
    public const string FinishedNonZeroStateKey = $"{nameof(KnownResourceState.Finished)}:{NonZeroVariant}";

    public string TextFilter { get; set; } = "";
    public bool ShowHiddenResources { get; set; }

    // An Overview status selected as a live filter. Unlike state choices, it also covers states that appear later.
    public HealthBucket? StatusPreset { get; private set; }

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
               && MatchesState(resource)
               && IsResourceTagVisible(resource)
               && (textFilter.Length == 0 || resource.MatchesFilter(textFilter))
               && !resource.IsResourceHidden(ShowHiddenResources);
    }

    public bool IsStateVisible(string stateKey) =>
        StatusPreset is { } status ? GetHealthBucket(stateKey) == status : IsKeyValueTrue(stateKey, ResourceStatesToVisibility);

    public void SetStatusPreset(HealthBucket? status)
    {
        // Selecting or clearing a preset replaces the state choices, so clearing it shows every state.
        foreach (var key in ResourceStatesToVisibility.Keys)
        {
            ResourceStatesToVisibility[key] = true;
        }

        StatusPreset = status;
    }

    // Keeps the preset's current checks as ordinary state choices, which no longer apply to states that appear later.
    public void FreezeStatusPreset()
    {
        if (StatusPreset is null)
        {
            return;
        }

        foreach (var key in ResourceStatesToVisibility.Keys)
        {
            ResourceStatesToVisibility[key] = IsStateVisible(key);
        }

        StatusPreset = null;
    }

    private bool MatchesState(ResourceViewModel resource) =>
        IsStateVisible(GetStateKey(resource)) &&
        // A preset lists what its Overview count includes, which leaves out hidden resources and parameters that have a value.
        (StatusPreset is null ||
            ((!resource.IsParameter || resource.HasMissingParameterValueState()) && !resource.IsResourceHidden(showHiddenResources: false)));

    public static string GetStateKey(ResourceViewModel resource) => resource switch
    {
        { KnownState: KnownResourceState.Running, HealthStatus: HealthStatus.Unhealthy } => RunningUnhealthyStateKey,
        { KnownState: KnownResourceState.Running, HealthStatus: HealthStatus.Degraded } => RunningDegradedStateKey,
        { KnownState: KnownResourceState.Exited } when resource.TryGetNonZeroExitCode(out _) => ExitedNonZeroStateKey,
        { KnownState: KnownResourceState.Finished } when resource.TryGetNonZeroExitCode(out _) => FinishedNonZeroStateKey,
        { KnownState: null, StateStyle: KnownResourceStateStyles.Success } => $"{resource.State}:{SuccessVariant}",
        // Integrations report failures as styled custom states, for example "Failed to Provision" with the error style.
        // Errors and warnings share a variant because they have the same Overview status, so they need only one checkbox.
        { KnownState: null, StateStyle: KnownResourceStateStyles.Error or KnownResourceStateStyles.Warning } => $"{resource.State}:{AttentionVariant}",
        _ when resource.IsCustomStateInProgress() => $"{resource.State}:{InProgressVariant}",
        { KnownState: null } => $"{resource.State}:{CustomVariant}",
        _ => $"{resource.State}:"
    };

    public static bool IsDerivedStateKey(string key) =>
        key is RunningUnhealthyStateKey or RunningDegradedStateKey or ExitedNonZeroStateKey or FinishedNonZeroStateKey;

    public static string GetStateName(string key) => key[..key.LastIndexOf(':')];

    private static string GetStateVariant(string key) => key[(key.LastIndexOf(':') + 1)..];

    // Both the Overview counts and the State filter classify by state key, so they always agree.
    public static HealthBucket GetHealthBucket(ResourceViewModel resource) => GetHealthBucket(GetStateKey(resource));

    public static HealthBucket GetHealthBucket(string stateKey) => GetStateVariant(stateKey) switch
    {
        UnhealthyVariant or NonZeroVariant or AttentionVariant => HealthBucket.Attention,
        SuccessVariant or DegradedVariant => HealthBucket.Running,
        InProgressVariant => HealthBucket.Pending,
        CustomVariant => HealthBucket.Unknown,
        _ => Enum.TryParse<KnownResourceState>(GetStateName(stateKey), out var state) ? GetHealthBucket(state) : HealthBucket.Unknown
    };

    private static HealthBucket GetHealthBucket(KnownResourceState state) => state switch
    {
        KnownResourceState.FailedToStart or KnownResourceState.RuntimeUnhealthy or KnownResourceState.UnresolvedParameters or KnownResourceState.ValueMissing => HealthBucket.Attention,
        KnownResourceState.Running => HealthBucket.Running,
        KnownResourceState.Starting or KnownResourceState.Building or KnownResourceState.Waiting or KnownResourceState.Stopping => HealthBucket.Pending,
        KnownResourceState.Finished or KnownResourceState.Exited => HealthBucket.Finished,
        KnownResourceState.NotStarted => HealthBucket.NotStarted,
        _ => HealthBucket.Unknown
    };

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
