// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class ResourceOverviewSliceTests : DashboardTestContext
{
    private static readonly (string Name, string Value)[] s_expectedProperties =
    [
        ("Slices", "Web, Shared"),
        ("Inherited from", "parent"),
        ("Explicit start", "Yes")
    ];

    [Fact]
    public void Overview_DisplaysReadOnlySliceMetadataSeparately()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.SelectedResourceNames));
        var values = GetStatusValues(cut);

        Assert.Equal(
            ["Display name", "State", "Health state", "Type", "Start time", "Stop time", "Slices", "Inherited from", "Explicit start"],
            values.Keys);
        Assert.Equal(s_expectedProperties, values.TakeLast(3).Select(pair => (pair.Key, pair.Value)));
        Assert.Equal("Running", values["State"]);
    }

    [Theory]
    [InlineData(SliceBuildType.InitialShared, "Not in active slice 'Web'")]
    [InlineData(SliceBuildType.Deferred, "Not in active slice 'Web', deferred build")]
    public void Overview_ExclusionExplainedInStateDetails(SliceBuildType buildType, string expectedStateDetails)
    {
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            slice: SliceTestHelpers.CreateResource(
                "api",
                groups: ["Shared"],
                exclusionReason: SliceExclusionReason.NotInSelectedSlice,
                buildType: buildType),
            state: KnownResourceState.NotStarted);

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal(expectedStateDetails, status["State details"]);
            Assert.Equal(
                ["Display name", "State", "State details", "Type", "Start time", "Stop time", "Slices"],
                status.Keys);
            Assert.Equal([("Slices", "Shared")], GetPropertyValues(cut));
            Assert.Equal(
                [("Web", "worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            var stateDetails = cut.Find("[aria-labelledby='overview-status-title']")
                .QuerySelectorAll(".overview-status-grid td.nameColumn").Single(cell => cell.TextContent.Trim() == "State details").NextElementSibling!;
            var tooltipTarget = Assert.Single(stateDetails.QuerySelectorAll("[tabindex]"));
            Assert.Equal("Web", tooltipTarget.TextContent.Trim());
        });
    }

    [Fact]
    public async Task Overview_ManualStartReplacesExclusionWithCurrentStateDetails()
    {
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            state: KnownResourceState.NotStarted,
            resourceChannel: channel);

        cut.WaitForAssertion(() =>
            Assert.Equal("Not in active slice 'Web', deferred build", GetStatusValues(cut)["State details"]));
        var slice = cut.Instance.ResourceByName["api"].Slice;

        foreach (var state in new[] { KnownResourceState.Running, KnownResourceState.FailedToStart, KnownResourceState.Exited })
        {
            var updatedResource = ModelTestHelpers.CreateResource("api", state: state);
            updatedResource.Slice = slice;
            await channel.Writer.WriteAsync([
                new ResourceViewModelChange(ResourceViewModelChangeType.Upsert, updatedResource)
            ]);

            cut.WaitForAssertion(() =>
            {
                var status = GetStatusValues(cut);
                var expectedState = state switch
                {
                    KnownResourceState.Running => "Running",
                    KnownResourceState.FailedToStart => "Failed to start",
                    _ => "Exited"
                };
                Assert.Equal(expectedState, status["State"]);
                if (state == KnownResourceState.Running)
                {
                    Assert.Equal(
                        ["Display name", "State", "Health state", "Type", "Start time", "Stop time", "Slices", "Inherited from", "Explicit start"],
                        status.Keys);
                }
                else
                {
                    var expectedDescription = state == KnownResourceState.FailedToStart
                        ? $"{updatedResource.ResourceTypeDisplayName} failed to start."
                        : $"{updatedResource.ResourceTypeDisplayName} is no longer running.";
                    Assert.Equal(expectedDescription, status["State details"]);
                }
                Assert.Equal(s_expectedProperties, GetPropertyValues(cut));
                Assert.Equal(
                    [("Web", "api, worker"), ("Shared", "api, cache")],
                    GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overview_SliceBlockerShowsReasonPathAndStartsBlocker(bool hasRunningReplica)
    {
        var responses = Channel.CreateUnbounded<ResourceCommandResponseViewModel>();
        var start = new CommandViewModel(
            CommandViewModel.StartCommand,
            CommandViewModelState.Enabled,
            "Start",
            "",
            confirmationMessage: "",
            argumentInputs: [],
            isHighlighted: true,
            iconName: "",
            iconVariant: Microsoft.FluentUI.AspNetCore.Components.IconVariant.Regular);
        var blocker = ModelTestHelpers.CreateResource(
            hasRunningReplica ? "setup-2" : "setup",
            displayName: "setup",
            state: KnownResourceState.NotStarted,
            commands: [start]);
        var blockers = hasRunningReplica
            ? new[] { ModelTestHelpers.CreateResource("setup-1", displayName: "setup", state: KnownResourceState.Running), blocker }
            : [blocker];
        var properties = CreateSliceBlockerProperties(
            blocker: "setup",
            reason: ResourceViewModelExtensions.SliceBlockerViewModel.ExplicitStartReason,
            path: "web --wait--> api --wait-for-completion--> setup");
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            state: KnownResourceState.Waiting,
            resourceProperties: properties,
            additionalResources: blockers,
            resourceCommandsChannel: responses);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Waiting: setup must be started explicitly, via api", GetStatusValues(cut)["State"]);
            Assert.Equal("Waiting for setup, which must be started explicitly, via api.", GetStatusValues(cut)["State details"]);
            var blockerSection = cut.Find(".overview-slice-blocker");
            Assert.Equal("Blocked by", blockerSection.QuerySelector("h3")!.TextContent.Trim());
            Assert.Contains("setup must be started explicitly.", blockerSection.TextContent, StringComparison.Ordinal);
            Assert.Contains("web — wait → api — wait-for-completion → setup", blockerSection.TextContent, StringComparison.Ordinal);
            Assert.Equal("Start setup", blockerSection.QuerySelector("fluent-button")!.TextContent.Trim());
            Assert.DoesNotContain(
                GetPropertyValues(cut),
                property => property.Name is KnownProperties.Resource.SliceBlockedBy or KnownProperties.Resource.SliceBlockedByReason or KnownProperties.Resource.SliceBlockedByPath);
        });

        var click = cut.InvokeAsync(() => cut.Find(".overview-slice-blocker fluent-button").ClickAsync(new()));
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => cut.Instance.IsResourceCommandExecuting(blocker, start),
            "Slice blocker Start command begins executing");
        responses.Writer.TryWrite(new ResourceCommandResponseViewModel
        {
            Kind = Aspire.Dashboard.Model.ResourceCommandResponseKind.Succeeded
        });
        await click;

        Assert.False(cut.Instance.IsResourceCommandExecuting(blocker, start));
    }

    [Fact]
    public void Overview_SliceBlockerWithoutEnabledStartLinksToBlocker()
    {
        var blocker = ModelTestHelpers.CreateResource("setup", state: KnownResourceState.NotStarted);
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            state: KnownResourceState.Waiting,
            resourceProperties: CreateSliceBlockerProperties(
                blocker: "setup",
                reason: ResourceViewModelExtensions.SliceBlockerViewModel.NotInSliceReason,
                path: "web --wait-for-completion--> setup"),
            additionalResources: [blocker]);

        cut.WaitForAssertion(() =>
        {
            var link = cut.Find(".overview-slice-blocker a");
            Assert.Equal("View", link.TextContent.Trim());
            Assert.Equal("/resources/setup", link.GetAttribute("href"));
            Assert.Empty(cut.FindAll(".overview-slice-blocker fluent-button"));
        });
    }

    [Fact]
    public void Overview_PropertiesDisplayReadOnlySliceMetadata()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() => Assert.Equal(s_expectedProperties, GetPropertyValues(cut)));
    }

    [Fact]
    public void Overview_ExpandedAndCorePropertiesIncludeSliceMetadata()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 11);
        var propertiesSelector = "[aria-labelledby='overview-properties-title']";

        cut.WaitForAssertion(() => Assert.Equal(10, GetPropertyValues(cut).Length));
        cut.Find($"{propertiesSelector} .overview-show-more").Click();

        cut.WaitForAssertion(() =>
        {
            var properties = GetPropertyValues(cut);
            Assert.Equal(14, properties.Length);
            Assert.Equal(s_expectedProperties, properties.Skip(11));
        });

        cut.Find($"{propertiesSelector} [aria-label='Show core properties']").Click();
        cut.WaitForAssertion(() => Assert.Equal(s_expectedProperties, GetPropertyValues(cut)));
    }

    [Theory]
    [InlineData(SliceBuildType.Initial)]
    [InlineData(SliceBuildType.InitialPersistent)]
    [InlineData(SliceBuildType.InitialShared)]
    [InlineData(SliceBuildType.Pending)]
    [InlineData(SliceBuildType.NotCoordinated)]
    [InlineData(SliceBuildType.Deferred)]
    public void Overview_DefaultMetadataDoesNotShowExtraRows(SliceBuildType buildType)
    {
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            slice: SliceTestHelpers.CreateResource(
                "api",
                groups: ["Web"],
                exclusionReason: SliceExclusionReason.ExemptFromSelection,
                buildType: buildType));

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal("Slices", status.Keys.Last());
            Assert.Equal([("Slices", "Web")], GetPropertyValues(cut));
        });
    }

    [Fact]
    public void Overview_GroupValuesExposeEffectiveMembersOnHoverAndFocus()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                [("Web", "api, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            Assert.Equal(
                [("Web", "api, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-properties-title']")));
        });
    }

    [Fact]
    public async Task Overview_GroupMembersFollowHiddenResourceVisibility()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                [("Web", "api, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            Assert.Equal(
                [("Web", "api, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-properties-title']")));
        });

        await cut.InvokeAsync(() => cut.Instance.ShowHiddenResourcesChanged.InvokeAsync(true));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(
                [("Web", "api, api-rebuilder, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            Assert.Equal(
                [("Web", "api, api-rebuilder, worker"), ("Shared", "api, cache")],
                GetGroupValues(cut.Find("[aria-labelledby='overview-properties-title']")));
        });
    }

    [Fact]
    public void Overview_OlderAppHostKeepsDefaultStatusRows()
    {
        var cut = RenderOverview(withSlices: false, customPropertyCount: 0);

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.SelectedResourceNames));

        Assert.Equal(["Display name", "State", "Health state", "Type", "Start time", "Stop time"], GetStatusValues(cut).Keys);
        Assert.Empty(GetPropertyValues(cut));
    }

    private IRenderedComponent<ResourcesLayout> RenderOverview(
        bool withSlices,
        int customPropertyCount,
        SliceResourceInfo? slice = null,
        KnownResourceState state = KnownResourceState.Running,
        Channel<IReadOnlyList<ResourceViewModelChange>>? resourceChannel = null,
        IReadOnlyDictionary<string, ResourcePropertyViewModel>? resourceProperties = null,
        IReadOnlyList<ResourceViewModel>? additionalResources = null,
        Channel<ResourceCommandResponseViewModel>? resourceCommandsChannel = null,
        Func<string, string, CommandViewModel, ExecuteResourceCommandOptions, CancellationToken, Task<ResourceCommandResponseViewModel>>? executeResourceCommand = null)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var properties = Enumerable.Range(1, customPropertyCount).ToDictionary(
            number => $"custom-{number:D2}",
            number => new ResourcePropertyViewModel($"custom-{number:D2}", Value.ForString($"value-{number}"), false, null, 0, null, false));
        if (resourceProperties is not null)
        {
            foreach (var (name, property) in resourceProperties)
            {
                properties.Add(name, property);
            }
        }
        var resource = ModelTestHelpers.CreateResource("api", state: state, properties: properties);
        var resources = new List<ResourceViewModel>
        {
            resource,
            ModelTestHelpers.CreateResource("api-rebuilder", hidden: true),
            ModelTestHelpers.CreateResource("worker-1", displayName: "worker", hidden: true),
            ModelTestHelpers.CreateResource("worker-2", displayName: "worker")
        };
        resources.AddRange(additionalResources ?? []);
        var channel = resourceChannel ?? Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        IDashboardClient client = withSlices
            ? new SliceTestDashboardClient(
                SliceTestHelpers.CreateInformation(
                    selectedSlice: "Web",
                    groups: ["Web", "Shared"],
                    resources:
                    [
                        slice ?? SliceTestHelpers.CreateResource(
                            "api",
                            groups: ["Web", "Shared"],
                            inheritedFrom: "parent",
                            explicitStart: true,
                            exclusionReason: SliceExclusionReason.NotInSelectedSlice,
                            buildType: SliceBuildType.Deferred),
                        SliceTestHelpers.CreateResource("worker", groups: ["Web"], inheritedFrom: "api"),
                        SliceTestHelpers.CreateResource("api-rebuilder", groups: ["Web"], inheritedFrom: "api"),
                        SliceTestHelpers.CreateResource("cache", groups: ["Shared"])
                    ]),
                resources,
                () => channel,
                resourceCommandsChannel: resourceCommandsChannel,
                executeResourceCommand: executeResourceCommand)
            : new TestDashboardClient(isEnabled: true, initialResources: resources, resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, client);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/api");

        return Render<ResourcesLayout>(parameters => parameters
            .AddCascadingValue(viewport)
            .Add(layout => layout.Body, builder =>
            {
                builder.OpenComponent<Overview>(0);
                builder.AddAttribute(1, nameof(Overview.ResourceName), "api");
                builder.CloseComponent();
            }));
    }

    private static Dictionary<string, ResourcePropertyViewModel> CreateSliceBlockerProperties(string blocker, string reason, string path) =>
        new()
        {
            [KnownProperties.Resource.SliceBlockedBy] = CreateStringArrayProperty(KnownProperties.Resource.SliceBlockedBy, blocker),
            [KnownProperties.Resource.SliceBlockedByReason] = CreateStringArrayProperty(KnownProperties.Resource.SliceBlockedByReason, reason),
            [KnownProperties.Resource.SliceBlockedByPath] = CreateStringArrayProperty(KnownProperties.Resource.SliceBlockedByPath, path)
        };

    private static ResourcePropertyViewModel CreateStringArrayProperty(string name, params string[] values) =>
        new(name, Value.ForList(values.Select(Value.ForString).ToArray()), false, null, 0, displayName: null, isHighlighted: false);

    private static Dictionary<string, string> GetStatusValues(IRenderedComponent<ResourcesLayout> cut)
    {
        var status = cut.Find("[aria-labelledby='overview-status-title']");
        return status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(
            cell => cell.TextContent.Trim(),
            cell => cell.NextElementSibling!.TextContent.Trim());
    }

    private static (string Name, string Value)[] GetPropertyValues(IRenderedComponent<ResourcesLayout> cut)
    {
        var properties = cut.Find("[aria-labelledby='overview-properties-title']");
        return properties.QuerySelectorAll(".fluent-data-grid-row")
            .Select(row => (
                row.QuerySelector(".nameColumn")!.TextContent.Trim(),
                row.QuerySelector(".valueColumn")!.TextContent.Trim()))
            .ToArray();
    }

    private static (string Group, string Members)[] GetGroupValues(AngleSharp.Dom.IElement container)
    {
        return container.QuerySelectorAll(".slice-value")
            .Select(element =>
            {
                var members = element.GetAttribute("data-tooltip");
                Assert.Equal("0", element.GetAttribute("tabindex"));
                Assert.Equal(members, element.GetAttribute("aria-description"));
                return (element.TextContent.Trim(), members!);
            })
            .ToArray();
    }
}
