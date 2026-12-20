// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;
using Aspire.Tests.Utils;
using Microsoft.Extensions.Time.Testing;
using static Aspire.Tray.Tests.Helpers.TestAppHostClient;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayControllerSavedStateTests(TestContext output)
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task UnobservedStartExpiresAndAllowsExplicitRetry(bool successful, bool pinned)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var time = new FakeTimeProvider();
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.SetPinned(path, pinned);
        controller.RequestStart(path);
        await client.NextStartAsync();

        // The deadline must not release a still-running CLI command.
        time.Advance(TrayController.StartReconciliationTimeout);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
        var previous = controller.State;
        client.CompleteStart(path, new(successful ? StartOutcome.Started : StartOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => !ReferenceEquals(previous, state));
        time.Advance(TrayController.StartReconciliationTimeout - TimeSpan.FromSeconds(1));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
        time.Advance(TimeSpan.FromSeconds(1));

        await WaitForStateAsync(controller, state => state.AppHosts.Concat(state.RecentAppHosts).Any(row => row.CanStart));
        var row = Assert.ContainsSingle(controller.State.AppHosts.Concat(controller.State.RecentAppHosts));
        Assert.AreEqual("Start was not confirmed by discovery. The AppHost may still start; check before retrying.", row.Error);
        Assert.IsFalse(row.IsStarting);
        Assert.IsFalse(row.IsRunning);
        Assert.IsFalse(controller.State.HasActiveAppHosts);
        Assert.AreSequenceEqual([path], client.StartRequests.ToArray());

        controller.RequestStart(path);
        Assert.AreEqual(path, await client.NextStartAsync());
        row = Assert.ContainsSingle(controller.State.AppHosts.Concat(controller.State.RecentAppHosts));
        Assert.IsTrue(row.IsStarting);
        Assert.IsFalse(row.CanStart);
        Assert.IsNull(row.Error);
        Assert.AreSequenceEqual([path, path], client.StartRequests.ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExpiredStartCannotRetryDuringDisconnectAndLateDiscoveryWins(bool successful)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var time = new FakeTimeProvider();
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        var previous = controller.State;
        client.CompleteStart(path, new(successful ? StartOutcome.Started : StartOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => !ReferenceEquals(previous, state));
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Disconnected));
        time.Advance(TrayController.StartReconciliationTimeout);
        await WaitForStateAsync(controller, state => state.RecentAppHosts.SingleOrDefault()?.Error ==
            "Start was not confirmed by discovery. The AppHost may still start; check before retrying.");
        Assert.IsFalse(Assert.ContainsSingle(controller.State.RecentAppHosts).CanStart);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));

        var running = Host(42) with { AppHostPath = path };
        await client.PublishAndWaitAsync(controller, new([running], DiscoveryState.Live));
        var row = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(running.Id, row.Id);
        Assert.IsTrue(row.IsRunning);
        Assert.IsTrue(row.CanOpenDashboard);
        Assert.IsNull(row.Error);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
        Assert.AreSequenceEqual([path], client.StartRequests.ToArray());
    }

    [TestMethod]
    public async Task ClearedHistoryStillReportsUnconfirmedStartAndClearsErrorOnDiscovery()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var time = new FakeTimeProvider();
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        client.CompleteStart(path, new(StartOutcome.Started, 0));
        await WaitForStateAsync(controller, state => state.RecentAppHosts.Count == 0);
        controller.ClearRecent();
        time.Advance(TrayController.StartReconciliationTimeout);
        await WaitForStateAsync(controller, state => state.Status ==
            "Start was not confirmed by discovery. The AppHost may still start; check before retrying.");
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsFalse(controller.State.HasActiveAppHosts);

        await client.PublishAndWaitAsync(controller, new([Host(42) with { AppHostPath = path }], DiscoveryState.Live));
        Assert.IsNull(Assert.ContainsSingle(controller.State.AppHosts).Error);
        Assert.IsTrue(controller.State.HasActiveAppHosts);
    }

    [TestMethod]
    public async Task StartingRecentAppHostStaysVisibleInTrayStatusUntilDiscovered()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var path = Path.Combine(workspace.Path, "apphost.cs");
        File.WriteAllText(path, "");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        controller.RequestStart(path);
        await client.NextStartAsync();
        client.CompleteStart(path, new(StartOutcome.Started, 0));
        await WaitForStateAsync(controller, state => state.RecentAppHosts.Count == 0);

        Assert.IsTrue(controller.State.HasActiveAppHosts);
        Assert.AreEqual(1, controller.State.StartingAppHostCount);
        Assert.AreEqual(TrayIconStatus.Starting, TrayIconStatusRules.Get(controller.State));
        Assert.AreEqual(("Starting 1 AppHost...", TrayPanelPalette.Light.Warning),
            TrayPanelPresentation.GetHeaderStatus(controller.State, TrayPanelPalette.Light));

        var existing = Host(41);
        await client.PublishAndWaitAsync(controller, new([existing], DiscoveryState.Live));

        var state = controller.State;
        var header = TrayPanelPresentation.GetHeaderStatus(state, TrayPanelPalette.Light);
        Assert.AreEqual(("1 running · 1 starting", TrayPanelPalette.Light.Warning), header);
        Assert.AreEqual(header.Text, new TrayPanel(state, TrayPanelPalette.Light).Scene.Accessibility
            .Single(element => element.Key.Label == "header.status").Name);

        await client.PublishAndWaitAsync(controller, new([existing, Host(42) with { AppHostPath = path }], DiscoveryState.Live));

        Assert.AreEqual(0, controller.State.StartingAppHostCount);
        Assert.AreEqual(TrayIconStatus.Running, TrayIconStatusRules.Get(controller.State));
        Assert.AreEqual(("2 running", TrayPanelPalette.Light.Success),
            TrayPanelPresentation.GetHeaderStatus(controller.State, TrayPanelPalette.Light));
    }

    [TestMethod]
    public async Task ObservedStartDeadlineCannotChangeAReplacementStart()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var time = new FakeTimeProvider();
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        client.CompleteStart(path, new(StartOutcome.Started, 0));
        await WaitForStateAsync(controller, state => state.RecentAppHosts.Count == 0);
        await client.PublishAndWaitAsync(controller, new([Host(42) with { AppHostPath = path }], DiscoveryState.Live));
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        time.Advance(TrayController.StartReconciliationTimeout);
        var row = Assert.ContainsSingle(controller.State.RecentAppHosts);
        Assert.IsTrue(row.IsStarting);
        Assert.IsFalse(row.CanStart);
        Assert.IsNull(row.Error);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QuitCancelsStartReconciliationWithoutWaitingForDeadline(bool successful)
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var time = new FakeTimeProvider();
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        var previous = controller.State;
        client.CompleteStart(path, new(successful ? StartOutcome.Started : StartOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => !ReferenceEquals(previous, state));

        await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.IsTrue(client.WatchFinished.Task.IsCompletedSuccessfully);
        Assert.IsEmpty(client.Requests);
        Assert.AreSequenceEqual([path], client.StartRequests.ToArray());
    }

    [TestMethod]
    public async Task SavedHistoryAndPinsReloadWithoutLiveIdentityOrStartingAnything()
    {
        using var directory = new TestTrayStateDirectory();
        var pinned = directory.CreateAppHost("pinned/apphost.cs");
        var recent = directory.CreateAppHost("recent/apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(pinned).Remember(recent).SetPinned(pinned, true));
        var client = new TestAppHostClient();
        var controller = new TrayController(client, new FileTraySavedStateStore(directory.StatePath));
        await using var lifetime = controller.ConfigureAwait(true);

        var row = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(new AppHostInfo(pinned, 0, null).Id, row.Id);
        Assert.AreEqual(pinned, row.Id.AppHostPath);
        Assert.IsTrue(row.IsPinned);
        Assert.IsFalse(row.IsRunning);
        Assert.IsFalse(row.CanStop);
        Assert.IsFalse(row.CanOpenDashboard);
        Assert.AreEqual(AppHostHealth.Unknown, row.Health);
        Assert.AreEqual(recent, Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
        Assert.IsFalse(controller.State.HasActiveAppHosts);
        Assert.IsEmpty(client.StartRequests);

        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).CanStart);
        Assert.IsTrue(Assert.ContainsSingle(controller.State.RecentAppHosts).CanStart);
        Assert.IsEmpty(client.StartRequests);
    }

    [TestMethod]
    public async Task PinTracksLiveAndStoppedInstancesWithoutDuplicatingRecentEntries()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("MyPinnedProject/AppHost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var first = Host(42) with { AppHostPath = path, Health = AppHostHealth.Healthy };
        await client.PublishAndWaitAsync(controller, new([first], DiscoveryState.Live));
        controller.SetPinned(path, true);

        var live = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(path, live.Id.AppHostPath);
        Assert.IsTrue(live.IsPinned);
        Assert.IsTrue(live.IsRunning);
        Assert.IsFalse(live.CanStart);
        Assert.AreEqual(AppHostHealth.Healthy, live.Health);
        Assert.IsEmpty(controller.State.RecentAppHosts);

        controller.RequestStop(first.Id);
        await client.NextStopAsync();
        client.CompleteStop(first.Id, new(StopOutcome.Stopped, 0));
        await WaitForStateAsync(controller, state => !state.AppHosts[0].IsStopping);
        Assert.IsFalse(controller.State.AppHosts[0].IsRunning);
        Assert.IsFalse(controller.State.AppHosts[0].CanStart);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        var offline = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(path, offline.Id.AppHostPath);
        Assert.IsTrue(offline.IsPinned);
        Assert.IsTrue(offline.CanStart);
        Assert.IsFalse(offline.IsRunning);
        Assert.IsFalse(offline.CanStop);
        Assert.AreEqual(AppHostHealth.Unknown, offline.Health);
        Assert.AreEqual(0, offline.Id.AppHostPid);
        Assert.IsNull(offline.Id.ProcessStartTimeUnixMilliseconds);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStop(offline.Id));
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsFalse(controller.State.HasActiveAppHosts);

        var replacement = Host(43, 2000) with { AppHostPath = path, Health = AppHostHealth.Warning };
        await client.PublishAndWaitAsync(controller, new([replacement], DiscoveryState.Live));
        Assert.AreEqual(replacement.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        Assert.IsTrue(controller.State.AppHosts[0].IsPinned);
        Assert.AreEqual(AppHostHealth.Warning, controller.State.AppHosts[0].Health);
        Assert.IsEmpty(controller.State.RecentAppHosts);

        controller.SetPinned(path, false);
        Assert.IsFalse(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.IsEmpty(controller.State.AppHosts);
        Assert.AreEqual(path, Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
    }

    [TestMethod]
    public async Task MultipleLiveInstancesShareOnePinAndOneRecentPath()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var first = Host(42) with { AppHostPath = path };
        var second = Host(43) with { AppHostPath = path };
        await client.PublishAndWaitAsync(controller, new([first, second], DiscoveryState.Live));
        controller.SetPinned(first.AppHostPath, true);
        Assert.AreSequenceEqual([first.Id, second.Id], controller.State.AppHosts.Select(host => host.Id));
        AssertEx.All(controller.State.AppHosts, row => Assert.IsTrue(row.IsPinned));
        Assert.IsEmpty(controller.State.RecentAppHosts);

        await client.PublishAndWaitAsync(controller, new([second], DiscoveryState.Live));
        Assert.AreEqual(second.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.AreEqual(0, Assert.ContainsSingle(controller.State.AppHosts).Id.AppHostPid);
        controller.SetPinned(first.AppHostPath, false);
        Assert.AreEqual(first.Id.AppHostPath, Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
    }

    [TestMethod]
    public async Task ClearingRecentsPreservesPinsAndHeartbeatsDoNotResurrectHistory()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var store = new MemoryTraySavedStateStore();
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var host = Host(42) with { AppHostPath = path };
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        controller.SetPinned(host.AppHostPath, true);
        controller.ClearRecent();

        Assert.IsFalse(controller.State.CanClearRecent);
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        Assert.AreSequenceEqual([new SavedAppHost(host.AppHostPath, true, false)], store.Load().AppHosts);
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Disconnected));
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        Assert.IsFalse(controller.State.CanClearRecent);

        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.IsTrue(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        controller.SetPinned(host.AppHostPath, false);
        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);

        var replacement = Host(42, 2000) with { AppHostPath = path };
        await client.PublishAndWaitAsync(controller, new([replacement], DiscoveryState.Live));
        Assert.IsTrue(controller.State.CanClearRecent);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.AreEqual(host.Id.AppHostPath, Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
    }

    [TestMethod]
    public async Task RecentMenuFiltersMainPathsAndUsesBoundedMostRecentOrder()
    {
        using var directory = new TestTrayStateDirectory();
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var hosts = Enumerable.Range(1, 25).Select(pid => Host(pid) with
        {
            AppHostPath = directory.CreateAppHost($"sample-{pid}/apphost.cs")
        }).ToArray();
        foreach (var host in hosts)
        {
            await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        }
        Assert.AreEqual(hosts[^1].Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        Assert.AreSequenceEqual(hosts.Skip(15).SkipLast(1).Reverse().Select(host => host.Id.AppHostPath),
            controller.State.RecentAppHosts.Select(host => host.Id.AppHostPath));

        controller.SetPinned(hosts[10].AppHostPath, true);
        Assert.AreSequenceEqual([hosts[^1].Id.AppHostPath, hosts[10].Id.AppHostPath], controller.State.AppHosts.Select(host => host.Id.AppHostPath));
        Assert.AreSequenceEqual(hosts.Skip(15).SkipLast(1).Reverse().Select(host => host.Id.AppHostPath),
            controller.State.RecentAppHosts.Select(host => host.Id.AppHostPath));

        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        Assert.AreEqual(hosts[10].Id.AppHostPath, Assert.ContainsSingle(controller.State.AppHosts).Id.AppHostPath);
        Assert.AreSequenceEqual(hosts.Skip(15).Reverse().Select(host => host.Id.AppHostPath),
            controller.State.RecentAppHosts.Select(host => host.Id.AppHostPath));
    }

    [TestMethod]
    public async Task TimedOutStartGainsDashboardWhenTheRunningAppHostIsDiscovered()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        controller.RequestStart(path);
        Assert.AreEqual(path, await client.NextStartAsync());
        client.CompleteStart(path, new(StartOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => state.RecentAppHosts.Single().Error is not null);
        var timedOut = Assert.ContainsSingle(controller.State.RecentAppHosts);
        Assert.IsFalse(timedOut.IsRunning);
        Assert.IsFalse(timedOut.CanOpenDashboard);
        Assert.AreEqual("1 AppHost needs attention", controller.State.Status);

        var running = Host(42) with { AppHostPath = path, Health = AppHostHealth.Unhealthy };
        await client.PublishAndWaitAsync(controller, new([running], DiscoveryState.Live));

        var row = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.IsTrue(row.IsRunning);
        Assert.IsTrue(row.CanOpenDashboard);
        Assert.AreEqual(AppHostHealth.Unhealthy, row.Health);
        Assert.AreEqual(running.DashboardUri, controller.GetDashboardUri(running.Id));
        Assert.IsEmpty(controller.State.RecentAppHosts);
    }

    [TestMethod]
    public async Task StartsAreExplicitConcurrentByPathAndWaitForDiscoveryBeforeRetry()
    {
        using var directory = new TestTrayStateDirectory();
        var first = directory.CreateAppHost("first/apphost.cs");
        var second = directory.CreateAppHost("second/apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        controller.RequestStart(first);
        Assert.AreEqual(first, await client.NextStartAsync());
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(Path.Combine(Path.GetDirectoryName(first)!, ".", "apphost.cs")));
        controller.RequestStart(second);
        Assert.AreEqual(second, await client.NextStartAsync());
        Assert.AreSequenceEqual([first, second], client.StartRequests.ToArray());
        AssertEx.All(controller.State.RecentAppHosts, row =>
        {
            Assert.IsTrue(row.IsStarting);
            Assert.IsFalse(row.CanStart);
            Assert.IsFalse(row.IsRunning);
        });
        Assert.AreEqual("Starting 2 AppHosts...", controller.State.Status);
        Assert.AreEqual(2, controller.State.StartingAppHostCount);
        Assert.AreEqual(("2 starting", TrayPanelPalette.Light.Warning),
            TrayPanelPresentation.GetHeaderStatus(controller.State, TrayPanelPalette.Light));

        client.CompleteStart(first, new(StartOutcome.Started, 0));
        await WaitForStateAsync(controller, state => state.RecentAppHosts.Count == 1);
        Assert.AreEqual(2, controller.State.StartingAppHostCount);
        Assert.AreEqual(("2 starting", TrayPanelPalette.Light.Warning),
            TrayPanelPresentation.GetHeaderStatus(controller.State, TrayPanelPalette.Light));
        Assert.AreEqual(IdentityPath(second), Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(first));
        var running = Host(42) with { AppHostPath = first };
        await client.PublishAndWaitAsync(controller, new([running], DiscoveryState.Live));
        Assert.AreEqual(running.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(first));
        Assert.AreEqual(IdentityPath(second), Assert.ContainsSingle(controller.State.RecentAppHosts).Id.AppHostPath);
        Assert.AreSequenceEqual([first, second], client.StartRequests.ToArray());
    }

    [TestMethod]
    public async Task StartingAMissingPinRemovesItsHistoryWithoutPromptingOrLaunching()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("missing/apphost.cs");
        var client = new TestAppHostClient();
        var store = new MemoryTraySavedStateStore();
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        var controller = new TrayController(client, store);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        File.Delete(path);

        controller.RequestStart(path);
        Assert.ThrowsExactly<ArgumentException>(() => controller.RequestStart("relative/apphost.cs"));
        Assert.IsEmpty(controller.State.AppHosts);
        Assert.IsEmpty(controller.State.RecentAppHosts);
        Assert.IsEmpty(store.Load().AppHosts);
        Assert.AreEqual("No AppHosts running", controller.State.Status);
        Assert.IsEmpty(client.StartRequests);
    }

    [TestMethod]
    public async Task DisconnectedAndUnknownHealthNeverMeanStoppedOrSafeToStart()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var host = Host(42) with { AppHostPath = path, Health = AppHostHealth.Unknown };
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Disconnected));

        var row = Assert.ContainsSingle(controller.State.AppHosts);
        Assert.AreEqual(host.Id, row.Id);
        Assert.IsTrue(row.IsRunning);
        Assert.IsTrue(controller.State.HasActiveAppHosts);
        Assert.IsFalse(row.CanStart);
        Assert.AreEqual(AppHostHealth.Unknown, row.Health);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
        Assert.IsEmpty(client.StartRequests);
    }

    [TestMethod]
    public async Task StartFailuresAreSafeAndRetryClearsOnlyTheSelectedFailure()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();
        client.FailStart(path, new InvalidOperationException("https://localhost/?token=private"));
        await WaitForStateAsync(controller, state => state.RecentAppHosts[0].Error is not null);
        Assert.AreEqual("Unable to start AppHost.", Assert.ContainsSingle(controller.State.RecentAppHosts).Error);
        Assert.IsTrue(controller.State.RecentAppHosts[0].CanStart);

        controller.RequestStart(path);
        await client.NextStartAsync();
        Assert.IsNull(Assert.ContainsSingle(controller.State.RecentAppHosts).Error);
        client.CompleteStart(path, new(StartOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => state.RecentAppHosts[0].Error is not null);
        Assert.AreEqual("Start timed out. The AppHost may still start; wait for discovery before retrying.",
            Assert.ContainsSingle(controller.State.RecentAppHosts).Error);
        Assert.IsFalse(controller.State.RecentAppHosts[0].CanStart);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStart(path));
    }

    [TestMethod]
    public async Task CorruptSavedStateIsVisibleAndPreservedWhileDiscoveryContinues()
    {
        using var directory = new TestTrayStateDirectory();
        directory.WriteState("{corrupt");
        var client = new TestAppHostClient();
        var controller = new TrayController(client, new FileTraySavedStateStore(directory.StatePath));
        await using var lifetime = controller.ConfigureAwait(true);
        Assert.AreEqual("Unable to load saved AppHosts. The saved file was left unchanged.", controller.State.Status);
        controller.Start();
        var host = Host(42);
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));

        Assert.AreEqual(host.Id, Assert.ContainsSingle(controller.State.AppHosts).Id);
        Assert.AreEqual("Unable to save AppHost history. The saved file was left unchanged.", controller.State.Status);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.SetPinned(host.AppHostPath, true));
        Assert.IsFalse(Assert.ContainsSingle(controller.State.AppHosts).IsPinned);
        Assert.AreEqual("{corrupt", File.ReadAllText(directory.StatePath));
    }

    [TestMethod]
    public async Task StatusNoticeShowsErrorsAndDiscoveryFailuresWithoutExposingRoutineCounts()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        var host = Host(42);
        await client.PublishAndWaitAsync(controller, new([host], DiscoveryState.Live));

        controller.ReportActionError("Unable to open the dashboard.");
        Assert.AreEqual("Unable to open the dashboard.", controller.State.Status);
        controller.GetDashboardUri(host.Id);

        controller.RequestStop(host.Id);
        await client.NextStopAsync();
        client.CompleteStop(host.Id, new(StopOutcome.Failed, 7));
        await WaitForStateAsync(controller, state => state.AppHosts[0].Error is not null);
        Assert.AreEqual("1 AppHost needs attention", controller.State.Status);

        controller.RequestStop(host.Id);
        await client.NextStopAsync();
        client.CompleteStop(host.Id, new(StopOutcome.Stopped, 0));
        await WaitForStateAsync(controller, state => !state.AppHosts[0].IsStopping);
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));

        var replacement = Host(42, 2000);
        await client.PublishAndWaitAsync(controller, new([replacement], DiscoveryState.Live));
        await client.PublishAndWaitAsync(controller, new([replacement], DiscoveryState.Disconnected));
        Assert.AreEqual("Discovery is unavailable. Reconnecting\u2026", controller.State.Status);
        await client.PublishAndWaitAsync(controller, new([replacement], DiscoveryState.Incompatible));
        Assert.AreEqual("This tray does not match the installed Aspire CLI. Use the matching Aspire build.", controller.State.Status);
    }

    [TestMethod]
    public async Task QuitCancelsAndJoinsStartsWithoutStoppingAppHosts()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        await client.PublishAndWaitAsync(controller, new([], DiscoveryState.Live));
        controller.RequestStart(path);
        await client.NextStartAsync();

        await controller.DisposeAsync();

        Assert.AreEqual(path, await client.NextFinishedStartAsync());
        Assert.IsTrue(client.WatchFinished.Task.IsCompletedSuccessfully);
        Assert.IsEmpty(client.Requests);
        Assert.AreSequenceEqual([path], client.StartRequests.ToArray());
        Assert.ThrowsExactly<ObjectDisposedException>(() => controller.RequestStart(path));
    }

    private static string IdentityPath(string path) => new AppHostInfo(path, 0, null).Id.AppHostPath;
}
