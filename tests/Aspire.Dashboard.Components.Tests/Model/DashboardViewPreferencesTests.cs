// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Model;

[TestClass]
public class DashboardViewPreferencesTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("Cards")]
    [DataRow("Resources")]
    public async Task Load_RemovedLayout_WritesSummaryOnce(string removedLayout)
    {
        object? stored = removedLayout;
        var writes = new List<(string Key, object? Value)>();
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GroupOverview ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (key, value) =>
            {
                writes.Add((key, value));
                stored = value;
            }
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();
        await preferences.EnsureLoadedAsync();

        Assert.AreEqual(GroupOverview.Summary, preferences.GroupOverview);
        Assert.AreSequenceEqual([(BrowserStorageKeys.GroupOverview, (object?)"Summary")], writes);

        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        await reopened.Services.GetRequiredService<DashboardViewPreferences>().EnsureLoadedAsync();
        Assert.ContainsSingle(writes);
    }

    [TestMethod]
    public async Task Load_RemovedSpaciousDensity_WritesComfortableOnce()
    {
        object? stored = "Spacious";
        var writes = new List<(string Key, object? Value)>();
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourceListDensity ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (key, value) =>
            {
                writes.Add((key, value));
                stored = value;
            }
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.AreEqual(ResourceListDensity.Comfortable, preferences.Density);
        Assert.AreSequenceEqual([(BrowserStorageKeys.ResourceListDensity, (object?)"Comfortable")], writes);

        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.AreEqual(ResourceListDensity.Comfortable, reopenedPreferences.Density);
        Assert.ContainsSingle(writes);
    }

    [TestMethod]
    [DataRow(null, ResourceListDensity.Comfortable)]
    [DataRow("invalid", ResourceListDensity.Comfortable)]
    [DataRow("Compact", ResourceListDensity.Compact)]
    public async Task Load_UsesComfortableUnlessCompactIsSaved(string? stored, ResourceListDensity expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.ResourceListDensity && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the density should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.AreEqual(expected, preferences.Density);
    }

    [TestMethod]
    [DataRow(null, GroupOverview.Summary)]
    [DataRow("", GroupOverview.Summary)]
    [DataRow("invalid", GroupOverview.Summary)]
    [DataRow("999", GroupOverview.Summary)]
    [DataRow("0", GroupOverview.Summary)]
    [DataRow("3", GroupOverview.Summary)]
    [DataRow("1", GroupOverview.Summary)]
    [DataRow("2", GroupOverview.Graph)]
    [DataRow("Summary", GroupOverview.Summary)]
    [DataRow("Graph", GroupOverview.Graph)]
    public async Task Load_ExistingOrInvalidPreference_UsesAvailableLayout(string? stored, GroupOverview expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GroupOverview ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Only removed named layouts require a migration write.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.AreEqual(expected, preferences.GroupOverview);
        Assert.AreSequenceEqual([GroupOverview.Summary, GroupOverview.Graph], Enum.GetValues<GroupOverview>());
    }

    [TestMethod]
    public async Task Load_DisabledGraph_FallsBackToSummaryWithoutChangingExistingGraphPolicy()
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GroupOverview ? (true, "Graph") : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("The graph preference is unchanged.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        Services.Configure<DashboardOptions>(options => options.UI.DisableResourceGraph = true);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();
        await preferences.SetGroupOverviewAsync(GroupOverview.Graph);

        Assert.AreEqual(GroupOverview.Summary, preferences.GroupOverview);
    }

    [TestMethod]
    [DataRow(null, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task Load_HideEmptyPanels_DefaultsToHideUnlessShowAllIsSaved(bool? stored, bool expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.HideEmptyPanels && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the panels choice should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.AreEqual(expected, preferences.HideEmptyPanels);
    }

    [TestMethod]
    public async Task SetHideEmptyPanels_SavesChoiceAndRestoresItInNewCircuit()
    {
        var storage = new TestLocalStorage();
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await preferences.EnsureLoadedAsync();
        var changes = 0;
        preferences.Changed += () => changes++;

        await preferences.SetHideEmptyPanelsAsync(false);
        await preferences.SetHideEmptyPanelsAsync(false);

        Assert.IsFalse(preferences.HideEmptyPanels);
        Assert.AreEqual(1, changes);
        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.IsFalse(reopenedPreferences.HideEmptyPanels);
    }

    [TestMethod]
    public async Task Load_ReadsDensityAndGroupOverviewInSingleSnapshot()
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key switch
            {
                BrowserStorageKeys.ResourceListDensity => (true, nameof(ResourceListDensity.Compact)),
                BrowserStorageKeys.GroupOverview => (true, nameof(GroupOverview.Graph)),
                _ => (false, null)
            }
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync().DefaultTimeout();

        Assert.AreEqual(1, storage.SnapshotReadCount);
        Assert.AreEqual(ResourceListDensity.Compact, preferences.Density);
        Assert.AreEqual(GroupOverview.Graph, preferences.GroupOverview);
    }
}
