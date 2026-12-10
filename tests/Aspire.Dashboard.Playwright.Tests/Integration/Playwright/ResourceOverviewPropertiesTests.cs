// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.DashboardModel;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class ResourceOverviewPropertiesTests(ResourceOverviewPropertiesTests.PropertiesFixture fixture)
    : PlaywrightTestsBase<ResourceOverviewPropertiesTests.PropertiesFixture>(fixture)
{
    private const string ContainerId = "0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Secret = "sensitive-value";

    [Theory]
    [InlineData(390, 844, "Light")]
    [InlineData(390, 844, "Dark")]
    [InlineData(768, 1024, "Light")]
    [InlineData(768, 1024, "Dark")]
    [InlineData(1440, 900, "Light")]
    [InlineData(1440, 900, "Dark")]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Properties_ExpandWithinCardAndRemainAccessible(int width, int height, string theme)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await page.Context.AddCookiesAsync([new Cookie
            {
                Name = "currentTheme",
                Value = theme,
                Url = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress()
            }]);
            await page.GotoAsync("/resources/properties");
            await Assertions.Expect(page.Locator($"html[data-theme='{theme.ToLowerInvariant()}']")).ToHaveCountAsync(1);

            var card = page.Locator("[aria-labelledby='overview-properties-title']").First;
            var list = card.Locator(".overview-property-list-items");
            var values = list.Locator("td.valueColumn");
            var filter = card.GetByRole(AriaRole.Searchbox, new() { Name = "Filter properties", Exact = true });
            await Assertions.Expect(values).ToHaveCountAsync(10);
            await Assertions.Expect(filter).ToBeVisibleAsync();

            await card.Locator(".overview-card-actions .overview-card-action").Last.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(filter).ToBeFocusedAsync();
            var firstCopy = card.GetByRole(AriaRole.Button, new() { Name = "Copy Container ID to clipboard", Exact = true });
            for (var i = 0; i < 5 && !await firstCopy.EvaluateAsync<bool>("el => el.matches(':focus-within')"); i++)
            {
                await page.Keyboard.PressAsync("Tab");
                Assert.True(await card.EvaluateAsync<bool>("el => el.matches(':focus-within')"));
            }
            await Assertions.Expect(firstCopy).ToBeFocusedAsync();

            var headerActions = await card.Locator(".overview-card-actions").BoundingBoxAsync();
            var valueCell = await values.First.BoundingBoxAsync();
            Assert.NotNull(headerActions);
            Assert.NotNull(valueCell);
            Assert.InRange(Math.Abs(headerActions.X + headerActions.Width - valueCell.X - valueCell.Width), 0, 4);
            Assert.True(await card.EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth"));
            Assert.True(await list.EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth"));
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));

            var before = await card.BoundingBoxAsync();
            Assert.NotNull(before);
            await AssertRowActionsAsync();
            var listWidth = await list.EvaluateAsync<double>("el => el.clientWidth");
            var valueWidth = (await values.First.BoundingBoxAsync())!.Width;
            Assert.Equal("stable", await list.EvaluateAsync<string>("el => getComputedStyle(el).scrollbarGutter"));
            var expand = card.GetByRole(AriaRole.Button, new() { Name = "Show 5 more", Exact = true });
            await Assertions.Expect(expand).ToHaveAttributeAsync("aria-expanded", "false");
            await expand.ClickAsync();
            await Assertions.Expect(values).ToHaveCountAsync(15);
            var collapse = card.GetByRole(AriaRole.Button, new() { Name = "Show less", Exact = true });
            await Assertions.Expect(collapse).ToHaveAttributeAsync("aria-expanded", "true");
            var after = await card.BoundingBoxAsync();
            Assert.NotNull(after);
            Assert.InRange(Math.Abs(after.Height - before.Height), 0, 1);
            Assert.True(await list.EvaluateAsync<bool>("el => el.scrollHeight > el.clientHeight"));
            Assert.True(await list.EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth"));
            Assert.Equal(listWidth, await list.EvaluateAsync<double>("el => el.clientWidth"));
            Assert.InRange(Math.Abs((await values.First.BoundingBoxAsync())!.Width - valueWidth), 0, 0.5);
            var longName = list.Locator("td.nameColumn .grid-value", new() { HasText = "Long property" });
            Assert.True(await longName.EvaluateAsync<bool>("el => el.scrollWidth > el.clientWidth"));
            Assert.StartsWith("Long property NNN", await longName.GetAttributeAsync("data-tooltip"));
            valueCell = await values.First.BoundingBoxAsync();
            Assert.NotNull(valueCell);
            Assert.InRange(Math.Abs(headerActions.X + headerActions.Width - valueCell.X - valueCell.Width), 0, 4);
            await Assertions.Expect(list).ToHaveAttributeAsync("tabindex", "0");

            await page.Keyboard.PressAsync("Tab");
            await list.FocusAsync();
            await Assertions.Expect(list).ToBeFocusedAsync();
            Assert.True(await list.EvaluateAsync<bool>("el => el.matches(':focus-visible') && getComputedStyle(el).outlineStyle !== 'none'"));
            await page.Keyboard.PressAsync("End");
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                async () => await list.EvaluateAsync<bool>("el => el.scrollTop > 0"),
                "The expanded properties must be scrollable with the keyboard.");
            await Assertions.Expect(card.GetByText("Property 11", new() { Exact = true })).ToBeVisibleAsync();

            await page.AddStyleTagAsync(new() { Content = "*, *::before, *::after { animation-duration: 0s !important; transition-duration: 0s !important; }" });
            var accessibility = await page.RunAxe(new AxeRunOptions
            {
                RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] }
            });
            var blocking = accessibility.Violations.Where(v => v.Impact is "serious" or "critical").ToArray();
            Assert.True(blocking.Length == 0, string.Join(Environment.NewLine, blocking.Select(v => $"{v.Id}: {string.Join(", ", v.Nodes.Select(n => n.Html))}")));

            await collapse.ClickAsync();
            await Assertions.Expect(values).ToHaveCountAsync(10);
            var collapsed = await card.BoundingBoxAsync();
            Assert.NotNull(collapsed);
            Assert.InRange(Math.Abs(collapsed.Height - before.Height), 0, 1);

            var pageHeight = await page.EvaluateAsync<double>("document.documentElement.scrollHeight");
            foreach (var (text, rows) in new[] { ("Property 11", 1), ("does-not-exist", 0) })
            {
                await filter.FillAsync(text);
                await Assertions.Expect(values).ToHaveCountAsync(rows);
                var filtered = await card.BoundingBoxAsync();
                Assert.NotNull(filtered);
                Assert.InRange(Math.Abs(filtered.Height - before.Height), 0, 1);
                Assert.Equal(pageHeight, await page.EvaluateAsync<double>("document.documentElement.scrollHeight"));
                if (rows > 0)
                {
                    Assert.InRange(Math.Abs((await values.First.BoundingBoxAsync())!.Width - valueWidth), 0, 0.5);
                }
            }
            await filter.FillAsync(string.Empty);
            await Assertions.Expect(values).ToHaveCountAsync(10);

            async Task AssertRowActionsAsync()
            {
                // Copy is rightmost on every row, with the sensitive-value toggle to its left.
                var containerCopy = (await card.GetByRole(AriaRole.Button, new() { Name = "Copy Container ID to clipboard", Exact = true }).BoundingBoxAsync())!;
                var secretCopy = (await card.GetByRole(AriaRole.Button, new() { Name = "Copy Secret to clipboard", Exact = true }).BoundingBoxAsync())!;
                var mask = (await card.GetByRole(AriaRole.Button, new() { Name = "Show value", Exact = true }).BoundingBoxAsync())!;
                Assert.InRange(Math.Abs(containerCopy.X - secretCopy.X), 0, 0.5);
                Assert.True(mask.X + mask.Width <= secretCopy.X + 0.5, $"Mask toggle ({mask.X}) must be left of copy ({secretCopy.X}).");

                // The header's eye sits directly above the rows' eye column, and its last action above the Copy column.
                var headerActions = card.Locator(".overview-card-actions .overview-card-action");
                var headerEye = (await card.Locator(".overview-card-actions").GetByRole(AriaRole.Button, new() { Name = "Show sensitive values", Exact = true }).BoundingBoxAsync())!;
                var headerLast = (await headerActions.Last.BoundingBoxAsync())!;
                Assert.InRange(Math.Abs(headerEye.X - mask.X), 0, 0.5);
                Assert.InRange(Math.Abs(headerLast.X - secretCopy.X), 0, 0.5);

                var icon = (await card.Locator(".overview-property-copy .copy-icon").First.BoundingBoxAsync())!;
                Assert.InRange(Math.Abs(icon.Y + icon.Height / 2 - (containerCopy.Y + containerCopy.Height / 2)), 0, 1);

                // The name column is sized to its content and capped, leaving the rest to values.
                var names = list.Locator("td.nameColumn");
                var nameCell = (await names.First.BoundingBoxAsync())!;
                Assert.True(nameCell.Width < (await values.First.BoundingBoxAsync())!.Width);
            }
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Properties_FilterAndCopyFullValuesRespectMasking()
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(1440, 900);
            await page.GotoAsync("/resources/properties");
            var card = page.Locator("[aria-labelledby='overview-properties-title']").First;
            var values = card.Locator("td.valueColumn");
            await Assertions.Expect(values).ToHaveCountAsync(10);
            await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new()
            {
                Origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority)
            });

            var copy = card.GetByRole(AriaRole.Button, new() { Name = "Copy Container ID to clipboard", Exact = true });
            var copyStatus = copy.Locator("xpath=following-sibling::*[1]");
            await page.Clock.InstallAsync(new() { Time = "2026-01-01T00:00:00Z" });
            await page.Clock.PauseAtAsync("2026-01-01T00:00:01Z");
            await copy.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await ExpectClipboardAsync(ContainerId);
            await Assertions.Expect(copy).ToBeFocusedAsync();
            await Assertions.Expect(copyStatus).ToHaveTextAsync("Copied!");
            await Assertions.Expect(copy.Locator(".checkmark-icon")).ToBeVisibleAsync();
            await page.Clock.RunForAsync(3000);
            await Assertions.Expect(copyStatus).ToHaveTextAsync(string.Empty);
            await Assertions.Expect(copy.Locator(".copy-icon")).ToBeVisibleAsync();
            await page.Clock.ResumeAsync();

            var secretCopy = card.GetByRole(AriaRole.Button, new() { Name = "Copy Secret to clipboard", Exact = true });
            await Assertions.Expect(secretCopy).ToBeDisabledAsync();
            await Assertions.Expect(secretCopy).ToHaveAttributeAsync("data-text", string.Empty);
            await card.GetByRole(AriaRole.Button, new() { Name = "Show value", Exact = true }).ClickAsync();
            await Assertions.Expect(secretCopy).ToBeEnabledAsync();
            await secretCopy.FocusAsync();
            await page.Keyboard.PressAsync("Space");
            await ExpectClipboardAsync(Secret);
            await card.GetByRole(AriaRole.Button, new() { Name = "Hide value", Exact = true }).ClickAsync();
            await Assertions.Expect(secretCopy).ToBeDisabledAsync();
            await Assertions.Expect(secretCopy).ToHaveAttributeAsync("data-text", string.Empty);

            var filter = card.GetByRole(AriaRole.Searchbox, new() { Name = "Filter properties", Exact = true });
            await filter.FillAsync("89abcdef012345");
            await Assertions.Expect(values).ToHaveCountAsync(1);
            await Assertions.Expect(copy).ToBeVisibleAsync();
            await filter.FillAsync("Property 11");
            await Assertions.Expect(values).ToHaveCountAsync(1);
            await card.GetByRole(AriaRole.Button, new() { Name = "Show core properties", Exact = true }).ClickAsync();
            await Assertions.Expect(card.GetByRole(AriaRole.Status)).ToHaveTextAsync("No properties match the filter");
            await card.GetByRole(AriaRole.Button, new() { Name = "Show all properties", Exact = true }).ClickAsync();
            await Assertions.Expect(values).ToHaveCountAsync(1);
            await filter.FillAsync("does-not-exist");
            await Assertions.Expect(card.GetByRole(AriaRole.Status)).ToHaveTextAsync("No properties match the filter");
            await filter.FillAsync(string.Empty);
            await Assertions.Expect(values).ToHaveCountAsync(10);

            await page.EvaluateAsync("""
                () => Object.defineProperty(navigator.clipboard, "writeText", {
                    configurable: true,
                    value: () => Promise.reject(new Error("Clipboard denied"))
                })
                """);
            await copy.ClickAsync();
            await Assertions.Expect(copyStatus).ToHaveTextAsync("Could not copy to clipboard.");
            await Assertions.Expect(copy.Locator(".copy-error-icon")).ToBeVisibleAsync();
            await Assertions.Expect(copy).ToHaveAttributeAsync("data-tooltip", "Could not copy to clipboard.");

            await page.EvaluateAsync("""
                () => Object.defineProperty(navigator, "clipboard", { configurable: true, value: undefined })
                """);
            await copy.ClickAsync();
            await Assertions.Expect(copyStatus).ToHaveTextAsync("Could not copy to clipboard.");
            await Assertions.Expect(copy.Locator(".copy-error-icon")).ToBeVisibleAsync();

            await page.EvaluateAsync("""
                () => {
                    delete navigator.clipboard;
                    delete navigator.clipboard.writeText;
                }
                """);
            await copy.ClickAsync();
            await ExpectClipboardAsync(ContainerId);
            await Assertions.Expect(copy.Locator(".copy-error-icon")).ToBeHiddenAsync();
            await Assertions.Expect(copy.Locator(".checkmark-icon")).ToBeVisibleAsync();
            await Assertions.Expect(copy).ToHaveAttributeAsync("data-tooltip", "Copy to clipboard");

            Task ExpectClipboardAsync(string expected) => AsyncTestHelpers.AssertIsTrueRetryAsync(
                async () => await page.EvaluateAsync<string>("() => navigator.clipboard.readText()") == expected,
                "The clipboard must contain the complete property value.");
        });
    }

    [Theory]
    [InlineData(390, 844, "Light")]
    [InlineData(768, 1024, "Dark")]
    [InlineData(1440, 900, "Light")]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task Environment_SharesStableLayoutAndCopy(int width, int height, string theme)
    {
        await RunTestAsync(async page =>
        {
            await page.SetViewportSizeAsync(width, height);
            await page.Context.AddCookiesAsync([new Cookie
            {
                Name = "currentTheme",
                Value = theme,
                Url = DashboardServerFixture.DashboardApp.FrontendSingleEndPointAccessor().GetResolvedAddress()
            }]);
            await page.GotoAsync("/resources/properties");
            await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new()
            {
                Origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority)
            });

            var card = page.Locator("[aria-labelledby='overview-environment-title']").First;
            var list = card.Locator(".overview-property-list-items");
            var values = list.Locator("td.valueColumn");
            await Assertions.Expect(values).ToHaveCountAsync(10);
            var filter = card.GetByRole(AriaRole.Searchbox, new() { Name = "Filter environment variables", Exact = true });
            await Assertions.Expect(filter).ToBeVisibleAsync();
            Assert.Equal("stable", await list.EvaluateAsync<string>("el => getComputedStyle(el).scrollbarGutter"));

            var copy = card.GetByRole(AriaRole.Button, new() { Name = "Copy VAR_00 to clipboard", Exact = true });
            var mask = card.GetByRole(AriaRole.Button, new() { Name = "Show value", Exact = true }).First;
            await Assertions.Expect(copy).ToBeDisabledAsync();
            var copyBox = (await copy.BoundingBoxAsync())!;
            Assert.True((await mask.BoundingBoxAsync())!.X + (await mask.BoundingBoxAsync())!.Width <= copyBox.X + 0.5);
            var headerActions = (await card.Locator(".overview-card-actions").BoundingBoxAsync())!;
            var valueCell = (await values.First.BoundingBoxAsync())!;
            Assert.InRange(Math.Abs(headerActions.X + headerActions.Width - valueCell.X - valueCell.Width), 0, 4);
            Assert.True((await list.Locator("td.nameColumn").First.BoundingBoxAsync())!.Width < valueCell.Width);
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));

            await card.GetByRole(AriaRole.Button, new() { Name = "Show sensitive values", Exact = true }).ClickAsync();
            await Assertions.Expect(copy).ToBeEnabledAsync();
            await copy.ClickAsync();
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                async () => await page.EvaluateAsync<string>("() => navigator.clipboard.readText()") == "env-value-00",
                "The clipboard must contain the environment variable value.");

            var before = (await card.BoundingBoxAsync())!;
            var pageHeight = await page.EvaluateAsync<double>("document.documentElement.scrollHeight");
            await card.GetByRole(AriaRole.Button, new() { Name = "Show 2 more", Exact = true }).ClickAsync();
            await Assertions.Expect(values).ToHaveCountAsync(12);
            Assert.InRange(Math.Abs((await card.BoundingBoxAsync())!.Height - before.Height), 0, 1);
            Assert.InRange(Math.Abs((await values.First.BoundingBoxAsync())!.Width - valueCell.Width), 0, 0.5);
            var longName = list.Locator("td.nameColumn .grid-value", new() { HasText = "LONG_" });
            Assert.True(await longName.EvaluateAsync<bool>("el => el.scrollWidth > el.clientWidth"));

            foreach (var (text, rows) in new[] { ("VAR_03", 1), ("does-not-exist", 0) })
            {
                await filter.FillAsync(text);
                await Assertions.Expect(values).ToHaveCountAsync(rows);
                Assert.InRange(Math.Abs((await card.BoundingBoxAsync())!.Height - before.Height), 0, 1);
                Assert.Equal(pageHeight, await page.EvaluateAsync<double>("document.documentElement.scrollHeight"));
            }
            await Assertions.Expect(card.GetByRole(AriaRole.Status).Filter(new() { HasText = "No environment variables match the filter" })).ToHaveCountAsync(1);
        });
    }

    public sealed class PropertiesFixture : DashboardServerFixture
    {
        protected override IReadOnlyList<ResourceViewModel>? Resources
        {
            get
            {
                var properties = Enumerable.Range(0, 12).ToDictionary(
                    i => $"property-{i:00}",
                    i => new ResourcePropertyViewModel($"property-{i:00}", Value.ForString($"value-{i:00}"),
                        isValueSensitive: false, knownProperty: null, sortOrder: i + 3,
                        displayName: i == 10 ? $"Long property {new string('N', 160)}" : $"Property {i:00}", isHighlighted: false));
                properties[KnownProperties.Container.Id] = new(KnownProperties.Container.Id, Value.ForString(ContainerId),
                    false, null, 0, "Container ID", false);
                properties["secret"] = new("secret", Value.ForString(Secret), true, null, 1, "Secret", false);
                properties["core"] = new("core", Value.ForString("core-value"), false, new("core", _ => "Core"), 2, null, false);
                ImmutableArray<EnvironmentVariableViewModel> environment = [.. Enumerable.Range(0, 12)
                    .Select(i => new EnvironmentVariableViewModel(i == 10 ? $"LONG_{new string('N', 160)}" : $"VAR_{i:00}", $"env-value-{i:00}", fromSpec: true))];
                return [ModelTestHelpers.CreateResource("properties", KnownResourceState.Running, properties: properties, environment: environment, resourceType: "Project")];
            }
        }
    }
}
