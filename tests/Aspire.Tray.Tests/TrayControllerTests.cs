// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;
using static Aspire.Tray.Tests.Helpers.TestAppHostClient;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayControllerTests
{
    [TestMethod]
    public async Task DistinguishesConnectingEmptyAndDisconnected()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        Assert.AreEqual(DiscoveryState.Connecting, controller.State.Discovery);
        Assert.AreEqual("Connecting to Aspire...", controller.State.Status);
        Assert.IsNull(controller.State.Notice);
        controller.Start();

        client.Publish(new([], DiscoveryState.Live));
        await WaitForStateAsync(controller, state => state.Discovery == DiscoveryState.Live);
        Assert.AreEqual("No AppHosts running", controller.State.Status);
        Assert.IsNull(controller.State.Notice);
        client.Publish(new([], DiscoveryState.Disconnected));
        await WaitForStateAsync(controller, state => state.Discovery == DiscoveryState.Disconnected);
        Assert.AreEqual("Discovery is unavailable. Reconnecting\u2026", controller.State.Status);
        Assert.AreEqual("Discovery is unavailable. Reconnecting\u2026", controller.State.Notice);
    }

    [TestMethod]
    [DataRow((int)DiscoveryState.Incompatible, "This tray does not match the installed Aspire CLI. Use the matching Aspire build.")]
    [DataRow((int)DiscoveryState.LimitExceeded, "Discovery limit exceeded: too many AppHosts or too much metadata.")]
    public async Task DiscoveryProblemsSetTheNotice(int discovery, string expected)
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();

        client.Publish(new([], (DiscoveryState)discovery));
        await WaitForStateAsync(controller, state => state.Discovery == (DiscoveryState)discovery);

        Assert.AreEqual(expected, controller.State.Notice);
    }

    [TestMethod]
    public async Task DifferentAppHostsCanStopConcurrentlyAndDuplicateStopsAreRejected()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        var first = Host(42);
        var second = Host(43);
        client.Publish(new([first, second], DiscoveryState.Live));
        controller.Start();
        await WaitForStateAsync(controller, state => state.AppHosts.Count == 2);

        controller.RequestStop(first.Id);
        Assert.AreEqual(first.Id, await client.NextStopAsync());
        Assert.IsTrue(controller.State.AppHosts[0].IsStopping);
        Assert.IsFalse(controller.State.AppHosts[0].CanStop);
        Assert.IsTrue(controller.State.AppHosts[1].CanStop);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStop(first.Id));

        controller.RequestStop(second.Id);
        Assert.AreEqual(second.Id, await client.NextStopAsync());
        AssertEx.All(controller.State.AppHosts, row => Assert.IsTrue(row.IsStopping));
        Assert.AreEqual("Stopping 2 AppHosts...", controller.State.Status);

        client.CompleteStop(second.Id, new(StopOutcome.Stopped, 0));
        await WaitForStateAsync(controller, state => !state.AppHosts[1].IsStopping);
        Assert.IsTrue(controller.State.AppHosts[0].IsStopping);
        Assert.IsFalse(controller.State.AppHosts[1].CanStop);
        Assert.AreEqual(2, controller.State.AppHosts.Count);

        client.CompleteStop(first.Id, new(StopOutcome.Stopped, 0));
        await WaitForStateAsync(controller, state => state.AppHosts.All(row => !row.IsStopping));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.GetDashboardUri(first.Id));
        client.Publish(new([], DiscoveryState.Live));
        await WaitForStateAsync(controller, state => state.AppHosts.Count == 0);
        Assert.AreSequenceEqual([first.Id, second.Id], client.Requests.ToArray());
    }

    [TestMethod]
    public async Task ActionsStayBoundToLifetimeAcrossReorderingAndReplacement()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        var first = Host(42);
        var second = Host(43);
        client.Publish(new([first, second], DiscoveryState.Live));
        controller.Start();
        await WaitForStateAsync(controller, state => state.AppHosts.Count == 2);

        var updated = first with { DashboardUrl = "https://localhost:5678/" };
        client.Publish(new([second, updated], DiscoveryState.Live));
        await WaitForStateAsync(controller, state => state.AppHosts[0].Id == second.Id);
        Assert.AreSame(updated, controller.RequireLiveInstance(first.Id));
        Assert.AreEqual("https://localhost:5678/", controller.GetDashboardUri(first.Id).AbsoluteUri);

        var replacement = Host(42, 2000);
        client.Publish(new([replacement, second], DiscoveryState.Live));
        await WaitForStateAsync(controller, state => state.AppHosts[0].Id == replacement.Id);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStop(first.Id));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.GetDashboardUri(first.Id));
        Assert.IsEmpty(client.Requests);

        controller.RequestStop(replacement.Id);
        Assert.AreEqual(replacement.Id, await client.NextStopAsync());
    }

    [TestMethod]
    public async Task ReconnectionAndMissingLifetimeDisableActionsWithoutLosingTheRows()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        var known = Host(42);
        var unknown = Host(43) with { ProcessStartTimeUnixMilliseconds = null };
        client.Publish(new([known, unknown], DiscoveryState.Live));
        controller.Start();
        await WaitForStateAsync(controller, state => state.AppHosts.Count == 2);
        Assert.IsTrue(controller.State.AppHosts[1].CanOpenDashboard);
        Assert.IsTrue(controller.State.AppHosts[1].IsRunning);
        Assert.AreEqual("1 AppHost needs attention", controller.State.Status);
        Assert.AreEqual(unknown.DashboardUri, controller.GetDashboardUri(unknown.Id));
        Assert.IsFalse(controller.State.AppHosts[1].CanStop);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStop(unknown.Id));

        client.Publish(new([known, unknown], DiscoveryState.Disconnected));
        await WaitForStateAsync(controller, state => state.Discovery == DiscoveryState.Disconnected);
        AssertEx.All(controller.State.AppHosts, row =>
        {
            Assert.IsFalse(row.CanOpenDashboard);
            Assert.IsFalse(row.CanStop);
        });
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.RequestStop(known.Id));
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.GetDashboardUri(known.Id));
        Assert.IsEmpty(client.Requests);
    }

    [TestMethod]
    public async Task FailureBelongsToItsRowAndRetryClearsIt()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await using var lifetime = controller.ConfigureAwait(true);
        var first = Host(42);
        var second = Host(43);
        client.Publish(new([first, second], DiscoveryState.Live));
        controller.Start();
        await WaitForStateAsync(controller, state => state.AppHosts.Count == 2);
        controller.RequestStop(first.Id);
        await client.NextStopAsync();
        client.CompleteStop(first.Id, new(StopOutcome.TimedOut, null));
        await WaitForStateAsync(controller, state => state.AppHosts[0].Error is not null);
        Assert.AreEqual("Stop timed out. The shutdown may still complete.", controller.State.AppHosts[0].Error);
        Assert.IsTrue(controller.State.AppHosts[0].IsRunning);
        Assert.IsTrue(controller.State.AppHosts[0].CanOpenDashboard);
        Assert.AreEqual(first.DashboardUri, controller.GetDashboardUri(first.Id));
        Assert.IsNull(controller.State.AppHosts[1].Error);
        Assert.IsTrue(controller.State.AppHosts[1].CanStop);

        controller.RequestStop(first.Id);
        Assert.AreEqual(first.Id, await client.NextStopAsync());
        Assert.IsNull(controller.State.AppHosts[0].Error);
        Assert.IsTrue(controller.State.AppHosts[0].IsStopping);
    }

    [TestMethod]
    public async Task QuitCancelsAndJoinsAllOwnedOperationsWithoutRequestingMoreStops()
    {
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        var first = Host(42);
        var second = Host(43);
        try
        {
            client.Publish(new([first, second], DiscoveryState.Live));
            controller.Start();
            await WaitForStateAsync(controller, state => state.AppHosts.Count == 2);
            controller.RequestStop(first.Id);
            controller.RequestStop(second.Id);
            await client.NextStopAsync();
            await client.NextStopAsync();
            await controller.DisposeAsync();
            Assert.IsTrue(client.WatchFinished.Task.IsCompletedSuccessfully);
            var finished = new[] { await client.NextFinishedStopAsync(), await client.NextFinishedStopAsync() };
            Assert.AreSequenceEqual([42, 43], finished.Select(id => id.AppHostPid).Order());
            Assert.AreEqual(2, client.Requests.Count);
            Assert.ThrowsExactly<ObjectDisposedException>(() => controller.RequestStop(first.Id));
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ControllerOwnsOnlyOneDiscoveryLoop()
    {
        var controller = new TrayController(new TestAppHostClient());
        await using var lifetime = controller.ConfigureAwait(true);
        controller.Start();
        Assert.ThrowsExactly<InvalidOperationException>(controller.Start);
    }
}
