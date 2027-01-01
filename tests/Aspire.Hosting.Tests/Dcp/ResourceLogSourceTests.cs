// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Model;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dcp;

[Trait("Partition", "4")]
public sealed class ResourceLogSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeLogHistoryIsDeliveredInBoundedBatchesWithoutDroppingLines(bool follow)
    {
        var stdout = Enumerable.Range(0, 10_000).Select(i => $"out {i}").ToArray();
        var stderr = Enumerable.Range(0, 10_000).Select(i => $"err {i}").ToArray();
        var kubernetesService = new TestKubernetesService(startStream: (_, streamType) => streamType switch
        {
            Logs.StreamTypeStdOut => new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', stdout))),
            Logs.StreamTypeStdErr => new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', stderr))),
            _ => Stream.Null
        });
        var source = new ResourceLogSource<Executable>(NullLogger.Instance, kubernetesService, Executable.Create("app", "command"), follow);
        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        var received = new List<ResourceLogEntry>();

        await foreach (var batch in source.WithCancellation(cts.Token))
        {
            Assert.InRange(batch.Count, 1, 256);
            received.AddRange(batch);
        }

        // The two readers can interleave, but each stream must retain its order and error flag.
        Assert.Equal(stdout, received.Where(entry => !entry.IsErrorMessage).Select(entry => entry.Content));
        Assert.Equal(stderr, received.Where(entry => entry.IsErrorMessage).Select(entry => entry.Content));
    }

    [Fact]
    public async Task DisposingSnapshotStopsReadingBeforeTheEntireHistoryIsBuffered()
    {
        // Keep the flush pending until the reader consumes every byte or closes the pipe.
        // Closing the reader early is observable without relying on producer scheduling or delays.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var flush = pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(new string('\n', 32_768)));
        var kubernetesService = new TestKubernetesService(startStream: (_, streamType) =>
            streamType == Logs.StreamTypeStdOut ? pipe.Reader.AsStream() : Stream.Null);
        var source = new ResourceLogSource<Executable>(NullLogger.Instance, kubernetesService, Executable.Create("app", "command"), follow: false);

        await using (var enumerator = source.GetAsyncEnumerator(CancellationToken.None))
        {
            Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
        }

        var result = await flush.DefaultTimeout();
        await pipe.Writer.CompleteAsync();
        Assert.True(result.IsCompleted);
    }

    [Fact]
    public async Task FailureOpeningStderrClosesStdoutAndPreservesTheOriginalError()
    {
        var stdout = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var flush = stdout.Writer.WriteAsync(Encoding.UTF8.GetBytes(new string('\n', 32_768)));
        var failure = new IOException("Failed to open stderr.");
        var kubernetesService = new TestKubernetesService(startStream: (_, streamType) => streamType switch
        {
            Logs.StreamTypeStdOut => stdout.Reader.AsStream(),
            Logs.StreamTypeStdErr => throw failure,
            _ => Stream.Null
        });
        var source = new ResourceLogSource<Executable>(NullLogger.Instance, kubernetesService, Executable.Create("app", "command"), follow: false);
        await using var enumerator = source.GetAsyncEnumerator(CancellationToken.None);

        var exception = await Assert.ThrowsAsync<IOException>(() => enumerator.MoveNextAsync().DefaultTimeout());

        Assert.Same(failure, exception);
        var result = await flush.DefaultTimeout();
        await stdout.Writer.CompleteAsync();
        Assert.True(result.IsCompleted);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(ExecutionType.Process, true)]
    [InlineData(ExecutionType.IDE, false)]
    public async Task WorkingDirectoryIsIncludedOnlyForProcessExecution(string? executionType, bool expectWorkingDirectory)
    {
        const string WorkingDirectory = "/app";
        const string Error = "all available Executable runners have been tried and failed";

        var executable = Executable.Create("app", "dotnet");
        executable.Spec.ExecutionType = executionType;
        executable.Spec.WorkingDirectory = WorkingDirectory;

        var kubernetesService = new TestKubernetesService(startStream: (_, logStreamType) =>
        {
            if (logStreamType != Logs.StreamTypeSystem)
            {
                return new MemoryStream();
            }

            var systemLog =
                $"2024-08-19T06:10:01.000Z\terror\tdcp.ExecutableReconciler\tThe Executable failed to start\t{{\"error\":\"{Error}\"}}" +
                Environment.NewLine;
            return new MemoryStream(Encoding.UTF8.GetBytes(systemLog));
        });
        var logSource = new ResourceLogSource<Executable>(
            NullLogger.Instance,
            kubernetesService,
            executable,
            follow: false);
        var entries = new List<ResourceLogEntry>();

        await foreach (var batch in logSource)
        {
            entries.AddRange(batch);
        }

        var entry = Assert.Single(entries);
        var expected = expectWorkingDirectory
            ? $"[sys] The Executable failed to start: WorkingDirectory = {WorkingDirectory}, Error = {Error}"
            : $"[sys] The Executable failed to start: Error = {Error}";
        Assert.Equal(expected, entry.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalExecutableRequestsOnlyAvailableLogStreams(bool follow)
    {
        var executable = Executable.Create("terminal-executable", "command");
        executable.Spec.Terminal = new TerminalSpec();

        var requestedStreams = new ConcurrentQueue<string>();
        var kubernetesService = new TestKubernetesService(startStreamWithFollow: (_, streamType, actualFollow) =>
        {
            Assert.Equal(follow, actualFollow);
            requestedStreams.Enqueue(streamType);

            var content = streamType switch
            {
                Logs.StreamTypeStartupStdErr => "startup stderr",
                Logs.StreamTypeStartupStdOut => "startup stdout",
                Logs.StreamTypeSystem => "system",
                _ => streamType
            };

            return new MemoryStream(Encoding.UTF8.GetBytes(content));
        });
        var logSource = new ResourceLogSource<Executable>(
            NullLogger.Instance,
            kubernetesService,
            executable,
            follow);
        using var cancellationTokenSource = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        var entries = new List<ResourceLogEntry>();

        await foreach (var batch in logSource.WithCancellation(cancellationTokenSource.Token))
        {
            entries.AddRange(batch);
        }

        Assert.Equal(
            [
                Logs.StreamTypeStartupStdErr,
                Logs.StreamTypeStartupStdOut,
                Logs.StreamTypeSystem
            ],
            requestedStreams);
        Assert.Equal(
            ["startup stderr", "startup stdout", "system"],
            entries.Select(entry => entry.Content).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SlowConsumerAppliesBackpressureToLogStreamReaders()
    {
        const int LineCount = 100_000;
        var history = new StringBuilder();
        for (var i = 0; i < LineCount; i++)
        {
            history.Append("line ").Append(i).Append('\n');
        }

        var historyBytes = Encoding.UTF8.GetBytes(history.ToString());
        var stdout = new ReadCountingStream(historyBytes);
        var executable = Executable.Create("app", "dotnet");
        var kubernetesService = new TestKubernetesService(startStreamWithFollow: (_, streamType, _) =>
            streamType == Logs.StreamTypeStdOut ? stdout : new MemoryStream());
        var logSource = new ResourceLogSource<Executable>(
            NullLogger.Instance,
            kubernetesService,
            executable,
            follow: false);

        await using var enumerator = logSource.GetAsyncEnumerator(CancellationToken.None);
        Assert.True(await enumerator.MoveNextAsync().AsTask().DefaultTimeout());

        // Pause the consumer and wait until the stream reader stops making progress. Without
        // backpressure the reader drains the whole history into memory before it stops.
        await Task.Run(async () =>
        {
            long previous;
            do
            {
                previous = stdout.BytesRead;
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }
            while (stdout.BytesRead != previous);
        }).DefaultTimeout();

        Assert.True(
            stdout.BytesRead < historyBytes.Length / 4,
            $"Expected the reader to stall while the consumer is paused, but it read {stdout.BytesRead} of {historyBytes.Length} bytes.");
    }

    // MemoryStream's async reads complete synchronously through these overloads, so counting
    // here covers StreamReader's ReadAsync calls without double-counting.
    private sealed class ReadCountingStream(byte[] buffer) : MemoryStream(buffer, writable: false)
    {
        private long _bytesRead;

        public long BytesRead => Interlocked.Read(ref _bytesRead);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            Interlocked.Add(ref _bytesRead, read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            Interlocked.Add(ref _bytesRead, read);
            return read;
        }
    }
}
