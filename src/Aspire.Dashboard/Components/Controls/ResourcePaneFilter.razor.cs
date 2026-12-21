// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components;

public partial class ResourcePaneFilter
{
    private static readonly HealthBucket[] s_overviewStatuses = Enum.GetValues<HealthBucket>();

    // Types and states are what most filtering needs, so they start open. Health and tags open on their own once
    // they filter something. The user's choice to open or close a group wins after that.
    private static readonly string[] s_defaultExpandedGroups = ["types", "states"];

    private readonly Dictionary<string, bool> _expandedOverrides = new(StringComparer.Ordinal);
    private bool _isOpen;
    private FluentButton? _button;

    /// <summary>
    /// A set of values the pane can be filtered by, such as the resource types.
    /// </summary>
    public sealed record FilterGroup(
        string Id,
        string Header,
        ConcurrentDictionary<string, bool> Values,
        Func<ResourceViewModel, IEnumerable<string>> GetKeys,
        Func<string, string>? GetText = null,
        IReadOnlyList<FilterOption>? TrailingOptions = null);

    /// <summary>
    /// An option listed after a group's values that isn't one of them, such as telemetry sources after the resource
    /// types. It counts in the group's "All" option, summary and reset like the values do.
    /// </summary>
    public sealed record FilterOption(
        string Key,
        string Label,
        Func<int> GetCount,
        Func<bool> IsVisible,
        Func<bool, Task> SetVisibleAsync);

    [Parameter, EditorRequired]
    public required string ButtonId { get; set; }

    [Parameter, EditorRequired]
    public required string Title { get; set; }

    [Parameter, EditorRequired]
    public required Func<IReadOnlyList<FilterGroup>> Groups { get; set; }

    /// <summary>
    /// Gets or sets the resources that value counts are taken from, whatever the other filters hide.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<IEnumerable<ResourceViewModel>> Resources { get; set; }

    [Parameter, EditorRequired]
    public required HealthBucket? OverviewStatusFilter { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<HealthBucket?> OverviewStatusFilterChanged { get; set; }

    /// <summary>
    /// Raised after a filter value changes, so the pane applies it.
    /// </summary>
    [Parameter, EditorRequired]
    public required EventCallback OnChanged { get; set; }

    /// <summary>
    /// Gets or sets whether resources marked hidden are listed. Unlike the groups' values, the default is off.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool ShowHiddenResources { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<bool> ShowHiddenResourcesChanged { get; set; }

    /// <summary>
    /// Gets or sets how many resources are marked hidden, whether or not they are shown.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<int> GetHiddenResourceCount { get; set; }

    private bool IsFiltered =>
        OverviewStatusFilter is not null || ShowHiddenResources ||
        Groups().Any(group => group.Values.Values.Any(isVisible => !isVisible) || HidesTrailingOption(group));

    private List<SelectViewModel<HealthBucket?>> GetOverviewStatusOptions() =>
    [
        new() { Id = null, Name = ControlsStringsLoc[nameof(ControlsStrings.LabelAll)] },
        .. s_overviewStatuses.Select(status => new SelectViewModel<HealthBucket?>
        {
            Id = status,
            Name = ResourcesLoc[ResourcesLayout.GetHealthBucketLabelKey(status)]
        })
    ];

    private Task SetOverviewStatusAsync(SelectViewModel<HealthBucket?>? option) =>
        OverviewStatusFilterChanged.InvokeAsync(option?.Id);

    private static bool HidesTrailingOption(FilterGroup group) => group.TrailingOptions?.Any(option => !option.IsVisible()) == true;

    private void TogglePopover() => _isOpen = !_isOpen;

    private async Task FocusButtonAsync()
    {
        if (_button is not null)
        {
            await _button.Element.FocusAsync(preventScroll: true);
        }
    }

    private bool IsExpanded(FilterGroup group, List<KeyValuePair<string, bool>> options) =>
        _expandedOverrides.TryGetValue(group.Id, out var expanded)
            ? expanded
            : s_defaultExpandedGroups.Contains(group.Id) || options.Any(pair => !pair.Value) || HidesTrailingOption(group);

    private void ToggleGroup(string groupId, bool isExpanded) => _expandedOverrides[groupId] = !isExpanded;

    private Dictionary<string, Dictionary<string, int>> GetCounts(IReadOnlyList<FilterGroup> groups)
    {
        // Each value shows how many resources it matches, whatever the other filters, so hiding a value doesn't change
        // the counts. The keys are those the filter itself uses, so the counts use the dictionary's comparer.
        var resources = Resources().ToList();
        var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var counts = new Dictionary<string, int>(group.Values.Comparer);
            foreach (var resource in resources)
            {
                foreach (var key in group.GetKeys(resource))
                {
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }

            result[group.Id] = counts;
        }

        return result;
    }

    private async Task SetValueAsync(FilterGroup group, string key, bool isVisible)
    {
        group.Values[key] = isVisible;
        await OnChanged.InvokeAsync();
    }

    private async Task SetOptionAsync(FilterOption option, bool isVisible)
    {
        await option.SetVisibleAsync(isVisible);
        await OnChanged.InvokeAsync();
    }

    private async Task SetAllAsync(FilterGroup group, bool isVisible)
    {
        await SetGroupAsync(group, isVisible);
        await OnChanged.InvokeAsync();
    }

    private async Task SetShowHiddenResourcesAsync(bool value)
    {
        await ShowHiddenResourcesChanged.InvokeAsync(value);
        await OnChanged.InvokeAsync();
    }

    private async Task ResetAsync()
    {
        await OverviewStatusFilterChanged.InvokeAsync(null);

        foreach (var group in Groups())
        {
            await SetGroupAsync(group, isVisible: true);
        }

        if (ShowHiddenResources)
        {
            await ShowHiddenResourcesChanged.InvokeAsync(false);
        }

        await OnChanged.InvokeAsync();
    }

    private static async Task SetGroupAsync(FilterGroup group, bool isVisible)
    {
        foreach (var key in group.Values.Keys)
        {
            group.Values[key] = isVisible;
        }

        foreach (var option in group.TrailingOptions ?? [])
        {
            await option.SetVisibleAsync(isVisible);
        }
    }
}
