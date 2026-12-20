// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
[UseCulture("en-US")]
public class KeyboardShortcutsHelpTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PageNavigation_OnlyShowsTerminalsShortcutWhenAvailable(bool expectTerminalsShortcut)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var shortcutManager = Services.GetRequiredService<ShortcutManager>();
        shortcutManager.AddGlobalKeydownListener(new TestGlobalKeydownListener(AspireKeyboardShortcut.GoToResources));
        if (expectTerminalsShortcut)
        {
            shortcutManager.AddGlobalKeydownListener(new TestGlobalKeydownListener(AspireKeyboardShortcut.GoToTerminals));
        }

        var cut = Render<KeyboardShortcutsHelp>();

        var heading = Assert.ContainsSingle(h => h.TextContent == Resources.Dialogs.HelpDialogCategoryPageNavigation, cut.FindAll("h6"));
        var navigationShortcuts = cut.Find($"dl[aria-labelledby='{heading.Id}']");
        List<string> expectedDescriptions = [Resources.Dialogs.HelpDialogGoToResources];
        List<string> expectedKeys = ["r"];
        if (expectTerminalsShortcut)
        {
            expectedDescriptions.Add(Resources.Dialogs.HelpDialogGoToTerminals);
            expectedKeys.Add("e");
        }

        Assert.AreSequenceEqual(expectedDescriptions, navigationShortcuts.QuerySelectorAll("dt").Select(element => element.TextContent));
        Assert.AreSequenceEqual(expectedKeys, navigationShortcuts.QuerySelectorAll("kbd").Select(element => element.TextContent));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SiteWideNavigation_OnlyShowsTerminalShortcutWhenAvailable(bool expectTerminalShortcut)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var shortcutManager = Services.GetRequiredService<ShortcutManager>();
        shortcutManager.AddGlobalKeydownListener(new TestGlobalKeydownListener(
            AspireKeyboardShortcut.Help,
            AspireKeyboardShortcut.Settings));
        if (expectTerminalShortcut)
        {
            shortcutManager.AddGlobalKeydownListener(new TestGlobalKeydownListener(AspireKeyboardShortcut.ToggleTerminalDock));
        }

        var cut = Render<KeyboardShortcutsHelp>();

        var heading = Assert.ContainsSingle(h => h.TextContent == Resources.Dialogs.HelpDialogCategoryNavigation, cut.FindAll("h6"));
        var navigationShortcuts = cut.Find($"dl[aria-labelledby='{heading.Id}']");
        List<string> expectedDescriptions = [Resources.Dialogs.HelpDialogGoToHelp, Resources.Dialogs.HelpDialogGoToSettings];
        List<string> expectedKeys = ["?", "Shift", "S"];
        if (expectTerminalShortcut)
        {
            expectedDescriptions.Add(Resources.Dialogs.HelpDialogToggleTerminalDock);
            expectedKeys.Add("`");
        }

        Assert.AreSequenceEqual(expectedDescriptions, navigationShortcuts.QuerySelectorAll("dt").Select(element => element.TextContent));
        Assert.AreSequenceEqual(expectedKeys, navigationShortcuts.QuerySelectorAll("kbd").Select(element => element.TextContent));
        Assert.AreEqual(expectTerminalShortcut ? 1 : 0, cut.FindAll("kbd").Count(element => element.TextContent == "`"));
    }

    [TestMethod]
    public void Shortcuts_AlwaysShowsPanelsAndOnlyAvailableNavigation()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        var shortcutManager = Services.GetRequiredService<ShortcutManager>();
        shortcutManager.AddGlobalKeydownListener(new TestGlobalKeydownListener(
            AspireKeyboardShortcut.Help,
            AspireKeyboardShortcut.Settings,
            AspireKeyboardShortcut.GoToStructuredLogs,
            AspireKeyboardShortcut.GoToTraces,
            AspireKeyboardShortcut.GoToMetrics));

        var cut = Render<KeyboardShortcutsHelp>();

        Assert.AreSequenceEqual(
            [
                Resources.Dialogs.HelpDialogCategoryTelemetry,
                Resources.Dialogs.HelpDialogCategoryPanels,
                Resources.Dialogs.HelpDialogCategoryNavigation
            ],
            cut.FindAll("h6").Select(element => element.TextContent));
        Assert.AreSequenceEqual(
            [
                Resources.Dialogs.HelpDialogGoToStructuredLogs,
                Resources.Dialogs.HelpDialogGoToTraces,
                Resources.Dialogs.HelpDialogGoToMetrics,
                Resources.Dialogs.HelpDialogIncreasePanelSize,
                Resources.Dialogs.HelpDialogDecreasePanelSize,
                Resources.Dialogs.HelpDialogResetPanelSize,
                Resources.Dialogs.HelpDialogTogglePanelOrientation,
                Resources.Dialogs.HelpDialogTogglePanelOpen,
                Resources.Dialogs.HelpDialogGoToHelp,
                Resources.Dialogs.HelpDialogGoToSettings
            ],
            cut.FindAll("dt").Select(element => element.TextContent));
    }

    [TestMethod]
    public void NavigationShortcuts_ShowsEveryAvailableDestinationWithItsBinding()
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        Services.GetRequiredService<ShortcutManager>().AddGlobalKeydownListener(new TestGlobalKeydownListener(
            AspireKeyboardShortcut.GoToResources,
            AspireKeyboardShortcut.GoToParameters,
            AspireKeyboardShortcut.GoToGraph,
            AspireKeyboardShortcut.GoToTerminals,
            AspireKeyboardShortcut.GoToExtensions,
            AspireKeyboardShortcut.GoToConsoleLogs,
            AspireKeyboardShortcut.GoToStructuredLogs,
            AspireKeyboardShortcut.GoToTraces,
            AspireKeyboardShortcut.GoToMetrics));

        var cut = Render<KeyboardShortcutsHelp>();
        var categories = cut.FindAll(".help-shortcut-category").Take(2).ToList();

        Assert.AreSequenceEqual(
            [Resources.Dialogs.HelpDialogCategoryPageNavigation, Resources.Dialogs.HelpDialogCategoryTelemetry],
            categories.Select(category => category.QuerySelector("h6")!.TextContent));
        Assert.AreSequenceEqual(
            [
                (Resources.Dialogs.HelpDialogGoToResources, "r"),
                (Resources.Dialogs.HelpDialogGoToParameters, "p"),
                (Resources.Dialogs.HelpDialogGoToGraph, "g"),
                (Resources.Dialogs.HelpDialogGoToTerminals, "e"),
                (Resources.Dialogs.HelpDialogGoToExtensions, "x"),
                (Resources.Dialogs.HelpDialogGoToConsoleLogs, "c"),
                (Resources.Dialogs.HelpDialogGoToStructuredLogs, "s"),
                (Resources.Dialogs.HelpDialogGoToTraces, "t"),
                (Resources.Dialogs.HelpDialogGoToMetrics, "m")
            ],
            categories.SelectMany(category => category.QuerySelectorAll(".help-shortcut"))
                .Select(row => (row.QuerySelector("dt")!.TextContent, row.QuerySelector("kbd")!.TextContent)));
        Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, Resources.Dialogs.HelpDialogShortcutsHint, "F6"), cut.Find(".help-shortcuts-hint").TextContent);
        Assert.AreEqual("F6", cut.Find(".help-shortcuts-hint kbd").TextContent);
    }
}
