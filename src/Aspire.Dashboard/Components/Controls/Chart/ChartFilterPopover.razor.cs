// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components;

public partial class ChartFilterPopover : IDisposable
{
    private DimensionFilterViewModel? _subscribedFilter;
    private ILookup<string?, double>? _badgeValues;
    private CancellationTokenSource? _badgeUpdatesCts;
    private (ResourceKey ResourceKey, TimeSpan Duration) _badgeWindow;
    private object[] _badgeFilterState = [];
    private bool _wasOpened;

    private string AllCheckboxId => $"{AnchorId}-all";

    [Inject]
    public required IInstrumentUnitResolver InstrumentUnitResolver { get; init; }

    [Inject]
    public required DashboardDataSource DataSource { get; init; }

    [Inject]
    public required PauseManager PauseManager { get; init; }

    [Inject]
    public required TimeProvider TimeProvider { get; init; }

    [Inject]
    public required ILogger<ChartFilterPopover> Logger { get; init; }

    [Parameter, EditorRequired]
    public required string AnchorId { get; set; }

    [Parameter, EditorRequired]
    public required DimensionFilterViewModel Filter { get; set; }

    [Parameter, EditorRequired]
    public required ImmutableList<DimensionFilterViewModel> DimensionFilters { get; set; }

    [Parameter, EditorRequired]
    public required OtlpInstrumentSummary Instrument { get; set; }

    [Parameter, EditorRequired]
    public required ResourceKey ResourceKey { get; set; }

    [Parameter, EditorRequired]
    public required TimeSpan Duration { get; set; }

    [Parameter, EditorRequired]
    public required bool Opened { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<bool> OpenedChanged { get; set; }

    [Parameter, EditorRequired]
    public required EventCallback<DimensionFilterViewModel> OnSelectionChanged { get; set; }

    [Parameter, EditorRequired]
    public required Func<string, CancellationToken, Task<ILookup<string?, double>>> GetBadgeValuesAsync { get; set; }

    protected override void OnParametersSet()
    {
        if (!ReferenceEquals(_subscribedFilter, Filter))
        {
            _subscribedFilter?.NotifyStateChanged -= OnFilterStateChanged;
            Filter.NotifyStateChanged += OnFilterStateChanged;
            _subscribedFilter = Filter;
        }

        if (!Opened)
        {
            _wasOpened = false;
            _badgeValues = null;
            StopBadgeUpdates();
            return;
        }

        // Badges ignore this filter's own selection, so choosing its values doesn't reload them. Selections are
        // immutable and filters are replaced when their values change, so comparing references detects both.
        var window = (ResourceKey, Duration);
        object[] filterState = [Filter, .. DimensionFilters.Where(filter => filter != Filter).Select(filter => filter.SelectedValues)];
        var hasWindowChanged = !_wasOpened || _badgeWindow != window;
        if (!hasWindowChanged && _badgeFilterState.SequenceEqual(filterState))
        {
            return;
        }

        _wasOpened = true;
        _badgeWindow = window;
        _badgeFilterState = filterState;
        if (hasWindowChanged)
        {
            // Browser navigation can change the resource while the popover is open. Don't show another resource's values.
            _badgeValues = null;
        }

        StopBadgeUpdates();
        _badgeUpdatesCts = new CancellationTokenSource();
        _ = UpdateBadgeValuesAsync(_badgeUpdatesCts.Token);
    }

    private async Task UpdateBadgeValuesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var values = await GetBadgeValuesAsync(Filter.Name, cancellationToken);
                // A load can finish just as it's superseded.
                cancellationToken.ThrowIfCancellationRequested();
                _badgeValues = values;
                StateHasChanged();

                if (DataSource.TelemetryRepository.IsReadOnly)
                {
                    return;
                }

                // The chart's data refreshes don't render this component, so keep the badges in step with it here.
                // Wait between loads instead of using a periodic timer, which would run slow queries back to back.
                do
                {
                    await Task.Delay(ChartContainer.s_dataFetchInterval, TimeProvider, cancellationToken);
                } while (PauseManager.AreMetricsPaused(out _));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unexpected error updating the values of metric filter {FilterName}.", Filter.Name);
        }
    }

    private void StopBadgeUpdates()
    {
        _badgeUpdatesCts?.Cancel();
        _badgeUpdatesCts?.Dispose();
        _badgeUpdatesCts = null;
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
        StopBadgeUpdates();
    }
}
