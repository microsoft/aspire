// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// A resource's row in the resource list: a picker row in the sidebar, or a table row with columns when the list fills
/// the page.
/// </summary>
public partial class ResourcePaneRow : ComponentBase
{
    /// <summary>
    /// What the row shows about its resource.
    /// </summary>
    [Parameter, EditorRequired]
    public required ResourcePaneRowModel Model { get; set; }

    /// <summary>
    /// Which of the resource list's views the row is in.
    /// </summary>
    [Parameter]
    public ResourcePaneRowView View { get; set; }

    /// <summary>
    /// Whether the list uses the compact density, which fits a resource on one line.
    /// </summary>
    [Parameter]
    public bool IsCompact { get; set; }

    /// <summary>
    /// The list's text filter, which is highlighted in the resource's name.
    /// </summary>
    [Parameter]
    public string? FilterText { get; set; }

    /// <summary>
    /// Handles a click on the row link.
    /// </summary>
    [Parameter]
    public EventCallback<MouseEventArgs> OnClick { get; set; }

    /// <summary>
    /// Handles a click on a parent row's expand toggle.
    /// </summary>
    [Parameter]
    public EventCallback<MouseEventArgs> OnToggleCollapse { get; set; }

    /// <summary>
    /// The resource's actions, at the end of the row.
    /// </summary>
    [Parameter, EditorRequired]
    public required RenderFragment Actions { get; set; }

    /// <summary>
    /// The resource's telemetry insights, shown before the actions in the table view.
    /// </summary>
    [Parameter]
    public RenderFragment? Insights { get; set; }

    /// <summary>
    /// A parameter's value, shown in the endpoints column of the table view.
    /// </summary>
    [Parameter]
    public RenderFragment? ParameterValue { get; set; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Resources> ResourcesLoc { get; init; }

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Columns> ColumnsLoc { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Inject]
    public required IconResolver IconResolver { get; init; }

    private int Depth => Model.Row?.Depth ?? 0;

    private string GetRowClass(string viewClass) =>
        string.Join(' ', new[]
        {
            "resource-row",
            viewClass,
            Model.Resource.IsParameter ? "resource-row-kind-parameter" : "resource-row-kind-resource",
            Model.IsSelected ? "selected" : null,
            Model.IsHidden ? "resource-row-hidden" : null,
            Model.UnavailableReason is not null ? "resource-row-unavailable" : null
        }.Where(c => c is not null));

    private Dictionary<string, object> GetRowLinkAttributes()
    {
        var attributes = new Dictionary<string, object>
        {
            ["class"] = "resource-row-link",
            ["href"] = Model.Href,
            ["data-resource-depth"] = Depth,
            ["aria-label"] = Model.Name,
            ["aria-description"] = Model.AccessibilityDescription,
            ["data-resource-drag-handle"] = Model.CanReorder,
            ["aria-keyshortcuts"] = $"{(Model.CanReorder ? "Alt+ArrowUp Alt+ArrowDown " : null)}{(Model.Row is not null ? "ArrowLeft ArrowRight" : null)}".Trim()
        };
        if (Depth != 0)
        {
            attributes["style"] = $"--resource-row-depth: {Depth}";
        }
        if (Model.AriaCurrent is { } ariaCurrent)
        {
            attributes["aria-current"] = ariaCurrent;
        }
        if (Model.UnavailableReason is { } reason)
        {
            attributes["data-tooltip"] = reason;
            attributes["data-resource-unavailable-reason"] = reason;
        }
        if (Model.CanReorder)
        {
            attributes["draggable"] = "true";
        }
        return attributes;
    }

    // The time a row shows, in the sidebar and in the full canvas's health column: when the resource stopped, once it
    // has, rather than when it started, since "Started 3 h ago" says little about a resource that exited a minute ago.
    // Older app hosts don't report a stop time, so a stopped resource without one still shows when it started.
    private (string Label, DateTime Time)? GetRowTime(ResourceViewModel resource) =>
        resource.IsStopped() && resource.StopTimeStamp is { } stopTimeStamp
            ? (Loc[nameof(Resources.Layout.ResourceHeaderStopped)], stopTimeStamp)
            : resource.StartTimeStamp is { } startTimeStamp
                ? (Loc[nameof(Resources.Layout.ResourceHeaderStarted)], startTimeStamp)
                : null;

    // The tooltip: only the exact time, for example "2:30:45 PM", since the row already shows the age.
    private string GetRowTimeTooltip((string Label, DateTime Time) rowTime) => FormatHelpers.FormatTooltipDateTime(TimeProvider, rowTime.Time);

    // The accessible name, for example "Stopped 1m ago (2:30:45 PM)". Unlike the tooltip, it contains the
    // short age the row shows, so the accessible name includes the visible text (WCAG 2.5.3, label in name:
    // https://www.w3.org/WAI/WCAG22/Understanding/label-in-name).
    private string GetRowTimeDescription((string Label, DateTime Time) rowTime, string tooltip) => $"{GetRowTimeText(rowTime)} ({tooltip})";

    // What a row shows: the verb, so a stopped resource doesn't read as running, and a short age ("Started 7m ago").
    private string GetRowTimeText((string Label, DateTime Time) rowTime)
    {
        var age = DashboardUIHelpers.FormatTimeAgo(
            TimeProvider.GetUtcNow() - new DateTimeOffset(rowTime.Time),
            Loc,
            useShortFormat: true,
            lessThanMinuteText: Loc[nameof(Resources.Layout.ResourceStartedAgeNow)]);

        return $"{rowTime.Label} {age}";
    }
}

/// <summary>
/// The resource list's views, which render a resource's row differently.
/// </summary>
public enum ResourcePaneRowView
{
    /// <summary>
    /// The sidebar's picker rows, beside the selected resource's content.
    /// </summary>
    Sidebar,

    /// <summary>
    /// The table rows, with columns, of the list that fills the page.
    /// </summary>
    Table
}

/// <summary>
/// What a <see cref="ResourcePaneRow"/> shows about its resource.
/// </summary>
public sealed class ResourcePaneRowModel
{
    /// <summary>
    /// The row's resource.
    /// </summary>
    public required ResourceViewModel Resource { get; init; }

    /// <summary>
    /// The resource's place in the nested list, or <see langword="null"/> when the list is flat.
    /// </summary>
    public required ResourceGridViewModel? Row { get; init; }

    /// <summary>
    /// For each nesting level, whether the tree guide continues past the row, or <see langword="null"/> when the list
    /// is flat.
    /// </summary>
    public required IReadOnlyList<bool>? TreeGuides { get; init; }

    /// <summary>
    /// The name the row shows and selects.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The link that selects the resource.
    /// </summary>
    public required string Href { get; init; }

    /// <summary>
    /// Whether the resource is selected.
    /// </summary>
    public required bool IsSelected { get; init; }

    /// <summary>
    /// The row link's <c>aria-current</c> value, or <see langword="null"/> when the resource isn't selected.
    /// </summary>
    public required string? AriaCurrent { get; init; }

    /// <summary>
    /// Whether no resource is selected, so the list's All resources row is.
    /// </summary>
    public required bool IsAllSelected { get; init; }

    /// <summary>
    /// The resource's state, such as "Running".
    /// </summary>
    public required string StateText { get; init; }

    /// <summary>
    /// The resource's type, such as "Project".
    /// </summary>
    public required string TypeLabel { get; init; }

    /// <summary>
    /// The row link's accessible description: the state, type, relationships and anything else the row only shows.
    /// </summary>
    public required string AccessibilityDescription { get; init; }

    /// <summary>
    /// The number of unviewed error logs, or zero for none.
    /// </summary>
    public required int ErrorCount { get; init; }

    /// <summary>
    /// The resource's URLs, for the table view's URLs column.
    /// </summary>
    public required List<DisplayedUrl> Urls { get; init; }

    /// <summary>
    /// Whether another resource shares the resource's display name.
    /// </summary>
    public required bool HasMultipleReplicas { get; init; }

    /// <summary>
    /// Whether the row can be dragged, or moved with the keyboard, to reorder the list.
    /// </summary>
    public required bool CanReorder { get; init; }

    /// <summary>
    /// The name of the parent the row reorders among the children of.
    /// </summary>
    public required string ReorderParentName { get; init; }

    /// <summary>
    /// Why the resource's content isn't available for the current view, or <see langword="null"/> when it is.
    /// </summary>
    public required string? UnavailableReason { get; init; }

    /// <summary>
    /// Whether the resource is hidden, so it's only listed when hidden resources are shown.
    /// </summary>
    public required bool IsHidden { get; init; }

    /// <summary>
    /// The resource icon's color.
    /// </summary>
    public required string IconColor { get; init; }
}
