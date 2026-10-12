// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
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
/// Command to view structured logs from the Dashboard telemetry API.
/// </summary>
internal sealed class TelemetryLogsCommand : BaseCommand
{
    private readonly IInteractionService _interactionService;
    private readonly ICliHostEnvironment _hostEnvironment;
    private readonly AppHostConnectionResolver _connectionResolver;
    private readonly ILogger<TelemetryLogsCommand> _logger;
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
    private static readonly Option<string?> s_dashboardUrlOption = TelemetryCommandHelpers.CreateDashboardUrlOption();
    private static readonly Option<string?> s_apiKeyOption = TelemetryCommandHelpers.CreateApiKeyOption();
    private static readonly Option<string?> s_searchOption = TelemetryCommandHelpers.CreateSearchOption();
    private static readonly Option<string?> s_runIdOption = TelemetryCommandHelpers.CreateRunIdOption();
    private static readonly Option<string?> s_dataDirectoryOption = TelemetryCommandHelpers.CreateDataDirectoryOption();
    // Logs-specific option
    private static readonly Option<string?> s_severityOption = new("--severity")
    {
        Description = string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.SeverityOptionDescription, string.Join(", ", TelemetryLogSeverity.Names))
    };

    public TelemetryLogsCommand(
        IInteractionService interactionService,
        AppHostConnectionResolver connectionResolver,
        ICliHostEnvironment hostEnvironment,
        IHttpClientFactory httpClientFactory,
        ResourceColorMap resourceColorMap,
        TimeProvider timeProvider,
        ILogger<TelemetryLogsCommand> logger,
        DashboardHistoryResolver historyResolver,
        CommonCommandServices services)
        : base("logs", TelemetryCommandStrings.LogsDescription, services)
    {
        _interactionService = interactionService;
        _hostEnvironment = hostEnvironment;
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
        Options.Add(s_dashboardUrlOption);
        Options.Add(s_apiKeyOption);
        Options.Add(s_severityOption);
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
        var severity = parseResult.GetValue(s_severityOption);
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

        // Validate --severity before contacting the dashboard. Older dashboards treat an unknown level as
        // no filter, so a typo such as "Warnng" would otherwise silently return logs of every level.
        // Send the canonical name so any dashboard version parses it the same way.
        if (severity is not null)
        {
            if (!TelemetryLogSeverity.TryParse(severity, out var minimumSeverity))
            {
                return CommandResult.Failure(
                    CliExitCodes.InvalidCommand,
                    string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.InvalidSeverity, severity, string.Join(", ", TelemetryLogSeverity.Names)));
            }

            severity = minimumSeverity.ToString();
        }

        await using var history = runId is null ? null : await TelemetryCommandHelpers.ResolveHistoryAsync(
            _historyResolver, _connectionResolver, _interactionService, _httpClientFactory, _logger,
            runId, dataDirectory, passedAppHostProjectFile, dashboardUrl, apiKey, ExecutionContext.WorkingDirectory.FullName, cancellationToken);
        if (runId is not null && history is null)
        {
            return CommandResult.Failure(CliExitCodes.DashboardFailure);
        }
        await using var dashboardApi = history is not null
            ? new DashboardApiResult(true, null, history.BaseUrl, history.ApiToken, history.DisplayUrl, 0)
            : await TelemetryCommandHelpers.GetDashboardApiAsync(
                _connectionResolver, _interactionService, _httpClientFactory, _logger, passedAppHostProjectFile, dashboardUrl, apiKey, requireDashboard: true, cancellationToken);

        if (!dashboardApi.Success)
        {
            return CommandResult.FromExitCode(dashboardApi.ExitCode);
        }

        return CommandResult.FromExitCode(await FetchLogsAsync(dashboardApi.BaseUrl!, dashboardApi.ApiToken!, resourceName, traceId, severity, limit, follow, format, dashboardOnly: dashboardUrl is not null, dashboardApi.DashboardUrl!, search, history?.RunId, cancellationToken));
    }

    private async Task<int> FetchLogsAsync(
        string baseUrl,
        string apiToken,
        string? resource,
        string? traceId,
        string? severity,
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
                _interactionService.DisplayError(runId is null ? $"Resource '{resource}' not found." :
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, TelemetryCommandStrings.HistoricalError, "resource_not_found"));
                return CliExitCodes.InvalidCommand;
            }

            // Build URL with query parameters
            int? effectiveLimit = (limit.HasValue && !follow) ? limit.Value : null;

            var url = DashboardUrls.TelemetryLogsApiUrl(baseUrl, resolvedResources, traceId: traceId, severity: severity, limit: effectiveLimit, follow: follow ? true : null, search: search);

            if (follow)
            {
                return await StreamLogsAsync(client, url, format, allOtlpResources, dashboardUrl, cancellationToken);
            }
            else
            {
                return await GetLogsSnapshotAsync(client, url, format, allOtlpResources, dashboardUrl, cancellationToken);
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Failed to fetch logs from Dashboard API");
            var errorInfo = await TelemetryCommandHelpers.FormatTelemetryErrorAsync(ex, baseUrl, dashboardOnly, _httpClientFactory, _logger, cancellationToken);
            TelemetryCommandHelpers.DisplayTelemetryError(_interactionService, errorInfo);
            return TelemetryCommandHelpers.GetTelemetryErrorExitCode(ex);
        }
        catch (TaskCanceledException ex) when (TelemetryCommandHelpers.IsHttpClientTimeout(ex, cancellationToken))
        {
            Telemetry.RecordError("Timed out fetching logs from Dashboard API", ex);
            TelemetryCommandHelpers.DisplayTelemetryError(_interactionService, TelemetryCommandHelpers.GetTimeoutError(baseUrl));
            return CliExitCodes.DashboardFailure;
        }
    }

    private async Task<int> GetLogsSnapshotAsync(HttpClient client, string url, OutputFormat format, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl, CancellationToken cancellationToken)
    {
        using var response = await TelemetryCommandHelpers.GetTelemetryApiResponseAsync(client, url, cancellationToken);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        if (format == OutputFormat.Json)
        {
            var apiResponse = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
            var resourceLogs = apiResponse?.Data?.ResourceLogs;
            Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allResources);
            _interactionService.DisplayRawText(SharedAIHelpers.SerializeLogsToJson(resourceLogs, getResourceName, dashboardUrl), ConsoleOutput.Standard);
        }
        else
        {
            DisplayLogsSnapshot(json, allResources);
        }

        return CliExitCodes.Success;
    }

    private async Task<int> StreamLogsAsync(HttpClient client, string url, OutputFormat format, IReadOnlyList<IOtlpResource> allResources, string dashboardUrl, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: true, cancellationToken).ConfigureAwait(false);

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        await foreach (var line in reader.ReadLinesWithDisconnectHandlingAsync(_interactionService, cancellationToken))
        {
            if (format == OutputFormat.Json)
            {
                var request = JsonSerializer.Deserialize(line, OtlpJsonSerializerContext.Default.OtlpExportLogsServiceRequestJson);
                var resourceLogs = request?.ResourceLogs;
                Func<IOtlpResource, string> getResourceName = s => OtlpHelpers.GetResourceName(s, allResources);
                _interactionService.DisplayRawText(SharedAIHelpers.SerializeLogsToJson(resourceLogs, getResourceName, dashboardUrl), ConsoleOutput.Standard);
            }
            else
            {
                DisplayLogsStreamLine(line, allResources);
            }
        }

        return CliExitCodes.Success;
    }

    private void DisplayLogsSnapshot(string json, IReadOnlyList<IOtlpResource> allResources)
    {
        var response = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        var resourceLogs = response?.Data?.ResourceLogs;

        if (resourceLogs is null or { Length: 0 })
        {
            TelemetryCommandHelpers.DisplayNoData(_interactionService, "logs");
            return;
        }

        DisplayResourceLogs(resourceLogs, allResources);
    }

    private void DisplayLogsStreamLine(string json, IReadOnlyList<IOtlpResource> allResources)
    {
        var request = JsonSerializer.Deserialize(json, OtlpJsonSerializerContext.Default.OtlpExportLogsServiceRequestJson);
        DisplayResourceLogs(request?.ResourceLogs ?? [], allResources);
    }

    private void DisplayResourceLogs(IEnumerable<OtlpResourceLogsJson> resourceLogs, IReadOnlyList<IOtlpResource> allResources)
    {
        foreach (var resourceLog in resourceLogs)
        {
            var resourceName = TelemetryCommandHelpers.ResolveResourceName(resourceLog.Resource, allResources);

            foreach (var scopeLog in resourceLog.ScopeLogs ?? [])
            {
                foreach (var log in scopeLog.LogRecords ?? [])
                {
                    DisplayLogEntry(resourceName, log);
                }
            }
        }
    }

    // Using simple text lines instead of Spectre.Console Table for streaming support.
    // Tables require knowing all data upfront, but streaming mode displays logs as they arrive.
    private void DisplayLogEntry(string resourceName, OtlpLogRecordJson log)
    {
        var timestamp = log.TimeUnixNano.HasValue
            ? FormatHelpers.FormatConsoleTime(_timeProvider, OtlpHelpers.UnixNanoSecondsToDateTime(log.TimeUnixNano.Value))
            : "";
        var severity = TelemetryCommandHelpers.GetSeverityText(log.SeverityNumber);
        var body = log.Body?.StringValue ?? "";
        var displayBody = _hostEnvironment.SupportsAnsi ? body : AnsiParser.StripControlSequences(body);

        // Use severity number for color mapping (more reliable than text)
        var severityColor = TelemetryCommandHelpers.GetSeverityColor(log.SeverityNumber);
        var resourceColor = _resourceColorMap.GetColor(resourceName);

        var escapedBody = displayBody.EscapeMarkup();
        _interactionService.DisplayMarkupLine($"[grey]{timestamp}[/] [{severityColor}]{severity,-4}[/] [{resourceColor}]{resourceName.EscapeMarkup()}[/] {escapedBody}");
    }
}
