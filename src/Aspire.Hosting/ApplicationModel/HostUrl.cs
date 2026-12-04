// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting.Dcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents a URL on the host machine. When referenced in a container resource, localhost (including
/// <c>*.localhost</c> host names such as <c>*.dev.localhost</c>) and wildcard bind addresses will be replaced with the configured container host name.
/// </summary>
public record HostUrl(string Url) : IExpressionValue, IValueProvider, IManifestExpressionProvider
{
    // Goes into the manifest as a value, not an expression
    string IManifestExpressionProvider.ValueExpression => Url;

    // Returns the url
    ValueTask<string?> IValueProvider.GetValueAsync(CancellationToken cancellationToken) => ((IValueProvider)this).GetValueAsync(new(), cancellationToken);

    // Returns the url
    async ValueTask<string?> IValueProvider.GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken)
    {
        var networkContext = context.GetNetworkIdentifier();

        // HostUrl is a bit of a hack that is not modeled as an expression
        // So in this one case, we need to fix up the container host name 'manually'
        // Internally, this is only used for OTEL_EXPORTER_OTLP_ENDPOINT, but HostUrl
        // is public, so we don't control how it is used

        if (networkContext == KnownNetworkIdentifiers.LocalhostNetwork)
        {
            return new(Url);
        }

        var retval = Url;

        try
        {
            var uri = CreateUriBuilder(Url);
            if (IsLocalHost(uri.Host))
            {
                if (context.ExecutionContext?.IsRunMode == true)
                {
                    // HostUrl isn't modeled as an expression, so we have to find the appropriate allocated endpoint to use manually in the case we're running in a container.
                    // We're given a URL from the point of view of the host, so need to figure how to modify the URL to be correct from the point of view of the container.
                    // This could simply be replacing the hostname, but if the container tunnel is running, we may need to translate the port as well.
                    // Without doing this, we wouldn't be able to resolve the OTEL address correctly from a container as it currently depends on HostUrl rather than the dashboard endpoints.
                    var options = context.ExecutionContext.Services.GetRequiredService<IOptions<DcpOptions>>();

                    var infoService = context.ExecutionContext.Services.GetRequiredService<IDcpDependencyCheckService>();
                    var dcpInfo = await infoService.GetDcpInfoAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

                    var containerHostName = dcpInfo?.Containers?.ContainerHostName ?? KnownHostNames.DockerDesktopHostBridge;
                    var model = context.ExecutionContext.Services.GetService<DistributedApplicationModel>();
                    EndpointReference? targetEndpoint = null;

                    if (options.Value.EnableAspireContainerTunnel && model is { })
                    {
                        // If we're running with the container tunnel enabled, we need to lookup the port on the tunnel that corresponds to the
                        // target port on the host machine.

                        targetEndpoint = GetEndpointReference(model, uri.Port, networkContext);
                    }

                    if (targetEndpoint is { })
                    {
                        uri.Host = KnownHostNames.DefaultContainerTunnelHostName;
                        var port = await targetEndpoint.Property(EndpointProperty.Port).GetValueAsync(context, cancellationToken).ConfigureAwait(false);
                        uri.Port = int.Parse(port!, CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        uri.Host = containerHostName;
                    }

                    retval = uri.ToString();
                }
            }

            var hasEndingSlash = Url.EndsWith('/');

            // Remove trailing slash if we didn't have one before (UriBuilder always adds one)
            if (!hasEndingSlash && retval.EndsWith('/'))
            {
                retval = retval[..^1];
            }
        }
        catch (UriFormatException)
        {
            // This was a connection string style value instead of a URL. In that case we'll do a simple hostname replacement, but can't do anything about ports.
            var replacementHost = KnownHostNames.DockerDesktopHostBridge;
            if (context.ExecutionContext?.IsRunMode == true)
            {
                var options = context.ExecutionContext.Services.GetRequiredService<IOptions<DcpOptions>>();

                var infoService = context.ExecutionContext.Services.GetRequiredService<IDcpDependencyCheckService>();
                var dcpInfo = await infoService.GetDcpInfoAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

                replacementHost = options.Value.EnableAspireContainerTunnel ? KnownHostNames.DefaultContainerTunnelHostName : dcpInfo?.Containers?.ContainerHostName ?? KnownHostNames.DockerDesktopHostBridge;
            }

            // HostUrl was meant to only be used with valid URLs. However, this was not
            // previously enforced. So we need to handle the case where it's not a valid URL,
            // by falling back to a simple string replacement.
            retval = retval.Replace(KnownHostNames.Localhost, replacementHost, StringComparison.OrdinalIgnoreCase)
                         .Replace("127.0.0.1", replacementHost)
                         .Replace("[::1]", replacementHost)
                         .Replace("0.0.0.0", replacementHost)
                         .Replace("[::]", replacementHost)
                         .Replace("*:", replacementHost + ":", StringComparison.Ordinal)
                         .Replace("+:", replacementHost + ":", StringComparison.Ordinal);
        }

        return new(retval);
    }

    internal static bool TryGetLocalHostPort(string url, out int port)
    {
        port = 0;

        try
        {
            var uri = CreateUriBuilder(url);
            if (!IsLocalHost(uri.Host))
            {
                return false;
            }

            port = uri.Port;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the first host endpoint matching a port in the requested network context.
    /// </summary>
    internal static EndpointReference? GetEndpointReference(DistributedApplicationModel model, int port, NetworkIdentifier networkContext)
    {
        foreach (var resource in model.Resources.Where(resource => !resource.IsContainer()).OfType<IResourceWithEndpoints>())
        {
            var endpoint = resource.Annotations.OfType<EndpointAnnotation>().FirstOrDefault(endpoint => MatchesHostPort(endpoint, port));
            if (endpoint is not null)
            {
                return resource.GetEndpoint(endpoint.Name, networkContext);
            }
        }

        return null;
    }

    internal static bool MatchesHostPort(EndpointAnnotation endpoint, int port)
    {
        return endpoint.DefaultNetworkID == KnownNetworkIdentifiers.LocalhostNetwork && endpoint.Port == port;
    }

    private static UriBuilder CreateUriBuilder(string url)
    {
        // Listen URLs such as http://*:18889 and http://+:18889 use wildcard
        // authorities that UriBuilder cannot parse. Normalize only that authority,
        // preserving wildcard characters in paths and query strings.
        var schemeDelimiter = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeDelimiter >= 0)
        {
            var hostStart = schemeDelimiter + 3;
            var authority = url.AsSpan(hostStart);
            if (authority.Length > 0 && (authority[0] is '*' or '+') &&
                (authority.Length == 1 || authority[1] is ':' or '/' or '?' or '#'))
            {
                url = string.Concat(url.AsSpan(0, hostStart), KnownHostNames.Localhost, url.AsSpan(hostStart + 1));
            }
        }
        return new UriBuilder(url);
    }

    // Wildcard bind addresses refer to this host, just like loopback and *.localhost.
    private static bool IsLocalHost(string host) =>
        EndpointHostHelpers.IsLocalhostOrLocalhostTld(host) || host is "127.0.0.1" or "::1" or "[::1]" or "0.0.0.0" or "::" or "[::]";
}
