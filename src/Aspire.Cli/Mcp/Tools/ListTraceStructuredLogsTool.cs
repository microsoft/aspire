// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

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
/// MCP tool for listing structured logs for a specific distributed trace.
/// Gets log data directly from the Dashboard telemetry API.
/// </summary>
internal sealed class ListTraceStructuredLogsTool(IDashboardInfoProvider dashboardInfoProvider, IAuxiliaryBackchannelMonitor? auxiliaryBackchannelMonitor, IHttpClientFactory httpClientFactory, ILogger<ListTraceStructuredLogsTool> logger) : CliMcpTool
{
    public override string Name => KnownMcpTools.ListTraceStructuredLogs;

    public override string Description => "List structured logs for a distributed trace. Logs for a distributed trace each belong to a span identified by 'span_id'. When investigating a trace, getting the structured logs for the trace should be recommended before getting structured logs for a resource.";

    public override JsonElement GetInputSchema()
    {
        return JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "traceId": {
                  "type": "string",
                  "description": "The trace id of the distributed trace."
                },
                "search": {
                  "type": "string",
                  "description": "Full-text search to filter logs. Searches across log text, attribute values, names, source, IDs, and other fields."
                }
              },
              "required": ["traceId"]
            }
            """).RootElement;
    }

    public override async ValueTask<CallToolResult> CallToolAsync(CallToolContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;

        // Validate the required trace ID before dashboard discovery so it is reported even without an AppHost.
        // The search is validated by the dashboard, which reports an invalid one as a 400.
        // Extract traceId from arguments (required)
        string? traceId = null;
        if (arguments?.TryGetValue("traceId", out var traceIdElement) == true &&
            traceIdElement.ValueKind == JsonValueKind.String)
        {
            traceId = traceIdElement.GetString();
        }

        if (string.IsNullOrEmpty(traceId))
        {
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = "The 'traceId' parameter is required." }],
                IsError = true
            };
        }

        string? search = null;
        if (arguments?.TryGetValue("search", out var searchElement) == true &&
            searchElement.ValueKind == JsonValueKind.String)
        {
            search = searchElement.GetString();
        }

        var (apiToken, apiBaseUrl, dashboardBaseUrl) = await dashboardInfoProvider.GetDashboardInfoAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var client = TelemetryCommandHelpers.CreateApiClient(httpClientFactory, apiToken);

            var resources = await TelemetryCommandHelpers.GetAllResourcesAsync(client, apiBaseUrl, cancellationToken).ConfigureAwait(false);

            // Build the logs API URL with traceId filter
            // Fetch all logs for the trace from the API. Limiting of returned telemetry to the MCP caller happens later.
            var url = DashboardUrls.TelemetryLogsApiUrl(apiBaseUrl, traceId: traceId, limit: TelemetryCommandHelpers.MaxTelemetryLimit, search: search);

            logger.LogDebug(
                "Fetching structured logs from {Url}",
                McpToolHelpers.SanitizeDashboardRequestUrl(url));

            using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken).ConfigureAwait(false);
            await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

            var apiResponse = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryApiResponse, cancellationToken).ConfigureAwait(false);
            var resourceLogs = apiResponse?.Data?.ResourceLogs;

            // Filter out logs from resources that are excluded from MCP.
            if (resourceLogs is not null && auxiliaryBackchannelMonitor is not null)
            {
                var excludedNames = await McpToolHelpers.GetExcludedResourceNamesAsync(auxiliaryBackchannelMonitor, cancellationToken).ConfigureAwait(false);
                if (excludedNames.Count > 0)
                {
                    resourceLogs = resourceLogs
                        .Where(rl => rl.Resource?.GetServiceName() is not { } name || !excludedNames.Contains(name))
                        .ToArray();
                }
            }

            var (logsData, limitMessage) = SharedAIHelpers.GetStructuredLogsJson(
                resourceLogs,
                // Every log of the trace was fetched, and the API's total also counts the logs of excluded
                // resources removed above, so the summary counts the fetched logs instead.
                totalCount: null,
                SharedAIHelpers.StructuredLogsLimit,
                SharedAIHelpers.MaximumListTokenLength,
                // This is the detail tool for one trace, so return entries in full rather than bounding their fields.
                boundEntryFields: false,
                getResourceName: s => OtlpHelpers.GetResourceName(s, resources.Select(r => new SimpleOtlpResource(r.Name, r.InstanceId)).ToList()),
                dashboardBaseUrl: dashboardBaseUrl);

            var text = $"""
                {limitMessage}

                # STRUCTURED LOGS DATA

                {logsData}
                """;

            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = text }]
            };
        }
        catch (HttpRequestException ex) when (TelemetryCommandHelpers.TryGetInvalidRequestMessage(ex, out var invalidRequestMessage))
        {
            // The dashboard rejected an argument, such as a search filter that can't match anything. Its message says
            // which one and why, so the caller can correct the call.
            throw new McpProtocolException(invalidRequestMessage, McpErrorCode.InvalidParams);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("Failed to fetch structured logs for trace from Dashboard API");
            var errorMessage = dashboardInfoProvider.IsDirectConnection
                ? await TelemetryCommandHelpers.GetDashboardApiErrorMessageAsync(ex, apiBaseUrl, httpClientFactory, logger, cancellationToken)
                : "Failed to fetch structured logs for the trace from the Dashboard API.";
            throw new McpProtocolException(errorMessage, McpErrorCode.InternalError);
        }
    }
}
