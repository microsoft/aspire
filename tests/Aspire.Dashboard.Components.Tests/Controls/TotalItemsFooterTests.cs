// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class TotalItemsFooterTests : DashboardTestContext
{
    [TestMethod]
    public async Task UpdateDisplayedCount_WithDisplayedItemCount_DisplaysPartialCount()
    {
        var cut = Render<TotalItemsFooter>(builder => builder
            .Add(p => p.TotalItemCount, 0)
            .Add(p => p.SingularText, "Showing <strong>{0} item</strong>")
            .Add(p => p.PluralText, "Showing <strong>{0} items</strong>")
            .Add(p => p.PartialText, "Showing <strong>{0} of {1} logs</strong>. Use filters to narrow the results"));

        await cut.InvokeAsync(() => cut.Instance.UpdateDisplayedCount(totalItemCount: 600_000, displayedItemCount: 200_000));

        Assert.AreEqual("Showing 200,000 of 600,000 logs. Use filters to narrow the results", cut.Find(".result-count").TextContent.Trim());
        Assert.AreEqual("200,000 of 600,000 logs", cut.Find(".result-count strong").TextContent);

        await cut.InvokeAsync(() => cut.Instance.UpdateDisplayedCount(totalItemCount: 100, displayedItemCount: null));

        Assert.AreEqual("Showing 100 items", cut.Find(".result-count").TextContent);

        await cut.InvokeAsync(() => cut.Instance.UpdateDisplayedCount(totalItemCount: 100, displayedItemCount: 100));

        Assert.AreEqual("Showing 100 items", cut.Find(".result-count").TextContent);
    }

    [TestMethod]
    [UseCulture("de-DE")]
    public async Task UpdateDisplayedCount_GermanCulture_UsesPeriodGroupSeparator()
    {
        var cut = Render<TotalItemsFooter>(builder => builder
            .Add(p => p.TotalItemCount, 1)
            .Add(p => p.SingularText, "Showing <strong>{0} item</strong>")
            .Add(p => p.PluralText, "Showing <strong>{0} items</strong>")
            .Add(p => p.PartialText, "Showing <strong>{0} of {1} items</strong>"));

        Assert.AreEqual("Showing 1 item", cut.Find(".result-count").TextContent);

        await cut.InvokeAsync(() => cut.Instance.UpdateDisplayedCount(totalItemCount: 10_000));
        Assert.AreEqual("Showing 10.000 items", cut.Find(".result-count").TextContent);

        await cut.InvokeAsync(() => cut.Instance.UpdateDisplayedCount(totalItemCount: 10_000, displayedItemCount: 2_000));
        Assert.AreEqual("Showing 2.000 of 10.000 items", cut.Find(".result-count").TextContent);
    }
}