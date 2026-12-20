// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass, UsesVerify]
public partial class LinuxTrayIconsTests
{
    public static bool SupportsCairo => LinuxNativeTestSupport.IsAvailable("libcairo.so.2");

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayIconsTests), nameof(SupportsCairo), IgnoreMessage = "Requires Linux Cairo.")]
    [DataRow("Running")]
    [DataRow("Attention")]
    [DataRow("Connecting")]
    [DataRow("Unavailable")]
    public async Task StatusArtwork(string status)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Assets", "aspire.png");
        using var icons = new LinuxTrayIcons(source, new Aspire.Shared.TemporaryStorage());

        var path = icons.GetPath(Enum.Parse<TrayIconStatus>(status));

        Assert.AreEqual(path, icons.GetPath(Enum.Parse<TrayIconStatus>(status)));
        // Cairo/libpng versions can encode identical pixels with different compression.
        // Keep image snapshots, but compare the decoded pixels without a tolerance.
        await Verifier.VerifyFile(path).UseParameters(status).UseDirectory("Snapshots")
            .UseStreamComparer(LinuxPngComparer.Compare, "png");
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayIconsTests), nameof(SupportsCairo), IgnoreMessage = "Requires Linux Cairo.")]
    public void PixelComparisonIgnoresEncodingButPreservesArtwork()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Assets", "aspire.png");
        using var directory = new TestTrayStateDirectory();
        var rewritten = directory.CreateAppHost("rewritten.png");
        var surface = Gtk.cairo_image_surface_create_from_png(source);
        try
        {
            Assert.AreEqual(0, Gtk.cairo_surface_status(surface));
            Assert.AreEqual(0, Gtk.cairo_surface_write_to_png(surface, rewritten));
        }
        finally
        {
            Gtk.cairo_surface_destroy(surface);
        }

        Assert.IsFalse(File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(rewritten)));
        Assert.IsTrue(LinuxPngComparer.HaveSamePixels(source, rewritten));

        using var icons = new LinuxTrayIcons(source, new Aspire.Shared.TemporaryStorage());
        Assert.IsFalse(LinuxPngComparer.HaveSamePixels(
            icons.GetPath(TrayIconStatus.Running), icons.GetPath(TrayIconStatus.Attention)));
        Assert.IsFalse(LinuxPngComparer.HaveSamePixels(
            source, icons.GetPath(TrayIconStatus.Connecting)));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayIconsTests), nameof(SupportsCairo), IgnoreMessage = "Requires Linux Cairo.")]
    public void PixelComparisonRejectsDifferentDimensions()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Assets", "aspire.png");
        using var directory = new TestTrayStateDirectory();
        var resized = directory.CreateAppHost("resized.png");
        var surface = Gtk.cairo_image_surface_create(0, 1, 1);
        try
        {
            Assert.AreEqual(0, Gtk.cairo_surface_status(surface));
            Assert.AreEqual(0, Gtk.cairo_surface_write_to_png(surface, resized));
        }
        finally
        {
            Gtk.cairo_surface_destroy(surface);
        }

        Assert.IsFalse(LinuxPngComparer.HaveSamePixels(source, resized));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayIconsTests), nameof(SupportsCairo), IgnoreMessage = "Requires Linux Cairo.")]
    public void ArtworkLivesUntilTheIndicatorIsDisposed()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Assets", "aspire.png");
        string rendered;
        string directory;
        using (var icons = new LinuxTrayIcons(source, new Aspire.Shared.TemporaryStorage()))
        {
            Assert.AreEqual(source, icons.GetPath(TrayIconStatus.Idle));
            rendered = icons.GetPath(TrayIconStatus.Running);
            directory = Path.GetDirectoryName(rendered)!;
            Assert.IsTrue(File.Exists(rendered));
        }

        Assert.IsFalse(File.Exists(rendered));
        Assert.IsFalse(Directory.Exists(directory));
        Assert.IsTrue(File.Exists(source));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayIconsTests), nameof(SupportsCairo), IgnoreMessage = "Requires Linux Cairo.")]
    public void InvalidArtworkFailsExplicitly()
    {
        using var directory = new TestTrayStateDirectory();
        using var icons = new LinuxTrayIcons(directory.CreateAppHost("invalid.png"), new Aspire.Shared.TemporaryStorage());

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => icons.GetPath(TrayIconStatus.Running));

        Assert.AreEqual("Could not read the Aspire tray icon.", error.Message);
    }
}
