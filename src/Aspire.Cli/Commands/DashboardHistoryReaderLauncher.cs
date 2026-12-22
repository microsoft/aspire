// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Bundles;
using Aspire.Cli.Layout;
using Aspire.Cli.Resources;
using Aspire.Hosting;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Commands;

internal sealed class DashboardHistoryReaderLauncher(
    IBundleService bundleService,
    LayoutProcessRunner processRunner)
{
    internal async Task<DashboardHistorySession> StartAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        // No user-facing command/status renderer runs here: stdout can be JSON.
        var dashboard = await DashboardLauncher.CreateAsync(bundleService, processRunner, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(DashboardCommandStrings.ManagedBinaryNotFound);
        try
        {
            var endpointCompletion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var apiKey = TokenGenerator.GenerateToken();
            var environment = new Dictionary<string, string>
            {
                ["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = dataDirectory,
                ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
                [DashboardConfigNames.DashboardApiPrimaryApiKeyName.EnvVarName] = apiKey,
                [DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName] = TokenGenerator.GenerateToken()
            };
            var process = await dashboard.StartAsync([], environment,
                new ChildProcessOptions
                {
                    Logger = NullLogger.Instance,
                    // Keep runtime/OS variables, but discard inherited configuration that could change the
                    // reader's data, auth, listeners, or diagnostics. Explicit reader settings are overlaid afterwards.
                    EnvironmentVariableFilter = IsReaderEnvironmentVariable,
                    StandardOutputCallback = line =>
                    {
                        // Consume "Now listening on: http://127.0.0.1:49213", optionally
                        // preceded by a logging prefix. Do not send credentials to other URLs.
                        const string marker = "Now listening on:";
                        var markerIndex = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                        if (markerIndex < 0)
                        {
                            return;
                        }
                        var endpoint = line[(markerIndex + marker.Length)..].Trim();
                        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
                            uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.Port > 0 &&
                            string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) &&
                            string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath == "/")
                        {
                            endpointCompletion.TrySetResult(endpoint);
                        }
                    },
                    DiscardStandardError = true
                },
                cancellationToken).ConfigureAwait(false);

            using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(startupTimeout.Token, cancellationToken);
            try
            {
                while (true)
                {
                    startup.Token.ThrowIfCancellationRequested();
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(DashboardCommandStrings.DashboardExitedUnexpectedError);
                    }
                    if (endpointCompletion.Task.IsCompleted)
                    {
                        var endpoint = await endpointCompletion.Task.ConfigureAwait(false);
                        // The temporary reader exits after the query, so its UI links would be dead.
                        return new DashboardHistorySession(endpoint, apiKey, displayUrl: null, dashboard);
                    }
                    await Task.WhenAny(endpointCompletion.Task, Task.Delay(50, startup.Token)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (startupTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(DashboardCommandStrings.DashboardStartTimedOut);
            }
        }
        catch
        {
            await dashboard.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static bool IsReaderEnvironmentVariable(string name)
    {
        // ASP.NET Core adds environment variables to app configuration three ways: unprefixed, and with the
        // ASPNETCORE_ and DOTNET_ prefixes removed. So ASPNETCORE_Dashboard__Api__AuthMode becomes Dashboard:Api:AuthMode
        // and applies whenever the unprefixed key isn't set. Remove one host prefix before matching.
        // https://learn.microsoft.com/aspnet/core/fundamentals/configuration/#default-application-configuration-sources
        // https://github.com/dotnet/aspnetcore/blob/main/src/DefaultBuilder/src/WebApplicationBuilder.cs
        var key = name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase) ? name["ASPNETCORE_".Length..]
            : name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ? name["DOTNET_".Length..]
            : name;

        // Keep product telemetry opt-outs so the reader honors them like any other Dashboard launch.
        if (string.Equals(key, KnownConfigNames.DashboardTelemetryOptOut, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, DashboardConfigNames.Legacy.DebugSessionTelemetryOptOutName.EnvVarName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, DashboardConfigNames.Legacy.DebugSessionTelemetryOptOutName.ConfigKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return key.StartsWith("ASPIRE_", StringComparison.OrdinalIgnoreCase) ||
            // Matches hierarchical DASHBOARD__ names and flat DASHBOARD_ legacy names (from DOTNET_DASHBOARD_*).
            key.StartsWith("DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("DOTNET_DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("LOGGING_", StringComparison.OrdinalIgnoreCase) ||
            // Environment variable names can also use ":" as the configuration separator.
            key.StartsWith("Dashboard:", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Logging:", StringComparison.OrdinalIgnoreCase) ||
            // The reader holds an API key, so it must listen only on the loopback URL set above. Kestrel binds every
            // endpoint in the "Kestrel" section (e.g. Kestrel__Endpoints__Public__Url) alongside the Dashboard's own.
            // https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/endpoints#configure-endpoints
            key.StartsWith("Kestrel__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Kestrel:", StringComparison.OrdinalIgnoreCase) ||
            // The reader's ASPNETCORE_URLS is set explicitly after filtering. Unix environment names are case-sensitive,
            // so an inherited aspnetcore_urls would otherwise sit beside it, and configuration keys aren't case-sensitive:
            // whichever the environment provider read last would win. HTTP_PORTS and HTTPS_PORTS are the other listener settings.
            // https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/endpoints#configure-endpoints
            string.Equals(key, "URLS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "HTTP_PORTS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "HTTPS_PORTS", StringComparison.OrdinalIgnoreCase) ||
            // Host filtering rejects requests whose Host header isn't listed, including the CLI's 127.0.0.1 requests.
            // https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/host-filtering
            string.Equals(key, "AllowedHosts", StringComparison.OrdinalIgnoreCase) ||
            // OTEL_EXPORTER_OTLP_ENDPOINT turns on the Dashboard's self-diagnostics export. A CLI run inside an Aspire
            // resource inherits it, and the reader would export spans for every history query to that endpoint.
            key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class DashboardHistorySession(
    string baseUrl,
    string? apiToken,
    string? displayUrl,
    DashboardLauncher? dashboard = null) : IAsyncDisposable
{
    private int _disposed;
    public string BaseUrl { get; } = baseUrl;
    public string? ApiToken { get; } = apiToken;
    // Null when Dashboard UI links would not show the queried run, so output omits them.
    public string? DisplayUrl { get; } = displayUrl;
    public string? RunId { get; set; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (dashboard is not null)
        {
            // The shared process primitive stops, awaits and verifies the owned tree using
            // its own bounded cleanup budget, independent of request cancellation.
            await dashboard.DisposeAsync().ConfigureAwait(false);
        }
    }
}
