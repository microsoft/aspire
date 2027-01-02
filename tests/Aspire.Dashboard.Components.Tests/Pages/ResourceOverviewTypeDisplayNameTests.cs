// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.ResourceGraph;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class ResourceOverviewTypeDisplayNameTests : DashboardTestContext
{
    [Fact]
    public void Overview_DisplaysTypeLabelAndKeepsTechnicalTypeInProperties()
    {
        var cut = RenderOverview("postgres");

        cut.WaitForAssertion(() => Assert.Equal(["postgres"], cut.Instance.ViewModel.SelectedResourceNames));

        var status = cut.Find("[aria-labelledby='overview-status-title']");
        var values = status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(cell => cell.TextContent.Trim(), cell => cell.NextElementSibling!);
        Assert.Equal("PostgreSQL Server", values["Type"].TextContent.Trim());

        Assert.Equal("postgres (PostgreSQL Server)", cut.Find(".relationship-graph-node.center").GetAttribute("aria-label"));

        Assert.Contains(KnownResourceTypes.Container, cut.Find(".overview-property-grid").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Overview_WithoutTypeLabel_TechnicalTypeOnlyDisplaysInStatus()
    {
        var cut = RenderOverview("api");

        cut.WaitForAssertion(() => Assert.Equal(["api"], cut.Instance.ViewModel.SelectedResourceNames));

        var status = cut.Find("[aria-labelledby='overview-status-title']");
        var values = status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(cell => cell.TextContent.Trim(), cell => cell.NextElementSibling!);
        Assert.Equal("web-api", values["Display name"].TextContent.Trim());
        Assert.Single(values["Display name"].QuerySelectorAll("svg.resource-icon"));
        Assert.Equal(KnownResourceTypes.Project, values["Type"].TextContent.Trim());

        Assert.Empty(cut.FindAll(".overview-property-grid"));
    }

    [Fact]
    public void Overview_RelationshipGraphShowsCustomAndDefaultResourceIcons()
    {
        var cut = RenderOverview("postgres");

        cut.WaitForAssertion(() =>
        {
            var centerIcon = cut.Find(".relationship-graph-node.center svg");
            Assert.Equal("0 0 20 20", centerIcon.GetAttribute("viewBox"));
            Assert.Equal("true", centerIcon.GetAttribute("aria-hidden"));
            Assert.Equal(ResourceGraphMapper.GetIconPathData(new Icons.Regular.Size20.BrainCircuit()),
                string.Join(' ', centerIcon.QuerySelectorAll("path").Select(path => path.GetAttribute("d"))));

            var relatedIcon = cut.Find(".relationship-graph-node[href='/resources/web-api'] svg");
            var defaultIcon = Services.GetRequiredService<IconResolver>().ResolveIconName("CodeCircle", IconSize.Size16, IconVariant.Filled);
            Assert.NotNull(defaultIcon);
            Assert.Equal(ResourceGraphMapper.GetIconPathData(defaultIcon),
                string.Join(' ', relatedIcon.QuerySelectorAll("path").Select(path => path.GetAttribute("d"))));
        });
    }

    private IRenderedComponent<ResourcesLayout> RenderOverview(string resourceName)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("postgres", resourceType: KnownResourceTypes.Container, state: KnownResourceState.Running,
                    iconName: "BrainCircuit", iconVariant: IconVariant.Regular,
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
