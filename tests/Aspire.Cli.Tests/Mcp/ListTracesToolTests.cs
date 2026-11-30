// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Tests.Mcp;

public class ListTracesToolTests
{
    private static readonly TestHttpClientFactory s_httpClientFactory = new();

    [Fact]
    public async Task ListTracesTool_AuthenticatedRequestDoesNotLeakInLogsOrErrors()
    {
        var resourcesResponse = JsonSerializer.Serialize(
            Array.Empty<ResourceInfoJson>(),
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        Uri? tracesRequestUri = null;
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

            tracesRequestUri = request.RequestUri;
            throw new HttpRequestException(
                "Request failed at https://" + "exception-user" + ":" + "exception-password" +
                "@exception.example?token=exception-secret#exception-fragment");
        });
        var sink = new TestSink();
        var logger = new TestLogger<ListTracesTool>(
            new TestLoggerFactory(sink, enabled: true));
        var tool = new ListTracesTool(
            new StaticDashboardInfoProvider(
                "https://" + "request-user" + ":" + "request-password" + "@example.com:5000/login" +
                "?t=actual-login-token&accessKey=request-secret&view=resources#request-fragment",
                apiKey: "api-key"),
            auxiliaryBackchannelMonitor: null,
            new MockHttpClientFactory(handler),
            logger);

        var exception = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.CallToolAsync(
                CallToolContextTestHelper.Create(),
                CancellationToken.None).AsTask()).DefaultTimeout();

        Assert.True(tracesRequestUri is not null, exception.ToString());
        Assert.Equal("request-user:request-password", tracesRequestUri.UserInfo);
        Assert.Equal(
            $"?accessKey=request-secret&view=resources&limit={TelemetryCommandHelpers.MaxTelemetryLimit}",
            tracesRequestUri.Query);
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
    public async Task ListTracesTool_ReturnsAllSpans_WhenFormatIsFull()
    {
        // Local function to create OtlpResourceSpansJson with service name and instance ID
        static OtlpResourceSpansJson CreateResourceSpans(string serviceName, string? serviceInstanceId, params OtlpSpanJson[] spans)
        {
            var attributes = new List<OtlpKeyValueJson>
            {
                new() { Key = "service.name", Value = new OtlpAnyValueJson { StringValue = serviceName } }
            };
            if (serviceInstanceId is not null)
            {
                attributes.Add(new OtlpKeyValueJson { Key = "service.instance.id", Value = new OtlpAnyValueJson { StringValue = serviceInstanceId } });
            }

            return new OtlpResourceSpansJson
            {
                Resource = new OtlpResourceJson
                {
                    Attributes = [.. attributes]
                },
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Scope = new OtlpInstrumentationScopeJson { Name = "OpenTelemetry" },
                        Spans = spans
                    }
                ]
            };
        }

        // Arrange - Create mock HTTP handler with sample traces response
        var apiResponseObj = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson
            {
                ResourceSpans =
                [
                    CreateResourceSpans("api-service", "instance-1",
                        new OtlpSpanJson
                        {
                            TraceId = "abc123def456789012345678901234567890",
                            SpanId = "span123456789012",
                            Name = "GET /api/products",
                            Kind = 2, // Server
                            StartTimeUnixNano = 1706540400000000000,
                            EndTimeUnixNano = 1706540400100000000,
                            Status = new OtlpSpanStatusJson { Code = 1 }, // Ok
                            Attributes =
                            [
                                new OtlpKeyValueJson { Key = "http.method", Value = new OtlpAnyValueJson { StringValue = "GET" } },
                                new OtlpKeyValueJson { Key = "http.url", Value = new OtlpAnyValueJson { StringValue = "/api/products" } }
                            ]
                        }),
                    CreateResourceSpans("api-service", "instance-2",
                        new OtlpSpanJson
                        {
                            TraceId = "abc123def456789012345678901234567890",
                            SpanId = "span234567890123",
                            ParentSpanId = "span123456789012",
                            Name = "GET /api/catalog",
                            Kind = 3, // Client
                            StartTimeUnixNano = 1706540400010000000,
                            EndTimeUnixNano = 1706540400090000000,
                            Status = new OtlpSpanStatusJson { Code = 1 },
                            Attributes =
                            [
                                new OtlpKeyValueJson { Key = "aspire.destination", Value = new OtlpAnyValueJson { StringValue = "catalog-service" } }
                            ]
                        }),
                    CreateResourceSpans("worker-service", "instance-1",
                        new OtlpSpanJson
                        {
                            TraceId = "xyz789abc123456789012345678901234567890",
                            SpanId = "span345678901234",
                            Name = "ProcessMessage",
                            Kind = 1, // Internal
                            StartTimeUnixNano = 1706540401000000000,
                            EndTimeUnixNano = 1706540401500000000,
                            Status = new OtlpSpanStatusJson { Code = 2 }, // Error
                            Attributes =
                            [
                                new OtlpKeyValueJson { Key = "error", Value = new OtlpAnyValueJson { StringValue = "Processing failed" } }
                            ]
                        })
                ]
            },
            TotalCount = 3,
            ReturnedCount = 3
        };

        var apiResponse = JsonSerializer.Serialize(apiResponseObj, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        // Create resources that match the OtlpResourceSpansJson entries
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api-service", InstanceId = "instance-1", HasLogs = true, HasTraces = true, HasMetrics = true },
            new() { Name = "api-service", InstanceId = "instance-2", HasLogs = true, HasTraces = true, HasMetrics = true },
            new() { Name = "worker-service", InstanceId = "instance-1", HasLogs = true, HasTraces = true, HasMetrics = true }
        };
        var resourcesResponse = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        using var mockHandler = new MockHttpMessageHandler(request =>
        {
            // Handle the resources endpoint
            if (request.RequestUri?.AbsolutePath.Contains("/resources") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json")
                };
            }

            // For traces endpoint, return the traces response
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiResponse, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var mockHttpClientFactory = new MockHttpClientFactory(mockHandler);

        // Use a dashboard URL with path and query string to test that only the base URL is used
        var monitor = CreateMonitorWithDashboard(dashboardUrls: ["http://localhost:18888/login?t=authtoken123"]);
        var tool = CreateTool(monitor, mockHttpClientFactory);

        var arguments = new Dictionary<string, JsonElement>
        {
            ["format"] = JsonSerializer.SerializeToElement("full")
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        Assert.NotNull(result.Content);
        Assert.Single(result.Content);

        var textContent = result.Content[0] as TextContentBlock;
        Assert.NotNull(textContent);

        // Parse the JSON array from the response
        var jsonStartIndex = textContent.Text.IndexOf('[');
        var jsonEndIndex = textContent.Text.LastIndexOf(']') + 1;
        var jsonText = textContent.Text[jsonStartIndex..jsonEndIndex];
        var tracesArray = JsonNode.Parse(jsonText)?.AsArray();

        Assert.NotNull(tracesArray);
        // Should have 2 traces (grouped by traceId)
        Assert.Equal(2, tracesArray.Count);

        // Verify first trace
        var firstTrace = tracesArray[0]?.AsObject();
        Assert.NotNull(firstTrace);
        Assert.Equal("abc123def456789012345678901234567890", firstTrace["traceId"]?.GetValue<string>());

        // Verify spans in first trace have correct source and destination
        var spans = firstTrace["spans"]?.AsArray();
        Assert.NotNull(spans);
        Assert.Equal(2, spans.Count);

        // Verify dashboardUrl is included for each trace with correct URLs
        Assert.Equal("http://localhost:18888/traces/detail/abc123def456789012345678901234567890", firstTrace["dashboardUrl"]?.GetValue<string>());

        // First span (server) should have source from resource name, no destination
        var serverSpan = spans.FirstOrDefault(s => s?["kind"]?.GetValue<string>() == "Server")?.AsObject();
        Assert.NotNull(serverSpan);
        Assert.Equal("api-service-instance-1", serverSpan["source"]?.GetValue<string>());
        Assert.Null(serverSpan["destination"]);

        // Second span (client) should have source from resource name and destination from aspire.destination
        var clientSpan = spans.FirstOrDefault(s => s?["kind"]?.GetValue<string>() == "Client")?.AsObject();
        Assert.NotNull(clientSpan);
        Assert.Equal("api-service-instance-2", clientSpan["source"]?.GetValue<string>());
        Assert.Equal("catalog-service", clientSpan["destination"]?.GetValue<string>());

        // Verify second trace
        var secondTrace = tracesArray[1]?.AsObject();
        Assert.NotNull(secondTrace);
        Assert.Equal("xyz789abc123456789012345678901234567890", secondTrace["traceId"]?.GetValue<string>());

        Assert.Equal("http://localhost:18888/traces/detail/xyz789abc123456789012345678901234567890", secondTrace["dashboardUrl"]?.GetValue<string>());

        // Verify spans in second trace have correct source and destination
        var secondTraceSpans = secondTrace["spans"]?.AsArray();
        Assert.NotNull(secondTraceSpans);
        Assert.Single(secondTraceSpans);

        // Internal span should have source from resource name (worker-service has no instance ID), no destination
        var internalSpan = secondTraceSpans[0]?.AsObject();
        Assert.NotNull(internalSpan);
        Assert.Equal("Internal", internalSpan["kind"]?.GetValue<string>());
        Assert.Equal("worker-service", internalSpan["source"]?.GetValue<string>());
        Assert.Null(internalSpan["destination"]);
    }

    [Fact]
    public async Task ListTracesTool_ReturnsEmptyTraces_WhenApiReturnsNoData()
    {
        // Arrange - Create mock HTTP handler with empty traces response
        var apiResponseObj = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = [] },
            TotalCount = 0,
            ReturnedCount = 0
        };
        var apiResponse = JsonSerializer.Serialize(apiResponseObj, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api-service", InstanceId = null, HasLogs = true, HasTraces = true, HasMetrics = true }
        };
        var resourcesResponse = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        using var mockHandler = new MockHttpMessageHandler(request =>
        {
            // Handle the resources endpoint
            if (request.RequestUri?.AbsolutePath.Contains("/resources") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json")
                };
            }

            // For traces endpoint, return empty traces response
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiResponse, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var mockHttpClientFactory = new MockHttpClientFactory(mockHandler);

        var monitor = CreateMonitorWithDashboard();
        var tool = CreateTool(monitor, mockHttpClientFactory);

        // Act
        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        // Assert
        Assert.True(result.IsError is null or false);
        Assert.NotNull(result.Content);
        Assert.Single(result.Content);

        var textContent = result.Content[0] as TextContentBlock;
        Assert.NotNull(textContent);
        Assert.Contains("TRACES DATA", textContent.Text);
        // Empty array should be returned
        Assert.Contains("[]", textContent.Text);
    }

    [Fact]
    public async Task ListTracesTool_ReturnsResourceNotFound_WhenResourceDoesNotExist()
    {
        // Arrange - Create mock HTTP handler that returns resources that don't match the requested name
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "other-resource", InstanceId = null, HasLogs = true, HasTraces = true, HasMetrics = true }
        };
        var resourcesResponse = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        var emptyTracesResponse = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = [] },
            TotalCount = 0,
            ReturnedCount = 0
        };
        var emptyTracesJson = JsonSerializer.Serialize(emptyTracesResponse, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        using var mockHandler = new MockHttpMessageHandler(request =>
        {
            // Check if this is the resources lookup request
            if (request.RequestUri?.AbsolutePath.Contains("/resources") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json")
                };
            }

            // For any other request, return empty traces response
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(emptyTracesJson, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var mockHttpClientFactory = new MockHttpClientFactory(mockHandler);

        var monitor = CreateMonitorWithDashboard();
        var tool = CreateTool(monitor, mockHttpClientFactory);

        var arguments = new Dictionary<string, JsonElement>
        {
            ["resourceName"] = JsonDocument.Parse("\"non-existent-resource\"").RootElement
        };

        // Act
        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        // Assert
        Assert.True(result.IsError);
        var textContent = result.Content![0] as TextContentBlock;
        Assert.NotNull(textContent);
        Assert.Contains("Resource 'non-existent-resource' not found", textContent.Text);
    }

    [Fact]
    public async Task ListTracesTool_FiltersTracesByResource_WhenResourceNameProvided()
    {
        // Arrange - Create mock HTTP handler with traces from multiple resources
        static OtlpResourceSpansJson CreateResourceSpans(string serviceName, string? serviceInstanceId, params OtlpSpanJson[] spans)
        {
            var attributes = new List<OtlpKeyValueJson>
            {
                new() { Key = "service.name", Value = new OtlpAnyValueJson { StringValue = serviceName } }
            };
            if (serviceInstanceId is not null)
            {
                attributes.Add(new OtlpKeyValueJson { Key = "service.instance.id", Value = new OtlpAnyValueJson { StringValue = serviceInstanceId } });
            }

            return new OtlpResourceSpansJson
            {
                Resource = new OtlpResourceJson
                {
                    Attributes = [.. attributes]
                },
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Scope = new OtlpInstrumentationScopeJson { Name = "OpenTelemetry" },
                        Spans = spans
                    }
                ]
            };
        }

        var apiResponseObj = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson
            {
                ResourceSpans =
                [
                    CreateResourceSpans("api-service", null,
                        new OtlpSpanJson
                        {
                            TraceId = "trace123",
                            SpanId = "span123",
                            Name = "GET /api/products",
                            Kind = 2,
                            StartTimeUnixNano = 1706540400000000000,
                            EndTimeUnixNano = 1706540400100000000,
                            Status = new OtlpSpanStatusJson { Code = 1 }
                        })
                ]
            },
            TotalCount = 1,
            ReturnedCount = 1
        };

        var apiResponse = JsonSerializer.Serialize(apiResponseObj, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api-service", InstanceId = null, HasLogs = true, HasTraces = true, HasMetrics = true },
            new() { Name = "worker-service", InstanceId = null, HasLogs = true, HasTraces = true, HasMetrics = true }
        };
        var resourcesResponse = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        string? capturedUrl = null;
        using var mockHandler = new MockHttpMessageHandler(request =>
        {
            // Capture the URL for assertions
            capturedUrl = request.RequestUri?.ToString();

            if (request.RequestUri?.AbsolutePath.Contains("/resources") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiResponse, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var mockHttpClientFactory = new MockHttpClientFactory(mockHandler);

        var monitor = CreateMonitorWithDashboard();
        var tool = CreateTool(monitor, mockHttpClientFactory);

        var arguments = new Dictionary<string, JsonElement>
        {
            ["resourceName"] = JsonDocument.Parse("\"api-service\"").RootElement
        };

        // Act
        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        // Assert
        Assert.True(result.IsError is null or false);
        Assert.NotNull(capturedUrl);
        // Verify the URL contains the resource name filter
        Assert.Contains("api-service", capturedUrl);
    }

    /// <summary>
    /// Creates a ListTracesTool instance for testing with optional custom dependencies.
    /// </summary>
    private static ListTracesTool CreateTool(
        TestAuxiliaryBackchannelMonitor? monitor = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        var actualMonitor = monitor ?? new TestAuxiliaryBackchannelMonitor();
        IDashboardInfoProvider dashboardInfoProvider = new BackchannelDashboardInfoProvider(actualMonitor, NullLogger<BackchannelDashboardInfoProvider>.Instance);
        return new ListTracesTool(
            dashboardInfoProvider,
            actualMonitor,
            httpClientFactory ?? s_httpClientFactory,
            NullLogger<ListTracesTool>.Instance);
    }

    /// <summary>
    /// Creates a TestAuxiliaryBackchannelMonitor with a connection configured with dashboard info.
    /// </summary>
    private static TestAuxiliaryBackchannelMonitor CreateMonitorWithDashboard(
        string apiBaseUrl = "http://localhost:5000",
        string apiToken = "test-token",
        string[]? dashboardUrls = null)
    {
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            DashboardInfoResponse = new GetDashboardInfoResponse
            {
                ApiBaseUrl = apiBaseUrl,
                ApiToken = apiToken,
                DashboardUrls = dashboardUrls ?? ["http://localhost:18888"]
            }
        };
        monitor.AddConnection("socket.hash1", connection);
        return monitor;
    }

    [Fact]
    public async Task ListTracesTool_WithSearch_PassesSearchToUrl()
    {
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api-service", InstanceId = null, HasLogs = true, HasTraces = true, HasMetrics = true }
        };
        var resourcesResponse = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        var apiResponseObj = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = [] },
            TotalCount = 0,
            ReturnedCount = 0
        };
        var apiResponse = JsonSerializer.Serialize(apiResponseObj, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        string? capturedUrl = null;
        using var mockHandler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (request.RequestUri?.AbsolutePath.Contains("/resources") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json")
                };
            }

            capturedUrl = url;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiResponse, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var mockHttpClientFactory = new MockHttpClientFactory(mockHandler);

        var monitor = CreateMonitorWithDashboard();
        var tool = CreateTool(monitor, mockHttpClientFactory);

        var arguments = new Dictionary<string, JsonElement>
        {
            ["search"] = JsonDocument.Parse("\"GET /api\"").RootElement
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        Assert.NotNull(capturedUrl);
        Assert.Contains("search=", capturedUrl);
    }

    [Fact]
    public void ListTracesTool_InputSchema_HasSearchProperty()
    {
        var tool = CreateTool();

        var schema = tool.GetInputSchema();

        Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        Assert.True(schema.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("search", out var search));
        Assert.True(search.TryGetProperty("type", out var type));
        Assert.Equal("string", type.GetString());
    }

    [Fact]
    public async Task ListTracesTool_SummarizesEachTrace_ByDefault()
    {
        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        var apiResponse = CreateTracesResponse(
            CreateResourceSpans("frontend",
                new OtlpSpanJson
                {
                    TraceId = traceId,
                    SpanId = "1000000000000001",
                    Name = "GET /orders",
                    Kind = 2,
                    StartTimeUnixNano = 1706540400000000000,
                    EndTimeUnixNano = 1706540401200000000,
                    Status = new OtlpSpanStatusJson { Code = 2 },
                    Attributes = [new OtlpKeyValueJson { Key = "http.response.status_code", Value = new OtlpAnyValueJson { IntValue = 500 } }]
                },
                new OtlpSpanJson
                {
                    TraceId = traceId,
                    SpanId = "1000000000000002",
                    ParentSpanId = "1000000000000001",
                    Name = "GET",
                    Kind = 3,
                    StartTimeUnixNano = 1706540400010000000,
                    EndTimeUnixNano = 1706540401150000000,
                    Status = new OtlpSpanStatusJson { Code = 2 },
                    Attributes = [new OtlpKeyValueJson { Key = "aspire.destination", Value = new OtlpAnyValueJson { StringValue = "api" } }]
                }),
            CreateResourceSpans("api",
                new OtlpSpanJson
                {
                    TraceId = traceId,
                    SpanId = "2000000000000001",
                    ParentSpanId = "1000000000000002",
                    Name = "postgres",
                    Kind = 3,
                    StartTimeUnixNano = 1706540400020000000,
                    EndTimeUnixNano = 1706540400920000000,
                    Status = new OtlpSpanStatusJson { Code = 1 },
                    Attributes = [new OtlpKeyValueJson { Key = "db.query.text", Value = new OtlpAnyValueJson { StringValue = "SELECT * FROM orders WHERE customer_id = $1" } }]
                },
                new OtlpSpanJson
                {
                    TraceId = traceId,
                    SpanId = "2000000000000002",
                    ParentSpanId = "1000000000000002",
                    Name = "postgres",
                    Kind = 3,
                    StartTimeUnixNano = 1706540400930000000,
                    EndTimeUnixNano = 1706540401000000000,
                    Status = new OtlpSpanStatusJson { Code = 2, Message = "permission denied" },
                    Attributes = [new OtlpKeyValueJson { Key = "db.statement", Value = new OtlpAnyValueJson { StringValue = "UPDATE orders SET status = 'seen'" } }],
                    Events =
                    [
                        new OtlpSpanEventJson
                        {
                            Name = "exception",
                            TimeUnixNano = 1706540401000000000,
                            Attributes =
                            [
                                new OtlpKeyValueJson { Key = "exception.type", Value = new OtlpAnyValueJson { StringValue = "Npgsql.PostgresException" } },
                                new OtlpKeyValueJson { Key = "exception.message", Value = new OtlpAnyValueJson { StringValue = "25006: cannot execute UPDATE in a read-only transaction" } },
                                new OtlpKeyValueJson { Key = "exception.stacktrace", Value = new OtlpAnyValueJson { StringValue = "at Npgsql.NpgsqlConnector.ReadMessage()" } }
                            ]
                        }
                    ]
                }));
        using var handler = CreateHandler(apiResponse, ["frontend", "api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        await Verify(Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text, "txt");
    }

    [Fact]
    public async Task ListTracesTool_ReturnsLatestTracesUpToLimit()
    {
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api", Enumerable.Range(0, 5).Select(index => new OtlpSpanJson
        {
            TraceId = $"trace{index}",
            SpanId = $"span{index}",
            Name = $"GET /items/{index}",
            StartTimeUnixNano = 1706540400000000000 + (ulong)index,
            EndTimeUnixNano = 1706540400100000000 + (ulong)index
        }).ToArray()));
        using var handler = CreateHandler(apiResponse, ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["limit"] = JsonSerializer.SerializeToElement(2)
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        Assert.StartsWith("Returned latest 2 traces. Earlier 3 traces not returned because of the limit of 2.", text, StringComparison.Ordinal);
        var traces = JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray();
        Assert.Equal(["trace3", "trace4"], traces.Select(trace => trace!["traceId"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("full")]
    public async Task ListTracesTool_ReturnsNewestTrace_WhenResourcesAreInterleaved(string format)
    {
        // The API groups spans by resource, so the newest trace is not the last one in the response.
        var apiResponse = CreateTracesResponse(
            CreateResourceSpans("api",
                new OtlpSpanJson { TraceId = "first", SpanId = "span1", Name = "GET /first", StartTimeUnixNano = 1706540400000000001, EndTimeUnixNano = 1706540400100000000 },
                new OtlpSpanJson { TraceId = "newest", SpanId = "span3", Name = "GET /newest", StartTimeUnixNano = 1706540400000000003, EndTimeUnixNano = 1706540400100000000 }),
            CreateResourceSpans("worker",
                new OtlpSpanJson { TraceId = "middle", SpanId = "span2", Name = "process", StartTimeUnixNano = 1706540400000000002, EndTimeUnixNano = 1706540400100000000 }));
        using var handler = CreateHandler(apiResponse, ["api", "worker"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["limit"] = JsonSerializer.SerializeToElement(1),
            ["format"] = JsonSerializer.SerializeToElement(format)
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var traces = JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray();
        Assert.Equal(["newest"], traces.Select(trace => trace!["traceId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ListTracesTool_SlowestSpanSubtractsOverlappingChildrenOnce()
    {
        // "parallel" lasts 1,000 ms and has two fully overlapping 400 ms children, so its self time is 600 ms,
        // which is more than the 400 ms of either child.
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api",
            new OtlpSpanJson { TraceId = "trace1", SpanId = "root", Name = "GET /orders", StartTimeUnixNano = 1706540400000000000, EndTimeUnixNano = 1706540401100000000 },
            new OtlpSpanJson { TraceId = "trace1", SpanId = "parallel", ParentSpanId = "root", Name = "fan out", StartTimeUnixNano = 1706540400050000000, EndTimeUnixNano = 1706540401050000000 },
            new OtlpSpanJson { TraceId = "trace1", SpanId = "child1", ParentSpanId = "parallel", Name = "query 1", StartTimeUnixNano = 1706540400100000000, EndTimeUnixNano = 1706540400500000000 },
            new OtlpSpanJson { TraceId = "trace1", SpanId = "child2", ParentSpanId = "parallel", Name = "query 2", StartTimeUnixNano = 1706540400100000000, EndTimeUnixNano = 1706540400500000000 }));
        using var handler = CreateHandler(apiResponse, ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var trace = Assert.Single(JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray());
        Assert.Equal("parallel", trace!["slowestSpan"]!["spanId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListTracesTool_ReturnsTraceWithBoundedTitle_WhenRootSpanNameIsVeryLong()
    {
        var longName = new string('x', 20_000);
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api",
            new OtlpSpanJson { TraceId = "trace1", SpanId = "root", Name = longName, StartTimeUnixNano = 1706540400000000000, EndTimeUnixNano = 1706540400100000000 }));
        using var handler = CreateHandler(apiResponse, ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var trace = Assert.Single(JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray());
        Assert.Equal("trace1", trace!["traceId"]!.GetValue<string>());
        Assert.Equal($"{longName[..512]}...[TRUNCATED]", trace["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListTracesTool_DefaultResponseStaysCompact_WhenManyLargeTracesExist()
    {
        var largeValue = new string('x', 1500);
        var spans = Enumerable.Range(0, 300).SelectMany(traceIndex => Enumerable.Range(0, 10).Select(spanIndex => new OtlpSpanJson
        {
            TraceId = $"trace{traceIndex:D3}",
            SpanId = $"span{traceIndex:D3}{spanIndex:D2}",
            ParentSpanId = spanIndex == 0 ? null : $"span{traceIndex:D3}00",
            Name = $"operation {spanIndex}",
            StartTimeUnixNano = 1706540400000000000 + (ulong)(traceIndex * 1000 + spanIndex),
            EndTimeUnixNano = 1706540400100000000 + (ulong)(traceIndex * 1000 + spanIndex),
            Attributes = [new OtlpKeyValueJson { Key = "db.query.text", Value = new OtlpAnyValueJson { StringValue = largeValue } }]
        })).ToArray();
        using var handler = CreateHandler(CreateTracesResponse(CreateResourceSpans("api", spans)), ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 20_000);
        Assert.StartsWith("Returned latest ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListTracesTool_DefaultResponseStaysCompact_WhenTracesHaveNonAsciiText()
    {
        // CJK characters are written as three UTF-8 bytes each, so these summaries are three times larger than their
        // character count.
        var spans = Enumerable.Range(0, 20).SelectMany(traceIndex => new[]
        {
            new OtlpSpanJson
            {
                TraceId = $"trace{traceIndex:D2}",
                SpanId = $"root{traceIndex:D2}",
                Name = new string((char)(0x4E00 + traceIndex), 1000),
                StartTimeUnixNano = 1706540400000000000 + (ulong)traceIndex * 1000,
                EndTimeUnixNano = 1706540400100000000 + (ulong)traceIndex * 1000,
                Status = new OtlpSpanStatusJson { Code = 2, Message = new string((char)(0x5E00 + traceIndex), 1000) }
            },
            new OtlpSpanJson
            {
                TraceId = $"trace{traceIndex:D2}",
                SpanId = $"child{traceIndex:D2}",
                ParentSpanId = $"root{traceIndex:D2}",
                Name = new string((char)(0x6E00 + traceIndex), 1000),
                StartTimeUnixNano = 1706540400000000001 + (ulong)traceIndex * 1000,
                EndTimeUnixNano = 1706540400090000000 + (ulong)traceIndex * 1000,
                Status = new OtlpSpanStatusJson { Code = 2, Message = new string((char)(0x7E00 + traceIndex), 1000) },
                Attributes = [new OtlpKeyValueJson { Key = "db.query.text", Value = new OtlpAnyValueJson { StringValue = new string((char)(0x8E00 + traceIndex), 1000) } }]
            }
        }).ToArray();
        using var handler = CreateHandler(CreateTracesResponse(CreateResourceSpans("api", spans)), ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 20_000);
        Assert.StartsWith("Returned latest 3 traces. Earlier 17 traces not returned because of size limits.", text, StringComparison.Ordinal);
        var traces = JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray();
        Assert.Equal(["trace17", "trace18", "trace19"], traces.Select(trace => trace!["traceId"]!.GetValue<string>()));

        // 512 bytes hold 170 three-byte characters.
        Assert.Equal($"{new string((char)(0x4E00 + 19), 170)}...[TRUNCATED]", traces[^1]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListTracesTool_ShortensTitle_WithoutSplittingSurrogatePair()
    {
        // An emoji is a surrogate pair written as the 12-byte escape 😀. The search for the longest prefix
        // that fits 512 bytes measures prefixes ending between the two halves of a pair, which must not fail the call,
        // and the result must not end with half a pair: 42 emoji fit after the "a".
        const string emoji = "😀";
        var span = new OtlpSpanJson
        {
            TraceId = "trace01",
            SpanId = "root01",
            Name = "a" + string.Concat(Enumerable.Repeat(emoji, 3000)),
            StartTimeUnixNano = 1706540400000000000,
            EndTimeUnixNano = 1706540400100000000
        };
        using var handler = CreateHandler(CreateTracesResponse(CreateResourceSpans("api", span)), ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var trace = Assert.Single(JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray());
        Assert.Equal($"a{string.Concat(Enumerable.Repeat(emoji, 42))}...[TRUNCATED]", trace!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListTracesTool_BoundsResources_WhenNewestTraceHasManyResources()
    {
        // 300 distinct 64-character resource names exceed the whole list budget by themselves, so without bounding
        // the newest trace would not fit and the response would contain no traces at all.
        var resourceNames = Enumerable.Range(0, 300).Select(index => $"resource{index:D3}".PadRight(64, 'x')).ToArray();
        var newestTrace = resourceNames.Select((name, index) => CreateResourceSpans(name, new OtlpSpanJson
        {
            TraceId = "newest",
            SpanId = $"span{index:D3}",
            ParentSpanId = index == 0 ? null : "span000",
            Name = $"operation {index}",
            StartTimeUnixNano = 1706540400000001000 + (ulong)index,
            EndTimeUnixNano = 1706540400100000000
        }));
        var olderTraces = CreateResourceSpans("api",
            new OtlpSpanJson { TraceId = "older1", SpanId = "older1", Name = "GET /older1", StartTimeUnixNano = 1706540400000000001, EndTimeUnixNano = 1706540400100000000 },
            new OtlpSpanJson { TraceId = "older2", SpanId = "older2", Name = "GET /older2", StartTimeUnixNano = 1706540400000000002, EndTimeUnixNano = 1706540400100000000 });
        using var handler = CreateHandler(CreateTracesResponse([olderTraces, .. newestTrace]), ["api", .. resourceNames]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 20_000);
        Assert.StartsWith("Returned 3 traces.", text, StringComparison.Ordinal);
        var traces = JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray();
        Assert.Equal(["older1", "older2", "newest"], traces.Select(trace => trace!["traceId"]!.GetValue<string>()));

        var newest = traces[^1]!;
        Assert.Equal(300, newest["spanCount"]!.GetValue<int>());
        Assert.Equal(resourceNames[..16], newest["resources"]!.AsArray().Select(resource => resource!.GetValue<string>()));
        Assert.Equal(284, newest["resourcesOmitted"]!.GetValue<int>());
        Assert.Null(traces[0]!["resourcesOmitted"]);
    }

    [Fact]
    public async Task ListTracesTool_ReturnsEverySpanOfTrace_WhenTraceIdProvided()
    {
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api",
            new OtlpSpanJson { TraceId = "trace1", SpanId = "root", Name = "GET /orders", StartTimeUnixNano = 1706540400000000000, EndTimeUnixNano = 1706540400100000000 },
            new OtlpSpanJson { TraceId = "trace1", SpanId = "child", ParentSpanId = "root", Name = "SELECT orders", StartTimeUnixNano = 1706540400010000000, EndTimeUnixNano = 1706540400090000000 }));
        var requestedPaths = new List<string>();
        using var handler = CreateHandler(apiResponse, ["api"], request => requestedPaths.Add(request.RequestUri!.AbsolutePath));
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonSerializer.SerializeToElement("trace1"),
            ["search"] = JsonSerializer.SerializeToElement("ignored"),
            // List-only options are ignored in detail mode, so values that would be rejected for a list don't fail.
            ["limit"] = JsonSerializer.SerializeToElement(0),
            ["format"] = JsonSerializer.SerializeToElement("bogus")
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        Assert.Equal(["/api/telemetry/resources", "/api/telemetry/traces/trace1"], requestedPaths);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        Assert.StartsWith("Returned trace trace1 with 2 spans.", text, StringComparison.Ordinal);
        var trace = JsonNode.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)])!.AsObject();
        Assert.Equal(["root", "child"], trace["spans"]!.AsArray().Select(span => span!["spanId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ListTracesTool_ReturnsError_WhenTraceIdNotFound()
    {
        var resourcesResponse = JsonSerializer.Serialize(Array.Empty<ResourceInfoJson>(), OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        using var handler = new MockHttpMessageHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(resourcesResponse, System.Text.Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonSerializer.SerializeToElement("missing")
        };

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(arguments), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError);
        Assert.Equal("Trace 'missing' not found.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text);
    }

    [Fact]
    public async Task ListTracesTool_ReturnsFullException_WhenTraceIdProvidedAndSummaryTruncatesIt()
    {
        const string exceptionType = "System.InvalidOperationException";
        // Longer than the 2,048-character prompt cap, and the stack trace repeats a recursive frame so it would be
        // damaged by the prompt context's duplicate-line removal; the detail must return both exactly as sent.
        var exceptionMessage = new string('x', 3000);
        var stackTrace = string.Concat(Enumerable.Repeat("   at Orders.Api.CategoryTree.Visit(Category category)\n", 20))
            + "   at Orders.Api.OrderHandler.HandleAsync()\n   at Microsoft.AspNetCore.Routing.EndpointMiddleware.Invoke(HttpContext httpContext)";
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api",
            new OtlpSpanJson
            {
                TraceId = "trace1",
                SpanId = "root",
                Name = "GET /orders",
                StartTimeUnixNano = 1706540400000000000,
                EndTimeUnixNano = 1706540400100000000,
                Status = new OtlpSpanStatusJson { Code = 2 },
                Events =
                [
                    new OtlpSpanEventJson
                    {
                        Name = "exception",
                        TimeUnixNano = 1706540400090000000,
                        Attributes =
                        [
                            new OtlpKeyValueJson { Key = "exception.type", Value = new OtlpAnyValueJson { StringValue = exceptionType } },
                            new OtlpKeyValueJson { Key = "exception.message", Value = new OtlpAnyValueJson { StringValue = exceptionMessage } },
                            new OtlpKeyValueJson { Key = "exception.stacktrace", Value = new OtlpAnyValueJson { StringValue = stackTrace } }
                        ]
                    }
                ]
            }));
        using var handler = CreateHandler(apiResponse, ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var summaryResult = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var summaryText = Assert.IsType<TextContentBlock>(Assert.Single(summaryResult.Content!)).Text;
        var summary = Assert.Single(JsonNode.Parse(summaryText[summaryText.IndexOf('[')..(summaryText.LastIndexOf(']') + 1)])!.AsArray())!;
        Assert.Equal(
            $"{$"{exceptionType}: {exceptionMessage}"[..512]}...[TRUNCATED]",
            summary["firstErrorSpan"]!["exception"]!.GetValue<string>());

        var detailArguments = new Dictionary<string, JsonElement>
        {
            ["traceId"] = JsonSerializer.SerializeToElement("trace1")
        };
        var detailResult = await tool.CallToolAsync(CallToolContextTestHelper.Create(detailArguments), CancellationToken.None).DefaultTimeout();

        Assert.True(detailResult.IsError is null or false);
        var detailText = Assert.IsType<TextContentBlock>(Assert.Single(detailResult.Content!)).Text;
        var trace = JsonNode.Parse(detailText[detailText.IndexOf('{')..(detailText.LastIndexOf('}') + 1)])!.AsObject();
        var span = Assert.Single(trace["spans"]!.AsArray())!;
        var spanEvent = Assert.Single(span["events"]!.AsArray())!;
        Assert.Equal("exception", spanEvent["name"]!.GetValue<string>());
        Assert.Equal(
            [
                new KeyValuePair<string, string>("exception.type", exceptionType),
                new KeyValuePair<string, string>("exception.message", exceptionMessage),
                new KeyValuePair<string, string>("exception.stacktrace", stackTrace)
            ],
            spanEvent["attributes"]!.AsObject().Select(a => new KeyValuePair<string, string>(a.Key, a.Value!.GetValue<string>())));
    }

    [Theory]
    [InlineData("""{"limit":0}""", "Argument 'limit' must be an integer from 1 through 800.")]
    [InlineData("""{"limit":"5"}""", "Argument 'limit' must be an integer from 1 through 800.")]
    [InlineData("""{"format":"compact"}""", "Argument 'format' must be one of: summary, full.")]
    [InlineData("""{"traceId":"   "}""", "Argument 'traceId' must be a string containing a trace ID.")]
    [InlineData("""{"traceId":123}""", "Argument 'traceId' must be a string containing a trace ID.")]
    public async Task ListTracesTool_RejectsInvalidArguments(string json, string expectedMessage)
    {
        using var arguments = JsonDocument.Parse(json);
        var tool = CreateTool(CreateMonitorWithDashboard());
        var context = CallToolContextTestHelper.Create(
            arguments.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone()));

        var exception = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => tool.CallToolAsync(context, CancellationToken.None).AsTask()).DefaultTimeout();

        Assert.Equal(ModelContextProtocol.McpErrorCode.InvalidParams, exception.ErrorCode);
        Assert.Equal(expectedMessage, exception.Message);
    }

    [Fact]
    public async Task ListTracesTool_SummaryUsesTopMostSpanAsRoot_WhenTraceHasNoParentlessSpan()
    {
        // The server span's parent belongs to a caller outside the app, so no span in the trace lacks a parent.
        // The database span is listed first to make sure the root isn't chosen by response order.
        var apiResponse = CreateTracesResponse(CreateResourceSpans("api",
            new OtlpSpanJson
            {
                TraceId = "trace1",
                SpanId = "db",
                ParentSpanId = "server",
                Name = "postgres",
                Kind = 3,
                StartTimeUnixNano = 1706540400050000000,
                EndTimeUnixNano = 1706540400950000000,
                Attributes = [new OtlpKeyValueJson { Key = "db.query.text", Value = new OtlpAnyValueJson { StringValue = "SELECT * FROM orders" } }]
            },
            new OtlpSpanJson
            {
                TraceId = "trace1",
                SpanId = "server",
                ParentSpanId = "external-client",
                Name = "GET /orders",
                Kind = 2,
                StartTimeUnixNano = 1706540400000000000,
                EndTimeUnixNano = 1706540401000000000
            }));
        using var handler = CreateHandler(apiResponse, ["api"]);
        var tool = CreateTool(CreateMonitorWithDashboard(), new MockHttpClientFactory(handler));

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        var trace = Assert.Single(JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!.AsArray())!;
        Assert.Equal("GET /orders", trace["title"]!.GetValue<string>());
        Assert.Equal("server", trace["rootSpan"]!["spanId"]!.GetValue<string>());
        Assert.Equal("db", trace["slowestSpan"]!["spanId"]!.GetValue<string>());
        Assert.Equal("SELECT * FROM orders", trace["slowestSpan"]!["statement"]!.GetValue<string>());
    }

    private static OtlpResourceSpansJson CreateResourceSpans(string serviceName, params OtlpSpanJson[] spans)
    {
        return new OtlpResourceSpansJson
        {
            Resource = new OtlpResourceJson
            {
                Attributes = [new OtlpKeyValueJson { Key = "service.name", Value = new OtlpAnyValueJson { StringValue = serviceName } }]
            },
            ScopeSpans = [new OtlpScopeSpansJson { Scope = new OtlpInstrumentationScopeJson { Name = "OpenTelemetry" }, Spans = spans }]
        };
    }

    private static string CreateTracesResponse(params OtlpResourceSpansJson[] resourceSpans)
    {
        return JsonSerializer.Serialize(
            new TelemetryApiResponse { Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans } },
            OtlpJsonSerializerContext.Default.TelemetryApiResponse);
    }

    private static MockHttpMessageHandler CreateHandler(string tracesResponse, string[] resourceNames, Action<HttpRequestMessage>? onRequest = null)
    {
        var resourcesResponse = JsonSerializer.Serialize(
            resourceNames.Select(name => new ResourceInfoJson { Name = name, HasLogs = true, HasTraces = true, HasMetrics = true }).ToArray(),
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        return new MockHttpMessageHandler(request =>
        {
            onRequest?.Invoke(request);
            var content = request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal) ? resourcesResponse : tracesResponse;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json")
            };
        });
    }
}
