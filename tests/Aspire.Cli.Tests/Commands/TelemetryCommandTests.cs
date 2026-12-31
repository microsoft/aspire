// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Cli.Tests.Commands;

public class TelemetryCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task TelemetryCommand_WithoutSubcommand_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("otel");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public void TelemetryDiagnosticDisplayValues_AreAvailableFromResources()
    {
        Assert.Equal("not an absolute HTTP(S) URL", TelemetryCommandStrings.InvalidDashboardUrlDisplayValue);
        Assert.Equal("the configured dashboard", TelemetryCommandStrings.ConfiguredDashboardDisplayValue);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithNoParams_ReturnsBaseUrl()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000");
        Assert.Equal("https://localhost:5000/api/telemetry/logs", result);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithSingleResource_ReturnsCorrectUrl()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000", ["frontend"]);
        Assert.Equal("https://localhost:5000/api/telemetry/logs?resource=frontend", result);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithMultipleResources_ReturnsAllResourceParams()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000", ["frontend-abc123", "frontend-xyz789"]);
        Assert.Equal("https://localhost:5000/api/telemetry/logs?resource=frontend-abc123&resource=frontend-xyz789", result);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithAllParams_CombinesCorrectly()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000", ["frontend"], traceId: "abc123", severity: "Error", limit: 10, follow: true);
        Assert.Equal("https://localhost:5000/api/telemetry/logs?resource=frontend&traceId=abc123&severity=Error&limit=10&follow=true", result);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithNullParams_SkipsNullValues()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000", ["frontend"], traceId: null, limit: 10);
        Assert.Equal("https://localhost:5000/api/telemetry/logs?resource=frontend&limit=10", result);
    }

    [Fact]
    public void TelemetryLogsApiUrl_WithSpecialCharacters_EncodesCorrectly()
    {
        var result = DashboardUrls.TelemetryLogsApiUrl("https://localhost:5000", ["service with spaces"]);
        Assert.Equal("https://localhost:5000/api/telemetry/logs?resource=service%20with%20spaces", result);
    }

    [Fact]
    public void ToShortenedId_WithLongId_ReturnsShortenedVersion()
    {
        var result = OtlpHelpers.ToShortenedId("abc1234567890");
        Assert.Equal("abc1234", result);
        Assert.Equal(7, result.Length);
    }

    [Fact]
    public void ToShortenedId_WithShortId_ReturnsOriginal()
    {
        var result = OtlpHelpers.ToShortenedId("abc");
        Assert.Equal("abc", result);
    }

    [Fact]
    public void FormatConsoleTime_WithValidTimestamp_ReturnsFormattedTime()
    {
        // 2026-01-31 12:00:00.123 UTC
        var dateTime = OtlpHelpers.UnixNanoSecondsToDateTime(1769860800123000000UL);
        var result = FormatHelpers.FormatConsoleTime(TimeProvider.System, dateTime);

        // Result should contain time component (HH:mm:ss.fff)
        Assert.Matches(@"\d{2}:\d{2}:\d{2}\.\d{3}", result);
    }

    [Fact]
    public void GetSeverityColor_ReturnsCorrectColors()
    {
        Assert.Equal(Spectre.Console.Color.Grey, TelemetryCommandHelpers.GetSeverityColor(1)); // Trace
        Assert.Equal(Spectre.Console.Color.Grey, TelemetryCommandHelpers.GetSeverityColor(5)); // Debug
        Assert.Equal(Spectre.Console.Color.Blue, TelemetryCommandHelpers.GetSeverityColor(9)); // Information
        Assert.Equal(Spectre.Console.Color.Yellow, TelemetryCommandHelpers.GetSeverityColor(13)); // Warning
        Assert.Equal(Spectre.Console.Color.Red, TelemetryCommandHelpers.GetSeverityColor(17)); // Error
        Assert.Equal(Spectre.Console.Color.Red, TelemetryCommandHelpers.GetSeverityColor(21)); // Critical/Fatal
    }

    [Fact]
    public void CalculateDuration_WithValidTimestamps_ReturnsCorrectDuration()
    {
        ulong start = 1000000000UL; // 1 second in nanos
        ulong end = 2500000000UL;   // 2.5 seconds in nanos

        var result = OtlpHelpers.CalculateDuration(start, end);

        Assert.Equal(TimeSpan.FromMilliseconds(1500), result);
    }

    [Fact]
    public void FormatTraceLink_WithDashboardUrl_ReturnsHyperlink()
    {
        var interactionService = new TestInteractionService { SupportsLinks = true };
        var result = TelemetryCommandHelpers.FormatTraceLink(interactionService, "http://localhost:18888", "abc123456789");

        Assert.Equal("[link=http://localhost:18888/traces/detail/abc123456789]abc1234[/]", result);
    }

    [Fact]
    public void FormatTraceLink_WithNullDashboardUrl_ReturnsPlainText()
    {
        var interactionService = new TestInteractionService();
        var result = TelemetryCommandHelpers.FormatTraceLink(interactionService, null, "abc123456789");

        Assert.Equal("abc1234", result); // Just the shortened ID
    }

    [Fact]
    public void FormatTraceLink_WithDashboardUrlAndNoLinkSupport_ReturnsFallbackWithUrl()
    {
        var interactionService = new TestInteractionService { SupportsLinks = false };
        var result = TelemetryCommandHelpers.FormatTraceLink(interactionService, "http://localhost:18888", "abc123456789");

        Assert.Equal("abc1234 (http://localhost:18888/traces/detail/abc123456789)", result);
    }

    [Fact]
    public void ToOtlpResources_ConvertsResourceInfoToOtlpResources()
    {
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "frontend", InstanceId = "abc123" },
            new() { Name = "backend", InstanceId = null },
            new() { Name = "frontend", InstanceId = "xyz789" },
        };

        var result = TelemetryCommandHelpers.ToOtlpResources(resources);

        Assert.Equal(3, result.Count);
        Assert.Equal("frontend", result[0].ResourceName);
        Assert.Equal("abc123", result[0].InstanceId);
        Assert.Equal("backend", result[1].ResourceName);
        Assert.Null(result[1].InstanceId);
        Assert.Equal("frontend", result[2].ResourceName);
        Assert.Equal("xyz789", result[2].InstanceId);

        // Empty input yields empty output
        Assert.Empty(TelemetryCommandHelpers.ToOtlpResources([]));
    }

    [Fact]
    public void ResolveResourceNameMatches_WithResourceNameMatchingCompositeResourceName_ReturnsNoMatches()
    {
        var resources = new SimpleOtlpResource[]
        {
            new("api-1", "standalone"),
            new("api", "1"),
        };

        var matches = OtlpHelpers.ResolveResourceNameMatches("API-1", resources);

        Assert.Empty(matches);
    }

    [Fact]
    public void TryResolveResourceNames_WithAmbiguousCompositeResourceName_ReturnsFalse()
    {
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api-a", InstanceId = "1" },
            new() { Name = "api", InstanceId = "a-1" },
        };

        var result = TelemetryCommandHelpers.TryResolveResourceNames("api-a-1", resources, out var resolvedResources);

        Assert.False(result);
        Assert.Null(resolvedResources);
    }

    [Fact]
    public void TryResolveResourceNames_WithBaseResourceName_ResolvesAllReplicas()
    {
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api", InstanceId = "1" },
            new() { Name = "api", InstanceId = "2" },
        };

        var result = TelemetryCommandHelpers.TryResolveResourceNames("API", resources, out var resolvedResources);

        Assert.True(result);
        Assert.Equal(["api-1", "api-2"], resolvedResources);
    }

    [Fact]
    public void TryResolveResourceNames_WithBaseResourceNameAndMixedInstanceIds_ResolvesAllResources()
    {
        var resources = new ResourceInfoJson[]
        {
            new() { Name = "api", InstanceId = null },
            new() { Name = "api", InstanceId = "1" },
        };

        var result = TelemetryCommandHelpers.TryResolveResourceNames("api", resources, out var resolvedResources);

        Assert.True(result);
        Assert.Equal(["api", "api-1"], resolvedResources);
    }

    [Theory]
    [MemberData(nameof(ResolveResourceNameTestData))]
    internal void ResolveResourceName_ResolvesExpectedName(
        OtlpResourceJson? resource,
        IOtlpResource[] allResources,
        string expectedName)
    {
        var result = TelemetryCommandHelpers.ResolveResourceName(resource, allResources);

        Assert.Equal(expectedName, result);
    }

    public static IEnumerable<object?[]> ResolveResourceNameTestData()
    {
        var guid = Guid.Parse("aabbccdd-1122-3344-5566-778899001122");
        var guidStr = guid.ToString();

        // null resource → "unknown"
        yield return [null, Array.Empty<IOtlpResource>(), "unknown"];
        // no attributes → "unknown"
        yield return [new OtlpResourceJson { Attributes = null }, new IOtlpResource[] { new SimpleOtlpResource("unknown", null) }, "unknown"];
        // unique service name → bare name
        yield return [MakeResource("frontend", "abc123"), new IOtlpResource[] { new SimpleOtlpResource("frontend", "abc123") }, "frontend"];
        // missing instance id, single resource → bare name
        yield return [MakeResource("apiservice", null), new IOtlpResource[] { new SimpleOtlpResource("apiservice", null) }, "apiservice"];
        // replicas with non-GUID instance id → name-instanceId
        yield return [MakeResource("frontend", "abc123"), new IOtlpResource[] { new SimpleOtlpResource("frontend", "abc123"), new SimpleOtlpResource("frontend", "xyz789") }, "frontend-abc123"];
        // replicas with GUID instance id → name-last8chars
        yield return [MakeResource("worker", guidStr), new IOtlpResource[] { new SimpleOtlpResource("worker", guidStr), new SimpleOtlpResource("worker", Guid.NewGuid().ToString()) }, $"worker-{guid.ToString("N")[^8..]}"];
    }

    [Theory]
    [MemberData(nameof(InvalidTelemetryApiResponseTestData))]
    public async Task TelemetryCommand_WithDashboardUrl_InvalidTelemetryApiResponse_DisplaysErrorMessage(
        string otelCommand, HttpStatusCode? statusCode, string? contentType, string? body, HttpStatusCode? baseProbeStatusCode, string expectedMessageKey)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var testInteractionService = new TestInteractionService();

        var handler = CreateInvalidResponseHandler(statusCode, contentType, body, baseProbeStatusCode);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"otel {otelCommand} --dashboard-url http://localhost:18888");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        var errorMessage = Assert.Single(testInteractionService.DisplayedErrors);
        var expectedMessage = GetExpectedErrorMessage(expectedMessageKey);
        Assert.Equal(expectedMessage, errorMessage);
    }

    public static IEnumerable<object?[]> InvalidTelemetryApiResponseTestData()
    {
        string[] commands = ["logs", "spans", "traces"];

        (HttpStatusCode? statusCode, string? contentType, string? body, HttpStatusCode? baseProbeStatusCode, string expectedMessageKey)[] cases =
        [
            (null, null, null, null, nameof(TelemetryCommandStrings.DashboardConnectionFailed)),
            (HttpStatusCode.NotFound, "text/plain", "Not Found", HttpStatusCode.OK, nameof(TelemetryCommandStrings.DashboardApiNotEnabled)),
            (HttpStatusCode.NotFound, "text/plain", "Not Found", HttpStatusCode.NotFound, nameof(TelemetryCommandStrings.DashboardUrlNotReachable)),
            (HttpStatusCode.OK, "text/html", "<html></html>", HttpStatusCode.OK, nameof(TelemetryCommandStrings.DashboardApiNotEnabled)),
            (HttpStatusCode.OK, "text/html", "<html></html>", HttpStatusCode.NotFound, nameof(TelemetryCommandStrings.DashboardUrlNotReachable)),
            (HttpStatusCode.OK, "text/plain", "not json", HttpStatusCode.OK, nameof(TelemetryCommandStrings.FailedToFetchTelemetry)),
            (HttpStatusCode.OK, "text/plain", "not json", HttpStatusCode.NotFound, nameof(TelemetryCommandStrings.FailedToFetchTelemetry)),
        ];

        foreach (var cmd in commands)
        {
            foreach (var (statusCode, contentType, body, baseProbeStatusCode, expectedMessageKey) in cases)
            {
                yield return [cmd, statusCode, contentType, body, baseProbeStatusCode, expectedMessageKey];
            }
        }
    }

    [Theory]
    [InlineData("logs")]
    [InlineData("spans")]
    [InlineData("traces")]
    public async Task TelemetryCommand_WithAuthenticatedDashboardUrl_DoesNotLeakRequestUrlInErrorsOrLogs(string otelCommand)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        Uri? telemetryRequestUri = null;
        using var handler = new MockHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/resources", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }

            telemetryRequestUri = request.RequestUri;
            throw new HttpRequestException(
                "Request failed at https://" + "exception-user" + ":" + "exception-password" +
                "@exception.example?token=exception-secret#exception-fragment");
        });
        var sink = new TestSink();
        var loggerFactory = new TestLoggerFactory(sink, enabled: true);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
        });
        services.AddSingleton(handler);
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new MockHttpClientFactory(handler)));
        switch (otelCommand)
        {
            case "logs":
                services.Replace(ServiceDescriptor.Singleton<ILogger<TelemetryLogsCommand>>(
                    new TestLogger<TelemetryLogsCommand>(loggerFactory)));
                break;
            case "spans":
                services.Replace(ServiceDescriptor.Singleton<ILogger<TelemetrySpansCommand>>(
                    new TestLogger<TelemetrySpansCommand>(loggerFactory)));
                break;
            case "traces":
                services.Replace(ServiceDescriptor.Singleton<ILogger<TelemetryTracesCommand>>(
                    new TestLogger<TelemetryTracesCommand>(loggerFactory)));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(otelCommand));
        }

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(
            $"otel {otelCommand} --dashboard-url " +
            "https://localhost:18888?accessKey=request-secret&view=resources#request-fragment");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.DashboardFailure, exitCode);
        Assert.NotNull(telemetryRequestUri);
        Assert.Contains("accessKey=request-secret", telemetryRequestUri.Query, StringComparison.Ordinal);
        AssertDiagnosticsAreSanitized(interactionService.DisplayedErrors, sink.Writes);
    }

    [Fact]
    public async Task GetDashboardApiErrorAsync_UsesAuthenticatedProbeAndSanitizedDiagnostics()
    {
        using var handler = new MockHttpMessageHandler(new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Probe failed at https://" + "exception-user" + ":" + "exception-password" +
            "@exception.example?token=exception-secret#exception-fragment",
            inner: null,
            HttpStatusCode.ServiceUnavailable));
        var sink = new TestSink();
        var logger = new TestLogger<TelemetryCommandTests>(
            new TestLoggerFactory(sink, enabled: true));
        var requestUrl =
            "https://" + "request-user" + ":" + "request-password" + "@localhost:18888/base" +
            "?access_token=request-secret&view=resources#request-fragment";

        var error = await TelemetryCommandHelpers.GetDashboardApiErrorAsync(
            new HttpRequestException(
                HttpRequestError.Unknown,
                "Not found",
                inner: null,
                HttpStatusCode.NotFound),
            requestUrl,
            new MockHttpClientFactory(handler),
            logger,
            CancellationToken.None);

        Assert.Contains("https://localhost:18888/base?view=resources", error.Error, StringComparison.Ordinal);
        Assert.Collection(
            sink.Writes,
            write =>
            {
                Assert.Equal(
                    "Dashboard probe failed for https://localhost:18888/base?view=resources: " +
                    "HttpRequestException; HTTP 503 (ServiceUnavailable)",
                    write.Message);
                Assert.Null(write.Exception);
            });
        AssertDiagnosticsAreSanitized([error.Error, .. error.Hints], sink.Writes);
    }

    [Fact]
    public async Task GetDashboardApiErrorAsync_RethrowsRequestedCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        var expectedException = new OperationCanceledException(
            "Probe canceled with request-secret",
            cancellationSource.Token);
        using var handler = new MockHttpMessageHandler(expectedException);

        var actualException = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            TelemetryCommandHelpers.GetDashboardApiErrorAsync(
                new HttpRequestException(
                    HttpRequestError.Unknown,
                    "Not found",
                    inner: null,
                    HttpStatusCode.NotFound),
                "https://localhost:18888",
                new MockHttpClientFactory(handler),
                NullLogger.Instance,
                cancellationSource.Token));

        Assert.Same(expectedException, actualException);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_UsesAuthenticatedRequestAndLogsSanitizedUrl()
    {
        using var handler = new MockHttpMessageHandler(new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Exchange failed at https://" + "exception-user" + ":" + "exception-password" +
            "@exception.example?token=exception-secret#exception-fragment",
            inner: null,
            HttpStatusCode.BadGateway));
        var sink = new TestSink();
        var logger = new TestLogger<TelemetryCommandTests>(
            new TestLoggerFactory(sink, enabled: true));
        var requestUrl =
            "https://" + "request-user" + ":" + "request-password" + "@localhost:18888/base" +
            "?access_token=request-secret&view=resources#request-fragment";

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            new MockHttpClientFactory(handler),
            requestUrl,
            "login-token",
            logger,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(TokenExchangeFailureKind.ConnectionError, result.FailureKind);
        Assert.Collection(
            sink.Writes,
            write =>
            {
                Assert.Equal(
                    "Failed to exchange login token for API key at https://localhost:18888/base?view=resources: " +
                    "HttpRequestException; HTTP 502 (BadGateway)",
                    write.Message);
                Assert.Null(write.Exception);
            });
        AssertDiagnosticsAreSanitized([], sink.Writes);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_RethrowsRequestedCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        var expectedException = new OperationCanceledException(
            "Token exchange canceled with request-secret",
            cancellationSource.Token);
        using var handler = new MockHttpMessageHandler(expectedException);

        var actualException = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
                new MockHttpClientFactory(handler),
                "https://localhost:18888",
                "login-token",
                NullLogger.Instance,
                cancellationSource.Token));

        Assert.Same(expectedException, actualException);
    }

    private static MockHttpMessageHandler CreateInvalidResponseHandler(
        HttpStatusCode? statusCode, string? contentType, string? body, HttpStatusCode? baseProbeStatusCode)
    {
        return new MockHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/api/telemetry/resources"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                };
            }
            // The validateToken probe (POST) is used to distinguish "API not enabled" from "auth required".
            // Return 404 to indicate the API is not enabled.
            if (url.Contains("/api/telemetry/validateToken"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (url.Contains("/api/telemetry/"))
            {
                if (statusCode is null)
                {
                    throw new HttpRequestException("Connection refused");
                }
                return new HttpResponseMessage(statusCode.Value)
                {
                    Content = new StringContent(body!, System.Text.Encoding.UTF8, contentType!)
                };
            }
            // Base URL probe
            if (baseProbeStatusCode is null)
            {
                throw new HttpRequestException("Connection refused");
            }
            return new HttpResponseMessage(baseProbeStatusCode.Value);
        });
    }

    private static string GetExpectedErrorMessage(string key) => key switch
    {
        nameof(TelemetryCommandStrings.DashboardApiNotEnabled) => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardApiNotEnabled, "http://localhost:18888"),
        nameof(TelemetryCommandStrings.DashboardUrlNotReachable) => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardUrlNotReachable, "http://localhost:18888"),
        nameof(TelemetryCommandStrings.DashboardConnectionFailed) => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardConnectionFailed, "http://localhost:18888"),
        nameof(TelemetryCommandStrings.FailedToFetchTelemetry) => string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.FailedToFetchTelemetry,
            string.Format(CultureInfo.InvariantCulture, TelemetryCommandStrings.UnexpectedContentType, "text/plain")),
        _ => throw new ArgumentException($"Unknown message key: {key}")
    };

    private static void AssertDiagnosticsAreSanitized(
        IEnumerable<string> errors,
        IEnumerable<WriteContext> writes)
    {
        foreach (var diagnostic in errors.Concat(
            writes.Select(write => $"{write.Message} {write.Exception}")))
        {
            Assert.DoesNotContain("request-user", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-password", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-secret", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("request-fragment", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-secret", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-fragment", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-user", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("exception-password", diagnostic, StringComparison.Ordinal);
        }
    }

    private static OtlpResourceJson MakeResource(string serviceName, string? instanceId)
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

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsApiKey_WhenResponseContainsKey()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"apiKey":"test-api-key-123"}""", System.Text.Encoding.UTF8, "application/json")
        };
        using var handler = new MockHttpMessageHandler(response);
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "browser-token", NullLogger.Instance, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("test-api-key-123", result.ApiKey);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsNullApiKey_WhenApiKeyIsNull()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"apiKey":null}""", System.Text.Encoding.UTF8, "application/json")
        };
        using var handler = new MockHttpMessageHandler(response);
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "browser-token", NullLogger.Instance, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.ApiKey);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsFailed_WhenUnauthorized()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        using var handler = new MockHttpMessageHandler(response);
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "wrong-token", NullLogger.Instance, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(TokenExchangeFailureKind.TokenRejected, result.FailureKind);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsFailed_WhenNotFound()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound);
        using var handler = new MockHttpMessageHandler(response);
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "browser-token", NullLogger.Instance, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(TokenExchangeFailureKind.ApiNotEnabled, result.FailureKind);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsConnectionError_WhenConnectionFails()
    {
        using var handler = new MockHttpMessageHandler(new HttpRequestException("Connection refused"));
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "browser-token", NullLogger.Instance, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(TokenExchangeFailureKind.ConnectionError, result.FailureKind);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_ReturnsOther_WhenUnexpectedStatusCode()
    {
        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        using var handler = new MockHttpMessageHandler(response);
        var factory = new MockHttpClientFactory(handler);

        var result = await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "browser-token", NullLogger.Instance, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(TokenExchangeFailureKind.Other, result.FailureKind);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_SendsTokenAsJsonBody()
    {
        string? capturedBody = null;
        using var handler = new MockHttpMessageHandler(request =>
        {
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"apiKey":"key"}""", System.Text.Encoding.UTF8, "application/json")
            };
        });
        var factory = new MockHttpClientFactory(handler);

        await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "my-token", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("""{"token":"my-token"}""", capturedBody);
    }

    [Fact]
    public async Task ExchangeLoginTokenForApiKeyAsync_CallsCorrectUrl()
    {
        string? capturedUrl = null;
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"apiKey":"key"}""", System.Text.Encoding.UTF8, "application/json")
        };
        using var handler = new MockHttpMessageHandler(response, request =>
        {
            capturedUrl = request.RequestUri?.ToString();
        });
        var factory = new MockHttpClientFactory(handler);

        await TelemetryCommandHelpers.ExchangeLoginTokenForApiKeyAsync(
            factory, "http://localhost:18888", "my-token", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("http://localhost:18888/api/telemetry/validateToken", capturedUrl);
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_InvalidRequest_ReportsDashboardDetail()
    {
        using var response = TelemetryTestHelper.CreateProblemDetailsResponse(HttpStatusCode.BadRequest, "Invalid search", "The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: Trace, Debug, Information, Warning, Error, Critical.");

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.True(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out var message));
        Assert.Equal("The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: Trace, Debug, Information, Warning, Error, Critical.", message);
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal(CliExitCodes.InvalidCommand, TelemetryCommandHelpers.GetTelemetryErrorExitCode(exception));
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_InvalidRequest_ReplacesControlCharactersAndLimitsLength()
    {
        // --dashboard-url can point at any server, so the message must not carry terminal escape sequences or be unbounded.
        var detail = "Bad\u001b[31m value\r\n" + new string('x', 2000);
        using var response = TelemetryTestHelper.CreateProblemDetailsResponse(HttpStatusCode.BadRequest, "Invalid search", detail);

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.True(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out var message));
        Assert.Equal("Bad [31m value  " + new string('x', 1000 - "Bad [31m value  ".Length) + "…", message);
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_InvalidRequest_DoesNotSplitCharacterWhenLimitingLength()
    {
        // The 1000th UTF-16 unit is the first half of an emoji, which must not be kept on its own.
        var detail = new string('x', 999) + "\U0001F600" + new string('y', 10);
        using var response = TelemetryTestHelper.CreateProblemDetailsResponse(HttpStatusCode.BadRequest, "Invalid search", detail);

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.True(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out var message));
        Assert.Equal(new string('x', 999) + "…", message);
    }

    [Theory]
    [InlineData("application/json", "{\"detail\":\"Not problem details\"}")]
    [InlineData("application/problem+json", "{\"title\":\"Invalid search\",\"status\":400}")]
    [InlineData("application/problem+json", "not json")]
    public async Task EnsureTelemetryApiResponseAsync_BadRequestWithoutProblemDetail_ReportsStatusCode(string mediaType, string body)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType)
        };

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.False(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out _));
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal(CliExitCodes.DashboardFailure, TelemetryCommandHelpers.GetTelemetryErrorExitCode(exception));
    }
    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_StalledProblemDetails_ReportsStatusCode()
    {
        // The pipe is never written to, so the body read waits until the timeout, like a server that stops sending.
        var pipe = new System.IO.Pipelines.Pipe();
        using var response = CreateStalledProblemDetailsResponse(pipe);

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, TimeSpan.FromMilliseconds(100), CancellationToken.None)).DefaultTimeout();

        Assert.False(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out _));
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal(CliExitCodes.DashboardFailure, TelemetryCommandHelpers.GetTelemetryErrorExitCode(exception));
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_CanceledWhileReadingProblemDetails_ThrowsOperationCanceled()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        using var response = CreateStalledProblemDetailsResponse(pipe);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, TimeSpan.FromMinutes(5), cts.Token)).DefaultTimeout();
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_RequestWithoutUserInput_ReportsDetailAsDashboardFailure()
    {
        // A 400 for a request the user didn't shape, such as the resource list, isn't an invalid command.
        using var response = TelemetryTestHelper.CreateProblemDetailsResponse(HttpStatusCode.BadRequest, "Bad request", "Rejected by proxy.");

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: false, CancellationToken.None)).DefaultTimeout();

        Assert.False(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out _));
        Assert.Equal("Rejected by proxy.", exception.Message);
        Assert.Equal(CliExitCodes.DashboardFailure, TelemetryCommandHelpers.GetTelemetryErrorExitCode(exception));
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_TruncatedProblemDetails_ReportsStatusCode()
    {
        // The connection closes after part of the body, as when a server or proxy drops it mid-response.
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync("{\"detail\":\"The search"u8.ToArray());
        await pipe.Writer.CompleteAsync(new HttpIOException(HttpRequestError.ResponseEnded));
        using var response = CreateStalledProblemDetailsResponse(pipe);

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.False(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out _));
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task EnsureTelemetryApiResponseAsync_UndecodableProblemDetail_ReportsStatusCode()
    {
        // A lone surrogate is valid JSON escaping, but can't be decoded into a string.
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"detail\":\"bad \\ud800 value\"}", System.Text.Encoding.UTF8, "application/problem+json")
        };

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, CancellationToken.None)).DefaultTimeout();

        Assert.False(TelemetryCommandHelpers.TryGetInvalidRequestMessage(exception, out _));
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task GetTelemetryApiResponseAsync_ErrorResponse_ReturnsBeforeReadingBody()
    {
        // The body never arrives. Only the bounded read in EnsureTelemetryApiResponseAsync may wait for it.
        var pipe = new System.IO.Pipelines.Pipe();
        using var handler = new MockHttpMessageHandler(CreateStalledProblemDetailsResponse(pipe));
        using var client = new HttpClient(handler);

        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, "http://localhost:18888/api/telemetry/logs", CancellationToken.None).DefaultTimeout();

        var exception = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, TimeSpan.FromMilliseconds(100), CancellationToken.None)).DefaultTimeout();
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task GetTelemetryApiResponseAsync_StalledSuccessfulBody_ReportsHttpClientTimeout()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };

        var exception = await Assert.ThrowsAsync<TaskCanceledException>(
            () => TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, "http://localhost:18888/api/telemetry/logs", CancellationToken.None)).DefaultTimeout();

        Assert.True(TelemetryCommandHelpers.IsHttpClientTimeout(exception, CancellationToken.None));
    }

    [Fact]
    public async Task GetTelemetryApiResponseAsync_SuccessfulBody_IsBuffered()
    {
        using var handler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":null}", System.Text.Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler);

        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, "http://localhost:18888/api/telemetry/logs", CancellationToken.None).DefaultTimeout();

        Assert.Equal("{\"data\":null}", await response.Content.ReadAsStringAsync());
    }

    private static HttpResponseMessage CreateStalledProblemDetailsResponse(System.IO.Pipelines.Pipe pipe)
    {
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
        return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content };
    }
}
