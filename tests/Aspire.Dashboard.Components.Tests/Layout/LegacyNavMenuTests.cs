// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Legacy.Layout;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Layout;

[TestClass]
[UseCulture("en-US")]
public class LegacyNavMenuTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("/", "/legacy")]
    [DataRow("/?resource=api", "/legacy?resource=api")]
    [DataRow("/traces", "/legacy/traces")]
    [DataRow("/traces/detail/abc", "/legacy/traces/detail/abc")]
    public void ToLegacyUrl_PrefixesRouteBelowLegacy(string url, string expectedUrl)
    {
        Assert.AreEqual(expectedUrl, LegacyNavUrls.ToLegacyUrl(url));
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("traces", true)]
    [DataRow("structuredlogs?logLevel=error", true)]
    [DataRow("legacy", false)]
    [DataRow("legacy/traces", false)]
    [DataRow("login?returnUrl=%2F", false)]
    [DataRow("error/404", false)]
    [DataRow("terminal-window/resource/api", false)]
    [DataRow("api/set-language?language=zh-Hans&redirectUrl=%2Flegacy%2Fstructuredlogs", false)]
    [DataRow("API/set-language?language=fr&redirectUrl=%2Flegacy", false)]
    [DataRow("_framework/blazor.web.js", false)]
    public void ShouldRewriteToLegacy_SkipsLegacyRoutesAndServerEndpoints(string relativePath, bool expected)
    {
        Assert.AreEqual(expected, LegacyNavUrls.ShouldRewriteToLegacy(relativePath));
    }

    [TestMethod]
    public void DesktopNavMenu_LinksToLegacyPages()
    {
        SetupServices("/legacy/traces");

        var cut = Render<LegacyDesktopNavMenu>();

        Assert.AreSequenceEqual(
            ["/legacy", "/legacy/consolelogs", "/legacy/structuredlogs", "/legacy/traces", "/legacy/metrics"],
            cut.FindAll("[href]").Select(link => link.GetAttribute("href")).Distinct());
    }

    [TestMethod]
    [DataRow("/legacy/traces", "Traces")]
    [DataRow("/legacy/traces/detail/abc", "Traces")]
    [DataRow("/legacy/consolelogs/resource/api", "Console logs")]
    [DataRow("/legacy", "Resources")]
    [DataRow("/legacy/", "Resources")]
    [DataRow("/legacy?view=Graph", "Resources")]
    [DataRow("/legacy/resources", "Resources")]
    public void MobileNavMenu_MarksCurrentLegacyPage(string currentUrl, string expectedText)
    {
        SetupServices(currentUrl);
        FluentUISetupHelpers.SetupFluentDivider(this);

        var cut = Render<LegacyMobileNavMenu>(builder =>
        {
            builder.Add(p => p.IsNavMenuOpen, true);
            builder.Add(p => p.HasResourceTerminals, false);
            builder.Add(p => p.CloseNavMenu, () => { });
            builder.Add(p => p.LaunchHelpAsync, () => Task.CompletedTask);
            builder.Add(p => p.LaunchAIAgentsAsync, () => Task.CompletedTask);
            builder.Add(p => p.IsAgentHelpEnabled, false);
            builder.Add(p => p.LaunchNotificationsAsync, () => Task.CompletedTask);
            builder.Add(p => p.LaunchSettingsAsync, () => Task.CompletedTask);
        });

        var currentItem = Assert.ContainsSingle(cut.FindAll("""fluent-menu-item[aria-current="page"]"""));
        Assert.AreEqual(expectedText, currentItem.GetAttribute("title"));
        Assert.IsTrue(currentItem.ClassList.Contains("mobile-nav-menu-item-active"));
    }

    private void SetupServices(string currentUrl)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentMenu(this);
        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);

        Services.GetRequiredService<NavigationManager>().NavigateTo(currentUrl);
    }
}
