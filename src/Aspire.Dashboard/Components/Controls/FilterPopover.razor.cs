// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components;

/// <summary>
/// The popover shared by filters: a titled header, a scrolling body of options, and Reset and OK buttons.
/// </summary>
/// <remarks>
/// Lay out options in the body with the <c>filter-options</c>, <c>filter-option</c> and <c>filter-count</c> classes.
/// </remarks>
public partial class FilterPopover
{
    private bool _wasOpened;

    [Inject]
    public required IJSRuntime JS { get; init; }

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

    [Parameter]
    public string? InitialFocusId { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<bool> OpenedChanged { get; set; }

    /// <summary>
    /// Gets or sets whether the filter hides anything. Reset is only enabled while it does.
    /// </summary>
    [Parameter, EditorRequired]
    public required bool IsFiltered { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback OnReset { get; set; }

    [Parameter, EditorRequired]
    public required RenderFragment ChildContent { get; set; }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_wasOpened == Opened)
        {
            return;
        }

        _wasOpened = Opened;
        if (Opened && InitialFocusId is { } id)
        {
            // Unlike Fluent's autofocus, this checks for the element in the browser after a rapid close can remove it.
            await JS.InvokeVoidAsync("focusElement", id);
        }
    }

    private Task OnKeyDownAsync(KeyboardEventArgs args) => args.Key == "Escape" ? CloseAsync() : Task.CompletedTask;

    private async Task CloseAsync()
    {
        await OpenedChanged.InvokeAsync(false);
        // Closing removes the focused element, which would leave keyboard users at the start of the page. Clicking outside
        // the popover also closes it, but doesn't come through here because focus belongs on what was clicked.
        await JS.InvokeVoidAsync("focusElement", AnchorId);
    }
}
