// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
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

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public class ResourceOverviewTypeDisplayNameTests : DashboardTestContext
{
    [TestMethod]
    public void Overview_DisplaysTypeLabelAndKeepsTechnicalTypeInProperties()
    {
        var cut = RenderOverview("postgres");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["postgres"], cut.Instance.SelectedResourceNames));

        var status = cut.Find("[aria-labelledby='overview-status-title']");
        var values = status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(cell => cell.TextContent.Trim(), cell => cell.NextElementSibling!);
        Assert.AreEqual("PostgreSQL Server", values["Type"].TextContent.Trim());

        var graph = cut.FindComponent<ResourceRelationshipGraph>().Instance;
        Assert.AreEqual(new RelationshipGraphNode("postgres", "PostgreSQL Server", Url: null, IsReplica: false), graph.Resource);

        Assert.Contains(KnownResourceTypes.Container, cut.Find(".overview-property-grid").TextContent, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Overview_WithoutTypeLabel_TechnicalTypeOnlyDisplaysInStatus()
    {
        var cut = RenderOverview("api");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["api"], cut.Instance.SelectedResourceNames));

        var status = cut.Find("[aria-labelledby='overview-status-title']");
        var values = status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(cell => cell.TextContent.Trim(), cell => cell.NextElementSibling!);
        Assert.AreEqual("web-api", values["Display name"].TextContent.Trim());
        Assert.ContainsSingle(values["Display name"].QuerySelectorAll("svg.resource-icon"));
        Assert.AreEqual(KnownResourceTypes.Project, values["Type"].TextContent.Trim());

        Assert.IsEmpty(cut.FindAll(".overview-property-grid"));
    }

    private IRenderedComponent<ResourcesLayout> RenderOverview(string resourceName)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("postgres", resourceType: KnownResourceTypes.Container, state: KnownResourceState.Running,
                    resourceTypeDisplayName: "PostgreSQL Server", properties: CreateTypeProperty(KnownResourceTypes.Container)),
                ModelTestHelpers.CreateResource("api", displayName: "web-api", resourceType: KnownResourceTypes.Project, state: KnownResourceState.Running,
                    relationships: [new RelationshipViewModel("postgres", "Reference")], properties: CreateTypeProperty(KnownResourceTypes.Project))
            ],
            resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, client);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/resources/{resourceName}");

        return Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Overview>(0);
            builder.AddAttribute(1, nameof(Overview.ResourceName), resourceName);
            builder.CloseComponent();
        }));
    }

    private static Dictionary<string, ResourcePropertyViewModel> CreateTypeProperty(string resourceType) => new()
    {
        [KnownProperties.Resource.Type] = new(KnownProperties.Resource.Type, Value.ForString(resourceType), false, null, 0, null, false)
    };
}
