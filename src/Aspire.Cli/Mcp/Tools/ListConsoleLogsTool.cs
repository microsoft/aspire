// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Mcp.Tools;

/// <summary>
/// MCP tool for listing console logs for a resource.
/// Gets log data directly from the AppHost backchannel instead of forwarding to the dashboard.
/// </summary>
internal sealed class ListConsoleLogsTool(IAuxiliaryBackchannelMonitor auxiliaryBackchannelMonitor, ILogger<ListConsoleLogsTool> logger) : CliMcpTool
{
    internal const int DefaultLimit = 100;
    internal const string TailPosition = "tail";
    internal const string HeadPosition = "head";

    private static readonly string[] s_positions = [TailPosition, HeadPosition];

    private static readonly JsonElement s_inputSchema = JsonDocument.Parse(
        $$"""
        {
          "type": "object",
          "properties": {
            "resourceName": {
              "type": "string",
              "description": "The resource name."
            },
            "search": {
              "type": "string",
              "description": "Full-text search to filter log content."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": {{SharedAIHelpers.ConsoleLogsLimit}},
              "default": {{DefaultLimit}},
              "description": "Maximum number of log lines to return. Responses are also capped by size."
            },
            "from": {
              "type": "string",
              "enum": ["{{TailPosition}}", "{{HeadPosition}}"],
              "default": "{{TailPosition}}",
              "description": "'tail' returns the latest log lines. 'head' returns the first log lines, which usually explain why a resource failed to start."
            }
          },
          "required": ["resourceName"]
        }
        """).RootElement;

    public override string Name => KnownMcpTools.ListConsoleLogs;

    public override string Description => "List console logs for a resource. The console logs includes standard output from resources and resource commands. Known resource commands are 'start', 'stop' and 'restart' which are used to start and stop resources. Returns the latest log lines by default; use from, limit and search to choose which lines are returned. Don't print the full console logs in the response to the user. Console logs should be examined when determining why a resource isn't running.";

    public override JsonElement GetInputSchema()
    {
        return s_inputSchema;
    }

    public override async ValueTask<CallToolResult> CallToolAsync(CallToolContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments;

        var resourceName = McpToolHelpers.GetOptionalString(arguments, "resourceName");
        if (string.IsNullOrEmpty(resourceName))
        {
            throw new McpProtocolException("The resourceName parameter is required.", McpErrorCode.InvalidParams);
        }

        var search = McpToolHelpers.GetOptionalString(arguments, "search");
        var limit = McpToolHelpers.GetOptionalInt32(arguments, "limit", minimum: 1, maximum: SharedAIHelpers.ConsoleLogsLimit, defaultValue: DefaultLimit);
        var from = McpToolHelpers.GetOptionalChoice(arguments, "from", s_positions, defaultValue: TailPosition);

        var connection = await AppHostConnectionHelper.GetSelectedConnectionAsync(auxiliaryBackchannelMonitor, logger, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            logger.LogWarning("No Aspire AppHost is currently running");
            throw new McpProtocolException(McpErrorMessages.NoAppHostRunning, McpErrorCode.InternalError);
        }

        // Check if the resource is excluded from MCP before fetching logs.
        // This is the only check needed because the resource name is required for this tool.
        var excludedResult = await McpToolHelpers.CheckResourceExcludedAsync(connection, resourceName, cancellationToken).ConfigureAwait(false);
        if (excludedResult is not null)
        {
            return excludedResult;
        }

        try
        {
            var fromHead = from == HeadPosition;

            // AppHosts with console-log-snapshots.v1 pick the matching lines and count them, so only the returned
            // lines cross the backchannel. Older AppHosts can't bound the snapshot (they ignore Head), so the whole
            // history is streamed and the same selection is made here.
            var (orderedEntries, totalLogsCount) = connection.SupportsConsoleLogSnapshotsV1
                ? await GetSnapshotFromAppHostAsync(connection, resourceName, search, limit, fromHead, cancellationToken).ConfigureAwait(false)
                : await GetSnapshotFromLogStreamAsync(connection, resourceName, search, limit, fromHead, cancellationToken).ConfigureAwait(false);

            var (trimmedItems, limitMessage) = fromHead
                ? SharedAIHelpers.GetLimitFromStartWithSummary(
                    orderedEntries,
                    totalLogsCount,
                    limit,
                    SharedAIHelpers.CompactListTokenLength,
                    "console log",
                    "console logs",
                    SharedAIHelpers.SerializeLogEntry,
                    EstimateLineTokenCount)
                : SharedAIHelpers.GetLimitFromEndWithSummary(
                    orderedEntries,
                    totalLogsCount,
                    limit,
                    SharedAIHelpers.CompactListTokenLength,
                    "console log",
                    "console logs",
                    SharedAIHelpers.SerializeLogEntry,
                    EstimateLineTokenCount);

            var consoleLogsText = SharedAIHelpers.SerializeConsoleLogs(trimmedItems);

            var consoleLogsData = $"""
                {limitMessage}

                # CONSOLE LOGS

                ```plaintext
                {consoleLogsText.Trim()}
                ```
                """;

            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = consoleLogsData }]
            };
        }
        catch (Exception ex) when (ex is not McpProtocolException and not OperationCanceledException)
        {
            logger.LogError("Error retrieving console logs for resource '{ResourceName}'", resourceName);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"Error retrieving console logs for resource '{resourceName}'." }],
                IsError = true
            };
        }
    }

    private static async Task<(List<LogEntry> Entries, int TotalCount)> GetSnapshotFromAppHostAsync(
        IAppHostAuxiliaryBackchannel connection,
        string resourceName,
        string? search,
        int limit,
        bool fromHead,
        CancellationToken cancellationToken)
    {
        var request = new GetConsoleLogsRequest
        {
            ResourceName = resourceName,
            Follow = false,
            Search = search,
            // Every line is labeled with the requested name, as in GetSnapshotFromLogStreamAsync.
            SearchResourceName = resourceName,
            Head = fromHead ? limit : null,
            Tail = fromHead ? null : limit,
            IncludeHidden = true
        };

        var logParser = new LogParser(ConsoleColor.Black);
        var entries = new List<LogEntry>();
        int? totalCount = null;
        await foreach (var batch in connection.GetConsoleLogBatchesAsync(request, cancellationToken).ConfigureAwait(false))
        {
            foreach (var logLine in batch.Lines)
            {
                entries.Add(logParser.CreateLogEntry(logLine.Content, logLine.IsError, resourceName));
            }

            // The AppHost sets the count on its last batch.
            totalCount = batch.TotalMatchCount ?? totalCount;
        }

        return (entries, Math.Max(totalCount ?? 0, entries.Count));
    }

    private static async Task<(List<LogEntry> Entries, int TotalCount)> GetSnapshotFromLogStreamAsync(
        IAppHostAuxiliaryBackchannel connection,
        string resourceName,
        string? search,
        int limit,
        bool fromHead,
        CancellationToken cancellationToken)
    {
        // Read the whole stream so the summary can report how many other matching lines were not returned. The
        // collector orders replicas' lines by timestamp and keeps only limit lines; see ConsoleLogSnapshotCollector.
        var logParser = new LogParser(ConsoleColor.Black);
        var fragments = SearchTextParser.ParseFragments(search);
        var collector = new ConsoleLogSnapshotCollector<LogEntry>(limit, fromHead);
        await foreach (var logLine in connection.GetResourceLogsAsync(resourceName, follow: false, cancellationToken).ConfigureAwait(false))
        {
            var entry = logParser.CreateLogEntry(logLine.Content, logLine.IsError, resourceName);
            collector.Add(logLine.ResourceName, entry.Timestamp, Matches(entry, fragments), entry);
        }

        return (collector.GetLines(), collector.MatchCount);
    }

    // SharedAIHelpers.EstimateTokenCount rounds down and doesn't see the line terminator that SerializeConsoleLogs
    // appends, which loses up to four bytes per line. With up to ConsoleLogsLimit short lines that adds up: 2,000
    // eleven-byte lines are estimated at 4,000 tokens but take about 24 KB. Counting the terminator and rounding up
    // keeps the returned lines within four bytes per budgeted token.
    private static int EstimateLineTokenCount(string line)
    {
        return (Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length + 3) / 4;
    }

    // Console logs have no structured attributes, so all search text is treated as
    // free-text fragments matched against the log content and resource name. The content is also matched without its
    // ANSI control sequences, like the AppHost does, so a colored "Re\u001b[31mady" matches "Ready".
    private static bool Matches(LogEntry entry, string[] fragments)
    {
        return fragments.Length == 0 || SearchTextParser.MatchesAllFragments(
            fragments,
            (entry.RawContent ?? string.Empty, entry.GetStrippedRawContent() ?? string.Empty, entry.ResourcePrefix ?? string.Empty),
            static (state, fragment) =>
                state.Item1.Contains(fragment, StringComparisons.FullTextSearch) ||
                state.Item2.Contains(fragment, StringComparisons.FullTextSearch) ||
                state.Item3.Contains(fragment, StringComparisons.FullTextSearch));
    }
}
