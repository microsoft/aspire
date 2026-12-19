// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Otlp.Serialization;

namespace Aspire.Dashboard.Recording;

internal enum TelemetrySignal
{
    Logs,
    Traces,
    Metrics
}

/// <summary>
/// A page of telemetry of one signal, as an OTLP JSON export request.
/// </summary>
internal sealed record TelemetryPage(TelemetrySignal Signal, OtlpTelemetryDataJson Data);

/// <summary>
/// Reads all telemetry in a store as pages of OTLP JSON.
/// </summary>
/// <remarks>
/// Reading page by page bounds memory for stores of hundreds of megabytes, where loading everything at once, as
/// <see cref="TelemetryExportService"/> does for the export dialog, would need several times the store's size.
/// </remarks>
internal static class TelemetryPageReader
{
    // Page sizes keep each page, and so the memory needed to write or import it, to a few megabytes for typical telemetry.
    internal const int TracePageSize = 500;
    internal const int LogPageSize = 5_000;
    internal const int InstrumentPageSize = 50;
    internal const int MetricPointPageSize = 10_000;

    public static async IAsyncEnumerable<TelemetryPage> ReadAsync(SqliteTelemetryRepository repository, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Logs and traces are read across all resources (an empty resource filter). A trace that spans several
        // services belongs to each of them, so reading traces per resource would write it once per service. The OTLP
        // JSON conversion still groups each page's items by resource.
        for (var page = 0; ; page++)
        {
            var logs = await repository.GetLogsAsync(new GetLogsContext
            {
                ResourceKeys = [],
                StartIndex = page * LogPageSize,
                Count = LogPageSize,
                Filters = []
            }, cancellationToken).ConfigureAwait(false);

            if (logs.Items.Count > 0)
            {
                // Recordings are read by other tools, so they don't carry the dashboard's internal log IDs.
                yield return new TelemetryPage(TelemetrySignal.Logs, TelemetryExportService.ConvertLogsToOtlpJson(logs.Items, includeLogIds: false));
            }

            if (logs.Items.Count < LogPageSize)
            {
                break;
            }
        }

        for (var page = 0; ; page++)
        {
            var traces = await repository.GetTracesAsync(new GetTracesRequest
            {
                ResourceKeys = [],
                StartIndex = page * TracePageSize,
                Count = TracePageSize,
                Filters = []
            }, cancellationToken).ConfigureAwait(false);

            var items = traces.PagedResult.Items;
            if (items.Count > 0)
            {
                yield return new TelemetryPage(TelemetrySignal.Traces, TelemetryExportService.ConvertTracesToOtlpJson(items));
            }

            if (items.Count < TracePageSize)
            {
                break;
            }
        }

        // A recording lifts the per-dimension point limit, so one busy instrument can hold most of the store. Instruments
        // are therefore read in pages of points rather than whole, and the small instruments of a resource share a page.
        // Instruments belong to exactly one resource, so metrics are read per resource.
        foreach (var resource in repository.GetResources())
        {
            var instruments = new List<OtlpInstrumentData>();
            var pointCount = 0;
            foreach (var summary in repository.GetInstrumentSummaries(resource.ResourceKey))
            {
                foreach (var instrumentPage in repository.ReadInstrumentPages(resource.ResourceKey, summary.Parent.Name, summary.Name, MetricPointPageSize, cancellationToken))
                {
                    instruments.Add(instrumentPage);
                    pointCount += instrumentPage.Dimensions.Sum(dimension => dimension.Values.Count);
                    if (pointCount >= MetricPointPageSize || instruments.Count >= InstrumentPageSize)
                    {
                        yield return new TelemetryPage(TelemetrySignal.Metrics, TelemetryExportService.ConvertMetricsToOtlpJson(instruments));
                        instruments = [];
                        pointCount = 0;
                    }
                }
            }

            if (instruments.Count > 0)
            {
                yield return new TelemetryPage(TelemetrySignal.Metrics, TelemetryExportService.ConvertMetricsToOtlpJson(instruments));
            }
        }
    }
}
