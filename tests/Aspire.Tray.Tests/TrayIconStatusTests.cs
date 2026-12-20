// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayIconStatusTests
{
    [TestMethod]
    public void NothingRunningShowsThePlainLogo()
    {
        Assert.AreEqual(TrayIconStatus.Idle, TrayIconStatusRules.Get(TrayPanelSamples.Empty()));
        Assert.IsFalse(TrayIconStatusRules.HasBadge(TrayIconStatus.Idle));
        Assert.IsFalse(TrayIconStatusRules.IsDimmed(TrayIconStatus.Idle));
    }

    [TestMethod]
    public void HealthyRunningAppHostsShowTheRunningBadge()
    {
        var state = new TrayViewState(DiscoveryState.Live,
            [TrayPanelSamples.Running("/src/A/A.AppHost.csproj", 1), TrayPanelSamples.Running("/src/B/B.AppHost.csproj", 2, AppHostHealth.Unknown)], "");

        Assert.AreEqual(TrayIconStatus.Running, TrayIconStatusRules.Get(state));
        Assert.IsTrue(TrayIconStatusRules.HasBadge(TrayIconStatus.Running));
    }

    [TestMethod]
    [DataRow((int)AppHostHealth.Warning)]
    [DataRow((int)AppHostHealth.Unhealthy)]
    public void UnhealthyResourcesShowTheAttentionBadge(int health)
    {
        var state = new TrayViewState(DiscoveryState.Live, [TrayPanelSamples.Running("/src/A/A.AppHost.csproj", 1, (AppHostHealth)health)], "");

        Assert.AreEqual(TrayIconStatus.Attention, TrayIconStatusRules.Get(state));
    }

    [TestMethod]
    public void ActionErrorsAndNoticesShowTheAttentionBadgeWhileAppHostsRun()
    {
        var running = TrayPanelSamples.Running("/src/A/A.AppHost.csproj", 1);
        var failedStop = new TrayViewState(DiscoveryState.Live, [running with { Error = "Stop timed out." }], "");
        var notice = new TrayViewState(DiscoveryState.Live, [running], "") { Notice = "Unable to save AppHost history." };
        var noticeWhileIdle = new TrayViewState(DiscoveryState.Live, [], "") { Notice = "Unable to save AppHost history." };

        Assert.AreEqual(TrayIconStatus.Attention, TrayIconStatusRules.Get(failedStop));
        Assert.AreEqual(TrayIconStatus.Attention, TrayIconStatusRules.Get(notice));
        Assert.AreEqual(TrayIconStatus.Idle, TrayIconStatusRules.Get(noticeWhileIdle));
    }

    [TestMethod]
    public void StartingAppHostsShowTheStartingBadge()
    {
        var state = new TrayViewState(DiscoveryState.Live, [TrayPanelSamples.Offline("/src/A/A.cs", starting: true)], "");

        Assert.AreEqual(TrayIconStatus.Starting, TrayIconStatusRules.Get(state));
        Assert.IsTrue(TrayIconStatusRules.HasBadge(TrayIconStatus.Starting));
        Assert.IsFalse(TrayIconStatusRules.IsDimmed(TrayIconStatus.Starting));
    }

    [TestMethod]
    public void TooltipIncludesStartingBadgeWhenAnotherAppHostIsStopping()
    {
        var state = new TrayViewState(DiscoveryState.Live,
            [TrayPanelSamples.Running("/src/A/A.cs", 1, stopping: true)], "Stopping 1 AppHost...")
        {
            StartingAppHostCount = 1
        };
        var status = TrayIconStatusRules.Get(state);

        Assert.AreEqual(TrayIconStatus.Starting, status);
        Assert.AreEqual("Aspire\nAppHosts starting\nStopping 1 AppHost...", TrayIconStatusRules.FormatTooltip(status, state.Status));
        Assert.AreEqual("Aspire\nNo AppHosts running", TrayIconStatusRules.FormatTooltip(TrayIconStatus.Idle, "No AppHosts running"));
    }

    [TestMethod]
    [DataRow((int)DiscoveryState.Connecting, (int)TrayIconStatus.Connecting)]
    [DataRow((int)DiscoveryState.Disconnected, (int)TrayIconStatus.Unavailable)]
    [DataRow((int)DiscoveryState.Incompatible, (int)TrayIconStatus.Unavailable)]
    [DataRow((int)DiscoveryState.LimitExceeded, (int)TrayIconStatus.Unavailable)]
    public void DiscoveryProblemsDimTheLogoWithoutABadge(int discovery, int expected)
    {
        var state = new TrayViewState((DiscoveryState)discovery, [TrayPanelSamples.Running("/src/A/A.AppHost.csproj", 1)], "");
        var status = TrayIconStatusRules.Get(state);

        Assert.AreEqual((TrayIconStatus)expected, status);
        Assert.IsTrue(TrayIconStatusRules.IsDimmed(status));
        Assert.IsFalse(TrayIconStatusRules.HasBadge(status));
    }
}
