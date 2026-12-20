// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Layout;

public partial class MainLayoutTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task TerminalsShortcut_RequiresLiveResourceService(bool isEnabled, bool isReadOnly)
    {
        var client = new TestDashboardClient(isEnabled: isEnabled,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>())
        {
            IsReadOnly = isReadOnly
        };
        SetupMainLayoutServices(dashboardClient: client);
        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        var initialUri = navigationManager.Uri;
        var expectedAvailable = isEnabled && !isReadOnly;
        cut.WaitForAssertion(() => Assert.AreEqual(expectedAvailable, shortcuts.IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals)));

        await cut.InvokeAsync(() => cut.Instance.OnPageKeyDownAsync(AspireKeyboardShortcut.GoToTerminals));

        Assert.AreEqual(expectedAvailable ? navigationManager.ToAbsoluteUri(DashboardUrls.TerminalsUrl()).AbsoluteUri : initialUri,
            navigationManager.Uri);
    }

    [TestMethod]
    [DataRow("/terminals")]
    [DataRow("/terminals/resource/shell")]
    public async Task MobileNavigation_OnTerminalPage_OnlyResourceTerminalIsCurrent(string url)
    {
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        SetupMainLayoutServices(dashboardClient: client);
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: false, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var terminalTitle = Resources.TerminalStrings.TerminalTitle;
        cut.Instance.SetPageNavMenuEntries(() => [new("terminal", terminalTitle, () => Task.CompletedTask, IsActive: true)]);
        cut.WaitForAssertion(() => Assert.IsTrue(Services.GetRequiredService<ShortcutManager>().IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals)));

        await cut.InvokeAsync(() => cut.Find($"#{MainLayout.NavigationButtonId}").Click());

        Assert.AreSequenceEqual(
            [terminalTitle, Resources.Layout.MainLayoutHelp, Resources.Layout.MainLayoutLaunchNotifications, Resources.Layout.MainLayoutLaunchSettings],
            cut.FindAll("fluent-menu-item").Select(item => item.GetAttribute("data-tooltip")));
        var currentItem = Assert.ContainsSingle(cut.FindAll("""fluent-menu-item[aria-current="page"]"""));
        Assert.AreEqual(terminalTitle, currentItem.TextContent.Trim());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ResourceTerminalsNavigation_RunSwitchCancelsAndRestartsAvailabilityWatch(bool isDesktop)
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [TerminalSetupHelpers.CreateTerminalResource("shell")],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>())
        {
            OnResourceSubscriptionDisposed = () => disposed.TrySetResult()
        };
        var runStore = new FluentUISetupHelpers.TestDashboardRunStore(
        [
            new("current", DashboardRunStore.SchemaVersion, DateTimeOffset.UnixEpoch, null, false, "TestApp", string.Empty, true),
            new("historical", DashboardRunStore.SchemaVersion, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, true, "TestApp", string.Empty, false)
        ]);
        SetupMainLayoutServices(dashboardRunStore: runStore, dashboardClient: client);
        var selection = Assert.IsExactInstanceOfType<FluentUISetupHelpers.TestDashboardRunSelection>(Services.GetRequiredService<IDashboardRunSelection>());
        selection.OnSelectRun = runId => client.IsReadOnly = runId is not null;
        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        cut.WaitForAssertion(() => Assert.IsTrue(shortcuts.IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals)));
        Assert.AreEqual(1, client.ResourceSubscriptionCount);
        await cut.InvokeAsync(() => cut.Instance.SwitchDashboardRunAsync("historical"));
        await disposed.Task.WaitAsync(DefaultWaitTimeout);
        Assert.IsFalse(shortcuts.IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals));
        Assert.IsEmpty(cut.FindComponents<NavigationAvailabilityProvider>());
        await cut.InvokeAsync(() => cut.Instance.SwitchDashboardRunAsync(null));
        cut.WaitForAssertion(() => Assert.IsTrue(shortcuts.IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals)));
        Assert.AreEqual(2, client.ResourceSubscriptionCount);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task ResourceTerminalsNavigation_TracksCapabilitiesIncludingHiddenResources(bool isDesktop, bool hidden)
    {
        var updates = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true, resourceChannelProvider: () => updates);
        SetupMainLayoutServices(dashboardClient: client);
        var cut = Render<MainLayout>(builder => builder.Add(p => p.ViewportInformation,
            new ViewportInformation(IsDesktop: isDesktop, IsUltraLowHeight: false, IsUltraLowWidth: false)));
        var shortcuts = Services.GetRequiredService<ShortcutManager>();
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        AssertNavigation(false);
        await AssertShortcutNavigationAsync(false);
        var resource = TerminalSetupHelpers.CreateTerminalResource("shell", hidden: hidden);
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, resource)]);
        cut.WaitForAssertion(() => AssertNavigation(true));
        await AssertShortcutNavigationAsync(true);
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("shell"))]);
        cut.WaitForAssertion(() => AssertNavigation(false));
        await AssertShortcutNavigationAsync(false);
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, resource)]);
        cut.WaitForAssertion(() => AssertNavigation(true));
        await AssertShortcutNavigationAsync(true);
        await updates.Writer.WriteAsync([new(ResourceViewModelChangeType.Delete, resource)]);
        cut.WaitForAssertion(() => AssertNavigation(false));
        await AssertShortcutNavigationAsync(false);

        void AssertNavigation(bool expected)
        {
            Assert.AreEqual(expected, cut.Instance.SubscribedShortcuts.Contains(AspireKeyboardShortcut.GoToTerminals));
            Assert.AreEqual(expected, shortcuts.IsShortcutAvailable(AspireKeyboardShortcut.GoToTerminals));
        }

        async Task AssertShortcutNavigationAsync(bool expected)
        {
            await cut.InvokeAsync(() => navigationManager.NavigateTo(DashboardUrls.MetricsUrl()));
            await cut.InvokeAsync(() => shortcuts.OnGlobalKeyDown(AspireKeyboardShortcut.GoToTerminals));
            Assert.AreEqual(
                navigationManager.ToAbsoluteUri(expected ? DashboardUrls.TerminalsUrl() : DashboardUrls.MetricsUrl()).AbsoluteUri,
                navigationManager.Uri);
        }
    }
}
