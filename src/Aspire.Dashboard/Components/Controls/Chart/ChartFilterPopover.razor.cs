// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components;

public partial class ChartFilterPopover : IDisposable
{
    private DimensionFilterViewModel? _subscribedFilter;
    private readonly CancellationTokenSource _disposeCts = new();
    private ILookup<string?, double>? _counts;
    private bool _wasOpened;
    private int _countRequest;

    private string AllCheckboxId => $"{AnchorId}-all";

    [Parameter, EditorRequired]
    public required string AnchorId { get; set; }

    [Parameter, EditorRequired]
    public required DimensionFilterViewModel Filter { get; set; }

    [Parameter, EditorRequired]
    public required bool Opened { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<bool> OpenedChanged { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<DimensionFilterViewModel> OnSelectionChanged { get; set; }

    [Parameter, EditorRequired]
    public required Func<string, CancellationToken, Task<ILookup<string?, double>>> GetBadgeValuesAsync { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        if (!ReferenceEquals(_subscribedFilter, Filter))
        {
            _subscribedFilter?.NotifyStateChanged -= OnFilterStateChanged;
            Filter.NotifyStateChanged += OnFilterStateChanged;
            _subscribedFilter = Filter;
        }

        if (_wasOpened == Opened)
        {
            return;
        }

        _wasOpened = Opened;
        var request = ++_countRequest;
        _counts = null;
        if (Opened)
        {
            var cancellationToken = _disposeCts.Token;
            try
            {
                var counts = await GetBadgeValuesAsync(Filter.Name, cancellationToken);
                if (request == _countRequest && !cancellationToken.IsCancellationRequested)
                {
                    _counts = counts;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private void OnFilterStateChanged()
    {
        InvokeAsync(StateHasChanged);
    }

    private async Task OnTagSelectionChangedAsync(DimensionValueViewModel tag, bool isChecked)
    {
        Filter.OnTagSelectionChanged(tag, isChecked);
        Filter.NotifyStateChanged?.Invoke();
        await OnSelectionChanged.InvokeAsync(Filter);
    }

    private async Task OnAllValuesSelectionChangedAsync(bool? isChecked)
    {
        Filter.AreAllValuesSelected = isChecked;
        Filter.NotifyStateChanged?.Invoke();
        await OnSelectionChanged.InvokeAsync(Filter);
    }

    public void Dispose()
    {
        _subscribedFilter?.NotifyStateChanged -= OnFilterStateChanged;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}
