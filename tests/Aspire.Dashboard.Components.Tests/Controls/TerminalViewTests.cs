// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Terminal;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class TerminalViewTests : DashboardTestContext
{
    public TerminalViewTests()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentButton(this);
    }

    [TestMethod]
    public void Initialization_ProvidesLocalizedCopyAndInputControlsWithoutHostSubscriber()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var initialization = module.Setup<int>("initTerminal", _ => true);
        initialization.SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.SizeMemoryKey, "dock:shell"));
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>();
        var controlsLoc = Services.GetRequiredService<IStringLocalizer<Resources.ControlsStrings>>();

        var button = cut.Find("div[hidden] .terminal-selection-copy");
        Assert.AreEqual(controlsLoc[nameof(Resources.ControlsStrings.GridValueCopyToClipboard)].Value, button.GetAttribute("aria-label"));
        Assert.AreEqual(controlsLoc[nameof(Resources.ControlsStrings.GridValueCopyToClipboard)].Value, button.GetAttribute("data-tooltip"));
        Assert.ContainsSingle(button.QuerySelectorAll("svg"));
        var invocation = Assert.ContainsSingle(initialization.Invocations);
        Assert.IsExactInstanceOfType<DotNetObjectReference<TerminalView>>(invocation.Arguments[2]);
        var options = Assert.IsExactInstanceOfType<TerminalViewOptions>(invocation.Arguments[3]);
        Assert.AreEqual("dock:shell", options.SizeMemoryKey);
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalInputLabel)].Value, options.Label);
        Assert.IsExactInstanceOfType<ElementReference>(invocation.Arguments[4]);
        Assert.IsExactInstanceOfType<ElementReference>(invocation.Arguments[5]);
        var registry = Services.GetRequiredService<TerminalViewSessionRegistry>();
        var viewId = TerminalSetupHelpers.GetTerminalViewId(invocation.Arguments[1]);
        Assert.IsTrue(registry.TryGet(viewId, new Uri(Assert.IsExactInstanceOfType<string>(invocation.Arguments[1])).PathAndQuery, out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disconnect_ShowsLocalizedStatusAndRecoversWithoutReplacingContainer(bool chromeless)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var initialization = module.Setup<int>("initTerminal", _ => true);
        initialization.SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.Chromeless, chromeless));
        var state = new TerminalToolbarState { TerminalId = 1, Generation = 1, Connected = true };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsFalse(cut.Find(".terminal-body").ClassList.Contains("terminal-disconnected"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Connected = false, Disconnected = true }));
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.IsTrue(cut.Find(".terminal-body").ClassList.Contains("terminal-disconnected"));
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>();
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalDisconnectedMessage)].Value,
            cut.Find(".terminal-disconnected-banner [role=status]").TextContent);
        Assert.IsEmpty(cut.FindAll("[role=alert]"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Generation = 2 }));
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsFalse(cut.Find(".terminal-body").ClassList.Contains("terminal-disconnected"));
        Assert.ContainsSingle(initialization.Invocations);
        Assert.AreSequenceEqual(["initTerminal"], module.Invocations
            .Where(invocation => invocation.Identifier is "initTerminal" or "reconnectTerminal")
            .Select(invocation => invocation.Identifier));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public void ChromeAndFooter_RespectSurfaceParameters(bool chromeless, bool showDimensions)
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.Chromeless, chromeless)
            .Add(p => p.ShowDimensionsPicker, showDimensions));
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>();

        Assert.AreEqual(chromeless, cut.Find(".terminal-view").ClassList.Contains("terminal-chromeless"));
        Assert.AreEqual(chromeless ? 0 : 1, cut.FindAll(".terminal-titlebar").Count);
        Assert.AreEqual(showDimensions ? 1 : 0, cut.FindAll(".terminal-size-select").Count);
        Assert.AreEqual(showDimensions ? 2 : 1, cut.FindAll(".terminal-select-label").Count);
        foreach (var label in cut.FindAll(".terminal-select-label"))
        {
            Assert.IsNotNull(cut.Find($"#{label.GetAttribute("for")}"));
        }
        Assert.AreEqual(showDimensions ? 1 : 0, cut.FindAll(".terminal-fit").Count);
        Assert.ContainsSingle(cut.FindAll(".terminal-font-minus"));
        Assert.ContainsSingle(cut.FindAll(".terminal-font-plus"));
        var focusHint = cut.Find(".terminal-focus-hint");
        Assert.AreEqual($"F6: {loc[nameof(Resources.TerminalStrings.TerminalFocusControlsDescription)].Value}", focusHint.TextContent);
        Assert.AreEqual("F6", focusHint.QuerySelector("kbd")?.TextContent);
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarDecreaseFontSize)].Value, cut.Find(".terminal-font-minus").GetAttribute("aria-label"));
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarIncreaseFontSize)].Value, cut.Find(".terminal-font-plus").GetAttribute("aria-label"));
        foreach (var button in cut.FindAll(".terminal-controls fluent-button"))
        {
            Assert.ContainsSingle(button.QuerySelectorAll("svg"));
            Assert.IsFalse(string.IsNullOrEmpty(button.GetAttribute("aria-label")));
            Assert.AreEqual(button.GetAttribute("aria-label"), button.GetAttribute("data-tooltip"));
        }
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task PaletteSelector_UsesSavedStateAndRemainsAvailableWithoutResizeAuthority(bool readOnly, bool showDimensions)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var save = module.Setup<bool>("setPaletteFromHost", 1, "light");
        save.SetResult(true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.ReadOnly, readOnly)
            .Add(p => p.ShowDimensionsPicker, showDimensions));
        var state = new TerminalToolbarState { TerminalId = 1, Generation = 1, Palette = "dark" };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        var select = cut.FindComponent<FluentSelect<string, string>>();
        Assert.AreEqual("dark", select.Instance.Value);
        Assert.IsFalse(select.Instance.Disabled);
        Assert.AreEqual(Resources.TerminalStrings.TerminalPalette, select.Instance.AriaLabel);
        Assert.AreSequenceEqual(["Light", "Dark"], select.Instance.Items!.Select(select.Instance.OptionText!));
        Assert.AreEqual("terminal-palette-select aspire-input", cut.Find(".terminal-palette-controls").LastElementChild!.ClassName);

        await cut.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync("light"));
        Assert.ContainsSingle(save.Invocations);
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Palette = "light" }));
        Assert.AreEqual("light", select.Instance.Value);

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Error = "palette-failed" }));
        Assert.AreEqual("dark", select.Instance.Value);
        Assert.AreEqual(Resources.TerminalStrings.TerminalPaletteSaveFailed, cut.Find("[role=alert]").TextContent);
        Assert.AreEqual(Resources.TerminalStrings.TerminalDismissError, cut.Find(".terminal-error fluent-button").TextContent.Trim());
        var failedSave = module.Setup<bool>("setPaletteFromHost", 1, "light");
        failedSave.SetResult(false);
        var originalSelect = select.Instance;
        await cut.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync("light"));
        var restoredSelect = cut.FindComponent<FluentSelect<string, string>>();
        Assert.AreNotSame(originalSelect, restoredSelect.Instance);
        Assert.AreEqual("dark", restoredSelect.Instance.Value);
    }

    [TestMethod]
    public void Footer_UsesLocalizedLabelsForTooltipsAndAccessibleNames()
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var cut = Render<TerminalView>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>();

        AssertEx.Collection(cut.FindAll(".terminal-controls fluent-button"),
            button =>
            {
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarDecreaseFontSize)].Value, button.GetAttribute("data-tooltip"));
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarDecreaseFontSize)].Value, button.GetAttribute("aria-label"));
            },
            button =>
            {
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarIncreaseFontSize)].Value, button.GetAttribute("data-tooltip"));
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarIncreaseFontSize)].Value, button.GetAttribute("aria-label"));
            },
            button =>
            {
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarGridSizeAuto)].Value, button.GetAttribute("data-tooltip"));
                Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarGridSizeAuto)].Value, button.GetAttribute("aria-label"));
            });
        var dimensionsSelect = cut.FindComponent<FluentSelect<TerminalSizePreset, string>>();
        Assert.IsNull(dimensionsSelect.Instance.Placeholder);
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalToolbarGridSize)].Value, dimensionsSelect.Instance.AriaLabel);
        Assert.AreEqual(dimensionsSelect.Instance.Id, cut.Find("label.terminal-select-label").GetAttribute("for"));
        var paletteSelect = cut.FindComponent<FluentSelect<string, string>>();
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalPalette)].Value, paletteSelect.Instance.AriaLabel);
        Assert.AreEqual(loc[nameof(Resources.TerminalStrings.TerminalPalette)].Value, paletteSelect.Find("fluent-dropdown").GetAttribute("title"));
        Assert.AreEqual(paletteSelect.Instance.Id, cut.FindAll("label.terminal-select-label")[1].GetAttribute("for"));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    public void NewWindowAction_IsOnlyOfferedInAnEnabledResourceTitlebar(bool chromeless, bool showOpenInWindow, bool expected)
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalWindows(this);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.Chromeless, chromeless)
            .Add(p => p.ShowOpenInWindow, showOpenInWindow));
        Assert.AreEqual(expected ? 1 : 0, cut.FindAll(".terminal-titlebar .terminal-open-window").Count);
        if (expected)
        {
            Assert.IsTrue(cut.Find(".terminal-open-window").HasAttribute("disabled"));
        }
        cut.Render(builder => builder.Add(p => p.ResourceName, null));
        Assert.IsEmpty(cut.FindAll(".terminal-open-window"));
        if (!chromeless)
        {
            Assert.AreEqual(Resources.TerminalStrings.TerminalTitle, cut.Find(".terminal-title").TextContent);
        }
    }

    [TestMethod]
    [DataRow(null, "shell-instance%20%231%2F%3F%25%2B", "resource:shell-instance #1/?%+")]
    [DataRow("shell #1/?%+", "shell%20%231%2F%3F%25%2B", "resource:shell #1/?%+")]
    public async Task NewWindowAction_PassesResourceIdentityAndFontWithoutIconInLaunchUrl(
        string? windowResourceName, string encodedWindowResourceName, string windowKey)
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalWindows(this);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell-instance #1/?%+")
            .Add(p => p.WindowResourceName, windowResourceName)
            .Add(p => p.InitialFontSize, 19)
            .Add(p => p.ShowOpenInWindow, true)
            .Add(p => p.ResourceIcon, new Microsoft.FluentUI.AspNetCore.Components.Icons.Filled.Size16.Database()));

        var expectedUrl = $"http://localhost/terminal-window/resource/{encodedWindowResourceName}?fontSize=19";
        Assert.AreEqual(expectedUrl,
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual(windowKey,
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-key"));
        Assert.AreEqual(windowResourceName ?? "shell-instance #1/?%+", cut.Find(".terminal-title").TextContent);
        TerminalSetupHelpers.AssertSingleTerminalConnection(this,
            "ws://localhost/api/terminal?resource=shell-instance%20%231%2F%3F%25%2B");

        cut.Render(builder => builder.Add(p => p.ResourceIcon, new Microsoft.FluentUI.AspNetCore.Components.Icons.Regular.Size16.Database()));
        Assert.AreEqual(expectedUrl,
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));

        cut.Render(builder => builder.Add(p => p.ResourceIcon, null));
        Assert.AreEqual(expectedUrl,
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, Title = "renamed shell"
        }));
        Assert.AreEqual(expectedUrl,
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
        Assert.AreEqual("renamed shell", cut.Find(".terminal-title").TextContent);
    }

    [TestMethod]
    public async Task NewWindowAction_UsesConfiguredRoutePrefix()
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        TerminalSetupHelpers.SetupTerminalWindows(this);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.ShowOpenInWindow, true)
            .Add(p => p.TerminalWindowPathPrefix, "legacy/terminal-window"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1,
            Generation = 1,
            Connected = true,
            FontPx = 13
        }));

        Assert.AreEqual(
            "http://localhost/legacy/terminal-window/resource/shell?fontSize=13",
            cut.Find(".terminal-open-window").GetAttribute("data-terminal-window-url"));
    }

    [TestMethod]
    public async Task Titlebar_UsesWorkloadMetadataAndHidesDisconnectedProgress()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        var state = new TerminalToolbarState
        {
            TerminalId = 1, Generation = 2, Connected = true,
            Title = "building", WorkingDirectory = "/work/app",
            WorkingDirectoryUri = "file:///work/app", ProgressState = "normal", ProgressPercentage = 42
        };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        Assert.AreEqual("building", cut.Find(".terminal-titlebar .terminal-title").TextContent);
        Assert.AreEqual("/work/app", cut.Find(".terminal-titlebar .terminal-directory").GetAttribute("data-text"));
        Assert.AreEqual("42", cut.Find(".terminal-titlebar [role=progressbar]").GetAttribute("aria-valuenow"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Generation = 1, Title = "stale" }));
        Assert.AreEqual("building", cut.Find(".terminal-title").TextContent);
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Connected = false }));
        Assert.IsEmpty(cut.FindAll("[role=progressbar]"));
        Assert.AreEqual("building", cut.Find(".terminal-title").TextContent);
    }

    [TestMethod]
    public async Task InitialFontSize_SeedsMountWithoutResettingCurrentFont()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.InitialFontSize, 19));
        Assert.AreEqual(19, cut.Instance.FontSize);
        var options = Assert.IsExactInstanceOfType<TerminalViewOptions>(
            Assert.ContainsSingle(i => i.Identifier == "initTerminal", module.Invocations).Arguments[3]);
        Assert.AreEqual(19, options.InitialFontSize);

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FontPx = 21
        }));
        cut.Render(builder => builder.Add(p => p.InitialFontSize, 17));
        Assert.AreEqual(21, cut.Instance.FontSize);
        Assert.ContainsSingle(i => i.Identifier == "initTerminal", module.Invocations);
    }

    [TestMethod]
    public async Task FitButton_UsesCurrentStateAndKeepsThePickerForDimensionsOnly()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        Assert.IsTrue(cut.Find(".terminal-fit").HasAttribute("disabled"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FitEnabled = true,
            Cols = 97, Rows = 38, SizeKey = "97x38", SizeSelectEnabled = true
        }));
        Assert.IsFalse(cut.Find(".terminal-fit").HasAttribute("disabled"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalToolbarGridSizeAuto, cut.Find(".terminal-fit").GetAttribute("data-tooltip"));
        var items = cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance.Items;
        Assert.IsNotNull(items);
        Assert.AreSequenceEqual([new("80x24", "80\u00d724", 80, 24), new TerminalSizePreset("97x38", "97\u00d738", 97, 38)], items);
        cut.Find(".terminal-fit").Click();
        Assert.AreSequenceEqual(new object?[] { 1 }, Assert.ContainsSingle(i => i.Identifier == "fitToContainer", module.Invocations).Arguments);

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, FitEnabled = false,
            Cols = 97, Rows = 38, SizeKey = "97x38"
        }));
        Assert.IsTrue(cut.Find(".terminal-fit").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task DisconnectedSizePicker_DisplaysRetainedDimensionsWhileDisabled()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        Assert.IsNull(cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance.Placeholder);
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 2, Disconnected = true,
            Cols = 97, Rows = 38, SizeKey = "97x38"
        }));
        var picker = cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance;
        Assert.IsTrue(picker.Disabled);
        Assert.IsNull(picker.Placeholder);
        Assert.AreEqual("97x38", picker.Value);
        Assert.IsNotNull(picker.Items);
        Assert.AreSequenceEqual([new("80x24", "80\u00d724", 80, 24), new TerminalSizePreset("97x38", "97\u00d738", 97, 38)], picker.Items);
    }

    [TestMethod]
    public void AutoFit_EndpointRebindingIncludesPolicyBeforeInteropCompletes()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var reconnect = module.Setup<int>("reconnectTerminal", _ => true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "auto").Add(p => p.AutoFit, true));

        cut.Render(builder => builder.Add(p => p.ResourceName, "fixed").Add(p => p.AutoFit, false));

        Assert.IsFalse(Assert.IsExactInstanceOfType<bool>(Assert.ContainsSingle(reconnect.Invocations).Arguments[2]));
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "reconnectTerminal"], module.Invocations.Select(i => i.Identifier));
        reconnect.SetResult(2);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(
            ["initTerminal", "getSizePresets", "reconnectTerminal"], module.Invocations.Select(i => i.Identifier)));
    }

    [TestMethod]
    public void AutoFit_ChangesDuringInitializationApplyWithoutReconnecting()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell").Add(p => p.AutoFit, true));
        Assert.IsTrue(Assert.IsExactInstanceOfType<TerminalViewOptions>(Assert.ContainsSingle(init.Invocations).Arguments[3]).AutoFit);
        cut.Render(builder => builder.Add(p => p.AutoFit, false));
        init.SetResult(1);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(new object?[] { 1, false },
            Assert.ContainsSingle(i => i.Identifier == "setAutoFit", module.Invocations).Arguments));
        cut.Render(builder => builder.Add(p => p.AutoFit, true));
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "setAutoFit", "setAutoFit"], module.Invocations.Select(i => i.Identifier));
    }

    [TestMethod]
    public async Task TerminalFooter_UsesCurrentDimensionsAndIgnoresStaleCallbacks()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var initialization = module.Setup<int>("initTerminal", _ => true);
        initialization.SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell <worker>"));
        Assert.AreEqual("shell <worker>", cut.Find(".terminal-title").TextContent);
        Assert.IsEmpty(cut.FindAll(".terminal-dimensions"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 2, Cols = 120, Rows = 30, SizeKey = "120x30", Connected = true
        }));
        Assert.AreEqual("120x30", cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance.Value);
        Assert.IsEmpty(cut.FindAll(".terminal-dimensions"));

        foreach (var state in new[]
        {
            new TerminalToolbarState { TerminalId = 1, Generation = 1, Cols = 80, Rows = 24, SizeKey = "80x24" },
            new TerminalToolbarState { TerminalId = 2, Generation = 3, Cols = 80, Rows = 24, SizeKey = "80x24" }
        })
        {
            await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
            Assert.AreEqual("120x30", cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance.Value);
        }

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 2, Cols = 132, Rows = 50, SizeKey = "132x50", Connected = true
        }));
        Assert.AreEqual("132x50", cut.FindComponent<FluentSelect<TerminalSizePreset, string>>().Instance.Value);
        Assert.ContainsSingle(initialization.Invocations);
    }

    [TestMethod]
    public async Task Disconnect_CollapsesRecoveryAndRetryErrorWithoutReplacingTerminal()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var initialization = module.Setup<int>("initTerminal", _ => true);
        initialization.SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        var state = new TerminalToolbarState { TerminalId = 1, Generation = 1, Disconnected = true, Error = "disconnected" };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        var banner = cut.FindComponent<TerminalDisconnectedBanner>().Instance;
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
        Assert.AreEqual("Show terminal", cut.Find(".terminal-show-output").TextContent.Trim());

        await cut.Find(".terminal-show-output").ClickAsync(new());
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
        Assert.ContainsSingle(cut.FindAll(".terminal-overlays-collapsed"));
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.AreSame(banner, cut.FindComponent<TerminalDisconnectedBanner>().Instance);
        var indicator = cut.Find(".terminal-show-banner");
        Assert.AreEqual("false", indicator.GetAttribute("aria-expanded"));
        Assert.AreEqual("Terminal disconnected. Show recovery actions", indicator.GetAttribute("aria-label"));

        // Retrying the transport must not bring an intentionally collapsed banner back.
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Generation = 2 }));
        Assert.ContainsSingle(cut.FindAll(".terminal-show-banner"));
        await cut.Find(".terminal-show-banner").ClickAsync(new());
        Assert.ContainsSingle(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
        Assert.AreEqual("true", cut.Find(".terminal-show-output").GetAttribute("aria-expanded"));
        Assert.IsEmpty(cut.FindAll(".terminal-overlays-collapsed"));

        await cut.Find(".terminal-show-output").ClickAsync(new());
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Generation = 2, Connected = true, Disconnected = false, Error = null }));
        Assert.IsEmpty(cut.FindAll(".terminal-show-banner"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Generation = 2 }));
        Assert.ContainsSingle(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsEmpty(cut.FindAll(".terminal-show-banner"));
        Assert.ContainsSingle(initialization.Invocations);
    }

    [TestMethod]
    public async Task Disconnect_CollapsedRecoveryKeepsPaletteSaveFailureVisibleAndDismissible()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        module.SetupVoid("dismissError", 1).SetVoidResult();
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        var state = new TerminalToolbarState { TerminalId = 1, Generation = 1, Disconnected = true, Error = "disconnected" };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        await cut.Find(".terminal-show-output").ClickAsync(new());

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Error = "palette-failed" }));

        Assert.AreEqual(Resources.TerminalStrings.TerminalPaletteSaveFailed, cut.Find("[role=alert]").TextContent);
        Assert.ContainsSingle(cut.FindAll(".terminal-show-banner"));
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
        var dismiss = cut.Find(".terminal-error fluent-button");
        Assert.AreEqual(Resources.TerminalStrings.TerminalDismissError, dismiss.TextContent.Trim());
        await dismiss.ClickAsync(new());
        Assert.ContainsSingle(i => i.Identifier == "dismissError", module.Invocations);

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Error = null }));
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
        Assert.ContainsSingle(cut.FindAll(".terminal-show-banner"));
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.ContainsSingle(i => i.Identifier == "initTerminal", module.Invocations);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Disconnect_ExhaustedRetriesOfferReconnectWithoutRestartingResource(bool docked, bool readOnly)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        module.Setup<int>("reconnectTerminal", _ => true).SetResult(32);
        var cut = Render<TerminalView>(builder =>
        {
            builder.Add(p => p.ReadOnly, readOnly);
            if (docked)
            {
                builder.Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=shell");
                builder.Add(p => p.OnClose, () => { });
            }
            else
            {
                builder.Add(p => p.ResourceName, "shell");
            }
        });
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 31, Disconnected = true, RetriesExhausted = true, Error = "disconnected"
        }));

        Assert.IsEmpty(cut.FindAll(".terminal-error"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalRetry, cut.Find(".terminal-reconnect").TextContent.Trim());
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 31, Disconnected = true, RetriesExhausted = true, Error = "palette-failed"
        }));
        Assert.AreEqual(Resources.TerminalStrings.TerminalPaletteSaveFailed, cut.Find("[role=alert]").TextContent);
        Assert.ContainsSingle(cut.FindAll(".terminal-reconnect"));
        await cut.Find(".terminal-error fluent-button").ClickAsync(new());
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 31, Disconnected = true, RetriesExhausted = true
        }));
        Assert.IsEmpty(cut.FindAll(".terminal-error"));
        Assert.ContainsSingle(cut.FindAll(".terminal-reconnect"));
        await cut.Find(".terminal-reconnect").ClickAsync(new());
        Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations);
        Assert.ContainsSingle(i => i.Identifier == "initTerminal", module.Invocations);
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "dismissError", "reconnectTerminal"], module.Invocations.Select(i => i.Identifier));
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 32, Disconnected = true
        }));
        Assert.IsEmpty(cut.FindAll(".terminal-reconnect"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disconnect_BeforeFirstFrameShowsOnlyMountFailureAndCanRetry(bool collapsed)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        module.Setup<int>("reconnectTerminal", _ => true).SetResult(2);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));

        if (collapsed)
        {
            await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
            {
                TerminalId = 1, Generation = 1, Disconnected = true, Error = "disconnected"
            }));
            await cut.Find(".terminal-show-output").ClickAsync(new());
        }

        for (var generation = 1; generation <= 3; generation++)
        {
            await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
            {
                TerminalId = 1, Generation = generation, Disconnected = true, Error = "mount-failed"
            }));

            Assert.AreEqual(Resources.TerminalStrings.TerminalMountFailed, cut.Find("[role=alert]").TextContent);
            Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
            Assert.IsEmpty(cut.FindAll(".terminal-show-banner"));
            Assert.ContainsSingle(cut.FindAll(".terminal-error"));
        }

        await cut.Find(".terminal-error fluent-button").ClickAsync(new());
        Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disconnect_CompletedRendererFailureKeepsRecoveryActionsWithoutClaimingPreservedOutput(bool collapsed)
    {
        var resource = ModelTestHelpers.CreateResource(resourceName: "shell", state: KnownResourceState.Finished,
            commands: [new CommandViewModel(CommandViewModel.StartCommand, CommandViewModelState.Enabled,
                "Start", string.Empty, string.Empty, [], false, "ArrowClockwise", IconVariant.Regular)]);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource],
            resourceChannelProvider: () => Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>());
        Services.AddSingleton<IDashboardClient>(client);
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var closed = false;
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.OnClose, () => closed = true));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Disconnected = true
        }));
        if (collapsed)
        {
            await cut.Find(".terminal-show-output").ClickAsync(new());
        }
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Disconnected = true, Error = "renderer-failed"
        }));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".terminal-restart-resource")));
        Assert.AreEqual(Resources.TerminalStrings.TerminalMountFailed, cut.Find("[role=alert]").TextContent);
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner [role=status], .terminal-show-output, .terminal-show-banner, .terminal-error, .terminal-overlays-collapsed"));
        await cut.Find(".terminal-close-tab").ClickAsync(new());
        Assert.IsTrue(closed);
    }

    [TestMethod]
    [DataRow("mount-failed")]
    [DataRow("renderer-failed")]
    public async Task Disconnect_PaletteFailureAndDismissalDoNotChangeProjectionFailure(string connectionError)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.ResourceName, "shell")
            .Add(p => p.OnClose, () => { }));
        var state = new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Disconnected = true,
            ConnectionError = connectionError, Error = connectionError
        };
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state with { Error = "palette-failed" }));
        Assert.AreSequenceEqual(
            new[] { Resources.TerminalStrings.TerminalMountFailed, Resources.TerminalStrings.TerminalPaletteSaveFailed },
            cut.FindAll("[role=alert]").Select(e => e.TextContent));
        Assert.IsEmpty(cut.FindAll(".terminal-show-output, .terminal-show-banner"));
        Assert.AreEqual(connectionError == "renderer-failed" ? 1 : 0, cut.FindAll(".terminal-close-tab").Count);
        if (connectionError == "mount-failed")
        {
            Assert.AreEqual(2, cut.FindAll(".terminal-error fluent-button").Count);
        }
        await cut.FindAll(".terminal-error fluent-button")[^1].ClickAsync(new());
        Assert.ContainsSingle(invocation => invocation.Identifier == "dismissError", module.Invocations);
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(state));
        Assert.AreEqual(Resources.TerminalStrings.TerminalMountFailed, cut.Find("[role=alert]").TextContent);
        Assert.IsEmpty(cut.FindAll(".terminal-show-output, .terminal-show-banner"));
    }

    [TestMethod]
    public async Task Disconnect_SuccessfulResourceRestartReconnectsExhaustedViewWithoutReplacingContainer()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var initialization = module.Setup<int>("initTerminal", _ => true);
        initialization.SetResult(1);
        module.SetupVoid("restartTerminal", 1).SetVoidResult();
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 31, Disconnected = true, Error = "disconnected"
        }));
        var banner = cut.FindComponent<TerminalDisconnectedBanner>();

        await cut.InvokeAsync(banner.Instance.OnRestarted.InvokeAsync);

        Assert.ContainsSingle(i => i.Identifier == "restartTerminal", module.Invocations);
        Assert.ContainsSingle(initialization.Invocations);
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.ContainsSingle(cut.FindAll(".terminal-disconnected-banner"));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 32, Connected = true
        }));
        Assert.IsEmpty(cut.FindAll(".terminal-disconnected-banner"));
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
    }

    [TestMethod]
    [DataRow("mount-failed", nameof(Resources.TerminalStrings.TerminalMountFailed))]
    [DataRow("disconnected", nameof(Resources.TerminalStrings.TerminalDisconnected))]
    [DataRow("input-failed", nameof(Resources.TerminalStrings.TerminalInputFailed))]
    [DataRow("sizing-failed", nameof(Resources.TerminalStrings.TerminalSizingFailed))]
    public async Task TerminalError_DisplaysLocalizedAlert(string error, string resourceKey)
    {
        TerminalSetupHelpers.SetupTerminalView(this);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "app"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Error = error
        }));
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.TerminalStrings>>();
        Assert.AreEqual(loc[resourceKey].Value, cut.Find("[role=alert]").TextContent);
        var button = Assert.ContainsSingle(cut.FindAll(".terminal-error fluent-button"));
        Assert.AreEqual(error is "input-failed" or "sizing-failed"
            ? Resources.TerminalStrings.TerminalDismissError
            : Resources.TerminalStrings.TerminalRetry, button.TextContent.Trim());
    }

    [TestMethod]
    [DataRow("input-failed")]
    [DataRow("sizing-failed")]
    public async Task DismissActionError_PreservesTheConnection(string error)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "shell"));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true, Error = error
        }));

        cut.Find(".terminal-error fluent-button").Click();

        Assert.AreSequenceEqual(new object?[] { 1 }, Assert.ContainsSingle(i => i.Identifier == "dismissError", module.Invocations).Arguments);
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "dismissError"], module.Invocations.Select(i => i.Identifier));

        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 1, Connected = true
        }));
        Assert.IsEmpty(cut.FindAll(".terminal-error"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReadOnly_InitialAndUpdatedStatePreservesConnection(bool initialReadOnly)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        var update = module.SetupVoid("setReadOnly", _ => true);
        update.SetVoidResult();
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=terminal")
            .Add(p => p.ReadOnly, initialReadOnly));
        Assert.AreEqual(initialReadOnly, Assert.IsExactInstanceOfType<TerminalViewOptions>(Assert.ContainsSingle(init.Invocations).Arguments[3]).ReadOnly);
        var viewId = TerminalSetupHelpers.GetTerminalViewId(Assert.ContainsSingle(init.Invocations).Arguments[1]);
        var registry = Services.GetRequiredService<TerminalViewSessionRegistry>();
        Assert.IsTrue(registry.TryGet(viewId, "/api/apphost-terminal?terminalId=terminal", out var session));
        Assert.AreEqual(initialReadOnly, session.ReadOnly);
        Assert.IsEmpty(update.Invocations);

        cut.Render(builder => builder.Add(p => p.ReadOnly, !initialReadOnly));
        Assert.AreEqual(!initialReadOnly, session.ReadOnly);
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(new object?[] { 1, !initialReadOnly }, Assert.ContainsSingle(update.Invocations).Arguments));
        cut.Render(builder => builder.Add(p => p.ReadOnly, initialReadOnly));
        Assert.AreEqual(initialReadOnly, session.ReadOnly);
        cut.WaitForAssertion(() => AssertEx.Collection(update.Invocations,
            invocation => Assert.AreSequenceEqual(new object?[] { 1, !initialReadOnly }, invocation.Arguments),
            invocation => Assert.AreSequenceEqual(new object?[] { 1, initialReadOnly }, invocation.Arguments)));
        Assert.ContainsSingle(init.Invocations);
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "setReadOnly", "setReadOnly"],
            module.Invocations.Select(i => i.Identifier));
    }

    [TestMethod]
    public void ReadOnly_ChangedDuringInitializationAndUpdateAppliesLatestValue()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        var update = module.SetupVoid("setReadOnly", _ => true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=terminal"));
        cut.Render(builder => builder.Add(p => p.ReadOnly, true));
        var viewId = TerminalSetupHelpers.GetTerminalViewId(Assert.ContainsSingle(init.Invocations).Arguments[1]);
        Assert.IsTrue(Services.GetRequiredService<TerminalViewSessionRegistry>().TryGet(
            viewId, "/api/apphost-terminal?terminalId=terminal", out var session));
        Assert.IsTrue(session.ReadOnly, "Authoritative policy must update before JS initialization returns");
        init.SetResult(1);
        cut.WaitForAssertion(() => Assert.ContainsSingle(update.Invocations));
        cut.Render(builder => builder.Add(p => p.ReadOnly, false));
        update.SetVoidResult();
        cut.WaitForAssertion(() => AssertEx.Collection(update.Invocations,
            invocation => Assert.AreSequenceEqual(new object?[] { 1, true }, invocation.Arguments),
            invocation => Assert.AreSequenceEqual(new object?[] { 1, false }, invocation.Arguments)));
        Assert.ContainsSingle(init.Invocations);
    }

    [TestMethod]
    public void ReadOnlyUpdateFailure_IsVisibleWithoutReconnect()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        module.Setup<int>("initTerminal", _ => true).SetResult(1);
        module.SetupVoid("setReadOnly", _ => true).SetException(new JSException("Unsupported live input policy"));
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "app"));
        cut.Render(builder => builder.Add(p => p.ReadOnly, true));
        cut.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalMountFailed, cut.Find("[role=alert]").TextContent));
        Assert.AreSequenceEqual(["initTerminal", "getSizePresets", "setReadOnly"], module.Invocations.Select(i => i.Identifier));
    }

    [TestMethod]
    public async Task InitializationFailure_OffersExplicitRetryWithoutRenderLoop()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var failed = true;
        var initialization = module.Setup<int>("initTerminal", _ => failed);
        initialization.SetException(new JSException("Worker unavailable"));
        var retry = module.Setup<int>("initTerminal", _ => !failed);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "app"));
        cut.WaitForAssertion(() => Assert.AreEqual(Resources.TerminalStrings.TerminalMountFailed, cut.Find("[role=alert]").TextContent));
        cut.Render(builder => builder.Add(p => p.ResourceName, "app"));
        Assert.ContainsSingle(initialization.Invocations);

        failed = false;
        var retrying = cut.Find(".terminal-error fluent-button").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.ContainsSingle(retry.Invocations));
        cut.Render(builder => builder.Add(p => p.ResourceName, "app"));
        Assert.ContainsSingle(retry.Invocations);
        retry.SetResult(1);
        await retrying;
    }

    [TestMethod]
    [DataRow("/api/apphost-terminal?terminalId=second")]
    [DataRow(null)]
    public void PendingInitialization_ReconcilesChangedEndpoint(string? updatedEndpoint)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=first"));
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, updatedEndpoint));
        init.SetResult(1);
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(init.Invocations);
            if (updatedEndpoint is null)
            {
                Assert.ContainsSingle(i => i.Identifier == "disposeTerminal", module.Invocations);
            }
            else
            {
                var reconnect = Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations);
                TerminalSetupHelpers.AssertBoundEndpoint($"ws://localhost{updatedEndpoint}", reconnect.Arguments[1]);
            }
        });
    }

    [TestMethod]
    [DataRow("/api/apphost-terminal?terminalId=second")]
    [DataRow(null)]
    public async Task PendingExplicitRetry_ReconcilesChangedEndpoint(string? updatedEndpoint)
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var failed = true;
        module.Setup<int>("initTerminal", _ => failed).SetException(new JSException("Worker unavailable"));
        var retry = module.Setup<int>("initTerminal", _ => !failed);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=first"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll("[role=alert]")));
        failed = false;
        var retrying = cut.Find(".terminal-error fluent-button").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.ContainsSingle(retry.Invocations));
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, updatedEndpoint));
        retry.SetResult(1);
        await retrying;
        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(retry.Invocations);
            if (updatedEndpoint is null)
            {
                Assert.ContainsSingle(i => i.Identifier == "disposeTerminal", module.Invocations);
            }
            else
            {
                var reconnect = Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations);
                TerminalSetupHelpers.AssertBoundEndpoint($"ws://localhost{updatedEndpoint}", reconnect.Arguments[1]);
            }
        });
    }

    [TestMethod]
    public async Task EndpointDetached_IgnoresLateStateWithoutRecreatingTheView()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=first"));
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, null));
        await cut.InvokeAsync(() => cut.Instance.OnTerminalStateChanged(new TerminalToolbarState
        {
            TerminalId = 1, Generation = 2, Error = "disconnected"
        }));
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
        Assert.ContainsSingle(init.Invocations);
    }

    [TestMethod]
    public void EndpointRemovedAndRestored_DetachesAndInitializesAgain()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        var cut = Render<TerminalView>();
        Assert.IsEmpty(init.Invocations);
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=first"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(init.Invocations));
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, null));
        cut.WaitForAssertion(() => Assert.ContainsSingle(i => i.Identifier == "disposeTerminal", module.Invocations));
        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=second"));
        cut.WaitForAssertion(() => Assert.AreEqual(2, init.Invocations.Count));
    }

    [TestMethod]
    [DataRow("http://localhost:8080/aspire/", "/aspire/Components/Controls/TerminalView.razor.js", "ws://localhost:8080/aspire/api/terminal?resource=app%20%26%20name")]
    [DataRow("https://dashboard.example/nested/aspire/", "/nested/aspire/Components/Controls/TerminalView.razor.js", "wss://dashboard.example/nested/aspire/api/terminal?resource=app%20%26%20name")]
    public void Initialization_PreservesPathBaseAndWebSocketScheme(string baseUri, string modulePath, string socketUrl)
    {
        Services.AddSingleton<NavigationManager>(new TestNavigationManager(baseUri));
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, modulePath);
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "app & name"));
        var invocation = Assert.ContainsSingle(init.Invocations);
        TerminalSetupHelpers.AssertBoundEndpoint(socketUrl, invocation.Arguments[1]);
    }

    [TestMethod]
    [DataRow("api/apphost-terminal?terminalId=terminal", "/aspire/api/apphost-terminal?terminalId=terminal")]
    [DataRow("/api/apphost-terminal?terminalId=terminal", "/api/apphost-terminal?terminalId=terminal")]
    public void ExplicitEndpoint_RegistersTheResolvedPathAndQuery(string endpoint, string expectedPathAndQuery)
    {
        Services.AddSingleton<NavigationManager>(new TestNavigationManager("https://dashboard.example/aspire/"));
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/aspire/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        Render<TerminalView>(builder => builder.Add(p => p.EndpointPathAndQuery, endpoint));
        var invocation = Assert.ContainsSingle(init.Invocations);
        var viewId = TerminalSetupHelpers.GetTerminalViewId(invocation.Arguments[1]);
        TerminalSetupHelpers.AssertBoundEndpoint($"wss://dashboard.example{expectedPathAndQuery}", invocation.Arguments[1]);
        Assert.IsTrue(Services.GetRequiredService<TerminalViewSessionRegistry>().TryGet(
            viewId, expectedPathAndQuery, out _));
    }

    [TestMethod]
    public async Task DisposalDuringInitialization_DisposesReturnedTerminalExactlyOnce()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        var cut = Render<TerminalView>(builder => builder.Add(p => p.ResourceName, "app"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(init.Invocations));
        var disposing = cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        Assert.IsFalse(disposing.IsCompleted);
        init.SetResult(1);
        await disposing;
        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        Assert.AreEqual(1, Assert.ContainsSingle(i => i.Identifier == "disposeTerminal", module.Invocations).Arguments[0]);
    }

    [TestMethod]
    public void EndpointChange_RotatesRegistrationAndDisablesOldInput()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        init.SetResult(1);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=first"));
        var firstId = TerminalSetupHelpers.GetTerminalViewId(Assert.ContainsSingle(init.Invocations).Arguments[1]);
        var registry = Services.GetRequiredService<TerminalViewSessionRegistry>();
        Assert.IsTrue(registry.TryGet(firstId, "/api/apphost-terminal?terminalId=first", out var firstSession));

        cut.Render(builder => builder.Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=second"));
        cut.WaitForAssertion(() => Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations));
        var secondUrl = new Uri(Assert.IsExactInstanceOfType<string>(Assert.ContainsSingle(i => i.Identifier == "reconnectTerminal", module.Invocations).Arguments[1]));
        var secondId = QueryHelpers.ParseQuery(secondUrl.Query)["viewId"].ToString();
        Assert.AreNotEqual(firstId, secondId);
        Assert.IsFalse(registry.TryGet(firstId, "/api/apphost-terminal?terminalId=first", out _));
        Assert.IsTrue(firstSession.ReadOnly);
        Assert.IsTrue(registry.TryGet(secondId, "/api/apphost-terminal?terminalId=second", out _));
    }

    [TestMethod]
    public void CompletionBeforeInitializationFinishes_DisablesInputWithoutDismissingTheView()
    {
        var module = TerminalSetupHelpers.SetupTerminalViewModule(this, "/Components/Controls/TerminalView.razor.js");
        var init = module.Setup<int>("initTerminal", _ => true);
        var cut = Render<TerminalView>(builder => builder
            .Add(p => p.EndpointPathAndQuery, "/api/apphost-terminal?terminalId=terminal"));
        var viewId = TerminalSetupHelpers.GetTerminalViewId(Assert.ContainsSingle(init.Invocations).Arguments[1]);
        Assert.IsTrue(Services.GetRequiredService<TerminalViewSessionRegistry>().TryGet(
            viewId, "/api/apphost-terminal?terminalId=terminal", out var session));
        Assert.IsFalse(session.Ended.IsCompleted);
        session.MarkEnded();
        Assert.IsTrue(session.Ended.IsCompletedSuccessfully);
        Assert.IsTrue(session.ReadOnly);
        Assert.ContainsSingle(cut.FindAll(".terminal-container"));
        Assert.AreSequenceEqual(["initTerminal"], module.Invocations.Select(i => i.Identifier));
        init.SetResult(1);
        cut.WaitForAssertion(() => Assert.ContainsSingle(init.Invocations));
        Assert.IsTrue(session.ReadOnly);
    }

}
