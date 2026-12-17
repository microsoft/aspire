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

    [Theory]
    [InlineData(null, GraphLayout.Hierarchical)]
    [InlineData("invalid", GraphLayout.Hierarchical)]
    [InlineData("999", GraphLayout.Hierarchical)]
    [InlineData("Force", GraphLayout.Force)]
    [InlineData("Hierarchical", GraphLayout.Hierarchical)]
    public async Task Load_GraphLayout_UsesHierarchicalUnlessAKnownLayoutIsSaved(string? stored, GraphLayout expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GraphLayout && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the layout should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.Equal(expected, preferences.GraphLayout);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Load_ShowGraphFlow_DefaultsToShownUnlessHiddenIsSaved(bool? stored, bool expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GraphFlow && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the trace flow choice should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.Equal(expected, preferences.ShowGraphFlow);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Load_AnimateGraphFlow_DefaultsToMovingUnlessPausedIsSaved(bool? stored, bool expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GraphFlowAnimation && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the trace flow animation choice should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.Equal(expected, preferences.AnimateGraphFlow);
    }

    [Theory]
    [InlineData(null, GraphFlowWindow.FiveMinutes)]
    [InlineData("invalid", GraphFlowWindow.FiveMinutes)]
    [InlineData("0", GraphFlowWindow.FiveMinutes)]
    [InlineData("999", GraphFlowWindow.FiveMinutes)]
    [InlineData("OneMinute", GraphFlowWindow.OneMinute)]
    [InlineData("FifteenMinutes", GraphFlowWindow.FifteenMinutes)]
    [InlineData("OneHour", GraphFlowWindow.OneHour)]
    public async Task Load_GraphFlowWindow_UsesFiveMinutesUnlessAKnownWindowIsSaved(string? stored, GraphFlowWindow expected)
    {
        var storage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key == BrowserStorageKeys.GraphFlowWindow && stored is not null ? (true, stored) : (false, null),
            OnSetUnprotectedAsync = (_, _) => Assert.Fail("Loading the trace flow window should not write a preference.")
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        await preferences.EnsureLoadedAsync();

        Assert.Equal(expected, preferences.GraphFlowWindow);
    }

    [Fact]
    public async Task SetGraphChoices_SavesThemRestoresThemInNewCircuitAndIgnoresNoChanges()
    {
        var storage = new TestLocalStorage();
        FluentUISetupHelpers.AddCommonDashboardServices(this, localStorage: storage);
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();
        await preferences.EnsureLoadedAsync();
        var changes = 0;
        preferences.Changed += () => changes++;

        await preferences.SetGraphLayoutAsync(GraphLayout.Force);
        await preferences.SetGraphLayoutAsync(GraphLayout.Force);
        await preferences.SetShowGraphFlowAsync(false);
        await preferences.SetShowGraphFlowAsync(false);
        await preferences.SetAnimateGraphFlowAsync(false);
        await preferences.SetAnimateGraphFlowAsync(false);
        await preferences.SetGraphFlowWindowAsync(GraphFlowWindow.OneHour);
        await preferences.SetGraphFlowWindowAsync(GraphFlowWindow.OneHour);
        // A value that isn't one of the choices is ignored.
        await preferences.SetGraphLayoutAsync((GraphLayout)99);
        await preferences.SetGraphFlowWindowAsync((GraphFlowWindow)99);

        Assert.Equal(4, changes);
        Assert.Equal(GraphLayout.Force, preferences.GraphLayout);
        Assert.False(preferences.ShowGraphFlow);
        Assert.False(preferences.AnimateGraphFlow);
        Assert.Equal(GraphFlowWindow.OneHour, preferences.GraphFlowWindow);
        await using var reopened = new DashboardViewPreferencesTests();
        FluentUISetupHelpers.AddCommonDashboardServices(reopened, localStorage: storage);
        var reopenedPreferences = reopened.Services.GetRequiredService<DashboardViewPreferences>();
        await reopenedPreferences.EnsureLoadedAsync();
        Assert.Equal(GraphLayout.Force, reopenedPreferences.GraphLayout);
        Assert.False(reopenedPreferences.ShowGraphFlow);
        Assert.False(reopenedPreferences.AnimateGraphFlow);
        Assert.Equal(GraphFlowWindow.OneHour, reopenedPreferences.GraphFlowWindow);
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
