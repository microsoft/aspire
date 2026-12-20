// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests;

[TestClass]
public class LinuxPlasmaAnchorTests
{
    [TestMethod]
    [DataRow("KDE", "wayland", true)]
    [DataRow("plasma:KDE", "WAYLAND", true)]
    [DataRow("KDE", "x11", false)]
    [DataRow("GNOME", "wayland", false)]
    [DataRow("sway", "wayland", false)]
    [DataRow(null, null, false)]
    public void OnlyPlasmaWaylandNeedsItsNativeCoordinateMapping(string? desktop, string? session, bool expected)
    {
        Assert.AreEqual(expected, LinuxPlasmaAnchor.IsRequired(desktop, session));
    }

    [TestMethod]
    public void OutputInformationPreservesNamesNegativeOriginsAndFractionalScales()
    {
        var outputs = LinuxPlasmaAnchor.ParseOutputs("""
            KWin Support Information
            Scale: unrelated
            Screens
            =======
            Number of Screens: 3

            Screen 0:
            ---------
            Name: eDP-1
            Enabled: 1
            Geometry: 0,0,1920x1280
            Physical size: 285x190mm
            Scale: 1.5

            Screen 1:
            ---------
            Name: DP-5
            Enabled: 1
            Geometry: -3072,-100,3072x1728
            Scale: 1.25

            Screen 2:
            ---------
            Name: HDMI-1
            Enabled: 0

            Compositing
            ===========
            Name: unrelated
            Scale: unrelated
            """);

        Assert.AreSequenceEqual([
            new LinuxPlasmaAnchor.Output("eDP-1", new(0, 0, 1920, 1280), 1.5),
            new LinuxPlasmaAnchor.Output("DP-5", new(-3072, -100, 3072, 1728), 1.25)
        ], outputs);
    }

    [TestMethod]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 1\nScale: 1.25")]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 1\nGeometry: 0,0,1000x800\nScale: NaN")]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 1\nGeometry: 0,0,1000x800\nScale: 0")]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 1\nGeometry: malformed\nScale: 1")]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 1\nGeometry: 0,0,0x800\nScale: 1")]
    [DataRow("Screens\nScreen 0:\nName: DP-5\nEnabled: 0")]
    [DataRow("Unrelated information")]
    public void InvalidOutputInformationFailsExplicitly(string information)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => LinuxPlasmaAnchor.ParseOutputs(information));
    }

    [TestMethod]
    public void ExternalPrimaryIconMapsToXWaylandCoordinatesInsteadOfTheScreenMiddle()
    {
        LinuxPlasmaAnchor.Output[] outputs = [
            new("eDP-1", new(0, 0, 1920, 1280), 1.5),
            new("DP-5", new(1920, 0, 3072, 1728), 1.25)
        ];
        LinuxPlasmaAnchor.Monitor[] monitors = [
            new("eDP-1", new(0, 0, 2880, 1920), false),
            new("DP-5", new(2880, 0, 4608, 2592), true)
        ];

        var anchor = LinuxPlasmaAnchor.Map(new(5735, 20, 0, 0), outputs, monitors, true, pointer: null);

        Assert.AreEqual(new PanelRect(7458, 24, 0, 0), anchor);
        var panel = LinuxTrayPanel.Place(monitors[1].Geometry, anchor.CenterX, anchor.Bottom, 200, 1.5);
        Assert.AreEqual(monitors[1].Geometry.Right - 6, panel.Right);
    }

    [TestMethod]
    public void WaylandAnchorMapsNativePixelsBackToLogicalOutputCoordinates()
    {
        LinuxPlasmaAnchor.Output[] outputs = [
            new("eDP-1", new(0, 0, 1920, 1280), 1.5),
            new("DP-5", new(1920, 0, 3072, 1728), 1.25)
        ];
        LinuxPlasmaAnchor.Monitor[] monitors = [new("GTK model name", new(1920, 0, 3072, 1728), true)];

        var anchor = LinuxPlasmaAnchor.Map(new(5735, 20, 0, 0), outputs, monitors, true, pointer: null);

        Assert.AreEqual(new PanelRect(4972, 16, 0, 0), anchor);
    }

    [TestMethod]
    [DataRow(true, (double)100, (double)300, (double)2976)]
    [DataRow(false, (double)100, (double)300, (double)2000)]
    [DataRow(true, (double)2000, (double)20, (double)2000)]
    [DataRow(false, (double)2976, (double)24, (double)2976)]
    public void OverlappingNativeOutputsRespectMouseOrKeyboardActivation(bool externalPrimary,
        double pointerX, double pointerY, double expectedX)
    {
        LinuxPlasmaAnchor.Output[] outputs = [
            new("eDP-1", new(0, 0, 1920, 1280), 1.5),
            new("DP-5", new(1920, 0, 3072, 1728), 1.25)
        ];
        LinuxPlasmaAnchor.Monitor[] monitors = [
            new("eDP-1", new(0, 0, 2880, 1920), !externalPrimary),
            new("DP-5", new(2880, 0, 4608, 2592), externalPrimary)
        ];
        var anchor = LinuxPlasmaAnchor.Map(new(2000, 20, 0, 0), outputs, monitors, true, (pointerX, pointerY));

        Assert.AreEqual(expectedX, anchor.X);
    }

    [TestMethod]
    public void NegativeOutputOriginsMapRelativeToTheCorrectMonitor()
    {
        LinuxPlasmaAnchor.Output[] outputs = [new("DP-5", new(-1920, -100, 1920, 1080), 1.25)];
        LinuxPlasmaAnchor.Monitor[] monitors = [new("DP-5", new(-2880, -150, 2880, 1620), true)];

        var anchor = LinuxPlasmaAnchor.Map(new(-2380, -105, 0, 0), outputs, monitors, true, pointer: null);

        Assert.AreEqual(new PanelRect(-2856, -126, 0, 0), anchor);
    }

    [TestMethod]
    public void OutputMappingDoesNotRequireTheMouseToStayOverTheTrayIcon()
    {
        LinuxPlasmaAnchor.Output[] outputs = [
            new("eDP-1", new(0, 0, 1920, 1280), 1.5),
            new("DP-5", new(1920, 0, 3072, 1728), 1.25)
        ];
        LinuxPlasmaAnchor.Monitor[] monitors = [new("DP-5", new(2880, 0, 4608, 2592), true)];

        var anchor = LinuxPlasmaAnchor.Map(new(5735, 20, 0, 0), outputs, monitors, true, pointer: (100, 100));

        Assert.AreEqual(new PanelRect(7458, 24, 0, 0), anchor);
    }

    [TestMethod]
    [DataRow("[KScreen]\nXwaylandClientsScale=true", true)]
    [DataRow("[KScreen]\nXwaylandClientsScale=false", false)]
    [DataRow("[KScreen][$i]\nXwaylandClientsScale[$i]=false", false)]
    [DataRow("[Unrelated]\nXwaylandClientsScale=false", null)]
    [DataRow("[KScreen]\nOtherSetting=false", null)]
    public void PlasmaScalingPreferenceSelectsItsCoordinateSystem(string configuration, bool? expected)
    {
        using var reader = new StringReader(configuration);
        Assert.AreEqual(expected, LinuxPlasmaAnchor.ParseNativeCoordinates(reader));
    }

    [TestMethod]
    public void InvalidPlasmaScalingPreferenceFailsExplicitly()
    {
        using var reader = new StringReader("[KScreen]\nXwaylandClientsScale=invalid");
        Assert.ThrowsExactly<InvalidOperationException>(() => LinuxPlasmaAnchor.ParseNativeCoordinates(reader));
    }

    [TestMethod]
    [DataRow((double)1, (double)4972, (double)16)]
    [DataRow(1.5, (double)7458, (double)24)]
    public void UnscaledPlasmaCoordinatesMapToTheGtkOutput(double gtkScale, double expectedX, double expectedY)
    {
        LinuxPlasmaAnchor.Output[] outputs = [new("DP-5", new(1920, 0, 3072, 1728), 1.25)];
        LinuxPlasmaAnchor.Monitor[] monitors = [
            new("DP-5", new(1920 * gtkScale, 0, 3072 * gtkScale, 1728 * gtkScale), true)
        ];

        var anchor = LinuxPlasmaAnchor.Map(new(4972, 16, 0, 0), outputs, monitors, false, pointer: null);

        Assert.AreEqual(new PanelRect(expectedX, expectedY, 0, 0), anchor);
    }
}
