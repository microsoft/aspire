// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Aspire.Hosting.Dcp.Model;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Dcp;

/// <param name="Content">The normalized (display-ready) content of the log entry.</param>
/// <param name="IsErrorMessage">Whether the entry represents an error.</param>
/// <param name="Timestamp">The timestamp extracted from the log entry, if available.</param>
/// <param name="RawContent">
/// The content to use as the raw log line for export scenarios (e.g. log serialization). Populated only for DCP
/// system log entries, where it includes the timestamp prefix so that exported lines retain their timestamps.
/// For non-system entries, <see langword="null"/> indicates the caller should fall back to <see cref="Content"/>.
/// </param>
/// <param name="StreamType">The DCP log stream (for example <c>stdout</c> or <c>system</c>) the entry was read from, used to track per-stream ordering.</param>
internal readonly record struct ResourceLogEntry(string Content, bool IsErrorMessage, DateTime? Timestamp = null, string? RawContent = null, string? StreamType = null);

internal sealed class ResourceLogSource<TResource>(
    ILogger logger,
    IKubernetesService kubernetesService,
    TResource resource,
    bool follow) :
    IAsyncEnumerable<IReadOnlyList<ResourceLogEntry>>
    where TResource : CustomResource, IKubernetesStaticMetadata
{
    private const int LogChannelCapacity = 1024;
    private const int MaxLogBatchSize = 256;

    public async IAsyncEnumerator<IReadOnlyList<ResourceLogEntry>> GetAsyncEnumerator(CancellationToken cancellationToken)
    {
        if (follow && !cancellationToken.CanBeCanceled)
        {
            throw new ArgumentException("Cancellation token must be cancellable in order to prevent leaking resources when following logs.", nameof(cancellationToken));
        }

        // A consumer can stop enumerating without cancelling its token. Give the stream readers
        // their own token so disposal can also unblock writers waiting for space in the channel.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var streamToken = streamCts.Token;

        // DCP can replay a resource's entire history much faster than a client can read it.
        // Wait for space rather than dropping lines or buffering the entire history in the AppHost.
        var channel = Channel.CreateBounded<ResourceLogEntry>(new BoundedChannelOptions(LogChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        // DCP emits Cwd only at debug verbosity for process execution. IDE run-session requests do not
        // carry Spec.WorkingDirectory, so only supply the rendered value for the default/Process runner.
        IReadOnlyList<KeyValuePair<string, string?>>? systemLogFields = resource is Executable executable
            && executable.Spec.ExecutionType is null or "" or ExecutionType.Process
            && !string.IsNullOrEmpty(executable.Spec.WorkingDirectory)
            ? [new("WorkingDirectory", executable.Spec.WorkingDirectory)]
            : null;

        async Task StreamLogsAsync(Stream stream, string streamType, bool isError, bool parseDcpLogs)
        {
            try
            {
                await foreach (var rawLine in ReadLogLinesAsync(stream, streamToken).ConfigureAwait(false))
                {
                    var lineIsError = isError;
                    DateTime? timestamp = null;
                    string? rawContent = null;
                    string line;

                    // Attempt DCP parsing before CR normalization to avoid corrupting the
                    // tab-delimited structure (timestamp\tlevel\tcategory\tmessage) that
                    // NormalizeCarriageReturns would otherwise alter if \r appears in the payload.
                    if (parseDcpLogs && DcpLogParser.TryParseDcpLog(rawLine, out var parsedMessage, out _, out var isErrorLevel, out var dcpTimestamp))
                    {
                        // Normalize carriage returns in the message content only.
                        var normalizedMessage = NormalizeCarriageReturns(parsedMessage);
                        line = DcpLogParser.FormatSystemLog(normalizedMessage, systemLogFields);
                        lineIsError = isErrorLevel;
                        timestamp = dcpTimestamp?.UtcDateTime;
                        // Build raw content with the timestamp prefix so LogEntry.RawContent retains the timestamp for export.
                        rawContent = timestamp is not null ? $"{timestamp.Value:o} {line}" : line;
                    }
                    else
                    {
                        line = NormalizeCarriageReturns(rawLine);
                    }
                    await channel.Writer.WriteAsync(new ResourceLogEntry(line, lineIsError, timestamp, rawContent, StreamType: streamType), streamToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
                // Expected
            }
            catch (Exception ex)
            {
                // Only report the original failure. Other writers can observe the closed channel.
                if (channel.Writer.TryComplete(ex))
                {
                    logger.LogError(ex, "Unexpected error happened when capturing logs for {Kind} {Name}", resource.Kind, resource.Metadata.Name);
                }
            }
        }

        var streamTasks = new List<Task>();

        async Task StartStreamAsync(string streamType, bool isError = false, bool parseDcpLogs = false)
        {
            var stream = await kubernetesService.GetLogStreamAsync(resource, streamType, streamToken, follow: follow, timestamps: true).ConfigureAwait(false);
            // Once opened, the stream must reach the StreamReader's disposal path even if cancellation
            // races with scheduling the task or opening the next stream fails.
            streamTasks.Add(Task.Run(() => StreamLogsAsync(stream, streamType, isError, parseDcpLogs), CancellationToken.None));
        }

        try
        {
            await StartStreamAsync(Logs.StreamTypeStartupStdErr).ConfigureAwait(false);
            await StartStreamAsync(Logs.StreamTypeStartupStdOut).ConfigureAwait(false);

            // Terminal-backed Executables bridge stdout/stderr through the PTY instead of DCP log files.
            // DCP rejects those sources while keeping startup and system logs available.
            // https://github.com/microsoft/dcp/blob/main/internal/logs/stdiologs/stdio_log_streamer.go
            if (resource is not Executable { Spec.Terminal: not null })
            {
                await StartStreamAsync(Logs.StreamTypeStdOut).ConfigureAwait(false);
                await StartStreamAsync(Logs.StreamTypeStdErr, isError: true).ConfigureAwait(false);
            }

            await StartStreamAsync(Logs.StreamTypeSystem, parseDcpLogs: true).ConfigureAwait(false);

            // End the enumeration when all streams have been read to completion.
            async Task WaitForStreamsToCompleteAsync()
            {
                await Task.WhenAll(streamTasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                channel.Writer.TryComplete();
            }

            _ = WaitForStreamsToCompleteAsync();

            await foreach (var batch in channel.GetBatchesAsync(maxBatchSize: MaxLogBatchSize, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            await streamCts.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<string> ReadLogLinesAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var sr = new StreamReader(stream, leaveOpen: false);
        var sb = new StringBuilder();
        var buffer = new char[4096];

        while (true)
        {
            var read = await sr.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (sb.Length > 0)
                {
                    yield return sb.ToString();
                }

                yield break;
            }

            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r')
                    {
                        sb.Length--;
                    }

                    yield return sb.ToString();
                    sb.Clear();
                }
                else
                {
                    sb.Append(ch);
                }
            }
        }
    }

    private static string NormalizeCarriageReturns(string line)
    {
        if (!line.Contains('\r'))
        {
            return line;
        }

        if (TimestampParser.TryParseConsoleTimestamp(line, out var timestampParseResult))
        {
            var prefixLength = line.Length - timestampParseResult.Value.ModifiedText.Length;
            var prefix = line[..prefixLength];
            return prefix + GetTextAfterLastCarriageReturn(timestampParseResult.Value.ModifiedText);
        }

        return GetTextAfterLastCarriageReturn(line);
    }

    private static string GetTextAfterLastCarriageReturn(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var endIndex = text[^1] == '\r' ? text.Length - 1 : text.Length;
        if (endIndex == 0)
        {
            return string.Empty;
        }

        var carriageReturnIndex = text.LastIndexOf('\r', endIndex - 1);
        return carriageReturnIndex >= 0 ? text[(carriageReturnIndex + 1)..endIndex] : text[..endIndex];
    }
}
