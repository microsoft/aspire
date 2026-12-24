// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[UseCulture("en-US")]
public sealed class SettingsDialogTests : DashboardTestContext
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Render_TelemetryNoticeFollowsConfiguredEnablement(bool enabled)
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton(new DashboardTelemetryConfiguration { ReportedTelemetryEnabled = enabled });

        var cut = Render<SettingsDialog>();

        Assert.Equal(enabled ? 1 : 0, cut.FindAll("a[href='https://aka.ms/aspire/dashboard-microsoft-collected-telemetry']").Count);
    }

    [Fact]
    public async Task Render_ThemeAndTimeFormatIconsUseLocalizedResources()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));

        var cut = Render<SettingsDialog>();

        Assert.Equal(GetExpectedIconLabels(), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.IsType<Icons.Regular.Size20.DataUsage>(
            cut.FindComponent<IconToggleGroup<GroupOverview>>().Instance.Options.Single(option => option.Value == GroupOverview.Summary).Icon);
    }

    [Fact]
    public async Task Render_GraphDisabled_OffersOnlySummary()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.Configure<DashboardOptions>(options => options.UI.DisableResourceGraph = true);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));

        var cut = Render<SettingsDialog>();

        Assert.Equal(GetExpectedIconLabels().Where(label => label != "Graph"),
            cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
    }

    [Fact]
    public async Task Render_Standalone_HidesGroupOverview()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: false));

        var cut = Render<SettingsDialog>();

        Assert.Equal(GetExpectedIconLabels(includeGroupOverview: false), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.Empty(cut.FindComponents<IconToggleGroup<GroupOverview>>());
    }

    [Fact]
    public async Task ViewPreferences_LoadStoredValuesAndApplyAndStoreChanges()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        var stored = new Dictionary<string, object?>();
        var localStorage = new TestLocalStorage
        {
            OnGetUnprotectedAsync = key => key switch
            {
                BrowserStorageKeys.ResourceListDensity => (true, "Compact"),
                BrowserStorageKeys.GroupOverview => (true, "Resources"),
                _ => (false, null)
            },
            OnSetUnprotectedAsync = (key, value) => stored[key] = value
        };
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager, localStorage: localStorage);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));
        var preferences = Services.GetRequiredService<DashboardViewPreferences>();

        var cut = Render<SettingsDialog>();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".icon-toggle-current")));
        Assert.Equal(GetExpectedIconLabels(), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.Equal(["System", "Compact", "Fit to width", "Summary", "System", "New dashboard"], cut.FindAll(".icon-toggle[aria-pressed='true']").Select(e => e.GetAttribute("aria-label")));
        Assert.Equal(GetExpectedIconLabels(), cut.FindAll(".icon-toggle-option-text").Select(e => e.TextContent));

        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Dark']").Click());
        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Comfortable']").Click());
        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Graph']").Click());
        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Show all']").Click());

        Assert.Equal(ResourceListDensity.Comfortable, preferences.Density);
        Assert.Equal(GroupOverview.Graph, preferences.GroupOverview);
        Assert.True(preferences.ShowAllResourceUrls);
        Assert.Equal(true, stored[BrowserStorageKeys.ShowAllResourceUrls]);
        Assert.Equal(ThemeManager.ThemeSettingDark, themeManager.SelectedTheme);
        Assert.Equal("Comfortable", stored[BrowserStorageKeys.ResourceListDensity]);
        Assert.Equal("Graph", stored[BrowserStorageKeys.GroupOverview]);
        Assert.Equal(["Dark", "Comfortable", "Show all", "Graph", "System", "New dashboard"], cut.FindAll(".icon-toggle[aria-pressed='true']").Select(e => e.GetAttribute("aria-label")));
    }

    [Theory]
    [InlineData("modern")]
    [InlineData("legacy")]
    public async Task SwitchDashboardExperience_UsesExperienceRoot(string experience)
    {
        var expectedExperience = experience == "legacy" && DashboardExperienceComponents.IsLegacyAvailable ? "legacy" : "modern";
        var expectedPath = expectedExperience == "legacy" ? "/legacy" : "/";
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        JSInterop.SetupVoid("setDashboardExperience", expectedExperience, expectedPath).SetVoidResult();
        var cut = Render<SettingsDialog>();

        await cut.InvokeAsync(() => cut.Instance.SwitchDashboardExperienceAsync(experience));

        var invocation = Assert.Single(JSInterop.Invocations["setDashboardExperience"]);
        Assert.Equal(expectedExperience, invocation.Arguments[0]);
        Assert.Equal(expectedPath, invocation.Arguments[1]);
    }

    private static IReadOnlyList<string> GetExpectedIconLabels(bool includeGroupOverview = true)
    {
        var labels = new List<string>
        {
            "System", "Light", "Dark",
            "Comfortable", "Compact",
            "Fit to width", "Show all"
        };
        if (includeGroupOverview)
        {
            labels.AddRange(["Summary", "Graph"]);
        }
        labels.AddRange(["System", "12-hour", "24-hour", "New dashboard"]);
        if (DashboardExperienceComponents.IsLegacyAvailable)
        {
            labels.Add("Previous dashboard");
        }
        return labels;
    }
}
