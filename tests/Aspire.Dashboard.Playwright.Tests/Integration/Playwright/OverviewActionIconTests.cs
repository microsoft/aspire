// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.DashboardModel;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

/// <summary>
/// Icon-only actions on the resource overview share one standard: 16px icons in the neutral
/// foreground color that darken on hover and keyboard focus, with targets of at least 24px
/// (WCAG 2.5.8). See https://github.com/microsoft/aspire/issues/23034.
/// </summary>
[RequiresFeature(TestFeature.Playwright)]
public sealed class OverviewActionIconTests : PlaywrightTestsBase<OverviewActionIconTests.ActionIconResourcesFixture>
{
    private const string Mask = "\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf\u25cf";

    public OverviewActionIconTests(ActionIconResourcesFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Theory]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    [InlineData(390, 844, "Light")]
    [InlineData(390, 844, "Dark")]
    [InlineData(768, 1024, "Light")]
    [InlineData(768, 1024, "Dark")]
    [InlineData(1440, 900, "Light")]
    [InlineData(1440, 900, "Dark")]
    public async Task ActionIcons_UseNeutralTokensTargetSizeAndKeyboardFocus(int width, int height, string theme)
    {
        var baseUrl = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress();
        await using var context = await PlaywrightFixture.CreateContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            BaseURL = baseUrl,
            ViewportSize = new ViewportSize { Width = width, Height = height }
        });
        await context.AddCookiesAsync([new Cookie { Name = "currentTheme", Value = theme, Url = baseUrl }]);
        var page = await context.NewPageAsync();
        await page.GotoAsync("/resources/storage", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.WaitForSelectorAsync($"html[data-theme='{theme.ToLowerInvariant()}']", new() { State = WaitForSelectorState.Attached });

        var volumes = page.Locator("[aria-labelledby='overview-volumes-title']");
        var copy = volumes.GetByRole(AriaRole.Button, new() { Name = "Copy to clipboard", Exact = true });
        var reveal = volumes.GetByRole(AriaRole.Button, new() { Name = "Reveal in file explorer", Exact = true });
        await Assertions.Expect(copy).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Assertions.Expect(reveal).ToBeVisibleAsync();
        await page.EvaluateAsync("() => document.fonts.ready");

        var neutral = await ResolveColorAsync(page, "--colorNeutralForeground2");
        var strong = await ResolveColorAsync(page, "--colorNeutralForeground1");
        Assert.NotEqual(neutral, strong);

        var actions = page.Locator(".overview-volume-action, .overview-card-actions .overview-card-action");
        Assert.True(await actions.CountAsync() >= 3);
        foreach (var action in await actions.AllAsync())
        {
            if (!await action.IsVisibleAsync())
            {
                continue;
            }

            Assert.Equal(neutral, await GetIconFillAsync(action));
            var icon = await action.Locator("svg").BoundingBoxAsync();
            Assert.NotNull(icon);
            Assert.Equal(16, icon.Width, 0.5);
        }

        foreach (var action in new[] { copy, reveal })
        {
            var box = await action.BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.True(box.Width >= 24 && box.Height >= 24, $"Target is {box.Width}x{box.Height}.");
        }

        await copy.ScrollIntoViewIfNeededAsync();
        await copy.HoverAsync();
        await Assertions.Expect(copy).ToHaveAccessibleNameAsync("Copy to clipboard");
        await WaitForIconFillAsync(copy, strong);
        await page.Mouse.MoveAsync(0, 0);

        // Keyboard focus darkens the icon and shows the focus ring, matching hover.
        await copy.EvaluateAsync("el => el.focus({ preventScroll: true })");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(reveal).ToBeFocusedAsync();
        await WaitForIconFillAsync(reveal, strong);
        await WaitForIconFillAsync(copy, neutral);
        Assert.True(await reveal.EvaluateAsync<bool>(
            "el => { const s = getComputedStyle(el.shadowRoot?.querySelector('[part=control]') ?? el); return s.outlineStyle !== 'none' || s.boxShadow !== 'none'; }"));

        // The shared GridValue mask toggle follows the same standard and still works from the keyboard.
        var environment = page.Locator("[aria-labelledby='overview-environment-title']");
        var secret = environment.Locator(".grid-value").Filter(new() { HasText = Mask }).First;
        await Assertions.Expect(secret).ToBeVisibleAsync();
        var mask = environment.Locator(".grid-value-mask-button").First;
        await mask.FocusAsync();
        await WaitForIconFillAsync(mask, strong);
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(environment).ToContainTextAsync("secret-value");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(environment).Not.ToContainTextAsync("secret-value");

        await page.Mouse.MoveAsync(0, 0);
        await page.Locator(":focus").EvaluateAsync("el => el.blur()");
        var axe = await page.Locator(".resource-overview").RunAxe(new AxeRunOptions
        {
            RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] }
        });
        var blocking = axe.Violations.Where(v => v.Impact is "serious" or "critical").ToList();
        Assert.True(blocking.Count == 0, string.Join(Environment.NewLine, blocking.Select(v => $"{v.Id}: {v.Help} ({v.Nodes.Length})")));
    }

    private static Task<string> ResolveColorAsync(IPage page, string token) =>
        page.EvaluateAsync<string>(
            """
            token => {
                const probe = document.createElement('span');
                probe.style.color = `var(${token})`;
                document.querySelector('.resource-overview').appendChild(probe);
                const color = getComputedStyle(probe).color;
                probe.remove();
                return color;
            }
            """,
            token);

    private static Task<string> GetIconFillAsync(ILocator action) =>
        action.EvaluateAsync<string>("el => getComputedStyle(el.querySelector('svg')).fill");

    // Hover and focus colors animate through the button's color transition, so poll until it settles.
    private static async Task WaitForIconFillAsync(ILocator action, string expected)
    {
        var handle = await action.ElementHandleAsync();
        await action.Page.WaitForFunctionAsync(
            "([el, expected]) => getComputedStyle(el.querySelector('svg')).fill === expected",
            new object[] { handle, expected },
            new() { Timeout = 5_000 });
    }

    public sealed class ActionIconResourcesFixture : DashboardServerFixture
    {
        protected override IReadOnlyList<ResourceViewModel>? Resources =>
        [
            ModelTestHelpers.CreateResource(resourceName: "storage", resourceType: "Container", state: KnownResourceState.Running,
                volumes: [new(0, "/host/data", "/data", "bind", false)],
                environment: [new("SECRET_VALUE", "secret-value", true)])
        ];
    }
}
