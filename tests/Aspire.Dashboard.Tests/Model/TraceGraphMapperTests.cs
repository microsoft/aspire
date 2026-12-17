// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Tests.TelemetryRepositoryTests;
using Aspire.Tests.Shared.DashboardModel;
using Aspire.Tests.Shared.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Model;

public class TraceGraphMapperTests(ITestOutputHelper testOutputHelper)
{
    private static readonly DateTime s_now = new(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    private readonly IconResolver _iconResolver = new IconResolver(NullLogger<IconResolver>.Instance);

    [Fact]
    public async Task GetInvolvedResources_SpanResourcesAndPeers_InTheOrderTheTraceReachedThem()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        using var resolver = new TestOutgoingPeerResolver();
        using var repositoryContext = await SqliteRepositoryTestHelpers.CreateTelemetryRepositoryAsync(
            Path.Combine(workspace.Path, "dashboard.db"),
            outgoingPeerResolvers: [resolver]);

        // The frontend calls the api twice, and the api calls a database that doesn't send telemetry.
        await repositoryContext.Repository.AddTracesAsync(new AddContext(), [
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_now, s_now.AddMilliseconds(50), kind: Span.Types.SpanKind.Client)),
            CreateResourceSpans("api",
                CreateSpan("1", "1-2", s_now.AddMilliseconds(1), s_now.AddMilliseconds(40), parentSpanId: "1-1", kind: Span.Types.SpanKind.Server),
                CreateSpan("1", "1-3", s_now.AddMilliseconds(5), s_now.AddMilliseconds(30), parentSpanId: "1-2", kind: Span.Types.SpanKind.Client,
                    attributes: [KeyValuePair.Create(OtlpSpan.PeerServiceAttributeKey, "database")])),
            CreateResourceSpans("frontend", CreateSpan("1", "1-4", s_now.AddMilliseconds(60), s_now.AddMilliseconds(70), parentSpanId: "1-1", kind: Span.Types.SpanKind.Internal))
        ]);
        var trace = repositoryContext.Repository.GetTrace(GetHexId("1"));
        Assert.NotNull(trace);

        var resources = TraceGraphMapper.GetInvolvedResources(trace);

        Assert.Collection(resources,
            resource => Assert.Equal("frontend", resource.ResourceName),
            resource => Assert.Equal("api", resource.ResourceName),
            resource =>
            {
                Assert.Equal("TestPeer", resource.ResourceName);
                Assert.True(resource.UninstrumentedPeer);
            });
    }

    [Fact]
    public void Create_ResourcesOfTheAppHost_AreDrawnLikeOnTheResourceGraph()
    {
        var frontend = CreateOtlpResource("frontend", "f1");
        var dashboardFrontend = ModelTestHelpers.CreateResource(
            "frontend-f1",
            displayName: "frontend",
            urls: [new UrlViewModel("http", new Uri("http://localhost:5000"), isInternal: false, isInactive: false, UrlDisplayPropertiesViewModel.Empty)],
            relationships: [new RelationshipViewModel("cache", "Reference")]);
        var dashboardCache = ModelTestHelpers.CreateResource("cache", displayName: "cache");

        var graph = TraceGraphMapper.Create(
            [frontend],
            [frontend],
            [dashboardFrontend, dashboardCache],
            new TestStringLocalizer<Columns>(),
            _iconResolver);

        var resource = Assert.Single(graph.Resources);
        Assert.Equal(("frontend-f1", "frontend"), (resource.Name, resource.DisplayName));
        // A trace graph has no relationships between resources, only the calls of the trace. What a resource is reached at
        // says nothing about a trace either.
        Assert.Empty(resource.ReferencedNames);
        Assert.Empty(resource.Tags);
        Assert.Null(resource.EndpointUrl);
        Assert.Null(resource.EndpointText);
        Assert.NotEmpty(resource.StateIcon.Path);
        var node = Assert.Single(graph.Nodes);
        Assert.Equal(frontend.ResourceKey, node.Key);
        Assert.Equal(new ResourceGraphFlowNode("frontend-f1", "frontend"), node.Value);
    }

    [Fact]
    public void Create_ResourcesTheAppHostDoesntKnow_AreDrawnWithTheirNameOnly()
    {
        var frontend = CreateOtlpResource("frontend", "f1");
        var api = CreateOtlpResource("api", "a1");
        var database = CreateOtlpResource("database", instanceId: null, uninstrumentedPeer: true);
        var dashboardFrontend = ModelTestHelpers.CreateResource("frontend-f1", displayName: "frontend");

        var graph = TraceGraphMapper.Create(
            [frontend, api, database],
            [frontend, api, database],
            [dashboardFrontend],
            new TestStringLocalizer<Columns>(),
            _iconResolver);

        Assert.Collection(graph.Resources,
            resource => Assert.Equal("frontend-f1", resource.Name),
            resource =>
            {
                Assert.Equal(("telemetry:3:api:2:a1", "api"), (resource.Name, resource.DisplayName));
                Assert.Null(resource.EndpointText);
                // The dashboard doesn't know the state of what the app host has no resource for.
                Assert.Empty(resource.StateIcon.Path);
                Assert.NotEmpty(resource.ResourceIcon.Path);
            },
            resource =>
            {
                Assert.Equal(("telemetry:8:database:-1:", "database"), (resource.Name, resource.DisplayName));
                Assert.Empty(resource.StateIcon.Path);
                // A peer that isn't instrumented is drawn as something outside of the app.
                Assert.NotEqual(graph.Resources[1].ResourceIcon.Path, resource.ResourceIcon.Path);
            });
        Assert.Equal(
            [
                "frontend-f1",
                "telemetry:3:api:2:a1",
                "telemetry:8:database:-1:"
            ],
            graph.Nodes.Values.Select(node => node.Id));
    }

    [Fact]
    public void Create_TelemetryResourceIds_EncodeNamesAndInstancesWithoutCollisions()
    {
        var resources = new[]
        {
            CreateOtlpResource("api:a", "1"),
            CreateOtlpResource("api", "a:1"),
            CreateOtlpResource("api", instanceId: null),
            CreateOtlpResource("api", instanceId: "")
        };

        var graph = TraceGraphMapper.Create(
            resources,
            resources,
            ImmutableArray<ResourceViewModel>.Empty,
            new TestStringLocalizer<Columns>(),
            _iconResolver);

        Assert.Equal(
            [
                "telemetry:5:api:a:1:1",
                "telemetry:3:api:3:a:1",
                "telemetry:3:api:-1:",
                "telemetry:3:api:0:"
            ],
            graph.Resources.Select(resource => resource.Name));
        Assert.Equal(4, graph.Nodes.Count);
    }

    [Fact]
    public void Create_AmbiguousCompositeNames_AreNotMatchedWithAResourceOfTheAppHost()
    {
        // Both of these are "api-a-1".
        var first = CreateOtlpResource("api-a", "1");
        var second = CreateOtlpResource("api", "a-1");
        var dashboardResource = ModelTestHelpers.CreateResource("api-a-1", displayName: "api-a");

        var graph = TraceGraphMapper.Create(
            [first, second],
            [first, second],
            [dashboardResource],
            new TestStringLocalizer<Columns>(),
            _iconResolver);

        Assert.Equal(
            ["telemetry:5:api-a:1:1", "telemetry:3:api:3:a-1"],
            graph.Resources.Select(resource => resource.Name));
        Assert.Equal(2, graph.Nodes.Count);
    }

    [Fact]
    public void Create_ReplicasOfAResource_AreToldApartByTheirInstance()
    {
        var first = CreateOtlpResource("api", "aaaaaaaa");
        var second = CreateOtlpResource("api", "bbbbbbbb");

        var graph = TraceGraphMapper.Create(
            [first, second],
            [first, second],
            ImmutableArray<ResourceViewModel>.Empty,
            new TestStringLocalizer<Columns>(),
            _iconResolver);

        Assert.Equal(["api-aaaaaaaa", "api-bbbbbbbb"], graph.Resources.Select(resource => resource.DisplayName));
    }

    private static OtlpResource CreateOtlpResource(string name, string? instanceId, bool uninstrumentedPeer = false) =>
        new OtlpResource(name, instanceId, uninstrumentedPeer, CreateContext());

    private static ResourceSpans CreateResourceSpans(string name, params Span[] spans) => new()
    {
        Resource = TelemetryTestHelpers.CreateResource(name: name),
        ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { spans } } }
    };
}
