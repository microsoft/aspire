// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class UrlsColumnDisplayTests : DashboardTestContext
{
    [Theory]
    [InlineData(false, ButtonAppearance.Primary)]
    [InlineData(true, ButtonAppearance.Default)]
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
        Assert.Equal("10", overflow.GetAttribute("pre-overflow-count"));
        Assert.Equal("0", overflow.GetAttribute("threshold"));
        Assert.Equal("ellipsis", overflowItems[0].GetAttribute("behavior"));
        Assert.All(overflowItems.Skip(1), item => Assert.Null(item.GetAttribute("behavior")));
        Assert.Equal(20, overflowItems.Count);
        Assert.Equal("+10", cut.Find(".fluent-overflow-more fluent-button").TextContent.Trim());
        Assert.Equal(expectedAppearance, cut.FindComponent<FluentButton>().Instance.Appearance);

        var popupItems = cut.FindAll(".url-overflow-popover .url-link");
        Assert.Equal(displayedUrls.Skip(20).Select(url => url.Text), popupItems.Select(item => item.TextContent.Trim()));
    }

    [Fact]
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
        Assert.Equal(totalUrls, overflowItems.Count);
    }

    [Fact]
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

        Assert.Equal(displayedUrls.Select(url => url.Text),
            cut.FindAll("fluent-overflow > div:not(.fluent-overflow-more)").Select(item => item.TextContent.Trim()));
        Assert.Equal("0", cut.Find("fluent-overflow").GetAttribute("pre-overflow-count"));
    }

    [Fact]
    public void Render_ShowAllUrls_DisplaysEveryUrlWithoutOverflow()
    {
        var displayedUrls = CreateDisplayedUrls(30);
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.ShowAllUrls, true);
        });

        Assert.Empty(cut.FindAll("fluent-overflow"));
        Assert.Equal(displayedUrls.Select(url => url.Url), cut.FindAll(".expanded-url a").Select(link => link.GetAttribute("href")));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void Render_NonLinkUrl_ExcludesUrlContentFromResourceRowActivation(bool showAllUrls, int additionalUrls)
    {
        const string address = "tcp://localhost:5432";
        JSInterop.Mode = JSRuntimeMode.Loose;
        FluentUISetupHelpers.SetupFluentOverflow(this);
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        var displayedUrls = CreateDisplayedUrls(additionalUrls);
        displayedUrls.Add(new() { Index = additionalUrls, Name = "tcp", Text = address, OriginalUrlString = address });
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);

        var cut = Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.ShowAllUrls, showAllUrls);
        });

        var text = cut.Find("span[tabindex='0']");
        Assert.Equal(address, text.TextContent);
        Assert.NotNull(text.Closest("[data-resource-row-control]"));
        if (showAllUrls)
        {
            Assert.True(cut.Find(".expanded-urls").HasAttribute("data-resource-row-control"));
        }
    }

    [Fact]
    public void Render_ShowAllUrls_KeepsDistinctKeysForDuplicateUrlsAfterRefresh()
    {
        const string address = "https://localhost:5000";
        var resource = ModelTestHelpers.CreateResource(resourceName: "test-resource", resourceType: "Project", state: KnownResourceState.Running);
        FluentUISetupHelpers.AddCommonDashboardServices(this);

        var cut = Render<UrlsColumnDisplayWithElementKeys>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, CreateDuplicateUrls());
            builder.Add(p => p.ShowAllUrls, true);
        });
        var originalKeys = cut.Instance.ElementKeys;

        cut.Render(builder => builder.Add(p => p.DisplayedUrls, CreateDuplicateUrls()));

        Assert.Equal(2, originalKeys.Length);
        Assert.NotEqual(originalKeys[0], originalKeys[1]);
        Assert.Equal(originalKeys, cut.Instance.ElementKeys);

        static List<DisplayedUrl> CreateDuplicateUrls() =>
        [
            new() { Index = 0, Name = "https", Text = address, Url = address, OriginalUrlString = address },
            new() { Index = 1, Name = "https", Text = address, Url = address, OriginalUrlString = address }
        ];
    }

    [Fact]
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
        Assert.False(string.IsNullOrEmpty(firstAnchor));
        Assert.False(string.IsNullOrEmpty(secondAnchor));
        Assert.NotEqual(firstAnchor, secondAnchor);

        IRenderedComponent<UrlsColumnDisplay> RenderCopy() => Render<UrlsColumnDisplay>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.HasMultipleReplicas, false);
            builder.Add(p => p.DisplayedUrls, displayedUrls);
            builder.Add(p => p.UseNeutralOverflowButton, true);
        });
    }

    [Fact]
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
        Assert.Equal("https://localhost:5000/login?token=●●●●●●●●", anchor.TextContent);
        Assert.Equal("https://localhost:5000/login?token=●●●●●●●●", anchor.GetAttribute("data-tooltip"));

        // An address that isn't a link takes focus so its full value can be read in the tooltip.
        var text = cut.Find("fluent-overflow > div span[tabindex]");
        Assert.Equal("tcp://localhost:5432?password=●●●●●●●●", text.TextContent);
        Assert.Equal("tcp://localhost:5432?password=●●●●●●●●", text.GetAttribute("data-tooltip"));
        Assert.Equal("tcp://localhost:5432?password=●●●●●●●●", text.GetAttribute("aria-label"));
        Assert.Equal("0", text.GetAttribute("tabindex"));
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

    private sealed class UrlsColumnDisplayWithElementKeys : UrlsColumnDisplay
    {
        public object[] ElementKeys { get; private set; } = [];

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            base.BuildRenderTree(builder);

#pragma warning disable BL0006 // Keys govern DOM identity but are not present in the rendered markup.
            var frames = builder.GetFrames();
            ElementKeys = frames.Array.Take(frames.Count)
                .Where(frame => frame.FrameType == RenderTreeFrameType.Element)
                .Select(frame => frame.ElementKey)
                .OfType<object>()
                .ToArray();
#pragma warning restore BL0006
        }
    }
}
