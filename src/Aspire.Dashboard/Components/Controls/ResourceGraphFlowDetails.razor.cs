// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using ResourceStrings = Aspire.Dashboard.Resources.Resources;

namespace Aspire.Dashboard.Components.Controls;

/// <summary>
/// The calls from one resource of the resource graph to another, summarized from traces, with links to the traces.
/// </summary>
public sealed partial class ResourceGraphFlowDetails : ComponentBase
{
    private readonly string _titleId = $"graph-flow-details-title-{Guid.NewGuid():N}";

    [Inject]
    public required IStringLocalizer<ResourceStrings> Loc { get; init; }

    [Inject]
    public required BrowserTimeProvider TimeProvider { get; init; }

    [Parameter, EditorRequired]
    public required ResourceGraphFlowEdge Edge { get; set; }

    /// <summary>
    /// Gets or sets how far back the calls were summarized, for example "5m".
    /// </summary>
    [Parameter, EditorRequired]
    public required string WindowText { get; set; }

    [Parameter]
    public EventCallback OnClose { get; set; }

    /// <summary>
    /// Gets or sets the icon of the resource that made the calls, when it is known.
    /// </summary>
    [Parameter]
    public Icon? SourceIcon { get; set; }

    /// <summary>
    /// Gets or sets the color of the resource that made the calls, as on the graph.
    /// </summary>
    [Parameter]
    public string SourceColor { get; set; } = "currentColor";

    /// <summary>
    /// Gets or sets the icon of the resource that received the calls, when it is known.
    /// </summary>
    [Parameter]
    public Icon? TargetIcon { get; set; }

    /// <summary>
    /// Gets or sets the color of the resource that received the calls, as on the graph.
    /// </summary>
    [Parameter]
    public string TargetColor { get; set; } = "currentColor";

    // The swatch of healthy calls blends from one resource's color into the other's, like their line on the graph.
    private string SwatchStyle => $"--flow-source-color: {SourceColor}; --flow-target-color: {TargetColor}";

    private string SeverityClass => Edge.Severity switch
    {
        FlowSeverity.Error => "error",
        FlowSeverity.Warning => "warning",
        _ => "ok"
    };

    private string SeverityText => Edge.Severity switch
    {
        FlowSeverity.Error => Loc[nameof(ResourceStrings.GraphFlowLegendFailing)],
        FlowSeverity.Warning => Loc[nameof(ResourceStrings.GraphFlowLegendDegraded)],
        _ => Loc[nameof(ResourceStrings.GraphFlowLegendHealthy)]
    };
}
