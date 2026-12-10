// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using Aspire.Cli.Interaction;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Diagnostics;

/// <summary>
/// A logger provider that writes all log messages to a file on disk.
/// This provider captures logs at all levels (Trace through Critical) for diagnostics,
/// independent of console verbosity settings.
/// On Unix, log files are restricted to the current user, including reused files.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const int MaxQueuedMessages = 1024;

    private string _logFilePath;
    private string? _logsDirectory;
    private IStartupErrorWriter? _errorWriter;
    private StreamWriter? _writer;
    private Channel<string>? _channel;
    private Task? _writerTask;
    private readonly object _startupLock = new();
    private volatile List<string>? _startupMessages;
    private int _droppedStartupMessages;

    // True only when this instance created a new automatic log file. Only that file may be deleted by
    // DeleteLogFileIfDiscardable; custom --log-file targets and files this instance did not create are never deleted.
    private bool _ownsAutomaticLogFile;
    private bool _disposed;
    private bool _writerClosed;

    // Set once anything worth keeping is recorded. It is never cleared.
    private volatile bool _retainLogFile;
    private CancellationToken? _discardUnlessCanceled;

    private FileLoggerProvider(string logFilePath)
    {
        _logFilePath = logFilePath;
    }

    // Completion builds the command model but must not create a log file for every Tab press.
    internal static FileLoggerProvider CreateDisabled(string logFilePath) => new(logFilePath);

    // The command tree is built with DI and can log before the parser has selected a safe destination.
    internal static FileLoggerProvider CreateDeferred(string defaultLogFilePath) => new(defaultLogFilePath) { _startupMessages = [] };

    /// <summary>
    /// Gets the path to the log file.
    /// </summary>
    public string LogFilePath => _logFilePath;

    internal bool CanWrite => !_disposed && _writerTask is { IsCompleted: false };
    internal bool IsAutomaticLogFile { get; private set; }
    internal bool OwnsAutomaticLogFile => _ownsAutomaticLogFile;

    // Set after parsing and before starting hosted services. This describes eligibility, not the
    // final outcome: failed or cancelled commands still keep their logs.
    internal bool MayDiscardLogOnSuccess { get; set; }

    /// <summary>
    /// Creates a new FileLoggerProvider that writes to the specified directory.
    /// </summary>
    /// <param name="logsDirectory">The directory where log files will be written.</param>
    /// <param name="timeProvider">The time provider for timestamp generation.</param>
    /// <param name="errorWriter">Error writer for startup error messages.</param>
    public FileLoggerProvider(string logsDirectory, TimeProvider timeProvider, IStartupErrorWriter errorWriter)
        : this(AutomaticLogFiles.GenerateLogFilePath(logsDirectory, timeProvider), logsDirectory, errorWriter, isAutomaticLog: true)
    {
    }

    /// <summary>
    /// Creates a new FileLoggerProvider with a specific log file path.
    /// </summary>
    /// <param name="logFilePath">The full path to the log file.</param>
    /// <param name="errorWriter">Error writer for startup error messages.</param>
    internal FileLoggerProvider(string logFilePath, IStartupErrorWriter errorWriter)
        : this(logFilePath, logsDirectory: null, errorWriter, isAutomaticLog: false)
    {
    }

    /// <summary>
    /// Creates a file logger. When its parent is the dedicated logs directory, repairs the directory's permissions.
    /// </summary>
    internal FileLoggerProvider(string logFilePath, string? logsDirectory, IStartupErrorWriter errorWriter, bool isAutomaticLog)
        : this(logFilePath)
    {
        OpenWriter(logFilePath, logsDirectory, errorWriter, isAutomaticLog);
    }

    internal void StartWriting(string logFilePath, string logsDirectory, IStartupErrorWriter errorWriter, bool isAutomaticLog)
    {
        lock (_startupLock)
        {
            if (_startupMessages is not { } messages || _disposed)
            {
                throw new InvalidOperationException("The CLI log destination can only be set once, during startup.");
            }

            OpenWriter(logFilePath, logsDirectory, errorWriter, isAutomaticLog);
            foreach (var message in messages)
            {
                EnqueueLog(message);
            }

            if (_droppedStartupMessages > 0)
            {
                EnqueueLog($"Startup log buffer was full; {_droppedStartupMessages} messages were dropped.");
            }

            // Publish the writer only after buffered messages have been queued in order.
            _startupMessages = null;
        }
    }

    private void OpenWriter(string logFilePath, string? logsDirectory, IStartupErrorWriter errorWriter, bool isAutomaticLog)
    {
        _logFilePath = logFilePath;
        _logsDirectory = logsDirectory;
        _errorWriter = errorWriter;
        IsAutomaticLogFile = isAutomaticLog;

        try
        {
            var directory = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                // Repair Aspire's dedicated log directory, but do not chmod arbitrary existing
                // parents selected by --log-file (which could be the user's working directory).
                if (logsDirectory is not null && Path.GetRelativePath(logsDirectory, directory) == ".")
                {
                    DirectoryHelper.CreateWithOwnerOnlyPermissions(directory);
                }
                else if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(directory);
                }
                else
                {
                    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            _writer = CreateWriter(logFilePath, _logsDirectory, isAutomaticLog);
            _ownsAutomaticLogFile = isAutomaticLog;

            _channel = CreateChannel();
            _writerTask = Task.Run(ProcessLogQueueAsync);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteWarning(errorWriter, logFilePath, ex.Message);
            _writer = null;
            _channel = null;
        }
    }

    private static StreamWriter CreateWriter(string logFilePath, string? logsDirectory, bool isAutomaticLog)
    {
        var options = new FileStreamOptions
        {
            Mode = isAutomaticLog ? FileMode.CreateNew : OperatingSystem.IsWindows() ? FileMode.Create : FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.Read
        };
        if (!OperatingSystem.IsWindows())
        {
            // Restrict access at creation so no log contents are ever written with broader permissions.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(logFilePath, options);
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                // UnixCreateMode does not change existing files. Harden the opened file before
                // truncating or writing, using its handle to avoid a path-replacement race.
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                stream.SetLength(0);
            }

            if (isAutomaticLog && logsDirectory is not null)
            {
                AutomaticLogFiles.ClearCompletionMarker(logsDirectory, logFilePath);
            }

            var writer = new StreamWriter(stream, Encoding.UTF8)
            {
                AutoFlush = true
            };
            return writer;
        }
        catch
        {
            // CreateNew succeeded above, so an automatic log file at this path is one this call created.
            if (isAutomaticLog)
            {
                DisposeAndDeleteCreatedLogFile(stream, logFilePath);
            }
            else
            {
                stream.Dispose();
            }

            throw;
        }
    }

    // Remove failed setup files promptly rather than leaving them unmarked until the one-week cutoff.
    private static void DisposeAndDeleteCreatedLogFile(FileStream stream, string logFilePath)
    {
        try
        {
            // Disposing flushes buffered bytes and can fail again, but FileStream still closes the handle.
            // Windows cannot delete the file while that handle is open, because it was opened without
            // FileShare.Delete.
            stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignored so the caller rethrows the original setup error.
        }

        try
        {
            File.Delete(logFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort. The caller still reports the original setup error.
        }
    }

    private static Channel<string> CreateChannel() =>
        Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedMessages)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    private static void WriteWarning(IStartupErrorWriter errorWriter, string path, string message)
    {
        errorWriter.WriteMarkup($"Could not create log file at [blue]{path.EscapeMarkup()}[/]: {message.EscapeMarkup()}", KnownEmojis.PoliceCarLight);
    }

    private async Task ProcessLogQueueAsync()
    {
        if (_channel is null || _writer is null)
        {
            return;
        }

        try
        {
            await foreach (var message in _channel.Reader.ReadAllAsync())
            {
                await _writer.WriteLineAsync(message).ConfigureAwait(false);
            }
        }
        catch (ChannelClosedException)
        {
            // Expected when channel is completed during disposal
        }
        catch (ObjectDisposedException)
        {
            // Writer was disposed while writing - expected during shutdown
        }
        finally
        {
            // Unblock producers if the file writer exits before the queue drains. Dispose observes the writer failure.
            _channel.Writer.TryComplete();
        }
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new FileLogger(this, categoryName);
    }

    internal void WriteLog(string message)
    {
        if (_startupMessages is not null)
        {
            lock (_startupLock)
            {
                if (_startupMessages is { } messages)
                {
                    if (messages.Count < MaxQueuedMessages)
                    {
                        messages.Add(message);
                    }
                    else
                    {
                        _droppedStartupMessages++;
                    }

                    return;
                }
            }
        }

        EnqueueLog(message);
    }

    private void EnqueueLog(string message)
    {
        if (_channel is null || _disposed)
        {
            return;
        }

        // Try to write to the channel - this will succeed as long as there's space
        // and the channel hasn't been completed yet
        if (_channel.Writer.TryWrite(message))
        {
            return;
        }

        // TryWrite failed - either channel is full (need backpressure) or completed (disposal)
        if (_disposed)
        {
            return;
        }

        // Try async write which will wait for space or throw if completed
        try
        {
            // WaitToWriteAsync returns false if the channel is completed
            // This is cheaper than catching ChannelClosedException from WriteAsync
            if (!_channel.Writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
            {
                return;
            }

            // Space is available, write the message
            _channel.Writer.TryWrite(message);
        }
        catch (ChannelClosedException)
        {
            // Channel was completed between WaitToWriteAsync and TryWrite - rare race
        }
    }

    internal void WriteLog(DateTimeOffset timestamp, LogLevel level, string category, string message, Exception? exception = null)
    {
        // Best-effort operations often log handled exceptions at Debug, so an exception at any level
        // is kept along with warnings and errors.
        if ((level >= LogLevel.Warning && level != LogLevel.None) || exception is not null)
        {
            _retainLogFile = true;
        }

        var ts = timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var lvl = GetLogLevelString(level);

        var logMessage = exception is not null
            ? $"[{ts}] [{lvl}] [{category}] {message}{Environment.NewLine}{exception}"
            : $"[{ts}] [{lvl}] [{category}] {message}";

        WriteLog(logMessage);
    }

    internal static string GetLogLevelString(LogLevel logLevel) => CliLogFormat.GetFileLevelToken(logLevel);

    internal static string GetShortCategoryName(string categoryName)
    {
        return CliLogFormat.GetShortCategoryName(categoryName);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _startupMessages = null;

        // Complete the channel to signal the writer task to finish
        // Any messages already in the channel will be drained by the writer task
        _channel?.Writer.TryComplete();

        Exception? writerTaskException = null;
        try
        {
            _writerTask?.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            writerTaskException = ex;
        }

        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (writerTaskException is not null)
        {
            throw new AggregateException(writerTaskException, ex);
        }
        finally
        {
            _writerClosed = true;
        }

        if (writerTaskException is not null)
        {
            ExceptionDispatchInfo.Throw(writerTaskException);
        }
    }

    /// <summary>
    /// Closes the log file, then either deletes it if discardable or writes its completion marker.
    /// </summary>
    /// <remarks>
    /// Call this only after every teardown step that could fail has finished, such as host and logger
    /// factory disposal. Deciding this late means warnings, cancellation such as a Ctrl+C during
    /// shutdown, and <see cref="RetainLogFile"/> calls made for a failed teardown still keep the log.
    /// Disposing the provider alone never deletes the file.
    /// </remarks>
    internal bool DeleteLogFileIfDiscardable()
    {
        Dispose();

        if (!_ownsAutomaticLogFile || !_writerClosed)
        {
            return false;
        }

        if (_discardUnlessCanceled is { IsCancellationRequested: false } && !_retainLogFile)
        {
            try
            {
                File.Delete(_logFilePath);
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A completion marker makes a log whose discard failed immediately eligible for pruning
                // instead of waiting for the unmarked-log age cutoff.
                _errorWriter?.WriteLine($"Could not discard CLI log file '{_logFilePath}': {ex.Message}");
            }
        }

        if (_logsDirectory is not null)
        {
            try
            {
                AutomaticLogFiles.WriteCompletionMarker(_logsDirectory, _logFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unmarked log remains eligible after the one-week cutoff.
                _errorWriter?.WriteLine($"Could not write CLI log retention marker: {ex.Message}");
            }
        }

        return true;
    }

    /// <summary>
    /// Marks the automatic log file for deletion by <see cref="DeleteLogFileIfDiscardable"/> unless it is
    /// retained or cancellation was requested.
    /// </summary>
    /// <param name="cancellationToken">The run's cancellation token. It is checked when the deletion is
    /// attempted, so cancellation that arrives during shutdown keeps the log.</param>
    /// <remarks>
    /// Tools such as the VS Code extension run one-shot query commands like <c>aspire ps</c> repeatedly.
    /// Their logs are still written as the command runs, so a hang, crash, or kill leaves a log behind.
    /// Only a clean run's log is discarded. The log is retained when a warning, error, or exception is
    /// logged, or when <see cref="RetainLogFile"/> is called. Has no effect on a custom <c>--log-file</c>
    /// or on a file this provider did not create.
    /// </remarks>
    internal void MarkLogFileDiscardableUnlessRetained(CancellationToken cancellationToken)
    {
        _discardUnlessCanceled = cancellationToken;
    }

    /// <summary>
    /// Keeps the log file even if it is later marked for discard, for runs that show or record something
    /// worth diagnosing without logging a warning, such as displaying an error or stopping processes.
    /// </summary>
    internal void RetainLogFile()
    {
        _retainLogFile = true;
    }
}

/// <summary>
/// A logger that writes to a file via the FileLoggerProvider.
/// </summary>
internal sealed class FileLogger(FileLoggerProvider provider, string categoryName) : ILogger
{
    // Suppress Microsoft.Hosting.Lifetime logs - these are CLI host lifecycle noise
    private static readonly string[] s_suppressedCategories = ["Microsoft.Hosting.Lifetime"];

    // Always enabled for file logging, except suppressed categories
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && !s_suppressedCategories.Contains(categoryName);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var message = formatter(state, exception);
        if (string.IsNullOrEmpty(message) && exception is null)
        {
            return;
        }

        var shortCategory = FileLoggerProvider.GetShortCategoryName(categoryName);
        provider.WriteLog(DateTimeOffset.UtcNow, logLevel, shortCategory, message, exception);
    }
}
