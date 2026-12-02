// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Controls;

public partial class ParameterValueColumnDisplay
{
    [Inject]
    public required IStringLocalizer<ControlsStrings> Loc { get; init; }

    [Parameter, EditorRequired]
    public required ResourceViewModel Resource { get; set; }

    [Parameter, EditorRequired]
    public required Func<ResourceViewModel, CommandViewModel, Task> OnExecuteCommandAsync { get; set; }

    [Parameter, EditorRequired]
    public required Func<ResourceViewModel, CommandViewModel, bool> IsCommandExecuting { get; set; }

    internal static string? GetTooltip(ResourceViewModel resource) =>
        GetParameterValue(resource) is { IsSensitive: false } value ? value.Value : null;

    private static (string? Value, bool IsSensitive, bool IsUnresolved) GetParameterValue(ResourceViewModel resource)
    {
        // An unresolved parameter's value can contain an exception message rather than the configured value.
        var isUnresolved = !resource.IsRunningState();
        return !isUnresolved && resource.Properties.TryGetValue(KnownProperties.Parameter.Value, out var property) &&
            property.Value.HasStringValue
            ? (ParameterValueHelpers.GetDisplayValue(resource, property.Value.StringValue), property.IsValueSensitive, false)
            : (null, false, isUnresolved);
    }
}
