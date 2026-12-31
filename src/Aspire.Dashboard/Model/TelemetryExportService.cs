// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Dashboard.Model.Serialization;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Otlp.Serialization;
using Aspire.Dashboard.Otlp.Model.MetricValues;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;
using Aspire.Shared;
using Aspire.Shared.ConsoleLogs;
using Aspire.Shared.Export;
using Aspire.Shared.Model.Serialization;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Service for exporting telemetry and console logs data.
/// </summary>
public sealed class TelemetryExportService
{
    private readonly DashboardDataSource _dataSource;
    private readonly ConsoleLogsFetcher _consoleLogsFetcher;
    private readonly IDashboardClient _dashboardClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="TelemetryExportService"/> class.
    /// </summary>
    /// <param name="dataSource">The selected dashboard run data source.</param>
    /// <param name="consoleLogsFetcher">The console log fetcher.</param>
    /// <param name="dashboardClient">The dashboard client for fetching resources.</param>
    public TelemetryExportService(DashboardDataSource dataSource, ConsoleLogsFetcher consoleLogsFetcher, IDashboardClient dashboardClient)
    {
        _dataSource = dataSource;
        _consoleLogsFetcher = consoleLogsFetcher;
        _dashboardClient = dashboardClient;
    }

    /// <summary>
    /// Exports selected telemetry and console logs as a zip archive stream.
    /// </summary>
    /// <param name="selectedResources">Dictionary mapping resource names to the data types to export.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A memory stream containing the zip archive.</returns>
    public async Task<MemoryStream> ExportSelectedAsync(
        Dictionary<string, HashSet<AspireDataType>> selectedResources,
        CancellationToken cancellationToken)
    {
        var memoryStream = new MemoryStream();

        var exportArchive = new ExportArchive();

        var allOtlpResources = _dataSource.TelemetryRepository.GetResources();

        // Get resources from dashboard client if enabled and ResourceDetails is selected
        List<ResourceViewModel> resourceDetailsResources = [];
        var hasResourceDetailsSelected = selectedResources.Any(kvp => kvp.Value.Contains(AspireDataType.ResourceDetails));
        if (_dashboardClient.IsEnabled && hasResourceDetailsSelected)
        {
            var snapshot = _dataSource.ResourceRepository.GetResources();
            var resourcesByName = snapshot.ToDictionary(r => r.Name, StringComparers.ResourceName);

            resourceDetailsResources = selectedResources
                .Where(kvp => kvp.Value.Contains(AspireDataType.ResourceDetails) && resourcesByName.ContainsKey(kvp.Key))
                .Select(kvp => resourcesByName[kvp.Key])
                .ToList();
        }

        var consoleLogResources = selectedResources
            .Where(kvp => kvp.Value.Contains(AspireDataType.ConsoleLogs))
            .Select(kvp => kvp.Key)
            .ToHashSet(StringComparers.ResourceName);

        var structuredLogResources = allOtlpResources
            .Where(r => selectedResources.TryGetValue(r.ResourceKey.GetCompositeName(), out var types) && types.Contains(AspireDataType.StructuredLogs))
            .ToList();

        var traceResources = allOtlpResources
            .Where(r => selectedResources.TryGetValue(r.ResourceKey.GetCompositeName(), out var types) && types.Contains(AspireDataType.Traces))
            .ToList();

        var metricsResources = allOtlpResources
            .Where(r => selectedResources.TryGetValue(r.ResourceKey.GetCompositeName(), out var types) && types.Contains(AspireDataType.Metrics))
            .ToList();

        // Export resource details for selected resources
        if (resourceDetailsResources.Count > 0)
        {
            AddResources(exportArchive, resourceDetailsResources);
        }

        // Export console logs for selected resources
        if (consoleLogResources.Count > 0)
        {
            await AddConsoleLogsAsync(exportArchive, consoleLogResources, cancellationToken).ConfigureAwait(false);
        }

        // Export structured logs (OTLP JSON)
        if (structuredLogResources.Count > 0)
        {
            await AddStructuredLogsAsync(exportArchive, structuredLogResources, cancellationToken).ConfigureAwait(false);
        }

        // Export traces (OTLP JSON)
        if (traceResources.Count > 0)
        {
            await AddTracesAsync(exportArchive, traceResources, cancellationToken).ConfigureAwait(false);
        }

        // Export metrics (OTLP JSON)
        if (metricsResources.Count > 0)
        {
            await AddMetricsAsync(exportArchive, metricsResources, cancellationToken).ConfigureAwait(false);
        }

        exportArchive.WriteToStream(memoryStream);

        memoryStream.Position = 0;
        return memoryStream;
    }

    private async Task AddConsoleLogsAsync(ExportArchive exportArchive, HashSet<string> resourceNames, CancellationToken cancellationToken)
    {
        if (!_consoleLogsFetcher.IsEnabled)
        {
            return;
        }

        var allLogEntries = await _consoleLogsFetcher.FetchLogEntriesAsync(resourceNames, cancellationToken).ConfigureAwait(false);

        foreach (var (resourceName, logEntries) in allLogEntries)
        {
            var lines = logEntries
                .Where(e => e.Type is not LogEntryType.Pause)
                .Select(e => e.RawContent is not null ? AnsiParser.StripControlSequences(e.RawContent) : string.Empty)
                .ToList();
            exportArchive.ConsoleLogs[resourceName] = lines;
        }
    }

    private static void AddResources(ExportArchive exportArchive, List<ResourceViewModel> resources)
    {
        foreach (var resource in resources)
        {
            var resourceName = ResourceViewModel.GetResourceName(resource, resources);
            var resourceJson = CreateResourceJson(resource, resources);
            exportArchive.Resources[resourceName] = resourceJson;
        }
    }

    private async Task AddStructuredLogsAsync(ExportArchive exportArchive, List<OtlpResource> resources, CancellationToken cancellationToken)
    {
        foreach (var resource in resources)
        {
            var logs = await _dataSource.TelemetryRepository.GetLogsAsync(GetLogsContext.ForResourceKey(resource.ResourceKey), cancellationToken).ConfigureAwait(false);

            if (logs.Items.Count == 0)
            {
                continue;
            }

            var resourceName = OtlpHelpers.GetResourceName(resource, resources);
            exportArchive.StructuredLogs[resourceName] = ConvertLogsToOtlpJson(logs.Items);
        }
    }

    private async Task AddTracesAsync(ExportArchive exportArchive, List<OtlpResource> resources, CancellationToken cancellationToken)
    {
        foreach (var resource in resources)
        {
            var tracesResponse = await _dataSource.TelemetryRepository.GetTracesAsync(GetTracesRequest.ForResourceKey(resource.ResourceKey), cancellationToken).ConfigureAwait(false);

            if (tracesResponse.PagedResult.Items.Count == 0)
            {
                continue;
            }

            var resourceName = OtlpHelpers.GetResourceName(resource, resources);
            exportArchive.Traces[resourceName] = ConvertTracesToOtlpJson(tracesResponse.PagedResult.Items);
        }
    }

    private async Task AddMetricsAsync(ExportArchive exportArchive, List<OtlpResource> resources, CancellationToken cancellationToken)
    {
        foreach (var resource in resources)
        {
            var instrumentSummaries = _dataSource.TelemetryRepository.GetInstrumentSummaries(resource.ResourceKey);

            if (instrumentSummaries.Count == 0)
            {
                continue;
            }

            // Get full instrument data with values for each instrument
            var instrumentsData = new List<OtlpInstrumentData>();
            foreach (var summary in instrumentSummaries)
            {
                var instrumentData = await _dataSource.TelemetryRepository.GetInstrumentAsync(new GetInstrumentRequest
                {
                    ResourceKey = resource.ResourceKey,
                    MeterName = summary.Parent.Name,
                    InstrumentName = summary.Name,
                    StartTime = DateTime.MinValue,
                    EndTime = DateTime.MaxValue
                }, cancellationToken).ConfigureAwait(false);

                if (instrumentData is not null)
                {
                    instrumentsData.Add(instrumentData);
                }
            }

            if (instrumentsData.Count == 0)
            {
                continue;
            }

            var resourceName = OtlpHelpers.GetResourceName(resource, resources);
            exportArchive.Metrics[resourceName] = ConvertMetricsToOtlpJson(instrumentsData);
        }
    }

    internal static OtlpTelemetryDataJson ConvertLogsToOtlpJson(List<OtlpLogEntry> logs)
    {
        // Group logs by resource and scope
        var resourceLogs = logs
            .GroupBy(l => l.ResourceView.ResourceKey)
            .Select(resourceGroup =>
            {
                var firstLog = resourceGroup.First();
                return new OtlpResourceLogsJson
                {
                    Resource = ConvertResourceView(firstLog.ResourceView),
                    ScopeLogs = resourceGroup
                        .GroupBy(l => l.Scope)
                        .Select(scopeGroup => new OtlpScopeLogsJson
                        {
                            Scope = ConvertScope(scopeGroup.Key),
                            LogRecords = scopeGroup.Select(ConvertLogEntry).ToArray()
                        }).ToArray()
                };
            }).ToArray();

        return new OtlpTelemetryDataJson
        {
            ResourceLogs = resourceLogs
        };
    }

    private static OtlpLogRecordJson ConvertLogEntry(OtlpLogEntry log)
    {
        return new OtlpLogRecordJson
        {
            TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(log.TimeStamp),
            SeverityNumber = log.SeverityNumber,
            SeverityText = log.Severity.ToString(),
            Body = new OtlpAnyValueJson { StringValue = log.Message },
            Attributes = ConvertAttributes(log.Attributes, () =>
            [
                new KeyValuePair<string, string>(OtlpHelpers.AspireLogIdAttribute, log.InternalId.ToString(CultureInfo.InvariantCulture))
            ]),
            TraceId = string.IsNullOrEmpty(log.TraceId) ? null : log.TraceId,
            SpanId = string.IsNullOrEmpty(log.SpanId) ? null : log.SpanId,
            Flags = log.Flags != 0 ? log.Flags : null,
            EventName = log.EventName
        };
    }

    internal static OtlpTelemetryDataJson ConvertSpansToOtlpJson(IReadOnlyList<OtlpSpan> spans)
    {
        // Group spans by resource and scope
        var resourceSpans = spans
            .GroupBy(s => s.Source.ResourceKey)
            .Select(resourceGroup =>
            {
                var firstSpan = resourceGroup.First();
                return new OtlpResourceSpansJson
                {
                    Resource = ConvertResourceView(firstSpan.Source),
                    ScopeSpans = resourceGroup
                        .GroupBy(s => s.Scope)
                        .Select(scopeGroup => new OtlpScopeSpansJson
                        {
                            Scope = ConvertScope(scopeGroup.Key),
                            Spans = scopeGroup.Select(ConvertSpan).ToArray()
                        }).ToArray()
                };
            }).ToArray();

        return new OtlpTelemetryDataJson
        {
            ResourceSpans = resourceSpans
        };
    }

    internal static OtlpTelemetryDataJson ConvertTracesToOtlpJson(IReadOnlyList<OtlpTrace> traces)
    {
        // Group spans by resource and scope
        var allSpans = traces.SelectMany(t => t.Spans).ToList();
        return ConvertSpansToOtlpJson(allSpans);
    }

    internal static string ConvertSpanToJson(OtlpSpan span, List<OtlpLogEntry>? logs = null, bool indent = true)
    {
        var data = new OtlpTelemetryDataJson
        {
            ResourceSpans =
            [
                new OtlpResourceSpansJson
                {
                    Resource = ConvertResourceView(span.Source),
                    ScopeSpans =
                    [
                        new OtlpScopeSpansJson
                        {
                            Scope = ConvertScope(span.Scope),
                            Spans = [ConvertSpan(span)]
                        }
                    ]
                }
            ],
            ResourceLogs = ConvertLogsToResourceLogs(logs)
        };
        var typeInfo = indent
            ? OtlpJsonSerializerContext.IndentedContext.OtlpTelemetryDataJson
            : OtlpJsonSerializerContext.DefaultContext.OtlpTelemetryDataJson;
        return JsonSerializer.Serialize(data, typeInfo);
    }

    internal static string ConvertTraceToJson(OtlpTrace trace, List<OtlpLogEntry>? logs = null)
    {
        // Group spans by resource and scope
        var spansByResourceAndScope = trace.Spans
            .GroupBy(s => s.Source.ResourceKey)
            .Select(resourceGroup =>
            {
                var firstSpan = resourceGroup.First();
                return new OtlpResourceSpansJson
                {
                    Resource = ConvertResourceView(firstSpan.Source),
                    ScopeSpans = resourceGroup
                        .GroupBy(s => s.Scope)
                        .Select(scopeGroup => new OtlpScopeSpansJson
                        {
                            Scope = ConvertScope(scopeGroup.Key),
                            Spans = scopeGroup.Select(ConvertSpan).ToArray()
                        }).ToArray()
                };
            }).ToArray();

        var data = new OtlpTelemetryDataJson
        {
            ResourceSpans = spansByResourceAndScope,
            ResourceLogs = ConvertLogsToResourceLogs(logs)
        };
        return JsonSerializer.Serialize(data, OtlpJsonSerializerContext.IndentedContext.OtlpTelemetryDataJson);
    }

    internal static string ConvertLogEntryToJson(OtlpLogEntry logEntry)
    {
        var data = new OtlpTelemetryDataJson
        {
            ResourceLogs =
            [
                new OtlpResourceLogsJson
                {
                    Resource = ConvertResourceView(logEntry.ResourceView),
                    ScopeLogs =
                    [
                        new OtlpScopeLogsJson
                        {
                            Scope = ConvertScope(logEntry.Scope),
                            LogRecords = [ConvertLogEntry(logEntry)]
                        }
                    ]
                }
            ]
        };
        return JsonSerializer.Serialize(data, OtlpJsonSerializerContext.IndentedContext.OtlpTelemetryDataJson);
    }

    private static OtlpSpanJson ConvertSpan(OtlpSpan span)
    {
        var destinationName = GetDestination(span);

        return new OtlpSpanJson
        {
            TraceId = span.TraceId,
            SpanId = span.SpanId,
            ParentSpanId = string.IsNullOrEmpty(span.ParentSpanId) ? null : span.ParentSpanId,
            Name = span.Name,
            Kind = (int)span.Kind,
            StartTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(span.StartTime),
            EndTimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(span.EndTime),
            Attributes = ConvertAttributes(span.Attributes, destinationName is not null
                ? () => [new KeyValuePair<string, string>(OtlpHelpers.AspireDestinationNameAttribute, destinationName)]
                : null),
            Status = ConvertSpanStatus(span.Status, span.StatusMessage),
            Events = span.Events.Count > 0 ? span.Events.Select(ConvertSpanEvent).ToArray() : null,
            Links = span.Links.Count > 0 ? span.Links.Select(ConvertSpanLink).ToArray() : null,
            TraceState = span.State
        };
    }

    private static OtlpSpanStatusJson? ConvertSpanStatus(OtlpSpanStatusCode status, string? statusMessage)
    {
        if (status == OtlpSpanStatusCode.Unset && string.IsNullOrEmpty(statusMessage))
        {
            return null;
        }

        return new OtlpSpanStatusJson
        {
            Code = (int)status,
            Message = statusMessage
        };
    }

    private static OtlpSpanEventJson ConvertSpanEvent(OtlpSpanEvent evt)
    {
        return new OtlpSpanEventJson
        {
            TimeUnixNano = OtlpHelpers.DateTimeToUnixNanoseconds(evt.Time),
            Name = evt.Name,
            Attributes = ConvertAttributes(evt.Attributes)
        };
    }

    private static OtlpSpanLinkJson ConvertSpanLink(OtlpSpanLink link)
    {
        return new OtlpSpanLinkJson
        {
            TraceId = link.TraceId,
            SpanId = link.SpanId,
            TraceState = link.TraceState,
            Attributes = ConvertAttributes(link.Attributes)
        };
    }

    private static OtlpResourceLogsJson[]? ConvertLogsToResourceLogs(List<OtlpLogEntry>? logs)
    {
        if (logs is null || logs.Count == 0)
        {
            return null;
        }

        // Group logs by resource and scope
        return logs
            .GroupBy(l => l.ResourceView.ResourceKey)
            .Select(resourceGroup =>
            {
                var firstLog = resourceGroup.First();
                return new OtlpResourceLogsJson
                {
                    Resource = ConvertResourceView(firstLog.ResourceView),
                    ScopeLogs = resourceGroup
                        .GroupBy(l => l.Scope)
                        .Select(scopeGroup => new OtlpScopeLogsJson
                        {
                            Scope = ConvertScope(scopeGroup.Key),
                            LogRecords = scopeGroup.Select(ConvertLogEntry).ToArray()
                        }).ToArray()
                };
            }).ToArray();
    }

    internal static OtlpTelemetryDataJson ConvertMetricsToOtlpJson(List<OtlpInstrumentData> instruments)
    {
        return new OtlpTelemetryDataJson
        {
            ResourceMetrics = instruments
                .GroupBy(instrument => instrument.Summary.ResourceView)
                .Select(resourceGroup => new OtlpResourceMetricsJson
                {
                    Resource = ConvertResourceView(resourceGroup.Key),
                    ScopeMetrics = resourceGroup
                        .GroupBy(instrument => instrument.Summary.Parent)
                        .Select(scopeGroup => new OtlpScopeMetricsJson
                        {
                            Scope = ConvertScope(scopeGroup.Key),
                            Metrics = scopeGroup.Select(ConvertInstrument).ToArray()
                        }).ToArray()
                }).ToArray()
        };
    }

    private static OtlpMetricJson ConvertInstrument(OtlpInstrumentData instrumentData)
    {
        var summary = instrumentData.Summary;
        var metric = new OtlpMetricJson
        {
            Name = summary.Name,
            Description = summary.Description,
            Unit = summary.Unit
        };

        // Convert dimensions to data points based on metric type
        switch (summary.Type)
        {
            case OtlpInstrumentType.Gauge:
                metric.Gauge = new OtlpGaugeJson
                {
                    DataPoints = ConvertNumberDataPoints(instrumentData)
                };
                break;
            case OtlpInstrumentType.Sum:
                metric.Sum = new OtlpSumJson
                {
                    DataPoints = ConvertNumberDataPoints(instrumentData),
                    AggregationTemporality = (int)summary.AggregationTemporality,
                    IsMonotonic = summary.IsMonotonic
                };
                break;
            case OtlpInstrumentType.Histogram:
                metric.Histogram = new OtlpHistogramJson
                {
                    DataPoints = ConvertHistogramDataPoints(instrumentData.Dimensions),
                    AggregationTemporality = (int)summary.AggregationTemporality
                };
                break;
        }

        return metric;
    }

    private static OtlpNumberDataPointJson[] ConvertNumberDataPoints(OtlpInstrumentData instrumentData)
    {
        var isCumulative = instrumentData.Summary.AggregationTemporality == OtlpAggregationTemporality.Cumulative;
        var dataPoints = new List<OtlpNumberDataPointJson>();

        foreach (var dimension in instrumentData.Dimensions)
        {
            var seriesPoints = new List<OtlpNumberDataPointJson>();
            MetricValueBase? previousTotal = null;
            var aggregationStartUnixNano = 0UL;

            foreach (var value in dimension.Values)
            {
                // A stored total starts at the end of the one before it, but OpenTelemetry expects a cumulative series to keep
                // the same start until it resets. For example, totals of 100 at 10s and 120 at 20s that both count from 0s are
                // stored as 0s-10s and 10s-20s. Exported like that, other tools could treat 120 as a reset and add all of it.
                // See https://opentelemetry.io/docs/specs/otel/metrics/data-model/#resets-and-gaps
                //
                // The series resets when a counter's total drops, or when a total starts after the end of the one before it,
                // which is how a detected restart is stored.
                //
                // Values are ordered by start. A total that arrived late is stored with no duration, so it comes after the total
                // that covers its time and has the same start. It isn't compared, because it can be lower without a reset.
                //
                // Known limitation: the start is later than the real one after the oldest values are removed to stay within the
                // metrics limit. This isn't addressed because the start stays the same for the values that are left, so they
                // don't look like resets. A fix would have to store the original start.
                //
                // Known limitation: a drop isn't found when the total changes between an integer and a double, such as from 100
                // to 5.5, so the new total keeps the old start. It could happen when an app is redeployed with a different
                // number type for the same counter and doesn't send a start time after the last total. This isn't addressed
                // because it's very unlikely: an instrument has one number type, and OpenTelemetry SDKs send a start time.
                if (isCumulative && (previousTotal is null || value.StartTimeUnixNano < value.EndTimeUnixNano))
                {
                    if (previousTotal is null ||
                        value.StartTimeUnixNano > previousTotal.EndTimeUnixNano ||
                        (instrumentData.Summary.IsMonotonic && previousTotal.TryCompare(value, out var comparison) && comparison > 0))
                    {
                        aggregationStartUnixNano = value.StartTimeUnixNano;
                    }
                    previousTotal = value;
                }
                var startTimeUnixNano = isCumulative ? aggregationStartUnixNano : value.StartTimeUnixNano;

                // Exports of the same number are stored as one value. Write the first and last of them, because a counter's
                // increase was all in the first one. For example, 10 from 0s that's first exported at 10s and last at 60s
                // becomes 10 at 10s and 10 at 60s. Only 10 at 60s would spread the increase over the idle time.
                if (value.FirstEndTimeUnixNano < value.EndTimeUnixNano)
                {
                    // An exemplar belongs to the point whose interval it was measured in.
                    var exemplars = value.HasExemplars ? value.Exemplars.ToLookup(exemplar => exemplar.TimeUnixNano <= value.FirstEndTimeUnixNano) : null;
                    seriesPoints.Add(ConvertNumberDataPoint(dimension, value, startTimeUnixNano, value.FirstEndTimeUnixNano, exemplars?[true]));
                    seriesPoints.Add(ConvertNumberDataPoint(dimension, value, isCumulative ? startTimeUnixNano : value.FirstEndTimeUnixNano, value.EndTimeUnixNano, exemplars?[false]));
                }
                else
                {
                    seriesPoints.Add(ConvertNumberDataPoint(dimension, value, startTimeUnixNano, value.EndTimeUnixNano, value.HasExemplars ? value.Exemplars : null));
                }
            }

            // Other tools compare each total with the one before it. In stored order, a late 110 at 20s comes after 120 at 30s,
            // which would look like a reset.
            dataPoints.AddRange(seriesPoints.OrderBy(point => point.TimeUnixNano));
        }

        return dataPoints.ToArray();
    }

    private static OtlpNumberDataPointJson ConvertNumberDataPoint(
        DimensionScope dimension, MetricValueBase value, ulong startTimeUnixNano, ulong endTimeUnixNano, IEnumerable<MetricsExemplar>? exemplars)
    {
        return new OtlpNumberDataPointJson
        {
            Attributes = ConvertAttributes(dimension.Attributes),
            StartTimeUnixNano = startTimeUnixNano,
            TimeUnixNano = endTimeUnixNano,
            AsInt = (value as MetricValue<long>)?.Value,
            AsDouble = (value as MetricValue<double>)?.Value,
            Exemplars = exemplars?.Any() is true ? ConvertExemplars(exemplars) : null
        };
    }

    private static OtlpHistogramDataPointJson[] ConvertHistogramDataPoints(List<DimensionScope> dimensions)
    {
        var dataPoints = new List<OtlpHistogramDataPointJson>();

        foreach (var dimension in dimensions)
        {
            foreach (var value in dimension.Values)
            {
                if (value is not HistogramValue histogramValue)
                {
                    continue;
                }

                var dataPoint = new OtlpHistogramDataPointJson
                {
                    Attributes = ConvertAttributes(dimension.Attributes),
                    StartTimeUnixNano = histogramValue.AggregationStartUnixNano,
                    TimeUnixNano = histogramValue.EndTimeUnixNano,
                    Count = histogramValue.Count,
                    Sum = histogramValue.Sum,
                    BucketCounts = histogramValue.Values,
                    ExplicitBounds = histogramValue.ExplicitBounds,
                    Exemplars = value.HasExemplars ? ConvertExemplars(value.Exemplars) : null
                };

                dataPoints.Add(dataPoint);
            }
        }

        return dataPoints.ToArray();
    }

    private static OtlpExemplarJson[] ConvertExemplars(IEnumerable<MetricsExemplar> exemplars)
    {
        return exemplars.Select(e => new OtlpExemplarJson
        {
            TimeUnixNano = e.TimeUnixNano,
            AsDouble = e.Value,
            SpanId = e.SpanId,
            TraceId = e.TraceId,
            FilteredAttributes = ConvertAttributes(e.Attributes)
        }).ToArray();
    }

    private static OtlpResourceJson ConvertResourceView(OtlpResourceView resourceView)
    {
        var resource = ConvertResource(resourceView.Resource);
        var attributes = resource.Attributes!.ToList();

        // Include additional properties from the resource view
        foreach (var property in resourceView.Properties)
        {
            attributes.Add(new OtlpKeyValueJson
            {
                Key = property.Key,
                Value = new OtlpAnyValueJson { StringValue = property.Value }
            });
        }

        resource.Attributes = attributes.ToArray();
        return resource;
    }

    private static OtlpResourceJson ConvertResource(OtlpResource resource)
    {
        return new OtlpResourceJson
        {
            Attributes =
            [
                new OtlpKeyValueJson
                {
                    Key = OtlpResource.SERVICE_NAME,
                    Value = new OtlpAnyValueJson { StringValue = resource.ResourceName }
                },
                new OtlpKeyValueJson
                {
                    Key = OtlpResource.SERVICE_INSTANCE_ID,
                    Value = new OtlpAnyValueJson { StringValue = resource.InstanceId }
                }
            ]
        };
    }

    private static OtlpInstrumentationScopeJson ConvertScope(OtlpScope scope)
    {
        return new OtlpInstrumentationScopeJson
        {
            Name = scope.Name,
            Version = string.IsNullOrEmpty(scope.Version) ? null : scope.Version,
            Attributes = scope.Attributes.Length > 0 ? ConvertAttributes(scope.Attributes) : null
        };
    }

    private static OtlpKeyValueJson[]? ConvertAttributes(KeyValuePair<string, string>[] attributes, Func<KeyValuePair<string, string>[]>? getAdditionalAttributes = null)
    {
        var additionalAttributes = getAdditionalAttributes?.Invoke();
        var additionalCount = additionalAttributes?.Length ?? 0;

        if (attributes.Length == 0 && additionalCount == 0)
        {
            return null;
        }

        var result = new OtlpKeyValueJson[attributes.Length + additionalCount];

        for (var i = 0; i < attributes.Length; i++)
        {
            result[i] = new OtlpKeyValueJson
            {
                Key = attributes[i].Key,
                Value = new OtlpAnyValueJson { StringValue = attributes[i].Value }
            };
        }

        if (additionalAttributes is not null)
        {
            for (var i = 0; i < additionalAttributes.Length; i++)
            {
                result[attributes.Length + i] = new OtlpKeyValueJson
                {
                    Key = additionalAttributes[i].Key,
                    Value = new OtlpAnyValueJson { StringValue = additionalAttributes[i].Value }
                };
            }
        }

        return result;
    }

    internal static string ConvertResourceToJson(ResourceViewModel resource, IReadOnlyList<ResourceViewModel> allResources)
    {
        var resourceJson = CreateResourceJson(resource, allResources);
        return JsonSerializer.Serialize(resourceJson, ResourceJsonSerializerContext.IndentedContext.ResourceJson);
    }

    internal static ResourceJson CreateResourceJson(ResourceViewModel resource, IReadOnlyList<ResourceViewModel> allResources)
    {
        // Build relationships by matching DisplayName and filtering out hidden resources
        ResourceRelationshipJson[]? relationshipsJson = null;
        if (resource.Relationships.Length > 0)
        {
            var relationships = new List<ResourceRelationshipJson>();
            foreach (var relationship in resource.Relationships)
            {
                var matches = allResources
                    .Where(r => string.Equals(r.DisplayName, relationship.ResourceName, StringComparisons.ResourceName))
                    .Where(r => r.KnownState != KnownResourceState.Hidden)
                    .ToList();

                foreach (var match in matches)
                {
                    relationships.Add(new ResourceRelationshipJson
                    {
                        Type = relationship.Type,
                        ResourceName = ResourceViewModel.GetResourceName(match, allResources)
                    });
                }
            }
            relationshipsJson = relationships.ToArray();
        }

        var resourceJson = new ResourceJson
        {
            Name = resource.Name,
            DisplayName = resource.DisplayName,
            ResourceType = resource.ResourceType,
            ResourceTypeDisplayName = resource.ResourceTypeDisplayName,
            Uid = resource.Uid,
            State = resource.State,
            WaitingFor = resource.TryGetResolvedWaitingForDependencies(allResources, out var waitingForDependencies) ? [.. waitingForDependencies] : null,
            CreationTimestamp = resource.CreationTimeStamp,
            StartTimestamp = resource.StartTimeStamp,
            StopTimestamp = resource.StopTimeStamp,
            HealthStatus = resource.HealthStatus?.ToString(),
            Urls = resource.Urls.Length > 0
                ? resource.Urls.Select(u => new ResourceUrlJson
                {
                    Name = u.EndpointName,
                    DisplayName = u.DisplayProperties.DisplayName is { Length: > 0 } n ? n : null,
                    Url = u.Url.ToString()
                }).ToArray()
                : null,
            Volumes = resource.Volumes.Length > 0
                ? resource.Volumes.Select(v => new ResourceVolumeJson
                {
                    Source = v.Source,
                    Target = v.Target,
                    MountType = v.MountType,
                    IsReadOnly = v.IsReadOnly
                }).ToArray()
                : null,
            Environment = resource.Environment.Length > 0
                ? resource.Environment.Where(e => e.FromSpec).OrderBy(e => e.Name).ToDistinctDictionary(e => e.Name, e => e.Value)
                : null,
            HealthReports = resource.HealthReports.Length > 0
                ? resource.HealthReports.OrderBy(h => h.Name).ToDistinctDictionary(
                    h => h.Name,
                    h => new ResourceHealthReportJson
                    {
                        Status = h.HealthStatus?.ToString(),
                        Description = h.Description,
                        ExceptionMessage = h.ExceptionText
                    })
                : null,
            Properties = resource.Properties.Count > 0
                ? resource.Properties.OrderBy(p => p.Key).ToDistinctDictionary(
                    p => p.Key,
                    p => ConvertPropertyValueToJsonNode(p.Value.Value))
                : null,
            Relationships = relationshipsJson,
            Commands = resource.Commands.Length > 0
                ? resource.Commands
                    .Where(c => c.State == CommandViewModelState.Enabled)
                    .OrderBy(c => c.Name)
                    .ToDistinctDictionary(
                        c => c.Name,
                        c => new ResourceCommandJson
                        {
                            DisplayName = c.GetDisplayName(),
                            Description = c.GetDisplayDescription()
                        })
                : null,
            Source = ResourceSourceViewModel.GetSourceViewModel(resource)?.Value
        };

        return resourceJson;
    }

    private static JsonNode? ConvertPropertyValueToJsonNode(Google.Protobuf.WellKnownTypes.Value value)
    {
        if (value.TryConvertToString(out var stringValue))
        {
            return JsonValue.Create(stringValue);
        }

        if (value.HasNumberValue)
        {
            return JsonValue.Create(value.NumberValue);
        }

        if (value.HasBoolValue)
        {
            return JsonValue.Create(value.BoolValue);
        }

        if (value.StructValue is not null)
        {
            var jsonObject = new JsonObject();
            foreach (var field in value.StructValue.Fields)
            {
                jsonObject[field.Key] = ConvertPropertyValueToJsonNode(field.Value);
            }

            return jsonObject;
        }

        if (value.ListValue is not null)
        {
            var array = new JsonArray();
            foreach (var element in value.ListValue.Values)
            {
                array.Add(ConvertPropertyValueToJsonNode(element));
            }

            return array;
        }

        return null;
    }

    /// <summary>
    /// Gets the destination name stored for a span.
    /// </summary>
    private static string? GetDestination(OtlpSpan span)
    {
        return span.GetDestination()?.ResourceKey.GetCompositeName() ?? span.Attributes.GetPeerAddress();
    }
}
