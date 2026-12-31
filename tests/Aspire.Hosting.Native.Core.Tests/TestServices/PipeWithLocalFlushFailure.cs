// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipes;

namespace Aspire.Hosting.Native.Core.Tests.TestServices;

internal sealed class PipeWithLocalFlushFailure : PipeStream
{
    private readonly PipeStream _pipe;

    public PipeWithLocalFlushFailure(PipeStream pipe) : base(PipeDirection.InOut, 0)
    {
        _pipe = pipe;
        IsConnected = pipe.IsConnected;
    }

    public TaskCompletionSource Flushing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ResumeFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await _pipe.ReadAsync(buffer, cancellationToken);
        if (count == 0)
        {
            IsConnected = false;
        }

        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _pipe.WriteAsync(buffer, cancellationToken);

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Flushing.SetResult();
        await ResumeFlush.Task;
        throw new IOException("Local flush failed independently of the pipe closing.");
    }
}
