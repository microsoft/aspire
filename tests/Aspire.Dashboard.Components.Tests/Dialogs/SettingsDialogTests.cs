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
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
[UseCulture("en-US")]
public sealed class SettingsDialogTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Render_TelemetryNoticeFollowsConfiguredEnablement(bool enabled)
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton(new DashboardTelemetryConfiguration { ReportedTelemetryEnabled = enabled });

        var cut = Render<SettingsDialog>();

        Assert.AreEqual(enabled ? 1 : 0, cut.FindAll("a[href='https://aka.ms/aspire/dashboard-microsoft-collected-telemetry']").Count);
    }

    [TestMethod]
    public async Task Render_ThemeAndTimeFormatIconsUseLocalizedResources()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));

        var cut = Render<SettingsDialog>();

        Assert.AreSequenceEqual(GetExpectedIconLabels(), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.IsExactInstanceOfType<Icons.Regular.Size20.DataUsage>(
            cut.FindComponent<IconToggleGroup<GroupOverview>>().Instance.Options.Single(option => option.Value == GroupOverview.Summary).Icon);
    }

    [TestMethod]
    public async Task Render_GraphDisabled_OffersOnlySummary()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.Configure<DashboardOptions>(options => options.UI.DisableResourceGraph = true);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));

        var cut = Render<SettingsDialog>();

        Assert.AreSequenceEqual(GetExpectedIconLabels().Where(label => label != "Graph"),
            cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
    }

    [TestMethod]
    public async Task Render_Standalone_HidesGroupOverview()
    {
        var themeManager = new ThemeManager(new TestThemeResolver());
        await themeManager.EnsureInitializedAsync();
        FluentUISetupHelpers.AddCommonDashboardServices(this, themeManager: themeManager);
        FluentUISetupHelpers.SetupFluentList(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: false));

        var cut = Render<SettingsDialog>();

        Assert.AreSequenceEqual(GetExpectedIconLabels(includeGroupOverview: false), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.IsEmpty(cut.FindComponents<IconToggleGroup<GroupOverview>>());
    }

    [TestMethod]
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

        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".icon-toggle-current")));
        Assert.AreSequenceEqual(GetExpectedIconLabels(), cut.FindAll(".icon-toggle").Select(e => e.GetAttribute("aria-label")));
        Assert.AreSequenceEqual(["System", "Compact", "Summary", "System", "New dashboard"], cut.FindAll(".icon-toggle[aria-pressed='true']").Select(e => e.GetAttribute("aria-label")));
        Assert.AreSequenceEqual(GetExpectedIconLabels(), cut.FindAll(".icon-toggle-option-text").Select(e => e.TextContent));

        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Dark']").Click());
        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Comfortable']").Click());
        await cut.InvokeAsync(() => cut.Find(".icon-toggle[aria-label='Graph']").Click());

        Assert.AreEqual(ResourceListDensity.Comfortable, preferences.Density);
        Assert.AreEqual(GroupOverview.Graph, preferences.GroupOverview);
        Assert.AreEqual(ThemeManager.ThemeSettingDark, themeManager.SelectedTheme);
        Assert.AreEqual("Comfortable", stored[BrowserStorageKeys.ResourceListDensity]);
        Assert.AreEqual("Graph", stored[BrowserStorageKeys.GroupOverview]);
        Assert.AreSequenceEqual(["Dark", "Comfortable", "Graph", "System", "New dashboard"], cut.FindAll(".icon-toggle[aria-pressed='true']").Select(e => e.GetAttribute("aria-label")));
    }

    [TestMethod]
    [DataRow("modern")]
    [DataRow("legacy")]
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

        var invocation = Assert.ContainsSingle(JSInterop.Invocations["setDashboardExperience"]);
        Assert.AreEqual(expectedExperience, invocation.Arguments[0]);
        Assert.AreEqual(expectedPath, invocation.Arguments[1]);
    }

    private static IReadOnlyList<string> GetExpectedIconLabels(bool includeGroupOverview = true)
    {
        var labels = new List<string>
        {
            "System", "Light", "Dark",
            "Comfortable", "Compact"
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
