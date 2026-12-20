// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class AspireMenuButtonTests : DashboardTestContext
{
    [TestMethod]
    public void Disabled_DisablesButton()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var cut = Render<AspireMenuButton>(builder => builder
            .Add(component => component.MenuButtonId, "disabled-menu-button")
            .Add(component => component.ItemsProvider, () => [new MenuButtonItem { Text = "Item" }])
            .Add(component => component.Disabled, true));

        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
    }

    [TestMethod]
    public void Render_AddsCollapsedMenuPopupAria()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "view-options-button");
            builder.Add(p => p.Text, "View options");
            builder.Add(p => p.ItemsProvider, () => [new MenuButtonItem { Text = "Show hidden resources" }]);
        });

        var button = cut.Find("#view-options-button");

        Assert.AreEqual("menu", button.GetAttribute("aria-haspopup"));
        Assert.AreEqual("false", button.GetAttribute("aria-expanded"));
        Assert.IsFalse(button.HasAttribute("icon-only"));
    }

    [TestMethod]
    public void Render_WithoutText_AddsIconOnlyAttribute()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "icon-only-button");
            builder.Add(p => p.ItemsProvider, () => [new MenuButtonItem { Text = "Action" }]);
        });

        Assert.IsTrue(cut.Find("#icon-only-button").HasAttribute("icon-only"));
    }

    [TestMethod]
    public void Render_DefaultsIconColorToCurrentColorAndAllowsOverride()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "icon-color-button");
            builder.Add(p => p.ItemsProvider, () => [new MenuButtonItem { Text = "Action" }]);
        });

        Assert.AreEqual(Color.Custom, cut.FindComponent<FluentIcon<Icon>>().Instance.Color);

        cut.Render(builder => builder.Add(p => p.IconColor, Color.Default));

        Assert.AreEqual(Color.Default, cut.FindComponent<FluentIcon<Icon>>().Instance.Color);
    }

    [TestMethod]
    public void Render_WithoutTextAndWithStartIcon_SizesForBothIcons()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "icon-only-button");
            builder.Add(p => p.IconStart, new Icons.Regular.Size16.Delete());
            builder.Add(p => p.IconStartClass, "start-icon");
            builder.Add(p => p.IconStartColor, Color.Success);
            builder.Add(p => p.ItemsProvider, () => [new MenuButtonItem { Text = "Action" }]);
        });

        var button = cut.Find("#icon-only-button");
        Assert.IsFalse(button.HasAttribute("icon-only"));
        AssertEx.Collection(
            button.QuerySelectorAll("svg"),
            startIcon =>
            {
                Assert.AreEqual("start", startIcon.GetAttribute("slot"));
                Assert.Contains("start-icon", startIcon.ClassList);
                Assert.Contains("fill: var(--success)", startIcon.GetAttribute("style")!, StringComparison.Ordinal);
            },
            menuIcon => Assert.IsNull(menuIcon.GetAttribute("slot")));
    }

    [TestMethod]
    public async Task ItemsProvider_AddsMenuWhenButtonIsClicked()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var providerInvocationCount = 0;
        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "lazy-menu-button");
            builder.Add(p => p.Text, "View options");
            builder.Add(p => p.ItemsProvider, () =>
            {
                providerInvocationCount++;
                return [new MenuButtonItem { Text = $"Item {providerInvocationCount}" }];
            });
        });

        Assert.AreEqual(0, providerInvocationCount);
        Assert.IsEmpty(cut.FindComponents<AspireMenu>());

        cut.Find("#lazy-menu-button").Click();

        Assert.AreEqual(1, providerInvocationCount);
        Assert.ContainsSingle(cut.FindComponents<AspireMenu>());
        Assert.ContainsSingle(cut.FindComponents<FluentMenu>());
        cut.WaitForAssertion(() => Assert.IsTrue(cut.FindComponent<AspireMenu>().Instance.Open));
        Assert.AreEqual("Item 1", cut.FindComponent<FluentMenuItem>().Instance.Label);

        var menu = cut.FindComponent<AspireMenu>().Instance;
        cut.Find("#lazy-menu-button").Click();

        Assert.AreEqual(1, providerInvocationCount);
        Assert.AreSame(menu, cut.FindComponent<AspireMenu>().Instance);
        Assert.IsFalse(cut.FindComponent<AspireMenu>().Instance.Open);

        cut.Find("#lazy-menu-button").Click();

        Assert.AreEqual(2, providerInvocationCount);
        Assert.AreSame(menu, cut.FindComponent<AspireMenu>().Instance);
        Assert.IsTrue(cut.FindComponent<AspireMenu>().Instance.Open);
        cut.WaitForAssertion(() => Assert.AreEqual("Item 2", cut.FindComponent<FluentMenuItem>().Instance.Label));

        var fluentMenu = cut.FindComponent<FluentMenu>();
        await fluentMenu.InvokeAsync(() => fluentMenu.Instance.OpenedChanged.InvokeAsync(false));

        Assert.IsFalse(cut.FindComponent<AspireMenu>().Instance.Open);
    }

    [TestMethod]
    public void ItemsProvider_RefreshesOpenMenuWhenParametersChange()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        var itemText = "First item";
        Func<IList<MenuButtonItem>> itemsProvider = () => [new MenuButtonItem { Text = itemText }];
        var cut = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, "refresh-menu-button");
            builder.Add(p => p.Text, "View options");
            builder.Add(p => p.ItemsProvider, itemsProvider);
        });

        cut.Find("#refresh-menu-button").Click();
        cut.WaitForAssertion(() => Assert.AreEqual("First item", cut.FindComponent<FluentMenuItem>().Instance.Label));

        itemText = "Second item";
        cut.Render(builder => builder.Add(p => p.Text, "Updated view options"));

        cut.WaitForAssertion(() => Assert.AreEqual("Second item", cut.FindComponent<FluentMenuItem>().Instance.Label));
    }

}
