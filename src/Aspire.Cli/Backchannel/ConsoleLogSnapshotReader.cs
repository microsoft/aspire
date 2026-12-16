// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared.ConsoleLogs;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Reads the first or last matching console log lines of one or all resources, in log order.
/// </summary>
/// <remarks>
/// The AppHost selects the lines when it can, so only those cross the backchannel. Otherwise the whole history is read
/// and the same selection is made here, so the result doesn't depend on which AppHost answers.
/// </remarks>
internal static class ConsoleLogSnapshotReader
{
    /// <summary>
    /// Reads a bounded console log snapshot. The returned lines are final: the search, the limit and the visibility of
    /// resources have been applied, and must not be applied again.
    /// </summary>
    /// <param name="connection">The AppHost connection.</param>
    /// <param name="resourceName">The resource to read, or <see langword="null"/> for all resources.</param>
    /// <param name="search">The text to search for, or <see langword="null"/> to match every line.</param>
    /// <param name="direction">The end of the log to take lines from.</param>
    /// <param name="limit">The maximum number of lines to return.</param>
    /// <param name="resourceLabels">
    /// The label to show for each replica, keyed by replica id; a replica missing from the map is shown by its id. When
    /// <see langword="null"/>, every line of a named resource is labeled with <paramref name="resourceName"/>.
    /// </param>
    /// <param name="isHidden">
    /// Returns whether a replica's lines are left out of an all-resource snapshot, or <see langword="null"/> to include
    /// hidden resources.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static async Task<ConsoleLogSnapshot> ReadAsync(
        IAppHostAuxiliaryBackchannel connection,
        string? resourceName,
        string? search,
        ConsoleLogSnapshotDirection direction,
        int limit,
        IReadOnlyDictionary<string, string>? resourceLabels,
        Func<string, bool>? isHidden,
        CancellationToken cancellationToken)
    {
        var logParser = new LogParser(ConsoleColor.Black);

        if (connection.SupportsConsoleLogSnapshotsV1)
        {
            var request = new GetConsoleLogsRequest
            {
                ResourceName = resourceName,
                Follow = false,
                Search = search,
                IncludeHidden = isHidden is null,
                Snapshot = new ConsoleLogSnapshotOptions
                {
                    Direction = direction,
                    Limit = limit,
                    // Labels only matter to the AppHost for matching the search.
                    ResourceLabels = string.IsNullOrEmpty(search) ? null : resourceLabels?.ToDictionary(StringComparers.ResourceName)
                }
            };

            var entries = new List<LogEntry>();
            int? totalMatchCount = null;
            await foreach (var batch in connection.GetConsoleLogBatchesAsync(request, cancellationToken).ConfigureAwait(false))
            {
                entries.AddRange(batch.Lines.Select(CreateEntry));
                totalMatchCount = batch.TotalMatchCount;
            }

            // Only a snapshot's last batch has the count, also when nothing matched. Without it the connection fell back
            // to an RPC that ignores Snapshot, so the lines aren't bounded and the search may already have removed lines
            // that the selection below needs. Read the history again without it.
            if (totalMatchCount is not null)
            {
                return new ConsoleLogSnapshot(entries, totalMatchCount.Value);
            }
        }

        // Don't send Search or Tail: an AppHost without the capability applies them in ways the selection can't recover from.
        //  - It matches Search as one substring, so "failed port" drops "failed to bind port".
        //  - Search also drops the timestamped line that an untimestamped match (such as a stack frame) continues, which
        //    the collector needs to place that match in the log.
        //  - Tail keeps the last lines in the order they are read, which is all in-memory lines and then the history from
        //    DCP, so the newest line can be among the ones it drops.
        var historyRequest = new GetConsoleLogsRequest
        {
            ResourceName = resourceName,
            Follow = false,
            IncludeHidden = isHidden is null
        };

        var fragments = SearchTextParser.ParseFragments(search);
        var collector = new ConsoleLogSnapshotCollector<LogEntry>(limit, fromHead: direction is ConsoleLogSnapshotDirection.Head);
        await foreach (var batch in connection.GetConsoleLogBatchesAsync(historyRequest, cancellationToken).ConfigureAwait(false))
        {
            foreach (var logLine in batch.Lines)
            {
                if (isHidden?.Invoke(logLine.ResourceName) == true)
                {
                    continue;
                }

                var entry = CreateEntry(logLine);

                // The collector keeps the arrival order of lines without timestamps. When the AppHost already sends lines
                // in order, a timestamp in a line is the application's own text, for example "2026-01-01T00:00:00Z done"
                // from an app that logs times in its own format, and must not move the line.
                var timestamp = connection.SendsConsoleLogsInOrder ? null : entry.Timestamp;
                collector.Add(logLine.ResourceName, timestamp, MatchesSearch(entry, fragments), entry);
            }
        }

        return new ConsoleLogSnapshot(collector.GetLines(), collector.MatchCount);

        LogEntry CreateEntry(ResourceLogLine logLine)
        {
            // Same rule as ConsoleLogSnapshotOptions.ResourceLabels, so both sides match the search against the same text.
            var label = resourceLabels is not null
                ? resourceLabels.GetValueOrDefault(logLine.ResourceName, logLine.ResourceName)
                : resourceName ?? logLine.ResourceName;
            return logParser.CreateLogEntry(logLine.Content, logLine.IsError, label);
        }
    }

    /// <summary>
    /// Returns whether every fragment of a search is found in a line's content or label.
    /// </summary>
    public static bool MatchesSearch(LogEntry entry, string[] fragments)
    {
        // Console logs have no structured attributes, so all search text is treated as free-text fragments. The content is
        // also matched without its ANSI control sequences, so a colored "Re\u001b[31mady" matches "Ready".
        return fragments.Length == 0 || SearchTextParser.MatchesAllFragments(
            fragments,
            (entry.RawContent ?? string.Empty, entry.GetStrippedRawContent() ?? string.Empty, entry.ResourcePrefix ?? string.Empty),
            static (state, fragment) =>
                state.Item1.Contains(fragment, StringComparisons.FullTextSearch) ||
                state.Item2.Contains(fragment, StringComparisons.FullTextSearch) ||
                state.Item3.Contains(fragment, StringComparisons.FullTextSearch));
    }
}

/// <summary>
/// The lines of a bounded console log snapshot, in log order.
/// </summary>
/// <param name="Entries">The selected lines.</param>
/// <param name="TotalMatchCount">The number of matching lines, including the ones the limit left out.</param>
internal sealed record ConsoleLogSnapshot(List<LogEntry> Entries, int TotalMatchCount);
