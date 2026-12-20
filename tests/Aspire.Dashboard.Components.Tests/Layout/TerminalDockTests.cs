// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Bunit;
using Grpc.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using FluentMessageIntent = Microsoft.FluentUI.AspNetCore.Components.MessageBarIntent;
using INotificationService = Aspire.Dashboard.Model.INotificationService;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
[UseCulture("en-US")]
public partial class TerminalDockTests : DashboardTestContext
{
    [TestMethod]
    public async Task Reorder_PreservesSelectionViewersAndOrderAcrossSnapshots()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        TerminalSetupHelpers.SetupTerminalComponents(this,
            TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates));
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second", "third"));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindComponents<TerminalView>().Count));
        var views = cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray();
        await cut.FindAll("[role=tab]")[1].ClickAsync(new());

        await cut.Instance.ReorderTerminalAsync("first", "third", after: true);
        Assert.AreSequenceEqual(["second", "third", "first"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
        Assert.AreEqual("second", cut.Find("[aria-selected=true]").TextContent.Trim());
        Assert.AreSequenceEqual([views[1], views[2], views[0]], cut.FindComponents<TerminalView>().Select(view => view.Instance));

        await cut.Instance.ReorderTerminalAsync("first", "second", after: false);
        Assert.AreSequenceEqual(["first", "second", "third"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
        await cut.Instance.ReorderTerminalAsync("third", "first", after: false);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second", "third", "fourth"));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["third", "first", "second", "fourth"],
            cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim())));
        Assert.AreEqual("second", cut.Find("[aria-selected=true]").TextContent.Trim());
        cut.WaitForAssertion(() => Assert.AreEqual(4, JSInterop.Invocations.Count(i => i.Identifier == "initTerminal")));

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "second"));
        cut.WaitForAssertion(() => Assert.AreEqual("fourth", cut.Find("[aria-selected=true]").TextContent.Trim()));
        await cut.Instance.ReorderTerminalAsync("second", "first", after: false);
        await cut.Instance.ReorderTerminalAsync("first", "second", after: false);
        await cut.Instance.ReorderTerminalAsync("first", "first", after: true);
        Assert.AreSequenceEqual(["third", "first", "fourth"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
    }

    [TestMethod]
    public async Task WorkloadMetadata_PreservesStaticTabTitlesWithoutExtraHeaderOrRemounting()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        TerminalSetupHelpers.SetupTerminalComponents(this,
            TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates));
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count));
        var views = cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray();
        for (var i = 0; i < views.Length; i++)
        {
            var index = i;
            await cut.InvokeAsync(() => views[index].OnTerminalStateChanged(new TerminalToolbarState
            {
                TerminalId = 1, Generation = 1, Connected = true,
                Title = $"title-{index}", WorkingDirectory = $"/work/{index}",
                ProgressState = "normal", ProgressPercentage = 20 + index
            }));
        }
        Assert.AreSequenceEqual(["first", "second"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
        Assert.IsEmpty(cut.FindComponents<TerminalTitle>());
        Assert.AreEqual(string.Empty, cut.Find(".terminal-dock-filler").TextContent);
        await cut.FindAll(".terminal-dock-tab-select")[1].ClickAsync(new());
        Assert.AreSequenceEqual(["first", "second"], cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
        Assert.AreEqual("second", cut.Find("[aria-selected=true]").TextContent.Trim());
        Assert.IsEmpty(cut.FindComponents<TerminalTitle>());
        Assert.AreEqual(string.Empty, cut.Find(".terminal-dock-filler").TextContent);
        Assert.AreSequenceEqual(views, cut.FindComponents<TerminalView>().Select(view => view.Instance));
        Assert.AreEqual(2, JSInterop.Invocations.Count(i => i.Identifier == "initTerminal"));
    }

    [TestMethod]
    public async Task EmptyDock_ShowsHeadingDocumentationAndKeyboardHint()
    {
        var client = new TestDashboardClient(isEnabled: true);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);

        var panel = cut.Find(".terminal-dock-panel-card");
        AssertEx.Collection(panel.Children,
            icon => Assert.Contains("terminal-dock-panel-icon", icon.ClassList),
            heading =>
            {
                Assert.AreEqual("H3", heading.TagName);
                Assert.AreEqual("No docked terminals", heading.TextContent);
            },
            link =>
            {
                Assert.AreEqual("A", link.TagName);
                Assert.AreEqual("More information", link.TextContent);
                Assert.AreEqual("https://aka.ms/aspire/dashboard-terminal", link.GetAttribute("href"));
                Assert.AreEqual("_blank", link.GetAttribute("target"));
                Assert.AreEqual("noopener noreferrer", link.GetAttribute("rel"));
            },
            hint => Assert.AreEqual("Press the backtick key (`) to hide this panel.", hint.TextContent));
        Assert.IsEmpty(cut.FindAll("[role=tab]"));
        Assert.IsEmpty(cut.FindComponents<TerminalView>());
        Assert.AreEqual(0, client.ResourceSubscriptionCount);
    }

    [TestMethod]
    [DataRow("", "terminal", "terminal")]
    [DataRow("/aspire/nested", "terminal", "terminal")]
    [DataRow("", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B")]
    [DataRow("/aspire/nested", "terminal #1/?%+", "terminal%20%231%2F%3F%25%2B")]
    public async Task AppHostTerminalEndpoint_UsesDashboardBaseUri(string pathBase, string terminalId, string escapedTerminalId)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        Services.AddSingleton<NavigationManager>(new TestNavigationManager($"https://dashboard.example{pathBase}/"));
        TerminalSetupHelpers.SetupTerminalComponents(this, client, pathBase);
        Services.GetRequiredService<NavigationManager>().NavigateTo("consolelogs/resource/other");
        var cut = Render<TerminalDock>();

        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot(terminalId));

        cut.WaitForAssertion(() => TerminalSetupHelpers.AssertSingleTerminalConnection(this,
            $"wss://dashboard.example{pathBase}/api/apphost-terminal?terminalId={escapedTerminalId}"));
    }

    [TestMethod]
    [DataRow(400, 900, 120, 900, 400)]
    [DataRow(-1, 900, 120, 900, 120)]
    [DataRow(1400, 1600, 120, 1200, 1200)]
    [DataRow(1200, 600, 120, 600, 600)]
    [DataRow(320, 90, 90, 90, 90)]
    public async Task ResizeDock_UpdatesAccessibleBoundsWithoutRemountingTerminals(
        int requestedHeight, int viewportHeight, int minimum, int maximum, int expectedHeight)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count));
        var terminals = cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray();
        Assert.AreSequenceEqual([true, false], terminals.Select(terminal => terminal.AutoFit));

        await cut.InvokeAsync(() => cut.Instance.SetHeightAsync(requestedHeight, viewportHeight));
        var dock = cut.Find(".terminal-dock");
        var handle = cut.Find("[role=separator]");
        Assert.AreEqual($"height: {expectedHeight}px;", dock.GetAttribute("style"));
        Assert.AreEqual("0", handle.GetAttribute("tabindex"));
        Assert.AreEqual("horizontal", handle.GetAttribute("aria-orientation"));
        Assert.AreEqual("Terminals", handle.GetAttribute("aria-label"));
        Assert.AreEqual(dock.Id, handle.GetAttribute("aria-controls"));
        Assert.AreEqual(minimum.ToString(), handle.GetAttribute("aria-valuemin"));
        Assert.AreEqual(maximum.ToString(), handle.GetAttribute("aria-valuemax"));
        Assert.AreEqual(expectedHeight.ToString(), handle.GetAttribute("aria-valuenow"));
        Assert.AreEqual($"{expectedHeight} pixels high", handle.GetAttribute("aria-valuetext"));
        Assert.AreEqual("ArrowUp ArrowDown Shift+ArrowUp Shift+ArrowDown Home End", handle.GetAttribute("aria-keyshortcuts"));
        Assert.IsNull(handle.GetAttribute("title"));
        var resizeHelp = cut.Find($"#{handle.GetAttribute("aria-describedby")}");
        Assert.IsTrue(resizeHelp.HasAttribute("hidden"));
        Assert.AreEqual("Use Up or Down to resize, Shift for larger steps, Home for minimum height, and End for maximum height.",
            resizeHelp.TextContent);
        Assert.AreSequenceEqual(terminals, cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray());
        Assert.AreEqual("first", cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
        Assert.IsEmpty(client.ClosedTerminals);
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        Assert.AreSequenceEqual([false, false], terminals.Select(terminal => terminal.AutoFit));
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        Assert.AreSequenceEqual([true, false], terminals.Select(terminal => terminal.AutoFit));
    }

    [TestMethod]
    public async Task ResizeDock_AfterDisposal_DoesNotUpdateState()
    {
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient();
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        var height = cut.Find(".terminal-dock").GetAttribute("style");

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        await cut.InvokeAsync(() => cut.Instance.SetHeightAsync(500, 800));

        Assert.AreEqual(height, cut.Find(".terminal-dock").GetAttribute("style"));
        Assert.AreSequenceEqual(["registerResizeHandle", "unregisterResizeHandle"], JSInterop.Invocations
            .Where(invocation => invocation.Identifier is "registerResizeHandle" or "unregisterResizeHandle")
            .Select(invocation => invocation.Identifier));
    }

    [TestMethod]
    public async Task WatchUpdates_ReplaceSnapshotAndSelectAppHostTerminals()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();

        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        Assert.AreEqual("No docked terminals", cut.Find(".terminal-dock-panel-heading").TextContent);
        Assert.AreEqual("Press the backtick key (`) to hide this panel.", cut.Find(".terminal-dock-panel-hint").TextContent);
        var helpLink = cut.Find(".terminal-dock-panel a");
        Assert.AreEqual(Resources.TerminalStrings.TerminalDockMoreInformation, helpLink.TextContent);
        Assert.AreEqual("https://aka.ms/aspire/dashboard-terminal", helpLink.GetAttribute("href"));
        Assert.AreEqual("_blank", helpLink.GetAttribute("target"));
        Assert.AreEqual("noopener noreferrer", helpLink.GetAttribute("rel"));
        Assert.AreSequenceEqual(["Scroll terminal tabs left", "Scroll terminal tabs right", "Open terminal in a new window", "Hide terminal panel (`)"],
            cut.FindAll(".terminal-dock-tabstrip fluent-button").Select(button => button.GetAttribute("aria-label")));
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() => Assert.AreEqual("first", cut.Find(".terminal-dock-tab.active").TextContent.Trim()));

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Added, "third"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(3, cut.FindAll(".terminal-dock-tab").Count);
            Assert.AreEqual("first", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
            Assert.IsEmpty(cut.FindAll(".terminal-dock-panel"));
        });

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "second"));
        cut.WaitForAssertion(() => Assert.AreEqual("second", cut.Find(".terminal-dock-tab.active").TextContent.Trim()));

        // A reconnect snapshot can omit the selected terminal without sending its individual removal.
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("replacement"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("replacement", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
            Assert.ContainsSingle(cut.FindComponents<TerminalView>());
        });

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        Assert.AreEqual(0, client.ActiveTerminalSubscriptionCount);
        Assert.AreSequenceEqual(["registerTabNavigation", "unregisterTabNavigation"], JSInterop.Invocations
            .Where(invocation => invocation.Identifier is "registerTabNavigation" or "unregisterTabNavigation")
            .Select(invocation => invocation.Identifier));
        await Services.GetRequiredService<ShortcutManager>().OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock);
    }

    [TestMethod]
    [DataRow(false, "second", new[] { "first", "second" }, "second")]
    [DataRow(true, "second", new[] { "first", "second" }, "second")]
    [DataRow(false, "removed", new[] { "first" }, "first")]
    [DataRow(true, "removed", new[] { "first" }, "first")]
    [DataRow(false, "removed", new string[0], null)]
    [DataRow(true, "removed", new string[0], null)]
    public async Task RecoverySnapshot_RevealsDockWithoutResurrectingRemovedTerminals(
        bool previouslyOpened, string activatedId, string[] ids, string? selectedId)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        if (previouslyOpened)
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second", "removed"));
            cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll("[role=tab]").Count));
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
        }

        var recovery = TerminalSetupHelpers.Snapshot(ids);
        recovery.Snapshot.ActivatedTerminalId = activatedId;
        await updates.Writer.WriteAsync(recovery);
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.Find(".terminal-dock").HasAttribute("inert"));
            Assert.IsEmpty(cut.FindAll(".terminal-dock.collapsed"));
            Assert.AreSequenceEqual(ids, cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()));
            Assert.AreEqual(ids.Length, cut.FindComponents<TerminalView>().Count);
            if (selectedId is null)
            {
                Assert.AreEqual("No docked terminals", cut.Find(".terminal-dock-panel-heading").TextContent);
            }
            else
            {
                Assert.AreEqual(selectedId, cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
            }
        });

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Added, "later"));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(ids.Append("later"), cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim())));
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecoverySnapshot_WithoutActivationDoesNotRevealDock(bool previouslyOpened)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnTerminalUpdateProcessed = _ => processed.TrySetResult();
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        if (previouslyOpened)
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
        }

        var renderCount = cut.RenderCount;
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("replacement"));
        await processed.Task.DefaultTimeout();
        cut.WaitForAssertion(() =>
        {
            if (previouslyOpened)
            {
                Assert.IsTrue(cut.RenderCount > renderCount);
                Assert.IsTrue(cut.Find(".terminal-dock.collapsed").HasAttribute("inert"));
                Assert.AreEqual("replacement", cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
            }
            else
            {
                Assert.AreEqual(renderCount, cut.RenderCount);
                Assert.IsEmpty(cut.FindAll(".terminal-dock"));
            }
        });
    }

    [TestMethod]
    public async Task SelectTab_UpdatesAccessibleSelectionWithoutRemountingPanes()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second", "third"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(3, cut.FindAll("[role=tab]").Count);
            Assert.AreEqual(3, cut.FindComponents<TerminalView>().Count);
        });
        var terminals = cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray();
        Assert.AreEqual("Terminals", cut.Find("[role=tablist]").GetAttribute("aria-label"));

        foreach (var selected in new[] { 2, 0, 1 })
        {
            await cut.FindAll("[role=tab]")[selected].ClickAsync(new());
            var tabs = cut.FindAll("[role=tab]");
            var panes = cut.FindAll("[role=tabpanel]");
            var closeButtons = cut.FindAll(".terminal-dock-tab-close");
            for (var i = 0; i < tabs.Count; i++)
            {
                Assert.AreEqual(i == selected ? "0" : "-1", tabs[i].GetAttribute("tabindex"));
                Assert.AreEqual(i == selected ? "true" : "false", tabs[i].GetAttribute("aria-selected"));
                Assert.AreEqual(panes[i].Id, tabs[i].GetAttribute("aria-controls"));
                Assert.AreEqual(tabs[i].Id, panes[i].GetAttribute("aria-labelledby"));
                Assert.AreEqual(i != selected, panes[i].HasAttribute("inert"));
                Assert.AreEqual(i != selected ? "true" : "false", panes[i].GetAttribute("aria-hidden"));
                Assert.AreEqual(i == selected ? "0" : "-1", closeButtons[i].GetAttribute("tabindex"));
                Assert.AreEqual($"Close terminal '{tabs[i].TextContent.Trim()}'", closeButtons[i].GetAttribute("aria-label"));
                Assert.AreEqual("button", tabs[i].GetAttribute("type"));
            }

            Assert.AreSequenceEqual(terminals, cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray());
        }

        Assert.AreSequenceEqual(["initTerminal", "initTerminal", "initTerminal"], JSInterop.Invocations
            .Where(invocation => invocation.Identifier is "initTerminal" or "disposeTerminal" or "reconnectTerminal")
            .Select(invocation => invocation.Identifier));
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    [DataRow(0, "second", false)]
    [DataRow(1, "third", false)]
    [DataRow(2, "second", false)]
    [DataRow(0, "second", true)]
    [DataRow(1, "third", true)]
    [DataRow(2, "second", true)]
    public async Task CloseActiveTab_WaitsForWatchRemovalAndSelectsAdjacentTab(int selected, string next, bool useSnapshot)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(
            terminalChannelProvider: () => updates,
            closeTerminal: (_, _) => completion.Task);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        string[] ids = ["first", "second", "third"];
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot(ids));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll("[role=tab]").Count));
        // Window adoption can still rerender the dock after its tabs appear. Find and dispatch together so
        // the click never captures an event handler from the preceding render.
        await cut.InvokeAsync(() => cut.FindAll("[role=tab]")[selected].ClickAsync(new()));

        var close = cut.InvokeAsync(() => cut.FindAll(".terminal-dock-tab-close")[selected].ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual([ids[selected]], client.ClosedTerminals.ToArray()));
        Assert.AreEqual(3, cut.FindAll("[role=tab]").Count);
        Assert.AreEqual(ids[selected], cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());

        await updates.Writer.WriteAsync(useSnapshot
            ? TerminalSetupHelpers.Snapshot(ids.Where(id => id != ids[selected]).ToArray())
            : TerminalSetupHelpers.Change(TerminalChangeType.Removed, ids[selected]));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, cut.FindAll("[role=tab]").Count);
            Assert.AreEqual(next, cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
            Assert.AreEqual("0", cut.Find("[role=tab][aria-selected=true]").GetAttribute("tabindex"));
        });
        completion.SetResult();
        await close.DefaultTimeout();
    }

    [TestMethod]
    public async Task DisconnectedBanner_ClosesOwningTabAndWaitsForWatchRemoval()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(
            terminalChannelProvider: () => updates, closeTerminal: (_, _) => completion.Task);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count));
        var views = cut.FindComponents<TerminalView>();
        await cut.InvokeAsync(() => views[0].Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Disconnected = true
        }));
        var click = cut.InvokeAsync(() => cut.Find(".terminal-close-tab").ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["first"], client.ClosedTerminals.ToArray()));
        Assert.AreEqual(2, cut.FindAll("[role=tab]").Count);
        Assert.IsEmpty(cut.FindAll(".terminal-restart-resource"));

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "first"));
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll("[role=tab]"));
            Assert.AreEqual("second", cut.Find("[aria-selected=true]").TextContent.Trim());
            Assert.AreSame(views[1].Instance, cut.FindComponent<TerminalView>().Instance);
        });
        completion.SetResult();
        await click;
    }

    [TestMethod]
    public async Task LastTabRemoved_EmptyDockCanReceiveAnotherAppHostTerminal()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "first"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll("[role=tab]")));

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "first"));
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll("[role=tablist]"));
            Assert.IsEmpty(cut.FindAll("[role=tabpanel]"));
            Assert.AreEqual("No docked terminals", cut.Find(".terminal-dock-panel-heading").TextContent);
            Assert.AreSequenceEqual(["Scroll terminal tabs left", "Scroll terminal tabs right", "Open terminal in a new window", "Hide terminal panel (`)"],
                cut.FindAll(".terminal-dock-tabstrip fluent-button").Select(button => button.GetAttribute("aria-label")));
        });

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Added, "second"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("second", cut.Find("[role=tab][aria-selected=true]").TextContent.Trim());
            Assert.IsEmpty(cut.FindAll(".terminal-dock-panel"));
        });
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    public async Task CloseInactiveTab_DoesNotChangeSelection()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second", "third"));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindAll(".terminal-dock-tab").Count));

        await cut.FindAll(".terminal-dock-tab-close")[1].ClickAsync(new());
        Assert.AreSequenceEqual(["second"], client.ClosedTerminals.ToArray());
        Assert.AreEqual("first", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
        Assert.IsEmpty(Services.GetRequiredService<INotificationService>().GetNotifications());

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "second"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, cut.FindAll(".terminal-dock-tab").Count);
            Assert.AreEqual("first", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CloseTab_TimesOut_NotifiesEvenAfterTabRemoval(bool removeWhileWaiting)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(
            terminalChannelProvider: () => updates,
            closeTerminal: (_, _) => completion.Task);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var toasts = Render<FluentToastProvider>();
        var notifications = Services.GetRequiredService<INotificationService>();
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        var snapshot = TerminalSetupHelpers.Snapshot("terminal-id");
        snapshot.Snapshot.Terminals[0].Title = "Setup shell";
        await updates.Writer.WriteAsync(snapshot);
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock-tab")));

        var close = cut.Find(".terminal-dock-tab-close").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["terminal-id"], client.ClosedTerminals.ToArray()));
        Assert.IsEmpty(notifications.GetNotifications());

        if (removeWhileWaiting)
        {
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "terminal-id"));
            cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".terminal-dock-tab")));
        }

        completion.SetException(new RpcException(new Status(StatusCode.DeadlineExceeded, "Terminal disposal timed out.")));
        await close.DefaultTimeout();

        var notification = Assert.ContainsSingle(notifications.GetNotifications()).Entry;
        Assert.AreEqual("Terminal close timed out", notification.Title);
        Assert.AreEqual("Timed out waiting for terminal 'Setup shell' to shut down. Cleanup is continuing in the background.", notification.Body);
        Assert.AreEqual(FluentMessageIntent.Warning, notification.Intent);
        var toast = Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance;
        Assert.AreEqual(ToastIntent.Warning, toast.Intent);
        Assert.AreEqual(notification.Body, toast.Title);
        Assert.AreEqual(1, notifications.UnreadCount);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task HideDock_IsInertWithoutClosingOrRemountingTerminals(bool hideWithShortcut, bool reopenFromAppHost)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, cut.FindAll(".terminal-dock-tab").Count);
            Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count);
        });
        var terminals = cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray();
        var height = cut.Find(".terminal-dock").GetAttribute("style");
        Assert.IsFalse(cut.Find(".terminal-dock").HasAttribute("inert"));
        Assert.AreEqual("false", cut.Find(".terminal-dock").GetAttribute("aria-hidden"));

        if (hideWithShortcut)
        {
            await Services.GetRequiredService<ShortcutManager>().OnGlobalKeyDown(AspireKeyboardShortcut.ToggleTerminalDock);
        }
        else
        {
            await cut.Find(".terminal-dock-collapse").ClickAsync(new());
        }

        var collapsed = Assert.ContainsSingle(cut.FindAll(".terminal-dock.collapsed"));
        Assert.IsTrue(collapsed.HasAttribute("inert"));
        Assert.AreEqual("true", collapsed.GetAttribute("aria-hidden"));
        Assert.AreEqual(height, collapsed.GetAttribute("style"));
        Assert.AreSequenceEqual(terminals, cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray());
        Assert.IsEmpty(client.ClosedTerminals);
        Assert.IsEmpty(Services.GetRequiredService<INotificationService>().GetNotifications());

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Retitled, "first", "Updated while hidden"));
        cut.WaitForAssertion(() => Assert.AreEqual("Updated while hidden", cut.Find(".terminal-dock-tab-title").TextContent));
        Assert.IsTrue(cut.Find(".terminal-dock").HasAttribute("inert"));

        if (reopenFromAppHost)
        {
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "second"));
            cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock.visible")));
        }
        else
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
        }

        var visible = Assert.ContainsSingle(cut.FindAll(".terminal-dock.visible"));
        Assert.IsFalse(visible.HasAttribute("inert"));
        Assert.AreEqual("false", visible.GetAttribute("aria-hidden"));
        Assert.AreEqual(height, visible.GetAttribute("style"));
        Assert.AreEqual(2, cut.FindAll(".terminal-dock-tab").Count);
        Assert.AreSequenceEqual(terminals, cut.FindComponents<TerminalView>().Select(view => view.Instance).ToArray());
        Assert.AreSequenceEqual(["initTerminal", "initTerminal"], JSInterop.Invocations
            .Where(invocation => invocation.Identifier is "initTerminal" or "disposeTerminal" or "reconnectTerminal")
            .Select(invocation => invocation.Identifier));
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    public async Task CloseTab_ComponentDisposed_CancelsWaitWithoutNotification()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(
            terminalChannelProvider: () => updates,
            closeTerminal: (_, cancellationToken) =>
            {
                started.SetResult(cancellationToken);
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("terminal"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock-tab")));

        var close = cut.Find(".terminal-dock-tab-close").ClickAsync(new());
        var token = await started.Task.DefaultTimeout();
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        await close.DefaultTimeout();

        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsEmpty(Services.GetRequiredService<INotificationService>().GetNotifications());
    }

    [TestMethod]
    [DataRow(StatusCode.Cancelled)]
    [DataRow(StatusCode.DeadlineExceeded)]
    public async Task CloseTab_ResponseAfterComponentDisposal_DoesNotNotify(StatusCode statusCode)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(
            terminalChannelProvider: () => updates,
            closeTerminal: (_, _) => completion.Task);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("terminal"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock-tab")));

        var close = cut.Find(".terminal-dock-tab-close").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.ContainsSingle(client.ClosedTerminals));
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        completion.SetException(new RpcException(new Status(statusCode, "Close interrupted.")));
        await close.DefaultTimeout();

        Assert.IsEmpty(Services.GetRequiredService<INotificationService>().GetNotifications());
        Assert.IsEmpty(toasts.FindComponents<FluentToast>());
    }

    [TestMethod]
    [DataRow("", "second", "second")]
    [DataRow("/aspire/nested", "second", "second")]
    [DataRow("", "second #1/?%+", "second%20%231%2F%3F%25%2B")]
    [DataRow("/aspire/nested", "second #1/?%+", "second%20%231%2F%3F%25%2B")]
    public async Task DetachActiveTerminal_CarriesItsFontAndReturnResumesAutoFit(string pathBase, string terminalId, string escapedTerminalId)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        Services.AddSingleton<NavigationManager>(new TestNavigationManager($"http://localhost{pathBase}/"));
        TerminalSetupHelpers.SetupTerminalComponents(this, client, pathBase);
        Services.GetRequiredService<NavigationManager>().NavigateTo("consolelogs/resource/first");
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", terminalId));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count));
        var views = cut.FindComponents<TerminalView>();
        for (var i = 0; i < views.Count; i++)
        {
            var view = views[i].Instance;
            var fontSize = i == 0 ? 23 : 19;
            await cut.InvokeAsync(() => view.OnTerminalStateChanged(new TerminalToolbarState
            {
                TerminalId = 1, Generation = 1, Connected = true, FontPx = fontSize
            }));
        }
        await cut.FindAll(".terminal-dock-tab-select")[1].ClickAsync(new());
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", terminalId, "third"));
        cut.WaitForAssertion(() => Assert.AreEqual(3, cut.FindComponents<TerminalView>().Count));

        var open = cut.Find(".terminal-dock-detach");
        Assert.AreEqual(terminalId, open.GetAttribute("data-terminal-window-key"));
        Assert.AreEqual($"http://localhost{pathBase}/terminal-window/apphost/{escapedTerminalId}?fontSize=19", open.GetAttribute("data-terminal-window-url"));
        Assert.IsFalse(open.HasAttribute("disabled"));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync(terminalId, "opened"));
        var moduleImport = Assert.ContainsSingle(i => i.Identifier == "import"
            && i.Arguments[0] is string path && path.EndsWith("/js/app-terminalwindow.js", StringComparison.Ordinal), JSInterop.Invocations);
        Assert.AreEqual($"{pathBase}/js/app-terminalwindow.js", moduleImport.Arguments[0]);
        Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count);
        Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));

        await cut.FindAll(".terminal-dock-detached-actions .aspire-button")[1].ClickAsync(new());
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));
            var returned = cut.FindComponents<TerminalView>().Select(c => c.Instance).ToArray();
            Assert.AreEqual(3, returned.Length);
            Assert.AreSequenceEqual([false, true, false], returned.Select(view => view.AutoFit));
            Assert.AreEqual($"dock:{terminalId}", returned[1].SizeMemoryKey);
        });
    }

    [TestMethod]
    public async Task Detach_UsesConfiguredRoutePrefix()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = new TestDashboardClient(
            isEnabled: true,
            terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>(builder =>
            builder.Add(p => p.TerminalWindowPathPrefix, "legacy/terminal-window"));
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<TerminalView>()));
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1,
            Generation = 1,
            Connected = true,
            FontPx = 13
        }));

        Assert.AreEqual(
            "http://localhost/legacy/terminal-window/apphost/first?fontSize=13",
            cut.Find(".terminal-dock-detach").GetAttribute("data-terminal-window-url"));
    }

    [TestMethod]
    public async Task RecoverySnapshot_ClosesWindowForMissingTerminal()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "detached"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<TerminalView>()));
        await cut.InvokeAsync(() => cut.FindComponent<TerminalView>().Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 19
        }));

        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("detached", "opened"));
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
        });

        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("remaining"));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("remaining", cut.Find(".terminal-dock-tab.active").TextContent.Trim());
        });

        // The snapshot renders before window cleanup, and the JS call does not itself cause another render.
        // Wait independently of render-triggered assertions, on the renderer because bUnit's invocation
        // dictionary is not safe to enumerate concurrently with the watch update's JS calls.
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => cut.InvokeAsync(() => JSInterop.Invocations.Any(i => i.Identifier == "closeTerminalWindow")),
            "The removed terminal's detached window was not closed.");
        var close = await cut.InvokeAsync(() => Assert.ContainsSingle(i => i.Identifier == "closeTerminalWindow", JSInterop.Invocations));
        Assert.AreEqual("detached", close.Arguments[0]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DelayedDetachNotification_ReconcilesCapturedTerminalRatherThanActiveTab(bool removeClickedTerminal)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("first", "second"));
        cut.WaitForAssertion(() => Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count));
        await cut.InvokeAsync(() => cut.FindComponents<TerminalView>()[0].Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 19
        }));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);

        await cut.FindAll(".terminal-dock-tab-select")[1].ClickAsync(new());
        if (removeClickedTerminal)
        {
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Removed, "first"));
            cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-dock-tab")));
        }
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("first", "opened"));
        Assert.AreEqual("second", cut.Find(".terminal-dock-tab.active .terminal-dock-tab-title").TextContent);
        Assert.ContainsSingle(cut.FindAll(".terminal-dock-pane.active .terminal-view"));
        Assert.IsEmpty(cut.FindAll(".terminal-dock-pane.active .terminal-dock-detached"));
        Assert.IsEmpty(client.ClosedTerminals);

        if (removeClickedTerminal)
        {
            Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));
            var close = Assert.ContainsSingle(i => i.Identifier == "closeTerminalWindow", JSInterop.Invocations);
            Assert.AreEqual("first", close.Arguments[0]);
        }
        else
        {
            Assert.ContainsSingle(cut.FindAll(".terminal-dock-pane.inactive .terminal-dock-detached"));
            await cut.InvokeAsync(() => launcher.OnTerminalWindowClosedAsync("first"));
            Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));
            Assert.AreEqual(2, cut.FindComponents<TerminalView>().Count);
        }
    }

    [TestMethod]
    public async Task BlockedDetach_KeepsInlineViewAndDisplaysFeedback()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var cut = Render<TerminalDock>();
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Change(TerminalChangeType.Activated, "terminal"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<TerminalView>()));
        Assert.IsTrue(cut.Find(".terminal-dock-detach").HasAttribute("disabled"));
        var view = cut.FindComponent<TerminalView>().Instance;
        await cut.InvokeAsync(() => view.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 19
        }));
        Assert.IsFalse(cut.Find(".terminal-dock-detach").HasAttribute("disabled"));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("terminal", "blocked"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalDockDetachBlocked, cut.Find(".terminal-dock-popup-blocked").TextContent);
        Assert.AreSame(view, cut.FindComponent<TerminalView>().Instance);
        Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("terminal", "opened"));
        Assert.IsEmpty(cut.FindAll(".terminal-dock-popup-blocked"));
        Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));
        Assert.IsTrue(cut.Find(".terminal-dock-detach").HasAttribute("disabled"));
        Assert.IsEmpty(client.ClosedTerminals);
    }
}
