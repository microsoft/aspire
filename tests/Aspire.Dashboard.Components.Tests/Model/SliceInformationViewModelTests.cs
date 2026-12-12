// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests.Shared.DashboardModel;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Model;

public class SliceInformationViewModelTests
{
    [Fact]
    public void Create_ProjectsApplicationAndResourceMetadata()
    {
        var information = new SliceInformation
        {
            SelectedSlice = "Web"
        };
        information.Slices.AddRange(["Web", "Data", "Empty", "web"]);
        information.SliceMetadata.Add(new SliceMetadata
        {
            Name = "Web",
            Id = "slice:web",
            DisplayName = "Web tier",
            Description = "Frontend and API resources"
        });
        information.Resources.Add(CreateResourceInformation(
            name: "api",
            groups: ["Web", "Shared", "shared"],
            inheritedFrom: "parent",
            explicitStart: true,
            exclusionReason: SliceExclusionReason.ExemptFromSelection,
            buildType: SliceBuildType.InitialShared));

        var model = SliceInformationViewModel.Create(information);

        Assert.Equal("Web", model.SelectedSlice);
        Assert.Equal("Web tier", model.SelectedSliceDisplayName);
        Assert.Equal("Frontend and API resources", model.SelectedSliceDescription);
        Assert.Equal(["Web", "Data", "Empty"], model.Slices);

        var resource = Assert.IsType<ResourceSliceViewModel>(model.FindResource("API"));
        Assert.Equal("Web", resource.SelectedSlice);
        Assert.Equal(["Web", "Shared"], resource.Slices);
        Assert.Equal("parent", resource.InheritedFrom);
        Assert.True(resource.ExplicitStart);
        Assert.Equal(SliceExclusionReason.ExemptFromSelection, resource.ExclusionReason);
        Assert.Equal(SliceBuildType.InitialShared, resource.BuildType);
    }

    [Fact]
    public void ApplyToResource_UsesDisplayNameAndPreservesReplicas()
    {
        var information = new SliceInformation();
        information.Slices.Add("Web");
        information.Resources.Add(CreateResourceInformation(name: "api", groups: ["Web"]));
        var model = SliceInformationViewModel.Create(information);
        var replica1 = ModelTestHelpers.CreateResource(resourceName: "api-abc", displayName: "api");
        var replica2 = ModelTestHelpers.CreateResource(resourceName: "api-def", displayName: "API");
        var unknown = ModelTestHelpers.CreateResource(resourceName: "worker", displayName: "worker");

        model.ApplyToResource(replica1);
        model.ApplyToResource(replica2);
        model.ApplyToResource(unknown);

        Assert.NotSame(replica1, replica2);
        Assert.Equal("api-abc", replica1.Name);
        Assert.Equal("api-def", replica2.Name);
        Assert.Same(replica1.Slice, replica2.Slice);
        Assert.Null(unknown.Slice);
    }

    [Fact]
    public void CreateVisibility_AndIsVisible_UseEffectiveMembership()
    {
        var information = new SliceInformation();
        information.Slices.AddRange(["Web", "Data", "Empty"]);
        information.Resources.Add(CreateResourceInformation(name: "api", groups: ["Web", "Data"]));
        information.Resources.Add(CreateResourceInformation(name: "worker", groups: []));
        var model = SliceInformationViewModel.Create(information);
        var api = ModelTestHelpers.CreateResource(resourceName: "api");
        var worker = ModelTestHelpers.CreateResource(resourceName: "worker");
        var unknown = ModelTestHelpers.CreateResource(resourceName: "unknown");
        model.ApplyToResource(api);
        model.ApplyToResource(worker);

        var visibility = model.CreateVisibility();

        Assert.Equal(["", "Data", "Empty", "Web"], visibility.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.True(SliceInformationViewModel.IsVisible(api, visibility));
        visibility["Web"] = false;
        Assert.True(SliceInformationViewModel.IsVisible(api, visibility));
        visibility["Data"] = false;
        Assert.False(SliceInformationViewModel.IsVisible(api, visibility));
        visibility[string.Empty] = false;
        Assert.False(SliceInformationViewModel.IsVisible(worker, visibility));
        Assert.True(SliceInformationViewModel.IsVisible(unknown, visibility));
    }

    [Fact]
    public void ReconcileVisibility_RemovesStaleKeysAndPreservesCompatibleHiddenGroups()
    {
        var first = new SliceInformation();
        first.Slices.AddRange(["Web", "Data"]);
        var visibility = SliceInformationViewModel.Create(first).CreateVisibility();
        visibility["Data"] = false;

        var second = new SliceInformation();
        second.Slices.AddRange(["Data", "Worker"]);
        SliceInformationViewModel.ReconcileVisibility(
            SliceInformationViewModel.Create(second),
            visibility,
            visibility.Where(pair => !pair.Value).Select(pair => pair.Key).ToList());

        Assert.Equal(["Data", "Worker"], visibility.Keys.Order(StringComparer.Ordinal));
        Assert.False(visibility["Data"]);
        Assert.True(visibility["Worker"]);
    }

    [Fact]
    public void IsExcludedFromSelection_OnlyMatchesActiveSliceExclusion()
    {
        var resource = ModelTestHelpers.CreateResource("api");
        resource.Slice = new ResourceSliceViewModel(
            "Web", ["Data"], null, false, SliceExclusionReason.NotInSelectedSlice, SliceBuildType.Deferred);

        Assert.True(SliceInformationViewModel.IsExcludedFromSelection(resource));

        resource.Slice = resource.Slice with { ExclusionReason = SliceExclusionReason.ExemptFromSelection };
        Assert.False(SliceInformationViewModel.IsExcludedFromSelection(resource));
    }

    [Fact]
    public void DashboardClient_DefaultSlices_IsNull()
    {
        IDashboardClient client = new TestDashboardClient();

        Assert.Null(client.Slices);
    }

    [Fact]
    public void SliceTestDashboardClient_ExposesSlicesThroughInterface()
    {
        IDashboardClient client = new SliceTestDashboardClient(
            new SliceInformation { Slices = { "Web" } },
            [],
            Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);

        Assert.Equal(["Web"], client.Slices?.Slices);
    }

    [Fact]
    public void Create_SupportedEmptyMetadataHasNoFiltersOrResourceMembership()
    {
        var model = SliceInformationViewModel.Create(new SliceInformation());
        var resource = ModelTestHelpers.CreateResource("api");

        model.ApplyToResource(resource);

        Assert.Null(model.SelectedSlice);
        Assert.Empty(model.Slices);
        Assert.Empty(model.Resources);
        Assert.Empty(model.CreateVisibility());
        Assert.Null(resource.Slice);
    }

    private static SliceResourceInfo CreateResourceInformation(
        string name,
        IReadOnlyList<string> groups,
        string? inheritedFrom = null,
        bool explicitStart = false,
        SliceExclusionReason exclusionReason = SliceExclusionReason.None,
        SliceBuildType buildType = SliceBuildType.NotCoordinated)
    {
        var information = new SliceResourceInfo
        {
            Name = name,
            ExplicitStart = explicitStart,
            ExclusionReason = exclusionReason,
            BuildType = buildType
        };
        information.Slices.AddRange(groups);
        if (inheritedFrom is not null)
        {
            information.InheritedFrom = inheritedFrom;
        }

        return information;
    }
}
