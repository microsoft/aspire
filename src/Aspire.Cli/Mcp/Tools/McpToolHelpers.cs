// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Otlp.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Mcp.Tools;

internal static class McpToolHelpers
{
    private const int MaxExceptionTypeNameLength = 128;

    private static readonly HashSet<string> s_sensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "access_token",
        "credential",
        "password",
        "key",
        "api_key",
        "apikey",
        "accountkey",
        "primarykey",
        "secondarykey",
        "sharedaccesskey",
        "subscriptionkey",
        "clientkey",
        "accesskey",
        "authkey",
        "devicekey",
        "secret",
        "sig",
        "signature",
        "code",
        "client_secret",
        "pwd",
        "passwd",
        "auth",
        "authorization",
        "jwt",
        "bearer",
        "sessionid",
        "sas"
    };

    public static async Task<(string apiToken, string apiBaseUrl, string? dashboardBaseUrl)> GetDashboardInfoAsync(IAuxiliaryBackchannelMonitor auxiliaryBackchannelMonitor, ILogger logger, CancellationToken cancellationToken)
    {
        var connection = await AppHostConnectionHelper.GetSelectedConnectionAsync(auxiliaryBackchannelMonitor, logger, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            logger.LogWarning("No Aspire AppHost is currently running");
            throw new McpProtocolException(McpErrorMessages.NoAppHostRunning, McpErrorCode.InternalError);
        }

        var dashboardInfo = await connection.GetDashboardInfoV2Async(cancellationToken).ConfigureAwait(false);
        if (dashboardInfo?.ApiBaseUrl is null || dashboardInfo.ApiToken is null)
        {
            logger.LogWarning("Dashboard API is not available");
            throw new McpProtocolException(McpErrorMessages.DashboardNotAvailable, McpErrorCode.InternalError);
        }

        var apiBaseUrl = DashboardUrls.NormalizeDashboardRequestUrl(dashboardInfo.ApiBaseUrl, stripLoginPath: false) ?? string.Empty;
        var dashboardBaseUrl = StripLoginPath(dashboardInfo.DashboardUrls.FirstOrDefault());

        return (dashboardInfo.ApiToken, apiBaseUrl, dashboardBaseUrl);
    }

    /// <summary>
    /// Strips the <c>/login</c> path segment and credentials from a dashboard URL
    /// returned by the AppHost. Other path segments and non-sensitive query values are preserved.
    /// </summary>
    internal static string? StripLoginPath(string? url) =>
        SanitizeUrl(
            url,
            stripLoginPath: true,
            normalizeLocalhost: false,
            removeDashboardLoginToken: true);

    /// <summary>
    /// Removes credentials and replaces AppHost-scoped <c>*.localhost</c> dashboard hostnames with <c>localhost</c>.
    /// </summary>
    /// <remarks>
    /// DNS resolvers typically don't implement RFC 6761 for localhost subdomains, so hosts
    /// like <c>dashboard.dev.localhost</c> fail to resolve when making HTTP requests.
    /// Rewriting to <c>localhost</c> ensures the CLI can reach the dashboard API.
    /// </remarks>
    internal static string NormalizeDashboardUrl(string url) =>
        SanitizeUrl(
            url,
            stripLoginPath: false,
            normalizeLocalhost: true,
            removeDashboardLoginToken: false) ?? string.Empty;

    /// <summary>
    /// Removes credentials from an absolute URL before it is returned by an MCP tool.
    /// </summary>
    internal static string? SanitizeUrl(string? url) =>
        SanitizeUrl(
            url,
            stripLoginPath: false,
            normalizeLocalhost: false,
            removeDashboardLoginToken: false,
            allowResourceSchemes: false);

    /// <summary>
    /// Sanitizes an absolute resource endpoint URI while preserving its non-file scheme.
    /// </summary>
    internal static string? SanitizeResourceUrl(string? url) =>
        SanitizeUrl(
            url,
            stripLoginPath: false,
            normalizeLocalhost: false,
            removeDashboardLoginToken: false,
            allowResourceSchemes: true);

    /// <summary>
    /// Removes credentials and dashboard login tokens before an outbound request URL is logged.
    /// </summary>
    internal static string? SanitizeDashboardRequestUrl(string? url) =>
        SanitizeUrl(
            url,
            stripLoginPath: false,
            normalizeLocalhost: false,
            removeDashboardLoginToken: true);

    /// <summary>
    /// Returns bounded exception metadata that is safe to include in diagnostics.
    /// </summary>
    internal static string GetBoundedExceptionDiagnostic(Exception exception)
    {
        var exceptionType = exception.GetType().Name;
        if (exceptionType.Length > MaxExceptionTypeNameLength)
        {
            exceptionType = exceptionType[..MaxExceptionTypeNameLength];
        }

        return exception is HttpRequestException { StatusCode: { } statusCode }
            ? $"{exceptionType}; HTTP {(int)statusCode} ({statusCode})"
            : exceptionType;
    }

    /// <summary>
    /// Maps a runtime resource state to the finite vocabulary exposed through MCP tools.
    /// </summary>
    internal static string? MapResourceState(string? state)
    {
        return state switch
        {
            null => null,
            "Active" or
            "Building" or
            "Exited" or
            "FailedToStart" or
            "Finished" or
            "NotStarted" or
            "Running" or
            "RuntimeUnhealthy" or
            "Starting" or
            "Stopping" or
            "UnresolvedParameters" or
            "ValueMissing" or
            "Waiting" => state,
            _ => "unknown"
        };
    }

    private static string? SanitizeUrl(
        string? url,
        bool stripLoginPath,
        bool normalizeLocalhost,
        bool removeDashboardLoginToken,
        bool allowResourceSchemes = false)
    {
        if (!(allowResourceSchemes
            ? TryCreateResourceUri(url, out var uri)
            : TryCreateHttpUri(url, out uri)))
        {
            return null;
        }

        // Dashboard login URLs look like:
        //   https://user:password@dashboard.localhost:18888/base/login?t=token&view=resources
        // User-info and sensitive query values must never cross the MCP boundary, while the
        // non-sensitive path and query values remain useful to clients.
        var isLoginPath = uri.AbsolutePath.EndsWith("/login", StringComparison.OrdinalIgnoreCase);
        var path = stripLoginPath && isLoginPath
            ? uri.AbsolutePath[..^"/login".Length]
            : uri.AbsolutePath;
        var builder = new UriBuilder(uri)
        {
            Host = normalizeLocalhost && IsLocalhostTld(uri.Host) ? "localhost" : uri.Host,
            Path = path,
            Query = SanitizeQuery(
                uri.Query,
                removeDashboardLoginToken: removeDashboardLoginToken || stripLoginPath || isLoginPath),
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty
        };

        var sanitizedUri = builder.Uri;
        if (sanitizedUri.AbsolutePath == "/")
        {
            return sanitizedUri.GetLeftPart(UriPartial.Authority) + sanitizedUri.Query + sanitizedUri.Fragment;
        }

        return sanitizedUri.AbsoluteUri;
    }

    private static bool TryCreateHttpUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(uri.Host);
    }

    private static bool TryCreateResourceUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            uri.Scheme != Uri.UriSchemeFile &&
            value.StartsWith($"{uri.Scheme}://", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(uri.Host) &&
            Uri.CheckHostName(uri.Host) != UriHostNameType.Unknown;
    }

    private static string SanitizeQuery(string query, bool removeDashboardLoginToken)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        var sanitizedQuery = new StringBuilder(query.Length);
        var queryWithoutPrefix = query.AsSpan(1);
        var groupStart = 0;

        // Preserve '&' as the original query-group boundary. For example:
        //   ?apikey=AB;cd=ef&view=resources
        // If any parameter-shaped semicolon segment is sensitive, retaining another part of
        // that group could expose a secret tail, so the whole "apikey=AB;cd=ef" group is removed.
        for (var index = 0; index <= queryWithoutPrefix.Length; index++)
        {
            if (index < queryWithoutPrefix.Length && queryWithoutPrefix[index] != '&')
            {
                continue;
            }

            var group = queryWithoutPrefix[groupStart..index];
            if (!ContainsSensitiveQueryParameter(group, removeDashboardLoginToken))
            {
                if (sanitizedQuery.Length > 0)
                {
                    sanitizedQuery.Append('&');
                }

                sanitizedQuery.Append(group);
            }

            groupStart = index + 1;
        }

        return sanitizedQuery.ToString();
    }

    private static bool ContainsSensitiveQueryParameter(
        ReadOnlySpan<char> group,
        bool removeDashboardLoginToken)
    {
        if (IsSensitiveQueryParameter(group, removeDashboardLoginToken))
        {
            return true;
        }

        for (var index = 0; index < group.Length; index++)
        {
            if (group[index] == ';' &&
                StartsQueryParameter(group, index + 1) &&
                IsSensitiveQueryParameter(group[(index + 1)..], removeDashboardLoginToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSensitiveQueryParameter(
        ReadOnlySpan<char> parameter,
        bool removeDashboardLoginToken)
    {
        var parameterEnd = parameter.IndexOf(';');
        if (parameterEnd >= 0)
        {
            parameter = parameter[..parameterEnd];
        }

        var separatorIndex = parameter.IndexOf('=');
        var encodedKey = separatorIndex >= 0 ? parameter[..separatorIndex] : parameter;
        var key = HttpUtility.UrlDecode(encodedKey.ToString());
        return IsSensitiveQueryKey(key) ||
            (removeDashboardLoginToken && string.Equals(key, "t", StringComparison.OrdinalIgnoreCase));
    }

    private static bool StartsQueryParameter(ReadOnlySpan<char> queryGroup, int startIndex)
    {
        var remaining = queryGroup[startIndex..];
        var endIndex = remaining.IndexOf(';');
        if (endIndex >= 0)
        {
            remaining = remaining[..endIndex];
        }

        var equalsIndex = remaining.IndexOf('=');
        return equalsIndex > 0;
    }

    private static bool IsSensitiveQueryKey(string? key)
    {
        if (key is null)
        {
            return false;
        }

        var normalizedKey = key.Replace('-', '_');
        return s_sensitiveQueryKeys.Contains(normalizedKey) ||
            normalizedKey.EndsWith("_token", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("Token", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("_credential", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("Credential", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("_password", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("Password", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("_key", StringComparison.OrdinalIgnoreCase) ||
            HasSensitiveCamelCaseSuffix(normalizedKey, "Key") ||
            normalizedKey.EndsWith("_secret", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("Secret", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("_sig", StringComparison.OrdinalIgnoreCase) ||
            HasSensitiveCamelCaseSuffix(normalizedKey, "Sig") ||
            normalizedKey.EndsWith("_signature", StringComparison.OrdinalIgnoreCase) ||
            normalizedKey.EndsWith("Signature", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasSensitiveCamelCaseSuffix(string key, string suffix)
    {
        if (!key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suffixStart = key.Length - suffix.Length;
        return suffixStart == 0 || key[suffixStart - 1] == '_' || char.IsUpper(key[suffixStart]);
    }

    private static bool IsLocalhostTld(string host)
    {
        return host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether a resource snapshot has the <c>resource.excludeFromMcp</c> property set to true.
    /// Resources with this property should be excluded from all MCP tool results.
    /// </summary>
    internal static bool IsExcludedFromMcp(ResourceSnapshot snapshot)
    {
        if (snapshot.Properties.TryGetValue(KnownProperties.Resource.ExcludeFromMcp, out var value) && value is not null)
        {
            if (value is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue<bool>(out var boolValue))
                {
                    return boolValue;
                }

                if (jsonValue.TryGetValue<string>(out var stringValue) && bool.TryParse(stringValue, out var parsedBool))
                {
                    return parsedBool;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the error message text for a resource that is excluded from MCP.
    /// </summary>
    internal static string GetResourceNotAvailableMessage(string resourceName) =>
        $"Resource '{resourceName}' is not available.";

    /// <summary>
    /// Gets resource snapshots from the backchannel and checks whether the specified resource is excluded from MCP.
    /// Returns an error <see cref="CallToolResult"/> if the resource is excluded, or <c>null</c> if it is not excluded.
    /// </summary>
    internal static async Task<CallToolResult?> CheckResourceExcludedAsync(
        IAuxiliaryBackchannelMonitor auxiliaryBackchannelMonitor,
        string resourceName,
        CancellationToken cancellationToken)
    {
        var excludedNames = await GetExcludedResourceNamesAsync(auxiliaryBackchannelMonitor, cancellationToken).ConfigureAwait(false);
        return CheckResourceExcluded(excludedNames, resourceName);
    }

    /// <summary>
    /// Checks whether the specified resource is excluded from MCP using an existing connection.
    /// Returns an error <see cref="CallToolResult"/> if the resource is excluded, or <c>null</c> if it is not excluded.
    /// </summary>
    internal static async Task<CallToolResult?> CheckResourceExcludedAsync(
        IAppHostAuxiliaryBackchannel connection,
        string resourceName,
        CancellationToken cancellationToken)
    {
        var excludedNames = await GetExcludedResourceNamesAsync(connection, cancellationToken).ConfigureAwait(false);
        return CheckResourceExcluded(excludedNames, resourceName);
    }

    /// <summary>
    /// Checks whether the specified resource is in a set of resource names excluded from MCP.
    /// Returns an error <see cref="CallToolResult"/> if the resource is excluded, or <c>null</c> if it is not excluded.
    /// </summary>
    internal static CallToolResult? CheckResourceExcluded(HashSet<string> excludedNames, string resourceName)
    {
        if (excludedNames.Contains(resourceName))
        {
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = GetResourceNotAvailableMessage(resourceName) }],
                IsError = true
            };
        }

        return null;
    }

    /// <summary>
    /// The longest resource filter, in query string characters, that a telemetry list query sends. Kestrel rejects a
    /// request line longer than 8 KB by default, and the dashboard keeps up to 10,000 resources, so a filter listing
    /// every resource that is not excluded can be too long for a dashboard that has seen many resource instances.
    /// </summary>
    internal const int MaxResourceFilterQueryLength = 4096;

    /// <summary>
    /// Gets the resources and limit of a dashboard query for the latest <paramref name="limit"/> traces or logs.
    /// </summary>
    /// <param name="requestedResources">The filters for the resource the caller requested, or <see langword="null"/> for all resources.</param>
    /// <param name="resources">The resources with telemetry, from the dashboard telemetry resources API.</param>
    /// <param name="excludedNames">The names of the resources excluded from MCP.</param>
    /// <param name="limit">The number of the latest items the caller asked for.</param>
    /// <remarks>
    /// Excluded resources must be left out by the dashboard query when the query is limited: filtering the response of
    /// a query for the latest N items would let newer items from excluded resources fill those N and hide older items
    /// from the other resources. The dashboard also counts only the matching items, so its total stays right.
    /// <para>
    /// The query lists the allowed resources rather than the excluded ones because the API only supports including
    /// resources. A resource that first sends telemetry after <paramref name="resources"/> was read is left out of
    /// that one query, which errs on the side of not returning telemetry instead of returning excluded telemetry.
    /// <see cref="GetTelemetryListAsync"/> handles the cases where the dashboard can't apply the query as intended.
    /// </para>
    /// <para>
    /// Exclusions match <see cref="ResourceInfoJson.Name"/>, the <c>service.name</c> of the telemetry, the same key
    /// the tools use to filter the excluded resources' spans and logs out of a response, which they still do.
    /// </para>
    /// </remarks>
    internal static TelemetryListQuery GetTelemetryListQuery(
        List<string>? requestedResources,
        IReadOnlyList<ResourceInfoJson> resources,
        HashSet<string> excludedNames,
        int limit)
    {
        if (requestedResources is not null)
        {
            return new TelemetryListQuery(requestedResources, limit, IsResourceRequested: true);
        }

        var notExcludedResources = GetTelemetryResourcesNotExcluded(resources, excludedNames);
        if (notExcludedResources is not null &&
            (GetResourceFilterQueryLength(notExcludedResources) > MaxResourceFilterQueryLength ||
                notExcludedResources.Any(IsIgnoredResourceFilter) ||
                !AreUniqueResourceFilters(notExcludedResources, resources)))
        {
            // The resources can't be listed in the request: the URL would be too long, or the dashboard would ignore
            // a name or reject one that matches more than one resource. Fall back to fetching every match without a
            // resource filter: the excluded resources are then filtered out of the response and the remaining items
            // counted.
            return new TelemetryListQuery(Resources: null, Limit: null, IsResourceRequested: false);
        }

        return new TelemetryListQuery(notExcludedResources, limit, IsResourceRequested: false);
    }

    /// <summary>
    /// Gets the traces or logs of a dashboard query, without those of the resources excluded from MCP.
    /// </summary>
    /// <param name="client">The dashboard API client.</param>
    /// <param name="query">The query from <see cref="GetTelemetryListQuery"/>.</param>
    /// <param name="itemsName">What the items are called in log messages.</param>
    /// <param name="getUrl">Gets the API URL for resource filters and a limit.</param>
    /// <param name="getItems">Gets the traces or logs from the response data.</param>
    /// <param name="filterExcluded">Removes the traces or logs of excluded resources.</param>
    /// <param name="countItems">Counts the traces or logs the limit applies to, to detect whether any was removed.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The items, and the total number of matches reported by the dashboard, or <see langword="null"/> when the items
    /// are every match and must be counted instead.
    /// </returns>
    /// <remarks>
    /// A limited query is repeated once without its limit when the dashboard didn't apply it only to items that can be
    /// returned. The repeated query returns every match, so it doesn't depend on what the dashboard filtered:
    /// <list type="bullet">
    /// <item>The dashboard rejects the listed resources with 404, because a new instance made one of the names
    /// ambiguous, or a resource was removed, after the resources were read.</item>
    /// <item>The response includes an item that comes only from excluded resources. The dashboard also matches a trace
    /// to the resource a client span calls, so an excluded resource's trace is selected when it calls a listed resource
    /// that recorded no span, such as a health check. An excluded resource can also first send telemetry after the
    /// resources were read, when the query had no resource filter.</item>
    /// </list>
    /// Such an item can't be detected when it is older than every returned item, and is then still counted in the total.
    /// </remarks>
    internal static async Task<(IList<T>? Items, int? TotalCount)> GetTelemetryListAsync<T>(
        HttpClient client,
        TelemetryListQuery query,
        string itemsName,
        Func<List<string>?, int, string> getUrl,
        Func<OtlpTelemetryDataJson?, IList<T>?> getItems,
        Func<IList<T>?, IList<T>?> filterExcluded,
        Func<IList<T>?, int> countItems,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // An empty filter would mean every resource to the dashboard, so when every resource with telemetry is
        // excluded there is nothing to query.
        if (query.Resources is { Count: 0 })
        {
            return (null, null);
        }

        while (true)
        {
            var url = getUrl(query.Resources, query.Limit ?? TelemetryCommandHelpers.MaxTelemetryLimit);

            logger.LogDebug("Fetching {ItemsName} from {Url}", itemsName, SanitizeDashboardRequestUrl(url));

            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);

            // A 404 for a resource the caller requested is reported to the caller.
            if (response.StatusCode == HttpStatusCode.NotFound && query is { IsResourceRequested: false, Resources: not null })
            {
                query = query.WithoutLimit();
                continue;
            }

            TelemetryCommandHelpers.EnsureTelemetryApiResponse(response);

            var apiResponse = await response.Content.ReadFromJsonAsync(OtlpJsonSerializerContext.Default.TelemetryApiResponse, cancellationToken).ConfigureAwait(false);
            var allItems = getItems(apiResponse?.Data);
            var items = filterExcluded(allItems);

            if (query.Limit is null)
            {
                // The response holds every match, and its total includes the items of excluded resources that were
                // just removed, so the remaining items are counted instead.
                return (items, null);
            }

            if (countItems(items) == countItems(allItems))
            {
                return (items, apiResponse?.TotalCount);
            }

            query = query.WithoutLimit();
        }
    }

    /// <summary>
    /// Gets the filter names of the resources with telemetry that are not excluded from MCP.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when no resource with telemetry is excluded, so the query doesn't need a resource filter.
    /// Otherwise the filter names of the resources that are not excluded, which is empty when every resource is excluded.
    /// </returns>
    internal static List<string>? GetTelemetryResourcesNotExcluded(IReadOnlyList<ResourceInfoJson> resources, HashSet<string> excludedNames)
    {
        if (excludedNames.Count == 0 || !resources.Any(r => excludedNames.Contains(r.Name)))
        {
            return null;
        }

        return resources
            .Where(r => !excludedNames.Contains(r.Name))
            .Select(r => TelemetryCommandHelpers.GetResourceFilterName(r.Name, r.InstanceId))
            .ToList();
    }

    // The dashboard resolves each filter with OtlpHelpers.ResolveResourceNameMatches and rejects the whole query with
    // 404 unless it matches exactly one resource. A composite name is unique unless it collides with another resource's
    // name, but a bare name for a resource without an instance ID also matches every instance of a resource with that
    // name, for example when one service sent telemetry both with and without service.instance.id.
    private static bool AreUniqueResourceFilters(List<string> resourceFilters, IReadOnlyList<ResourceInfoJson> resources)
    {
        var otlpResources = TelemetryCommandHelpers.ToOtlpResources(resources.ToList());
        return resourceFilters.All(filter => OtlpHelpers.ResolveResourceNameMatches(filter, otlpResources).Count == 1);
    }

    // The dashboard treats these names as no filter (see TelemetryApiService.TryResolveResourceForTelemetry), so a
    // resource with one of them can't be selected: alone it would select every resource, including excluded ones, and
    // with others it would be left out.
    private static bool IsIgnoredResourceFilter(string resourceFilter)
    {
        return string.IsNullOrWhiteSpace(resourceFilter) || string.Equals(resourceFilter, "null", StringComparison.OrdinalIgnoreCase);
    }

    // Each filter is sent as "&resource={escaped name}" (see DashboardUrls.AddResourceParams).
    private static int GetResourceFilterQueryLength(List<string> resourceFilters)
    {
        return resourceFilters.Sum(r => "&resource=".Length + Uri.EscapeDataString(r).Length);
    }

    /// <summary>
    /// Gets the set of resource names that are excluded from MCP.
    /// </summary>
    internal static async Task<HashSet<string>> GetExcludedResourceNamesAsync(
        IAuxiliaryBackchannelMonitor auxiliaryBackchannelMonitor,
        CancellationToken cancellationToken)
    {
        var connection = await AppHostConnectionHelper.GetSelectedConnectionAsync(auxiliaryBackchannelMonitor, NullLogger.Instance, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return [];
        }

        return await GetExcludedResourceNamesAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the set of resource names that are excluded from MCP using an existing connection.
    /// </summary>
    internal static async Task<HashSet<string>> GetExcludedResourceNamesAsync(
        IAppHostAuxiliaryBackchannel connection,
        CancellationToken cancellationToken)
    {
        var snapshots = await connection.GetResourceSnapshotsAsync(includeHidden: true, cancellationToken).ConfigureAwait(false);
        var excludedNames = new HashSet<string>(StringComparers.ResourceName);

        foreach (var snapshot in snapshots)
        {
            if (IsExcludedFromMcp(snapshot))
            {
                excludedNames.Add(snapshot.Name);
                if (snapshot.DisplayName is not null)
                {
                    excludedNames.Add(snapshot.DisplayName);
                }
            }
        }

        return excludedNames;
    }

    /// <summary>
    /// Reads an optional string argument. Non-string values are ignored, matching how the
    /// telemetry tools have always treated <c>resourceName</c> and <c>search</c>.
    /// </summary>
    internal static string? GetOptionalString(IReadOnlyDictionary<string, JsonElement>? arguments, string name)
    {
        return arguments?.TryGetValue(name, out var element) == true && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
    }

    /// <summary>
    /// Reports a structured log <c>search</c> argument with an invalid <c>severity:</c> qualifier to the caller. Without
    /// this check, the caller gets a generic dashboard error, or a misleading result from older dashboards.
    /// </summary>
    internal static void ValidateLogSearch(string? search)
    {
        if (TelemetryLogSearch.TryGetInvalidSeverity(search, out var invalidValue))
        {
            throw new McpProtocolException(
                $"Argument 'search' has an invalid severity value '{invalidValue}'. Valid values are: {string.Join(", ", TelemetryLogSeverity.Names)}.",
                McpErrorCode.InvalidParams);
        }
    }

    /// <summary>
    /// Reads an optional integer argument within an inclusive range, returning <paramref name="defaultValue"/>
    /// when the argument is omitted. Unlike the legacy string arguments, a wrong type or an out-of-range value
    /// is reported to the caller so an agent asking for less data is never silently given the default.
    /// </summary>
    internal static int GetOptionalInt32(IReadOnlyDictionary<string, JsonElement>? arguments, string name, int minimum, int maximum, int defaultValue)
    {
        if (arguments?.TryGetValue(name, out var element) != true)
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < minimum || value > maximum)
        {
            throw new McpProtocolException(
                string.Create(CultureInfo.InvariantCulture, $"Argument '{name}' must be an integer from {minimum} through {maximum}."),
                McpErrorCode.InvalidParams);
        }

        return value;
    }

    /// <summary>
    /// Reads an optional string argument that must match one of <paramref name="allowedValues"/>
    /// (case-insensitive). Returns the canonical allowed value, or <paramref name="defaultValue"/> when omitted.
    /// </summary>
    [return: NotNullIfNotNull(nameof(defaultValue))]
    internal static string? GetOptionalChoice(IReadOnlyDictionary<string, JsonElement>? arguments, string name, IReadOnlyList<string> allowedValues, string? defaultValue)
    {
        if (arguments?.TryGetValue(name, out var element) != true)
        {
            return defaultValue;
        }

        if (element.ValueKind == JsonValueKind.String &&
            element.GetString() is { } value &&
            allowedValues.FirstOrDefault(allowed => string.Equals(allowed, value, StringComparison.OrdinalIgnoreCase)) is { } match)
        {
            return match;
        }

        throw new McpProtocolException(
            $"Argument '{name}' must be one of: {string.Join(", ", allowedValues)}.",
            McpErrorCode.InvalidParams);
    }
}

/// <summary>
/// The resources and limit of a dashboard query made by a telemetry list MCP tool.
/// </summary>
/// <param name="Resources">
/// The resource filters to send, or <see langword="null"/> to query every resource. An empty list means every resource
/// with telemetry is excluded from MCP, so there is nothing to query: the dashboard would read it as no filter.
/// </param>
/// <param name="Limit">
/// The number of the latest items to fetch, or <see langword="null"/> to fetch every match because the response must be
/// filtered before the limit is applied. The dashboard's total count only describes the response when this is set.
/// </param>
/// <param name="IsResourceRequested">Whether the caller requested the resources, rather than the query listing those that are not excluded.</param>
internal readonly record struct TelemetryListQuery(List<string>? Resources, int? Limit, bool IsResourceRequested)
{
    /// <summary>
    /// Gets the query that fetches every match. The resources are kept only when the caller requested them: a list of
    /// the resources that are not excluded is only needed to apply a limit.
    /// </summary>
    public TelemetryListQuery WithoutLimit() => this with { Resources = IsResourceRequested ? Resources : null, Limit = null };
}
