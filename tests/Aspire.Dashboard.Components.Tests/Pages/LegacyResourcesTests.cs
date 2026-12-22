// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Bunit;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesTests : DashboardTestContext
{
    [Fact]
    public void LegacySliceBanner_LeavesAllResourcesVisible()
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
                Assert.Equal(["api", "mail", "worker"], cut.Instance.GetFilteredResources().Select(resource => resource.Name).Order(StringComparer.Ordinal));
                Assert.Equal("Web, Data", cut.Find(".resource-slice-name").TextContent);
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
