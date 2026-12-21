// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Authentication.OtlpApiKey;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Http;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Tests.Shared.Telemetry;
using Aspire.Hosting;
using Google.Protobuf;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using Xunit;
using GrpcStatusCode = Grpc.Core.StatusCode;

namespace Aspire.Dashboard.Tests.Integration;

public class OtlpHttpServiceTests
{
    private readonly ITestOutputHelper _testOutputHelper;

    public OtlpHttpServiceTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    private sealed record StatusResponse(int Code, string Message);

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_BigData_Success()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        // One hundred 40,000-character messages keep the record count low while producing a protobuf payload
        // just below the 4 MiB request limit, so the test targets request size rather than log insertion volume.
        var request = CreateExportLogsServiceRequest(logRecordsCount: 100, messageLength: 40_000);
        Assert.InRange(request.CalculateSize(), 3_900_000, (4 * 1024 * 1024) - 1);

        var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        // Act
        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout(TestConstants.LongTimeoutDuration);
        responseMessage.EnsureSuccessStatusCode();

        var response = ExportLogsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());

        // Assert
        Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
        Assert.False(responseMessage.Headers.Contains("content-security-policy"));
        Assert.Equal(0, response.PartialSuccess.RejectedLogRecords);
    }

    [Theory]
    [InlineData("/", "/resources")]
    [InlineData("/legacy", "/legacy/structuredlogs")]
    public async Task Get_OtlpHttpEndPoint_BrowserPagePath_NotRedirectedToFrontend(string path, string frontendRedirectLocation)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var httpClient = new HttpClient(handler);

        var otlpRequest = new HttpRequestMessage(HttpMethod.Get, $"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}{path}");
        otlpRequest.Headers.Accept.ParseAdd("text/html");
        var otlpResponse = await httpClient.SendAsync(otlpRequest).DefaultTimeout();

        var frontendRequest = new HttpRequestMessage(HttpMethod.Get, $"http://{app.FrontendSingleEndPointAccessor().EndPoint}{path}");
        frontendRequest.Headers.Accept.ParseAdd("text/html");
        var frontendResponse = await httpClient.SendAsync(frontendRequest).DefaultTimeout();

        Assert.Equal(HttpStatusCode.NotFound, otlpResponse.StatusCode);
        Assert.Null(otlpResponse.Headers.Location);

        Assert.Equal(HttpStatusCode.Redirect, frontendResponse.StatusCode);
        Assert.Equal(frontendRedirectLocation, frontendResponse.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_ExceedRequestLimit_Failure()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var request = CreateExportLogsServiceRequest(logRecordsCount: 100000);

        var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        // Act
        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, responseMessage.StatusCode);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("GZIP")]
    [InlineData("br")]
    [InlineData("deflate")]
    [InlineData("zstd")]
    [InlineData("identity")]
    public async Task CallService_OtlpHttpEndPoint_ContentEncodingProtobuf_Success(string contentEncoding)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var body = CreateExportLogsServiceRequest(logRecordsCount: 10).ToByteArray();
        var content = new ByteArrayContent(EncodeBody(body, contentEncoding));
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);
        content.Headers.TryAddWithoutValidation("content-encoding", contentEncoding);

        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();
        responseMessage.EnsureSuccessStatusCode();

        var response = ExportLogsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());
        Assert.Equal(0, response.PartialSuccess.RejectedLogRecords);
        Assert.Equal(10, await GetStoredLogCountAsync(app, "TestService"));
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_GzipJson_Success()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        const string json = """
            {"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"gzip.json"}}]},
            "scopeLogs":[{"logRecords":[{"timeUnixNano":"1544712660300000000","severityNumber":9,"body":{"stringValue":"Compressed log record"}}]}]}]}
            """;
        var content = new ByteArrayContent(EncodeBody(Encoding.UTF8.GetBytes(json), "gzip"));
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.JsonContentType);
        content.Headers.TryAddWithoutValidation("content-encoding", "gzip");

        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
        Assert.Equal(OtlpHttpEndpointsBuilder.JsonContentType, responseMessage.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, await GetStoredLogCountAsync(app, "gzip.json"));
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_GzipExceedRequestLimitAfterDecompression_Failure()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var compressed = EncodeBody(CreateExportLogsServiceRequest(logRecordsCount: 100000).ToByteArray(), "gzip");
        Assert.True(compressed.Length < 1024 * 1024);

        var content = new ByteArrayContent(compressed);
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);
        content.Headers.TryAddWithoutValidation("content-encoding", "gzip");

        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, responseMessage.StatusCode);
        await AssertStatusBodyAsync(responseMessage, OtlpHttpEndpointsBuilder.ProtobufContentType, GrpcStatusCode.ResourceExhausted,
            "The request body was larger than the max allowed of 4194304 bytes.");
    }

    [Theory]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "gzip", "invalid header")]
    [InlineData(OtlpHttpEndpointsBuilder.JsonContentType, "gzip", "invalid header")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "gzip", "invalid checksum")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "gzip", "missing trailer")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "br", "invalid header")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "deflate", "invalid header")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "zstd", "invalid header")]
    public async Task CallService_OtlpHttpEndPoint_InvalidCompressedBody_Failure(string contentType, string contentEncoding, string corruption)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        byte[] body;
        if (corruption is "invalid checksum" or "missing trailer")
        {
            // Both trailer failures happen after several chunks have already been read.
            var uncompressed = CreateExportLogsServiceRequest(logRecordsCount: 1000).ToByteArray();
            Assert.True(uncompressed.Length > 64 * 1024);
            body = EncodeBody(uncompressed, contentEncoding);
            if (corruption == "missing trailer")
            {
                body = body[..^8];
            }
            else
            {
                body[^8] ^= 0xFF;
            }
        }
        else
        {
            body = Encoding.UTF8.GetBytes("not a compressed body");
        }

        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("content-type", contentType);
        content.Headers.TryAddWithoutValidation("content-encoding", contentEncoding);

        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        Assert.Equal(HttpStatusCode.BadRequest, responseMessage.StatusCode);
        await AssertStatusBodyAsync(responseMessage, contentType, GrpcStatusCode.InvalidArgument, "The request body could not be decompressed.");
    }

    [Theory]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "unknown")]
    [InlineData(OtlpHttpEndpointsBuilder.ProtobufContentType, "gzip, gzip")]
    [InlineData(OtlpHttpEndpointsBuilder.JsonContentType, "unknown")]
    public async Task CallService_OtlpHttpEndPoint_UnsupportedContentEncoding_Failure(string contentType, string contentEncoding)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var content = new ByteArrayContent(CreateExportLogsServiceRequest(logRecordsCount: 1).ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", contentType);
        content.Headers.TryAddWithoutValidation("content-encoding", contentEncoding);

        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, responseMessage.StatusCode);
        await AssertStatusBodyAsync(responseMessage, contentType, GrpcStatusCode.Unimplemented, "The request content encoding is not supported.");
    }

    private static async Task AssertStatusBodyAsync(HttpResponseMessage response, string contentType, GrpcStatusCode code, string message)
    {
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        if (contentType == OtlpHttpEndpointsBuilder.ProtobufContentType)
        {
            var status = Status.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync().DefaultTimeout());
            Assert.Equal(new Status { Code = (int)code, Message = message }, status);
        }
        else
        {
            var status = await response.Content.ReadFromJsonAsync<StatusResponse>().DefaultTimeout();
            Assert.Equal(new StatusResponse((int)code, message), status);
        }
    }

    private static async Task<int> GetStoredLogCountAsync(DashboardWebApplication app, string resourceName)
    {
        var telemetryRepository = app.Services.GetRequiredService<ITelemetryRepository>();
        var resource = Assert.Single(telemetryRepository.GetResourcesByName(resourceName));
        var logs = await telemetryRepository.GetLogsAsync(new GetLogsContext
        {
            ResourceKeys = [resource.ResourceKey],
            StartIndex = 0,
            Count = 100,
            Filters = []
        }, CancellationToken.None);
        return logs.TotalItemCount;
    }

    private static byte[] EncodeBody(byte[] data, string contentEncoding)
    {
        if (contentEncoding == "identity")
        {
            return data;
        }

        using var output = new MemoryStream();
        using (Stream encoder = contentEncoding.ToLowerInvariant() switch
        {
            "gzip" => new GZipStream(output, CompressionLevel.Fastest),
            "br" => new BrotliStream(output, CompressionLevel.Fastest),
            "deflate" => new ZLibStream(output, CompressionLevel.Fastest),
            "zstd" => new ZstandardStream(output, CompressionMode.Compress),
            _ => throw new ArgumentOutOfRangeException(nameof(contentEncoding))
        })
        {
            encoder.Write(data);
        }
        return output.ToArray();
    }

    private static ExportLogsServiceRequest CreateExportLogsServiceRequest(int logRecordsCount, int? messageLength = null)
    {
        var scopeLogs = new ScopeLogs
        {
            Scope = TelemetryTestHelpers.CreateScope("TestLogger")
        };
        var message = messageLength is { } length
            ? new string('x', length)
            : "The quick brown fox jumped over the lazy dog. Peter Pipper picked a patch of pickled peppers.";
        for (var i = 0; i < logRecordsCount; i++)
        {
            scopeLogs.LogRecords.Add(TelemetryTestHelpers.CreateLogRecord(message: $"This is the test log message {i}. {message}"));
        }

        var request = new ExportLogsServiceRequest();
        request.ResourceLogs.Add(new ResourceLogs
        {
            Resource = TelemetryTestHelpers.CreateResource(),
            ScopeLogs = { scopeLogs }
        });
        return request;
    }

    [Theory]
    [InlineData("/v1/logs")]
    [InlineData("/v1/metrics")]
    [InlineData("/v1/traces")]
    public async Task CallService_OtlpHttpEndPoint_RequiredApiKeyMissing_Failure(string path)
    {
        // Arrange
        var apiKey = "TestKey123!";
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
        {
            config[DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = OtlpAuthMode.ApiKey.ToString();
            config[DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.ConfigKey] = apiKey;
        });
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        // Act
        var responseMessage = await httpClient.PostAsync(path, content).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, responseMessage.StatusCode);
        Assert.Null(responseMessage.Content.Headers.ContentType);
        Assert.Equal(string.Empty, await responseMessage.Content.ReadAsStringAsync().DefaultTimeout());
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("\"\"", true)]
    public async Task Configuration_OtlpHttpEndPoint_SecondaryApiKeyInJson_Validation(string secondaryApiKeyJson, bool isEmpty)
    {
        var tempDirectory = Directory.CreateTempSubdirectory();
        var configFilePath = Path.Combine(tempDirectory.FullName, "appsettings.json");
        var configJson = $$"""
            {
              "Dashboard": {
                "Otlp": {
                  "AuthMode": "ApiKey",
                  "PrimaryApiKey": "TestKey123!",
                  "SecondaryApiKey": {{secondaryApiKeyJson}}
                }
              }
            }
            """;
        await File.WriteAllTextAsync(configFilePath, configJson).DefaultTimeout();

        try
        {
            await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
            {
                config[KnownConfigNames.DashboardConfigFilePath] = configFilePath;
            });

            if (isEmpty)
            {
                var exception = Assert.Throws<OptionsValidationException>(() => _ = app.DashboardOptionsMonitor.CurrentValue);
                Assert.Contains($"SecondaryApiKey must not be empty when OTLP authentication mode is API key. Remove {DashboardConfigNames.DashboardOtlpSecondaryApiKeyName.ConfigKey} or specify a non-empty value.", exception.Failures);
            }
            else
            {
                var options = app.DashboardOptionsMonitor.CurrentValue.Otlp;
                Assert.Equal(OtlpAuthMode.ApiKey, options.AuthMode);
                Assert.Equal("TestKey123!", options.PrimaryApiKey);
                Assert.Null(options.SecondaryApiKey);
            }
        }
        finally
        {
            Directory.Delete(tempDirectory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_EmptyApiKey_Failure()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
        {
            config[DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = OtlpAuthMode.ApiKey.ToString();
            config[DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.ConfigKey] = "TestKey123!";
        });
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");
        using var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/v1/logs")
        {
            Content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray())
        };
        requestMessage.Content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);
        requestMessage.Headers.TryAddWithoutValidation(OtlpApiKeyAuthenticationHandler.ApiKeyHeaderName, string.Empty);

        // Act
        var responseMessage = await httpClient.SendAsync(requestMessage).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, responseMessage.StatusCode);
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_RequiredApiKeyWrong_Failure()
    {
        // Arrange
        var apiKey = "TestKey123!";
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
        {
            config[DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = OtlpAuthMode.ApiKey.ToString();
            config[DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.ConfigKey] = apiKey;
        });
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/v1/logs");
        requestMessage.Content = content;
        requestMessage.Headers.TryAddWithoutValidation(OtlpApiKeyAuthenticationHandler.ApiKeyHeaderName, "WRONG");

        // Act
        var responseMessage = await httpClient.SendAsync(requestMessage).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, responseMessage.StatusCode);
    }

    [Fact]
    public async Task CallService_OtlpGrpcEndPoint_RequiredApiKeySent_Success()
    {
        // Arrange
        var apiKey = "TestKey123!";
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
        {
            config[DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = OtlpAuthMode.ApiKey.ToString();
            config[DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.ConfigKey] = apiKey;
        });
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.OtlpServiceHttpEndPointAccessor().EndPoint}");

        var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/v1/logs");
        requestMessage.Content = content;
        requestMessage.Headers.TryAddWithoutValidation(OtlpApiKeyAuthenticationHandler.ApiKeyHeaderName, apiKey);

        // Act
        var responseMessage = await httpClient.SendAsync(requestMessage).DefaultTimeout();
        responseMessage.EnsureSuccessStatusCode();

        var response = ExportLogsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());

        // Assert
        Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
        Assert.False(responseMessage.Headers.Contains("content-security-policy"));
        Assert.Equal(0, response.PartialSuccess.RejectedLogRecords);
    }

    [Fact]
    public async Task CallService_BrowserEndPoint_Failure()
    {
        // Arrange
        X509Certificate2? clientCallbackCert = null;

        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, config =>
        {
            // Change dashboard to HTTPS so the caller can negotiate a HTTP/2 connection.
            config[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "https://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"https://{app.FrontendSingleEndPointAccessor().EndPoint}",
            validationCallback: cert =>
            {
                clientCallbackCert = cert;
            });

        var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        // Act
        var responseMessage = await httpClient.PostAsync("/v1/logs", content).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, responseMessage.StatusCode);
        Assert.NotNull(clientCallbackCert);
        Assert.Equal(TestCertificateLoader.GetTestCertificate().Thumbprint, clientCallbackCert.Thumbprint);
    }

    [Theory]
    [InlineData("application/xml")]
    [InlineData(null)]
    public async Task CallService_OtlpHttpEndPoint_UnsupportedContentType_Failure(string? contentType)
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, dictionary =>
        {
            dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{}"));
        if (contentType != null)
        {
            content.Headers.TryAddWithoutValidation("content-type", contentType);
        }

        // Act
        var responseMessage = await client.PostAsync("/v1/logs", content).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, responseMessage.StatusCode);
    }

    [Theory]
    [InlineData("application/xml")]
    [InlineData(null)]
    public async Task CallService_OtlpHttpEndPoint_UnsupportedContentType_Logs(string? contentType)
    {
        // Arrange
        var testSink = new TestSink();
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper,
            dictionary =>
            {
                dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
            },
            testSink: testSink);
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{}"));
        if (contentType != null)
        {
            content.Headers.TryAddWithoutValidation("content-type", contentType);
        }

        // Act
        var responseMessage = await client.PostAsync("/v1/logs", content).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, responseMessage.StatusCode);
        Assert.Equal("application/json", responseMessage.Content.Headers.ContentType?.MediaType);

        // Verify JSON error response
        var responseBody = await responseMessage.Content.ReadAsStringAsync();
        var statusResponse = JsonSerializer.Deserialize<StatusResponse>(responseBody, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.NotNull(statusResponse);
        Assert.Equal(15, statusResponse.Code); // UNIMPLEMENTED gRPC status code
        Assert.Contains("application/x-protobuf", statusResponse.Message);
        Assert.Contains("not supported", statusResponse.Message);

        // Verify log
        var logs = testSink.Writes.Where(w =>
            w.LoggerName == "Aspire.Dashboard.Otlp.Http" &&
            w.Message!.Contains("OTLP HTTP request with unsupported content type")).ToList();

        var log = Assert.Single(logs);
        Assert.Contains("application/x-protobuf", log.Message);
        Assert.Contains("unsupported content type", log.Message);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task CallService_OtlpHttpEndPoint_UnsupportedMethods_Failure(string method)
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, dictionary =>
        {
            dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);
        var requestMessage = new HttpRequestMessage(new HttpMethod(method), "/v1/logs");
        requestMessage.Content = content;

        // Act
        var responseMessage = await client.SendAsync(requestMessage).DefaultTimeout();

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, responseMessage.StatusCode);
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_Logs_Success()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, dictionary =>
        {
            dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        var request = new ExportLogsServiceRequest();
        using var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        var responseMessage = await client.PostAsync("/v1/logs", content).DefaultTimeout();
        responseMessage.EnsureSuccessStatusCode();

        // Act
        var response = ExportLogsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync());

        // Assert
        Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
        Assert.False(responseMessage.Headers.Contains("content-security-policy"));
        Assert.Equal(0, response.PartialSuccess.RejectedLogRecords);
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_Traces_Success()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, dictionary =>
        {
            dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        var request = new ExportTraceServiceRequest();
        using var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        var responseMessage = await client.PostAsync("/v1/traces", content).DefaultTimeout();
        responseMessage.EnsureSuccessStatusCode();

        // Act
        var response = ExportTraceServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());

        // Assert
        Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
        Assert.False(responseMessage.Headers.Contains("content-security-policy"));
        Assert.Equal(0, response.PartialSuccess.RejectedSpans);
    }

    [Fact]
    public async Task CallService_OtlpHttpEndPoint_Metrics_Success()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(_testOutputHelper, dictionary =>
        {
            dictionary[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
        });
        await app.StartAsync().DefaultTimeout();

        var endpoint = app.OtlpServiceHttpEndPointAccessor();
        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpoint.EndPoint}") };

        var request = new ExportMetricsServiceRequest();
        using var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

        var responseMessage = await client.PostAsync("/v1/metrics", content).DefaultTimeout();
        responseMessage.EnsureSuccessStatusCode();

        // Act
        var response = ExportMetricsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());

        // Assert
        Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
        Assert.False(responseMessage.Headers.Contains("content-security-policy"));
        Assert.Equal(0, response.PartialSuccess.RejectedDataPoints);
    }
}
