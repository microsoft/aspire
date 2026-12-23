// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Aspire.Dashboard.Components;

/// <summary>
/// The popover shared by filters: a titled header, a scrolling body of options, and Reset and OK buttons.
/// </summary>
/// <remarks>
/// Lay out options in the body with the <c>filter-options</c>, <c>filter-option</c> and <c>filter-count</c> classes.
/// </remarks>
public partial class FilterPopover
{
    /// <summary>
    /// Gets or sets the id of the button that opens the popover. The button's style must set
    /// <c>anchor-name: --{AnchorId}</c>.
    /// </summary>
    [Parameter, EditorRequired]
    public required string AnchorId { get; set; }

    [Parameter, EditorRequired]
    public required string Title { get; set; }

    /// <summary>
    /// Gets or sets a class added to the popover that identifies the filter.
    /// </summary>
    [Parameter]
    public string? Class { get; set; }

    [Parameter, EditorRequired]
    public required bool Opened { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<bool> OpenedChanged { get; set; }

    /// <summary>
    /// Gets or sets whether the filter hides anything. Reset is only enabled while it does.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool IsFiltered { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback OnReset { get; set; }

    /// <summary>
    /// Raised after Escape closes the popover, so the owner can return focus to its button.
    /// </summary>
    [Parameter]
    public EventCallback OnEscape { get; set; }

    [Parameter, EditorRequired]
    public required RenderFragment ChildContent { get; set; }

    private async Task OnKeyDownAsync(KeyboardEventArgs args)
    {
        if (args.Key == "Escape")
        {
            await OpenedChanged.InvokeAsync(false);
            await OnEscape.InvokeAsync();
        }
    }
}
