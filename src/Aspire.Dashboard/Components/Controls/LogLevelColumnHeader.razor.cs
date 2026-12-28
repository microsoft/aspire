// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Controls;

/// <summary>
/// The header of a log level column. It opens a filter for choosing which log levels are shown.
/// </summary>
public partial class LogLevelColumnHeader : ComponentBase, IDisposable
{
    private readonly string _buttonId = $"log-level-filter-{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _cts = new();
    private FluentButton? _button;
    private bool _isOpen;
    private Dictionary<LogLevel, int>? _counts;
    private int _countsRequest;

    [Parameter, EditorRequired]
    public required string Title { get; set; }

    [Parameter, EditorRequired]
    public required IReadOnlySet<LogLevel> SelectedLogLevels { get; set; }

    [Parameter, EditorRequired]
    public required bool HasActiveLogLevelFilters { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<IReadOnlySet<LogLevel>> SelectedLogLevelsChanged { get; set; }

    /// <summary>
    /// Gets or sets a function that counts the logs at each level. It runs when the filter opens.
    /// </summary>
    [Parameter, EditorRequired]
    public required Func<CancellationToken, Task<Dictionary<LogLevel, int>>> GetCountsAsync { get; set; }

    private bool IsFiltered => HasActiveLogLevelFilters || SelectedLogLevels.Count < StructuredLogsViewModel.SelectableLogLevels.Count;

    private Task TogglePopover() => OnOpenedChangedAsync(!_isOpen);

    private async Task OnOpenedChangedAsync(bool opened)
    {
        _isOpen = opened;
        var request = ++_countsRequest;
        _counts = null;
        if (opened)
        {
            var counts = await GetCountsAsync(_cts.Token);
            if (request == _countsRequest)
            {
                _counts = counts;
            }
        }
    }

    private Task SetAllAsync(bool isChecked) =>
        SelectedLogLevelsChanged.InvokeAsync(isChecked ? StructuredLogsViewModel.SelectableLogLevels.ToHashSet() : new HashSet<LogLevel>());

    private Task SetLogLevelAsync(LogLevel level, bool isChecked)
    {
        var selectedLogLevels = SelectedLogLevels.ToHashSet();
        if (isChecked)
        {
            selectedLogLevels.Add(level);
        }
        else
        {
            selectedLogLevels.Remove(level);
        }

        return SelectedLogLevelsChanged.InvokeAsync(selectedLogLevels);
    }

    private async Task FocusButtonAsync()
    {
        if (_button is not null)
        {
            await _button.Element.FocusAsync(preventScroll: true);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
