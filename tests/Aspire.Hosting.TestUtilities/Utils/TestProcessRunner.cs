// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests.Utils;

internal sealed class TestProcessRunner : IProcessRunner
{
    private readonly object _lock = new();
    private readonly Queue<TestProcessRun> _runs = [];
    private readonly Queue<IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>> _scripts = [];
    private readonly List<ProcessCommand> _commands = [];
    private readonly List<TestProcessExecution> _executions = [];

    public IReadOnlyList<TestProcessExecution> Executions
    {
        get
        {
            lock (_lock)
            {
                return [.. _executions];
            }
        }
    }

    private readonly List<ProcessSpec> _processSpecs = [];
    private readonly List<TestProcessDisposable> _disposables = [];

    public IReadOnlyList<ProcessSpec> ProcessSpecs
    {
        get
        {
            lock (_lock)
            {
                return [.. _processSpecs];
            }
        }
    }

    public IReadOnlyList<ProcessCommand> Commands
    {
        get
        {
            lock (_lock)
            {
                return [.. _commands];
            }
        }
    }

    public IReadOnlyList<TestProcessDisposable> Disposables
    {
        get
        {
            lock (_lock)
            {
                return [.. _disposables];
            }
        }
    }

    public TaskCompletionSource<ProcessSpec> RunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Action<ProcessSpec>? RunCallback { get; set; }

    public void EnqueueResult(
        int exitCode = 0,
        IReadOnlyList<string>? output = null,
        IReadOnlyList<string>? error = null,
        int? totalOutputLineCount = null,
        IReadOnlyList<TestProcessOutput>? outputEvents = null)
    {
        lock (_lock)
        {
            _runs.Enqueue(TestProcessRun.Result(exitCode, output, error, totalOutputLineCount, outputEvents));
        }
    }

    public void EnqueueException(Exception exception)
    {
        lock (_lock)
        {
            _runs.Enqueue(TestProcessRun.Failed(exception));
        }
    }

    public void EnqueuePending(Task<ProcessResult> processResult)
    {
        lock (_lock)
        {
            _runs.Enqueue(TestProcessRun.Pending(processResult));
        }
    }

    public Task<ProcessCaptureResult> RunAndCaptureTextAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        ReadOnlyMemory<byte> standardInput = default,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This test runner supports only line execution.");

    public (Task<ProcessResult>, IAsyncDisposable) Run(ProcessSpec processSpec)
    {
        TestProcessRun run;
        TestProcessDisposable disposable;
        lock (_lock)
        {
            _processSpecs.Add(processSpec);

            disposable = new TestProcessDisposable();
            _disposables.Add(disposable);

            run = _runs.Count > 0 ? _runs.Dequeue() : TestProcessRun.Result();
        }

        RunCallback?.Invoke(processSpec);
        RunStarted.TrySetResult(processSpec);

        if (run.FailureException is { } exception)
        {
            throw exception;
        }

        if (run.PendingResult is { } pendingResult)
        {
            return (pendingResult, disposable);
        }

        foreach (var output in run.OutputEvents)
        {
            if (output.IsError)
            {
                processSpec.OnErrorData?.Invoke(output.Value);
            }
            else
            {
                processSpec.OnOutputData?.Invoke(output.Value);
            }
        }

        var processOutput = run.OutputEvents.Select(static output => output.Value).ToArray();
        var totalOutputLineCount = run.TotalOutputLineCount ?? processOutput.Length;
        if (processSpec.RetainedOutputLineCount is { } retainedOutputLineCount)
        {
            processOutput = processOutput.TakeLast(retainedOutputLineCount).ToArray();
        }

        var processResult = new ProcessResult(run.ExitCode, processOutput, totalOutputLineCount);

        return (Task.FromResult(processResult), disposable);
    }

    public void Enqueue(IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>> script)
    {
        lock (_lock)
        {
            _scripts.Enqueue(script);
        }
    }

    public ProcessExecution CreateExecution(ProcessCommand command, ProcessInputMode inputMode = ProcessInputMode.Closed)
        => ProcessExecution.Create(inputMode, execution => new DeferredExecution(this, command, execution));

    // Select only on the first move. Forward reads and disposal separately so the consuming
    // pipeline can retain both failures; an await-foreach iterator's finally would mask a read failure.
    private sealed class DeferredExecution(TestProcessRunner owner, ProcessCommand command, ProcessExecution execution)
        : IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>, IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>
    {
        private CancellationToken _cancellationToken;
        private IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>? _enumerator;
        private CancellationTokenSource? _inputStop;
        private Task? _input;

        public ProcessEvent<ReadOnlyMemory<byte>> Current => _enumerator!.Current;

        // ProcessExecution owns the single-use claim, so this is acquired only once.
        public IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _cancellationToken = cancellationToken;
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_enumerator is null)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                lock (owner._lock)
                {
                    var script = owner._scripts.Dequeue();
                    owner._commands.Add(command);
                    var recorded = new TestProcessExecution(command, execution.InputMode);
                    owner._executions.Add(recorded);
                    _inputStop = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
                    _input = CaptureInputAsync(recorded, _inputStop.Token);
                    _enumerator = script.GetAsyncEnumerator(_cancellationToken);
                }
            }

            var next = await _enumerator.MoveNextAsync();
            if (!next)
            {
                await StopInputAsync();
            }

            return next;
        }

        private async Task CaptureInputAsync(TestProcessExecution recorded, CancellationToken cancellationToken)
        {
            if (execution.InputMode == ProcessInputMode.Inherit)
            {
                execution.CompleteStandardInput(cancellationToken: CancellationToken.None);
                return;
            }
            using var captured = new MemoryStream();
            try
            {
                await execution.WriteStandardInputAsync(captured, cancellationToken, cancellationToken);
            }
            finally
            {
                recorded.Input = captured.ToArray();
            }
        }

        private async Task StopInputAsync()
        {
            if (_inputStop is not null)
            {
                execution.StopInput();
                _inputStop.Cancel();
                await _input!;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Exception? cleanupFailure = null;
            try
            {
                if (_enumerator is not null)
                {
                    await _enumerator.DisposeAsync();
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }

            try
            {
                // Settle the independent input pump without masking script cleanup failures.
                await StopInputAsync();
            }
            catch (Exception inputFailure) when (cleanupFailure is not null)
            {
                throw new AggregateException(cleanupFailure, inputFailure);
            }
            finally
            {
                _inputStop?.Dispose();
                _inputStop = null;
            }

            if (cleanupFailure is not null)
            {
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private sealed record TestProcessRun(
        int ExitCode,
        IReadOnlyList<TestProcessOutput> OutputEvents,
        int? TotalOutputLineCount,
        Exception? FailureException,
        Task<ProcessResult>? PendingResult)
    {
        public static TestProcessRun Result(
            int exitCode = 0,
            IReadOnlyList<string>? output = null,
            IReadOnlyList<string>? error = null,
            int? totalOutputLineCount = null,
            IReadOnlyList<TestProcessOutput>? outputEvents = null)
        {
            outputEvents ??=
            [
                .. (output ?? Array.Empty<string>()).Select(static value => new TestProcessOutput(IsError: false, Value: value)),
                .. (error ?? Array.Empty<string>()).Select(static value => new TestProcessOutput(IsError: true, Value: value))
            ];

            return new TestProcessRun(exitCode, outputEvents, totalOutputLineCount, null, null);
        }

        public static TestProcessRun Failed(Exception exception)
            => new(0, [], null, exception, null);

        public static TestProcessRun Pending(Task<ProcessResult> pendingResult)
            => new(0, [], null, null, pendingResult);
    }
}

internal sealed record TestProcessExecution(ProcessCommand Command, ProcessInputMode InputMode)
{
    public byte[] Input { get; set; } = [];
}

internal sealed record TestProcessOutput(bool IsError, string Value);

internal sealed class TestProcessDisposable : IAsyncDisposable
{
    public int DisposeCallCount { get; private set; }

    public Func<ValueTask>? OnDisposeAsync { get; set; }

    public ValueTask DisposeAsync()
    {
        DisposeCallCount++;

        return OnDisposeAsync?.Invoke() ?? ValueTask.CompletedTask;
    }
}
