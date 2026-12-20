// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Bunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class AspireLogoTests : Bunit.BunitContext
{
    [TestMethod]
    public void Render_UsesCurrentBrandArtwork()
    {
        var cut = Render<AspireLogo>();

        var svg = cut.Find("svg");
        var paths = cut.FindAll("path");

        Assert.AreEqual("0 0 256 256", svg.GetAttribute("viewBox"));
        Assert.AreEqual("true", svg.GetAttribute("aria-hidden"));
        AssertEx.Collection(
            paths,
            path => Assert.AreEqual("#512BD4", path.GetAttribute("fill")),
            path => Assert.AreEqual("#7455DD", path.GetAttribute("fill")),
            path => Assert.AreEqual("#9780E5", path.GetAttribute("fill")),
            path => Assert.AreEqual("#B9AAEE", path.GetAttribute("fill")),
            path => Assert.AreEqual("#DCD5F6", path.GetAttribute("fill")),
            path => Assert.AreEqual("#9780E5", path.GetAttribute("fill")));
    }
}
