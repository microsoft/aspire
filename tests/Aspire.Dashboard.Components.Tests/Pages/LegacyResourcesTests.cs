// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Humanizer;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SliceExclusionReason = Aspire.DashboardService.Proto.V1.SliceExclusionReason;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesTests : DashboardTestContext
{
    [Fact]
    public void LegacyFilter_HidesExcludedResourcesUnlessSelectedOrShowingHidden()
    {
        var resources = new List<ResourceViewModel>
        {
            ModelTestHelpers.CreateResource("api"),
            ModelTestHelpers.CreateResource("worker")
        };
        var information = SliceInformationViewModel.Create(SliceTestHelpers.CreateInformation(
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
            ]));
        var viewModel = new Components.Legacy.Pages.Resources.ResourcesViewModel
        {
            SelectedViewKind = Components.Legacy.Pages.Resources.ResourceViewKind.Table
        };
        foreach (var resource in resources)
        {
            information.ApplyToResource(resource);
            viewModel.ResourceTypesToVisibility[resource.ResourceType] = true;
            viewModel.ResourceStatesToVisibility[resource.State ?? string.Empty] = true;
            viewModel.ResourceHealthStatusesToVisibility[resource.HealthStatus?.Humanize() ?? string.Empty] = true;
        }
        foreach (var (slice, visible) in information.CreateVisibility())
        {
            viewModel.ResourceSlicesToVisibility[slice] = visible;
        }

        Assert.True(viewModel.Filter(resources[0]));
        Assert.False(viewModel.Filter(resources[1]));
        Assert.True(viewModel.Filter(resources[1], includeExcludedFromSelection: true));

        viewModel.ShowHiddenResources = true;
        Assert.True(viewModel.Filter(resources[1]));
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
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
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
                () => resourceChannel));
        SetupResourceGraphModule();
        try
        {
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
        finally
        {
            resourceChannel.Writer.TryComplete();
        }
    }

    private void SetupResourceGraphModule()
    {
        var resourceGraphModule = JSInterop.SetupModule("/js/app-resourcegraph.js");
        resourceGraphModule.Mode = JSRuntimeMode.Loose;
    }
}
