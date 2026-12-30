// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;
using Aspire.TestUtilities;
using Aspire.Tests.Shared.DashboardModel;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright;

[RequiresFeature(TestFeature.Playwright)]
public sealed class ResourceTagPaneTests : PlaywrightTestsBase<ResourceTagPaneTests.TaggedResourcesFixture>
{
    private const string Tag = "backend";

    public ResourceTagPaneTests(TaggedResourcesFixture dashboardServerFixture)
        : base(dashboardServerFixture)
    {
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task TagHeader_TogglesGroupAndMenuOrModifierSelectsTaggedResources()
    {
        await RunTestAsync(async page =>
        {
            await DashboardServerFixture.AddResourceTagsAsync(page, new() { ["tag-a"] = [Tag], ["tag-c"] = [Tag] });
            await page.SetViewportSizeAsync(1280, 900);
            await ResourcePaneNavigation.SeedTagGroupingAsync(page);
            await page.GotoAsync("/resources/tag-b");

            var pane = page.Locator(".resource-pane");
            var title = page.Locator("h1.resource-title");
            var tagGroup = pane.GetByRole(AriaRole.Group, new LocatorGetByRoleOptions { Name = Tag, Exact = true });
            var toggle = tagGroup.Locator(".resource-tag-toggle");
            await Assertions.Expect(title).ToHaveTextAsync("tag-b");

            await ResourcePaneNavigation.SelectAllInGroupAsync(page, tagGroup);
            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources\?resource=tag-a&resource=tag-c$"));
            await Assertions.Expect(title).ToHaveTextAsync(string.Format(CultureInfo.CurrentCulture, Resources.Layout.ResourceHeaderSelectedResources, 2));
            await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-current", "true");
            await Assertions.Expect(tagGroup.Locator(".resource-row a[aria-current='true']")).ToHaveCountAsync(2);

            // Clicking the header only expands and collapses the group; the selection stays the same.
            await toggle.ClickAsync();
            await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(tagGroup.Locator(".resource-row")).ToHaveCountAsync(0);
            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources\?resource=tag-a&resource=tag-c$"));
            await Assertions.Expect(title).ToHaveTextAsync(string.Format(CultureInfo.CurrentCulture, Resources.Layout.ResourceHeaderSelectedResources, 2));

            await toggle.ClickAsync();
            await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
            await Assertions.Expect(tagGroup.Locator(".resource-row")).ToHaveCountAsync(2);

            // Selecting a single resource of the tag no longer selects the tag.
            await tagGroup.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "tag-a" }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-a$"));
            await Assertions.Expect(toggle).Not.ToHaveAttributeAsync("aria-current", "true");

            var untaggedGroup = pane.GetByRole(AriaRole.Group, new LocatorGetByRoleOptions { Name = Resources.Layout.ResourcePaneUntaggedGroup, Exact = true });
            await ResourcePaneNavigation.SelectAllInGroupAsync(page, untaggedGroup);
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-b$"));
            await Assertions.Expect(title).ToHaveTextAsync("tag-b");

            // Shift+click extends the selection from tag-b through the group, without also extending a text selection.
            await page.EvaluateAsync("() => window.getSelection().selectAllChildren(document.querySelector('.resource-content'))");
            await toggle.ClickAsync(new() { Modifiers = [KeyboardModifier.Shift] });
            await Assertions.Expect(tagGroup.Locator(".resource-row a[aria-current='true']")).ToHaveCountAsync(2);
            await Assertions.Expect(untaggedGroup.Locator(".resource-row a[aria-current='true']")).ToHaveCountAsync(1);
            await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
            Assert.Equal(string.Empty, await page.EvaluateAsync<string>("() => window.getSelection().toString()"));
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task BrowserHistoryDoesNotReuseLaterTagRowAsTheRangeAnchor()
    {
        await RunTestAsync(async page =>
        {
            await DashboardServerFixture.AddResourceTagsAsync(page, new()
            {
                ["tag-a"] = ["Alpha"],
                ["tag-b"] = ["Beta"],
                ["tag-c"] = ["Alpha", "Beta"]
            });
            await page.SetViewportSizeAsync(1280, 900);
            await ResourcePaneNavigation.SeedTagGroupingAsync(page);
            await page.GotoAsync("/resources/tag-c?filter=initial");

            var pane = page.Locator(".resource-pane");
            var alpha = pane.GetByRole(AriaRole.Group, new() { Name = "Alpha", Exact = true });
            var beta = pane.GetByRole(AriaRole.Group, new() { Name = "Beta", Exact = true });
            await beta.GetByRole(AriaRole.Link, new() { Name = "tag-b", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-b$"));
            await beta.GetByRole(AriaRole.Link, new() { Name = "tag-c", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-c$"));
            await page.GoBackAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-b$"));
            await page.GoBackAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources/tag-c\?filter=initial$"));
            await alpha.GetByRole(AriaRole.Link, new() { Name = "tag-a", Exact = true }).ClickAsync(new() { Modifiers = [KeyboardModifier.Shift] });

            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources\?resource=tag-a&resource=tag-c$"));
        });
    }

    [Fact]
    [OuterloopTest("Resource-intensive Playwright browser test")]
    public async Task BrowserBackToSameSelectionDoesNotReuseLaterTagRowAsTheRangeAnchor()
    {
        await RunTestAsync(async page =>
        {
            await DashboardServerFixture.AddResourceTagsAsync(page, new()
            {
                ["tag-a"] = ["Alpha"],
                ["tag-b"] = ["Beta"],
                ["tag-c"] = ["Alpha", "Beta"]
            });
            await page.SetViewportSizeAsync(1280, 900);
            await ResourcePaneNavigation.SeedTagGroupingAsync(page);
            await page.GotoAsync("/resources/tag-c?filter=initial");

            var pane = page.Locator(".resource-pane");
            var alpha = pane.GetByRole(AriaRole.Group, new() { Name = "Alpha", Exact = true });
            var beta = pane.GetByRole(AriaRole.Group, new() { Name = "Beta", Exact = true });
            await beta.GetByRole(AriaRole.Link, new() { Name = "tag-c", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/resources/tag-c$"));
            await page.GoBackAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources/tag-c\?filter=initial$"));
            await alpha.GetByRole(AriaRole.Link, new() { Name = "tag-a", Exact = true }).ClickAsync(new() { Modifiers = [KeyboardModifier.Shift] });

            await Assertions.Expect(page).ToHaveURLAsync(new Regex(@"/resources\?resource=tag-a&resource=tag-c$"));
        });
    }

    public sealed class TaggedResourcesFixture : DashboardServerFixture
    {
        protected override IReadOnlyList<ResourceViewModel>? Resources =>
        [
            ModelTestHelpers.CreateResource(resourceName: "tag-a", state: KnownResourceState.Running),
            // A non-highlighted command means View JSON isn't the only item in tag-b's menus, so tests can check that it's last.
            ModelTestHelpers.CreateResource(resourceName: "tag-b", state: KnownResourceState.Running,
                commands: [new("restart", CommandViewModelState.Enabled, "Restart", "", "", [], isHighlighted: false, iconName: "", iconVariant: Microsoft.FluentUI.AspNetCore.Components.IconVariant.Regular)]),
            ModelTestHelpers.CreateResource(resourceName: "tag-c", state: KnownResourceState.Running)
        ];
    }
}
