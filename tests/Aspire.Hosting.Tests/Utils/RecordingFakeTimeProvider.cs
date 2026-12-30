// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Hosting.Tests.Utils;

internal sealed class RecordingFakeTimeProvider : FakeTimeProvider
{
    private readonly Channel<TimeSpan> _scheduledDelays = Channel.CreateUnbounded<TimeSpan>();

    public ChannelReader<TimeSpan> ScheduledDelays => _scheduledDelays.Reader;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        // Signal after registration so the test can advance time without racing the timer setup.
        _scheduledDelays.Writer.TryWrite(dueTime);
        return timer;
    }
}
