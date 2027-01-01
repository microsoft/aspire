// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.TestTools;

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

/// <summary>Where an Azure DevOps access token came from, so a rejection can name the remedy that applies to it.</summary>
internal enum AzureDevOpsCredentialSource
{
    /// <summary>The host's Azure CLI sign-in (<c>az account get-access-token</c>).</summary>
    AzureCli,

    /// <summary>The <see cref="AzureBuildEvidenceClient.TokenVariable"/> environment variable.</summary>
    Variable,
}

/// <summary>An Azure DevOps bearer token and its source. The token is never written to output or diagnostics.</summary>
internal sealed record AzureDevOpsCredential(string Token, AzureDevOpsCredentialSource Source);

internal sealed partial class AzureBuildEvidenceClient(HttpClient http, AzureBuildLink build, AzureDevOpsCredential credential)
{
    private readonly string token = credential.Token;

    internal const string TokenVariable = "ASPIRE_AZURE_DEVOPS_ACCESS_TOKEN";

    /// <summary>The Azure DevOps resource (application) ID that Microsoft Entra tokens for Azure DevOps are issued for.</summary>
    /// <remarks>https://learn.microsoft.com/azure/devops/integrate/get-started/authentication/service-principal-managed-identity</remarks>
    internal const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    /// <summary>How long the Azure CLI may take to issue a token before the analysis reports it unavailable.</summary>
    internal static readonly TimeSpan AzureCliTimeout = TimeSpan.FromSeconds(60);

    // Every credential failure starts with this prefix so callers and logs can tell "no Azure DevOps evidence could
    // be read" apart from a build that was read and diagnosed.
    private const string CredentialUnavailable = "Azure DevOps evidence unavailable";

    private static string CredentialRemedy => $"Sign in with 'az login', or set {TokenVariable} to an Azure DevOps Microsoft Entra access token.";

    private static string AzureCliNotFound =>
        $"{CredentialUnavailable}: the Azure CLI ('az') was not found on PATH. Install it and run 'az login', or set {TokenVariable} to an Azure DevOps Microsoft Entra access token.";

    private static readonly string[] s_azureCliTokenArguments =
        ["account", "get-access-token", "--resource", AzureDevOpsResource, "--query", "accessToken", "-o", "tsv"];

    /// <summary>
    /// The token to use: <see cref="TokenVariable"/> whenever it is set (so an explicit value never falls back to
    /// another identity), otherwise the host's Azure CLI login. Throws a <see cref="ValidationException"/> that names
    /// what is missing and how to provide it when no usable token is available.
    /// </summary>
    internal static AzureDevOpsCredential ResolveToken(string? variable, Func<string> readAzureCliToken)
    {
        if (variable is null)
        {
            return new(readAzureCliToken(), AzureDevOpsCredentialSource.AzureCli);
        }
        if (string.IsNullOrWhiteSpace(variable))
        {
            throw new ValidationException(
                $"{CredentialUnavailable}: {TokenVariable} is set but empty. Set it to an Azure DevOps Microsoft Entra access token, or unset it to use the Azure CLI sign-in ('az login').");
        }
        return new(variable.Trim(), AzureDevOpsCredentialSource.Variable);
    }

    /// <summary>
    /// Reads an Azure DevOps access token from the host's Azure CLI login. The token stays in memory and is never
    /// written to output or diagnostics.
    /// </summary>
    internal static string ReadAzureCliToken() => ReadAzureCliToken(RunAzureCliAsync, AzureCliTimeout);

    /// <param name="runAzureCli">Runs the Azure CLI with the given arguments; a missing CLI throws <see cref="System.ComponentModel.Win32Exception"/>.</param>
    /// <param name="timeout">How long to wait before the CLI is stopped and the token reported unavailable.</param>
    internal static string ReadAzureCliToken(
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> runAzureCli, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        ProcessResult result;
        try
        {
            result = runAzureCli(s_azureCliTokenArguments, deadline.Token).GetAwaiter().GetResult();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ValidationException(AzureCliNotFound);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new ValidationException(
                $"{CredentialUnavailable}: the Azure CLI did not return a token within {timeout.TotalSeconds:0.##} seconds and was stopped. {CredentialRemedy}");
        }

        // cmd.exe exits with 9009 when it cannot resolve a command, which is how a missing az.cmd shows up on Windows.
        if (result.ExitCode == 9009)
        {
            throw new ValidationException(AzureCliNotFound);
        }
        if (result.ExitCode != 0)
        {
            // The CLI explains the problem on its first stderr line, for example:
            //   ERROR: Please run 'az login' to setup account.
            // Keep only that line, sanitized and bounded; stdout is never echoed because it may hold a token.
            var reason = result.Error.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() is { } line ? $": {DiagnosticTextSanitizer.Sanitize(line, limit: 300).TrimEnd('.')}" : "";
            throw new ValidationException(
                $"{CredentialUnavailable}: the Azure CLI could not issue an Azure DevOps token (exit code {result.ExitCode}){reason}. {CredentialRemedy}");
        }

        var token = result.Output.Trim();
        if (token.Length == 0 || token.Any(char.IsWhiteSpace))
        {
            throw new ValidationException($"{CredentialUnavailable}: the Azure CLI returned no usable access token. {CredentialRemedy}");
        }
        return token;
    }

    private static Task<ProcessResult> RunAzureCliAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var (fileName, processArguments) = AzureCliCommand(arguments, OperatingSystem.IsWindows());
        return ProcessRunner.RunAsync(fileName, processArguments, Environment.CurrentDirectory, cancellationToken: cancellationToken);
    }

    /// <summary>The executable and arguments that run the Azure CLI with <paramref name="arguments"/>.</summary>
    internal static (string FileName, IReadOnlyList<string> Arguments) AzureCliCommand(IReadOnlyList<string> arguments, bool windows)
        // On Windows the Azure CLI is the az.cmd batch shim, which CreateProcess does not run by its bare name.
        // cmd.exe resolves it through PATHEXT. The arguments are constants, so cmd's quoting rules don't apply.
        // https://learn.microsoft.com/cli/azure/install-azure-cli-windows
        => windows ? ("cmd.exe", ["/d", "/c", "az", .. arguments]) : ("az", arguments);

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

    /// <summary>Explains a non-success response in terms of what the caller can change: the credential, its access, or the URL.</summary>
    internal string DescribeFailedRequest(string operation, HttpStatusCode status)
    {
        var target = $"build {build.Id.ToString(CultureInfo.InvariantCulture)} in {build.Organization}/{build.Project}";
        var fromVariable = credential.Source == AzureDevOpsCredentialSource.Variable;
        return status switch
        {
            // 401 is the documented answer to a rejected token. Azure DevOps can also answer an unaccepted credential
            // with 203 and an HTML sign-in page, or a redirect to sign-in (redirects are not followed here). None of
            // these is a usable build response, so report all of them as a credential problem.
            HttpStatusCode.Unauthorized or HttpStatusCode.NonAuthoritativeInformation or
                HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect =>
                $"{CredentialUnavailable}: Azure DevOps rejected the access token for {operation} (HTTP {(int)status}); it is expired, malformed or not issued for Azure DevOps. " +
                (fromVariable
                    ? $"Set {TokenVariable} to a current Azure DevOps Microsoft Entra access token, or unset it to use the Azure CLI sign-in ('az login')."
                    : $"Run 'az login' again, or set {TokenVariable} to a current Azure DevOps Microsoft Entra access token."),
            HttpStatusCode.Forbidden => fromVariable
                ? $"{CredentialUnavailable}: the identity of the {TokenVariable} token cannot read {operation} of {target} (HTTP 403). Set it to a token for an identity with read access to the project's builds."
                : $"{CredentialUnavailable}: the Azure CLI signed-in identity cannot read {operation} of {target} (HTTP 403). Sign in with 'az login' as an identity with read access to the project's builds, or set {TokenVariable}.",
            HttpStatusCode.NotFound =>
                $"{CredentialUnavailable}: {target} was not found (HTTP 404) reading {operation}. Check the build URL; a project the identity cannot access also reads as not found.",
            _ => $"Azure DevOps {operation} request failed (HTTP {(int)status}).",
        };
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
                throw new ValidationException(DescribeFailedRequest(operation, response.StatusCode));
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
