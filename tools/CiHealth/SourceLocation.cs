// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;

namespace CiHealth;

internal static class SourceLocation
{
    public const string GitHubUrl = "https://github.com/" + SeedConfig.Repository;

    public static void Validate(string? url, string? provider = null)
    {
        url ??= GitHubUrl;
        var uri = ParseHttps(url);
        if (uri.Host == "github.com" && provider is null or "github-actions")
        {
            if (url.Contains('?', StringComparison.Ordinal) ||
                !string.Equals(uri.AbsolutePath.TrimEnd('/'), "/" + SeedConfig.Repository, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The GitHub CI source URL must identify microsoft/aspire.");
            }
            return;
        }

        if (uri.Host == "dev.azure.com" && provider is null or "azure-devops")
        {
            _ = ParseAzureUrl(uri);
            throw AzureNotSupported();
        }

        throw new InvalidDataException("The CI source URL does not match a supported provider.");
    }

    internal static AzureLocation ReadAzure(JsonObject source)
    {
        var url = OptionalString(source, "url");
        var organization = OptionalString(source, "organization");
        var project = OptionalString(source, "project");
        var buildId = OptionalId(source, "build_id");
        var definitionId = OptionalId(source, "definition_id");
        if (url is not null)
        {
            if (organization is not null || project is not null || buildId is not null || definitionId is not null)
            {
                throw new InvalidDataException("Specify an Azure DevOps URL or separate organization, project, and ID fields, not both.");
            }
            return ParseAzureUrl(ParseHttps(url));
        }

        if (!IsScopePart(organization) || !IsScopePart(project) || (buildId is not null && definitionId is not null))
        {
            throw new InvalidDataException("An Azure DevOps source requires an organization and project, and at most one build_id or definition_id.");
        }
        return new(organization!, project!, buildId, definitionId);
    }

    internal static string? OptionalString(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node))
        {
            return null;
        }
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        throw new InvalidDataException($"The CI source field '{name}' must be a non-empty string.");
    }

    public static InvalidDataException AzureNotSupported() => new("Azure DevOps collection is not supported yet.");

    private static Uri ParseHttps(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            url.Contains('#', StringComparison.Ordinal))
        {
            throw new InvalidDataException("A CI source URL must be an HTTPS repository or project URL without credentials or a fragment.");
        }
        return uri;
    }

    private static AzureLocation ParseAzureUrl(Uri uri)
    {
        // Project: /org/project; build: /org/project/_build/results?buildId=123;
        // definition: /org/project/_build?definitionId=123.
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (uri.Host != "dev.azure.com" || parts.Length < 2)
        {
            throw BadAzureUrl();
        }
        var organization = Uri.UnescapeDataString(parts[0]);
        var project = Uri.UnescapeDataString(parts[1]);
        if (!IsScopePart(organization) || !IsScopePart(project))
        {
            throw BadAzureUrl();
        }

        if (parts.Length == 2 && !uri.OriginalString.Contains('?', StringComparison.Ordinal))
        {
            return new(organization, project, null, null);
        }
        if (parts.Length == 4 && parts[2] == "_build" && parts[3] == "results" && ReadQueryId(uri.Query, "buildId") is { } buildId)
        {
            return new(organization, project, buildId, null);
        }
        if (parts.Length == 3 && parts[2] == "_build" && ReadQueryId(uri.Query, "definitionId") is { } definitionId)
        {
            return new(organization, project, null, definitionId);
        }
        throw BadAzureUrl();
    }

    private static InvalidDataException BadAzureUrl() =>
        new("Use an Azure DevOps organization/project URL, a build results URL with buildId, or a pipeline URL with definitionId.");

    private static int? ReadQueryId(string query, string idKey)
    {
        int? id = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in query.TrimStart('?').Split('&'))
        {
            var separator = parameter.IndexOf('=');
            if (separator <= 0 || separator == parameter.Length - 1)
            {
                return null;
            }
            var key = parameter[..separator];
            if (!seen.Add(key))
            {
                return null;
            }
            if (key == idKey)
            {
                if (!int.TryParse(parameter.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
                {
                    return null;
                }
                id = value;
            }
            else if (key is not "view" and not "_a")
            {
                // The Azure web UI includes view selectors in copied links; these
                // do not identify the target and are never forwarded or stored.
                return null;
            }
        }
        return id;
    }

    private static int? OptionalId(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node))
        {
            return null;
        }
        if (node is JsonValue value && value.TryGetValue<int>(out var id) && id > 0)
        {
            return id;
        }
        throw new InvalidDataException($"The CI source field '{name}' must be a positive integer.");
    }

    private static bool IsScopePart(string? value) => !string.IsNullOrWhiteSpace(value) && value is not "." and not ".." &&
        !value.Any(character => char.IsControl(character) || character is '/' or '\\' or '?' or '#');

    internal sealed record AzureLocation(string Organization, string Project, int? BuildId, int? DefinitionId);
}
