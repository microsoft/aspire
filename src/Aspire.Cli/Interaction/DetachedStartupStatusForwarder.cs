// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Interaction;

/// <summary>
/// Tails the status file written by the detached <c>aspire start</c> child with
/// <see cref="DetachedStartupStatusWriter"/> and replays each status in the launcher's spinner.
/// </summary>
/// <remarks>
/// The child runs with an isolated console, so without this the launcher can only show a generic
/// "starting" message while the child restores packages, builds and launches the AppHost.
/// </remarks>
internal sealed class DetachedStartupStatusForwarder : IAsyncDisposable
{
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(100);

    private readonly Action<string> _updateStatus;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _pollTask;
    private long _position;
    private bool _stopped;

    /// <summary>
    /// Creates the forwarder and its temporary status file before the child starts, because
    /// the child only appends to an existing file.
    /// </summary>
    public DetachedStartupStatusForwarder(ITemporaryStorage temporaryStorage, Action<string> updateStatus, ILogger logger)
    {
        _updateStatus = updateStatus;
        _logger = logger;

        try
        {
            StatusFilePath = temporaryStorage.GetTempFileName();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the file the child has nowhere to write, so the launcher keeps its generic status.
            _stopped = true;
            _logger.LogDebug(ex, "Failed to create the temporary startup status file.");
        }
    }

    public string? StatusFilePath { get; }

    /// <summary>
    /// Starts polling the status file in the background.
    /// </summary>
    public void Start(TimeProvider timeProvider)
    {
        if (_stopped)
        {
            return;
        }

        _pollTask = PollAsync(timeProvider, _cts.Token);
    }

    /// <summary>
    /// Shows a launcher-owned status and stops forwarding, so a late status from the child cannot
    /// replace it.
    /// </summary>
    public void SetStatus(string status)
    {
        lock (_lock)
        {
            _stopped = true;
            _updateStatus(status);
        }
    }

    /// <summary>
    /// Forwards every complete status line appended since the previous call.
    /// </summary>
    internal void ForwardNewStatuses()
    {
        if (StatusFilePath is not { } path)
        {
            return;
        }

        byte[] buffer;
        int read;

        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length <= _position)
            {
                return;
            }

            stream.Seek(_position, SeekOrigin.Begin);
            buffer = new byte[stream.Length - _position];
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }

        // The child may be part way through an append, so only consume up to the last '\n'. The
        // remainder is read again on the next poll once its terminator has been written.
        var end = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(read - 1, 0), read);
        if (end < 0)
        {
            return;
        }

        _position += end + 1;

        var lines = Encoding.UTF8.GetString(buffer, 0, end).Split('\n');

        lock (_lock)
        {
            foreach (var line in lines)
            {
                if (_stopped)
                {
                    return;
                }

                if (line.Length > 0)
                {
                    _updateStatus(line);
                }
            }
        }
    }

    private async Task PollAsync(TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(s_pollInterval, timeProvider, cancellationToken).ConfigureAwait(false);

                try
                {
                    ForwardNewStatuses();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Failed to read startup status file {StatusFile}.", StatusFilePath);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            _stopped = true;
        }

        // Wait for the poll loop so no status is forwarded after the caller's spinner has ended.
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_pollTask is not null)
        {
            await _pollTask.ConfigureAwait(false);
        }

        _cts.Dispose();

        if (StatusFilePath is not { } path)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A child that is still running may hold the file open on platforms without delete-share
            // semantics. Aspire's temporary storage cleanup can remove it later.
            _logger.LogDebug(ex, "Failed to delete startup status file {StatusFile}.", path);
        }
    }
}
