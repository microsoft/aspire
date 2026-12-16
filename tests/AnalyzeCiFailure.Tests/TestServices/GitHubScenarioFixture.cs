// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;

namespace Infrastructure.Tests.TestServices;

internal sealed class GitHubScenarioFixture(
    Func<HttpRequestMessage, GitHubScenarioFixture, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, (string Body, string? Link)> _pages = new(StringComparer.Ordinal);

    internal GitHubScenarioFixture(Func<HttpRequestMessage, GitHubScenarioFixture, HttpResponseMessage> respond)
        : this((request, fixture, _) => Task.FromResult(respond(request, fixture)))
    {
    }

    internal ConcurrentQueue<string> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.PathAndQuery}");
        if (request.Method == HttpMethod.Get && _pages.TryRemove(uri.PathAndQuery, out var page))
        {
            return Task.FromResult(GitHubHttpMessageHandler.Json(page.Body, page.Link));
        }

        return respond(request, this, cancellationToken);
    }

    internal HttpResponseMessage Pages(HttpRequestMessage request, string json)
        => Pages(request, JsonNode.Parse(json)!.AsArray());

    internal HttpResponseMessage Pages(HttpRequestMessage request, JsonArray pages)
    {
        if (pages.Count == 0)
        {
            return GitHubHttpMessageHandler.Json("[]");
        }
        string? link = null;
        // The fixture input is an array of page payloads, e.g. [[],[{"number":42}]].
        // Serve each payload separately so the client must follow the Link header.
        var uri = request.RequestUri!;
        for (var index = pages.Count - 1; index > 0; index--)
        {
            var separator = uri.Query.Length == 0 ? '?' : '&';
            var path = $"{uri.PathAndQuery}{separator}page={index + 1}";
            _pages[path] = (pages[index]?.ToJsonString() ?? "null", link);
            link = $"<{uri.GetLeftPart(UriPartial.Authority)}{path}>; rel=\"next\"";
        }
        return GitHubHttpMessageHandler.Json(pages[0]?.ToJsonString() ?? "null", link);
    }

    internal static HttpResponseMessage Failure(HttpStatusCode status = HttpStatusCode.InternalServerError)
        => new(status) { Content = new StringContent("""{"message":"Scripted fixture failure"}""") };

    internal static HttpResponseMessage Archive(string path)
        => new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) };

    internal static HttpResponseMessage InterruptedLog(string text, string error)
        => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new GitHubDownloadStream(text, _ => Task.FromException(new IOException(error)))),
        };
}
