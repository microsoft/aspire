// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public class ConnectedSpiresTests : PlaywrightTestsBase<ConnectedSpiresTests.SpireDashboardServerFixture>
{
    public ConnectedSpiresTests(SpireDashboardServerFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task SpireTooltipUpdatesWithoutMovingPointer()
    {
        await RunTestAsync(async page =>
        {
            await PlaywrightFixture.GoToHomeAndWaitForDataGridLoad(page).DefaultTimeout();
            var logo = page.Locator("#dashboard-spire-button");
            var image = await logo.Locator("img").BoundingBoxAsync();
            Assert.NotNull(image);
            var x = image.X + image.Width / 2;
            var y = image.Y + image.Height / 2;
            await page.Mouse.MoveAsync(x, y);

            var tooltip = page.Locator("aspire-tooltip-provider .dashboard-tooltip");
            foreach (var name in new[] { Layout.MainLayoutTwospire, Layout.MainLayoutTrispire, Layout.MainLayoutFourspire })
            {
                await page.Mouse.ClickAsync(x, y);
                await Assertions.Expect(tooltip).ToBeVisibleAsync();
                await Assertions.Expect(tooltip).ToHaveTextAsync(name);
            }

            await page.Mouse.ClickAsync(x, y);
            await Assertions.Expect(logo).ToHaveAttributeAsync("aria-label", string.Format(CultureInfo.CurrentCulture, Layout.MainLayoutChangeLogo, Layout.MainLayoutAspire));
            await Assertions.Expect(tooltip).ToHaveCountAsync(0);
            await page.Mouse.ClickAsync(x, y);
            await Assertions.Expect(tooltip).ToHaveTextAsync(Layout.MainLayoutTwospire);
            await page.Mouse.MoveAsync(3, 3);
            await Assertions.Expect(tooltip).ToHaveCountAsync(0);
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task CompactLogoKeepsFocusWhenNavigatingHome()
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(390, 844);
            await page.GotoAsync("/consolelogs");
            var link = page.Locator(".aspire-icon a.logo");
            var tooltip = page.Locator("aspire-tooltip-provider .dashboard-tooltip");
            await link.HoverAsync();
            await Assertions.Expect(tooltip).ToHaveTextAsync(Layout.MainLayoutAspire);
            await link.PressAsync("Enter");

            var logo = page.Locator("#dashboard-spire-button");
            await Assertions.Expect(logo).ToBeFocusedAsync();
            await Assertions.Expect(logo).ToHaveAttributeAsync("aria-label", string.Format(CultureInfo.CurrentCulture, Layout.MainLayoutChangeLogo, Layout.MainLayoutAspire));
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task HoveredSpireTooltipUpdatesAfterKeyboardActivation()
    {
        await RunTestAsync(async page =>
        {
            await PlaywrightFixture.GoToHomeAndWaitForDataGridLoad(page).DefaultTimeout();
            var logo = page.Locator("#dashboard-spire-button");
            await logo.Locator("img").HoverAsync();
            await logo.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(page.Locator(".header-brand .brand-home")).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Shift+Tab");
            await Assertions.Expect(logo).ToBeFocusedAsync();
            await logo.PressAsync("Enter");

            var tooltip = page.Locator("aspire-tooltip-provider .dashboard-tooltip");
            await Assertions.Expect(tooltip).ToHaveTextAsync(Layout.MainLayoutTwospire);

            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(tooltip).ToHaveCountAsync(0);
            await logo.PressAsync("Enter");
            await Assertions.Expect(tooltip).ToHaveTextAsync(Layout.MainLayoutTrispire);
        });
    }

    public sealed class SpireDashboardServerFixture : DashboardServerFixture
    {
        // Only apps with "spire" in their name get the logo cycling.
        protected override string ApplicationName => "SpireShop";
    }
}
