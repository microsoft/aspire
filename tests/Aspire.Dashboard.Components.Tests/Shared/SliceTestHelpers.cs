// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.ServiceClient;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;

namespace Aspire.Dashboard.Components.Tests.Shared;

internal static class SliceTestHelpers
{
    public static SliceInformation CreateInformation(
        string? selectedSlice = null,
        IReadOnlyList<string>? groups = null,
        IReadOnlyList<SliceResourceInfo>? resources = null)
    {
        var information = new SliceInformation();
        if (selectedSlice is not null)
        {
            information.SelectedSlice = selectedSlice;
        }
        information.Slices.AddRange(groups ?? []);
        information.Resources.AddRange(resources ?? []);

        return information;
    }

    public static SliceResourceInfo CreateResource(
        string name,
        IReadOnlyList<string>? groups = null,
        string? inheritedFrom = null,
        bool explicitStart = false,
        SliceExclusionReason exclusionReason = SliceExclusionReason.None,
        SliceBuildType buildType = SliceBuildType.NotCoordinated)
    {
        var resource = new SliceResourceInfo
        {
            Name = name,
            ExplicitStart = explicitStart,
            ExclusionReason = exclusionReason,
            BuildType = buildType
        };
        resource.Slices.AddRange(groups ?? []);
        if (inheritedFrom is not null)
        {
            resource.InheritedFrom = inheritedFrom;
        }

        return resource;
    }
}

internal sealed class SliceTestDashboardClient : TestDashboardClient, IDashboardClient
{
    public SliceInformationViewModel? Slices { get; }

    public SliceTestDashboardClient(
        SliceInformation information,
        IList<ResourceViewModel> initialResources,
        Func<Channel<IReadOnlyList<ResourceViewModelChange>>> resourceChannelProvider,
        string? applicationName = null,
        Func<string, Channel<IReadOnlyList<ResourceLogLine>>>? consoleLogsChannelProvider = null,
        Func<string, string, CommandViewModel, ExecuteResourceCommandOptions, CancellationToken, Task<ResourceCommandResponseViewModel>>? executeResourceCommand = null)
        : base(
            isEnabled: true,
            applicationName: applicationName,
            consoleLogsChannelProvider: consoleLogsChannelProvider,
            resourceChannelProvider: resourceChannelProvider,
            executeResourceCommand: executeResourceCommand,
            initialResources: initialResources)
    {
        Slices = SliceInformationViewModel.Create(information);
        foreach (var resource in initialResources)
        {
            Slices.ApplyToResource(resource);
        }
    }
}
