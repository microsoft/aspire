// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// The resource views' page header: the button that collapses the resource list, and the icon and title of what the
/// page is scoped to. When the list is collapsed, or on a narrow layout, the title is a button that opens the list.
/// </summary>
public partial class ResourcesLayoutHeader : ComponentBase
{
    /// <summary>
    /// Whether the layout is wide enough for the resource list to sit beside the content.
    /// </summary>
    [Parameter]
    public bool IsDesktop { get; set; }

    /// <summary>
    /// Whether the desktop resource list is collapsed, so the title opens it as a popover.
    /// </summary>
    [Parameter]
    public bool IsPaneCollapsed { get; set; }

    /// <summary>
    /// Whether the collapsed resource list's popover is open.
    /// </summary>
    [Parameter]
    public bool IsPickerOpen { get; set; }

    /// <summary>
    /// Whether the narrow layout's resource list sheet is open.
    /// </summary>
    [Parameter]
    public bool IsDrawerOpen { get; set; }

    /// <summary>
    /// The ID of the button that opens the collapsed resource list's popover, which labels the popover.
    /// </summary>
    [Parameter, EditorRequired]
    public required string PickerButtonId { get; set; }

    /// <summary>
    /// The page's title.
    /// </summary>
    [Parameter, EditorRequired]
    public required string Title { get; set; }

    /// <summary>
    /// The icon shown before the title.
    /// </summary>
    [Parameter, EditorRequired]
    public required ResourcesLayoutHeaderIcon Icon { get; set; }

    /// <summary>
    /// Whether the page renders its own title, in place of <see cref="Icon"/> and <see cref="Title"/>.
    /// </summary>
    [Parameter]
    public bool HasPageTitle { get; set; }

    /// <summary>
    /// Whether the title names a resource that wasn't found.
    /// </summary>
    [Parameter]
    public bool IsNotFound { get; set; }

    /// <summary>
    /// A link to the replicas that replaced a resource that wasn't found, if there are any.
    /// </summary>
    [Parameter]
    public string? ReplacementHref { get; set; }

    /// <summary>
    /// The text of the link in <see cref="ReplacementHref"/>.
    /// </summary>
    [Parameter]
    public string? ReplacementText { get; set; }

    [Parameter]
    public EventCallback<MouseEventArgs> OnTogglePane { get; set; }

    [Parameter]
    public EventCallback<MouseEventArgs> OnTogglePicker { get; set; }

    [Parameter]
    public EventCallback<MouseEventArgs> OnOpenDrawer { get; set; }

    [Inject]
    public required IStringLocalizer<Resources.Layout> Loc { get; init; }

    private string IconClass => Icon.Class is { } iconClass ? $"resource-header-icon {iconClass}" : "resource-header-icon";
}

/// <summary>
/// The icon in <see cref="ResourcesLayoutHeader"/>.
/// </summary>
/// <param name="Value">The icon.</param>
/// <param name="Color">The icon's color.</param>
/// <param name="CustomColor">The icon's color when <paramref name="Color"/> is <see cref="Color.Custom"/>.</param>
/// <param name="Class">An extra class for the icon's container, such as <c>neutral</c> for a dashed outline.</param>
/// <param name="Resource">The resource the icon is for, which adds its persistent container badge.</param>
public sealed record ResourcesLayoutHeaderIcon(
    Icon Value,
    Color Color,
    string? CustomColor = null,
    string? Class = null,
    ResourceViewModel? Resource = null);
