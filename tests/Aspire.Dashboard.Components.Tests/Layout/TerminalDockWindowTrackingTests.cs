// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.DashboardService.Proto.V1;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Layout;

public partial class TerminalDockTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ReloadRecovery_KeepsPlaceholderUntilExplicitReturnOrConfirmedClosure(bool storageFailure, bool closeFailure)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var adoption = module.SetupVoid("adoptTerminalWindows", _ => true);
        if (closeFailure)
        {
            // JS reports failed durable revocation after unconditionally releasing its live popup handle.
            module.SetupVoid("closeTerminalWindow", _ => true).SetException(new JSException("Storage denied"));
        }
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalDock>();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("terminal"));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        if (storageFailure)
        {
            adoption.SetException(new JSException("Storage denied"));
        }
        else
        {
            await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("terminal", "recovering"));
            adoption.SetVoidResult();
        }
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));
            Assert.AreEqual(Resources.TerminalStrings.TerminalDockRecoveringWindow,
                cut.Find(".terminal-dock-detached > span").TextContent);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
        });
        if (storageFailure)
        {
            // The placeholder renders before the error notification. Observe the toast too so the test
            // cannot finish while the adoption failure handler is still running.
            toasts.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalWindowTrackingFailed,
                Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance.Title));
        }
        cut.Render();
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        await cut.InvokeAsync(cut.Instance.ToggleAsync);
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(i => i.Identifier == "initTerminal"));
        var focus = cut.Find("[data-terminal-window-focus-key]");
        Assert.AreEqual("terminal", focus.GetAttribute("data-terminal-window-focus-key"));
        Assert.AreEqual(cut.Find(".terminal-dock-detach").GetAttribute("data-terminal-window-focus-group"),
            focus.GetAttribute("data-terminal-window-focus-group"));

        await cut.InvokeAsync(() => cut.FindAll(".terminal-dock-detached-actions .aspire-button")[1].ClickAsync(new()));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindComponents<TerminalView>()));
        var close = Assert.ContainsSingle(i => i.Identifier == "closeTerminalWindow", module.Invocations);
        Assert.AreEqual("terminal", close.Arguments[0]);
        Assert.IsEmpty(client.ClosedTerminals);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/aspire/nested")]
    public async Task ReplacementDock_AdoptsWindowsBeforeMountingAnyViewers(string pathBase)
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        Services.AddSingleton<NavigationManager>(new TestNavigationManager($"https://dashboard.example{pathBase}/"));
        TerminalSetupHelpers.SetupTerminalComponents(this, client, pathBase);
        var old = Render<TerminalDock>();
        await old.InvokeAsync(old.Instance.ToggleAsync);
        await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("active", "inactive"));
        old.WaitForAssertion(() =>
        {
            Assert.AreEqual(2, old.FindComponents<TerminalView>().Count);
            Assert.AreEqual(2, JSInterop.Invocations.Count(i => i.Identifier == "initTerminal"));
        });
        var oldLauncher = TerminalSetupHelpers.GetWindowLauncher(this, old);
        await old.InvokeAsync(() => oldLauncher.OnTerminalWindowOpenedAsync("active", "opened"));
        await old.InvokeAsync(() => oldLauncher.OnTerminalWindowOpenedAsync("inactive", "opened"));
        await old.InvokeAsync(() => old.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        Assert.IsEmpty(client.ClosedTerminals);
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(i => i.Identifier == "closeTerminalWindow"));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier =>
            {
                if (identifier == "adoptTerminalWindows")
                {
                    started.TrySetResult();
                    return release.Task;
                }
                return Task.CompletedTask;
            }
        };
        TestJSObjectReference.SetupImport(this, $"{pathBase}/js/app-terminalwindow.js").SetResult(module);
        var cut = Render<TerminalDock>();
        TerminalWindowLauncher launcher;
        try
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("active", "inactive"));
            await started.Task.DefaultTimeout();
            Assert.AreEqual(2, cut.FindAll("[role=tab]").Count);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.AreEqual(2, JSInterop.Invocations.Count(i => i.Identifier == "initTerminal"));
            var registration = Assert.ContainsSingle(i => i.Identifier == "registerTerminalWindowButton", module.Invocations);
            launcher = Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalWindowLauncher>>(registration.Arguments[2]).Value;
            var adoption = Assert.ContainsSingle(i => i.Identifier == "adoptTerminalWindows", module.Invocations);
            Assert.AreEqual(registration.Arguments[1], adoption.Arguments[0]);
            Assert.AreSequenceEqual(["active", "inactive"], Assert.IsExactInstanceOfType<string[]>(adoption.Arguments[1]));

            // bUnit drives the JS acknowledgements, not real popup handles. The Node suite verifies retention.
            await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("active", "adopted"));
            await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("inactive", "adopted"));
            Assert.AreEqual(2, cut.FindAll(".terminal-dock-detached").Count);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
        }
        finally
        {
            release.TrySetResult();
        }

        await cut.InvokeAsync(() => launcher.OnTerminalWindowClosedAsync("active"));
        cut.WaitForAssertion(() =>
        {
            var view = Assert.ContainsSingle(cut.FindComponents<TerminalView>()).Instance;
            Assert.AreEqual("dock:active", view.SizeMemoryKey);
            Assert.IsTrue(view.AutoFit);
            Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));
        });
        await cut.FindAll(".terminal-dock-detached-actions .aspire-button")[1].ClickAsync(new());
        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));
            Assert.AreSequenceEqual([true, false], cut.FindComponents<TerminalView>().Select(c => c.Instance.AutoFit));
        });
        var close = Assert.ContainsSingle(i => i.Identifier == "closeTerminalWindow", module.Invocations);
        Assert.AreEqual("inactive", close.Arguments[0]);
        Assert.IsEmpty(client.ClosedTerminals);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
        Assert.ContainsSingle(i => i.Identifier == "unregisterTerminalWindowButton", module.Invocations);
        Assert.AreEqual(1, module.DisposeCount);
    }

    [TestMethod]
    public async Task Adoption_ChangedSnapshotChecksNewIdentitiesAndDoesNotMountRemovedTerminal()
    {
        var updates = Channel.CreateUnbounded<WatchTerminalsUpdate>();
        var client = TerminalSetupHelpers.CreateTerminalDashboardClient(terminalChannelProvider: () => updates);
        TerminalSetupHelpers.SetupTerminalComponents(this, client);
        var started = Channel.CreateUnbounded<bool>();
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adoptionCount = 0;
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = identifier =>
            {
                if (identifier == "adoptTerminalWindows")
                {
                    started.Writer.TryWrite(true);
                    return ++adoptionCount == 1 ? firstRelease.Task : secondRelease.Task;
                }
                return Task.CompletedTask;
            }
        };
        TestJSObjectReference.SetupImport(this, "/js/app-terminalwindow.js").SetResult(module);
        var cut = Render<TerminalDock>();
        try
        {
            await cut.InvokeAsync(cut.Instance.ToggleAsync);
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("old-identity"));
            await started.Reader.ReadAsync().AsTask().DefaultTimeout();
            var registration = Assert.ContainsSingle(i => i.Identifier == "registerTerminalWindowButton", module.Invocations);
            var launcher = Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalWindowLauncher>>(registration.Arguments[2]).Value;
            await updates.Writer.WriteAsync(TerminalSetupHelpers.Snapshot("new-identity"));
            cut.WaitForAssertion(() => Assert.AreEqual("new-identity", cut.Find("[role=tab]").TextContent.Trim()));
            await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("old-identity", "adopted"));
            var close = Assert.ContainsSingle(i => i.Identifier == "closeTerminalWindow", module.Invocations);
            Assert.AreEqual("old-identity", close.Arguments[0]);
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.IsEmpty(cut.FindAll(".terminal-dock-detached"));

            firstRelease.SetResult();
            await started.Reader.ReadAsync().AsTask().DefaultTimeout();
            var adoptions = module.Invocations.Where(i => i.Identifier == "adoptTerminalWindows").ToArray();
            Assert.AreEqual(2, adoptions.Length);
            Assert.AreSequenceEqual(["new-identity"], Assert.IsExactInstanceOfType<string[]>(adoptions[1].Arguments[1]));
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("new-identity", "adopted"));
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
        }

        cut.WaitForAssertion(() =>
        {
            Assert.IsEmpty(cut.FindComponents<TerminalView>());
            Assert.ContainsSingle(cut.FindAll(".terminal-dock-detached"));
        });
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(i => i.Identifier == "initTerminal"));
        Assert.IsEmpty(client.ClosedTerminals);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask()).DefaultTimeout();
    }
}
