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
                    // Keep runtime/OS variables, but discard inherited Aspire, Dashboard, and logging
                    // configuration. Explicit reader and bundle settings are overlaid afterwards.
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
                        return new DashboardHistorySession(endpoint, apiKey, dashboard);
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

    internal static bool IsReaderEnvironmentVariable(string name) =>
        name.StartsWith("ASPIRE_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DOTNET_DASHBOARD_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("LOGGING_", StringComparison.OrdinalIgnoreCase) ||
        IsListenerEnvironmentVariable(name);

    // The reader holds an API key, so it must listen only on the loopback URL set above. ASP.NET Core reads
    // configuration from unprefixed, DOTNET_ and ASPNETCORE_ environment variables, and Kestrel binds every
    // endpoint in the "Kestrel" section (e.g. Kestrel__Endpoints__Public__Url) alongside the Dashboard's own.
    // https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/endpoints#configure-endpoints
    private static bool IsListenerEnvironmentVariable(string name)
    {
        var key = name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase) ? name["ASPNETCORE_".Length..]
            : name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ? name["DOTNET_".Length..]
            : name;

        return key.StartsWith("Kestrel__", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Kestrel:", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class DashboardHistorySession(
    string baseUrl,
    string? apiToken,
    DashboardLauncher? dashboard = null) : IAsyncDisposable
{
    private int _disposed;
    public string BaseUrl { get; } = baseUrl;
    public string? ApiToken { get; } = apiToken;
    public string? DisplayUrl => dashboard is null ? BaseUrl : null;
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
