// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Utils;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.DashboardModel;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Playwright;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class ResourcePanelNavigationTests(ResourcePanelNavigationTests.NavigationResourcesFixture fixture)
    : PlaywrightTestsBase<ResourcePanelNavigationTests.NavigationResourcesFixture>(fixture)
{
    [Theory]
    [InlineData(320, 740)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(769, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task ResourceNavigation_HomeOrDropdownReturnsToListAndSelectAllReopensContent(int width, int height)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.GotoAsync("/resources/tag-a");
            var pane = page.Locator(".resource-pane");
            var content = page.Locator(".resource-content");
            var picker = page.Locator(".resource-picker");
            var row = pane.Locator("[data-resource-name='tag-b'] .resource-row-link");

            if (width <= 768)
            {
                await Assertions.Expect(picker).ToBeVisibleAsync();
                await picker.ClickAsync();
                await Assertions.Expect(row).ToBeVisibleAsync();
                await Assertions.Expect(content).Not.ToBeVisibleAsync();
                await Assertions.Expect(content).ToHaveAttributeAsync("inert", "");
                await pane.GetByRole(AriaRole.Button, new() { Name = Resources.Layout.ResourcePaneClose, Exact = true }).ClickAsync();
                await Assertions.Expect(picker).ToBeVisibleAsync();
                await Assertions.Expect(content).ToBeVisibleAsync();
                await picker.ClickAsync();
            }
            else
            {
                await Assertions.Expect(picker).ToHaveCountAsync(0);
                await ResourcePaneNavigation.GoHomeAsync(page);
                await Assertions.Expect(content).Not.ToBeVisibleAsync();
            }

            await Assertions.Expect(page.Locator(".resource-pane-canvas-toggle")).ToHaveCountAsync(0);
            await row.ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/resources/tag-b$"));
            await Assertions.Expect(content).ToBeVisibleAsync();
            await Assertions.Expect(content).Not.ToHaveAttributeAsync("inert", "");

            if (width <= 768)
            {
                await picker.ClickAsync();
            }
            else
            {
                await ResourcePaneNavigation.GoHomeAsync(page);
            }
            await pane.Locator(".resource-row-all .resource-row-link").ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/resources$"));
            await Assertions.Expect(content).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".pane-full-canvas,.drawer-open")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Sidebar_ScrollsToSelectedRowOnOpenAndNavigation()
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 900);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });

            var list = page.Locator(".resources-layout > .resource-pane .resource-pane-list");
            var parameter = list.Locator("[data-resource-name='api-key'] .resource-row-link");
            var firstResource = list.Locator("[data-resource-name='tag-a'] .resource-row-link");

            // Parameters appear after the resources and start below the fold on a fresh page.
            await page.GotoAsync("/resources/api-key");
            await Assertions.Expect(parameter).ToHaveAttributeAsync("aria-current", "page");
            await Assertions.Expect(parameter).ToBeInViewportAsync(new() { Ratio = 1 });
            await Assertions.Expect(firstResource).Not.ToBeInViewportAsync();

            // Navigate without clicking a sidebar row: Playwright would scroll that row into view itself.
            await page.EvaluateAsync("path => Blazor.navigateTo(path)", "/resources/tag-a");
            await Assertions.Expect(firstResource).ToHaveAttributeAsync("aria-current", "page");
            await Assertions.Expect(firstResource).ToBeInViewportAsync(new() { Ratio = 1 });
            await Assertions.Expect(parameter).Not.ToBeInViewportAsync();
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Picker_ScrollsToSelectedRowOnOpenInShortViewport()
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 420);
            await page.AddInitScriptAsync($"localStorage.setItem('{BrowserStorageKeys.ResourcePaneCollapsed}', 'true')");
            await page.GotoAsync("/resources/api-key");

            await page.Locator("#resourcePanePickerButton").ClickAsync();
            var popup = page.Locator(".resource-picker-popover:popover-open");
            var parameter = popup.Locator("[data-resource-name='api-key'] .resource-row-link");
            var shortcut = popup.Locator(".resource-row-all-copy");
            await Assertions.Expect(parameter).ToHaveAttributeAsync("aria-current", "page");
            await Assertions.Expect(popup.GetByRole(AriaRole.Searchbox)).ToBeFocusedAsync();
            await Assertions.Expect(parameter).ToBeInViewportAsync(new() { Ratio = 1 });
            await Assertions.Expect(shortcut).ToBeInViewportAsync();

            await page.SetViewportSizeAsync(1440, 320);
            await Assertions.Expect(shortcut).ToHaveCountAsync(0);
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(popup).ToHaveCountAsync(0);
            await page.Locator("#resourcePanePickerButton").ClickAsync();
            await Assertions.Expect(parameter).ToBeInViewportAsync(new() { Ratio = 1 });
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Sidebar_ModifierSelectionKeepsClickedRowInView()
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 440);
            await page.GotoAsync("/resources/tag-a");
            var list = page.Locator(".resources-layout > .resource-pane .resource-pane-list");
            var first = list.Locator("[data-resource-name='tag-a'] .resource-row-link");
            var last = list.Locator("[data-resource-name='worker-40'] .resource-row-link");
            await Assertions.Expect(first).ToHaveAttributeAsync("aria-current", "page");
            await last.ScrollIntoViewIfNeededAsync();
            await Assertions.Expect(list.Locator(".resource-row-all-copy")).ToBeInViewportAsync();

            await last.ClickAsync(new() { Modifiers = [KeyboardModifier.ControlOrMeta] });
            await Assertions.Expect(first).ToHaveAttributeAsync("aria-current", "true");
            await Assertions.Expect(last).ToHaveAttributeAsync("aria-current", "true");
            await Assertions.Expect(last).ToBeInViewportAsync(new() { Ratio = 1 });
            await Assertions.Expect(first).Not.ToBeInViewportAsync();
        });
    }

    [Theory]
    [InlineData(320, 740)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task ResourceDrawer_ScrollsOnlyListAndKeepsFiltersAvailable(int width, int height)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.GotoAsync("/resources/tag-a");
            await page.Locator(".resource-picker").ClickAsync();
            var list = page.Locator(".resource-pane-list");
            await Assertions.Expect(list.Locator("[data-resource-name='tag-a']").First).ToBeVisibleAsync();
            var header = page.Locator(".resource-pane-head");
            var headerBefore = await header.EvaluateAsync<double>("header => header.getBoundingClientRect().top - header.closest('.resource-pane').getBoundingClientRect().top");
            Assert.True(await list.EvaluateAsync<bool>("list => list.scrollHeight > list.clientHeight"));
            await list.EvaluateAsync("list => list.scrollTop = list.scrollHeight");
            Assert.True(await list.EvaluateAsync<bool>("list => list.scrollTop > 0"));
            Assert.Equal(headerBefore, await header.EvaluateAsync<double>("header => header.getBoundingClientRect().top - header.closest('.resource-pane').getBoundingClientRect().top"));
            await Assertions.Expect(header.GetByRole(AriaRole.Searchbox)).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".resource-content")).Not.ToBeVisibleAsync();
            var overflowing = await page.Locator(".resource-pane").EvaluateAsync<bool>("pane => pane.scrollWidth > pane.clientWidth");
            Assert.False(overflowing);
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task AllResources_RevealsShortcutAfterScrollingAway(bool usePicker)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 900);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            if (usePicker)
            {
                await page.AddInitScriptAsync($"localStorage.setItem('{BrowserStorageKeys.ResourcePaneCollapsed}', 'true')");
            }

            await page.GotoAsync(usePicker ? "/resources/tag-a" : "/");
            if (usePicker)
            {
                await page.Locator("#resourcePanePickerButton").ClickAsync();
            }

            var list = page.Locator(usePicker
                ? ".resource-picker-popover:popover-open .resource-pane-list"
                : ".pane-full-canvas .resource-pane-list");
            var original = list.Locator(".resource-row-all");
            var shortcut = list.Locator(".resource-row-all-copy");
            await Assertions.Expect(list.Locator("[data-resource-name='worker-40']")).ToBeAttachedAsync();
            await Assertions.Expect(original).ToBeInViewportAsync(new() { Ratio = 1 });
            await Assertions.Expect(shortcut).ToHaveCountAsync(0);

            await page.Clock.InstallAsync();
            await page.Clock.PauseAtAsync(DateTime.UtcNow.AddMinutes(1));
            const string scroll = """
                (list, visibleFraction) => new Promise(resolve => {
                    const row = list.querySelector('.resource-row-all');
                    const observer = new IntersectionObserver(([entry]) => {
                        observer.disconnect();
                        resolve(entry.intersectionRatio);
                    }, { root: list });
                    observer.observe(row);
                    const bounds = row.getBoundingClientRect();
                    const listTop = list.getBoundingClientRect().top + list.clientTop;
                    list.scrollTop = visibleFraction === 0
                        ? list.scrollHeight
                        : list.scrollTop + bounds.bottom - listTop - bounds.height * visibleFraction;
                })
                """;

            Assert.Equal(0d, await list.EvaluateAsync<double>(scroll, 0));
            await page.Clock.RunForAsync(399);
            await Assertions.Expect(shortcut).ToHaveCountAsync(0);
            await page.Clock.RunForAsync(1);
            await Assertions.Expect(shortcut).ToBeInViewportAsync(new() { Ratio = 1 });
            Assert.Equal(0d, await shortcut.EvaluateAsync<double>("row => row.getBoundingClientRect().top - row.closest('nav').getBoundingClientRect().top"), precision: 1);
            Assert.Equal("none", await shortcut.EvaluateAsync<string>("row => getComputedStyle(row, '::after').content"));

            await list.EvaluateAsync("""
                list => new Promise(resolve => {
                    list.addEventListener('scroll', () => resolve(), { once: true });
                    list.scrollTop = 2;
                })
                """);
            await Assertions.Expect(shortcut).ToHaveCountAsync(1);
            await list.EvaluateAsync("list => list.scrollTop = 1");
            await Assertions.Expect(shortcut).ToHaveCountAsync(0);

            await list.EvaluateAsync(scroll, 0);
            await page.Clock.RunForAsync(200);
            Assert.InRange(await list.EvaluateAsync<double>(scroll, 0.4), 0.35, 0.45);
            await list.EvaluateAsync(scroll, 0);
            await page.Clock.RunForAsync(200);
            await Assertions.Expect(shortcut).ToHaveCountAsync(0);
            await page.Clock.RunForAsync(200);
            await Assertions.Expect(shortcut).ToBeInViewportAsync(new() { Ratio = 1 });
            await page.Clock.ResumeAsync();
            await shortcut.GetByRole(AriaRole.Link, new() { Name = "All resources", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/resources$"));
            await Assertions.Expect(page.Locator(".resource-picker-popover:popover-open, .pane-full-canvas")).ToHaveCountAsync(0);
        });
    }

    // The data tabs open their content beside the docked list, at their own URLs, without the home table.
    [Theory]
    [InlineData("/traces?type=server")]
    [InlineData("/structuredlogs?logLevel=error")]
    [InlineData("/metrics?duration=30")]
    [InlineData("/traces/detail/missing?resource=tag-a&type=server")]
    [InlineData("/metrics/resource/tag-a/meter/Test")]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task DataTabs_OpenTheirContentBesideTheList(string url)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 900);
            await page.GotoAsync(url);
            await Assertions.Expect(page.Locator(".resources-layout")).ToHaveAttributeAsync("data-pane-interactions-ready", "true");
            await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".detail-page-close")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".pane-full-canvas")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        });
    }

    [Theory]
    [InlineData("/traces/detail/missing", "/traces", 390)]
    [InlineData("/traces/detail/missing", "/traces", 1440)]
    [InlineData("/metrics?meter=Test&duration=30", "/metrics?duration=30", 390)]
    [InlineData("/metrics?meter=Test&duration=30", "/metrics?duration=30", 1440)]
    [InlineData("/metrics?meter=Test&instrument=Requests&duration=30", "/metrics?duration=30", 390)]
    [InlineData("/metrics?meter=Test&instrument=Requests&duration=30", "/metrics?duration=30", 1440)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task SelectAll_FromUnscopedDetailNavigatesToTab(string url, string expectedDestination, int width)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 844);
            await page.GotoAsync(url);
            await Assertions.Expect(page.Locator(".resources-layout")).ToHaveAttributeAsync("data-pane-interactions-ready", "true");
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }

            await page.Locator(".resource-row-all .resource-row-link").ClickAsync();

            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(System.Text.RegularExpressions.Regex.Escape(expectedDestination) + "$"));
            await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".pane-full-canvas,.drawer-open")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        });
    }

    [Theory]
    [InlineData(AspireDataType.StructuredLogs)]
    [InlineData(AspireDataType.Traces)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task ExistingTelemetry_RemainsVisibleWhenAllResourcesViewReloads(AspireDataType signal)
    {
        var writer = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        await writer.ClearSelectedSignalsAsync(new() { ["tag-a"] = [signal] });
        var resource = CreateResource("tag-a");
        resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        var now = DateTime.UtcNow;
        var (path, message) = signal switch
        {
            AspireDataType.StructuredLogs => ("structuredlogs", "Existing sidebar log"),
            AspireDataType.Traces => ("traces", "Test span. Id: preloaded-span"),
            _ => throw new ArgumentOutOfRangeException(nameof(signal))
        };
        await (signal switch
        {
            AspireDataType.StructuredLogs => writer.AddLogsAsync(new(),
            [
                new ResourceLogs
                {
                    Resource = resource,
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: message) } } }
                }
            ]),
            AspireDataType.Traces => writer.AddTracesAsync(new(),
            [
                new ResourceSpans
                {
                    Resource = resource,
                    ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan("preloaded-trace", "preloaded-span", now, now.AddMilliseconds(10)) } } }
                }
            ]),
            _ => throw new ArgumentOutOfRangeException(nameof(signal))
        });
        try
        {
            await RunTestAsync(async page =>
            {
                await page.GotoAsync($"/{path}");
                await Assertions.Expect(page.GetByRole(AriaRole.Gridcell, new() { Name = message })).ToBeVisibleAsync();
                await page.ReloadAsync();
                await Assertions.Expect(page.GetByRole(AriaRole.Gridcell, new() { Name = message })).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator(".resource-row-all.selected")).ToHaveCountAsync(1);
                await Assertions.Expect(page.Locator(".resource-row.selected[data-resource-name]")).ToHaveCountAsync(0);
                await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
            });
        }
        finally
        {
            await writer.ClearSelectedSignalsAsync(new() { ["tag-a"] = [signal] });
        }
    }

    [Theory]
    [InlineData(390, AspireDataType.StructuredLogs)]
    [InlineData(768, AspireDataType.StructuredLogs)]
    [InlineData(1440, AspireDataType.StructuredLogs)]
    [InlineData(390, AspireDataType.Traces)]
    [InlineData(768, AspireDataType.Traces)]
    [InlineData(1440, AspireDataType.Traces)]
    [InlineData(390, AspireDataType.Metrics)]
    [InlineData(768, AspireDataType.Metrics)]
    [InlineData(1440, AspireDataType.Metrics)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task UnavailableRows_RemainInteractiveAndUpdateWhenSignalsArriveAndClear(int width, AspireDataType signal)
    {
        var writer = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        var (path, reason) = signal switch
        {
            AspireDataType.StructuredLogs => ("structuredlogs", Resources.Layout.ResourcePaneNoStructuredLogs),
            AspireDataType.Traces => ("traces", Resources.Layout.ResourcePaneNoTraces),
            AspireDataType.Metrics => ("metrics", Resources.Layout.ResourcePaneNoMetrics),
            _ => throw new ArgumentOutOfRangeException(nameof(signal))
        };
        // The metrics page keeps its duration in the URLs it generates for a selection.
        var query = signal == AspireDataType.Metrics ? @"\?duration=5" : "";
        await writer.ClearSelectedSignalsAsync(new() { ["tag-a"] = [signal] });
        if (signal == AspireDataType.StructuredLogs)
        {
            var otherResource = CreateResource("tag-b");
            otherResource.Attributes.Remove(otherResource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
            await writer.AddLogsAsync(new(),
            [
                new ResourceLogs
                {
                    Resource = otherResource,
                    ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: "Another resource's log") } } }
                }
            ]);
        }
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 844);
            await page.GotoAsync($"/{path}");
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }
            var row = page.Locator("[data-resource-name='tag-a']");
            var link = row.Locator(".resource-row-link");
            await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
            await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", reason);
            await Assertions.Expect(link).ToHaveAttributeAsync("data-tooltip", reason);
            await Assertions.Expect(link).ToBeEnabledAsync();
            Assert.Null(await link.GetAttributeAsync("aria-disabled"));

            var tooltip = page.Locator("aspire-tooltip-provider fluent-tooltip[aria-hidden='false']");
            await link.Locator(".resource-row-name").HoverAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(reason);
            // Moving the pointer away dismisses the hover tooltip. (Escape would close the content on desktop, as its
            // close button does, once no tooltip is shown.)
            await page.Mouse.MoveAsync(1, 1);
            await Assertions.Expect(tooltip).ToBeHiddenAsync();
            await page.Keyboard.PressAsync("Tab");
            await link.FocusAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(reason);
            await link.PressAsync("Enter");
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"/{path}/resource/tag-a{query}$"));
            await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".telemetry-empty-content")).ToBeVisibleAsync();
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }
            await link.Locator(".resource-row-name").HoverAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();

            var resource = CreateResource("tag-a");
            resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
            var now = DateTime.UtcNow;
            await (signal switch
            {
                AspireDataType.StructuredLogs => writer.AddLogsAsync(new(),
                [
                    new ResourceLogs
                    {
                        Resource = resource,
                        ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(message: "Sidebar availability test") } } }
                    }
                ]),
                AspireDataType.Traces => writer.AddTracesAsync(new(),
                [
                    new ResourceSpans
                    {
                        Resource = resource,
                        ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan("availability-trace", "availability-span", now, now.AddMilliseconds(10)) } } }
                    }
                ]),
                AspireDataType.Metrics => writer.AddMetricsAsync(new(),
                [
                    new ResourceMetrics
                    {
                        Resource = resource,
                        ScopeMetrics = { new ScopeMetrics { Scope = CreateScope(), Metrics = { CreateSumMetric("availability.requests", now) } } }
                    }
                ]),
                _ => throw new ArgumentOutOfRangeException(nameof(signal))
            });
            try
            {
                await Assertions.Expect(row).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
                Assert.Null(await link.GetAttributeAsync("data-resource-unavailable-reason"));
                await Assertions.Expect(link).Not.ToHaveAttributeAsync("data-tooltip", reason);
                await Assertions.Expect(tooltip).ToHaveCountAsync(0);
                await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("selected"));
                await Assertions.Expect(link).ToHaveAttributeAsync("aria-current", "page");
                await Assertions.Expect(page.Locator(".resource-row.selected")).ToHaveCountAsync(1);
                await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"/{path}/resource/tag-a{query}$"));
                await Assertions.Expect(page.Locator(".telemetry-empty-content")).Not.ToBeVisibleAsync();
                if (width > 768 && signal == AspireDataType.StructuredLogs)
                {
                    await Assertions.Expect(page.GetByRole(AriaRole.Gridcell, new() { Name = "Sidebar availability test", Exact = false })).ToBeVisibleAsync();
                    await Assertions.Expect(page.GetByText("Another resource's log", new() { Exact = true })).ToHaveCountAsync(0);
                }
            }
            finally
            {
                await writer.ClearSelectedSignalsAsync(new() { ["tag-a"] = [signal], ["tag-b"] = [signal] });
            }
            await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
            await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", reason);
            await Assertions.Expect(link).ToHaveAttributeAsync("data-tooltip", reason);
            await page.Mouse.MoveAsync(1, 1);
            await link.Locator(".resource-row-name").HoverAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(reason);
            await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("selected"));
            await Assertions.Expect(link).ToHaveAttributeAsync("aria-current", "page");
            await Assertions.Expect(page.Locator(".resource-row.selected")).ToHaveCountAsync(1);
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"/{path}/resource/tag-a{query}$"));
            if (width <= 768)
            {
                await page.GetByRole(AriaRole.Button, new() { Name = Resources.Layout.ResourcePaneClose, Exact = true }).ClickAsync();
            }
            await Assertions.Expect(page.Locator(".telemetry-empty-content")).ToBeVisibleAsync();
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }
            await page.Locator("[data-resource-name='tag-b'] .resource-row-link").ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"/{path}/resource/tag-b{query}$"));
            await Assertions.Expect(page.Locator(".telemetry-empty-content")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        });
    }

    [Theory]
    [InlineData(390)]
    [InlineData(768)]
    [InlineData(1440)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task ParameterRows_ExplainEachUnavailableFeatureAndKeyboardSelectionOpensView(int width)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 844);
            foreach (var (path, reason) in new[]
            {
                ("consolelogs", Resources.Layout.ResourcePaneParameterNoConsoleLogs),
                ("structuredlogs", Resources.Layout.ResourcePaneParameterWithoutStructuredLogs),
                ("traces", Resources.Layout.ResourcePaneParameterWithoutTraces),
                ("metrics", Resources.Layout.ResourcePaneParameterWithoutMetrics),
                ("terminals", Resources.Layout.ResourcePaneParameterWithoutTerminal)
            })
            {
                await page.GotoAsync($"/{path}");
                await Assertions.Expect(page.Locator(".resources-layout")).ToHaveAttributeAsync("data-pane-interactions-ready", "true");
                if (width <= 768)
                {
                    await page.Locator(".resource-picker").ClickAsync();
                }
                var row = page.Locator(".resource-row[data-resource-name='api-key']");
                var link = row.Locator(".resource-row-link");
                // Selecting an unavailable row stays on the current tab, which explains why it's empty.
                // The metrics page keeps its duration in the URLs it generates for a selection.
                var expectedUrl = $"/{path}/resource/api-key" + (path == "metrics" ? "?duration=5" : "");
                await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", reason);
                await Assertions.Expect(link).ToHaveAttributeAsync("href", expectedUrl);
                await Assertions.Expect(link).ToHaveAttributeAsync("aria-description", new System.Text.RegularExpressions.Regex(System.Text.RegularExpressions.Regex.Escape(reason)));
                await Assertions.Expect(link).ToBeEnabledAsync();
                Assert.Null(await link.GetAttributeAsync("aria-disabled"));
                await link.ScrollIntoViewIfNeededAsync();
                await page.Mouse.MoveAsync(1, 1);
                await page.Keyboard.PressAsync("Tab");
                await link.FocusAsync();
                var tooltip = page.Locator("aspire-tooltip-provider fluent-tooltip[aria-hidden='false']");
                await Assertions.Expect(tooltip).ToBeVisibleAsync();
                await Assertions.Expect(tooltip).ToHaveTextAsync(reason);
                await link.PressAsync("Enter");
                await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(System.Text.RegularExpressions.Regex.Escape(expectedUrl) + "$"));
                await Assertions.Expect(page.Locator("h1.resource-title")).ToHaveTextAsync("api-key");
                await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();
                if (width <= 768)
                {
                    await page.Locator(".resource-picker").ClickAsync();
                }
                await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
                await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", reason);
                if (path == "consolelogs")
                {
                    await Assertions.Expect(page.Locator(".aspire-page-empty-content .aspire-empty-message")).ToHaveTextAsync(Resources.ConsoleLogs.ConsoleLogsNoLogsForSelectedResource);
                }
                else if (path == "terminals")
                {
                    await Assertions.Expect(page.Locator(".aspire-page-empty-content .aspire-empty-message")).ToHaveTextAsync(Resources.TerminalStrings.TerminalsResourceHasNoTerminal);
                }
                await Assertions.Expect(link).ToHaveAttributeAsync("aria-current", "page");
                await Assertions.Expect(page.Locator(".resource-row.selected")).ToHaveCountAsync(1);
                await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
            }
        });
    }

    [Theory]
    [InlineData(390)]
    [InlineData(768)]
    [InlineData(1440)]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task AvailabilityState_FollowsTabChangesWithoutChangingSelection(int width)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, 844);
            await page.GotoAsync("/structuredlogs/resource/tag-a");
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }
            var row = page.Locator("[data-resource-name='tag-a']");
            var link = row.Locator(".resource-row-link");
            await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", Resources.Layout.ResourcePaneNoStructuredLogs);

            foreach (var (tabId, label, path, reason) in new (string, string, string, string?)[]
            {
                ("Traces", Resources.Layout.NavMenuTracesTab, "traces", Resources.Layout.ResourcePaneNoTraces),
                ("Metrics", Resources.Layout.NavMenuMetricsTab, "metrics", Resources.Layout.ResourcePaneNoMetrics),
                ("Console", Resources.Layout.NavMenuConsoleLogsTab, "consolelogs", null),
                ("StructuredLogs", Resources.StructuredLogs.StructuredLogsHeader, "structuredlogs", Resources.Layout.ResourcePaneNoStructuredLogs)
            })
            {
                if (width <= 768)
                {
                    await page.GetByRole(AriaRole.Button, new() { Name = Resources.Layout.ResourcePaneClose, Exact = true }).ClickAsync();
                    await Assertions.Expect(page.Locator(".resource-content")).ToBeVisibleAsync();
                    // A narrow layout lists the views in the navigation menu instead of a tab strip.
                    var menu = await ResourcePaneNavigation.OpenNavMenuAsync(page);
                    await ResourcePaneNavigation.NavMenuItem(menu, label).ClickAsync();
                }
                else
                {
                    var navigation = page.Locator(".resource-tabs-nav");
                    var tab = navigation.Locator($"#tab-{tabId}");
                    if (await tab.IsVisibleAsync())
                    {
                        await tab.ClickAsync();
                    }
                    else
                    {
                        var compact = navigation.Locator(".resource-tabs-compact-button");
                        await (await compact.IsVisibleAsync() ? compact : navigation.Locator(".resource-tabs-overflow-button")).ClickAsync();
                        await page.Locator($"#tab-{tabId}-menu-item").ClickAsync();
                    }
                }
                await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"/{path}/resource/tag-a$"));
                if (width <= 768)
                {
                    await page.Locator(".resource-picker").ClickAsync();
                }
                if (reason is not null)
                {
                    await Assertions.Expect(row).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
                    await Assertions.Expect(link).ToHaveAttributeAsync("data-resource-unavailable-reason", reason);
                }
                else
                {
                    await Assertions.Expect(row).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("resource-row-unavailable"));
                }
                await Assertions.Expect(link).ToHaveAttributeAsync("aria-current", "page");
            }
        });
    }

    public sealed class NavigationResourcesFixture : DashboardServerFixture
    {
        protected override IReadOnlyList<ResourceViewModel>? Resources =>
        [
            ModelTestHelpers.CreateResource("tag-a", state: KnownResourceState.Running),
            ModelTestHelpers.CreateResource("tag-b", state: KnownResourceState.Running),
            ModelTestHelpers.CreateResource("tag-c", state: KnownResourceState.Running,
                properties: new Dictionary<string, ResourcePropertyViewModel>
                {
                    [KnownProperties.Terminal.Enabled] = new(
                        KnownProperties.Terminal.Enabled,
                        new Value { StringValue = "true" },
                        isValueSensitive: false,
                        knownProperty: null,
                        sortOrder: 0,
                        displayName: null,
                        isHighlighted: false)
                }),
            ModelTestHelpers.CreateResource("api-key", resourceType: KnownResourceTypes.Parameter),
            .. Enumerable.Range(1, 40).Select(i => ModelTestHelpers.CreateResource($"worker-{i:D2}", state: KnownResourceState.Running))
        ];
    }
}
