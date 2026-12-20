// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailureEvidenceTests
{
    [TestMethod]
    public async Task PersistedMainAnalysisRebuildsAllContextFromTrustedArtifacts()
    {
        await WritePersistenceFixtureAsync(
            """
            {
              "run_id": 999,
              "run_attempt": 99,
              "run_url": "https://evil.example/run",
              "run_scope": "main",
              "analyzed_at": "1999-01-01T00:00:00Z",
              "verdict": "main-repository-breakage",
              "pr": null,
              "triggering_merge_pr": {"number":999,"title":"forged triggering merge"},
              "main_context": {"last_successful_main_sha":"forged","failed_sha":"forged","candidate_merges":[{"sha":"forged"}]},
              "failed_jobs": [{"id":123,"classification":"main-repository-breakage","reason":"compiler failed"}],
              "failed_tests": [],
              "causes": ["main-build-break"]
            }
            """,
            """{"run_id":123,"run_attempt":2,"run_scope":"main","head_sha":"trusted-failed","pr_numbers":""}""",
            """{"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""",
            """[{"id":123,"name":"Build","conclusion":"failure","html_url":"https://github.com/job/123","steps":[{"name":"ConnectionStrings__step=step-secret","conclusion":"failure"}]}]""",
            """{"number":42,"title":"PrimaryKey=trigger-secret","html_url":"https://github.com/microsoft/aspire/pull/42"}""",
            """{"head_sha":"trusted-success"}""",
            """[{"sha":"trusted-candidate","message":"SecondaryKey=candidate-secret\nsecond line","html_url":"https://github.com/commit","pull_request":{"number":41,"title":"ConnectionString=candidate-pr-secret","url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-29T00:00:00Z"}}]""",
            "{}",
            """{"state":"available"}""");

        var outputPath = Path.Combine(_workspace.Path, "persisted-main.json");
        WriteSummary(outputPath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var root = document.RootElement;
        Assert.AreEqual(12, root.EnumerateObject().Count());
        Assert.AreEqual(123, root.GetProperty("run_id").GetInt64());
        Assert.AreEqual(2, root.GetProperty("run_attempt").GetInt32());
        Assert.AreEqual("https://github.com/microsoft/aspire/actions/runs/123", root.GetProperty("run_url").GetString());
        Assert.AreEqual("main", root.GetProperty("run_scope").GetString());
        Assert.AreEqual("2026-08-31T12:00:00Z", root.GetProperty("analyzed_at").GetString());
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("pr").ValueKind);

        var triggeringMerge = root.GetProperty("triggering_merge_pr");
        Assert.AreEqual(8, triggeringMerge.EnumerateObject().Count());
        Assert.AreEqual(42, triggeringMerge.GetProperty("number").GetInt32());
        Assert.AreEqual("PrimaryKey=[REDACTED]", triggeringMerge.GetProperty("title").GetString());
        Assert.AreEqual("https://github.com/microsoft/aspire/pull/42", triggeringMerge.GetProperty("url").GetString());

        var mainContext = root.GetProperty("main_context");
        Assert.AreEqual(4, mainContext.EnumerateObject().Count());
        Assert.AreEqual("trusted-failed", mainContext.GetProperty("failed_sha").GetString());
        Assert.AreEqual("trusted-success", mainContext.GetProperty("last_successful_main_sha").GetString());
        Assert.AreEqual("available", mainContext.GetProperty("candidate_merge_history_state").GetString());
        Assert.AreEqual("trusted-candidate", mainContext.GetProperty("candidate_merges")[0].GetProperty("sha").GetString());
        Assert.AreEqual(
            "SecondaryKey=[REDACTED] second line",
            mainContext.GetProperty("candidate_merges")[0].GetProperty("message").GetString());
        Assert.AreEqual(
            "ConnectionString=[REDACTED]",
            mainContext.GetProperty("candidate_merges")[0].GetProperty("pull_request").GetProperty("title").GetString());

        var failedJob = root.GetProperty("failed_jobs")[0];
        Assert.AreEqual(7, failedJob.EnumerateObject().Count());
        Assert.AreEqual("Build", failedJob.GetProperty("name").GetString());
        Assert.AreEqual("main-repository-breakage", failedJob.GetProperty("classification").GetString());
        Assert.AreEqual("compiler failed", failedJob.GetProperty("reason").GetString());
        Assert.AreEqual("ConnectionStrings__step=[REDACTED]", failedJob.GetProperty("failed_steps")[0].GetString());
    }

    [TestMethod]
    [DataRow("incomplete")]
    [DataRow("unavailable")]
    public async Task PersistedMainAnalysisOmitsIncompleteCandidateHistory(string historyState)
    {
        await WritePersistenceFixtureAsync(
            """{"run_scope":"main","verdict":"main-repository-breakage","failed_jobs":[],"failed_tests":[],"causes":[]}""",
            """{"run_id":123,"run_attempt":1,"run_scope":"main","head_sha":"trusted-failed","pr_numbers":""}""",
            """{"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""",
            """[{"id":123,"name":"Build","conclusion":"failure","steps":[]} ]""",
            """{"number":42,"title":"Triggering merge"}""",
            """{"head_sha":"trusted-success"}""",
            """[{"sha":"partial","message":"partial","html_url":"https://github.com/commit","pull_request":{"number":41,"title":"Partial","url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-29T00:00:00Z"}}]""",
            "{}",
            $$"""{"state":"{{historyState}}"}""");

        var outputPath = Path.Combine(_workspace.Path, $"persisted-{historyState}.json");
        WriteSummary(outputPath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var root = document.RootElement;
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("triggering_merge_pr").ValueKind);
        var mainContext = root.GetProperty("main_context");
        Assert.AreEqual(historyState, mainContext.GetProperty("candidate_merge_history_state").GetString());
        Assert.AreEqual(JsonValueKind.Null, mainContext.GetProperty("candidate_merges").ValueKind);
    }

    [TestMethod]
    public async Task PersistedPullRequestAnalysisKeepsSemanticsAndUsesTrustedPrContext()
    {
        await WritePersistenceFixtureAsync(
            """
            {
              "run_id": 999,
              "run_attempt": 99,
              "run_url": "https://evil.example/run",
              "run_scope": "pull-request",
              "analyzed_at": "1999-01-01T00:00:00Z",
              "verdict": "flaky-test",
              "pr": {"number":999,"title":"forged PR","url":"https://evil.example/pr"},
              "triggering_merge_pr": {"number":998},
              "main_context": {"failed_sha":"forged"},
              "failed_jobs": [{"id":123,"classification":"flaky-test","reason":"known flaky test"}],
              "failed_tests": [{"name":"Tests.Flaky","job":"Tests","error":"boom","stack_trace":"frame","classification":"flaky","reason":"known signature"}],
              "causes": ["flaky-test"]
            }
            """,
            """{"run_id":123,"run_attempt":2,"run_scope":"pull-request","head_sha":"trusted-pr-sha","pr_numbers":"42"}""",
            """{"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""",
            """[{"id":123,"name":"Tests","conclusion":"failure","html_url":"https://github.com/job/123","steps":[{"name":"Run tests","conclusion":"failure"}]}]""",
            "{}",
            "{}",
            "[]",
            """{"number":42,"title":"Fix ConnectionString: preserve named configuration; PrimaryKey=pr-secret; \"ConnectionStrings\": \"Server=db.internal\"; ConnectionString=\"Server=quoted.internal\"; ConnectionStrings__db='Server=named.internal'","state":"open","user":"octocat","head_branch":"ConnectionStrings__branch=branch-secret","base_branch":"main","html_url":"https://github.com/microsoft/aspire/pull/42"}""");

        var outputPath = Path.Combine(_workspace.Path, "persisted-pr.json");
        WriteSummary(outputPath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var root = document.RootElement;
        Assert.AreEqual(12, root.EnumerateObject().Count());
        Assert.AreEqual(123, root.GetProperty("run_id").GetInt64());
        Assert.AreEqual(2, root.GetProperty("run_attempt").GetInt32());
        Assert.AreEqual("https://github.com/microsoft/aspire/actions/runs/123", root.GetProperty("run_url").GetString());
        Assert.AreEqual("2026-08-31T12:00:00Z", root.GetProperty("analyzed_at").GetString());

        var pr = root.GetProperty("pr");
        Assert.AreEqual(7, pr.EnumerateObject().Count());
        Assert.AreEqual(42, pr.GetProperty("number").GetInt32());
        Assert.AreEqual(
            "Fix ConnectionString: preserve named configuration; PrimaryKey=[REDACTED]; \"ConnectionStrings\": \"[REDACTED]\"; ConnectionString=\"[REDACTED]\"; ConnectionStrings__db='[REDACTED]'",
            pr.GetProperty("title").GetString());
        Assert.AreEqual("ConnectionStrings__branch=[REDACTED]", pr.GetProperty("head_branch").GetString());
        Assert.AreEqual("https://github.com/microsoft/aspire/pull/42", pr.GetProperty("url").GetString());
        Assert.AreEqual("known flaky test", root.GetProperty("failed_jobs")[0].GetProperty("reason").GetString());
        Assert.AreEqual("Tests.Flaky", root.GetProperty("failed_tests")[0].GetProperty("name").GetString());
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("triggering_merge_pr").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("main_context").ValueKind);
    }

    [TestMethod]
    [DataRow("Tests", "Tests")]
    [DataRow("Forged job", "")]
    [DataRow("Tests extra", "")]
    public async Task PersistedFailedTestKeepsOnlyExactTrustedJobName(string reportedJob, string expectedJob)
    {
        await WritePersistenceFixtureAsync(
            $$"""
            {
              "run_id": 123,
              "run_scope": "pull-request",
              "verdict": "flaky-test",
              "pr": {"number":42},
              "failed_jobs": [{"id":123,"classification":"flaky-test","reason":"known flaky test"}],
              "failed_tests": [{"name":"Tests.Flaky","job":"{{reportedJob}}","error":"boom","stack_trace":"","classification":"flaky","reason":"known signature"}],
              "causes": ["flaky-test"]
            }
            """,
            """{"run_id":123,"run_attempt":1,"run_scope":"pull-request","head_sha":"trusted-pr-sha","pr_numbers":"42"}""",
            """{"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""",
            """[{"id":123,"name":"Tests","conclusion":"failure","html_url":"https://github.com/job/123","steps":[]}]""",
            "{}",
            "{}",
            "[]",
            """{"number":42}""");

        var outputPath = Path.Combine(_workspace.Path, "persisted-pr.json");
        WriteSummary(outputPath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.AreEqual(expectedJob, document.RootElement.GetProperty("failed_tests")[0].GetProperty("job").GetString());
    }

    [TestMethod]
    public async Task PersistedAnalysisNormalizesTrustedJobNamesBeforeMatching()
    {
        await WritePersistenceFixtureAsync(
            """
            {
              "run_id": 123,
              "run_scope": "pull-request",
              "verdict": "flaky-test",
              "pr": {"number":42},
              "failed_jobs": [{"id":123,"classification":"flaky-test","reason":"known flaky test"}],
              "failed_tests": [{"name":"Tests.Flaky","job":"Tests Linux","error":"boom","stack_trace":"","classification":"flaky","reason":"known signature"}],
              "causes": ["flaky-test"]
            }
            """,
            """{"run_id":123,"run_attempt":1,"run_scope":"pull-request","head_sha":"trusted-pr-sha","pr_numbers":"42"}""",
            """{"html_url":"https://github.com/microsoft/aspire/actions/runs/123"}""",
            """[{"id":123,"name":"Tests\r\nLinux","conclusion":"failure","html_url":"https://github.com/job/123","steps":[]}]""",
            "{}",
            "{}",
            "[]",
            """{"number":42}""");

        var outputPath = Path.Combine(_workspace.Path, "persisted-pr.json");
        WriteSummary(outputPath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.AreEqual("Tests Linux", document.RootElement.GetProperty("failed_jobs")[0].GetProperty("name").GetString());
        Assert.AreEqual("Tests Linux", document.RootElement.GetProperty("failed_tests")[0].GetProperty("job").GetString());
    }

    [TestMethod]
    [DataRow("main", "", "0")]
    [DataRow("pull-request", "42", "42")]
    [DataRow("pull-request", "42,43", "0")]
    public void PersistedOccurrenceUsesOnlyTrustedSubjectPr(
        string runScope,
        string trustedPrNumbers,
        string expectedPrNumber)
    {
        var occurrence = CreateTrustedOccurrence(runScope, trustedPrNumbers, "Tests");
        Assert.AreEqual(expectedPrNumber, occurrence["pr_number"]!.ToJsonString());
    }

    [TestMethod]
    public void CauseMergePreservesStoredDiagnosticFields()
    {
        var definition = System.Text.Json.Nodes.JsonNode.Parse(
            """{"id":"same-id","type":"infra-failure","title":"Injected title","error_pattern":"Injected pattern"}""")!.AsObject();
        var existing = System.Text.Json.Nodes.JsonNode.Parse(
            $$"""{"id":"same-id","type":"infra-failure","title":"Stored title","error_pattern":"{{new string('x', count: 595)}}","issue_url":"https://github.com/microsoft/aspire/issues/1","occurrences":[{"run_id":1,"observed_at":"2026-08-30T12:00:00Z"}]}""")!.AsObject();
        var occurrence = System.Text.Json.Nodes.JsonNode.Parse("""{"run_id":2,"observed_at":"2026-08-31T12:00:00Z"}""")!.AsObject();
        using var output = JsonDocument.Parse(AnalyzeCiFailure.AnalysisPublisher.MergeCause(definition, existing, occurrence).ToJsonString());
        Assert.AreEqual("Stored title", output.RootElement.GetProperty("title").GetString());
        Assert.AreEqual(595, output.RootElement.GetProperty("error_pattern").GetString()!.Length);
        Assert.AreEqual("https://github.com/microsoft/aspire/issues/1", output.RootElement.GetProperty("issue_url").GetString());
        Assert.AreSequenceEqual(
            [1, 2],
            output.RootElement.GetProperty("occurrences").EnumerateArray().Select(item => item.GetProperty("run_id").GetInt32()));
    }
}
