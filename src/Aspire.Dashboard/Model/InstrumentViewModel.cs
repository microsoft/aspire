// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Model.MetricValues;

namespace Aspire.Dashboard.Model;

public class InstrumentViewModel
{
    private ImmutableArray<Func<Task>> _dataUpdateSubscriptions = [];

    public OtlpInstrumentSummary? Instrument { get; private set; }
    public List<DimensionScope>? MatchedDimensions { get; private set; }
    public bool HasOverflow { get; private set; }
    internal (double? PrimaryValue, double? SecondaryValue) MetricSummary { get; set; }

    // Compatibility depends on the selected dimensions and chart windows, not the persisted instrument.
    public bool HasIncompatibleHistogramBounds { get; set; }

    public string? Theme { get; set; }
    public bool ShowCount { get; set; }

    /// <summary>
    /// Gets or sets whether a counter or histogram graph shows its total. Also controls the counter table's total.
    /// The change per interval is the default: it shows when activity happened, and matches the counter's card.
    /// </summary>
    public bool ShowRunningTotal { get; set; }

    internal void AddDataUpdateSubscription(Func<Task> subscription)
    {
        ImmutableInterlocked.Update(ref _dataUpdateSubscriptions, static (subscriptions, subscription) => subscriptions.Add(subscription), subscription);
    }

    internal void RemoveDataUpdateSubscription(Func<Task> subscription)
    {
        ImmutableInterlocked.Update(ref _dataUpdateSubscriptions, static (subscriptions, subscription) => subscriptions.Remove(subscription), subscription);
    }

    public async Task UpdateDataAsync(OtlpInstrumentSummary instrument, List<DimensionScope> matchedDimensions, bool hasOverflow)
    {
        if (Instrument is { } previous &&
            (previous.GetKey() != instrument.GetKey() || previous.ResourceView.ResourceKey != instrument.ResourceView.ResourceKey))
        {
            MetricSummary = default;
        }

        Instrument = instrument;
        MatchedDimensions = matchedDimensions;
        HasOverflow = hasOverflow;

        // A chart can be disposed while another subscription is awaiting a render. Invoke the immutable
        // snapshot captured at the start so disposal can't invalidate the active enumeration.
        var subscriptions = _dataUpdateSubscriptions;

        foreach (var subscription in subscriptions)
        {
            await subscription().ConfigureAwait(false);
        }
    }
}
