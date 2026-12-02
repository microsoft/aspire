// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Mcp.Tools;

/// <summary>
/// MCP tool for listing distributed traces.
/// Gets trace data directly from the Dashboard telemetry API.
/// </summary>
internal sealed class ListTracesTool(IDashboardInfoProvider dashboardInfoProvider, IAuxiliaryBackchannelMonitor? auxiliaryBackchannelMonitor, IHttpClientFactory httpClientFactory, ILogger<ListTracesTool> logger) : CliMcpTool
{
    internal const int DefaultLimit = 20;
    internal const string SummaryFormat = "summary";
    internal const string FullFormat = "full";

    private static readonly string[] s_formats = [SummaryFormat, FullFormat];

    private static readonly JsonElement s_inputSchema = JsonDocument.Parse(
        $$"""
        {
          "type": "object",
          "properties": {
            "resourceName": {
              "type": "string",
              "description": "The resource name. This limits traces returned to the specified resource. If no resource name is specified then distributed traces for all resources are returned."
            },
            "search": {
              "type": "string",
              "description": "Full-text search to filter traces. Searches across span names, attribute values, IDs, and other fields."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": {{SharedAIHelpers.TracesLimit}},
              "default": {{DefaultLimit}},
              "description": "Maximum number of the most recent traces to return. Responses are also capped by size."
            },
            "traceId": {
              "type": "string",
              "description": "Return every span of this trace, including span events such as recorded exceptions with their stack traces, instead of a list of traces. resourceName, search, limit and format are ignored when traceId is set."
            },
            "format": {
              "type": "string",
              "enum": ["{{SummaryFormat}}", "{{FullFormat}}"],
              "default": "{{SummaryFormat}}",
              "description": "'summary' returns one compact entry per trace. 'full' returns every span of each trace, so fewer traces fit in a response."
            }
          }
        }
        """).RootElement;

    public override string Name => KnownMcpTools.ListTraces;

    public override string Description => "List distributed traces for resources. A distributed trace is used to track operations. A distributed trace can span multiple resources across a distributed system. By default returns one summary per trace with its ID, duration, resources, root span, slowest span (the child span with the most time not spent in its own children, including its database statement) and first failed span. Pass traceId to get every span of one trace.";

    public override JsonElement GetInputSchema()
    {
        return s_inputSchema;
    }

    public override async ValueTask<CallToolResult> CallToolAsync(CallToolContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;

        // Validate arguments before contacting the dashboard so invalid input is reported as such.
        // traceId selects detail mode, and the schema documents the list-only options as ignored in
        // that mode, so they are only parsed (and can only fail validation) for list requests.
        var traceId = GetOptionalTraceId(arguments);
        string? resourceName = null;
        string? search = null;
        var limit = DefaultLimit;
        var format = SummaryFormat;
        if (traceId is null)
        {
            resourceName = McpToolHelpers.GetOptionalString(arguments, "resourceName");
            search = McpToolHelpers.GetOptionalString(arguments, "search");
            limit = McpToolHelpers.GetOptionalInt32(arguments, "limit", minimum: 1, maximum: SharedAIHelpers.TracesLimit, defaultValue: DefaultLimit);
            format = McpToolHelpers.GetOptionalChoice(arguments, "format", s_formats, defaultValue: SummaryFormat);
        }

        var (apiToken, apiBaseUrl, dashboardBaseUrl) = await dashboardInfoProvider.GetDashboardInfoAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var client = TelemetryCommandHelpers.CreateApiClient(httpClientFactory, apiToken);

            // Resolve resource name to specific instances (handles replicas)
            var resources = await TelemetryCommandHelpers.GetAllResourcesAsync(client, apiBaseUrl, cancellationToken).ConfigureAwait(false);
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, resources.Select(r => new SimpleOtlpResource(r.Name, r.InstanceId)).ToList());
            var excludedNames = auxiliaryBackchannelMonitor is not null
                ? await McpToolHelpers.GetExcludedResourceNamesAsync(auxiliaryBackchannelMonitor, cancellationToken).ConfigureAwait(false)
                : [];

            if (traceId is not null)
            {
                return await GetTraceAsync(client, apiBaseUrl, dashboardBaseUrl, traceId, excludedNames, getResourceName, cancellationToken).ConfigureAwait(false);
            }

            // If a specific resource was requested, check if it's excluded from MCP.
            if (!string.IsNullOrEmpty(resourceName) && McpToolHelpers.CheckResourceExcluded(excludedNames, resourceName) is { } excludedResult)
            {
                return excludedResult;
            }

            // If a resource was specified but not found, return error
            if (!TelemetryCommandHelpers.TryResolveResourceNames(resourceName, resources, out var resolvedResources))
            {
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = $"Resource '{resourceName}' not found." }],
                    IsError = true
                };
            }

            // Without a requested resource, query only the traces that have spans from resources that are not
            // excluded from MCP, so the dashboard applies the limit to traces that can be returned.
            var query = McpToolHelpers.GetTelemetryListQuery(resolvedResources, resources, excludedNames, limit);

            IList<OtlpResourceSpansJson>? resourceSpans = null;
            int? totalCount = null;

            // An empty filter would mean every resource to the dashboard, so when every resource with telemetry is
            // excluded there is nothing to query.
            if (query.Resources is not { Count: 0 })
            {
                // Only the requested number of the latest traces is fetched. The response size budget is applied
                // below, and the API's total count of matching traces reports how many were not returned.
                var url = DashboardUrls.TelemetryTracesApiUrl(apiBaseUrl, query.Resources, limit: query.Limit ?? TelemetryCommandHelpers.MaxTelemetryLimit, search: search);

                logger.LogDebug(
                    "Fetching traces from {Url}",
                    McpToolHelpers.SanitizeDashboardRequestUrl(url));

                var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                TelemetryCommandHelpers.EnsureTelemetryApiResponse(response);

                var apiResponse = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryApiResponse, cancellationToken).ConfigureAwait(false);
                resourceSpans = apiResponse?.Data?.ResourceSpans;
                // Without a query limit the response holds every match, including those of excluded resources
                // that are filtered out below, so the returned items are counted instead.
                totalCount = query.Limit is not null ? apiResponse?.TotalCount : null;
            }

            // Filter out spans from resources that are excluded from MCP, even when a resource was requested:
            // the API selects whole traces that contain the resource, so they can still include spans (and
            // their error and exception details) owned by excluded resources. The query only selected traces with
            // a span from a resource that is not excluded, so this keeps every trace and the total count stays right.
            // The exception is an excluded resource that first sent telemetry after the resources were listed: its
            // traces are removed here, but they could have taken places in the limit and the total for this call.
            resourceSpans = FilterExcludedResources(resourceSpans, excludedNames);

            string tracesData;
            string limitMessage;
            string formatMessage;
            if (format == FullFormat)
            {
                // The full shape keeps the larger token budget it has always had; callers opt into it explicitly.
                (tracesData, limitMessage) = SharedAIHelpers.GetTracesJson(
                    resourceSpans,
                    totalCount,
                    limit,
                    SharedAIHelpers.MaximumListTokenLength,
                    getResourceName,
                    dashboardBaseUrl: dashboardBaseUrl);
                formatMessage = "Each trace includes all of its spans.";
            }
            else
            {
                (tracesData, limitMessage) = SharedAIHelpers.GetTraceSummariesJson(
                    resourceSpans,
                    totalCount,
                    limit,
                    getResourceName,
                    dashboardBaseUrl: dashboardBaseUrl);
                formatMessage = "Each trace is summarized by its root span, slowest span (most self time) and first failed span. Call list_traces with traceId to get every span of a trace.";
            }

            var text = $"""
                {limitMessage}
                {formatMessage}

                # TRACES DATA

                {tracesData}
                """;

            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = text }]
            };
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Failed to fetch traces from Dashboard API");
            var errorMessage = dashboardInfoProvider.IsDirectConnection
                ? await TelemetryCommandHelpers.GetDashboardApiErrorMessageAsync(ex, apiBaseUrl, httpClientFactory, logger, cancellationToken)
                : "Failed to fetch traces from the Dashboard API.";
            throw new McpProtocolException(errorMessage, McpErrorCode.InternalError);
        }
    }

    /// <summary>
    /// Reads the optional traceId argument. A missing, null or empty value selects list mode, matching how other
    /// optional string arguments treat empty values. Any other value must identify a trace, so a non-string or
    /// whitespace-only value is rejected instead of silently falling back to listing traces.
    /// </summary>
    private static string? GetOptionalTraceId(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments?.TryGetValue("traceId", out var element) != true || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var traceId = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (traceId is "")
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(traceId))
        {
            throw new McpProtocolException("Argument 'traceId' must be a string containing a trace ID.", McpErrorCode.InvalidParams);
        }

        return traceId;
    }

    private async Task<CallToolResult> GetTraceAsync(
        HttpClient client,
        string apiBaseUrl,
        string? dashboardBaseUrl,
        string traceId,
        HashSet<string> excludedNames,
        Func<IOtlpResource, string> getResourceName,
        CancellationToken cancellationToken)
    {
        var url = DashboardUrls.TelemetryTraceDetailApiUrl(apiBaseUrl, traceId);

        logger.LogDebug(
            "Fetching trace from {Url}",
            McpToolHelpers.SanitizeDashboardRequestUrl(url));

        var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);

        IList<OtlpResourceSpansJson>? resourceSpans = null;
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            TelemetryCommandHelpers.EnsureTelemetryApiResponse(response);
            var apiResponse = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryApiResponse, cancellationToken).ConfigureAwait(false);
            resourceSpans = FilterExcludedResources(apiResponse?.Data?.ResourceSpans, excludedNames);
        }

        var trace = SharedAIHelpers.GetTracesFromOtlpData(resourceSpans).FirstOrDefault();
        if (trace is null)
        {
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"Trace '{traceId}' not found." }],
                IsError = true
            };
        }

        // Include span events: the list summary shows a recorded exception as a truncated "type: message", and the
        // detail view is where the full message and stack trace can be read.
        var traceData = SharedAIHelpers.GetTraceDto(trace, new PromptContext(), getResourceName, includeEvents: true, dashboardBaseUrl)
            .ToJsonString(SharedAIHelpers.s_jsonSerializerOptions);

        var text = $"""
            Returned trace {trace.TraceId} with {trace.Spans.Count} spans. Call list_trace_structured_logs with this traceId to get the trace's logs.

            # TRACE DATA

            {traceData}
            """;

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }]
        };
    }

    private static IList<OtlpResourceSpansJson>? FilterExcludedResources(IList<OtlpResourceSpansJson>? resourceSpans, HashSet<string> excludedNames)
    {
        if (resourceSpans is null || excludedNames.Count == 0)
        {
            return resourceSpans;
        }

        return resourceSpans
            .Where(rs => rs.Resource?.GetServiceName() is not { } name || !excludedNames.Contains(name))
            .ToArray();
    }
}
