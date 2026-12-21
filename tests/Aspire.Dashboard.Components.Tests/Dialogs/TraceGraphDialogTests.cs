// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[UseCulture("en-US")]
public class TraceGraphDialogTests : DashboardTestContext
{
    private static readonly DateTime s_testTime = new(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Render_TraceAcrossResources_DrawsTheResourcesAndTheCallsOfTheTrace()
    {
        var module = SetupDialogServices();
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50), kind: Span.Types.SpanKind.Client)),
            CreateResourceSpans("api", CreateSpan("1", "1-2", s_testTime.AddMilliseconds(1), s_testTime.AddMilliseconds(40), parentSpanId: "1-1", kind: Span.Types.SpanKind.Server)));

        var cut = Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));

        await WaitForGraphCallAsync(module, "updateResourcesGraphFlow");

        // The graph is for looking at a trace: it has layers that follow the calls, and no tags, game or icon menu.
        var initialize = Assert.Single(module.Invocations, invocation => invocation.Identifier == "initializeResourcesGraph");
        Assert.Equal([null, false, "hierarchical"], initialize.Arguments.Skip(2));
        var resources = Assert.IsAssignableFrom<IReadOnlyList<ResourceDto>>(Assert.Single(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraph").Arguments[0]);
        // The app host has these as resources, so they are drawn the same as on the resource graph.
        Assert.Equal(["frontend-TestId", "api-TestId"], resources.Select(resource => resource.Name));
        Assert.All(resources, resource => Assert.Empty(resource.ReferencedNames));
        var flow = Assert.IsType<GraphFlowDto>(Assert.Single(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraphFlow").Arguments[0]);
        var edge = Assert.Single(flow.Edges);
        Assert.Equal(("frontend-TestId", "api-TestId", false, false), (edge.Source, edge.Target, edge.IsActive, edge.IsAsync));
        Assert.Null(flow.Window);
        Assert.Equal(["Healthy"], cut.FindAll(".graph-flow-legend li").Select(item => item.TextContent.Trim()));
        Assert.Empty(cut.FindAll(".graph-flow-empty"));
        Assert.Contains("1", cut.Find(".trace-id").TextContent);
    }

    [Fact]
    public async Task Render_ResourcesTheAppHostDoesntKnow_AreDrawnFromTheirTelemetry()
    {
        var module = SetupDialogServices(dashboardResources: []);
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50), kind: Span.Types.SpanKind.Client)),
            CreateResourceSpans("api", CreateSpan("1", "1-2", s_testTime.AddMilliseconds(1), s_testTime.AddMilliseconds(40), parentSpanId: "1-1", kind: Span.Types.SpanKind.Server)));

        var cut = Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));

        await WaitForGraphCallAsync(module, "updateResourcesGraphFlow");
        var resources = Assert.IsAssignableFrom<IReadOnlyList<ResourceDto>>(Assert.Single(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraph").Arguments[0]);
        Assert.Equal(
            ["telemetry:8:frontend:6:TestId", "telemetry:3:api:6:TestId"],
            resources.Select(resource => resource.Name));
        // There is no state to show for what the app host doesn't have.
        Assert.All(resources, resource => Assert.Empty(resource.StateIcon.Path));
        var flow = Assert.IsType<GraphFlowDto>(Assert.Single(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraphFlow").Arguments[0]);
        Assert.Single(flow.Edges);
    }

    [Fact]
    public async Task Render_TraceInOneResource_SaysThereAreNoCalls()
    {
        var module = SetupDialogServices();
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend",
                CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50)),
                CreateSpan("1", "1-2", s_testTime.AddMilliseconds(1), s_testTime.AddMilliseconds(40), parentSpanId: "1-1")));

        var cut = Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));

        await WaitForGraphCallAsync(module, "updateResourcesGraphFlow");
        Assert.Equal("This trace made no calls between resources", cut.Find(".graph-flow-empty").TextContent);
        Assert.Empty(cut.FindAll(".graph-flow-legend"));
        var flow = Assert.IsType<GraphFlowDto>(Assert.Single(module.Invocations, invocation => invocation.Identifier == "updateResourcesGraphFlow").Arguments[0]);
        Assert.Empty(flow.Edges);
    }

    [Fact]
    public async Task Dispose_ReleasesTheGraph()
    {
        var module = SetupDialogServices();
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50))));
        var cut = Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));
        await WaitForGraphCallAsync(module, "updateResourcesGraphFlow");

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());

        // The graph script is shared by the page, so it only stops what this dialog started when it is told to.
        var initialize = Assert.Single(module.Invocations, invocation => invocation.Identifier == "initializeResourcesGraph");
        var dispose = Assert.Single(module.Invocations, invocation => invocation.Identifier == "disposeResourcesGraph");
        Assert.Equal(Assert.IsType<string>(initialize.Arguments[1]), Assert.Single(dispose.Arguments));
    }

    [Fact]
    public async Task Dispose_WhileModuleImportIsPending_DisposesTheLateModuleWithoutInitializingTheGraph()
    {
        var importTcs = new TaskCompletionSource<IJSObjectReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        var importStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<IJSRuntime>(new InterceptingJSRuntime(JSInterop.JSRuntime, (identifier, args) =>
        {
            if (identifier == "import" && args is ["/js/app-resourcegraph.js"])
            {
                importStartedTcs.TrySetResult();
                return new ValueTask<IJSObjectReference>(importTcs.Task);
            }

            return null;
        }));
        SetupDialogServices();
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50))));
        var cut = Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));
        await importStartedTcs.Task.DefaultTimeout();

        var disposalTask = cut.Instance.DisposeAsync().AsTask();
        Assert.False(disposalTask.IsCompleted);

        var lateModule = new TrackingJSObjectReference();
        importTcs.SetResult(lateModule);
        await disposalTask.DefaultTimeout();

        Assert.True(lateModule.IsDisposed);
        Assert.Empty(lateModule.InvokedIdentifiers);
    }

    [Fact]
    public async Task Interop_SelectingAResourceOrItsCalls_HasNothingToDo()
    {
        var module = SetupDialogServices();
        var trace = await AddTraceAsync(
            CreateResourceSpans("frontend", CreateSpan("1", "1-1", s_testTime, s_testTime.AddMilliseconds(50))));
        Render<TraceGraphDialog>(builder => builder.Add(p => p.Content, trace));
        await WaitForGraphCallAsync(module, "initializeResourcesGraph");
        var reference = Assert.IsType<DotNetObjectReference<TraceGraphDialog.TraceGraphDialogInterop>>(
            Assert.Single(module.Invocations, invocation => invocation.Identifier == "initializeResourcesGraph").Arguments[0]);

        await reference.Value.SelectResource("frontend-TestId");
        await reference.Value.SelectFlowEdge("frontend-TestId", "api-TestId");

        // A menu is only opened when this says that one is shown.
        Assert.False(await reference.Value.ResourceContextMenu("frontend-TestId", 10, 10, null));
    }

    // The graph is sent what it draws from after-render work that doesn't render again, so waiting for a render
    // to check would miss it.
    private static async Task WaitForGraphCallAsync(BunitJSModuleInterop module, string identifier)
    {
        using var timeout = new CancellationTokenSource(DefaultWaitTimeout);
        while (!module.Invocations.Any(invocation => invocation.Identifier == identifier))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private BunitJSModuleInterop SetupDialogServices(IList<ResourceViewModel>? dashboardResources = null)
    {
        var module = JSInterop.SetupModule("/js/app-resourcegraph.js");
        module.Mode = JSRuntimeMode.Loose;

        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        Services.AddSingleton<IconResolver>();
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(
            isEnabled: true,
            initialResources: dashboardResources ??
            [
                ModelTestHelpers.CreateResource("frontend-TestId", displayName: "frontend", state: KnownResourceState.Running, resourceType: "Project"),
                ModelTestHelpers.CreateResource("api-TestId", displayName: "api", state: KnownResourceState.Running, resourceType: "Project")
            ],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        return module;
    }

    private async Task<OtlpTrace> AddTraceAsync(params ResourceSpans[] resourceSpans)
    {
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        var spans = new RepeatedField<ResourceSpans>();
        spans.AddRange(resourceSpans);
        await repository.AddTracesAsync(new AddContext(), spans);

        var trace = repository.GetTrace(GetHexId("1"));
        Assert.NotNull(trace);
        return trace;
    }

    private static ResourceSpans CreateResourceSpans(string name, params Span[] spans) => new()
    {
        Resource = CreateResource(name: name),
        ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { spans } } }
    };
}
