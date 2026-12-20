// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray.Tests;

[TestClass]
public class AppHostIdTests
{
    [TestMethod]
    public void IdentityPreservesTheSourcePathCasing()
    {
        var path = Path.GetFullPath(Path.Combine("MyWorktree", "Shop.AppHost", "AppHost.cs"));
        var host = new AppHostInfo(path, 42, null) { ProcessStartTimeUnixMilliseconds = 1000 };

        Assert.AreEqual(path, host.Id.AppHostPath);
        Assert.AreEqual(42, host.Id.AppHostPid);
        Assert.AreEqual(1000, host.Id.ProcessStartTimeUnixMilliseconds);
    }

    [TestMethod]
    public void EqualityAndHashCollectionsUsePlatformPathSemantics()
    {
        var path = Path.GetFullPath(Path.Combine("MyWorktree", "Shop.AppHost", "AppHost.cs"));
        var first = new AppHostId(path, 42, 1000);
        var other = first with { AppHostPath = path.ToUpperInvariant() };
        var windows = OperatingSystem.IsWindows();
        var ids = new HashSet<AppHostId> { first, other };
        var values = new Dictionary<AppHostId, string> { [first] = "original" };

        Assert.AreEqual(windows, first == other);
        Assert.AreEqual(!windows, first != other);
        Assert.AreEqual(windows, first.Equals((object)other));
        Assert.AreEqual(windows ? 1 : 2, ids.Count);
        Assert.AreEqual(windows, values.TryGetValue(other, out var value));
        if (windows)
        {
            Assert.AreEqual(first.GetHashCode(), other.GetHashCode());
            Assert.AreEqual("original", value);
        }
        Assert.AreEqual(path, first.AppHostPath);
    }

    [TestMethod]
    [DataRow(43, 1000L)]
    [DataRow(42, 1001L)]
    [DataRow(42, null)]
    public void EqualityStillRequiresTheExactProcessLifetime(int pid, long? startedAt)
    {
        var first = new AppHostId(Path.GetFullPath("AppHost.cs"), 42, 1000);
        var other = first with { AppHostPid = pid, ProcessStartTimeUnixMilliseconds = startedAt };

        Assert.AreNotEqual(first, other);
        Assert.IsTrue(new HashSet<AppHostId> { first }.Add(other));
    }

    [TestMethod]
    public void DefaultIdentityCanBeUsedAsAHashKey()
    {
        var values = new Dictionary<AppHostId, string> { [default] = "unbound" };

        Assert.AreEqual("unbound", values[default]);
        Assert.AreNotEqual(default, new AppHostId("", 0, null));
    }
}
