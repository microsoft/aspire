// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesTests : DashboardTestContext
{
    [Fact]
    public void LegacyFilter_HidesResourcesNotInSlicesUnlessSelectedOrShown()
    {
        var resources = new List<ResourceViewModel>
        {
            SliceTestHelpers.CreateResource("api", slices: ["Web"]),
            SliceTestHelpers.CreateResource("worker", slices: ["Data"], exclusion: ResourceSliceViewModel.NotInSelectedSlices),
            ModelTestHelpers.CreateResource("added-later")
        };
        var viewModel = new Components.Legacy.Pages.Resources.ResourcesViewModel
        {
            SelectedViewKind = Components.Legacy.Pages.Resources.ResourceViewKind.Table
        };
        foreach (var resource in resources)
        {
            viewModel.ResourceTypesToVisibility[resource.ResourceType] = true;
            viewModel.ResourceStatesToVisibility[resource.State ?? string.Empty] = true;
            viewModel.ResourceHealthStatusesToVisibility[resource.HealthStatus?.Humanize() ?? string.Empty] = true;
        }

        Assert.True(viewModel.Filter(resources[0]));
        Assert.False(viewModel.Filter(resources[1]));
        Assert.True(viewModel.Filter(resources[2]));
        Assert.True(viewModel.Filter(resources[1], includeExcludedFromSelection: true));

        // Showing author-hidden resources is separate from showing resources that aren't in the selected slices.
        viewModel.ShowHiddenResources = true;
        Assert.False(viewModel.Filter(resources[1]));

        viewModel.ShowResourcesNotInSlices = true;
        Assert.True(viewModel.Filter(resources[1]));
    }

    [Fact]
    public void LegacySliceBanner_CountsAndTogglesResourcesNotInSlices()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resourceChannel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourcesPage(
            this,
            viewport,
            new SliceTestDashboardClient(
                SliceTestHelpers.CreateInformation(selectedSlices: ["Web", "Data"]),
                [
                    SliceTestHelpers.CreateResource("api", slices: ["Web"]),
                    SliceTestHelpers.CreateResource("worker", slices: ["Data"]),
                    SliceTestHelpers.CreateResource("mail", slices: ["Mail"], exclusion: ResourceSliceViewModel.NotInSelectedSlices)
                ],
                () => resourceChannel));
        SetupResourceGraphModule();
        try
        {
            var cut = Render<Components.Legacy.Pages.Resources>(builder => builder.AddCascadingValue(viewport));
            cut.WaitForAssertion(() =>
            {
                Assert.Equal(["api", "worker"], cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));
                Assert.Equal("Web, Data", cut.Find(".resource-slice-name").TextContent);
                Assert.Equal("1 resource not running in these slices", cut.Find(".resource-slice-count").TextContent);
                Assert.Equal("false", cut.Find(".resource-slice-toggle").GetAttribute("aria-pressed"));
            });

            cut.Find(".resource-slice-toggle").Click();

            cut.WaitForAssertion(() =>
            {
                Assert.Equal(["api", "mail", "worker"], cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));
                Assert.Equal("true", cut.Find(".resource-slice-toggle").GetAttribute("aria-pressed"));
            });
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
