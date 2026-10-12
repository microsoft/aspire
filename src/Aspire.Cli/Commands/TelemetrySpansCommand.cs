// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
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

namespace Aspire.Cli.Commands;

/// <summary>
/// Command to view spans from the Dashboard telemetry API.
/// </summary>
internal sealed class TelemetrySpansCommand : BaseCommand
{
    private readonly AppHostConnectionResolver _connectionResolver;
    private readonly ILogger<TelemetrySpansCommand> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ResourceColorMap _resourceColorMap;
    private readonly TimeProvider _timeProvider;
    private readonly DashboardHistoryResolver _historyResolver;

    // Shared options from TelemetryCommandHelpers
    private static readonly Argument<string?> s_resourceArgument = TelemetryCommandHelpers.CreateResourceArgument();
    private static readonly OptionWithLegacy<FileInfo?> s_appHostOption = TelemetryCommandHelpers.CreateAppHostOption();
    private static readonly Option<bool> s_followOption = TelemetryCommandHelpers.CreateFollowOption();
    private static readonly Option<OutputFormat> s_formatOption = TelemetryCommandHelpers.CreateFormatOption();
    private static readonly Option<int?> s_limitOption = TelemetryCommandHelpers.CreateLimitOption();
    private static readonly Option<string?> s_traceIdOption = TelemetryCommandHelpers.CreateTraceIdOption("--trace-id");
    private static readonly Option<bool?> s_hasErrorOption = TelemetryCommandHelpers.CreateHasErrorOption();
    private static readonly Option<string?> s_dashboardUrlOption = TelemetryCommandHelpers.CreateDashboardUrlOption();
    private static readonly Option<string?> s_apiKeyOption = TelemetryCommandHelpers.CreateApiKeyOption();
    private static readonly Option<string?> s_searchOption = TelemetryCommandHelpers.CreateSearchOption();
    private static readonly Option<string?> s_runIdOption = TelemetryCommandHelpers.CreateRunIdOption();
    private static readonly Option<string?> s_dataDirectoryOption = TelemetryCommandHelpers.CreateDataDirectoryOption();

    public TelemetrySpansCommand(
        AppHostConnectionResolver connectionResolver,
        IHttpClientFactory httpClientFactory,
        ResourceColorMap resourceColorMap,
        TimeProvider timeProvider,
        ILogger<TelemetrySpansCommand> logger,
        DashboardHistoryResolver historyResolver,
        CommonCommandServices services)
        : base("spans", TelemetryCommandStrings.SpansDescription, services)
    {
        _httpClientFactory = httpClientFactory;
        _resourceColorMap = resourceColorMap;
        _timeProvider = timeProvider;
        _logger = logger;
        _connectionResolver = connectionResolver;
        _historyResolver = historyResolver;

        Arguments.Add(s_resourceArgument);
        Options.Add(s_appHostOption);
        Options.Add(s_followOption);
        Options.Add(s_formatOption);
        Options.Add(s_limitOption);
        Options.Add(s_traceIdOption);
        Options.Add(s_hasErrorOption);
        Options.Add(s_dashboardUrlOption);
        Options.Add(s_apiKeyOption);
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
        var limit = parseResult.GetValue(s_limitOption);
        var traceId = parseResult.GetValue(s_traceIdOption);
        var hasError = parseResult.GetValue(s_hasErrorOption);
        var dashboardUrl = parseResult.GetValue(s_dashboardUrlOption);
        var apiKey = parseResult.GetValue(s_apiKeyOption);
        var search = parseResult.GetValue(s_searchOption);
        var runId = parseResult.GetValue(s_runIdOption);
        var dataDirectory = parseResult.GetValue(s_dataDirectoryOption);
        if (TelemetryCommandHelpers.ValidateHistoryOptions(runId, follow, passedAppHostProjectFile, dashboardUrl, dataDirectory) is { } validationError)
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

        return CommandResult.FromExitCode(await FetchSpansAsync(dashboardApi.BaseUrl!, dashboardApi.ApiToken!, resourceName, traceId, hasError, limit, follow, format, dashboardOnly: dashboardUrl is not null, dashboardApi.DashboardUrl!, search, history?.RunId, cancellationToken));
    }

    private async Task<int> FetchSpansAsync(
        string baseUrl,
        string apiToken,
        string? resource,
        string? traceId,
        bool? hasError,
        int? limit,
        bool follow,
        OutputFormat format,
        bool dashboardOnly,
        string dashboardUrl,
        string? search,
        string? runId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = TelemetryCommandHelpers.CreateApiClient(_httpClientFactory, apiToken, runId);

            // Resolve resource name to specific instances (handles replicas)
            var resources = await TelemetryCommandHelpers.GetAllResourcesAsync(client, baseUrl, cancellationToken).ConfigureAwait(false);
            var allOtlpResources = TelemetryCommandHelpers.ToOtlpResources(resources);

            // Pre-resolve colors so assignment is deterministic regardless of data order
            TelemetryCommandHelpers.ResolveResourceColors(_resourceColorMap, allOtlpResources);

            // If a resource was specified but not found, return error
            if (!TelemetryCommandHelpers.TryResolveResourceNames(resource, resources, out var resolvedResources))
            {
                InteractionService.DisplayError(runId is null ? $"Resource '{resource}' not found." :
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, TelemetryCommandStrings.HistoricalError, "resource_not_found"));
                return CliExitCodes.InvalidCommand;
            }

            // Build URL with query parameters
            int? effectiveLimit = (limit.HasValue && !follow) ? limit.Value : null;

            var url = DashboardUrls.TelemetrySpansApiUrl(baseUrl, resolvedResources, traceId: traceId, hasError: hasError, limit: effectiveLimit, follow: follow ? true : null, search: search);

            _logger.LogDebug(
                "Fetching spans from {Url}",
                McpToolHelpers.SanitizeDashboardRequestUrl(url));

            if (follow)
            {
                return await StreamSpansAsync(client, url, format, allOtlpResources, dashboardUrl, cancellationToken);
            }
            else
            {
                return await GetSpansSnapshotAsync(client, url, format, allOtlpResources, dashboardUrl, cancellationToken);
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Failed to fetch spans from Dashboard API");
            var errorInfo = await TelemetryCommandHelpers.FormatTelemetryErrorAsync(ex, baseUrl, dashboardOnly, _httpClientFactory, _logger, cancellationToken);
            TelemetryCommandHelpers.DisplayTelemetryError(InteractionService, errorInfo);
            return TelemetryCommandHelpers.GetTelemetryErrorExitCode(ex);
        }
        catch (TaskCanceledException ex) when (TelemetryCommandHelpers.IsHttpClientTimeout(ex, cancellationToken))
        {
            Telemetry.RecordError("Timed out fetching spans from Dashboard API", ex);
            TelemetryCommandHelpers.DisplayTelemetryError(InteractionService, TelemetryCommandHelpers.GetTimeoutError(baseUrl));
            return CliExitCodes.DashboardFailure;
        }
    }

    private async Task<int> GetSpansSnapshotAsync(HttpClient client, string url, OutputFormat format, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl, CancellationToken cancellationToken)
    {
        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (format == OutputFormat.Json)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var resourceSpans = apiResponse?.Data?.ResourceSpans;
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allResources);
            InteractionService.DisplayRawText(SharedAIHelpers.SerializeSpansToJson(resourceSpans, getResourceName, dashboardUrl), ConsoleOutput.Standard);
        }
        else
        {
            DisplaySpansSnapshot(json, allResources, dashboardUrl);
        }

        return CliExitCodes.Success;
    }

    private async Task<int> StreamSpansAsync(HttpClient client, string url, OutputFormat format, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        await foreach (var line in reader.ReadLinesWithDisconnectHandlingAsync(InteractionService, cancellationToken))
        {
            if (format == OutputFormat.Json)
            {
                var request = JsonSerializer.Deserialize(line, OtlpJsonSerializerContext.Default.OtlpExportTraceServiceRequestJson);
                var resourceSpans = request?.ResourceSpans;
                Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allResources);
                InteractionService.DisplayRawText(SharedAIHelpers.SerializeSpansToJson(resourceSpans, getResourceName, dashboardUrl), ConsoleOutput.Standard);
            }
            else
            {
                DisplaySpansStreamLine(line, allResources, dashboardUrl);
            }
        }

        return CliExitCodes.Success;
    }

    private void DisplaySpansSnapshot(string json, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl)
    {
        var response = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourceSpans = response?.Data?.ResourceSpans;

        if (resourceSpans is null or { Length: 0 })
        {
            TelemetryCommandHelpers.DisplayNoData(InteractionService, "spans");
            return;
        }

        DisplayResourceSpans(resourceSpans, allResources, dashboardUrl);
    }

    private void DisplaySpansStreamLine(string json, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl)
    {
        var request = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.OtlpExportTraceServiceRequestJson);
        DisplayResourceSpans(request?.ResourceSpans ?? [], allResources, dashboardUrl);
    }

    private void DisplayResourceSpans(IEnumerable<OtlpResourceSpansJson> resourceSpans, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl)
    {
        var allSpans = new List<(string ResourceName, OtlpSpanJson Span)>();

        foreach (var resourceSpan in resourceSpans)
        {
            var resourceName = TelemetryCommandHelpers.ResolveResourceName(resourceSpan.Resource, allResources);

            foreach (var scopeSpan in resourceSpan.ScopeSpans ?? [])
            {
                foreach (var span in scopeSpan.Spans ?? [])
                {
                    allSpans.Add((resourceName, span));
                }
            }
        }

        foreach (var (resourceName, span) in allSpans.OrderBy(s => s.Span.StartTimeUnixNano ?? 0))
        {
            DisplaySpanEntry(resourceName, span, dashboardUrl);
        }
    }

    // Using simple text lines instead of Spectre.Console Table for streaming support.
    // Tables require knowing all data upfront, but streaming mode displays spans as they arrive.
    private void DisplaySpanEntry(string resourceName, OtlpSpanJson span, string dashboardUrl)
    {
        var name = span.Name ?? "";
        var spanId = span.SpanId ?? "";
        var traceId = span.TraceId ?? "";
        var duration = OtlpHelpers.CalculateDuration(span.StartTimeUnixNano, span.EndTimeUnixNano);
        var hasError = span.Status?.Code == 2; // ERROR status

        var statusColor = hasError ? Color.Red : Color.Green;
        var statusText = hasError ? "ERR" : "OK ";

        var timestamp = span.StartTimeUnixNano.HasValue
            ? FormatHelpers.FormatConsoleTime(_timeProvider, OtlpHelpers.UnixNanoSecondsToDateTime(span.StartTimeUnixNano.Value))
            : "";
        var shortSpanId = OtlpHelpers.ToShortenedId(spanId);
        var spanIdLink = TelemetryCommandHelpers.FormatTraceLink(InteractionService, TelemetryCommandHelpers.GetRowLinkDashboardUrl(HostEnvironment, dashboardUrl), traceId, shortSpanId, spanId: spanId);
        var durationStr = TelemetryCommandHelpers.FormatDuration(duration);
        var resourceColor = _resourceColorMap.GetColor(resourceName);

        var escapedName = name.EscapeMarkup();
        InteractionService.DisplayMarkupLine($"[grey]{timestamp}[/] [{statusColor}]{statusText}[/] [white]{durationStr,8}[/] [{resourceColor}]{resourceName.EscapeMarkup()}[/]: {escapedName} [grey]{spanIdLink}[/]");
    }
}
