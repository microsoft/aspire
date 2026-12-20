// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Xml.Linq;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayPanelTests
{
    private static readonly string[] s_sampleNames =
    [
        "typical", "empty", "connecting", "errors", "disconnected", "many",
        "confirm-clear", "confirm-missing", "settings", "settings-unavailable", "actions", "actions-recent", "actions-open-in"
    ];

    public static IEnumerable<string> SampleNames => s_sampleNames;

    private static readonly string[] s_applications = ["Visual Studio Code", "Terminal"];

    private static TrayViewState Sample(string name) => name switch
    {
        "typical" => TrayPanelSamples.Typical(),
        "empty" => TrayPanelSamples.Empty(),
        "connecting" => TrayPanelSamples.Connecting(),
        "errors" => TrayPanelSamples.Errors(),
        "disconnected" => TrayPanelSamples.Disconnected(),
        "many" => TrayPanelSamples.Many(),
        _ => TrayPanelSamples.Typical()
    };

    /// <summary>Creates a panel for a sample, driving it into the sample's interactive state.</summary>
    private static TrayPanel CreatePanel(string name, TrayPanelPalette palette, double maxHeight = TrayPanelLayout.DefaultMaxHeight)
    {
        var state = Sample(name);
        var panel = new TrayPanel(state, palette) { MaxHeight = maxHeight, OpenInApplications = s_applications };
        switch (name)
        {
            case "actions":
                Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[3]).HitBounds);
                break;
            case "actions-open-in":
                Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);
                Click(panel, Target(panel, PanelTargetKind.OpenInMenu, state.AppHosts[0]).HitBounds);
                break;
            case "actions-recent":
                Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ToggleRecent).HitBounds);
                Click(panel, Target(panel, PanelTargetKind.More, state.RecentAppHosts[0]).HitBounds);
                break;
            case "confirm-clear":
                Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);
                break;
            case "confirm-missing":
                panel.ConfirmRemoveMissing(state.RecentAppHosts[1]);
                break;
            case "settings":
                panel.ShowSettings(new(new TrayStartupState(true, true, null), null, Preview: false));
                break;
            case "settings-unavailable":
                panel.ShowSettings(new(new TrayStartupState(false, false, null), null, Preview: false));
                break;
        }
        return panel;
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void LayoutKeepsEveryTargetInsideThePanelAndFooterAtTheBottom(string name)
    {
        var panel = CreatePanel(name, TrayPanelPalette.Light, maxHeight: 600);
        var scene = panel.Scene;
        var bounds = new PanelRect(0, 0, scene.Width, scene.Height);

        Assert.AreEqual(TrayPanelLayout.Width, scene.Width);
        Assert.IsInRange(TrayPanelLayout.HeaderHeight + TrayPanelLayout.FooterHeight, 600, scene.Height);
        foreach (var target in scene.Targets)
        {
            Assert.IsTrue(bounds.Contains(target.HitBounds) || target.HitBounds.IsEmpty, $"{target.Key} at {target.HitBounds}");
            Assert.IsTrue(target.HitBounds.IsEmpty || target.Bounds.Contains(target.HitBounds));
        }
        var footer = scene.Targets.Where(target => target.Kind is PanelTargetKind.Documentation or PanelTargetKind.Settings or PanelTargetKind.Quit).ToList();
        Assert.AreEqual(3, footer.Count);
        AssertEx.All(footer, target => Assert.IsInRange(scene.Height - TrayPanelLayout.FooterHeight, scene.Height - target.Bounds.Height, target.Bounds.Y));
        AssertEx.All(scene.Targets.Where(target => target.Kind is not (PanelTargetKind.Documentation or PanelTargetKind.Settings
                or PanelTargetKind.Quit or PanelTargetKind.Back)),
            target => Assert.IsTrue(target.HitBounds.IsEmpty || panel.Viewport.Contains(target.HitBounds)));
    }

    [TestMethod]
    public void MaxHeightBelowMinimumRowHeightKeepsAppHostsAndFooterAccessible()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 116 };
        var scene = panel.Scene;
        var bounds = new PanelRect(0, 0, scene.Width, scene.Height);
        var footer = scene.Targets.Where(target => target.Kind is PanelTargetKind.Documentation or PanelTargetKind.Settings or PanelTargetKind.Quit).ToList();

        Assert.AreEqual(116, panel.MaxHeight);
        Assert.AreEqual(116, scene.Height);
        Assert.IsTrue(panel.Viewport.Height > 0);
        Assert.AreEqual(3, footer.Count);
        AssertEx.All(footer, target => Assert.IsTrue(bounds.Contains(target.HitBounds)));
        foreach (var host in state.AppHosts)
        {
            panel.Focus(Target(panel, PanelTargetKind.Row, host).Key);

            Assert.IsFalse(Target(panel, PanelTargetKind.Row, host).HitBounds.IsEmpty);
        }
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void SiblingTargetsDoNotOverlapAndButtonsSitInsideTheirRow(string name)
    {
        var scene = CreatePanel(name, TrayPanelPalette.Dark).Scene;
        var rows = scene.Targets.Where(target => target.Kind is PanelTargetKind.Row).ToList();
        var buttons = scene.Targets.Where(target => target.Kind is PanelTargetKind.Dashboard or PanelTargetKind.Stop
            or PanelTargetKind.Start or PanelTargetKind.More).ToList();

        AssertNoOverlap(rows);
        AssertNoOverlap(buttons);
        foreach (var button in buttons)
        {
            var row = Assert.ContainsSingle(row => row.Key.Host == button.Key.Host && row.Key.Section == button.Key.Section, rows);
            Assert.IsTrue(row.Bounds.Contains(button.Bounds), $"{button.Key} outside its row");
        }
    }

    [TestMethod]
    public void RowTextUsesFullWidthUntilActionsAppear()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        foreach (var host in new[] { state.AppHosts[0], state.AppHosts[3] })
        {
            var row = Target(panel, PanelTargetKind.Row, host);
            var (detail, _) = TrayPanelPresentation.GetRowDetail(host, live: true, showPid: false);

            var nameText = Assert.ContainsSingle(text => text.Text == host.DisplayName, panel.Scene.Commands.OfType<TextCommand>());
            var detailText = Assert.ContainsSingle(text => text.Text == detail, panel.Scene.Commands.OfType<TextCommand>());
            Assert.AreEqual(TrayPanelLayout.Width - TrayPanelLayout.EdgeMargin - TrayPanelLayout.TextLeft, nameText.Bounds.Width);
            Assert.AreEqual(TrayPanelLayout.Width - TrayPanelLayout.EdgeMargin - TrayPanelLayout.TextLeft, detailText.Bounds.Width);

            Assert.IsTrue(panel.PointerMoved(row.HitBounds.X + 10, row.HitBounds.CenterY).Redraw);

            nameText = Assert.ContainsSingle(text => text.Text == host.DisplayName, panel.Scene.Commands.OfType<TextCommand>());
            detailText = Assert.ContainsSingle(text => text.Text == detail, panel.Scene.Commands.OfType<TextCommand>());
            var buttons = panel.Scene.Targets.Where(target => target.Key.Host == host.Id
                && target.Kind is PanelTargetKind.Dashboard or PanelTargetKind.Stop or PanelTargetKind.Start or PanelTargetKind.More)
                .Select(target => target.Bounds).ToList();
            AssertEx.All([nameText, detailText], text => Assert.DoesNotContain(button => button.IntersectsWith(text.Bounds), buttons));

            Assert.IsTrue(panel.PointerLeft().Redraw);
            nameText = Assert.ContainsSingle(text => text.Text == host.DisplayName, panel.Scene.Commands.OfType<TextCommand>());
            Assert.AreEqual(TrayPanelLayout.Width - TrayPanelLayout.EdgeMargin - TrayPanelLayout.TextLeft, nameText.Bounds.Width);
        }
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void ClipsAreBalanced(string name)
    {
        var commands = CreatePanel(name, TrayPanelPalette.Light).Scene.Commands;

        Assert.AreEqual(commands.Count(command => command is PushClipCommand), commands.Count(command => command is PopClipCommand));
    }

    [TestMethod]
    public void SectionsSplitRunningPinnedAndRecentHosts()
    {
        var scene = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light).Scene;
        var rows = scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).ToList();

        Assert.AreSequenceEqual([PanelSection.Running, PanelSection.Running, PanelSection.Running, PanelSection.Pinned],
            rows.Select(row => row.Key.Section));
        Assert.Contains(text => text.Text == "RECENT · 2", scene.Commands.OfType<TextCommand>());
        Assert.Contains(target => target.Kind == PanelTargetKind.ClearRecent, scene.Targets);
    }

    [TestMethod]
    public void RecentListIsCollapsedWhenAppHostsAreListedAndExpandsOnToggle()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        Assert.IsFalse(panel.IsRecentExpanded);
        var toggle = Assert.ContainsSingle(target => target.Kind == PanelTargetKind.ToggleRecent, panel.Scene.Targets);

        var response = Click(panel, toggle.HitBounds);

        Assert.AreEqual(PanelActionKind.ToggleRecent, response.Action?.Kind);
        Assert.IsTrue(panel.IsRecentExpanded);
        Assert.AreEqual(2, panel.Scene.Targets.Count(target => target.Kind == PanelTargetKind.Row && target.Key.Section == PanelSection.Recent));
    }

    [TestMethod]
    public void RecentListIsExpandedWhenNothingElseIsListed()
    {
        var panel = new TrayPanel(TrayPanelSamples.Empty(), TrayPanelPalette.Light);

        Assert.IsTrue(panel.IsRecentExpanded);
        Assert.Contains(text => text.Text == "No AppHosts running", panel.Scene.Commands.OfType<TextCommand>());
        Assert.AreEqual(2, panel.Scene.Targets.Count(target => target.Kind == PanelTargetKind.Row));
    }

    [TestMethod]
    public void ClickingARowOpensItsDashboardWhenItHasOne()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);

        foreach (var host in state.AppHosts)
        {
            var row = Target(panel, PanelTargetKind.Row, host);
            var response = Click(panel, row.HitBounds, offsetX: 10);

            Assert.AreEqual(host.CanOpenDashboard ? new PanelAction(PanelActionKind.OpenDashboard, host, row.Bounds) : null, response.Action);
            Assert.IsNull(panel.ActionsRow);
        }
        Assert.AreSequenceEqual(
            state.AppHosts.Select(host => host.CanOpenDashboard ? "Opens the dashboard" : null),
            state.AppHosts.Select(host => panel.Scene.Accessibility
                .Single(element => element.Target is { Kind: PanelTargetKind.Row } row && row.Host == host).Description));
        var focused = Target(panel, PanelTargetKind.Row, state.AppHosts[0]);
        panel.Focus(focused.Key);
        Assert.AreEqual(new PanelAction(PanelActionKind.OpenDashboard, state.AppHosts[0], focused.Bounds), panel.Key(PanelKey.Enter).Action);
    }

    [TestMethod]
    public void RightClickingARowOrItsButtonsOpensItsActionList()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications };
        var first = state.AppHosts[0];
        var second = state.AppHosts[1];

        var row = Target(panel, PanelTargetKind.Row, first).HitBounds;
        Assert.AreEqual(PanelResponse.Changed, panel.SecondaryClick(row.X + 10, row.CenterY));
        Assert.AreEqual((PanelSection.Running, first.Id), panel.ActionsRow);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.More, PanelSection.Running, first.Id), panel.FocusedTarget);

        // Again on the same row keeps the list open rather than toggling it closed.
        panel.SecondaryClick(row.X + 10, row.CenterY);
        Assert.AreEqual((PanelSection.Running, first.Id), panel.ActionsRow);

        // On a button of another row, it moves the list there without running the button's action.
        var dashboard = Target(panel, PanelTargetKind.Dashboard, second).HitBounds;
        Assert.IsNull(panel.SecondaryClick(dashboard.CenterX, dashboard.CenterY).Action);
        Assert.AreEqual((PanelSection.Running, second.Id), panel.ActionsRow);
    }

    [TestMethod]
    public void RightClickingOutsideARowDoesNothing()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        var settings = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Settings).HitBounds;

        Assert.AreEqual(PanelResponse.None, panel.SecondaryClick(settings.CenterX, settings.CenterY));
        Assert.AreEqual(PanelResponse.None, panel.SecondaryClick(TrayPanelLayout.Width / 2, TrayPanelLayout.HeaderHeight / 2));
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void ClickingARowClosesAnOpenActionList()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications };
        var host = state.AppHosts[0];
        Click(panel, Target(panel, PanelTargetKind.More, host).HitBounds);
        Assert.IsNotNull(panel.ActionsRow);

        var action = Click(panel, Target(panel, PanelTargetKind.Row, host).HitBounds, offsetX: 10).Action;

        Assert.AreEqual(PanelActionKind.OpenDashboard, action?.Kind);
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void MoreOpensTheRowsActionListUnderIt()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications };
        var host = state.AppHosts[2];
        var row = Target(panel, PanelTargetKind.Row, host);

        var response = Click(panel, Target(panel, PanelTargetKind.More, host).HitBounds);

        Assert.IsNull(response.Action);
        Assert.AreEqual((PanelSection.Running, host.Id), panel.ActionsRow);
        var items = panel.Scene.Targets.Where(target => target.Host == host && target.Bounds.Y > row.Bounds.Bottom).ToList();
        Assert.AreSequenceEqual(
        [
            "Open Redis in…",
            "Show Redis in Finder",
            "Copy the folder path of Redis",
            "Pin Redis"
        ], items.Select(target => target.AccessibleName));
        var next = Target(panel, PanelTargetKind.Row, state.AppHosts[3]);
        AssertEx.All(items, item => Assert.IsTrue(item.Bounds.Bottom <= next.Bounds.Y, $"{item.Key} overlaps the next row"));
        Assert.AreSequenceEqual(
            ["Open in", "Show in Finder", "Copy path", "Pin"],
            panel.Scene.Commands.OfType<TextCommand>().Where(text => text.Bounds.Y >= items[0].Bounds.Y && text.Bounds.Bottom <= items[^1].Bounds.Bottom)
                .Select(text => text.Text));
    }

    [TestMethod]
    public void ActionListItemsReturnTheirActionsAndCloseTheList()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications, FileManagerName = "File Explorer" };
        var host = state.AppHosts[0];

        PanelAction? Pick(PanelTargetKind kind, int item = 0)
        {
            Click(panel, Target(panel, PanelTargetKind.More, host).HitBounds);
            if (kind == PanelTargetKind.OpenIn)
            {
                Click(panel, Target(panel, PanelTargetKind.OpenInMenu, host).HitBounds);
            }
            var target = panel.Scene.Targets.Single(target => target.Key == new PanelTargetKey(kind, PanelSection.Running, host.Id, item));
            var action = Click(panel, target.HitBounds).Action;
            Assert.IsNull(panel.ActionsRow);
            return action;
        }

        Assert.AreEqual(new PanelAction(PanelActionKind.OpenIn, host, default) { Application = "Terminal" },
            Pick(PanelTargetKind.OpenIn, 1)! with { Anchor = default });
        Assert.AreEqual(PanelActionKind.ShowInFolder, Pick(PanelTargetKind.ShowInFolder)?.Kind);
        Assert.AreEqual(PanelActionKind.CopyPath, Pick(PanelTargetKind.CopyPath)?.Kind);
        var pin = Pick(PanelTargetKind.TogglePin);
        Assert.AreEqual(PanelActionKind.TogglePin, pin?.Kind);
        Assert.AreEqual(host, pin?.Host);
        Click(panel, Target(panel, PanelTargetKind.More, host).HitBounds);
        Assert.Contains(text => text.Text == "Show in File Explorer", panel.Scene.Commands.OfType<TextCommand>());
    }

    [TestMethod]
    public void PinnedRowsOfferUnpinAndRecentRowsOfferRemove()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[3]).HitBounds);

        Assert.AreEqual("Unpin Weather", panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.TogglePin).AccessibleName);
        Assert.DoesNotContain(target => target.Kind == PanelTargetKind.RemoveRecent, panel.Scene.Targets);

        Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ToggleRecent).HitBounds);
        var recent = state.RecentAppHosts[0];
        Click(panel, Target(panel, PanelTargetKind.More, recent).HitBounds);
        var remove = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.RemoveRecent);
        var action = Click(panel, remove.HitBounds).Action;

        Assert.AreEqual(new PanelAction(PanelActionKind.RemoveRecent, recent, remove.Bounds) { Recent = true }, action);
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void ClickingMoreAgainOrAnywhereElseClosesTheActionList()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);

        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);
        Assert.AreEqual("Hide actions for eShop", Target(panel, PanelTargetKind.More, state.AppHosts[0]).AccessibleName);
        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);
        Assert.IsNull(panel.ActionsRow);

        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);
        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[1]).HitBounds);
        Assert.AreEqual((PanelSection.Running, state.AppHosts[1].Id), panel.ActionsRow);

        var stop = Click(panel, Target(panel, PanelTargetKind.Stop, state.AppHosts[0]).HitBounds);
        Assert.AreEqual(PanelActionKind.Stop, stop.Action?.Kind);
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void KeyboardMovesIntoTheActionListAndEscapeReturnsToMore()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications };
        var host = state.AppHosts[0].Id;
        var more = Target(panel, PanelTargetKind.More, state.AppHosts[0]).Key;
        panel.Focus(more);

        panel.Key(PanelKey.Enter);
        Assert.AreEqual((PanelSection.Running, host), panel.ActionsRow);
        panel.Key(PanelKey.Down);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.OpenInMenu, PanelSection.Running, host), panel.FocusedTarget);
        panel.Key(PanelKey.Enter);
        panel.Key(PanelKey.Down);
        panel.Key(PanelKey.Down);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.OpenIn, PanelSection.Running, host, 1), panel.FocusedTarget);

        // Escape steps out of the applications, then out of the list, then closes the panel.
        Assert.IsNull(panel.Key(PanelKey.Escape).Action);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.OpenInMenu, PanelSection.Running, host), panel.FocusedTarget);
        Assert.DoesNotContain(target => target.Kind == PanelTargetKind.OpenIn, panel.Scene.Targets);
        panel.Key(PanelKey.Down);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.ShowInFolder, PanelSection.Running, host), panel.FocusedTarget);
        Assert.IsNull(panel.Key(PanelKey.Escape).Action);
        Assert.IsNull(panel.ActionsRow);
        Assert.AreEqual(more, panel.FocusedTarget);
        Assert.AreEqual(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action?.Kind);
    }

    [TestMethod]
    public void OpenInShowsTheApplicationsWithTheirIconsUnderIt()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { OpenInApplications = s_applications };
        var host = state.AppHosts[0];
        Click(panel, Target(panel, PanelTargetKind.More, host).HitBounds);
        Assert.IsEmpty(panel.Scene.Commands.OfType<AppIconCommand>());

        var openIn = Target(panel, PanelTargetKind.OpenInMenu, host);
        Assert.IsNull(Click(panel, openIn.HitBounds).Action);

        Assert.AreEqual((PanelSection.Running, host.Id), panel.ActionsRow);
        Assert.AreEqual($"Hide applications to open {host.DisplayName} in", Target(panel, PanelTargetKind.OpenInMenu, host).AccessibleName);
        var applications = panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.OpenIn).ToList();
        Assert.AreSequenceEqual(["Open eShop in Visual Studio Code", "Open eShop in Terminal"], applications.Select(target => target.AccessibleName));
        var icons = panel.Scene.Commands.OfType<AppIconCommand>().ToList();
        Assert.AreSequenceEqual(s_applications, icons.Select(icon => icon.Application));
        AssertEx.All(icons, icon => Assert.IsNotEmpty(icon.Fallback));
        // Nested: the icons start where the labels of the other items do, under "Open in".
        AssertEx.All(icons, icon => Assert.IsTrue(icon.Bounds.X > openIn.Bounds.X + 30));
        AssertEx.All(applications, target => Assert.IsTrue(target.Bounds.Y >= openIn.Bounds.Bottom));

        Click(panel, Target(panel, PanelTargetKind.OpenInMenu, host).HitBounds);
        Assert.DoesNotContain(target => target.Kind == PanelTargetKind.OpenIn, panel.Scene.Targets);
    }

    [TestMethod]
    public void NoOpenInItemWithoutInstalledApplications()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);

        Assert.DoesNotContain(target => target.Kind is PanelTargetKind.OpenInMenu or PanelTargetKind.OpenIn, panel.Scene.Targets);
    }

    [TestMethod]
    public void ActionListClosesWhenItsAppHostGoesAway()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);

        panel.Update(state with { AppHosts = state.AppHosts.Skip(1).ToArray() });

        Assert.DoesNotContain(target => target.Kind == PanelTargetKind.CopyPath, panel.Scene.Targets);
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void ActionListBelowTheFoldIsScrolledIntoView()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 400 };
        var last = state.AppHosts[^1];
        panel.Focus(Target(panel, PanelTargetKind.Row, last).Key);

        panel.Invoke(Target(panel, PanelTargetKind.More, last).Key);

        AssertEx.All(panel.Scene.Targets.Where(target => target.Kind is PanelTargetKind.CopyPath or PanelTargetKind.TogglePin),
            target => Assert.IsTrue(panel.Viewport.Contains(target.Bounds), $"{target.Key} at {target.Bounds}"));
    }

    [TestMethod]
    public void FocusFirstShowsKeyboardFocusOnTheFirstControl()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);

        Assert.IsTrue(panel.FocusFirst().Redraw);

        Assert.AreEqual(Target(panel, PanelTargetKind.Row, state.AppHosts[0]).Key, panel.FocusedTarget);
        Assert.Contains(stroke => stroke.Color == TrayPanelPalette.Light.Focus, panel.Scene.Commands.OfType<StrokePathCommand>());
    }

    [TestMethod]
    public void RowButtonsReturnTheirActions()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);

        Assert.AreEqual(PanelActionKind.Stop, Click(panel, Target(panel, PanelTargetKind.Stop, state.AppHosts[0]).HitBounds).Action?.Kind);
        Assert.AreEqual(PanelActionKind.OpenDashboard, Click(panel, Target(panel, PanelTargetKind.Dashboard, state.AppHosts[0]).HitBounds).Action?.Kind);
        var start = Click(panel, Target(panel, PanelTargetKind.Start, state.AppHosts[3]).HitBounds).Action;
        Assert.AreEqual(PanelActionKind.Start, start?.Kind);
        Assert.AreEqual(state.AppHosts[3].Id.AppHostPath, start?.Host?.Id.AppHostPath);
        Assert.AreEqual(PanelActionKind.Settings, Click(panel, panel.Scene.Targets.Single(t => t.Kind == PanelTargetKind.Settings).HitBounds).Action?.Kind);
        Assert.AreEqual(PanelActionKind.Quit, Click(panel, panel.Scene.Targets.Single(t => t.Kind == PanelTargetKind.Quit).HitBounds).Action?.Kind);
        Assert.AreEqual(PanelActionKind.Documentation, Click(panel, panel.Scene.Targets.Single(t => t.Kind == PanelTargetKind.Documentation).HitBounds).Action?.Kind);
    }

    [TestMethod]
    public void DisabledButtonsDoNothing()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var dashboard = Target(panel, PanelTargetKind.Dashboard, state.AppHosts[2]);

        Assert.IsFalse(dashboard.Enabled);
        Assert.IsNull(Click(panel, dashboard.HitBounds).Action);
    }

    [TestMethod]
    public void ReleasingOutsideThePressedTargetCancelsTheClick()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var stop = Target(panel, PanelTargetKind.Stop, state.AppHosts[0]);
        var more = Target(panel, PanelTargetKind.More, state.AppHosts[0]);

        panel.PointerDown(stop.HitBounds.CenterX, stop.HitBounds.CenterY);
        var response = panel.PointerUp(more.HitBounds.CenterX, more.HitBounds.CenterY);

        Assert.IsNull(response.Action);
    }

    [TestMethod]
    public void StateUpdatesAreDeferredWhileAPressIsInProgress()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var stop = Target(panel, PanelTargetKind.Stop, state.AppHosts[0]);

        panel.PointerDown(stop.HitBounds.CenterX, stop.HitBounds.CenterY);
        Assert.IsFalse(panel.Update(TrayPanelSamples.Empty()));
        Assert.AreSame(state, panel.State);
        var response = panel.PointerUp(stop.HitBounds.CenterX, stop.HitBounds.CenterY);

        Assert.AreEqual(PanelActionKind.Stop, response.Action?.Kind);
        Assert.AreEqual(state.AppHosts[0], response.Action?.Host);
        Assert.IsEmpty(panel.State.AppHosts);
    }

    [TestMethod]
    public void RowButtonsAreDrawnOnlyWhileTheRowIsHovered()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var before = panel.Scene.Commands.Count;
        var row = Target(panel, PanelTargetKind.Row, state.AppHosts[0]);

        Assert.IsTrue(panel.PointerMoved(row.HitBounds.X + 10, row.HitBounds.CenterY).Redraw);
        var hovered = panel.Scene.Commands.Count;
        Assert.IsFalse(panel.PointerMoved(row.HitBounds.X + 11, row.HitBounds.CenterY).Redraw);
        Assert.IsTrue(panel.PointerLeft().Redraw);

        // One hover fill plus the dashboard (two strokes), stop (one fill) and more (three fills) icons.
        Assert.AreEqual(before + 7, hovered);
        Assert.AreEqual(before, panel.Scene.Commands.Count);
    }

    [TestMethod]
    public void ManyRowsScrollInsideAFixedHeaderAndFooter()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 480 };
        var scene = panel.Scene;
        var footer = scene.Targets.Single(target => target.Kind == PanelTargetKind.Quit).Bounds;

        Assert.AreEqual(480, scene.Height);
        Assert.AreEqual(0, panel.ScrollOffset);
        Assert.IsTrue(panel.Scroll(-100).Redraw);
        Assert.AreEqual(100, panel.ScrollOffset);
        Assert.AreEqual(footer, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Quit).Bounds);
        Assert.IsTrue(panel.Scroll(-100_000).Redraw);
        var max = panel.ScrollOffset;
        Assert.IsFalse(panel.Scroll(-1).Redraw);
        Assert.AreEqual(max, panel.ScrollOffset);
        var last = panel.Scene.Targets.Last(target => target.Kind == PanelTargetKind.ToggleRecent);
        Assert.IsInRange(panel.Viewport.Y, panel.Viewport.Bottom, last.Bounds.Bottom);
        Assert.IsTrue(panel.Scroll(100_000).Redraw);
        Assert.AreEqual(0, panel.ScrollOffset);
    }

    [TestMethod]
    public void ClickingScrollbarTrackPagesTheList()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 480 };
        var x = TrayPanelLayout.Width - 5;
        var y = panel.Viewport.Bottom - 10;

        panel.PointerDown(x, y);
        var response = panel.PointerUp(x, y);

        Assert.IsTrue(panel.ScrollOffset > 0);
        Assert.IsNull(response.Action);
    }

    [TestMethod]
    public void ClickingScrollbarTrackWorksWhenContentJustExceedsViewport()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(count: 8), TrayPanelPalette.Light) { MaxHeight = 568 };
        var x = TrayPanelLayout.Width - 5;
        var y = panel.Viewport.Bottom - 5;

        panel.PointerDown(x, y);
        var response = panel.PointerUp(x, y);

        Assert.AreEqual(480, panel.Viewport.Height);
        Assert.AreEqual(4, panel.ScrollOffset);
        Assert.IsNull(response.Action);
    }

    [TestMethod]
    public void DraggingScrollbarThumbScrollsTheList()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 480 };
        var x = TrayPanelLayout.Width - 5;
        var thumbY = panel.Viewport.Y + 8;
        var trackBottom = panel.Viewport.Bottom - 5;

        panel.PointerDown(x, thumbY);
        var moved = panel.PointerMoved(x, trackBottom);
        var response = panel.PointerUp(x, trackBottom);

        Assert.IsTrue(moved.Redraw);
        Assert.IsTrue(panel.ScrollOffset > 0);
        Assert.IsNull(response.Action);
    }

    [TestMethod]
    public void RightClickDoesNotApplyDeferredStateWhileDraggingTheScrollbar()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 480 };
        var x = TrayPanelLayout.Width - 5;
        var thumbY = panel.Viewport.Y + 8;
        var row = Target(panel, PanelTargetKind.Row, state.AppHosts[0]).HitBounds;

        panel.PointerDown(x, thumbY);
        var next = TrayPanelSamples.Empty();
        Assert.IsFalse(panel.Update(next));
        Assert.AreEqual(PanelResponse.None, panel.SecondaryClick(row.X + 10, row.CenterY));
        Assert.AreSame(state, panel.State);
        Assert.IsNull(panel.ActionsRow);

        panel.PointerUp(x, thumbY);

        Assert.AreSame(next, panel.State);
    }

    [TestMethod]
    public void RowsScrolledOutOfViewCannotBeClicked()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 400 };
        panel.Scroll(-200);
        var first = panel.Scene.Targets.FirstOrDefault(target => target.Kind == PanelTargetKind.Row && target.Host == state.AppHosts[0]);

        Assert.IsNotNull(first);
        Assert.IsTrue(first.HitBounds.IsEmpty);
        Assert.IsNull(panel.HitTest(100, TrayPanelLayout.HeaderHeight - 1));
    }

    [TestMethod]
    public void KeyboardNavigationMovesAcrossRowsAndScrollsTheFocusIntoView()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 400 };

        panel.Key(PanelKey.Down);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.Row, PanelSection.Running, state.AppHosts[0].Id), panel.FocusedTarget);
        for (var i = 1; i < state.AppHosts.Count; i++)
        {
            panel.Key(PanelKey.Down);
        }

        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.Row, PanelSection.Running, state.AppHosts[^1].Id), panel.FocusedTarget);
        var focused = panel.Scene.Targets.Single(target => target.Key == panel.FocusedTarget);
        Assert.IsTrue(panel.Viewport.Contains(focused.Bounds));
        Assert.IsTrue(panel.ScrollOffset > 0);
        Assert.Contains(stroke => stroke.Color == TrayPanelPalette.Light.Focus, panel.Scene.Commands.OfType<StrokePathCommand>());

    }

    [TestMethod]
    public void TabVisitsInlineButtonsAndSkipsDisabledOnes()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var visited = new List<PanelTargetKey>();
        var enabled = panel.Scene.Targets.Count(target => target.Enabled);
        for (var i = 0; i < enabled; i++)
        {
            panel.Key(PanelKey.Tab);
            visited.Add(panel.FocusedTarget!.Value);
        }

        Assert.AreSequenceEqual(panel.Scene.Targets.Where(target => target.Enabled).Select(target => target.Key), visited);
        Assert.DoesNotContain(new PanelTargetKey(PanelTargetKind.Dashboard, PanelSection.Running, state.AppHosts[2].Id), visited);
        panel.Key(PanelKey.Tab);
        Assert.AreEqual(visited[0], panel.FocusedTarget);
        panel.Key(PanelKey.ShiftTab);
        Assert.AreEqual(visited[^1], panel.FocusedTarget);
    }

    [TestMethod]
    public void EscapeClosesThePanel()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);

        Assert.AreEqual(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action?.Kind);
    }

    [TestMethod]
    public void StopIsSentAtOnceWithoutAConfirmation()
    {
        // Like the dashboard, stopping an AppHost doesn't ask first.
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);

        var action = Click(panel, Target(panel, PanelTargetKind.Stop, state.AppHosts[1]).HitBounds).Action;

        Assert.AreEqual(new PanelAction(PanelActionKind.Stop, state.AppHosts[1], Target(panel, PanelTargetKind.Stop, state.AppHosts[1]).Bounds), action);
        Assert.IsNull(panel.Confirmation);
        Assert.Contains(target => target.Kind == PanelTargetKind.Row && target.Host == state.AppHosts[1], panel.Scene.Targets);
    }

    [TestMethod]
    public void ClickingAStartingOrStoppingRowDoesNothing()
    {
        var state = TrayPanelSamples.Errors();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var stopping = state.AppHosts.Single(host => host.IsStopping);
        var starting = state.AppHosts.Single(host => host.IsStarting);

        Assert.IsFalse(Target(panel, PanelTargetKind.Dashboard, stopping).Enabled);
        Assert.IsNull(Click(panel, Target(panel, PanelTargetKind.Row, stopping).HitBounds, offsetX: 10).Action);
        Assert.IsNull(Click(panel, Target(panel, PanelTargetKind.Row, starting).HitBounds, offsetX: 10).Action);
    }

    [TestMethod]
    public void EscapeCancelsAConfirmationBeforeClosingThePanel()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);

        var first = panel.Key(PanelKey.Escape);

        Assert.IsTrue(first.Redraw);
        Assert.IsNull(first.Action);
        Assert.IsNull(panel.Confirmation);
        Assert.AreEqual(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action?.Kind);
    }

    [TestMethod]
    public void CancelButtonDismissesTheConfirmation()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);

        var response = Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ConfirmCancel).HitBounds);

        Assert.IsNull(response.Action);
        Assert.IsNull(panel.Confirmation);
        Assert.Contains(target => target.Kind == PanelTargetKind.ToggleRecent, panel.Scene.Targets);
    }

    [TestMethod]
    public void ActingOnAnotherTargetAbandonsTheConfirmation()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);

        var action = Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Documentation).HitBounds).Action;

        Assert.AreEqual(PanelActionKind.Documentation, action?.Kind);
        Assert.IsNull(panel.Confirmation);
    }

    [TestMethod]
    public void ConfirmationIsDroppedWhenItsAppHostGoesAway()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        panel.ConfirmRemoveMissing(state.RecentAppHosts[1]);

        panel.Update(state with { RecentAppHosts = state.RecentAppHosts.Take(1).ToArray() });
        _ = panel.Scene;

        Assert.IsNull(panel.Confirmation);
    }

    [TestMethod]
    public void ClearRecentAsksInlineAndReturnsClearRecentWhenConfirmed()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);

        var response = Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);

        Assert.IsNull(response.Action);
        Assert.AreEqual(PanelConfirmKind.ClearRecent, panel.Confirmation);
        var texts = panel.Scene.Commands.OfType<TextCommand>().Select(text => text.Text).ToList();
        Assert.Contains("Clear recent AppHosts?", texts);
        Assert.Contains("Pinned AppHosts are kept.", texts);
        Assert.DoesNotContain(target => target.Kind is PanelTargetKind.ToggleRecent, panel.Scene.Targets);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.ConfirmCancel, PanelSection.Recent, null), panel.FocusedTarget);
        var accept = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ConfirmAccept);
        Assert.AreEqual(PanelActionKind.ClearRecent, Click(panel, accept.HitBounds).Action?.Kind);
        Assert.IsNull(panel.Confirmation);
    }

    [TestMethod]
    public void MissingRecentAppHostIsOfferedForRemovalInline()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var missing = state.RecentAppHosts[1];

        panel.ConfirmRemoveMissing(missing);

        Assert.IsTrue(panel.IsRecentExpanded);
        Assert.AreEqual(PanelConfirmKind.RemoveMissing, panel.Confirmation);
        Assert.Contains(text => text.Text == missing.Id.AppHostPath, panel.Scene.Commands.OfType<TextCommand>());
        var action = Click(panel, Target(panel, PanelTargetKind.ConfirmAccept, missing).HitBounds).Action;
        Assert.AreEqual(PanelActionKind.RemoveRecent, action?.Kind);
        Assert.AreEqual(missing, action?.Host);
        Assert.IsTrue(action?.Recent);
    }

    [TestMethod]
    public void SettingsViewShowsTogglesAndReturnsTheirNewValues()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        Assert.AreEqual(PanelActionKind.Settings, Click(panel, panel.Scene.Targets.Single(t => t.Kind == PanelTargetKind.Settings).HitBounds).Action?.Kind);
        Assert.IsFalse(panel.IsSettingsOpen);

        panel.ShowSettings(new(new TrayStartupState(false, true, null), null, Preview: false));

        Assert.IsTrue(panel.IsSettingsOpen);
        Assert.DoesNotContain(target => target.Kind == PanelTargetKind.Row, panel.Scene.Targets);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.Back, PanelSection.None, null), panel.FocusedTarget);
        var launch = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.LaunchAtSignIn);
        Assert.AreEqual(TraySettingsText.PanelStartupOption, launch.AccessibleName);
        Assert.AreEqual(PanelAccessibleRole.Switch, launch.Role);
        Assert.IsFalse(launch.Checked);
        var setLaunch = Click(panel, launch.HitBounds).Action;
        Assert.AreEqual(PanelActionKind.SetLaunchAtSignIn, setLaunch?.Kind);
        Assert.IsTrue(setLaunch?.Enabled);
        var texts = panel.Scene.Commands.OfType<TextCommand>().Select(text => text.Text).ToList();
        Assert.Contains(TraySettingsText.GetAboutDescription(preview: false), texts);
        Assert.Contains(text => text.StartsWith("Version: ", StringComparison.Ordinal), texts);

        panel.UpdateSettings(new(new TrayStartupState(true, true, null), null, Preview: false));
        Assert.IsTrue(panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.LaunchAtSignIn).Checked);
    }

    [TestMethod]
    public void LaunchAtSignInCannotBeTurnedOnWithoutAStableInstallation()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        panel.ShowSettings(new(new TrayStartupState(false, false, null), null, Preview: false));

        var launch = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.LaunchAtSignIn);

        Assert.IsFalse(launch.Enabled);
        Assert.IsNull(Click(panel, launch.HitBounds).Action);
        Assert.Contains(text => text.Text == TraySettingsText.StableNativeInstallationRequired, panel.Scene.Commands.OfType<TextCommand>());
    }

    [TestMethod]
    public void SettingsErrorsAreShownUnderTheToggle()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        panel.ShowSettings(new(null, "Could not read launch at sign-in: denied", Preview: false));

        var launch = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.LaunchAtSignIn);

        Assert.IsFalse(launch.Enabled);
        Assert.Contains(text => text.Text == "Could not read launch at sign-in: denied" && text.Color == TrayPanelPalette.Light.Danger,
            panel.Scene.Commands.OfType<TextCommand>());
    }

    [TestMethod]
    public void BackAndEscapeLeaveSettingsAndRestoreTheList()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 400 };
        panel.Scroll(-120);
        var scroll = panel.ScrollOffset;
        panel.ShowSettings(new(new TrayStartupState(false, true, null), null, Preview: false));
        Assert.AreEqual(0, panel.ScrollOffset);

        var escape = panel.Key(PanelKey.Escape);

        Assert.IsNull(escape.Action);
        Assert.IsFalse(panel.IsSettingsOpen);
        Assert.AreEqual(scroll, panel.ScrollOffset);
        Assert.AreEqual(new PanelTargetKey(PanelTargetKind.Settings, PanelSection.None, null), panel.FocusedTarget);

        panel.ShowSettings(new(new TrayStartupState(false, true, null), null, Preview: false));
        Assert.IsNull(Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Back).HitBounds).Action);
        Assert.IsFalse(panel.IsSettingsOpen);
    }

    [TestMethod]
    public void ResetLeavesConfirmationsAndSettings()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        Click(panel, Target(panel, PanelTargetKind.Stop, state.AppHosts[0]).HitBounds);
        panel.Reset();
        Assert.IsNull(panel.Confirmation);

        panel.ShowSettings(new(null, null, Preview: false));
        panel.Reset();
        Assert.IsFalse(panel.IsSettingsOpen);

        Click(panel, Target(panel, PanelTargetKind.More, state.AppHosts[0]).HitBounds);
        panel.Reset();
        Assert.IsNull(panel.ActionsRow);
    }

    [TestMethod]
    public void ToggleGlyphStaysInsideItsBox()
    {
        foreach (var on in new[] { true, false })
        {
            var commands = new List<PanelCommand>();
            var box = new PanelRect(10, 20, 32, 18);
            TrayPanelGlyphs.AddToggle(commands, on, enabled: true, box, TrayPanelPalette.Light);

            AssertEx.All(commands, command => Assert.IsTrue(box.Inset(-0.5, -0.5).Contains(GetBounds(command)), $"{command}"));
        }
    }

    [TestMethod]
    public void FocusOnARemovedRowIsForgotten()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        panel.Key(PanelKey.Down);
        Assert.IsNotNull(panel.FocusedTarget);

        panel.Update(TrayPanelSamples.Connecting());
        _ = panel.Scene;

        Assert.IsNull(panel.FocusedTarget);
    }

    [TestMethod]
    public void ResetClearsInteractionState()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 400 };
        panel.Key(PanelKey.End);
        panel.Scroll(-50);

        panel.Reset();

        Assert.IsNull(panel.FocusedTarget);
        Assert.AreEqual(0, panel.ScrollOffset);
    }

    [TestMethod]
    [DataRow((int)DiscoveryState.Connecting, "Connecting…")]
    [DataRow((int)DiscoveryState.Disconnected, "Reconnecting…")]
    [DataRow((int)DiscoveryState.Incompatible, "Incompatible CLI")]
    [DataRow((int)DiscoveryState.LimitExceeded, "Discovery limit exceeded")]
    public void HeaderStatusReportsDiscoveryProblems(int discovery, string expected)
    {
        var (text, _) = TrayPanelPresentation.GetHeaderStatus(new((DiscoveryState)discovery, [], ""), TrayPanelPalette.Light);

        Assert.AreEqual(expected, text);
    }

    [TestMethod]
    public void HeaderStatusSummarizesRunningAndAttention()
    {
        Assert.AreEqual("3 running · 1 needs attention", TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Typical(), TrayPanelPalette.Light).Text);
        Assert.AreEqual("No AppHosts running", TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Empty(), TrayPanelPalette.Light).Text);
        Assert.AreEqual("3 running · 1 starting · 2 need attention",
            TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Errors(), TrayPanelPalette.Light).Text);
    }

    [TestMethod]
    public void HeaderStatusUsesNeutralDotWhenNoAppHostsAreRunning()
    {
        var healthy = new TrayViewState(DiscoveryState.Live,
            [TrayPanelSamples.Running("/Users/dev/src/eShop/src/eShop.AppHost/eShop.AppHost.csproj", 48213)], "1 AppHost");

        Assert.AreEqual(TrayPanelPalette.Light.Neutral,
            TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Empty(), TrayPanelPalette.Light).Dot);
        Assert.AreEqual(TrayPanelPalette.Light.Success,
            TrayPanelPresentation.GetHeaderStatus(healthy, TrayPanelPalette.Light).Dot);
    }

    [TestMethod]
    public void HeaderStatusUsesWarningDotWhileAppHostIsStarting()
    {
        var state = new TrayViewState(DiscoveryState.Live,
            [TrayPanelSamples.Offline("/src/A/A.cs", starting: true)], "Starting 1 AppHost...");
        var pendingStart = TrayPanelSamples.Empty() with
        {
            Status = "Starting 1 AppHost...",
            HasActiveAppHosts = true,
            StartingAppHostCount = 1
        };

        Assert.AreEqual(TrayPanelPalette.Light.Warning, TrayPanelPresentation.GetHeaderStatus(state, TrayPanelPalette.Light).Dot);
        Assert.AreEqual(("Starting 1 AppHost...", TrayPanelPalette.Light.Warning),
            TrayPanelPresentation.GetHeaderStatus(pendingStart, TrayPanelPalette.Light));
    }

    [TestMethod]
    public void HeaderStatusShowsHiddenStartsWhenAnErrorTakesPrecedence()
    {
        var state = TrayPanelSamples.Empty() with
        {
            Status = "Unable to save AppHost history.",
            Notice = "Unable to save AppHost history.",
            HasActiveAppHosts = true,
            StartingAppHostCount = 2
        };

        Assert.AreEqual(("Starting 2 AppHosts...", TrayPanelPalette.Light.Warning),
            TrayPanelPresentation.GetHeaderStatus(state, TrayPanelPalette.Light));
    }

    [TestMethod]
    public void RowDetailShowsStatusLocationAndPidOnlyForDuplicateNames()
    {
        var host = TrayPanelSamples.Running("/Users/dev/src/eShop/src/eShop.AppHost/eShop.AppHost.csproj", 48213, AppHostHealth.Warning);
        // The location uses the platform's separator: "src/eShop.AppHost", or "src\eShop.AppHost" on Windows.
        var location = Path.Combine("src", "eShop.AppHost");

        Assert.AreEqual($"Needs attention · {location}", TrayPanelPresentation.GetRowDetail(host, live: true, showPid: false).Text);
        Assert.AreEqual($"Needs attention · {location} · PID 48213", TrayPanelPresentation.GetRowDetail(host, live: true, showPid: true).Text);
        Assert.AreEqual($"Status unavailable · {location}", TrayPanelPresentation.GetRowDetail(host, live: false, showPid: false).Text);
        Assert.AreEqual<(string, Range?)>(("Boom.", null), TrayPanelPresentation.GetRowDetail(host with { Error = "Boom." }, live: true, showPid: false));
        Assert.AreEqual($"No resources · {location}",
            TrayPanelPresentation.GetRowDetail(host with { Health = AppHostHealth.NoResources }, live: true, showPid: false).Text);

        var scene = new TrayPanel(TrayPanelSamples.Errors(), TrayPanelPalette.Light).Scene;
        Assert.Contains(text => text.Text.StartsWith("Unhealthy · ", StringComparison.Ordinal)
            && text.Text.EndsWith(" · PID 48213", StringComparison.Ordinal), scene.Commands.OfType<TextCommand>());
    }

    [TestMethod]
    public void RowDetailShortensWidePathWithoutLosingStatusPidOrSplittingTextElements()
    {
        var parent = new string('\u9577', 18);
        const string Folder = "\u91CD\u91CD\u5C3E\U0001F680e\u0301";
        var path = $"/Users/dev/{parent}/{Folder}/apphost.cs";
        var first = TrayPanelSamples.Running(path, 48213, AppHostHealth.Warning);
        var second = TrayPanelSamples.Running(path, 48214, AppHostHealth.Warning);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], "2 AppHosts"), TrayPanelPalette.Light);
        var full = $"Needs attention · {Path.Combine(parent, Folder)} · PID 48213";
        var detail = Assert.ContainsSingle(text => text.Text == full, panel.Scene.Commands.OfType<TextCommand>());
        var expected = "Needs attention · \u9577\u2026\u5C3E\U0001F680e\u0301 · PID 48213";

        Assert.AreEqual(expected, detail.FitMiddle(Measure(expected), Measure));
        Assert.AreEqual(full, detail.FitMiddle(Measure(full), Measure));
        Assert.AreEqual($"{first.DisplayName}, {full}", Target(panel, PanelTargetKind.Row, first).AccessibleName);

        static double Measure(string value) => value.Sum(character => character is >= '\u4E00' and <= '\u9FFF' ? 12 : 6);
    }

    [TestMethod]
    public void HeaderDotShowsTheWorstAppHostState()
    {
        var palette = TrayPanelPalette.Light;

        Assert.AreEqual(palette.Warning, TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Typical(), palette).Dot);
        Assert.AreEqual(palette.Danger, TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Errors(), palette).Dot);
        Assert.AreEqual(palette.Neutral, TrayPanelPresentation.GetHeaderStatus(TrayPanelSamples.Empty(), palette).Dot);
    }

    [TestMethod]
    [DataRow(true, false, false, (int)AppHostHealth.Healthy, (int)PanelStatusGlyph.Healthy)]
    [DataRow(true, false, false, (int)AppHostHealth.Warning, (int)PanelStatusGlyph.Warning)]
    [DataRow(true, false, false, (int)AppHostHealth.Unhealthy, (int)PanelStatusGlyph.Unhealthy)]
    [DataRow(true, false, false, (int)AppHostHealth.Unknown, (int)PanelStatusGlyph.Unknown)]
    [DataRow(true, false, false, (int)AppHostHealth.NoResources, (int)PanelStatusGlyph.Unknown)]
    [DataRow(false, false, false, (int)AppHostHealth.Healthy, (int)PanelStatusGlyph.Unknown)]
    [DataRow(true, true, false, (int)AppHostHealth.Healthy, (int)PanelStatusGlyph.Busy)]
    [DataRow(true, false, true, (int)AppHostHealth.Healthy, (int)PanelStatusGlyph.Warning)]
    public void StatusGlyphFollowsHealthAndActivity(bool live, bool stopping, bool error, int health, int expected)
    {
        var host = TrayPanelSamples.Running("/src/A/A.AppHost.csproj", 1, (AppHostHealth)health, stopping: stopping, error: error ? "Failed." : null);

        Assert.AreEqual((PanelStatusGlyph)expected, TrayPanelPresentation.GetStatusGlyph(host, live));
    }

    [TestMethod]
    public void OfflineRowsUseStoppedOrBusyGlyphs()
    {
        Assert.AreEqual(PanelStatusGlyph.Stopped, TrayPanelPresentation.GetStatusGlyph(TrayPanelSamples.Offline("/src/A/A.cs"), live: true));
        Assert.AreEqual(PanelStatusGlyph.Busy, TrayPanelPresentation.GetStatusGlyph(TrayPanelSamples.Offline("/src/A/A.cs", starting: true), live: true));
        Assert.AreEqual(PanelStatusGlyph.Warning, TrayPanelPresentation.GetStatusGlyph(TrayPanelSamples.Offline("/src/A/A.cs", error: "No."), live: true));
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void EverySingleLineTextStartsOnAColumnAndSitsOnItsLine(string name)
    {
        var scene = CreatePanel(name, TrayPanelPalette.Light).Scene;
        double[] columns = [TrayPanelLayout.EdgeMargin, TrayPanelLayout.TextLeft, TrayPanelLayout.NestedTextLeft];
        foreach (var text in scene.Commands.OfType<TextCommand>().Where(text => text.MaxLines == 1))
        {
            // Leading text starts on a column, except the header status, which follows the
            // title on its baseline.
            if (text.Alignment == PanelTextAlignment.Leading && text.ExplicitBaseline is null)
            {
                Assert.IsTrue(columns.Contains(text.Bounds.X), $"{name}: \"{text.Text}\" starts at {text.Bounds.X}, not on a column");
            }
            // Its capitals are centered on the line it belongs to, or it shares that line's baseline.
            var capMiddle = text.Baseline - PanelFonts.CapHeight(text.Font) / 2;
            var lines = scene.Guides.Where(guide => guide.Bounds.Contains(text.Bounds.CenterX, text.Bounds.CenterY)).ToList();
            Assert.IsTrue(lines.Any(guide => guide.Kind == PanelGuideKind.Center && Math.Abs(guide.Position - capMiddle) < 0.01
                    || guide.Kind == PanelGuideKind.Baseline && Math.Abs(guide.Position - text.Baseline) < 0.01),
                $"{name}: \"{text.Text}\" has its capitals centered at {capMiddle:F2}, on none of the lines {string.Join(", ", lines.Where(l => l.Kind != PanelGuideKind.Column).Select(l => $"{l.Label} {l.Position}"))}");
        }
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void IconButtonsAndGlyphsSitOnTheLeadingAndTrailingColumns(string name)
    {
        var scene = CreatePanel(name, TrayPanelPalette.Dark).Scene;
        // Trailing buttons are 24 DIPs wide with a 2-DIP gap: centers at 330, 304 and 278.
        double[] trailing = [TrayPanelLayout.TrailingCenter, TrayPanelLayout.TrailingCenter - 26, TrayPanelLayout.TrailingCenter - 52];
        var centers = scene.Guides.Where(guide => guide.Kind == PanelGuideKind.Center).ToList();
        foreach (var button in scene.Targets.Where(target => target.Kind is PanelTargetKind.Dashboard or PanelTargetKind.Stop
            or PanelTargetKind.Start or PanelTargetKind.More or PanelTargetKind.Settings or PanelTargetKind.Documentation
            or PanelTargetKind.Quit or PanelTargetKind.Back).Where(target => !target.HitBounds.IsEmpty))
        {
            Assert.AreEqual(TrayPanelLayout.ButtonSize, button.Bounds.Width);
            if (button.Kind == PanelTargetKind.Back)
            {
                Assert.AreEqual(TrayPanelLayout.LeadingCenter, button.Bounds.CenterX);
            }
            else
            {
                Assert.Contains(button.Bounds.CenterX, trailing);
            }
            Assert.IsTrue(centers.Any(guide => guide.Bounds.Contains(button.Bounds.CenterX, button.Bounds.CenterY) && guide.Position == button.Bounds.CenterY),
                $"{name}: {button.Key} is centered at y {button.Bounds.CenterY}, on no line");
        }
        foreach (var box in scene.Guides.Where(guide => guide.Kind == PanelGuideKind.Box))
        {
            if (box.Label is "footer icon" or "row button icon" or "recent chevron")
            {
                Assert.Contains(box.Bounds.CenterX, trailing);
            }
            else if (box.Label == "open-in app icon")
            {
                // Nested applications draw their own icon on the text column; the guide must be where it is drawn.
                Assert.Contains(icon => icon.Bounds == box.Bounds, scene.Commands.OfType<AppIconCommand>());
                Assert.AreEqual(TrayPanelLayout.TextLeft, box.Bounds.X);
            }
            else if (box.Label != "empty art")
            {
                Assert.AreEqual(TrayPanelLayout.LeadingCenter, box.Bounds.CenterX);
            }
        }
        // Row highlights and cards share the row inset on both sides.
        AssertEx.All(scene.Targets.Where(target => target.Kind is PanelTargetKind.Row or PanelTargetKind.LaunchAtSignIn),
            row => Assert.IsTrue(row.Bounds.X == TrayPanelLayout.RowInset && row.Bounds.Right == TrayPanelLayout.Width - TrayPanelLayout.RowInset, $"{name}: {row.Key} at {row.Bounds}"));
    }

    [TestMethod]
    public void OpenInApplicationGuidesSitOnTheirDrawnIcons()
    {
        var scene = CreatePanel("actions-open-in", TrayPanelPalette.Light).Scene;
        var icons = scene.Commands.OfType<AppIconCommand>().Select(icon => icon.Bounds).ToList();
        var guides = scene.Guides.Where(guide => guide.Label == "open-in app icon").Select(guide => guide.Bounds).ToList();

        Assert.IsNotEmpty(icons);
        Assert.AreSequenceEqual(icons, guides);
        AssertEx.All(scene.Guides.Where(guide => guide.Label == "action icon"), guide => Assert.AreEqual(TrayPanelLayout.LeadingCenter, guide.Bounds.CenterX));
    }

    [TestMethod]
    public void LogoTitleAndStatusShareTheHeaderLine()
    {
        var scene = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light).Scene;
        var logo = scene.Commands.OfType<LogoCommand>().Single();
        var title = scene.Commands.OfType<TextCommand>().Single(text => text.Text == "Aspire");
        var status = scene.Commands.OfType<TextCommand>().Single(text => text.ExplicitBaseline is not null);
        var dot = scene.Commands.OfType<FillPathCommand>().Single(fill => fill.Path.GetControlBounds() is { Width: 8, Height: 8 } bounds
            && bounds.CenterY < TrayPanelLayout.HeaderHeight);

        // The logo and the title's capitals are centered on the bar, like the footer's icons.
        Assert.AreEqual(TrayPanelLayout.HeaderHeight / 2, logo.Bounds.CenterY);
        Assert.AreEqual(TrayPanelLayout.HeaderHeight / 2, title.Baseline - PanelFonts.CapHeight(PanelFontRole.Title) / 2);
        Assert.AreEqual(TrayPanelLayout.LeadingCenter, logo.Bounds.CenterX);
        Assert.AreEqual(TrayPanelLayout.TextLeft, title.Bounds.X);
        // The smaller status shares the title's baseline, and the dot is centered on its capitals.
        Assert.AreEqual(title.Baseline, status.Baseline);
        Assert.AreEqual(Math.Round(status.Baseline - PanelFonts.CapHeight(PanelFontRole.Body) / 2, 3), Math.Round(dot.Path.GetControlBounds().CenterY, 3));
        Assert.AreEqual(TrayPanelLayout.Width - TrayPanelLayout.EdgeMargin, status.Bounds.Right);
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void HeaderIsAOneLineBarMatchingTheFooter(string name)
    {
        foreach (var palette in new[] { TrayPanelPalette.Light, TrayPanelPalette.Dark,
            TrayPanelPalette.FromSystemColors(new(0, 0, 0), new(255, 255, 255), new(26, 235, 255), new(63, 242, 63)) })
        {
            var panel = CreatePanel(name, palette);
            var scene = panel.Scene;
            var gutters = scene.Commands.OfType<FillPathCommand>().Where(fill => fill.Color == palette.Gutter)
                .Select(fill => fill.Path.GetControlBounds()).ToList();

#pragma warning disable MSTEST0032 // Both are constants; this guards the layout invariant against future edits.
            Assert.AreEqual(TrayPanelLayout.FooterHeight, TrayPanelLayout.HeaderHeight);
#pragma warning restore MSTEST0032
            // Rounded corners come from arc math, so compare with a tolerance.
            static bool Near(PanelRect a, PanelRect b)
                => Math.Abs(a.X - b.X) < 1e-9 && Math.Abs(a.Y - b.Y) < 1e-9 && Math.Abs(a.Right - b.Right) < 1e-9 && Math.Abs(a.Bottom - b.Bottom) < 1e-9;
            Assert.Contains(bounds => Near(bounds, new(0, 0, TrayPanelLayout.Width, TrayPanelLayout.HeaderHeight)), gutters);
            Assert.Contains(bounds => Near(bounds, new(0, scene.Height - TrayPanelLayout.FooterHeight, TrayPanelLayout.Width, TrayPanelLayout.FooterHeight)), gutters);
            var separators = scene.Commands.OfType<FillPathCommand>().Where(fill => fill.Color == palette.Separator)
                .Select(fill => fill.Path.GetControlBounds()).ToList();
            Assert.Contains(new PanelRect(0, TrayPanelLayout.HeaderHeight - 1, TrayPanelLayout.Width, 1), separators);
            Assert.Contains(new PanelRect(0, scene.Height - TrayPanelLayout.FooterHeight, TrayPanelLayout.Width, 1), separators);

            // Everything in the header is centered on one line, like the footer's buttons.
            var middle = TrayPanelLayout.HeaderHeight / 2;
            var header = scene.Commands.OfType<TextCommand>().Where(text => text.Bounds.Bottom <= TrayPanelLayout.HeaderHeight).ToList();
            Assert.IsNotEmpty(header);
            AssertEx.All(header, text => Assert.AreEqual(middle, text.Bounds.CenterY));
            AssertEx.All(scene.Commands.OfType<LogoCommand>(), logo => Assert.AreEqual(new PanelRect(20, middle - 10, 20, 20), logo.Bounds));
            AssertEx.All(scene.Targets.Where(target => target.Kind == PanelTargetKind.Back),
                back => Assert.AreEqual(middle, back.Bounds.CenterY));
            AssertEx.All(scene.Targets.TakeLast(3), button => Assert.AreEqual(scene.Height - TrayPanelLayout.FooterHeight / 2, button.Bounds.CenterY));
        }
    }

    [TestMethod]
    public void HeaderReadsTitleThenStatusOnOneLine()
    {
        var state = TrayPanelSamples.Typical();
        var scene = new TrayPanel(state, TrayPanelPalette.Light).Scene;
        var title = scene.Accessibility.Single(element => element.Key.Label == "header.title");
        var status = scene.Accessibility.Single(element => element.Key.Label == "header.status");

        Assert.AreEqual("Aspire", title.Name);
        Assert.AreEqual(TrayPanelPresentation.GetHeaderStatus(state, TrayPanelPalette.Light).Text, status.Name);
        Assert.AreEqual(title.Bounds.CenterY, status.Bounds.CenterY);
        Assert.IsTrue(title.Bounds.Right < status.Bounds.X);
    }

    [TestMethod]
    public void NoticeShowsABannerAndPushesTheListDown()
    {
        var withNotice = new TrayPanel(TrayPanelSamples.Errors(), TrayPanelPalette.Light);
        var without = new TrayPanel(TrayPanelSamples.Errors() with { Notice = null }, TrayPanelPalette.Light);

        Assert.Contains(text => text.Text.StartsWith("Unable to save", StringComparison.Ordinal), withNotice.Scene.Commands.OfType<TextCommand>());
        Assert.IsTrue(withNotice.Viewport.Y > without.Viewport.Y);
        Assert.AreEqual(TrayPanelLayout.HeaderHeight, without.Viewport.Y);
    }

    [TestMethod]
    [DataRow((double)160, true)]
    [DataRow((double)138, false)]
    [DataRow((double)116, false)]
    [DataRow((double)100, false)]
    public void ConstrainedHeightPrioritizesListOverNotice(double maxHeight, bool noticeVisible)
    {
        var state = TrayPanelSamples.Errors() with
        {
            Notice = "A sufficiently long notice that normally wraps to multiple lines."
        };
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = maxHeight };
        var scene = panel.Scene;
        var footerTop = scene.Height - TrayPanelLayout.FooterHeight;
        var notice = scene.Accessibility.SingleOrDefault(element => element.Key.Label == "notice");

        Assert.AreEqual(maxHeight, scene.Height);
        Assert.AreEqual(noticeVisible, notice is not null);
        if (notice is not null)
        {
            Assert.IsTrue(notice.Bounds.Bottom <= footerTop);
            var noticeText = scene.Commands.OfType<TextCommand>().Single(text => text.Text == state.Notice);
            Assert.AreEqual(1, noticeText.MaxLines);
            Assert.IsTrue(noticeText.Bounds.Bottom <= footerTop);
        }
    }

    [TestMethod]
    [DataRow((double)0, (double)90)]
    [DataRow((double)-60, (double)300)]
    [DataRow((double)45, (double)-200)]
    [DataRow((double)0, (double)360)]
    public void ArcsUseSegmentsOfAtMostNinetyDegreesThatStayOnTheCircle(double start, double sweep)
    {
        var path = new PanelPath().Arc(10, 20, 5, start, sweep);
        var cubics = path.Segments.Where(segment => segment.Verb == PanelPathVerb.CubicTo).ToList();

        Assert.AreEqual((int)Math.Ceiling(Math.Abs(sweep) / 90), cubics.Count);
        foreach (var cubic in cubics)
        {
            Assert.AreEqual(5d, Math.Round(Math.Sqrt(Math.Pow(cubic.X3 - 10, 2) + Math.Pow(cubic.Y3 - 20, 2)), 6));
            // The curve midpoint of a 4/3 tan(φ/4) approximation is within 0.03% of the radius.
            var mid = Midpoint(path.Segments[path.Segments.ToList().IndexOf(cubic) - 1], cubic);
            Assert.AreEqual(5d, Math.Round(Math.Sqrt(Math.Pow(mid.X - 10, 2) + Math.Pow(mid.Y - 20, 2)), 2));
        }
        var end = (start + sweep) * Math.PI / 180;
        Assert.AreEqual(Math.Round(10 + 5 * Math.Cos(end), 6), Math.Round(cubics[^1].X3, 6));
        Assert.AreEqual(Math.Round(20 + 5 * Math.Sin(end), 6), Math.Round(cubics[^1].Y3, 6));
    }

    [TestMethod]
    public void QuarterArcControlPointsMatchTheStandardKappa()
    {
        var cubic = new PanelPath().Arc(0, 0, 1, 0, 90).Segments[1];

        Assert.AreEqual(Math.Round(PanelPath.QuarterArcKappa, 6), Math.Round(cubic.Y1, 6));
        Assert.AreEqual(Math.Round(PanelPath.QuarterArcKappa, 6), Math.Round(cubic.X2, 6));
    }

    [TestMethod]
    public void RoundedRectStaysInsideItsBounds()
    {
        var rect = new PanelRect(8, 10, 100, 40);
        var path = PanelPath.RoundedRect(rect, 6);

        Assert.AreEqual(rect, path.GetControlBounds());
        Assert.AreEqual(PanelPathVerb.Close, path.Segments[^1].Verb);
    }

    [TestMethod]
    [DataRow((int)PanelStatusGlyph.Healthy)]
    [DataRow((int)PanelStatusGlyph.Warning)]
    [DataRow((int)PanelStatusGlyph.Unhealthy)]
    [DataRow((int)PanelStatusGlyph.Unknown)]
    [DataRow((int)PanelStatusGlyph.Stopped)]
    [DataRow((int)PanelStatusGlyph.Busy)]
    public void StatusGlyphsStayInsideTheirBox(int value)
    {
        var glyph = (PanelStatusGlyph)value;
        var commands = new List<PanelCommand>();
        var box = new PanelRect(40, 60, 20, 20);
        TrayPanelGlyphs.AddStatus(commands, glyph, box, TrayPanelPalette.Light);

        Assert.IsNotEmpty(commands);
        AssertEx.All(commands, command => Assert.IsTrue(box.Contains(GetBounds(command)), $"{glyph}: {GetBounds(command)}"));
    }

    [TestMethod]
    [DataRow((int)PanelIcon.ExternalLink)]
    [DataRow((int)PanelIcon.Stop)]
    [DataRow((int)PanelIcon.Play)]
    [DataRow((int)PanelIcon.More)]
    [DataRow((int)PanelIcon.Gear)]
    [DataRow((int)PanelIcon.Power)]
    [DataRow((int)PanelIcon.Globe)]
    [DataRow((int)PanelIcon.ChevronDown)]
    [DataRow((int)PanelIcon.ChevronRight)]
    [DataRow((int)PanelIcon.Alert)]
    [DataRow((int)PanelIcon.Layers)]
    [DataRow((int)PanelIcon.AppWindow)]
    [DataRow((int)PanelIcon.Folder)]
    [DataRow((int)PanelIcon.Copy)]
    [DataRow((int)PanelIcon.Pin)]
    [DataRow((int)PanelIcon.Unpin)]
    [DataRow((int)PanelIcon.Remove)]
    public void IconsStayInsideTheirBox(int value)
    {
        var icon = (PanelIcon)value;
        var commands = new List<PanelCommand>();
        var box = new PanelRect(4, 8, 16, 16);
        TrayPanelGlyphs.AddIcon(commands, icon, box, TrayPanelPalette.Light.TextPrimary);

        Assert.IsNotEmpty(commands);
        AssertEx.All(commands, command => Assert.IsTrue(box.Contains(GetBounds(command)), $"{icon}: {GetBounds(command)}"));
    }

    [TestMethod]
    public void PalettesParseTheSpecifiedColors()
    {
        Assert.AreEqual(new PanelColor(0xF9, 0xF9, 0xFB), TrayPanelPalette.Light.Background);
        Assert.AreEqual(new PanelColor(0x6A, 0x4B, 0xD6), TrayPanelPalette.Light.Accent);
        Assert.AreEqual(new PanelColor(0, 0, 0, 20), TrayPanelPalette.Light.Separator);
        Assert.AreEqual(new PanelColor(0x25, 0x25, 0x29), TrayPanelPalette.Dark.Background);
        Assert.AreEqual(new PanelColor(255, 255, 255, 18), TrayPanelPalette.Dark.Hover);
        Assert.AreEqual("#11223344", PanelColor.FromHex("#11223344").ToHex());
        Assert.AreEqual(new PanelColor(128, 128, 128), new PanelColor(255, 255, 255, 128).Over(new(0, 0, 0)));
    }

    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public void ConfirmationButtonLabelsKeepReadableContrast(string name)
    {
        var palette = name == "dark" ? TrayPanelPalette.Dark : TrayPanelPalette.Light;
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, palette);
        Click(panel, panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).HitBounds);
        var accept = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ConfirmAccept);
        var label = Assert.ContainsSingle(text => text.Bounds == accept.Bounds, panel.Scene.Commands.OfType<TextCommand>());
        var fill = panel.Scene.Commands.OfType<FillPathCommand>().Last(fill => fill.Path.GetControlBounds().Contains(accept.Bounds.CenterX, accept.Bounds.CenterY)
            && fill.Path.GetControlBounds().Width <= accept.Bounds.Width + 1);

        // 12 px labels need 4.5:1 (WCAG AA), also against the darkened hover and pressed fills.
        Assert.AreEqual(palette.DangerFill, fill.Color);
        Assert.IsTrue(TrayPanelPalette.ContrastRatio(label.Color, fill.Color) >= 4.5, $"{name}: {TrayPanelPalette.ContrastRatio(label.Color, fill.Color):F2}:1");
        Assert.IsTrue(TrayPanelPalette.ContrastRatio(palette.OnColor, PanelColor.FromRgba(0, 0, 0, 0.22).Over(palette.DangerFill)) >= 4.5);
    }

    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public void SmallTextKeepsContrastOnEveryListBackground(string name)
    {
        // Section labels (TextTertiary), subtitles (TextSecondary) and error lines (Danger) are
        // 11 and 12 px, so they need 4.5:1 on the panel background and on the hover and pressed
        // tints drawn over it; the unhealthy disc is filled so its white cross keeps 4.5:1 too.
        var palette = name == "dark" ? TrayPanelPalette.Dark : TrayPanelPalette.Light;
        var backgrounds = new[] { palette.Background, palette.Hover.Over(palette.Background), palette.Pressed.Over(palette.Background) };

        foreach (var text in new[] { palette.TextSecondary, palette.TextTertiary, palette.Danger })
        {
            AssertEx.All(backgrounds, background => Assert.IsTrue(TrayPanelPalette.ContrastRatio(text, background) >= 4.5,
                $"{name}: {text.ToHex()} on {background.ToHex()} is {TrayPanelPalette.ContrastRatio(text, background):F2}:1"));
        }
        Assert.IsTrue(TrayPanelPalette.ContrastRatio(palette.OnColor, palette.DangerFill) >= 4.5);
        var commands = new List<PanelCommand>();
        TrayPanelGlyphs.AddStatus(commands, PanelStatusGlyph.Unhealthy, new(0, 0, 20, 20), palette);
        Assert.AreEqual(palette.DangerFill, commands.OfType<FillPathCommand>().First().Color);
    }

    public static IEnumerable<string> ContrastPaletteNames =>
    [
        "light", "dark", "light-contrast", "dark-contrast", "hc-black", "hc-white", "hc-aquatic", "hc-desert", "hc-low-gray"];

    /// <summary>
    /// Palettes to check status marks in. The high-contrast ones use the Windows 11 contrast
    /// themes' window, window text, highlight and gray text colors, plus a theme whose gray text
    /// is too close to its window color for the window color alone to work as a mark.
    /// </summary>
    private static TrayPanelPalette ContrastPalette(string name) => name switch
    {
        "light" => TrayPanelPalette.Light,
        "dark" => TrayPanelPalette.Dark,
        "light-contrast" => TrayPanelPalette.Light.WithIncreasedContrast(),
        "dark-contrast" => TrayPanelPalette.Dark.WithIncreasedContrast(),
        "hc-black" => TrayPanelPalette.FromSystemColors(new(0, 0, 0), new(255, 255, 255), new(26, 235, 255), new(63, 242, 63)),
        "hc-white" => TrayPanelPalette.FromSystemColors(new(255, 255, 255), new(0, 0, 0), new(55, 0, 110), new(96, 0, 0)),
        "hc-aquatic" => TrayPanelPalette.FromSystemColors(new(32, 32, 32), new(255, 255, 255), new(142, 227, 240), new(167, 167, 167)),
        "hc-desert" => TrayPanelPalette.FromSystemColors(new(255, 250, 239), new(61, 61, 61), new(144, 57, 4), new(103, 103, 103)),
        _ => TrayPanelPalette.FromSystemColors(new(0, 0, 0), new(255, 255, 255), new(26, 235, 255), new(40, 40, 40))
    };

    [TestMethod]
    [DynamicData(nameof(ContrastPaletteNames))]
    public void StatusMarksKeepThreeToOneAgainstTheirDisc(string name)
    {
        // The check, "!", cross and "?" are what tell the states apart without color, so each
        // needs 3:1 against its disc (WCAG 1.4.11, non-text contrast).
        var palette = ContrastPalette(name);
        foreach (var (glyph, disc, mark) in new[]
        {
            (PanelStatusGlyph.Healthy, palette.Success, palette.SuccessMark),
            (PanelStatusGlyph.Warning, palette.Warning, palette.WarningMark),
            (PanelStatusGlyph.Unhealthy, palette.DangerFill, palette.DangerMark),
            (PanelStatusGlyph.Unknown, palette.Neutral, palette.NeutralMark)
        })
        {
            var ratio = TrayPanelPalette.ContrastRatio(mark, disc);
            Assert.IsTrue(ratio >= TrayPanelPalette.MinimumMarkContrast, $"{name} {glyph}: {mark.ToHex()} on {disc.ToHex()} is {ratio:F2}:1");

            // The glyph draws exactly those colors: the disc first, then only the mark.
            var commands = new List<PanelCommand>();
            TrayPanelGlyphs.AddStatus(commands, glyph, new(0, 0, 20, 20), palette);
            Assert.AreEqual(disc, Assert.IsExactInstanceOfType<FillPathCommand>(commands[0]).Color);
            AssertEx.All(commands.Skip(1), command => Assert.AreEqual(mark, command switch
            {
                FillPathCommand fill => fill.Color,
                StrokePathCommand stroke => stroke.Color,
                _ => throw new InvalidOperationException()
            }));
        }
    }

    [TestMethod]
    public void StatusMarksStayWhiteWhereWhitePassesAndDarkenOnlyWhereItFails()
    {
        var white = PanelColor.FromHex("#FFFFFF");
        var dark = PanelColor.FromHex("#1C1C1E");

        Assert.AreSequenceEqual([white, dark, white, white], Marks(TrayPanelPalette.Light));
        Assert.AreSequenceEqual([dark, dark, white, white], Marks(TrayPanelPalette.Dark));
        // The switch knob and the danger button keep their white label color.
        Assert.AreEqual(white, TrayPanelPalette.Light.OnColor);
        Assert.AreEqual(white, TrayPanelPalette.Dark.OnColor);

        static PanelColor[] Marks(TrayPanelPalette palette)
            => [palette.SuccessMark, palette.WarningMark, palette.DangerMark, palette.NeutralMark];
    }

    [TestMethod]
    public void HighContrastPaletteUsesSystemColors()
    {
        var palette = TrayPanelPalette.FromSystemColors(new(0, 0, 0), new(255, 255, 255), new(26, 235, 255), new(63, 242, 63));
        var scene = new TrayPanel(TrayPanelSamples.Errors(), palette).Scene;

        Assert.IsTrue(palette.IsHighContrast);
        Assert.AreEqual(new PanelColor(255, 255, 255), palette.TextSecondary);
        AssertEx.All(scene.Commands.OfType<TextCommand>().Where(text => text.Color != palette.Accent),
            text => Assert.AreEqual(new PanelColor(255, 255, 255), text.Color));
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void SvgRendererProducesWellFormedDocuments(string name)
    {
        var svg = TrayPanelSvgRenderer.Render(CreatePanel(name, TrayPanelPalette.Dark).Scene);
        var document = XDocument.Parse(svg);

        Assert.AreEqual("svg", document.Root!.Name.LocalName);
        Assert.Contains(element => element.Name.LocalName == "text", document.Descendants());
    }

    /// <summary>
    /// Writes preview images of each state to ASPIRE_TRAY_PANEL_PREVIEW_DIR, or to the test output
    /// directory, for design review and documentation.
    /// </summary>
    [TestMethod]
    public void WritePreviewImages()
    {
        var directory = Environment.GetEnvironmentVariable("ASPIRE_TRAY_PANEL_PREVIEW_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "TrayPanelPreviews");
        Directory.CreateDirectory(directory);
        var logo = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "aspire.png"));
        var written = new List<string>();
        foreach (var palette in new[] { TrayPanelPalette.Light, TrayPanelPalette.Dark })
        {
            foreach (var name in s_sampleNames)
            {
                var panel = CreatePanel(name, palette, maxHeight: 520);
                switch (name)
                {
                    case "typical":
                        // Show the hover affordance on the second row.
                        var row = panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).ElementAt(1);
                        panel.PointerMoved(row.Bounds.X + 40, row.Bounds.CenterY);
                        break;
                    case "many":
                        panel.Scroll(-140);
                        panel.PointerMoved(200, panel.Viewport.Y + 140);
                        break;
                }
                var path = Path.Combine(directory, $"{name}-{palette.Name}.svg");
                File.WriteAllText(path, TrayPanelSvgRenderer.Render(panel.Scene, logo, margin: 24));
                written.Add(path);
                // The same preview with the alignment grid drawn over it.
                var guides = Path.Combine(directory, $"{name}-{palette.Name}-guides.svg");
                File.WriteAllText(guides, TrayPanelSvgRenderer.Render(panel.Scene, logo, margin: 24, guides: true));
                written.Add(guides);
            }
        }

        AssertEx.All(written, path => Assert.IsTrue(new FileInfo(path).Length > 0));
    }

    [TestMethod]
    [DynamicData(nameof(SampleNames))]
    public void AccessibilityListsEveryTargetOnceInReadingOrder(string name)
    {
        var scene = CreatePanel(name, TrayPanelPalette.Light).Scene;

        Assert.AreSequenceEqual(scene.Targets, scene.Accessibility.Where(element => element.Target is not null).Select(element => element.Target));
        Assert.AreEqual(scene.Accessibility.Count, scene.Accessibility.Select(element => element.Key).Distinct().Count());
        Assert.AreSequenceEqual([PanelTargetKind.Settings, PanelTargetKind.Documentation, PanelTargetKind.Quit],
            scene.Accessibility.TakeLast(3).Select(element => element.Target!.Kind));
        AssertEx.All(scene.Accessibility, element => Assert.IsFalse(string.IsNullOrWhiteSpace(element.Name)));
    }

    [TestMethod]
    public void AccessibilityReadsTheHeaderAndSectionTitlesAsText()
    {
        var state = TrayPanelSamples.Typical();
        var scene = new TrayPanel(state, TrayPanelPalette.Light).Scene;
        var (status, _) = TrayPanelPresentation.GetHeaderStatus(state, TrayPanelPalette.Light);

        Assert.AreSequenceEqual(
            [("Aspire", PanelAccessibleRole.Text), (status, PanelAccessibleRole.Text), ("Running", PanelAccessibleRole.Text)],
            scene.Accessibility.Take(3).Select(element => (element.Name, element.Role)));
        var firstRow = scene.Accessibility[3];
        Assert.AreEqual(PanelTargetKind.Row, firstRow.Target?.Kind);
        Assert.AreEqual(state.AppHosts[0], firstRow.Target?.Host);
        Assert.AreEqual(PanelAccessibleRole.Button, firstRow.Role);
        var recent = scene.Accessibility.Single(element => element.Target?.Kind == PanelTargetKind.ToggleRecent);
        Assert.AreEqual("Show 2 recent AppHosts", recent.Name);
    }

    [TestMethod]
    public void ConfirmationStripReadsItsQuestionBeforeItsControls()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        panel.Invoke(panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).Key);

        var strip = panel.Scene.Accessibility.SkipWhile(element => element.Key.Label != "confirm.question").Take(4).ToList();

        Assert.AreSequenceEqual(
            [
                ("Clear recent AppHosts?", PanelAccessibleRole.Text, (bool?)null),
                ("Pinned AppHosts are kept.", PanelAccessibleRole.Text, null),
                ("Cancel", PanelAccessibleRole.Button, null),
                ("Clear recent AppHosts", PanelAccessibleRole.Button, null)
            ],
            strip.Select(element => (element.Name, element.Role, element.Checked)));
    }

    [TestMethod]
    public void InvokeActivatesLikeAClickAndMovesFocus()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);

        Assert.IsNull(panel.Invoke(panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ClearRecent).Key).Action);
        Assert.AreEqual(PanelConfirmKind.ClearRecent, panel.Confirmation);
        Assert.AreEqual(PanelTargetKind.ConfirmCancel, panel.FocusedTarget?.Kind);

        var accept = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ConfirmAccept).Key;
        var clear = panel.Invoke(accept).Action;
        Assert.AreEqual(PanelActionKind.ClearRecent, clear?.Kind);
        Assert.IsNull(panel.Confirmation);
    }

    [TestMethod]
    public void InvokeIgnoresDisabledAndMissingTargets()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var disabled = Target(panel, PanelTargetKind.Dashboard, state.AppHosts[2]);
        Assert.IsFalse(disabled.Enabled);

        Assert.AreEqual(PanelResponse.None, panel.Invoke(disabled.Key));
        Assert.AreEqual(PanelResponse.None, panel.Invoke(new(PanelTargetKind.Back, PanelSection.None, null)));
        Assert.IsNull(panel.FocusedTarget);
    }

    [TestMethod]
    public void FocusScrollsAnOffscreenElementIntoView()
    {
        var panel = new TrayPanel(TrayPanelSamples.Many(), TrayPanelPalette.Light) { MaxHeight = 400 };
        var last = panel.Scene.Accessibility.Last(element => element.Target?.Kind == PanelTargetKind.Row);
        Assert.IsTrue(last.IsOffscreen);
        var status = panel.Scene.Accessibility.Single(element => element.Key.Label == "header.status");
        Assert.AreEqual(status.Bounds, status.VisibleBounds);

        Assert.IsTrue(panel.Focus(last.Target!.Key).Redraw);

        Assert.AreEqual(last.Target.Key, panel.FocusedTarget);
        Assert.IsTrue(panel.ScrollOffset > 0);
        var visible = panel.Scene.Accessibility.Single(element => element.Key == last.Key);
        Assert.IsFalse(visible.IsOffscreen);
        Assert.AreEqual(visible.Bounds, visible.VisibleBounds);
        Assert.IsTrue(panel.Scene.Accessibility.Single(element => element.Key.Label == "section.running").IsOffscreen);
    }

    [TestMethod]
    public void SettingsSwitchesCarryTheirDescription()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        panel.ShowSettings(new(new TrayStartupState(false, true, null), null, Preview: false));

        var launch = panel.Scene.Accessibility.Single(element => element.Target?.Kind == PanelTargetKind.LaunchAtSignIn);

        Assert.AreEqual(PanelAccessibleRole.Switch, launch.Role);
        Assert.AreEqual(TraySettingsText.PanelStartupOption, launch.Name);
        Assert.AreEqual(TraySettingsText.StartupDescription, launch.Description);
        Assert.IsFalse(launch.Checked);
        Assert.AreSequenceEqual(["Back to AppHosts", TraySettingsText.PanelTitle, "General"],
            panel.Scene.Accessibility.Take(3).Select(element => element.Name));
    }

    [TestMethod]
    public void IconButtonsHaveTooltipsAndLabeledControlsDoNot()
    {
        var state = TrayPanelSamples.Typical();
        var panel = new TrayPanel(state, TrayPanelPalette.Light);
        var running = state.AppHosts[0];
        var stopped = state.AppHosts[3];

        Assert.AreEqual("Open dashboard", Target(panel, PanelTargetKind.Dashboard, running).Tooltip);
        Assert.AreEqual("Stop", Target(panel, PanelTargetKind.Stop, running).Tooltip);
        Assert.AreEqual("Start", Target(panel, PanelTargetKind.Start, stopped).Tooltip);
        Assert.AreEqual("More actions", Target(panel, PanelTargetKind.More, running).Tooltip);
        Assert.AreSequenceEqual(["Settings", "Documentation", "Quit"],
            panel.Scene.Targets.TakeLast(3).Select(target => target.Tooltip));
        AssertEx.All(panel.Scene.Targets.Where(target => target.Kind is PanelTargetKind.Row or PanelTargetKind.ToggleRecent or PanelTargetKind.ClearRecent),
            target => Assert.IsNull(target.Tooltip));

        Click(panel, Target(panel, PanelTargetKind.More, running).HitBounds);
        Assert.AreEqual("Hide actions", Target(panel, PanelTargetKind.More, running).Tooltip);
        panel.ShowSettings(new(null, null, Preview: false));
        Assert.AreEqual("Back", panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Back).Tooltip);
        Assert.AreEqual("Close settings", panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Settings).Tooltip);
    }

    [TestMethod]
    public void QuitUsesTheSameLabelForItsNameDescriptionAndTooltip()
    {
        var panel = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light);
        var quit = panel.Scene.Accessibility.Single(element => element.Target?.Kind == PanelTargetKind.Quit);

        Assert.AreEqual("Quit", quit.Name);
        Assert.AreEqual("Quit", quit.Description);
        Assert.AreEqual("Quit", quit.Target!.Tooltip);
        Assert.AreEqual(PanelActionKind.Quit, panel.Invoke(quit.Target.Key).Action?.Kind);
    }

    [TestMethod]
    public void FooterButtonsAreIconsOnTheRightInSettingsDocumentationQuitOrder()
    {
        var scene = new TrayPanel(TrayPanelSamples.Typical(), TrayPanelPalette.Light).Scene;
        var footer = scene.Targets.TakeLast(3).ToList();

        Assert.AreSequenceEqual([PanelTargetKind.Settings, PanelTargetKind.Documentation, PanelTargetKind.Quit], footer.Select(target => target.Kind));
        AssertEx.All(footer, target => Assert.AreEqual(TrayPanelLayout.ButtonSize, target.Bounds.Width));
        Assert.IsTrue(footer[0].Bounds.Right <= footer[1].Bounds.X && footer[1].Bounds.Right <= footer[2].Bounds.X);
        Assert.DoesNotContain(text => text.Text == "Documentation", scene.Commands.OfType<TextCommand>());
    }

    private static PanelHitTarget Target(TrayPanel panel, PanelTargetKind kind, AppHostMenuItem host)
        => panel.Scene.Targets.Single(target => target.Kind == kind && target.Host == host);

    private static PanelResponse Click(TrayPanel panel, PanelRect bounds, double? offsetX = null)
    {
        var x = offsetX is { } dx ? bounds.X + dx : bounds.CenterX;
        panel.PointerMoved(x, bounds.CenterY);
        panel.PointerDown(x, bounds.CenterY);
        return panel.PointerUp(x, bounds.CenterY);
    }

    private static void AssertNoOverlap(List<PanelHitTarget> targets)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            for (var j = i + 1; j < targets.Count; j++)
            {
                Assert.IsFalse(targets[i].Bounds.IntersectsWith(targets[j].Bounds), $"{targets[i].Key} overlaps {targets[j].Key}");
            }
        }
    }

    private static PanelRect GetBounds(PanelCommand command)
    {
        var (path, width) = command switch
        {
            FillPathCommand fill => (fill.Path, 0.0),
            StrokePathCommand stroke => (stroke.Path, stroke.Width),
            _ => throw new InvalidOperationException()
        };
        // Control points bound the curve; a stroke extends half its width beyond the path.
        return path.GetControlBounds().Inset(-width / 2, -width / 2);
    }

    private static (double X, double Y) Midpoint(PanelPathSegment previous, PanelPathSegment cubic)
        => (0.125 * previous.X3 + 0.375 * cubic.X1 + 0.375 * cubic.X2 + 0.125 * cubic.X3,
            0.125 * previous.Y3 + 0.375 * cubic.Y1 + 0.375 * cubic.Y2 + 0.125 * cubic.Y3);
}
