// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// The resource views' tab strip, shown in the main layout's header. Tabs that don't fit move to an overflow menu, and
/// a compact dropdown replaces the strip when the row is too narrow for it.
/// </summary>
public partial class ResourceTabNavigation : ComponentBase
{
    /// <summary>
    /// The tabs to show, in order.
    /// </summary>
    [Parameter, EditorRequired]
    public required IReadOnlyList<ResourceTabNavigationItem> Tabs { get; set; }

    /// <summary>
    /// Whether any tab has moved to the overflow menu.
    /// </summary>
    [Parameter]
    public bool HasOverflow { get; set; }

    /// <summary>
    /// Whether the active tab is one that has moved to the overflow menu.
    /// </summary>
    [Parameter]
    public bool IsActiveTabOverflowed { get; set; }

    /// <summary>
    /// The compact dropdown's text: the active tab's name, or the landmark name when no tab is active.
    /// </summary>
    [Parameter, EditorRequired]
    public required string CompactText { get; set; }

    /// <summary>
    /// The compact dropdown's icon: the active tab's icon, if there is one.
    /// </summary>
    [Parameter]
    public Icon? CompactIcon { get; set; }

    /// <summary>
    /// Provides the overflow menu's items: the tabs that don't fit the row.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<IList<MenuButtonItem>> OverflowMenuItems { get; set; }

    /// <summary>
    /// Provides the compact dropdown's items: every tab.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<IList<MenuButtonItem>> TabMenuItems { get; set; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }
}

/// <summary>
/// A tab in <see cref="ResourceTabNavigation"/>.
/// </summary>
/// <param name="Id">The tab element's ID, which the overflow script and menu items refer to.</param>
/// <param name="Text">The tab's label.</param>
/// <param name="Icon">The tab's icon.</param>
/// <param name="Href">The tab's link, followed by a click that opens a new browser tab or window.</param>
/// <param name="ErrorCount">The number of unviewed errors shown on the tab, or zero for none.</param>
/// <param name="IsAvailable">Whether the tab applies to the selection. A tab that doesn't still navigates, with a tooltip saying so.</param>
/// <param name="IsActive">Whether the tab is the current view.</param>
/// <param name="OnClick">Handles a click on the tab.</param>
public sealed record ResourceTabNavigationItem(
    string Id,
    string Text,
    Icon Icon,
    string Href,
    int ErrorCount,
    bool IsAvailable,
    bool IsActive,
    EventCallback<MouseEventArgs> OnClick);
