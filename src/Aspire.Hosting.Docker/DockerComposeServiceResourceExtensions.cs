// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Docker;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;

internal static class DockerComposeServiceResourceExtensions
{
    internal static async Task<object> ProcessValueAsync(this DockerComposeServiceResource resource, object value, IConfiguration configuration, int uriEncodingDepth = 0)
    {
        while (true)
        {
            if (value is string s)
            {
                return EncodeUriComponent(s, uriEncodingDepth);
            }

            if (value is EndpointReference ep)
            {
                var referencedResource = resource.Parent.ResourceMapping[ep.Resource];

                var mapping = referencedResource.EndpointMappings[ep.EndpointName];

                return GetValue(mapping, EndpointProperty.Url, uriEncodingDepth);
            }

            if (value is ParameterResource param)
            {
                // ConfigureEnvFile callbacks still need the original parameter key even
                // when every reference to it uses :uri.
                var placeholder = param.AsEnvironmentPlaceholder(resource);
                return uriEncodingDepth == 0
                    ? placeholder
                    : resource.Parent.AddUriEncodedVariable(DockerComposeServiceExtensions.GetEnvironmentVariableName(param), uriEncodingDepth);
            }

            if (value is ConnectionStringReference cs)
            {
                value = cs.ConnectionStringExpression;
                continue;
            }

            if (value is IResourceWithConnectionString csrs)
            {
                value = csrs.ConnectionStringExpression;
                continue;
            }

            if (value is EndpointReferenceExpression epExpr)
            {
                // TLS state comes from the endpoint annotation; the compose port mapping does not track it.
                if (epExpr.Property == EndpointProperty.TlsEnabled)
                {
                    return epExpr.Endpoint.TlsEnabled ? bool.TrueString : bool.FalseString;
                }

                var referencedResource = resource.Parent.ResourceMapping[epExpr.Endpoint.Resource];

                var mapping = referencedResource.EndpointMappings[epExpr.Endpoint.EndpointName];

                if (epExpr.Property is EndpointProperty.BrowserOrigins or EndpointProperty.PrimaryBrowserOrigin)
                {
                    value = GetEndpointInput(epExpr, mapping);
                    continue;
                }

                return GetValue(mapping, epExpr.Property, uriEncodingDepth);
            }

            if (value is ReferenceExpression expr)
            {
                // Handle conditional expressions by resolving the condition to its
                // actual value. Docker Compose YAML cannot represent conditionals, so
                // the branch must be selected at generation time.
                if (expr.IsConditional)
                {
                    var conditionStr = await expr.Condition!.GetValueAsync(default).ConfigureAwait(false);

                    var branch = string.Equals(conditionStr, expr.MatchValue, StringComparison.OrdinalIgnoreCase)
                        ? expr.WhenTrue!
                        : expr.WhenFalse!;
                    value = branch;
                    continue;
                }

                if (expr is { Format: "{0}", ValueProviders.Count: 1 })
                {
                    uriEncodingDepth += GetUriEncodingDepth(expr.StringFormats[0]);
                    value = expr.ValueProviders[0];
                    continue;
                }

                // Encode the pieces of a connection string separately. Resolving the resource
                // itself at prepare time would wait for run-mode endpoint allocation, and
                // escaping the final string would turn Compose's ${...} inputs into literals.
                var args = new object[expr.ValueProviders.Count];
                for (var i = 0; i < args.Length; i++)
                {
                    var depth = uriEncodingDepth + GetUriEncodingDepth(expr.StringFormats[i]);
                    args[i] = await resource.ProcessValueAsync(expr.ValueProviders[i], configuration, depth).ConfigureAwait(false);
                }

                var format = uriEncodingDepth == 0 ? expr.Format : EncodeFormatLiterals(expr.Format, uriEncodingDepth);
                return string.Format(CultureInfo.InvariantCulture, format, args);
            }

            // If we don't know how to process the value, we just return it as an external reference
            if (value is IManifestExpressionProvider r)
            {
                var placeholder = r.AsEnvironmentPlaceholder(resource);
                return uriEncodingDepth == 0
                    ? placeholder
                    : resource.Parent.AddUriEncodedVariable(DockerComposeServiceExtensions.GetEnvironmentVariableName(r), uriEncodingDepth);
            }

            return value; // todo: we need to never get here really...
        }

        ParameterResource GetEndpointInput(EndpointReferenceExpression reference, DockerComposeServiceResource.EndpointMapping mapping)
        {
            if (!mapping.IsExternal || mapping.Scheme is not ("http" or "https"))
            {
                throw new NotSupportedException(
                    $"Docker Compose cannot provide browser origins for endpoint '{reference.Endpoint.EndpointName}' on resource '{reference.Endpoint.Resource.Name}' because it is not an external HTTP(S) endpoint. " +
                    "Reference an external HTTP(S) endpoint or supply an explicit origin parameter.");
            }

            return resource.Parent.EndpointInputs.GetOrAdd(reference, configuration, () => GetOriginDefault(mapping));
        }

        static string? GetOriginDefault(DockerComposeServiceResource.EndpointMapping mapping)
        {
            if (mapping.IsExternal && mapping.ExposedPort is int port && mapping.Scheme is "http" or "https")
            {
                var origin = BrowserOriginHelpers.GetOrigin(new UriBuilder(mapping.Scheme, "localhost", port).Uri);
                return origin;
            }

            return null;
        }
    }

    private static int GetUriEncodingDepth(string? format) => format switch
    {
        null or "" => 0,
        _ when format.Equals("uri", StringComparison.OrdinalIgnoreCase) => 1,
        _ => throw new NotSupportedException($"Docker Compose does not support the reference expression format '{format}'.")
    };

    internal static string EncodeUriComponent(string value, int depth)
    {
        for (var i = 0; i < depth; i++)
        {
            value = Uri.EscapeDataString(value);
        }

        return value;
    }

    private static string EncodeFormatLiterals(string format, int depth)
    {
        // ReferenceExpression emits indexed holes and doubles literal braces. For example,
        // "Host={0};Password={{{1}}}" must keep {0} and {1} while escaping the surrounding braces.
        var result = new StringBuilder();
        var position = 0;
        while (position < format.Length)
        {
            var next = format.AsSpan(position).IndexOfAny('{', '}');
            if (next != 0)
            {
                var end = next < 0 ? format.Length : position + next;
                result.Append(EncodeUriComponent(format[position..end], depth));
                position = end;
            }
            else if (position + 1 < format.Length && format[position + 1] == format[position])
            {
                result.Append(EncodeUriComponent(format[position].ToString(), depth));
                position += 2;
            }
            else
            {
                var end = format.IndexOf('}', position);
                if (format[position] != '{' || end < 0)
                {
                    throw new FormatException("Invalid reference expression format.");
                }

                result.Append(format, position, end - position + 1);
                position = end + 1;
            }
        }

        return result.ToString();
    }

    private static string GetValue(DockerComposeServiceResource.EndpointMapping mapping, EndpointProperty property, int uriEncodingDepth)
    {
        // The port is either digits or a Compose placeholder such as ${API_PORT}.
        // Escaping the placeholder would prevent Compose from substituting the port.
        return property switch
        {
            EndpointProperty.Url => EncodeUriComponent($"{mapping.Scheme}://{mapping.Host}:", uriEncodingDepth) + mapping.InternalPort,
            EndpointProperty.Host or EndpointProperty.IPV4Host => EncodeUriComponent(mapping.Host, uriEncodingDepth),
            EndpointProperty.Port or EndpointProperty.TargetPort => mapping.InternalPort,
            EndpointProperty.HostAndPort => EncodeUriComponent($"{mapping.Host}:", uriEncodingDepth) + mapping.InternalPort,
            EndpointProperty.Scheme => EncodeUriComponent(mapping.Scheme, uriEncodingDepth),
            _ => throw new NotSupportedException(),
        };
    }
}
