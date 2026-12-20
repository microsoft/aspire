// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
[UseCulture("en-US")]
public class ResourceRowAvailabilityTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("/resources", null)]
    [DataRow("/consolelogs", "Parameters do not produce console logs.")]
    [DataRow("/structuredlogs", "Parameters do not produce structured logs. Select to view this parameter's overview.")]
    [DataRow("/traces", "Parameters do not produce traces. Select to view this parameter's overview.")]
    [DataRow("/metrics", "Parameters do not produce metrics. Select to view this parameter's overview.")]
    [DataRow("/terminals", "Parameters do not support terminal sessions. Select to view this parameter's overview.")]
    public async Task ParameterRows_ReflectCurrentTabAndRemainNavigable(string url, string? reason)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("key", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);

        var row = cut.Find("[data-resource-name='key']");
        var link = row.QuerySelector(".resource-row-link")!;
        var unavailable = reason is not null;
        Assert.AreEqual(unavailable, row.ClassList.Contains("resource-row-unavailable"));
        Assert.AreEqual(reason, link.GetAttribute("data-resource-unavailable-reason"));
        Assert.AreEqual(reason, link.GetAttribute("data-tooltip"));
        if (reason is not null)
        {
            Assert.Contains(reason, link.GetAttribute("aria-description")!);
        }
        Assert.IsFalse(link.HasAttribute("disabled"));
        Assert.IsFalse(link.HasAttribute("aria-disabled"));
        Assert.IsFalse(link.HasAttribute("tabindex"));
        var expectedUrl = url == "/consolelogs" ? "/consolelogs/resource/key" : "/resources/key";
        Assert.AreEqual(expectedUrl, link.GetAttribute("href"));

        await link.ClickAsync();
        cut.Render();

        Assert.AreEqual(expectedUrl.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreSequenceEqual(["key"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(url == "/consolelogs", cut.Find("[data-resource-name='key']").ClassList.Contains("resource-row-unavailable"));
        Assert.AreEqual(url == "/consolelogs" ? reason : null, cut.Find("[data-resource-name='key'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
    }

    [TestMethod]
    public async Task TelemetrySourceRow_OnConsoleLogs_IsUnavailableAndStaysOnConsoleLogs()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await TelemetryHelpSetupHelpers.AddSignalAsync(Services.GetRequiredService<SqliteTelemetryRepository>(), AspireDataType.StructuredLogs);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/consolelogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-row-kind-telemetry")));
        await UseComfortableDensityAsync(cut);

        var row = cut.Find(".resource-row-kind-telemetry");
        var link = row.QuerySelector(".resource-row-link")!;
        Assert.IsTrue(row.ClassList.Contains("resource-row-unavailable"));
        Assert.AreEqual(Resources.Layout.ResourcePaneTelemetrySourceNoConsoleLogs, link.GetAttribute("data-resource-unavailable-reason"));
        Assert.AreEqual("/consolelogs/resource/test", link.GetAttribute("href"));

        await link.ClickAsync();
        cut.Render();

        Assert.AreEqual("consolelogs/resource/test", navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreSequenceEqual(["test"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("test", cut.Instance.SelectedTelemetryOnlyResource?.Name);
    }

    [TestMethod]
    public async Task CompactDensity_UnavailableRowKeepsReasonWithoutBadge()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("test-TestId")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);
        // Rows have no availability badge at any density: an unavailable row is muted instead.
        Assert.IsEmpty(cut.FindAll("[data-resource-name='test-TestId'] .resource-row-availability"));

        await cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Compact));

        // A single-line row stays muted and keeps the reason in its tooltip and accessible description.
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".resource-pane-list.density-compact")));
        var row = cut.Find("[data-resource-name='test-TestId']");
        var link = row.QuerySelector(".resource-row-link")!;
        Assert.IsEmpty(row.QuerySelectorAll(".resource-row-availability"));
        Assert.IsTrue(row.ClassList.Contains("resource-row-unavailable"));
        Assert.AreEqual(Resources.Layout.ResourcePaneNoStructuredLogs, link.GetAttribute("data-tooltip"));
        Assert.Contains(Resources.Layout.ResourcePaneNoStructuredLogs, link.GetAttribute("aria-description")!);
    }

    [TestMethod]
    public async Task ClosedContent_ShowsEveryRowAvailableUntilAViewOpens()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("test-TestId"), ModelTestHelpers.CreateResource("key", resourceType: KnownResourceTypes.Parameter)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var header = Render<SectionOutlet>(p => p.Add(o => o.SectionName, MainLayout.HeaderContextSectionName));
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);
        Assert.AreSequenceEqual(["test-TestId", "key"], GetUnavailableRows());

        // Showing the full resource list leaves no view selected, so nothing is unavailable for it any more. The data
        // tabs have no close button for it (the full list lives on the Overview tab), so the test opens it directly.
        ResourceSetupHelpers.ToggleResourceList(cut);
        cut.Render();
        Assert.IsTrue(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.IsEmpty(GetUnavailableRows());
        Assert.IsEmpty(cut.FindAll(".resource-row-availability"));
        Assert.IsNull(cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-tooltip"));

        // Opening the view again shows which rows have nothing for it.
        await header.Find("#tab-StructuredLogs").ClickAsync(new MouseEventArgs());
        cut.Render();
        Assert.IsFalse(cut.Find(".resources-layout").ClassList.Contains("pane-full-canvas"));
        Assert.AreSequenceEqual(["test-TestId", "key"], GetUnavailableRows());

        IEnumerable<string?> GetUnavailableRows() =>
            cut.FindAll(".resource-row.resource-row-unavailable").Select(row => row.GetAttribute("data-resource-name"));
    }

    [TestMethod]
    [DataRow(AspireDataType.StructuredLogs, "/structuredlogs", "/structuredlogs/resource/test-TestId")]
    [DataRow(AspireDataType.Traces, "/traces", "/traces/resource/test-TestId")]
    [DataRow(AspireDataType.Metrics, "/metrics", "/metrics/resource/test-TestId")]
    public async Task SignalAvailability_UpdatesWithoutChangingSelectionOrNavigation(AspireDataType signal, string url, string selectedUrl)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("test-TestId")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, client);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);
        var tooltip = signal switch
        {
            AspireDataType.StructuredLogs => Resources.Layout.ResourcePaneNoStructuredLogs,
            AspireDataType.Traces => Resources.Layout.ResourcePaneNoTraces,
            _ => Resources.Layout.ResourcePaneNoMetrics
        };
        var link = cut.Find("[data-resource-name='test-TestId'] .resource-row-link");
        Assert.AreEqual(tooltip, link.GetAttribute("data-resource-unavailable-reason"));
        Assert.AreEqual(tooltip, link.GetAttribute("data-tooltip"));
        Assert.Contains(tooltip, link.GetAttribute("aria-description")!);
        Assert.IsFalse(link.HasAttribute("aria-disabled"));

        await link.ClickAsync();
        cut.Render();
        Assert.AreEqual(selectedUrl.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreSequenceEqual(["test-TestId"], cut.Instance.SelectedResourceNames);
        Assert.IsTrue(cut.Find("[data-resource-name='test-TestId']").ClassList.Contains("selected"));
        Assert.IsTrue(cut.Find("[data-resource-name='test-TestId']").ClassList.Contains("resource-row-unavailable"));
        Assert.IsEmpty(cut.Instance.GetSelectionTelemetryKeys(null)!);

        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await TelemetryHelpSetupHelpers.AddSignalAsync(repository, signal);
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.Find("[data-resource-name='test-TestId']").ClassList.Contains("resource-row-unavailable"));
            Assert.IsNull(cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-tooltip"));
            Assert.IsNull(cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
        });
        Assert.AreEqual(selectedUrl.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreSequenceEqual(["test-TestId"], cut.Instance.SelectedResourceNames);
        Assert.AreSequenceEqual(["test-TestId"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.GetCompositeName()));

        await repository.ClearSelectedSignalsAsync(new() { ["test-TestId"] = [signal] });
        cut.WaitForAssertion(() => Assert.AreEqual(tooltip, cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-tooltip")));
        Assert.AreEqual(tooltip, cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
        Assert.AreSequenceEqual(["test-TestId"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(selectedUrl.TrimStart('/'), navigation.ToBaseRelativePath(navigation.Uri));
        Assert.AreEqual(1, client.ResourceSubscriptionCount);
    }

    [TestMethod]
    [DataRow(AspireDataType.StructuredLogs, "/structuredlogs")]
    [DataRow(AspireDataType.Traces, "/traces")]
    public async Task RetentionEvictsLastItem_RestoresUnavailableStateWithoutChangingSelection(AspireDataType signal, string url)
    {
        var reason = signal == AspireDataType.StructuredLogs ? Resources.Layout.ResourcePaneNoStructuredLogs : Resources.Layout.ResourcePaneNoTraces;
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("test-TestId")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(new DashboardOptions
            {
                TelemetryLimits = { MaxLogCount = 1, MaxTraceCount = 1 }
            })));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await TelemetryHelpSetupHelpers.AddSignalAsync(repository, signal);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);
        Assert.IsEmpty(cut.FindAll("[data-resource-name='test-TestId'] .resource-row-availability"));
        await cut.Find("[data-resource-name='test-TestId'] .resource-row-link").ClickAsync();
        cut.Render();
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["test-TestId"], cut.Instance.SelectedResourceNames));
        var selectedUri = navigation.Uri;

        if (signal == AspireDataType.StructuredLogs)
        {
            await repository.AddLogsAsync(new(),
            [
                new ResourceLogs
                {
                    Resource = CreateResource("other"),
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(time: DateTime.UtcNow.AddDays(1)) } } }
                }
            ]);
        }
        else
        {
            await repository.AddTracesAsync(new(),
            [
                new ResourceSpans
                {
                    Resource = CreateResource("other"),
                    ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan("other-trace", "other-span", DateTime.UnixEpoch.AddDays(1), DateTime.UnixEpoch.AddDays(1).AddSeconds(1)) } } }
                }
            ]);
        }

        cut.WaitForAssertion(() => Assert.AreEqual(reason,
            cut.Find("[data-resource-name='test-TestId'] .resource-row-link").GetAttribute("data-resource-unavailable-reason")));
        Assert.AreSequenceEqual(["test-TestId"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual(selectedUri, navigation.Uri);
        var resource = repository.GetResourceByCompositeName("test-TestId")!;
        Assert.IsTrue(signal == AspireDataType.StructuredLogs ? resource.HasLogs : resource.HasTraces);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow(AspireDataType.StructuredLogs, false)]
    [DataRow(AspireDataType.Metrics, false)]
    [DataRow(AspireDataType.StructuredLogs, true)]
    [DataRow(AspireDataType.Metrics, true)]
    public async Task Peer_IsAvailableForTracesUntilItsOutgoingSpanIsCleared(AspireDataType? reportedSignal, bool reportAfterSpan)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("cache",
                urls: [new("tcp", new Uri("tcp://localhost:6379"), false, false, UrlDisplayPropertiesViewModel.Empty)])],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>),
            configureServices: services => services.AddSingleton<IOutgoingPeerResolver, ResourceOutgoingPeerResolver>());
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        KeyValuePair<string, string>[] attributes = [KeyValuePair.Create("peer.service", "localhost:6379")];
        var resolver = Services.GetRequiredService<IOutgoingPeerResolver>();
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => Task.FromResult(resolver.TryResolvePeer(attributes, out _, out _)),
            "The resource peer resolver did not receive its initial resource snapshot.");
        if (reportedSignal is not null && !reportAfterSpan)
        {
            await AddPeerSignalAsync();
        }
        await repository.AddTracesAsync(new(),
        [
            new ResourceSpans
            {
                Resource = CreateResource("api"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan("trace", "span", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1),
                                attributes: attributes, kind: Span.Types.SpanKind.Client)
                        }
                    }
                }
            }
        ]);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/traces/resource/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);

        Assert.AreEqual(reportedSignal is null || reportAfterSpan, repository.GetResourceByCompositeName("cache")!.UninstrumentedPeer);
        Assert.IsFalse(cut.Find("[data-resource-name='cache']").ClassList.Contains("resource-row-unavailable"));
        Assert.IsNull(cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
        Assert.AreSequenceEqual(["cache"], cut.Instance.GetSelectionTelemetryKeys(null)!.Select(key => key.Name));

        if (reportedSignal is not null && reportAfterSpan)
        {
            await AddPeerSignalAsync();
            cut.WaitForAssertion(() =>
            {
                Assert.IsFalse(repository.GetResourceByCompositeName("cache")!.UninstrumentedPeer);
                Assert.IsFalse(cut.Find("[data-resource-name='cache']").ClassList.Contains("resource-row-unavailable"));
                Assert.IsNull(cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
            });
        }

        var traces = await repository.GetTracesAsync(GetTracesRequest.ForResourceKey(new("cache", null)), CancellationToken.None);
        Assert.ContainsSingle(traces.PagedResult.Items);
        await repository.ClearSelectedSignalsAsync(new() { ["api-TestId"] = [AspireDataType.Traces] });
        cut.WaitForAssertion(() => Assert.AreEqual(Resources.Layout.ResourcePaneNoTraces,
            cut.Find("[data-resource-name='cache'] .resource-row-link").GetAttribute("data-resource-unavailable-reason")));
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);

        Task AddPeerSignalAsync()
        {
            var peer = CreateResource("cache");
            peer.Attributes.Remove(peer.Attributes.Single(attribute => attribute.Key == "service.instance.id"));
            return reportedSignal switch
            {
                AspireDataType.StructuredLogs => repository.AddLogsAsync(new(),
                [
                    new ResourceLogs
                    {
                        Resource = peer,
                        ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: "Peer log") } } }
                    }
                ]),
                AspireDataType.Metrics => repository.AddMetricsAsync(new(),
                [
                    new ResourceMetrics
                    {
                        Resource = peer,
                        ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(), Metrics = { CreateSumMetric("peer.requests", DateTime.UnixEpoch) } } }
                    }
                ]),
                _ => throw new InvalidOperationException("The test must specify a peer signal.")
            };
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AmbiguousCompositeNames_DoNotBreakLayoutOrAssociateAnArbitrarySource(bool appModelEnabled, bool addCollisionAfterRender)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: appModelEnabled,
            initialResources: [ModelTestHelpers.CreateResource("api-a-1")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await AddSourceAsync("api-a", "1");
        if (!addCollisionAfterRender)
        {
            await AddSourceAsync("api", "a-1");
        }
        Services.GetRequiredService<NavigationManager>().NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);
        if (addCollisionAfterRender)
        {
            await AddSourceAsync("api", "a-1");
        }
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, repository.GetResources().Count);
            Assert.AreEqual(2, cut.FindAll(".resource-row-kind-telemetry").Count);
            if (appModelEnabled)
            {
                Assert.AreEqual(Resources.Layout.ResourcePaneNoStructuredLogs,
                    cut.Find(".resource-row-kind-resource[data-resource-name='api-a-1'] .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
                Assert.IsEmpty(cut.Instance.GetSelectionTelemetryKeys(["api-a-1"])!);
            }
        });

        Task AddSourceAsync(string name, string instanceId) => repository.AddLogsAsync(new(),
        [
            new ResourceLogs
            {
                Resource = CreateResource(name, instanceId),
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: name) } } }
            }
        ]);
    }

    [TestMethod]
    public async Task OtherSignals_DoNotMakeStructuredLogsAvailableForTelemetryOnlyRows()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: false));
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await TelemetryHelpSetupHelpers.AddSignalAsync(repository, AspireDataType.Metrics);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/structuredlogs");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);

        Assert.AreEqual(Resources.Layout.ResourcePaneNoStructuredLogs, cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("data-tooltip"));
        Assert.AreEqual(Resources.Layout.ResourcePaneNoStructuredLogs, cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
        await cut.Find(".resource-row-kind-telemetry .resource-row-link").ClickAsync();
        cut.Render();
        Assert.AreSequenceEqual(["test"], cut.Instance.SelectedResourceNames);
        Assert.AreEqual("structuredlogs/resource/test", navigation.ToBaseRelativePath(navigation.Uri));

        await TelemetryHelpSetupHelpers.AddSignalAsync(repository, AspireDataType.StructuredLogs);
        cut.WaitForAssertion(() => Assert.IsNull(cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("data-tooltip")));
        Assert.IsNull(cut.Find(".resource-row-kind-telemetry .resource-row-link").GetAttribute("data-resource-unavailable-reason"));
        Assert.AreSequenceEqual(["test"], cut.Instance.SelectedResourceNames);
    }

    [TestMethod]
    [DataRow("/structuredlogs", false)]
    [DataRow("/traces", true)]
    [DataRow("/metrics", true)]
    [DataRow("/consolelogs", false)]
    [DataRow("/terminals", true)]
    public async Task AvailableLogs_DoNotImplyOtherSignalsOrTerminalCapability(string url, bool unavailable)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesLayout(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("test-TestId")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        await TelemetryHelpSetupHelpers.AddSignalAsync(Services.GetRequiredService<SqliteTelemetryRepository>(), AspireDataType.StructuredLogs);
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance.IsLoaded));
        await UseComfortableDensityAsync(cut);

        Assert.AreEqual(unavailable, cut.Find("[data-resource-name='test-TestId']").ClassList.Contains("resource-row-unavailable"));
    }

    // The "No logs" and "Not applicable" badges are on the second line of a row.
    private Task UseComfortableDensityAsync(IRenderedComponent<ResourcesLayout> cut) =>
        cut.InvokeAsync(() => Services.GetRequiredService<DashboardViewPreferences>().SetDensityAsync(ResourceListDensity.Comfortable));
}
