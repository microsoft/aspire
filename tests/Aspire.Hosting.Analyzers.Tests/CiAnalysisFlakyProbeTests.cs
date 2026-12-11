// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Aspire.Hosting.Analyzers.Tests;

// NO MERGE: intentionally flaky test used to exercise PR CI failure analysis.
// Each case waits for a random 0-1000 ms delay but only allows 750 ms, so a case
// times out roughly 25% of the time and some case almost always fails on each attempt.
public class CiAnalysisFlakyProbeTests
{
    public static TheoryData<int> Iterations => new(Enumerable.Range(1, 20));

    [Theory]
    [MemberData(nameof(Iterations))]
    public async Task BackgroundWorkCompletesBeforeDeadline(int iteration)
    {
        Assert.InRange(iteration, 1, 20);

        var work = Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000)));

        await work.WaitAsync(TimeSpan.FromMilliseconds(750));
    }
}