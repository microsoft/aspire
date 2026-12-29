// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls.Chart;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class MetricDataTimeTests
{
    [Theory]
    [InlineData(40, false, 40)]
    [InlineData(41.2, false, 40)]
    [InlineData(49.9, false, 40)]
    [InlineData(50, false, 50)]
    [InlineData(49.9, true, 49.9)]
    public void GetLastIntervalEnd_LiveDataIsAlignedAndImportedDataIsNot(double graphEndSeconds, bool isImported, double expectedSeconds)
    {
        var time = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var graphEnd = time.AddSeconds(graphEndSeconds);

        var intervalEnd = new MetricDataTime(graphEnd, graphEnd, isImported).GetLastIntervalEnd(TimeSpan.FromSeconds(10));

        Assert.Equal(time.AddSeconds(expectedSeconds), intervalEnd);
    }

    [Fact]
    public void ReadRange_LatestTimeIsAfterGraphEnd_CoversFirstIntervalAndLatestTime()
    {
        // A 1 hour chart has 2 minute intervals. At 12:01:50 the last finished one ended at 12:00:00, so the first starts at 11:00:00.
        var latest = new DateTimeOffset(2025, 6, 1, 12, 1, 50, TimeSpan.Zero);
        var duration = TimeSpan.FromHours(1);
        var time = new MetricDataTime(latest.AddSeconds(-1), latest, IsImported: false);

        var range = MetricReadRange.Create(ChartBase.GetGraphEnd(time, duration), time.Latest, duration);

        Assert.Equal(new DateTime(2025, 6, 1, 10, 59, 30, DateTimeKind.Utc), range.StartTime);
        Assert.Equal(latest.UtcDateTime, range.EndTime);
    }
}
