// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.TestTools;
using Microsoft.Extensions.Time.Testing;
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
        Assert.Equal(3, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("structured_failed_test", result["reason"]!.GetValue<string>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["artifact_outside_attempt", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Theory]
    [InlineData("Error")]
    [InlineData("Timeout")]
    [InlineData("Aborted")]
    public async Task CountsAdditionalTrxFailureOutcomes(string outcome)
    {
        var archive = Archive(("report.trx",
            $"""<TestRun><UnitTestResult outcome="{outcome}" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("structured_failed_test", result["reason"]!.GetValue<string>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task IncompleteAggregatePreservesItsVerifiedLowerBoundWhenLogsOverlap()
    {
        var failures = string.Concat(Enumerable.Range(0, 10).Select(i =>
            $"""<UnitTestResult testName="{i}" outcome="Failed" startTime="{At}"/>"""));
        var aggregate = Archive(("good.trx", $"<TestRun>{failures}</TestRun>"), ("bad.trx", "<TestRun>"));
        var log = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux"))),
            async (id, path, _, token) =>
            {
                var archive = id == 1 ? aggregate : log;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(10, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("malformed_result", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task CompleteAggregateDeduplicatesResultsAndSkipsCoveredLogs()
    {
        var zip = Archive(
            ("results.trx", $"""<TestRun xmlns="urn:trx"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("copy.xml", $"""<t:TestRun xmlns:t="urn:trx"><t:UnitTestResult outcome="Failed" startTime="{At}"></t:UnitTestResult></t:TestRun>"""),
            ("ci-health-aggregate.json", Marker((1, "logs-linux-ubuntu-latest", true))));
        var logs = Artifact(1, "logs-linux-ubuntu-latest");
        var aggregate = Artifact(2, "all-testresults");
        var downloaded = new List<long>();

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(logs, aggregate)), async (id, path, _, cancellationToken) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, zip, cancellationToken);
                return zip.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([2L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task CompleteMarkedAggregateIgnoresArtifactsFromLaterRerun()
    {
        const string rerunAt = "2026-12-14T12:22:00Z";
        var zip = Archive(
            ("results.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((1, "logs-initial-ubuntu-latest", true))));
        var run = Run();
        var rerun = false;
        var downloaded = new List<long>();

        Task<JsonObject?> Collect(JsonObject? cached) => GitHubEvidence.CollectAsync(run, cached, Now,
            (_, _) => Task.FromResult(rerun
                ? new JsonArray(Artifact(1, "logs-initial-ubuntu-latest"), Artifact(2, "all-testresults"),
                    Artifact(3, "all-testresults", rerunAt), Artifact(4, "logs-rerun", rerunAt))
                : new JsonArray(Artifact(1, "logs-initial-ubuntu-latest"), Artifact(2, "all-testresults"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, zip, token);
                return zip.LongLength;
            }, TestContext.Current.CancellationToken);

        var first = Assert.IsType<JsonObject>(await Collect(null));
        Assert.False(first["failed_test_cases_lower_bound"]!.GetValue<bool>());
        run["latest_attempt"] = 2;
        rerun = true;

        var cold = Assert.IsType<JsonObject>(await Collect(null));
        var refreshed = Assert.IsType<JsonObject>(await Collect(first));
        Assert.Equal([2L, 2L, 2L], downloaded);
        foreach (var result in new[] { cold, refreshed })
        {
            Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
            Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
            Assert.Empty(result["incomplete_reasons"]!.AsArray());
        }
    }

    [Fact]
    public async Task AggregateWithMissingSelectedArtifactIsOnlyALowerBound()
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", MarkerWithExpectedSources(
                ["logs-linux-ubuntu-latest", "logs-windows-windows-latest"],
                (2, "logs-linux-ubuntu-latest", true))));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux-ubuntu-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("missing_artifact", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task AggregateFromDifferentAttemptCannotContributeFailures()
    {
        var marker = JsonNode.Parse(Marker((2, "logs-linux-ubuntu-latest", true)))!.AsObject();
        marker["attempt"] = 2;
        var aggregate = Archive(
            ("report.trx", $"""
                <TestRun>
                  <UnitTestResult outcome="Failed" startTime="{At}"/>
                  <UnitTestResult outcome="Failed" startTime="{At}"/>
                </TestRun>
                """),
            ("ci-health-aggregate.json", marker.ToJsonString()));
        var log = Archive(("report.trx",
            $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux-ubuntu-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                var archive = id == 1 ? aggregate : log;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 2L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("unverifiable_provenance",
            Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"runId":"1","runAttempt":2}""", "artifact_outside_attempt")]
    [InlineData("""{"runId":"2","runAttempt":1}""", "artifact_outside_attempt")]
    [InlineData("""{"runId":"1","runAttempt":"2"}""", "unverifiable_provenance")]
    public async Task LogMetadataRejectsUnprovenReportsInsideTheAttemptWindow(string metadata, string reason)
    {
        const string rerunAt = "2026-12-14T12:04:00Z";
        var initialLog = Archive(
            ("test-artifact-metadata.json", """{"runId":"1","runAttempt":1}"""),
            ("initial.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var rerunLog = Archive(
            ("test-artifact-metadata.json", metadata),
            ("rerun.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{rerunAt}"/></TestRun>"""));

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-initial"), Artifact(2, "logs-rerun", rerunAt))),
            async (id, path, _, token) =>
            {
                var archive = id == 1 ? initialLog : rerunLog;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(reason,
            Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task UnlabeledLogCountsOnlyWhenTheRunHasOneAttempt()
    {
        var archive = Archive(("report.trx",
            $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var run = Run();
        Task<JsonObject?> Collect() => GitHubEvidence.CollectAsync(run, null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-tests"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken);

        run["latest_attempt"] = 1;
        var first = Assert.IsType<JsonObject>(await Collect());
        Assert.Equal(1, first["failed_test_cases"]!.GetValue<int>());
        Assert.False(first["failed_test_cases_lower_bound"]!.GetValue<bool>());

        run["latest_attempt"] = 2;
        var rerun = Assert.IsType<JsonObject>(await Collect());
        Assert.Equal(0, rerun["failed_test_cases"]!.GetValue<int>());
        Assert.True(rerun["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("unverifiable_provenance",
            Assert.Single(rerun["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task PartialAggregateDoesNotHideMoreFailuresInLogs()
    {
        var aggregate = Archive(("report.trx", $"""<TestRun id="aggregate"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-linux", false))));
        var log = Archive(("report.trx", $"""<TestRun id="logs"><UnitTestResult outcome="Failed" startTime="{At}"/><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux"))),
            async (id, path, _, token) =>
            {
                var archive = id == 1 ? aggregate : log;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(2, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task EqualFailureCountsFromDifferentReportsAreIncomplete()
    {
        var aggregate = Archive(("report.trx", $"""<TestRun id="aggregate"><UnitTestResult testName="A" outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-linux", false))));
        var log = Archive(("report.trx", $"""<TestRun id="logs"><UnitTestResult testName="B" outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux"))),
            async (id, path, _, token) =>
            {
                var archive = id == 1 ? aggregate : log;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task LaterCompleteAggregateDoesNotDiscardEarlierIncompleteEvidence()
    {
        var failed = string.Concat(Enumerable.Range(0, 3).Select(i =>
            $"""<UnitTestResult testName="{i}" outcome="Failed" startTime="{At}"/>"""));
        var incomplete = Archive(("good.trx", $"<TestRun>{failed}</TestRun>"), ("bad.trx", "<TestRun>"));
        var complete = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "all-testresults"))),
            async (id, path, _, token) =>
            {
                var archive = id == 1 ? incomplete : complete;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(3, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["malformed_result", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task CompleteAggregateSkipsLogsBeyondCompressedSizeLimit()
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-test-ubuntu-latest", true), (3, "logs-test-windows-latest", true))));
        var firstLog = Artifact(2, "logs-test-ubuntu-latest");
        var secondLog = Artifact(3, "logs-test-windows-latest");
        firstLog["size_in_bytes"] = 200L * 1024 * 1024;
        secondLog["size_in_bytes"] = 200L * 1024 * 1024;
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), firstLog, secondLog)),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Theory]
    [InlineData("logs-enumerate-tests-Linux")]
    [InlineData("logs-enumerate-tests-Windows")]
    [InlineData("logs-enumerate-tests-macOS")]
    [InlineData("logs-runsheet")]
    public async Task CompleteAggregateIgnoresInfrastructureArtifactsInEarlierMarkers(string infrastructureName)
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-test-ubuntu-latest", true), (3, infrastructureName, false))));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-test-ubuntu-latest"), Artifact(3, infrastructureName))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Theory]
    [InlineData("logs-enumerate-tests-Linux")]
    [InlineData("logs-runsheet")]
    public async Task InfrastructureArtifactsAloneDoNotProvideTestEvidence(string name)
    {
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, name))),
            UnexpectedDownload, TestContext.Current.CancellationToken));

        Assert.Equal("missing_artifact", result["reason"]!.GetValue<string>());
        Assert.Equal("missing_artifact", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task SimilarlyNamedTestLogIsNotIgnored()
    {
        var log = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-enumerate-tests-ubuntu-latest"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, log, token);
                return log.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task AggregateGapDownloadsOnlyUncoveredSources()
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun id="a"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-a-ubuntu-latest", true), (3, "logs-b-windows-latest", false))));
        var missing = Archive(("report.trx", $"""<TestRun id="b"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-a-ubuntu-latest"), Artifact(3, "logs-b-windows-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                var data = id == 1 ? aggregate : missing;
                await File.WriteAllBytesAsync(path, data, token);
                return data.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 3L], downloaded);
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task AggregateGapRemainsIncompleteWhenSourceIsNoLongerListed()
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", Marker((2, "logs-missing-windows-latest", false))));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task FailedDownloadWithNoListedSourceDoesNotCertifyAggregate()
    {
        var marker = JsonNode.Parse(Marker())!.AsObject();
        marker["downloads"]!["windows-latest"] = "failure";
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", marker.ToJsonString()));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("unverifiable_provenance", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownInventoryFallsBackToLogsAndRemainsIncomplete()
    {
        var marker = JsonNode.Parse(Marker())!.AsObject();
        marker["downloads"]!["ubuntu-latest"] = "unknown";
        marker["downloads"]!["windows-latest"] = "unknown";
        marker["downloads"]!["macos-latest"] = "unknown";
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", marker.ToJsonString()));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-test-ubuntu-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 2L], downloaded);
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task LegacyAggregateRetriesAtMostThreeTimesWithoutDownloadingLogs()
    {
        var aggregate = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var log = Artifact(2, "logs-large-ubuntu-latest");
        log["size_in_bytes"] = 300L * 1024 * 1024;
        var listings = new JsonArray(Artifact(1, "all-testresults"), log);
        var downloaded = new List<long>();
        JsonObject? result = null;
        for (var retry = 1; retry <= 4; retry++)
        {
            result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), result, $"2026-12-14T17:0{retry}:00Z",
                (_, _) => Task.FromResult(listings), async (id, path, _, token) =>
                {
                    downloaded.Add(id);
                    await File.WriteAllBytesAsync(path, aggregate, token);
                    return aggregate.LongLength;
                }, TestContext.Current.CancellationToken));
            Assert.Equal(Math.Min(retry, 3), result["retry_count"]!.GetValue<long>());
            Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
            Assert.Equal("unverifiable_provenance", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
        }
        Assert.Equal([1L, 1L, 1L], downloaded);
        Assert.Equal("2026-12-14T17:03:00+00:00", result!["observed_at"]!.GetValue<string>());
    }

    [Fact]
    public async Task LegacyZeroFailureAggregateReadsEligibleLogsWithinBudget()
    {
        var aggregate = Archive(("report.trx", "<TestRun/>"));
        var log = Archive(("report.trx",
            $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-linux-ubuntu-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                var archive = id == 1 ? aggregate : log;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L, 2L], downloaded);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["missing_artifact", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task LegacyZeroFailureAggregateDoesNotExceedCompressedBudgetForLogs()
    {
        var aggregate = Archive(("report.trx", "<TestRun/>"));
        var oversizedLog = Artifact(2, "logs-linux-ubuntu-latest");
        oversizedLog["size_in_bytes"] = 300L * 1024 * 1024;
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), oversizedLog)),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal([1L], downloaded);
        Assert.Equal(0, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["archive_size_limit", "unverifiable_provenance"],
            result["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Theory]
    [InlineData("""{"version":"1"}""")]
    [InlineData("""{"version":2,"run_id":1,"attempt":1,"sources":[]}""")]
    [InlineData("""{"version":1,"run_id":1,"attempt":1,"downloads":{"ubuntu-latest":"failure","windows-latest":"success","macos-latest":"success"},"sources":[{"id":2,"name":"logs-test-ubuntu-latest","covered":true}]}""")]
    public async Task InvalidAggregateMarkerFallsBackToLogs(string marker)
    {
        var aggregate = Archive(
            ("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""),
            ("ci-health-aggregate.json", marker));
        var downloaded = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "all-testresults"), Artifact(2, "logs-test-ubuntu-latest"))),
            async (id, path, _, token) =>
            {
                downloaded.Add(id);
                await File.WriteAllBytesAsync(path, aggregate, token);
                return aggregate.LongLength;
            }, TestContext.Current.CancellationToken));
        Assert.Equal([1L, 2L], downloaded);
        Assert.Equal("malformed_result", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData("expired_artifact")]
    [InlineData("artifact_outside_attempt")]
    [InlineData("unverifiable_provenance")]
    [InlineData("missing_attempt_window")]
    public void RetriesIncompleteReasonsAlongsideVerifiedFailuresWithinRetryWindow(string reason)
    {
        var evidence = new JsonObject
        {
            ["reason"] = "structured_failed_test",
            ["incomplete_reasons"] = new JsonArray(reason),
        };
        var now = DateTimeOffset.Parse(Now);

        Assert.True(GitHubEvidence.NeedsRetry(evidence, 1, now.AddHours(-1), now));
        Assert.False(GitHubEvidence.NeedsRetry(evidence, 3, now.AddHours(-1), now));
        Assert.False(GitHubEvidence.NeedsRetry(evidence, 1, now.AddHours(-25), now));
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

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task DownloadThatExpiresDoesNotBlockEvidenceFromAnotherArchive(HttpStatusCode status)
    {
        var zip = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"))),
            async (id, path, _, cancellationToken) =>
            {
                if (id == 1)
                {
                    throw new GitHubApiException("gone", status);
                }
                await File.WriteAllBytesAsync(path, zip, cancellationToken);
                return zip.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("expired_artifact", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task RetriesUnavailableArtifactEvenWhenAnotherArchiveHasVerifiedFailures()
    {
        var artifacts = new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"));
        var unavailable = true;
        var token = TestContext.Current.CancellationToken;
        var first = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(artifacts), Download, token));
        Assert.Equal(1, first["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("expired_artifact", Assert.Single(first["incomplete_reasons"]!.AsArray())!.GetValue<string>());

        unavailable = false;
        var retry = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), first, Now,
            (_, _) => Task.FromResult(artifacts), Download, token));
        Assert.Equal(2, retry["failed_test_cases"]!.GetValue<int>());
        Assert.Empty(retry["incomplete_reasons"]!.AsArray());
        Assert.Equal(2, retry["retry_count"]!.GetValue<long>());

        async Task<long> Download(long id, string path, long maximum, CancellationToken cancellationToken)
        {
            if (id == 1 && unavailable)
            {
                throw new GitHubApiException("gone", HttpStatusCode.NotFound);
            }
            var archive = Archive(("report.trx", $"""<TestRun id="{id}"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
            await File.WriteAllBytesAsync(path, archive, cancellationToken);
            return archive.LongLength;
        }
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

        var refreshed = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), prior, "2026-12-15T17:00:00Z",
            (_, _) => Task.FromResult(listedExpired ? new JsonArray(expired) : new JsonArray()), UnexpectedDownload, cancellation));

        Assert.Equal(1, refreshed["failed_test_cases"]!.GetValue<int>());
        Assert.Equal(listedExpired ? ["expired_artifact", "missing_artifact"] : ["missing_artifact"],
            refreshed["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialExpiryPreservesHigherVerifiedCountButAllowsHigherNewCount(bool listedExpired)
    {
        var previous = new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"));
        var cancellationToken = TestContext.Current.CancellationToken;
        var cached = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(previous), Download, cancellationToken));
        Assert.Equal(2, cached["failed_test_cases"]!.GetValue<int>());

        var expired = Artifact(1, "logs-first");
        expired["expired"] = listedExpired;
        // Changed listing metadata forces reinspection even when GitHub has not marked the artifact expired.
        expired["updated_at"] = Now;
        var current = new JsonArray(expired, Artifact(2, "logs-second"));
        var retained = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), cached, Now, (_, _) => Task.FromResult(current),
            ExpiringDownload, cancellationToken));
        Assert.Equal(2, retained["failed_test_cases"]!.GetValue<int>());
        Assert.True(retained["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(["expired_artifact", "missing_artifact"],
            retained["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));

        current.Add(Artifact(3, "logs-third"));
        current.Add(Artifact(4, "logs-fourth"));
        var increased = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), cached, Now,
            (_, _) => Task.FromResult(current), ExpiringDownload, cancellationToken));
        Assert.Equal(3, increased["failed_test_cases"]!.GetValue<int>());
        Assert.Equal(["expired_artifact", "missing_artifact"],
            increased["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));

        Task<long> ExpiringDownload(long id, string path, long maximum, CancellationToken token)
        {
            if (id == 1)
            {
                Assert.False(listedExpired);
                throw new GitHubApiException("gone", HttpStatusCode.Gone);
            }
            return Download(id, path, maximum, token);
        }

        static async Task<long> Download(long id, string path, long maximum, CancellationToken token)
        {
            var archive = Archive(("report.trx", $"""<TestRun id="{id}"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
            await File.WriteAllBytesAsync(path, archive, token);
            return archive.LongLength;
        }
    }

    [Fact]
    public async Task ArtifactMissingFromNonemptyListingDoesNotLowerVerifiedCount()
    {
        var token = TestContext.Current.CancellationToken;
        var cached = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"))), Download, token));
        Assert.Equal(2, cached["failed_test_cases"]!.GetValue<int>());

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), cached, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(2, "logs-second"))), Download, token));

        Assert.Equal(2, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("missing_artifact", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());

        static async Task<long> Download(long id, string path, long maximum, CancellationToken token)
        {
            var archive = Archive(("report.trx", $"""<TestRun id="{id}"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
            await File.WriteAllBytesAsync(path, archive, token);
            return archive.LongLength;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ArtifactLossRemainsIncompleteAcrossRetriesEvenWhenCountDoesNotDecrease(bool downloadFails, bool increases)
    {
        var token = TestContext.Current.CancellationToken;
        var listings = new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-second"));
        var extraFailure = false;
        var prior = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(listings), Download, token));
        listings.RemoveAt(0);
        extraFailure = increases;
        var changed = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), prior, Now,
            (_, _) => Task.FromResult(listings), downloadFails ? Fail : Download, token));
        Assert.Equal(increases ? 3 : 2, changed["failed_test_cases"]!.GetValue<int>());
        Assert.Equal(downloadFails ? ["malformed_archive", "missing_artifact"] : ["missing_artifact"],
            changed["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));

        extraFailure = false;
        var retried = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), changed, Now,
            (_, _) => Task.FromResult(listings), Download, token));
        Assert.Equal(increases ? 3 : 2, retried["failed_test_cases"]!.GetValue<int>());
        Assert.True(retried["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("missing_artifact", Assert.Single(retried["incomplete_reasons"]!.AsArray())!.GetValue<string>());

        static Task<long> Fail(long id, string path, long maximum, CancellationToken token) =>
            throw new GitHubApiException("Read failed.") { DownloadFailure = GitHubDownloadFailure.ResponseBody };

        async Task<long> Download(long id, string path, long maximum, CancellationToken token)
        {
            var count = id == 1 ? 0 : extraFailure ? 3 : 2;
            var failures = string.Concat(Enumerable.Range(0, count).Select(i =>
                $"""<UnitTestResult testName="{id}-{i}" outcome="Failed" startTime="{At}"/>"""));
            var archive = Archive(("report.trx", $"<TestRun>{failures}</TestRun>"));
            await File.WriteAllBytesAsync(path, archive, token);
            return archive.LongLength;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task UnavailableArtifactListingIsIncompleteAndRetainsCarriedEvidence(HttpStatusCode status)
    {
        Task<JsonArray> Deleted(long _, CancellationToken __) => throw new GitHubApiException("deleted", status);
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = Run();
        var prior = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(run, null, Now,
            (_, _) => Task.FromResult(new JsonArray()), UnexpectedDownload, cancellationToken));
        var unavailable = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(
            run, prior, Now, Deleted, UnexpectedDownload, cancellationToken));
        Assert.True(unavailable["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("missing_artifact", Assert.Single(unavailable["incomplete_reasons"]!.AsArray())!.GetValue<string>());

        run["source_refresh"] = new JsonObject { ["state"] = "unverified" };
        var carried = await GitHubEvidence.CollectAsync(run, unavailable, "2026-12-15T17:00:00Z",
            (_, _) => throw new InvalidOperationException("Unexpected artifact listing."), UnexpectedDownload, cancellationToken);
        Assert.True(JsonNode.DeepEquals(unavailable, carried));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task UnavailableArtifactListingWithoutCachedEvidenceRetriesAtMostThreeTimes(HttpStatusCode status)
    {
        var calls = 0;
        Task<JsonArray> Deleted(long _, CancellationToken __)
        {
            calls++;
            throw new GitHubApiException("deleted", status);
        }

        JsonObject? cached = null;
        for (var refresh = 1; refresh <= 4; refresh++)
        {
            cached = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(
                Run(), cached, Now, Deleted, UnexpectedDownload, TestContext.Current.CancellationToken));
            Assert.Equal(Math.Min(refresh, 3), cached["retry_count"]!.GetValue<long>());
            Assert.True(cached["failed_test_cases_lower_bound"]!.GetValue<bool>());
            Assert.Equal("missing_artifact",
                Assert.Single(cached["incomplete_reasons"]!.AsArray())!.GetValue<string>());
        }

        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task UnavailableArtifactListingRetainsVerifiedFailuresAsLowerBound(HttpStatusCode status)
    {
        var archive = Archive(("report.trx",
            $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        Task<JsonArray> Deleted(long _, CancellationToken __) => throw new GitHubApiException("deleted", status);
        var cancellationToken = TestContext.Current.CancellationToken;
        var run = Run();
        var verified = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(run, null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))),
            async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, cancellationToken));
        var unavailable = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(
            run, verified, "2026-12-14T17:01:00Z", Deleted, UnexpectedDownload, cancellationToken));

        Assert.Equal(1, unavailable["failed_test_cases"]!.GetValue<int>());
        Assert.True(unavailable["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal("missing_artifact", Assert.Single(unavailable["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task TreatsBoundedTransportDownloadAsACollectionLimit()
    {
        var artifact = Artifact(10, "logs-linux");
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(artifact)), (_, _, _, _) =>
                throw new GitHubApiException("Size limit.") { DownloadFailure = GitHubDownloadFailure.SizeLimit },
            TestContext.Current.CancellationToken));

        Assert.Equal("archive_size_limit", result["reason"]!.GetValue<string>());
        Assert.Equal(0, result["failed_test_cases"]!.GetValue<int>());
        Assert.True(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(GitHubDownloadFailure.ResponseBody)]
    [InlineData(GitHubDownloadFailure.SizeLimit)]
    public async Task BodyFailureIsRetriedFromCleanStagingAndPreservesVerifiedCountWhenExhausted(GitHubDownloadFailure? retryFailure)
    {
        var archive = Archive(("report.trx", $"""<TestRun id="full"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var listings = new JsonArray(Artifact(1, "logs-first"));
        var cancellationToken = TestContext.Current.CancellationToken;
        var prior = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(listings), Complete, cancellationToken));
        var refreshedAt = "2026-12-15T17:00:00Z";
        listings[0]!["updated_at"] = refreshedAt;
        var allowances = new List<long>();
        string? staging = null;
        var refreshed = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), prior, refreshedAt,
            (_, _) => Task.FromResult(listings), async (id, path, maximum, token) =>
            {
                staging = Path.GetDirectoryName(path)!;
                Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.GetDirectoryName(staging));
                Assert.False(File.Exists(path));
                allowances.Add(maximum);
                if (allowances.Count == 1)
                {
                    await File.WriteAllTextAsync(path, "short", token);
                    throw new GitHubApiException("Remote IO.") { DownloadFailure = GitHubDownloadFailure.ResponseBody };
                }
                if (retryFailure is { } failure)
                {
                    throw new GitHubApiException("Retry failed.") { DownloadFailure = failure };
                }
                return await Complete(id, path, maximum, token);
            }, cancellationToken));

        Assert.Equal(2, allowances.Count);
        Assert.Equal(5L, allowances[0] - allowances[1]);
        Assert.False(Directory.Exists(staging));
        Assert.Equal("structured_failed_test", refreshed["reason"]!.GetValue<string>());
        Assert.Equal(1, refreshed["failed_test_cases"]!.GetValue<int>());
        Assert.True(refreshed["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Equal(retryFailure switch
        {
            GitHubDownloadFailure.ResponseBody => ["malformed_archive", "missing_artifact"],
            GitHubDownloadFailure.SizeLimit => ["archive_size_limit", "missing_artifact"],
            _ => ["missing_artifact"],
        },
            refreshed["incomplete_reasons"]!.AsArray().Select(node => node!.GetValue<string>()));

        if (retryFailure == GitHubDownloadFailure.ResponseBody)
        {
            var recovered = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), refreshed, refreshedAt,
                (_, _) => Task.FromResult(listings), Complete, cancellationToken));
            Assert.Equal(2L, recovered["retry_count"]!.GetValue<long>());
            Assert.True(recovered["failed_test_cases_lower_bound"]!.GetValue<bool>());
            Assert.Equal("missing_artifact", Assert.Single(recovered["incomplete_reasons"]!.AsArray())!.GetValue<string>());
        }

        async Task<long> Complete(long id, string path, long maximum, CancellationToken token)
        {
            await File.WriteAllBytesAsync(path, archive, token);
            return archive.LongLength;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedTransferIsOptionalButAuthorizationAndListingErrorsStillPropagate(bool duringListing)
    {
        var error = new GitHubApiException("forbidden", HttpStatusCode.Forbidden);
        var cancellationToken = TestContext.Current.CancellationToken;
        var calls = 0;
        var observed = await Assert.ThrowsAsync<GitHubApiException>(() => GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => duringListing ? throw error : Task.FromResult(new JsonArray(Artifact(1, "logs-first"))),
            (_, _, _, _) =>
            {
                calls++;
                throw error;
            }, cancellationToken));
        Assert.Same(error, observed);
        Assert.Equal(duringListing ? 0 : 1, calls);

        var incomplete = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"))),
            (_, _, _, _) => throw new GitHubApiException("Read failed.") { DownloadFailure = GitHubDownloadFailure.ResponseBody },
            cancellationToken));
        Assert.Equal("malformed_archive", incomplete["reason"]!.GetValue<string>());
        Assert.Equal(0, incomplete["failed_test_cases"]!.GetValue<int>());
    }

    [Fact]
    public async Task AttemptDeadlineCancelsInFlightDownloadAndRetainsEarlierArchiveFailures()
    {
        var clock = new FakeTimeProvider();
        var archive = Archive(("report.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        var downloadIds = new List<long>();
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-first"), Artifact(2, "logs-stalls"), Artifact(3, "logs-later"))),
            async (id, path, _, token) =>
            {
                downloadIds.Add(id);
                if (id == 2)
                {
                    clock.Advance(TimeSpan.FromMinutes(3));
                    // Check before waiting so the pre-fix failure cannot hang the test.
                    Assert.True(token.IsCancellationRequested);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken, clock));

        Assert.Equal([1L, 2L], downloadIds);
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("collection_time_limit", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task CountsFailuresInNestedSuitesUnderASingleSuiteRoot()
    {
        var archive = Archive(("results.xml", $"""<testsuite><testsuite><testcase timestamp="{At}"><failure/></testcase></testsuite></testsuite>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task JUnitTestcaseFallsBackToEnclosingSuiteTimestamp()
    {
        var archive = Archive(("results.xml",
            $"""<testsuites><testsuite timestamp="{At}"><testcase><failure/></testcase></testsuite></testsuites>"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.False(result["failed_test_cases_lower_bound"]!.GetValue<bool>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Fact]
    public async Task StreamsLargeJUnitTextAndDeduplicatesEquivalentNestedSuites()
    {
        var longText = new string('x', 3 * 1024 * 1024) + "🙂";
        var archive = Archive(
            ("results.xml", $"<testsuites xmlns=\"urn:junit\"><testsuite><testcase timestamp=\"{At}\"><failure>{longText}</failure></testcase><testsuite><testcase timestamp=\"{At}\"><error/></testcase></testsuite>tail</testsuite></testsuites>"),
            ("copy.xml", $"<t:testsuites xmlns:t=\"urn:junit\"><t:testsuite><t:testcase timestamp=\"{At}\"><t:failure><![CDATA[{longText}]]></t:failure></t:testcase><t:testsuite><t:testcase timestamp=\"{At}\"><t:error></t:error></t:testcase></t:testsuite>tail</t:testsuite></t:testsuites>"));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));
        Assert.Equal(2, result["failed_test_cases"]!.GetValue<int>());
        Assert.Empty(result["incomplete_reasons"]!.AsArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedCDataDoesNotHideFailuresInLaterReports(bool separateArchives)
    {
        var text = new string('x', 5 * 1024 * 1024);
        var cdata = ("cdata.xml", $"<testsuite><testcase timestamp=\"{At}\"><failure><![CDATA[{text}]]></failure></testcase></testsuite>");
        var plain = ("plain.xml", $"<testsuite><testcase timestamp=\"{At}\"><failure>{text}</failure></testcase></testsuite>");
        var first = separateArchives ? Archive(cdata) : Archive(cdata, plain);
        var second = separateArchives ? Archive(plain) : null;
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(separateArchives
                ? new JsonArray(Artifact(1, "logs-linux"), Artifact(2, "logs-windows"))
                : new JsonArray(Artifact(1, "logs-linux"))), async (id, path, _, token) =>
            {
                var archive = id == 1 ? first : second!;
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));
        Assert.Equal(1, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("malformed_result", Assert.Single(result["incomplete_reasons"]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsMalformedOrOverlyDeepReportWithoutCountingItsParsedRows(bool deep)
    {
        var invalidSuffix = deep ? string.Concat(Enumerable.Repeat("<nested>", 129)) : "<";
        var archive = Archive(("invalid.trx", $"""<TestRun><UnitTestResult outcome="Failed" startTime="{At}"/>{invalidSuffix}"""));
        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));
        Assert.Equal(0, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("malformed_result", result["reason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsEvidenceFromDamagedZipEntry(bool corruptDeflate)
    {
        var archive = Archive(("report.trx", $"""<TestRun id="full"><UnitTestResult outcome="Failed" startTime="{At}"/></TestRun>"""));
        if (corruptDeflate)
        {
            // After the fixed local header, filename and extra fields, set the
            // first DEFLATE block's type bits to the reserved value 3.
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(26));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(28));
            archive[30 + nameLength + extraLength] |= 0b110;
        }
        else
        {
            // Corrupt the CRC at offset 16 within the central directory file header.
            var header = archive.AsSpan().LastIndexOf("PK\u0001\u0002"u8);
            Assert.InRange(header, 0, archive.Length - 17);
            archive[header + 16] ^= 1;
        }

        var result = Assert.IsType<JsonObject>(await GitHubEvidence.CollectAsync(Run(), null, Now,
            (_, _) => Task.FromResult(new JsonArray(Artifact(1, "logs-linux"))), async (_, path, _, token) =>
            {
                await File.WriteAllBytesAsync(path, archive, token);
                return archive.LongLength;
            }, TestContext.Current.CancellationToken));
        Assert.Equal(0, result["failed_test_cases"]!.GetValue<int>());
        Assert.Equal("malformed_archive", result["reason"]!.GetValue<string>());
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

    private static string Marker(params (long Id, string Name, bool Covered)[] sources) =>
        MarkerWithExpectedSources(
            sources.Select(source => source.Name)
                .Where(name => !name.StartsWith("logs-enumerate-tests-", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("logs-runsheet", StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            sources);

    private static string MarkerWithExpectedSources(string[] expectedSources, params (long Id, string Name, bool Covered)[] sources) => new JsonObject
    {
        ["version"] = 1, ["run_id"] = 1, ["attempt"] = 1,
        ["downloads"] = new JsonObject
        {
            ["ubuntu-latest"] = "success", ["windows-latest"] = "success", ["macos-latest"] = "success",
        },
        ["expected_sources_known"] = true,
        ["expected_sources"] = new JsonArray(expectedSources.Select(source => (JsonNode?)JsonValue.Create(source)).ToArray()),
        ["sources"] = new JsonArray(sources.Select(source => (JsonNode?)new JsonObject
        {
            ["id"] = source.Id, ["name"] = source.Name, ["covered"] = source.Covered,
        }).ToArray()),
    }.ToJsonString();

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
