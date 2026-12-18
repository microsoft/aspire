// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class ResourceOverviewSliceTests : DashboardTestContext
{
    private static readonly (string Name, string Value)[] s_expectedStatusSliceValues =
    [
        ("Slices", "Web frontend, Shared"),
        ("Inherited from", "parent"),
        ("Explicit start", "Yes")
    ];

    [Fact]
    public void Overview_StatusCardShowsSliceFactsFromResourceProperties()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.SelectedResourceNames));
        var values = GetStatusValues(cut);

        Assert.Equal(
            ["Display name", "State", "Health state", "Type", "Start time", "Stop time", "Slices", "Inherited from", "Explicit start"],
            values.Keys);
        Assert.Equal(s_expectedStatusSliceValues, values.TakeLast(3).Select(pair => (pair.Key, pair.Value)));
        Assert.Equal("Running", values["State"]);
    }

    [Fact]
    public void Overview_PropertiesCardDoesNotRepeatSliceFacts()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 1);

        cut.WaitForAssertion(() => Assert.Equal([("custom-01", "value-1")], GetPropertyValues(cut)));
    }

    [Fact]
    public void Overview_ResourceNotInSelectedSlicesExplainedInState()
    {
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            apiSliceProperties: ModelTestHelpers.CreateSliceProperties(slices: ["Shared"], exclusion: ResourceSliceViewModel.NotInSelectedSlices),
            state: KnownResourceState.NotStarted);

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal("Not in slice", status["State details"]);
            Assert.Equal(
                ["Display name", "State", "State details", "Type", "Start time", "Stop time", "Slices"],
                status.Keys);
            Assert.Equal([("Shared", "Members: api, cache")], GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            Assert.Empty(GetPropertyValues(cut));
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
            Assert.Equal("Not in slice", GetStatusValues(cut)["State details"]));

        foreach (var state in new[] { KnownResourceState.Running, KnownResourceState.FailedToStart, KnownResourceState.Exited })
        {
            var updatedResource = ModelTestHelpers.CreateResource("api", state: state, properties: CreateApiSliceProperties());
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
                Assert.Equal(
                    [("Web frontend", "Members: api, worker"), ("Shared", "Members: api, cache")],
                    GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']")));
            });
        }
    }

    [Fact]
    public void Overview_WaitingForLinksToDependenciesAndUsesTheirState()
    {
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            apiSliceProperties: new()
            {
                [KnownProperties.Resource.WaitingFor] = new(
                    KnownProperties.Resource.WaitingFor,
                    Value.ForList(Value.ForString("db-instance"), Value.ForString("setup"), Value.ForString("cache")),
                    false, null, 0, null, false)
            },
            state: KnownResourceState.Waiting,
            additionalResources:
            [
                SliceTestHelpers.CreateResource("db-instance", displayName: "db", state: KnownResourceState.NotStarted,
                    exclusion: ResourceSliceViewModel.NotInSelectedSlices),
                ModelTestHelpers.CreateResource("setup", state: KnownResourceState.NotStarted),
                SliceTestHelpers.CreateResource("cache", state: KnownResourceState.Running,
                    exclusion: ResourceSliceViewModel.NotInSelectedSlices)
            ]);

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal("Waiting", status["State"]);
            Assert.Equal("db (Not in slice), setup (Not started), cache", status["Waiting for"]);
            var waitingFor = cut.FindAll(".overview-status-grid td.nameColumn")
                .Single(cell => cell.TextContent.Trim() == "Waiting for").NextElementSibling!;
            Assert.Equal([("db", "/resources/db"), ("setup", "/resources/setup"), ("cache", "/resources/cache")],
                waitingFor.QuerySelectorAll("a").Select(link => (link.TextContent.Trim(), link.GetAttribute("href"))));
            Assert.Empty(GetPropertyValues(cut));
        });
    }

    [Fact]
    public void Overview_ExcludedFromSlicesShowsOnlyMembership()
    {
        var cut = RenderOverview(
            withSlices: true,
            customPropertyCount: 0,
            apiSliceProperties: ModelTestHelpers.CreateSliceProperties(slices: ["Web"], exclusion: ResourceSliceViewModel.ExcludedFromSlices));

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal("Running", status["State"]);
            Assert.Equal("Slices", status.Keys.Last());
            Assert.Equal("Web frontend", status["Slices"]);
        });
    }

    [Fact]
    public void Overview_RuntimeAddedResourceHasNoSliceRows()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0, apiSliceProperties: [], state: KnownResourceState.NotStarted);

        cut.WaitForAssertion(() =>
        {
            var status = GetStatusValues(cut);
            Assert.Equal("Not started", status["State"]);
            Assert.DoesNotContain("Slices", status.Keys);
            Assert.Empty(cut.FindAll(".slice-value"));
        });
    }

    [Fact]
    public async Task Overview_GroupMembersFollowHiddenResourceVisibility()
    {
        var cut = RenderOverview(withSlices: true, customPropertyCount: 0);

        cut.WaitForAssertion(() => Assert.Equal(
            [("Web frontend", "Members: api, worker"), ("Shared", "Members: api, cache")],
            GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']"))));

        await cut.InvokeAsync(() => cut.Instance.ShowHiddenResourcesChanged.InvokeAsync(true));

        cut.WaitForAssertion(() => Assert.Equal(
            [("Web frontend", "Members: api, api-rebuilder, worker"), ("Shared", "Members: api, cache")],
            GetGroupValues(cut.Find("[aria-labelledby='overview-status-title']"))));
    }

    [Fact]
    public void Overview_OlderAppHostKeepsDefaultStatusRows()
    {
        var cut = RenderOverview(withSlices: false, customPropertyCount: 0, apiSliceProperties: []);

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.SelectedResourceNames));

        Assert.Equal(["Display name", "State", "Health state", "Type", "Start time", "Stop time"], GetStatusValues(cut).Keys);
        Assert.Empty(GetPropertyValues(cut));
    }

    private static Dictionary<string, ResourcePropertyViewModel> CreateApiSliceProperties() =>
        ModelTestHelpers.CreateSliceProperties(
            slices: ["Web", "Shared"],
            inheritedFrom: "parent",
            explicitStart: true,
            exclusion: ResourceSliceViewModel.NotInSelectedSlices);

    private IRenderedComponent<ResourcesLayout> RenderOverview(
        bool withSlices,
        int customPropertyCount,
        Dictionary<string, ResourcePropertyViewModel>? apiSliceProperties = null,
        KnownResourceState state = KnownResourceState.Running,
        Channel<IReadOnlyList<ResourceViewModelChange>>? resourceChannel = null,
        IReadOnlyList<ResourceViewModel>? additionalResources = null)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var properties = apiSliceProperties ?? CreateApiSliceProperties();
        foreach (var number in Enumerable.Range(1, customPropertyCount))
        {
            properties[$"custom-{number:D2}"] = new ResourcePropertyViewModel($"custom-{number:D2}", Value.ForString($"value-{number}"), false, null, 0, null, false);
        }
        var resource = ModelTestHelpers.CreateResource("api", state: state, properties: properties);
        var resources = new List<ResourceViewModel>
        {
            resource,
            SliceTestHelpers.CreateResource("api-rebuilder", slices: ["Web"], inheritedFrom: "api", hidden: true),
            SliceTestHelpers.CreateResource("worker-1", slices: ["Web"], inheritedFrom: "api", displayName: "worker", hidden: true),
            SliceTestHelpers.CreateResource("worker-2", slices: ["Web"], inheritedFrom: "api", displayName: "worker"),
            SliceTestHelpers.CreateResource("cache", slices: ["Shared"])
        };
        resources.AddRange(additionalResources ?? []);
        var channel = resourceChannel ?? Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        IDashboardClient client = withSlices
            ? new SliceTestDashboardClient(
                SliceTestHelpers.CreateInformation(selectedSlices: ["Web"],
                    metadata: [SliceTestHelpers.CreateMetadata("Web", displayName: "Web frontend")]),
                resources,
                () => channel)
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
