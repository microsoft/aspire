// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Native.Core.Tests.TestServices;

internal sealed class PausedFlushStream(byte[] incoming, bool observesCancellation = true) : MemoryStream(incoming)
{
    private int _writes;

    public TaskCompletionSource Flushing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ResumeFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<int, CancellationToken, ValueTask>? BeforeWrite { get; init; }
    public Exception? FlushFailure { get; init; }
    public Exception? ReadFailure { get; init; }
    public bool KeepReadOpen { get; init; }
    public int Writes => Volatile.Read(ref _writes);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var write = Interlocked.Increment(ref _writes);

        return BeforeWrite?.Invoke(write, cancellationToken) ?? ValueTask.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await base.ReadAsync(buffer, cancellationToken);
        if (count == 0)
        {
            if (ReadFailure is { } failure)
            {
                throw failure;
            }
            if (KeepReadOpen)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }

        return count;
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Flushing.SetResult();
        await ResumeFlush.Task;
        if (FlushFailure is { } failure)
        {
            throw failure;
        }
        if (observesCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
