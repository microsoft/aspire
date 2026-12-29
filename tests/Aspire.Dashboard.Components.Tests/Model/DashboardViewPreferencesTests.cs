// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Model;

public class DashboardViewPreferencesTests : DashboardTestContext
{
    [Theory]
    [InlineData("Cards")]
    [InlineData("Resources")]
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

        Assert.Equal(GroupOverview.Summary, preferences.GroupOverview);
        Assert.Equal([(BrowserStorageKeys.GroupOverview, (object?)"Summary")], writes);

        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        await reopened.Services.GetRequiredService<DashboardViewPreferences>().EnsureLoadedAsync();
        Assert.Single(writes);
    }

    [Fact]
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

        Assert.Equal(ResourceListDensity.Comfortable, preferences.Density);
        Assert.Equal([(BrowserStorageKeys.ResourceListDensity, (object?)"Comfortable")], writes);

        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.Equal(ResourceListDensity.Comfortable, reopenedPreferences.Density);
        Assert.Single(writes);
    }

    [Theory]
    [InlineData(null, ResourceListDensity.Comfortable)]
    [InlineData("invalid", ResourceListDensity.Comfortable)]
    [InlineData("Compact", ResourceListDensity.Compact)]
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

        Assert.Equal(expected, preferences.Density);
    }

    [Theory]
    [InlineData(null, GroupOverview.Summary)]
    [InlineData("", GroupOverview.Summary)]
    [InlineData("invalid", GroupOverview.Summary)]
    [InlineData("999", GroupOverview.Summary)]
    [InlineData("0", GroupOverview.Summary)]
    [InlineData("3", GroupOverview.Summary)]
    [InlineData("1", GroupOverview.Summary)]
    [InlineData("2", GroupOverview.Graph)]
    [InlineData("Summary", GroupOverview.Summary)]
    [InlineData("Graph", GroupOverview.Graph)]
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

        Assert.Equal(expected, preferences.GroupOverview);
        Assert.Equal([GroupOverview.Summary, GroupOverview.Graph], Enum.GetValues<GroupOverview>());
    }

    [Fact]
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

        Assert.Equal(GroupOverview.Summary, preferences.GroupOverview);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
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

        Assert.Equal(expected, preferences.HideEmptyPanels);
    }

    [Fact]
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

        Assert.False(preferences.HideEmptyPanels);
        Assert.Equal(1, changes);
        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.False(reopenedPreferences.HideEmptyPanels);
    }

    [Fact]
    public async Task SetShowAllResourceUrls_SavesChoiceAndRestoresItInNewCircuit()
    {
        var storage = new TestLocalStorage();
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await preferences.EnsureLoadedAsync();
        Assert.False(preferences.ShowAllResourceUrls);
        var changes = 0;
        preferences.Changed += () => changes++;

        await preferences.SetShowAllResourceUrlsAsync(true);
        await preferences.SetShowAllResourceUrlsAsync(true);

        Assert.True(preferences.ShowAllResourceUrls);
        Assert.Equal(1, changes);
        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.True(reopenedPreferences.ShowAllResourceUrls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_PendingSnapshot_PreservesNewerChoices(bool editHideEmptyPanels)
    {
        var finishSnapshotRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new TestLocalStorage
        {
            OnBeforeGetUnprotectedAsync = _ => finishSnapshotRead.Task
        };
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ResourceListDensity, "Spacious");
        await storage.SetUnprotectedAsync(BrowserStorageKeys.GroupOverview, "Cards");
        await storage.SetUnprotectedAsync(BrowserStorageKeys.HideEmptyPanels, false);
        await storage.SetUnprotectedAsync(BrowserStorageKeys.ShowAllResourceUrls, false);
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        var load = preferences.EnsureLoadedAsync();
        try
        {
            Assert.Equal(1, storage.SnapshotReadCount);
            await preferences.SetDensityAsync(ResourceListDensity.Compact).DefaultTimeout();
            await preferences.SetGroupOverviewAsync(GroupOverview.Graph).DefaultTimeout();
            await preferences.SetShowAllResourceUrlsAsync(true).DefaultTimeout();
            if (editHideEmptyPanels)
            {
                await preferences.SetHideEmptyPanelsAsync(false).DefaultTimeout();
                await preferences.SetHideEmptyPanelsAsync(true).DefaultTimeout();
            }
        }
        finally
        {
            finishSnapshotRead.SetResult();
        }

        await load.DefaultTimeout();

        Assert.Equal(ResourceListDensity.Compact, preferences.Density);
        Assert.Equal(GroupOverview.Graph, preferences.GroupOverview);
        Assert.Equal(editHideEmptyPanels, preferences.HideEmptyPanels);
        Assert.True(preferences.ShowAllResourceUrls);

        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync().DefaultTimeout();
        Assert.Equal(ResourceListDensity.Compact, reopenedPreferences.Density);
        Assert.Equal(GroupOverview.Graph, reopenedPreferences.GroupOverview);
        Assert.Equal(editHideEmptyPanels, reopenedPreferences.HideEmptyPanels);
        Assert.True(reopenedPreferences.ShowAllResourceUrls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(BrowserStorageKeys.ResourceListDensity)]
    [InlineData(BrowserStorageKeys.GroupOverview)]
    [InlineData(BrowserStorageKeys.HideEmptyPanels)]
    [InlineData(BrowserStorageKeys.ShowAllResourceUrls)]
    public async Task Load_ReadFailure_RetriesOnNextRequest(string? failedKey)
    {
        var readFailed = true;
        var storage = new TestLocalStorage
        {
            IsUnprotectedReadFailed = key => readFailed && (failedKey is null || key == failedKey),
            OnGetUnprotectedAsync = key => key switch
            {
                BrowserStorageKeys.ResourceListDensity => (true, nameof(ResourceListDensity.Compact)),
                BrowserStorageKeys.GroupOverview => (true, nameof(GroupOverview.Graph)),
                BrowserStorageKeys.HideEmptyPanels => (true, false),
                BrowserStorageKeys.ShowAllResourceUrls => (true, true),
                _ => (false, null)
            },
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading these preferences should not write to storage.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        var changes = 0;
        preferences.Changed += () => changes++;

        await preferences.EnsureLoadedAsync();

        Assert.False(preferences.ShowAllResourceUrls);
        Assert.Equal(0, changes);
        Assert.Equal(1, storage.SnapshotReadCount);

        readFailed = false;
        await preferences.EnsureLoadedAsync();
        await preferences.EnsureLoadedAsync();

        Assert.Equal(ResourceListDensity.Compact, preferences.Density);
        Assert.Equal(GroupOverview.Graph, preferences.GroupOverview);
        Assert.False(preferences.HideEmptyPanels);
        Assert.True(preferences.ShowAllResourceUrls);
        Assert.Equal(1, changes);
        Assert.Equal(2, storage.SnapshotReadCount);
    }

    [Fact]
    public async Task Load_NoSavedResourceUrlPreference_KeepsFitWithoutRetrying()
    {
        var storage = new TestLocalStorage
        {
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading a missing preference should not write to storage.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();
        await preferences.EnsureLoadedAsync();

        Assert.False(preferences.ShowAllResourceUrls);
        Assert.Equal(1, storage.SnapshotReadCount);
    }

    [Fact]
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

        Assert.Equal(1, storage.SnapshotReadCount);
        Assert.Equal(ResourceListDensity.Compact, preferences.Density);
        Assert.Equal(GroupOverview.Graph, preferences.GroupOverview);
    }
}
