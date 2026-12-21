// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Bunit;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class AspireLogoTests : Bunit.BunitContext
{
    [Fact]
    public void Render_UsesFaviconArtworkAsDecorativeImage()
    {
        var cut = Render<AspireLogo>(parameters => parameters
            .Add(logo => logo.Width, 128)
            .Add(logo => logo.Height, 64));

        cut.MarkupMatches("""<img src="favicon.svg" width="128" height="64" alt="" />""");
    }
}
