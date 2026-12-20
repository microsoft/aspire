// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Shared;

namespace Aspire.Tray.Tests;

[TestClass]
public class CliProtocolTests
{
    [TestMethod]
    public void EmptySnapshotIsExplicitlyLive()
    {
        var snapshot = Parse("""{"version":1,"type":"snapshot","appHosts":[]}""");
        Assert.AreEqual(DiscoveryState.Live, snapshot.Discovery);
        Assert.IsEmpty(snapshot.AppHosts);
    }

    [TestMethod]
    public void CompleteSnapshotReplacesPriorInstancesAndDashboardData()
    {
        var first = Parse(Snapshot(Host(42), Host(43)));
        var second = Parse(Snapshot(Host(43) with { DashboardUrl = "https://localhost:5678/" }));
        Assert.AreSequenceEqual([42, 43], first.AppHosts.Select(host => host.AppHostPid));
        Assert.AreEqual(43, Assert.ContainsSingle(second.AppHosts).AppHostPid);
        Assert.AreEqual("https://localhost:5678/", second.AppHosts[0].DashboardUri?.AbsoluteUri);
    }

    [TestMethod]
    public void LifetimeIsPartOfIdentityButDashboardUrlIsNot()
    {
        var original = Parse(Snapshot(Host(42))).AppHosts[0];
        var updated = original with { DashboardUrl = "https://localhost:5678/" };
        var replacement = original with { ProcessStartTimeUnixMilliseconds = 2000 };
        Assert.AreEqual(original.Id, updated.Id);
        Assert.AreNotEqual(original.Id, replacement.Id);
    }

    [TestMethod]
    [DataRow(null, "Unknown")]
    [DataRow("healthy", "Healthy")]
    [DataRow("warning", "Warning")]
    [DataRow("unhealthy", "Unhealthy")]
    [DataRow("no_resources", "NoResources")]
    [DataRow("future-health", "Unknown")]
    public void OptionalHealthMapsWithoutChangingProcessIdentity(string? health, string expected)
    {
        var original = Assert.ContainsSingle(Parse(Snapshot(Host(42))).AppHosts);
        var updated = Assert.ContainsSingle(Parse(Snapshot(Host(42) with { Health = health })).AppHosts);

        Assert.AreEqual(expected, updated.Health.ToString());
        Assert.AreEqual(original.Id, updated.Id);
        Assert.AreEqual(expected == "Unknown", original == updated);
    }

    [TestMethod]
    public void OlderSnapshotWithoutHealthIsUnknown()
    {
        // Use an older producer's frame, not today's serializer with a default property.
        var path = JsonSerializer.Serialize(Path.GetFullPath("sample/apphost.cs"));
        var host = Assert.ContainsSingle(Parse(
            $$"""{"version":1,"type":"snapshot","appHosts":[{"appHostPath":{{path}},"appHostPid":42,"processStartTimeUnixMilliseconds":1000}]}""").AppHosts);

        Assert.AreEqual(AppHostHealth.Unknown, host.Health);
        Assert.AreEqual(42, host.AppHostPid);
        Assert.AreEqual(1000, host.ProcessStartTimeUnixMilliseconds);
    }

    [TestMethod]
    public void PathIdentityUsesPlatformCaseSemantics()
    {
        var host = Parse(Snapshot(Host(42))).AppHosts[0];
        var otherCase = host with { AppHostPath = host.AppHostPath.ToUpperInvariant() };
        Assert.AreEqual(OperatingSystem.IsWindows(), host.Id == otherCase.Id);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{broken")]
    [DataRow("""{"type":"snapshot","appHosts":[]}""")]
    [DataRow("""{"version":1,"appHosts":[]}""")]
    public void MalformedOrMissingRequiredFieldsAreRejected(string json)
    {
        Assert.ThrowsExactly<JsonException>(() => CliProtocol.ReadWatchMessage(json));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("""{"version":2,"type":"snapshot","appHosts":[]}""")]
    [DataRow("""{"version":1,"type":"snapshot"}""")]
    [DataRow("""{"version":1,"type":"running","appHosts":[]}""")]
    [DataRow("""{"version":1,"type":"heartbeat","appHosts":[]}""")]
    [DataRow("""{"version":1,"type":"error"}""")]
    public void UnsupportedOrConflictingFramesAreRejected(string json)
    {
        Assert.ThrowsExactly<CliProtocolException>(() => CliProtocol.ReadWatchMessage(json));
    }

    [TestMethod]
    public void UnknownAdditiveFieldsDoNotBreakTheProtocol()
    {
        var snapshot = Parse("""{"version":1,"type":"snapshot","appHosts":[],"futureField":true}""");
        Assert.IsEmpty(snapshot.AppHosts);
        Assert.AreEqual(DiscoveryState.Live, snapshot.Discovery);
    }

    [TestMethod]
    public void FailureIsNotAnEmptySnapshot()
    {
        var message = CliProtocol.ReadWatchMessage("""{"version":1,"type":"error","errorCode":"discovery_failed"}""");
        Assert.AreEqual("error", message.Type);
        Assert.IsNull(message.AppHosts);
        Assert.ThrowsExactly<CliProtocolException>(() => CliProtocol.ReadSnapshot(message));
    }

    [TestMethod]
    public void InvalidIdentityAndDuplicateProcessesAreRejected()
    {
        var invalid = new[]
        {
            Host(0), Host(-1), Host(42) with { AppHostPath = "relative" },
            Host(42) with { ProcessStartTimeUnixMilliseconds = 0 },
            Host(42) with { AppHostPath = Path.GetFullPath("apphost.cs") + "\0" }
        };
        foreach (var host in invalid)
        {
            Assert.ThrowsExactly<CliProtocolException>(() => Parse(Snapshot(host)));
        }
        Assert.ThrowsExactly<CliProtocolException>(() => Parse(Snapshot(Host(42), Host(42))));
        Assert.ThrowsExactly<CliProtocolException>(() => Parse(Snapshot(Host(42), Host(42) with { ProcessStartTimeUnixMilliseconds = null })));
    }

    [TestMethod]
    public void OneProcessCanHostAppHostsForSeveralPaths()
    {
        var other = Path.GetFullPath("other.cs");
        var snapshot = Parse(Snapshot(Host(42), Host(42) with { AppHostPath = other }));
        Assert.AreSequenceEqual(
            new[] { (Path.GetFullPath("sample/apphost.cs"), 42), (other, 42) }.OrderBy(host => host.Item1, StringComparer.Ordinal),
            snapshot.AppHosts.Select(host => (host.AppHostPath, host.AppHostPid)));
    }

    [TestMethod]
    public void UnavailableLifetimeIsDisplayableWithoutInventingAnIdentity()
    {
        var host = Assert.ContainsSingle(Parse(Snapshot(Host(42) with { ProcessStartTimeUnixMilliseconds = null })).AppHosts);
        Assert.IsNull(host.Id.ProcessStartTimeUnixMilliseconds);
    }

    [TestMethod]
    public void HostLimitIsInclusiveAndNeverTruncatesAList()
    {
        var hosts = Enumerable.Range(1, TrayCliProtocol.MaximumAppHosts).Select(Host).ToArray();
        Assert.AreEqual(TrayCliProtocol.MaximumAppHosts, Parse(Snapshot(hosts)).AppHosts.Count);
        Assert.ThrowsExactly<CliProtocolException>(() => Parse(Snapshot([.. hosts, Host(hosts.Length + 1)])));
    }

    [TestMethod]
    [DataRow("""{"version":2,"outcome":"stopped","exitCode":0}""")]
    [DataRow("""{"version":1,"outcome":"stopped","exitCode":7}""")]
    [DataRow("""{"version":1,"outcome":"not_found","exitCode":0}""")]
    [DataRow("""{"version":1,"outcome":"future_outcome","exitCode":7}""")]
    public void StopResultMustHaveAKnownVersionOutcomeAndConsistentSuccess(string json)
    {
        Assert.ThrowsExactly<CliProtocolException>(() => CliProtocol.ReadStopMessage(json));
    }

    [TestMethod]
    public async Task NdjsonHandlesCrLfEmptyLinesAndUnterminatedLastLine()
    {
        Assert.AreSequenceEqual(["{}", """{"type":"heartbeat"}""", "{}"], await LinesAsync("{}\r\n\n{\"type\":\"heartbeat\"}\n{}"));
    }

    [TestMethod]
    public async Task MessageLimitIsInclusive()
    {
        var value = new string('x', TrayCliProtocol.MaximumMessageLength);
        Assert.AreSequenceEqual([value], await LinesAsync(value + "\n"));
        Assert.AreSequenceEqual([value], await LinesAsync(value + "\r\n"));
        await Assert.ThrowsExactlyAsync<CliProtocolException>(() => LinesAsync(value + "x\n"));
        await Assert.ThrowsExactlyAsync<CliProtocolException>(() => LinesAsync(value + "\rx\n"));
    }

    internal static TrayAppHost Host(int pid) => new()
    {
        AppHostPath = Path.GetFullPath("sample/apphost.cs"),
        AppHostPid = pid,
        ProcessStartTimeUnixMilliseconds = 1000,
        DashboardUrl = "https://localhost:1234/"
    };

    internal static string Snapshot(params TrayAppHost[] hosts)
        => JsonSerializer.Serialize(new TrayWatchMessage
        {
            Version = TrayCliProtocol.Version,
            Type = "snapshot",
            AppHosts = hosts
        }, TrayCliJsonContext.Default.TrayWatchMessage);

    private static AppHostSnapshot Parse(string json) => CliProtocol.ReadSnapshot(CliProtocol.ReadWatchMessage(json));

    private static async Task<List<string>> LinesAsync(string text)
    {
        using var reader = new StringReader(text);
        var lines = new List<string>();
        await foreach (var line in CliProtocol.ReadLinesAsync(reader, TestContext.Current!.CancellationToken).ConfigureAwait(true))
        {
            lines.Add(line);
        }
        return lines;
    }
}
