// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class TerminalWindowButtonTests : DashboardTestContext
{
    public TerminalWindowButtonTests()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentButton(this);
    }

    [TestMethod]
    [DataRow(true, "terminal", "terminal-window/apphost/terminal", 19)]
    [DataRow(false, null, "terminal-window/apphost/terminal", 19)]
    [DataRow(false, "", "terminal-window/apphost/terminal", 19)]
    [DataRow(false, "terminal", null, 19)]
    [DataRow(false, "terminal", "", 19)]
    [DataRow(false, "terminal", "terminal-window/apphost/terminal", null)]
    [DataRow(false, "terminal", "terminal-window/apphost/terminal", 0)]
    public async Task Registration_WaitsUntilLaunchingIsAvailable(bool disabled, string? key, string? url, int? fontSize)
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var registration = module.SetupVoid("registerTerminalWindowButton", _ => true);
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.Disabled, disabled)
            .Add(p => p.TerminalKey, key)
            .Add(p => p.Url, url)
            .Add(p => p.FontSize, fontSize));
        cut.Render();

        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(invocation => invocation.Identifier == "import" &&
            Equals(invocation.Arguments[0], "/js/app-terminalwindow.js")));
        Assert.IsEmpty(module.Invocations);

        cut.Render(builder => builder
            .Add(p => p.Disabled, false)
            .Add(p => p.TerminalKey, "terminal")
            .Add(p => p.Url, "terminal-window/apphost/terminal")
            .Add(p => p.FontSize, 19));
        Assert.ContainsSingle(registration.Invocations);
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        cut.Render();
        Assert.ContainsSingle(registration.Invocations);
        registration.SetVoidResult();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponent<FluentButton>().Instance.Disabled));

        cut.Render(builder => builder.Add(p => p.Disabled, true));
        cut.Render(builder => builder.Add(p => p.Disabled, false));
        Assert.ContainsSingle(registration.Invocations);
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        Assert.ContainsSingle(invocation => invocation.Identifier == "unregisterTerminalWindowButton", module.Invocations);
    }

    [TestMethod]
    public async Task Disposal_BeforeLaunchingIsAvailable_DoesNotLoadJavaScript()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var cut = Render<TerminalWindowButton>(builder => builder.Add(p => p.Label, "Open"));

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());

        Assert.IsEmpty(module.Invocations);
        Assert.AreSequenceEqual([], JSInterop.Invocations.Where(invocation => invocation.Identifier == "import" &&
            Equals(invocation.Arguments[0], "/js/app-terminalwindow.js")));
    }

    [TestMethod]
    public void RegistrationAndMetadata_AreRequiredBeforeEnablingNativeButton()
    {
        Services.AddSingleton<NavigationManager>(new TestNavigationManager("http://localhost/aspire/nested/"));
        var module = TerminalSetupHelpers.SetupTerminalWindows(this, "/aspire/nested");
        var registration = module.SetupVoid("registerTerminalWindowButton", _ => true);
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open in new window")
            .Add(p => p.TerminalKey, "first")
            .Add(p => p.Url, "terminal-window/apphost/first")
            .Add(p => p.FontSize, 19));

        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        Assert.IsFalse(cut.FindComponent<FluentButton>().Instance.OnClick.HasDelegate);
        cut.Render(builder => builder
            .Add(p => p.TerminalKey, "second #1/?%+")
            .Add(p => p.Url, "terminal-window/apphost/second%20%231%2F%3F%25%2B")
            .Add(p => p.FontSize, 23));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        registration.SetVoidResult();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponent<FluentButton>().Instance.Disabled));
        Assert.AreEqual("second #1/?%+", cut.Find("fluent-button").GetAttribute("data-terminal-window-key"));
        Assert.AreEqual("http://localhost/aspire/nested/terminal-window/apphost/second%20%231%2F%3F%25%2B?fontSize=23",
            cut.Find("fluent-button").GetAttribute("data-terminal-window-url"));
        Assert.ContainsSingle(registration.Invocations);

        cut.Render(builder => builder.Add(p => p.FontSize, null));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        Assert.IsNull(cut.Find("fluent-button").GetAttribute("data-terminal-window-url"));
        cut.Render(builder => builder.Add(p => p.FontSize, 17).Add(p => p.Disabled, true));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        cut.Render(builder => builder.Add(p => p.Disabled, false).Add(p => p.TerminalKey, null));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        cut.Render(builder => builder.Add(p => p.TerminalKey, "second").Add(p => p.Url, null));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        cut.Render(builder => builder.Add(p => p.Url, "terminal-window/apphost/second"));
        Assert.IsFalse(cut.FindComponent<FluentButton>().Instance.Disabled);
    }

    [TestMethod]
    public async Task Notifications_UseCapturedKeyAndAreIgnoredAfterDisposal()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var opened = new List<(string Key, TerminalWindowOpenResult Result)>();
        var closed = new List<string>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.TerminalKey, "first")
            .Add(p => p.Url, "terminal-window/apphost/first")
            .Add(p => p.FontSize, 19)
            .Add(p => p.OnWindowOpened, launch => opened.Add(launch))
            .Add(p => p.OnWindowClosed, key => closed.Add(key)));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        cut.Render(builder => builder.Add(p => p.TerminalKey, "second"));
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("first", "opened"));
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("first", "focused"));
        await cut.InvokeAsync(() => launcher.OnTerminalWindowClosedAsync("first"));
        Assert.AreSequenceEqual([("first", TerminalWindowOpenResult.Opened), ("first", TerminalWindowOpenResult.Focused)], opened);
        Assert.AreSequenceEqual(["first"], closed);

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("second", "opened"));
        await cut.InvokeAsync(() => launcher.OnTerminalWindowClosedAsync("second"));
        Assert.AreEqual(2, opened.Count);
        Assert.AreSequenceEqual(["first"], closed);
        var registration = Assert.ContainsSingle(i => i.Identifier == "registerTerminalWindowButton", module.Invocations);
        var unregister = Assert.ContainsSingle(i => i.Identifier == "unregisterTerminalWindowButton", module.Invocations);
        Assert.AreEqual(registration.Arguments[1], unregister.Arguments[0]);
        Assert.AreSequenceEqual(["registerTerminalWindowButton", "unregisterTerminalWindowButton"],
            module.Invocations.Select(i => i.Identifier));
    }

    [TestMethod]
    public async Task DisposalDuringRegistration_UnregistersOnceWithoutEnablingButton()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var registration = module.SetupVoid("registerTerminalWindowButton", _ => true);
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.TerminalKey, "terminal")
            .Add(p => p.Url, "terminal-window/apphost/terminal")
            .Add(p => p.FontSize, 19));
        Assert.ContainsSingle(registration.Invocations);
        var disposing = cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        Assert.IsFalse(disposing.IsCompleted);
        registration.SetVoidResult();
        await disposing;
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        Assert.ContainsSingle(i => i.Identifier == "unregisterTerminalWindowButton", module.Invocations);
    }

    [TestMethod]
    [DataRow("blocked", nameof(Resources.TerminalStrings.TerminalToolbarOpenInWindowBlocked))]
    [DataRow("failed", nameof(Resources.TerminalStrings.TerminalToolbarOpenInWindowFailed))]
    public async Task BrowserFailure_ShowsActionableToast(string result, string resourceKey)
    {
        TerminalSetupHelpers.SetupTerminalWindows(this);
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.TerminalKey, "terminal")
            .Add(p => p.Url, "terminal-window/apphost/terminal")
            .Add(p => p.FontSize, 19));
        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("terminal", result));
        var toast = Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance;
        Assert.AreEqual(ToastIntent.Error, toast.Intent);
        Assert.AreEqual(resourceKey == nameof(Resources.TerminalStrings.TerminalToolbarOpenInWindowBlocked)
            ? Resources.TerminalStrings.TerminalToolbarOpenInWindowBlocked
            : Resources.TerminalStrings.TerminalToolbarOpenInWindowFailed, toast.Title);
    }

    [TestMethod]
    public void RegistrationFailure_StaysDisabledAndShowsActionableToast()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        module.SetupVoid("registerTerminalWindowButton", _ => true).SetException(new JSException("Module registration failed"));
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.TerminalKey, "terminal")
            .Add(p => p.Url, "terminal-window/apphost/terminal")
            .Add(p => p.FontSize, 19));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        toasts.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalToolbarOpenInWindowFailed,
            Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance.Title));
        cut.Render();
        Assert.ContainsSingle(invocation => invocation.Identifier == "registerTerminalWindowButton", module.Invocations);
        Assert.ContainsSingle(toasts.FindComponents<FluentToast>());
    }

    [TestMethod]
    public async Task Adoption_RegistersWithoutViewerMetadataAndWaitsForReconciliation()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var registration = module.SetupVoid("registerTerminalWindowButton", _ => true);
        var adoption = module.SetupVoid("adoptTerminalWindows", _ => true);
        var opened = new List<(string Key, TerminalWindowOpenResult Result)>();
        var checkedKeys = Channel.CreateUnbounded<string[]>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.Disabled, true)
            .Add(p => p.WindowKeysToAdopt, ["first", "inactive"])
            .Add(p => p.OnWindowOpened, launch => opened.Add(launch))
            .Add(p => p.OnWindowsAdopted, keys => { checkedKeys.Writer.TryWrite(keys); }));

        Assert.ContainsSingle(registration.Invocations);
        Assert.IsEmpty(adoption.Invocations);
        Assert.IsFalse(checkedKeys.Reader.TryPeek(out _));
        registration.SetVoidResult();

        // Registration renders before starting adoption, which is deliberately paused here. No subsequent render
        // can wake WaitForAssertion, so observe the interop invocation independently on the renderer instead.
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => cut.InvokeAsync(() => adoption.Invocations.Count > 0),
            "Window adoption did not start after registration completed.");
        var invocation = Assert.ContainsSingle(adoption.Invocations);
        Assert.AreEqual(registration.Invocations.Single().Arguments[1], invocation.Arguments[0]);
        Assert.AreSequenceEqual(["first", "inactive"], Assert.IsExactInstanceOfType<string[]>(invocation.Arguments[1]));
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
        cut.Render();
        Assert.ContainsSingle(registration.Invocations);
        Assert.ContainsSingle(adoption.Invocations);

        var launcher = TerminalSetupHelpers.GetWindowLauncher(this, cut);
        await cut.InvokeAsync(() => launcher.OnTerminalWindowOpenedAsync("inactive", "adopted"));
        Assert.AreSequenceEqual([("inactive", TerminalWindowOpenResult.Adopted)], opened);
        Assert.IsFalse(checkedKeys.Reader.TryPeek(out _));
        adoption.SetVoidResult();
        Assert.AreSequenceEqual(["first", "inactive"], await checkedKeys.Reader.ReadAsync().AsTask().DefaultTimeout());

        cut.Render(builder => builder.Add(p => p.WindowKeysToAdopt, ["inactive", "new"]));
        Assert.AreSequenceEqual(["new"], await checkedKeys.Reader.ReadAsync().AsTask().DefaultTimeout());
        Assert.AreEqual(2, adoption.Invocations.Count);
        Assert.AreSequenceEqual(["new"], Assert.IsExactInstanceOfType<string[]>(adoption.Invocations.Last().Arguments[1]));
        Assert.ContainsSingle(registration.Invocations);
        Assert.IsTrue(cut.FindComponent<FluentButton>().Instance.Disabled);
    }

    [TestMethod]
    public async Task Disposal_DuringAdoption_DoesNotSignalReadinessOrCloseWindows()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var adoption = module.SetupVoid("adoptTerminalWindows", _ => true);
        var checkedKeys = new List<string[]>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.WindowKeysToAdopt, ["terminal"])
            .Add(p => p.OnWindowsAdopted, keys => checkedKeys.Add(keys)));
        Assert.ContainsSingle(adoption.Invocations);

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        adoption.SetVoidResult();
        cut.Render();

        Assert.IsEmpty(checkedKeys);
        Assert.AreSequenceEqual(["registerTerminalWindowButton", "adoptTerminalWindows", "unregisterTerminalWindowButton"],
            module.Invocations.Select(i => i.Identifier));
    }

    [TestMethod]
    public void AdoptionFailure_DoesNotSignalReadinessOrRetryOnEveryRender()
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var adoption = module.SetupVoid("adoptTerminalWindows", _ => true);
        adoption.SetException(new JSException("Window reconciliation failed"));
        var checkedKeys = new List<string[]>();
        var toasts = Render<FluentToastProvider>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.WindowKeysToAdopt, ["terminal"])
            .Add(p => p.OnWindowsAdopted, keys => checkedKeys.Add(keys)));

        toasts.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalWindowTrackingFailed,
            Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance.Title));
        cut.Render();
        Assert.IsEmpty(checkedKeys);
        Assert.ContainsSingle(adoption.Invocations);
    }

    [TestMethod]
    [DataRow("registerTerminalWindowButton")]
    [DataRow("adoptTerminalWindows")]
    public async Task TrackingFailure_ReportsNewTerminalsWithoutRetrying(string operation)
    {
        var module = TerminalSetupHelpers.SetupTerminalWindows(this);
        var failure = module.SetupVoid(operation, _ => true);
        failure.SetException(new JSException("Browser storage unavailable"));
        var failedKeys = Channel.CreateUnbounded<string[]>();
        var checkedKeys = new List<string[]>();
        Render<FluentToastProvider>();
        var cut = Render<TerminalWindowButton>(builder => builder
            .Add(p => p.Label, "Open")
            .Add(p => p.WindowKeysToAdopt, ["first"])
            .Add(p => p.OnWindowsAdopted, keys => checkedKeys.Add(keys))
            .Add(p => p.OnWindowTrackingFailed, keys => { failedKeys.Writer.TryWrite(keys); }));
        Assert.AreSequenceEqual(["first"], await failedKeys.Reader.ReadAsync().AsTask().DefaultTimeout());

        cut.Render(builder => builder.Add(p => p.WindowKeysToAdopt, ["first", "new"]));
        Assert.AreSequenceEqual(["new"], await failedKeys.Reader.ReadAsync().AsTask().DefaultTimeout());
        cut.Render();
        Assert.IsFalse(failedKeys.Reader.TryPeek(out _));
        Assert.IsEmpty(checkedKeys);
        Assert.ContainsSingle(failure.Invocations);
    }
}
