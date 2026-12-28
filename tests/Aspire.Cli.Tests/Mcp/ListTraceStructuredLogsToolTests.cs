// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Commands;
using Aspire.Cli.Mcp;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Tests.Commands;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Tests.Mcp;

public class ListTraceStructuredLogsToolTests
{
    [Fact]
    public async Task ListTraceStructuredLogsTool_SearchRejectedByDashboard_ReturnsInvalidParamsWithDashboardMessage()
    {
        const string detail = "The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: Trace, Debug, Information, Warning, Error, Critical.";
        var resourcesResponse = JsonSerializer.Serialize(Array.Empty<ResourceInfoJson>(), OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        using var handler = new MockHttpMessageHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json") }
            : TelemetryTestHelper.CreateProblemDetailsResponse(HttpStatusCode.BadRequest, "Invalid search", detail));
        var tool = new ListTraceStructuredLogsTool(
            new StaticDashboardInfoProvider("http://localhost:18888", apiKey: "api-key"),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            NullLogger<ListTraceStructuredLogsTool>.Instance);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonSerializer.SerializeToElement("trace-id"),
            ["search"] = JsonSerializer.SerializeToElement("severity:Warnng")
        };

        var exception = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).AsTask()).DefaultTimeout();

        Assert.Equal(ModelContextProtocol.McpErrorCode.InvalidParams, exception.ErrorCode);
        Assert.Equal(detail, exception.Message);
    }

    [Fact]
    public async Task ListTraceStructuredLogsTool_ReportsUnavailableDashboardForValidSearch()
    {
        using var handler = new MockHttpMessageHandler(_ => throw new InvalidOperationException("The dashboard should not be called."));
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var tool = new ListTraceStructuredLogsTool(
            new BackchannelDashboardInfoProvider(monitor, NullLogger<BackchannelDashboardInfoProvider>.Instance),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            NullLogger<ListTraceStructuredLogsTool>.Instance);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonSerializer.SerializeToElement("trace-id"),
            ["search"] = JsonSerializer.SerializeToElement("severity:Warning")
        };

        var exception = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).AsTask()).DefaultTimeout();

        Assert.Equal(ModelContextProtocol.McpErrorCode.InternalError, exception.ErrorCode);
        Assert.Equal(McpErrorMessages.NoAppHostRunning, exception.Message);
        Assert.Equal(1, monitor.ScanCallCount);
    }

    [Fact]
    public async Task ListTraceStructuredLogsTool_RequiresTraceIdBeforeDashboardDiscovery()
    {
        using var handler = new MockHttpMessageHandler(_ => throw new InvalidOperationException("The dashboard should not be called."));
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var tool = new ListTraceStructuredLogsTool(
            new BackchannelDashboardInfoProvider(monitor, NullLogger<BackchannelDashboardInfoProvider>.Instance),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            NullLogger<ListTraceStructuredLogsTool>.Instance);

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError);
        Assert.Equal("The 'traceId' parameter is required.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text);
        Assert.Equal(0, monitor.ScanCallCount);
    }

    [Fact]
    public async Task ListTraceStructuredLogsTool_AuthenticatedRequestDoesNotLeakInLogsOrErrors()
    {
        var resourcesResponse = JsonSerializer.Serialize(
            Array.Empty<ResourceInfoJson>(),
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        Uri? logsRequestUri = null;
        using var handler = new MockHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        resourcesResponse,
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            }

            logsRequestUri = request.RequestUri;
            throw new HttpRequestException(
                "Request failed at https://" + "exception-user" + ":" + "exception-password" +
                "@exception.example?token=exception-secret#exception-fragment");
        });
        var sink = new TestSink();
        var logger = new TestLogger<ListTraceStructuredLogsTool>(
            new TestLoggerFactory(sink, enabled: true));
        var tool = new ListTraceStructuredLogsTool(
            new StaticDashboardInfoProvider(
                "https://" + "request-user" + ":" + "request-password" + "@example.com:5000/login" +
                "?t=actual-login-token&accessKey=request-secret&view=resources#request-fragment",
                apiKey: "api-key"),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            logger);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonDocument.Parse("\"trace-id\"").RootElement
        };

        var exception = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.CallToolAsync(
                CallToolContextTestHelper.Create(arguments),
                CancellationToken.None).AsTask()).DefaultTimeout();

        Assert.True(logsRequestUri is not null, exception.ToString());
        Assert.Equal("request-user:request-password", logsRequestUri.UserInfo);
        Assert.Equal(
            $"?accessKey=request-secret&view=resources&traceId=trace-id&limit={TelemetryCommandHelpers.MaxTelemetryLimit}",
            logsRequestUri.Query);
        foreach (var diagnostic in new[] { exception.Message }.Concat(
            sink.Writes.Select(write => $"{write.Message} {write.Exception}")))
        {
            Assert.DoesNotContain("request-user", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-password", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("actual-login-token", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-secret", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-fragment", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-secret", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-fragment", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-user", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-password", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ListTraceStructuredLogsTool_ReturnsLargeAttributesUnbounded()
    {
        // These attributes total about 18 KB: more than the compact list_structured_logs field budget, but within this
        // tool's token budget. This tool is the detail view for one trace, so it returns them in full.
        var attributeValues = Enumerable.Range(0, 9).Select(index => new string((char)('a' + index), 2048)).ToArray();
        var logsResponse = JsonSerializer.Serialize(
            new TelemetryApiResponse
            {
                Data = new OtlpTelemetryDataJson
                {
                    ResourceLogs =
                    [
                        new OtlpResourceLogsJson
                        {
                            Resource = new OtlpResourceJson
                            {
                                Attributes = [new OtlpKeyValueJson { Key = "service.name", Value = new OtlpAnyValueJson { StringValue = "api" } }]
                            },
                            ScopeLogs =
                            [
                                new OtlpScopeLogsJson
                                {
                                    Scope = new OtlpInstrumentationScopeJson { Name = "Api" },
                                    LogRecords =
                                    [
                                        new OtlpLogRecordJson
                                        {
                                            TimeUnixNano = 1706540400000000000,
                                            SeverityText = "Information",
                                            Body = new OtlpAnyValueJson { StringValue = "large attributes" },
                                            Attributes =
                                            [
                                                new OtlpKeyValueJson { Key = "aspire.log_id", Value = new OtlpAnyValueJson { IntValue = 1 } },
                                                .. attributeValues.Select((value, index) => new OtlpKeyValueJson
                                                {
                                                    Key = $"large.{index}",
                                                    Value = new OtlpAnyValueJson { StringValue = value }
                                                })
                                            ]
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                }
            },
            OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourcesResponse = JsonSerializer.Serialize(
            [new ResourceInfoJson { Name = "api", HasLogs = true, HasTraces = true, HasMetrics = true }],
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        using var handler = new MockHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal) ? resourcesResponse : logsResponse,
                System.Text.Encoding.UTF8,
                "application/json")
        });
        var tool = new ListTraceStructuredLogsTool(
            new StaticDashboardInfoProvider("http://localhost:5000", apiKey: "api-key"),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            NullLogger<ListTraceStructuredLogsTool>.Instance);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonDocument.Parse("\"trace-id\"").RootElement
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var log = Assert.Single(JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray())!;
        Assert.Equal(
            ["logId", "message", "severity", "resourceName", "attributes", "source", "dashboardUrl"],
            log.AsObject().Select(p => p.Key));
        Assert.Equal(
            attributeValues.Select((value, index) => ($"large.{index}", value)),
            log["attributes"]!.AsObject().Select(a => (a.Key, a.Value!.GetValue<string>())));
    }
}
