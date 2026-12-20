// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class UrlsColumnDisplayTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(false, ButtonAppearance.Primary)]
    [DataRow(true, ButtonAppearance.Default)]
    public void Render_MoreThanMaxRenderedItems_RendersBoundedPayload(bool neutralOverflowButton, ButtonAppearance expectedAppearance)
    {
        // Arrange
        const int totalUrls = 30;

        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var displayedUrls = CreateDisplayedUrls(totalUrls);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);

        // Act
        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.UseNeutralOverflowButton, neutralOverflowButton);
        });

        // Assert
        var overflow = cut.Find("fluent-overflow");
        var overflowItems = cut.FindAll("fluent-overflow > div:not(.fluent-overflow-more)");
        Assert.AreEqual("10", overflow.GetAttribute("pre-overflow-count"));
        Assert.AreEqual("0", overflow.GetAttribute("threshold"));
        Assert.AreEqual("ellipsis", overflowItems[0].GetAttribute("behavior"));
        AssertEx.All(overflowItems.Skip(1), item => Assert.IsNull(item.GetAttribute("behavior")));
        Assert.AreEqual(20, overflowItems.Count);
        Assert.AreEqual("+10", cut.Find(".fluent-overflow-more fluent-button").TextContent.Trim());
        Assert.AreEqual(expectedAppearance, cut.FindComponent<FluentButton>().Instance.Appearance);

        var popupItems = cut.FindAll(".url-overflow-popover .url-link");
        Assert.AreSequenceEqual(displayedUrls.Skip(20).Select(url => url.Text), popupItems.Select(item => item.TextContent.Trim()));
    }

    [TestMethod]
    public void Render_ExactlyMaxUrls_RendersAllItems()
    {
        // Arrange
        const int totalUrls = 20;

        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var displayedUrls = CreateDisplayedUrls(totalUrls);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);

        // Act
        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
        });

        // Assert
        var overflowItems = cut.FindAll("fluent-overflow > div:not(.fluent-overflow-more)");
        Assert.AreEqual(totalUrls, overflowItems.Count);
    }

    [TestMethod]
    public void Render_AllUrlsEligibleForWidthAwareOverflow()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var displayedUrls = CreateDisplayedUrls(21);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);

        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.UseNeutralOverflowButton, true);
            builder.Add(p => p.MaxRenderedItems, displayedUrls.Count);
        });

        Assert.AreSequenceEqual(displayedUrls.Select(url => url.Text),
            cut.FindAll("fluent-overflow > div:not(.fluent-overflow-more)").Select(item => item.TextContent.Trim()));
        Assert.AreEqual("0", cut.Find("fluent-overflow").GetAttribute("pre-overflow-count"));
    }

    [TestMethod]
    public void Render_MultipleCopiesOfResource_UseDistinctOverflowAnchors()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var displayedUrls = CreateDisplayedUrls(21);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);
        var first = RenderCopy();
        var second = RenderCopy();

        var firstAnchor = first.Find(".url-overflow-popover").GetAttribute("anchor-id");
        var secondAnchor = second.Find(".url-overflow-popover").GetAttribute("anchor-id");
        Assert.IsFalse(string.IsNullOrEmpty(firstAnchor));
        Assert.IsFalse(string.IsNullOrEmpty(secondAnchor));
        Assert.AreNotEqual(firstAnchor, secondAnchor);

        IRenderedComponent<UrlsColumnDisplay> RenderCopy() => Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.UseNeutralOverflowButton, true);
        });
    }

    [TestMethod]
    public void Render_MasksAddressesButLinksToThemAndLetsTextAddressesTakeFocus()
    {
        const string link = "https://localhost:5000/login?token=synthetic-secret";
        const string tcp = "tcp://localhost:5432?password=synthetic-secret";
        const string other = "https://localhost:5001/?key=synthetic-secret";

        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);

        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, new List<DisplayedUrl>
            {
                new() { Index = 0, Name = "https", Text = link, Url = link, OriginalUrlString = link },
                new() { Index = 1, Name = "tcp", Text = tcp, Url = null, OriginalUrlString = tcp },
                new() { Index = 2, Name = "other", Text = other, Url = other, OriginalUrlString = other }
            });
        });

        // A query value can be a secret, so the text and tooltip mask it, but the link opens the full address.
        var anchor = cut.FindAll("fluent-overflow > div a").First(a => a.GetAttribute("href") == link);
        Assert.AreEqual("https://localhost:5000/login?token=●●●●●●●●", anchor.TextContent);
        Assert.AreEqual("https://localhost:5000/login?token=●●●●●●●●", anchor.GetAttribute("data-tooltip"));

        // An address that isn't a link takes focus so its full value can be read in the tooltip.
        var text = cut.Find("fluent-overflow > div span[tabindex]");
        Assert.AreEqual("tcp://localhost:5432?password=●●●●●●●●", text.TextContent);
        Assert.AreEqual("tcp://localhost:5432?password=●●●●●●●●", text.GetAttribute("data-tooltip"));
        Assert.AreEqual("tcp://localhost:5432?password=●●●●●●●●", text.GetAttribute("aria-label"));
        Assert.AreEqual("0", text.GetAttribute("tabindex"));
    }

    private static List<DisplayedUrl> CreateDisplayedUrls(int count)
    {
        return Enumerable.Range(0, count).Select(i => new DisplayedUrl
        {
            Index = i,
            Name = $"https-{i}",
            Text = $"Endpoint {i}",
            Url = $"https://localhost:{5000 + i}",
            OriginalUrlString = $"https://localhost:{5000 + i}"
        }).ToList<DisplayedUrl>();
    }
}
