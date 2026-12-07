// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Interaction;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Interaction;

public class StatusElapsedTimeUpdaterTests
{
    [Fact]
    public void Refresh_AppendsElapsedTimeOnlyAfterThreshold()
    {
        var timeProvider = new FakeTimeProvider();
        var statuses = new List<string>();
        using var updater = new StatusElapsedTimeUpdater(statuses.Add, "Installing npm packages...", timeProvider);

        for (var i = 0; i < 66; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(66, statuses.Count);
        Assert.All(statuses[..5], s => Assert.Equal("Installing npm packages...", s));
        Assert.Equal("Installing npm packages... [dim](6s)[/]", statuses[5]);
        Assert.Equal("Installing npm packages... [dim](59s)[/]", statuses[58]);
        Assert.Equal("Installing npm packages... [dim](1m)[/]", statuses[59]);
        Assert.Equal("Installing npm packages... [dim](1m 6s)[/]", statuses[65]);
    }

    [Fact]
    public void SetText_RestartsElapsedTimeOnlyWhenTextChanges()
    {
        var timeProvider = new FakeTimeProvider();
        var statuses = new List<string>();
        using var updater = new StatusElapsedTimeUpdater(statuses.Add, "Generating AppHost SDK...", timeProvider);

        timeProvider.Advance(TimeSpan.FromSeconds(6));
        updater.SetText("Generating AppHost SDK...");
        updater.SetText("Type-checking AppHost...");
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("Generating AppHost SDK... [dim](6s)[/]", statuses[^3]);
        Assert.Equal("Type-checking AppHost...", statuses[^2]);
        Assert.Equal("Type-checking AppHost...", statuses[^1]);
    }

    [Fact]
    public void Dispose_StopsUpdatingStatus()
    {
        var timeProvider = new FakeTimeProvider();
        var statuses = new List<string>();
        var updater = new StatusElapsedTimeUpdater(statuses.Add, "Connecting to AppHost...", timeProvider);

        updater.Dispose();
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        updater.SetText("Starting dashboard...");

        Assert.Empty(statuses);
    }
}
