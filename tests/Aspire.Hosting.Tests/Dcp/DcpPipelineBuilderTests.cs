// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dcp;

public class DcpPipelineBuilderTests
{
    [Fact]
    public async Task WindowsExecutableStopWaitsForTerminalStateAfterDcpShutdownBudget()
    {
        var retryInterval = TimeSpan.FromSeconds(2);
        var retryTimers = Channel.CreateUnbounded<bool>();
        var timeProvider = new SignalingFakeTimeProvider(retryInterval)
        {
            OnTimerCreated = () => retryTimers.Writer.TryWrite(true)
        };
        var start = timeProvider.GetTimestamp();
        var terminalStateTime = TimeSpan.FromSeconds(28);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pipeline = DcpPipelineBuilder.BuildWindowsExecutableStopRetryPipeline(NullLogger.Instance, timeProvider);
        var stop = pipeline.ExecuteAsync(_ => ValueTask.FromResult(timeProvider.GetElapsedTime(start) >= terminalStateTime), cts.Token).AsTask();

        try
        {
            while (timeProvider.GetElapsedTime(start) < terminalStateTime)
            {
                var timer = retryTimers.Reader.ReadAsync(cts.Token).AsTask();
                if (await Task.WhenAny(stop, timer).DefaultTimeout() == stop)
                {
                    break;
                }

                await timer;
                timeProvider.Advance(retryInterval);
            }

            Assert.True(await stop.DefaultTimeout());
        }
        finally
        {
            await cts.CancelAsync();
        }
    }
}
