// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Aspire.TestUtilities;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Exercises grouped cause issues: fresh issue state, metadata migration, bounded identities and observation validation.</summary>
public sealed partial class AnalyzeCiFailureGroupedPublicationTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["git"])]
    public async Task PushRecurrenceFilesNewLinkedIssueWithoutEditingClosedIssue(bool oversized)
    {
        await WriteGroupedFixtureAsync();
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "persist-individual-issues"), "");
        var body = ExistingGroupedIssue.Replace(
            "Operator notes: keep this.",
            oversized
            ? "Operator notes: keep this." + new string('x', count: 65000)
            : "Operator notes: keep this.\n<!-- ci-failure-tests:start -->",
            StringComparison.Ordinal);

        var result = await RunSuccessfulGroupedPublicationAsync(body: body, state: "closed");

        Assert.True(result.ExitCode == 0, result.Output);
        var created = Assert.Single(PublicationMutations, request =>
            request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/issues", StringComparison.Ordinal));
        Assert.Equal("POST", created["method"]!.GetValue<string>());
        Assert.Equal("/repos/microsoft/aspire/issues", created["path"]!.GetValue<string>());
        var createdBody = created["body"]!["body"]!.GetValue<string>();
        Assert.Contains("Previous issue: https://github.com/microsoft/aspire/issues/77", createdBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Operator notes: keep this.", createdBody, StringComparison.Ordinal);
        var remote = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show", "refs/heads/memory/ci-failure-analysis:causes/debugger-timeout.json"]);
        var episodes = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue.json")))!.AsArray();
        Assert.Equal(2, episodes.Count);
        Assert.Equal("closed", episodes[0]!["state"]!.GetValue<string>());
        Assert.Equal(body, episodes[0]!["body"]!.GetValue<string>());
        Assert.Equal(episodes[1]!["html_url"]!.GetValue<string>(), JsonNode.Parse(remote.Output)!["issue_url"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("2026-10-21T01:00:00Z")]
    [InlineData("2026-10-22T09:00:00Z")]
    [RequiresTools(["git"])]
    public async Task RunThatFailedBeforeTheIssueClosedIsRecordedInHistoryOnly(string closedAt)
    {
        // The run is observed at 2026-10-21T01:00:00Z, at or before both close times: it belongs to the
        // closed episode (for example, it failed before the fix merged), so it is not a recurrence.
        await WriteGroupedFixtureAsync();
        await InitializePublicationRemoteAsync(history: null);
        var issue = new JsonObject
        {
            ["number"] = 77,
            ["state"] = "closed",
            ["closed_at"] = closedAt,
            ["body"] = ExistingGroupedIssue,
            ["html_url"] = "https://github.com/microsoft/aspire/issues/77",
            ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
        };
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue.json"), new JsonArray(issue.DeepClone()).ToJsonString());

        var result = await RunPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain(PublicationMutations, request =>
            request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/issues", StringComparison.Ordinal));
        Assert.True(JsonNode.DeepEquals(
            new JsonArray(issue),
            JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue.json")))));
        Assert.Contains("Cause debugger-timeout occurred before issue #77 was closed; recorded in history only.", result.Output, StringComparison.Ordinal);
        var remote = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show", "refs/heads/memory/ci-failure-analysis:causes/debugger-timeout.json"]);
        var history = JsonNode.Parse(remote.Output)!;
        Assert.Equal("https://github.com/microsoft/aspire/issues/77", history["issue_url"]!.GetValue<string>());
        Assert.Equal("2026-10-21T01:00:00Z", Assert.Single(history["occurrences"]!.AsArray())!["observed_at"]!.GetValue<string>());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task RunThatFailedAfterTheIssueClosedFilesNewLinkedIssue()
    {
        await WriteGroupedFixtureAsync();
        await InitializePublicationRemoteAsync(history: null);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "issue.json"), new JsonArray(new JsonObject
        {
            ["number"] = 77,
            ["state"] = "closed",
            ["closed_at"] = "2026-10-21T00:59:59Z",
            ["body"] = ExistingGroupedIssue,
            ["html_url"] = "https://github.com/microsoft/aspire/issues/77",
            ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
        }).ToJsonString());

        var result = await RunPublicationCommandAsync("2026-10-21T01:00:00Z");

        Assert.True(result.ExitCode == 0, result.Output);
        var created = Assert.Single(PublicationMutations, request =>
            request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/issues", StringComparison.Ordinal));
        Assert.Equal("POST /repos/microsoft/aspire/issues", $"{created["method"]} {created["path"]}");
        Assert.Contains("Previous issue: https://github.com/microsoft/aspire/issues/77", created["body"]!["body"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["git"])]
    public async Task GroupedPublicationUsesFreshIssueBodyAndStateAfterInventoryLookup(bool storedLink)
    {
        await WriteGroupedFixtureAsync();
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "issue-details.json"),
            new JsonObject
            {
                ["number"] = 77,
                ["state"] = "open",
                ["body"] = ExistingGroupedIssue.Replace("keep this.", "new operator note.", StringComparison.Ordinal),
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
            }.ToJsonString());

        var history = storedLink ? JsonNode.Parse("""
            {"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","error_pattern":"Connection timed out","issue_url":"https://github.com/microsoft/aspire/issues/77","occurrences":[]}
            """)!.AsObject() : null;
        var result = await RunSuccessfulGroupedPublicationAsync(history, ExistingGroupedIssue);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("new operator note.", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md")), StringComparison.Ordinal);
        Assert.Contains("GET /repos/microsoft/aspire/issues/77", PublicationCalls);
        var patches = PublicationMutations.Where(request => request["method"]!.GetValue<string>() == "PATCH" &&
            request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues/77");
        Assert.Contains(patches, request => request["body"]!["body"]?.GetValue<string>().Contains("new operator note.", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("valid", false)]
    [InlineData("valid", true)]
    [InlineData("unsupported", false)]
    [InlineData("oversized", false)]
    [InlineData("custom-history", false)]
    [RequiresTools(["git"])]
    public async Task MainPublicationRefreshesMetadataAndPreservesNotesAcrossMigration(string shape, bool existingLabel)
    {
        await WriteGroupedFixtureAsync();
        var data = EvidenceDirectory;
        await File.WriteAllTextAsync(
            Path.Combine(data, "run-context.json"),
            """{"run_id":123,"run_scope":"main","pr_numbers":"","head_sha":"failed-sha"}""");
        await File.WriteAllTextAsync(Path.Combine(data, "test-failures.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(data, "diagnostics/last-successful-main-run.json"), """{"id":100,"head_sha":"last-successful-sha","created_at":""}""");
        var analysis = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(analysis, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["run_scope"] = "main";
        summary["verdict"] = "main-repository-breakage";
        summary["pr"] = null;
        summary["failed_tests"] = new JsonArray();
        summary["failed_jobs"]![0]!["classification"] = "main-repository-breakage";
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(analysis, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["type"] = "main-repository-breakage";
        cause.AsObject().Remove("tests");
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());
        var body = ExistingGroupedIssue.Replace("cause-type:flaky-test", "cause-type:main-repository-breakage", StringComparison.Ordinal);
        if (shape != "unsupported")
        {
            body = body.Replace("Operator notes:", "**Type**: main-repository-breakage\n\nOperator notes:", StringComparison.Ordinal);
        }
        if (shape == "oversized")
        {
            body = body.Replace("Operator notes: keep this.", "Operator notes: keep this." + new string('x', count: 65000), StringComparison.Ordinal);
        }
        if (shape == "custom-history")
        {
            body = body.Replace("**Type**:", "Old generated attribution: #999 caused this failure.\n\n**Type**:", StringComparison.Ordinal)
                .Replace(
                    "<!-- ci-failure-occurrences:end -->",
                    "| historical custom row: preserve this | notes |\n<!-- ci-failure-occurrences:end -->",
                    StringComparison.Ordinal);
        }
        if (existingLabel)
        {
            await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "existing-main-label"), "");
        }

        var result = await RunSuccessfulGroupedPublicationAsync(body: body, state: "open");

        Assert.True(result.ExitCode == 0, result.Output);
        if (shape == "unsupported")
        {
            Assert.Contains("Unable to migrate main issue body", result.Output, StringComparison.Ordinal);
            Assert.Contains("ambiguous main issue type", result.Output, StringComparison.Ordinal);
        }
        var requests = PublicationMutations;
        var label = Assert.Single(requests, request => request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/labels", StringComparison.Ordinal));
        Assert.Equal(existingLabel ? "PATCH" : "POST", label["method"]!.GetValue<string>());
        Assert.Equal(
            existingLabel ? "/repos/microsoft/aspire/labels/main-ci-break" : "/repos/microsoft/aspire/labels",
            label["path"]!.GetValue<string>());
        Assert.Equal("main-ci-break", label["body"]!["name"]!.GetValue<string>());
        Assert.Equal("b60205", label["body"]!["color"]!.GetValue<string>());
        Assert.Equal("Deterministic repository breakage on the main branch", label["body"]!["description"]!.GetValue<string>());
        var edit = Assert.Single(
            requests,
            request =>
            request!["method"]!.GetValue<string>() == "PATCH" && request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues/77" &&
            request["body"]!["title"] is not null)!;
        Assert.Equal("[CI] Main branch CI failure at failed-sha", edit["body"]!["title"]!.GetValue<string>());
        Assert.All(
            requests.Where(request => request["method"]!.GetValue<string>() == "PATCH" &&
                request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/issues/", StringComparison.Ordinal)),
            request => Assert.Null(request["body"]!["labels"]));
        var addedLabels = Assert.Single(
            requests,
            request =>
            request!["method"]!.GetValue<string>() == "POST" && request["path"]!.GetValue<string>() == "/repos/microsoft/aspire/issues/77/labels")!;
        Assert.Equal(
            ["ci-failure-cause", "main-ci-break"],
            addedLabels["body"]!["labels"]!.AsArray().Select(label => label!.GetValue<string>()));
        var bodyPath = Path.Combine(_workspace.Path, "issue-body.md");
        var updated = shape == "oversized" ? body : await File.ReadAllTextAsync(bodyPath);
        Assert.Contains("Operator notes: keep this.", updated, StringComparison.Ordinal);
        if (shape is "valid" or "custom-history")
        {
            Assert.Contains("Failed main SHA: `failed-sha`", updated, StringComparison.Ordinal);
            Assert.Contains("Last successful main SHA: `last-successful-sha`", updated, StringComparison.Ordinal);
        }
        if (shape == "custom-history")
        {
            Assert.Contains("| historical custom row: preserve this | notes |", updated, StringComparison.Ordinal);
            Assert.Equal(-1, updated.IndexOf("Old generated attribution:", StringComparison.Ordinal));
        }
        if (shape == "oversized")
        {
            Assert.False(File.Exists(bodyPath));
        }
    }

    [Theory]
    [InlineData(null, "2026-09-04T12:30:00Z")]
    [InlineData("2026-10-21T01:00:00Z", "2026-10-21T01:00:00Z")]
    [RequiresTools(["git"])]
    public async Task OccurrenceIsDatedByTheRunCompletionUnlessObservedAtIsPassed(string? observedAt, string expected)
    {
        await WriteGroupedFixtureAsync();
        var (bundle, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        // Publishing a run weeks after it failed must still date the occurrence when the run failed.
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"), TransientJson.Write(bundle with
        {
            Run = bundle.Run with { CompletedAt = "2026-09-04T12:30:00Z" },
        }));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json"), TransientJson.Write(proposal));
        await InitializePublicationRemoteAsync(history: null);

        var result = await RunTypedPublicationCommandAsync(observedAt);

        Assert.True(result.ExitCode == 0, result.Output);
        var history = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/causes/debugger-timeout.json")))!;
        Assert.Equal(expected, Assert.Single(history["occurrences"]!.AsArray())!["observed_at"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-10-21T01:00:00Z")]
    [RequiresTools(["git"])]
    public async Task RunSummaryRecordsWhenItWasAnalyzedNotWhenTheRunCompleted(string? observedAt)
    {
        await WriteGroupedFixtureAsync();
        var (bundle, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        await File.WriteAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"), TransientJson.Write(bundle with
        {
            Run = bundle.Run with { CompletedAt = "2026-09-04T12:30:00Z" },
        }));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "ci-analysis-output/proposal.json"), TransientJson.Write(proposal));
        await InitializePublicationRemoteAsync(history: null);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var result = await RunTypedPublicationCommandAsync(observedAt);

        Assert.True(result.ExitCode == 0, result.Output);
        var after = DateTimeOffset.UtcNow.AddSeconds(1);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo/runs/123.json")))!;
        var analyzedAt = summary["analyzed_at"]!.GetValue<string>();
        if (observedAt is null)
        {
            Assert.InRange(DateTimeOffset.Parse(analyzedAt, System.Globalization.CultureInfo.InvariantCulture), before, after);
        }
        else
        {
            Assert.Equal(observedAt, analyzedAt);
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReplayedOccurrenceCollapsesItsStoredJobsLikeAFreshRow()
    {
        await WriteGroupedFixtureAsync();
        // The run was first published with six jobs; the current analysis has one. The replayed row must
        // render the stored jobs, collapsed after the first four as a fresh row would be.
        var storedJobs = string.Join(", ", Enumerable.Range(1, 6).Select(index => $"Deploy (Tests{index}, net10)"));
        var history = new JsonObject
        {
            ["id"] = "debugger-timeout",
            ["type"] = "flaky-test",
            ["title"] = "Debugger timeout",
            ["error_pattern"] = "Connection timed out",
            ["occurrences"] = new JsonArray(new JsonObject
            {
                ["run_id"] = 123,
                ["run_url"] = "https://github.com/microsoft/aspire/actions/runs/123",
                ["observed_at"] = "2026-10-20T01:00:00Z",
                ["job"] = storedJobs,
                ["pr_number"] = 42,
                ["tests"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Tests.Method(value: 1/2)",
                    ["job"] = "Deploy (Tests1, net10)",
                    ["job_id"] = 123,
                }),
            }),
        };

        var published = await RunSuccessfulGroupedPublicationAsync(history, ExistingGroupedIssue);

        Assert.True(published.ExitCode == 0, published.Output);
        var updated = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        var row = Assert.Single(updated.Split('\n'), line => line.Contains("[123](", StringComparison.Ordinal));
        Assert.Equal(
            "| 2026-10-20 | [123](https://github.com/microsoft/aspire/actions/runs/123) | "
            + "` Deploy (Tests1, net10) `<br>` Deploy (Tests2, net10) `<br>` Deploy (Tests3, net10) `<br>` Deploy (Tests4, net10) `<br>and 2 more failed jobs | #42 |",
            row);
    }

    [Theory]
    [InlineData("2026-12-10T04:31:07Z", "2026-12-10T04:31:07Z")]
    [InlineData("2026-12-10T04:31:07+02:00", "2026-12-10T02:31:07Z")]
    [InlineData("not a time", null)]
    [InlineData(null, null)]
    public void RunCompletionTimeIsNormalizedToTheOccurrenceFormat(string? updatedAt, string? expected)
        => Assert.Equal(expected, CollectionProjection.OccurrenceTimestamp(updatedAt));

    [Fact]
    [RequiresTools(["git"])]
    public async Task GroupedPublicationRendersEachProducingJobAsItsOwnCodeSpan()
    {
        await WriteGroupedFixtureAsync();
        var data = EvidenceDirectory;
        await File.WriteAllTextAsync(
            Path.Combine(data, "diagnostics/failed-jobs.json"),
            """[{"id":123,"name":"Tests"},{"id":124,"name":"Other | Linux"}]""");
        var trustedPath = Path.Combine(data, "test-failures.json");
        var collected = JsonNode.Parse(await File.ReadAllTextAsync(trustedPath))!;
        collected[1]!["job_id"] = 124;
        collected[1]!["job"] = "Other | Linux";
        await File.WriteAllTextAsync(trustedPath, collected.ToJsonString());
        var analysis = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(analysis, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["failed_jobs"]!.AsArray().Add(new JsonObject { ["id"] = 124, ["classification"] = "flaky-test" });
        summary["failed_tests"]![1]!["job_id"] = 124;
        summary["failed_tests"]![1]!["job"] = "Other | Linux";
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(analysis, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["job_ids"]!.AsArray().Add(124);
        cause["tests"]![1]!["job_id"] = 124;
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var body = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        Assert.Contains("| ` Tests `<br>` Other \\| Linux ` |", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GroupedTruncatedModernNameDoesNotMatchFullTrustedIdentity()
    {
        await WriteGroupedFixtureAsync();
        var path = Path.Combine(EvidenceDirectory, "test-failures.json");
        var collected = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var name = "Tests.Method(value: 1/2)" + new string('x', count: 520);
        collected[0]!["test"] = name;
        await File.WriteAllTextAsync(path, collected.ToJsonString());
        var summaryPath = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["failed_tests"]![0]!["name"] = name[..500];
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["tests"]![0]!["name"] = name[..500];
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("do not match trusted test failure evidence", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["git"])]
    public async Task GroupedLongRawIdentityValidatesAndPublishesBoundedDisplay(bool control)
    {
        await WriteGroupedFixtureAsync();
        var name = control ? "Tests.Method(value: \u202eone/two)" :
            "Tests.Method(value: " + new string('x', count: 520) + ", token: \"fake-value\")";
        var dataPath = Path.Combine(EvidenceDirectory, "test-failures.json");
        var collected = JsonNode.Parse(await File.ReadAllTextAsync(dataPath))!;
        collected[0]!["test"] = name;
        await File.WriteAllTextAsync(dataPath, collected.ToJsonString());
        var summaryPath = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["failed_tests"]![0]!["name"] = name;
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(_workspace.Path, "ci-analysis-output", "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["tests"]![0]!["name"] = name;
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var validated = await RunValidationAsync();
        Assert.True(validated.ExitCode == 0, validated.Output);
        var published = await RunSuccessfulGroupedPublicationAsync();
        Assert.True(published.ExitCode == 0, published.Output);
        var history = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo", "causes", "debugger-timeout.json")))!;
        Assert.Equal(
            new[] { control ? "Tests.Method(value: one/two)" : name[..500], "Tests.Other" },
            history["occurrences"]![0]!["tests"]!.AsArray().Select(test => test!["name"]!.GetValue<string>()));
        summary = AnalyzeCiFailure.CiFailureJson.ToNode(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Report)!;
        Assert.Equal(name, summary["failed_tests"]![0]!["name"]!.GetValue<string>());
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"))), 1, 65000);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(400)]
    [InlineData(800)]
    [RequiresTools(["git"])]
    public async Task GroupedPublicationBoundsHistoricalObservedTestsAndKeepsLatestOccurrenceAndNotes(int count)
    {
        await WriteGroupedFixtureAsync();
        var observations = new JsonArray(Enumerable.Range(start: 1, count).Select(index => (JsonNode)new JsonObject
        {
            ["run_id"] = index + 1000,
            ["run_url"] = $"https://github.com/microsoft/aspire/actions/runs/{index + 1000}",
            ["observed_at"] = $"2026-09-{index % 28 + 1:D2}T00:00:00Z",
            ["job"] = "Tests",
            ["pr_number"] = 42,
            ["tests"] = new JsonArray(new JsonObject
            {
                ["name"] = "Tests.Method(value: " + new string('x', count: 470) + ")",
                ["job"] = "Tests",
                ["job_id"] = index + 2000,
            }),
        }).ToArray());
        var history = new JsonObject
        {
            ["id"] = "debugger-timeout",
            ["type"] = "flaky-test",
            ["title"] = "Debugger timeout",
            ["error_pattern"] = "Connection timed out",
            ["occurrences"] = observations,
        };
        const string body = """
            <!-- ci-failure-cause:debugger-timeout -->
            <!-- ci-failure-cause-type:flaky-test -->
            Operator notes: keep this.
            <!-- ci-failure-occurrences:start -->
            ## Occurrences

            | Date | Build | Job | Context |
            |------|-------|-----|----|
            <!-- ci-failure-occurrences:end -->
            """;

        var published = await RunSuccessfulGroupedPublicationAsync(history, body);

        Assert.True(published.ExitCode == 0, published.Output);
        var updated = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        Assert.Contains("Operator notes: keep this.", updated, StringComparison.Ordinal);
        Assert.Contains("[123](https://github.com/microsoft/aspire/actions/runs/123)", updated, StringComparison.Ordinal);
        Assert.Contains("Tests.Method(value: 1/2)", updated, StringComparison.Ordinal);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(updated), 1, 65000);
        history = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "memory-repo", "causes", "debugger-timeout.json")))!.AsObject();
        Assert.Equal(count + 1, history["occurrences"]!.AsArray().Count);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ClosedIssueWithAnUnsupportedReceiptFailsWithoutEditingOperatorText()
    {
        await WriteGroupedFixtureAsync();
        var body = ExistingGroupedIssue.Replace(
            "<!-- ci-failure-occurrences:end -->",
            """
            | 2026-10-20 | [122](https://github.com/microsoft/aspire/actions/runs/122) | ` Tests ` | #42 |
            | 2026-10-21 | [123](https://github.com/microsoft/aspire/actions/runs/123) | ` Tests ` | #42 |
            Protected operator content inside occurrence section:
            PADDING
            <!-- ci-failure-occurrences:end -->
            """,
            StringComparison.Ordinal);
        body = body.Replace("## Occurrences\n\n", "## Occurrences\n\nShowing 2 most recent of 2 occurrences.\n\n", StringComparison.Ordinal);
        body = body.Replace("PADDING", new string('x', 65287 - System.Text.Encoding.UTF8.GetByteCount(body) + "PADDING".Length), StringComparison.Ordinal);
        Assert.Equal(65287, System.Text.Encoding.UTF8.GetByteCount(body));

        var result = await RunSuccessfulGroupedPublicationAsync(body: body, state: "closed");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("unsupported occurrence section contents", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "issue-body.md")));
        Assert.DoesNotContain(PublicationMutations, request =>
            request["path"]!.GetValue<string>().StartsWith("/repos/microsoft/aspire/issues", StringComparison.Ordinal));
        var original = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue.json")))!;
        Assert.Equal(body, original[0]!["body"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidatorRebindsEachMixedModernAndLegacyObservationToItsTrustedDiagnostics(bool modernNeedsRedaction)
    {
        await WriteGroupedFixtureAsync();
        var modern = modernNeedsRedaction ? "Tests.Modern(token: \"modern-secret\")" : "Tests.Modern(value: a/b)";
        const string legacy = "Tests.Legacy(token: \"legacy-secret\")";
        var data = Path.Combine(EvidenceDirectory, "test-failures.json");
        var collected = JsonNode.Parse(await File.ReadAllTextAsync(data))!;
        collected[0]!["test"] = modern;
        collected[0]!["error"] = "Trusted modern diagnostic";
        collected[1]!["test"] = legacy;
        collected[1]!["error"] = "Trusted legacy diagnostic";
        await File.WriteAllTextAsync(data, collected.ToJsonString());
        var analysis = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(analysis, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["failed_tests"]![0]!["name"] = modern;
        summary["failed_tests"]![1]!["name"] = legacy;
        summary["failed_tests"]![1]!.AsObject().Remove("job_id");
        summary["causes"]!.AsArray().Add("legacy-timeout");
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(analysis, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["tests"]![0]!["name"] = modern;
        cause["tests"]!.AsArray().RemoveAt(index: 1);
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());
        cause["id"] = "legacy-timeout";
        cause.AsObject().Remove("tests");
        cause["test_name"] = legacy;
        await File.WriteAllTextAsync(Path.Combine(analysis, "causes", "legacy-timeout.json"), cause.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        summary = AnalyzeCiFailure.CiFailureJson.ToNode(AnalyzeCiFailureFixtures.Validate(_workspace.Path).Report)!;
        Assert.Equal(modern, summary["failed_tests"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(legacy, summary["failed_tests"]![1]!["name"]!.GetValue<string>());
        Assert.Equal("Tests.Legacy(token:[REDACTED]", summary["failed_tests"]![1]!["display_name"]!.GetValue<string>());
        Assert.Equal("Trusted modern diagnostic", summary["failed_tests"]![0]!["error"]!.GetValue<string>());
        Assert.Equal("Trusted legacy diagnostic", summary["failed_tests"]![1]!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task GroupedCauseValidatesExactObservations()
    {
        await WriteGroupedFixtureAsync();
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();
        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-job")]
    [InlineData("duplicate")]
    public async Task GroupedCauseRejectsInvalidObservations(string mutation)
    {
        await WriteGroupedFixtureAsync();
        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        var document = JsonNode.Parse(AnalyzeCiFailure.TransientJson.Write(proposal))!;
        var tests = document["causes"]![0]!["test_refs"]!.AsArray();
        switch (mutation)
        {
            case "missing":
                tests.RemoveAt(index: 1);
                break;
            case "wrong-job":
                tests[0] = "foreign-job-999-test";
                break;
            case "duplicate":
                tests.Add(tests[0]!.DeepClone());
                break;
        }
        var result = await RunStrictValidationAsync(AnalyzeCiFailure.TransientJson.Write(evidence), document.ToJsonString());

        Assert.Equal(1, result.ExitCode);
        var diagnostic = mutation switch
        {
            "missing" => "Every flaky test and job observation must be covered by a matching cause",
            "wrong-job" => "A cause references a test that is not in the collected evidence.",
            _ => "Each cause must reference unique collected job IDs and test references, with at least one job.",
        };
        Assert.Equal("::error::" + diagnostic + "\n", result.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task GroupedCauseAllowsDifferentMechanismsForSameMethod()
    {
        await WriteGroupedFixtureAsync();
        var directory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var path = Path.Combine(directory, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var other = cause.DeepClone();
        other["id"] = "assertion-failure";
        other["title"] = "Intermittent assertion failure";
        other["error_pattern"] = "Expected value was different";
        other["tests"] = new JsonArray(((JsonArray)cause["tests"]!)[1]!.DeepClone());
        ((JsonArray)cause["tests"]!).RemoveAt(index: 1);
        await File.WriteAllTextAsync(path, cause.ToJsonString());
        await File.WriteAllTextAsync(Path.Combine(directory, "causes", "assertion-failure.json"), other.ToJsonString());
        var summaryPath = Path.Combine(directory, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        ((JsonArray)summary["causes"]!).Add("assertion-failure");
        summary["failed_tests"]![1]!["name"] = "Tests.Method(value: 3/4)";
        other["tests"]![0]!["name"] = "Tests.Method(value: 3/4)";
        await File.WriteAllTextAsync(Path.Combine(directory, "causes", "assertion-failure.json"), other.ToJsonString());
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var evidencePath = Path.Combine(EvidenceDirectory, "test-failures.json");
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!;
        evidence[1]!["test"] = "Tests.Method(value: 3/4)";
        evidence[1]!["error"] = "Expected value was different";
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public async Task GroupedCausePreservesAtLeastOneCauseCoverage()
    {
        await WriteGroupedFixtureAsync();
        var directory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var other = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "causes", "debugger-timeout.json")))!;
        other["id"] = "other-mechanism";
        await File.WriteAllTextAsync(Path.Combine(directory, "causes", "other-mechanism.json"), other.ToJsonString());
        var path = Path.Combine(directory, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        ((JsonArray)summary["causes"]!).Add("other-mechanism");
        await File.WriteAllTextAsync(path, summary.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task GroupedCauseAllowsFlakyAndDeterministicFailuresInOneJob()
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        var path = Path.Combine(_workspace.Path, "ci-analysis-output", "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        summary["verdict"] = "mixed";
        summary["failed_jobs"]![0]!["classification"] = "code-issue";
        var deterministic = summary["failed_tests"]![0]!.DeepClone();
        deterministic["name"] = "Tests.Deterministic";
        deterministic["classification"] = "code-issue";
        ((JsonArray)summary["failed_tests"]!).Add(deterministic);
        await File.WriteAllTextAsync(path, summary.ToJsonString());
        var evidencePath = Path.Combine(EvidenceDirectory, "test-failures.json");
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!;
        var failure = evidence[0]!.DeepClone();
        failure["test"] = "Tests.Deterministic";
        ((JsonArray)evidence).Add(failure);
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var published = await RunSuccessfulGroupedPublicationAsync(pullRequestMode: "enforce");
        Assert.True(published.ExitCode == 0, published.Output);
        Assert.Equal(
            ["GET /repos/microsoft/aspire/pulls/42", "GET /repos/microsoft/aspire/actions/runs/123",
                "GET /repos/microsoft/aspire/issues/42/comments?per_page=100", "POST /repos/microsoft/aspire/issues/42/comments",
                "POST /repos/microsoft/aspire/check-runs"],
            PublicationCalls);
        var comment = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "pr-comment.md"));
        Assert.Contains("Mixed Failures", comment, StringComparison.Ordinal);
        Assert.Contains("Tests.Deterministic", comment, StringComparison.Ordinal);
        var branch = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git",
            "show-ref", "--verify", "--quiet", "refs/heads/memory/ci-failure-analysis"]);
        Assert.Equal(1, branch.ExitCode);
    }

    [Fact]
    public async Task GroupedCauseBindsDuplicateJobNamesByNumericId()
    {
        await WriteGroupedFixtureAsync();
        var directory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(directory, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        ((JsonArray)summary["failed_jobs"]!).Add(new JsonObject { ["id"] = 456, ["classification"] = "flaky-test" });
        summary["failed_tests"]![1]!["job_id"] = 456;
        summary["failed_tests"]![1]!["name"] = "Tests.Method(value: 1/2)";
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var path = Path.Combine(directory, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        ((JsonArray)cause["job_ids"]!).Add(456);
        cause["tests"]![1]!["job_id"] = 456;
        cause["tests"]![1]!["name"] = "Tests.Method(value: 1/2)";
        await File.WriteAllTextAsync(path, cause.ToJsonString());
        var data = EvidenceDirectory;
        await File.WriteAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json"), """[{"id":123,"name":"Tests"},{"id":456,"name":"Tests"}]""");
        var evidencePath = Path.Combine(data, "test-failures.json");
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!;
        evidence[1]!["job_id"] = 456;
        evidence[1]!["test"] = "Tests.Method(value: 1/2)";
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString());

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public async Task GroupedCauseTreatsStoredLegacyTestNameAsDescription()
    {
        await WriteGroupedFixtureAsync();
        var prior = Directory.CreateDirectory(Path.Combine(EvidenceDirectory, "history/causes")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(prior, "debugger-timeout.json"),
            """{"id":"debugger-timeout","type":"flaky-test","test_name":"Opaque/legacy/label"}""");

        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunValidationAsync();

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public void GroupedReplayKeepsFirstStoredRunWithoutAttempts()
    {
        var definition = JsonNode.Parse("""{"id":"timeout","type":"flaky-test","title":"New title"}""")!.AsObject();
        var existing = JsonNode.Parse(
            """{"id":"timeout","type":"flaky-test","title":"Stored title","occurrences":[{"run_id":123,"job":"Original job","observed_at":"2026-10-20T01:00:00Z","tests":[{"name":"Original/parameterized(value: 1)","job_id":1}]}]}""")!.AsObject();
        var occurrence = JsonNode.Parse(
            """{"run_id":123,"job":"Changed job","observed_at":"2026-10-21T01:00:00Z","tests":[{"name":"Different test","job_id":2}]}""")!.AsObject();

        var merged = AnalyzeCiFailure.AnalysisPublisher.MergeCause(definition, existing, occurrence);

        Assert.Equal(existing.ToJsonString(), merged.ToJsonString());
    }

    [Fact]
    public async Task GroupedOccurrenceSeparatesExactEvidenceFromRedactedDisplay()
    {
        await WriteGroupedFixtureAsync();
        const string exactName = "Tests.Method(token: \"fake-value-for-redaction\")";
        var directory = Path.Combine(_workspace.Path, "ci-analysis-output");
        var summaryPath = Path.Combine(directory, "analysis-result.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        summary["failed_tests"]![0]!["name"] = exactName;
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString());
        var causePath = Path.Combine(directory, "causes", "debugger-timeout.json");
        var cause = JsonNode.Parse(await File.ReadAllTextAsync(causePath))!;
        cause["tests"]![0]!["name"] = exactName;
        await File.WriteAllTextAsync(causePath, cause.ToJsonString());
        var evidencePath = Path.Combine(EvidenceDirectory, "test-failures.json");
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!;
        evidence[0]!["test"] = exactName;
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString());

        var collected = AnalyzeCiFailureFixtures.Validate(_workspace.Path);
        var occurrence = AnalyzeCiFailure.AnalysisPublisher.CreateOccurrence(collected, Assert.Single(collected.Causes), JsonValue.Create(value: 123)!, "2026-10-21T01:00:00Z");

        Assert.Equal(exactName, collected.Tests[0].Name);
        var publishedSummary = AnalyzeCiFailure.RunSummaryBuilder.Create(
            collected.Report,
            collected.Evidence,
            collected.CapturedPublication!,
            "2026-08-31T12:00:00Z");
        var comment = AnalyzeCiFailure.PrCommentRenderer.RenderFinalReport(collected.Report, collected.Evidence.Jobs, collected.Run.Url, new AnalyzeCiFailure.PrCommentDetails());
        var projection = new JsonObject
        {
            ["occurrence"] = occurrence.DeepClone(),
            ["run_summary"] = AnalyzeCiFailure.CiFailureJson.ToNode(publishedSummary),
            ["comment"] = comment,
        };
        await Verifier.Verify(
            projection.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }),
            "json").UseDirectory("Snapshots");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlakyFinalReportUsesValidatedCauseMatches(bool hasUnmatchedCause)
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        var paths = new EvidencePaths(EvidenceDirectory);
        Directory.CreateDirectory(paths.PriorCausesDirectory);
        await File.WriteAllTextAsync(paths.PriorCause("debugger-timeout.json"), """
            {"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","error_pattern":"Trusted debugger timeout",
             "test_name":"Tests.PreviousFailure","occurrences":[
               {"run_id":789,"run_url":"https://github.com/microsoft/aspire/actions/runs/789","job":"Tests / Linux","observed_at":"2026-10-19T10:00:00Z","pr_number":0}
             ]}
            """);
        await File.WriteAllTextAsync(paths.PriorCauseIndex, """
            [{"id":"debugger-timeout","issue_url":"https://github.com/microsoft/aspire/issues/456"}]
            """);

        var (evidence, proposal) = AnalyzeCiFailureFixtures.Read(_workspace.Path);
        proposal = proposal with { Summary = "`Tests.Other` timed out waiting for the debug adapter." };
        var trackedCause = Assert.IsType<ExistingCauseProposal>(Assert.Single(proposal.Causes));
        if (hasUnmatchedCause)
        {
            proposal = proposal with
            {
                Causes =
                [
                    trackedCause with { TestRefs = [trackedCause.TestRefs[0]] },
                    new NewCauseProposal
                    {
                        Definition = new ProposedCauseDefinition { Id = "socket-timeout", Type = CauseType.FlakyTest, Title = "Socket timeout", ErrorPattern = "Socket timed out" },
                        JobIds = trackedCause.JobIds,
                        TestRefs = [trackedCause.TestRefs[1]],
                        Reason = "Independent timeout evidence",
                    },
                ],
            };
        }

        var analysisDirectory = Path.Combine(_workspace.Path, "ci-analysis-output");
        await File.WriteAllTextAsync(paths.Bundle, TransientJson.Write(evidence));
        await File.WriteAllTextAsync(Path.Combine(analysisDirectory, "proposal.json"), TransientJson.Write(proposal));
        var analysis = EvidencePackageStore.ReadAndValidate(paths, analysisDirectory, evidence.Run.Repository);
        var tracked = analysis.TrackedCauses["debugger-timeout"];
        var issue = Assert.IsType<CauseIssueReference>(tracked.Issue);
        var details = PrCommentDetails.From(analysis, "") with
        {
            TrackedCauses = analysis.TrackedCauses.SetItem("debugger-timeout", tracked with { Issue = issue with { Title = "[CI Failure] Debugger timeout" } }),
        };
        var report = PrCommentRenderer.RenderFinalReport(analysis.Report, analysis.Evidence.Jobs, analysis.Run.Url, details);

        await Verifier.Verify(report, "md").UseDirectory("Snapshots").UseParameters(hasUnmatchedCause ? "PartiallyTracked" : "AllTracked");
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task GroupedPublicationResumesFromDurableHistoryAndPreservesNotes()
    {
        await WriteGroupedFixtureAsync();
        var storedDirectory = Path.Combine(_workspace.Path, "memory-repo", "causes");
        await InitializePublicationRemoteAsync(JsonNode.Parse(
            """{"id":"debugger-timeout","type":"flaky-test","title":"Debugger timeout","test_name":"Opaque/legacy/label","error_pattern":"Connection timed out","occurrences":[]}""")!.AsObject());
        var environment = new Dictionary<string, string>
        {
            // An obsolete environment value must never select the proposal for publication.
            ["ANALYSIS_DIR"] = Path.Combine(_workspace.Path, "obsolete-analysis-directory"),
        };
        string[] args = ["publish", "--working-dir", _workspace.Path,
            "--evidence-dir", EvidenceDirectory, "--analysis-dir", "ci-analysis-output",
            "--history-dir", Path.Combine(_workspace.Path, "memory-repo"), "--repo", "microsoft/aspire",
            "--observed-at", "2026-10-21T01:00:00Z"];
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        await PrepareFreshPublicationCheckoutAsync();
        var first = await RunCommandAsync(args, environment, () => CreatePublicationGitHubClient(failIssueCreation: true));
        Assert.Equal(1, first.ExitCode);
        Assert.Contains("POST /repos/microsoft/aspire/issues: HTTP 500.", first.Output, StringComparison.Ordinal);
        var create = Assert.Single(PublicationMutations);
        Assert.Equal("POST", create["method"]!.GetValue<string>());
        Assert.Equal("/repos/microsoft/aspire/issues", create["path"]!.GetValue<string>());
        Assert.Equal("[CI] Debugger timeout", create["body"]!["title"]!.GetValue<string>());
        Assert.Equal(["ci-failure-cause", "test-failure"], create["body"]!["labels"]!.AsArray().Select(label => label!.GetValue<string>()));
        var storedPath = Path.Combine(storedDirectory, "debugger-timeout.json");
        var stored = JsonNode.Parse(await File.ReadAllTextAsync(storedPath))!;
        var durable = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git", "show", "refs/heads/memory/ci-failure-analysis:causes/debugger-timeout.json"]);
        Assert.Equal(0, durable.ExitCode);
        Assert.True(JsonNode.DeepEquals(stored, JsonNode.Parse(durable.Output)));
        Assert.Equal("Opaque/legacy/label", stored["test_name"]!.GetValue<string>());
        Assert.Equal(2, stored["occurrences"]![0]!["tests"]!.AsArray().Count);
        Assert.Equal("results.trx", stored["occurrences"]![0]!["tests"]![0]!["result_file"]!.GetValue<string>());
        Assert.Equal("Trusted debugger timeout", stored["occurrences"]![0]!["tests"]![0]!["error"]!.GetValue<string>());
        Assert.Null(stored["occurrences"]![0]!["run_attempt"]);
        var body = await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md"));
        await Verifier.Verify(body, "md").UseDirectory("Snapshots");
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.Path, "issue.json"),
            new JsonArray(new JsonObject
            {
                ["number"] = 77,
                ["state"] = "open",
                ["body"] = body + "\nOperator notes: keep this.\n",
                ["html_url"] = "https://github.com/microsoft/aspire/issues/77",
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
            }).ToJsonString());

        await PrepareFreshPublicationCheckoutAsync();
        var replay = await RunCommandAsync(args, environment, () => CreatePublicationGitHubClient());

        Assert.True(replay.ExitCode == 0, replay.Output);
        stored = JsonNode.Parse(await File.ReadAllTextAsync(storedPath))!;
        Assert.Single(stored["occurrences"]!.AsArray());
        Assert.Equal("https://github.com/microsoft/aspire/issues/77", stored["issue_url"]!.GetValue<string>());
        Assert.Contains("Operator notes: keep this.", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "issue-body.md")), StringComparison.Ordinal);
        durable = await RunProcessAsync(
            "git",
            ["--no-pager", "--git-dir", "remote.git", "show", "refs/heads/memory/ci-failure-analysis:causes/debugger-timeout.json"]);
        Assert.Equal("https://github.com/microsoft/aspire/issues/77", JsonNode.Parse(durable.Output)!["issue_url"]!.GetValue<string>());
    }
}
