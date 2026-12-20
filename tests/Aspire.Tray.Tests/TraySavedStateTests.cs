// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TraySavedStateTests
{
    [TestMethod]
    public void AppHostFixtureReturnsNormalizedPaths()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("project/./apphost.cs");

        Assert.AreEqual(Path.GetFullPath(path), path);
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public void StateReloadPreservesPathsRecencyAndPinFlags()
    {
        using var directory = new TestTrayStateDirectory();
        var first = directory.CreateAppHost("first/apphost.cs");
        var second = directory.CreateAppHost("second/apphost.cs");
        var saved = TraySavedState.Empty.Remember(first).Remember(second).SetPinned(first, true);
        new FileTraySavedStateStore(directory.StatePath).Save(saved);

        var reloaded = new FileTraySavedStateStore(directory.StatePath).Load();

        Assert.AreSequenceEqual(saved.AppHosts, reloaded.AppHosts);
        using var json = JsonDocument.Parse(File.ReadAllText(directory.StatePath));
        Assert.AreSequenceEqual(["appHosts"], json.RootElement.EnumerateObject().Select(property => property.Name));
        AssertEx.All(json.RootElement.GetProperty("appHosts").EnumerateArray(), host =>
            Assert.AreSequenceEqual(["appHostPath", "isPinned", "isRecent"], host.EnumerateObject().Select(property => property.Name)));
        Assert.AreSequenceEqual([directory.StatePath], Directory.GetFiles(Path.GetDirectoryName(directory.StatePath)!));
    }

    [TestMethod]
    public void RecentHistoryIsBoundedWithoutEvictingPins()
    {
        var paths = Enumerable.Range(0, 30).Select(index => Path.GetFullPath($"project-{index}/apphost.cs")).ToArray();
        var saved = TraySavedState.Empty.Remember(paths[0]).SetPinned(paths[0], true);
        foreach (var path in paths.Skip(1))
        {
            saved = saved.Remember(path);
        }

        Assert.AreSequenceEqual(paths.TakeLast(10).Reverse(), saved.AppHosts.Where(host => host.IsRecent).Select(host => host.AppHostPath));
        Assert.AreEqual(new SavedAppHost(paths[0], true, false), saved.AppHosts.Single(host => host.IsPinned));
        Assert.AreEqual(11, saved.AppHosts.Count);

        saved = saved.Remember(paths[20]);
        Assert.AreEqual(paths[20], saved.AppHosts[0].AppHostPath);
        Assert.AreEqual(10, saved.AppHosts.Count(host => host.IsRecent));
        Assert.AreEqual(11, saved.AppHosts.Count);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(10)]
    [DataRow(50)]
    public void ConfiguredHistoryLimitsPreservePins(int limit)
    {
        var paths = Enumerable.Range(0, 52).Select(index => Path.GetFullPath($"project-{index}/apphost.cs")).ToArray();
        var state = TraySavedState.Empty.SetPinned(paths[0], true);
        foreach (var path in paths)
        {
            state = state.Remember(path, limit);
        }

        Assert.AreSequenceEqual(paths.TakeLast(limit).Reverse(), state.AppHosts.Where(host => host.IsRecent).Select(host => host.AppHostPath));
        Assert.AreEqual(new SavedAppHost(paths[0], true, false), Assert.ContainsSingle(host => host.IsPinned, state.AppHosts));
        Assert.AreEqual(limit + 1, state.AppHosts.Count);
    }

    [TestMethod]
    public void RetiredStopPreferenceIsAcceptedOnReadButNeverWritten()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        // An earlier build's file: {"appHosts":[...],"confirmStop":false}.
        directory.WriteState($$"""{"appHosts":[{"appHostPath":{{JsonSerializer.Serialize(path)}},"isPinned":true,"isRecent":true}],"confirmStop":false}""");

        var loaded = new FileTraySavedStateStore(directory.StatePath).Load();
        new FileTraySavedStateStore(directory.StatePath).Save(loaded);

        Assert.AreSequenceEqual([new SavedAppHost(path, true, true)], loaded.AppHosts);
        using var json = JsonDocument.Parse(File.ReadAllText(directory.StatePath));
        Assert.AreSequenceEqual(["appHosts"], json.RootElement.EnumerateObject().Select(property => property.Name));
    }

    [TestMethod]
    [DataRow(20)]
    [DataRow(50)]
    public void FileStoreAcceptsOldAndMaximumHistoryCounts(int count)
    {
        using var directory = new TestTrayStateDirectory();
        var paths = Enumerable.Range(0, count).Select(index => Path.GetFullPath($"project-{index}/apphost.cs")).ToArray();
        var state = new TraySavedState(paths.Select(path => new SavedAppHost(path, false, true)).ToArray());
        new FileTraySavedStateStore(directory.StatePath).Save(state);

        Assert.AreSequenceEqual(state.AppHosts, new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
    }

    [TestMethod]
    public void FileStoreRejectsHistoryOverFiftyWithoutLosingTheExistingFile()
    {
        using var directory = new TestTrayStateDirectory();
        var state = new TraySavedState(Enumerable.Range(0, 51)
            .Select(index => new SavedAppHost(Path.GetFullPath($"project-{index}/apphost.cs"), false, true)).ToArray());
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty);
        var contents = File.ReadAllText(directory.StatePath);

        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(state));
        Assert.AreEqual(contents, File.ReadAllText(directory.StatePath));
    }

    [TestMethod]
    public void SavedStateUsesPlatformPathComparisonWithoutLosingPins()
    {
        using var directory = new TestTrayStateDirectory();
        var original = directory.CreateAppHost("project/apphost.cs");
        var differentlyCased = Path.Combine(Path.GetDirectoryName(original)!, "APPHOST.CS");
        var saved = TraySavedState.Empty.Remember(original).SetPinned(original, true).Remember(differentlyCased);

        SavedAppHost[] expected = OperatingSystem.IsWindows()
            ? [new(differentlyCased, true, true)]
            : [new(differentlyCased, false, true), new(original, true, true)];
        Assert.AreSequenceEqual(expected, saved.AppHosts);

        new FileTraySavedStateStore(directory.StatePath).Save(saved);
        Assert.AreSequenceEqual(expected, new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.AreSequenceEqual(expected.Select(host => host with { IsPinned = false }).ToArray(),
            saved.SetPinned(original, false).AppHosts);
    }

    [TestMethod]
    public void ClearAndRemoveRecentPreservePinsIncludingMissingFiles()
    {
        using var directory = new TestTrayStateDirectory();
        var missing = Path.GetFullPath("deleted/apphost.cs");
        var recent = Path.GetFullPath("other/apphost.cs");
        var saved = TraySavedState.Empty.Remember(missing).SetPinned(missing, true).Remember(recent);

        Assert.AreSequenceEqual([new SavedAppHost(missing, true, false)], saved.ClearRecent().AppHosts);
        Assert.AreSequenceEqual([new SavedAppHost(recent, false, true), new SavedAppHost(missing, true, false)],
            saved.RemoveRecent(missing).AppHosts);

        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(saved.ClearRecent());
        Assert.AreSequenceEqual([new SavedAppHost(missing, true, false)], new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.IsEmpty(saved.ClearRecent().SetPinned(missing, false).AppHosts);
    }

    [TestMethod]
    public void RemovingMissingPinsForgetsTheirHistoryWithoutRemovingUnpinnedRecents()
    {
        var pinned = Path.GetFullPath("pinned/apphost.cs");
        var recent = Path.GetFullPath("recent/apphost.cs");
        var retained = Path.GetFullPath("retained/apphost.cs");
        var state = TraySavedState.Empty.Remember(pinned).SetPinned(pinned, true)
            .Remember(recent).Remember(retained).SetPinned(retained, true);
        var missing = new HashSet<string>([pinned, recent], TrayAppHostPath.Comparer);

        Assert.AreSequenceEqual([new SavedAppHost(retained, true, true), new SavedAppHost(recent, false, true)],
            state.RemoveMissingPins(missing).AppHosts);
    }

    [TestMethod]
    [DataRow("{broken")]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{\"appHosts\":null}")]
    [DataRow("{\"appHosts\":[null]}")]
    [DataRow("{\"appHosts\":[],\"confirmStop\":\"false\"}")]
    [DataRow("{\"appHosts\":[{\"appHostPath\":\"relative/apphost.cs\",\"isPinned\":true,\"isRecent\":false}]}")]
    [DataRow("{\"appHosts\":[],\"dashboardUrl\":\"https://localhost/?token=private\"}")]
    public void CorruptStateIsNeverOverwritten(string contents)
    {
        using var directory = new TestTrayStateDirectory();
        directory.WriteState(contents);
        var store = new FileTraySavedStateStore(directory.StatePath);

        var exception = AssertEx.RecordException(store.Load);
        Assert.IsTrue(exception is JsonException or InvalidDataException);
        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(TraySavedState.Empty.Remember(Path.GetFullPath("apphost.cs"))));
        Assert.AreEqual(contents, File.ReadAllText(directory.StatePath));
    }

    [TestMethod]
    public void SaveDetectsExternalChangesInsteadOfReplacingThem()
    {
        using var directory = new TestTrayStateDirectory();
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty);
        directory.WriteState("externally edited, incomplete state");

        Assert.ThrowsExactly<IOException>(() => store.Save(TraySavedState.Empty.Remember(Path.GetFullPath("apphost.cs"))));
        Assert.AreEqual("externally edited, incomplete state", File.ReadAllText(directory.StatePath));
    }

    [TestMethod]
    public void RepeatedWritesReplaceCompleteStateAndLeaveNoTemporaryFiles()
    {
        using var directory = new TestTrayStateDirectory();
        var path = directory.CreateAppHost("apphost.cs");
        var store = new FileTraySavedStateStore(directory.StatePath);
        store.Save(TraySavedState.Empty.Remember(path));
        store.Save(TraySavedState.Empty.Remember(path).SetPinned(path, true));
        store.Save(TraySavedState.Empty);

        Assert.IsEmpty(new FileTraySavedStateStore(directory.StatePath).Load().AppHosts);
        Assert.AreSequenceEqual([directory.StatePath], Directory.GetFiles(Path.GetDirectoryName(directory.StatePath)!));
    }

    [TestMethod]
    public void StateFileAndDirectoryArePrivateOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var directory = new TestTrayStateDirectory();
        new FileTraySavedStateStore(directory.StatePath).Save(TraySavedState.Empty);

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(directory.StatePath));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(directory.StatePath)!));
    }

    [TestMethod]
    public void StatePathMustBeAbsolute()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new FileTraySavedStateStore("history.json"));
        Assert.ThrowsExactly<ArgumentException>(() => TrayAppHostPath.Normalize("relative/apphost.cs"));
    }

    [TestMethod]
    public void SourceProbesDistinguishExistingAndDanglingSymbolicLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var directory = new TestTrayStateDirectory();
        var target = directory.CreateAppHost("target/apphost.cs");
        var link = Path.Combine(Path.GetDirectoryName(target)!, "linked.cs");
        File.CreateSymbolicLink(link, target);

        Assert.IsFalse(TrayAppHostPath.IsMissing(link));
        Assert.AreEqual(link, TrayAppHostPath.RequireExistingFile(link));
        File.Delete(target);
        Assert.IsTrue(TrayAppHostPath.IsMissing(link));
        Assert.ThrowsExactly<FileNotFoundException>(() => TrayAppHostPath.RequireExistingFile(link));
    }
}
