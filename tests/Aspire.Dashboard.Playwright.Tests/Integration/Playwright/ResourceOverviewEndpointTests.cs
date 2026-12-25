// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.DashboardModel;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class ResourceOverviewEndpointTests : PlaywrightTestsBase<ResourceOverviewEndpointTests.EndpointResourcesFixture>
{
    private const string PublicUrl = "https://localhost:7443/catalog?api-version=sample&token=example";
    private const string Mask = "\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf";
    private const string MaskedPublicUrl = "https://localhost:7443/catalog?api-version=" + Mask + "&token=" + Mask;
    private const string InternalUrl = "http://catalog:8080/catalog?token=example";
    private const string TcpUrl = "tcp://localhost:6379/?token=example";
    private const string MaskedTcpUrl = "tcp://localhost:6379/?token=" + Mask;
    private static readonly string s_longAddress = "https://localhost:7443/" + new string('a', 160) + "/openapi";
    private static readonly string s_longUrl = s_longAddress + "?token=example";
    private static readonly string s_maskedLongUrl = s_longAddress + "?token=" + Mask;
    private static readonly string s_longFriendlyName = "OpenAPI" + new string('N', 160);

    public ResourceOverviewEndpointTests(EndpointResourcesFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Theory]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1440, 900)]
    public async Task Endpoints_ShowDisplayNameLinksAndUrlTooltipsOnHoverAndKeyboardFocus(int width, int height)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await page.GotoAsync("/resources/catalog", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });

            var card = page.Locator("[aria-labelledby='overview-endpoints-title']");
            var rows = card.Locator(".overview-compact-grid tbody tr");
            // The two "Catalog API" URLs share an endpoint name and display name, so they're listed once.
            await Assertions.Expect(rows).ToHaveCountAsync(5, new() { Timeout = 30_000 });

            var catalog = rows.Filter(new() { Has = page.GetByText("Catalog API", new() { Exact = true }) });
            await Assertions.Expect(catalog.Locator(".nameColumn .grid-value")).ToHaveTextAsync("https");
            await Assertions.Expect(catalog.Locator(".valueColumn .grid-value")).ToHaveAttributeAsync("data-tooltip", MaskedPublicUrl);
            var link = catalog.GetByRole(AriaRole.Link, new() { Name = "Catalog API", Exact = true });
            await Assertions.Expect(link).ToHaveAttributeAsync("href", PublicUrl);
            await Assertions.Expect(link).ToHaveAttributeAsync("target", "_blank");
            await Assertions.Expect(link).ToHaveAttributeAsync("rel", "noreferrer noopener");

            var tooltip = page.Locator(".dashboard-tooltip");
            await link.ScrollIntoViewIfNeededAsync();
            await link.HoverAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(MaskedPublicUrl);
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(tooltip).ToHaveCountAsync(0);
            await AssertKeyboardTooltipAfterScrollingAsync(link, MaskedPublicUrl, scrollToEnd: true);

            var tcp = rows.Filter(new() { Has = page.GetByText("Cache connection", new() { Exact = true }) });
            await Assertions.Expect(tcp.Locator(".nameColumn .grid-value")).ToHaveTextAsync("tcp");
            await Assertions.Expect(tcp.Locator(".valueColumn .grid-value")).ToHaveAttributeAsync("data-tooltip", MaskedTcpUrl);
            await Assertions.Expect(tcp.GetByRole(AriaRole.Link)).ToHaveCountAsync(0);
            await AssertKeyboardTooltipAfterScrollingAsync(tcp.GetByText("Cache connection", new() { Exact = true }), MaskedTcpUrl, scrollToEnd: false);
            var badge = tcp.Locator(".overview-badge");
            await Assertions.Expect(badge).ToHaveTextAsync("Internal");
            await AssertKeyboardTooltipAfterScrollingAsync(badge, Aspire.Dashboard.Resources.Resources.ResourceOverviewInternalEndpointTooltip, scrollToEnd: false);
            await page.Mouse.MoveAsync(0, 0);
            // The row's hidden visualizer button must not cover the badge.
            await badge.HoverAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(Aspire.Dashboard.Resources.Resources.ResourceOverviewInternalEndpointTooltip);
            await page.Mouse.MoveAsync(0, 0);

            var docs = rows.Filter(new() { Has = page.GetByRole(AriaRole.Link, new() { Name = "Documentation", Exact = true }) });
            await Assertions.Expect(docs.Locator(".nameColumn .grid-value")).ToHaveTextAsync("Documentation");
            await Assertions.Expect(docs.GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", "https://localhost:7443/docs");

            var plain = rows.Filter(new() { Has = page.GetByText("http", new() { Exact = true }) });
            await Assertions.Expect(plain.GetByRole(AriaRole.Link)).ToHaveTextAsync("http://localhost:5080");

            var longLink = card.GetByRole(AriaRole.Link, new() { Name = s_longFriendlyName, Exact = true });
            await Assertions.Expect(longLink).ToHaveAttributeAsync("href", s_longUrl);
            await longLink.ScrollIntoViewIfNeededAsync();
            await Assertions.Expect(longLink).ToBeVisibleAsync();

            // Ellipsis clips only the displayed name. It must not widen the card or the page.
            Assert.True(await card.EvaluateAsync<bool>("card => card.scrollWidth <= card.clientWidth"));
            Assert.True(await card.Locator(".overview-compact-grid").EvaluateAsync<bool>("grid => grid.scrollWidth <= grid.clientWidth"));
            Assert.True(await longLink.Locator("..").EvaluateAsync<bool>("el => el.scrollWidth > el.clientWidth"));
            Assert.True(await page.Locator(".resource-overview").EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth"));
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));

            await longLink.HoverAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(s_maskedLongUrl);
            // Escape while the tooltip shows dismisses it. Once nothing is shown, Escape would close the content.
            await page.Keyboard.PressAsync("Escape");
            await page.Mouse.MoveAsync(0, 0);
            await longLink.FocusAsync();
            await Assertions.Expect(longLink).ToBeFocusedAsync();
            await Assertions.Expect(tooltip).ToBeVisibleAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(s_maskedLongUrl);

            // The visualizer has the full URL, behind a warning because the card masks part of it.
            await catalog.Locator(".valueColumn").HoverAsync();
            await catalog.Locator(".valueColumn .grid-value-visualizer-button").ClickAsync();
            await page.Locator(".text-visualizer-unmask-content").ClickAsync();
            await Assertions.Expect(page.Locator(".text-visualizer-container")).ToContainTextAsync(PublicUrl);

            async Task AssertKeyboardTooltipAfterScrollingAsync(ILocator target, string expectedText, bool scrollToEnd)
            {
                var list = card.Locator(".overview-compact-grid");
                // Force the target out of view independently of the responsive card height so
                // keyboard focus always exercises the scroll-triggered tooltip repositioning.
                await list.EvaluateAsync("list => list.style.maxHeight = '60px'");
                await target.EvaluateAsync("target => target.focus({ preventScroll: true })");
                await page.Keyboard.PressAsync("Shift+Tab");
                await list.EvaluateAsync("(list, end) => list.scrollTop = end ? list.scrollHeight : 0", scrollToEnd);
                await AfterScrollEventsAsync();
                var before = await list.EvaluateAsync<double>("list => list.scrollTop");

                await page.Keyboard.PressAsync("Tab");
                await Assertions.Expect(target).ToBeFocusedAsync();
                // Scroll events are dispatched after focus. Wait through rendering frames so a tooltip
                // that appears briefly during focus but is cleared by scrolling cannot pass this assertion.
                await AfterScrollEventsAsync();
                Assert.NotEqual(before, await list.EvaluateAsync<double>("list => list.scrollTop"));
                await Assertions.Expect(tooltip).ToBeVisibleAsync();
                await Assertions.Expect(tooltip).ToHaveTextAsync(expectedText);
                await page.Keyboard.PressAsync("Escape");
                await Assertions.Expect(tooltip).ToHaveCountAsync(0);
                await list.EvaluateAsync("(list, end) => list.scrollTop = end ? list.scrollHeight : 0", scrollToEnd);
                await AfterScrollEventsAsync();
                await Assertions.Expect(tooltip).ToHaveCountAsync(0);
                await list.EvaluateAsync("list => list.style.removeProperty('max-height')");
            }

            Task AfterScrollEventsAsync() => page.EvaluateAsync(
                "() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
        });
    }

    public sealed class EndpointResourcesFixture : DashboardServerFixture
    {
        protected override IReadOnlyList<ResourceViewModel>? Resources =>
        [
            ModelTestHelpers.CreateResource(resourceName: "catalog", resourceType: "Project", state: KnownResourceState.Running, urls:
            [
                new("https", new Uri(PublicUrl), false, false, new("Catalog API", 5)),
                new("https", new Uri(InternalUrl), true, false, new("Catalog API", 5)),
                new("openapi", new Uri(s_longUrl), false, false, new(s_longFriendlyName, 4)),
                new(null, new Uri("https://localhost:7443/docs"), false, false, new("Documentation", 3)),
                new("http", new Uri("http://localhost:5080"), false, false, UrlDisplayPropertiesViewModel.Empty),
                new("tcp", new Uri(TcpUrl), true, false, new("Cache connection", 0))
            ])
        ];
    }
}
