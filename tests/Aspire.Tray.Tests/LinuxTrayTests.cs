// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Aspire.Shared;
using Aspire.Tests.Utils;
using Aspire.Tray.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Tray.Tests;

[TestClass, UsesVerify]
public partial class LinuxTrayTests
{
    public static bool SupportsLinux => OperatingSystem.IsLinux();

    [TestMethod]
    [DataRow("GNOME", "gnome", true)]
    [DataRow("ubuntu:GNOME", "ubuntu", true)]
    [DataRow("gnome-classic", null, true)]
    [DataRow(null, "GNOME", true)]
    [DataRow("KDE", "gnome", false)]
    [DataRow("XFCE", "xfce", false)]
    [DataRow("sway", "sway", false)]
    [DataRow("COSMIC", "cosmic", false)]
    [DataRow(null, null, false)]
    public void OnlyGnomeKeepsTheNativeMenu(string? desktop, string? session, bool nativeMenu)
    {
        Assert.AreEqual(nativeMenu, LinuxDesktopEnvironment.IsGnome(desktop, session));
    }

    [TestMethod]
    [DataRow("Typical")]
    [DataRow("Empty")]
    [DataRow("RecentOnly")]
    [DataRow("Disconnected")]
    [DataRow("Errors")]
    public Task NativeMenuUsesTheSharedPanelHierarchy(string sample)
    {
        var state = sample switch
        {
            "Typical" => TrayPanelSamples.Typical(),
            "Empty" => TrayPanelSamples.Empty() with { RecentAppHosts = [], CanClearRecent = false },
            "RecentOnly" => TrayPanelSamples.Empty(),
            "Disconnected" => TrayPanelSamples.Disconnected(),
            "Errors" => TrayPanelSamples.Errors(),
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        };
        var description = new StringBuilder();
        Append(LinuxTrayMenu.Build(state, []), 0);

        return Verifier.Verify(description.ToString(), "txt").UseDirectory("Snapshots").UseParameters(sample);

        void Append(IReadOnlyList<LinuxTrayMenuItem> items, int depth)
        {
            foreach (var item in items)
            {
                description.Append(' ', depth * 2);
                description.Append(item.Action == LinuxTrayAction.Separator ? "---"
                    : $"{item.Label.Replace('\\', '/')}{(item.Enabled ? "" : " [disabled]")}");
                description.AppendLine();
                if (item.Children is not null)
                {
                    Append(item.Children, depth + 1);
                }
            }
        }
    }

    [TestMethod]
    public void SectionsGroupByInstanceWithoutDuplicatingRunningPins()
    {
        var offline = TrayPanelSamples.Offline(Path.GetFullPath("Offline.AppHost/apphost.cs"));
        var running = TrayPanelSamples.Running(Path.GetFullPath("Running.AppHost/apphost.cs"), 42) with { IsPinned = true };
        var state = new TrayViewState(DiscoveryState.Live, [offline, running], "One AppHost");

        var menu = LinuxTrayMenu.Build(state, []);

        Assert.AreSequenceEqual([running, offline], menu.Where(item => item.Host is not null).Select(item => item.Host));
        Assert.AreSequenceEqual(["RUNNING", "PINNED"], menu.Where(item => item.Label is "RUNNING" or "PINNED").Select(item => item.Label));
        AssertEx.All(menu.Where(item => item.Label is "RUNNING" or "PINNED"), item =>
        {
            Assert.IsFalse(item.Enabled);
            Assert.AreEqual(LinuxTrayAction.None, item.Action);
            Assert.IsNull(item.Children);
        });
        Assert.AreSequenceEqual([LinuxTrayAction.Settings, LinuxTrayAction.Documentation, LinuxTrayAction.Quit],
            menu.TakeLast(3).Select(item => item.Action));
    }

    [TestMethod]
    [DataRow((double)500, (double)15, (double)320, (double)34)]
    [DataRow((double)20, (double)15, (double)4, (double)34)]
    [DataRow((double)980, (double)15, (double)636, (double)34)]
    [DataRow((double)500, (double)820, (double)320, (double)616)]
    public void FlyoutPlacementFollowsTheIconAndStaysInsideTheWorkarea(double anchorX, double anchorY, double x, double y)
    {
        var bounds = LinuxTrayPanel.Place(new(0, 30, 1000, 770), anchorX, anchorY, 180, 1);

        Assert.AreEqual(new PanelRect(x, y, TrayPanelLayout.Width, 180), bounds);
    }

    [TestMethod]
    public void FlyoutPlacementSupportsMonitorsWithNegativeCoordinates()
    {
        var bounds = LinuxTrayPanel.Place(new(-1920, 30, 1920, 1050), -900, 15, 300, 1);

        Assert.AreEqual(new PanelRect(-1080, 34, TrayPanelLayout.Width, 300), bounds);
    }

    [TestMethod]
    [DataRow((double)-1, (double)1)]
    [DataRow((double)96, (double)1)]
    [DataRow((double)120, 1.25)]
    [DataRow(139.2, 1.45)]
    [DataRow(163.2, 1.7)]
    [DataRow((double)192, (double)2)]
    public void FlyoutScaleUsesGtkFontResolution(double resolution, double expected)
    {
        Assert.AreEqual(Math.Round(expected, 10), Math.Round(LinuxTrayPanel.GetScale(resolution), 10));
    }

    [TestMethod]
    [DataRow((double)0)]
    [DataRow((double)-96)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    public void InvalidDesktopResolutionFailsExplicitly(double resolution)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => LinuxTrayPanel.GetScale(resolution));
    }

    [TestMethod]
    [DataRow((double)1)]
    [DataRow(1.25)]
    [DataRow(1.45)]
    [DataRow(1.7)]
    [DataRow((double)2)]
    public void ScaledFlyoutPlacementKeepsMarginsAndFitsTheWorkarea(double scale)
    {
        var workarea = new PanelRect(-1920, 30, 1920, 1050);
        var bounds = LinuxTrayPanel.Place(workarea, -20, workarea.Bottom, 300, scale);

        Assert.AreEqual(TrayPanelLayout.Width * scale, bounds.Width);
        Assert.AreEqual(300 * scale, bounds.Height);
        Assert.AreEqual(Math.Round(workarea.Right - 4 * scale, 10), Math.Round(bounds.Right, 10));
        Assert.AreEqual(Math.Round(workarea.Bottom - 4 * scale, 10), Math.Round(bounds.Bottom, 10));
    }

    [TestMethod]
    [DataRow((double)1)]
    [DataRow(1.25)]
    [DataRow(1.45)]
    [DataRow(1.7)]
    [DataRow((double)2)]
    public void ScaledAccessibleBoundsAndPointerCoordinatesMatchTheScene(double scale)
    {
        var geometry = new PanelRect(-1920, 30, 1920, 1050);
        var panel = LinuxTrayPanel.Place(geometry, -900, 15, 300, scale);
        var target = new PanelRect(20, 100, 64, 30);
        var control = LinuxPanelAccessibility.PlaceControl(target, panel.X - geometry.X, panel.Y - geometry.Y, scale);

        var (x, y) = LinuxTrayPanel.ToPanelPoint(panel, geometry, control.CenterX, control.CenterY, scale);

        Assert.AreEqual(Math.Round(target.CenterX, 10), Math.Round(x, 10));
        Assert.AreEqual(Math.Round(target.CenterY, 10), Math.Round(y, 10));
        Assert.AreEqual(target.Width * scale, control.Width);
        Assert.AreEqual(target.Height * scale, control.Height);
        Assert.IsTrue(target.Contains(x, y));
    }

    [TestMethod]
    [DataRow(0xFF52u, false, "Up")]
    [DataRow(0xFF54u, false, "Down")]
    [DataRow(0xFF09u, false, "Tab")]
    [DataRow(0xFF09u, true, "ShiftTab")]
    [DataRow(0xFE20u, false, "ShiftTab")]
    [DataRow(0xFF0Du, false, "Enter")]
    [DataRow(0xFF8Du, false, "Enter")]
    [DataRow(0x20u, false, "Space")]
    [DataRow(0xFF1Bu, false, "Escape")]
    [DataRow(0xFF50u, false, "Home")]
    [DataRow(0xFF57u, false, "End")]
    [DataRow(0x61u, false, null)]
    public void FlyoutKeysUseTheSharedPanelNavigation(uint key, bool shift, string? expected)
    {
        Assert.AreEqual(expected is null ? null : Enum.Parse<PanelKey>(expected), LinuxTrayPanel.MapKey(key, shift));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task StartupAcknowledgesTheUiLoopIndependentlyOfHostAvailability(bool watcherConnected, bool hostRegistered)
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());

        Assert.IsFalse(application.ReadyAsync(CancellationToken.None).IsCompleted);
        application.UpdateAvailability(watcherConnected, hostRegistered);
        Assert.IsFalse(application.ReadyAsync(CancellationToken.None).IsCompleted);
        application.CompleteInitialization();

        Assert.AreEqual(watcherConnected && hostRegistered, application.IsAvailable);
        Assert.IsTrue(application.ReadyAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task HostLossRevokesAvailabilityWithoutDisconnectingTheWatcher()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        application.UpdateAvailability(watcherConnected: true, hostRegistered: true);
        application.CompleteInitialization();
        await application.ReadyAsync(CancellationToken.None);

        application.UpdateAvailability(watcherConnected: true, hostRegistered: false);
        Assert.IsFalse(application.IsAvailable);
        var restore = application.RestoreAsync(CancellationToken.None);
        application.ProcessPending();
        await restore;
        Assert.IsFalse(application.IsAvailable);

        application.UpdateAvailability(watcherConnected: true, hostRegistered: true);
        Assert.IsTrue(application.IsAvailable);

        application.UpdateAvailability(watcherConnected: false, hostRegistered: true);
        Assert.IsFalse(application.IsAvailable);
    }

    [TestMethod]
    public async Task RepeatedStartRestoresAvailabilityWithoutOpeningAPanel()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        application.UpdateAvailability(watcherConnected: true, hostRegistered: true);
        application.CompleteInitialization();

        var restored = application.RestoreAsync(CancellationToken.None);
        application.ProcessPending();
        await restored;

        Assert.IsTrue(application.IsAvailable);
    }

    [TestMethod]
    public async Task RestoreDuringShutdownCompletesWithAnError()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        application.UpdateAvailability(watcherConnected: true, hostRegistered: true);
        application.CompleteInitialization();
        var restored = application.RestoreAsync(CancellationToken.None);
        application.RequestQuit();

        application.ProcessPending();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restored);
    }

    [TestMethod]
    public async Task StopIsAcknowledgedWhileWaitingForTheFirstHost()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = $"at-{Guid.NewGuid():N}";
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var activation = new TrayActivation(pipe, application.RestoreAsync, application.ReadyAsync, () =>
        {
            application.RequestQuit();
            stopped.TrySetResult();
        });
        application.UpdateAvailability(watcherConnected: false, hostRegistered: false);
        application.CompleteInitialization();

        var identity = await TrayActivation.StopExistingAsync(pipe, timeout.Token);
        await stopped.Task.WaitAsync(timeout.Token);

        Assert.AreEqual(Environment.ProcessId, identity.ProcessId);
        Assert.IsFalse(application.IsAvailable);
        var restored = application.RestoreAsync(timeout.Token);
        application.ProcessPending();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restored);
        Assert.AreEqual("The tray is shutting down.", error.Message);
    }

    [TestMethod]
    public async Task FirstHostCanAppearAfterStartupAndRepeatedStart()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        application.UpdateAvailability(watcherConnected: false, hostRegistered: false);
        application.CompleteInitialization();
        await application.ReadyAsync(CancellationToken.None);

        var restore = application.RestoreAsync(CancellationToken.None);
        application.ProcessPending();
        await restore;
        Assert.IsFalse(application.IsAvailable);

        application.UpdateAvailability(watcherConnected: true, hostRegistered: false);
        Assert.IsFalse(application.IsAvailable);
        application.UpdateAvailability(watcherConnected: true, hostRegistered: true);
        Assert.IsTrue(application.IsAvailable);
    }

    [TestMethod]
    public void MissingProjectAndExistingProjectAreDistinguished()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");

        Assert.IsTrue(LinuxTrayApplication.ProjectFileExists(path));
        File.Delete(path);
        Assert.IsFalse(LinuxTrayApplication.ProjectFileExists(path));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayTests), nameof(SupportsLinux), IgnoreMessage = "Uses Unix directory permissions.")]
    [SupportedOSPlatform("linux")]
    public async Task InaccessibleProjectsDoNotOfferToRemoveSavedPreferences()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("restricted/apphost.cs");
        var parent = Path.GetDirectoryName(path)!;
        var mode = File.GetUnixFileMode(parent);
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path));
        await using var controller = new TrayController(new TestAppHostClient(), store);
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        var host = Assert.ContainsSingle(controller.State.RecentAppHosts);
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            Assert.ThrowsExactly<UnauthorizedAccessException>(() => LinuxTrayApplication.ProjectFileExists(path));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => application.Execute(new("", LinuxTrayAction.Folder, host)));
            Assert.AreSequenceEqual([new SavedAppHost(path, false, true)], store.Load().AppHosts);
        }
        finally
        {
            File.SetUnixFileMode(parent, mode);
        }
    }

    [TestMethod]
    public async Task PeriodicRefreshPrunesDeletedPinsWithoutDiscoveryUpdates()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        await using var controller = new TrayController(client, store);
        var timeProvider = new FakeTimeProvider();
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings(), timeProvider);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        var displayed = Assert.IsExactInstanceOfType<TrayViewState>(application.GetStateForRefresh());
        Assert.IsTrue(Assert.ContainsSingle(displayed.AppHosts).IsPinned);
        File.Delete(path);

        timeProvider.Advance(TimeSpan.FromMilliseconds(999));
        Assert.IsNull(application.GetStateForRefresh());
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        var refreshed = Assert.IsExactInstanceOfType<TrayViewState>(application.GetStateForRefresh());

        Assert.AreNotSame(displayed, refreshed);
        Assert.IsEmpty(refreshed.AppHosts);
        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.IsNull(application.GetStateForRefresh());
        Assert.IsEmpty(client.StartRequests);
    }

    [TestMethod]
    public async Task PendingShutdownSkipsDialog()
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        application.RequestQuit();

        var response = application.RunDialog(42, _ => throw new InvalidOperationException("Dialog must not open during shutdown."));

        Assert.AreEqual(-6, response);
    }

    [TestMethod]
    [DataRow(-3)]
    [DataRow(-6)]
    [DataRow(-7)]
    public async Task DialogResponseIsCanceledWhenShutdownIsRequested(int dialogResponse)
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());

        var response = application.RunDialog(42, _ =>
        {
            // Simulate shutdown arriving during the modal loop, before a GTK timer tick.
            application.RequestQuit();
            return dialogResponse;
        });

        Assert.AreEqual(-6, response);
    }

    [TestMethod]
    [DataRow(-3)]
    [DataRow(-6)]
    [DataRow(-7)]
    public async Task DialogResponseIsPreservedWithoutShutdown(int dialogResponse)
    {
        await using var controller = new TrayController(new TestAppHostClient());
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());

        var response = application.RunDialog(42, _ => dialogResponse);

        Assert.AreEqual(dialogResponse, response);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayTests), nameof(SupportsLinux), IgnoreMessage = "Uses Unix absolute path syntax.")]
    public Task AutostartEscapesDesktopArgumentsAndFieldCodes()
        => Verifier.Verify(LinuxTrayStartupSettings.Serialize("/opt/Aspire \"A & B\"/$100%`back\\slash/aspire"), "txt")
            .UseDirectory("Snapshots");

    [TestMethod]
    public void LiveMenuSurfacesControllerNotices()
    {
        var host = new AppHostMenuItem(new(Path.GetFullPath("apphost.cs"), 1, 2),
            "Example", "PID 1", "Example", true, true, false, null);
        var state = new TrayViewState(DiscoveryState.Live, [host], "One AppHost")
        {
            Notice = "Unable to save AppHost history. The saved file was left unchanged."
        };

        var menu = LinuxTrayMenu.Build(state, []);

        Assert.AreEqual("Aspire \u00b7 1 running", menu[0].Label);
        Assert.IsFalse(menu[0].Enabled);
        Assert.AreEqual(state.Notice, menu[1].Label);
        Assert.IsFalse(menu[1].Enabled);
        Assert.AreSame(host, Assert.ContainsSingle(item => item.Host is not null, menu).Host);
    }

    [TestMethod]
    public void MenuActionsRetainExactIdentity()
    {
        var id = new AppHostId(Path.GetFullPath("Example.AppHost.csproj"), 42, 1000);
        var host = new AppHostMenuItem(id, "Example", "PID 42", "Example", true, true, false, null)
        {
            Health = AppHostHealth.Healthy
        };
        var state = new TrayViewState(DiscoveryState.Live, [host], "One AppHost");
        var application = new LinuxFolderApplication("Visual Studio Code", Path.GetFullPath("code"), ["--"]);
        var menu = LinuxTrayMenu.Build(state, [application]);
        var row = Assert.ContainsSingle(item => item.Host is not null, menu);
        Assert.AreEqual("Example \u00b7 Healthy", row.Label);
        Assert.AreEqual(LinuxTrayAction.None, row.Action);
        Assert.AreSame(host, row.Host);
        var actions = row.Children!.Where(item => item.Action is not (LinuxTrayAction.None or LinuxTrayAction.Separator)).ToArray();
        Assert.AreSequenceEqual([LinuxTrayAction.Dashboard, LinuxTrayAction.Stop,
            LinuxTrayAction.Folder, LinuxTrayAction.CopyPath, LinuxTrayAction.TogglePin], actions.Select(item => item.Action));
        AssertEx.All(actions, action => Assert.AreEqual(id, action.Host!.Id));
        Assert.AreEqual("Stop", actions[1].Label);
        var openIn = row.Children!.Single(item => item.Label == "Open in");
        var editor = Assert.ContainsSingle(openIn.Children!);
        Assert.AreEqual(LinuxTrayAction.OpenIn, editor.Action);
        Assert.AreSame(application, editor.Application);
        Assert.AreEqual(id, editor.Host!.Id);
        Assert.AreEqual(LinuxTrayIcon.Healthy, row.Icon);
        Assert.AreEqual(LinuxTrayIcon.Documentation, menu.Single(item => item.Action == LinuxTrayAction.Documentation).Icon);
        Assert.AreEqual(LinuxTrayIcon.Settings, menu.Single(item => item.Action == LinuxTrayAction.Settings).Icon);
    }

    [TestMethod]
    public void MenuLocationsUseCompactPathsForRunningAndRecentHosts()
    {
        var path = Path.GetFullPath("home/developer/worktrees/worktree-a/Shop.AppHost/apphost.cs");
        var host = new AppHostMenuItem(new(path, 42, 1000), "Shop", "PID 42", "Shop", true, true, false, null);
        var recent = host with { Id = new(path, 0, null), IsRunning = false, CanStart = true };
        var state = new TrayViewState(DiscoveryState.Live, [host], "One AppHost") { RecentAppHosts = [recent] };

        var menu = LinuxTrayMenu.Build(state, []);

        var location = Path.Combine("worktree-a", "Shop.AppHost");
        var row = Assert.ContainsSingle(item => item.Host is not null, menu);
        Assert.AreEqual($"{location} \u00b7 PID 42", row.Children![^1].Label);
        var recentRow = Assert.ContainsSingle(item => item.Host is not null, menu.Single(item => item.Label == "Recently opened \u00b7 1").Children!);
        Assert.AreEqual(location, recentRow.Children![^1].Label);
        Assert.IsFalse(row.Children![^1].Enabled);
        Assert.IsFalse(recentRow.Children![^1].Enabled);
        Assert.AreEqual(path, row.Host!.Id.AppHostPath);
        Assert.AreEqual(path, recentRow.Host!.Id.AppHostPath);
    }

    [TestMethod]
    [DataRow("worktree\nbranch/Shop\tAppHost", "worktree branch/Shop AppHost")]
    [DataRow("abcdefghijklmnopqrstuvwxyz/ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstu\u2026EFGHIJKLMNOPQRSTUVWXYZ")]
    public void MenuLocationsAreSingleLineAndMiddleTruncated(string directory, string expected)
    {
        var path = Path.GetFullPath($"{directory}/apphost.cs");
        var host = new AppHostMenuItem(new(path, 42, 1000), "Shop", path, "Shop", true, true, false, null);

        var menu = LinuxTrayMenu.Build(new(DiscoveryState.Live, [host], "One AppHost"), []);

        var row = Assert.ContainsSingle(item => item.Host is not null, menu);
        Assert.AreEqual($"{expected.Replace('/', Path.DirectorySeparatorChar)} \u00b7 PID 42", row.Children![^1].Label);
        Assert.AreEqual(path, row.Host!.Id.AppHostPath);
    }

    [TestMethod]
    public async Task RemovingOneRecentItemPreservesOtherHistoryAndPins()
    {
        using var directory = new TestTrayStateDirectory();
        var removed = directory.CreateAppHost("removed/apphost.cs");
        var kept = directory.CreateAppHost("kept/apphost.cs");
        var pinned = directory.CreateAppHost("pinned/apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(removed).Remember(kept).Remember(pinned).SetPinned(pinned, true));
        var client = new TestAppHostClient();
        await using var controller = new TrayController(client, store);
        using var application = new LinuxTrayApplication(controller, new MemoryTrayStartupSettings());
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        var menu = LinuxTrayMenu.Build(controller.State, []);
        var recent = menu.Single(item => item.Label == "Recently opened \u00b7 2");
        var row = recent.Children!.Single(item => item.Host?.Id.AppHostPath == removed);
        var action = row.Children!.Single(item => item.Action == LinuxTrayAction.RemoveRecent);

        application.Execute(action);

        Assert.AreEqual(kept, Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
        Assert.AreEqual(pinned, Assert.ContainsSingle(controller.State.AppHosts).Id.AppHostPath);
        Assert.IsTrue(File.Exists(removed));
        Assert.AreSequenceEqual([kept, pinned], store.Load().AppHosts.Select(host => host.AppHostPath).Order().ToArray());
        Assert.IsEmpty(client.StartRequests);
        AssertEx.All(menu.Where(item => item.Host is not null), item =>
            Assert.AreSequenceEqual([LinuxTrayAction.Start, LinuxTrayAction.Separator,
                LinuxTrayAction.Folder, LinuxTrayAction.CopyPath, LinuxTrayAction.TogglePin, LinuxTrayAction.Separator, LinuxTrayAction.None,
                LinuxTrayAction.None], item.Children!.Select(child => child.Action)));
    }

    [TestMethod]
    public void OpenInListsEveryDiscoveredApplicationForRunningAndRecentHosts()
    {
        var applications = new[]
        {
            new LinuxFolderApplication("Visual Studio Code", Path.GetFullPath("code"), ["--"]),
            new LinuxFolderApplication("Konsole", Path.GetFullPath("konsole"), ["--workdir"])
        };
        var state = TrayPanelSamples.Typical();
        var menu = LinuxTrayMenu.Build(state, applications);
        var rows = menu.Where(item => item.Host is not null)
            .Concat(menu.Single(item => item.Label == "Recently opened \u00b7 2").Children!.Where(item => item.Host is not null));

        AssertEx.All(rows, row =>
        {
            var openIn = row.Children!.Single(item => item.Label == "Open in");
            Assert.AreSequenceEqual(applications, openIn.Children!.Select(item => item.Application));
            AssertEx.All(openIn.Children!, item =>
            {
                Assert.AreEqual(LinuxTrayAction.OpenIn, item.Action);
                Assert.AreSame(row.Host, item.Host);
            });
        });
        var withoutApplications = LinuxTrayMenu.Build(state, []);
        Assert.AreSequenceEqual([LinuxTrayAction.Dashboard, LinuxTrayAction.Stop,
            LinuxTrayAction.Separator, LinuxTrayAction.Folder, LinuxTrayAction.CopyPath, LinuxTrayAction.TogglePin,
            LinuxTrayAction.Separator, LinuxTrayAction.None, LinuxTrayAction.None],
            withoutApplications.First(item => item.Host is not null).Children!.Select(item => item.Action));
    }

    [TestMethod]
    [DataRow("Healthy", "Healthy")]
    [DataRow("Warning", "Waiting / degraded")]
    [DataRow("Unhealthy", "Unhealthy")]
    [DataRow("Unknown", "Health unknown")]
    public void HealthIsExposedAsTextWithoutDependingOnHostIconSupport(string health, string expected)
    {
        var host = new AppHostMenuItem(new(Path.GetFullPath("apphost.cs"), 1, 2),
            "Example", "PID 1", "Example", true, true, false, null) { Health = Enum.Parse<AppHostHealth>(health) };
        var menu = LinuxTrayMenu.Build(new(DiscoveryState.Live, [host], ""), []);
        var row = Assert.ContainsSingle(item => item.Host is not null, menu);
        Assert.AreEqual($"Example \u00b7 {expected}", row.Label);
        Assert.AreEqual(Enum.Parse<LinuxTrayIcon>(health), row.Icon);
    }

    [TestMethod]
    public void EmptyAppHostShowsNoResourcesWithANeutralIcon()
    {
        var host = new AppHostMenuItem(new(Path.GetFullPath("apphost.cs"), 1, 2),
            "Example", "PID 1", "Example", true, true, false, null) { Health = AppHostHealth.NoResources };
        var row = Assert.ContainsSingle(item => item.Host is not null, LinuxTrayMenu.Build(new(DiscoveryState.Live, [host], ""), []));

        Assert.AreEqual("Example \u00b7 No resources", row.Label);
        Assert.AreEqual(LinuxTrayIcon.Unknown, row.Icon);
        Assert.AreEqual("No resources", row.Children![^2].Label);
        Assert.AreEqual("Example \u00b7 Stopped",
            Assert.ContainsSingle(item => item.Host is not null,
                LinuxTrayMenu.Build(new(DiscoveryState.Live, [host with { IsRunning = false }], ""), [])).Label);
        Assert.AreEqual("Example \u00b7 Discovery unavailable",
            LinuxTrayMenu.Build(new(DiscoveryState.Disconnected, [host], ""), [])
                .Single(item => item.Host == host).Label);
    }

    [TestMethod]
    public void OfflinePinsHaveExplicitStartAndDisconnectedActionsStayDisabled()
    {
        var host = new AppHostMenuItem(new(Path.GetFullPath("apphost.cs"), 0, null),
            "Example", "Stopped", "Example", false, false, false, null)
        {
            IsRunning = false, IsPinned = true, CanStart = true
        };
        var state = new TrayViewState(DiscoveryState.Live, [host], "");
        var row = Assert.ContainsSingle(item => item.Host is not null, LinuxTrayMenu.Build(state, []));
        Assert.AreEqual(LinuxTrayAction.None, row.Action);
        Assert.AreEqual(LinuxTrayAction.Start, row.Children![0].Action);
        Assert.IsTrue(row.Children[0].Enabled);
        Assert.AreEqual(LinuxTrayIcon.Stopped, row.Icon);
        Assert.AreEqual("Unpin", row.Children.Single(item => item.Action == LinuxTrayAction.TogglePin).Label);
        var disconnected = state with { Discovery = DiscoveryState.Disconnected, AppHosts = [host with { CanStart = false }] };
        row = LinuxTrayMenu.Build(disconnected, []).Single(item => item.Host?.Id == host.Id);
        Assert.AreEqual("Example \u00b7 Discovery unavailable", row.Label);
        Assert.IsFalse(row.Children![0].Enabled);
        Assert.AreEqual(LinuxTrayIcon.Warning, row.Icon);
    }

    [TestMethod]
    [DataRow(true, false, null, "Warning")]
    [DataRow(false, true, null, "Warning")]
    [DataRow(false, false, "Stop failed", "Unhealthy")]
    public void PendingActionsAndErrorsOverrideHealthyIcons(bool starting, bool stopping, string? error, string expected)
    {
        var host = new AppHostMenuItem(new(Path.GetFullPath("apphost.cs"), 1, 2),
            "Example", "PID 1", "Example", true, true, stopping, error)
        {
            Health = AppHostHealth.Healthy, IsStarting = starting
        };
        var row = LinuxTrayMenu.Build(new(DiscoveryState.Live, [host], ""), [])
            .Single(item => item.Host == host);
        Assert.AreEqual(Enum.Parse<LinuxTrayIcon>(expected), row.Icon);
    }

    [TestMethod]
    public void AutostartIsOptInAndRefusesExternalEdits()
    {
        using var installation = new TestTrayStartupInstallation();
        LinuxTrayTestPayload.Create(installation.Root, "linux-x64");
        var cli = Path.Combine(installation.Root, "aspire-tray");
        var directory = Path.Combine(installation.Root, "autostart");
        var options = new TrayOptions(cli, null, installation.BundleRoot, cli);
        var settings = new LinuxTrayStartupSettings(options, true, directory);
        Assert.IsFalse(settings.Read().Enabled);
        Assert.IsTrue(settings.Read().CanEnable);
        Assert.IsFalse(Directory.Exists(directory));
        Assert.IsTrue(settings.SetEnabled(true).Enabled);
        Assert.IsTrue(new LinuxTrayStartupSettings(options, true, directory).Read().Enabled);
        var registration = Path.Combine(directory, LinuxTrayStartupSettings.FileName);
        var modified = File.ReadAllText(registration) + "Hidden=true\n";
        File.WriteAllText(registration, modified);
        Assert.ThrowsExactly<InvalidOperationException>(() => settings.SetEnabled(false));
        Assert.AreEqual(modified, File.ReadAllText(registration));
    }

    [TestMethod]
    public void AutostartCanBeDisabledAfterTheInstallationDisappears()
    {
        using var installation = new TestTrayStartupInstallation();
        LinuxTrayTestPayload.Create(installation.Root, "linux-x64");
        var cli = Path.Combine(installation.Root, "aspire-tray");
        var directory = Path.Combine(installation.Root, "autostart");
        var options = new TrayOptions(cli, null, installation.BundleRoot, cli);
        new LinuxTrayStartupSettings(options, true, directory).SetEnabled(true);
        File.Delete(cli);
        var settings = new LinuxTrayStartupSettings(options, true, directory);
        Assert.IsFalse(settings.Read().CanEnable);
        Assert.IsTrue(settings.Read().Enabled);
        Assert.IsFalse(settings.SetEnabled(false).Enabled);
        Assert.IsEmpty(Directory.GetFiles(directory));
    }

    [TestMethod]
    [DataRow("linux-x64")]
    [DataRow("linux-arm64")]
    public void LinuxPayloadRejectsWrongArchitectureAndManagedLoaders(string rid)
    {
        using var installation = new TestTrayStartupInstallation();
        LinuxTrayTestPayload.Create(installation.Root, rid);
        LinuxTrayPayload.Validate(installation.Root, rid);
        Assert.ThrowsExactly<InvalidDataException>(() => LinuxTrayPayload.Validate(installation.Root,
            rid == "linux-x64" ? "linux-arm64" : "linux-x64"));
        File.WriteAllText(Path.Combine(installation.Root, "aspire-tray.runtimeconfig.json"), "{}");
        Assert.ThrowsExactly<InvalidDataException>(() => LinuxTrayPayload.Validate(installation.Root, rid));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayTests), nameof(SupportsLinux), IgnoreMessage = "Uses Linux flock.")]
    [SupportedOSPlatform("linux")]
    public void SingletonUsesPrivatePersistentLockAndRejectsLinks()
    {
        using var installation = new TestTrayStartupInstallation();
        var directory = Path.Combine(installation.Root, "runtime");
        using (var first = LinuxTrayRuntime.TryAcquire(directory))
        {
            Assert.IsNotNull(first);
            Assert.IsNull(LinuxTrayRuntime.TryAcquire(directory));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(directory, "instance.lock")));
        }
        Assert.IsTrue(File.Exists(Path.Combine(directory, "instance.lock")));
        using (var next = LinuxTrayRuntime.TryAcquire(directory))
        {
            Assert.IsNotNull(next);
        }
        var lockPath = Path.Combine(directory, "instance.lock");
        File.Delete(lockPath);
        File.CreateSymbolicLink(lockPath, installation.MacCli);
        Assert.ThrowsExactly<Win32Exception>(() => LinuxTrayRuntime.TryAcquire(directory));
    }

    [TestMethod]
    [DataRow(Architecture.X64, false, 0xA0042)]
    [DataRow(Architecture.X64, true, 0xA0442)]
    [DataRow(Architecture.Arm64, false, 0x88042)]
    [DataRow(Architecture.Arm64, true, 0x88442)]
    [SupportedOSPlatform("linux")]
    public void RuntimeFileFlagsUseTheArchitectureSpecificNoFollowFlag(Architecture architecture, bool append, int expected)
    {
        Assert.AreEqual(expected, LinuxTrayRuntime.GetPrivateFileFlags(architecture, append));
    }

    [TestMethod]
    [DataRow("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-aspire@autostart.service\n", true)]
    [DataRow("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-aspire-1234.scope\n", false)]
    [DataRow("0::/user.slice/user-1000.slice/session-4.scope\n", false)]
    [DataRow("0::/\n", false)]
    [DataRow("12:cpu,cpuacct:/foo.service\n1:name=systemd:/user.slice/session-4.scope\n0::/\n", false)]
    [DataRow("12:cpu,cpuacct:/\n1:name=systemd:/user.slice/user-1000.slice/user@1000.service/app-aspire@autostart.service\n0::/\n", true)]
    [DataRow("", false)]
    [SupportedOSPlatform("linux")]
    public void OnlyTheSystemdHierarchyDecidesWhetherTheTrayIsInAServiceUnit(string cgroup, bool expected)
    {
        Assert.AreEqual(expected, LinuxSessionBus.IsInServiceUnit(cgroup));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayTests), nameof(SupportsLinux), IgnoreMessage = "Uses Unix symbolic links.")]
    [SupportedOSPlatform("linux")]
    public void RuntimeAllowsAliasedHomesButRejectsASymlinkedRuntimeDirectory()
    {
        using var installation = new TestTrayStartupInstallation();
        var home = Path.Combine(installation.Root, "home");
        var alias = Path.Combine(installation.Root, "alias");
        Directory.CreateDirectory(home);
        Directory.CreateSymbolicLink(alias, home);
        var runtime = Path.Combine(alias, ".aspire", "tray", "runtime");
        using (var owner = LinuxTrayRuntime.TryAcquire(runtime))
        {
            Assert.IsNotNull(owner);
            Assert.IsNull(LinuxTrayRuntime.TryAcquire(Path.Combine(home, ".aspire", "tray", "runtime")));
        }
        var linkedRuntime = Path.Combine(installation.Root, "linked-runtime");
        Directory.CreateSymbolicLink(linkedRuntime, runtime);
        var mode = File.GetUnixFileMode(runtime);

        Assert.ThrowsExactly<IOException>(() => LinuxTrayRuntime.TryAcquire(linkedRuntime));
        Assert.AreEqual(mode, File.GetUnixFileMode(runtime));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(LinuxTrayTests), nameof(SupportsLinux), IgnoreMessage = "Uses Linux launch paths.")]
    [SupportedOSPlatform("linux")]
    public void DetachedLaunchPassesPathsAsArguments()
    {
        using var installation = new TestTrayStartupInstallation();
        LinuxTrayTestPayload.Create(Path.Combine(installation.BundleRoot, "tray"), "linux-x64");
        var options = new TrayOptions(installation.MacCli, null, installation.BundleRoot, installation.MacCli);
        var start = LinuxTrayRuntime.CreateStartInfo(options);
        Assert.IsFalse(start.UseShellExecute);
        Assert.AreEqual(Path.Combine(installation.BundleRoot, "tray", "aspire-tray"), start.FileName);
        Assert.AreSequenceEqual(["--detached", "--cli", options.CliPath, "--bundle-root", options.BundleRoot!,
            "--startup-cli", options.StartupCliPath!], start.ArgumentList);
    }
}
