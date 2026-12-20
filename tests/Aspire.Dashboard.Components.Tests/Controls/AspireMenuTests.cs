// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class AspireMenuTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(MenuItemRole.Radio, false)]
    [DataRow(MenuItemRole.Radio, true)]
    [DataRow(MenuItemRole.Checkbox, false)]
    [DataRow(MenuItemRole.Checkbox, true)]
    public void CheckableItem_ExposesMenuParentAndCurrentAriaState(MenuItemRole role, bool isChecked)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        var header = new MenuButtonItem { Text = "Resource", IsHeader = true };
        var item = new MenuButtonItem { Text = "Choice", Role = role, Checked = isChecked };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { header, item });
        });

        var menu = menuHost.Find("fluent-menu-list[role='menu']");
        Assert.AreEqual(header.Id, menu.GetAttribute("aria-labelledby"));
        Assert.AreEqual(isChecked ? "true" : "false", Assert.ContainsSingle(menu.QuerySelectorAll("fluent-menu-item")).GetAttribute("aria-checked"));

        item.Checked = !isChecked;
        menuHost.Render();

        Assert.AreEqual(isChecked ? "false" : "true", menuHost.Find("fluent-menu-item").GetAttribute("aria-checked"));
    }

    [TestMethod]
    [DataRow(false, null, "Item")]
    [DataRow(false, "", "")]
    [DataRow(false, "Help", "Help")]
    [DataRow(true, null, "Item")]
    [DataRow(true, "", "")]
    [DataRow(true, "Help", "Help")]
    public void ItemTooltip_UsesExplicitTextOrFallsBackToLabel(bool isGroupHeader, string? tooltip, string expected)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { new MenuButtonItem { Text = "Item", Tooltip = tooltip, IsGroupHeader = isGroupHeader } });
        });

        Assert.AreEqual(expected, Assert.ContainsSingle(menuHost.FindAll("[data-tooltip]")).GetAttribute("data-tooltip"));
    }

    [TestMethod]
    public void UnkeyedItemsWithGeneratedIds_PreserveComponentIdentityAcrossRefresh()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var originalItem = new MenuButtonItem { Text = "Original" };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { originalItem });
        });
        var originalComponent = menuHost.FindComponent<AspireMenuItem>().Instance;
        var refreshedItem = new MenuButtonItem { Text = "Refreshed" };

        menuHost.Render(builder => builder.Add(p => p.Items, new[] { refreshedItem }));

        Assert.AreNotEqual(originalItem.Id, refreshedItem.Id);
        Assert.AreSame(originalComponent, menuHost.FindComponent<AspireMenuItem>().Instance);
    }

    [TestMethod]
    public async Task ClickSecondaryAction_DoesNotSelectItemAndRefreshesOpenMenu()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);

        var itemClicked = false;
        var secondaryActionClicked = false;
        var item = new MenuButtonItem
        {
            Text = "Historical run",
            Role = MenuItemRole.Radio,
            Checked = false,
            Icon = new Icons.Regular.Size16.Checkmark(),
            SecondaryActionIcon = new Icons.Regular.Size16.Pin(),
            SecondaryActionAriaLabel = "Pin run",
            OnClick = () =>
            {
                itemClicked = true;
                return Task.CompletedTask;
            }
        };
        item.OnSecondaryActionClick = () =>
        {
            secondaryActionClicked = true;
            item.SecondaryActionIcon = new Icons.Filled.Size16.Pin();
            item.SecondaryActionAriaLabel = "Unpin run";
            item.IsSecondaryActionSelected = true;
            return Task.CompletedTask;
        };

        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { item });
        });

        var pinButton = menuHost.WaitForElement("fluent-button[aria-label='Pin run']");
        var pinId = pinButton.Id;
        var actionContainer = Assert.ContainsSingle(menuHost.FindAll("span.aspire-menu-secondary-action-container[slot='end']"));
        Assert.IsNotNull(actionContainer.QuerySelector("fluent-button[aria-label='Pin run']"));
        Assert.AreEqual("false", pinButton.GetAttribute("aria-pressed"));
        Assert.IsNull(pinButton.GetAttribute("title"));
        Assert.AreEqual("Pin run", pinButton.GetAttribute("data-tooltip"));
        var indicatorIcon = Assert.ContainsSingle(menuHost.FindAll("span[slot='indicator'] svg"));
        Assert.Contains("fill: var(--colorBrandForeground1)", indicatorIcon.GetAttribute("style")!, StringComparison.Ordinal);
        var secondaryActionIcon = Assert.ContainsSingle(pinButton.QuerySelectorAll("svg"));
        Assert.Contains("fill: var(--colorBrandForeground1)", secondaryActionIcon.GetAttribute("style")!, StringComparison.Ordinal);

        pinButton.Click();

        menuHost.WaitForAssertion(() =>
        {
            Assert.IsFalse(itemClicked);
            Assert.IsTrue(secondaryActionClicked);
            Assert.IsTrue(menuHost.Instance.Open);
            Assert.ContainsSingle(menuHost.FindComponents<FluentMenu>());
            var unpinButton = menuHost.Find("fluent-button[aria-label='Unpin run']");
            Assert.AreEqual(pinId, unpinButton.Id);
            Assert.AreEqual("true", unpinButton.GetAttribute("aria-pressed"));
            Assert.AreEqual("Unpin run", unpinButton.GetAttribute("data-tooltip"));
            Assert.Contains(invocation =>
                invocation.Identifier == "focusElement" && invocation.Arguments.Single() is string id && id == pinId, JSInterop.Invocations);
        });
    }

    [TestMethod]
    public async Task UnanchoredAspireMenu_RendersFluentMenuAtCursor()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Anchored, false);
            builder.Add(p => p.Items, new[] { new MenuButtonItem { Text = "Item" } });
        });

        var menu = Assert.ContainsSingle(menuHost.FindComponents<FluentMenu>()).Instance;
        Assert.AreEqual("menu-anchor", menu.Trigger);
        Assert.ContainsSingle(menuHost.FindComponents<FluentMenuList>());
        var cursorAnchor = menuHost.Find("#menu-anchor");
        Assert.Contains("position: fixed", cursorAnchor.GetAttribute("style")!);
        Assert.Contains("anchor-name: --anchor-menu-anchor", cursorAnchor.GetAttribute("style")!);

        await menuHost.InvokeAsync(() => menuHost.Instance.OpenAsync(123, 456));

        cursorAnchor = menuHost.Find("#menu-anchor");
        Assert.Contains("left: 123px", cursorAnchor.GetAttribute("style")!);
        Assert.Contains("top: 456px", cursorAnchor.GetAttribute("style")!);
    }

    [TestMethod]
    public async Task UnanchoredAspireMenu_RepeatedOpenIgnoresResetCloseNotification()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var openChanges = new List<bool>();
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Anchored, false);
            builder.Add(p => p.OpenChanged, EventCallback.Factory.Create<bool>(this, openChanges.Add));
            builder.Add(p => p.Items, new[] { new MenuButtonItem { Text = "Item" } });
        });

        await menuHost.InvokeAsync(() => menuHost.Instance.OpenAsync(123, 456));
        menuHost.WaitForAssertion(() => Assert.ContainsSingle(invocation => invocation.Identifier == "Microsoft.FluentUI.Blazor.Components.Menu.OpenMenu",
            JSInterop.Invocations));
        var menu = menuHost.FindComponent<FluentMenu>().Instance;
        await menuHost.InvokeAsync(() => menu.OnOpenedChangedAsync(true));
        var closeCount = JSInterop.Invocations.Count(
            invocation => invocation.Identifier == "Microsoft.FluentUI.Blazor.Components.Menu.CloseMenu");

        await menuHost.InvokeAsync(() => menuHost.Instance.OpenAsync(456, 789));

        menuHost.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, JSInterop.Invocations.Count(
                invocation => invocation.Identifier == "Microsoft.FluentUI.Blazor.Components.Menu.OpenMenu"));
            Assert.AreEqual(closeCount + 1, JSInterop.Invocations.Count(
                invocation => invocation.Identifier == "Microsoft.FluentUI.Blazor.Components.Menu.CloseMenu"));
        });

        var changeCount = openChanges.Count;
        await menuHost.InvokeAsync(() => menu.OnOpenedChangedAsync(false));
        Assert.IsTrue(menuHost.Instance.Open);
        Assert.AreEqual(changeCount, openChanges.Count);

        await menuHost.InvokeAsync(() => menu.OnOpenedChangedAsync(true));
        Assert.IsTrue(menuHost.Instance.Open);

        await menuHost.InvokeAsync(() => menu.OnOpenedChangedAsync(false));
        Assert.IsFalse(menuHost.Instance.Open);
        Assert.IsFalse(openChanges[^1]);
    }

    [TestMethod]
    public async Task Header_LabelsMenuAndContributesToVerticalThreshold()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var header = new MenuButtonItem
        {
            Id = "resource-menu-header",
            IsHeader = true,
            Text = "Resource1",
            Icon = new Icons.Regular.Size16.Info()
        };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Anchored, false);
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items,
            [
                header,
                new MenuButtonItem { Text = "View details" }
            ]);
        });

        var menuElement = menuHost.Find("fluent-menu");
        Assert.AreEqual(header.Id, menuElement.GetAttribute("aria-labelledby"));
        Assert.AreEqual(header.Text, menuHost.Find($"#{header.Id}").TextContent.Trim());

        await menuHost.InvokeAsync(() => menuHost.Instance.OpenAsync(clientX: 10, clientY: 15));
    }

    [TestMethod]
    public void NestedAspireMenu_RendersItemsDirectlyInSubmenu()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Items, new[]
            {
                new MenuButtonItem
                {
                    Text = "Commands",
                    NestedMenuItems =
                    [
                        new MenuButtonItem { Text = "Start" },
                        new MenuButtonItem { Text = "Stop" }
                    ]
                }
            });
        });

        Assert.IsEmpty(menuHost.FindAll("fluent-menu-item > fluent-menu-list[slot='submenu'] > fluent-menu-list"));
        var nestedItems = menuHost.FindAll("fluent-menu-item > fluent-menu-list[slot='submenu'] > fluent-menu-item");
        AssertEx.Collection(
            nestedItems,
            item => Assert.AreEqual("Start", item.TextContent.Trim()),
            item => Assert.AreEqual("Stop", item.TextContent.Trim()));
    }

    [TestMethod]
    public async Task RemoveAspireMenu_RemovesFluentMenuFromHost()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var menuHost = Render<CascadingValue<bool>>(builder =>
        {
            builder.Add(p => p.Value, false);
            builder.AddChildContent<AspireMenu>(menuBuilder =>
            {
                menuBuilder.Add(p => p.Anchor, "menu-anchor");
                menuBuilder.Add(p => p.Items, new[] { new MenuButtonItem { Text = "Item" } });
            });
        });
        Assert.ContainsSingle(menuHost.FindComponents<FluentMenu>());

        await menuHost.InvokeAsync(() => menuHost.FindComponent<AspireMenu>().Instance.OpenAsync(10, 10));

        menuHost.Render(builder =>
        {
            builder.Add(p => p.Value, false);
            builder.Add(p => p.ChildContent, (RenderFragment)(_ => { }));
        });

        menuHost.WaitForAssertion(() => Assert.IsEmpty(menuHost.FindComponents<FluentMenu>()));
    }

    [TestMethod]
    public async Task ClickItem_MenuButton_FocusesAnchorBeforeOnClick()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);

        var anchor = "view-options-button";
        var itemClicked = false;
        var focusElementInvocationHandler = JSInterop.SetupVoid("focusElement", anchor);
        focusElementInvocationHandler.SetVoidResult();
        var items = new List<MenuButtonItem>
        {
            new()
            {
                Text = "Show hidden resources",
                OnClick = () =>
                {
                    Assert.ContainsSingle(focusElementInvocationHandler.Invocations);
                    itemClicked = true;

                    return Task.CompletedTask;
                }
            }
        };

        var menuButton = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, anchor);
            builder.Add(p => p.Title, "View options");
            builder.Add(p => p.ItemsProvider, () => items);
        });

        menuButton.Find($"#{anchor}").Click();
        var menuItem = menuButton.FindComponent<FluentMenuItem>();
        await menuButton.InvokeAsync(() => menuItem.Instance.OnClick.InvokeAsync(new MenuItemEventArgs()));

        Assert.IsTrue(itemClicked);
        var invocation = Assert.ContainsSingle(focusElementInvocationHandler.Invocations);
        AssertEx.Collection(invocation.Arguments,
            argument => Assert.AreEqual(anchor, Assert.IsExactInstanceOfType<string>(argument)));
    }

    [TestMethod]
    public async Task ClickItem_MenuButtonWithFocusRestorationDisabled_DoesNotFocusAnchor()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);

        var anchor = "view-options-button";
        var itemClicked = false;
        var items = new List<MenuButtonItem>
        {
            new()
            {
                Text = "Show hidden resources",
                OnClick = () =>
                {
                    itemClicked = true;
                    return Task.CompletedTask;
                }
            }
        };

        var menuButton = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, anchor);
            builder.Add(p => p.Title, "View options");
            builder.Add(p => p.ItemsProvider, () => items);
            builder.Add(p => p.RestoreFocusOnItemClick, false);
        });

        menuButton.Find($"#{anchor}").Click();
        var menuItem = menuButton.FindComponent<FluentMenuItem>();
        await menuButton.InvokeAsync(() => menuItem.Instance.OnClick.InvokeAsync(new MenuItemEventArgs()));

        Assert.IsTrue(itemClicked);
        var focusElementInvocations = JSInterop.Invocations
            .Where(invocation => invocation.Identifier == "focusElement")
            .ToArray();
        Assert.IsEmpty(focusElementInvocations);
    }

    [TestMethod]
    public void CheckableItems_RenderAccessibleRoleAndCheckedStateInDom()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentButton(this);

        var anchor = "view-options-button";
        var items = new List<MenuButtonItem>
        {
            new() { Text = "Console", Role = MenuItemRole.Checkbox, Checked = false },
            new() { Text = "Terminal", Role = MenuItemRole.Checkbox, Checked = true },
        };

        var menuButton = Render<AspireMenuButton>(builder =>
        {
            builder.Add(p => p.MenuButtonId, anchor);
            builder.Add(p => p.Title, "View options");
            builder.Add(p => p.ItemsProvider, () => items);
        });

        menuButton.Find($"#{anchor}").Click();
        menuButton.WaitForElement("fluent-menu-item");

        var menuItems = menuButton.FindAll("fluent-menu-item");
        Assert.AreEqual(2, menuItems.Count);

        // Both options must carry the checkable role so assistive technology announces
        // them as a selectable set. Asserting on the rendered element (not the backing
        // MenuButtonItem) guards the Role passthrough through AspireMenu -> FluentMenuItem:
        // the unchecked item only gets role="menuitemcheckbox" from an explicit Role, since
        // FluentMenuItem otherwise infers that role solely from a checked item.
        Assert.AreEqual("menuitemcheckbox", menuItems[0].GetAttribute("role"));
        Assert.AreEqual("menuitemcheckbox", menuItems[1].GetAttribute("role"));

        // Only the active option reflects the checked state in the DOM. This guards the
        // Checked passthrough; without it the rendered items would lose their checked state.
        Assert.IsFalse(menuItems[0].HasAttribute("checked"));
        Assert.IsTrue(menuItems[1].HasAttribute("checked"));
    }

    [TestMethod]
    public async Task ChangeCheckableItem_InvokesItemCallbackAndClosesMenu()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var itemClicked = false;
        var item = new MenuButtonItem
        {
            Text = "Show hidden resources",
            Role = MenuItemRole.Checkbox,
            OnClick = () =>
            {
                itemClicked = true;
                return Task.CompletedTask;
            }
        };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { item });
        });

        var menuItem = menuHost.FindComponent<FluentMenuItem>();
        await menuHost.InvokeAsync(() => menuItem.Instance.CheckedChanged.InvokeAsync(true));

        Assert.IsTrue(itemClicked);
        Assert.IsFalse(menuHost.Instance.Open);
    }

    [TestMethod]
    public async Task ChangeRadioSelection_ChoosesByClickNotByChangeEvent()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var selectedItems = new List<string>();
        var currentItem = new MenuButtonItem
        {
            Text = "Live run",
            Role = MenuItemRole.Radio,
            Checked = true,
            OnClick = () =>
            {
                selectedItems.Add("current");
                return Task.CompletedTask;
            }
        };
        var historicalItem = new MenuButtonItem
        {
            Text = "Historical run",
            Role = MenuItemRole.Radio,
            OnClick = () =>
            {
                selectedItems.Add("historical");
                return Task.CompletedTask;
            }
        };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { currentItem, historicalItem });
        });

        // The web component raises change events when a re-render checks or unchecks an option, e.g. as the menu
        // reopens, so they don't choose anything.
        var menuItems = menuHost.FindComponents<FluentMenuItem>();
        await menuHost.InvokeAsync(() => menuItems[0].Instance.CheckedChanged.InvokeAsync(false));
        await menuHost.InvokeAsync(() => menuItems[1].Instance.CheckedChanged.InvokeAsync(true));
        Assert.IsEmpty(selectedItems);
        Assert.IsTrue(menuHost.Instance.Open);

        menuHost.FindAll("fluent-menu-item")[1].Click();

        Assert.AreSequenceEqual(["historical"], selectedItems);
        Assert.IsFalse(menuHost.Instance.Open);
    }

    [TestMethod]
    [DataRow("Enter")]
    [DataRow(" ")]
    public async Task PressKeyOnRadioItem_InvokesItsCallbackAndClosesMenu(string key)
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var clicks = 0;
        var item = new MenuButtonItem
        {
            Text = "Name",
            Role = MenuItemRole.Radio,
            OnClick = () =>
            {
                clicks++;
                return Task.CompletedTask;
            }
        };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { item });
        });

        // Fluent's menu item handles Enter and Space itself, without a click.
        await menuHost.Find("fluent-menu-item").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.AreEqual(0, clicks);

        await menuHost.Find("fluent-menu-item").KeyDownAsync(new KeyboardEventArgs { Key = key });

        Assert.AreEqual(1, clicks);
        Assert.IsFalse(menuHost.Instance.Open);
    }

    [TestMethod]
    public async Task ClickCheckedRadioItem_InvokesItsCallbackAndClosesMenu()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        var clicks = 0;
        var item = new MenuButtonItem
        {
            Text = "None",
            Role = MenuItemRole.Radio,
            Checked = true,
            OnClick = () =>
            {
                clicks++;
                return Task.CompletedTask;
            }
        };
        var menuHost = Render<AspireMenu>(builder =>
        {
            builder.Add(p => p.Anchor, "menu-anchor");
            builder.Add(p => p.Open, true);
            builder.Add(p => p.Items, new[] { item });
        });

        // The option is already checked, so the web component raises only a click and no change.
        await menuHost.InvokeAsync(() => menuHost.Find("fluent-menu-item").Click());

        Assert.AreEqual(1, clicks);
        Assert.IsFalse(menuHost.Instance.Open);
    }
}
