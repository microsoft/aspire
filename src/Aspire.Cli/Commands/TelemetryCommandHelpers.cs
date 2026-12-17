// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

/// <summary>
/// Shared helper methods for telemetry commands.
/// </summary>
internal static class TelemetryCommandHelpers
{
    /// <summary>
    /// HTTP header name for API authentication.
    /// </summary>
    internal const string ApiKeyHeaderName = "X-API-Key";

    /// <summary>
    /// Limit passed to dashboard telemetry APIs. All data is fetched in one API call
    /// so there shouldn't be a limit on data returned.
    /// </summary>
    internal const int MaxTelemetryLimit = int.MaxValue;

    // Limits for the error message read from a dashboard's 400 response. --dashboard-url can point at any server, so
    // the response isn't trusted to be small or to contain only printable text.
    private const int MaxProblemDetailsBytes = 16 * 1024;
    private const int MaxInvalidRequestMessageLength = 1000;

    // Follow requests read only the response headers before returning, so HttpClient.Timeout doesn't cover reading the
    // body of an error response. A server that stalls while sending it would otherwise make the command wait forever.
    private static readonly TimeSpan s_problemDetailsReadTimeout = TimeSpan.FromSeconds(5);

    #region Shared Command Options

    /// <summary>
    /// Resource name argument shared across telemetry commands.
    /// </summary>
    internal static Argument<string?> CreateResourceArgument() => new("resource")
    {
        Description = TelemetryCommandStrings.ResourceArgumentDescription,
        Arity = ArgumentArity.ZeroOrOne
    };

    /// <summary>
    /// AppHost option shared across telemetry commands.
    /// </summary>
    internal static OptionWithLegacy<FileInfo?> CreateAppHostOption() => new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);

    /// <summary>
    /// Output format option shared across telemetry commands.
    /// </summary>
    internal static Option<OutputFormat> CreateFormatOption() => new("--format")
    {
        Description = TelemetryCommandStrings.FormatOptionDescription
    };

    /// <summary>
    /// Limit option shared across telemetry commands.
    /// </summary>
    internal static Option<int?> CreateLimitOption() => new("--limit", "-n")
    {
        Description = TelemetryCommandStrings.LimitOptionDescription
    };

    /// <summary>
    /// Follow/streaming option for logs and spans commands.
    /// </summary>
    internal static Option<bool> CreateFollowOption() => new("--follow", "-f")
    {
        Description = TelemetryCommandStrings.FollowOptionDescription
    };

    /// <summary>
    /// Trace ID filter option shared across telemetry commands.
    /// </summary>
    internal static Option<string?> CreateTraceIdOption(string name, string? alias = null)
    {
        var option = alias is null ? new Option<string?>(name) : new Option<string?>(name, alias);
        option.Description = TelemetryCommandStrings.TraceIdOptionDescription;
        return option;
    }

    /// <summary>
    /// Has error filter option for spans and traces commands.
    /// </summary>
    internal static Option<bool?> CreateHasErrorOption() => new("--has-error")
    {
        Description = TelemetryCommandStrings.HasErrorOptionDescription
    };

    /// <summary>
    /// Full-text search option for filtering across all telemetry fields.
    /// </summary>
    internal static Option<string?> CreateSearchOption() => new("--search")
    {
        Description = TelemetryCommandStrings.SearchOptionDescription
    };

    /// <summary>
    /// Dashboard URL option for connecting directly to a standalone dashboard.
    /// </summary>
    internal static Option<string?> CreateDashboardUrlOption() => new("--dashboard-url")
    {
        Description = TelemetryCommandStrings.DashboardUrlOptionDescription
    };

    /// <summary>
    /// API key option for authenticating with a standalone dashboard.
    /// </summary>
    internal static Option<string?> CreateApiKeyOption() => new("--api-key")
    {
        Description = TelemetryCommandStrings.ApiKeyOptionDescription
    };

    internal static Option<string?> CreateRunIdOption() => new("--run-id")
    {
        Description = TelemetryCommandStrings.RunIdOptionDescription
    };

    internal static Option<string?> CreateDataDirectoryOption() => new("--data-directory")
    {
        Description = TelemetryCommandStrings.DataDirectoryOptionDescription
    };

    internal static string? ValidateHistoryOptions(string? runId, bool follow, FileInfo? appHost, string? dashboardUrl, string? dataDirectory)
    {
        if (dashboardUrl is not null && (appHost is not null || dataDirectory is not null))
        {
            return dataDirectory is not null
                ? TelemetryCommandStrings.DashboardUrlAndLocalHistoryExclusive
                : TelemetryCommandStrings.DashboardUrlAndAppHostExclusive;
        }
        if (runId is not null)
        {
            try
            {
                DashboardHistoryResolver.ValidateId(runId);
            }
            catch (HistoricalTelemetryException ex)
            {
                return ex.Message;
            }
            if (follow)
            {
                return string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.HistoricalError, "historical_streaming_not_supported");
            }
        }

        return null;
    }

    internal static async Task<DashboardHistorySession?> ResolveHistoryAsync(
        DashboardHistoryResolver resolver, AppHostConnectionResolver connectionResolver,
        IInteractionService interactionService, IHttpClientFactory httpClientFactory, ILogger logger,
        string runId, string? dataDirectory, FileInfo? appHost, string? dashboardUrl, string? apiKey,
        string workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            if (dashboardUrl is null)
            {
                return await resolver.ResolveAsync(runId, dataDirectory,
                    appHost is null ? null : Path.GetFullPath(appHost.ToString(), workingDirectory),
                    workingDirectory, cancellationToken).ConfigureAwait(false);
            }

            var api = await GetDashboardApiAsync(connectionResolver, interactionService, httpClientFactory, logger,
                null, dashboardUrl, apiKey, requireDashboard: true, cancellationToken).ConfigureAwait(false);
            if (!api.Success)
            {
                return null;
            }
            var session = new DashboardHistorySession(api.BaseUrl!, api.ApiToken!);
            await resolver.CheckSupportAsync(session, runId, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            interactionService.DisplayError(ex is HistoricalTelemetryException ? ex.Message : TelemetryCommandStrings.HistoricalQueryFailed);
            logger.LogDebug(ex, "Could not resolve historical Dashboard telemetry.");
            return null;
        }
    }

    #endregion

    /// <summary>
    /// Validates that an HTTP response has a JSON content type.
    /// </summary>
    /// <param name="response">The HTTP response to validate.</param>
    /// <returns>True if the response has a JSON content type; false otherwise.</returns>
    public static bool HasJsonContentType(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return mediaType is "application/json" or "text/json" or "application/x-ndjson";
    }

    /// <summary>
    /// Sends a GET request to the dashboard telemetry API for a response that is read whole, such as a list of logs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the headers of an error response are read, so that <see cref="EnsureTelemetryApiResponseAsync(HttpResponseMessage, bool, CancellationToken)"/>
    /// reads its explanation within its size and time limits. A default <see cref="HttpClient.GetAsync(string?, CancellationToken)"/>
    /// would buffer a body of any size first, and a stalled body would be reported as a timeout instead of the 400.
    /// </para>
    /// <para>
    /// A successful body is buffered here, within what remains of <see cref="HttpClient.Timeout"/>, as a default
    /// <see cref="HttpClient.GetAsync(string?, CancellationToken)"/> does. Running out of time is reported the same way
    /// <see cref="HttpClient"/> reports it, so <see cref="IsHttpClientTimeout"/> still recognizes it.
    /// </para>
    /// </remarks>
    public static async Task<HttpResponseMessage> GetTelemetryApiResponseAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return response;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (client.Timeout != Timeout.InfiniteTimeSpan)
            {
                var remaining = client.Timeout - Stopwatch.GetElapsedTime(startTimestamp);
                timeoutCts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }

            try
            {
                await response.Content.LoadIntoBufferAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The same shape HttpClient uses when its own timeout elapses.
                // See https://learn.microsoft.com/dotnet/api/system.net.http.httpclient.timeout#remarks.
                var message = string.Format(CultureInfo.InvariantCulture, "The request was canceled due to the configured HttpClient.Timeout of {0} seconds elapsing.", client.Timeout.TotalSeconds);
                throw new TaskCanceledException(message, new TimeoutException(ex.Message, ex));
            }
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return response;
    }

    /// <summary>
    /// Validates a telemetry API response by checking for conditions that indicate the API is not enabled,
    /// then ensuring a success status code and JSON content type.
    /// </summary>
    /// <param name="response">The HTTP response to validate.</param>
    /// <param name="requestHasUserInput">
    /// Whether the request carries the user's arguments, such as a search. A 400 is then reported as an invalid request,
    /// which <see cref="TryGetInvalidRequestMessage"/> returns. Otherwise, such as for the resource list that is fetched
    /// before every query, its explanation is reported as a dashboard failure.
    /// </param>
    /// <param name="cancellationToken">The cancellation token, used while reading the error of a rejected request.</param>
    /// <remarks>
    /// When the dashboard telemetry API is not enabled, requests may return a 404 status code
    /// or a 200 with text/html content (Blazor fallback route). In either case, this method throws
    /// an <see cref="HttpRequestException"/> with a <see cref="HttpStatusCode.NotFound"/> status code
    /// so that existing error handling can detect the condition and display an appropriate message.
    /// When the dashboard rejects a request as invalid, the exception carries its explanation, which
    /// <see cref="TryGetInvalidRequestMessage"/> returns.
    /// </remarks>
    /// <exception cref="HttpRequestException">
    /// Thrown when the response indicates the API is not enabled (404 or HTML content type),
    /// when the response has a non-success status code, or when the content type is not JSON.
    /// </exception>
    public static Task EnsureTelemetryApiResponseAsync(HttpResponseMessage response, bool requestHasUserInput, CancellationToken cancellationToken) =>
        EnsureTelemetryApiResponseAsync(response, requestHasUserInput, s_problemDetailsReadTimeout, cancellationToken);

    // Tests pass a short timeout to check that a stalled error body falls back to the status code.
    internal static async Task EnsureTelemetryApiResponseAsync(HttpResponseMessage response, bool requestHasUserInput, TimeSpan problemDetailsReadTimeout, CancellationToken cancellationToken)
    {
        // The dashboard explains a rejected request, such as a search filter that can't match anything, in a 400
        // response. Report that explanation instead of the status code, so the user can fix the request. Whether the
        // user's input is to blame is a separate question: a proxy can also answer a request the user didn't shape.
        if (response.StatusCode == HttpStatusCode.BadRequest &&
            await TryReadProblemDetailAsync(response, problemDetailsReadTimeout, cancellationToken).ConfigureAwait(false) is { } detail)
        {
            throw new TelemetryApiResponseException(detail, response.StatusCode, isInvalidRequest: requestHasUserInput);
        }

        EnsureTelemetryApiResponse(response);
    }

    /// <summary>
    /// Gets the dashboard's explanation when it rejected a request as invalid, for example:
    /// <c>The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: ...</c>
    /// </summary>
    /// <returns><see langword="true"/> if the request was rejected as invalid; otherwise <see langword="false"/>.</returns>
    public static bool TryGetInvalidRequestMessage(HttpRequestException exception, [NotNullWhen(true)] out string? message)
    {
        if (exception is TelemetryApiResponseException { IsInvalidRequest: true } invalidRequest)
        {
            message = invalidRequest.BoundedReason;
            return true;
        }

        message = null;
        return false;
    }

    /// <summary>
    /// Gets the exit code for a failed telemetry API request: <see cref="CliExitCodes.InvalidCommand"/> when the dashboard
    /// rejected the request as invalid, such as an invalid <c>--search</c>, otherwise <see cref="CliExitCodes.DashboardFailure"/>.
    /// </summary>
    public static int GetTelemetryErrorExitCode(HttpRequestException exception) =>
        TryGetInvalidRequestMessage(exception, out _) ? CliExitCodes.InvalidCommand : CliExitCodes.DashboardFailure;

    // Reads the "detail" of an RFC 9457 problem details response, as the dashboard telemetry API returns for a 400:
    //   { "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1", "title": "Invalid search", "status": 400,
    //     "detail": "The search filter 'duration:>abc' is not valid: 'abc' isn't a number of milliseconds, ..." }
    // See https://www.rfc-editor.org/rfc/rfc9457. Returns null for any other content, a missing or empty detail, a body
    // that isn't valid JSON within the size limit, or a body that isn't received within the timeout, so the caller falls
    // back to reporting the status code.
    private static async Task<string?> TryReadProblemDetailAsync(HttpResponseMessage response, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentType?.MediaType is not "application/problem+json")
        {
            return null;
        }

        var buffer = new byte[MaxProblemDetailsBytes];
        var length = 0;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                length += read;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Only the timeout elapsed. Ctrl+C still cancels the command, because the filter lets that exception through.
            return null;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // The connection closed before the whole body arrived (HttpIOException is an IOException). The status code
            // was already received, so report that instead of losing it to a read error.
            return null;
        }

        string? detail;
        try
        {
            // JsonDocument needs no generated serializer, which keeps this usable in the native AOT CLI.
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            detail = document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("detail", out var detailElement) &&
                detailElement.ValueKind == JsonValueKind.String
                    ? detailElement.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // GetString() throws for a string that can't be decoded, such as an escaped lone surrogate: "\ud800".
            return null;
        }

        return SanitizeProblemDetail(detail);
    }

    // The message is printed to the terminal and returned to MCP clients. Markup is escaped when it is displayed, but
    // control characters such as ANSI escape sequences are not, so they are replaced here.
    private static string? SanitizeProblemDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(detail.Length, MaxInvalidRequestMessageLength + 1));
        foreach (var c in detail)
        {
            if (builder.Length == MaxInvalidRequestMessageLength)
            {
                // Don't keep half of a character outside the Basic Multilingual Plane, such as an emoji.
                if (char.IsHighSurrogate(builder[^1]))
                {
                    builder.Length--;
                }

                builder.Append('…');
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString().Trim();
    }

    private static void EnsureTelemetryApiResponse(HttpResponseMessage response)
    {
        // A 200 with text/html content type indicates the Blazor fallback route handled the request,
        // meaning the telemetry API endpoint doesn't exist. Treat this the same as a 404.
        if (response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is "text/html")
        {
            throw new HttpRequestException(
                HttpRequestError.InvalidResponse,
                statusCode: HttpStatusCode.NotFound);
        }

        response.EnsureSuccessStatusCode();

        if (!HasJsonContentType(response))
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "(none)";
            throw new TelemetryApiResponseException(
                string.Format(CultureInfo.InvariantCulture, TelemetryCommandStrings.UnexpectedContentType, mediaType),
                response.StatusCode,
                isInvalidRequest: false);
        }
    }

    /// <summary>
    /// Resolves an AppHost connection and gets Dashboard API info.
    /// </summary>
    /// <param name="connectionResolver">The connection resolver for AppHost discovery.</param>
    /// <param name="interactionService">The interaction service for displaying messages.</param>
    /// <param name="httpClientFactory">The HTTP client factory for making API calls.</param>
    /// <param name="logger">The logger for diagnostic messages.</param>
    /// <param name="projectFile">The optional AppHost project file.</param>
    /// <param name="dashboardUrl">The optional direct dashboard URL (mutually exclusive with <paramref name="projectFile"/>).</param>
    /// <param name="apiKey">The optional API key for dashboard authentication.</param>
    /// <param name="requireDashboard">
    /// When <c>true</c>, a missing Dashboard API is a hard error.
    /// When <c>false</c>, a missing Dashboard API is non-fatal and the method returns success with <c>null</c> base URL and token.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="DashboardApiResult"/> with the resolved connection and dashboard API info.</returns>
    public static async Task<DashboardApiResult> GetDashboardApiAsync(
        AppHostConnectionResolver connectionResolver,
        IInteractionService interactionService,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        FileInfo? projectFile,
        string? dashboardUrl,
        string? apiKey,
        bool requireDashboard,
        CancellationToken cancellationToken)
    {
        // Validate mutual exclusivity of --apphost and --dashboard-url
        if (projectFile is not null && dashboardUrl is not null)
        {
            interactionService.DisplayError(TelemetryCommandStrings.DashboardUrlAndAppHostExclusive);
            return DashboardApiResult.Failure(CliExitCodes.InvalidCommand);
        }

        // Direct dashboard URL mode — bypass AppHost discovery
        if (dashboardUrl is not null)
        {
            // Extract login token before normalizing the URL
            var loginToken = DashboardUrls.ExtractDashboardLoginToken(dashboardUrl);

            // Normalize login URLs (e.g., http://localhost:18888/login?t=abc) to base URL
            var displayDashboardUrl = McpToolHelpers.StripLoginPath(dashboardUrl);
            var requestDashboardUrl = DashboardUrls.NormalizeDashboardRequestUrl(dashboardUrl, stripLoginPath: true);

            if (requestDashboardUrl is null || !UrlHelper.IsHttpUrl(requestDashboardUrl))
            {
                DisplayTelemetryError(
                    interactionService,
                    new TelemetryErrorInfo(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            TelemetryCommandStrings.DashboardUrlInvalid,
                            displayDashboardUrl ?? TelemetryCommandStrings.InvalidDashboardUrlDisplayValue),
                        TelemetryCommandStrings.DashboardUrlInvalidHint));
                return DashboardApiResult.Failure(CliExitCodes.InvalidCommand);
            }

            dashboardUrl = requestDashboardUrl;

            // If no explicit --api-key was provided but a login token was found in the URL,
            // exchange the login token for an API key via the dashboard.
            if (loginToken is not null)
            {
                dashboardUrl = DashboardUrls.RemoveDashboardLoginToken(dashboardUrl) ?? dashboardUrl;
            }
            if (apiKey is null && loginToken is not null)
            {
                // The browser login token is sent in the request body below. Do not carry the same
                // one-time secret onto the validation endpoint or later telemetry requests.
                var exchangeResult = await ExchangeLoginTokenForApiKeyAsync(httpClientFactory, dashboardUrl, loginToken, logger, cancellationToken).ConfigureAwait(false);

                if (!exchangeResult.Success)
                {
                    var errorInfo = exchangeResult.FailureKind switch
                    {
                        TokenExchangeFailureKind.ConnectionError => new TelemetryErrorInfo(
                            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardConnectionFailed, displayDashboardUrl),
                            TelemetryCommandStrings.DashboardConnectionFailedHint),
                        TokenExchangeFailureKind.ApiNotEnabled => new TelemetryErrorInfo(
                            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardApiNotEnabled, displayDashboardUrl),
                            TelemetryCommandStrings.DashboardApiNotEnabledHint),
                        _ => new TelemetryErrorInfo(
                            TelemetryCommandStrings.DashboardLoginTokenFailed,
                            TelemetryCommandStrings.DashboardLoginTokenFailedHint,
                            TelemetryCommandStrings.DashboardLoginTokenFailedAnonymousHint),
                    };
                    DisplayTelemetryError(interactionService, errorInfo);
                    return DashboardApiResult.Failure(CliExitCodes.DashboardFailure);
                }

                apiKey = exchangeResult.ApiKey;
            }

            var token = apiKey ?? string.Empty;
            return new DashboardApiResult(true, null, dashboardUrl, token, displayDashboardUrl, 0);
        }

        var result = await connectionResolver.ResolveConnectionAsync(
            projectFile,
            SharedCommandStrings.ScanningForRunningAppHosts,
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.SelectAppHost, TelemetryCommandStrings.SelectAppHostAction),
            SharedCommandStrings.AppHostNotRunning,
            cancellationToken);

        DashboardApiResult? apiResult = null;
        try
        {
            apiResult = await GetDashboardApiFromConnectionAsync(result, interactionService, requireDashboard, cancellationToken).ConfigureAwait(false);
            return apiResult;
        }
        finally
        {
            // Successful results take ownership of the connection so callers can keep using it.
            if (apiResult?.ConnectionResult is null)
            {
                await result.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<DashboardApiResult> GetDashboardApiFromConnectionAsync(
        AppHostConnectionResult result,
        IInteractionService interactionService,
        bool requireDashboard,
        CancellationToken cancellationToken)
    {
        if (!result.Success)
        {
            var exitCode = AppHostConnectionResultHandler.DisplayFailureAsInformation(result, interactionService);
            return DashboardApiResult.Failure(exitCode);
        }

        var connection = result.Connection!;
        var dashboardInfo = await connection.GetDashboardInfoV2Async(cancellationToken);
        if (dashboardInfo?.ApiBaseUrl is null || dashboardInfo.ApiToken is null)
        {
            if (requireDashboard)
            {
                DisplayTelemetryError(
                    interactionService,
                    new TelemetryErrorInfo(
                        TelemetryCommandStrings.DashboardNotAvailable,
                        TelemetryCommandStrings.DashboardNotAvailableHint));
                return DashboardApiResult.Failure(CliExitCodes.DashboardFailure);
            }

            // Dashboard is optional — return success with null API info
            return new DashboardApiResult(true, connection, null, null, null, 0) { ConnectionResult = result };
        }

        var apiBaseUrl = DashboardUrls.NormalizeDashboardRequestUrl(dashboardInfo.ApiBaseUrl, stripLoginPath: false) ?? string.Empty;

        // Extract dashboard base URL (without /login path) for hyperlinks.
        // Preserve the original hostname (e.g. *.dev.localhost) for display URLs.
        var extractedDashboardUrl = ExtractDashboardBaseUrl(dashboardInfo.DashboardUrls?.FirstOrDefault());

        return new DashboardApiResult(true, connection, apiBaseUrl, dashboardInfo.ApiToken, extractedDashboardUrl, 0) { ConnectionResult = result };
    }

    /// <summary>
    /// Strips the /login path segment from a dashboard URL returned by the AppHost.
    /// </summary>
    internal static string? ExtractDashboardBaseUrl(string? dashboardUrlWithToken)
    {
        return McpToolHelpers.StripLoginPath(dashboardUrlWithToken);
    }

    /// <summary>
    /// Creates an HTTP client configured for Dashboard API access.
    /// </summary>
    public static HttpClient CreateApiClient(IHttpClientFactory factory, string? apiToken, string? runId = null)
    {
        var inner = factory.CreateClient();
        var client = runId is null ? inner : new HttpClient(new HistoricalTelemetryHandler(inner, runId));
        if (!string.IsNullOrEmpty(apiToken))
        {
            client.DefaultRequestHeaders.Add(ApiKeyHeaderName, apiToken);
        }
        return client;
    }

    /// <summary>
    /// Displays a telemetry error with a structured format: error message and optional hints.
    /// The CLI log file path is displayed centrally by BaseCommand on non-zero exit.
    /// </summary>
    public static void DisplayTelemetryError(
        IInteractionService interactionService,
        TelemetryErrorInfo errorInfo)
    {
        interactionService.DisplayError(errorInfo.Error);

        foreach (var hint in errorInfo.Hints)
        {
            interactionService.DisplayMessage(KnownEmojis.Information, hint);
        }
    }

    /// <summary>
    /// Formats an error message for a telemetry HTTP failure, using dashboard-specific diagnostics
    /// when a direct dashboard URL was provided, or a generic message otherwise.
    /// </summary>
    public static async Task<TelemetryErrorInfo> FormatTelemetryErrorAsync(
        HttpRequestException ex,
        string baseUrl,
        bool dashboardOnly,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (ex is HistoricalTelemetryException)
        {
            return new TelemetryErrorInfo(ex.Message);
        }

        if (TryGetInvalidRequestMessage(ex, out var invalidRequestMessage))
        {
            return new TelemetryErrorInfo(invalidRequestMessage);
        }

        if (dashboardOnly)
        {
            return await GetDashboardApiErrorAsync(ex, baseUrl, httpClientFactory, logger, cancellationToken);
        }

        return new TelemetryErrorInfo(
            string.Format(
                CultureInfo.CurrentCulture,
                TelemetryCommandStrings.FailedToFetchTelemetry,
                GetBoundedHttpFailureReason(ex)));
    }

    /// <summary>
    /// Determines whether an exception is an <see cref="HttpClient"/> timeout rather than user cancellation.
    /// </summary>
    /// <remarks>
    /// <see cref="HttpClient"/> reports <see cref="HttpClient.Timeout"/> elapsing as a <see cref="TaskCanceledException"/>
    /// whose inner exception is a <see cref="TimeoutException"/>, without cancelling the caller's token. Ctrl+C cancels
    /// the command's token instead, so it must stay a cancellation and not be reported as a dashboard failure.
    /// See https://learn.microsoft.com/dotnet/api/system.net.http.httpclient.timeout#remarks.
    /// </remarks>
    public static bool IsHttpClientTimeout(Exception exception, CancellationToken cancellationToken)
    {
        return exception is TaskCanceledException { InnerException: TimeoutException } && !cancellationToken.IsCancellationRequested;
    }

    /// <summary>
    /// Produces a user-friendly error for a telemetry request that timed out.
    /// </summary>
    public static TelemetryErrorInfo GetTimeoutError(string baseUrl)
    {
        var displayDashboardUrl = McpToolHelpers.SanitizeDashboardRequestUrl(baseUrl) ??
            TelemetryCommandStrings.ConfiguredDashboardDisplayValue;

        return new TelemetryErrorInfo(
            string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardRequestTimedOut, displayDashboardUrl),
            TelemetryCommandStrings.DashboardRequestTimedOutHint);
    }

    /// <summary>
    /// Produces a user-friendly error for dashboard API failures when using --dashboard-url.
    /// </summary>
    public static async Task<TelemetryErrorInfo> GetDashboardApiErrorAsync(
        HttpRequestException ex,
        string dashboardBaseUrl,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (TryGetInvalidRequestMessage(ex, out var invalidRequestMessage))
        {
            return new TelemetryErrorInfo(invalidRequestMessage);
        }

        var displayDashboardUrl = McpToolHelpers.SanitizeDashboardRequestUrl(dashboardBaseUrl) ??
            TelemetryCommandStrings.ConfiguredDashboardDisplayValue;

        if (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new TelemetryErrorInfo(TelemetryCommandStrings.DashboardAuthFailed, TelemetryCommandStrings.DashboardAuthFailedHint, TelemetryCommandStrings.DashboardAuthFailedAnonymousHint);
        }

        if (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Probe the dashboard base URL to distinguish "wrong URL" from "API not enabled"
            try
            {
                using var probeClient = httpClientFactory.CreateClient();
                var probeResponse = await probeClient.GetAsync(dashboardBaseUrl, cancellationToken).ConfigureAwait(false);

                if (probeResponse.IsSuccessStatusCode)
                {
                    // API is not enabled
                    return new TelemetryErrorInfo(
                        string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardApiNotEnabled, displayDashboardUrl),
                        TelemetryCommandStrings.DashboardApiNotEnabledHint);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception probeException)
            {
                logger.LogDebug(
                    "Dashboard probe failed for {Url}: {Diagnostic}",
                    displayDashboardUrl,
                    McpToolHelpers.GetBoundedExceptionDiagnostic(probeException));
            }

            // Dashboard base URL is also not reachable — wrong URL
            return new TelemetryErrorInfo(
                string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardUrlNotReachable, displayDashboardUrl),
                TelemetryCommandStrings.DashboardUrlNotReachableHint);
        }

        if (ex.StatusCode is null)
        {
            // No HTTP status — connection refused or network error
            return new TelemetryErrorInfo(
                string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.DashboardConnectionFailed, displayDashboardUrl),
                TelemetryCommandStrings.DashboardConnectionFailedHint);
        }

        return new TelemetryErrorInfo(
            string.Format(
                CultureInfo.CurrentCulture,
                TelemetryCommandStrings.FailedToFetchTelemetry,
                GetBoundedHttpFailureReason(ex)));
    }

    /// <summary>
    /// Returns a combined error message string for dashboard API failures.
    /// Used by MCP tools that return error text rather than using interactive display.
    /// </summary>
    public static async Task<string> GetDashboardApiErrorMessageAsync(
        HttpRequestException ex,
        string dashboardBaseUrl,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (ex is HistoricalTelemetryException)
        {
            return ex.Message;
        }
        var errorInfo = await GetDashboardApiErrorAsync(ex, dashboardBaseUrl, httpClientFactory, logger, cancellationToken);
        return errorInfo.Hints.Length > 0
            ? $"{errorInfo.Error} {string.Join(" ", errorInfo.Hints)}"
            : errorInfo.Error;
    }

    /// <summary>
    /// Exchanges a frontend login token for an API key by calling the dashboard's
    /// <c>POST /api/telemetry/validateToken</c> endpoint.
    /// </summary>
    /// <returns>A <see cref="TokenExchangeResult"/> indicating success or failure, with the API key when available.</returns>
    internal static async Task<TokenExchangeResult> ExchangeLoginTokenForApiKeyAsync(
        IHttpClientFactory httpClientFactory,
        string dashboardBaseUrl,
        string loginToken,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var displayDashboardUrl = McpToolHelpers.SanitizeDashboardRequestUrl(dashboardBaseUrl) ??
            TelemetryCommandStrings.ConfiguredDashboardDisplayValue;

        try
        {
            using var client = httpClientFactory.CreateClient();
            var url = DashboardUrls.TelemetryApiKeyUrl(dashboardBaseUrl);

            var request = new TelemetryValidateTokenRequest(loginToken);
            var response = await client.PostAsJsonAsync(url, request, OtlpJsonSerializerContext.Default.TelemetryValidateTokenRequest, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Login token exchange failed with status {StatusCode}", response.StatusCode);
                return TokenExchangeResult.FromStatusCode(response.StatusCode);
            }

            var result = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryValidateTokenResponse, cancellationToken).ConfigureAwait(false);
            return new TokenExchangeResult(true, result?.ApiKey);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogDebug(
                "Failed to exchange login token for API key at {Url}: {Diagnostic}",
                displayDashboardUrl,
                McpToolHelpers.GetBoundedExceptionDiagnostic(ex));
            return TokenExchangeResult.ConnectionError;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                "Failed to exchange login token for API key at {Url}: {Diagnostic}",
                displayDashboardUrl,
                McpToolHelpers.GetBoundedExceptionDiagnostic(ex));
            return TokenExchangeResult.Failed;
        }
    }

    private static string GetBoundedHttpFailureReason(HttpRequestException exception)
    {
        if (exception is HistoricalTelemetryException historicalException)
        {
            return historicalException.Message;
        }
        if (exception is TelemetryApiResponseException telemetryApiException)
        {
            // Only diagnostics created from validated response metadata are trusted here.
            // Arbitrary HttpRequestException messages can include authenticated request URLs.
            return telemetryApiException.BoundedReason;
        }

        return exception.StatusCode is { } statusCode
            ? $"HTTP {(int)statusCode} ({statusCode})"
            : $"request error ({exception.HttpRequestError})";
    }

    /// <summary>
    /// Resolves an OTLP resource name from the dashboard telemetry resources API into resource filters used by
    /// CLI telemetry commands, telemetry export, and telemetry MCP tools. A unique composite name identifies one
    /// replica, an ambiguous composite name is rejected, and a base resource name resolves all matching replicas.
    /// </summary>
    public static bool TryResolveResourceNames(
        string? resourceName,
        IList<ResourceInfoJson> resources,
        out List<string>? resolvedResources)
    {
        if (string.IsNullOrEmpty(resourceName))
        {
            // No filter - return true to indicate success
            resolvedResources = null;
            return true;
        }

        if (resources is null || resources.Count == 0)
        {
            resolvedResources = null;
            return false;
        }

        var matches = OtlpHelpers.ResolveResourceNameMatches(resourceName, ToOtlpResources(resources));
        if (matches.Count > 0)
        {
            resolvedResources = matches
                .Select(r => GetResourceFilterName(r.ResourceName, r.InstanceId))
                .ToList();
            return true;
        }

        // No match found
        resolvedResources = null;
        return false;
    }

    /// <summary>
    /// Gets the name the dashboard telemetry API resolves to exactly one resource: the composite
    /// <c>{resourceName}-{instanceId}</c> for a replica, or the resource name when it has no instance ID.
    /// </summary>
    /// <remarks>
    /// The dashboard rejects the whole query with 404 when a name matches more than one resource, so a replica
    /// must be named by its composite name: its base name matches every replica of the resource.
    /// </remarks>
    public static string GetResourceFilterName(string resourceName, string? instanceId)
    {
        return instanceId is null ? resourceName : $"{resourceName}-{instanceId}";
    }

    public static async Task<ResourceInfoJson[]> GetAllResourcesAsync(HttpClient client, string baseUrl, CancellationToken cancellationToken)
    {
        var url = DashboardUrls.TelemetryResourcesApiUrl(baseUrl);
        using var response = await GetTelemetryApiResponseAsync(client, url, cancellationToken).ConfigureAwait(false);

        // This request carries none of the user's arguments, so a 400 here, for example from a proxy, isn't their mistake.
        await EnsureTelemetryApiResponseAsync(response, requestHasUserInput: false, cancellationToken).ConfigureAwait(false);

        var resources = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.ResourceInfoJsonArray, cancellationToken).ConfigureAwait(false) ?? [];

        // Sort resources by name for consistent ordering.
        Array.Sort(resources, (a, b) =>
        {
            var cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.InstanceId, b.InstanceId, StringComparison.OrdinalIgnoreCase);
        });

        return resources;
    }

    /// <summary>
    /// Displays a "no data found" message with consistent styling.
    /// </summary>
    /// <param name="interactionService">The interaction service for output.</param>
    /// <param name="dataType">The type of data (e.g., "logs", "spans", "traces").</param>
    public static void DisplayNoData(IInteractionService interactionService, string dataType)
    {
        interactionService.DisplayMarkupLine($"[yellow]No {dataType} found[/]");
    }

    /// <summary>
    /// Gets the dashboard URL to link from each row of human-readable output, or <see langword="null"/>
    /// when stdout is not an interactive terminal.
    /// </summary>
    /// <remarks>
    /// Without terminal hyperlink support, a row link is printed as <c>text (url)</c>. A reader of
    /// redirected output (a script or an agent) cannot click it, and the URL often doubles the row's
    /// size, so rows show only the text. <c>--format Json</c> still includes the dashboard URLs.
    /// </remarks>
    internal static string? GetRowLinkDashboardUrl(ICliHostEnvironment hostEnvironment, string? dashboardUrl)
    {
        return hostEnvironment.SupportsInteractiveOutput ? dashboardUrl : null;
    }

    /// <summary>
    /// Creates a Spectre Console hyperlink markup for a trace detail in the Dashboard.
    /// </summary>
    /// <param name="interactionService">The interaction service to determine link support.</param>
    /// <param name="dashboardUrl">The base dashboard URL.</param>
    /// <param name="traceId">The trace ID.</param>
    /// <param name="displayText">The text to display (defaults to shortened trace ID).</param>
    /// <param name="spanId">Optional span ID to highlight in the trace detail view.</param>
    /// <returns>
    /// A Spectre markup string with hyperlink when the console supports links and dashboardUrl is non-null;
    /// or just the display text if links are unsupported, dashboardUrl is null, or traceId is empty.
    /// </returns>
    public static string FormatTraceLink(IInteractionService interactionService, string? dashboardUrl, string traceId, string? displayText = null, string? spanId = null)
    {
        var text = displayText ?? OtlpHelpers.ToShortenedId(traceId);
        if (string.IsNullOrEmpty(dashboardUrl) || string.IsNullOrEmpty(traceId))
        {
            return text.EscapeMarkup();
        }

        // Dashboard trace detail URL: /traces/detail/{traceId}
        var url = DashboardUrls.CombineUrl(dashboardUrl, DashboardUrls.TraceDetailUrl(traceId, spanId));
        return MarkupHelpers.SafeLink(interactionService, url, text);
    }

    /// <summary>
    /// Formats a duration using the shared DurationFormatter.
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        return DurationFormatter.FormatDuration(duration, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Gets abbreviated severity text for an OTLP severity number.
    /// OTLP severity numbers: 1-4=TRACE, 5-8=DEBUG, 9-12=INFO, 13-16=WARN, 17-20=ERROR, 21-24=FATAL
    /// </summary>
    public static string GetSeverityText(int? severityNumber)
    {
        return severityNumber switch
        {
            >= 21 => CliLogFormat.FileLevelTokens.Critical,
            >= 17 => CliLogFormat.FileLevelTokens.Error,
            >= 13 => CliLogFormat.FileLevelTokens.Warning,
            >= 9 => CliLogFormat.FileLevelTokens.Information,
            >= 5 => CliLogFormat.FileLevelTokens.Debug,
            >= 1 => CliLogFormat.FileLevelTokens.Trace,
            _ => "-"
        };
    }

    /// <summary>
    /// Gets Spectre Console color for a log severity number.
    /// OTLP severity numbers: 1-4=TRACE, 5-8=DEBUG, 9-12=INFO, 13-16=WARN, 17-20=ERROR, 21-24=FATAL
    /// </summary>
    public static Color GetSeverityColor(int? severityNumber)
    {
        return severityNumber switch
        {
            >= 17 => Color.Red,      // ERROR/FATAL
            >= 13 => Color.Yellow,   // WARN
            >= 9 => Color.Blue,      // INFO
            >= 5 => Color.Grey,      // DEBUG
            >= 1 => Color.Grey,      // TRACE
            _ => Color.White
        };
    }

    /// <summary>
    /// Reads lines from an HTTP streaming response, yielding each complete line as it arrives.
    /// </summary>
    public static IAsyncEnumerable<string> ReadLinesAsync(this StreamReader reader, CancellationToken cancellationToken)
    {
        return reader.ReadLinesAsync(onError: null, cancellationToken);
    }

    /// <summary>
    /// Reads complete lines, stopping if the optional error handler returns true and propagating unhandled errors.
    /// </summary>
    public static async IAsyncEnumerable<string> ReadLinesAsync(
        this StreamReader reader,
        Func<Exception, bool>? onError,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (onError is not null)
            {
                if (!onError(ex))
                {
                    throw;
                }

                yield break;
            }
            if (line is null)
            {
                yield break;
            }

            if (!string.IsNullOrEmpty(line))
            {
                yield return line;
            }
        }
    }

    /// <summary>
    /// Reads complete lines from an HTTP streaming response and reports expected disconnects.
    /// </summary>
    public static async IAsyncEnumerable<string> ReadLinesWithDisconnectHandlingAsync(
        this StreamReader reader,
        IInteractionService interactionService,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in reader.ReadLinesAsync(OnError, cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }

        bool OnError(Exception ex)
        {
            if (ex is IOException ioException &&
                (ioException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } ||
                SocketExceptionHelpers.IsConnectionReset(ioException)))
            {
                // Dashboard shutdown, or a dashboard error after the response has started, can truncate a
                // chunked NDJSON response instead of sending its final chunk. Treat the closed follow stream
                // like a backchannel disconnect, but keep request failures, invalid telemetry, and other I/O
                // failures as errors.
                if (!cancellationToken.IsCancellationRequested)
                {
                    interactionService.DisplayRawText(TelemetryCommandStrings.DashboardConnectionLost, ConsoleOutput.Error);
                }

                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Converts resource information to a list of <see cref="IOtlpResource"/> values.
    /// </summary>
    public static IReadOnlyList<IOtlpResource> ToOtlpResources(IList<ResourceInfoJson> resources)
    {
        var result = new IOtlpResource[resources.Count];
        for (var i = 0; i < resources.Count; i++)
        {
            result[i] = new SimpleOtlpResource(resources[i].Name, resources[i].InstanceId);
        }
        return result;
    }

    /// <summary>
    /// Pre-resolves resource colors for all resources in sorted order so that
    /// color assignment is deterministic regardless of encounter order in telemetry data.
    /// </summary>
    public static void ResolveResourceColors(ResourceColorMap colorMap, IReadOnlyList<IOtlpResource> allResources)
    {
        colorMap.ResolveAll(allResources.Select(r => OtlpHelpers.GetResourceName(r, allResources)));
    }

    /// <summary>
    /// Resolves the display name for an OTLP resource using <see cref="OtlpHelpers.GetResourceName"/>,
    /// appending a shortened instance ID when there are replicas with the same base name.
    /// </summary>
    public static string ResolveResourceName(OtlpResourceJson? resource, IReadOnlyList<IOtlpResource> allResources)
    {
        if (resource is null)
        {
            return "unknown";
        }

        var otlpResource = new SimpleOtlpResource(resource.GetServiceName(), resource.GetServiceInstanceId());
        return OtlpHelpers.GetResourceName(otlpResource, allResources);
    }

    private sealed class TelemetryApiResponseException(
        string boundedReason,
        HttpStatusCode statusCode,
        bool isInvalidRequest)
        : HttpRequestException(
            HttpRequestError.InvalidResponse,
            boundedReason,
            inner: null,
            statusCode)
    {
        public string BoundedReason { get; } = boundedReason;

        /// <summary>
        /// Whether the dashboard rejected the request as invalid. <see cref="BoundedReason"/> is then its explanation.
        /// </summary>
        public bool IsInvalidRequest { get; } = isInvalidRequest;
    }
}

/// <summary>
/// Result of resolving the Dashboard API connection via <see cref="TelemetryCommandHelpers.GetDashboardApiAsync"/>.
/// </summary>
/// <param name="Success">Whether the resolution succeeded.</param>
/// <param name="Connection">The AppHost backchannel connection, if resolved via an AppHost.</param>
/// <param name="BaseUrl">The Dashboard API base URL, or <c>null</c> if the dashboard is unavailable.</param>
/// <param name="ApiToken">The Dashboard API authentication token, or <c>null</c> if the dashboard is unavailable.</param>
/// <param name="DashboardUrl">The Dashboard UI base URL for hyperlinks, or <c>null</c> if unavailable.</param>
/// <param name="ExitCode">The exit code to return when <paramref name="Success"/> is <c>false</c>.</param>
internal sealed record DashboardApiResult(
    bool Success,
    IAppHostAuxiliaryBackchannel? Connection,
    string? BaseUrl,
    string? ApiToken,
    string? DashboardUrl,
    int ExitCode) : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets the resolver result that owns <see cref="Connection"/>, if any. Disposing this
    /// result releases the connection when it was opened for this command.
    /// </summary>
    internal AppHostConnectionResult? ConnectionResult { get; init; }

    /// <summary>
    /// Creates a failed result with the specified exit code.
    /// </summary>
    public static DashboardApiResult Failure(int exitCode)
        => new(false, null, null, null, null, exitCode);

    /// <inheritdoc />
    public void Dispose() => ConnectionResult?.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ConnectionResult?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Describes the kind of failure that occurred during a login token exchange.
/// </summary>
internal enum TokenExchangeFailureKind
{
    /// <summary>No failure (exchange succeeded).</summary>
    None,
    /// <summary>The token was invalid or rejected by the dashboard (401).</summary>
    TokenRejected,
    /// <summary>The telemetry API is not enabled on the dashboard (404).</summary>
    ApiNotEnabled,
    /// <summary>The dashboard was not reachable (connection error).</summary>
    ConnectionError,
    /// <summary>An unexpected HTTP status code was returned.</summary>
    Other,
}

/// <summary>
/// Result of exchanging a frontend login token for an API key via the dashboard.
/// </summary>
/// <param name="Success">Whether the exchange succeeded. When <c>false</c>, the token was invalid or the endpoint was unreachable.</param>
/// <param name="ApiKey">The API key returned by the dashboard, or <c>null</c> if the dashboard API is unsecured.</param>
/// <param name="FailureKind">The kind of failure when <paramref name="Success"/> is <c>false</c>.</param>
internal sealed record TokenExchangeResult(bool Success, string? ApiKey, TokenExchangeFailureKind FailureKind = TokenExchangeFailureKind.None)
{
    /// <summary>
    /// A failed token exchange result due to an invalid or rejected token.
    /// </summary>
    public static readonly TokenExchangeResult Failed = new(false, null, TokenExchangeFailureKind.TokenRejected);

    /// <summary>
    /// A failed token exchange result due to a connection error.
    /// </summary>
    public static readonly TokenExchangeResult ConnectionError = new(false, null, TokenExchangeFailureKind.ConnectionError);

    /// <summary>
    /// Creates a failed result from an HTTP status code.
    /// </summary>
    public static TokenExchangeResult FromStatusCode(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.NotFound => new(false, null, TokenExchangeFailureKind.ApiNotEnabled),
        HttpStatusCode.Unauthorized => new(false, null, TokenExchangeFailureKind.TokenRejected),
        _ => new(false, null, TokenExchangeFailureKind.Other),
    };
}

/// <summary>
/// Structured error information for telemetry commands, containing the error message and optional remediation hints.
/// </summary>
/// <param name="Error">The error message describing what went wrong.</param>
/// <param name="Hints">Optional hints describing how to fix the problem. Each hint is displayed on a separate line.</param>
internal sealed record TelemetryErrorInfo(string Error, params string[] Hints);
