// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Aspire.Hosting.Utils;

/// <summary>
/// Runs a process with concurrent input/output and independently supervised cleanup.
/// </summary>
internal sealed partial class DefaultProcessRunner : IProcessRunner
{
    private const int ReadBufferSize = 16 * 1024;

    // At most 32 queued events, roughly 512 KiB when all hold full read buffers.
    // Excludes in-flight buffers and consumer-retained output.
    private const int EventCapacity = 32;

    /// <inheritdoc />
    public ProcessExecution CreateExecution(ProcessCommand command, ProcessInputMode inputMode = ProcessInputMode.Closed)
        => ProcessExecution.Create(inputMode, execution => ReadEventsAsync(command, execution));

    private static async IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>> ReadEventsAsync(
        ProcessCommand command,
        ProcessExecution invocation,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var events = Channel.CreateBounded<ProcessEvent<ReadOnlyMemory<byte>>>(
            new BoundedChannelOptions(EventCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = RunAsync(command, invocation, events.Writer, abort, cancellationToken);
        (int? ExitCode, Exception? Failure) result;
        try
        {
            await foreach (var item in events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            // Signaling remains safe after execution has disposed its token sources.
            abort.TrySetResult();
            result = await execution.ConfigureAwait(false);
            if (result.Failure is not null)
            {
                ExceptionDispatchInfo.Capture(result.Failure).Throw();
            }
        }
        if (result.ExitCode is { } exitCode)
        {
            yield return new ProcessEvent<ReadOnlyMemory<byte>>.Exited(exitCode);
        }
    }

    private static async Task<(int? ExitCode, Exception? Failure)> RunAsync(
        ProcessCommand command,
        ProcessExecution invocation,
        ChannelWriter<ProcessEvent<ReadOnlyMemory<byte>>> events,
        TaskCompletionSource abort,
        CancellationToken cancellationToken)
    {
        int? exitCode = null;
        List<Exception> failures = [];
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = new System.Diagnostics.Process { StartInfo = CreateStartInfo(command, invocation.InputMode) };
            process.Start();

            // Share the runtime exit observation between execution and cleanup. Independent
            // WaitForExitAsync calls have lost exit notifications under cancellation on Linux.
            // https://github.com/dotnet/runtime/pull/136887
            var exit = process.WaitForExitAsync(CancellationToken.None);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var inputStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            using var registration = stop.Token.Register(() => abort.TrySetResult());

            var outputStream = process.StandardOutput.BaseStream;
            var errorStream = process.StandardError.BaseStream;
            // Inherited stdin belongs to the parent. Do not acquire a managed writer for it.
            var inputStream = process.StartInfo.RedirectStandardInput ? process.StandardInput.BaseStream : null;

            Task[] operations = [exit];
            try
            {
                // No other writer starts until Started is queued. A rejected publication
                // must still terminate the child and settle the shared exit observation.
                if (!events.TryWrite(new ProcessEvent<ReadOnlyMemory<byte>>.Started(process.Id)))
                {
                    throw new InvalidOperationException("The process start event could not be published.");
                }

                var output = ReadStandardOutputAsync(outputStream, events, stop.Token);
                var error = ReadStandardErrorAsync(errorStream, events, stop.Token);
                if (inputStream is null)
                {
                    // Inherit succeeds because no input pump is owned at launch, not because
                    // EOF was sent. This completion does not track later execution cancellation.
                    invocation.CompleteStandardInput(cancellationToken: CancellationToken.None);
                }
                var input = inputStream is null ? Task.FromResult<IOException?>(null)
                    : invocation.WriteStandardInputAsync(inputStream, inputStop.Token, stop.Token);
                operations = [output, error, input, exit];

                // Observe individual failures even while another transfer remains blocked.
                HashSet<Task> pending = [output, error, input, exit];
                while (pending.Count > 0)
                {
                    var finished = await Task.WhenAny([.. pending, abort.Task, invocation.InputFault]).ConfigureAwait(false);
                    if (invocation.InputFault.IsCompleted)
                    {
                        var cause = await invocation.InputFault.ConfigureAwait(false);
                        throw cause is OperationCanceledException
                            ? new IOException("Process input source was canceled unexpectedly.", cause) : cause;
                    }
                    if (finished == abort.Task)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    pending.Remove(finished);
                    await finished.ConfigureAwait(false);
                    if (finished == exit)
                    {
                        invocation.StopInput();
                        inputStop.Cancel();
                        inputStream?.Close();
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                var inputFailure = await input.ConfigureAwait(false);
                if (inputFailure is not null && process.ExitCode == 0)
                {
                    throw inputFailure;
                }

                exitCode = process.ExitCode;
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested || !abort.Task.IsCompleted)
                {
                    failures.Add(exception is OperationCanceledException
                        ? new OperationCanceledException("Process execution was canceled.", exception, cancellationToken)
                        : exception);
                }
                invocation.StopInput();
                stop.Cancel();
                try
                {
                    await TerminateIfRunningAsync(process, exit, command.KillEntireProcessTree).ConfigureAwait(false);
                }
                catch (Exception killException)
                {
                    failures.Add(killException);
                }
                // Root exit does not imply EOF: detached descendants can hold either pipe.
                outputStream.Close();
                errorStream.Close();
                inputStream?.Close();
                await CollectFailuresAsync(operations, failures).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
        Exception? result = failures.Count switch
        {
            0 => null,
            1 => failures[0],
            _ => new AggregateException(failures)
        };
        if (!invocation.StandardInputCompletion.IsCompleted)
        {
            // No pump may exist when cancellation wins the startup race.
            invocation.CompleteStandardInput(
                result is OperationCanceledException && cancellationToken.IsCancellationRequested ? null : result, cancellationToken);
        }
        // Completion follows process/stream/token disposal even if the iterator stays paused.
        events.TryComplete(result);
        return (exitCode, result);
    }

    private static ProcessStartInfo CreateStartInfo(ProcessCommand command, ProcessInputMode inputMode)
    {
        // Use the same environment snapshot for PATH lookup and process configuration.
        var environment = new Dictionary<string, string>(command.EnvironmentVariables);
        var startInfo = new ProcessStartInfo(command.ResolveExecutablePath
            ? PathLookupHelper.ResolveExecutablePath(command.ExecutablePath, environment)
            : command.ExecutablePath)
        {
            WorkingDirectory = command.WorkingDirectory ?? string.Empty,
            RedirectStandardInput = inputMode != ProcessInputMode.Inherit,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!command.InheritEnvironmentVariables)
        {
            startInfo.Environment.Clear();
        }

        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        ProcessStartInfoHelper.SetCommand(startInfo, startInfo.FileName, command.Arguments, OperatingSystem.IsWindows());
        return startInfo;
    }

    private static async Task TerminateIfRunningAsync(System.Diagnostics.Process process, Task exit, bool killEntireProcessTree)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(killEntireProcessTree);
            }
        }
        catch (Exception exception) when ((exception is InvalidOperationException or Win32Exception) && process.HasExited)
        {
            // Exit raced termination; settle the existing shared observation.
            await exit.ConfigureAwait(false);
        }
    }

    // Await every operation and retain each fault; awaiting WhenAll alone rethrows only one.
    private static async Task CollectFailuresAsync(Task[] operations, List<Exception> failures)
    {
        try
        {
            await Task.WhenAll(operations).ConfigureAwait(false);
        }
        catch (Exception transferException)
        {
            foreach (var task in operations)
            {
                if (task.Exception is { } taskFailure)
                {
                    foreach (var failure in taskFailure.InnerExceptions)
                    {
                        if (!failures.Contains(failure, ReferenceEqualityComparer.Instance))
                        {
                            failures.Add(failure);
                        }
                    }
                }
            }

            if (failures.Count == 0 && transferException is not OperationCanceledException)
            {
                failures.Add(transferException);
            }
        }
    }

    /// <summary>
    /// Publishes stdout buffers and EOF independently of process exit.
    /// </summary>
    internal static Task ReadStandardOutputAsync(
        Stream stream,
        ChannelWriter<ProcessEvent<ReadOnlyMemory<byte>>> events,
        CancellationToken stopToken)
        => ReadOutputAsync(stream, events,
            static content => new ProcessEvent<ReadOnlyMemory<byte>>.StandardOutput(content),
            new ProcessEvent<ReadOnlyMemory<byte>>.StandardOutputCompleted(), stopToken);

    /// <summary>
    /// Publishes stderr buffers and EOF independently of process exit.
    /// </summary>
    internal static Task ReadStandardErrorAsync(
        Stream stream,
        ChannelWriter<ProcessEvent<ReadOnlyMemory<byte>>> events,
        CancellationToken stopToken)
        => ReadOutputAsync(stream, events,
            static content => new ProcessEvent<ReadOnlyMemory<byte>>.StandardError(content),
            new ProcessEvent<ReadOnlyMemory<byte>>.StandardErrorCompleted(), stopToken);

    private static async Task ReadOutputAsync(
        Stream stream,
        ChannelWriter<ProcessEvent<ReadOnlyMemory<byte>>> events,
        Func<ReadOnlyMemory<byte>, ProcessEvent<ReadOnlyMemory<byte>>> createEvent,
        ProcessEvent<ReadOnlyMemory<byte>> completedEvent,
        CancellationToken stopToken)
    {
        try
        {
            while (true)
            {
                // Each published array belongs to its event, including after disposal.
                var buffer = new byte[ReadBufferSize];
                var count = await stream.ReadAsync(buffer, stopToken).ConfigureAwait(false);
                if (count == 0)
                {
                    await events.WriteAsync(completedEvent, stopToken).ConfigureAwait(false);
                    return;
                }
                ReadOnlyMemory<byte> content = buffer.AsMemory(0, count);
                await events.WriteAsync(createEvent(content), stopToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (!stopToken.IsCancellationRequested)
        {
            // Async tasks classify any OCE as cancellation and expose no Task.Exception.
            // An independently canceled reader is a transport failure; retain its cause
            // for the supervisor instead of losing it while settling canceled tasks.
            throw new IOException("Process output reading was canceled unexpectedly.", exception);
        }
        catch (Exception exception) when (stopToken.IsCancellationRequested &&
            exception is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // Cleanup closes local pipes even if a descendant holds the write end.
            // Aborted reads must not publish a successful EOF.
            throw new OperationCanceledException("Process output reading was aborted.", exception, stopToken);
        }
    }

}
