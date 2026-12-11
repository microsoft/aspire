// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SliceExclusionReason = Aspire.DashboardService.Proto.V1.SliceExclusionReason;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesTests : DashboardTestContext
{
    [Fact]
    public async Task LegacySelectedSlice_HidesExcludedResourcesAndKeepsDeepLinkVisible()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resources = new List<ResourceViewModel>
        {
            ModelTestHelpers.CreateResource("api"),
            ModelTestHelpers.CreateResource("worker")
        };
        var information = SliceTestHelpers.CreateInformation(
            selectedSlice: "Web",
            groups: ["Web", "Data"],
            resources:
            [
                SliceTestHelpers.CreateResource("api", groups: ["Web"]),
                SliceTestHelpers.CreateResource(
                    "worker",
                    groups: ["Data"],
                    exclusionReason: SliceExclusionReason.NotInSelectedSlice)
            ],
            metadata:
            [
                SliceTestHelpers.CreateMetadata(
                    "Web",
                    displayName: "Web tier",
                    description: "Frontend and API resources")
            ]);
        ResourceSetupHelpers.SetupResourcesPage(
            this,
            viewport,
            new SliceTestDashboardClient(
                information,
                resources,
                Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        SetupResourceGraphModule();
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(navigation.GetUriWithQueryParameter("resource", "worker"));

        var cut = Render<Components.Legacy.Pages.Resources>(parameters => parameters.AddCascadingValue(viewport));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["api", "worker"], cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));
            Assert.Contains("Web tier", cut.Find(".resource-slice-banner").TextContent, StringComparison.Ordinal);
            Assert.Contains("Frontend and API resources", cut.Find(".resource-slice-banner").TextContent, StringComparison.Ordinal);
            Assert.Contains("Not in slice", cut.Find("tr.resource-row-out-of-slice").TextContent, StringComparison.Ordinal);
        });

        await cut.InvokeAsync(() => cut.Instance.PageViewModel.SelectedResource = null);

        Assert.Equal(["api"], cut.Instance.GetFilteredResources().Select(resource => resource.Name));
    }

    [Fact]
    public async Task LegacySliceFilters_RoundTripUrlState()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resources = new List<ResourceViewModel>
        {
            ModelTestHelpers.CreateResource("api"),
            ModelTestHelpers.CreateResource("worker"),
            ModelTestHelpers.CreateResource("shared"),
            ModelTestHelpers.CreateResource("ungrouped")
        };
        var information = SliceTestHelpers.CreateInformation(
            selectedSlice: "Web",
            groups: ["Web", "Data Group"],
            resources:
            [
                SliceTestHelpers.CreateResource("api", groups: ["Web"]),
                SliceTestHelpers.CreateResource("worker", groups: ["Data Group"]),
                SliceTestHelpers.CreateResource("shared", groups: ["Web", "Data Group"]),
                SliceTestHelpers.CreateResource("ungrouped")
            ]);
        ResourceSetupHelpers.SetupResourcesPage(
            this,
            viewport,
            new SliceTestDashboardClient(
                information,
                resources,
                Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>));
        SetupResourceGraphModule();
        var cut = Render<Components.Legacy.Pages.Resources>(builder => builder.AddCascadingValue(viewport));
        cut.WaitForAssertion(() => Assert.Equal(4, cut.Instance.GetFilteredResources().Count()));

        cut.Instance.PageViewModel.ResourceSlicesToVisibility["Web"] = false;
        Assert.Equal(
            ["shared", "ungrouped", "worker"],
            cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));

        var url = cut.Instance.GetUrlFromSerializableViewModel(cut.Instance.ConvertViewModelToSerializable());
        var hiddenSlices = QueryHelpers.ParseQuery(new Uri(new Uri("http://localhost"), url).Query)["hiddenSlices"].ToString();
        Assert.NotEmpty(hiddenSlices);
        cut.Instance.PageViewModel.ResourceSlicesToVisibility["Web"] = true;
#pragma warning disable BL0005 // Set the query parameter without a router.
        cut.Instance.HiddenSlices = hiddenSlices;
#pragma warning restore BL0005
        await cut.Instance.UpdateViewModelFromQueryAsync(cut.Instance.PageViewModel);

        Assert.False(cut.Instance.PageViewModel.ResourceSlicesToVisibility["Web"]);
        Assert.True(cut.Instance.PageViewModel.ResourceSlicesToVisibility["Data Group"]);
        Assert.Equal(
            ["shared", "ungrouped", "worker"],
            cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));
    }

    private void SetupResourceGraphModule()
    {
        var resourceGraphModule = JSInterop.SetupModule("/js/app-resourcegraph.js");
        resourceGraphModule.Mode = JSRuntimeMode.Loose;
    }
}
