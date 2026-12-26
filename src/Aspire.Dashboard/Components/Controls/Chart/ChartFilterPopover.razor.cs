// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components;

public partial class ChartFilterPopover : IDisposable
{
    private DimensionFilterViewModel? _subscribedFilter;
    private readonly CancellationTokenSource _disposeCts = new();
    private ILookup<string?, double>? _badgeValues;
    private bool _wasOpened;
    private int _badgeRequest;

    private string AllCheckboxId => $"{AnchorId}-all";

    [Inject]
    public required IInstrumentUnitResolver InstrumentUnitResolver { get; init; }

    [Parameter, EditorRequired]
    public required string AnchorId { get; set; }

    [Parameter, EditorRequired]
    public required DimensionFilterViewModel Filter { get; set; }

    [Parameter, EditorRequired]
    public required OtlpInstrumentSummary Instrument { get; set; }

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
        var request = ++_badgeRequest;
        _badgeValues = null;
        if (Opened)
        {
            var cancellationToken = _disposeCts.Token;
            try
            {
                var values = await GetBadgeValuesAsync(Filter.Name, cancellationToken);
                if (request == _badgeRequest && !cancellationToken.IsCancellationRequested)
                {
                    _badgeValues = values;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private string FormatBadgeValue(ILookup<string?, double> values, string? tag)
    {
        if (!values.Contains(tag))
        {
            return "\u2014";
        }

        var value = values[tag].Sum();
        var number = FormatHelpers.FormatNumberWithOptionalDecimalPlaces(value, maxDecimalPlaces: 3);
        // Histogram badges count observations, not the instrument's unit (e.g. seconds).
        return Instrument.Type == OtlpInstrumentType.Histogram || string.IsNullOrWhiteSpace(Instrument.Unit)
            ? number
            : InstrumentUnitResolver.ResolveValueFormat(Instrument, value).FormatText(number);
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
