// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.Telemetry;
using Aspire.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;
using ResourceStrings = Aspire.Dashboard.Resources.Resources;

namespace Aspire.Dashboard.Tests.Model;

[UseCulture("en-US")]
public class ResourceGraphFlowMapperTests(ITestOutputHelper testOutputHelper)
{
    private static readonly DateTime s_now = new(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(100, 0, 999, FlowSeverity.Ok)]
    [InlineData(100, 0, 1000, FlowSeverity.Warning)]
    [InlineData(100, 1, 10, FlowSeverity.Warning)]
    [InlineData(100, 9, 10, FlowSeverity.Warning)]
    [InlineData(100, 10, 10, FlowSeverity.Error)]
    [InlineData(3, 1, 10, FlowSeverity.Error)]
    [InlineData(2, 2, 5000, FlowSeverity.Error)]
    [InlineData(0, 0, 0, FlowSeverity.Ok)]
    public void GetSeverity_FailingShareAndSlowCalls(int callCount, int errorCount, int p95Milliseconds, FlowSeverity expected)
    {
        Assert.Equal(expected, ResourceGraphFlowMapper.GetSeverity(callCount, errorCount, TimeSpan.FromMilliseconds(p95Milliseconds)));
    }

    [Fact]
    public void Map_MatchesResourcesOfTheGraph_DropsOtherCalls()
    {
        var frontend = CreateResource("frontend", "frontend-1");
        var api = CreateResource("api", "api-1");
        var apiReplica = CreateResource("api", "api-2");
        var elsewhere = CreateResource("elsewhere", "elsewhere-1");
        var nodes = CreateNodes((frontend, "frontend-id", "Frontend"), (api, "api-id", "API"), (apiReplica, "api-id", "API"));
        var response = new GetResourceFlowResponse
        {
            IsTruncated = true,
            Edges =
            [
                CreateEdge(frontend, api, callCount: 8, errorCount: 2),
                // Replicas of a resource are one node, so a call between them has nowhere to go.
                CreateEdge(api, apiReplica),
                // Resources that the graph doesn't show.
                CreateEdge(api, elsewhere),
                CreateEdge(elsewhere, frontend)
            ]
        };

        var flow = ResourceGraphFlowMapper.Map(response, nodes, s_now);

        Assert.True(flow.IsTruncated);
        var edge = Assert.Single(flow.Edges);
        Assert.Equal(("frontend-id", "Frontend", "api-id", "API"), (edge.Source, edge.SourceName, edge.Target, edge.TargetName));
        Assert.Equal((8, 2, 0.25), (edge.CallCount, edge.ErrorCount, edge.ErrorRate));
        Assert.Equal(FlowSeverity.Error, edge.Severity);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void Map_Active_WhenTheLastCallIsRecent(int secondsAgo, bool expected)
    {
        var frontend = CreateResource("frontend", "frontend-1");
        var api = CreateResource("api", "api-1");
        var nodes = CreateNodes((frontend, "frontend-id", "Frontend"), (api, "api-id", "API"));
        var response = new GetResourceFlowResponse { IsTruncated = false, Edges = [CreateEdge(frontend, api, lastCallTime: s_now.AddSeconds(-secondsAgo))] };

        Assert.Equal(expected, Assert.Single(ResourceGraphFlowMapper.Map(response, nodes, s_now).Edges).IsActive);
    }

    [Fact]
    public void Map_NoCurrentTime_NothingIsActive()
    {
        var frontend = CreateResource("frontend", "frontend-1");
        var api = CreateResource("api", "api-1");
        var nodes = CreateNodes((frontend, "frontend-id", "Frontend"), (api, "api-id", "API"));
        var response = new GetResourceFlowResponse { IsTruncated = false, Edges = [CreateEdge(frontend, api, lastCallTime: s_now)] };

        Assert.False(Assert.Single(ResourceGraphFlowMapper.Map(response, nodes, now: null).Edges).IsActive);
    }

    [Fact]
    public void ToDto_DescribesEdgesForTheScript()
    {
        var loc = CreateLocalizer();
        var frontend = CreateResource("frontend", "frontend-1");
        var api = CreateResource("api", "api-1");
        var worker = CreateResource("worker", "worker-1");
        var nodes = CreateNodes((frontend, "frontend-id", "Frontend"), (api, "api-id", "API"), (worker, "worker-id", "Worker"));
        var response = new GetResourceFlowResponse
        {
            IsTruncated = false,
            Edges =
            [
                CreateEdge(frontend, api, callCount: 12, errorCount: 0, median: TimeSpan.FromMilliseconds(45), lastCallTime: s_now.AddSeconds(-1)),
                CreateEdge(frontend, worker, callCount: 20, errorCount: 1, median: TimeSpan.FromSeconds(2), isAsync: true, lastCallTime: s_now.AddMinutes(-1)),
                CreateEdge(api, worker, callCount: 10, errorCount: 5, p95: TimeSpan.FromMilliseconds(30), lastCallTime: s_now.AddMinutes(-1)),
            ]
        };
        var flow = ResourceGraphFlowMapper.Map(response, nodes, s_now);

        var dto = ResourceGraphFlowMapper.ToDto(flow, ("frontend-id", "api-id"), loc);

        Assert.Equal(("frontend-id", "api-id"), (dto.SelectedSource, dto.SelectedTarget));
        Assert.Collection(dto.Edges,
            edge =>
            {
                Assert.Equal(("frontend-id", "api-id", "ok", false, true, "45ms"), (edge.Source, edge.Target, edge.Severity, edge.IsAsync, edge.IsActive, edge.Label));
            },
            edge =>
            {
                Assert.Equal(("frontend-id", "worker-id", "warning", true, false, "2s"), (edge.Source, edge.Target, edge.Severity, edge.IsAsync, edge.IsActive, edge.Label));
            },
            edge =>
            {
                Assert.Equal(("api-id", "worker-id", "error"), (edge.Source, edge.Target, edge.Severity));
            });

        var unselected = ResourceGraphFlowMapper.ToDto(flow, selected: null, loc);
        Assert.Null(unselected.SelectedSource);
        Assert.Null(unselected.SelectedTarget);
    }

    [Fact]
    public void GetTooltip_ListsFailuresAndMessagesOnlyWhenThereAreSome()
    {
        var loc = CreateLocalizer();
        var healthy = CreateFlowEdge(callCount: 1200, errorCount: 0, callsPerMinute: 42.4, isAsync: false);
        var failing = CreateFlowEdge(callCount: 8, errorCount: 3, callsPerMinute: 1.5, isAsync: true);

        Assert.Equal(
            """
            Frontend → API
            Calls: 1,200 (42 per minute)
            Latency: median 12ms, p95 30ms, slowest 1s
            Click for details
            """.ReplaceLineEndings("\n"),
            ResourceGraphFlowMapper.GetTooltip(healthy, loc));
        Assert.Equal(
            """
            Frontend → API
            Calls: 8 (1.5 per minute)
            Failed: 3 (37.5%)
            Latency: median 12ms, p95 30ms, slowest 1s
            Messages: the caller doesn't wait for the receiver
            Click for details
            """.ReplaceLineEndings("\n"),
            ResourceGraphFlowMapper.GetTooltip(failing, loc));
    }

    [Theory]
    [InlineData(0.04, "0")]
    [InlineData(0.5, "0.5")]
    [InlineData(1, "1")]
    [InlineData(9.94, "9.9")]
    [InlineData(10, "10")]
    [InlineData(1234.4, "1234")]
    public void FormatRate_ShowsDecimalsOnlyForSlowEdges(double callsPerMinute, string expected)
    {
        Assert.Equal(expected, ResourceGraphFlowMapper.FormatRate(callsPerMinute));
    }

    [Theory]
    [InlineData(GraphFlowWindow.OneMinute, "1m")]
    [InlineData(GraphFlowWindow.FiveMinutes, "5m")]
    [InlineData(GraphFlowWindow.FifteenMinutes, "15m")]
    [InlineData(GraphFlowWindow.OneHour, "1h")]
    public void FormatWindow_ShortDuration(GraphFlowWindow window, string expected)
    {
        Assert.Equal(expected, ResourceGraphFlowMapper.FormatWindow(window));
    }

    [Fact]
    public async Task LoadAsync_LiveRepository_WindowEndsNow()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(s_now));
        using var repositoryContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(
            Path.Combine(workspace.Path, "dashboard.db"),
            timeProvider: timeProvider);
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), CreateCall("1", s_now.AddSeconds(-5)));
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), CreateCall("2", s_now.AddMinutes(-3)));
        var nodes = GetNodes(repositoryContext.Repository);

        var oneMinute = await ResourceGraphFlowMapper.LoadAsync(repositoryContext.Repository, timeProvider, GraphFlowWindow.OneMinute, nodes, CancellationToken.None);
        var fiveMinutes = await ResourceGraphFlowMapper.LoadAsync(repositoryContext.Repository, timeProvider, GraphFlowWindow.FiveMinutes, nodes, CancellationToken.None);

        var recent = Assert.Single(oneMinute.Edges);
        Assert.Equal(("frontend-id", "api-id", 1), (recent.Source, recent.Target, recent.CallCount));
        Assert.True(recent.IsActive);
        var both = Assert.Single(fiveMinutes.Edges);
        Assert.Equal(2, both.CallCount);
    }

    [Fact]
    public async Task LoadAsync_ReadOnlyRepository_WindowEndsAtTheLastRequestAndNothingIsActive()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var databasePath = Path.Combine(workspace.Path, "dashboard.db");
        // The recording ended hours before it is opened.
        var recordedAt = s_now.AddHours(-6);
        using (var writableContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(databasePath))
        {
            await writableContext.Repository.AddTracesAsync(new AddContext(), CreateCall("1", recordedAt.AddSeconds(-30)));
            await writableContext.Repository.AddTracesAsync(new AddContext(), CreateCall("2", recordedAt));
        }

        using var historicalContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(databasePath, readOnly: true);
        var nodes = GetNodes(historicalContext.Repository);
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(s_now));

        var flow = await ResourceGraphFlowMapper.LoadAsync(historicalContext.Repository, timeProvider, GraphFlowWindow.OneMinute, nodes, CancellationToken.None);

        var edge = Assert.Single(flow.Edges);
        Assert.Equal(2, edge.CallCount);
        Assert.False(edge.IsActive);
    }

    private static IStringLocalizer<ResourceStrings> CreateLocalizer()
    {
        using var services = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
        return services.GetRequiredService<IStringLocalizer<ResourceStrings>>();
    }

    private static OtlpResource CreateResource(string name, string instanceId)
    {
        var key = ResourceKey.Create(name, instanceId);
        return new OtlpResource(key.Name, key.InstanceId, uninstrumentedPeer: false, CreateContext());
    }

    private static Dictionary<ResourceKey, ResourceGraphFlowNode> CreateNodes(params (OtlpResource Resource, string Id, string DisplayName)[] nodes) =>
        nodes.ToDictionary(node => node.Resource.ResourceKey, node => new ResourceGraphFlowNode(node.Id, node.DisplayName));

    private static Dictionary<ResourceKey, ResourceGraphFlowNode> GetNodes(ITelemetryRepository repository) =>
        repository.GetResources().ToDictionary(
            resource => resource.ResourceKey,
            resource => new ResourceGraphFlowNode($"{resource.ResourceName}-id", resource.ResourceName));

    private static ResourceFlowEdge CreateEdge(
        OtlpResource source,
        OtlpResource target,
        int callCount = 1,
        int errorCount = 0,
        TimeSpan? median = null,
        TimeSpan? p95 = null,
        bool isAsync = false,
        DateTime? lastCallTime = null)
    {
        return new ResourceFlowEdge
        {
            Source = source,
            Target = target,
            CallCount = callCount,
            ErrorCount = errorCount,
            IsAsync = isAsync,
            CallsPerMinute = 1,
            AverageDuration = median ?? TimeSpan.FromMilliseconds(10),
            MedianDuration = median ?? TimeSpan.FromMilliseconds(10),
            P95Duration = p95 ?? median ?? TimeSpan.FromMilliseconds(10),
            MaxDuration = p95 ?? median ?? TimeSpan.FromMilliseconds(10),
            LastCallTime = lastCallTime ?? s_now,
            LatestTraceId = "trace",
            LatestFailedTraceId = errorCount > 0 ? "failed-trace" : null
        };
    }

    private static ResourceGraphFlowEdge CreateFlowEdge(int callCount, int errorCount, double callsPerMinute, bool isAsync)
    {
        return new ResourceGraphFlowEdge
        {
            Source = "frontend-id",
            SourceName = "Frontend",
            Target = "api-id",
            TargetName = "API",
            CallCount = callCount,
            ErrorCount = errorCount,
            CallsPerMinute = callsPerMinute,
            MedianDuration = TimeSpan.FromMilliseconds(12),
            P95Duration = TimeSpan.FromMilliseconds(30),
            MaxDuration = TimeSpan.FromSeconds(1),
            IsAsync = isAsync,
            IsActive = false,
            Severity = FlowSeverity.Ok,
            LastCallTime = s_now,
            LatestTraceId = "trace"
        };
    }

    // A client span in the frontend and the server span it started in the api.
    private static Google.Protobuf.Collections.RepeatedField<ResourceSpans> CreateCall(string traceId, DateTime startTime)
    {
        return new Google.Protobuf.Collections.RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = TelemetryTestHelpers.CreateResource(name: "frontend"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId, $"{traceId}-1", startTime, startTime.AddMilliseconds(50), kind: Span.Types.SpanKind.Client) } } }
            },
            new ResourceSpans
            {
                Resource = TelemetryTestHelpers.CreateResource(name: "api"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId, $"{traceId}-2", startTime.AddMilliseconds(1), startTime.AddMilliseconds(40), parentSpanId: $"{traceId}-1", kind: Span.Types.SpanKind.Server) } } }
            }
        };
    }
}
