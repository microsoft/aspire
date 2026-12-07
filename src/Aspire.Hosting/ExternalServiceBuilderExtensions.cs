// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Diagnostics;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding external services to an application.
/// </summary>
public static class ExternalServiceBuilderExtensions
{
    /// <summary>
    /// Adds an external service resource to the distributed application with the specified URL.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="url">The URL of the external service.</param>
    /// <returns>An <see cref="IResourceBuilder{ExternalServiceResource}"/> instance.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addExternalService dispatcher export.")]
    public static IResourceBuilder<ExternalServiceResource> AddExternalService(this IDistributedApplicationBuilder builder, [ResourceName] string name, string url)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(url);

        if (!ExternalServiceResource.UrlIsValidForExternalService(url, out var uri, out var message))
        {
            throw new ArgumentException($"The external service URL '{url}' is invalid: {message}", nameof(url));
        }

        return AddExternalServiceImpl(builder, name, uri);
    }

    /// <summary>
    /// Adds an external service resource
    /// </summary>
    [AspireExport("addExternalService")]
    internal static IResourceBuilder<ExternalServiceResource> AddExternalServiceForPolyglot(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        [AspireUnion(typeof(string), typeof(Uri), typeof(IResourceBuilder<ParameterResource>))] object url)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(url);

        return url switch
        {
            string urlString => builder.AddExternalService(name, urlString),
            Uri uri => builder.AddExternalService(name, uri),
            IResourceBuilder<ParameterResource> urlParameter => builder.AddExternalService(name, urlParameter),
            _ => throw new ArgumentException("URL must be a string, Uri, or parameter resource builder.", nameof(url))
        };
    }

    /// <summary>
    /// Adds an external service resource to the distributed application with the specified URI.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="uri">The URI of the external service.</param>
    /// <returns>An <see cref="IResourceBuilder{ExternalServiceResource}"/> instance.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addExternalService dispatcher export.")]
    public static IResourceBuilder<ExternalServiceResource> AddExternalService(this IDistributedApplicationBuilder builder, [ResourceName] string name, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(uri);

        return AddExternalServiceImpl(builder, name, uri);
    }

    /// <summary>
    /// Adds an external service resource to the distributed application with the URL coming from the specified parameter.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="urlParameter">The parameter containing the URL of the external service.</param>
    /// <returns>An <see cref="IResourceBuilder{ExternalServiceResource}"/> instance.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addExternalService dispatcher export.")]
    public static IResourceBuilder<ExternalServiceResource> AddExternalService(this IDistributedApplicationBuilder builder, [ResourceName] string name, IResourceBuilder<ParameterResource> urlParameter)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(urlParameter);

        return AddExternalServiceImpl(builder, name, urlParameter: urlParameter.Resource);
    }

    private static IResourceBuilder<ExternalServiceResource> AddExternalServiceImpl(IDistributedApplicationBuilder builder, string name, Uri? uri = null, ParameterResource? urlParameter = null)
    {
        Debug.Assert(uri is not null || urlParameter is not null, "Either uri or urlParameter must be provided.");

        var resource = uri is not null
            ? new ExternalServiceResource(name, uri)
            : new ExternalServiceResource(name, urlParameter!);

        var resourceBuilder = builder.AddResource(resource)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "ExternalService",
                State = KnownResourceStates.Waiting,
                Properties = []
            })
            .ExcludeFromManifest();

        if (resource.Uri is not null)
        {
            resourceBuilder.WithUrl(resource.Uri.ToString());
        }
        else if (resource.UrlParameter is not null)
        {
            resourceBuilder.WithUrl(ReferenceExpression.Create($"{resource.UrlParameter}"));
        }

        // Subscribe to the InitializeResourceEvent to finish setting up the resource
        builder.Eventing.Subscribe<InitializeResourceEvent>(resource, static async (e, ct) =>
        {
            var resource = e.Resource as ExternalServiceResource;
            if (resource is not null)
            {
                var uri = resource.Uri;

                if (uri is null)
                {
                    // If the URI is not set, it means we are using a parameterized URL
                    string? url;
                    try
                    {
                        url = resource.UrlParameter is null
                                ? null
                                : await resource.UrlParameter.GetValueAsync(new ValueProviderContext
                                {
                                    ExecutionContext = e.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
                                    Caller = resource
                                }, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        e.Logger.LogError(ex, "Failed to get value for URL parameter '{ParameterName}'", resource.UrlParameter?.Name);

                        await e.Notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                        {
                            State = KnownResourceStates.FailedToStart
                        }).ConfigureAwait(false);

                        return;
                    }

                    if (!ExternalServiceResource.UrlIsValidForExternalService(url, out uri, out var message))
                    {
                        e.Logger.LogError("The value for URL parameter '{ParameterName}' is invalid: {Error}", resource.UrlParameter?.Name, message);

                        await e.Notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                        {
                            State = KnownResourceStates.FailedToStart
                        }).ConfigureAwait(false);

                        return;
                    }
                }

                Debug.Assert(uri is not null, "URI must be set at this point.");

                await e.Eventing.PublishAsync(new BeforeResourceStartedEvent(e.Resource, e.Services), ct).ConfigureAwait(false);

                await e.Notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    Properties = snapshot.Properties.SetResourceProperty(CustomResourceKnownProperties.Source, uri.Host),
                    // Add the URL if it came from a parameter as non-static URLs must be published by the owning custom resource
                    Urls = AddUrlIfNotPresent(snapshot.Urls, uri),
                    // Required in order for health checks to work
                    State = KnownResourceStates.Running
                }).ConfigureAwait(false);

                static ImmutableArray<UrlSnapshot> AddUrlIfNotPresent(ImmutableArray<UrlSnapshot> urlSnapshots, Uri uri)
                {
                    if (urlSnapshots.Any(u => string.Equals(u.Url, uri.ToString(), StringComparisons.Url)))
                    {
                        return urlSnapshots; // URL already exists, no need to add it again
                    }

                    return urlSnapshots.Add(new(Name: null, uri.ToString(), IsInternal: false));
                }
            }
        });

        return resourceBuilder;
    }

    /// <summary>
    /// Adds a health check to the external service resource.
    /// </summary>
    /// <param name="builder">The external service resource builder.</param>
    /// <param name="path">The relative path to use for the HTTP health check.</param>
    /// <param name="statusCode">The expected HTTP status code for a healthy response. Defaults to <c>200</c>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <remarks>
    /// <para>
    /// This method adds a health check to the health check service which polls the specified external service
    /// on a periodic basis. The address is based on the URL of the external service.
    /// A path for the health check request can be specified. The expected status code is set to <c>200</c> by default but a
    /// different one can be specified.
    /// </para>
    /// <para>
    /// When the external service URL is a static <see cref="ExternalServiceResource.Uri"/>, the health check is registered
    /// at configuration time and the HTTP or HTTPS scheme is validated when this method is called.
    /// </para>
    /// <para>
    /// When the URL comes from a <see cref="ExternalServiceResource.UrlParameter"/>, the final address is not known at
    /// configuration time. A <see cref="ParameterUriHealthCheck"/> is registered instead; it resolves the parameter with
    /// <see cref="ParameterResource.GetValueAsync(CancellationToken)"/> on each probe, validates the URL, and then performs
    /// the HTTP request.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withHttpHealthCheck export wrapper.")]
    public static IResourceBuilder<ExternalServiceResource> WithHttpHealthCheck(this IResourceBuilder<ExternalServiceResource> builder, string? path = null, int? statusCode = null)
    {
        if (path is not null && !Uri.IsWellFormedUriString(path, UriKind.Relative))
        {
            throw new ArgumentException($"The path '{path}' is not a valid relative URL.", nameof(path));
        }

        if (builder.Resource.UrlParameter is null)
        {
            if (builder.Resource.Uri is null)
            {
                throw new ArgumentException($"The URL for external service '{builder.Resource.Name}' is null.", nameof(builder));
            }
            else if (builder.Resource.Uri.Scheme != "http" && builder.Resource.Uri.Scheme != "https")
            {
                throw new ArgumentException($"The URL '{builder.Resource.Uri}' for external service '{builder.Resource.Name}' cannot be used for HTTP health checks because it has a non-HTTP scheme.", nameof(builder));
            }
        }

        Debug.Assert(builder.Resource.Uri is not null || builder.Resource.UrlParameter is not null, "Either Uri or UrlParameter must be provided.");

        statusCode ??= 200;

        var pathKey = path is not null ? $"_{path}" : string.Empty;
        var healthCheckKey = $"{builder.Resource.Name}_external{pathKey}_{statusCode}_check";

        builder.ApplicationBuilder.Services.AddHttpClient();
        builder.ApplicationBuilder.Services.SuppressHealthCheckHttpClientLogging(healthCheckKey);

        // Check if the external service uses a parameter for its URL
        if (builder.Resource.UrlParameter is not null)
        {
            // For parameter-based URLs, use the custom health check that resolves the URL asynchronously
            builder.ApplicationBuilder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
                healthCheckKey,
                serviceProvider => new ParameterUriHealthCheck(
                    builder.Resource.UrlParameter,
                    path,
                    statusCode.Value,
                    () => serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(healthCheckKey)),
                failureStatus: default,
                tags: default,
                timeout: default));
        }
        else
        {
            var uri = builder.Resource.Uri!;
            var targetUri = uri;
            if (path is not null)
            {
                targetUri = new Uri(uri, path);
            }

            // Use a custom health check wrapper for static URLs to provide friendly error messages
            builder.ApplicationBuilder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
                healthCheckKey,
                serviceProvider => new StaticUriHealthCheck(
                    targetUri,
                    statusCode.Value,
                    () => serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(healthCheckKey)),
                failureStatus: default,
                tags: default,
                timeout: default));
        }

        builder.WithHealthCheck(healthCheckKey);

        return builder;
    }

    /// <summary>
    /// Adds an HTTP health check to the external service for polyglot app hosts.
    /// </summary>
    [AspireExport("withExternalServiceHttpHealthCheck", MethodName = "withHttpHealthCheck")]
    internal static IResourceBuilder<ExternalServiceResource> WithHttpHealthCheckExport(this IResourceBuilder<ExternalServiceResource> builder, string? path = null, int? statusCode = null, string? endpointName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (endpointName is not null)
        {
            throw new InvalidOperationException("External services do not support endpointName for HTTP health checks.");
        }

        return builder.WithHttpHealthCheck(path, statusCode);
    }
}

/// <summary>
/// Helper methods for HTTP health check error messages.
/// </summary>
internal static class HttpHealthCheckHelpers
{
    internal static TimeSpan DefaultHttpTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets a friendly error message for the given exception.
    /// </summary>
    // HTTP probes use a separate internal timeout token. If the caller's token is canceled,
    // treat the failure as explicit cancellation; otherwise an operation cancellation is a timeout.
    public static string GetFriendlyErrorMessage(Uri uri, Exception exception, CancellationToken cancellationToken)
    {
        var sanitizedUri = SanitizeUri(uri);
        return exception switch
        {
            TaskCanceledException or OperationCanceledException when cancellationToken.IsCancellationRequested
                => $"Health check for {sanitizedUri} was canceled",
            TaskCanceledException or OperationCanceledException
                => $"Request to {sanitizedUri} timed out",
            HttpRequestException hre when hre.StatusCode.HasValue =>
                $"Request to {sanitizedUri} returned {(int)hre.StatusCode.Value} {hre.StatusCode.Value}",
            HttpRequestException => $"Failed to connect to {sanitizedUri}",
            _ => $"Health check failed for {sanitizedUri}"
        };
    }

    /// <summary>
    /// Strips userinfo (credentials) from a URI to avoid leaking secrets in health check descriptions.
    /// </summary>
    internal static string SanitizeUri(Uri uri)
    {
        return string.IsNullOrEmpty(uri.UserInfo)
            ? uri.ToString()
            : new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.ToString();
    }

    public static async Task<HealthCheckResult> CheckUriAsync(Uri uri, int expectedStatusCode, Func<HttpClient> httpClientFactory, HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutSource = new CancellationTokenSource(DefaultHttpTimeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token, cancellationToken);
            using var response = await httpClientFactory().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, linkedSource.Token).ConfigureAwait(false);

            return (int)response.StatusCode == expectedStatusCode
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, $"Request to {SanitizeUri(uri)} returned {(int)response.StatusCode} {response.StatusCode}");
        }
        catch (Exception ex)
        {
            var friendlyMessage = GetFriendlyErrorMessage(uri, ex, cancellationToken);
            return new HealthCheckResult(context.Registration.FailureStatus, friendlyMessage, ex);
        }
    }
}

/// <summary>
/// HTTP health check for static URIs.
/// </summary>
internal sealed class StaticUriHealthCheck : IHealthCheck
{
    private readonly Uri _uri;
    private readonly int _expectedStatusCode;
    private readonly Func<HttpClient> _httpClientFactory;

    public StaticUriHealthCheck(Uri uri, int expectedStatusCode, Func<HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _uri = uri;
        _expectedStatusCode = expectedStatusCode;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => await HttpHealthCheckHelpers.CheckUriAsync(_uri, _expectedStatusCode, _httpClientFactory, context, cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// HTTP health check that resolves URL from a parameter at runtime.
/// </summary>
internal sealed class ParameterUriHealthCheck : IHealthCheck
{
    private readonly ParameterResource _urlParameter;
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly string? _path;
    private readonly int _expectedStatusCode;

    public ParameterUriHealthCheck(ParameterResource urlParameter, string? path, int expectedStatusCode, Func<HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(urlParameter);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _urlParameter = urlParameter;
        _path = path;
        _expectedStatusCode = expectedStatusCode;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        Uri? targetUri = null;

        try
        {
            // Resolve the URL from the parameter asynchronously
            var urlValue = await _urlParameter.GetValueAsync(cancellationToken).ConfigureAwait(false);

            // Use ExternalServiceResource validation for the base URL
            if (!ExternalServiceResource.UrlIsValidForExternalService(urlValue, out var uri, out var message))
            {
                return HealthCheckResult.Unhealthy($"The URL from parameter '{_urlParameter.Name}' is invalid: {message}");
            }

            // Additional validation for health check: ensure HTTP/HTTPS scheme
            if (uri.Scheme != "http" && uri.Scheme != "https")
            {
                return HealthCheckResult.Unhealthy($"The URL from parameter '{_urlParameter.Name}' cannot be used for HTTP health checks because it has a non-HTTP scheme.");
            }

            // Apply path if specified
            if (_path is not null)
            {
                uri = new Uri(uri, _path);
            }

            targetUri = uri;

            return await HttpHealthCheckHelpers.CheckUriAsync(targetUri, _expectedStatusCode, _httpClientFactory, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (targetUri is not null)
            {
                var friendlyMessage = HttpHealthCheckHelpers.GetFriendlyErrorMessage(targetUri, ex, cancellationToken);
                return HealthCheckResult.Unhealthy(friendlyMessage, ex);
            }

            return new HealthCheckResult(context.Registration.FailureStatus, exception: ex);
        }
    }
}

/// <summary>
/// HTTP health check that resolves its URI from an endpoint.
/// </summary>
internal sealed class EndpointUriHealthCheck : IHealthCheck
{
    private readonly EndpointReference _endpoint;
    private readonly string _path;
    private readonly int _expectedStatusCode;
    private readonly Func<HttpClient> _httpClientFactory;

    public EndpointUriHealthCheck(EndpointReference endpoint, string path, int expectedStatusCode, Func<HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _endpoint = endpoint;
        _path = path;
        _expectedStatusCode = expectedStatusCode;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!_endpoint.Exists)
        {
            return HealthCheckResult.Unhealthy($"The endpoint '{_endpoint.EndpointName}' does not exist on the resource.");
        }

        Uri uri;
        try
        {
            var endpointValue = await _endpoint.GetValueAsync(cancellationToken).ConfigureAwait(false);
            if (endpointValue is null)
            {
                return HealthCheckResult.Unhealthy($"The endpoint '{_endpoint.EndpointName}' does not have a URL.");
            }

            var baseUri = new Uri(endpointValue, UriKind.Absolute);
            uri = new Uri(baseUri, _path);
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Failed to determine the URI for the health check.", ex);
        }

        try
        {
            // Endpoint health checks target the resource's own health endpoint, so they understand the Aspire
            // health check JSON format and can surface each individual check reported by the service.
            return await Health.AspireHttpHealthCheck.CheckUriAsync(uri, _expectedStatusCode, _httpClientFactory, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var friendlyMessage = HttpHealthCheckHelpers.GetFriendlyErrorMessage(uri, ex, cancellationToken);
            return HealthCheckResult.Unhealthy(friendlyMessage, ex);
        }
    }
}
