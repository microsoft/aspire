// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests;

public class WindowsTrayPanelPlacementTests
{
    [Fact]
    public void OverflowIconPlacementKeepsTheIconVisibleAboveThePanel()
    {
        var workarea = new PanelRect(0, 0, 1920, 1080);
        var icon = new PanelRect(1820, 930, 20, 20);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 360, 500, 12);

        Assert.True(workarea.Contains(panel));
        Assert.Equal(icon.Y - 12, panel.Bottom);
    }

    [Fact]
    public void OverflowIconPlacementUsesTheSpaceBelowWhenThereIsNotRoomAbove()
    {
        var workarea = new PanelRect(0, 0, 1200, 900);
        var icon = new PanelRect(500, 18, 24, 24);

        var panel = WindowsTrayPanelPlacement.PlaceAboveAnchor(workarea, icon, 360, 500, 12);

        Assert.True(workarea.Contains(panel));
        Assert.Equal(icon.Bottom + 12, panel.Y);
    }
}
