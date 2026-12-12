// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Storage;
using Xunit;

namespace Aspire.Dashboard.Tests.TelemetryRepositoryTests;

public sealed class ResourceFlowAggregatorTests
{
    private static readonly DateTime s_start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Summarize_NoCalls_ReturnsNothing()
    {
        Assert.Empty(ResourceFlowAggregator.Summarize([], s_start, s_start.AddMinutes(5)));
    }

    [Fact]
    public void Summarize_GroupsByDirection_BusiestPairFirst()
    {
        var calls = new[]
        {
            Call(1, 2, "a", seconds: 1),
            Call(2, 1, "b", seconds: 2),
            Call(1, 2, "c", seconds: 3),
            Call(1, 3, "d", seconds: 4)
        };

        var summaries = ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(1));

        // 1 → 2 and 2 → 1 are different pairs, so the edges keep the direction of the calls.
        Assert.Collection(summaries,
            summary =>
            {
                Assert.Equal((1, 2, 2), (summary.SourceResourceId, summary.TargetResourceId, summary.CallCount));
            },
            summary =>
            {
                Assert.Equal((1, 3, 1), (summary.SourceResourceId, summary.TargetResourceId, summary.CallCount));
            },
            summary =>
            {
                Assert.Equal((2, 1, 1), (summary.SourceResourceId, summary.TargetResourceId, summary.CallCount));
            });
    }

    [Fact]
    public void Summarize_ComputesDurationStatistics()
    {
        // 1..20 ms, shuffled so the result doesn't depend on the order of the calls.
        var calls = Enumerable.Range(1, 20)
            .OrderBy(i => (i * 7) % 20)
            .Select(i => Call(1, 2, $"t{i}", seconds: i, duration: TimeSpan.FromMilliseconds(i)))
            .ToList();

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(1)));

        Assert.Equal(20, summary.CallCount);
        Assert.Equal(TimeSpan.FromMilliseconds(10.5), summary.AverageDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(10), summary.MedianDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(19), summary.P95Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(20), summary.MaxDuration);
    }

    [Fact]
    public void Summarize_SingleCall_AllPercentilesAreTheCall()
    {
        var summary = Assert.Single(ResourceFlowAggregator.Summarize([Call(1, 2, "a", seconds: 1, duration: TimeSpan.FromMilliseconds(7))], s_start, s_start.AddMinutes(1)));

        Assert.Equal(TimeSpan.FromMilliseconds(7), summary.AverageDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(7), summary.MedianDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(7), summary.P95Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(7), summary.MaxDuration);
    }

    [Fact]
    public void Summarize_TracksLatestCallAndLatestFailedCall()
    {
        var calls = new[]
        {
            Call(1, 2, "newest-ok", seconds: 30),
            Call(1, 2, "old-failed", seconds: 5, isError: true),
            Call(1, 2, "newest-failed", seconds: 20, isError: true),
            Call(1, 2, "older-ok", seconds: 10)
        };

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(1)));

        Assert.Equal(2, summary.ErrorCount);
        Assert.Equal("newest-ok", summary.LatestTraceId);
        Assert.Equal(s_start.AddSeconds(30), summary.LastCallTime);
        Assert.Equal("newest-failed", summary.LatestFailedTraceId);
    }

    [Fact]
    public void Summarize_NoFailures_HasNoFailedTrace()
    {
        var summary = Assert.Single(ResourceFlowAggregator.Summarize([Call(1, 2, "a", seconds: 1)], s_start, s_start.AddMinutes(1)));

        Assert.Equal(0, summary.ErrorCount);
        Assert.Null(summary.LatestFailedTraceId);
    }

    [Theory]
    [InlineData(0, 3, false)]
    [InlineData(1, 3, false)]
    [InlineData(2, 3, true)]
    [InlineData(3, 3, true)]
    [InlineData(2, 4, false)]
    public void Summarize_IsAsyncWhenMostCallsAre(int asyncCalls, int totalCalls, bool expectedAsync)
    {
        var calls = Enumerable.Range(0, totalCalls).Select(i => Call(1, 2, $"t{i}", seconds: i, isAsync: i < asyncCalls));

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(1)));

        Assert.Equal(expectedAsync, summary.IsAsync);
    }

    [Fact]
    public void Summarize_RateUsesWholeWindowWhenCallsCoverIt()
    {
        var calls = new[]
        {
            Call(1, 2, "a", seconds: 0),
            Call(1, 2, "b", seconds: 120),
            Call(1, 2, "c", seconds: 240),
            Call(1, 2, "d", seconds: 290)
        };

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(5)));

        Assert.Equal(4d / 5, summary.CallsPerMinute, precision: 6);
    }

    [Fact]
    public void Summarize_RateUsesOnlyTheTimeCoveredByCalls()
    {
        // The application started one minute before the window ended, so dividing by the 15 minute window would understate the rate.
        var calls = new[]
        {
            Call(1, 2, "a", seconds: 14 * 60),
            Call(1, 2, "b", seconds: 14 * 60 + 30),
            Call(1, 2, "c", seconds: 14 * 60 + 50)
        };

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddMinutes(15)));

        Assert.Equal(3d, summary.CallsPerMinute, precision: 6);
    }

    [Fact]
    public void Summarize_RateHasMinimumInterval()
    {
        // A burst at one instant is not an infinite rate.
        var calls = new[]
        {
            Call(1, 2, "a", seconds: 60),
            Call(1, 2, "b", seconds: 60)
        };

        var summary = Assert.Single(ResourceFlowAggregator.Summarize(calls, s_start, s_start.AddSeconds(60)));

        Assert.Equal(12d, summary.CallsPerMinute, precision: 6);
    }

    private static ResourceFlowCall Call(long source, long target, string traceId, int seconds, TimeSpan? duration = null, bool isError = false, bool isAsync = false) =>
        new(source, target, traceId, s_start.AddSeconds(seconds), duration ?? TimeSpan.FromMilliseconds(10), isError, isAsync);
}
