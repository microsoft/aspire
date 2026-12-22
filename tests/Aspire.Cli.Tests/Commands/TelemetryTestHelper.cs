// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Cli.Tests.Commands;

internal static class TelemetryTestHelper
{
    /// <summary>
    /// A fixed base time used by telemetry tests. All test timestamps should be expressed
    /// as offsets from this value (e.g. <c>s_testTime.AddMilliseconds(50)</c>).
    /// </summary>
    internal static readonly DateTime s_testTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Converts a <see cref="DateTime"/> to Unix nanoseconds (nanoseconds since the Unix epoch).
    /// </summary>
    internal static ulong DateTimeToUnixNanoseconds(DateTime dateTime)
    {
        var unixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var timeSinceEpoch = dateTime.ToUniversalTime() - unixEpoch;

        return (ulong)timeSinceEpoch.Ticks * 100;
    }

    /// <summary>
    /// Creates an <see cref="OtlpResourceJson"/> with the specified service name and optional instance ID.
    /// </summary>
    internal static OtlpResourceJson CreateOtlpResource(string serviceName, string? instanceId)
    {
        var attrs = new List<OtlpKeyValueJson>
        {
            new() { Key = "service.name", Value = new OtlpAnyValueJson { StringValue = serviceName } },
        };
        if (instanceId is not null)
        {
            attrs.Add(new() { Key = "service.instance.id", Value = new OtlpAnyValueJson { StringValue = instanceId } });
        }
        return new OtlpResourceJson { Attributes = [.. attrs] };
    }

    /// <summary>
    /// Creates a fully configured <see cref="ServiceProvider"/> for telemetry command tests,
    /// with a mock backchannel and HTTP handler that serves resource and telemetry data.
    /// </summary>
    /// <param name="workspace">The temporary workspace for the test.</param>
    /// <param name="outputHelper">The xUnit test output helper.</param>
    /// <param name="outputWriter">The test output writer to capture console output.</param>
    /// <param name="resources">The resource list returned by the /api/telemetry/resources endpoint.</param>
    /// <param name="telemetryEndpoints">
    /// A dictionary mapping URL substrings (e.g. "/api/telemetry/logs") to their JSON response content.
    /// </param>
    /// <param name="hostEnvironment">
    /// The host environment to use. Defaults to the test default, where stdout is not an interactive terminal.
    /// </param>
    /// <param name="timeProvider">
    /// The time provider to use. Defaults to the system clock and local time zone; pass one with a fixed time zone
    /// when the output includes formatted timestamps that are compared with a snapshot.
    /// </param>
    internal static ServiceProvider CreateTelemetryTestServices(
        TemporaryWorkspace workspace,
        ITestOutputHelper outputHelper,
        TestOutputTextWriter outputWriter,
        ResourceInfoJson[] resources,
        Dictionary<string, string> telemetryEndpoints,
        ICliHostEnvironment? hostEnvironment = null,
        TimeProvider? timeProvider = null)
    {
        var resourcesJson = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
                ProcessId = 1234
            },
            DashboardInfoResponse = new GetDashboardInfoResponse
            {
                ApiBaseUrl = "http://localhost:18888",
                ApiToken = "test-token",
                DashboardUrls = ["http://localhost:18888/login?t=test"],
                IsHealthy = true
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesJson, System.Text.Encoding.UTF8, "application/json")
                };
            }

            foreach (var (urlPattern, json) in telemetryEndpoints)
            {
                if (url.Contains(urlPattern))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
            if (hostEnvironment is not null)
            {
                options.CliHostEnvironmentFactory = _ => hostEnvironment;
            }
            if (timeProvider is not null)
            {
                options.TimeProvider = timeProvider;
            }
        });

        // Register the handler as a singleton so it is disposed with the ServiceProvider,
        // rather than at the end of this method (which would cause ObjectDisposedException).
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// The trace ID of the trace returned by <see cref="CreateSummaryTraceResourceSpans"/>.
    /// </summary>
    internal const string SummaryTraceId = "0af7651916cd43dd8448eb211c80319c";

    /// <summary>
    /// Creates one failed trace across the "frontend" and "api" resources that exercises every part of a trace
    /// summary. It is shared by the MCP list_traces tests and the <c>aspire otel traces --view summary</c> tests,
    /// which must summarize it the same way:
    /// <code>
    /// frontend GET /orders (Server, 500)          1.2s  Error
    /// └─ frontend GET -> api (Client)             1.14s Error
    ///    ├─ api postgres SELECT (Client)          900ms Ok     slowest: most self time
    ///    └─ api postgres UPDATE (Client)          70ms  Error  first failed: ends first, has an exception
    /// </code>
    /// </summary>
    internal static OtlpResourceSpansJson[] CreateSummaryTraceResourceSpans()
    {
        return
        [
            CreateResourceSpans("frontend",
                new OtlpSpanJson
                {
                    TraceId = SummaryTraceId,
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
                    TraceId = SummaryTraceId,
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
                    TraceId = SummaryTraceId,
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
                    TraceId = SummaryTraceId,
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
                })
        ];

        static OtlpResourceSpansJson CreateResourceSpans(string serviceName, params OtlpSpanJson[] spans) => new()
        {
            Resource = CreateOtlpResource(serviceName, instanceId: null),
            ScopeSpans = [new OtlpScopeSpansJson { Scope = new OtlpInstrumentationScopeJson { Name = "OpenTelemetry" }, Spans = spans }]
        };
    }

    /// <summary>
    /// Creates a response like the dashboard's for a rejected request: RFC 9457 problem details, for example
    /// <c>{ "title": "Invalid search", "status": 400, "detail": "The search filter ..." }</c>.
    /// </summary>
    internal static HttpResponseMessage CreateProblemDetailsResponse(HttpStatusCode statusCode, string title, string? detail)
    {
        var problem = new JsonObject
        {
            ["type"] = "https://tools.ietf.org/html/rfc9110#section-15.5.1",
            ["title"] = title,
            ["status"] = (int)statusCode
        };
        if (detail is not null)
        {
            problem["detail"] = detail;
        }

        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(problem.ToJsonString(), System.Text.Encoding.UTF8, "application/problem+json")
        };
    }

    internal static string FormatJson(string compactJson)
    {
        var node = JsonNode.Parse(compactJson);
        return node!.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}
