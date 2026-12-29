// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using static CiHealth.SeedValidation;

namespace CiHealth;

internal sealed class AzureBuildClient(HttpClient http)
{
    internal const int OfficialDefinition = 1602;
    private int _requests;
    public int Requests => _requests;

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
        using var response = await GetAsync(FormattableString.Invariant($"build/definitions/{OfficialDefinition}?api-version=7.1"), token).ConfigureAwait(false);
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
        var url = FormattableString.Invariant($"build/builds?definitions={definition}&branchName={Uri.EscapeDataString(branch)}&queryOrder=queueTimeAscending&minTime={Uri.EscapeDataString(start.AddTicks(-1).ToString("O", CultureInfo.InvariantCulture))}&maxTime={Uri.EscapeDataString(cutoff.AddTicks(1).ToString("O", CultureInfo.InvariantCulture))}&$top=100&api-version=7.1");
        List<JsonObject> builds = [];
        HashSet<long> seen = [];
        HashSet<string> tokens = new(StringComparer.Ordinal);
        string? continuation = null;
        do
        {
            var path = continuation is null ? url : $"{url}&continuationToken={Uri.EscapeDataString(continuation)}";
            using var response = await GetAsync(path, token).ConfigureAwait(false);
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
        using var response = await GetAsync(FormattableString.Invariant($"build/builds/{id}/timeline?api-version=7.1"), token).ConfigureAwait(false);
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

    private async Task<HttpResponseMessage> GetAsync(string path, CancellationToken token)
    {
        Interlocked.Increment(ref _requests);
        var response = await http.GetAsync(AzureSnapshot.ApiBase + "_apis/" + path, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new InvalidDataException($"Azure DevOps {path.Split('?')[0]} returned HTTP {status}.");
        }
        return response;
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return AsObject(await JsonNode.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false));
    }
}
