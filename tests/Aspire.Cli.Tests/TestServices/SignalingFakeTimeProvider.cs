// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class SignalingFakeTimeProvider(TimeSpan signaledDueTime, TimeSpan? secondaryDueTime = null) : FakeTimeProvider
{
    public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource TimerDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondaryTimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Action? TimerCreatedCallback { get; set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (dueTime == signaledDueTime)
        {
            TimerCreatedCallback?.Invoke();
            TimerCreated.TrySetResult();
            timer = new DisposalSignalingTimer(timer, TimerDisposed);
        }
        if (dueTime == secondaryDueTime)
        {
            SecondaryTimerCreated.TrySetResult();
        }

        return timer;
    }

    private sealed class DisposalSignalingTimer(ITimer timer, TaskCompletionSource disposed) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

        public void Dispose()
        {
            timer.Dispose();
            disposed.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            await timer.DisposeAsync();
            disposed.TrySetResult();
        }
    }
}
