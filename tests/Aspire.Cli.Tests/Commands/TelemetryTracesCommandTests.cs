// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Tests.Commands;

public class TelemetryTracesCommandTests(ITestOutputHelper outputHelper)
{
    private static readonly DateTime s_testTime = TelemetryTestHelper.s_testTime;
    [Fact]
    public async Task TelemetryTracesCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDevLocalhostDashboardApiUrl_UsesLocalhost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requestedHosts = new List<string>();
        var resourcesJson = JsonSerializer.Serialize(
            new ResourceInfoJson[] { new() { Name = "frontend", InstanceId = null } },
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);

        var resourceSpans = new OtlpResourceSpansJson[]
        {
            new()
            {
                Resource = TelemetryTestHelper.CreateOtlpResource("frontend", null),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans =
                        [
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "span001",
                                Name = "GET /home",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(50)),
                                Status = new OtlpSpanStatusJson { Code = 1 }
                            }
                        ]
                    }
                ]
            }
        };
        var tracesResponse = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = 1,
            ReturnedCount = 1
        };
        var tracesJson = JsonSerializer.Serialize(tracesResponse, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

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
                ApiBaseUrl = "https://nextapp1.dev.localhost:64876",
                ApiToken = "test-token",
                DashboardUrls = ["https://nextapp1.dev.localhost:64876/login?t=test"],
                IsHealthy = true
            }
        };
        monitor.AddConnection("socket.hash1", connection);

        var handler = new MockHttpMessageHandler(request =>
        {
            requestedHosts.Add(request.RequestUri!.Host);

            return request.RequestUri.AbsolutePath switch
            {
                "/api/telemetry/resources" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourcesJson, System.Text.Encoding.UTF8, "application/json")
                },
                "/api/telemetry/traces" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tracesJson, System.Text.Encoding.UTF8, "application/json")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --format json -n 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.All(requestedHosts, host => Assert.Equal("localhost", host));

        var jsonLine = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('['));
        var items = JsonNode.Parse(jsonLine)!.AsArray();
        Assert.Single(items);

        var item = items[0]!;
        Assert.Equal("abc1234567890def", item["traceId"]!.GetValue<string>());

        var dashboardUrl = item["dashboardUrl"]!.GetValue<string>();
        Assert.Equal("https://nextapp1.dev.localhost:64876/traces/detail/abc1234567890def", dashboardUrl);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDevLocalhostDashboardUrlArg_PreservesDisplayUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requestedHosts = new List<string>();

        var resourceSpans = new OtlpResourceSpansJson[]
        {
            new()
            {
                Resource = TelemetryTestHelper.CreateOtlpResource("frontend", null),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans =
                        [
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "span001",
                                Name = "GET /home",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(50)),
                                Status = new OtlpSpanStatusJson { Code = 1 }
                            }
                        ]
                    }
                ]
            }
        };
        var tracesResponse = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = 1,
            ReturnedCount = 1
        };
        var tracesJson = JsonSerializer.Serialize(tracesResponse, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        var handler = new MockHttpMessageHandler(request =>
        {
            requestedHosts.Add(request.RequestUri!.Host);

            return request.RequestUri.AbsolutePath switch
            {
                "/api/telemetry/resources" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                },
                "/api/telemetry/traces" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tracesJson, System.Text.Encoding.UTF8, "application/json")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --format json -n 5 --dashboard-url http://dashboard.dev.localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // HTTP requests should be normalized to localhost
        Assert.All(requestedHosts, host => Assert.Equal("localhost", host));

        var jsonLine = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('['));
        var items = JsonNode.Parse(jsonLine)!.AsArray();
        Assert.Single(items);

        // The display URL in JSON output should preserve the original *.dev.localhost hostname
        var dashboardUrl = items[0]!["dashboardUrl"]!.GetValue<string>();
        Assert.Equal("http://dashboard.dev.localhost:18888/traces/detail/abc1234567890def", dashboardUrl);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task TelemetryTracesCommand_WithInvalidLimitValue_ReturnsInvalidCommand(int limitValue)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"telemetry traces --limit {limitValue}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public async Task TelemetryTracesCommand_TableOutput_ResolvesUniqueResourceNames()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "frontend", InstanceId = null },
                new ResourceInfoJson { Name = "backend", InstanceId = null },
            ],
            telemetryEndpoints: new Dictionary<string, string>
            {
                ["/api/telemetry/traces"] = BuildTracesJson(
                ("abc1234567890def", "frontend", null, "span001", s_testTime, s_testTime.AddMilliseconds(50), false),
                ("def9876543210abc", "backend", null, "span002", s_testTime.AddMilliseconds(10), s_testTime.AddMilliseconds(30), false))
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Parse table data rows for assertion
        var dataRows = ParseBorderlessTableDataRows(outputWriter.Logs);

        // Traces are sorted oldest first: trace1 (s_testTime) first, trace2 (s_testTime+10ms) second
        Assert.Equal(2, dataRows.Length);

        Assert.Equal(FormatHelpers.FormatConsoleTime(TimeProvider.System, s_testTime), dataRows[0][0]);
        Assert.Equal("frontend: GET /frontend abc1234", dataRows[0][1]);
        Assert.Equal("1", dataRows[0][2]);
        Assert.Equal("50ms", dataRows[0][3]);
        Assert.Equal("OK", dataRows[0][4]);

        Assert.Equal(FormatHelpers.FormatConsoleTime(TimeProvider.System, s_testTime.AddMilliseconds(10)), dataRows[1][0]);
        Assert.Equal("backend: GET /backend def9876", dataRows[1][1]);
        Assert.Equal("1", dataRows[1][2]);
        Assert.Equal("20ms", dataRows[1][3]);
        Assert.Equal("OK", dataRows[1][4]);

        // Check summary line
        var summaryLine = outputWriter.Logs.Last(l => l.StartsWith("Showing", StringComparison.Ordinal));
        Assert.Equal("Showing 2 of 2 traces", summaryLine);
    }

    [Fact]
    public async Task TelemetryTracesCommand_TableOutput_ResolvesReplicaResourceNames()
    {
        var guid1 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var guid2 = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "apiservice", InstanceId = guid1.ToString() },
                new ResourceInfoJson { Name = "apiservice", InstanceId = guid2.ToString() },
            ],
            telemetryEndpoints: new Dictionary<string, string>
            {
                ["/api/telemetry/traces"] = BuildTracesJson(
                ("abc1234567890def", "apiservice", guid1.ToString(), "span001", s_testTime, s_testTime.AddMilliseconds(75), false),
                ("def9876543210abc", "apiservice", guid2.ToString(), "span002", s_testTime.AddMilliseconds(10), s_testTime.AddMilliseconds(60), true))
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Parse table data rows for assertion
        var dataRows = ParseBorderlessTableDataRows(outputWriter.Logs);

        // Traces sorted oldest first: trace1 (s_testTime) first, trace2 (s_testTime+10ms) second
        Assert.Equal(2, dataRows.Length);

        Assert.Equal(FormatHelpers.FormatConsoleTime(TimeProvider.System, s_testTime), dataRows[0][0]);
        Assert.Equal("apiservice-55555555: GET /apiservice abc1234", dataRows[0][1]);
        Assert.Equal("1", dataRows[0][2]);
        Assert.Equal("75ms", dataRows[0][3]);
        Assert.Equal("OK", dataRows[0][4]);

        Assert.Equal(FormatHelpers.FormatConsoleTime(TimeProvider.System, s_testTime.AddMilliseconds(10)), dataRows[1][0]);
        Assert.Equal("apiservice-eeeeeeee: GET /apiservice def9876", dataRows[1][1]);
        Assert.Equal("1", dataRows[1][2]);
        Assert.Equal("50ms", dataRows[1][3]);
        Assert.Equal("ERR", dataRows[1][4]);

        // Check summary line
        var summaryLine = outputWriter.Logs.Last(l => l.StartsWith("Showing", StringComparison.Ordinal));
        Assert.Equal("Showing 2 of 2 traces", summaryLine);
    }

    [Fact]
    public async Task TelemetryTracesCommand_InteractiveOutput_RendersBordersAndDashboardLinks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "frontend", InstanceId = null },
            ],
            telemetryEndpoints: new Dictionary<string, string>
            {
                ["/api/telemetry/traces"] = BuildTracesJson(
                ("abc1234567890def", "frontend", null, "span001", s_testTime, s_testTime.AddMilliseconds(50), false))
            },
            hostEnvironment: TestHelpers.CreateInteractiveHostEnvironment());

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // The test console doesn't support hyperlinks, so the dashboard link is written as "text (url)".
        var dataRow = Assert.Single(ParseTableDataRows(outputWriter.Logs));
        Assert.Equal(
            [
                FormatHelpers.FormatConsoleTime(TimeProvider.System, s_testTime),
                "frontend: GET /frontend abc1234 (http://localhost:18888/traces/detail/abc1234567890def)",
                "1",
                "50ms",
                "OK"
            ],
            dataRow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TelemetryTracesCommand_TraceDetail_ShowsDbQueryText(bool interactiveOutput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var longStatement = "SELECT " + string.Join(", ", Enumerable.Range(1, 40).Select(i => $"c{i}")) + " FROM wide_table";
        // The '\n' escape would occupy output positions 196-197, straddling the 197-character truncation point.
        var escapeAtTruncationStatement = "SELECT " + new string('x', 189) + "\nFROM t";
        // The emoji's two UTF-16 code units would occupy output positions 196-197, straddling the 197-character truncation point.
        var surrogatePairAtTruncationStatement = "SELECT " + new string('x', 189) + "\U0001F600 FROM t";
        var resourceSpans = new OtlpResourceSpansJson[]
        {
            new()
            {
                Resource = TelemetryTestHelper.CreateOtlpResource("api", null),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans =
                        [
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "root001",
                                Name = "GET /orders",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(50)),
                                Status = new OtlpSpanStatusJson { Code = 1 }
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "db00001",
                                ParentSpanId = "root001",
                                Name = "postgres",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(10)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(30)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson
                                    {
                                        Key = "db.query.text",
                                        Value = new OtlpAnyValueJson { StringValue = "SELECT o.id, o.total\n    FROM orders AS o\n    WHERE o.customer_id = @p0" }
                                    }
                                ]
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "db00002",
                                ParentSpanId = "root001",
                                Name = "legacy",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(30)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(40)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson
                                    {
                                        Key = "db.statement",
                                        Value = new OtlpAnyValueJson { StringValue = longStatement }
                                    }
                                ]
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "db00003",
                                ParentSpanId = "root001",
                                Name = "quoted",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(40)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(45)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson
                                    {
                                        Key = "db.query.text",
                                        Value = new OtlpAnyValueJson { StringValue = "SELECT * FROM t WHERE name = 'a  b'\t" }
                                    }
                                ]
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "db00004",
                                ParentSpanId = "root001",
                                Name = "split",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(45)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(48)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson
                                    {
                                        Key = "db.query.text",
                                        Value = new OtlpAnyValueJson { StringValue = escapeAtTruncationStatement }
                                    }
                                ]
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "db00005",
                                ParentSpanId = "root001",
                                Name = "emoji",
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(48)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(49)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson
                                    {
                                        Key = "db.query.text",
                                        Value = new OtlpAnyValueJson { StringValue = surrogatePairAtTruncationStatement }
                                    }
                                ]
                            }
                        ]
                    }
                ]
            }
        };
        var traceJson = JsonSerializer.Serialize(new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = 1,
            ReturnedCount = 1
        }, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "api", InstanceId = null },
            ],
            telemetryEndpoints: new Dictionary<string, string>
            {
                ["/api/telemetry/traces"] = traceJson
            },
            hostEnvironment: interactiveOutput ? TestHelpers.CreateInteractiveHostEnvironment() : TestHelpers.CreateNonInteractiveHostEnvironment());

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --trace-id abc1234567890def");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Span rows only carry a dashboard link when stdout is an interactive terminal.
        string SpanId(string spanId) => interactiveOutput
            ? $"{spanId} (http://localhost:18888/traces/detail/abc1234567890def?spanId={spanId})"
            : spanId;

        Assert.Equal(
            [
                "Trace: abc1234 (http://localhost:18888/traces/detail/abc1234567890def)",
                "Duration: 50ms  Spans: 6",
                "",
                "api",
                $"└─ {SpanId("root001")} GET /orders OK     50ms",
                $"   ├─ {SpanId("db00001")} postgres OK     20ms SELECT o.id, o.total\\n    FROM orders AS o\\n    WHERE o.customer_id = @p0",
                $"   ├─ {SpanId("db00002")} legacy OK     10ms {longStatement[..197]}...",
                $"   ├─ {SpanId("db00003")} quoted OK      5ms SELECT * FROM t WHERE name = 'a  b'",
                $"   ├─ {SpanId("db00004")} split OK      3ms SELECT {new string('x', 189)}...",
                $"   └─ {SpanId("db00005")} emoji OK      1ms SELECT {new string('x', 189)}...",
            ],
            outputWriter.Logs.SkipWhile(l => !l.StartsWith("Trace:", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Parses table rows from Spectre Console output, splitting by │ borders.
    /// Returns cell values for each data row (excludes header and border rows).
    /// </summary>
    private static string[][] ParseTableDataRows(IReadOnlyList<string> outputLines)
    {
        // Find rows with │ separator, then skip the first one which is the header row.
        // Border rows contain ─ characters and are also filtered out.
        return outputLines
            .Where(line => line.Contains('│') && !line.Contains('─') && !line.Contains('┬') && !line.Contains('┼') && !line.Contains('┴'))
            .Skip(1) // Skip header row
            .Select(line => line.Split('│', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(cells => cells.Length >= 5)
            .ToArray();
    }

    /// <summary>
    /// Parses rows of a borderless table, as rendered when stdout is not an interactive terminal.
    /// Columns are space-aligned, so each header's offset gives the start of its column:
    /// <code>
    /// Timestamp    Name                             Spans Duration Status
    /// 00:00:00.000 frontend: GET /frontend abc1234  1     50ms     OK
    /// </code>
    /// </summary>
    private static string[][] ParseBorderlessTableDataRows(IReadOnlyList<string> outputLines)
    {
        var headerIndex = outputLines.ToList().FindIndex(line => line.StartsWith(TelemetryCommandStrings.HeaderTimestamp, StringComparison.Ordinal));
        Assert.True(headerIndex >= 0, "Table header row not found.");

        var columnStarts = Regex.Matches(outputLines[headerIndex], @"\S+").Select(m => m.Index).ToArray();

        return outputLines
            .Skip(headerIndex + 1)
            .TakeWhile(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith("Showing", StringComparison.Ordinal))
            .Select(line => columnStarts
                .Select((start, i) => i + 1 < columnStarts.Length
                    ? line[start..columnStarts[i + 1]].Trim()
                    : line[start..].Trim())
                .ToArray())
            .ToArray();
    }

    private static string BuildTracesJson(params (string traceId, string serviceName, string? instanceId, string spanId, DateTime startTime, DateTime endTime, bool hasError)[] entries)
    {
        var resourceSpans = entries
            .GroupBy(e => (e.serviceName, e.instanceId))
            .Select(g => new OtlpResourceSpansJson
            {
                Resource = TelemetryTestHelper.CreateOtlpResource(g.Key.serviceName, g.Key.instanceId),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans = g.Select(e => new OtlpSpanJson
                        {
                            TraceId = e.traceId,
                            SpanId = e.spanId,
                            Name = $"GET /{e.serviceName}",
                            StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(e.startTime),
                            EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(e.endTime),
                            Status = e.hasError ? new OtlpSpanStatusJson { Code = 2 } : new OtlpSpanStatusJson { Code = 1 }
                        }).ToArray()
                    }
                ]
            }).ToArray();

        var response = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = entries.Length,
            ReturnedCount = entries.Length
        };

        return JsonSerializer.Serialize(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
    }

    [Fact]
    public async Task TelemetryTracesCommand_TraceDetail_TruncatesLongSpanNames()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        // Span names are truncated to 47 characters before "...". The '[' and the emoji's two UTF-16
        // code units straddle that truncation point.
        var bracketName = new string('a', 46) + "[x] tail";
        var surrogatePairName = new string('b', 46) + "\U0001F600 tail";
        var resourceSpans = new OtlpResourceSpansJson[]
        {
            new()
            {
                Resource = TelemetryTestHelper.CreateOtlpResource("api", null),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans =
                        [
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "root001",
                                Name = bracketName,
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(50)),
                                Status = new OtlpSpanStatusJson { Code = 1 }
                            },
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "child01",
                                ParentSpanId = "root001",
                                Name = surrogatePairName,
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(10)),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(30)),
                                Status = new OtlpSpanStatusJson { Code = 1 }
                            }
                        ]
                    }
                ]
            }
        };
        var traceJson = JsonSerializer.Serialize(new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = 1,
            ReturnedCount = 1
        }, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "api", InstanceId = null },
            ],
            telemetryEndpoints: new Dictionary<string, string>
            {
                ["/api/telemetry/traces"] = traceJson
            },
            hostEnvironment: TestHelpers.CreateNonInteractiveHostEnvironment());

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --trace-id abc1234567890def");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            [
                "Trace: abc1234 (http://localhost:18888/traces/detail/abc1234567890def)",
                "Duration: 50ms  Spans: 2",
                "",
                "api",
                $"└─ root001 {new string('a', 46)}[... OK     50ms",
                $"   └─ child01 {new string('b', 46)}... OK     20ms",
            ],
            outputWriter.Logs.SkipWhile(l => !l.StartsWith("Trace:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDashboardUrl_FetchesTracesDirectly()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/telemetry/traces"))
            {
                var json = BuildTracesJson(("abc1234567890def", "frontend", null, "span001", s_testTime, s_testTime.AddMilliseconds(50), false));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --dashboard-url http://localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var dataRows = ParseBorderlessTableDataRows(outputWriter.Logs);
        Assert.Single(dataRows);
        Assert.Contains("frontend", dataRows[0][1]);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDashboardUrlAndAppHost_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var testInteractionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --dashboard-url http://localhost:18888 --apphost TestAppHost.csproj");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        var errorMessage = Assert.Single(testInteractionService.DisplayedErrors);
        Assert.Equal(TelemetryCommandStrings.DashboardUrlAndAppHostExclusive, errorMessage);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDashboardUrl_401_DisplaysAuthFailedMessage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var testInteractionService = new TestInteractionService();

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --dashboard-url http://localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        var errorMessage = Assert.Single(testInteractionService.DisplayedErrors);
        Assert.Equal(TelemetryCommandStrings.DashboardAuthFailed, errorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" --trace-id abc1234567890def")]
    public async Task TelemetryTracesCommand_HttpClientTimeout_ReturnsDashboardFailureWithGuidance(string traceIdArgs)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var testInteractionService = new TestInteractionService();
        var logger = new FakeLogger<AspireCliTelemetry>();
        using var telemetryFixture = new TelemetryFixture(logger: logger);

        // HttpClient reports its own timeout as a TaskCanceledException that wraps a TimeoutException.
        using var handler = new MockHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/telemetry/resources")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                });
            }
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                new TimeoutException("The operation was canceled.")));
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.TelemetryFactory = _ => telemetryFixture.Telemetry;
        });
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"otel traces --dashboard-url http://localhost:18888{traceIdArgs}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardRequestTimedOut, "http://localhost:18888")],
            testInteractionService.DisplayedErrors);
        var errorEvent = Assert.Single(logger.Collector.GetSnapshot(), log => log.Id.Name == TelemetryConstants.Events.Error);
        Assert.NotNull(errorEvent.StructuredState);
        Assert.Equal(typeof(TaskCanceledException).FullName,
            errorEvent.StructuredState.Single(t => t.Key == TelemetryConstants.Tags.ExceptionType).Value);
    }

    [Fact]
    public async Task TelemetryTracesCommand_JsonOutput_ProducesExpectedJson()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var resourceSpans = new OtlpResourceSpansJson[]
        {
            new()
            {
                Resource = TelemetryTestHelper.CreateOtlpResource("frontend", null),
                ScopeSpans =
                [
                    new OtlpScopeSpansJson
                    {
                        Spans =
                        [
                            new OtlpSpanJson
                            {
                                TraceId = "abc1234567890def",
                                SpanId = "span0017890abcde",
                                Name = "GET /home",
                                Kind = 2,
                                StartTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime),
                                EndTimeUnixNano = TelemetryTestHelper.DateTimeToUnixNanoseconds(s_testTime.AddMilliseconds(50)),
                                Status = new OtlpSpanStatusJson { Code = 1 },
                                Attributes =
                                [
                                    new OtlpKeyValueJson { Key = "http.method", Value = new OtlpAnyValueJson { StringValue = "GET" } }
                                ]
                            }
                        ]
                    }
                ]
            }
        };
        var apiResponse = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = resourceSpans },
            TotalCount = 1,
            ReturnedCount = 1
        };
        var responseJson = JsonSerializer.Serialize(apiResponse, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/telemetry/traces"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --format json --dashboard-url http://localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLine = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('['));
        var formattedJson = TelemetryTestHelper.FormatJson(jsonLine);

        var expected = """
            [
              {
                "traceId": "abc1234567890def",
                "durationMs": 50,
                "title": "GET /home",
                "spans": [
                  {
                    "traceId": "abc1234567890def",
                    "spanId": "span0017890abcde",
                    "kind": "Server",
                    "name": "GET /home",
                    "status": "Ok",
                    "source": "frontend",
                    "durationMs": 50,
                    "timestamp": "1970-01-01T00:00:00Z",
                    "attributes": {
                      "http.method": "GET"
                    }
                  }
                ],
                "hasError": false,
                "timestamp": "1970-01-01T00:00:00Z",
                "dashboardUrl": "http://localhost:18888/traces/detail/abc1234567890def"
              }
            ]
            """;

        Assert.Equal(expected, formattedJson, ignoreLineEndingDifferences: true);
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_JsonOutput_MatchesMcpListTracesSummary()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var cliOutput = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('['));

        // The CLI and the MCP tool share the summary builder, so the same trace must produce the same summary.
        var cliJson = JsonNode.Parse(cliOutput)!;
        var mcpJson = await GetMcpTraceSummariesAsync();
        Assert.True(JsonNode.DeepEquals(mcpJson, cliJson), $"CLI: {cliJson.ToJsonString()}{Environment.NewLine}MCP: {mcpJson.ToJsonString()}");

        await Verify(TelemetryTestHelper.FormatJson(cliOutput), "json");
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_WithTraceId_JsonOutput_PrintsSingleSummary()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse($"otel traces --trace-id {TelemetryTestHelper.SummaryTraceId} --view summary --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Like the full view for one trace, a single trace prints as an object rather than an array.
        var cliOutput = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('{'));
        var cliJson = JsonNode.Parse(cliOutput)!;
        var mcpJson = await GetMcpTraceSummariesAsync();
        Assert.True(JsonNode.DeepEquals(Assert.Single(mcpJson.AsArray()), cliJson), $"CLI: {cliJson.ToJsonString()}{Environment.NewLine}MCP: {mcpJson.ToJsonString()}");

        await Verify(TelemetryTestHelper.FormatJson(cliOutput), "json");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_ShowsRootSlowestAndFailedSpans(bool withTraceId, bool interactiveOutput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter, interactiveOutput ? TestHelpers.CreateInteractiveHostEnvironment() : null);

        var command = provider.GetRequiredService<RootCommand>();
        var commandLine = withTraceId
            ? $"otel traces --trace-id {TelemetryTestHelper.SummaryTraceId} --view summary"
            : "otel traces --view summary";
        var exitCode = await command.Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Interactive output links IDs to the dashboard; the test console writes a link as "text (url)".
        await Verify(string.Join('\n', GetSummaryLines(outputWriter)), "txt")
            .UseParameters(withTraceId, interactiveOutput);
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_NarrowConsole_IndentsWrappedLines()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter);
        provider.GetRequiredService<ConsoleEnvironment>().Out.Profile.Width = 50;

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join('\n', GetSummaryLines(outputWriter)), "txt");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("Full,Summary")]
    [InlineData("bogus")]
    public async Task TelemetryTracesCommand_ViewOption_RejectsUnsupportedValues(string view)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter);

        var parseResult = provider.GetRequiredService<RootCommand>().Parse($"otel traces --view {view} --format json");
        var exitCode = await parseResult.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Single(parseResult.Errors);
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_KeepsSpanNamesOnOneLine()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var response = CreateSummaryTraceResponse();
        var spans = response.Data!.ResourceSpans!
            .SelectMany(resource => resource.ScopeSpans!)
            .SelectMany(scope => scope.Spans!)
            .ToDictionary(span => span.SpanId!);
        var longNamePrefix = new string('x', 46);
        spans["1000000000000001"].Name = "GET\n/orders\u001B";
        spans["2000000000000001"].Name = "SELECT\r\nFROM [orders]";
        spans["2000000000000002"].Name = longNamePrefix + "\nUPDATE";
        var tracesJson = JsonSerializer.Serialize(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter, tracesJson: tracesJson);

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            [
                @"15:00:00.000 frontend: GET\n/orders\u001B 0af7651 1.2s 4 spans ERR",
                "  Resources: frontend, api",
                @"  Root:      1000000 frontend: GET\n/orders\u001B ERR 1.2s 500 Internal Server Error",
                @"  Slowest:   2000000 api: SELECT\r\nFROM [orders] OK 0.9s",
                "               SELECT * FROM orders WHERE customer_id = $1",
                $"  Failed:    2000000 api: {longNamePrefix}... ERR 70ms permission denied",
                "               UPDATE orders SET status = 'seen'",
                "               Npgsql.PostgresException: 25006: cannot execute UPDATE in a read-only transaction",
                "Showing 1 of 1 traces"
            ],
            GetSummaryLines(outputWriter));
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_KeepsResourceNamesOnOneLine()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var response = CreateSummaryTraceResponse();
        var frontend = response.Data!.ResourceSpans![0];
        frontend.Resource = TelemetryTestHelper.CreateOtlpResource("front\nend\u001B", instanceId: null);
        var rootSpan = frontend.ScopeSpans!.SelectMany(scope => scope.Spans!).Single(span => span.SpanId == "1000000000000001");
        rootSpan.Attributes = [new OtlpKeyValueJson { Key = "aspire.destination", Value = new OtlpAnyValueJson { StringValue = "[peer]\r\n:80" } }];
        var tracesJson = JsonSerializer.Serialize(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter, tracesJson: tracesJson);

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            [
                @"15:00:00.000 front\nend\u001B: GET /orders 0af7651 1.2s 4 spans ERR",
                @"  Resources: front\nend\u001B, api",
                @"  Root:      1000000 front\nend\u001B → [peer]\r\n:80: GET /orders ERR 1.2s"
            ],
            GetSummaryLines(outputWriter).Take(3));
    }

    [Fact]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_EscapesControlCharacters()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var response = CreateSummaryTraceResponse();
        var failedSpan = response.Data!.ResourceSpans!
            .SelectMany(resource => resource.ScopeSpans!)
            .SelectMany(scope => scope.Spans!)
            .Single(span => span.Events is { Length: > 0 });
        Assert.Single(failedSpan.Attributes!).Value!.StringValue = "read [orders]\tfrom\r\n db\u001B";
        var exception = Assert.Single(failedSpan.Events!);
        exception.Attributes!.Single(attribute => attribute.Key == "exception.message").Value!.StringValue = "invalid\u0001 input\u007F here\u0080";
        var tracesJson = JsonSerializer.Serialize(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        using var provider = CreateSummaryTraceServices(workspace, outputWriter, tracesJson: tracesJson);

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var details = GetSummaryLines(outputWriter)
            .Select(line => line.TrimStart())
            .SkipWhile(line => !line.StartsWith("read ", StringComparison.Ordinal))
            .Take(2);
        Assert.Equal(
            [
                @"read [orders]\tfrom\r\n db\u001B",
                @"Npgsql.PostgresException: invalid\u0001 input\u007F here\u0080"
            ],
            details);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, 1)]
    [InlineData(3, 3)]
    public async Task TelemetryTracesCommand_SummaryView_TextOutput_TotalCountAtLeastRenderedCount(int? totalCount, int expectedTotalCount)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var response = JsonSerializer.SerializeToNode(CreateSummaryTraceResponse(), OtlpJsonSerializerContext.Default.TelemetryApiResponse)!.AsObject();
        if (totalCount is { } count)
        {
            response["totalCount"] = count;
        }
        else
        {
            response.Remove("totalCount");
        }

        using var provider = CreateSummaryTraceServices(workspace, outputWriter, tracesJson: response.ToJsonString());

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse("otel traces --view summary").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal($"Showing 1 of {expectedTotalCount} traces", outputWriter.Logs.Last());
    }

    [Theory]
    [InlineData("otel traces --view summary", "No traces found")]
    [InlineData("otel traces --view summary --format json", "[]")]
    public async Task TelemetryTracesCommand_SummaryView_WithNoTraces_ReportsNoData(string commandLine, string expectedOutput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var emptyResponse = JsonSerializer.Serialize(
            new TelemetryApiResponse { Data = new OtlpTelemetryDataJson { ResourceSpans = [] }, TotalCount = 0, ReturnedCount = 0 },
            OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        using var provider = TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources: [new ResourceInfoJson { Name = "frontend", InstanceId = null }],
            telemetryEndpoints: new Dictionary<string, string> { ["/api/telemetry/traces"] = emptyResponse });

        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(expectedOutput, outputWriter.Logs);
    }

    /// <summary>
    /// Gets the summary output from its first trace header on; earlier lines are AppHost discovery output. The fixed
    /// UTC time zone makes the timestamp stable. Trailing spaces are removed because the span grid pads every line
    /// to its column width.
    /// </summary>
    private static string[] GetSummaryLines(TestOutputTextWriter outputWriter)
    {
        var lines = outputWriter.Logs
            .SkipWhile(line => !line.StartsWith("15:00:00.000 ", StringComparison.Ordinal))
            .Select(line => line.TrimEnd())
            .ToArray();
        Assert.NotEmpty(lines);

        return lines;
    }

    private ServiceProvider CreateSummaryTraceServices(TemporaryWorkspace workspace, TestOutputTextWriter outputWriter, ICliHostEnvironment? hostEnvironment = null, string? tracesJson = null)
    {
        tracesJson ??= JsonSerializer.Serialize(CreateSummaryTraceResponse(), OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        // The "/api/telemetry/traces" pattern also matches the single trace endpoint, "/api/telemetry/traces/{traceId}".
        return TelemetryTestHelper.CreateTelemetryTestServices(workspace, outputHelper, outputWriter,
            resources:
            [
                new ResourceInfoJson { Name = "frontend", InstanceId = null },
                new ResourceInfoJson { Name = "api", InstanceId = null },
            ],
            telemetryEndpoints: new Dictionary<string, string> { ["/api/telemetry/traces"] = tracesJson },
            hostEnvironment,
            timeProvider: CreateUtcTimeProvider());
    }

    private static TelemetryApiResponse CreateSummaryTraceResponse() => new()
    {
        Data = new OtlpTelemetryDataJson { ResourceSpans = TelemetryTestHelper.CreateSummaryTraceResourceSpans() },
        TotalCount = 1,
        ReturnedCount = 1
    };

    private static FakeTimeProvider CreateUtcTimeProvider()
    {
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetLocalTimeZone(TimeZoneInfo.Utc);
        return timeProvider;
    }

    /// <summary>
    /// Calls the MCP list_traces tool on the trace from <see cref="TelemetryTestHelper.CreateSummaryTraceResourceSpans"/>
    /// and returns the JSON array of trace summaries from its response.
    /// </summary>
    private static async Task<JsonNode> GetMcpTraceSummariesAsync()
    {
        var tracesJson = JsonSerializer.Serialize(
            new TelemetryApiResponse { Data = new OtlpTelemetryDataJson { ResourceSpans = TelemetryTestHelper.CreateSummaryTraceResourceSpans() } },
            OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourcesJson = JsonSerializer.Serialize(
            new ResourceInfoJson[] { new() { Name = "frontend" }, new() { Name = "api" } },
            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        using var handler = new MockHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal) ? resourcesJson : tracesJson,
                System.Text.Encoding.UTF8,
                "application/json")
        });

        // Use the same dashboard URL as TelemetryTestHelper.CreateTelemetryTestServices so the dashboard links match.
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            DashboardInfoResponse = new GetDashboardInfoResponse
            {
                ApiBaseUrl = "http://localhost:18888",
                ApiToken = "test-token",
                DashboardUrls = ["http://localhost:18888/login?t=test"]
            }
        });
        var tool = new ListTracesTool(
            new BackchannelDashboardInfoProvider(monitor, NullLogger<BackchannelDashboardInfoProvider>.Instance),
            monitor,
            new MockHttpClientFactory(handler),
            NullLogger<ListTracesTool>.Instance);

        var result = await tool.CallToolAsync(CallToolContextTestHelper.Create(), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!)).Text;
        return JsonNode.Parse(text[text.IndexOf('[')..(text.LastIndexOf(']') + 1)])!;
    }

    [Fact]
    public async Task TelemetryTracesCommand_JsonOutput_WithTraceIdAndNoTrace_ReturnsEmptyArray()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var apiResponse = new TelemetryApiResponse
        {
            Data = new OtlpTelemetryDataJson { ResourceSpans = [] },
            TotalCount = 0,
            ReturnedCount = 0
        };
        var responseJson = JsonSerializer.Serialize(apiResponse, OtlpJsonSerializerContext.Default.TelemetryApiResponse);

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/telemetry/traces/abc1234567890def"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --trace-id abc1234567890def --format json --dashboard-url http://localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLine = outputWriter.Logs.Single(l => l.TrimStart().StartsWith('['));
        Assert.Equal("[]", jsonLine);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithSearchOption_PassesSearchToUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        string? capturedUrl = null;

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/telemetry/traces"))
            {
                capturedUrl = url;
                var json = BuildTracesJson(("abc1234567890def", "frontend", null, "span001", s_testTime, s_testTime.AddMilliseconds(50), false));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --dashboard-url http://localhost:18888 --search frontend");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("http://localhost:18888/api/telemetry/traces?search=frontend", capturedUrl);
    }

    [Fact]
    public async Task TelemetryTracesCommand_WithDurationSearchFilter_PassesDurationFilterInSearchUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        string? capturedUrl = null;

        var handler = new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/telemetry/traces"))
            {
                capturedUrl = url;
                var json = BuildTracesJson(("abc1234567890def", "frontend", null, "span001", s_testTime, s_testTime.AddMilliseconds(50), false));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel traces --dashboard-url http://localhost:18888 --search \"duration:>=50.5\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("http://localhost:18888/api/telemetry/traces?search=duration%3A>%3D50.5", capturedUrl);
    }
}
