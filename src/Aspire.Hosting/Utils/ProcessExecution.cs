// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Aspire.Hosting.Utils;

/// <summary>
/// Owns one cold execution and its standard streams, exposing output through a single-use event enumeration.
/// Prepared input views share the execution and enumeration claim; launch occurs on the first advance.
/// </summary>
internal sealed class ProcessExecution : IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>
{
    private readonly ExecutionState _state;
    private ProcessInput? _preparedInput;

    private ProcessExecution(ExecutionState state, ProcessInput? preparedInput = null)
    {
        _state = state;
        _preparedInput = preparedInput;
    }

    /// <summary>
    /// Creates a custom execution. The event factory runs only on the first advance.
    /// The runner must pump or explicitly settle standard input; emitting events alone does not deliver it.
    /// </summary>
    public static ProcessExecution Create(
        ProcessInputMode inputMode,
        Func<ProcessExecution, IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>> createEvents)
    {
        ArgumentNullException.ThrowIfNull(createEvents);
        if (!Enum.IsDefined(inputMode))
        {
            throw new ArgumentOutOfRangeException(nameof(inputMode));
        }

        return new(new ExecutionState(inputMode, createEvents));
    }

    /// <summary>
    /// Gets the input ownership mode selected when the execution was created.
    /// </summary>
    public ProcessInputMode InputMode => _state.InputMode;

    /// <summary>
    /// Gets the admission writer for Open input. WriteAsync completion means admission only.
    /// The queue holds at most 32 items, excluding in-flight input and blocked producers.
    /// Chunks have no byte limit; this is not a bound on total retained bytes.
    /// </summary>
    public ChannelWriter<ProcessInput> StandardInput => InputMode == ProcessInputMode.Open
        ? _state.Writer
        : throw new InvalidOperationException("Only Open executions expose a standard input writer.");

    /// <summary>
    /// Observes the whole input pump: success after owned EOF, failure on delivery error, or
    /// cancellation on requested abort. Before the execution runs this task remains pending.
    /// Inherit succeeds on launch when the runner confirms that it owns no input pump; it does not report EOF.
    /// This task settles independently of output consumption.
    /// </summary>
    public Task StandardInputCompletion => _state.InputCompletion.Task;

    /// <summary>
    /// Prepares finite input without starting execution. Replaces input on a prior prepared view.
    /// All views share the same single-use claim. Open and Inherit reject finite input.
    /// </summary>
    public ProcessExecution WithInput(ProcessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (InputMode != ProcessInputMode.Closed)
        {
            throw new InvalidOperationException("Finite input requires Closed input ownership.");
        }

        return new(_state, input);
    }

    /// <summary>
    /// Claims the execution without launching it. The selected finite job is registered before launch.
    /// </summary>
    public IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _state.EnumerationClaimed, 1) != 0)
        {
            throw new InvalidOperationException("The process event stream can only be consumed once.");
        }

        if (InputMode == ProcessInputMode.Closed)
        {
            // Transfer the selected job into the same queue used by interactive input.
            // Dropping this view's reference lets the completed pump release its payload.
            if (Interlocked.Exchange(ref _preparedInput, null) is { } input)
            {
                _state.Channel.Writer.TryWrite(input);
            }
            _state.Channel.Writer.TryComplete();
        }

        return new DeferredEnumerator(this, cancellationToken);
    }

    internal Task<Exception> InputFault => _state.InputFault.Task;

    /// <summary>
    /// Closes admission. The pump remains the only reader, including when discarding abandoned chunks.
    /// </summary>
    internal void StopInput() => _state.Channel.Writer.TryComplete();

    /// <summary>
    /// Settles input when a runner has no owned pump or cannot launch one.
    /// </summary>
    internal void CompleteStandardInput(Exception? failure = null, CancellationToken cancellationToken = default)
    {
        StopInput();
        while (_state.Channel.Reader.TryRead(out _))
        {
        }
        failure = _state.Writer.Failure ?? failure;
        if (failure is not null)
        {
            _state.InputCompletion.TrySetException(failure);
            // Preserve a faulted awaitable for callers, but do not require them to observe it.
            _ = _state.InputCompletion.Task.Exception;
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            _state.InputCompletion.TrySetCanceled(cancellationToken);
        }
        else
        {
            _state.InputCompletion.TrySetResult();
        }
    }

    /// <summary>
    /// Delivers both finite and interactive chunks and closes the owned stream at EOF.
    /// I/O failures remain observable here while the runner drains output and retains a nonzero exit.
    /// </summary>
    internal async Task<IOException?> WriteStandardInputAsync(
        Stream stream, CancellationToken inputStopToken, CancellationToken executionStopToken)
    {
        IOException? deliveryFailure = null;
        Exception? failure = null;
        var unwrittenBytes = false;
        try
        {
            while (await _state.Channel.Reader.WaitToReadAsync(inputStopToken).ConfigureAwait(false))
            {
                while (_state.Channel.Reader.TryRead(out var input))
                {
                    unwrittenBytes = !input.Bytes.IsEmpty;
                    try
                    {
                        await stream.WriteAsync(input.Bytes, inputStopToken).ConfigureAwait(false);
                        unwrittenBytes = false;
                    }
                    finally
                    {
                        input = null;
                    }
                }
            }
        }
        catch (OperationCanceledException exception) when (!inputStopToken.IsCancellationRequested)
        {
            failure = new IOException("Process input was canceled unexpectedly.", exception);
            throw failure;
        }
        catch (IOException exception) when (!executionStopToken.IsCancellationRequested)
        {
            deliveryFailure = exception;
        }
        catch (Exception exception) when (inputStopToken.IsCancellationRequested &&
            exception is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // Root exit cancels an idle Open pump too. Only accepted, unwritten bytes
            // make that a delivery failure. Requested execution abort is cancellation.
            StopInput();
            while (_state.Channel.Reader.TryRead(out var remaining))
            {
                unwrittenBytes |= !remaining.Bytes.IsEmpty;
            }
            if (!executionStopToken.IsCancellationRequested && unwrittenBytes)
            {
                deliveryFailure = new IOException("The process exited before standard input was delivered.", exception);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                // Use the byte stream directly: no StreamWriter flush into a broken pipe.
                stream.Close();
            }
            catch (Exception exception)
            {
                // Closing an aborted pipe can itself report cancellation or disposal.
                // Keep earlier failures, but do not replace requested abort with this close.
                if (!executionStopToken.IsCancellationRequested ||
                    exception is not (OperationCanceledException or ObjectDisposedException or IOException))
                {
                    if (exception is IOException ioException)
                    {
                        deliveryFailure ??= ioException;
                    }
                    else
                    {
                        var closeFailure = exception is OperationCanceledException
                            ? new IOException("Process input closing was canceled unexpectedly.", exception) : exception;
                        failure = failure is null ? closeFailure : new AggregateException(failure, closeFailure);
                        throw failure;
                    }
                }
            }
            finally
            {
                CompleteStandardInput(failure ?? deliveryFailure, executionStopToken);
            }
        }

        if (_state.Writer.Failure is { } sourceFailure)
        {
            // A source IOException is fatal too, not a tool rejecting delivered input.
            // Independent source cancellation must fault the pump rather than cancel it.
            ExceptionDispatchInfo.Capture(sourceFailure is OperationCanceledException
                ? new IOException("Process input source was canceled unexpectedly.", sourceFailure) : sourceFailure).Throw();
        }

        return deliveryFailure;
    }

    private sealed class ExecutionState
    {
        public ExecutionState(ProcessInputMode inputMode,
            Func<ProcessExecution, IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>> createEvents)
        {
            InputMode = inputMode;
            CreateEvents = createEvents;
            Writer = new InputWriter(Channel.Writer, InputFault);
            _ = Channel.Reader.Completion.ContinueWith(static completion => _ = completion.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public ProcessInputMode InputMode { get; }
        public Func<ProcessExecution, IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>> CreateEvents { get; }
        public Channel<ProcessInput> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<ProcessInput>(
            new BoundedChannelOptions(32)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
                // The pump must not reenter terminal-fault publication inside TryComplete.
                AllowSynchronousContinuations = false
            });
        public InputWriter Writer { get; }
        public TaskCompletionSource InputCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception> InputFault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnumerationClaimed;
    }

    // Channel completion with an exception normally waits for the reader to drain.
    // The supervisor also needs the fault immediately when a pipe write is blocked.
    private sealed class InputWriter(ChannelWriter<ProcessInput> writer, TaskCompletionSource<Exception> fault)
        : ChannelWriter<ProcessInput>
    {
        private readonly object _completionLock = new();
        private Exception? _failure;

        public Exception? Failure
        {
            get
            {
                lock (_completionLock)
                {
                    return _failure;
                }
            }
        }

        public override bool TryWrite(ProcessInput item) => writer.TryWrite(item);
        public override ValueTask WriteAsync(ProcessInput item, CancellationToken cancellationToken = default)
            => writer.WriteAsync(item, cancellationToken);
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => writer.WaitToWriteAsync(cancellationToken);
        public override bool TryComplete(Exception? error = null)
        {
            // Underlying channel completion can wake the reader before the separate fault signal
            // is published. Final outcome reads use the same short lock so an accepted
            // source error cannot be mistaken for a recoverable pipe failure in that gap.
            // This lock never spans a pipe write, a wait for admission, or an await.
            lock (_completionLock)
            {
                if (!writer.TryComplete(error))
                {
                    return false;
                }
                _failure = error;
                if (error is not null)
                {
                    fault.TrySetResult(error);
                }

                return true;
            }
        }
    }

    // Forward reads and disposal separately so a source with both failures retains both causes.
    private sealed class DeferredEnumerator(ProcessExecution execution, CancellationToken cancellationToken)
        : IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>
    {
        private IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>? _source;

        public ProcessEvent<ReadOnlyMemory<byte>> Current => _source!.Current;

        public async ValueTask<bool> MoveNextAsync()
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_source is null)
                {
                    _source = execution._state.CreateEvents(execution).GetAsyncEnumerator(cancellationToken);
                }

                return await _source.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (_source is null && !execution.StandardInputCompletion.IsCompleted)
                {
                    execution.CompleteStandardInput(exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                        ? null : exception, cancellationToken);
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_source is not null)
            {
                await _source.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                // A claim disposed before its first advance has no runner or pump
                // to close admission and release its queued input.
                execution.CompleteStandardInput(cancellationToken: new CancellationToken(canceled: true));
            }
        }
    }
}
