// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.ServiceClient;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Aspire.DashboardService.Proto.V1;

namespace Aspire.Dashboard.Components.Tests.Shared;

internal static class SliceTestHelpers
{
    public static SliceInformation CreateInformation(
        IReadOnlyList<string>? selectedSlices = null,
        IReadOnlyList<SliceMetadata>? metadata = null)
    {
        var information = new SliceInformation();
        information.SelectedSlices.AddRange(selectedSlices ?? []);
        information.SliceMetadata.AddRange(metadata ?? []);

        return information;
    }

    public static SliceMetadata CreateMetadata(
        string name,
        string? displayName = null,
        string? description = null)
    {
        var metadata = new SliceMetadata
        {
            Name = name,
            Id = $"slice:{name}"
        };
        if (displayName is not null)
        {
            metadata.DisplayName = displayName;
        }
        if (description is not null)
        {
            metadata.Description = description;
        }

        return metadata;
    }

    public static ResourceViewModel CreateResource(
        string name,
        IReadOnlyList<string>? slices = null,
        string? inheritedFrom = null,
        bool explicitStart = false,
        string? exclusion = null,
        KnownResourceState? state = KnownResourceState.Running,
        string? displayName = null,
        ImmutableArray<CommandViewModel>? commands = null,
        ImmutableArray<RelationshipViewModel>? relationships = null,
        bool hidden = false,
        Dictionary<string, ResourcePropertyViewModel>? properties = null)
    {
        var allProperties = ModelTestHelpers.CreateSliceProperties(slices, inheritedFrom, explicitStart, exclusion);
        foreach (var (key, value) in properties ?? [])
        {
            allProperties[key] = value;
        }

        return ModelTestHelpers.CreateResource(
            name,
            state: state,
            displayName: displayName,
            properties: allProperties,
            commands: commands,
            relationships: relationships,
            hidden: hidden);
    }
}

internal sealed class SliceTestDashboardClient : TestDashboardClient, IDashboardClient
{
    public SliceInformationViewModel? Slices { get; private set; }
    SliceInformationViewModel? IDashboardClient.Slices => Slices;

    public SliceTestDashboardClient(
        SliceInformation information,
        IList<ResourceViewModel> initialResources,
        Func<Channel<IReadOnlyList<ResourceViewModelChange>>> resourceChannelProvider,
        string? applicationName = null,
        Func<string, Channel<IReadOnlyList<ResourceLogLine>>>? consoleLogsChannelProvider = null,
        Channel<ResourceCommandResponseViewModel>? resourceCommandsChannel = null,
        Func<string, string, CommandViewModel, ExecuteResourceCommandOptions, CancellationToken, Task<ResourceCommandResponseViewModel>>? executeResourceCommand = null)
        : base(
            isEnabled: true,
            applicationName: applicationName,
            consoleLogsChannelProvider: consoleLogsChannelProvider,
            resourceChannelProvider: resourceChannelProvider,
            resourceCommandsChannel: resourceCommandsChannel,
            executeResourceCommand: executeResourceCommand,
            initialResources: initialResources)
    {
        Slices = SliceInformationViewModel.Create(information);
    }
}
