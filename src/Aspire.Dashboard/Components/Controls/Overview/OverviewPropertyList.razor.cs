// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Controls.Overview;

/// <summary>
/// A filterable name/value list for an overview card, with per-row copy buttons and a "N more" expander.
/// The list reserves the space of its unfiltered preview rows and its scrollbar, so filtering or expanding
/// it doesn't resize the card or move its columns.
/// </summary>
public sealed partial class OverviewPropertyList<TItem> : ComponentBase where TItem : IPropertyGridItem
{
    private readonly string _copyIdPrefix = $"overview-property-copy-{Guid.NewGuid():N}";

    /// <summary>
    /// Every item the card can show, regardless of filters. Sizes the name column and gives copy buttons stable IDs.
    /// </summary>
    [Parameter, EditorRequired]
    public required IReadOnlyList<TItem> AllItems { get; set; }

    /// <summary>
    /// The items that match the current filters, in display order.
    /// </summary>
    [Parameter, EditorRequired]
    public required IReadOnlyList<TItem> Items { get; set; }

    /// <summary>
    /// The number of items shown when the text filter is empty. Reserves the list's height while filtering.
    /// </summary>
    [Parameter, EditorRequired]
    public required int UnfilteredCount { get; set; }

    [Parameter, EditorRequired]
    public required int PreviewCount { get; set; }

    [Parameter]
    public string Filter { get; set; } = string.Empty;

    [Parameter]
    public EventCallback<string> FilterChanged { get; set; }

    [Parameter, EditorRequired]
    public required string FilterLabel { get; set; }

    [Parameter, EditorRequired]
    public required string EmptyText { get; set; }

    [Parameter, EditorRequired]
    public required string NoMatchesText { get; set; }

    /// <summary>
    /// The ID of the card title that names the scrollable list region.
    /// </summary>
    [Parameter, EditorRequired]
    public required string LabelledBy { get; set; }

    [Parameter]
    public bool Expanded { get; set; }

    [Parameter]
    public EventCallback OnToggleExpanded { get; set; }

    /// <summary>
    /// Returns the complete value to copy, which can differ from the shortened value displayed.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<TItem, string?> CopyText { get; set; }

    [Parameter]
    public EventCallback<TItem> IsValueMaskedChanged { get; set; }

    [Parameter]
    public Dictionary<string, ComponentMetadata>? ValueComponents { get; set; }

    [Parameter]
    public string? GridClass { get; set; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.Resources> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Dashboard.Resources.TerminalStrings> TerminalLoc { get; init; }

    /// <summary>
    /// Whether the list can scroll, so its card header should reserve the same scrollbar gutter.
    /// </summary>
    public static bool CanScroll(int unfilteredCount, int previewCount) => unfilteredCount > previewCount;

    private Task OnFilterChangedAsync(string? value) => FilterChanged.InvokeAsync(value ?? string.Empty);

    // Size the name column from every item, not just the visible rows, so filtering and expanding don't move the
    // value column. `ch` approximates a name's rendered width; long names hit the cap and truncate with a tooltip.
    private string GetGridColumns()
    {
        var longestName = AllItems.Count == 0 ? 0 : AllItems.Max(i => i.Name.Length);
        return string.Create(CultureInfo.InvariantCulture, $"minmax(0, clamp(6rem, calc({longestName}ch + var(--aspire-space-2)), min(35%, 12rem))) minmax(0, 1fr)");
    }

    private int IndexOf(TItem item)
    {
        for (var i = 0; i < AllItems.Count; i++)
        {
            if (EqualityComparer<TItem>.Default.Equals(AllItems[i], item))
            {
                return i;
            }
        }

        return -1;
    }
}
