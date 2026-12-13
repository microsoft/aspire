// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Native.Core.Tests.TestServices;

internal sealed class PausedFlushStream(byte[] incoming, bool observesCancellation = true) : MemoryStream(incoming)
{
    public TaskCompletionSource Flushing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ResumeFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Flushing.SetResult();
        await ResumeFlush.Task;
        if (observesCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
