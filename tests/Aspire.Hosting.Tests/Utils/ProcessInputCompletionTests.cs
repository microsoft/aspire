// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Hosting.Tests.Utils;

[Trait("Partition", "4")]
public class ProcessInputCompletionTests
{
    [Fact]
    public async Task PreparedViewsAreColdShareClaimAndUseSelectedOwnedInput()
    {
        using var captured = new MemoryStream();
        var calls = 0;
        var original = ProcessExecution.Create(ProcessInputMode.Closed, execution =>
        {
            calls++;
            return CaptureInputAsync(execution, captured);
        });
        var selected = original.WithInput(ProcessInput.FromText("replaced", Encoding.UTF8))
            .WithInput(ProcessInput.FromText("selected", Encoding.UTF8));
        Assert.Equal(0, calls);
        Assert.False(original.StandardInputCompletion.IsCompleted);
        Assert.False(selected.StandardInputCompletion.IsCompleted);
        await using var events = selected.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.Equal(0, calls);
        Assert.Throws<InvalidOperationException>(() => original.GetAsyncEnumerator());
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(1, calls);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(0, Assert.IsType<ProcessEvent<ReadOnlyMemory<byte>>.Exited>(events.Current).ExitCode);
        Assert.False(await events.MoveNextAsync());
        await original.StandardInputCompletion;
        await selected.StandardInputCompletion;
        Assert.Equal("selected"u8.ToArray(), captured.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalBeforeFirstAdvanceCancelsInputWithoutInvokingFactory(bool open)
    {
        var calls = 0;
        var execution = ProcessExecution.Create(open ? ProcessInputMode.Open : ProcessInputMode.Closed, _ =>
        {
            calls++;
            throw new InvalidOperationException("must remain cold");
        });
        Task? blockedAdmission = null;
        if (open)
        {
            for (var index = 0; index < 32; index++)
            {
                Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromBytes([1])));
            }
            blockedAdmission = execution.StandardInput.WriteAsync(ProcessInput.FromBytes([2]),
                TestContext.Current.CancellationToken).AsTask();
            Assert.False(blockedAdmission.IsCompleted);
        }
        else
        {
            execution = execution.WithInput(ProcessInput.FromBytes([1]));
        }
        var events = execution.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.False(execution.StandardInputCompletion.IsCompleted);

        try
        {
            await events.DisposeAsync();

            Assert.Equal(0, calls);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.StandardInputCompletion.DefaultTimeout());
            Assert.True(execution.StandardInputCompletion.IsCanceled);
            if (blockedAdmission is not null)
            {
                await Assert.ThrowsAsync<ChannelClosedException>(() => blockedAdmission.DefaultTimeout());
                Assert.False(execution.StandardInput.TryWrite(ProcessInput.FromBytes([3])));
            }
        }
        finally
        {
            execution.StopInput();
            if (blockedAdmission is not null)
            {
                await Record.ExceptionAsync(() => blockedAdmission).DefaultTimeout();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedInputRejectsMixedOwnership(bool inherit)
    {
        var mode = inherit ? ProcessInputMode.Inherit : ProcessInputMode.Open;
        var execution = ProcessExecution.Create(mode, _ => throw new InvalidOperationException("must remain cold"));
        Assert.Throws<InvalidOperationException>(() => execution.WithInput(ProcessInput.FromBytes([1])));
        Assert.False(execution.StandardInputCompletion.IsCompleted);
        if (mode == ProcessInputMode.Inherit)
        {
            Assert.Throws<InvalidOperationException>(() => execution.StandardInput);
        }
    }

    [Fact]
    public async Task AdmissionAndWriterCompletionDoNotAcknowledgeBlockedDelivery()
    {
        using var captured = new MemoryStream();
        using var stream = new GatedTerminalWriteStream(captured);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var execution = ProcessExecution.Create(ProcessInputMode.Open, _ => throw new InvalidOperationException("pump seam only"));
        Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromText("owned", Encoding.UTF8)));
        execution.StandardInput.Complete();
        var pump = execution.WriteStandardInputAsync(stream, stop.Token, stop.Token);
        try
        {
            await stream.WriteStarted.DefaultTimeout();
            Assert.False(pump.IsCompleted);
            Assert.False(execution.StandardInputCompletion.IsCompleted);
            Assert.Empty(captured.ToArray());
            stream.ReleaseWrite();
            Assert.Null(await pump.DefaultTimeout());
            await execution.StandardInputCompletion.DefaultTimeout();
            Assert.Equal("owned"u8.ToArray(), captured.ToArray());
            Assert.False(execution.StandardInput.TryWrite(ProcessInput.FromBytes([2])));
        }
        finally
        {
            stop.Cancel();
            stream.ReleaseWrite();
            await pump;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputTransportFailuresRetainOriginalCauseInWholePumpCompletion(bool independentlyCanceled)
    {
        Exception cause = independentlyCanceled
            ? new OperationCanceledException("independently canceled writer")
            : new IOException("broken input pipe");
        using var stream = new FaultingWriteStream(cause);
        var execution = ProcessExecution.Create(ProcessInputMode.Open, _ => throw new InvalidOperationException("pump seam only"));
        Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromBytes([1])));
        execution.StandardInput.Complete();
        Assert.False(TestContext.Current.CancellationToken.IsCancellationRequested);

        var pump = execution.WriteStandardInputAsync(stream, TestContext.Current.CancellationToken, TestContext.Current.CancellationToken);
        IOException failure;
        if (independentlyCanceled)
        {
            failure = await Assert.ThrowsAsync<IOException>(() => pump);
            Assert.Same(cause, failure.InnerException);
            Assert.True(pump.IsFaulted);
        }
        else
        {
            failure = Assert.IsType<IOException>(await pump);
            Assert.Same(cause, failure);
        }
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => execution.StandardInputCompletion));
        Assert.True(execution.StandardInputCompletion.IsFaulted);
        Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProducerFailureFaultsPumpRatherThanBecomingRecoverableDeliveryFailure(bool independentlyCanceled)
    {
        Exception cause = independentlyCanceled
            ? new OperationCanceledException("producer canceled independently")
            : new IOException("producer source failed");
        using var stream = new MemoryStream();
        var execution = ProcessExecution.Create(ProcessInputMode.Open, _ => throw new InvalidOperationException("pump seam only"));
        Assert.True(execution.StandardInput.TryComplete(cause));
        Assert.False(execution.StandardInputCompletion.IsCompleted);

        var pump = execution.WriteStandardInputAsync(stream, TestContext.Current.CancellationToken, TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<IOException>(() => pump);
        Assert.Same(cause, failure.GetBaseException());
        Assert.True(pump.IsFaulted);
        var inputFailure = await Record.ExceptionAsync(() => execution.StandardInputCompletion);
        Assert.NotNull(inputFailure);
        Assert.Same(cause, inputFailure.GetBaseException());
        Assert.True(execution.StandardInputCompletion.IsFaulted);
    }

    private static async IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>> CaptureInputAsync(
        ProcessExecution execution, Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.Started(1);
        Assert.Null(await execution.WriteStandardInputAsync(stream, cancellationToken, cancellationToken));
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.Exited(0);
    }
}
