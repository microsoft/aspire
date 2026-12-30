// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Otlp.Http;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Hosting;
using Aspire.Otlp.Serialization;
using Aspire.Shared;
using Aspire.Shared.Telemetry;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OpenTelemetry.Proto.Collector.Logs.V1;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration;

public class StartupTests(ITestOutputHelper testOutputHelper)
{
    [Theory]
    [InlineData("*")]
    [InlineData("+")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("localhost")]
    public void ResolvedEndpointInfo_WildcardAddressesUseLocalhost(string host)
    {
        var endpoint = new ResolvedEndpointInfo(
            Microsoft.AspNetCore.Http.BindingAddress.Parse($"http://{host}:0"),
            new IPEndPoint(IPAddress.IPv6Any, 4317),
            IsHttps: false);

        Assert.Equal("http://localhost:4317", endpoint.GetResolvedAddress(replaceIPAnyWithLocalhost: true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OtlpEndpointInfo_OnlyExposesEnabledResolvedEndpoints(bool grpc, bool http)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = grpc ? "http://0.0.0.0:0" : string.Empty;
                data[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = http ? "http://0.0.0.0:0" : string.Empty;
            },
            preConfigureBuilder: IntegrationTestHelpers.BindWildcardEndpointsToLoopback);

        await app.StartAsync().DefaultTimeout();

        var endpoints = app.Services.GetRequiredService<OtlpEndpointInfo>();
        Assert.Equal(grpc ? app.OtlpServiceGrpcEndPointAccessor().GetResolvedAddress(replaceIPAnyWithLocalhost: true) : null, endpoints.GrpcAddress);
        Assert.Equal(http ? app.OtlpServiceHttpEndPointAccessor().GetResolvedAddress(replaceIPAnyWithLocalhost: true) : null, endpoints.HttpAddress);
        foreach (var address in new[] { endpoints.GrpcAddress, endpoints.HttpAddress }.OfType<string>())
        {
            var uri = new Uri(address);
            Assert.Equal("localhost", uri.Host);
            Assert.True(uri.Port > 0);
        }
    }

    [Fact]
    public async Task BlazorReceiveLimit_AccommodatesLargeSavedCustomizations()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);
        await app.StartAsync().DefaultTimeout();

        var endpoint = Assert.Single(app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == "/_blazor");
        var hubType = endpoint.Metadata.GetRequiredMetadata<HubMetadata>().HubType;
        var hubOptions = (IOptions<HubOptions>)app.Services.GetRequiredService(
            typeof(IOptions<>).MakeGenericType(typeof(HubOptions<>).MakeGenericType(hubType)));
        var receiveLimit = Assert.IsType<long>(hubOptions.Value.MaximumReceiveMessageSize);
        Assert.Equal(64 * 1024, receiveLimit);

        var browser = new InMemoryBrowserLocalStorage();
        var pins = Enumerable.Range(0, 50)
            .Select(i => new MetricPin(new string('r', 62) + i.ToString("D2", CultureInfo.InvariantCulture),
                new string('m', 128), new string('i', 255))).ToList();
        await browser.Storage.SetAsync("pins", pins);

        var groupKeys = Enumerable.Range(0, 50).Select(i => new string((char)('\u4e00' + i), 50)).ToArray();
        var moves = Enumerable.Range(1, 48)
            .Select(i => new RelativeOrderMove(groupKeys[i], groupKeys[i - 1], groupKeys[i + 1], PreferNext: true)).ToList();
        await browser.Storage.SetAsync("groups", new Dictionary<string, List<RelativeOrderMove>> { ["Tags"] = moves });

        var protocol = Assert.Single(app.Services.GetServices<IHubProtocol>(), p => p.Name == "blazorpack");
        foreach (var protectedValue in browser.Items.Values)
        {
            // A successful browser JS interop response carries [handle, succeeded, result] as JSON inside the hub message.
            // https://github.com/dotnet/aspnetcore/blob/v11.0.0/src/Components/Web.JS/src/Platform/Circuits/CircuitManager.ts
            var resultJson = $"[1,true,{JsonSerializer.Serialize(protectedValue)}]";
            var message = new InvocationMessage("EndInvokeJSFromDotNet", [1L, true, resultJson]);
            var messageSize = protocol.GetMessageBytes(message).Length;
            Assert.InRange(messageSize, 32 * 1024 + 1, receiveLimit);
        }

        // A local storage snapshot response fills its budget with the JSON array of values, so a full response must
        // fit too. The closing bracket replaces the last value's separating comma counted by the budget.
        var snapshotValues = JsonSerializer.Serialize(new[] { new string('s', InMemoryBrowserLocalStorage.MaxSnapshotResponseBytes - 3) });
        var snapshotMessage = new InvocationMessage("EndInvokeJSFromDotNet", [1L, true, $"[1,true,{snapshotValues}]"]);
        Assert.InRange(protocol.GetMessageBytes(snapshotMessage).Length, InMemoryBrowserLocalStorage.MaxSnapshotResponseBytes, receiveLimit);
    }

    [Fact]
    public async Task Startup_HttpJsonWithoutReflection_UsesGeneratedMetadata()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(
            testOutputHelper,
            preConfigureBuilder: builder => builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.TypeInfoResolverChain.Clear()));

        await app.StartAsync().DefaultTimeout();

        var options = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        Assert.Equal("test-token", JsonSerializer.Deserialize<ValidateTokenRequest>("""{"token":"test-token"}""", options)!.Token);
        Assert.Equal("test-token", JsonSerializer.Deserialize<TelemetryValidateTokenRequest>("""{"token":"test-token"}""", options)!.Token);
    }

    [Fact]
    public async Task Construction_ValidatesServiceDescriptorsAndScopes()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(
            testOutputHelper,
            preConfigureBuilder: builder => builder.WebHost.UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            }));
    }

    [Fact]
    public async Task Construction_CurrentDataSourceIsManagedByPool()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);

        var databasePool = app.Services.GetRequiredService<DashboardDataSourcePool>();
        await databasePool.InitializeAsync(CancellationToken.None);
        var currentRun = app.Services.GetRequiredService<IDashboardRunStore>().GetRuns().Single(run => run.IsCurrent);
        var telemetryRepository = Assert.IsType<SqliteTelemetryRepository>(app.Services.GetRequiredService<ITelemetryRepository>());

        Assert.Equal(currentRun.DatabasePath, databasePool.Current.Database.DatabasePath);
        Assert.False(databasePool.Current.Database.IsReadOnly);
        Assert.Same(databasePool.Current.Database.ActivitySource, telemetryRepository.SqlActivitySource);
        Assert.Same(databasePool.Current.TelemetryRepository, telemetryRepository);
        Assert.Same(databasePool.Current.ResourceRepository, app.Services.GetRequiredService<IResourceRepository>());
        Assert.Null(app.Services.GetService<DashboardSqliteDatabase>());
    }

    [Fact]
    public async Task EndPointAccessors_AppStarted_EndPointPortsAssigned()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "https://127.0.0.1:0;http://127.0.0.1:0";
                data[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = "http://127.0.0.1:0";
                data[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0";
            });

        // Act
        await app.StartAsync().DefaultTimeout();

        // Assert
        Assert.Collection(app.FrontendEndPointsAccessor,
            a =>
            {
                Assert.True(a().IsHttps);
                AssertDynamicIPEndpoint(a);
            },
            a =>
            {
                Assert.False(a().IsHttps);
                AssertDynamicIPEndpoint(a);
            });

        AssertDynamicIPEndpoint(app.OtlpServiceGrpcEndPointAccessor);
        AssertDynamicIPEndpoint(app.OtlpServiceHttpEndPointAccessor);
    }

    [Fact]
    public async Task RunAsync_TokenCancelled_ShutsDownAndReturnsZero()
    {
        // The standalone Dashboard process relies on RunAsync honoring its cancellation
        // token so the parent-liveness watchdog can tear the dashboard down when the launching CLI dies.
        // Verify a running dashboard shuts down gracefully and reports success when the token is cancelled.
        var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(testOutputHelper);
        var logger = loggerFactory.CreateLogger<StartupTests>();

        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(loggerFactory);

        using var cts = new CancellationTokenSource();
        var runTask = app.RunAsync(cts.Token);

        // Wait until the dashboard is actually serving so we exercise the running -> graceful-shutdown
        // path rather than a start-time cancellation race. FrontendEndPointsAccessor throws until started.
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () =>
            {
                try
                {
                    return app.FrontendEndPointsAccessor.Count > 0;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            },
            "Dashboard reached startup.", logger);

        cts.Cancel();

        var exitCode = await runTask.DefaultTimeout();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task EndPointAccessors_WildcardUrls_ReportAssignedPorts()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "https://+:0;http://+:0";
                data[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = "http://+:0";
                data[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://+:0";
            },
            preConfigureBuilder: IntegrationTestHelpers.BindWildcardEndpointsToLoopback);

        await app.StartAsync().DefaultTimeout();

        Assert.Collection(app.FrontendEndPointsAccessor,
            a => AssertEndpoint(a(), isHttps: true),
            a => AssertEndpoint(a(), isHttps: false));

        AssertEndpoint(app.OtlpServiceGrpcEndPointAccessor(), isHttps: false);
        AssertEndpoint(app.OtlpServiceHttpEndPointAccessor(), isHttps: false);

        static void AssertEndpoint(ResolvedEndpointInfo endpoint, bool isHttps)
        {
            Assert.Equal(isHttps, endpoint.IsHttps);
            // Port assignment must preserve the configured wildcard host even though the test socket is loopback-only.
            Assert.Equal("+", endpoint.BindingAddress.Host);
            Assert.Equal(IPAddress.Loopback, endpoint.EndPoint.Address);
            Assert.True(endpoint.EndPoint.Port > 0);
        }
    }

    [Fact]
    public async Task Configuration_NoExtraConfig_Error()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data.Clear();
            });

        // Assert
        // OTLP endpoints are optional, so only frontend URL is required
        Assert.Collection(app.ValidationFailures,
            s => Assert.Contains(KnownAspNetCoreConfigNames.Urls, s));
    }

    [Fact]
    public async Task Configuration_EmptyAllowedCertificateRule_Error()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data["Dashboard:Otlp:AuthMode"] = nameof(OtlpAuthMode.ClientCertificate);
                data["Dashboard:Otlp:AllowedCertificates:0"] = string.Empty;
            });

        // Assert
        Assert.Collection(app.ValidationFailures,
            s => Assert.Contains("Dashboard:Otlp:AllowedCertificates:0:Thumbprint", s));
    }

    [Theory]
    [InlineData(KnownConfigNames.DashboardConfigFilePath)]
    [InlineData(KnownConfigNames.Legacy.DashboardConfigFilePath)]
    public async Task Configuration_ConfigFilePathDoesntExist_Error(string dashboardConfigFilePathNameKey)
    {
        var tempDirectory = Directory.CreateTempSubdirectory();

        try
        {
            // Arrange & Act
            var configFilePath = Path.Combine(tempDirectory.FullName, Path.GetRandomFileName());
            var ex = await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                    additionalConfiguration: data =>
                    {
                        data[dashboardConfigFilePathNameKey] = configFilePath;
                    });
            }).DefaultTimeout();

            // Assert
            Assert.Contains(configFilePath, ex.Message);
        }
        finally
        {
            Directory.Delete(tempDirectory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(KnownConfigNames.DashboardFileConfigDirectory)]
    [InlineData(KnownConfigNames.Legacy.DashboardFileConfigDirectory)]
    public async Task Configuration_FileConfigDirectoryDoesExist_Success(string dashboardFileConfigDirectoryNameKey)
    {
        // Arrange
        const string frontendBrowserToken = "SomeSecretContent";
        var fileConfigDirectory = Directory.CreateTempSubdirectory();
        var browserTokenConfigFile = await CreateBrowserTokenConfigFileAsync(fileConfigDirectory, frontendBrowserToken);
        try
        {
            var config = new ConfigurationManager()
                .AddInMemoryCollection(new Dictionary<string, string?> { [dashboardFileConfigDirectoryNameKey] = fileConfigDirectory.FullName })
                .Build();
            WebApplicationBuilder? localBuilder = null;

            // Act
            await using var dashboardWebResource = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                preConfigureBuilder: builder =>
                {
                    builder.Configuration.AddConfiguration(config);
                    localBuilder = builder;
                });

            // Assert
            Assert.NotNull(localBuilder);
            Assert.Equal(frontendBrowserToken, localBuilder.Configuration[DashboardConfigNames.DashboardFrontendBrowserTokenName.ConfigKey]);
        }
        finally
        {
            File.Delete(browserTokenConfigFile);
        }
    }

    [Fact]
    public async Task Configuration_FileConfigDirectoryReloadsChanges_Success()
    {
        // Arrange
        const string initialFrontendBrowserToken = "InitialSecretContent";
        const string changedFrontendBrowserToken = "NewSecretContent";
        var fileConfigDirectory = Directory.CreateTempSubdirectory();
        var browserTokenConfigFile = await CreateBrowserTokenConfigFileAsync(fileConfigDirectory, initialFrontendBrowserToken).DefaultTimeout();
        try
        {
            var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(testOutputHelper);
            var logger = loggerFactory.CreateLogger<StartupTests>();
            var config = new ConfigurationManager()
                .AddInMemoryCollection(new Dictionary<string, string?> { [DashboardConfigNames.DashboardFileConfigDirectoryName.ConfigKey] = fileConfigDirectory.FullName })
                .Build();
            WebApplicationBuilder? localBuilder = null;
            await using var dashboardWebResource = IntegrationTestHelpers.CreateDashboardWebApplication(loggerFactory,
                preConfigureBuilder: builder =>
                {
                    builder.Configuration.AddConfiguration(config);
                    localBuilder = builder;
                });

            // Act
            // get the initial browser token to make sure nothing went wrong until here
            var initialBrowserTokenProvidedByConfiguration = localBuilder?.Configuration[DashboardConfigNames.DashboardFrontendBrowserTokenName.ConfigKey];

            // update the browser token's config file and get the new value
            await File.WriteAllTextAsync(browserTokenConfigFile, changedFrontendBrowserToken).DefaultTimeout();

            // Assert
            Assert.Equal(initialFrontendBrowserToken, initialBrowserTokenProvidedByConfiguration);

            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () =>
                {
                    var updatedBrowserTokenProvidedByConfiguration = localBuilder?.Configuration[DashboardConfigNames.DashboardFrontendBrowserTokenName.ConfigKey];
                    return changedFrontendBrowserToken == updatedBrowserTokenProvidedByConfiguration;
                },
                "Wait for file change to be detected and propagated.", logger);
        }
        finally
        {
            File.Delete(browserTokenConfigFile);
        }
    }

    [Fact]
    public async Task Configuration_FileConfigDirectoryDoesntExist_Error()
    {
        // Arrange & Act
        var fileConfigDirectory = Directory.CreateTempSubdirectory().FullName;
        Directory.Delete(fileConfigDirectory);
        var ex = await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                data =>
                {
                    data[DashboardConfigNames.DashboardFileConfigDirectoryName.ConfigKey] = fileConfigDirectory;
                });
        }).DefaultTimeout();

        // Assert
        Assert.Contains("The root directory for the FileProvider doesn't exist", ex.Message);
    }

    [Fact]
    public async Task Configuration_OptionsMonitor_CanReadConfiguration()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: initialData =>
            {
                initialData["Dashboard:Otlp:AuthMode"] = nameof(OtlpAuthMode.ApiKey);
                initialData["Dashboard:Otlp:PrimaryApiKey"] = "TestKey123!";
            });

        // Act
        await app.StartAsync().DefaultTimeout();

        // Assert
        Assert.Equal(OtlpAuthMode.ApiKey, app.DashboardOptionsMonitor.CurrentValue.Otlp.AuthMode);
        Assert.Equal("TestKey123!", app.DashboardOptionsMonitor.CurrentValue.Otlp.PrimaryApiKey);
    }

    [Fact]
    public async Task Configuration_LegacyDebugSession_DisablesTelemetryAndIgnoresTransportSettings()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: initialData =>
            {
                initialData[KnownConfigNames.DashboardTelemetryOptOut] = "false";
                initialData[DashboardConfigNames.Legacy.DebugSessionPortName.ConfigKey] = "not-a-port";
                initialData[DashboardConfigNames.Legacy.DebugSessionServerCertificateName.ConfigKey] = "not base64";
                initialData[DashboardConfigNames.Legacy.DebugSessionTokenName.ConfigKey] = "token!";
                initialData[DashboardConfigNames.Legacy.DebugSessionDcpInstanceIdName.ConfigKey] = "aspire-extension-run-123-dashboard";
                initialData[DashboardConfigNames.Legacy.DebugSessionTelemetryOptOutName.ConfigKey] = "true";
            });

        await app.StartAsync().DefaultTimeout();

        Assert.False(app.Services.GetRequiredService<DashboardTelemetryService>().IsTelemetryEnabled);
        Assert.True(app.Services.GetRequiredService<DashboardTelemetryManager>().IsInitialized);
    }

    [Fact]
    public async Task Configuration_BrowserAndOtlpGrpcEndpointSame_Https_EndPointPortsAssigned()
    {
        // Arrange
        DashboardWebApplication? app = null;
        try
        {
            await ServerRetryHelper.BindPortWithRetry(async port =>
            {
                app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                    additionalConfiguration: initialData =>
                    {
                        initialData[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = $"https://127.0.0.1:{port}";
                        initialData[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = $"https://127.0.0.1:{port}";
                        initialData[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = $"https://127.0.0.1:{port}";
                    });

                // Act
                await app.StartAsync().DefaultTimeout();
            }, NullLogger.Instance);

            // Assert
            Assert.NotNull(app);
            Assert.Equal(app.FrontendSingleEndPointAccessor().EndPoint.Port, app.OtlpServiceGrpcEndPointAccessor().EndPoint.Port);

            // Check browser access
            using var httpClient = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) =>
                {
                    return true;
                }
            })
            {
                BaseAddress = new Uri($"https://{app.FrontendSingleEndPointAccessor().EndPoint}")
            };
            var request = new HttpRequestMessage(HttpMethod.Get, "/");
            var response = await httpClient.SendAsync(request).DefaultTimeout();
            response.EnsureSuccessStatusCode();

            // Check OTLP service
            using var channel = IntegrationTestHelpers.CreateGrpcChannel($"https://{app.FrontendSingleEndPointAccessor().EndPoint}", testOutputHelper);
            var client = new LogsService.LogsServiceClient(channel);
            var serviceResponse = await client.ExportAsync(new ExportLogsServiceRequest()).ResponseAsync.DefaultTimeout();
            Assert.Equal(0, serviceResponse.PartialSuccess.RejectedLogRecords);
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync().DefaultTimeout();
            }
        }
    }

    [Fact]
    public async Task Configuration_BrowserAndOtlpGrpcEndpointSame_NoHttps_Error()
    {
        // Arrange
        DashboardWebApplication? app = null;
        var testSink = new TestSink();
        try
        {
            await ServerRetryHelper.BindPortWithRetry(async port =>
            {
                app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                    additionalConfiguration: initialData =>
                    {
                        initialData[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = $"http://127.0.0.1:{port}";
                        initialData[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = $"http://127.0.0.1:{port}";
                        initialData[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = $"http://127.0.0.1:{port}";
                    },
                    testSink: testSink);

                // Act
                await app.StartAsync().DefaultTimeout();
            }, NullLogger.Instance);

            // Assert
            Assert.Contains(testSink.Writes, w =>
            {
                if (w.LoggerName != typeof(DashboardWebApplication).FullName)
                {
                    return false;
                }
                if (w.LogLevel != LogLevel.Warning)
                {
                    return false;
                }
                if (!w.Message?.Contains("The dashboard is configured with a shared endpoint for browser access and the OTLP service. The endpoint doesn't use TLS so browser access is only possible via a TLS terminating proxy.") ?? false)
                {
                    return false;
                }
                return true;
            });
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync().DefaultTimeout();
            }
        }
    }

    [Fact]
    public async Task Configuration_BrowserAndOtlpHttpEndpointSame_NoHttps_EndPointPortsAssigned()
    {
        // Arrange
        DashboardWebApplication? app = null;
        var testSink = new TestSink();
        try
        {
            await ServerRetryHelper.BindPortWithRetry(async port =>
            {
                app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                    additionalConfiguration: initialData =>
                    {
                        initialData[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = $"http://127.0.0.1:{port}";
                        initialData[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = $"http://127.0.0.1:{port}";
                        initialData.Remove(DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey);
                    },
                    testSink: testSink);

                // Act
                await app.StartAsync().DefaultTimeout();
            }, NullLogger.Instance);

            // Assert
            Assert.NotNull(app);
            Assert.Equal(app.FrontendSingleEndPointAccessor().EndPoint.Port, app.OtlpServiceHttpEndPointAccessor().EndPoint.Port);

            // Check browser access
            using var httpClient = new HttpClient()
            {
                BaseAddress = new Uri($"http://{app.FrontendSingleEndPointAccessor().EndPoint}")
            };
            var request = new HttpRequestMessage(HttpMethod.Get, "/");
            var responseMessage = await httpClient.SendAsync(request).DefaultTimeout();
            responseMessage.EnsureSuccessStatusCode();

            // Check OTLP service
            using var content = new ByteArrayContent(new ExportLogsServiceRequest().ToByteArray());
            content.Headers.TryAddWithoutValidation("content-type", OtlpHttpEndpointsBuilder.ProtobufContentType);

            responseMessage = await httpClient.PostAsync("/v1/logs", content);
            responseMessage.EnsureSuccessStatusCode();

            var response = ExportLogsServiceResponse.Parser.ParseFrom(await responseMessage.Content.ReadAsByteArrayAsync().DefaultTimeout());

            Assert.Equal(OtlpHttpEndpointsBuilder.ProtobufContentType, responseMessage.Content.Headers.GetValues("content-type").Single());
            Assert.True(responseMessage.Headers.Contains("content-security-policy"));
            Assert.Equal(0, response.PartialSuccess.RejectedLogRecords);
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync().DefaultTimeout();
            }
        }
    }

    [Fact]
    public async Task Configuration_NoAuthMode_DefaultAuthModes()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data.Remove(DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey);
                data.Remove(DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey);
                data.Remove(DashboardConfigNames.DashboardApiAuthModeName.ConfigKey);
                data.Remove(DashboardConfigNames.DashboardApiPrimaryApiKeyName.ConfigKey);
            });

        // Assert
        Assert.Equal(FrontendAuthMode.BrowserToken, app.DashboardOptionsMonitor.CurrentValue.Frontend.AuthMode);
        Assert.Equal(16, Convert.FromHexString(app.DashboardOptionsMonitor.CurrentValue.Frontend.BrowserToken!).Length);
        Assert.Equal(OtlpAuthMode.Unsecured, app.DashboardOptionsMonitor.CurrentValue.Otlp.AuthMode);
        Assert.Equal(ApiAuthMode.ApiKey, app.DashboardOptionsMonitor.CurrentValue.Api.AuthMode);
        Assert.False(string.IsNullOrEmpty(app.DashboardOptionsMonitor.CurrentValue.Api.PrimaryApiKey), "A primary API key should be auto-generated.");
        Assert.Empty(app.ValidationFailures);
    }

    [Fact]
    public async Task Configuration_AllowAnonymous_NoError()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.DashboardUnsecuredAllowAnonymousName.ConfigKey] = bool.TrueString;
            });

        // Act
        await app.StartAsync().DefaultTimeout();

        // Assert
        Assert.Equal(FrontendAuthMode.Unsecured, app.DashboardOptionsMonitor.CurrentValue.Frontend.AuthMode);
        Assert.Equal(OtlpAuthMode.Unsecured, app.DashboardOptionsMonitor.CurrentValue.Otlp.AuthMode);
        Assert.Empty(app.ValidationFailures);
    }

    [Fact]
    public async Task Configuration_ResourceClientCertificates()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.ResourceServiceClientAuthModeName.ConfigKey] = nameof(ResourceClientAuthMode.Certificate);
                data[DashboardConfigNames.ResourceServiceClientCertificateSourceName.ConfigKey] = nameof(DashboardClientCertificateSource.KeyStore);
                data[DashboardConfigNames.ResourceServiceClientCertificateSubjectName.ConfigKey] = "MySubject";
            });

        // Assert
        Assert.Equal(ResourceClientAuthMode.Certificate, app.DashboardOptionsMonitor.CurrentValue.ResourceServiceClient.AuthMode);
        Assert.Equal(DashboardClientCertificateSource.KeyStore, app.DashboardOptionsMonitor.CurrentValue.ResourceServiceClient.ClientCertificate.Source);
        Assert.Equal("MySubject", app.DashboardOptionsMonitor.CurrentValue.ResourceServiceClient.ClientCertificate.Subject);
        Assert.Empty(app.ValidationFailures);
    }

    [Fact]
    public async Task Configuration_Logging_OverrideDefaults()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data["Logging:LogLevel:Default"] = "Trace";
                data["Logging:LogLevel:Grpc"] = "Trace";
                data["Logging:LogLevel:Microsoft.Hosting.Lifetime"] = "Trace";
            },
            clearLogFilterRules: false);

        // Assert
        await app.StartAsync().DefaultTimeout();

        var options = app.Services.GetRequiredService<IOptions<LoggerFilterOptions>>();

        Assert.Single(options.Value.Rules, r => r.CategoryName is null && r.LogLevel == LogLevel.Trace);
        Assert.Single(options.Value.Rules, r => r.CategoryName == "Grpc" && r.LogLevel == LogLevel.Trace);
        Assert.Single(options.Value.Rules, r => r.CategoryName == "Microsoft.Hosting.Lifetime" && r.LogLevel == LogLevel.Trace);
    }

    [Theory]
    [InlineData(KnownConfigNames.DashboardConfigFilePath)]
    [InlineData(KnownConfigNames.Legacy.DashboardConfigFilePath)]
    public async Task Configuration_Logging_FileConfig_OverrideDefaults(string dashboardConfigFilePathNameKey)
    {
        // Arrange
        var tempDirectory = Directory.CreateTempSubdirectory();
        var configFilePath = Path.Combine(tempDirectory.FullName, Path.GetRandomFileName());
        var configJson = new JsonObject
        {
            ["Logging"] = new JsonObject
            {
                ["LogLevel"] = new JsonObject
                {
                    ["Default"] = nameof(LogLevel.Trace),
                    ["Grpc"] = nameof(LogLevel.Trace),
                    ["Microsoft.Hosting.Lifetime"] = nameof(LogLevel.Trace)
                }
            }
        };
        await File.WriteAllTextAsync(configFilePath, configJson.ToString()).DefaultTimeout();

        try
        {
            // Arrange & Act
            await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
                additionalConfiguration: data =>
                {
                    data[dashboardConfigFilePathNameKey] = configFilePath;
                },
                clearLogFilterRules: false);

            // Assert
            await app.StartAsync().DefaultTimeout();

            var options = app.Services.GetRequiredService<IOptions<LoggerFilterOptions>>();

            Assert.Single(options.Value.Rules, r => r.CategoryName is null && r.LogLevel == LogLevel.Trace);
            Assert.Single(options.Value.Rules, r => r.CategoryName == "Grpc" && r.LogLevel == LogLevel.Trace);
            Assert.Single(options.Value.Rules, r => r.CategoryName == "Microsoft.Hosting.Lifetime" && r.LogLevel == LogLevel.Trace);
        }
        finally
        {
            Directory.Delete(tempDirectory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task LogOutput_DynamicPort_PortResolvedInLogs()
    {
        // Arrange
        var testSink = new TestSink();
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper, testSink: testSink);

        // Act
        await app.StartAsync().DefaultTimeout();

        // Assert
        var l = testSink.Writes.Where(w => w.LoggerName == typeof(DashboardWebApplication).FullName && w.LogLevel >= LogLevel.Information).ToList();
        Assert.Collection(l,
            w =>
            {
                Assert.Equal("Aspire dashboard version: {Version}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
            },
            w =>
            {
                Assert.Equal("Now listening on: {DashboardUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "DashboardUri")!);
                Assert.NotEqual(0, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP/gRPC listening on: {OtlpEndpointUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "OtlpEndpointUri")!);
                Assert.NotEqual(0, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP/HTTP listening on: {OtlpEndpointUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "OtlpEndpointUri")!);
                Assert.NotEqual(0, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP server is unsecured. Untrusted apps can send telemetry to the dashboard. For more information, visit https://go.microsoft.com/fwlink/?linkid=2267030", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
                Assert.Equal(LogLevel.Warning, w.LogLevel);
            },
            w =>
            {
                Assert.Equal("Dashboard API is unsecured. Untrusted apps can access sensitive telemetry data.", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
                Assert.Equal(LogLevel.Warning, w.LogLevel);
            },
            w =>
            {
                Assert.StartsWith("Aspire Dashboard", (string)LogTestHelpers.GetValue(w, "{OriginalFormat}")!);
            });
    }

    [Fact]
    public async Task LogOutput_NoOtlpEndpoints_NoOtlpLogs()
    {
        // Arrange
        var testSink = new TestSink();
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper, 
            additionalConfiguration: data =>
            {
                data.Remove(DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey);
                data.Remove(DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey);
            },
            testSink: testSink);

        // Act
        await app.StartAsync().DefaultTimeout();

        // Assert
        var l = testSink.Writes.Where(w => w.LoggerName == typeof(DashboardWebApplication).FullName && w.LogLevel >= LogLevel.Information).ToList();
        
        // Should have version, frontend, and API warning logs, but no OTLP logs
        Assert.Collection(l,
            w =>
            {
                Assert.Equal("Aspire dashboard version: {Version}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
            },
            w =>
            {
                Assert.Equal("Now listening on: {DashboardUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
            },
            w =>
            {
                Assert.Equal("Dashboard API is unsecured. Untrusted apps can access sensitive telemetry data.", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
                Assert.Equal(LogLevel.Warning, w.LogLevel);
            },
            w =>
            {
                Assert.StartsWith("Aspire Dashboard", (string)LogTestHelpers.GetValue(w, "{OriginalFormat}")!);
            });
    }

    [Theory]
    [InlineData("Dashboard:Api:Enabled", null, HttpStatusCode.OK, true)]
    [InlineData("Dashboard:Api:Enabled", true, HttpStatusCode.OK, true)]
    [InlineData("Dashboard:Api:Enabled", false, HttpStatusCode.NotFound, false)]
    [InlineData("Dashboard:Api:Disabled", null, HttpStatusCode.OK, true)]
    [InlineData("Dashboard:Api:Disabled", true, HttpStatusCode.NotFound, false)]
    [InlineData("Dashboard:Api:Disabled", false, HttpStatusCode.OK, true)]
    public async Task ApiEnabledDisabled_ReturnsExpectedStatusAndWarning(string configKey, bool? value, HttpStatusCode expectedStatusCode, bool expectWarning)
    {
        const string ApiUnsecuredWarning = "Dashboard API is unsecured. Untrusted apps can access sensitive telemetry data.";

        // Arrange
        var testSink = new TestSink();
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: config =>
            {
                if (value is not null)
                {
                    config[configKey] = value.Value.ToString();
                }
                else
                {
                    config.Remove(configKey);
                }
            },
            testSink: testSink);
        await app.StartAsync().DefaultTimeout();

        using var httpClient = IntegrationTestHelpers.CreateHttpClient($"http://{app.FrontendSingleEndPointAccessor().EndPoint}");

        // Act
        var response = await httpClient.GetAsync("/api/telemetry/spans").DefaultTimeout();

        // Assert
        Assert.Equal(expectedStatusCode, response.StatusCode);

        var warnings = testSink.Writes
            .Where(w => w.LoggerName == typeof(DashboardWebApplication).FullName && w.LogLevel >= LogLevel.Warning)
            .ToList();

        if (expectWarning)
        {
            Assert.Contains(warnings, w => LogTestHelpers.GetValue(w, "{OriginalFormat}")?.ToString() == ApiUnsecuredWarning);
        }
        else
        {
            Assert.DoesNotContain(warnings, w => LogTestHelpers.GetValue(w, "{OriginalFormat}")?.ToString() == ApiUnsecuredWarning);
        }
    }

    [Fact]
    public async Task LogOutput_LocalhostAddress_LocalhostInLogOutput()
    {
        // Arrange
        var testSink = new TestSink();
        var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(testOutputHelper, testSink);

        DashboardWebApplication? app = null;

        int? frontendPort1 = null;
        int? frontendPort2 = null;
        int? otlpGrpcPort = null;
        int? otlpHttpPort = null;
        try
        {
            await ServerRetryHelper.BindPortsWithRetry(async ports =>
            {
                frontendPort1 = ports[0];
                frontendPort2 = ports[1];
                otlpGrpcPort = ports[2];
                otlpHttpPort = ports[3];

                // Reset sink writes. Required to clear out data from a previous failed retry.
                // The following cast relies on the internal implementation detail that TestSink.Writes is a ConcurrentQueue<WriteContext>.
                // If the implementation of TestSink changes, this may break. There is no public API to clear the writes.
                var writes = (ConcurrentQueue<Microsoft.Extensions.Logging.Testing.WriteContext>)testSink.Writes;
                writes.Clear();

                app = IntegrationTestHelpers.CreateDashboardWebApplication(loggerFactory,
                    additionalConfiguration: data =>
                    {
                        data[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = $"https://localhost:{frontendPort1};http://localhost:{frontendPort2}";
                        data[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = $"http://localhost:{otlpGrpcPort}";
                        data[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = $"http://localhost:{otlpHttpPort}";
                    });

                // Act
                await app.StartAsync().DefaultTimeout();
            }, loggerFactory.CreateLogger(GetType()), portCount: 4);
        }
        finally
        {
            if (app is not null)
            {
                await app.DisposeAsync().DefaultTimeout();
            }
        }

        // Assert
        var l = testSink.Writes.Where(w => w.LoggerName == typeof(DashboardWebApplication).FullName && w.LogLevel >= LogLevel.Information).ToList();
        Assert.Collection(l,
            w =>
            {
                Assert.Equal("Aspire dashboard version: {Version}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
            },
            w =>
            {
                Assert.Equal("Now listening on: {DashboardUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "DashboardUri")!);
                Assert.Equal("https", uri.Scheme);
                Assert.Equal("localhost", uri.Host);
                Assert.Equal(frontendPort1, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP/gRPC listening on: {OtlpEndpointUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "OtlpEndpointUri")!);
                Assert.Equal(otlpGrpcPort, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP/HTTP listening on: {OtlpEndpointUri}", LogTestHelpers.GetValue(w, "{OriginalFormat}"));

                var uri = new Uri((string)LogTestHelpers.GetValue(w, "OtlpEndpointUri")!);
                Assert.Equal(otlpHttpPort, uri.Port);
            },
            w =>
            {
                Assert.Equal("OTLP server is unsecured. Untrusted apps can send telemetry to the dashboard. For more information, visit https://go.microsoft.com/fwlink/?linkid=2267030", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
                Assert.Equal(LogLevel.Warning, w.LogLevel);
            },
            w =>
            {
                Assert.Equal("Dashboard API is unsecured. Untrusted apps can access sensitive telemetry data.", LogTestHelpers.GetValue(w, "{OriginalFormat}"));
                Assert.Equal(LogLevel.Warning, w.LogLevel);
            },
            w =>
            {
                Assert.StartsWith("Aspire Dashboard", (string)LogTestHelpers.GetValue(w, "{OriginalFormat}")!);
            });
    }

    [Fact]
    public async Task Configuration_NoOtlpEndpoints_Success()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                // Remove OTLP endpoints - dashboard should work without them
                data.Remove(DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey);
                data.Remove(DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey);
            });

        // Assert
        await app.StartAsync().DefaultTimeout();
        
        // Dashboard should start successfully without OTLP endpoints
        Assert.Empty(app.ValidationFailures);
        
        // Verify frontend is accessible
        Assert.NotEmpty(app.FrontendEndPointsAccessor);
    }

    [Fact]
    public async Task EndPointAccessors_AppStarted_BrowserGet_Success()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);

        // Act
        await app.StartAsync().DefaultTimeout();

        using var client = new HttpClient { BaseAddress = new Uri($"http://{app.FrontendSingleEndPointAccessor().EndPoint}") };

        // Act
        var response = await client.GetAsync("/").DefaultTimeout();

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.All(response.Headers.GetValues(HeaderNames.ContentSecurityPolicy), Assert.NotEmpty);
    }

    [Fact]
    public async Task Configuration_CorsNoOtlpHttpEndpoint_Error()
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data.Remove(DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey);
                data[DashboardConfigNames.DashboardOtlpCorsAllowedOriginsKeyName.ConfigKey] = "https://localhost:666";
            });

        // Assert
        Assert.Collection(app.ValidationFailures,
            s => Assert.Contains(DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey, s));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configuration_ForwardedHeaders_OverrideDefaults(bool enableForwardedHeaders)
    {
        // Forwarded values we try to inject.
        const string forwardedHost = "example.com";
        const string forwardedProto = "https";

        var (capturedHost, capturedProto, endpointString) =
            await ExecuteForwardedHeadersScenarioAsync(enableForwardedHeaders, forwardedHost, forwardedProto);

        if (enableForwardedHeaders)
        {
            Assert.Equal(forwardedHost, capturedHost);
            Assert.Equal(forwardedProto, capturedProto);
        }
        else
        {
            // Expect original endpoint host:port and original scheme (http) when disabled.
            Assert.Equal(endpointString, capturedHost);
            Assert.Equal("http", capturedProto);
        }
    }

    private async Task<(string? Host, string? Proto, string EndpointString)> ExecuteForwardedHeadersScenarioAsync(
        bool enable,
        string forwardedHost,
        string forwardedProto)
    {
        var filter = new HostAndProtocolLoggerFilter();
        var value = enable ? bool.TrueString : bool.FalseString;
        var key = DashboardConfigNames.ForwardedHeaders.ConfigKey;
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                // Explicitly set in config too (mirrors production precedence expectations).
                data[key] = value;
            },
            preConfigureBuilder: builder =>
            {
                builder.Services.TryAddEnumerable(
                    ServiceDescriptor.Transient<IStartupFilter, HostAndProtocolLoggerFilter>(_ => filter));
            },
            clearLogFilterRules: false);

        await app.StartAsync().DefaultTimeout();

        var endpoint = app.FrontendSingleEndPointAccessor().EndPoint; // IPEndPoint
        var endpointString = endpoint.ToString(); // "host:port"

        using var client = new HttpClient { BaseAddress = new Uri($"http://{endpointString}") };
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-Host", forwardedHost);
        request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        var response = await client.SendAsync(request).DefaultTimeout();
        response.EnsureSuccessStatusCode();

        return (filter.Host, filter.Proto, endpointString);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Configuration_DisableResourceGraph_EnsureValueSetOnOptions(bool? value)
    {
        // Arrange & Act
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.UIDisableResourceGraphName.ConfigKey] = value?.ToString().ToLower();
            });

        // Assert
        Assert.Equal(value, app.DashboardOptionsMonitor.CurrentValue.UI.DisableResourceGraph);
    }
    [Fact]
    public async Task ServiceProvider_AppCreated_LoggerProvidersRegistered()
    {
        // Arrange
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);

        // Act
        var loggerProviders = app.Services.GetServices<ILoggerProvider>();
        var loggerProviderTypes = loggerProviders.Select(p => p.GetType()).ToList();

        // Assert
        Assert.Contains(typeof(TelemetryLoggerProvider), loggerProviderTypes);
        Assert.Contains(typeof(ConsoleLoggerProvider), loggerProviderTypes);
    }

    [Fact]
    public async Task Startup_InitializesProductTelemetryManagerAndShutdownCompletes()
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);
        var manager = app.Services.GetRequiredService<DashboardTelemetryManager>();
        var telemetry = app.Services.GetRequiredService<DashboardTelemetryService>();
        Assert.False(manager.IsInitialized);
        Assert.False(telemetry.IsTelemetryEnabled);

        await app.StartAsync().DefaultTimeout();

        Assert.True(manager.IsInitialized);
        Assert.False(telemetry.IsTelemetryEnabled);

        await app.StopAsync().DefaultTimeout();

        Assert.False(manager.IsInitialized);
        Assert.Throws<ObjectDisposedException>(manager.Initialize);
    }

    [Fact]
    public async Task SettingsRepository_TwoDashboardPortsSharePreferencesForTheSameApplication()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        await using var first = CreateDashboard("test");
        await using var second = CreateDashboard("test");
        await using var otherApplication = CreateDashboard("other");
        await using var container = CreateDashboard("test", isContainer: true);

        await first.StartAsync();
        await second.StartAsync();
        Assert.NotEqual(first.FrontendSingleEndPointAccessor().EndPoint.Port, second.FrontendSingleEndPointAccessor().EndPoint.Port);

        const string key = "test-preference";
        Assert.True(await first.Services.GetRequiredService<IDashboardSettingsRepository>().SetUnprotectedAsync(key, "saved"));
        Assert.Equal("saved", (await second.Services.GetRequiredService<IDashboardSettingsRepository>().GetUnprotectedAsync<string>(key)).Value);
        Assert.False((await otherApplication.Services.GetRequiredService<IDashboardSettingsRepository>().GetUnprotectedAsync<string>(key)).Success);
        Assert.False(File.Exists(FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "other")));

        using var scope = container.Services.CreateScope();
        Assert.IsType<BrowserDashboardSettingsRepository>(scope.ServiceProvider.GetRequiredService<IDashboardSettingsRepository>());

        DashboardWebApplication CreateDashboard(string applicationName, bool isContainer = false) => new(preConfigureBuilder: builder =>
        {
            RemoveEnvironmentVariableSources(builder);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KnownConfigNames.AspireHome] = workspace.Path,
                [KnownConfigNames.DotnetRunningInContainer] = isContainer ? "true" : "false",
                [KnownConfigNames.DashboardTelemetryOptOut] = "true",
                [DashboardConfigNames.DashboardApplicationName.ConfigKey] = applicationName,
                [DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "http://127.0.0.1:0",
                [DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey] = nameof(FrontendAuthMode.Unsecured),
            });
        });
    }

    [Fact]
    public async Task Run_AddressAlreadyInUse_ReturnsExitCodeAddressInUse()
    {
        // Bind a port so the dashboard can't use it.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        const string applicationName = "Failed startup";
        var runsDirectory = DashboardRunStore.GetRunsDirectory(workspace.Path);

        int exitCode;
        await using (var app = new DashboardWebApplication(preConfigureBuilder: builder =>
        {
            RemoveEnvironmentVariableSources(builder);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = $"http://127.0.0.1:{port}",
                [DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = "http://127.0.0.1:0",
                [DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0",
                [DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = nameof(OtlpAuthMode.Unsecured),
                [DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey] = nameof(FrontendAuthMode.Unsecured),
                [DashboardConfigNames.DashboardApplicationName.ConfigKey] = applicationName,
                [DashboardConfigNames.DashboardDataDirectoryName.ConfigKey] = workspace.Path,
                [DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = nameof(DashboardPersistenceMode.Run),
            });
        }))
        {
            exitCode = app.Run();

            Assert.Empty(Directory.GetFiles(runsDirectory, "run.json", SearchOption.AllDirectories));
        }

        Assert.Equal(DashboardWebApplication.ExitCodeAddressInUse, exitCode);
        Assert.Empty(Directory.GetDirectories(runsDirectory));
    }

    [Theory]
    [InlineData(KnownDashboardLaunchContexts.AppHost)]
    [InlineData(KnownDashboardLaunchContexts.Cli)]
    public async Task Startup_LauncherEnvironmentVariable_RecordsLaunchContext(string launchContext)
    {
        using var fixture = new DashboardTelemetryFixture();
        // Use the launchers' shared key with the real environment provider. A unique
        // prefix isolates the variable without changing its configuration binding.
        var prefix = $"DashboardStartupTest_{Guid.NewGuid():N}_";
        var variableName = prefix + DashboardConfigNames.DashboardLaunchContextName.EnvVarName;
        Environment.SetEnvironmentVariable(variableName, launchContext);
        try
        {
            await using var app = new DashboardWebApplication(preConfigureBuilder: builder =>
            {
                RemoveEnvironmentVariableSources(builder);
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [KnownConfigNames.DashboardTelemetryOptOut] = "true",
                    [DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "http://127.0.0.1:0",
                    [DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = "http://127.0.0.1:0",
                    [DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = nameof(OtlpAuthMode.Unsecured),
                    [DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey] = nameof(FrontendAuthMode.Unsecured)
                });
                builder.Configuration.AddEnvironmentVariables(prefix);
                builder.Services.AddSingleton(fixture.Telemetry);
            });

            await app.StartAsync().DefaultTimeout();
            await app.StopAsync().DefaultTimeout();

            Assert.True(fixture.LogChannel.Reader.TryRead(out var log));
            Assert.Equal(TelemetryEventKeys.Startup, log.Message);
            var attributes = log.Attributes.ToDictionary(p => p.Key, p => p.Value);
            Assert.Equal(launchContext, attributes[TelemetryPropertyKeys.StartupLaunchContext]);
            Assert.Equal(true, attributes[TelemetryPropertyKeys.StartupSuccess]);
            Assert.Equal(launchContext, app.DashboardOptionsMonitor.CurrentValue.LaunchContext);
            Assert.False(fixture.LogChannel.Reader.TryPeek(out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, null);
        }
    }

    [Theory]
    [InlineData(true, DashboardPersistenceMode.Run, "run", null)]
    [InlineData(false, DashboardPersistenceMode.Resume, "resume", null)]
    [InlineData(false, (DashboardPersistenceMode)999, "unknown", null)]
    [InlineData(false, DashboardPersistenceMode.None, "unknown", "invalid")]
    [InlineData(false, DashboardPersistenceMode.None, "unknown", "999")]
    [InlineData(false, DashboardPersistenceMode.Resume, "unknown", "invalid")]
    [InlineData(true, DashboardPersistenceMode.Run, "resume", "ReSuMe")]
    public async Task Startup_RecordsLaunchContextAndPersistenceModeFromOptions(
        bool validOptions, DashboardPersistenceMode persistenceMode, string expectedPersistenceMode, string? environmentPersistenceMode)
    {
        using var fixture = new DashboardTelemetryFixture();
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(
            testOutputHelper,
            additionalConfiguration: data =>
            {
                data[DashboardConfigNames.DashboardLaunchContextName.ConfigKey] = " CLI ";
                data[DashboardConfigNames.DashboardPersistenceModeName.ConfigKey] = persistenceMode.ToString();
                data[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = environmentPersistenceMode;
                data[DashboardConfigNames.DashboardDataDirectoryName.ConfigKey] = workspace.Path;
                if (!validOptions && Enum.IsDefined(persistenceMode) && environmentPersistenceMode is null)
                {
                    data[DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = null;
                }
            },
            preConfigureBuilder: builder => builder.Services.AddSingleton(fixture.Telemetry));

        if (validOptions)
        {
            Assert.Equal(" CLI ", app.DashboardOptionsMonitor.CurrentValue.LaunchContext);
            await app.StartAsync().DefaultTimeout();
            await app.StopAsync().DefaultTimeout();
        }
        else
        {
            var exception = Assert.Throws<OptionsValidationException>(() => app.DashboardOptionsMonitor.CurrentValue);
            if (environmentPersistenceMode is not null || !Enum.IsDefined(persistenceMode))
            {
                var invalidPersistenceMode = environmentPersistenceMode ?? persistenceMode.ToString();
                Assert.Equal(
                    $"Failed to parse dashboard persistence mode '{invalidPersistenceMode}'. Possible values: None, Run, Resume.",
                    Assert.Single(exception.Failures));
            }

            var exitCode = await app.RunAsync(CancellationToken.None).DefaultTimeout();
            Assert.Equal(DashboardWebApplication.ExitCodeValidationFailure, exitCode);
        }

        Assert.True(fixture.LogChannel.Reader.TryRead(out var log));
        Assert.Equal(TelemetryEventKeys.Startup, log.Message);
        var attributes = log.Attributes.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(KnownDashboardLaunchContexts.Cli, attributes[TelemetryPropertyKeys.StartupLaunchContext]);
        Assert.Equal(expectedPersistenceMode, attributes[TelemetryPropertyKeys.StartupPersistenceMode]);
        Assert.Equal("local",
            Assert.IsType<string>(attributes[TelemetryPropertyKeys.DeploymentEnvironmentName]));
        Assert.Equal(OperatingSystemTelemetry.GetOsName(), attributes[TelemetryPropertyKeys.OsName]);
        Assert.Equal(OperatingSystemTelemetry.GetOsType(), attributes[TelemetryPropertyKeys.OsType]);
        Assert.Equal(Environment.OSVersion.Version.ToString(), attributes[TelemetryPropertyKeys.OsVersion]);
        Assert.Equal(validOptions, attributes[TelemetryPropertyKeys.StartupSuccess]);
        if (!validOptions)
        {
            Assert.Equal(KnownDashboardStartupFailureReasons.ConfigurationValidation, attributes[TelemetryPropertyKeys.ErrorType]);
        }
        Assert.False(fixture.LogChannel.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Run_ValidationFailure_ReturnsExitCodeValidationFailure()
    {
        // Omit required configuration so the dashboard fails validation.
        await using var app = new DashboardWebApplication(preConfigureBuilder: builder =>
        {
            RemoveEnvironmentVariableSources(builder);
            // No frontend URL or auth mode configured — validation will fail.
        });

        var exitCode = app.Run();

        Assert.Equal(DashboardWebApplication.ExitCodeValidationFailure, exitCode);
    }

    [Theory]
    [InlineData("Browsr")]
    [InlineData("1")]
    [InlineData("File, Browser")]
    public async Task Run_InvalidSettingsStorage_ReportsAllowedValues(string settingsStorage)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper,
            additionalConfiguration: data => data["Dashboard:UI:SettingsStorage"] = settingsStorage);

        const string expectedError = "Dashboard:UI:SettingsStorage must be File or Browser.";
        Assert.Equal(expectedError, Assert.Single(app.ValidationFailures));
        var exception = Assert.Throws<OptionsValidationException>(() => app.DashboardOptionsMonitor.CurrentValue);
        Assert.Equal(expectedError, Assert.Single(exception.Failures));
        Assert.Equal(DashboardWebApplication.ExitCodeValidationFailure, app.Run());
    }

    [Fact]
    public void GetStartupFailureReason_CanceledStartup_ReturnsCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var reason = DashboardWebApplication.GetStartupFailureReason(
            new OperationCanceledException(cts.Token),
            cts.Token);

        Assert.Equal(KnownDashboardStartupFailureReasons.Canceled, reason);
    }

    private static void RemoveEnvironmentVariableSources(WebApplicationBuilder builder)
    {
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        foreach (var item in sources.ToList())
        {
            if (item is EnvironmentVariablesConfigurationSource)
            {
                sources.Remove(item);
            }
        }
    }

    private static void AssertDynamicIPEndpoint(Func<ResolvedEndpointInfo> endPointAccessor)
    {
        // Check that the specified dynamic port of 0 is overridden with the actual port number.
        var ipEndPoint = endPointAccessor().EndPoint;
        Assert.NotEqual(0, ipEndPoint.Port);
    }

    private static async Task<string> CreateBrowserTokenConfigFileAsync(DirectoryInfo fileConfigDirectory, string browserToken)
    {
        var browserTokenConfigFile = Path.Combine(fileConfigDirectory.FullName, DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName);
        await File.WriteAllTextAsync(browserTokenConfigFile, browserToken);

        return browserTokenConfigFile;
    }

    public sealed class HostAndProtocolLoggerFilter : IStartupFilter
    {
        public string? Host { get; private set; }
        public string? Proto { get; private set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (ctx, nxt) =>
                {
                    await nxt();
                    Host = ctx.Request.Host.Value;
                    Proto = ctx.Request.Scheme;
                });

                next(app);
            };
        }
    }
}
