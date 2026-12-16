// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using Xunit;

namespace CiHealth.Tests;

public class GitHubEvidenceTests
{
    private const string At = "2026-12-14T12:02:00Z";
    private const string Now = "2026-12-14T17:00:00Z";

    [Fact]
    public async Task ReusesPythonArtifactEvidenceWithoutDownloadingAfterLaneRename()
    {
        var run = Run();
        var cached = new JsonObject
        {
            ["run_id"] = 1L, ["identity"] = "github:1", ["lane_id"] = "old-lane",
            ["created_at"] = At, ["initial_attempt"] = 1, ["initial_started_at"] = At,
            ["initial_completed_at"] = At, ["observed_at"] = At, ["retry_count"] = 1,
            ["artifact_identity"] = "sha256:f4d8c2e3a06f2ee72143de2d8d712c436896a30c10d365961173b46f629c2124",
            ["parser_version"] = 3, ["selection_policy_version"] = 2,
            ["kind"] = "test", ["reason"] = "structured_failed_test", ["failed_test_cases"] = 2,
        };
        var artifact = Artifact(10, "logs-linux-☃");
        artifact["workflow_run"] = new JsonObject { ["head_branch"] = "máin", ["repository_id"] = 9007199254740993L, ["id"] = 1 };

        var refreshed = await GitHubEvidence.CollectAsync(run, cached, Now, (_, _) => Task.FromResult(new JsonArray(artifact)),
            UnexpectedDownload, TestContext.Current.CancellationToken);

        var expected = cached.DeepClone().AsObject();
        expected["lane_id"] = "delivery";
        Assert.True(JsonNode.DeepEquals(expected, refreshed));
    }

    [Fact]
    public async Task CountsOnlyProvenFailuresAndDoesNotMixRejectedAggregateWithLogs()
    {
        var aggregate = Archive(("aggregate.trx", $"""
            <TestRun id="aggregate"><UnitTestResult outcome="Failed" startTime="{At}"/>
            <UnitTestResult outcome="Failed"/></TestRun>
            """));
        var trx = $"""
            <TestRun id="logs" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <UnitTestResult outcome="Failed" startTime="2026-12-14T11:57:00Z" testName="private-name"/>
              <UnitTestResult outcome="Failed" startTime="{At}" endTime="2026-12-14T12:08:00Z"/>
            </TestRun>
            """;
        var log = Archive(("results.trx", trx), ("copy.trx", trx), ("junit.xml", $"""
            <testsuites><testsuite timestamp="{At}">
              <testcase timestamp="2026-12-14T14:07:00+02:00"><failure>private-details</failure></testcase>
              <testcase><error/></testcase>
            </testsuite></testsuites>
            """), ("mocha.json", """{"failures":[{"timestamp":"2026-12-14T12:02:00Z"}]}"""));
        var archives = new Dictionary<long, byte[]> { [10] = aggregate, [15] = log, [20] = log };
        var listings = new JsonArray(Artifact(20, "logs-b"), Artifact(15, "logs-a"),
            Artifact(10, "all-testresults"), Artifact(2, "logs-rerun", "2026-12-14T13:02:00Z"));
        var downloaded = new List<long>();

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(listings), async (id, path, _, cancellationToken) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, archives[id], cancellationToken);
                return archives[id].LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([10L, 15L, 20L], downloaded);
        Assert.Equal(2, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("structured_failed_test", result["reason"]!.GetValue<string>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["artifact_outside_attempt", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task AuthoritativeAggregateDeduplicatesEquivalentNamespacedReportsAndSkipsLogs()
    {
        var zip = Archive(
            ("results.trx", $"""<TestRun xmlns="urn:trx"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("copy.xml", $"""<t:TestRun xmlns:t="urn:trx"><t:UnitTestResult outcome="Failed" startTime="{At}"></t:UnitTestResult></t:TestRun>"""));
        var logs = Artifact(1, "logs-linux");
        var aggregate = Artifact(2, "all-testresults");

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(logs, aggregate)), async (id, path, _, cancellationToken) =>
            {
                Assert.Equal(2L, id);
                await File.WriteAllBytesAsync(path, zip, cancellationToken);
                return zip.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task ExpiredArtifactIsNotDownloadedAndRechecksUpToThreeObservations()
    {
        var artifact = Artifact(10, "logs-linux");
        artifact["expired"] = true;
        var listings = new JsonArray(artifact);
        JsonObject? result = null;
        for (var retry = 1; retry <= 4; retry++)
        {
            result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), result, $"2026-12-14T17:0{retry}:00Z",
                (_, _) => Task.FromResult(listings), UnexpectedDownload, TestContext.Current.CancellationToken));
            Assert.Equal("expired_artifact", result["reason"]!.GetValue<string>());
            Assert.Equal(Math.Min(retry, 3), result["retry_count"]!.GetValue<long>());
        }

        Assert.Equal("2026-12-14T17:03:00+00:00", result!["observed_at"]!.GetValue<string>());
    }

    [Fact]
    public async Task DownloadThatExpiresDoesNotBlockEvidenceFromAnotherArchive()
    {
        var zip = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"))),
            async (id, path, _, cancellationToken) =>
            {
                if (id == 1)
                {
                    throw new GitHubApiException("gone", HttpStatusCode.Gone);
                }
                await File.WriteAllBytesAsync(path, zip, cancellationToken);
                return zip.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("expired_artifact", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotRetainsVerifiedFailureWhenItsArtifactVanishesOrExpires(bool listedExpired)
    {
        var zip = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var cancellation = TestContext.Current.CancellationToken;
        var prior = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, zip, token);
                return zip.LongLength;
            }, cancellation));
        Assert.Equal(1, prior["failed_test_cases"]!.GetValue<int>());
        var expired = Artifact(1, "logs-first");
        expired["expired"] = true;

        var refreshed = await GitHubEvidence.CollectAsync(Run(), prior, "2026-12-15T17:00:00Z",
            (_, _) => Task.FromResult(listedExpired ? new JsonArray(expired) : new JsonArray()), UnexpectedDownload, cancellation);

        Assert.True(JsonNode.DeepEquals(prior, refreshed));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task CannotClassifyDeletedRunButRetainsMatchingCarriedEvidence(HttpStatusCode status)
    {
        Task<JsonArray> Deleted(long _, CancellationToken __) => throw new GitHubApiException("deleted", status);
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = Run();
        var prior = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(run, null, Now,
            (_, _) => Task.FromResult(new JsonArray()), UnexpectedDownload, cancellationToken));
        Assert.Null(await GitHubEvidence.CollectAsync(run, prior, Now, Deleted, UnexpectedDownload, cancellationToken));

        run["source_refresh"] = new JsonObject { ["state"] = "unverified" };
        var carried = await GitHubEvidence.CollectAsync(run, prior, "2026-12-15T17:00:00Z",
            (_, _) => throw new InvalidOperationException("Unexpected artifact listing."), UnexpectedDownload, cancellationToken);
        Assert.True(JsonNode.DeepEquals(prior, carried));
    }

    [Fact]
    public async Task TreatsBoundedTransportDownloadAsACollectionLimit()
    {
        var artifact = Artifact(10, "logs-linux");
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(artifact)), (_, _, maximum, _) =>
                throw new GitHubApiException($"GET /repos/microsoft/aspire/actions/artifacts/10/zip: response exceeds the {maximum}-byte limit."),
            TestContext.Current.CancellationToken));

        Assert.Equal("archive_size_limit", result["reason"]!.GetValue<string>());
        Assert.Equal(0, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
    }

    [Fact]
    public async Task StopsAtTheCombinedArchiveEntryLimitAndRetainsPriorFailures()
    {
        var first = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        using var output = new MemoryStream();
        using (var package = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 25_000; i++)
            {
                package.CreateEntry($"{i}/");
            }
        }
        var listings = new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-many"), Artifact(3, "logs-later"));
        var downloaded = new List<long>();

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(listings), async (id, path, _, cancellationToken) =>
            {
                downloaded.Add(id);
                var data = id == 1 ? first : output.ToArray();
                await File.WriteAllBytesAsync(path, data, cancellationToken);
                return data.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 2L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("archive_entry_limit", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task PropagatesCancellationDuringDownload()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), (_, _, _, cancellationToken) =>
            {
                cancelled.Cancel();
                return Task.FromCanceled<long>(cancellationToken);
            }, cancelled.Token));
    }

    private static JsonObject Run() => new()
    {
        ["id"] = 1L, ["identity"] = "github:1", ["source"] = "github", ["lane_id"] = "delivery",
        ["workflow"] = "ci.yml", ["created_at"] = At, ["initial_attempt"] = 1, ["counted"] = true,
        ["initial_conclusion"] = "failure", ["initial_started_at"] = At, ["initial_completed_at"] = At,
    };

    private static JsonObject Artifact(long id, string name, string createdAt = At) => new()
    {
        ["id"] = id, ["name"] = name, ["size_in_bytes"] = 100, ["created_at"] = createdAt, ["expired"] = false,
    };

    private static Task<long> UnexpectedDownload(long id, string path, long maximum, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"Unexpected download of artifact {id}.");

    private static byte[] Archive(params (string Name, string Contents)[] files)
    {
        using var output = new MemoryStream();
        using (var package = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, contents) in files)
            {
                using var stream = package.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(contents));
            }
        }

        return output.ToArray();
    }
}
