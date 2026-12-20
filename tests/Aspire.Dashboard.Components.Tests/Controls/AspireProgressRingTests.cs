// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class AspireProgressRingTests : DashboardTestContext
{
    [TestMethod]
    public void Render_WithoutValue_IsIndeterminate()
    {
        var cut = Render<AspireProgressRing>(builder => builder
            .Add(p => p.AriaLabel, "Loading")
            .Add(p => p.Width, "20px"));

        var progressRing = cut.Find("[role='progressbar']");
        Assert.AreEqual("Loading", progressRing.GetAttribute("aria-label"));
        Assert.Contains("indeterminate", progressRing.ClassList);
        Assert.Contains("--aspire-progress-ring-size: 20px", progressRing.GetAttribute("style")!);
        Assert.IsFalse(progressRing.HasAttribute("aria-valuemin"));
        Assert.IsFalse(progressRing.HasAttribute("aria-valuemax"));
        Assert.IsFalse(progressRing.HasAttribute("aria-valuenow"));
        Assert.ContainsSingle(cut.FindAll("circle.progress-value"));
        Assert.IsEmpty(cut.FindAll("circle.progress-track"));
    }

    [TestMethod]
    public void Render_WithValue_IsDeterminate()
    {
        var cut = Render<AspireProgressRing>(builder => builder
            .Add(p => p.Min, 10)
            .Add(p => p.Max, 30)
            .Add(p => p.Value, 20)
            .Add(p => p.AriaLabel, "Duration"));

        var progressRing = cut.Find("[role='progressbar']");
        Assert.Contains("determinate", progressRing.ClassList);
        Assert.AreEqual("10", progressRing.GetAttribute("aria-valuemin"));
        Assert.AreEqual("30", progressRing.GetAttribute("aria-valuemax"));
        Assert.AreEqual("20", progressRing.GetAttribute("aria-valuenow"));
        Assert.AreEqual("Duration", progressRing.GetAttribute("aria-label"));
        Assert.Contains("--aspire-progress-ring-dash-offset: 21.991148575128552", progressRing.GetAttribute("style")!);
        Assert.ContainsSingle(cut.FindAll("circle.progress-track"));
        Assert.ContainsSingle(cut.FindAll("circle.progress-value"));
    }

    [TestMethod]
    [DataRow((double)-1, "0")]
    [DataRow((double)101, "100")]
    public void Render_ValueOutsideRange_ClampsValue(double value, string expectedValue)
    {
        var cut = Render<AspireProgressRing>(builder => builder
            .Add(p => p.AriaLabel, "Duration")
            .Add(p => p.Value, value));

        Assert.AreEqual(expectedValue, cut.Find("[role='progressbar']").GetAttribute("aria-valuenow"));
    }
}
