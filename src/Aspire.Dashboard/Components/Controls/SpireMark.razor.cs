// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Controls;

public partial class SpireMark
{
    internal const int MaxCount = 4;

    [Parameter]
    [EditorRequired]
    public int Count { get; set; } = 1;

    [Parameter]
    public string? Tooltip { get; set; }

    [Parameter]
    public bool LiveTooltip { get; set; }
}
