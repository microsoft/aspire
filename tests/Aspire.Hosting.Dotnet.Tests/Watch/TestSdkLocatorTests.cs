// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class TestSdkLocatorTests
{
    [Theory]
    [InlineData("11.0.100-preview.9.26170.1", "11.0.100-preview.10.26201.1")]
    [InlineData("11.0.100-rc.2.26504.99", "11.0.100-rc.2.26504.105")]
    [InlineData("11.0.100-rc.2.26504.105", "11.0.100")]
    [InlineData("10.0.405", "11.0.100-preview.1.26070.1")]
    public void SdkVersionsAreOrderedByPrecedence(string older, string newer)
    {
        Assert.Equal(-1, TestSdk.CompareVersions(older, newer));
        Assert.Equal(1, TestSdk.CompareVersions(newer, older));
    }
}
