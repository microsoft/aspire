// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace CiHealth.Tests;

public class AzureCollectorTests
{
    private const string RepositoryId = "synthetic-azure-repository";
    private static readonly DateTimeOffset s_cutoff = new(2026, 12, 29, 1, 2, 3, TimeSpan.Zero);

    [Fact]
    public void SelectsOnlyTheHighestExactNumericRelease()
    {
        Assert.Equal("release/17.10", AzureSnapshot.LatestRelease(
            ["release/9.20", "release/13.6", "release/17.2", "release/17.10", "release/18.0-preview", "release/19.0/extra"]));
        Assert.Null(AzureSnapshot.LatestRelease(["release/19", "release/19.0.1", "release/20.0-preview"]));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FollowsAzureContinuationAndKeepsMissingCountedHistoryWithoutTrackingOldReleases(int priorVersion)
    {
        var token = TestContext.Current.CancellationToken;
        const string release = "release/17.0";
        const string initialStamp = "2026-12-29T01:02:02.1234507Z";
        var timelineCalls = 0;
        var paginated = false;
        using var http = new HttpClient(new BuildHandler((path, query) =>
        {
            if (path.EndsWith("/timeline", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref timelineCalls);
                return Timeline();
            }
            if (query.Contains("definitions=1693", StringComparison.Ordinal))
            {
                return Page();
            }
            if (query.Contains("release%2F13.6", StringComparison.Ordinal))
            {
                return Page(Build(19, "release/13.6", initialStamp));
            }
            if (query.Contains("release%2F17.0", StringComparison.Ordinal))
            {
                return Page(Build(20, release, "2026-12-29T01:02:03.0000001Z", status: "inProgress", result: null),
                    Build(21, release, initialStamp, reason: "manual"));
            }
            if (query.Contains("continuationToken=cursor%2B%2F", StringComparison.Ordinal))
            {
                paginated = true;
                return Page(Build(11, "main", initialStamp, status: "notStarted", result: null));
            }
            if (paginated)
            {
                return Page();
            }
            var page = Page(Build(10, "main", initialStamp));
            page.Headers.Add("x-ms-continuationtoken", "cursor+/");
            return page;
        }));

        var client = new AzureBuildClient(http);
        var prior = await AzureCollector.CollectAsync(client, new(RepositoryId, "release/13.6"), s_cutoff, null, _ => { }, token);
        if (priorVersion < 4)
        {
            prior["schema_version"] = priorVersion;
            prior["release_discovery"] = new JsonObject
            {
                ["azure:dnceng/internal/1602:release/*"] = new JsonObject
                {
                    ["start"] = "2026-10-01", ["through"] = "2026-12-29",
                },
            };
            if (priorVersion == 2)
            {
                foreach (var pair in prior["details"]!.AsObject())
                {
                    pair.Value!.AsObject().Remove("azure_times");
                }
            }
        }
        using var compressed = new MemoryStream();
        SeedCodec.WriteGzip(compressed, prior);
        compressed.Position = 0;
        prior = AzureSnapshot.Read(compressed, s_cutoff);
        Assert.Equal(2, timelineCalls);
        Assert.Equal(3, Records(prior).Count);
        var first = Records(prior)[0]!;
        Assert.Equal("2026-12-29T01:02:02.123450Z", first["created_at"]!.GetValue<string>());
        var firstEvidence = prior["state"]!["evidence"]!["attempts"]!["azure:dnceng/internal/1602:10:1"]!;
        Assert.Equal("other", firstEvidence["kind"]!.GetValue<string>());
        Assert.Equal("no_recognized_result_files", firstEvidence["reason"]!.GetValue<string>());
        Assert.Equal(1, firstEvidence["retry_count"]!.GetValue<long>());

        var later = s_cutoff.AddSeconds(1);
        var actual = await AzureCollector.CollectAsync(client, new(RepositoryId, release), later, prior, _ => { }, token);
        Assert.Equal(2, timelineCalls);
        Assert.Equal(4, actual["schema_version"]!.GetValue<int>());
        Assert.Equal(new(RepositoryId, release), AzureSnapshot.ReadReleaseDiscovery(actual));
        Assert.Collection(AzureSnapshot.Lanes(actual),
            lane => Assert.Equal("main", lane!["branch"]!.GetValue<string>()),
            lane => Assert.Equal(release, lane!["branch"]!.GetValue<string>()),
            lane => Assert.Equal("azdo-source-index-main", lane!["id"]!.GetValue<string>()));
        Assert.Collection(Records(actual), row =>
        {
            Assert.Equal(10L, row!["id"]!.GetValue<long>());
            Assert.Equal("carried_forward_unverified", row["source_refresh"]!["status"]!.GetValue<string>());
        }, row =>
        {
            Assert.Equal(20L, row!["id"]!.GetValue<long>());
            Assert.Equal("in_progress", row["final_status"]!.GetValue<string>());
            Assert.False(row["counted"]!.GetValue<bool>());
        });
        Assert.True(JsonNode.DeepEquals(firstEvidence, actual["state"]!["evidence"]!["attempts"]!["azure:dnceng/internal/1602:10:1"]));
        var detail = actual["details"]!["azure:dnceng/internal/1602:10"]!;
        if (priorVersion == 2)
        {
            Assert.Equal("not_recorded_in_schema_2", detail["azure_times_unavailable"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal(initialStamp, detail["azure_times"]!["queue"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task RepeatedContinuationFailsInsteadOfClaimingCompleteCoverage()
    {
        var cursor = 0;
        using var http = new HttpClient(new BuildHandler((_, _) =>
        {
            var page = Page(Build(++cursor, "main", "2026-12-29T01:00:00Z"));
            page.Headers.Add("x-ms-continuationtoken", "unchanged");
            return page;
        }));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            new AzureBuildClient(http), new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal("Azure build pagination did not advance.", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("first", "second")]
    public async Task MalformedContinuationStopsCollectionBeforeRequestingAnotherPage(string first, string? second = null)
    {
        using var http = new HttpClient(new BuildHandler((_, _) =>
        {
            var page = Page(Build(1, "main", "2026-12-29T01:00:00Z"));
            string[] values = second is null ? [first] : [first, second];
            Assert.True(page.Headers.TryAddWithoutValidation("x-ms-continuationtoken", values));
            return page;
        }));
        var client = new AzureBuildClient(http);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            client, new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal("Invalid Azure continuation header.", error.Message);
        Assert.Equal(1, client.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("release/17.0")]
    public void SchemaFourRequiresTheDiscoveredReleaseEvenWithoutBuilds(string? release)
    {
        var document = AzureSnapshot.Create(s_cutoff, new(RepositoryId, release), [], new(), new());
        using var compressed = new MemoryStream();
        SeedCodec.WriteGzip(compressed, document);
        compressed.Position = 0;
        var read = AzureSnapshot.Read(compressed, s_cutoff);
        Assert.Equal(new(RepositoryId, release), AzureSnapshot.ReadReleaseDiscovery(read));
        read["release_discovery"]!["azure:dnceng/internal/1602:release/*"]!["branch"] = release is null ? "release/17.0" : null;
        Assert.Throws<InvalidDataException>(() => AzureSnapshot.Validate(read, s_cutoff));
    }

    [Theory]
    [InlineData(AzureSeedStore.Remote, true)]
    [InlineData("https://dev.azure.com/dnceng/internal/_git/other", false)]
    public async Task RequiresTheOfficialDefinitionToPointToTheSnapshotRepository(string url, bool trusted)
    {
        using var http = new HttpClient(new BuildHandler((path, _) =>
        {
            Assert.Equal("/dnceng/internal/_apis/build/definitions/1602", path);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject
                {
                    ["id"] = 1602, ["repository"] = new JsonObject { ["type"] = "TfsGit", ["id"] = RepositoryId, ["url"] = url },
                }.ToJsonString()),
            };
        }));
        var client = new AzureBuildClient(http);
        var token = TestContext.Current.CancellationToken;
        if (trusted)
        {
            Assert.Equal(RepositoryId, await client.RepositoryIdAsync(token));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => client.RepositoryIdAsync(token));
        }
    }

    private static JsonArray Records(JsonObject snapshot) => snapshot["state"]!["records"]!.AsArray();

    private static JsonObject Build(int id, string branch, string queueTime, string status = "completed",
        string? result = "failed", string reason = "individualCI") => new()
    {
        ["id"] = id, ["sourceBranch"] = $"refs/heads/{branch}", ["queueTime"] = queueTime,
        ["startTime"] = status == "notStarted" ? null : queueTime,
        ["finishTime"] = status == "completed" ? queueTime : null,
        ["definition"] = new JsonObject { ["id"] = 1602 }, ["status"] = status, ["result"] = result, ["reason"] = reason,
    };

    private static HttpResponseMessage Page(params JsonObject[] builds) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject { ["count"] = builds.Length, ["value"] = new JsonArray(builds) }.ToJsonString()),
    };

    private static HttpResponseMessage Timeline() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""
            {"id":"d66d822f-4e22-43c2-a8a7-7bfa947a199b","records":[
            {"type":"Job","id":"df43c3e2-9a27-534a-cce2-07962bb16e3e","attempt":2,"name":"compile","result":"failed"}]}
            """),
    };

    private sealed class BuildHandler(Func<string, string, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("dev.azure.com", request.RequestUri!.Host);
            Assert.StartsWith("/dnceng/internal/_apis/build/", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(response(request.RequestUri.AbsolutePath, request.RequestUri.Query));
        }
    }
}
