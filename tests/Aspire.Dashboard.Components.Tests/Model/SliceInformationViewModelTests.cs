// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Tests;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.WellKnownTypes;
using Aspire.Tests.Shared.DashboardModel;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Model;

public class SliceInformationViewModelTests
{
    [Fact]
    public void Create_ReadsSelectedSlicesAndMetadata()
    {
        var information = SliceTestHelpers.CreateInformation(
            selectedSlices: ["Web", "Data", "web"],
            metadata:
            [
                SliceTestHelpers.CreateMetadata("Web", displayName: "Web tier", description: "Frontend and API resources"),
                SliceTestHelpers.CreateMetadata("Data")
            ]);

        var model = SliceInformationViewModel.Create(information);

        Assert.Equal(["Web", "Data"], model.SelectedSlices);
        Assert.Equal(["Web tier", "Data"], model.SelectedSliceDisplayNames);
        Assert.Null(model.SelectedSliceDescription);
        Assert.Equal("slice:Web", model.Metadata["web"].Id);
    }

    [Fact]
    public void SelectedSliceDescription_OnlyForSingleSelectedSlice()
    {
        var model = SliceInformationViewModel.Create(SliceTestHelpers.CreateInformation(
            selectedSlices: ["Web"],
            metadata: [SliceTestHelpers.CreateMetadata("Web", description: "Frontend and API resources")]));

        Assert.Equal("Frontend and API resources", model.SelectedSliceDescription);
    }

    [Fact]
    public void Slice_ReadsMembershipFromResourceProperties()
    {
        var resource = SliceTestHelpers.CreateResource(
            "api",
            slices: ["Web", "Shared", "shared"],
            inheritedFrom: "parent",
            explicitStart: true,
            exclusion: ResourceSliceViewModel.ExcludedFromSlices);

        var slice = Assert.IsType<ResourceSliceViewModel>(resource.Slice);
        Assert.Equal(["Web", "Shared"], slice.Slices);
        Assert.Equal("parent", slice.InheritedFrom);
        Assert.True(slice.ExplicitStart);
        Assert.Equal(ResourceSliceViewModel.ExcludedFromSlices, slice.Exclusion);
        Assert.False(SliceInformationViewModel.IsExcludedFromSelection(resource));
    }

    [Theory]
    [InlineData(ResourceSliceViewModel.BuildAtStartup, null, "Localized:ResourceSlicesBuildAtStartup")]
    [InlineData(ResourceSliceViewModel.BuildAtStartupPersistent, null, "Localized:ResourceSlicesBuildAtStartupPersistent")]
    [InlineData(ResourceSliceViewModel.BuildAtStartupShared, "frontend", "Localized:ResourceSlicesBuildAtStartupShared:frontend")]
    [InlineData(ResourceSliceViewModel.BuildAtStartupShared, null, "Localized:ResourceSlicesBuildAtStartupSharedUnknown")]
    [InlineData(ResourceSliceViewModel.BuildOnFirstStart, null, "Localized:ResourceSlicesBuildOnFirstStart")]
    [InlineData("fromNewerAppHost", null, null)]
    public void GetProperties_ShowsBuildFromResourceProperties(string build, string? sharedWith, string? expected)
    {
        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Resource.SliceBuild] = CreateProperty(KnownProperties.Resource.SliceBuild, build)
        };
        if (sharedWith is not null)
        {
            properties[KnownProperties.Resource.SliceBuildSharedWith] = CreateProperty(KnownProperties.Resource.SliceBuildSharedWith, sharedWith);
        }
        var resource = SliceTestHelpers.CreateResource("api", slices: ["Web"], properties: properties);

        var slice = Assert.IsType<ResourceSliceViewModel>(resource.Slice);
        var buildRows = SliceDisplayHelpers.GetProperties(slice, information: null, new TestStringLocalizer<Resources.Resources>())
            .Where(property => property.Name == KnownProperties.Resource.SliceBuild)
            .Select(property => property.Value.StringValue);

        Assert.Equal(expected is null ? [] : [expected], buildRows);
        Assert.True(SliceDisplayHelpers.IsSliceProperty(KnownProperties.Resource.SliceBuild));
        Assert.True(SliceDisplayHelpers.IsSliceProperty(KnownProperties.Resource.SliceBuildSharedWith));

        static ResourcePropertyViewModel CreateProperty(string name, string value) =>
            new(name, Value.ForString(value), isValueSensitive: false, knownProperty: null, sortOrder: 0, displayName: null, isHighlighted: false);
    }

    [Fact]
    public void Slice_RuntimeAddedResourceHasNoSliceAndIsNotExcluded()
    {
        var resource = ModelTestHelpers.CreateResource("added-later");

        Assert.Null(resource.Slice);
        Assert.False(SliceInformationViewModel.IsExcludedFromSelection(resource));
    }

    [Fact]
    public void IsExcludedFromSelection_MatchesNotInSelectedSlices()
    {
        var resource = SliceTestHelpers.CreateResource("worker", slices: ["Data"], exclusion: ResourceSliceViewModel.NotInSelectedSlices);

        Assert.True(SliceInformationViewModel.IsExcludedFromSelection(resource));
    }

    [Fact]
    public void GetMembers_GroupsReplicasByDisplayName()
    {
        ResourceViewModel[] resources =
        [
            SliceTestHelpers.CreateResource("api-abc", slices: ["Web"], displayName: "api"),
            SliceTestHelpers.CreateResource("api-def", slices: ["Web"], displayName: "api"),
            SliceTestHelpers.CreateResource("worker", slices: ["Data"], exclusion: ResourceSliceViewModel.NotInSelectedSlices),
            SliceTestHelpers.CreateResource("hidden", slices: ["web"], hidden: true),
            ModelTestHelpers.CreateResource("added-later")
        ];

        Assert.Equal(["api"], SliceInformationViewModel.GetMembers("Web", resources, showHiddenResources: false));
        Assert.Equal(["api", "hidden"], SliceInformationViewModel.GetMembers("Web", resources, showHiddenResources: true));
        Assert.Equal(["worker"], SliceInformationViewModel.GetMembers("Data", resources, showHiddenResources: false));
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
            SliceTestHelpers.CreateInformation(selectedSlices: ["Web", "Data"]),
            [],
            Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);

        Assert.Equal(["Web", "Data"], client.Slices?.SelectedSlices);
    }

    [Fact]
    public void Create_EmptyInformationHasNoSelection()
    {
        var model = SliceInformationViewModel.Create(new SliceInformation());

        Assert.Empty(model.SelectedSlices);
        Assert.Empty(model.Metadata);
        Assert.Null(model.SelectedSliceDescription);
    }
}
