// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Resources;
using Aspire.Dashboard.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

internal sealed class DashboardHistoryResolver(
    IAuxiliaryBackchannelMonitor monitor,
    DashboardHistoryReaderLauncher readerLauncher,
    IHttpClientFactory httpClientFactory,
    IEnvironment environment,
    ILogger<DashboardHistoryResolver> logger)
{
    internal static string ResolveDataDirectory(string workingDirectory, IEnvironment environment)
    {
        var dataDirectory = environment.GetEnvironmentVariable(DashboardConfigNames.DashboardDataDirectoryName.EnvVarName);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            var aspireHome = AspireHomeDirectory.GetDefault(
                environment.GetEnvironmentVariable(AspireHomeDirectory.EnvironmentVariable),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            dataDirectory = Path.Combine(aspireHome, "dashboard");
        }

        return Path.GetFullPath(dataDirectory, workingDirectory);
    }

    internal async Task<DashboardHistorySession> ResolveAsync(
        string runId, string? appHostPath, string workingDirectory, CancellationToken cancellationToken)
    {
        ValidateId(runId);
        var root = ResolveDataDirectory(workingDirectory, environment);
        var metadata = DashboardRunHistory.ReadRun(root, runId, appHostPath, PathNormalizer.ResolveToFilesystemPath)
            ?? throw new HistoricalTelemetryException("run_not_found", HttpStatusCode.NotFound);

        // The CLI and each AppHost resolve the data directory independently, so the same directory can
        // arrive through different aliases (macOS /tmp vs /private/tmp, a symlinked home, a Windows junction,
        // or different casing). Compare canonical paths so the Dashboard that owns an active run is found;
        // otherwise a temporary reader starts and fails with run_in_use because the owner holds the run lock.
        var canonicalRoot = PathNormalizer.ResolveToFilesystemPath(root);

        // Enumerate all connections, not the workspace-scoped or currently selected AppHost.
        await monitor.ScanAsync(cancellationToken, pruneOrphanedSockets: false).ConfigureAwait(false);
        var otherDashboards = new List<(string ApiBaseUrl, string? ApiToken)>();
        foreach (var connection in monitor.Connections)
        {
            GetDashboardInfoResponse? info;
            try
            {
                info = await DashboardInfoLookup.GetAsync(connection, DashboardInfoLookup.Timeout, logger, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug("Could not obtain Dashboard history connection: {Type}", ex.GetType().Name);
                continue;
            }
            // A null API token means the AppHost runs the Dashboard API unsecured, so requests need no key.
            if (info?.DataDirectory is null || info.ApiBaseUrl is null ||
                !string.Equals(PathNormalizer.ResolveToFilesystemPath(Path.GetFullPath(info.DataDirectory)), canonicalRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                continue;
            }

            // Same-root Dashboards share a catalog, but only the owner can serve an active run.
            if (string.Equals(info.RunId, metadata.RunId, StringComparison.OrdinalIgnoreCase))
            {
                if (await TryUseDashboardAsync(info.ApiBaseUrl, info.ApiToken, isOwner: true).ConfigureAwait(false) is { } owner)
                {
                    return owner;
                }
            }
            else
            {
                otherDashboards.Add((info.ApiBaseUrl, info.ApiToken));
            }
        }

        foreach (var (apiBaseUrl, apiToken) in otherDashboards)
        {
            if (await TryUseDashboardAsync(apiBaseUrl, apiToken, isOwner: false).ConfigureAwait(false) is { } session)
            {
                return session;
            }
        }

        var reader = await readerLauncher.StartAsync(root, cancellationToken).ConfigureAwait(false);
        try
        {
            await CheckSupportAsync(reader, metadata.RunId, cancellationToken).ConfigureAwait(false);
            return reader;
        }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        async Task<DashboardHistorySession?> TryUseDashboardAsync(string apiBaseUrl, string? apiToken, bool isOwner)
        {
            var baseUrl = DashboardUrls.NormalizeDashboardRequestUrl(apiBaseUrl, stripLoginPath: false)!;
            // Dashboard UI links (/structuredlogs?logEntryId=5, /traces/detail/<id>) always open the Dashboard's
            // current run; the UI has no URL parameter that selects a retained run. Log IDs are numbered per run,
            // so a link from another Dashboard's run would open an unrelated entry. Only the owner's links are valid.
            var session = new DashboardHistorySession(baseUrl, apiToken, displayUrl: isOwner ? baseUrl : null);
            try
            {
                await CheckSupportAsync(session, metadata.RunId, cancellationToken).ConfigureAwait(false);
                return session;
            }
            // An explicit response (authentication, API-disabled, busy, incompatible) must
            // not trigger a fallback to another Dashboard or a temporary reader.
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            {
                logger.LogDebug("Could not reach Dashboard for run history: {Error}", ex.HttpRequestError);
                await session.DisposeAsync().ConfigureAwait(false);
                return null;
            }
        }
    }

    internal async Task CheckSupportAsync(DashboardHistorySession session, string runId, CancellationToken cancellationToken)
    {
        ValidateId(runId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            using var client = TelemetryCommandHelpers.CreateApiClient(httpClientFactory, session.ApiToken);
            using var response = await client.GetAsync(
                $"{session.BaseUrl.TrimEnd('/')}/api/telemetry/runs/{Uri.EscapeDataString(runId)}", bounded.Token).ConfigureAwait(false);
            await EnsureResponseAsync(response, bounded.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(bounded.Token).ConfigureAwait(false),
                cancellationToken: bounded.Token).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("runId", out var id) ||
                id.ValueKind != JsonValueKind.String || !string.Equals(id.GetString(), runId, StringComparison.OrdinalIgnoreCase))
            {
                throw new HistoricalTelemetryException("run_history_not_supported", HttpStatusCode.NotFound);
            }
            session.RunId = id.GetString();
        }
        catch (JsonException)
        {
            throw new HistoricalTelemetryException("run_history_not_supported", HttpStatusCode.NotFound);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(DashboardCommandStrings.DashboardStartTimedOut);
        }
    }

    internal static void ValidateId(string runId)
    {
        try
        {
            DashboardRunHistory.ValidateRunId(runId);
        }
        catch (ArgumentException)
        {
            throw new HistoricalTelemetryException("invalid_run_id", HttpStatusCode.BadRequest);
        }
    }

    internal static async Task EnsureResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType is "application/problem+json" or "application/json")
        {
            // RFC 9457 extensions: {"status":404,"code":"resource_not_found",...}.
            // Preserve only the bounded stable code, never arbitrary server detail or request URLs.
            try
            {
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                    code.GetString() is { Length: > 0 and <= 80 } value && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                {
                    throw new HistoricalTelemetryException(value, response.StatusCode);
                }
            }
            catch (JsonException)
            {
                // A malformed error response is not historical support.
            }
        }
        if (response.StatusCode == HttpStatusCode.NotFound || response.Content.Headers.ContentType?.MediaType == "text/html")
        {
            throw new HistoricalTelemetryException("run_history_not_supported", HttpStatusCode.NotFound);
        }
        await TelemetryCommandHelpers.EnsureTelemetryApiResponseAsync(response, requestHasUserInput: false, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class HistoricalTelemetryException(string code, HttpStatusCode statusCode)
    : HttpRequestException(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.HistoricalError, code), null, statusCode)
{
    public string Code { get; } = code;
}

internal sealed class HistoricalTelemetryHandler(HttpClient innerClient, string runId) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var builder = new UriBuilder(uri)
        {
            Query = (string.IsNullOrEmpty(uri.Query) ? string.Empty : uri.Query.TrimStart('?') + "&") +
                "runId=" + Uri.EscapeDataString(runId),
            Fragment = string.Empty
        };
        // HttpClient marks messages as sent before invoking its handler. The factory's client
        // cannot send that same message again; clone it without transferring request ownership.
        using var forwarded = new HttpRequestMessage(request.Method, builder.Uri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };
        foreach (var header in request.Headers)
        {
            forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        foreach (var option in request.Options)
        {
            forwarded.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }
        if (request.Content is not null)
        {
            forwarded.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            foreach (var header in request.Content.Headers)
            {
                forwarded.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
        var response = await innerClient.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        // The CLI validates the run ID and rejects follow before sending a request. Leave 400 bodies unread so
        // callers can handle invalid searches and distinguish user queries from dashboard probes.
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            return response;
        }

        try
        {
            await DashboardHistoryResolver.EnsureResponseAsync(response, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            innerClient.Dispose();
        }
        base.Dispose(disposing);
    }
}
