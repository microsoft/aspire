// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Yarp.ReverseProxy.Configuration;

namespace Aspire.Hosting.Yarp;

/// <summary>
/// Represents a route for YARP
/// </summary>
[AspireExport]
public class YarpRoute
{
    private readonly object? _syncRoot;

    internal YarpRoute(RouteConfig routeConfig)
    {
        RouteConfig = routeConfig;
    }

    internal YarpRoute(YarpCluster cluster, string routeId, string? path, object? syncRoot)
    {
        _syncRoot = syncRoot;
        RouteConfig = new RouteConfig
        {
            RouteId = routeId,
            ClusterId = cluster.ClusterConfig.ClusterId,
            Match = new RouteMatch { Path = path },
        };
    }

    internal bool IsProjectHosted => _syncRoot is not null;

    internal RouteConfig RouteConfig { get; private set; }

    internal void Configure(Func<RouteConfig, RouteConfig> configure)
    {
        if (_syncRoot is null)
        {
            RouteConfig = configure(RouteConfig);
            return;
        }

        lock (_syncRoot)
        {
            RouteConfig = configure(RouteConfig);
        }
    }
}

/// <summary>
/// Provides extension methods for configuring a YARP destination
/// </summary>
public static class YarpRouteExtensions
{
    /// <summary>
    /// Set the parameters used to match requests.
    /// </summary>
    /// <remarks>This overload is not available in polyglot app hosts. Use the DTO-based overload or the specific match helper methods instead.</remarks>
    [AspireExportIgnore(Reason = "RouteMatch is not ATS-compatible. Use the DTO-based overload or the specific match helper methods instead.")]
    public static YarpRoute WithMatch(this YarpRoute route, RouteMatch match)
    {
        var routeMatch = route.IsProjectHosted ? CopyMatch(match) : match;
        route.Configure(r => r with { Match = routeMatch });
        return route;
    }

    /// <summary>
    /// Set the parameters used to match requests.
    /// </summary>
    [AspireExport]
    internal static YarpRoute WithMatch(this YarpRoute route, YarpRouteMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);

        var routeMatch = ToRouteMatch(match, route.IsProjectHosted);
        route.Configure(r => r with { Match = routeMatch });
        return route;
    }

    #region RouteMatch helpers

    private static YarpRoute ConfigureMatch(this YarpRoute route, Func<RouteMatch, RouteMatch> match)
    {
        route.Configure(r => r with { Match = match(r.Match) });
        return route;
    }

    /// <summary>
    /// Only match requests with the given Path pattern.
    /// </summary>
    [AspireExport]
    public static YarpRoute WithMatchPath(this YarpRoute route, string path)
    {
        route.ConfigureMatch(match => match with { Path = path });
        return route;
    }

    /// <summary>
    /// Only match requests that use these optional HTTP methods. E.g. GET, POST.
    /// </summary>
    [AspireExport]
    public static YarpRoute WithMatchMethods(this YarpRoute route, params string[] methods)
    {
        var routeMethods = route.IsProjectHosted ? methods?.ToArray() : methods;
        route.ConfigureMatch(match => match with { Methods = routeMethods });
        return route;
    }

    /// <summary>
    /// Only match requests that contain all of these headers.
    /// </summary>
    /// <remarks>This overload is not available in polyglot app hosts. Use the DTO-based overload instead.</remarks>
    [AspireExportIgnore(Reason = "RouteHeader is not ATS-compatible. Use the DTO-based overload instead.")]
    public static YarpRoute WithMatchHeaders(this YarpRoute route, params RouteHeader[] headers)
    {
        var routeHeaders = route.IsProjectHosted ? headers.Select(CopyHeader).ToList() : headers.ToList();
        route.ConfigureMatch(match => match with { Headers = routeHeaders });
        return route;
    }

    /// <summary>
    /// Only match requests that contain all of these headers.
    /// </summary>
    [AspireExport]
    internal static YarpRoute WithMatchHeaders(this YarpRoute route, params YarpRouteHeaderMatch[] headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        var copyValues = route.IsProjectHosted;
        var routeHeaders = headers.Select(header => ToRouteHeader(header, copyValues)).ToList();
        route.ConfigureMatch(match => match with { Headers = routeHeaders });
        return route;
    }

    /// <summary>
    ///  Only match requests with the given Host header. Supports wildcards and ports.
    ///  For unicode host names, do not use punycode.
    /// </summary>
    [AspireExport]
    public static YarpRoute WithMatchHosts(this YarpRoute route, params string[] hosts)
    {
        route.ConfigureMatch(match => match with { Hosts = hosts.ToList() });
        return route;
    }

    /// <summary>
    ///  Only match requests that contain all of these query parameters.
    /// </summary>
    /// <remarks>This overload is not available in polyglot app hosts. Use the DTO-based overload instead.</remarks>
    [AspireExportIgnore(Reason = "RouteQueryParameter is not ATS-compatible. Use the DTO-based overload instead.")]
    public static YarpRoute WithMatchRouteQueryParameter(this YarpRoute route, params RouteQueryParameter[] queryParameters)
    {
        var routeParameters = route.IsProjectHosted ? queryParameters.Select(CopyQueryParameter).ToList() : queryParameters.ToList();
        route.ConfigureMatch(match => match with { QueryParameters = routeParameters });
        return route;
    }

    /// <summary>
    ///  Only match requests that contain all of these query parameters.
    /// </summary>
    [AspireExport]
    internal static YarpRoute WithMatchRouteQueryParameter(this YarpRoute route, params YarpRouteQueryParameterMatch[] queryParameters)
    {
        ArgumentNullException.ThrowIfNull(queryParameters);

        var copyValues = route.IsProjectHosted;
        var routeParameters = queryParameters.Select(parameter => ToRouteQueryParameter(parameter, copyValues)).ToList();
        route.ConfigureMatch(match => match with { QueryParameters = routeParameters });
        return route;
    }

    #endregion

    /// <summary>
    /// Set the order for the destination
    /// </summary>
    [AspireExport]
    public static YarpRoute WithOrder(this YarpRoute route, int? order)
    {
        route.Configure(r => r with { Order = order });
        return route;
    }

    /// <summary>
    /// Set the MaxRequestBodySize for the destination
    /// </summary>
    [AspireExport]
    public static YarpRoute WithMaxRequestBodySize(this YarpRoute route, long maxRequestBodySize)
    {
        route.Configure(r => r with { MaxRequestBodySize = maxRequestBodySize });
        return route;
    }

    /// <summary>
    /// Set the Metadata of the destination
    /// </summary>
    [AspireExport("withRouteMetadata", MethodName = "withMetadata")]
    public static YarpRoute WithMetadata(this YarpRoute route, IReadOnlyDictionary<string, string>? metadata)
    {
        var routeMetadata = route.IsProjectHosted ? YarpConfigurationBuilder.CopyMetadata(metadata) : metadata;
        route.Configure(r => r with { Metadata = routeMetadata });
        return route;
    }

    /// <summary>
    /// Set the Transforms of the destination
    /// </summary>
    [AspireExport]
    public static YarpRoute WithTransforms(this YarpRoute route, IReadOnlyList<IReadOnlyDictionary<string, string>>? transforms)
    {
        var routeTransforms = route.IsProjectHosted ? CopyTransforms(transforms) : transforms;
        route.Configure(r => r with { Transforms = routeTransforms });
        return route;
    }

    /// <summary>
    /// Add a new transform to the destination
    /// </summary>
    /// <remarks>This method is not available in polyglot app hosts. Use <see cref="WithTransforms"/> or the transform-specific helpers instead.</remarks>
    [AspireExportIgnore(Reason = "Action<IDictionary<string, string>> callbacks are not ATS-compatible.")]
    public static YarpRoute WithTransform(this YarpRoute route, Action<IDictionary<string, string>> createTransform)
    {
        ArgumentNullException.ThrowIfNull(createTransform);

        // Project callbacks must be able to configure YARP on another thread. Append to the
        // latest config after the callback so concurrent route changes are not lost.
        var capturedConfig = route.IsProjectHosted ? null : route.RouteConfig;
        var transform = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        createTransform(transform);
        var routeTransform = route.IsProjectHosted ? new Dictionary<string, string>(transform, StringComparer.OrdinalIgnoreCase) : transform;
        route.Configure(r => AppendTransform(capturedConfig ?? r, routeTransform));

        return route;
    }

    /// <summary>
    /// Add a new transform to the destination.
    /// </summary>
    [AspireExport]
    internal static YarpRoute WithTransform(this YarpRoute route, IReadOnlyDictionary<string, string> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);

        // Polyglot callbacks receive serialized values rather than a live mutable dictionary.
        var copiedTransform = route.IsProjectHosted ? CopyTransform() : null;
        route.Configure(r => AppendTransform(r, copiedTransform ?? CopyTransform()));

        return route;

        Dictionary<string, string> CopyTransform() => new(transform, StringComparer.OrdinalIgnoreCase);
    }

    private static RouteHeader ToRouteHeader(YarpRouteHeaderMatch header, bool copyValues)
    {
        ArgumentNullException.ThrowIfNull(header);

        return new RouteHeader
        {
            Name = header.Name,
            Values = copyValues ? header.Values?.ToArray() : header.Values,
            IsCaseSensitive = header.IsCaseSensitive,
            Mode = header.Mode,
        };
    }

    private static RouteMatch ToRouteMatch(YarpRouteMatch match, bool copyValues)
    {
        ArgumentNullException.ThrowIfNull(match);

        return new RouteMatch
        {
            Path = match.Path,
            Methods = copyValues ? match.Methods?.ToArray() : match.Methods,
            Hosts = copyValues ? match.Hosts?.ToArray() : match.Hosts,
            Headers = match.Headers?.Select(header => ToRouteHeader(header, copyValues)).ToList(),
            QueryParameters = match.QueryParameters?.Select(parameter => ToRouteQueryParameter(parameter, copyValues)).ToList(),
        };
    }

    private static RouteQueryParameter ToRouteQueryParameter(YarpRouteQueryParameterMatch queryParameter, bool copyValues)
    {
        ArgumentNullException.ThrowIfNull(queryParameter);

        return new RouteQueryParameter
        {
            Name = queryParameter.Name,
            Values = copyValues ? queryParameter.Values?.ToArray() : queryParameter.Values,
            IsCaseSensitive = queryParameter.IsCaseSensitive,
            Mode = queryParameter.Mode,
        };
    }

    internal static RouteMatch CopyMatch(RouteMatch match) => match is null ? null! : match with
    {
        Methods = match.Methods?.ToArray(),
        Hosts = match.Hosts?.ToArray(),
        Headers = match.Headers?.Select(CopyHeader).ToArray(),
        QueryParameters = match.QueryParameters?.Select(CopyQueryParameter).ToArray(),
    };

    internal static IReadOnlyList<IReadOnlyDictionary<string, string>>? CopyTransforms(IReadOnlyList<IReadOnlyDictionary<string, string>>? transforms) =>
        transforms?.Select(transform => YarpConfigurationBuilder.CopyMetadata(transform)!).ToArray();

    private static RouteHeader CopyHeader(RouteHeader header) =>
        header is null ? null! : header with { Values = header.Values?.ToArray() };

    private static RouteQueryParameter CopyQueryParameter(RouteQueryParameter parameter) =>
        parameter is null ? null! : parameter with { Values = parameter.Values?.ToArray() };

    private static RouteConfig AppendTransform(RouteConfig routeConfig, IReadOnlyDictionary<string, string> transform)
    {
        List<IReadOnlyDictionary<string, string>> transforms;
        if (routeConfig.Transforms is null)
        {
            transforms = new List<IReadOnlyDictionary<string, string>>();
        }
        else
        {
            transforms = new List<IReadOnlyDictionary<string, string>>(routeConfig.Transforms.Count + 1);
            transforms.AddRange(routeConfig.Transforms);
        }

        transforms.Add(transform);

        return routeConfig with { Transforms = transforms };
    }
}
