// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.DotNet;
using Aspire.Cli.Layout;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Commands;

public class HistoricalTelemetryTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("logs --run-id before --follow")]
    [InlineData("otel logs --run-id before --follow")]
    [InlineData("otel spans --run-id before --follow")]
    public async Task RunIdWithFollowFailsBeforeDiscovery(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options => options.InteractionServiceFactory = _ => interaction);
        using var provider = services.BuildServiceProvider();
        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(commandLine).InvokeAsync();
        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Contains("historical_streaming_not_supported", string.Join("\n", interaction.DisplayedErrors));
    }

    [Theory]
    [InlineData("logs")]
    [InlineData("otel logs")]
    [InlineData("otel traces")]
    [InlineData("otel spans")]
    public async Task HistoricalDiagnosticsRejectInvalidId(string command)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options => options.InteractionServiceFactory = _ => interaction);
        using var provider = services.BuildServiceProvider();
        var root = provider.GetRequiredService<RootCommand>();
        Assert.Equal(CliExitCodes.InvalidCommand, await root.Parse($"{command} --run-id ../escape").InvokeAsync());
        Assert.Contains("invalid_run_id", string.Join("\n", interaction.DisplayedErrors));
    }

    [Theory]
    [InlineData("otel logs")]
    [InlineData("otel traces")]
    [InlineData("otel spans")]
    public async Task HistoricalTelemetryRejectsConflictingRoot(string command)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var root = provider.GetRequiredService<RootCommand>();

        Assert.Equal(CliExitCodes.InvalidCommand,
            await root.Parse($"{command} --run-id before --dashboard-url http://localhost:18888 --apphost apphost.cs").InvokeAsync());
    }

    [Theory]
    [InlineData("--tail", 2, "", 1)]
    [InlineData("--head", 2, "&fromStart=true", 1)]
    [InlineData(null, int.MaxValue, "", 300)]
    public async Task HistoricalConsoleLogsResolveLocalRunAndUseDiscoveredCredentials(
        string? limitOption, int expectedLimit, string directionQuery, int lineCount)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        const string relativeRoot = "retained-data";
        var root = Path.Combine(workspace.WorkspaceRoot.FullName, relativeRoot);
        WriteRun(root, "before", null);
        var interaction = new TestInteractionService();
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("historical", new TestAppHostAuxiliaryBackchannel
        {
            DashboardInfoResponse = new GetDashboardInfoResponse
            {
                ApiBaseUrl = "http://localhost:18888",
                ApiToken = "discovered-key",
                DashboardUrls = ["http://localhost:18888"],
                DataDirectory = root
            }
        });
        var contents = Enumerable.Range(1, lineCount).Select(i => $"captured {i}").ToArray();
        var consoleLogs = JsonSerializer.Serialize(new
        {
            logs = contents.Select(content => new { resourceName = "api", content, isError = false })
        });
        var requests = new List<string>();
        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.Equal("discovered-key", Assert.Single(request.Headers.GetValues("X-API-Key")));
            requests.Add(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath switch
                {
                    "/api/telemetry/runs/before" => """{"runId":"before"}""",
                    "/api/telemetry/console-logs" => consoleLogs,
                    _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
                }, Encoding.UTF8, "application/json")
            };
        });
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        services.AddSingleton<IEnvironment>(new TestEnvironment(new Dictionary<string, string?>
        {
            [DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = relativeRoot
        }));
        services.AddSingleton<IHttpClientFactory>(new MockHttpClientFactory(handler));
        using var provider = services.BuildServiceProvider();
        var arguments = new List<string> { "logs", "api", "--run-id", "before", "--format", "json" };
        if (limitOption is not null)
        {
            arguments.AddRange([limitOption, "2"]);
        }
        var result = provider.GetRequiredService<RootCommand>().Parse(arguments.ToArray());

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync());
        Assert.Equal(new[]
        {
            "/api/telemetry/runs/before",
            $"/api/telemetry/console-logs?resource=api&limit={expectedLimit}&includeHidden=true{directionQuery}&runId=before"
        }, requests);
        var output = JsonSerializer.Deserialize(Assert.Single(interaction.DisplayedRawText).Text, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(output);
        Assert.Equal(contents, output.Logs.Select(line => line.Content));
        Assert.All(output.Logs, line =>
        {
            Assert.Equal("api", line.ResourceName);
            Assert.False(line.IsError);
        });
    }

    [Fact]
    public async Task HistoricalCommandsMatchCanonicalAndLiteralAppHostPaths()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.CreateDirectory("retained-data").FullName;
        var appHostDirectory = workspace.CreateDirectory("app");
        var linkDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "app-alias");
        var appHostPath = Path.Combine(appHostDirectory.FullName, "apphost.cs");
        await File.WriteAllTextAsync(appHostPath, "");
        TestSymlinkHelper.TryCreateSymlink(linkDirectory, appHostDirectory.FullName);
        var aliasPath = Path.Combine(linkDirectory, "apphost.cs");
        WriteRun(root, "before", PathNormalizer.ResolveToFilesystemPath(appHostPath));
        WriteRun(root, "legacy", aliasPath);
        WriteRun(root, "unrelated", Path.Combine(workspace.WorkspaceRoot.FullName, "other", "apphost.cs"));

        var interaction = new TestInteractionService();
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("historical", new TestAppHostAuxiliaryBackchannel
        {
            DashboardInfoResponse = new GetDashboardInfoResponse
            {
                ApiBaseUrl = "http://localhost:18888",
                ApiToken = "key",
                DashboardUrls = ["http://localhost:18888"],
                DataDirectory = root
            }
        });
        using var handler = new MockHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath switch
            {
                "/api/telemetry/runs/before" => """{"runId":"before"}""",
                "/api/telemetry/console-logs" => """{"logs":[{"resourceName":"api","content":"captured","isError":false}]}""",
                _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
            }, Encoding.UTF8, "application/json")
        });
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        services.AddSingleton<IEnvironment>(DataDirectoryEnvironment(root));
        services.AddSingleton<IHttpClientFactory>(new MockHttpClientFactory(handler));
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var catalog = command.Parse(["runs", "--apphost", aliasPath, "--format", "json"]);
        Assert.Equal(CliExitCodes.Success, await catalog.InvokeAsync().DefaultTimeout());
        var runs = JsonSerializer.Deserialize(Assert.Single(interaction.DisplayedRawText).Text, RunsCommandJsonContext.Default.DashboardRunInfoArray);
        Assert.Equal(["before", "legacy"], runs!.Select(r => r.RunId));

        interaction.DisplayedRawText.Clear();
        var logs = command.Parse(["logs", "--run-id", "before", "--apphost", aliasPath, "--format", "json"]);
        Assert.Equal(CliExitCodes.Success, await logs.InvokeAsync().DefaultTimeout());
        var output = JsonSerializer.Deserialize(Assert.Single(interaction.DisplayedRawText).Text, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.Equal("captured", Assert.Single(output!.Logs).Content);
    }

    [Theory]
    [InlineData("resource_not_found", HttpStatusCode.NotFound)]
    [InlineData("trace_not_found", HttpStatusCode.NotFound)]
    [InlineData("run_not_found", HttpStatusCode.NotFound)]
    [InlineData("run_in_use", HttpStatusCode.Conflict)]
    [InlineData("run_schema_incompatible", HttpStatusCode.Conflict)]
    public async Task HistoricalProblemDetailsPreservesCode(string code, HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status)
        {
            Content = new StringContent($"{{\"code\":\"{code}\",\"detail\":\"untrusted secret\"}}", Encoding.UTF8, "application/problem+json")
        };
        var exception = await Assert.ThrowsAsync<HistoricalTelemetryException>(() =>
            DashboardHistoryResolver.EnsureResponseAsync(response, CancellationToken.None));
        Assert.Equal(code, exception.Code);
        Assert.Equal(status, exception.StatusCode);
        Assert.Equal($"Historical telemetry request failed [{code}].", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "text/html", "<html>old Dashboard</html>")]
    [InlineData(HttpStatusCode.NotFound, "text/plain", "not found")]
    public async Task HistoricalSupportRejectsLegacyFallback(HttpStatusCode status, string mediaType, string body)
    {
        using var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        var exception = await Assert.ThrowsAsync<HistoricalTelemetryException>(() =>
            DashboardHistoryResolver.EnsureResponseAsync(response, CancellationToken.None));
        Assert.Equal("run_history_not_supported", exception.Code);
    }

    [Fact]
    public async Task RunSelectionUsesQueryAndPreservesFiltersAndApiKey()
    {
        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.Equal("?resource=api&limit=9&runId=before", request.RequestUri!.Query);
            Assert.Equal("secret-key", Assert.Single(request.Headers.GetValues("X-API-Key")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        using var client = TelemetryCommandHelpers.CreateApiClient(new MockHttpClientFactory(handler), "secret-key", "before");
        using var response = await client.GetAsync("http://localhost:18888/api/telemetry/logs?resource=api&limit=9");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ConsoleSnapshotPreservesCapturedSubsetAndTimestampPrecision()
    {
        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.Equal("/api/telemetry/console-logs", request.RequestUri!.AbsolutePath);
            Assert.Equal("?resource=api&search=error%20message&limit=2&includeHidden=true&runId=before", request.RequestUri.Query);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"logs":[{"resourceName":"api","timestamp":"2026-10-12T04:13:14.628123456Z","content":"captured","isError":true}]}
                    """, Encoding.UTF8, "application/json")
            };
        });
        using var client = TelemetryCommandHelpers.CreateApiClient(new MockHttpClientFactory(handler), "key", "before");
        var snapshot = await ConsoleLogSnapshotHelper.QueryAsync(client, "http://localhost:18888", "api", "error message", 2, true, fromStart: false, CancellationToken.None);
        var line = Assert.Single(snapshot.Logs);
        Assert.Equal("2026-10-12T04:13:14.628123456Z", line.Timestamp);
        Assert.Equal("captured", line.Content);
        Assert.True(line.IsError);
        Assert.Equal("api", ConsoleLogSnapshotHelper.ToLogEntry(line).ResourcePrefix);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoricalResolutionUsesMatchingRootOutsideSelectedWorkspace(bool firstAppHostDoesNotReply)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;
        WriteRun(root, "before", null);
        var monitor = new TestAuxiliaryBackchannelMonitor { SelectedAppHostPath = Path.Combine(root, "unrelated.csproj") };
        var dashboardInfo = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:18888",
            ApiToken = "key",
            DashboardUrls = ["http://localhost:18888"],
            DataDirectory = root,
            RunId = "another-active-run"
        };
        var pendingReply = new TaskCompletionSource<GetDashboardInfoResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCount = 0;
        for (var i = 0; i < (firstAppHostDoesNotReply ? 2 : 1); i++)
        {
            monitor.AddConnection($"historical-{i}", new TestAppHostAuxiliaryBackchannel
            {
                IsInScope = false,
                // The first RPC can ignore cancellation, regardless of the monitor's enumeration order.
                GetDashboardInfoV2Handler = _ => ++probeCount == 1 && firstAppHostDoesNotReply
                    ? pendingReply.Task
                    : Task.FromResult<GetDashboardInfoResponse?>(dashboardInfo)
            });
        }
        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.Equal("/api/telemetry/runs/before", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"runId":"before"}""", Encoding.UTF8, "application/json")
            };
        });
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var resolver = new DashboardHistoryResolver(monitor, provider.GetRequiredService<DashboardHistoryReaderLauncher>(),
            new MockHttpClientFactory(handler), DataDirectoryEnvironment(root), NullLogger<DashboardHistoryResolver>.Instance);
        await using var session = await resolver.ResolveAsync("before", null, workspace.WorkspaceRoot.FullName, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(firstAppHostDoesNotReply ? 2 : 1, probeCount);
        Assert.Equal("before", session.RunId);
        Assert.Equal("http://localhost:18888", session.BaseUrl);
        // This Dashboard is live on another run, so its UI links would open that run's data.
        Assert.Null(session.DisplayUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(null)]
    public async Task HistoricalResolutionTriesOwnerBeforeOtherDashboards(HttpStatusCode? ownerStatusCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;
        WriteRun(root, "before", null);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var peer = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:18888",
            ApiToken = "peer-key",
            DashboardUrls = ["http://localhost:18888"],
            DataDirectory = root,
            RunId = "another-active-run"
        };
        var owner = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:28888",
            ApiToken = "owner-key",
            DashboardUrls = ["http://localhost:28888"],
            DataDirectory = root,
            RunId = "BEFORE"
        };
        var lookups = 0;
        for (var i = 0; i < 2; i++)
        {
            monitor.AddConnection($"historical-{i}", new TestAppHostAuxiliaryBackchannel
            {
                // Return the peer first regardless of the monitor's enumeration order.
                GetDashboardInfoV2Handler = _ => Task.FromResult<GetDashboardInfoResponse?>(Interlocked.Increment(ref lookups) == 1 ? peer : owner)
            });
        }

        var requestedPorts = new List<int>();
        using var handler = new MockHttpMessageHandler(request =>
        {
            Assert.Equal("/api/telemetry/runs/before", request.RequestUri!.AbsolutePath);
            var port = request.RequestUri.Port;
            requestedPorts.Add(port);
            if (port == 28888 && ownerStatusCode is not HttpStatusCode.OK)
            {
                return ownerStatusCode is { } status
                    ? new HttpResponseMessage(status)
                    : throw new HttpRequestException(HttpRequestError.ConnectionError, "Dashboard is unreachable.");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"runId":"before"}""", Encoding.UTF8, "application/json")
            };
        });
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var resolver = new DashboardHistoryResolver(monitor, provider.GetRequiredService<DashboardHistoryReaderLauncher>(),
            new MockHttpClientFactory(handler), DataDirectoryEnvironment(root), NullLogger<DashboardHistoryResolver>.Instance);
        var cancellationToken = TestContext.Current.CancellationToken;
        if (ownerStatusCode is HttpStatusCode.Unauthorized)
        {
            var exception = await Assert.ThrowsAsync<HttpRequestException>(() => resolver.ResolveAsync("before", null, root, cancellationToken));
            Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        }
        else
        {
            await using var session = await resolver.ResolveAsync("before", null, root, cancellationToken);
            Assert.Equal(ownerStatusCode is null ? peer.ApiBaseUrl : owner.ApiBaseUrl, session.BaseUrl);
            Assert.Equal(ownerStatusCode is null ? null : owner.ApiBaseUrl, session.DisplayUrl);
            Assert.Equal("before", session.RunId);
        }
        Assert.Equal(ownerStatusCode is null ? [28888, 18888] : new[] { 28888 }, requestedPorts);
    }

    [Fact]
    public async Task HistoricalResolutionUsesUnsecuredOwnerDashboard()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot.FullName;
        WriteRun(root, "before", null);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("unsecured", new TestAppHostAuxiliaryBackchannel
        {
            GetDashboardInfoV2Handler = _ => Task.FromResult<GetDashboardInfoResponse?>(new GetDashboardInfoResponse
            {
                ApiBaseUrl = "http://localhost:28888",
                ApiToken = null,
                DashboardUrls = ["http://localhost:28888"],
                DataDirectory = root,
                RunId = "before"
            })
        });
        var requests = 0;
        using var handler = new MockHttpMessageHandler(request =>
        {
            requests++;
            Assert.Equal("http://localhost:28888/api/telemetry/runs/before", request.RequestUri!.ToString());
            Assert.False(request.Headers.Contains(TelemetryCommandHelpers.ApiKeyHeaderName));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"runId":"before"}""", Encoding.UTF8, "application/json")
            };
        });
        var factory = new TestChildProcessFactory();
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var launcher = new DashboardHistoryReaderLauncher(new TestBundleService(true), new LayoutProcessRunner(factory));
        var resolver = new DashboardHistoryResolver(monitor, launcher,
            new MockHttpClientFactory(handler), DataDirectoryEnvironment(root), NullLogger<DashboardHistoryResolver>.Instance);

        await using var session = await resolver.ResolveAsync("before", null, root, TestContext.Current.CancellationToken);

        Assert.Equal("http://localhost:28888", session.BaseUrl);
        Assert.Null(session.ApiToken);
        Assert.Equal("before", session.RunId);
        Assert.Equal(1, requests);
        Assert.Empty(factory.CreatedExecutions);
    }

    [Fact]
    public async Task HistoricalResolutionMatchesOwnerThroughSymlinkedDataDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var realRoot = workspace.WorkspaceRoot.CreateSubdirectory("real").FullName;
        var linkedRoot = Path.Combine(workspace.WorkspaceRoot.FullName, "linked");
        // Falls back to a junction on Windows when symlink creation is not permitted; both are aliases the CLI must see through.
        ReparsePoint.CreateOrReplace(linkedRoot, realRoot);
        try
        {
            WriteRun(realRoot, "before", null);
            var monitor = new TestAuxiliaryBackchannelMonitor();
            // The AppHost reports the real directory while the CLI is configured through the alias.
            monitor.AddConnection("owner", new TestAppHostAuxiliaryBackchannel
            {
                GetDashboardInfoV2Handler = _ => Task.FromResult<GetDashboardInfoResponse?>(new GetDashboardInfoResponse
                {
                    ApiBaseUrl = "http://localhost:28888",
                    ApiToken = "owner-key",
                    DashboardUrls = ["http://localhost:28888"],
                    DataDirectory = realRoot,
                    RunId = "before"
                })
            });
            var requests = 0;
            using var handler = new MockHttpMessageHandler(request =>
            {
                requests++;
                Assert.Equal("http://localhost:28888/api/telemetry/runs/before", request.RequestUri!.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"runId":"before"}""", Encoding.UTF8, "application/json")
                };
            });
            var factory = new TestChildProcessFactory();
            var launcher = new DashboardHistoryReaderLauncher(new TestBundleService(true), new LayoutProcessRunner(factory));
            var resolver = new DashboardHistoryResolver(monitor, launcher,
                new MockHttpClientFactory(handler), DataDirectoryEnvironment(linkedRoot), NullLogger<DashboardHistoryResolver>.Instance);

            await using var session = await resolver.ResolveAsync("before", null, workspace.WorkspaceRoot.FullName, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("http://localhost:28888", session.BaseUrl);
            Assert.Equal("http://localhost:28888", session.DisplayUrl);
            Assert.Equal(1, requests);
            Assert.Empty(factory.CreatedExecutions);
        }
        finally
        {
            // Remove the link before workspace disposal so recursive deletion cannot traverse into the target.
            ReparsePoint.RemoveIfExists(linkedRoot);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReaderOwnsProcessOnSuccessCancellationAndEarlyExit(bool cancel, bool exitBeforeReady)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var cancellation = new CancellationTokenSource();
        TestChildProcess? execution = null;
        var factory = new TestChildProcessFactory
        {
            CreateExecutionWithFileNameCallback = (file, args, environment, directory, options) =>
            {
                Assert.Equal("http://127.0.0.1:0", environment!["ASPNETCORE_URLS"]);
                Assert.Equal(workspace.WorkspaceRoot.FullName, environment["ASPIRE_DASHBOARD_DATA_DIRECTORY"]);
                Assert.NotEmpty(environment[DashboardConfigNames.DashboardApiPrimaryApiKeyName.EnvVarName]);
                Assert.NotEmpty(environment[DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName]);
                Assert.Equal(new[]
                {
                    "ASPIRE_DASHBOARD_DATA_DIRECTORY",
                    "ASPNETCORE_URLS",
                    DashboardConfigNames.DashboardApiPrimaryApiKeyName.EnvVarName,
                    DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName
                }.Order(StringComparer.Ordinal), environment.Keys
                    .Where(name => name.StartsWith("ASPIRE_DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("LOGGING_", StringComparison.OrdinalIgnoreCase) ||
                        name == "ASPNETCORE_URLS")
                    .Order(StringComparer.Ordinal));
                Assert.Equal(DashboardHistoryReaderLauncher.IsReaderEnvironmentVariable, options.EnvironmentVariableFilter);
                Assert.True(options.KillOnParentExit);
                Assert.Equal(ChildProcessLifetime.OwnedTree, options.Lifetime);
                Assert.Empty(args);
                if (cancel)
                {
                    cancellation.Cancel();
                }
                else if (!exitBeforeReady)
                {
                    options.StandardOutputCallback?.Invoke("info: Aspire.Dashboard[0] Now listening on: http://127.0.0.1:43210");
                }
                return execution = new TestChildProcess(file, args, environment, options,
                    (_, _, _) => Task.FromResult((0, (string?)null)), () => 1);
            }
        };
        var launcher = CreateReaderLauncher(workspace, factory);
        var filesBefore = Directory.GetFileSystemEntries(workspace.WorkspaceRoot.FullName, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var startup = launcher.StartAsync(workspace.WorkspaceRoot.FullName, cancellation.Token);
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
        }
        else if (exitBeforeReady)
        {
            Assert.NotNull(execution);
            await execution.WaitForExitAsync(CancellationToken.None);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(Aspire.Cli.Resources.DashboardCommandStrings.DashboardExitedUnexpectedError, exception.Message);
        }
        else
        {
            var session = await startup.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("http://127.0.0.1:43210", session.BaseUrl);
            Assert.Null(session.DisplayUrl);
            await session.DisposeAsync();
            await session.DisposeAsync();
        }
        Assert.Equal(1, execution!.DisposeCount);
        Assert.Equal(filesBefore, Directory.GetFileSystemEntries(workspace.WorkspaceRoot.FullName, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData("OTLP/gRPC listening on: http://127.0.0.1:43211")]
    [InlineData("Now listening on: not-a-url")]
    [InlineData("Now listening on: http://127.0.0.1:0")]
    [InlineData("Now listening on: https://127.0.0.1:43211")]
    [InlineData("Now listening on: http://localhost:43211")]
    [InlineData("Now listening on: http://127.0.0.1:43211/path")]
    [InlineData("Now listening on: http://user@127.0.0.1:43211")]
    [InlineData("Now listening on: http://127.0.0.1:43211?secret=value")]
    [InlineData("Now listening on: http://127.0.0.1:43211#fragment")]
    public async Task ReaderUsesOnlyValidatedFrontendAnnouncementFromStdout(string ignoredLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var factory = new TestChildProcessFactory
        {
            CreateExecutionWithFileNameCallback = (file, args, environment, _, options) =>
            {
                options.StandardErrorCallback?.Invoke("Now listening on: http://127.0.0.1:43211");
                options.StandardOutputCallback?.Invoke(ignoredLine);
                options.StandardOutputCallback?.Invoke("  Now listening on: http://127.0.0.1:43210  ");
                return new TestChildProcess(file, args, environment, options,
                    (_, _, _) => Task.FromResult((0, (string?)null)), () => 1);
            }
        };
        var launcher = CreateReaderLauncher(workspace, factory);

        await using var session = await launcher.StartAsync(workspace.WorkspaceRoot.FullName, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("http://127.0.0.1:43210", session.BaseUrl);
    }

    [Theory]
    [InlineData("ASPIRE_DASHBOARD_FUTURE_SETTING", true)]
    [InlineData("DASHBOARD__FUTURE__SETTING", true)]
    [InlineData("DASHBOARD_FUTURE_SETTING", true)]
    [InlineData("ASPIRE_RESOURCE_SERVICE_FUTURE_SETTING", true)]
    [InlineData("ASPIRE_FUTURE_SETTING", true)]
    [InlineData("Logging__Console__FormatterName", true)]
    [InlineData("LOGGING_FUTURE_SETTING", true)]
    [InlineData("dashboard__api__disabled", true)]
    [InlineData("aspire_home", true)]
    [InlineData("logging__loglevel__default", true)]
    [InlineData("Dashboard:Future:Setting", true)]
    [InlineData("Logging:LogLevel:Default", true)]
    [InlineData("ASPNETCORE_Dashboard__Api__AuthMode", true)]
    [InlineData("DOTNET_Dashboard__Data__PersistenceMode", true)]
    [InlineData("ASPNETCORE_Dashboard:Api:AuthMode", true)]
    [InlineData("aspnetcore_aspire_dashboard_future_setting", true)]
    [InlineData("ASPNETCORE_DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS", true)]
    [InlineData("ASPNETCORE_Logging__LogLevel__Default", true)]
    [InlineData("DOTNET_Logging:LogLevel:Default", true)]
    [InlineData("dotnet_dashboard_unsecured_allow_anonymous", true)]
    [InlineData("DOTNET_DASHBOARD_CONFIG_FILE_PATH", true)]
    [InlineData("DOTNET_RESOURCE_SERVICE_FUTURE_SETTING", false)]
    [InlineData("DOTNET_ROOT", false)]
    [InlineData("PATH", false)]
    [InlineData("TEMP", false)]
    [InlineData("HOME", false)]
    [InlineData("ASPIRE_CLI_BUNDLE_LEASE_DIRECTORY", true)]
    [InlineData("ASPIRE_HOME", true)]
    [InlineData("Kestrel__Endpoints__Public__Url", true)]
    [InlineData("kestrel__endpoints__public__url", true)]
    [InlineData("Kestrel:Endpoints:Public:Url", true)]
    [InlineData("ASPNETCORE_Kestrel__Endpoints__Public__Url", true)]
    [InlineData("DOTNET_Kestrel__Endpoints__Public__Url", true)]
    [InlineData("KestrelFutureSetting", false)]
    [InlineData("ASPNETCORE_URLS", true)]
    [InlineData("aspnetcore_urls", true)]
    [InlineData("DOTNET_URLS", true)]
    [InlineData("URLS", true)]
    [InlineData("ASPNETCORE_HTTP_PORTS", true)]
    [InlineData("aspnetcore_https_ports", true)]
    [InlineData("ASPNETCORE_URLS_FUTURE", false)]
    [InlineData("AllowedHosts", true)]
    [InlineData("ASPNETCORE_AllowedHosts", true)]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", true)]
    [InlineData("OTEL_SERVICE_NAME", true)]
    [InlineData("ASPIRE_DASHBOARD_TELEMETRY_OPTOUT", false)]
    [InlineData("DOTNET_ASPIRE_DASHBOARD_TELEMETRY_OPTOUT", false)]
    [InlineData("DASHBOARD__DEBUGSESSION__TELEMETRYOPTOUT", false)]
    [InlineData("ASPNETCORE_ENVIRONMENT", false)]
    [InlineData("DOTNET_ENVIRONMENT", false)]
    public void ReaderFiltersInheritedConfigurationByPrefix(string name, bool expected)
    {
        Assert.Equal(expected, DashboardHistoryReaderLauncher.IsReaderEnvironmentVariable(name));
    }

    private static DashboardHistoryReaderLauncher CreateReaderLauncher(
        TemporaryWorkspace workspace, TestChildProcessFactory factory)
    {
        var layout = new LayoutConfiguration { LayoutPath = workspace.WorkspaceRoot.FullName };
        var path = layout.GetDashboardPath()!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fake Dashboard");

        return new DashboardHistoryReaderLauncher(new TestBundleService(true) { Layout = layout }, new LayoutProcessRunner(factory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryBuiltDashboardReaderLaunchesQueriesAndStopsOwnedProcess(bool inheritConflictingConfiguration)
    {
        // This opt-in smoke uses an already-built Dashboard without making the regular CLI
        // test project's build depend on Dashboard packaging or adding a package dependency.
        var dashboardExecutable = Environment.GetEnvironmentVariable("ASPIRE_TEST_DASHBOARD_EXECUTABLE");
        if (string.IsNullOrEmpty(dashboardExecutable))
        {
            Assert.Skip("Set ASPIRE_TEST_DASHBOARD_EXECUTABLE to a repository-built Dashboard for this process smoke.");
        }
        Assert.True(File.Exists(dashboardExecutable));
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = Path.Combine(workspace.WorkspaceRoot.FullName, "retained-data");
        var realFactory = TestChildProcessFactory.CreateForCliGuardian(new TestEnvironment(), NullLogger<CliChildProcessFactory>.Instance);
        var runner = new LayoutProcessRunner(realFactory);
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            ["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"] = "http://127.0.0.1:0",
            ["ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL"] = "http://127.0.0.1:0",
            ["ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS"] = "true",
            ["ASPIRE_DASHBOARD_API_ENABLED"] = "true",
            ["ASPIRE_DASHBOARD_API_DISABLED"] = "true",
            ["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = root,
            ["ASPIRE_DASHBOARD_PERSISTENCE_MODE"] = "Run",
            ["LOGGING__CONSOLE__LOGLEVEL__DEFAULT"] = "None",
            [DashboardConfigNames.DashboardRunIdName.EnvVarName] = "reader-smoke",
            ["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."))
        };
        await using (var writer = await runner.StartAsync(dashboardExecutable!, [], environmentVariables: environment,
            options: new ChildProcessOptions
            {
                Logger = NullLogger.Instance,
                StandardOutputCallback = outputHelper.WriteLine,
                StandardErrorCallback = outputHelper.WriteLine
            }, killOnParentExit: true))
        {
            // The writer publishes run.json once it has started; there is no other signal to wait for.
            using var publicationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (DashboardRunHistory.ReadRun(root, "reader-smoke", null) is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), publicationTimeout.Token);
            }
        }
        var metadataPath = Path.Combine(root, "runs", "reader-smoke", "run.json");
        var originalMetadata = await File.ReadAllTextAsync(metadataPath);
        var inheritedConfigPath = Path.Combine(workspace.WorkspaceRoot.FullName, "inherited-config.json");
        await File.WriteAllTextAsync(inheritedConfigPath, "invalid inherited JSON");
        var layout = new LayoutConfiguration { LayoutPath = Path.Combine(workspace.WorkspaceRoot.FullName, "layout") };
        var placeholder = layout.GetDashboardPath()!;
        Directory.CreateDirectory(Path.GetDirectoryName(placeholder)!);
        File.WriteAllText(placeholder, "layout fixture");
        var inherited = inheritConflictingConfiguration
            ? new Dictionary<string, string>(environment)
            {
                ["DASHBOARD__RESOURCESERVICECLIENT__URL"] = "invalid",
                [DashboardConfigNames.ResourceServiceUrlName.EnvVarName] = "invalid",
                ["DASHBOARD__OTLP__GRPCENDPOINTURL"] = "invalid",
                ["DASHBOARD__OTLP__HTTPENDPOINTURL"] = "invalid",
                [DashboardConfigNames.DashboardOtlpCorsAllowedOriginsKeyName.EnvVarName] = "https://example.com",
                [DashboardConfigNames.DashboardConfigFilePathName.EnvVarName] = inheritedConfigPath,
                [DashboardConfigNames.DashboardFileConfigDirectoryName.EnvVarName] = inheritedConfigPath,
                [DashboardConfigNames.Legacy.DashboardConfigFilePathName.EnvVarName] = inheritedConfigPath,
                [DashboardConfigNames.Legacy.DashboardUnsecuredAllowAnonymousName.EnvVarName] = "true",
                [DashboardConfigNames.DashboardApiDisabledName.EnvVarName] = "true",
                [DashboardConfigNames.DashboardFrontendAuthModeName.EnvVarName] = "Unsecured",
                ["Logging__Console__LogLevel__Default"] = "None",
                ["Logging__Console__LogToStandardErrorThreshold"] = "Trace",
                ["Logging__Console__FormatterName"] = "json",
                ["Kestrel__Endpoints__Inherited__Url"] = "http://0.0.0.0:0"
            }
            : new Dictionary<string, string>();
        var output = new ConcurrentQueue<string>();
        var factory = new TestChildProcessFactory
        {
            CreateExecutionWithFileNameCallback = (_, arguments, values, directory, options) =>
            {
                values!["DOTNET_ROOT"] = environment["DOTNET_ROOT"];
                // Model inheritance after applying the production filter, before overlaying explicit values.
                foreach (var (key, value) in inherited)
                {
                    if (options.EnvironmentVariableFilter?.Invoke(key) != true)
                    {
                        values.TryAdd(key, value);
                    }
                }
                var announce = options.StandardOutputCallback;
                return realFactory.Create(
                    new ProcessStartInfo(dashboardExecutable!, arguments) { WorkingDirectory = directory.FullName },
                    options with
                    {
                        EnvironmentVariables = new Dictionary<string, string>(values),
                        StandardOutputCallback = line =>
                        {
                            output.Enqueue(line);
                            announce?.Invoke(line);
                        }
                    });
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var launcher = new DashboardHistoryReaderLauncher(new TestBundleService(true) { Layout = layout },
            new LayoutProcessRunner(factory));
        var httpFactory = provider.GetRequiredService<IHttpClientFactory>();
        var resolver = new DashboardHistoryResolver(new TestAuxiliaryBackchannelMonitor(), launcher,
            httpFactory, DataDirectoryEnvironment(root), NullLogger<DashboardHistoryResolver>.Instance);
        var session = await resolver.ResolveAsync("reader-smoke", null, workspace.WorkspaceRoot.FullName, CancellationToken.None);
        using var ownedProcess = Process.GetProcessById(Assert.Single(factory.CreatedExecutions).ProcessId);
        try
        {
            Assert.Equal("reader-smoke", session.RunId);
            Assert.Null(session.DisplayUrl);
            foreach (var apiKey in new[] { null, "incorrect-key" })
            {
                using var unauthorizedClient = TelemetryCommandHelpers.CreateApiClient(httpFactory, apiKey);
                using var unauthorizedResponse = await unauthorizedClient.GetAsync(
                    session.BaseUrl + "/api/telemetry/runs", TestContext.Current.CancellationToken).DefaultTimeout();
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedResponse.StatusCode);
            }
            using var client = TelemetryCommandHelpers.CreateApiClient(httpFactory, session.ApiToken, session.RunId);
            var console = await ConsoleLogSnapshotHelper.QueryAsync(client, session.BaseUrl, null, null, 1, false, fromStart: false, CancellationToken.None);
            Assert.Empty(console.Logs);
            using var response = await client.GetAsync(session.BaseUrl + "/api/telemetry/logs?limit=1");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // Kestrel announces every bound address at startup, so inherited endpoints would appear here.
            Assert.All(output.Where(line => line.Contains("Now listening on:", StringComparison.Ordinal)),
                line => Assert.Contains("://127.0.0.1:", line, StringComparison.Ordinal));
        }
        finally
        {
            await session.DisposeAsync();
        }
        Assert.True(ownedProcess.HasExited);
        Assert.Equal(originalMetadata, await File.ReadAllTextAsync(metadataPath));
        Assert.Equal("reader-smoke", Assert.Single(DashboardRunHistory.ReadRuns(root, null)).RunId);
    }

    private static TestEnvironment DataDirectoryEnvironment(string root) =>
        new(new Dictionary<string, string?> { [DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = root });

    private static void WriteRun(string root, string id, string? appHostPath)
    {
        var directory = Path.Combine(root, "runs", id);
        Directory.CreateDirectory(directory);
        var metadata = new DashboardRunMetadata
        {
            RunId = id,
            SchemaVersion = DashboardRunHistory.SchemaVersion,
            StartedAtUtc = new DateTimeOffset(2026, 10, 12, 4, 0, 0, TimeSpan.Zero),
            DatabaseFileName = "dashboard.db",
            Metadata = appHostPath is null ? new() : new() { ["appHostPath"] = appHostPath },
            ApplicationName = "same-name"
        };
        File.WriteAllText(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(metadata, DashboardRunHistory.MetadataJson.DashboardRunMetadata));
    }
}
