// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Tray.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using static Aspire.Tray.Tests.CliProtocolTests;

namespace Aspire.Tray.Tests;

[TestClass]
public class CliAppHostClientTests
{
    public TestContext TestContext { get; set; } = null!;

    public static bool SupportsShell => !OperatingSystem.IsWindows();

    [TestMethod]
    public void WatchOptsIntoTheVersionedContractWithoutAShell()
    {
        var executable = Path.GetFullPath("cli path/aspire");
        var startInfo = CliAppHostClient.CreateWatchStartInfo(executable);
        Assert.AreEqual(executable, startInfo.FileName);
        Assert.AreSequenceEqual(["ps", "--follow", "--format", "json", "--output", "snapshot", "--non-interactive", "--nologo"],
            startInfo.ArgumentList);
        Assert.IsFalse(startInfo.UseShellExecute);
        Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), startInfo.WorkingDirectory);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task StartUsesTheConfiguredCliWithoutCreatingADiscoveryStream()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("apphost.cs");
        using var cli = new FixtureCli("exit 0");
        IAppHostClient client = new CliAppHostClient(cli.Path);

        Assert.AreEqual(new StartResult(StartOutcome.Started, 0),
            await client.StartAsync(appHost, TestContext.CancellationToken));
        Assert.AreSequenceEqual(["start", "--apphost", appHost, "--non-interactive", "--nologo"], cli.ReadArguments());
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task EmptySnapshotIsLiveAndDisposingTheReaderCleansUpItsChild()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            exec /bin/sleep 60
            """);
        var client = new CliAppHostClient(cli.Path);
        var stream = client.WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Connecting, stream.Current.Discovery);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
        Assert.IsEmpty(stream.Current.AppHosts);
        using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));
        await stream.DisposeAsync();
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task EofKeepsTheLastSnapshotButMarksItDisconnected()
    {
        using var cli = new FixtureCli($"printf '%s\\n' '{Snapshot(Host(42))}'");
        var stream = new CliAppHostClient(cli.Path)
            .WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
        Assert.AreEqual(42, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
        Assert.AreEqual(42, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow("exit 0")]
    [DataRow("printf 'unsupported option\\n' >&2; exit 1")]
    [DataRow("printf '{\"version\":2,\"type\":\"snapshot\",\"appHosts\":[]}\\n'")]
    [DataRow("printf '{\"version\":1,\"type\":\"heartbeat\"}\\n'")]
    [DataRow("printf 'Unexpected diagnostic on stdout\\n'")]
    public async Task IncompatibleCliFailsClosedWithoutRetrying(string script)
    {
        using var cli = new FixtureCli(script);
        var stream = new CliAppHostClient(cli.Path)
            .WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Incompatible, stream.Current.Discovery);
        Assert.IsEmpty(stream.Current.AppHosts);
        Assert.IsFalse(await stream.MoveNextAsync());
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task HeartbeatsDoNotCreatePresentationUpdates()
    {
        using var cli = new FixtureCli($$"""
            printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            printf '{"version":1,"type":"heartbeat"}\n'
            printf '%s\n' '{{Snapshot(Host(42))}}'
            """);
        var stream = new CliAppHostClient(cli.Path)
            .WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsEmpty(stream.Current.AppHosts);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
        Assert.AreEqual(42, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task DiscoveryFailureNeverBecomesAnEmptyLiveList()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"error","errorCode":"discovery_failed"}\n'
            exit 1
            """);
        var stream = new CliAppHostClient(cli.Path)
            .WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task LimitFailureIsExplicitAndDoesNotRestartTheSameOversizedQuery()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"error","errorCode":"limit_exceeded"}\n'
            exit 1
            """);
        var stream = new CliAppHostClient(cli.Path)
            .WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.LimitExceeded, stream.Current.Discovery);
        Assert.IsFalse(await stream.MoveNextAsync());
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task ReconnectReplacesThePreviousListInOneSnapshot()
    {
        using var cli = new FixtureCli($$"""
            if [ -e "$0.attempt" ]; then
                printf '%s\n' '{{Snapshot(Host(43))}}'
                exec /bin/sleep 60
            fi
            printf 'first\n' > "$0.attempt"
            printf '%s\n' '{{Snapshot(Host(42))}}'
            """);
        var client = new CliAppHostClient(cli.Path, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(10), TimeProvider.System);
        var stream = client.WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(42, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Connecting, stream.Current.Discovery);
        Assert.AreEqual(42, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
        Assert.AreEqual(43, Assert.ContainsSingle(stream.Current.AppHosts).AppHostPid);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task QuietHungWatcherTimesOutAndItsProcessIsCleanedUp()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            exec /bin/sleep 60
            """);
        var client = new CliAppHostClient(cli.Path, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeProvider.System);
        var stream = client.WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task CancellationWhileConnectingJoinsTheWatcherChild()
    {
        using var cli = new FixtureCli("exec /bin/sleep 60");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var stream = new CliAppHostClient(cli.Path).WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await using var lifetime = stream.ConfigureAwait(true);
        Assert.IsTrue(await stream.MoveNextAsync());
        var next = stream.MoveNextAsync().AsTask();
        using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => next);
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShortLivedSessionsRetainExponentialBackoff(bool emitHeartbeat)
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            """ + (emitHeartbeat ? """

            printf '{"version":1,"type":"heartbeat"}\n'
            """ : ""));
        var time = new FakeTimeProvider();
        var client = new CliAppHostClient(cli.Path, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), time);
        await using var stream = client.WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Connecting, stream.Current.Discovery);

        foreach (var seconds in new[] { 1, 2, 4, 8, 10, 10 })
        {
            Assert.IsTrue(await stream.MoveNextAsync());
            Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
            Assert.IsTrue(await stream.MoveNextAsync());
            Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
            var reconnect = stream.MoveNextAsync().AsTask();
            time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            Assert.IsFalse(reconnect.IsCompleted);
            time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.IsTrue(await reconnect.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual(DiscoveryState.Connecting, stream.Current.Discovery);
        }
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostClientTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task SustainedHeartbeatResetsRetryBackoff()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            if [ -e "$0.attempt" ]; then
                while [ ! -e "$0.heartbeat" ]; do /bin/sleep 0.01; done
                printf '{"version":1,"type":"heartbeat"}\n'
                printf '{"version":1,"type":"snapshot","appHosts":[]}\n'
            fi
            printf 'first\n' > "$0.attempt"
            """);
        var time = new FakeTimeProvider();
        var client = new CliAppHostClient(cli.Path, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), time);
        await using var stream = client.WatchAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
        var reconnect = stream.MoveNextAsync().AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue(await reconnect.WaitAsync(TestContext.CancellationToken));
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);

        time.Advance(TimeSpan.FromSeconds(30));
        File.WriteAllText(cli.Path + ".heartbeat", "ready");
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Live, stream.Current.Discovery);
        Assert.IsTrue(await stream.MoveNextAsync());
        Assert.AreEqual(DiscoveryState.Disconnected, stream.Current.Discovery);
        reconnect = stream.MoveNextAsync().AsTask();
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.IsFalse(reconnect.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(await reconnect.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(DiscoveryState.Connecting, stream.Current.Discovery);
    }
}
