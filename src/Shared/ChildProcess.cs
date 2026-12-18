// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

#if ASPIRE_HOSTING_CORE
namespace Aspire.Hosting.Internal;
#else
namespace Aspire.Shared;
#endif

/// <summary>
/// Shared process launch, identity, output forwarding, and handle ownership. Wraps a <see cref="Process"/> for
/// isolated-console, kill-on-parent-exit, detached, and ordinary redirected subprocesses. The child is
/// spawned lazily on <see cref="IChildProcess.StartAsync"/> so callers that build an execution but never start it (e.g.
/// the extension-host launch path, which reads <see cref="Arguments"/> /
/// <see cref="EnvironmentVariables"/> and returns before starting) don't orphan a process.
/// </summary>
internal partial class ChildProcess : IChildProcess
{
    private static readonly TimeSpan s_drainPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_outputDrainTimeout = TimeSpan.FromSeconds(30);
    private const int OutputDataBufferSize = 16 * 1024;

    private readonly ProcessStartInfo _startInfo;
    protected readonly ILogger _logger;
    private readonly ChildProcessOptions _options;
    private readonly bool _isWindows;
    private readonly bool _isSupervisor;
    private readonly Lock _lifecycleLock = new();
    private Process? _process;
    private int _processId;
    private DateTimeOffset? _startTime;
    private Task _outputDrained = Task.CompletedTask;
    private Task _standardInputWritten = Task.CompletedTask;
    private readonly CancellationTokenSource _standardInputCancellation = new();
    private readonly CancellationToken _standardInputToken;
    private Exception? _standardInputFailure;
    private int _standardInputStopTimedOut;
    private readonly CancellationTokenSource _outputReadCancellation = new();
    private readonly CancellationToken _outputReadToken;
    private bool _disposed;
    private int _waitCanceled;
    private long _lastActivityTimestamp;
    private int _activeCallbackCount;
    private readonly Lock _outputCallbackGate = new();
    private bool _acceptOutputCallbacks = true;
    private DirectoryInfo? _completionDirectory;
    private string? _completionPath;
    private int? _reportedExitCode;

    internal ChildProcess(
        ProcessStartInfo startInfo,
        ILogger logger,
        ChildProcessOptions options,
        bool isWindows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.OutputDrainIdleTimeout, TimeSpan.Zero);
        if (options.CanceledOutputDrainIdleTimeout is { } canceledDrainIdleTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(canceledDrainIdleTimeout, TimeSpan.Zero);
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.TerminationTimeout, TimeSpan.Zero);
        if (options.StandardOutputCharacterLimit is int characterLimit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(characterLimit);
        }
        _startInfo = startInfo;
        _logger = logger;
        _options = options;
        _isWindows = isWindows;
        ArgumentException.ThrowIfNullOrEmpty(startInfo.FileName);
        if (options.Detached && options.Lifetime == ChildProcessLifetime.OwnedTree)
        {
            throw new ArgumentException("A detached process cannot belong to its launcher's owned tree.", nameof(options));
        }
        if (options.Lifetime == ChildProcessLifetime.OwnedTree && options.CompletionPath is null && options.TemporaryStorage is null)
        {
            throw new ArgumentException($"An owned tree requires either {nameof(ChildProcessOptions.CompletionPath)} or {nameof(ChildProcessOptions.TemporaryStorage)}.", nameof(options));
        }
        if (options.StandardOutputCallback is not null && options.StandardOutputDataCallback is not null)
        {
            throw new ArgumentException("Standard output can be read as lines or as data, not both.", nameof(options));
        }
        if (options.StandardErrorCallback is not null && options.StandardErrorDataCallback is not null)
        {
            throw new ArgumentException("Standard error can be read as lines or as data, not both.", nameof(options));
        }
        if (options.StandardOutputCharacterLimit is not null && options.StandardOutputDataCallback is not null)
        {
            throw new ArgumentException("A standard output character limit applies to lines, not data.", nameof(options));
        }
        if (options.DiscardStandardError && (options.StandardErrorCallback is not null || options.StandardErrorDataCallback is not null))
        {
            throw new ArgumentException("Discarded standard error cannot also be read.", nameof(options));
        }
        if (options.Detached && (options.StandardOutputDataCallback is not null || options.StandardErrorDataCallback is not null || options.StandardInput is not null))
        {
            throw new ArgumentException("A detached process has no standard streams to read or write.", nameof(options));
        }
        if (options.Lifetime == ChildProcessLifetime.OwnedTree)
        {
            // The guardian frames its diagnostics as stderr lines, and launches the runtime with
            // empty standard input rather than forwarding its own.
            if (options.StandardErrorDataCallback is not null)
            {
                throw new ArgumentException("An owned tree's standard error carries guardian diagnostics and must be read as lines.", nameof(options));
            }
            if (options.StandardInput is not null)
            {
                throw new ArgumentException("An owned tree's runtime does not receive its guardian's standard input.", nameof(options));
            }
        }
        _isSupervisor = options.Lifetime == ChildProcessLifetime.OwnedTree ||
            startInfo.Environment.ContainsKey(ProcessSupervisor.CommandVariable);
        _standardInputToken = _standardInputCancellation.Token;
        _outputReadToken = _outputReadCancellation.Token;
        _lastActivityTimestamp = options.TimeProvider.GetTimestamp();
        EnvironmentVariables = new ReadOnlyDictionary<string, string?>(startInfo.Environment);
    }

    /// <inheritdoc />
    public string FileName => _startInfo.FileName;

    /// <inheritdoc />
    public IReadOnlyList<string> Arguments => _startInfo.ArgumentList;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; }

    /// <inheritdoc />
    public int ProcessId
    {
        get
        {
            // Captured at spawn because Process.Id throws once the handle is disposed.
            _ = Process;
            return _processId;
        }
    }

    /// <inheritdoc />
    public bool HasExited => Process.HasExited;

    /// <inheritdoc />
    public bool HasDrainedOutput => _outputDrained.IsCompletedSuccessfully;

    /// <inheritdoc />
    public int ExitCode => GetExitCode(Process);

    /// <inheritdoc />
    public DateTimeOffset? StartTime
    {
        get
        {
            _ = Process;
            return _startTime;
        }
    }

    protected Process Process =>
        Volatile.Read(ref _process)
        ?? throw new InvalidOperationException($"{nameof(ChildProcess)} has not been started. Call {nameof(StartAsync)} first.");

    /// <inheritdoc />
    public Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Process process;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null)
            {
                throw new InvalidOperationException($"{nameof(ChildProcess)} has already been started.");
            }

            var startInfo = _startInfo;
            if (_options.Lifetime == ChildProcessLifetime.OwnedTree)
            {
                _completionPath = _options.CompletionPath;
                if (_completionPath is null)
                {
                    _completionDirectory = _options.TemporaryStorage!.CreateTempSubdirectory("aspire-process-completion-");
                    _completionPath = Path.Combine(_completionDirectory.FullName, "exit-code");
                }
                startInfo = _options.CreateSupervisorStartInfo(_startInfo, _completionPath, _options.TerminationTimeout);
            }

            // Children never inherit input from their owner; they receive either the caller's exact
            // payload or an empty stdin. EOF makes tools such as package-manager lifecycle scripts
            // stop waiting instead of inheriting the TTY and blocking indefinitely
            // (https://github.com/microsoft/aspire/issues/16791). A detached child outlives its
            // launcher, so nothing would be left to drain redirected output either.
            var standardInput = _options.StandardInput;
#if NET11_0_OR_GREATER
            using var nullHandle = standardInput is null || _options.Detached ? File.OpenNullHandle() : null;
            if (standardInput is null)
            {
                startInfo.StandardInputHandle = nullHandle;
            }
            else
            {
                startInfo.RedirectStandardInput = true;
            }
            if (_options.Detached)
            {
                startInfo.StandardOutputHandle = nullHandle;
                startInfo.StandardErrorHandle = nullHandle;
            }
#else
            // net10 does not expose standard-handle assignment. Closing the redirected writer
            // without a payload gives package-manager lifecycle scripts the same EOF.
            if (_options.Detached)
            {
                throw new NotSupportedException("Detached process execution requires .NET 11.");
            }
            startInfo.RedirectStandardInput = true;
#endif

            // Process.Start() only returns null for UseShellExecute, which is never used here.
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start child process: {_startInfo.FileName}");
            _processId = process.Id;
            _startTime = GetStartTime(process);
            Volatile.Write(ref _process, process);
            // Publish ownership before touching stdin: a pipe failure must still leave disposal
            // able to terminate the child and release its handles.
            if (standardInput is { } input)
            {
                // Write concurrently with the output pumps: a child can fill an output pipe before
                // it reads input, and the input itself can exceed the pipe's capacity.
                _standardInputWritten = Task.Run(() => WriteStandardInputAsync(process, input), CancellationToken.None);
            }
#if !NET11_0_OR_GREATER
            else
            {
                process.StandardInput.Close();
            }
#endif

            // Publish the process before reading output so callbacks can read ProcessId.
            if (!_options.Detached && (startInfo.RedirectStandardOutput || startInfo.RedirectStandardError))
            {
                _outputDrained = Task.Run(() => ReadOutputAsync(process), CancellationToken.None);
            }
        }

        _logger.LogDebug("{FileName}({ProcessId}) started in {WorkingDirectory}", FileName, _processId, _startInfo.WorkingDirectory);
        return Task.FromResult(true);
    }

    private static DateTimeOffset? GetStartTime(Process process)
    {
        try
        {
            return ProcessStartTimeHelper.TryGetProcessStartTime(process.Id) ?? new DateTimeOffset(process.StartTime);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The child already exited and was reaped.
            return null;
        }
    }

    /// <summary>
    /// Forwards each output line to the callbacks until both pipes reach EOF.
    /// </summary>
    /// <remarks>
    /// Reading the pipes directly, unlike <see cref="Process.BeginOutputReadLine"/>, means
    /// <see cref="Process.WaitForExitAsync"/> does not
    /// also wait for EOF, which a grandchild holding the inherited pipe (e.g. a build server) can
    /// delay indefinitely. <see cref="DrainOutputAsync"/> bounds the wait for EOF instead.
    /// </remarks>
    private async Task ReadOutputAsync(Process process)
    {
        if (_options.StandardOutputDataCallback is not null || _options.StandardErrorDataCallback is not null)
        {
            await ReadOutputStreamsAsync(process).ConfigureAwait(false);
            return;
        }

        Exception? firstCallbackException = null;
        var stopToken = _outputReadToken;
        // A stdout character limit and discarded stderr need the custom pump; .NET 10 always uses it.
        var useCustomReader = _options.StandardOutputCharacterLimit is not null || _options.DiscardStandardError;
        try
        {
#if NET11_0_OR_GREATER
            if (!useCustomReader)
            {
                await foreach (var line in process.ReadAllLinesAsync(stopToken).ConfigureAwait(false))
                {
                    ForwardLine(line.Content, line.StandardError);
                }
            }
            else
#endif
            {
                var lines = ReadAllLinesAsync(
                    process.StartInfo.RedirectStandardOutput ? process.StandardOutput : null,
                    process.StartInfo.RedirectStandardError ? process.StandardError : null,
                    stopToken);
                await foreach (var line in lines.ConfigureAwait(false))
                {
                    ForwardLine(line.Content, line.StandardError);
                }
            }
        }
        catch (Exception ex) when (stopToken.IsCancellationRequested && (ex is not OperationCanceledException oce || oce.CancellationToken != stopToken))
        {
            // Closing the pipes during disposal can surface IOException or ObjectDisposedException
            // instead of cancellation. Transition _outputDrained to Canceled rather than returning
            // normally so HasDrainedOutput remains false when output did not reach EOF.
            throw new OperationCanceledException(ex.Message, ex, stopToken);
        }

        stopToken.ThrowIfCancellationRequested();

        if (firstCallbackException is not null)
        {
            ExceptionDispatchInfo.Throw(firstCallbackException);
        }

        void ForwardLine(string content, bool standardError)
        {
            // Disposal has returned to the caller; output must not reach its callbacks.
            stopToken.ThrowIfCancellationRequested();
            try
            {
                if (standardError)
                {
                    OnErrorLine(content);
                }
                else
                {
                    OnOutputLine(content);
                }
            }
            catch (Exception ex)
            {
                // Keep draining so a throwing callback cannot back-pressure the child through a
                // full pipe. The first failure is surfaced after EOF.
                firstCallbackException ??= ex;
            }
        }
    }

    /// <summary>
    /// Reads each redirected stream independently when at least one is consumed as data, preserving
    /// the serialized callback contract of the line path.
    /// </summary>
    private async Task ReadOutputStreamsAsync(Process process)
    {
        // Callbacks run one at a time across both streams, matching the line path. Each stream keeps
        // its own reader so a data stream is never framed and a line stream is never split.
        var callbackLock = new Lock();
        Exception? firstCallbackException = null;
        var stopToken = _outputReadToken;
        StreamReader? standardOutput;
        StreamReader? standardError;
        try
        {
            standardOutput = process.StartInfo.RedirectStandardOutput ? process.StandardOutput : null;
            standardError = process.StartInfo.RedirectStandardError ? process.StandardError : null;
        }
        catch (Exception ex) when (stopToken.IsCancellationRequested && (ex is not OperationCanceledException oce || oce.CancellationToken != stopToken))
        {
            throw new OperationCanceledException(ex.Message, ex, stopToken);
        }

        await Task.WhenAll(
            standardOutput is null ? Task.CompletedTask : PumpAsync(standardOutput, standardError: false),
            standardError is null ? Task.CompletedTask : PumpAsync(standardError, standardError: true)).ConfigureAwait(false);

        stopToken.ThrowIfCancellationRequested();

        if (firstCallbackException is not null)
        {
            ExceptionDispatchInfo.Throw(firstCallbackException);
        }

        async Task PumpAsync(StreamReader reader, bool standardError)
        {
            // Start both pumps even if one stream already has buffered data.
            await Task.Yield();
            var dataCallback = standardError ? _options.StandardErrorDataCallback : _options.StandardOutputDataCallback;
            try
            {
                if (standardError && _options.DiscardStandardError)
                {
                    // Drain without decoding so discarded stderr never reaches a callback or a log.
                    await reader.BaseStream.CopyToAsync(Stream.Null, stopToken).ConfigureAwait(false);
                    stopToken.ThrowIfCancellationRequested();
                    return;
                }
                if (dataCallback is null)
                {
                    // The limit buffers stdout to EOF before forwarding any line, as on the line path.
                    var limitedLines = !standardError && _options.StandardOutputCharacterLimit is int limit
                        ? await ReadLimitedLinesAsync(reader, limit, stopToken).ConfigureAwait(false)
                        : null;
                    var lineIndex = 0;
                    while (await NextLineAsync().ConfigureAwait(false) is { } line)
                    {
                        lock (callbackLock)
                        {
                            stopToken.ThrowIfCancellationRequested();
                            try
                            {
                                if (standardError)
                                {
                                    OnErrorLine(line);
                                }
                                else
                                {
                                    OnOutputLine(line);
                                }
                            }
                            catch (Exception ex)
                            {
                                firstCallbackException ??= ex;
                            }
                        }
                    }
                    stopToken.ThrowIfCancellationRequested();
                    return;

                    async ValueTask<string?> NextLineAsync() => limitedLines is null
                        ? await reader.ReadLineAsync(stopToken).ConfigureAwait(false)
                        : lineIndex < limitedLines.Count ? limitedLines[lineIndex++] : null;
                }

                // Read the pipe beneath the reader so bytes reach the callback undecoded and
                // unframed. The reader is never used, so it buffers nothing ahead of the stream.
                var stream = reader.BaseStream;
                var buffer = ArrayPool<byte>.Shared.Rent(OutputDataBufferSize);
                try
                {
                    int count;
                    while ((count = await stream.ReadAsync(buffer, stopToken).ConfigureAwait(false)) > 0)
                    {
                        lock (callbackLock)
                        {
                            // Disposal has returned to the caller; output must not reach its callbacks.
                            stopToken.ThrowIfCancellationRequested();
                            try
                            {
                                OnOutputData(dataCallback, buffer.AsSpan(0, count), standardError);
                            }
                            catch (Exception ex)
                            {
                                // Keep draining so a throwing callback cannot back-pressure the child
                                // through a full pipe. The first failure is surfaced after EOF.
                                firstCallbackException ??= ex;
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                stopToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (stopToken.IsCancellationRequested && (ex is not OperationCanceledException oce || oce.CancellationToken != stopToken))
            {
                // Closing the pipe during disposal can surface IOException or ObjectDisposedException
                // instead of cancellation. Transition _outputDrained to Canceled rather than returning
                // normally so HasDrainedOutput remains false when output did not reach EOF.
                throw new OperationCanceledException(ex.Message, ex, stopToken);
            }
        }
    }

    private void OnOutputData(Action<ReadOnlySpan<byte>> callback, ReadOnlySpan<byte> data, bool standardError)
    {
        RecordActivity();
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("{FileName}({ProcessId}) {Stream}: {ByteCount} bytes", FileName, _processId, standardError ? "stderr" : "stdout", data.Length);
        }
        if (!TryBeginCallback())
        {
            return;
        }
        try
        {
            callback(data);
        }
        finally
        {
            EndCallback();
        }
    }

    private async Task WriteStandardInputAsync(Process process, ReadOnlyMemory<byte> input)
    {
        // Use the byte stream directly: exact bytes with no added newline, and closing it never
        // flushes a StreamWriter into a broken pipe.
        Stream? stream = null;
        try
        {
            stream = process.StandardInput.BaseStream;
            // Write in chunks so cancellation is observed between writes even when the underlying
            // OS pipe handle is synchronous (Windows anonymous pipes).
            var offset = 0;
            while (offset < input.Length)
            {
                var length = Math.Min(OutputDataBufferSize, input.Length - offset);
                await stream.WriteAsync(input.Slice(offset, length), _standardInputToken).ConfigureAwait(false);
                offset += length;
            }

            if (input.IsEmpty)
            {
                _standardInputToken.ThrowIfCancellationRequested();
            }
        }
        catch (Exception ex) when (_standardInputToken.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            ReportStandardInputFailure(ex);
        }
        catch (Exception ex)
        {
            // A child can close its input before emitting its final diagnostic, or exit without
            // reading it. Keep draining output and wait for its exit; the exit code decides success.
            ReportStandardInputFailure(ex);
        }
        finally
        {
            CloseStandardInputStream(stream);
        }
    }

    /// <summary>
    /// Records and logs the first failure to write standard input.
    /// </summary>
    /// <remarks>
    /// Delivery is best effort because a successful write only reaches the pipe buffer, not the child.
    /// A small payload written before a child exits without reading it succeeds, while the same write
    /// a moment after exit fails with a broken pipe. Failing on that race would make the result depend
    /// on payload size and timing, so only callers opting into strict writes observe the failure.
    /// </remarks>
    private void ReportStandardInputFailure(Exception? failure)
    {
        failure ??= new IOException("Standard input did not finish writing before shutdown.");
        if (Interlocked.CompareExchange(ref _standardInputFailure, failure, null) is null)
        {
            _logger.LogDebug(failure, "{FileName}({ProcessId}) standard input was not fully delivered", FileName, _processId);
        }
    }

    private void CloseStandardInputStream(Stream? stream)
    {
        try
        {
            stream?.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Closing a pipe the child already closed can report the broken pipe again.
            if (ex is IOException ioException)
            {
                ReportStandardInputFailure(ioException);
            }
        }
    }

    /// <summary>
    /// Lets pending input finish after the root exits, then abandons and closes it.
    /// </summary>
    /// <remarks>
    /// A descendant can inherit stdin and keep the pipe open after the root exits, leaving a write
    /// blocked indefinitely. Allow an in-flight write the output-drain budget to complete on normal
    /// exit, then cancel it and close the underlying pipe handle rather than retaining the payload
    /// and leaking a stream that <c>Process.Dispose</c> skips once accessed. Caller cancellation ends
    /// the grace period early. Writes to a synchronous Windows pipe handle need not observe
    /// cancellation, so the wait after cancelling is bounded too.
    /// </remarks>
    private async Task CompleteStandardInputAsync(Process process, bool allowDrainGrace, CancellationToken cancellationToken)
    {
        if (_standardInputWritten.IsCompleted || Volatile.Read(ref _standardInputStopTimedOut) != 0)
        {
            return;
        }
        if (allowDrainGrace && !_standardInputToken.IsCancellationRequested)
        {
            try
            {
                await _standardInputWritten.WaitAsync(_options.OutputDrainIdleTimeout, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        ReportStandardInputFailure(null);
        _standardInputCancellation.Cancel();

        // On Windows the parent's stdin is a buffered FileStream, so Close flushes a buffered tail
        // synchronously. A descendant holding a full pipe open without reading would block that flush
        // indefinitely, so close off the caller's thread and bound it with the write below.
        var close = Task.Run(() =>
        {
            try
            {
                CloseStandardInputStream(process.StandardInput.BaseStream);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
            }
        }, CancellationToken.None);

        try
        {
            await Task.WhenAll(_standardInputWritten, close).WaitAsync(_options.TerminationTimeout, _options.TimeProvider, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Interlocked.Exchange(ref _standardInputStopTimedOut, 1);
            _logger.LogWarning("{FileName}({ProcessId}) standard input write did not stop within {Timeout}", FileName, _processId, _options.TerminationTimeout);
        }
    }

    /// <inheritdoc />
    public async Task<int> WaitForRootExitAsync(CancellationToken cancellationToken)
    {
        var process = Process;
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return GetExitCode(process);
    }

    /// <inheritdoc />
    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        var process = Process;
        _logger.LogDebug("{FileName}({ProcessId}) waiting for exit", FileName, _processId);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException cancellationFailure)
        {
            _logger.LogDebug("{FileName}({ProcessId}) wait was canceled, stopping it", FileName, _processId);

            try
            {
                await ShutdownOnCancelAsync(process).ConfigureAwait(false);
            }
            catch (Exception terminationFailure)
            {
                _logger.LogError(terminationFailure, "Failed to stop {FileName}({ProcessId}) after cancellation.", FileName, _processId);
                throw new AggregateException(
                    $"Cancelled execution of {FileName} could not complete shutdown.",
                    cancellationFailure, terminationFailure);
            }

            // The child has now been signalled/killed by the coordinator. Drain trailing stdout/stderr
            // before propagating the cancellation so callers that observe output — or that swallow the
            // OCE and read ExitCode (e.g. the guest launcher distinguishing user-cancel from internal
            // teardown) — still get the full tail. Use a detached token + reset idle window so the drain
            // gets its whole canceled-drain budget even though the caller's token is already cancelled.
            Volatile.Write(ref _waitCanceled, 1);
            await CompleteStandardInputAsync(process, allowDrainGrace: false, CancellationToken.None).ConfigureAwait(false);
            RecordActivity();
            await DrainOutputAsync(CanceledOutputDrainIdleTimeout, CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        var exitCode = GetExitCode(process);
        if (_isSupervisor)
        {
            await VerifyContainedTerminationAsync(process).ConfigureAwait(false);
        }
        _logger.LogDebug("{FileName}({ProcessId}) exited with code: {ExitCode}", FileName, _processId, exitCode);

        await CompleteStandardInputAsync(process, allowDrainGrace: true, cancellationToken).ConfigureAwait(false);

        // Reset the idle window at exit so the drain budget is measured from "process gone", not
        // from the last line read. A consumer can block in a callback right up to exit and still
        // get the full tail — see
        // ChildProcessTests.WaitForExitAsync_DrainsBufferedTailAfterLongIdlePeriod.
        RecordActivity();
        await DrainOutputAsync(_options.OutputDrainIdleTimeout, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            // Cancellation during the post-exit drain returns the exit code, so mark it for disposal,
            // which finishes the drain under the canceled-drain budget.
            Volatile.Write(ref _waitCanceled, 1);
        }

        if (_options.RequireStandardInputWrite && exitCode == 0 && Volatile.Read(ref _standardInputFailure) is { } inputFailure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Failed to write all standard input to the child process.", inputFailure);
        }

        return exitCode;
    }

    private int GetExitCode(Process process)
    {
        if (_completionPath is null)
        {
            return process.ExitCode;
        }
        // Root-exit observers race owner disposal, which deletes a private completion file.
        // Read the report under the lifecycle lock so disposal captures it before deleting.
        lock (_lifecycleLock)
        {
            if (_reportedExitCode is null && File.Exists(_completionPath))
            {
                _reportedExitCode = int.Parse(File.ReadAllText(_completionPath), CultureInfo.InvariantCulture);
            }
            if (_reportedExitCode is { } reportedExitCode)
            {
                return reportedExitCode;
            }
        }
        if (process.ExitCode == 0)
        {
            _logger.LogError("Supervisor for {FileName}({ProcessId}) exited without reporting command completion.", FileName, _processId);
            throw new InvalidOperationException($"Supervisor for '{FileName}' exited without reporting command completion.");
        }

        return process.ExitCode;
    }

    private async Task ShutdownOnCancelAsync(Process process)
    {
        if (_options.RequestGracefulShutdownAsync is { } requestShutdown
            && _options.BeginGracefulShutdown?.Invoke() is { } gracefulToken)
        {
            await ShutdownLadderAsync(process, requestShutdown, gracefulToken).ConfigureAwait(false);
        }
        else
        {
            ForceKillChild(process);
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(
                _options.TerminationTimeout, _options.TimeProvider, CancellationToken.None).ConfigureAwait(false);
        }

        if (_isSupervisor)
        {
            await VerifyContainedTerminationAsync(process).ConfigureAwait(false);
        }
    }

    private async Task ShutdownLadderAsync(Process process, Func<int, CancellationToken, Task> requestShutdown, CancellationToken gracefulToken)
    {
        // Signalling can itself await exit. Dispatch it concurrently with the same shared
        // command budget, and observe it even when the child exits before dispatch finishes.
        // Once the child is gone the signal is moot, so cancel it rather than letting a signaler
        // that is still blocked (e.g. DCP stop-process-tree) hold shutdown for the whole drain.
        using var signalCancellation = CancellationTokenSource.CreateLinkedTokenSource(gracefulToken);
        var signalTask = InvokeSignalerAsync(requestShutdown, _processId, signalCancellation.Token);
        try
        {
            try
            {
                await process.WaitForExitAsync(gracefulToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (gracefulToken.IsCancellationRequested)
            {
            }
            if (!process.HasExited)
            {
                // DCP must survive Windows AppHost escalation to finish resource cleanup.
                // Owned trees still require full-tree termination regardless of this option.
                var preserveAppHostDescendants = _isWindows
                    && _options.Lifetime == ChildProcessLifetime.AppHost
                    && !_options.KillEntireProcessTreeOnCancel;
                KillOwnedProcess(process, entireProcessTree: !preserveAppHostDescendants);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(
                    _options.TerminationTimeout, _options.TimeProvider, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            signalCancellation.Cancel();
            try
            {
                await signalTask.WaitAsync(_options.TerminationTimeout, _options.TimeProvider, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                _logger.LogWarning(ex, "Graceful shutdown signalling for {FileName}({ProcessId}) did not complete within {Timeout}.",
                    FileName, _processId, _options.TerminationTimeout);
                // Retain observation after the bounded drain without delaying child cleanup.
                // InvokeSignalerAsync catches and logs failures, including after this drain.
            }
        }
    }

    private async Task InvokeSignalerAsync(Func<int, CancellationToken, Task> signaler, int pid, CancellationToken gracefulToken)
    {
        try
        {
            await Task.Yield();
            await signaler(pid, gracefulToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (gracefulToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to issue graceful shutdown to {FileName} (pid {Pid}); escalating to kill.", FileName, pid);
        }
    }

    private static void KillOwnedProcess(Process process, bool entireProcessTree)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree);
            }
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
        }
    }

    private async Task VerifyContainedTerminationAsync(Process process)
    {
        try
        {
            if (!_isWindows)
            {
                RequestGroupTermination(process);
            }
            // Before setsid succeeds, no group exists. Reap the root as well, then signal
            // again to cover a guardian establishing its group during that startup race.
            KillOwnedProcess(process, entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(_options.TerminationTimeout, _options.TimeProvider).ConfigureAwait(false);
            if (!_isWindows)
            {
                RequestGroupTermination(process);
                using var deadline = new CancellationTokenSource(_options.TerminationTimeout, _options.TimeProvider);
                try
                {
                    while (ProcessGroupExists(_processId))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(25), _options.TimeProvider, deadline.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException($"Process group {_processId} still exists after cleanup timeout {_options.TerminationTimeout}.", ex);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to verify cleanup of {FileName}({ProcessId}) within {Timeout}.",
                FileName, _processId, _options.TerminationTimeout);
            throw;
        }
    }

    internal static void KillProcessGroup(int processGroupId)
    {
        // Negative PID targets the POSIX group, including orphaned descendants. ESRCH
        // means it is already gone: https://pubs.opengroup.org/onlinepubs/9799919799/functions/kill.html
        if (kill(-processGroupId, 9) != 0 && Marshal.GetLastPInvokeError() != 3)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not terminate process group {processGroupId}.");
        }
    }

    private void RequestGroupTermination(Process process)
    {
        try
        {
            KillProcessGroup(_processId);
        }
        catch (Win32Exception ex) when (OperatingSystem.IsMacOS() && ex.NativeErrorCode == 1 && process.HasExited)
        {
            // Darwin can return EPERM during orphan reaping. Only ESRCH in the
            // bounded group-exit loop establishes cleanup, not permission failure.
            _logger.LogDebug(ex, "Waiting for exited process group {ProcessId} to disappear.", _processId);
        }
    }

    private static bool ProcessGroupExists(int processGroupId)
    {
        if (kill(-processGroupId, 0) == 0)
        {
            return true;
        }
        return Marshal.GetLastPInvokeError() switch
        {
            1 => true,
            3 => false,
            var error => throw new Win32Exception(error, $"Could not verify termination of process group {processGroupId}.")
        };
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);

    private void ForceKillChild(Process process)
    {
        // Force-tree cleanup must not signal the root first: it could exit and reparent
        // descendants before the tree walk. Root-only Unix cleanup retains its courtesy
        // SIGTERM; graceful tree shutdown uses the separate signaler-backed ladder.
        var entireProcessTree = _options.KillEntireProcessTreeOnCancel;
        try
        {
            if (process.HasExited)
            {
                _logger.LogDebug("{FileName} process {ProcessId} already exited.", FileName, process.Id);
                return;
            }

            if (!_isWindows && !entireProcessTree)
            {
                // A root-only courtesy signal can reparent workers before the subsequent tree
                // walk. Force-tree cleanup must terminate descendants while their root is alive.
                ProcessSignaler.RequestGracefulShutdown(process.Id, expectedStartTime: null, _logger);

                if (process.HasExited)
                {
                    return;
                }
            }

            _logger.LogDebug(
                "Sending kill to {FileName} process {ProcessId} (entireProcessTree={EntireProcessTree}).",
                FileName,
                process.Id,
                entireProcessTree);
            process.Kill(entireProcessTree);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(
                ex,
                "{FileName} process exited before termination could complete (entireProcessTree={EntireProcessTree}).",
                FileName,
                entireProcessTree);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to terminate {FileName} process (entireProcessTree={EntireProcessTree}).",
                FileName,
                entireProcessTree);
            throw;
        }
    }

    /// <inheritdoc />
    public void Kill(bool entireProcessTree) => Process.Kill(entireProcessTree);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Process? process;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            process = _process;
        }

        if (process is null)
        {
            DisposeCancellationSourcesIfCompleted();
            DeleteCompletionDirectory();
            return;
        }

        try
        {
            if (_options.Lifetime == ChildProcessLifetime.OwnedTree && !process.HasExited)
            {
                Volatile.Write(ref _waitCanceled, 1);
                await ShutdownOnCancelAsync(process).ConfigureAwait(false);
            }
            else if (_isSupervisor)
            {
                // Contained commands can finish cooperatively before their group is retired.
                // The same execution owns cleanup on cancellation, launch failure, and disposal.
                try
                {
                    await process.WaitForExitAsync().WaitAsync(_options.TerminationTimeout, _options.TimeProvider).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("{FileName}({ProcessId}) did not stop within {Timeout}; terminating its process scope.",
                        FileName, _processId, _options.TerminationTimeout);
                }
                await VerifyContainedTerminationAsync(process).ConfigureAwait(false);
            }
            else if (!process.HasExited)
            {
                Volatile.Write(ref _waitCanceled, 1);
                await ShutdownOnCancelAsync(process).ConfigureAwait(false);
            }
            // Close input before draining: a descendant can wait for stdin EOF before closing its output.
            await CompleteStandardInputAsync(process, allowDrainGrace: false, CancellationToken.None).ConfigureAwait(false);
            // Stopping a running child, or finishing a drain the caller canceled, is a canceled drain.
            var drainIdleTimeout = Volatile.Read(ref _waitCanceled) != 0 ? CanceledOutputDrainIdleTimeout : _options.OutputDrainIdleTimeout;
            await DrainOutputAsync(drainIdleTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // Failed shutdown skips the call above. Process.Dispose does not close an accessed
            // stdin stream and disposal cannot be retried, so a blocked write would otherwise
            // hold the pipe open. This is a no-op once input has completed or its stop timed out.
            try
            {
                await CompleteStandardInputAsync(process, allowDrainGrace: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{FileName}({ProcessId}) failed to stop standard input during disposal", FileName, _processId);
            }
            if (!_options.Detached)
            {
                await StopOutputReadersAsync(process).ConfigureAwait(false);
            }
            process.Dispose();
            DisposeCancellationSourcesIfCompleted();
            DeleteCompletionDirectory();
        }
    }

    private void DisposeCancellationSourcesIfCompleted()
    {
        if (_standardInputWritten.IsCompleted)
        {
            _standardInputCancellation.Dispose();
        }
        if (_outputDrained.IsCompleted)
        {
            _outputReadCancellation.Dispose();
        }
    }

    /// <summary>
    /// Stops the output pump once the drain budget is spent.
    /// </summary>
    /// <remarks>
    /// A descendant can keep an inherited pipe open after the root exits, leaving a read pending
    /// indefinitely. Every read path (<see cref="Process.StandardOutput"/>, <see cref="Process.StandardError"/>,
    /// and .NET 11's <c>Process.ReadAllLinesAsync</c>) puts the streams in synchronous mode, and
    /// <c>Process.Dispose</c> only closes streams that were never read that way. Close the underlying
    /// pipe streams first when a read is still pending (so <see cref="StreamReader"/> buffer state is not
    /// mutated concurrently with an active line read), await pump completion, and then dispose the readers.
    /// https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs#L893-L915
    /// </remarks>
    private async Task StopOutputReadersAsync(Process process)
    {
        lock (_outputCallbackGate)
        {
            _acceptOutputCallbacks = false;
        }
        _outputReadCancellation.Cancel();

        if (!_outputDrained.IsCompleted)
        {
            if (process.StartInfo.RedirectStandardOutput)
            {
                CloseOutputResource(() => process.StandardOutput, disposeReader: false);
            }
            if (process.StartInfo.RedirectStandardError)
            {
                CloseOutputResource(() => process.StandardError, disposeReader: false);
            }

            try
            {
                // Pending reads observe cancellation or the closed pipe. A synchronous Windows pipe read
                // need not, so bound the wait. No new callbacks can be admitted.
                await _outputDrained.WaitAsync(_options.TerminationTimeout, _options.TimeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException) when (Volatile.Read(ref _activeCallbackCount) != 0)
            {
                _logger.LogWarning("{FileName}({ProcessId}) output callback did not finish within {Timeout} during disposal", FileName, _processId, _options.TerminationTimeout);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "{FileName}({ProcessId}) output readers stopped during disposal", FileName, _processId);
            }
        }

        if (_outputDrained.IsCompleted)
        {
            if (process.StartInfo.RedirectStandardOutput)
            {
                CloseOutputResource(() => process.StandardOutput, disposeReader: true);
            }
            if (process.StartInfo.RedirectStandardError)
            {
                CloseOutputResource(() => process.StandardError, disposeReader: true);
            }
        }

        void CloseOutputResource(Func<StreamReader> getReader, bool disposeReader)
        {
            try
            {
                var reader = getReader();
                if (disposeReader)
                {
                    reader.Dispose();
                }
                else
                {
                    reader.BaseStream.Dispose();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Closing a pipe with a read in flight can report that read's state.
                _logger.LogDebug(ex, "{FileName}({ProcessId}) failed to close an output reader during disposal", FileName, _processId);
            }
        }
    }

    private void DeleteCompletionDirectory()
    {
        lock (_lifecycleLock)
        {
            if (_completionDirectory is null)
            {
                return;
            }
            // Preserve a report written before teardown for observers that resume after deletion.
            // A supervisor killed mid-write can leave a partial report; it never becomes the status.
            if (_reportedExitCode is null && File.Exists(_completionPath)
                && int.TryParse(File.ReadAllText(_completionPath), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode))
            {
                _reportedExitCode = exitCode;
            }
            _completionDirectory.Delete(recursive: true);
            _completionDirectory = null;
        }
    }

    private void OnOutputLine(string line)
    {
        RecordActivity();
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("{FileName}({ProcessId}) stdout: {Line}", FileName, _processId, line);
        }
        InvokeLineCallback(_options.StandardOutputCallback, line);
    }

    private void OnErrorLine(string line)
    {
        RecordActivity();
        if (!_isSupervisor || !ProcessSupervisorLogger.TryForward(line, _logger))
        {
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("{FileName}({ProcessId}) stderr: {Line}", FileName, _processId, line);
            }
            InvokeLineCallback(_options.StandardErrorCallback, line);
        }
    }

    private void InvokeLineCallback(Action<string>? callback, string line)
    {
        if (callback is null || !TryBeginCallback())
        {
            return;
        }
        try
        {
            callback(line);
        }
        finally
        {
            EndCallback();
        }
    }

    private TimeSpan CanceledOutputDrainIdleTimeout => _options.CanceledOutputDrainIdleTimeout ?? _options.OutputDrainIdleTimeout;

    private async Task DrainOutputAsync(TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        var drained = _outputDrained;
        var drainStarted = _options.TimeProvider.GetTimestamp();

        while (true)
        {
            if (drained.IsCompleted)
            {
                try
                {
                    await drained.ConfigureAwait(false);
                    _logger.LogDebug("{FileName}({ProcessId}) output drained", FileName, _processId);
                }
                catch (OperationCanceledException) when (_outputReadToken.IsCancellationRequested)
                {
                    // Disposal stopped the output pump before EOF.
                }
                catch (Exception ex)
                {
                    // Capture and callback failures do not invalidate the process exit code.
                    _logger.LogWarning(ex, "{FileName}({ProcessId}) stdout/stderr capture failed while draining after exit", FileName, _processId);
                }

                return;
            }

            if (idleTimeout == TimeSpan.Zero)
            {
                // The caller discards output after cancellation, so do not wait for a callback in progress either.
                _logger.LogDebug("{FileName}({ProcessId}) skipping output drain after cancellation", FileName, _processId);
                return;
            }

            // Descendants can inherit the pipes and keep writing after the root exits. Bound the
            // total drain as well as inactivity so continuous output cannot delay failure reporting
            // or disposal indefinitely. The reader keeps running until disposal releases the pipes.
            if (_options.TimeProvider.GetElapsedTime(drainStarted) >= s_outputDrainTimeout)
            {
                _logger.LogWarning("{FileName}({ProcessId}) stdout/stderr did not drain within total timeout {Timeout} after exit",
                    FileName, _processId, s_outputDrainTimeout);
                return;
            }

            // A callback still processing output is activity, not an idle pipe.
            if (Volatile.Read(ref _activeCallbackCount) == 0 &&
                _options.TimeProvider.GetElapsedTime(Interlocked.Read(ref _lastActivityTimestamp)) >= idleTimeout)
            {
                _logger.LogWarning("{FileName}({ProcessId}) stdout/stderr did not drain within idle timeout {Timeout} after exit",
                    FileName, _processId, idleTimeout);
                return;
            }

            try
            {
                // Completion wakes the waiter immediately, including when a test clock is frozen.
                await drained.WaitAsync(s_drainPollInterval, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Recheck both budgets; a completed reader's failure is observed above.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (drained.IsCompleted)
            {
                // Observe and log the reader failure on the next iteration.
            }
        }
    }

    private void RecordActivity() => Interlocked.Exchange(ref _lastActivityTimestamp, _options.TimeProvider.GetTimestamp());

    private bool TryBeginCallback()
    {
        // Logging happens before admission: a blocked logger must not admit a callback after teardown.
        lock (_outputCallbackGate)
        {
            if (!_acceptOutputCallbacks)
            {
                return false;
            }
            Interlocked.Increment(ref _activeCallbackCount);
            return true;
        }
    }

    private void EndCallback()
    {
        // Record activity before leaving so the idle budget restarts from the callback's return.
        RecordActivity();
        Interlocked.Decrement(ref _activeCallbackCount);
    }

    private async IAsyncEnumerable<OutputLine> ReadAllLinesAsync(
        StreamReader? standardOutput,
        StreamReader? standardError,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // .NET 10 and custom capture modes need their own pump. Merging the pipes keeps
        // callbacks serialized without risking a deadlock on a full pipe.
        var lines = Channel.CreateBounded<OutputLine>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false
        });
        using var readersCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var readers = CompleteAsync();
        try
        {
            await foreach (var line in lines.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return line;
            }
            await readers.ConfigureAwait(false);
        }
        finally
        {
            readersCancellation.Cancel();
            // Wait for in-flight pipe reads to return before this pump completes, as .NET 11's
            // Process.ReadAllLinesAsync does. A Windows pipe read is cancelled asynchronously and keeps
            // the handle open until it returns, so completing earlier would let disposal return while
            // a descendant can still write into the pipe. CompleteAsync never faults, and
            // StopOutputReadersAsync bounds this wait for a read that ignores cancellation.
            await readers.ConfigureAwait(false);
        }

        async Task CompleteAsync()
        {
            try
            {
                await Task.WhenAll(
                    standardOutput is null ? Task.CompletedTask : ReadAsync(standardOutput, false),
                    standardError is null
                        ? Task.CompletedTask
                        : _options.DiscardStandardError
                            ? standardError.BaseStream.CopyToAsync(Stream.Null, readersCancellation.Token)
                            : ReadAsync(standardError, true)).ConfigureAwait(false);
                lines.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                // Completion propagates read failures to the single consumer; this task never faults
                // unobserved when disposal interrupts an enumerator blocked on inherited pipes.
                lines.Writer.TryComplete(ex);
            }
        }

        async Task ReadAsync(StreamReader reader, bool standardError)
        {
            if (!standardError && _options.StandardOutputCharacterLimit is int limit)
            {
                foreach (var line in await ReadLimitedLinesAsync(reader, limit, readersCancellation.Token).ConfigureAwait(false))
                {
                    await lines.Writer.WriteAsync(new OutputLine(line, false), readersCancellation.Token).ConfigureAwait(false);
                }
                return;
            }

            while (await reader.ReadLineAsync(readersCancellation.Token).ConfigureAwait(false) is { } line)
            {
                await lines.Writer.WriteAsync(new OutputLine(line, standardError), readersCancellation.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads a stream to EOF and splits it into lines only if its decoded length fits the limit.
    /// </summary>
    /// <remarks>
    /// Reading chunks avoids allocating any line before the limit is known to hold. Draining continues
    /// after an overflow so the child can exit, but no prefix is returned that might look like a
    /// complete result; the thrown exception faults the drain so HasDrainedOutput reports it.
    /// </remarks>
    private async Task<List<string>> ReadLimitedLinesAsync(StreamReader reader, int limit, CancellationToken cancellationToken)
    {
        var buffer = new char[Math.Min(1024, limit)];
        var captured = new StringBuilder(capacity: buffer.Length, maxCapacity: limit);
        var overflow = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is var count && count > 0)
        {
            RecordActivity();
            if (count > limit - captured.Length)
            {
                overflow = true;
            }
            if (!overflow)
            {
                captured.Append(buffer, 0, count);
            }
        }

        if (overflow)
        {
            throw new InvalidDataException($"Standard output exceeded {limit} characters.");
        }

        var result = new List<string>();
        using var boundedOutput = new StringReader(captured.ToString());
        while (boundedOutput.ReadLine() is { } line)
        {
            result.Add(line);
        }

        return result;
    }

    private readonly record struct OutputLine(string Content, bool StandardError);
}
