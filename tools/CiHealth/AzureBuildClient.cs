// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using static CiHealth.SeedValidation;

namespace CiHealth;

internal sealed class AzureBuildClient : BuildHttpClient
{
    internal const int OfficialDefinition = 1602;
    private const string ProjectApiPath = "/" + AzureSnapshot.Organization + "/" + AzureSnapshot.Project + "/_apis/";
    private static readonly Uri s_organization = new($"https://dev.azure.com/{AzureSnapshot.Organization}/");
    private static readonly ApiResourceVersion s_version = ApiResourceVersion.Get("7.1");
    private static readonly Guid s_definitions = new("dbeaf647-6167-421a-bda9-c9327b25e2e6");
    private static readonly Guid s_builds = new("0cd358e1-9217-4d94-8269-1c1ee6f93dcf");
    private static readonly Guid s_timeline = new("8baac422-4c6e-4de5-8532-db96d92acffa");
    private readonly ScopedBuildTransport _transport;
    public int Requests => _transport.Requests;
    public int ApiRequests => _transport.ApiRequests;

    internal AzureBuildClient(AuthenticationHeaderValue credentials)
        : this(CreateHttpTransport(), credentials)
    {
    }

    internal AzureBuildClient(HttpMessageHandler transport, AuthenticationHeaderValue credentials)
        : this(new ScopedBuildTransport(transport, credentials))
    {
    }

    private AzureBuildClient(ScopedBuildTransport transport)
        : base(s_organization, transport, disposeHandler: true)
    {
        _transport = transport;
        Client.Timeout = TimeSpan.FromSeconds(60);
        Client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    }

    internal static HttpClientHandler CreateHttpTransport() => new() { AllowAutoRedirect = false, UseCookies = false };

    internal static async Task<AuthenticationHeaderValue> GetCredentialsAsync(CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("AZURE_DEVOPS_EXT_PAT") is { Length: > 0 } pat)
        {
            return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($":{pat}")));
        }
        var result = await ProcessRunner.RunAsync("az", ["account", "get-access-token", "--resource",
            "499b84ac-1321-427f-aa17-267ca6975798", "--query", "accessToken", "-o", "tsv"],
            Environment.CurrentDirectory, cancellationToken: token).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            throw new InvalidDataException("Could not obtain an Azure DevOps token. Sign in with Azure CLI or set AZURE_DEVOPS_EXT_PAT.");
        }
        return new AuthenticationHeaderValue("Bearer", result.Output.Trim());
    }

    public async Task<string> RepositoryIdAsync(CancellationToken token)
    {
        using var response = await GetAsync(s_definitions, new { project = AzureSnapshot.Project, definitionId = OfficialDefinition },
            FormattableString.Invariant($"build/definitions/{OfficialDefinition}"), token).ConfigureAwait(false);
        var definition = await ReadAsync(response, token).ConfigureAwait(false);
        var repository = Object(definition, "repository");
        var id = Text(repository, "id");
        Require(Number(definition, "id") == OfficialDefinition && Text(repository, "type") == "TfsGit" &&
            Text(repository, "url") == AzureSeedStore.Remote && !string.IsNullOrWhiteSpace(id),
            "The official Azure pipeline source does not match the internal Aspire Git repository.");
        return id;
    }

    public async Task<IReadOnlyList<JsonObject>> ListAsync(JsonObject lane, DateTimeOffset cutoff, CancellationToken token)
    {
        var definition = Number(lane, "definition_id");
        var branch = $"refs/heads/{Text(lane, "branch")}";
        var start = AzureSnapshot.Start(cutoff);
        List<KeyValuePair<string, string>> query =
        [
            new("definitions", definition.ToString(CultureInfo.InvariantCulture)),
            new("branchName", branch),
            new("queryOrder", "queueTimeAscending"),
            new("minTime", start.AddTicks(-1).ToString("O", CultureInfo.InvariantCulture)),
            new("maxTime", cutoff.AddTicks(1).ToString("O", CultureInfo.InvariantCulture)),
            new("$top", "100"),
        ];
        List<JsonObject> builds = [];
        HashSet<long> seen = [];
        HashSet<string> tokens = new(StringComparer.Ordinal);
        string? continuation = null;
        do
        {
            var pageQuery = continuation is null ? query : [.. query, new("continuationToken", continuation)];
            using var response = await GetAsync(s_builds, new { project = AzureSnapshot.Project }, "build/builds", token, pageQuery).ConfigureAwait(false);
            var body = await ReadAsync(response, token).ConfigureAwait(false);
            var rows = Array(body, "value");
            Require(Number(body, "count", minimum: 0) == rows.Count, "Azure build page count does not match its rows.");
            foreach (var node in rows)
            {
                var build = AsObject(node);
                var id = Number(build, "id");
                Require(Number(Object(build, "definition"), "id") == definition && Text(build, "sourceBranch") == branch &&
                    seen.Add(id), "Azure build listing has a mismatched or duplicate build.");
                var queued = AzureSnapshot.ExactTime(Text(build, "queueTime"));
                if (queued >= start && queued <= cutoff)
                {
                    builds.Add(build);
                }
            }
            continuation = Continuation(response);
            Require(continuation is null || (rows.Count != 0 && tokens.Add(continuation)), "Azure build pagination did not advance.");
        } while (continuation is not null);
        return builds;
    }

    public async Task<JsonObject> TimelineAsync(long id, CancellationToken token)
    {
        using var response = await GetAsync(s_timeline, new { project = AzureSnapshot.Project, buildId = id },
            FormattableString.Invariant($"build/builds/{id}/timeline"), token).ConfigureAwait(false);
        Require(Continuation(response) is null, "Azure returned an incomplete build timeline.");
        return await ReadAsync(response, token).ConfigureAwait(false);
    }

    private static string? Continuation(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-ms-continuationtoken", out var values))
        {
            return null;
        }
        return values.ToArray() is [var cursor] && !string.IsNullOrWhiteSpace(cursor) ? cursor :
            throw new InvalidDataException("Invalid Azure continuation header.");
    }

    private async Task<HttpResponseMessage> GetAsync(Guid locationId, object routeValues, string expectedPath, CancellationToken token,
        IEnumerable<KeyValuePair<string, string>>? query = null)
    {
        // Typed Build models normalize timestamps, and IPagedList exposes only one cursor.
        // Use the SDK's route and version handling without losing the wire JSON or headers.
        try
        {
            var location = await GetResourceLocationAsync(locationId, cancellationToken: token).ConfigureAwait(false)
                ?? throw new InvalidDataException($"Azure DevOps Build API discovery did not return {expectedPath}.");
            using var request = CreateRequestMessage(HttpMethod.Get, location, routeValues, s_version, queryParameters: query);
            Require(string.Equals(request.RequestUri?.AbsolutePath, ProjectApiPath + expectedPath, StringComparison.OrdinalIgnoreCase),
                "Azure DevOps SDK request is outside the configured Build API.");
            return await SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is VssServiceException or Newtonsoft.Json.JsonException)
        {
            throw new InvalidDataException("Azure DevOps Build API discovery or version negotiation failed.", error);
        }
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return AsObject(await JsonNode.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false));
    }

    private sealed class ScopedBuildTransport(HttpMessageHandler inner, AuthenticationHeaderValue credentials) : DelegatingHandler(inner)
    {
        private const string DiscoveryPath = "/" + AzureSnapshot.Organization + "/_apis/";
        private int _requests;
        private int _apiRequests;
        public int Requests => Volatile.Read(ref _requests);
        public int ApiRequests => Volatile.Read(ref _apiRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            var path = uri?.AbsolutePath;
            var discovery = request.Method == HttpMethod.Options;
            Require(uri is not null && uri.Scheme == s_organization.Scheme && uri.IdnHost == s_organization.IdnHost &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 && path is not null &&
                ((discovery && path == DiscoveryPath && uri.Query.Length == 0) ||
                (request.Method == HttpMethod.Get && path.StartsWith(ProjectApiPath + "build/", StringComparison.Ordinal))),
                "Azure DevOps SDK request is outside the configured Build API.");
            request.Headers.Authorization = credentials;
            Interlocked.Increment(ref _requests);
            if (!discovery)
            {
                Interlocked.Increment(ref _apiRequests);
            }
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            // Build pages require 200 OK; accepting 206 could turn partial data into complete coverage.
            // See https://learn.microsoft.com/en-us/rest/api/azure/devops/build/builds/list?view=azure-devops-rest-7.1#responses
            if (discovery ? !response.IsSuccessStatusCode : response.StatusCode != HttpStatusCode.OK)
            {
                // Don't let SDK error parsing expose the provider's body or request query.
                var status = (int)response.StatusCode;
                response.Dispose();
                var operation = discovery ? "Build API discovery" : request.RequestUri!.AbsolutePath[ProjectApiPath.Length..].ToLowerInvariant();
                throw new InvalidDataException($"Azure DevOps {operation} returned HTTP {status}.");
            }
            return response;
        }
    }
}
