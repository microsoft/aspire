// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Bunit;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aspire.Dashboard.Components.Tests.Layout;

public partial class MainLayoutTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task TerminalDock_RequiresResourceService(bool isEnabled, bool isDesktop)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var subscriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(
            isEnabled: isEnabled,
            terminalChannelProvider: () =>
            {
                subscriptionStarted.TrySetResult();
                return updates;
            },
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalDock(this);
        SetupMainLayoutServices(dashboardClient: client);

        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var label = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>()[
            isDesktop ? nameof(Resources.TerminalStrings.MainLayoutToggleTerminalDock) : nameof(Resources.TerminalStrings.TerminalTitle)].Value;
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        var toggleSelector = isDesktop ? $"fluent-button[aria-label='{label}']" : $"fluent-menu-item[data-tooltip='{label}']";
        if (!isDesktop)
        {
            await cut.InvokeAsync(() => cut.Find($"#{MainLayout.NavigationButtonId}").Click());
        }

        Assert.AreEqual(isEnabled ? 1 : 0, cut.FindComponents<TerminalDock>().Count);
        Assert.IsEmpty(cut.FindAll(toggleSelector));
        await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock));

        if (isEnabled)
        {
            // Subscription starts on a worker without triggering a render; a render-driven wait can miss it.
            await subscriptionStarted.Task.DefaultTimeout();
            Assert.AreEqual(1, client.ActiveTerminalSubscriptionCount);
            Assert.ContainsSingle(cut.FindAll(".terminal-dock"));
            var dock = cut.FindComponent<TerminalDock>().Instance;
            await cut.InvokeAsync(() => client.SetConnectionState(DashboardConnectionState.Disconnected));
            cut.Render();
            Assert.AreSame(dock, cut.FindComponent<TerminalDock>().Instance);
            Assert.IsEmpty(cut.FindAll(toggleSelector));
            await cut.InvokeAsync(() => dock.DisposeAsync().AsTask()).DefaultTimeout();
        }
        else
        {
            Assert.IsEmpty(cut.FindAll(".terminal-dock"));
            Assert.IsFalse(subscriptionStarted.Task.IsCompleted);
            Assert.AreEqual(0, client.TerminalSubscriptionCount);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task TerminalDock_RunSelection_OnlySubscribesWhileLive(bool startHistorical, bool isDesktop)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var subscriptionDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(
            isEnabled: true,
            terminalChannelProvider: () => updates,
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>())
        {
            OnTerminalSubscriptionDisposed = () => subscriptionDisposed.TrySetResult()
        };
        var runStore = new FluentUISetupHelpers.TestDashboardRunStore(
        [
            new("current", DashboardRunStore.SchemaVersion, DateTimeOffset.UnixEpoch, null, false, "TestApp", string.Empty, true),
            new("historical", DashboardRunStore.SchemaVersion, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, true, "TestApp", string.Empty, false)
        ]);
        // Main layout setup renders the message bar provider, which freezes service registration.
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalDock(this);
        SetupMainLayoutServices(dashboardRunStore: runStore, dashboardClient: client);
        var selection = Assert.IsExactInstanceOfType<FluentUISetupHelpers.TestDashboardRunSelection>(Services.GetRequiredService<IDashboardRunSelection>());
        selection.OnSelectRun = runId => client.IsReadOnly = runId is not null;
        if (startHistorical)
        {
            selection.SelectRun("historical");
        }

        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        var label = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>()[
            isDesktop ? nameof(Resources.TerminalStrings.MainLayoutToggleTerminalDock) : nameof(Resources.TerminalStrings.TerminalTitle)].Value;
        var toggleSelector = isDesktop ? $"fluent-button[aria-label='{label}']" : $"fluent-menu-item[data-tooltip='{label}']";
        if (!isDesktop)
        {
            await cut.InvokeAsync(() => cut.Find($"#{MainLayout.NavigationButtonId}").Click());
        }

        if (startHistorical)
        {
            Assert.IsEmpty(cut.FindComponents<TerminalDock>());
            Assert.IsEmpty(cut.FindAll(toggleSelector));
            Assert.AreEqual(0, client.TerminalSubscriptionCount);
            await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock));
            await cut.InvokeAsync(() => cut.Instance.SwitchDashboardRunAsync(null));
        }

        var originalDock = cut.FindComponent<TerminalDock>().Instance;
        Assert.IsEmpty(cut.FindAll(toggleSelector));
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "old"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("old", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
            Assert.AreEqual(1, client.ActiveTerminalSubscriptionCount);
        });

        await cut.InvokeAsync(() => cut.Instance.SwitchDashboardRunAsync("historical"));
        await subscriptionDisposed.Task.DefaultTimeout();
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindComponents<TerminalDock>());
            Assert.IsEmpty(cut.FindAll(toggleSelector));
            Assert.AreEqual(0, client.ActiveTerminalSubscriptionCount);
        });
        await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock));
        Assert.IsEmpty(cut.FindComponents<TerminalDock>());

        // The next subscription receives only the new live snapshot; no terminal from the previous dock survives.
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("new"));
        await cut.InvokeAsync(() => cut.Instance.SwitchDashboardRunAsync(null));
        var newDock = cut.FindComponent<TerminalDock>().Instance;
        Assert.AreNotSame(originalDock, newDock);
        Assert.IsEmpty(cut.FindAll(toggleSelector));
        await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("new", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
            Assert.AreEqual(2, client.TerminalSubscriptionCount);
            Assert.AreEqual(1, client.ActiveTerminalSubscriptionCount);
        });

        await cut.InvokeAsync(() => newDock.DisposeAsync().AsTask()).DefaultTimeout();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TerminalDock_Shortcut_CanOpenCollapseAndReopenWithoutNavigationEntry(bool isDesktop)
    {
        var client = new TestDashboardClient(
            isEnabled: true,
            terminalChannelProvider: () => Channel.CreateUnbounded<WatchTerminalsUpdate>(),
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalDock(this);
        SetupMainLayoutServices(dashboardClient: client);

        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var label = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>()[
            isDesktop ? nameof(Resources.TerminalStrings.MainLayoutToggleTerminalDock) : nameof(Resources.TerminalStrings.TerminalTitle)].Value;
        var toggleSelector = isDesktop ? $"header fluent-button[aria-label='{label}']" : $"fluent-menu-item[data-tooltip='{label}']";
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        var dock = cut.FindComponent<TerminalDock>().Instance;
        Assert.IsEmpty(cut.FindAll(".terminal-dock"));

        if (!isDesktop)
        {
            await cut.InvokeAsync(() => cut.Find($"#{MainLayout.NavigationButtonId}").Click());
            Assert.ContainsSingle(cut.FindAll(".mobile-nav-menu"));
            Assert.IsEmpty(cut.FindAll(toggleSelector));
            await cut.InvokeAsync(() => cut.Find($"#{MainLayout.NavigationButtonId}").Click());
        }

        foreach (var visible in new[] { true, false, true })
        {
            await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock));

            cut.WaitForAssertion(() =>
            {
                Assert.IsEmpty(cut.FindAll(toggleSelector));
                Assert.IsEmpty(cut.FindAll(".mobile-nav-menu"));
                var panel = Assert.ContainsSingle(cut.FindAll(".terminal-dock"));
                Assert.AreEqual(visible ? "false" : "true", panel.GetAttribute("aria-hidden"));
                Assert.AreEqual(!visible, panel.HasAttribute("inert"));
                Assert.Contains(visible ? "visible" : "collapsed", panel.ClassList);
                Assert.AreSame(dock, cut.FindComponent<TerminalDock>().Instance);
            });
        }

        await cut.InvokeAsync(() => dock.DisposeAsync().AsTask()).DefaultTimeout();
    }
}
