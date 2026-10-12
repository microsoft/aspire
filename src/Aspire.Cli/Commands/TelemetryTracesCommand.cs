// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Commands;

/// <summary>
/// Command to view traces from the Dashboard telemetry API.
/// </summary>
internal sealed class TelemetryTracesCommand : BaseCommand
{
    private const int MaxSpanNameLength = 50;
    private const int MaxSingleLineTextLength = 200;

    private readonly AppHostConnectionResolver _connectionResolver;
    private readonly ILogger<TelemetryTracesCommand> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ResourceColorMap _resourceColorMap;
    private readonly TimeProvider _timeProvider;
    private readonly DashboardHistoryResolver _historyResolver;

    // Shared options from TelemetryCommandHelpers
    private static readonly Argument<string?> s_resourceArgument = TelemetryCommandHelpers.CreateResourceArgument();
    private static readonly OptionWithLegacy<FileInfo?> s_appHostOption = TelemetryCommandHelpers.CreateAppHostOption();
    private static readonly Option<OutputFormat> s_formatOption = TelemetryCommandHelpers.CreateFormatOption();
    private static readonly Option<int?> s_limitOption = TelemetryCommandHelpers.CreateLimitOption();
    private static readonly Option<string?> s_traceIdOption = TelemetryCommandHelpers.CreateTraceIdOption("--trace-id", "-t");
    private static readonly Option<bool?> s_hasErrorOption = TelemetryCommandHelpers.CreateHasErrorOption();
    private static readonly Option<string?> s_dashboardUrlOption = TelemetryCommandHelpers.CreateDashboardUrlOption();
    private static readonly Option<string?> s_apiKeyOption = TelemetryCommandHelpers.CreateApiKeyOption();
    private static readonly Option<string?> s_searchOption = TelemetryCommandHelpers.CreateSearchOption();
    private static readonly Option<string?> s_runIdOption = TelemetryCommandHelpers.CreateRunIdOption();
    private static readonly Option<string?> s_dataDirectoryOption = TelemetryCommandHelpers.CreateDataDirectoryOption();

    // A separate option rather than a third --format value: --format picks text or JSON, and the summary view
    // is available in both.
    private static readonly Option<TracesView> s_viewOption = CreateViewOption();

    public TelemetryTracesCommand(
        AppHostConnectionResolver connectionResolver,
        IHttpClientFactory httpClientFactory,
        ResourceColorMap resourceColorMap,
        TimeProvider timeProvider,
        ILogger<TelemetryTracesCommand> logger,
        DashboardHistoryResolver historyResolver,
        CommonCommandServices services)
        : base("traces", TelemetryCommandStrings.TracesDescription, services)
    {
        _httpClientFactory = httpClientFactory;
        _resourceColorMap = resourceColorMap;
        _timeProvider = timeProvider;
        _logger = logger;
        _connectionResolver = connectionResolver;
        _historyResolver = historyResolver;

        Arguments.Add(s_resourceArgument);
        Options.Add(s_appHostOption);
        Options.Add(s_formatOption);
        Options.Add(s_limitOption);
        Options.Add(s_traceIdOption);
        Options.Add(s_hasErrorOption);
        Options.Add(s_dashboardUrlOption);
        Options.Add(s_apiKeyOption);
        Options.Add(s_searchOption);
        Options.Add(s_runIdOption);
        Options.Add(s_dataDirectoryOption);
        Options.Add(s_viewOption);
    }

    private static Option<TracesView> CreateViewOption()
    {
        var option = new Option<TracesView>("--view")
        {
            Description = TelemetryCommandStrings.TracesViewOptionDescription
        };
        // Native enum parsing also accepts numeric values, including undefined ones such as "2", which would
        // silently fall back to the full view. Accept only the view names.
        option.AcceptOnlyFromAmong(StringComparer.OrdinalIgnoreCase, Enum.GetNames<TracesView>());

        return option;
    }

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.StartDiagnosticActivity(Name);

        var resourceName = parseResult.GetValue(s_resourceArgument);
        var passedAppHostProjectFile = parseResult.GetValue(s_appHostOption);
        var format = parseResult.GetValue(s_formatOption);
        var limit = parseResult.GetValue(s_limitOption);
        var traceId = parseResult.GetValue(s_traceIdOption);
        var hasError = parseResult.GetValue(s_hasErrorOption);
        var dashboardUrl = parseResult.GetValue(s_dashboardUrlOption);
        var apiKey = parseResult.GetValue(s_apiKeyOption);
        var search = parseResult.GetValue(s_searchOption);
        var view = parseResult.GetValue(s_viewOption);
        var runId = parseResult.GetValue(s_runIdOption);
        var dataDirectory = parseResult.GetValue(s_dataDirectoryOption);
        if (TelemetryCommandHelpers.ValidateHistoryOptions(runId, false, passedAppHostProjectFile, dashboardUrl, dataDirectory) is { } validationError)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, validationError);
        }

        // Validate --limit value
        if (limit.HasValue && limit.Value < 1)
        {
            return CommandResult.Failure(CliExitCodes.InvalidCommand, TelemetryCommandStrings.LimitMustBePositive);
        }

        await using var history = runId is null ? null : await TelemetryCommandHelpers.ResolveHistoryAsync(
            _historyResolver, _connectionResolver, InteractionService, _httpClientFactory, _logger,
            runId, dataDirectory, passedAppHostProjectFile, dashboardUrl, apiKey, ExecutionContext.WorkingDirectory.FullName, cancellationToken);
        if (runId is not null && history is null)
        {
            return CommandResult.Failure(CliExitCodes.DashboardFailure);
        }
        await using var dashboardApi = history is not null
            ? new DashboardApiResult(true, null, history.BaseUrl, history.ApiToken, history.DisplayUrl, 0)
            : await TelemetryCommandHelpers.GetDashboardApiAsync(
            _connectionResolver, InteractionService, _httpClientFactory, _logger, passedAppHostProjectFile, dashboardUrl, apiKey, requireDashboard: true, cancellationToken);

        if (!dashboardApi.Success)
        {
            return CommandResult.FromExitCode(dashboardApi.ExitCode);
        }

        try
        {
            if (!string.IsNullOrEmpty(traceId))
            {
                return CommandResult.FromExitCode(await FetchSingleTraceAsync(dashboardApi.BaseUrl!, dashboardApi.ApiToken!, traceId, format, view, dashboardApi.DashboardUrl!, history?.RunId, cancellationToken));
            }
            else
            {
                return CommandResult.FromExitCode(await FetchTracesAsync(dashboardApi.BaseUrl!, dashboardApi.ApiToken!, resourceName, hasError, limit, format, view, dashboardApi.DashboardUrl!, search, history?.RunId, cancellationToken));
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Failed to fetch traces from Dashboard API");
            var errorInfo = await TelemetryCommandHelpers.FormatTelemetryErrorAsync(ex, dashboardApi.BaseUrl!, dashboardUrl is not null, _httpClientFactory, _logger, cancellationToken);
            TelemetryCommandHelpers.DisplayTelemetryError(InteractionService, errorInfo);
            return CommandResult.Failure(TelemetryCommandHelpers.GetTelemetryErrorExitCode(ex));
        }
        catch (TaskCanceledException ex) when (TelemetryCommandHelpers.IsHttpClientTimeout(ex, cancellationToken))
        {
            Telemetry.RecordError("Timed out fetching traces from Dashboard API", ex);
            TelemetryCommandHelpers.DisplayTelemetryError(InteractionService, TelemetryCommandHelpers.GetTimeoutError(dashboardApi.BaseUrl!));
            return CommandResult.Failure(CliExitCodes.DashboardFailure);
        }
    }

    private async Task<int> FetchSingleTraceAsync(
        string baseUrl,
        string apiToken,
        string traceId,
        OutputFormat format,
        TracesView view,
        string dashboardUrl,
        string? runId,
        CancellationToken cancellationToken)
    {
        using var client = TelemetryCommandHelpers.CreateApiClient(_httpClientFactory, apiToken, runId);

        // Fetch resources for name resolution
        var resources = await TelemetryCommandHelpers.GetAllResourcesAsync(client, baseUrl, cancellationToken).ConfigureAwait(false);
        var allOtlpResources = TelemetryCommandHelpers.ToOtlpResources(resources);

        // Pre-resolve colors so assignment is deterministic regardless of data order
        TelemetryCommandHelpers.ResolveResourceColors(_resourceColorMap, allOtlpResources);

        var url = DashboardUrls.TelemetryTraceDetailApiUrl(baseUrl, traceId);

        _logger.LogDebug(
            "Fetching trace {TraceId} from {Url}",
            traceId,
            McpToolHelpers.SanitizeDashboardRequestUrl(url));

        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.TraceNotFound, traceId));
            return CliExitCodes.InvalidCommand;
        }

        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (view == TracesView.Summary)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var trace = SharedAIHelpers.GetTracesFromOtlpData(apiResponse?.Data?.ResourceSpans).FirstOrDefault();
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allOtlpResources);
            if (format == OutputFormat.Json)
            {
                // Matches the full view, which prints the single trace as an object and "[]" when the trace has
                // no spans (the API returns 404 for an unknown trace, so that shouldn't happen).
                InteractionService.DisplayRawText(
                    trace is null ? "[]" : SharedAIHelpers.SerializeTraceSummaryToJson(trace, getResourceName, dashboardUrl),
                    ConsoleOutput.Standard);
            }
            else if (trace is null)
            {
                TelemetryCommandHelpers.DisplayNoData(InteractionService, "traces");
            }
            else
            {
                DisplayTraceSummaries([SharedAIHelpers.GetTraceSummary(trace, getResourceName)], dashboardUrl);
            }
        }
        else if (format == OutputFormat.Json)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var resourceSpans = apiResponse?.Data?.ResourceSpans;
            var traces = SharedAIHelpers.GetTracesFromOtlpData(resourceSpans);
            var trace = traces.FirstOrDefault();
            if (trace is null)
            {
                // Shouldn't happen since API would return 404 if trace not found.
                InteractionService.DisplayRawText("[]", ConsoleOutput.Standard);
            }
            else
            {
                Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allOtlpResources);
                InteractionService.DisplayRawText(SharedAIHelpers.SerializeTraceToJson(trace, getResourceName, dashboardUrl), ConsoleOutput.Standard);
            }
        }
        else
        {
            DisplayTraceDetails(json, traceId, allOtlpResources, dashboardUrl);
        }

        return CliExitCodes.Success;
    }

    private async Task<int> FetchTracesAsync(
        string baseUrl,
        string apiToken,
        string? resource,
        bool? hasError,
        int? limit,
        OutputFormat format,
        TracesView view,
        string dashboardUrl,
        string? search,
        string? runId,
        CancellationToken cancellationToken)
    {
        using var client = TelemetryCommandHelpers.CreateApiClient(_httpClientFactory, apiToken, runId);

        // Resolve resource name to specific instances (handles replicas)
        var resources = await TelemetryCommandHelpers.GetAllResourcesAsync(client, baseUrl, cancellationToken).ConfigureAwait(false);

        // If a resource was specified but not found, return error
        if (!TelemetryCommandHelpers.TryResolveResourceNames(resource, resources, out var resolvedResources))
        {
            InteractionService.DisplayError(runId is null ? $"Resource '{resource}' not found." :
                string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.HistoricalError, "resource_not_found"));
            return CliExitCodes.InvalidCommand;
        }

        var allOtlpResources = TelemetryCommandHelpers.ToOtlpResources(resources);

        // Pre-resolve colors so assignment is deterministic regardless of data order
        TelemetryCommandHelpers.ResolveResourceColors(_resourceColorMap, allOtlpResources);

        var url = DashboardUrls.TelemetryTracesApiUrl(baseUrl, resolvedResources, hasError: hasError, limit: limit, search: search);

        _logger.LogDebug(
            "Fetching traces from {Url}",
            McpToolHelpers.SanitizeDashboardRequestUrl(url));

        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (view == TracesView.Summary)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var resourceSpans = apiResponse?.Data?.ResourceSpans;
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allOtlpResources);
            if (format == OutputFormat.Json)
            {
                InteractionService.DisplayRawText(SharedAIHelpers.SerializeTraceSummariesToJson(resourceSpans, getResourceName, dashboardUrl), ConsoleOutput.Standard);
            }
            else
            {
                var summaries = SharedAIHelpers.GetTraceSummaries(resourceSpans, getResourceName);
                if (summaries.Count == 0)
                {
                    TelemetryCommandHelpers.DisplayNoData(InteractionService, "traces");
                }
                else
                {
                    DisplayTraceSummaries(summaries, dashboardUrl);
                    // Older dashboards can omit the total or count before the page is read.
                    var totalCount = Math.Max(apiResponse?.TotalCount ?? 0, summaries.Count);
                    InteractionService.DisplayMarkupLine($"[grey]Showing {summaries.Count} of {totalCount} traces[/]");
                }
            }
        }
        else if (format == OutputFormat.Json)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var resourceSpans = apiResponse?.Data?.ResourceSpans;
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allOtlpResources);
            InteractionService.DisplayRawText(SharedAIHelpers.SerializeTracesToJson(resourceSpans, getResourceName, dashboardUrl), ConsoleOutput.Standard);
        }
        else
        {
            DisplayTracesTable(json, allOtlpResources, dashboardUrl);
        }

        return CliExitCodes.Success;
    }

    private void DisplayTracesTable(string json, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl)
    {
        var response = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourceSpans = response?.Data?.ResourceSpans;

        if (resourceSpans is null or { Length: 0 })
        {
            TelemetryCommandHelpers.DisplayNoData(InteractionService, "traces");
            return;
        }

        var rowLinkDashboardUrl = TelemetryCommandHelpers.GetRowLinkDashboardUrl(HostEnvironment, dashboardUrl);

        var table = HostEnvironment.CreateTable();
        table.AddBoldColumn(TelemetryCommandStrings.HeaderTimestamp);
        table.AddBoldColumn(TelemetryCommandStrings.HeaderName);
        table.AddBoldColumn(TelemetryCommandStrings.HeaderSpans);
        table.AddBoldColumn(TelemetryCommandStrings.HeaderDuration);
        table.AddBoldColumn(TelemetryCommandStrings.HeaderStatus);

        // Group by traceId to show trace summary
        var traceInfos = new Dictionary<string, (string Resource, string FirstSpanName, string TraceId, ulong? StartTimeNano, TimeSpan Duration, int SpanCount, bool HasError)>();

        foreach (var resourceSpan in resourceSpans)
        {
            var resourceName = TelemetryCommandHelpers.ResolveResourceName(resourceSpan.Resource, allResources);

            foreach (var scopeSpan in resourceSpan.ScopeSpans ?? [])
            {
                foreach (var span in scopeSpan.Spans ?? [])
                {
                    var traceIdValue = span.TraceId ?? "";

                    if (string.IsNullOrEmpty(traceIdValue))
                    {
                        continue;
                    }

                    var duration = OtlpHelpers.CalculateDuration(span.StartTimeUnixNano, span.EndTimeUnixNano);
                    var hasError = span.Status?.Code == (int)OtlpSpanStatusCode.Error;

                    if (traceInfos.TryGetValue(traceIdValue, out var info))
                    {
                        var maxDuration = info.Duration > duration ? info.Duration : duration;
                        // Track earliest start time across all spans in the trace
                        var earliestStart = info.StartTimeNano.HasValue && span.StartTimeUnixNano.HasValue
                            ? (info.StartTimeNano.Value < span.StartTimeUnixNano.Value ? info.StartTimeNano : span.StartTimeUnixNano)
                            : info.StartTimeNano ?? span.StartTimeUnixNano;
                        traceInfos[traceIdValue] = (info.Resource, info.FirstSpanName, info.TraceId, earliestStart, maxDuration, info.SpanCount + 1, info.HasError || hasError);
                    }
                    else
                    {
                        traceInfos[traceIdValue] = (resourceName, span.Name ?? "", traceIdValue, span.StartTimeUnixNano, duration, 1, hasError);
                    }
                }
            }
        }

        foreach (var (_, info) in traceInfos.OrderBy(x => x.Value.StartTimeNano ?? 0))
        {
            var statusText = info.HasError ? "[red]ERR[/]" : "[green]OK[/]";
            var durationStr = TelemetryCommandHelpers.FormatDuration(info.Duration);
            var resourceColor = _resourceColorMap.GetColor(info.Resource);
            var timestamp = info.StartTimeNano.HasValue
                ? FormatHelpers.FormatConsoleTime(_timeProvider, OtlpHelpers.UnixNanoSecondsToDateTime(info.StartTimeNano.Value))
                : "";
            var shortTraceId = OtlpHelpers.ToShortenedId(info.TraceId);
            var traceLink = TelemetryCommandHelpers.FormatTraceLink(InteractionService, rowLinkDashboardUrl, info.TraceId, shortTraceId);
            var nameColumn = $"[{resourceColor}]{info.Resource.EscapeMarkup()}[/]: {info.FirstSpanName.EscapeMarkup()} [grey]{traceLink}[/]";
            table.AddRow(timestamp, nameColumn, info.SpanCount.ToString(CultureInfo.InvariantCulture), durationStr, statusText);
        }

        InteractionService.DisplayRenderable(table);
        InteractionService.DisplayMarkupLine($"[grey]Showing {traceInfos.Count} of {response?.TotalCount ?? traceInfos.Count} traces[/]");
    }

    /// <summary>
    /// Prints one block per trace, built from the same summary the MCP list_traces tool returns.
    /// </summary>
    private void DisplayTraceSummaries(IReadOnlyList<TraceSummary> summaries, string dashboardUrl)
    {
        // Each trace prints as a header line followed by labeled lines, for example:
        //   00:00:00.000 frontend: GET /orders 0af7651 1.2s 4 spans ERR
        //     Resources: frontend, api
        //     Root:      1000000 frontend: GET /orders ERR 1.2s 500 Internal Server Error
        //     Slowest:   2000000 api: postgres OK 0.9s
        //                  SELECT * FROM orders WHERE customer_id = $1
        //     Failed:    2000000 api: postgres ERR 70ms permission denied
        //                  UPDATE orders SET status = 'seen'
        //                  Npgsql.PostgresException: 25006: cannot execute UPDATE in a read-only transaction
        // The labeled lines are a grid rather than padded strings, so text that wraps in a narrow terminal
        // continues under the span it belongs to instead of at the left margin. Every trace uses the same label
        // width, which fits all labels, so values line up even when a trace has no failed span. The width is in
        // terminal cells, not characters, because a translated label can use wide (two-cell) characters such as
        // CJK ideographs.
        // Optional parts (timestamp, duration, span ID, HTTP status...) are skipped rather than left as
        // empty strings, so a missing value doesn't leave a double space in the line.
        var rowLinkDashboardUrl = TelemetryCommandHelpers.GetRowLinkDashboardUrl(HostEnvironment, dashboardUrl);
        string[] labels =
        [
            TelemetryCommandStrings.TraceSummaryResourcesLabel,
            TelemetryCommandStrings.TraceSummaryRootSpanLabel,
            TelemetryCommandStrings.TraceSummarySlowestSpanLabel,
            TelemetryCommandStrings.TraceSummaryFirstErrorSpanLabel
        ];
        // The width of the longest "label:".
        var labelWidth = labels.Max(l => (l + ":").GetCellWidth());

        for (var i = 0; i < summaries.Count; i++)
        {
            var summary = summaries[i];
            if (i > 0)
            {
                InteractionService.DisplayEmptyLine();
            }

            var timestamp = summary.Timestamp is { } start
                ? FormatHelpers.FormatConsoleTime(_timeProvider, start)
                : "";
            var rootResource = summary.RootSpan?.Source ?? "";
            var resourceColor = _resourceColorMap.GetColor(rootResource);
            var traceLink = TelemetryCommandHelpers.FormatTraceLink(InteractionService, rowLinkDashboardUrl, summary.TraceId, OtlpHelpers.ToShortenedId(summary.TraceId));
            var title = FormatSingleLine(summary.Title.AsSpan(), MaxSpanNameLength).EscapeMarkup();
            var spanCount = string.Format(
                CultureInfo.CurrentCulture,
                summary.SpanCount == 1 ? TelemetryCommandStrings.TraceSummarySpanCountOne : TelemetryCommandStrings.TraceSummarySpanCount,
                summary.SpanCount);
            InteractionService.DisplayMarkupLine(JoinParts(
                timestamp,
                $"[bold {resourceColor}]{FormatSingleLine(rootResource).EscapeMarkup()}[/]: [bold]{title}[/]",
                $"[grey]{traceLink}[/]",
                FormatDuration(summary.Duration),
                spanCount.EscapeMarkup(),
                FormatStatus(summary.HasError)));

            var resources = string.Join(", ", summary.Resources.Select(FormatResourceName));

            var grid = new Grid();
            grid.AddColumn(new GridColumn { Width = labelWidth, NoWrap = true, Padding = new Padding(0, 0, 1, 0) });
            grid.AddColumn(new GridColumn { Padding = new Padding(0) });
            AddRow(grid, TelemetryCommandStrings.TraceSummaryResourcesLabel, new Markup(resources));
            AddSpanRow(grid, TelemetryCommandStrings.TraceSummaryRootSpanLabel, summary.RootSpan, summary.TraceId);
            AddSpanRow(grid, TelemetryCommandStrings.TraceSummarySlowestSpanLabel, summary.SlowestSpan, summary.TraceId);
            AddSpanRow(grid, TelemetryCommandStrings.TraceSummaryFirstErrorSpanLabel, summary.FirstErrorSpan, summary.TraceId);
            InteractionService.DisplayRenderable(new Padder(grid, new Padding(2, 0, 0, 0)));
        }

        static void AddRow(Grid grid, string label, IRenderable value) =>
            grid.AddRow(new Markup($"[grey]{label.EscapeMarkup()}:[/]"), value);

        void AddSpanRow(Grid grid, string label, SpanSummary? span, string traceId)
        {
            if (span is null)
            {
                return;
            }

            var spanIdLink = span.SpanId is { Length: > 0 } spanId
                ? $"[dim]{TelemetryCommandHelpers.FormatTraceLink(InteractionService, rowLinkDashboardUrl, traceId, OtlpHelpers.ToShortenedId(spanId), spanId: spanId)}[/]"
                : "";
            var source = FormatResourceName(span.Source);
            var destination = span.Destination is { } destinationName
                ? $" → {FormatResourceName(destinationName)}"
                : "";
            var name = FormatSingleLine(span.Name.AsSpan(), MaxSpanNameLength).EscapeMarkup();
            var duration = FormatDuration(span.Duration) is { Length: > 0 } durationText ? $"[dim]{durationText}[/]" : "";
            var httpStatus = span.HttpStatus is { Length: > 0 } status ? $"[dim]{status.EscapeMarkup()}[/]" : "";
            var statusMessage = span.StatusMessage is { Length: > 0 } message
                ? $"[dim]{FormatSingleLine(message).EscapeMarkup()}[/]"
                : "";

            List<IRenderable> lines =
            [
                new Markup(JoinParts(
                    spanIdLink,
                    $"{source}{destination}: {name}",
                    FormatStatus(span.Status == OtlpSpanStatusCode.Error),
                    duration,
                    httpStatus,
                    statusMessage))
            ];

            // The statement and exception usually explain why the span is slow or failed, so they get their own
            // lines instead of being cut short at the end of an already long span line.
            foreach (var detail in new[] { span.Statement, span.Exception })
            {
                if (detail is { Length: > 0 })
                {
                    lines.Add(new Padder(new Markup($"[dim]{FormatSingleLine(detail).EscapeMarkup()}[/]"), new Padding(2, 0, 0, 0)));
                }
            }

            AddRow(grid, label, new Rows(lines));
        }

        // Names can come straight from telemetry: an unknown resource uses its service.name, and a destination the
        // dashboard can't match to a resource is the span's peer service or address.
        string FormatResourceName(string name) => $"[{_resourceColorMap.GetColor(name)}]{FormatSingleLine(name).EscapeMarkup()}[/]";

        static string FormatStatus(bool hasError) => hasError ? "[red]ERR[/]" : "[green]OK[/]";

        static string JoinParts(params string[] parts) => string.Join(' ', parts.Where(p => p.Length > 0));

        // Uses the unrounded duration, like the default table: the JSON's whole milliseconds would show a fast
        // span as "0μs".
        static string FormatDuration(TimeSpan? duration) => duration is { } value
            ? TelemetryCommandHelpers.FormatDuration(value)
            : "";
    }

    private void DisplayTraceDetails(string json, string traceId, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl)
    {
        var response = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourceSpans = response?.Data?.ResourceSpans;

        // Collect all spans with their metadata
        var spans = new List<SpanInfo>();

        foreach (var resourceSpan in resourceSpans ?? [])
        {
            var resourceName = TelemetryCommandHelpers.ResolveResourceName(resourceSpan.Resource, allResources);

            foreach (var scopeSpan in resourceSpan.ScopeSpans ?? [])
            {
                foreach (var span in scopeSpan.Spans ?? [])
                {
                    var spanId = span.SpanId ?? "";
                    var parentSpanId = span.ParentSpanId;
                    var name = span.Name ?? "";
                    var duration = OtlpHelpers.CalculateDuration(span.StartTimeUnixNano, span.EndTimeUnixNano);
                    var startNano = (long)(span.StartTimeUnixNano ?? 0);
                    var hasError = span.Status?.Code == (int)OtlpSpanStatusCode.Error;
                    var dbQueryText = GetDbQueryText(span);

                    spans.Add(new SpanInfo(spanId, parentSpanId, resourceName, name, duration, startNano, hasError, dbQueryText));
                }
            }
        }

        var shortTraceId = OtlpHelpers.ToShortenedId(traceId);
        var traceLink = TelemetryCommandHelpers.FormatTraceLink(InteractionService, dashboardUrl, traceId, shortTraceId);

        if (spans.Count == 0)
        {
            InteractionService.DisplayMarkupLine($"[bold]Trace:[/] {traceLink}");
            InteractionService.DisplayMarkupLine("[dim]No spans found[/]");
            return;
        }

        // Calculate total duration from root spans
        var rootSpans = spans.Where(s => string.IsNullOrEmpty(s.ParentSpanId)).ToList();
        var totalDuration = rootSpans.Count > 0 ? rootSpans.Max(s => s.Duration) : spans.Max(s => s.Duration);

        // Header
        InteractionService.DisplayMarkupLine($"[bold]Trace:[/] {traceLink}");
        InteractionService.DisplayMarkupLine($"[bold]Duration:[/] {TelemetryCommandHelpers.FormatDuration(totalDuration)}  [bold]Spans:[/] {spans.Count}");
        InteractionService.DisplayEmptyLine();

        // Build tree and display. The trace link in the header is shown once, but each span row
        // only links to the dashboard when the output is an interactive terminal.
        DisplaySpanTree(spans, TelemetryCommandHelpers.GetRowLinkDashboardUrl(HostEnvironment, dashboardUrl), traceId);
    }

    private void DisplaySpanTree(List<SpanInfo> spans, string? dashboardUrl, string traceId)
    {
        // Build a lookup of children by parent ID
        var childrenByParent = spans
            .Where(s => !string.IsNullOrEmpty(s.ParentSpanId))
            .GroupBy(s => s.ParentSpanId!)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.StartNano).ToList());

        // Find root spans (no parent or parent not in this trace)
        var spanIds = spans.Select(s => s.SpanId).ToHashSet();
        var rootSpans = spans
            .Where(s => string.IsNullOrEmpty(s.ParentSpanId) || !spanIds.Contains(s.ParentSpanId!))
            .OrderBy(s => s.StartNano)
            .ToList();

        // Track which resources we've seen to show resource transitions
        string? lastResource = null;

        foreach (var root in rootSpans)
        {
            DisplaySpanNode(root, childrenByParent, "", true, dashboardUrl, traceId, ref lastResource);
        }
    }

    private void DisplaySpanNode(
        SpanInfo span,
        Dictionary<string, List<SpanInfo>> childrenByParent,
        string indent,
        bool isLast,
        string? dashboardUrl,
        string traceId,
        ref string? lastResource)
    {
        // Show resource name when it changes (indicates cross-service call)
        if (span.ResourceName != lastResource)
        {
            if (lastResource != null)
            {
                InteractionService.DisplayEmptyLine(); // Blank line between resources
            }
            var resourceColor = _resourceColorMap.GetColor(span.ResourceName);
            InteractionService.DisplayMarkupLine($"{indent}[bold {resourceColor}]{span.ResourceName.EscapeMarkup()}[/]");
            lastResource = span.ResourceName;
        }

        // Build the connector
        var connector = isLast ? "└─" : "├─";
        var childIndent = indent + (isLast ? "   " : "│  ");

        // Format span line with spanId
        var statusColor = span.HasError ? "red" : "green";
        var statusText = span.HasError ? "ERR" : "OK";
        var durationStr = TelemetryCommandHelpers.FormatDuration(span.Duration).PadLeft(8);
        var shortenedSpanId = OtlpHelpers.ToShortenedId(span.SpanId);
        var spanIdLink = TelemetryCommandHelpers.FormatTraceLink(InteractionService, dashboardUrl, traceId, shortenedSpanId, spanId: span.SpanId);
        // Truncate before escaping markup so the cut cannot split an escaped "[[" or "]]" pair,
        // which Spectre would reject as a malformed tag.
        var displayName = FormatHelpers.TruncateText(span.Name, MaxSpanNameLength, "...").EscapeMarkup();

        var dbQueryText = span.DbQueryText is { } queryText
            ? $" [dim]{FormatSingleLine(queryText).EscapeMarkup()}[/]"
            : "";

        InteractionService.DisplayMarkupLine($"{indent}{connector} [dim]{spanIdLink}[/] {displayName} [{statusColor}]{statusText}[/] [dim]{durationStr}[/]{dbQueryText}");

        // Render children
        if (childrenByParent.TryGetValue(span.SpanId, out var children))
        {
            for (var i = 0; i < children.Count; i++)
            {
                DisplaySpanNode(children[i], childrenByParent, childIndent, i == children.Count - 1, dashboardUrl, traceId, ref lastResource);
            }
        }
    }

    private static string? GetDbQueryText(OtlpSpanJson span)
    {
        // "db.query.text" is the current OpenTelemetry semantic convention; "db.statement" is the
        // deprecated name still emitted by older instrumentation libraries.
        // https://opentelemetry.io/docs/specs/semconv/database/database-spans/
        return SharedAIHelpers.GetAttributeStringValue(span.Attributes, "db.query.text")
            ?? SharedAIHelpers.GetAttributeStringValue(span.Attributes, "db.statement");
    }

    /// <summary>
    /// Renders a span detail such as a database query or an exception message on one line.
    /// </summary>
    private static string FormatSingleLine(string text) => FormatSingleLine(text.AsSpan().Trim(), MaxSingleLineTextLength);

    private static string FormatSingleLine(ReadOnlySpan<char> text, int maxLength)
    {
        // Queries are commonly multi-line and indented, and literals can contain significant spaces, e.g.
        //   SELECT o."Id", o."Total"
        //       FROM "Orders" AS o
        //       WHERE o."Name" = 'a  b'
        // is rendered as
        //   SELECT o."Id", o."Total"\n    FROM "Orders" AS o\n    WHERE o."Name" = 'a  b'
        // Spaces are kept exactly so quoted values are not altered. Use short escapes for CR, LF and tab,
        // and escape other controls (e.g. ESC as \u001B) because Spectre markup escaping does not protect the terminal.
        // Lengths are measured in UTF-16 code units, but the text is walked one Unicode scalar
        // value at a time so a non-BMP character (e.g. an emoji) is kept or dropped as a whole
        // surrogate pair.
        var escapedLength = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            escapedLength += GetEscape(rune)?.Length ?? rune.Utf16SequenceLength;
            if (escapedLength > maxLength)
            {
                break;
            }
        }

        var truncated = escapedLength > maxLength;
        var contentLength = truncated ? maxLength - 3 : escapedLength;
        var builder = new StringBuilder(maxLength);
        var position = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var escape = GetEscape(rune);
            var length = escape?.Length ?? rune.Utf16SequenceLength;

            // Stop before a whole scalar value or escape that does not fit, so truncation never
            // leaves a dangling backslash from a split escape sequence or an unpaired surrogate.
            if (builder.Length + length > contentLength)
            {
                break;
            }

            if (escape is null)
            {
                builder.Append(text.Slice(position, rune.Utf16SequenceLength));
            }
            else
            {
                builder.Append(escape);
            }

            position += rune.Utf16SequenceLength;
        }

        if (truncated)
        {
            builder.Append("...");
        }

        return builder.ToString();

        static string? GetEscape(Rune rune) => rune.Value switch
        {
            '\r' => "\\r",
            '\n' => "\\n",
            '\t' => "\\t",
            _ when Rune.IsControl(rune) => string.Create(CultureInfo.InvariantCulture, $"\\u{rune.Value:X4}"),
            _ => null
        };
    }

    private sealed record SpanInfo(
        string SpanId,
        string? ParentSpanId,
        string ResourceName,
        string Name,
        TimeSpan Duration,
        long StartNano,
        bool HasError,
        string? DbQueryText);
}
