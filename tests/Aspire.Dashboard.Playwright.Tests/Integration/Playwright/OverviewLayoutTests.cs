// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.Dashboard.Utils;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.Telemetry;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using OpenTelemetry.Proto.Metrics.V1;
using Xunit;
using ResourceStrings = Aspire.Dashboard.Resources.Resources;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public class OverviewLayoutTests(ResourcesTests.ResourcesDashboardServerFixture fixture)
    : PlaywrightTestsBase<ResourcesTests.ResourcesDashboardServerFixture>(fixture)
{
    [Theory]
    [InlineData(320, 740, "Light")]
    [InlineData(320, 740, "Dark")]
    [InlineData(390, 844, "Light")]
    [InlineData(390, 844, "Dark")]
    [InlineData(768, 1024, "Light")]
    [InlineData(768, 1024, "Dark")]
    [InlineData(1440, 900, "Light")]
    [InlineData(1440, 900, "Dark")]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task PinnedMetrics_ChartsFollowValuesAndLinksRemainAccessible(int width, int height, string theme)
    {
        const string instrumentName = "requests.completed";
        var longInstrumentName = $"latency.{new string('x', 100)}";
        var sampleTime = DateTime.UtcNow.AddSeconds(-40);
        var resource = CreateResource("TestResource");
        resource.Attributes.Remove(resource.Attributes.Single(attribute => attribute.Key == OtlpResource.SERVICE_INSTANCE_ID));
        var writer = DashboardServerFixture.DashboardApp.Services.GetRequiredService<ITelemetryRepositoryWriter>();
        await RunTestAsync(async page =>
        {
            try
            {
                await writer.AddMetricsAsync(new(),
                [
                    new ResourceMetrics
                    {
                        Resource = resource,
                        ScopeMetrics =
                        {
                            new ScopeMetrics
                            {
                                Scope = CreateScope("checkout-meter"),
                                Metrics =
                                {
                                    CreateSumMetric(instrumentName, sampleTime, value: 12345),
                                    new Metric
                                    {
                                        Name = longInstrumentName,
                                        Description = "Test metric description",
                                        Unit = "widget",
                                        Histogram = new Histogram
                                        {
                                            AggregationTemporality = AggregationTemporality.Delta,
                                            DataPoints = { HistogramTestHelpers.CreatePoint(sampleTime, sampleTime.AddSeconds(1), [1, 2, 3], [1, 2]) }
                                        }
                                    }
                                }
                            }
                        }
                    }
                ]);
                await VerifyPageAsync(page);
            }
            finally
            {
                await writer.ClearSelectedSignalsAsync(new() { ["TestResource"] = [AspireDataType.Metrics] });
            }
        });

        async Task VerifyPageAsync(IPage page)
        {
            await page.SetViewportSizeAsync(width, height);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.Context.AddCookiesAsync([new Cookie { Name = "currentTheme", Value = theme, Url = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress() }]);
            await page.GotoAsync("/resources");
            await Assertions.Expect(page.Locator(".resource-pane [data-resource-name='TestResource']").First).ToBeAttachedAsync();
            await page.GotoAsync("/metrics/resource/TestResource");

            foreach (var name in new[] { instrumentName, longInstrumentName })
            {
                var card = page.Locator(".meter-card").Filter(new() { Has = page.GetByText(name, new() { Exact = true }) });
                var pin = card.Locator(".metric-pin-button");
                await Assertions.Expect(pin).ToHaveAccessibleNameAsync(Metrics.MetricsPinInstrument);
                await pin.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Assertions.Expect(pin).ToHaveAttributeAsync("aria-pressed", "true");
            }

            await page.GotoAsync("/resources/TestResource");
            await Assertions.Expect(page.Locator($"html[data-theme='{theme.ToLowerInvariant()}']")).ToHaveCountAsync(1);
            var metricsCard = page.Locator("[aria-labelledby='overview-metrics-title']");
            var tiles = metricsCard.Locator("a.overview-metric-tile");
            await Assertions.Expect(tiles).ToHaveCountAsync(2);
            await Assertions.Expect(tiles.Nth(0).Locator(".live-metric-tile-number")).ToHaveTextAsync("12.3K");
            await Assertions.Expect(tiles.Nth(1).Locator(".metric-instrument-value-label")).ToHaveTextAsync("P50");
            await Assertions.Expect(tiles.Nth(1).Locator(".live-metric-tile-number")).ToHaveTextAsync(new Regex(@"\S+"));
            await Assertions.Expect(tiles.Nth(1).Locator(".metric-sparkline-bars")).ToHaveAttributeAsync("d", new Regex(@"\S+"));
            await Assertions.Expect(tiles.Nth(0)).ToHaveAccessibleNameAsync(new Regex(@"^requests\.completed\s+12\.3K\s+widget$"));
            await Assertions.Expect(tiles.Nth(1)).ToHaveAccessibleNameAsync(new Regex($"^{Regex.Escape(longInstrumentName)}\\s+P50\\s+\\S+\\s+widget$"));
            Assert.True(await tiles.Nth(1).Locator(".overview-metric-name").EvaluateAsync<bool>("element => element.scrollWidth > element.clientWidth"));

            foreach (var tile in await tiles.AllAsync())
            {
                await tile.ScrollIntoViewIfNeededAsync();
                var name = await tile.Locator(".overview-metric-name").BoundingBoxAsync();
                var value = await tile.Locator(".metric-instrument-value").BoundingBoxAsync();
                var chart = tile.Locator(".live-metric-tile-sparkline");
                var chartBounds = await chart.BoundingBoxAsync();
                var tileBounds = await tile.BoundingBoxAsync();
                Assert.NotNull(name);
                Assert.NotNull(value);
                Assert.NotNull(chartBounds);
                Assert.NotNull(tileBounds);
                Assert.True(name.Y + name.Height <= value.Y + 0.5);
                Assert.True(value.Y + value.Height <= chartBounds.Y + 0.5);
                Assert.True(chartBounds.Height >= 25);
                Assert.True(chartBounds.X >= tileBounds.X && chartBounds.X + chartBounds.Width <= tileBounds.X + tileBounds.Width);
                Assert.True(await tile.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 1"));
                await Assertions.Expect(chart).ToHaveAttributeAsync("aria-hidden", "true");
                await Assertions.Expect(chart).ToHaveAttributeAsync("focusable", "false");
            }

            Assert.True(await metricsCard.Locator(".overview-metric-tiles").EvaluateAsync<bool>("grid => grid.scrollWidth <= grid.clientWidth + 1"));
            Assert.True(await page.Locator(".resource-overview").EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 1"));
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
            await metricsCard.Locator(".overview-stat").Last.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(tiles.Nth(0)).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(tiles.Nth(1)).ToBeFocusedAsync();
            Assert.True(await tiles.Nth(1).EvaluateAsync<bool>("element => element.matches(':focus-visible') && getComputedStyle(element).outlineStyle !== 'none' && parseFloat(getComputedStyle(element).outlineWidth) >= 1"));
            await Assertions.Expect(page.Locator(".dashboard-tooltip")).ToHaveTextAsync($"checkout-meter \u203A {longInstrumentName}\nTest metric description");

            var axe = await page.RunAxe(new AxeRunOptions
            {
                RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] }
            });
            var violations = axe.Violations.Where(v => v.Impact is "serious" or "critical").ToArray();
            Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations.SelectMany(v =>
                v.Nodes.Select(node => $"{v.Id}: {node.Target} {node.Html} {string.Join(" ", node.Any.Select(check => check.Message))}"))));

            var destination = await tiles.Nth(1).GetAttributeAsync("href");
            Assert.NotNull(destination);
            await page.Keyboard.PressAsync("Enter");
            await page.WaitForURLAsync(new Regex($"{Regex.Escape(destination)}$"));
            await Assertions.Expect(page.Locator(".resource-tab-body")).ToHaveAttributeAsync("data-resource-tab", "Metrics");
        }
    }

    [Theory]
    [InlineData(390, 844, "Light")]
    [InlineData(390, 844, "Dark")]
    [InlineData(768, 1024, "Light")]
    [InlineData(768, 1024, "Dark")]
    [InlineData(1440, 900, "Light")]
    [InlineData(1440, 900, "Dark")]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task RemovedCards_UsesSummaryAndPreservesScopeDetailsAndKeyboard(int width, int height, string theme)
    {
        await RunTestAsync(async page =>
        {
            var errors = new ConcurrentQueue<string>();
            page.PageError += (_, error) => errors.Enqueue(error);
            page.Console += (_, message) =>
            {
                if (message.Type == "error")
                {
                    errors.Enqueue(message.Text);
                }
            };
            await page.SetViewportSizeAsync(width, height);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.Context.AddCookiesAsync([new Cookie { Name = "currentTheme", Value = theme, Url = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress() }]);
            await page.GotoAsync("/resources");
            await ResourcePaneNavigation.OpenAllResourcesOverviewAsync(page);
            await Assertions.Expect(page.Locator(".home-hero")).ToBeVisibleAsync();
            await page.EvaluateAsync("key => localStorage.setItem(key, JSON.stringify('Cards'))", BrowserStorageKeys.GroupOverview);
            await page.ReloadAsync();
            await ResourcePaneNavigation.OpenAllResourcesOverviewAsync(page);
            await Assertions.Expect(page.Locator(".home-hero")).ToBeVisibleAsync();
            await page.WaitForFunctionAsync("key => JSON.parse(localStorage.getItem(key)) === 'Summary'", BrowserStorageKeys.GroupOverview);
            await Assertions.Expect(page.Locator(".home-hero-headline")).ToHaveTextAsync("All 3 resources are running");
            var layout = page.GetByRole(AriaRole.Group, new() { Name = ResourceStrings.LayoutLabel, Exact = true });
            await Assertions.Expect(layout.GetByRole(AriaRole.Button)).ToHaveCountAsync(2);
            var summary = layout.GetByRole(AriaRole.Button, new() { Name = Dialogs.SettingsDialogGroupOverviewSummary, Exact = true });
            var graph = layout.GetByRole(AriaRole.Button, new() { Name = ResourceStrings.GraphPageTitle, Exact = true });
            await Assertions.Expect(summary).ToHaveAttributeAsync("aria-pressed", "true");
            await Assertions.Expect(page.Locator(".resource-card-grid, .home-resource-table")).ToHaveCountAsync(0);
            await AssertFitsAsync(layout);

            await graph.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(page.Locator(".home-resource-graph-layout")).ToBeVisibleAsync();
            await Assertions.Expect(graph).ToHaveAttributeAsync("aria-pressed", "true");
            await summary.FocusAsync();
            await page.Keyboard.PressAsync("Space");
            await Assertions.Expect(page.Locator(".home-hero")).ToBeVisibleAsync();
            await Assertions.Expect(summary).ToBeFocusedAsync();

            await page.GotoAsync("/graph");
            await Assertions.Expect(page.Locator(".home-resource-graph-layout")).ToBeVisibleAsync();
            await summary.ClickAsync();
            await Assertions.Expect(page.Locator(".home-hero")).ToBeVisibleAsync();

            await page.GotoAsync("/resources?resource=apigateway&resource=TestResource");
            await Assertions.Expect(page.Locator(".home-hero-headline")).ToHaveTextAsync("All 2 resources are running");
            await Assertions.Expect(page.Locator(".home-activity")).ToBeVisibleAsync();
            // The fixture has no request telemetry, so the insight panels stay hidden.
            await Assertions.Expect(page.Locator(".home-insights")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".home-problems")).ToHaveCountAsync(1);
            await page.GotoAsync("/resources/TestResource");
            await Assertions.Expect(page.Locator(".overview-grid")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".home-hero")).ToHaveCountAsync(0);
            await page.GoBackAsync();
            await Assertions.Expect(page.Locator(".home-hero-headline")).ToHaveTextAsync("All 2 resources are running");

            await page.GotoAsync("/resources");
            await ResourcePaneNavigation.OpenAllResourcesOverviewAsync(page);
            await Assertions.Expect(page.Locator(".home-hero-headline")).ToHaveTextAsync("All 3 resources are running");
            if (width <= 768)
            {
                await page.Locator(".resource-picker").ClickAsync();
            }
            await page.Locator("#resourcePaneGroupingButton").ClickAsync();
            await page.GetByRole(AriaRole.Menuitemradio, new() { Name = Layout.ResourcePaneGroupingResourceType, Exact = true }).ClickAsync();
            var group = page.Locator(".resource-tag-group").Filter(new() { Has = page.GetByText("Project", new() { Exact = true }) });
            await group.Locator(".resource-tag-link").ClickAsync();
            await Assertions.Expect(page.Locator(".home-hero-headline")).ToHaveTextAsync("All 2 resources are running");

            await OpenSettingsAsync(page);
            var options = page.GetByRole(AriaRole.Group, new() { Name = Dialogs.SettingsDialogGroupOverview, Exact = true });
            await Assertions.Expect(options.GetByRole(AriaRole.Button)).ToHaveCountAsync(2);
            await Assertions.Expect(options.GetByRole(AriaRole.Button, new() { Name = Dialogs.SettingsDialogGroupOverviewSummary, Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
            await AssertFitsAsync(options);
            await page.GetByRole(AriaRole.Button, new() { Name = Dialogs.DialogCloseButtonText, Exact = true }).Last.ClickAsync();
            Assert.Empty(errors);
        });
    }

    private static async Task AssertFitsAsync(ILocator control)
    {
        var fits = await control.EvaluateAsync<bool>("el => { const r = el.getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && el.scrollWidth <= el.clientWidth + 1; }");
        Assert.True(fits);
    }

    private static async Task OpenSettingsAsync(IPage page)
    {
        var settings = page.GetByRole(AriaRole.Button, new() { Name = Layout.MainLayoutLaunchSettings, Exact = true });
        if (await settings.IsVisibleAsync())
        {
            await settings.ClickAsync();
        }
        else
        {
            await page.Locator(".navigation-button").ClickAsync();
            await page.GetByRole(AriaRole.Menuitem, new() { Name = Layout.MainLayoutLaunchSettings, Exact = true }).ClickAsync();
        }
        await Assertions.Expect(page.GetByRole(AriaRole.Dialog)).ToBeVisibleAsync();
    }
}
