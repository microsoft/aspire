// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class ConnectedSpiresTests
{
    [Theory]
    [InlineData("SpireShop", true)]
    [InlineData("MySpireApp", true)]
    [InlineData("AspireAppSample", true)]
    [InlineData("TestShop", false)]
    [InlineData("AspireApp", false)]
    [InlineData("aspireapp1", false)]
    [InlineData("AspireApp12", false)]
    [InlineData("AspireStarter", false)]
    [InlineData("AspireStarter3", false)]
    [InlineData("AspireSingleFileHost", false)]
    [InlineData("Aspire", false)]
    [InlineData("aspire-starter", false)]
    [InlineData("aspire-starter-2", false)]
    [InlineData("aspire-ts-cs-starter", false)]
    [InlineData("aspire-empty", false)]
    [InlineData("aspire-py-starter", false)]
    [InlineData("aspire-rust-empty", false)]
    [InlineData("aspire-shop", true)]
    [InlineData("AspireApp-Web", true)]
    public void IsEnabled_DependsOnApplicationName(string applicationName, bool expected)
    {
        Assert.Equal(expected, ConnectedSpires.IsEnabled(new TestDashboardClient(isEnabled: true, applicationName: applicationName)));
    }

    [Fact]
    public void IsEnabled_RequiresDashboardClient()
    {
        Assert.False(ConnectedSpires.IsEnabled(new TestDashboardClient(isEnabled: false, applicationName: "SpireShop")));
    }
}
