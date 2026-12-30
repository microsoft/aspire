// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Http.Headers;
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

    [Fact]
    public async Task SendsStableSdkRequestAndRetainsExactQueueTimesAtBothBoundaries()
    {
        var start = AzureSnapshot.Start(s_cutoff);
        using var client = CreateClient((_, query) =>
        {
            Assert.Contains("queryOrder=queueTimeAscending", query[1..].Split('&'));
            Assert.Contains($"minTime={start.AddTicks(-1):O}", Uri.UnescapeDataString(query));
            Assert.Contains($"maxTime={s_cutoff.AddTicks(1):O}", Uri.UnescapeDataString(query));
            return Page(Build(1, "main", "2026-09-30T23:59:59.9999999Z"),
                Build(2, "main", "2026-10-01T00:00:00.0000000Z"),
                Build(3, "main", "2026-12-29T01:02:03.0000000Z"),
                Build(4, "main", "2026-12-29T01:02:03.0000001Z"));
        }, request => Assert.Equal("application/json; api-version=7.1", request.Headers.Accept.ToString()));
        var lane = AzureSnapshot.Populations(null)[0]!.AsObject();

        var rows = await client.ListAsync(lane, s_cutoff, TestContext.Current.CancellationToken);

        Assert.Collection(rows,
            row => Assert.Equal("2026-10-01T00:00:00.0000000Z", row["queueTime"]!.GetValue<string>()),
            row => Assert.Equal("2026-12-29T01:02:03.0000000Z", row["queueTime"]!.GetValue<string>()));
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
        using var client = CreateClient((path, query) =>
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
        });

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
            else
            {
                const string legacyTimestamp = "2026-12-29T01:02:02.123450+00:00";
                Records(prior)[0]!["created_at"] = legacyTimestamp;
                prior["state"]!["evidence"]!["attempts"]!["azure:dnceng/internal/1602:10:1"]!["created_at"] = legacyTimestamp;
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
        Assert.Equal("2026-12-29T01:02:02.123450Z", firstEvidence["created_at"]!.GetValue<string>());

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
    public async Task DefersBuildTransitionsAfterTheCutoffUntilTheNextRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        const string postCutoff = "2026-12-29T01:02:03.0000001Z";
        var timelineCalls = 0;
        using var client = CreateClient((path, query) =>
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
            var completed = Build(1, "main", "2026-12-29T01:02:00Z");
            completed["finishTime"] = postCutoff;
            var started = Build(2, "main", "2026-12-29T01:02:00Z", status: "inProgress", result: null);
            started["startTime"] = postCutoff;
            return Page(completed, started);
        });

        var snapshot = await AzureCollector.CollectAsync(client, new(RepositoryId, null), s_cutoff, null, _ => { }, token);

        Assert.Empty(Records(snapshot));
        Assert.Equal(0, timelineCalls);

        var refreshed = await AzureCollector.CollectAsync(client, new(RepositoryId, null), s_cutoff.AddSeconds(1), snapshot, _ => { }, token);

        Assert.Collection(Records(refreshed),
            row => Assert.Equal("completed", row!["final_status"]!.GetValue<string>()),
            row => Assert.Equal("in_progress", row!["final_status"]!.GetValue<string>()));
        Assert.Equal(1, timelineCalls);
    }

    [Theory]
    [InlineData("Job", "startTime")]
    [InlineData("Stage", "finishTime")]
    [InlineData("Job", "lastModified")]
    public async Task RejectsTimelineWithRetryEvidenceNewerThanTheCutoff(string recordType, string timestampField)
    {
        using var client = CreateClient((path, query) =>
        {
            if (path.EndsWith("/timeline", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                        {"id":"d66d822f-4e22-43c2-a8a7-7bfa947a199b","records":[
                        {"type":"{{recordType}}","id":"df43c3e2-9a27-534a-cce2-07962bb16e3e","attempt":2,"name":"compile","result":"failed",
                        "{{timestampField}}":"2026-12-29T01:02:03.0000001Z"}]}
                        """),
                };
            }
            return query.Contains("definitions=1693", StringComparison.Ordinal) ? Page() : Page(Build(1, "main", "2026-12-29T01:00:00Z"));
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            client, new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));

        Assert.Equal("Azure build 1 has timeline evidence newer than the collection cutoff. Collect again.", error.Message);
    }

    [Theory]
    [InlineData("start", "inProgress", null)]
    [InlineData("finish", "completed", "failed")]
    public async Task PublicationRejectsPostCutoffTransitionsEvenWhenNormalizedTimeEqualsTheCutoff(
        string timestampField, string status, string? result)
    {
        var token = TestContext.Current.CancellationToken;
        using var client = CreateClient((path, query) => path.EndsWith("/timeline", StringComparison.Ordinal) ? Timeline() :
            query.Contains("definitions=1693", StringComparison.Ordinal) ? Page() :
            Page(Build(1, "main", "2026-12-29T01:02:03Z", status, result)));
        var snapshot = await AzureCollector.CollectAsync(client, new(RepositoryId, null), s_cutoff, null, _ => { }, token);
        snapshot["details"]!["azure:dnceng/internal/1602:1"]!["azure_times"]![timestampField] = "2026-12-29T01:02:03.0000001Z";
        var scratch = Directory.CreateTempSubdirectory("azure-seed-cutoff-");
        try
        {
            var file = Path.Combine(scratch.FullName, AzureSeedStore.FileName);
            using (var output = File.Create(file))
            {
                SeedCodec.WriteGzip(output, snapshot);
            }
            using (var input = File.OpenRead(file))
            {
                Assert.True(JsonNode.DeepEquals(snapshot, AzureSnapshot.Read(input, s_cutoff)));
            }
            using var store = new AzureSeedStore(AzureSeedStore.Remote, (_, _, _) =>
                throw new InvalidOperationException("Publication reached Git before rejecting the invalid snapshot."));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(file, "", RepositoryId, s_cutoff, token));

            Assert.Equal($"Azure snapshot build {timestampField} time exceeds the collection cutoff. Collect again.", error.Message);
        }
        finally
        {
            SeedStore.DeleteScratch(scratch);
        }
    }

    [Fact]
    public async Task RepeatedContinuationFailsInsteadOfClaimingCompleteCoverage()
    {
        var cursor = 0;
        using var client = CreateClient((_, _) =>
        {
            var page = Page(Build(++cursor, "main", "2026-12-29T01:00:00Z"));
            page.Headers.Add("x-ms-continuationtoken", "unchanged");
            return page;
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            client, new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal("Azure build pagination did not advance.", error.Message);
    }

    [Fact]
    public async Task RejectsPartialContentEvenWhenBuildPageLooksComplete()
    {
        using var client = CreateClient((_, _) =>
        {
            var page = Page(Build(1, "main", "2026-12-29T01:00:00Z"));
            page.StatusCode = HttpStatusCode.PartialContent;
            return page;
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            client, new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));

        Assert.Equal("Azure DevOps build/builds returned HTTP 206.", error.Message);
        Assert.Equal(1, client.ApiRequests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("first", "second")]
    public async Task MalformedContinuationStopsCollectionBeforeRequestingAnotherPage(string first, string? second = null)
    {
        using var client = CreateClient((_, _) =>
        {
            var page = Page(Build(1, "main", "2026-12-29T01:00:00Z"));
            string[] values = second is null ? [first] : [first, second];
            Assert.True(page.Headers.TryAddWithoutValidation("x-ms-continuationtoken", values));
            return page;
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AzureCollector.CollectAsync(
            client, new(RepositoryId, null), s_cutoff, null, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal("Invalid Azure continuation header.", error.Message);
        Assert.Equal(1, client.ApiRequests);
    }

    [Fact]
    public async Task RejectsTimelineWithContinuationInsteadOfRecordingPartialEvidence()
    {
        using var client = CreateClient((path, _) =>
        {
            Assert.Equal("/dnceng/internal/_apis/build/builds/1/timeline", path);
            var timeline = Timeline();
            timeline.Headers.Add("x-ms-continuationtoken", "next");
            return timeline;
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.TimelineAsync(1, TestContext.Current.CancellationToken));

        Assert.Equal("Azure returned an incomplete build timeline.", error.Message);
        Assert.Equal(2, client.Requests);
        Assert.Equal(1, client.ApiRequests);
    }

    [Fact]
    public async Task RejectsMalformedDiscoveryWithoutReportingProviderContent()
    {
        using var client = CreateClient((_, _) => throw new InvalidOperationException("Unexpected Build request."),
            discovery: """{"count":1,"value":[{"id":"synthetic-private-data"}]}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.RepositoryIdAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Azure DevOps Build API discovery or version negotiation failed.", error.Message);
        Assert.Equal(1, client.Requests);
        Assert.Equal(0, client.ApiRequests);
    }

    [Fact]
    public async Task RejectsDiscoveryWithoutRequiredBuildRouteBeforeSendingDataRequest()
    {
        using var client = CreateClient((_, _) => throw new InvalidOperationException("Unexpected Build request."),
            discovery: """
                {"count":1,"value":[
                  {"id":"0cd358e1-9217-4d94-8269-1c1ee6f93dcf","area":"Build","resourceName":"Builds",
                   "routeTemplate":"{project}/_apis/build/{resource}/{buildId}",
                   "resourceVersion":8,"minVersion":"1.0","maxVersion":"7.2","releasedVersion":"7.1"}
                ]}
                """);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.RepositoryIdAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Azure DevOps Build API discovery did not return build/definitions/1602.", error.Message);
        Assert.Equal(1, client.Requests);
        Assert.Equal(0, client.ApiRequests);
    }

    [Fact]
    public async Task RejectsUnexpectedBuildRouteBeforeSendingCredentials()
    {
        using var client = CreateClient((_, _) => throw new InvalidOperationException("Unexpected Build request."),
            discovery: """
                {"count":1,"value":[
                  {"id":"dbeaf647-6167-421a-bda9-c9327b25e2e6","area":"Build","resourceName":"Definitions",
                   "routeTemplate":"{project}/_apis/build/synthetic-private-data/{definitionId}",
                   "resourceVersion":8,"minVersion":"1.0","maxVersion":"7.2","releasedVersion":"7.1"}
                ]}
                """);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.RepositoryIdAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Azure DevOps SDK request is outside the configured Build API.", error.Message);
        Assert.Equal(1, client.Requests);
        Assert.Equal(0, client.ApiRequests);
    }

    [Theory]
    [InlineData("count", "Azure build page count does not match its rows.")]
    [InlineData("duplicate", "Azure build listing has a mismatched or duplicate build.")]
    public async Task RejectsInvalidPageInsteadOfClaimingCompleteCoverage(string invalid, string message)
    {
        using var client = CreateClient((_, query) =>
        {
            var build = Build(1, "main", "2026-12-29T01:00:00Z");
            if (invalid == "count")
            {
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(new JsonObject { ["count"] = 0, ["value"] = new JsonArray(build) }.ToJsonString()),
                };
            }
            var page = Page(build);
            if (!query.Contains("continuationToken=", StringComparison.Ordinal))
            {
                page.Headers.Add("x-ms-continuationtoken", "next");
            }
            return page;
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.ListAsync(AzureSnapshot.Populations(null)[0]!.AsObject(),
            s_cutoff, TestContext.Current.CancellationToken));

        Assert.Equal(message, error.Message);
        Assert.Equal(invalid == "count" ? 1 : 2, client.ApiRequests);
    }

    [Fact]
    public void ProductionTransportDoesNotFollowRedirects()
    {
        using var transport = AzureBuildClient.CreateHttpTransport();

        Assert.False(transport.AllowAutoRedirect);
    }

    [Fact]
    public async Task RejectsRedirectWithoutReportingProviderContentOrDestination()
    {
        using var client = CreateClient((_, _) => new(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://example.invalid/synthetic-private-data") },
            Content = new StringContent("synthetic-private-data"),
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.RepositoryIdAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Azure DevOps build/definitions/1602 returned HTTP 302.", error.Message);
        Assert.Equal(2, client.Requests);
        Assert.Equal(1, client.ApiRequests);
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
        using var client = CreateClient((path, _) =>
        {
            Assert.Equal("/dnceng/internal/_apis/build/definitions/1602", path);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject
                {
                    ["id"] = 1602, ["repository"] = new JsonObject { ["type"] = "TfsGit", ["id"] = RepositoryId, ["url"] = url },
                }.ToJsonString()),
            };
        });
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

    private static AzureBuildClient CreateClient(Func<string, string, HttpResponseMessage> response,
        Action<HttpRequestMessage>? inspect = null, string? discovery = null)
        => new(new BuildHandler(response, inspect, discovery), new AuthenticationHeaderValue("Bearer", "synthetic-token"));

    private sealed class BuildHandler(Func<string, string, HttpResponseMessage> response, Action<HttpRequestMessage>? inspect,
        string? discovery) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("dev.azure.com", request.RequestUri!.Host);
            Assert.Equal("Bearer synthetic-token", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Options)
            {
                Assert.Equal("/dnceng/_apis/", request.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(discovery ?? """
                        {"count":3,"value":[
                          {"id":"0cd358e1-9217-4d94-8269-1c1ee6f93dcf","area":"Build","resourceName":"Builds","routeTemplate":"{project}/_apis/build/{resource}/{buildId}","resourceVersion":8,"minVersion":"1.0","maxVersion":"7.2","releasedVersion":"7.1"},
                          {"id":"dbeaf647-6167-421a-bda9-c9327b25e2e6","area":"Build","resourceName":"Definitions","routeTemplate":"{project}/_apis/build/{resource}/{definitionId}","resourceVersion":8,"minVersion":"1.0","maxVersion":"7.2","releasedVersion":"7.1"},
                          {"id":"8baac422-4c6e-4de5-8532-db96d92acffa","area":"build","resourceName":"Timeline","routeTemplate":"{project}/_apis/{area}/builds/{buildId}/{resource}/{timelineId}","resourceVersion":3,"minVersion":"2.0","maxVersion":"7.2","releasedVersion":"7.1"}
                        ]}
                        """, new MediaTypeHeaderValue("application/json")),
                });
            }
            var path = request.RequestUri.AbsolutePath.ToLowerInvariant();
            Assert.StartsWith("/dnceng/internal/_apis/build/", path);
            Assert.Equal(HttpMethod.Get, request.Method);
            inspect?.Invoke(request);
            var result = response(path, request.RequestUri.Query);
            result.RequestMessage = request;
            return Task.FromResult(result);
        }
    }
}
