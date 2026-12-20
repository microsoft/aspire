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
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public class ResourceOverviewEndpointTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("https://user:password@localhost:7443/catalog?token=secret#access_token=fragment", "https://localhost:7443/catalog?token=MASK", true)]
    [DataRow("redis://:password@localhost:6379", "redis://localhost:6379", false)]
    [DataRow("https://localhost:7443/catalog#access_token=fragment", "https://localhost:7443/catalog", true)]
    [DataRow("tcp://user:password@localhost:6379/?token=secret#fragment", "tcp://localhost:6379/?token=MASK", false)]
    [DataRow("https://localhost:7443/catalog?token=secret", "https://localhost:7443/catalog?token=MASK", true)]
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
            var rows = card.QuerySelectorAll(".overview-endpoint");
            Assert.AreEqual(4, rows.Length);
            var named = rows.Single(row => row.QuerySelector(".overview-endpoint-name") is not null);
            var displayName = named.QuerySelector(".overview-endpoint-name")!;
            var fallbackName = rows.Single(row => row.QuerySelector(".overview-list-label")!.TextContent == "Documentation").QuerySelector(".overview-list-label")!;
            var matchingName = rows.Single(row => row.QuerySelector(".overview-list-label")!.TextContent == "same").QuerySelector(".overview-list-label")!;
            Assert.AreEqual("Catalog API", displayName.TextContent);
            AssertEx.All(new[] { displayName, fallbackName, matchingName }, name =>
            {
                Assert.AreEqual(isLink ? "A" : "SPAN", name.TagName);
                if (isLink)
                {
                    Assert.AreEqual(original, name.GetAttribute("href"));
                    Assert.AreEqual("_blank", name.GetAttribute("target"));
                    Assert.AreEqual("noreferrer noopener", name.GetAttribute("rel"));
                }
                else
                {
                    Assert.IsNull(name.GetAttribute("href"));
                }
            });
            if (isLink)
            {
                Assert.AreEqual($"{expected}, also at {expected}", displayName.GetAttribute("data-tooltip"));
            }
            Assert.AreEqual("Documentation", fallbackName.GetAttribute("data-tooltip"));
            Assert.AreEqual("same", matchingName.GetAttribute("data-tooltip"));
            // Each endpoint is listed once: its other address is in the tooltip, masked like the address shown.
            Assert.AreEqual(4, card.QuerySelectorAll(".overview-endpoint-address").Length);
            AssertEx.All(card.QuerySelectorAll(".overview-endpoint-address"), address => Assert.AreEqual(expected, address.TextContent));
            Assert.AreEqual($"{expected}, also at {expected}", named.QuerySelector(".overview-endpoint-address")!.GetAttribute("data-tooltip"));
            Assert.AreEqual(expected, rows.Single(row => row.QuerySelector(".overview-list-label")!.TextContent == "plain").QuerySelector(".overview-endpoint-address")!.GetAttribute("data-tooltip"));
            AssertEx.All(rows, row =>
            {
                var primary = row.QuerySelector(".overview-endpoint-address")!;
                Assert.AreEqual(isLink ? "A" : "SPAN", primary.TagName);
                if (isLink)
                {
                    Assert.AreEqual(original, primary.GetAttribute("href"));
                    Assert.AreEqual("_blank", primary.GetAttribute("target"));
                    Assert.AreEqual("noreferrer noopener", primary.GetAttribute("rel"));
                }
                else
                {
                    Assert.AreEqual("0", primary.GetAttribute("tabindex"));
                    Assert.IsNull(primary.GetAttribute("href"));
                }
            });
            Assert.ContainsSingle(named.QuerySelectorAll(".overview-endpoint-address"));
        });
    }
}
