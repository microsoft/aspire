// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json;
using Aspire.Dashboard.Api;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Hosting;
using Aspire.Otlp.Serialization;
using Aspire.Shared;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using VerifyXunit;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Integration;

public sealed class DashboardRunHistoryApiTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null)]
    [InlineData("incident-42")]
    public async Task ResumeRetainedRunAppendsTelemetry(string? requestedId)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        DashboardRunInfo original;
        await using (var app = CreateApp(requestedId, resume: false, revision: "initial"))
        {
            await app.StartAsync().DefaultTimeout();
            var store = app.Services.GetRequiredService<IDashboardRunStore>();
            await WriteConsoleLogAsync(app, 1, "before");
            store.SetRunPinned(store.GetCurrentRun(), true);
            original = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
            if (requestedId is not null)
            {
                Assert.Equal(requestedId, original.RunId);
            }
        }
        var runId = original.RunId;
        var stopped = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
        Assert.NotNull(stopped.EndedAtUtc);
        await using (var interrupted = CreateApp(runId, resume: true, revision: "updated"))
        {
            Assert.Equal(runId, interrupted.Services.GetRequiredService<IDashboardRunStore>().GetCurrentRun().RunId);
        }
        Assert.Equal(stopped.EndedAtUtc, Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null)).EndedAtUtc);

        await using var restarted = CreateApp(runId.ToUpperInvariant(), resume: true, revision: "updated");
        await restarted.StartAsync().DefaultTimeout();
        await WriteConsoleLogAsync(restarted, 2, "after");

        using var client = Client(restarted);
        var snapshot = await client.GetFromJsonAsync($"/api/telemetry/console-logs?runId={runId}",
            ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot).DefaultTimeout();
        Assert.Equal(["before", "after"], snapshot!.Logs.Select(log => log.Content));
        var resumed = Assert.Single((await client.GetFromJsonAsync("/api/telemetry/runs", DashboardRunHistory.CatalogJson.DashboardRunInfoArray).DefaultTimeout())!);
        Assert.Equal(runId, resumed.RunId);
        Assert.Equal(original.StartedAtUtc, resumed.StartedAtUtc);
        Assert.Equal("initial", resumed.Metadata["revision"]);
        Assert.True(resumed.IsPinned);
        Assert.Null(resumed.EndedAtUtc);
        Assert.False(resumed.CleanShutdown);

        DashboardWebApplication CreateApp(string? id, bool resume, string revision) =>
            IntegrationTestHelpers.CreateDashboardWebApplication(output, config =>
            {
                config[DashboardConfigNames.DashboardDataDirectoryName.EnvVarName] = workspace.Path;
                config[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = resume ? "Resume" : "Run";
                config[DashboardConfigNames.DashboardRunIdName.ConfigKey] = id;
                config["Dashboard:Run:Metadata:revision"] = revision;
            });

        static async Task WriteConsoleLogAsync(DashboardWebApplication app, int lineNumber, string text)
        {
            var repository = app.Services.GetRequiredService<DashboardDataSourcePool>().Current.ResourceRepository;
            var writer = (IResourceRepositoryWriter)repository;
            await writer.ReplaceResourcesAsync([CreateResource("api", false)]);
            await writer.AddConsoleLogsAsync("api", [new ConsoleLogLine { LineNumber = lineNumber, Text = text }]);
        }
    }

    [Theory]
    [InlineData("console-logs", HttpStatusCode.OK)]
    [InlineData("resources", HttpStatusCode.OK)]
    [InlineData("logs", HttpStatusCode.OK)]
    [InlineData("spans", HttpStatusCode.OK)]
    [InlineData("traces", HttpStatusCode.OK)]
    [InlineData("traces/missing", HttpStatusCode.NotFound)]
    [InlineData("logs?resource=missing", HttpStatusCode.NotFound)]
    public async Task CurrentRunScopedRequests_PreserveLiveRepositoriesAndWatchers(string endpoint, HttpStatusCode expectedStatus)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(output, config =>
        {
            config["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = workspace.Path;
            config["ASPIRE_DASHBOARD_PERSISTENCE_MODE"] = "Run";
            config["Dashboard:Run:RunId"] = "current";
        });
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        var pool = app.Services.GetRequiredService<DashboardDataSourcePool>();
        var resources = pool.Current.ResourceRepository;
        var telemetry = pool.Current.TelemetryRepository;
        var resourceWriter = (IResourceRepositoryWriter)resources;
        var telemetryWriter = (ITelemetryRepositoryWriter)telemetry;
        await resourceWriter.ReplaceResourcesAsync([CreateResource("api", false)]);
        await resourceWriter.AddConsoleLogsAsync("api", [new ConsoleLogLine { LineNumber = 1, Text = "before" }]);
        await AddLogAsync("before");
        await using var watcher = telemetry.WatchLogsAsync(
            new WatchLogsRequest { ResourceKeys = [], Filters = [] },
            TestContext.Current.CancellationToken).GetAsyncEnumerator();
        Assert.True(await watcher.MoveNextAsync().DefaultTimeout());
        Assert.Equal("before", watcher.Current.Message);

        var scopedUrl = $"/api/telemetry/{endpoint}{(endpoint.Contains('?') ? '&' : '?')}runId=current";
        using (var response = await client.GetAsync(scopedUrl).DefaultTimeout())
        {
            Assert.Equal(expectedStatus, response.StatusCode);
        }

        await resourceWriter.ReplaceResourcesAsync([CreateResource("api", false), CreateResource("worker", false)]);
        await resourceWriter.AddConsoleLogsAsync("api", [new ConsoleLogLine { LineNumber = 2, Text = "after" }]);
        await AddLogAsync("after");
        Assert.True(await watcher.MoveNextAsync().DefaultTimeout());
        Assert.Equal("after", watcher.Current.Message);
        Assert.Same(resources, pool.Current.ResourceRepository);
        Assert.Same(telemetry, pool.Current.TelemetryRepository);
        Assert.Equal(["api", "worker"], resources.GetResources().Select(resource => resource.Name).Order());

        foreach (var url in new[] { scopedUrl, $"/api/telemetry/{endpoint}" })
        {
            using var response = await client.GetAsync(url).DefaultTimeout();
            Assert.Equal(expectedStatus, response.StatusCode);
        }
        foreach (var query in new[] { "?runId=current", string.Empty })
        {
            var snapshot = await client.GetFromJsonAsync($"/api/telemetry/console-logs{query}",
                ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot).DefaultTimeout();
            Assert.Equal(["before", "after"], snapshot!.Logs.Select(log => log.Content));
        }

        await app.StopAsync().DefaultTimeout();
        pool.Dispose();
        Assert.False(await watcher.MoveNextAsync().DefaultTimeout());
        Assert.Throws<ObjectDisposedException>(resources.GetResources);

        Task AddLogAsync(string message) => telemetryWriter.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers.CreateResource(name: "api", instanceId: "instance"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(),
                        LogRecords = { CreateLogRecord(message: message) }
                    }
                }
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReadsIsolateRunsPreserveHiddenDefaultsAndNeverStartConsoleCapture(bool legacyMetadata)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        foreach (var id in new[] { "first", "second" })
        {
            var metadata = DashboardRunHistoryTests.Metadata(id, null);
            if (legacyMetadata)
            {
                metadata = metadata with
                {
                    ExtensionData = new Dictionary<string, JsonElement>
                    {
                        ["ExcludedMcpResources"] = JsonSerializer.SerializeToElement(new[] { "secret" })
                    }
                };
            }
            DashboardRunHistoryTests.Publish(workspace.Path, metadata);
            using var context = SqliteRepositoryTestHelpers.CreateResourceRepository(
                Path.Combine(workspace.Path, "runs", id, "dashboard.db"), new MockKnownPropertyLookup());
            var writer = (IResourceRepositoryWriter)context.Repository;
            await writer.ReplaceResourcesAsync([
                CreateResource("visible", false), CreateResource("hidden", true),
                CreateResource("secret", false), CreateResource("uncaptured", false)]);
            await writer.AddConsoleLogsAsync("visible", [new ConsoleLogLine { LineNumber = 1, Text = id + "-visible" }]);
            await writer.AddConsoleLogsAsync("hidden", [new ConsoleLogLine { LineNumber = 1, Text = id + "-hidden" }]);
            await writer.AddConsoleLogsAsync("secret", [new ConsoleLogLine { LineNumber = 1, Text = id + "-secret" }]);
        }
        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        var snapshots = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var id = index % 2 == 0 ? "first" : "second";
            var snapshot = await client.GetFromJsonAsync($"/api/telemetry/console-logs?runId={id}",
                ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot);
            Assert.Equal([id + "-visible", id + "-secret"], snapshot!.Logs.Select(l => l.Content));
            return snapshot;
        }));
        Assert.Equal(12, snapshots.Length);
        var allVisible = await client.GetFromJsonAsync("/api/telemetry/console-logs?runId=first&mcp=true&includeHidden=true",
            ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot);
        Assert.Equal(["first-visible", "first-hidden", "first-secret"], allVisible!.Logs.Select(l => l.Content));
        var direct = await client.GetFromJsonAsync("/api/telemetry/console-logs?runId=first",
            ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot);
        Assert.Equal(["first-visible", "first-secret"], direct!.Logs.Select(l => l.Content));
        var uncaptured = await client.GetFromJsonAsync("/api/telemetry/console-logs?runId=first&resource=uncaptured",
            ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot);
        Assert.Empty(uncaptured!.Logs);
        using var historical = SqliteRepositoryTestHelpers.CreateResourceRepository(
            Path.Combine(workspace.Path, "runs", "first", "dashboard.db"), new MockKnownPropertyLookup(), readOnly: true);
        Assert.False(historical.Repository.GetResource("uncaptured")!.ConsoleLogsLoaded);
    }

    [Fact]
    public async Task RetainedRunsIsolateStructuredLogsSpansAndTraces()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var runIds = new[] { "first", "second" };
        foreach (var id in runIds)
        {
            DashboardRunHistoryTests.Publish(workspace.Path, DashboardRunHistoryTests.Metadata(id, null));
            var databasePath = Path.Combine(workspace.Path, "runs", id, "dashboard.db");
            using (var resources = SqliteRepositoryTestHelpers.CreateResourceRepository(databasePath, new MockKnownPropertyLookup()))
            {
                await ((IResourceRepositoryWriter)resources.Repository).ReplaceResourcesAsync([CreateResource("api", false)]);
            }
            using var telemetry = SqliteRepositoryTestHelpers.CreateTelemetryRepository(databasePath);
            var writer = (ITelemetryRepositoryWriter)telemetry.Repository;
            var otlpResource = Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers.CreateResource(name: "api", instanceId: "instance");
            await writer.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
            {
                new ResourceLogs
                {
                    Resource = otlpResource,
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: id + "-log") } } }
                }
            });
            await writer.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
            {
                new ResourceSpans
                {
                    Resource = otlpResource,
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = CreateScope(),
                            Spans = { CreateSpan(traceId: id + "-trace", spanId: id + "-span", startTime: DateTime.UtcNow, endTime: DateTime.UtcNow.AddSeconds(1)) }
                        }
                    }
                }
            });
        }

        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        foreach (var id in runIds)
        {
            var otherId = runIds.Single(runId => runId != id);
            // Test helpers store the UTF-8 bytes of the ID string; the API returns OTLP hex IDs.
            var traceId = ToHexId(id + "-trace");
            var otherTraceId = ToHexId(otherId + "-trace");

            var logs = await GetTelemetryAsync($"/api/telemetry/logs?runId={id}");
            var logBody = Assert.Single(Assert.Single(Assert.Single(logs.ResourceLogs!).ScopeLogs!).LogRecords!).Body;
            Assert.Equal(id + "-log", logBody?.StringValue);

            var spans = await GetTelemetryAsync($"/api/telemetry/spans?runId={id}");
            var span = Assert.Single(Assert.Single(Assert.Single(spans.ResourceSpans!).ScopeSpans!).Spans!);
            Assert.Equal(traceId, span.TraceId);
            Assert.Equal($"Test span. Id: {id}-span", span.Name);

            var traces = await GetTelemetryAsync($"/api/telemetry/traces?runId={id}");
            Assert.Equal([traceId], AllSpans(traces).Select(s => s.TraceId).Distinct());

            var trace = await GetTelemetryAsync($"/api/telemetry/traces/{traceId}?runId={id}");
            Assert.Equal(traceId, Assert.Single(AllSpans(trace)).TraceId);

            using var otherTrace = await client.GetAsync($"/api/telemetry/traces/{otherTraceId}?runId={id}").DefaultTimeout();
            Assert.Equal(HttpStatusCode.NotFound, otherTrace.StatusCode);
        }

        async Task<OtlpTelemetryDataJson> GetTelemetryAsync(string url)
        {
            using var response = await client.GetAsync(url).DefaultTimeout();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryApiResponse).DefaultTimeout();

            return Assert.IsType<OtlpTelemetryDataJson>(content?.Data);
        }

        static IEnumerable<OtlpSpanJson> AllSpans(OtlpTelemetryDataJson data) =>
            data.ResourceSpans!.SelectMany(r => r.ScopeSpans!).SelectMany(s => s.Spans!);

        static string ToHexId(string value) => Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(value));
    }

    [Fact]
    public async Task RetainedConsoleSearchMatchesLiveFragmentsAndLabelsBeforeLimiting()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        DashboardRunHistoryTests.Publish(workspace.Path, DashboardRunHistoryTests.Metadata("retained", null));
        using (var context = SqliteRepositoryTestHelpers.CreateResourceRepository(
            Path.Combine(workspace.Path, "runs", "retained", "dashboard.db"), new MockKnownPropertyLookup()))
        {
            var api = CreateResource("service-a", false);
            api.DisplayName = "api";
            var hiddenApi = CreateResource("service-hidden", true);
            hiddenApi.DisplayName = "api";
            hiddenApi.State = "Hidden";
            var firstReplica = CreateResource("replica-a", false);
            firstReplica.DisplayName = "queue";
            var secondReplica = CreateResource("replica-b", false);
            secondReplica.DisplayName = "queue";

            var writer = (IResourceRepositoryWriter)context.Repository;
            await writer.ReplaceResourcesAsync([api, hiddenApi, firstReplica, secondReplica]);
            await writer.AddConsoleLogsAsync(api.Name, [
                new ConsoleLogLine { LineNumber = 1, Text = "failed port (old)" },
                new ConsoleLogLine { LineNumber = 2, Text = "failed to quickly bind port" },
                new ConsoleLogLine { LineNumber = 3, Text = "failed to bind port" },
                new ConsoleLogLine { LineNumber = 4, Text = "Re\u001b[31mady" },
                new ConsoleLogLine { LineNumber = 5, Text = "\u00c9chec de d\u00e9marrage" },
                new ConsoleLogLine { LineNumber = 6, Text = "routine heartbeat" }
            ]);
            await writer.AddConsoleLogsAsync(firstReplica.Name, [new ConsoleLogLine { LineNumber = 1, Text = "listening on 8080" }]);
            await writer.AddConsoleLogsAsync(secondReplica.Name, [new ConsoleLogLine { LineNumber = 1, Text = "listening on 8081" }]);
        }

        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);

        Assert.Equal(["failed to bind port"], await SearchAsync("failed port", "&limit=1"));
        Assert.Equal(["failed port (old)"], await SearchAsync("port failed", "&limit=1&fromStart=true"));
        Assert.Equal(["failed to bind port"], await SearchAsync("failed \"to bind\""));
        Assert.Equal(["Re\u001b[31mady"], await SearchAsync("API Ready", "&includeHidden=true"));
        Assert.Equal(["listening on 8080"], await SearchAsync("REPLICA-A listening"));
        Assert.Empty(await SearchAsync("queue listening"));
        Assert.Equal(["\u00c9chec de d\u00e9marrage"], await SearchAsync("\u00e9chec"));
        Assert.Equal(["routine heartbeat"], await SearchAsync("   ", "&resource=api&limit=1"));

        async Task<string[]> SearchAsync(string search, string options = "")
        {
            var snapshot = await client.GetFromJsonAsync($"/api/telemetry/console-logs?runId=retained&search={Uri.EscapeDataString(search)}{options}",
                ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot).DefaultTimeout();
            return snapshot!.Logs.Select(log => log.Content).ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalDashboardReportsPublishedIdentityAndDuplicateExitCode(bool runAsynchronously)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        await using (var app = IntegrationTestHelpers.CreateDashboardWebApplication(output, config =>
        {
            config["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = workspace.Path;
            config["ASPIRE_DASHBOARD_PERSISTENCE_MODE"] = "Run";
            config["Dashboard:Run:RunId"] = "named";
        }))
        {
            await app.StartAsync().DefaultTimeout();
            using var client = Client(app);
            using var status = JsonDocument.Parse(await client.GetStringAsync("/api/telemetry/startup-status"));
            Assert.Equal("named", status.RootElement.GetProperty("RunId").GetString());
            Assert.Equal(workspace.Path, status.RootElement.GetProperty("DataDirectory").GetString());
            Assert.Equal(["RunId", "DataDirectory"], status.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.Equal("named", Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null)).RunId);
            await app.StopAsync().DefaultTimeout();
        }
        await using var duplicate = IntegrationTestHelpers.CreateDashboardWebApplication(output, config =>
        {
            config["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = workspace.Path;
            config["ASPIRE_DASHBOARD_PERSISTENCE_MODE"] = "Run";
            config["Dashboard:Run:RunId"] = "NAMED";
        });
        var exitCode = runAsynchronously ? await duplicate.RunAsync(CancellationToken.None) : duplicate.Run();
        Assert.Equal(DashboardExitCodes.RunIdAlreadyExists, exitCode);
        Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
    }

    [Fact]
    public async Task NonPersistentDashboard_QueriesRetainedRunsWithoutPublishingOrChangingThem()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var metadata = DashboardRunHistoryTests.Metadata("retained", Path.Combine(workspace.Path, "deleted", "apphost.cs"))
            with
            {
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["GitCommit"] = JsonSerializer.SerializeToElement("startup-commit"),
                    ["GitIsDirty"] = JsonSerializer.SerializeToElement(true),
                    ["HostingVersion"] = JsonSerializer.SerializeToElement("legacy-hosting-version"),
                    ["DashboardVersion"] = JsonSerializer.SerializeToElement("legacy-dashboard-version"),
                    ["CliVersion"] = JsonSerializer.SerializeToElement("legacy-cli-version")
                }
            };
        DashboardRunHistoryTests.Publish(workspace.Path, metadata);
        using (SqliteRepositoryTestHelpers.CreateTelemetryRepository(Path.Combine(workspace.Path, "runs", "retained", "dashboard.db")))
        {
        }
        var before = File.ReadAllText(Path.Combine(workspace.Path, "runs", "retained", "run.json"));
        string temporaryDirectory;
        await using (var app = CreateReader(workspace.Path))
        {
            await app.StartAsync().DefaultTimeout();
            using var client = Client(app);
            var discovered = await client.GetFromJsonAsync("/api/telemetry/runs", DashboardRunHistory.CatalogJson.DashboardRunInfoArray);
            Assert.Equal("startup-commit", Assert.Single(discovered!).Metadata["gitCommit"]);
            Assert.Equal("true", discovered![0].Metadata["gitIsDirty"]);
            var detail = await client.GetStringAsync("/api/telemetry/runs/retained");
            await Verifier.Verify(detail.Replace(JsonSerializer.Serialize(metadata.Metadata["appHostPath"]), "\"APPHOST_PATH\"", StringComparison.Ordinal), "json")
                .UseDirectory("Snapshots");
            foreach (var endpoint in new[] { "resources", "logs", "traces", "spans", "console-logs" })
            {
                using var response = await client.GetAsync($"/api/telemetry/{endpoint}?runId=retained").DefaultTimeout();
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            using var current = await client.GetAsync("/api/telemetry/logs");
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
            Assert.All(endpoints, endpoint => Assert.False(endpoint.RoutePattern.RawText?.StartsWith("/v1/", StringComparison.Ordinal) == true));
            var store = app.Services.GetRequiredService<DashboardRunStore>();
            temporaryDirectory = store.CurrentWorkingDirectory;
            Assert.Equal(DashboardPersistenceMode.None, store.PersistenceMode);
            Assert.NotEqual(workspace.Path, temporaryDirectory);
            Assert.True(Directory.Exists(temporaryDirectory));
            Assert.Null(app.DashboardOptionsMonitor.CurrentValue.Otlp.GetGrpcEndpointAddress());
            Assert.Null(app.DashboardOptionsMonitor.CurrentValue.Otlp.GetHttpEndpointAddress());
            await app.StopAsync().DefaultTimeout();
        }
        Assert.False(Directory.Exists(temporaryDirectory));
        Assert.Equal(before, File.ReadAllText(Path.Combine(workspace.Path, "runs", "retained", "run.json")));
        Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
    }

    [Theory]
    [InlineData("/api/telemetry/logs?runId=bad.name", 400, "invalid_run_id")]
    [InlineData("/api/telemetry/logs?runId=missing", 404, "run_not_found")]
    [InlineData("/api/telemetry/logs?runId=retained&follow=true", 400, "historical_streaming_not_supported")]
    [InlineData("/api/telemetry/logs?runId=retained&resource=missing", 404, "resource_not_found")]
    [InlineData("/api/telemetry/traces/abc?runId=retained", 404, "trace_not_found")]
    [InlineData("/api/telemetry/logs?runId=incompatible", 409, "run_schema_incompatible")]
    [InlineData("/api/telemetry/runs?appHostPath=relative.cs", 400, "invalid_apphost_path")]
    public async Task HistoryReader_ReturnsDistinctProblemCodes(string url, int status, string code)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        DashboardRunHistoryTests.Publish(workspace.Path, DashboardRunHistoryTests.Metadata("retained", null));
        DashboardRunHistoryTests.Publish(workspace.Path, DashboardRunHistoryTests.Metadata("incompatible", null) with { SchemaVersion = 1 });
        using (SqliteRepositoryTestHelpers.CreateTelemetryRepository(Path.Combine(workspace.Path, "runs", "retained", "dashboard.db")))
        {
        }
        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        using var response = await client.GetAsync(url).DefaultTimeout();
        Assert.Equal(status, (int)response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ReaderCatalogRequiresApiAuthenticationAndDoesNotCreateMissingRoot()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var missing = Path.Combine(workspace.Path, "missing");
        await using var app = CreateReader(missing);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        client.DefaultRequestHeaders.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/telemetry/runs")).StatusCode);
        client.DefaultRequestHeaders.Add(ApiAuthenticationHandler.ApiKeyHeaderName, "history-key");
        Assert.Empty((await client.GetFromJsonAsync("/api/telemetry/runs", DashboardRunHistory.CatalogJson.DashboardRunInfoArray))!);
        Assert.False(Directory.Exists(missing));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedMetadata_ReturnsProblemDetailsWithoutChangingTheRun(bool malformedJson)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        DashboardRunHistoryTests.Publish(workspace.Path,
            DashboardRunHistoryTests.Metadata("bad", null) with { DatabaseFileName = "..\\dashboard.db" });
        var metadataPath = Path.Combine(workspace.Path, "runs", "bad", "run.json");
        var databasePath = Path.Combine(workspace.Path, "runs", "bad", "dashboard.db");
        if (malformedJson)
        {
            File.WriteAllText(metadataPath, "{");
        }
        var originalMetadata = File.ReadAllText(metadataPath);
        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        foreach (var (url, code) in new[]
        {
            ("/api/telemetry/runs", "run_catalog_failed"),
            ("/api/telemetry/runs/bad", "run_catalog_failed"),
            ("/api/telemetry/resources?runId=bad", "run_read_failed"),
            ("/api/telemetry/logs?runId=bad", "run_read_failed"),
            ("/api/telemetry/spans?runId=bad", "run_read_failed"),
            ("/api/telemetry/traces?runId=bad", "run_read_failed"),
            ("/api/telemetry/traces/abc?runId=bad", "run_read_failed"),
            ("/api/telemetry/console-logs?runId=bad", "run_read_failed")
        })
        {
            using var response = await client.GetAsync(url).DefaultTimeout();
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(500, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(code, problem.RootElement.GetProperty("title").GetString());
            Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        }
        Assert.Equal(originalMetadata, File.ReadAllText(metadataPath));
        Assert.False(File.Exists(databasePath));
        using (var current = await client.GetAsync("/api/telemetry/logs").DefaultTimeout())
        {
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        }

        using (SqliteRepositoryTestHelpers.CreateTelemetryRepository(databasePath))
        {
        }
        DashboardRunHistoryTests.Publish(workspace.Path, DashboardRunHistoryTests.Metadata("bad", null));
        using var recovered = await client.GetAsync("/api/telemetry/logs?runId=bad").DefaultTimeout();
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Fact]
    public async Task AnotherWriterReturnsBusyAndCompletedLeaseIsReleased()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var metadata = DashboardRunHistoryTests.Metadata("retained", null);
        DashboardRunHistoryTests.Publish(workspace.Path, metadata);
        using (SqliteRepositoryTestHelpers.CreateTelemetryRepository(Path.Combine(workspace.Path, "runs", "retained", "dashboard.db")))
        {
        }
        await using var app = CreateReader(workspace.Path);
        await app.StartAsync().DefaultTimeout();
        using var client = Client(app);
        var lockPath = DashboardRunHistory.GetRunLockPath(Path.Combine(workspace.Path, "runs", "retained"));
        using (FileLock.Acquire(lockPath))
        {
            using var response = await client.GetAsync("/api/telemetry/logs?runId=retained");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("run_in_use", problem.RootElement.GetProperty("code").GetString());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/telemetry/logs?runId=retained")).StatusCode);
        using var acquiredAfterResponse = FileLock.Acquire(lockPath);
    }

    private DashboardWebApplication CreateReader(string root) =>
        IntegrationTestHelpers.CreateDashboardWebApplication(output, config =>
        {
            config[DashboardConfigNames.DashboardPersistenceModeName.EnvVarName] = nameof(DashboardPersistenceMode.None);
            config[DashboardConfigNames.DashboardOtlpGrpcUrlName.ConfigKey] = null;
            config[DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = null;
            config["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = root;
            config[DashboardConfigNames.DashboardApiAuthModeName.ConfigKey] = nameof(ApiAuthMode.ApiKey);
            config[DashboardConfigNames.DashboardApiPrimaryApiKeyName.ConfigKey] = "history-key";
        });

    private static HttpClient Client(DashboardWebApplication app)
    {
        var client = IntegrationTestHelpers.CreateHttpClient($"http://{app.FrontendSingleEndPointAccessor().EndPoint}");
        client.DefaultRequestHeaders.Add(ApiAuthenticationHandler.ApiKeyHeaderName, "history-key");

        return client;
    }

    private static Resource CreateResource(string name, bool hidden) => new()
    {
        Name = name, DisplayName = name, ResourceType = "Executable", Uid = name,
        IsHidden = hidden, CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow)
    };
}
