// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;
using static Aspire.Tray.Tests.Helpers.TestAppHostClient;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayControllerPinPruningTests
{
    public static bool SupportsRestrictedUnixDirectory => !OperatingSystem.IsWindows() && Environment.UserName != "root";

    [TestMethod]
    public async Task FirstLiveSnapshotPrunesMissingPinnedFilesAndFoldersDurably()
    {
        using var directory = new TestTrayStateDirectory();
        var retained = directory.CreateAppHost("retained/apphost.cs");
        var missingFile = directory.CreateAppHost("missing-file/apphost.cs");
        var missingFolder = directory.CreateAppHost("missing-folder/apphost.cs");
        var recent = directory.CreateAppHost("recent/apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(retained).SetPinned(retained, true)
            .Remember(missingFile).SetPinned(missingFile, true)
            .Remember(missingFolder).SetPinned(missingFolder, true).Remember(recent));
        File.Delete(missingFile);
        Directory.Delete(Path.GetDirectoryName(missingFolder)!, recursive: true);
        File.Delete(recent);
        var client = new TestAppHostClient();
        var controller = new TrayController(client, new FileTraySavedStateStore(directory.StatePath));
        await using var lifetime = controller.ConfigureAwait(true);

        Assert.AreEqual(3, controller.State.AppHosts.Count);
        controller.PruneMissingPinnedAppHosts();
        Assert.AreEqual(3, controller.State.AppHosts.Count);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        Assert.AreEqual(new AppHostInfo(retained, 0, null).Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        Assert.AreEqual(new AppHostInfo(recent, 0, null).Id, Assert.ContainsSingle(controller.State.RecentAppHosts).Id);
        Assert.AreEqual("Stopped", controller.State.AppHosts[0].Subtitle);
        var reloaded = new FileTraySavedStateStore(directory.StatePath).Load();
        Assert.AreSequenceEqual([new SavedAppHost(recent, false, true), new SavedAppHost(retained, true, true)], reloaded.AppHosts);
        Assert.IsTrue(File.Exists(retained));
        Assert.IsEmpty(client.StartRequests);
    }

    [TestMethod]
    public async Task SubsequentLiveRefreshPrunesDeletedPinsButDisconnectDoesNot()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        File.Delete(path);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Disconnected));
        controller.PruneMissingPinnedAppHosts();

        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        Assert.AreSequenceEqual([new SavedAppHost(path, true, true)], new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.IsFalse(controller.State.CanClearRecent);
        Assert.AreEqual("No AppHosts running", controller.State.Status);
    }

    [TestMethod]
    public async Task LiveDiscoveredAppHostsRemainPinnedEvenWhenTheirSourceWasDeletedBeforeTrayStartup()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        File.Delete(path);
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var host = Host(42) with { AppHostPath = path, Health = AppHostHealth.Healthy };
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        controller.PruneMissingPinnedAppHosts();

        var row = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(host.Id, row.Id);
        Assert.IsTrue(row.IsPinned);
        Assert.IsTrue(row.IsRunning);
        Assert.AreEqual(AppHostHealth.Healthy, row.Health);
        Assert.AreSequenceEqual([new SavedAppHost(path, true, true)], new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Disconnected));
        Assert.AreEqual(host.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
    }

    [TestMethod]
    public async Task ExplicitPruningRemovesDeletedPinsWithoutRepeatedChangeNotifications()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        File.Delete(path);
        var notifications = 0;
        controller.Changed += () => Interlocked.Increment(ref notifications);

        controller.PruneMissingPinnedAppHosts();

        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.AreEqual(1, notifications);
        controller.PruneMissingPinnedAppHosts();
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    public async Task MissingUnpinnedRecentRequiresExplicitRemoval()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path));
        File.Delete(path);
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.PruneMissingPinnedAppHosts();

        Assert.ThrowsExactly<FileNotFoundException>(() => controller.RequestStart(path));
        Assert.AreEqual(new AppHostInfo(path, 0, null).Id, Assert.ContainsSingle(controller.State.RecentAppHosts).Id);
        Assert.AreSequenceEqual([new SavedAppHost(path, false, true)], new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.IsEmpty(client.StartRequests);
        controller.RemoveRecent(path);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
    }

    [TestMethod]
    public async Task PendingAndSuccessfulStartsProtectPinsUntilDiscoveryObservesThem()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new MemoryTraySavedStateStore();
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        File.Delete(path);
        controller.PruneMissingPinnedAppHosts();
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsStarting);
        Assert.AreSequenceEqual([new SavedAppHost(path, true, true)], store.Load().AppHosts);
        var previous = controller.State;
        client.CompleteStart(path, new(StartOutcome.Started, 0));
        await WaitForStateAsync(controller, state => !ReferenceEquals(previous, state));
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsStarting);
        var host = Host(42) with { AppHostPath = path };
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        Assert.AreEqual(host.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(store.Load().AppHosts);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(TrayControllerPinPruningTests), nameof(SupportsRestrictedUnixDirectory), IgnoreMessage = "Requires a non-root Unix user.")]
    public async Task PermissionErrorsPreservePinsAndReportTheProbeFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("restricted/apphost.cs");
        var sourceDirectory = Path.GetDirectoryName(path)!;
        var originalMode = File.GetUnixFileMode(sourceDirectory);
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        try
        {
            File.SetUnixFileMode(sourceDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => TrayAppHostPath.IsMissing(path));

            controller.PruneMissingPinnedAppHosts();

            Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
            Assert.AreEqual("Unable to check saved AppHost paths. Unavailable pins were kept.", controller.State.Status);
            Assert.AreSequenceEqual([new SavedAppHost(path, true, true)], new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => controller.RequestStart(path));
            Assert.IsEmpty(client.StartRequests);
        }
        finally
        {
            File.SetUnixFileMode(sourceDirectory, originalMode);
        }
        controller.PruneMissingPinnedAppHosts();
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(TrayControllerPinPruningTests), nameof(SupportsRestrictedUnixDirectory), IgnoreMessage = "Requires a non-root Unix user.")]
    public async Task InaccessibleRecentAppHostIsNotReportedAsDeleted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var directory = new TestTrayStateDirectory();
        var restricted = directory.CreateAppHost("restricted/apphost.cs");
        var deleted = directory.CreateAppHost("deleted/apphost.cs");
        var sourceDirectory = Path.GetDirectoryName(restricted)!;
        var originalMode = File.GetUnixFileMode(sourceDirectory);
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(restricted).Remember(deleted));
        File.Delete(deleted);
        try
        {
            File.SetUnixFileMode(sourceDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var controller = new TrayController(new TestAppHostClient(), store);
            await using var lifetime = controller.ConfigureAwait(true);

            Assert.AreEqual("AppHost source path unavailable",
                Assert.ContainsSingle(host => host.Id == new AppHostInfo(restricted, 0, null).Id, controller.State.RecentAppHosts).Subtitle);
            Assert.AreEqual("AppHost source file not found",
                Assert.ContainsSingle(host => host.Id == new AppHostInfo(deleted, 0, null).Id, controller.State.RecentAppHosts).Subtitle);
        }
        finally
        {
            File.SetUnixFileMode(sourceDirectory, originalMode);
        }
    }

    [TestMethod]
    public async Task PruningDoesNotOverwriteCorruptExternalEditsOrClaimThePinWasRemoved()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        directory.WriteState("{externally corrupted");
        File.Delete(path);

        controller.PruneMissingPinnedAppHosts();

        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.AreEqual("Unable to save AppHost history. The saved file was left unchanged.", controller.State.Status);
        Assert.AreEqual("{externally corrupted", File.ReadAllText(directory.StatePath));
        controller.RequestStart(path);
        Assert.IsEmpty(client.StartRequests);
        Assert.AreEqual("{externally corrupted", File.ReadAllText(directory.StatePath));
    }
}
