// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class AspirePropertyDetailsAccordionItemTests : DashboardTestContext
{
    [TestMethod]
    public void Render_AddsHeaderBadgeMarkersAndContent()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);

        var cut = Render<AspirePropertyDetailsAccordionItem>(builder => builder
            .Add(component => component.Header, "Properties")
            .Add(component => component.Count, 3)
            .Add(component => component.Expanded, true)
            .AddChildContent("<span class=\"section-content\">Content</span>"));

        var accordionItem = cut.FindComponent<FluentAccordionItem>();
        Assert.AreEqual("Properties", accordionItem.Instance.Header);
        Assert.IsTrue(accordionItem.Instance.Expanded);
        Assert.Contains("property-details-accordion-item", cut.Find("fluent-accordion-item").ClassList);

        var badge = cut.FindComponent<FluentBadge>();
        Assert.AreEqual(BadgeAppearance.Ghost, badge.Instance.Appearance);
        Assert.AreEqual(BadgeColor.Subtle, badge.Instance.Color);
        var badgeElement = cut.Find("fluent-badge");
        Assert.Contains("property-details-accordion-badge", badgeElement.ClassList);
        Assert.IsTrue(badgeElement.HasAttribute("circular"));
        Assert.AreEqual("3", badgeElement.TextContent.Trim());

        Assert.IsNotNull(cut.Find("[slot='start']"));
        AssertEx.Collection(
            cut.FindAll(".accordion-marker"),
            marker => Assert.AreEqual("marker-expanded", marker.GetAttribute("slot")),
            marker => Assert.AreEqual("marker-collapsed", marker.GetAttribute("slot")));
        Assert.AreEqual("Content", cut.Find(".section-content").TextContent);
    }

    [TestMethod]
    public async Task Expanded_UserChangeSurvivesParentRerender()
    {
        FluentUISetupHelpers.SetupFluentUIComponents(this);

        var cut = Render<AspirePropertyDetailsAccordionItem>(builder => builder
            .Add(component => component.Header, "Properties")
            .Add(component => component.Expanded, true)
            .AddChildContent("Content"));

        await cut.InvokeAsync(() => cut.FindComponent<FluentAccordionItem>().Instance.ExpandedChanged.InvokeAsync(false));
        cut.Render();

        Assert.IsFalse(cut.FindComponent<FluentAccordionItem>().Instance.Expanded);
    }
}
