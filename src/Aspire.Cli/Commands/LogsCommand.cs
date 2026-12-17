// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

/// <summary>
/// JSON output format for a log line.
/// </summary>
// `aspire logs --format json` and `aspire logs --format json --follow` use this shape;
// keep docs/specs/cli-output-formats.md in sync when changing it.
internal sealed class LogLineJson
{
    public required string ResourceName { get; init; }
    public string? Timestamp { get; init; }
    public required string Content { get; init; }
    public required bool IsError { get; init; }
}

/// <summary>
/// Wrapper for logs snapshot output.
/// </summary>
// `aspire logs --format json` uses this wrapper; keep docs/specs/cli-output-formats.md in sync when changing it.
internal sealed class LogsOutput
{
    public required LogLineJson[] Logs { get; init; }
}

[JsonSerializable(typeof(LogLineJson))]
[JsonSerializable(typeof(LogsOutput))]
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class LogsCommandJsonContext : JsonSerializerContext
{
    // Compact NDJSON for streaming (--follow)
    private static LogsCommandJsonContext? s_ndjson;

    public static LogsCommandJsonContext Ndjson => s_ndjson ??= new LogsCommandJsonContext(
        new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        });

    // Pretty-printed for snapshots
    private static LogsCommandJsonContext? s_snapshot;

    public static LogsCommandJsonContext Snapshot => s_snapshot ??= new LogsCommandJsonContext(
        new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true
        });
}

internal sealed class LogsCommand : BaseCommand
{
    internal override HelpGroup HelpGroup => HelpGroup.Monitoring;

    private readonly ICliHostEnvironment _hostEnvironment;
    private readonly AppHostConnectionResolver _connectionResolver;
    private readonly ILogger<LogsCommand> _logger;
    private readonly ILogger<ResourceSnapshotWatcher> _resourceSnapshotWatcherLogger;
    private readonly DashboardHistoryResolver _historyResolver;
    private readonly IHttpClientFactory _httpClientFactory;

    private static readonly Option<string?> s_runIdOption = TelemetryCommandHelpers.CreateRunIdOption();
    private static readonly Option<string?> s_dataDirectoryOption = TelemetryCommandHelpers.CreateDataDirectoryOption();

    private static readonly Argument<string?> s_resourceArgument = new("resource")
    {
        Description = LogsCommandStrings.ResourceArgumentDescription,
        Arity = ArgumentArity.ZeroOrOne
    };
    private static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);
    private static readonly Option<bool> s_followOption = new("--follow", "-f")
    {
        Description = LogsCommandStrings.FollowOptionDescription
    };
    private static readonly Option<OutputFormat> s_formatOption = new("--format")
    {
        Description = LogsCommandStrings.JsonOptionDescription
    };
    private static readonly Option<int?> s_tailOption = new("--tail", "-n")
    {
        Description = LogsCommandStrings.TailOptionDescription
    };
    private static readonly Option<int?> s_headOption = new("--head")
    {
        Description = LogsCommandStrings.HeadOptionDescription
    };
    private static readonly Option<bool> s_timestampsOption = new("--timestamps", "-t")
    {
        Description = LogsCommandStrings.TimestampsOptionDescription
    };
    private static readonly Option<bool> s_includeHiddenOption = new("--include-hidden")
    {
        Description = LogsCommandStrings.IncludeHiddenOptionDescription
    };
    private static readonly Option<string?> s_searchOption = new("--search")
    {
        Description = LogsCommandStrings.SearchOptionDescription
    };

    private readonly ResourceColorMap _resourceColorMap;

    public LogsCommand(
        AppHostConnectionResolver connectionResolver,
        ICliHostEnvironment hostEnvironment,
        ResourceColorMap resourceColorMap,
        ILogger<LogsCommand> logger,
        ILogger<ResourceSnapshotWatcher> resourceSnapshotWatcherLogger,
        DashboardHistoryResolver historyResolver,
        IHttpClientFactory httpClientFactory,
        CommonCommandServices services)
        : base("logs", LogsCommandStrings.HistoricalCaptureDescription, services)
    {
        _resourceColorMap = resourceColorMap;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
        _resourceSnapshotWatcherLogger = resourceSnapshotWatcherLogger;
        _connectionResolver = connectionResolver;
        _historyResolver = historyResolver;
        _httpClientFactory = httpClientFactory;

        Arguments.Add(s_resourceArgument);
        Options.Add(s_appHostOption);
        Options.Add(s_followOption);
        Options.Add(s_formatOption);
        Options.Add(s_tailOption);
        Options.Add(s_headOption);
        Options.Add(s_timestampsOption);
        Options.Add(s_includeHiddenOption);
        Options.Add(s_searchOption);
        Options.Add(s_runIdOption);
        Options.Add(s_dataDirectoryOption);
    }

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.StartDiagnosticActivity(Name);

        var resourceName = parseResult.GetValue(s_resourceArgument);
        var passedAppHostProjectFile = parseResult.GetValue(s_appHostOption);
        var follow = parseResult.GetValue(s_followOption);
        var format = parseResult.GetValue(s_formatOption);
        var tail = parseResult.GetValue(s_tailOption);
        var head = parseResult.GetValue(s_headOption);
        var timestamps = parseResult.GetValue(s_timestampsOption);
        var includeHidden = parseResult.GetValue(s_includeHiddenOption);
        var search = parseResult.GetValue(s_searchOption);
        var runId = parseResult.GetValue(s_runIdOption);
        var dataDirectory = parseResult.GetValue(s_dataDirectoryOption);
        if (TelemetryCommandHelpers.ValidateHistoryOptions(runId, follow, passedAppHostProjectFile, dashboardUrl: null, dataDirectory) is { } validationError)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, validationError);
        }

        // Validate --tail value
        if (tail.HasValue && tail.Value < 1)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, LogsCommandStrings.TailMustBePositive);
        }

        if (head.HasValue && head.Value < 1)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, LogsCommandStrings.HeadMustBePositive);
        }

        if (head.HasValue && tail.HasValue)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, LogsCommandStrings.HeadAndTailCannotBeCombined);
        }

        // --head returns the first lines of a finite snapshot. A follow stream has no fixed start to count from once
        // it starts showing new lines, so the combination is rejected rather than guessing what it should mean.
        if (head.HasValue && follow)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, LogsCommandStrings.HeadCannotBeCombinedWithFollow);
        }

        if (runId is not null)
        {
            await using var history = await TelemetryCommandHelpers.ResolveHistoryAsync(
                _historyResolver, _connectionResolver, InteractionService, _httpClientFactory, _logger,
                runId, dataDirectory, passedAppHostProjectFile, dashboardUrl: null, apiKey: null, ExecutionContext.WorkingDirectory.FullName, cancellationToken);
            if (history is null)
            {
                return CommandResult.Failure(CliExitCodes.DashboardFailure);
            }
            var api = new DashboardApiResult(true, null, history.BaseUrl, history.ApiToken, history.BaseUrl, 0);
            return await ExecuteDashboardSnapshotAsync(api, history.RunId, resourceName, format, head, tail, timestamps, includeHidden, search, cancellationToken);
        }

        await using var result = await _connectionResolver.ResolveConnectionAsync(
            passedAppHostProjectFile,
            SharedCommandStrings.ScanningForRunningAppHosts,
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.SelectAppHost, LogsCommandStrings.SelectAppHostAction),
            SharedCommandStrings.AppHostNotRunning,
            cancellationToken);

        if (!result.Success)
        {
            return CommandResult.FromExitCode(AppHostConnectionResultHandler.DisplayFailureAsInformation(result, InteractionService));
        }

        var connection = result.Connection!;
        var effectiveIncludeHidden = includeHidden || resourceName is not null;
        using var resourceWatcher = new ResourceSnapshotWatcher(connection, _resourceSnapshotWatcherLogger, effectiveIncludeHidden);
        try
        {
            await resourceWatcher.WaitForInitialLoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (BackchannelDisconnectHelpers.IsExpectedDisconnect(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppHostFollowDisconnectHelpers.LogAndWriteStatusMessage(InteractionService, _logger, ex, connection, "loading resources");
            return CommandResult.FromExitCode(follow ? CliExitCodes.Success : CliExitCodes.InvalidCommand);
        }

        // Pre-resolve colors for all resource names so that assignment is
        // deterministic regardless of which resources are displayed.
        var allSnapshots = resourceWatcher.GetAllResources();
        _resourceColorMap.ResolveAll(allSnapshots.Select(s => ResourceSnapshotMapper.GetResourceName(s, allSnapshots)));

        // Validate resource name exists (match by Name or DisplayName since users may pass either)
        if (resourceName is not null)
        {
            if (!ResourceSnapshotMapper.WhereMatchesResourceName(resourceWatcher.GetAllResources(), resourceName).Any())
            {
                return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, LogsCommandStrings.ResourceNotFound, resourceName));
            }
        }
        else
        {
            if (!resourceWatcher.GetResources().Any())
            {
                InteractionService.DisplayMessage(KnownEmojis.Information, LogsCommandStrings.NoResourcesFound);
                return CommandResult.Success();
            }
        }

        if (follow)
        {
            try
            {
                return CommandResult.FromExitCode(await ExecuteWatchAsync(connection, resourceWatcher, resourceName, format, tail, timestamps, search, cancellationToken));
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
            {
                return CommandResult.Success();
            }
            catch (Exception ex) when (BackchannelDisconnectHelpers.IsExpectedDisconnect(ex))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return CommandResult.Success();
                }

                // Stopping or restarting the AppHost can tear down the JSON-RPC stream while
                // logs --follow is active. Treat the lost stream as a normal end of stream
                // rather than surfacing it as an unexpected CLI failure. Emit the status
                // message on stderr so JSON output on stdout remains parseable.
                AppHostFollowDisconnectHelpers.WriteStatusMessage(InteractionService, connection);

                return CommandResult.Success();
            }
        }
        else
        {
            return CommandResult.FromExitCode(await ExecuteGetAsync(connection, resourceWatcher, resourceName, format, head, tail, timestamps, search, cancellationToken));
        }
    }

    private async Task<CommandResult> ExecuteDashboardSnapshotAsync(
        DashboardApiResult api, string? runId, string? resourceName, OutputFormat format,
        int? head, int? tail, bool timestamps, bool includeHidden, string? search, CancellationToken cancellationToken)
    {
        try
        {
            using var client = TelemetryCommandHelpers.CreateApiClient(_httpClientFactory, api.ApiToken!, runId);
            // Match the live CLI's uncapped snapshot instead of the Dashboard API's default tail.
            var output = await ConsoleLogSnapshotHelper.QueryAsync(client, api.BaseUrl!, resourceName, search, head ?? tail ?? int.MaxValue,
                includeHidden || resourceName is not null, fromStart: head is not null, cancellationToken);
            if (format == OutputFormat.Json)
            {
                var logs = new LogsOutput
                {
                    Logs = output.Logs.Select(log => new LogLineJson
                    {
                        ResourceName = log.ResourceName,
                        Timestamp = timestamps ? log.Timestamp : null,
                        Content = log.Content,
                        IsError = log.IsError
                    }).ToArray()
                };
                InteractionService.DisplayRawText(JsonSerializer.Serialize(logs, LogsCommandJsonContext.Snapshot.LogsOutput), ConsoleOutput.Standard);
            }
            else if (output.Logs.Length == 0)
            {
                InteractionService.DisplayMessage(KnownEmojis.Information, LogsCommandStrings.NoLogsFound);
            }
            else
            {
                _resourceColorMap.ResolveAll(output.Logs.Select(l => l.ResourceName));
                foreach (var log in output.Logs)
                {
                    OutputLogLine(ConsoleLogSnapshotHelper.ToLogEntry(log), format, timestamps);
                }
            }

            return CommandResult.Success();
        }
        catch (HttpRequestException ex)
        {
            var error = await TelemetryCommandHelpers.FormatTelemetryErrorAsync(ex, api.BaseUrl!, dashboardOnly: true,
                _httpClientFactory, _logger, cancellationToken);
            TelemetryCommandHelpers.DisplayTelemetryError(InteractionService, error);
            return CommandResult.Failure(CliExitCodes.DashboardFailure);
        }
    }

    private async Task<int> ExecuteGetAsync(
        IAppHostAuxiliaryBackchannel connection,
        ResourceSnapshotWatcher resourceWatcher,
        string? resourceName,
        OutputFormat format,
        int? head,
        int? tail,
        bool timestamps,
        string? search,
        CancellationToken cancellationToken)
    {
        IList<LogEntry> entries;
        try
        {
            entries = await InteractionService.ShowStatusAsync(
                LogsCommandStrings.GettingLogs,
                async () => await CollectLogsAsync(connection, resourceWatcher, resourceName, head, tail, search, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (BackchannelDisconnectHelpers.IsExpectedDisconnect(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppHostFollowDisconnectHelpers.LogAndWriteStatusMessage(InteractionService, _logger, ex, connection, "reading logs");
            return CliExitCodes.InvalidCommand;
        }

        // Output the logs
        if (format == OutputFormat.Json)
        {
            // Wrapped JSON for snapshot - single JSON object compatible with jq
            var logsOutput = new LogsOutput
            {
                Logs = entries.Select(entry => new LogLineJson
                {
                    ResourceName = entry.ResourcePrefix ?? string.Empty,
                    Timestamp = timestamps && entry.Timestamp.HasValue ? FormatTimestamp(entry.Timestamp.Value) : null,
                    Content = entry.Content ?? entry.RawContent ?? string.Empty,
                    IsError = entry.Type == LogEntryType.Error
                }).ToArray()
            };
            var json = JsonSerializer.Serialize(logsOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
            // Structured output always goes to stdout.
            InteractionService.DisplayRawText(json, ConsoleOutput.Standard);
        }
        else
        {
            if (entries.Count == 0)
            {
                InteractionService.DisplayMessage(KnownEmojis.Information, LogsCommandStrings.NoLogsFound);
            }
            else
            {
                foreach (var entry in entries)
                {
                    OutputLogLine(entry, format, timestamps);
                }
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteWatchAsync(
        IAppHostAuxiliaryBackchannel connection,
        ResourceSnapshotWatcher resourceWatcher,
        string? resourceName,
        OutputFormat format,
        int? tail,
        bool timestamps,
        string? search,
        CancellationToken cancellationToken)
    {
        var logParser = new LogParser(ConsoleColor.Black);
        var searchFragments = SearchTextParser.ParseFragments(search);

        // If tail is specified, show last N lines first before streaming
        if (tail.HasValue)
        {
            var entries = await InteractionService.ShowStatusAsync(
                LogsCommandStrings.GettingLogs,
                async () => await CollectLogsAsync(connection, resourceWatcher, resourceName, head: null, tail, search, cancellationToken).ConfigureAwait(false));

            foreach (var entry in entries)
            {
                OutputLogLine(entry, format, timestamps);
            }
        }

        // Now stream new logs
        var followRequest = new GetConsoleLogsRequest
        {
            ResourceName = resourceName,
            Follow = true,
            Search = search,
            IncludeHidden = resourceName is not null || resourceWatcher.IncludeHidden
        };

        await foreach (var logLine in GetConsoleLogLinesAsync(connection, followRequest, cancellationToken).ConfigureAwait(false))
        {
            // When streaming all resources, skip logs from hidden resources.
            // We filter by exclusion so that new resources appearing after the
            // initial snapshot are included by default.
            if (resourceName is null && !resourceWatcher.IncludeHidden && IsHiddenResource(resourceWatcher, logLine.ResourceName))
            {
                continue;
            }

            var entry = ParseLogLine(logLine, logParser, resourceWatcher.GetAllResources());

            // Apply full-text search filter on streamed log content
            if (!ConsoleLogSnapshotReader.MatchesSearch(entry, searchFragments))
            {
                continue;
            }

            OutputLogLine(entry, format, timestamps);
        }

        return CliExitCodes.Success;
    }

    /// <summary>
    /// Collects the existing log lines to show for a resource (or all resources if resourceName is null), in log order.
    /// The search, head and tail have been applied, and each line has its displayed resource name set on
    /// <see cref="LogEntry.ResourcePrefix"/>.
    /// </summary>
    private static async Task<IList<LogEntry>> CollectLogsAsync(
        IAppHostAuxiliaryBackchannel connection,
        ResourceSnapshotWatcher resourceWatcher,
        string? resourceName,
        int? head,
        int? tail,
        string? search,
        CancellationToken cancellationToken)
    {
        // Read the resource list once, so every line of this request is labeled from the same inventory.
        var allSnapshots = resourceWatcher.GetAllResources().ToList();
        var includeHidden = resourceName is not null || resourceWatcher.IncludeHidden;
        Func<string, bool>? isHidden = includeHidden ? null : name => IsHiddenResource(resourceWatcher, name);

        if ((head ?? tail) is { } limit)
        {
            var labels = new Dictionary<string, string>(StringComparers.ResourceName);
            foreach (var snapshot in allSnapshots)
            {
                labels.TryAdd(snapshot.Name, ResourceSnapshotMapper.GetResourceName(snapshot, allSnapshots));
            }

            var logSnapshot = await ConsoleLogSnapshotReader.ReadAsync(
                connection,
                resourceName,
                search,
                head is not null ? ConsoleLogSnapshotDirection.Head : ConsoleLogSnapshotDirection.Tail,
                limit,
                labels,
                isHidden,
                cancellationToken).ConfigureAwait(false);

            return logSnapshot.Entries;
        }

        // Nothing is bounded here, so let the AppHost drop lines that don't match to avoid sending them over JSON-RPC,
        // and filter again with the names shown here. Older AppHosts ignore Search.
        var request = new GetConsoleLogsRequest
        {
            ResourceName = resourceName,
            Follow = false,
            Search = search,
            IncludeHidden = includeHidden
        };

        var logParser = new LogParser(ConsoleColor.Black);
        var logEntries = new LogEntries(int.MaxValue) { BaseLineNumber = 1 };
        await foreach (var logLine in GetConsoleLogLinesAsync(connection, request, cancellationToken).ConfigureAwait(false))
        {
            if (isHidden?.Invoke(logLine.ResourceName) != true)
            {
                logEntries.InsertSorted(ParseLogLine(logLine, logParser, allSnapshots));
            }
        }

        var searchFragments = SearchTextParser.ParseFragments(search);
        return logEntries.GetEntries().Where(entry => ConsoleLogSnapshotReader.MatchesSearch(entry, searchFragments)).ToList();
    }

    private static bool IsHiddenResource(ResourceSnapshotWatcher resourceWatcher, string resourceName)
    {
        return resourceWatcher.GetResource(resourceName) is { } resource && ResourceSnapshotMapper.IsHiddenResource(resource);
    }

    private static async IAsyncEnumerable<ResourceLogLine> GetConsoleLogLinesAsync(
        IAppHostAuxiliaryBackchannel connection,
        GetConsoleLogsRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The batch RPC is capability-gated by the connection. Older AppHosts fall back through
        // the line-streaming/legacy RPC paths, while newer AppHosts can reduce JSON-RPC overhead
        // by sending many log lines per stream item.
        await foreach (var batch in connection.GetConsoleLogBatchesAsync(request, cancellationToken).ConfigureAwait(false))
        {
            foreach (var logLine in batch.Lines)
            {
                yield return logLine;
            }
        }
    }

    /// <summary>
    /// Parses a <see cref="ResourceLogLine"/> into a <see cref="LogEntry"/> with the resolved resource name
    /// set on <see cref="LogEntry.ResourcePrefix"/>.
    /// </summary>
    private static LogEntry ParseLogLine(ResourceLogLine logLine, LogParser logParser, IEnumerable<ResourceSnapshot> snapshots)
    {
        var resolvedName = ResolveResourceName(logLine.ResourceName, snapshots);
        return logParser.CreateLogEntry(logLine.Content, logLine.IsError, resolvedName);
    }

    private void OutputLogLine(LogEntry entry, OutputFormat format, bool timestamps)
    {
        var displayName = entry.ResourcePrefix ?? string.Empty;
        var content = entry.Content ?? entry.RawContent ?? string.Empty;
        var displayContent = _hostEnvironment.SupportsAnsi ? content : AnsiParser.StripControlSequences(content);
        var timestampPrefix = timestamps && entry.Timestamp.HasValue ? FormatTimestamp(entry.Timestamp.Value) + " " : string.Empty;

        if (format == OutputFormat.Json)
        {
            // NDJSON for streaming - compact, one object per line
            var logLineJson = new LogLineJson
            {
                ResourceName = displayName,
                Timestamp = timestamps && entry.Timestamp.HasValue ? FormatTimestamp(entry.Timestamp.Value) : null,
                Content = content,
                IsError = entry.Type == LogEntryType.Error
            };
            var output = JsonSerializer.Serialize(logLineJson, LogsCommandJsonContext.Ndjson.LogLineJson);
            // Structured output always goes to stdout.
            InteractionService.DisplayRawText(output, ConsoleOutput.Standard);
        }
        else
        {
            var color = _resourceColorMap.GetColor(displayName);
            var escapedContent = displayContent.EscapeMarkup();
            var dimTimestamp = timestampPrefix.Length > 0 ? $"[dim]{timestampPrefix.EscapeMarkup()}[/]" : string.Empty;
            InteractionService.DisplayMarkupLine($"{dimTimestamp}[{color}][[{displayName.EscapeMarkup()}]][/] {escapedContent}", expandEmoji: false);
        }
    }

    private static string FormatTimestamp(DateTime timestamp)
    {
        return timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffK", CultureInfo.InvariantCulture);
    }

    private static string ResolveResourceName(string resourceName, IEnumerable<ResourceSnapshot> snapshots)
    {
        var snapshot = snapshots.FirstOrDefault(s => string.Equals(s.Name, resourceName, StringComparisons.ResourceName));
        if (snapshot is not null)
        {
            return ResourceSnapshotMapper.GetResourceName(snapshot, snapshots);
        }
        return resourceName;
    }
}
