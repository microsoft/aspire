// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests;

[TestClass]
public class WindowsTrayPanelPlacementTests
{
    [TestMethod]
    public void OverflowIconPlacementKeepsTheIconVisibleAboveThePanel()
    {
        var workarea = new PanelRect(0, 0, 1920, 1080);
        var icon = new PanelRect(1820, 930, 20, 20);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 360, 500, 12);

        Assert.IsTrue(workarea.Contains(panel));
        Assert.AreEqual(icon.Y - 12, panel.Bottom);
    }

    [TestMethod]
    public void OverflowIconPlacementUsesTheSpaceBelowWhenThereIsNotRoomAbove()
    {
        var workarea = new PanelRect(0, 0, 1200, 900);
        var icon = new PanelRect(500, 18, 24, 24);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 360, 500, 12);

        Assert.IsTrue(workarea.Contains(panel));
        Assert.AreEqual(icon.Bottom + 12, panel.Y);
    }

    [TestMethod]
    public void OverflowIconPlacementUsesAnAdjacentSideWhenThereIsNotRoomAboveOrBelow()
    {
        var workarea = new PanelRect(0, 0, 1200, 900);
        var icon = new PanelRect(600, 400, 24, 24);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 360, 500, 12);

        Assert.IsTrue(workarea.Contains(panel));
        Assert.IsFalse(panel.IntersectsWith(icon));
    }

    [TestMethod]
    public void OverflowIconPlacementLimitsAnOversizedPanelToKeepTheIconVisible()
    {
        var workarea = new PanelRect(0, 0, 1024, 720);
        var icon = new PanelRect(650, 600, 40, 40);
        const double margin = 24;
        var maximumHeight = WindowsTrayPanelPlacement.GetMaximumVerticalSpace(workarea, icon, margin);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 720, maximumHeight, margin);

        Assert.AreEqual(552, maximumHeight);
        Assert.IsTrue(workarea.Contains(panel));
        Assert.IsFalse(panel.IntersectsWith(icon));
    }
}
