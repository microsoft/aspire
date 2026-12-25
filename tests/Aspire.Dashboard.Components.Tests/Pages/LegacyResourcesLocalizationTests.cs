// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesLocalizationTests : DashboardTestContext
{
    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.DashboardCultures), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Render_UsesLocalizedDataGridText(string cultureName) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, () =>
        {
            AssertDataGridMenuItems(FluentComponents.DataGrid_ResizeMenu, FluentComponents.DataGrid_SortMenu);
            return Task.CompletedTask;
        });

    [Fact]
    public void Render_ReadsDataGridTextFromDashboardResources()
    {
        // The FluentComponents catalogs are untranslated for now, so their values match Fluent UI's built-in English text.
        // A sentinel localizer shows the rendered text comes from the dashboard resources rather than those defaults.
        // DashboardFluentLocalizer always calls the indexer that takes arguments, which the test localizer formats as "Localized:{key}:".
        AssertDataGridMenuItems("Localized:DataGrid_ResizeMenu:", "Localized:DataGrid_SortMenu:",
            services => services.AddSingleton<IStringLocalizer<FluentComponents>>(new TestStringLocalizer<FluentComponents>()));
    }

    private void AssertDataGridMenuItems(string expectedResize, string expectedSort, Action<IServiceCollection>? configureServices = null)
    {
        Assert.SkipUnless(DashboardExperienceComponents.IsLegacyAvailable, "The legacy experience isn't included in this build.");
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourcesPage(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running)],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>), configureServices: configureServices);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/legacy/resources");
        var page = typeof(DashboardExperienceComponents).Assembly.GetType("Aspire.Dashboard.Components.Legacy.Pages.Resources", throwOnError: true)!;
        var cut = Render<DynamicComponent>(p => p.AddCascadingValue(viewport).Add(c => c.Type, page));

        cut.WaitForAssertion(() =>
        {
            var menuItems = cut.FindAll("fluent-menu-item").Select(item => item.TextContent.Trim()).ToList();
            Assert.Contains(expectedResize, menuItems);
            Assert.Contains(expectedSort, menuItems);
        });
    }
}
