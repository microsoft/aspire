// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using AngleSharp.Dom;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class ResourceOverviewEndpointTests : DashboardTestContext
{
    [Theory]
    [InlineData("https://user:password@localhost:7443/catalog?token=secret#access_token=fragment", "https://localhost:7443/catalog?token=MASK", true)]
    [InlineData("redis://:password@localhost:6379", "redis://localhost:6379", false)]
    [InlineData("https://localhost:7443/catalog#access_token=fragment", "https://localhost:7443/catalog", true)]
    [InlineData("tcp://user:password@localhost:6379/?token=secret#fragment", "tcp://localhost:6379/?token=MASK", false)]
    [InlineData("https://localhost:7443/catalog?token=secret", "https://localhost:7443/catalog?token=MASK", true)]
    [InlineData("https://localhost:7443/catalog", "https://localhost:7443/catalog", true)]
    public void Endpoints_DisplaySafeAddressesAndPreserveDestinations(string original, string expected, bool isLink)
    {
        expected = expected.Replace("MASK", new string('\u25cf', 8));
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resource = ModelTestHelpers.CreateResource("catalog", state: KnownResourceState.Running, urls:
        [
            new("public", new Uri(original), false, false, new("Catalog API", 5)),
            new("public", new Uri(original), true, false, new("Catalog API", 5)),
            new("plain", new Uri(original), false, false, UrlDisplayPropertiesViewModel.Empty),
            new(null, new Uri(original), false, false, new("Documentation", 0)),
            new("same", new Uri(original), false, false, new("same", 0))
        ]);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(
            isEnabled: true, initialResources: [resource], resourceChannelProvider: () => channel));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/catalog");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Overview>(0);
            builder.AddAttribute(1, nameof(Overview.ResourceName), "catalog");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() =>
        {
            var card = cut.Find("[aria-labelledby='overview-endpoints-title']");
            // The URLs of the "public" endpoint share a display name, so the endpoint is listed once.
            Assert.Collection(card.QuerySelectorAll(".overview-compact-grid tbody tr"),
                row => AssertRow(row, "public", "Catalog API"),
                row => AssertRow(row, "Documentation", "Documentation"),
                row => AssertRow(row, "plain", expected),
                row => AssertRow(row, "same", "same"));

            var values = cut.FindComponents<GridValue>().Select(c => c.Instance)
                .Where(value => value.ToolTip == expected && value.ContentAfterValue is not null).ToList();
            Assert.Equal(4, values.Count);
            Assert.All(values, value =>
            {
                Assert.Equal(original, value.ValueToVisualize);
                Assert.Equal(original != expected, value.ContainsSecret);
            });
        });

        void AssertRow(IElement row, string expectedName, string expectedValue)
        {
            Assert.Equal(expectedName, row.QuerySelector(".nameColumn .grid-value")!.TextContent.Trim());
            var value = row.QuerySelector(".valueColumn .grid-value")!;
            Assert.Equal(expectedValue, value.TextContent.Trim());
            Assert.Equal(expected, value.GetAttribute("data-tooltip"));
            Assert.Equal(2, row.QuerySelectorAll(".grid-value-visualizer-button").Length);
            if (isLink)
            {
                var link = Assert.Single(row.QuerySelectorAll("a"));
                Assert.Equal(original, link.GetAttribute("href"));
                Assert.Equal("_blank", link.GetAttribute("target"));
                Assert.Equal("noreferrer noopener", link.GetAttribute("rel"));
            }
            else
            {
                Assert.Empty(row.QuerySelectorAll("a"));
                var text = Assert.Single(value.QuerySelectorAll("[tabindex='0']"));
                Assert.Equal(expectedValue, text.TextContent);
            }
        }
    }
}
