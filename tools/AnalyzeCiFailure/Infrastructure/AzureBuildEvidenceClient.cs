// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnalyzeCiFailure;

internal sealed partial record AzureBuildLink(string Organization, string Project, int Id)
{
    internal string ResultsUrl => $"https://dev.azure.com/{Organization}/{Uri.EscapeDataString(Project)}/_build/results?buildId={Id.ToString(CultureInfo.InvariantCulture)}";

    internal static AzureBuildLink Parse(string value)
    {
        // Match the original spelling, before URI normalization can remove dot segments or hide selectors.
        var match = value.Length <= 1024 ? BuildResultsPattern().Match(value) : Match.Empty;
        if (!match.Success || !int.TryParse(match.Groups["id"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            throw new ValidationException("Expected an HTTPS dev.azure.com build-result URL with only buildId and optional view=results. Job, step, and attempt selectors are not supported.");
        }

        var project = Uri.UnescapeDataString(match.Groups[2].Value);
        if (project is "." or ".." || string.IsNullOrWhiteSpace(project) ||
            project.Any(c => c is '/' or '\\' or '%' or '?' or '#' || char.IsControl(c)))
        {
            throw new ValidationException("The Azure DevOps build-result URL does not name a project.");
        }

        return new(match.Groups[1].Value, project, id);
    }

    internal string ApiPath(string project, string suffix)
        => $"/{Organization}/{Uri.EscapeDataString(project)}/_apis/build/builds/{Id.ToString(CultureInfo.InvariantCulture)}{suffix}";

    internal bool MatchesApiUrl(string? url, Guid projectId, string suffix)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
           uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase) &&
           (uri.AbsolutePath.Equals(ApiPath(Project, suffix), StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.Equals(ApiPath(projectId.ToString(), suffix), StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\Ahttps://dev\.azure\.com/([a-z0-9][a-z0-9-]*)/((?:[a-z0-9._~-]|%[a-f0-9]{2})+)/_build/results\?(?:buildId=(?<id>[1-9][0-9]*)(?:&view=results)?|view=results&buildId=(?<id>[1-9][0-9]*))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BuildResultsPattern();
}

internal sealed partial class AzureBuildEvidenceClient(HttpClient http, AzureBuildLink build, string token)
{
    internal const string TokenVariable = "ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN";

    /// <summary>The Azure DevOps resource (application) ID that Microsoft Entra tokens for Azure DevOps are issued for.</summary>
    /// <remarks>https://learn.microsoft.com/azure/devops/integrate/get-started/authentication/service-principal-managed-identity</remarks>
    internal const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    /// <summary>
    /// The token to use: <see cref="TokenVariable"/> whenever it is set, even when empty (so an explicit value never
    /// falls back to another identity), otherwise the host's Azure CLI login.
    /// </summary>
    internal static string? ResolveToken(string? variable, Func<string?> readAzureCliToken)
        => variable ?? readAzureCliToken();

    /// <summary>
    /// Reads an Azure DevOps access token from the host's Azure CLI login, or returns <see langword="null"/> when the CLI
    /// is missing, not logged in or slow. The token stays in memory and is never written to output or diagnostics.
    /// </summary>
    internal static string? ReadAzureCliToken()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("az")
            {
                ArgumentList = { "account", "get-access-token", "--resource", AzureDevOpsResource, "--query", "accessToken", "-o", "tsv" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null)
            {
                return null;
            }
            // Read both streams concurrently so a full stderr pipe can't block the CLI.
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            _ = error.Result;
            return process.ExitCode == 0 && output.Result.Trim() is { Length: > 0 } token ? token : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The Azure CLI isn't installed or couldn't start: the caller reports the missing token.
            return null;
        }
    }
    private const int MaxMetadataBytes = 4 * 1024 * 1024;
    private const int MaxLogBytes = 1024 * 1024;

    internal static HttpClient CreateLocalClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });

    internal async Task<JsonDocument> ReadMetadataAsync(string? suffix, CancellationToken cancellationToken)
    {
        var operation = suffix is null ? "build metadata" : "build timeline";
        try
        {
            var bytes = await ReadAsync(build.Project, suffix ?? "", operation, "application/json", MaxMetadataBytes, allowNotFound: false, cancellationToken)
                ?? throw new ValidationException($"Azure DevOps {operation} exceeds the {MaxMetadataBytes}-byte evidence limit.");
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            throw new ValidationException($"Azure DevOps returned malformed {operation}.");
        }
    }

    internal async Task<string?> ReadLogAsync(Guid projectId, int id, CancellationToken cancellationToken)
    {
        var logId = id.ToString(CultureInfo.InvariantCulture);
        var bytes = await ReadAsync(projectId.ToString(), $"/logs/{logId}", $"build log {logId}", "text/plain", MaxLogBytes, allowNotFound: true, cancellationToken);
        return bytes is { } content ? System.Text.Encoding.UTF8.GetString(content.Span) : null;
    }

    internal string Sanitize(string text, int limit, bool multiline = false) =>
        DiagnosticTextSanitizer.Sanitize(
            AzurePatPattern().Replace(text.Replace(token, "[REDACTED]", StringComparison.Ordinal), "[REDACTED]"), limit, multiline);

    // Azure DevOps uses 84-character PATs with a recognizable AZDO marker near the end.
    // https://learn.microsoft.com/azure/devops/organizations/accounts/use-personal-access-tokens-to-authenticate#pat-format
    [GeneratedRegex(@"[A-Za-z0-9]{75}(?:AZDO[A-Za-z0-9]{5}|[A-Za-z0-9]AZDO[A-Za-z0-9]{4})", RegexOptions.NonBacktracking)]
    private static partial Regex AzurePatPattern();

    private async Task<ReadOnlyMemory<byte>?> ReadAsync(string project, string suffix, string operation, string mediaType, int limit, bool allowNotFound, CancellationToken cancellationToken)
    {
        // Only use locally constructed API routes; never follow URLs supplied by a payload or redirect.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://dev.azure.com{build.ApiPath(project, suffix)}?api-version=7.1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var remedy = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? $" Provide a current Azure DevOps Microsoft Entra access token in {TokenVariable} with permission to read the build."
                    : "";
                throw new ValidationException($"Azure DevOps {operation} request failed (HTTP {(int)response.StatusCode}).{remedy}");
            }
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
            {
                throw new ValidationException($"Azure DevOps returned an unexpected content type for {operation}.");
            }
            if (response.Content.Headers.ContentLength > limit)
            {
                return null;
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var count = await source.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - buffer.Length + 1)), cancellationToken);
                if (count == 0)
                {
                    return buffer.ToArray();
                }
                if (buffer.Length + count > limit)
                {
                    return null;
                }
                buffer.Write(chunk.AsSpan(0, count));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ValidationException($"Couldn't read Azure DevOps {operation} (transport error).");
        }
    }
}
