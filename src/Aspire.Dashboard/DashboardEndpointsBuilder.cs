// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Dashboard.Api;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Shared;
using Aspire.Otlp.Serialization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard;

public static class DashboardEndpointsBuilder
{
    public static void MapDashboardHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks($"/{DashboardUrls.HealthBasePath}").AllowAnonymous();
    }

    public static void MapDashboardApi(this IEndpointRouteBuilder endpoints, DashboardOptions dashboardOptions)
    {
        IEndpointConventionBuilder builder;
        if (dashboardOptions.Frontend.AuthMode == FrontendAuthMode.BrowserToken)
        {
            builder = endpoints.MapPost("/api/validatetoken", async ([FromBody] ValidateTokenRequest request, HttpContext httpContext, IOptionsMonitor<DashboardOptions> dashboardOptions) =>
            {
                return await ValidateTokenMiddleware.TryAuthenticateAsync(request.Token, httpContext, dashboardOptions).ConfigureAwait(false);
            });

#if DEBUG
            // Available in local debug for testing.
            endpoints.MapGet("/api/signout", async (HttpContext httpContext) =>
            {
                await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.SignOutAsync(
                    httpContext,
                    CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
                httpContext.Response.Redirect("/");
            }).SkipStatusCodePages();
#endif
        }
        else
        {
            builder = endpoints.MapPostNotFound("/api/validatetoken");
        }
        builder.SkipStatusCodePages();

        if (dashboardOptions.Frontend.AuthMode == FrontendAuthMode.OpenIdConnect)
        {
            endpoints.MapPost("/authentication/logout", () => TypedResults.SignOut(authenticationSchemes: [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme])).SkipStatusCodePages();
        }

        endpoints.MapGet("/api/set-language", async (string? language, string? redirectUrl, [FromHeader(Name = "Accept-Language")] string? acceptLanguage, HttpContext httpContext) =>
        {
            if (string.IsNullOrEmpty(redirectUrl))
            {
                return Results.BadRequest();
            }

            // The passed in language should be one of the localized cultures.
            var newLanguage = GlobalizationHelpers.OrderedLocalizedCultures.SingleOrDefault(c => string.Equals(c.Name, language, StringComparisons.CultureName));
            if (newLanguage == null)
            {
                return Results.BadRequest();
            }

            if (!GlobalizationHelpers.ExpandedLocalizedCultures.TryGetValue(newLanguage.Name, out var availableCultures))
            {
                return Results.BadRequest();
            }

            // The passed in language is one of the supported localized cultures. e.g. en, fr, de, etc.
            // However, if the browser specifies a culture via accept-language header that is compatible with the language, then we want to use that.
            // For example, the new language is "en" and accept-language is "en-GB", then we want to use "en-GB".
            RequestCulture? requestCulture = null;
            if (acceptLanguage != null)
            {
                requestCulture = await GlobalizationHelpers.ResolveSetCultureToAcceptedCultureAsync(acceptLanguage, availableCultures).ConfigureAwait(false);
            }
            requestCulture ??= new RequestCulture(newLanguage.Name, newLanguage.Name);

            var cookieOptions = new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1), // consistent with theme cookie expiry
                // The culture cookie is only read on the server by the request localization middleware.
                HttpOnly = true,
                SameSite = SameSiteMode.Lax
            };

            // Only mark the cookie Secure when the request was made over HTTPS. The dashboard is commonly served over
            // plain HTTP, e.g. http://localhost or a standalone container on http://host:18888. Browsers silently drop
            // Secure cookies set from a non-localhost HTTP origin, which would break language selection.
            // IsHttps honors X-Forwarded-Proto when forwarded headers are enabled, so cookies set behind a
            // TLS-terminating reverse proxy are also Secure. This matches the dashboard auth cookies (SameAsRequest).
            if (httpContext.Request.IsHttps)
            {
                cookieOptions.Secure = true;
            }

            httpContext.Response.Cookies.Append(
                CookieRequestCultureProvider.DefaultCookieName,
                CookieRequestCultureProvider.MakeCookieValue(requestCulture),
                cookieOptions);

            return Results.LocalRedirect(redirectUrl);
        }).SkipStatusCodePages();

    }

    public static void MapTelemetryApi(this IEndpointRouteBuilder endpoints, DashboardOptions dashboardOptions)
    {
        // Check if API is disabled
        if (dashboardOptions.Api.Disabled.GetValueOrDefault())
        {
            endpoints.MapGetNotFound("/api/telemetry/{*path}").SkipStatusCodePages();
            endpoints.MapPostNotFound("/api/telemetry/{*path}").SkipStatusCodePages();
            return;
        }

        var group = endpoints.MapGroup("/api/telemetry")
            .RequireAuthorization(ApiAuthenticationHandler.PolicyName)
            .SkipStatusCodePages();
        group.AddEndpointFilter(async (context, next) =>
        {
            var path = context.HttpContext.Request.Path.Value!;
            if (path.EndsWith("/validateToken", StringComparison.Ordinal) ||
                path.EndsWith("/startup-status", StringComparison.Ordinal) ||
                path.EndsWith("/runs", StringComparison.Ordinal) || path.Contains("/runs/", StringComparison.Ordinal))
            {
                return await next(context).ConfigureAwait(false);
            }
            var selection = context.HttpContext.RequestServices.GetRequiredService<TelemetryRunSelection>();
            try
            {
                if (selection.Select(context.HttpContext) is { } error)
                {
                    return error;
                }
                var result = await next(context).ConfigureAwait(false);
                return result is IResult response ? selection.HoldLease(response) : result;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILogger<TelemetryRunSelection>>()
                    .LogError(ex, "Failed to read Dashboard run telemetry.");
                if (ex is DashboardRunSchemaException)
                {
                    return TelemetryRunSelection.Problem(409, "run_schema_incompatible", "The retained database schema does not match its metadata.");
                }
                return TelemetryRunSelection.Problem(500, "run_read_failed", "The retained run could not be read.");
            }
            finally
            {
                selection.Release();
            }
        });

        group.MapGet("/runs", ([FromQuery] string? appHostPath, DashboardRunStore store, ILogger<DashboardRunStore> logger) =>
        {
            try
            {
                return Results.Json(DashboardRunHistory.ReadRuns(store.DataDirectory, appHostPath).ToArray(), DashboardRunHistory.CatalogJson.DashboardRunInfoArray);
            }
            catch (ArgumentException ex)
            {
                return TelemetryRunSelection.Problem(400, "invalid_apphost_path", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Failed to read retained run catalog.");
                return TelemetryRunSelection.Problem(500, "run_catalog_failed", "The retained run catalog could not be read.");
            }
        });
        group.MapGet("/runs/{runId}", (string runId, DashboardRunStore store, ILogger<DashboardRunStore> logger) =>
        {
            try
            {
                var metadata = DashboardRunHistory.ReadRun(store.DataDirectory, runId, null);
                return metadata is null
                    ? TelemetryRunSelection.Problem(404, "run_not_found", $"Run '{runId}' was not found.")
                    : Results.Json(DashboardRunHistory.ToInfo(metadata), DashboardRunHistory.CatalogJson.DashboardRunInfo);
            }
            catch (ArgumentException ex)
            {
                return TelemetryRunSelection.Problem(400, "invalid_run_id", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Failed to read retained run metadata.");
                return TelemetryRunSelection.Problem(500, "run_catalog_failed", "The retained run metadata could not be read.");
            }
        });
        group.MapGet("/startup-status", (DashboardRunStore store) =>
            Results.Json(new DashboardStartupStatus(store.RunId, store.DataDirectory),
                DashboardStartupStatusJsonContext.Default.DashboardStartupStatus));

        group.MapGet("/console-logs", async (TelemetryRunSelection selection,
            [FromQuery] string[]? resource, [FromQuery] string? search, [FromQuery] int? limit,
            [FromQuery] bool? includeHidden, [FromQuery] bool? fromStart, CancellationToken cancellationToken) =>
        {
            var repository = selection.ResourceRepository;
            var allResources = repository.GetResources();
            var resources = allResources.Where(r => !r.IsResourceHidden(includeHidden == true)).ToArray();
            if (resource is { Length: > 0 } && resource.Any(name => !resources.Any(r =>
                string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(r.DisplayName, name, StringComparison.OrdinalIgnoreCase))))
            {
                return TelemetryRunSelection.Problem(404, "resource_not_found", "No resource with the specified name was found.");
            }
            var names = resources.Where(r => resource is not { Length: > 0 } ||
                resource.Any(name => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(r.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.Name).ToArray();
            if (limit is < 0)
            {
                return TelemetryRunSelection.Problem(400, "invalid_limit", "Limit must not be negative.");
            }
            var logs = repository is SqliteResourceRepository sqlite
                ? await sqlite.GetConsoleLogSnapshotAsync(allResources, names, search, limit ?? 200, fromStart == true, cancellationToken).ConfigureAwait(false)
                : [];
            return Results.Json(new ConsoleLogsSnapshot(logs), ConsoleLogsSnapshotJsonContext.Default.ConsoleLogsSnapshot);
        });

        // POST /api/telemetry/validateToken - Exchange a browser token for the telemetry API key.
        // Returns the API key if the token is valid and the API uses key-based auth, or null if unsecured.
        // Returns 401 if the token is invalid, 404 if the telemetry API is not enabled.
        group.MapPost("/validateToken", ([FromBody] TelemetryValidateTokenRequest request, IOptionsMonitor<DashboardOptions> optionsMonitor) =>
        {
            var currentOptions = optionsMonitor.CurrentValue;

            // Validate the browser token
            if (currentOptions.Frontend.AuthMode != FrontendAuthMode.BrowserToken)
            {
                return Results.Unauthorized();
            }

            var expectedBrowserTokenBytes = currentOptions.Frontend.GetBrowserTokenBytes();
            if (expectedBrowserTokenBytes is null || !CompareHelpers.CompareKey(expectedBrowserTokenBytes, request.Token))
            {
                return Results.Unauthorized();
            }

            // Token is valid — return the API key (null if unsecured)
            var apiKey = currentOptions.Api.AuthMode == ApiAuthMode.ApiKey
                ? currentOptions.Api.PrimaryApiKey
                : null;

            return Results.Json(new TelemetryValidateTokenResponse(apiKey), OtlpJsonSerializerContext.Default.TelemetryValidateTokenResponse);
        }).AllowAnonymous();

        // GET /api/telemetry/resources - List resources that have telemetry data
        group.MapGet("/resources", (TelemetryApiService service) =>
        {
            var resources = service.GetResources();
            return Results.Json(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        });

        // GET /api/telemetry/spans - List spans in OTLP JSON format (with optional streaming via ?follow=true)
        // Supports multiple resource names: ?resource=app1&resource=app2
        group.MapGet("/spans", async (
            TelemetryApiService service,
            HttpContext httpContext,
            [FromQuery] string[]? resource,
            [FromQuery] string? traceId,
            [FromQuery] bool? hasError,
            [FromQuery] int? limit,
            [FromQuery] bool? follow,
            [FromQuery] string? search,
            CancellationToken cancellationToken) =>
        {
            if (ValidateLimit(limit) is { } invalidLimitResult)
            {
                return invalidLimitResult;
            }

            TelemetryApiResponse? response;
            try
            {
                if (follow == true)
                {
                    // Creating the stream checks the search, so an invalid one is returned as a 400 before streaming starts.
                    var spans = service.FollowSpansAsync(resource, traceId, hasError, search, cancellationToken);
                    await StreamNdjsonAsync(httpContext, spans, cancellationToken).ConfigureAwait(false);
                    return Results.Empty;
                }

                response = await service.GetSpansAsync(resource, traceId, hasError, limit, cancellationToken, search).ConfigureAwait(false);
            }
            catch (InvalidTelemetrySearchException ex)
            {
                return InvalidSearch(ex);
            }

            if (response is null)
            {
                return Results.NotFound(new ProblemDetails
                {
                    Title = "Resource not found",
                    Detail = $"No resource with specified name(s) was found.",
                    Status = StatusCodes.Status404NotFound,
                    Extensions = { ["code"] = "resource_not_found" }
                });
            }
            return Results.Json(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        });

        // GET /api/telemetry/logs - List logs in OTLP JSON format (with optional streaming via ?follow=true)
        // Supports multiple resource names: ?resource=app1&resource=app2
        group.MapGet("/logs", async (
            TelemetryApiService service,
            HttpContext httpContext,
            [FromQuery] string[]? resource,
            [FromQuery] string? traceId,
            [FromQuery] string? severity,
            [FromQuery] int? limit,
            [FromQuery] bool? follow,
            [FromQuery] string? search,
            CancellationToken cancellationToken) =>
        {
            if (ValidateLimit(limit) is { } invalidLimitResult)
            {
                return invalidLimitResult;
            }

            // Validate before the follow branch: once streaming starts the response headers are sent and a 400
            // can no longer be returned.
            if (!TryParseMinimumSeverity(severity, out var minimumSeverity, out var invalidSeverityResult))
            {
                return invalidSeverityResult;
            }

            TelemetryApiResponse? response;
            try
            {
                if (follow == true)
                {
                    // Creating the stream checks the search, so an invalid one is returned as a 400 before streaming starts.
                    var logs = service.FollowLogsAsync(resource, traceId, minimumSeverity, search, cancellationToken);
                    await StreamNdjsonAsync(httpContext, logs, cancellationToken).ConfigureAwait(false);
                    return Results.Empty;
                }

                response = await service.GetLogsAsync(resource, traceId, minimumSeverity, limit, cancellationToken, search).ConfigureAwait(false);
            }
            catch (InvalidTelemetrySearchException ex)
            {
                return InvalidSearch(ex);
            }

            if (response is null)
            {
                return Results.NotFound(new ProblemDetails
                {
                    Title = "Resource not found",
                    Detail = $"No resource with specified name(s) was found.",
                    Status = StatusCodes.Status404NotFound,
                    Extensions = { ["code"] = "resource_not_found" }
                });
            }
            return Results.Json(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        });

        // GET /api/telemetry/traces - List traces in OTLP JSON format (snapshot only, no streaming)
        // Supports multiple resource names: ?resource=app1&resource=app2
        group.MapGet("/traces", async (
            TelemetryApiService service,
            [FromQuery] string[]? resource,
            [FromQuery] bool? hasError,
            [FromQuery] int? limit,
            [FromQuery] string? search,
            CancellationToken cancellationToken) =>
        {
            if (ValidateLimit(limit) is { } invalidLimitResult)
            {
                return invalidLimitResult;
            }

            TelemetryApiResponse? response;
            try
            {
                response = await service.GetTracesAsync(resource, hasError, limit, cancellationToken, search).ConfigureAwait(false);
            }
            catch (InvalidTelemetrySearchException ex)
            {
                return InvalidSearch(ex);
            }

            if (response is null)
            {
                return Results.NotFound(new ProblemDetails
                {
                    Title = "Resource not found",
                    Detail = $"No resource with specified name(s) was found.",
                    Status = StatusCodes.Status404NotFound,
                    Extensions = { ["code"] = "resource_not_found" }
                });
            }
            return Results.Json(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        });

        // GET /api/telemetry/traces/{traceId} - Get a specific trace with all spans in OTLP format
        group.MapGet("/traces/{traceId}", (
            TelemetryApiService service,
            string traceId) =>
        {
            var response = service.GetTrace(traceId);
            if (response is null)
            {
                return Results.NotFound(new ProblemDetails
                {
                    Title = "Trace not found",
                    Detail = $"No trace with ID '{traceId}' was found.",
                    Status = StatusCodes.Status404NotFound,
                    Extensions = { ["code"] = "trace_not_found" }
                });
            }
            return Results.Json(response, OtlpJsonSerializerContext.Default.TelemetryApiResponse);
        });
    }

    private static IResult? ValidateLimit(int? limit)
    {
        if (limit is <= 0)
        {
            return Results.BadRequest(new ProblemDetails
            {
                Title = "Invalid limit",
                Detail = "The limit value must be greater than 0.",
                Status = StatusCodes.Status400BadRequest
            });
        }

        return null;
    }

    private static bool TryParseMinimumSeverity(string? severity, out LogLevel? minimumSeverity, [NotNullWhen(false)] out IResult? errorResult)
    {
        // An omitted or empty value means no severity filter.
        if (string.IsNullOrEmpty(severity))
        {
            minimumSeverity = null;
            errorResult = null;
            return true;
        }

        // Reject an unknown level rather than ignoring it: ignoring it would turn a typo such as "Warnng"
        // into a query that returns logs of every level.
        if (!TelemetryLogSeverity.TryParse(severity, out var level))
        {
            minimumSeverity = null;
            errorResult = Results.BadRequest(new ProblemDetails
            {
                Title = "Invalid severity",
                Detail = $"The severity value '{severity}' is not valid. Valid values are: {string.Join(", ", TelemetryLogSeverity.Names)}.",
                Status = StatusCodes.Status400BadRequest
            });
            return false;
        }

        minimumSeverity = level;
        errorResult = null;
        return true;
    }

    private static IResult InvalidSearch(InvalidTelemetrySearchException exception)
    {
        // The message names the filter and why it can't match, for example:
        //   The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: ...
        // The CLI and MCP tools show it to the user, so it is the only description of the search rules they need.
        return Results.BadRequest(new ProblemDetails
        {
            Title = "Invalid search",
            Detail = exception.Message,
            Status = StatusCodes.Status400BadRequest
        });
    }

    private static async Task StreamNdjsonAsync(HttpContext httpContext, IAsyncEnumerable<string> items, CancellationToken cancellationToken)
    {
        // Set headers for NDJSON streaming:
        // - application/x-ndjson: Standard content type for newline-delimited JSON
        // - no-cache: Prevent caching of streaming response
        // - X-Accel-Buffering: no: Disable nginx buffering for real-time streaming
        httpContext.Response.ContentType = "application/x-ndjson";
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            // Send response headers before waiting for the first item. Kestrel otherwise holds the headers
            // until the first body write, and a follow request with no matching telemetry (for example, an
            // idle app or a severity filter with no matches) can wait indefinitely for that write. Clients
            // that read headers first, such as the Aspire CLI, then fail with an HTTP timeout even though
            // the dashboard is healthy.
            await httpContext.Response.StartAsync(cancellationToken).ConfigureAwait(false);
            await httpContext.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

            await foreach (var json in items.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await httpContext.Response.WriteAsync(json, cancellationToken).ConfigureAwait(false);
                await httpContext.Response.WriteAsync("\n", cancellationToken).ConfigureAwait(false);
                await httpContext.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected - this is expected, exit cleanly
        }
    }
}

/// <param name="Token">The browser token to validate.</param>
internal sealed record ValidateTokenRequest(string Token);
