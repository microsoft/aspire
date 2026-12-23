// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components;

public partial class ResourcePaneFilter
{
    internal const string TypesGroupId = "types";
    internal const string StatesGroupId = "states";
    internal const string TagsGroupId = "tags";

    // Types and states start open. Tags open on their own once they filter something.
    // The user's choice to open or close a group wins after that.
    private static readonly string[] s_defaultExpandedGroups = [TypesGroupId, StatesGroupId];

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
        IReadOnlyList<FilterOption>? TrailingOptions = null,
        // Set while a live preset decides which values are checked. Changing a value ends the preset.
        Func<string, bool>? Preset = null,
        Action? BeforeValuesChange = null,
        Func<string, bool>? HideWhenEmpty = null,
        Func<string, string?>? GetTooltip = null,
        Func<string, string, string>? QualifyDuplicateLabel = null);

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

    /// <summary>
    /// Gets or sets whether to show only a button that resets the filters, while any are set. Used in the resource
    /// picker, which is itself a popup, so the filter popover isn't opened from it.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool ResetOnly { get; set; }

    /// <summary>
    /// Raised after the filters are reset.
    /// </summary>
    [Parameter]
    public EventCallback OnReset { get; set; }

    private bool IsFiltered =>
        ShowHiddenResources ||
        Groups().Any(group => group.Preset is not null || group.Values.Values.Any(isVisible => !isVisible) || HidesTrailingOption(group));

    private static bool HidesTrailingOption(FilterGroup group) => group.TrailingOptions?.Any(option => !option.IsVisible()) == true;

    private static bool? GetAllState(FilterGroup group, int selectedCount, int optionCount) =>
        // A live preset still filters future values even when it checks every value currently listed.
        selectedCount == optionCount ? (group.Preset is null ? true : null) : selectedCount == 0 ? false : null;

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

    private IEnumerable<(string Key, bool IsChecked, string Label)> GetLabeledOptions(FilterGroup group, List<KeyValuePair<string, bool>> options)
    {
        var labeledOptions = options.Select(pair => (pair.Key, IsChecked: pair.Value,
            Label: group.GetText?.Invoke(pair.Key) ?? (pair.Key.Length == 0
                ? ResourcesLoc[nameof(Dashboard.Resources.Resources.ResourceFilterOptionEmpty)].Value
                : pair.Key)));
        if (group.QualifyDuplicateLabel is not { } qualifyLabel)
        {
            return labeledOptions;
        }

        var entries = labeledOptions.ToList();
        var byLabel = entries.ToLookup(entry => entry.Label, StringComparer.CurrentCultureIgnoreCase);
        return entries.Select(entry => byLabel[entry.Label].Count() > 1
            ? (entry.Key, entry.IsChecked, qualifyLabel(entry.Key, entry.Label))
            : entry);
    }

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
        group.BeforeValuesChange?.Invoke();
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
        // Selecting (All) during a preset clears it and shows every value, even when its checks already cover them all.
        await SetGroupAsync(group, isVisible || group.Preset is not null);
        await OnChanged.InvokeAsync();
    }

    private async Task SetShowHiddenResourcesAsync(bool value)
    {
        await ShowHiddenResourcesChanged.InvokeAsync(value);
        await OnChanged.InvokeAsync();
    }

    private async Task ResetAsync()
    {
        foreach (var group in Groups())
        {
            await SetGroupAsync(group, isVisible: true);
        }

        if (ShowHiddenResources)
        {
            await ShowHiddenResourcesChanged.InvokeAsync(false);
        }

        await OnChanged.InvokeAsync();
        await OnReset.InvokeAsync();
    }

    private static async Task SetGroupAsync(FilterGroup group, bool isVisible)
    {
        group.BeforeValuesChange?.Invoke();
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
