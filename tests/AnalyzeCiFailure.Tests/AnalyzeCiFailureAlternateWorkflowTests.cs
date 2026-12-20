// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Infrastructure.Tests.TestServices;

namespace Infrastructure.Tests;

/// <summary>Checks collector policy against independently defined workflow and artifact conventions.</summary>
public sealed partial class AnalyzeCiFailureCollectionTests
{
    [TestMethod]
    [RequiresTools(["git"])]
    public async Task MochaDiagnosticOverflowRemainsBoundedWithoutDroppingLaterCompletedFailures()
    {
        var started = Stopwatch.GetTimestamp();
        var (result, progress) = await CollectAlternateWorkflowAsync(
            new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required),
            "mocha-many-hooks");
        var elapsed = Stopwatch.GetElapsedTime(started);
        var collected = result.Run!;
        var failure = Assert.ContainsSingle(collected.Evidence.TestEvidence.Failures);

        Assert.AreEqual(EvidenceState.Complete, collected.Evidence.TestEvidence.State);
        Assert.AreEqual("Alternate test", failure.Name);
        Assert.AreEqual("assertion failed", failure.Diagnostics.Error);
        Assert.IsEmpty(progress.Problems);
        Assert.IsTrue(elapsed < TimeSpan.FromSeconds(10), $"Collecting 2,000 hook diagnostics took {elapsed}.");

        var diagnostic = collected.Attachments["diagnostics/job-77-mocha.log"].Text;
        var entries = diagnostic.Split("Mocha hook/harness diagnostic: not a completed test failure.\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.IsTrue(diagnostic.Length <= 65536 + 150);
        await Verifier.Verify(new
        {
            RetainedEntries = entries.Length,
            FirstEntry = entries[0],
            LastEntry = entries[^1],
        }).UseDirectory("Snapshots");
    }

    [TestMethod]
    [DataRow("mocha-mixed-hook", 1)]
    [DataRow("mocha-hook-only", 0)]
    [RequiresTools(["git"])]
    public async Task MochaHookDiagnosticsRemainVisibleWithoutInventingTestFailures(string scenario, int failures)
    {
        var (result, progress) = await CollectAlternateWorkflowAsync(
            new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required),
            scenario);
        var collected = result.Run!;

        Assert.AreEqual(EvidenceState.Complete, collected.Evidence.TestEvidence.State);
        Assert.AreEqual(failures, collected.Evidence.TestEvidence.Failures.Length);
        Assert.IsEmpty(progress.Problems);
        if (failures != 0)
        {
            var failure = Assert.ContainsSingle(collected.Evidence.TestEvidence.Failures);
            Assert.AreEqual("Alternate test", failure.Name);
            Assert.AreEqual("assertion failed", failure.Diagnostics.Error);
            var source = Assert.ContainsSingle(failure.Sources);
            Assert.AreEqual(10, source.ArtifactId);
            Assert.AreEqual(TestArtifactFormat.Mocha, source.Format);
        }
        var diagnostic = collected.Attachments["diagnostics/job-77-mocha.log"].Text;
        Assert.Contains("after each hook", diagnostic, StringComparison.Ordinal);
        Assert.Contains("job=77 artifact=10", diagnostic, StringComparison.Ordinal);
        Assert.Contains("token=[REDACTED]", diagnostic, StringComparison.Ordinal);
        Assert.IsFalse(diagnostic.Contains("hook-secret", StringComparison.Ordinal));
        var context = WorkflowFailureDiagnosisContextBuilder.Build(collected);
        Assert.Contains("not a completed test failure", context.Summary, StringComparison.Ordinal);
        Assert.Contains("after each hook", context.Summary, StringComparison.Ordinal);
    }

    private GitHubScenarioFixture? _alternateFixture;

    [TestMethod]
    [DataRow("multi-trx-valid", "complete", 3)]
    [DataRow("multi-trx-missing", "unavailable", 2)]
    [DataRow("multi-trx-malformed", "unavailable", 2)]
    [DataRow("multi-trx-interrupted-missing", "unavailable", 2)]
    [DataRow("multi-trx-conflicting", "unavailable", 2)]
    [DataRow("multi-trx-middle-download-failure", "unavailable", 3)]
    [RequiresTools(["git"])]
    public async Task OneJobCollectsEveryRequiredArtifactAndEveryFrameworkReport(
        string scenario,
        string state,
        int expectedFailures)
    {
        var conventions = new AlternateWorkflowConventions(TestArtifactFormat.Trx, TestEvidencePolicy.Required);
        var (result, progress) = await CollectAlternateWorkflowAsync(conventions, scenario);
        var evidence = result.Run!.Evidence;

        Assert.AreEqual(state, CiFailureJson.EnumText(evidence.TestEvidence.State));
        Assert.AreEqual(expectedFailures, evidence.TestEvidence.Failures.Length);
        Assert.AreSequenceEqual(["Alternate tests"], conventions.DescribedJobs);
        if (state == "complete")
        {
            AssertEx.All(evidence.TestEvidence.Failures, failure => Assert.AreEqual(77, failure.JobId));
            Assert.AreSequenceEqual(
                ["net10", "net9", "other"],
                evidence.TestEvidence.Failures.Select(failure => failure.Diagnostics.Error).Order(StringComparer.Ordinal));
            var copied = Assert.ContainsSingle(failure => failure.Diagnostics.Error == "net9", evidence.TestEvidence.Failures);
            Assert.AreSequenceEqual([10L, 11L], copied.Sources.Select(source => source.ArtifactId));
            Assert.AreEqual(2, evidence.TestEvidence.Failures.Count(failure => failure.Name == "Framework.Case"));
        }
        else
        {
            var problem = Assert.ContainsSingle(problem => problem.Category == AnalysisProblemCategory.TestEvidence, progress.Problems);
            Assert.Contains("alternate-results-2-net10", problem.Problem.Message, StringComparison.Ordinal);
            Assert.Contains("Alternate tests", problem.Problem.Message, StringComparison.Ordinal);
            Assert.Contains("https://github.com/microsoft/aspire/actions/runs/123", problem.Problem.Message, StringComparison.Ordinal);
            Assert.Contains("attempt=2", problem.Problem.Message, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("missing", "artifacts")]
    [DataRow("download-failure", "artifacts")]
    [DataRow("malformed", "parsing")]
    [RequiresTools(["git"])]
    public async Task ArtifactFailuresIdentifyRunJobArtifactAndProcessingStage(string scenario, string stage)
    {
        var conventions = new AlternateWorkflowConventions(TestArtifactFormat.Trx, TestEvidencePolicy.Required);
        var (_, progress) = await CollectAlternateWorkflowAsync(conventions, scenario);
        var problem = Assert.ContainsSingle(problem => problem.Category == AnalysisProblemCategory.TestEvidence, progress.Problems);

        Assert.AreEqual(stage, problem.Problem.Stage);
        Assert.Contains("Alternate tests", problem.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("alternate-results-2", problem.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("https://github.com/microsoft/aspire/actions/runs/123", problem.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("attempt=2", problem.Problem.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task ArchiveSetupFailureCannotProduceCompleteEmptyEvidence()
    {
        var conventions = new AlternateWorkflowConventions(TestArtifactFormat.Trx, TestEvidencePolicy.Required);
        var (result, progress) = await CollectAlternateWorkflowAsync(conventions, "archive-directory-file");

        Assert.AreEqual(EvidenceState.Unavailable, result.Run!.Evidence.TestEvidence.State);
        Assert.IsEmpty(result.Run.Evidence.TestEvidence.Failures);
        Assert.Contains(
            problem => problem.Category == AnalysisProblemCategory.TestEvidence &&
            problem.Problem.Stage == "artifacts" &&
            problem.Problem.Message.Contains("https://github.com/microsoft/aspire/actions/runs/123", StringComparison.Ordinal),
            progress.Problems);
    }

    [TestMethod]
    [DataRow("Mocha", "Required", "valid", "complete", 1)]
    [DataRow("Mocha", "Required", "missing", "unavailable", 0)]
    [DataRow("Mocha", "Required", "oversized", "unavailable", 0)]
    [DataRow("Mocha", "Required", "download-failure", "unavailable", 0)]
    [DataRow("Mocha", "Required", "empty", "unavailable", 0)]
    [DataRow("Mocha", "Required", "wrong-artifact-run", "unavailable", 0)]
    [DataRow("Trx", "OptionalDiagnostics", "missing", "not-applicable", 0)]
    [DataRow("Trx", "OptionalDiagnostics", "download-failure", "complete", 0)]
    [DataRow("Trx", "OptionalDiagnostics", "empty", "complete", 0)]
    [DataRow("Trx", "OptionalDiagnostics", "malformed", "unavailable", 0)]
    [DataRow("Trx", "OptionalDiagnostics", "wrong-artifact-run", "complete", 0)]
    [DataRow("Mocha", "RequiredForInterruptedExecution", "missing", "unavailable", 0)]
    [DataRow("Mocha", "RequiredForInterruptedExecution", "download-failure", "unavailable", 0)]
    [DataRow("Mocha", "RequiredForInterruptedExecution", "valid", "complete", 1)]
    [DataRow("Mocha", "RequiredForInterruptedExecution", "oversized", "unavailable", 0)]
    [DataRow("Mocha", "RequiredForInterruptedExecution", "empty", "unavailable", 0)]
    [RequiresTools(["git"])]
    public async Task AlternateWorkflowUsesItsOwnNamesAndIndependentEvidencePolicy(
        string format,
        string policy,
        string scenario,
        string state,
        int failures)
    {
        var adapter = new AlternateWorkflowConventions(Enum.Parse<TestArtifactFormat>(format), Enum.Parse<TestEvidencePolicy>(policy));
        var (result, progress) = await CollectAlternateWorkflowAsync(adapter, scenario);

        Assert.IsTrue(result.HasRelevantFailures);
        Assert.AreEqual(77, Assert.ContainsSingle(result.Run!.Evidence.Jobs).Id);
        Assert.AreEqual(state, CiFailureJson.EnumText(result.Run.Evidence.TestEvidence.State));
        Assert.AreEqual(failures, result.Run.Evidence.TestEvidence.Failures.Length);
        Assert.AreSequenceEqual(["Alternate tests"], adapter.DescribedJobs);
        if (failures != 0)
        {
            var failure = Assert.ContainsSingle(result.Run.Evidence.TestEvidence.Failures);
            Assert.AreEqual("Alternate test", failure.Name);
            Assert.AreEqual(77, failure.JobId);
            Assert.AreEqual("assertion failed", failure.Diagnostics.Error);
        }
        if (state == "unavailable")
        {
            Assert.Contains(
                problem => problem.Category == AnalysisProblemCategory.TestEvidence &&
                problem.Problem.Stage is "artifacts" or "parsing" && problem.Problem.Message.Length > 0,
                progress.Problems);
        }
    }

    [TestMethod]
    [DataRow("optional-download-failure", "complete", 1, "OptionalContext", "artifacts", "Unable to download")]
    [DataRow("optional-malformed", "unavailable", 1, "TestEvidence", "parsing", "Cannot parse test result")]
    [DataRow("interrupted-missing", "unavailable", 1, "TestEvidence", "artifacts", "unavailable")]
    [RequiresTools(["git"])]
    public async Task AlternateMixedJobsPreserveRequiredEvidenceUnlessAnotherOutcomeIsUnknown(
        string scenario,
        string state,
        int failures,
        string category,
        string stage,
        string message)
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required);
        var (result, progress) = await CollectAlternateWorkflowAsync(adapter, scenario);

        Assert.AreEqual(state, CiFailureJson.EnumText(result.Run!.Evidence.TestEvidence.State));
        Assert.AreEqual(failures, result.Run.Evidence.TestEvidence.Failures.Length);
        Assert.AreSequenceEqual(["Alternate tests", "Secondary tests"], adapter.DescribedJobs);
        Assert.Contains(
            problem => problem.Category.ToString() == category &&
            problem.Problem.Stage == stage && problem.Problem.Message.Contains(message, StringComparison.Ordinal),
            progress.Problems);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task AlternateConventionsFailureDegradesWithItsOriginalDiagnostic()
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required)
        {
            RejectDescriptions = true,
        };
        var (result, progress) = await CollectAlternateWorkflowAsync(adapter, "valid");

        Assert.AreEqual(EvidenceState.Unavailable, result.Run!.Evidence.TestEvidence.State);
        Assert.Contains(
            "Alternate tests have an invalid artifact convention",
            Assert.ContainsSingle(problem => problem.Problem.Stage == "artifacts", progress.Problems).Problem.Message,
            StringComparison.Ordinal);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task AlternateConventionsRejectAnotherWorkflowPath()
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required);
        var error = await Assert.ThrowsExactlyAsync<ValidationException>(() => CollectAlternateWorkflowAsync(adapter, "wrong-path"));

        Assert.Contains("'.github/workflows/ci.yml', not '.github/workflows/alternate.yml'", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task AlternateConventionsCannotRebindCollectedJobIdentity()
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required);
        adapter.AdditionalJobs["Alternate tests"] = new TestArtifactExpectation(
            "Unrelated job",
            "alternate-results-2",
            TestArtifactFormat.Mocha,
            TestEvidencePolicy.Required);

        var (result, progress) = await CollectAlternateWorkflowAsync(adapter, "valid");

        Assert.AreEqual(EvidenceState.Unavailable, result.Run!.Evidence.TestEvidence.State);
        Assert.Contains(
            "Workflow conventions cannot change a collected test job's identity",
            Assert.ContainsSingle(problem => problem.Problem.Stage == "artifacts", progress.Problems).Problem.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "job='Alternate tests'",
            Assert.ContainsSingle(problem => problem.Problem.Stage == "artifacts", progress.Problems).Problem.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "returned job='Unrelated job'",
            Assert.ContainsSingle(problem => problem.Problem.Stage == "artifacts", progress.Problems).Problem.Message,
            StringComparison.Ordinal);
        Assert.AreEqual("Alternate tests", Assert.ContainsSingle(result.Run.Evidence.Jobs).Name);
    }

    [TestMethod]
    [DataRow("schedule", "main")]
    [DataRow("push", "release/13.0")]
    [DataRow("workflow_dispatch", "main")]
    [RequiresTools(["git"])]
    public async Task AlternateWorkflowCannotBroadenSupportedReportingScopes(string eventName, string branch)
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required);
        var (result, _) = await CollectAlternateWorkflowAsync(adapter, "valid", eventName, branch);

        Assert.IsFalse(result.HasRelevantFailures);
        Assert.IsNull(result.Run);
        Assert.IsEmpty(adapter.DescribedJobs);
        Assert.AreEqual("GET /repos/microsoft/aspire/actions/runs/123/attempts/2", Assert.ContainsSingle(_alternateFixture!.Requests));
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task AlternateWorkflowMainBaselineUsesTheSelectedWorkflow()
    {
        var adapter = new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required);
        var (result, _) = await CollectAlternateWorkflowAsync(adapter, "valid", "push", "main");

        Assert.AreEqual(RunScope.Main, result.Run!.Evidence.Run.Scope);
        Assert.AreEqual(100, result.Run.Evidence.MainContext!.LastSuccessfulRun!.Id);
        Assert.Contains(
            request => request.StartsWith("GET /repos/microsoft/aspire/actions/workflows/93/runs?", StringComparison.Ordinal),
            _alternateFixture!.Requests);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task DefaultCompositionDoesNotAdmitAlternateWorkflow()
    {
        await CollectAlternateWorkflowAsync(
            new AlternateWorkflowConventions(TestArtifactFormat.Mocha, TestEvidencePolicy.Required),
            "valid");
        var result = await RunCommandAsync(
            ["collect", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path, "--run-id", "123", "--run-attempt", "2"],
            createGitHubClient: () => CreateGitHubClient(_alternateFixture!));

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("not '.github/workflows/ci.yml'", result.Output, StringComparison.Ordinal);
    }

    private async Task<(EvidenceCollectionResult Result, AnalysisProgress Progress)> CollectAlternateWorkflowAsync(
        AlternateWorkflowConventions adapter,
        string scenario,
        string eventName = "pull_request",
        string branch = "feature")
    {
        var responses = Directory.CreateDirectory(Path.Combine(_workspace.Path, "responses")).FullName;
        var zip = Path.Combine(responses, "alternate.zip");
        var rejectsDescriptions = adapter.RejectDescriptions;
        var plan = rejectsDescriptions
            ? new TestArtifactExpectation("Alternate tests", "alternate-results-2", TestArtifactFormat.Mocha, TestEvidencePolicy.Required)
            : Assert.ContainsSingle(adapter.DescribeTestArtifacts(new JsonObject { ["name"] = "Alternate tests" }, runAttempt: 2));
        adapter.DescribedJobs.Clear();
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            if (scenario != "empty")
            {
                var name = plan.Format == TestArtifactFormat.Mocha ? "mocha.json" : "results.trx";
                await WriteZipEntryAsync(
                    archive,
                    name,
                    scenario == "malformed" ? "malformed" :
                    scenario == "mocha-many-hooks" ? CreateMochaReportWithManyHooks() :
                    scenario is "mocha-mixed-hook" or "mocha-hook-only"
                    ? $$$"""
                        {"tests":[{"fullTitle":"Alternate test"}],"failures":[
                        {{{(scenario == "mocha-mixed-hook" ? """{"fullTitle":"Alternate test","err":{"name":"AssertionError","message":"assertion failed"}}, """ : "")}}}
                        {"fullTitle":"after each hook","err":{"name":"Error","message":"teardown failed; token=hook-secret"}}]}
                        """ :
                    plan.Format == TestArtifactFormat.Mocha
                    ? """{"tests":[{"fullTitle":"Alternate test"}],"failures":[{"fullTitle":"Alternate test","err":{"message":"assertion failed"}}]}"""
                    : """<TestRun><Results><UnitTestResult testName="Alternate test" outcome="Failed"><Output><ErrorInfo><Message>assertion failed</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>""");
            }
        }
        var run = $$"""
            {"id":123,"run_attempt":2,"path":"{{(scenario == "wrong-path" ? ".github/workflows/ci.yml" : ".github/workflows/alternate.yml")}}",
             "event":"{{eventName}}","head_branch":"{{branch}}","head_sha":"failed-sha",
             "workflow_id":93,"created_at":"2026-09-04T12:00:00Z",
             "html_url":"https://github.com/microsoft/aspire/actions/runs/123",
             "conclusion":"failure","pull_requests":[],"run_started_at":"2026-09-04T12:00:00Z",
             "updated_at":"2026-09-04T12:02:00Z"}
            """;
        var jobs = JsonNode.Parse(
            """
            [{"jobs":[
              {"id":77,"name":"Alternate tests","conclusion":"failure","steps":[
                {"number":1,"name":"Check dependent jobs failed","conclusion":"failure"}]},
              {"id":78,"name":"Alternate gate","conclusion":"failure","steps":[]}]}]
            """)!.AsArray();
        var size = scenario == "oversized" ? 104857601 : new FileInfo(zip).Length;
        var artifacts = JsonNode.Parse(
            scenario == "missing" ? """[{"artifacts":[]}]""" : $$$"""
            [{"artifacts":[{"id":10,"name":"alternate-results-2","expired":false,
            "created_at":"2026-09-04T12:01:00Z","size_in_bytes":{{{size}}},
            "workflow_run":{"id":123,"head_sha":"failed-sha"}}]}]
            """)!.AsArray();
        if (scenario.StartsWith("multi-trx-", StringComparison.Ordinal))
        {
            adapter.AdditionalArtifacts.Add(new TestArtifactExpectation(
                "Alternate tests",
                "alternate-results-2-net10",
                TestArtifactFormat.Trx,
                scenario == "multi-trx-interrupted-missing"
                    ? TestEvidencePolicy.RequiredForInterruptedExecution : TestEvidencePolicy.Required));
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            {
                foreach (var entry in archive.Entries.ToArray())
                {
                    entry.Delete();
                }
                await WriteZipEntryAsync(archive, "net9/results.trx", FrameworkResult("Framework.Case", "net9", "net9"));
                await WriteZipEntryAsync(archive, "net10/results.trx", FrameworkResult("Framework.Case", "net10", "net10"));
            }
            artifacts[0]!["artifacts"]![0]!["size_in_bytes"] = new FileInfo(zip).Length;
            if (scenario is not ("multi-trx-missing" or "multi-trx-interrupted-missing"))
            {
                var secondZip = Path.Combine(responses, "secondary.zip");
                using (var archive = ZipFile.Open(secondZip, ZipArchiveMode.Create))
                {
                    await WriteZipEntryAsync(archive, "copy/results.trx", FrameworkResult(
                        "Framework.Case",
                        "net9",
                        scenario == "multi-trx-conflicting" ? "conflicting diagnostic" : "net9"));
                    await WriteZipEntryAsync(
                        archive,
                        "other/results.trx",
                        scenario == "multi-trx-malformed"
                        ? "malformed" : FrameworkResult("Framework.Other", "other", "other"));
                }
                artifacts[0]!["artifacts"]!.AsArray().Add(new JsonObject
                {
                    ["id"] = 11,
                    ["name"] = "alternate-results-2-net10",
                    ["expired"] = false,
                    ["created_at"] = "2026-09-04T12:01:00Z",
                    ["size_in_bytes"] = new FileInfo(secondZip).Length,
                    ["workflow_run"] = new JsonObject { ["id"] = 123, ["head_sha"] = "failed-sha" },
                });
            }
            if (scenario == "multi-trx-middle-download-failure")
            {
                adapter.AdditionalArtifacts.Add(new TestArtifactExpectation(
                    "Alternate tests", "alternate-results-2-last", TestArtifactFormat.Trx, TestEvidencePolicy.Required));
                var finalZip = Path.Combine(responses, "final.zip");
                using (var archive = ZipFile.Open(finalZip, ZipArchiveMode.Create))
                {
                    await WriteZipEntryAsync(archive, "last.trx", FrameworkResult("Framework.Last", "last", "last"));
                }
                artifacts[0]!["artifacts"]!.AsArray().Add(new JsonObject
                {
                    ["id"] = 12, ["name"] = "alternate-results-2-last", ["expired"] = false,
                    ["created_at"] = "2026-09-04T12:01:00Z", ["size_in_bytes"] = new FileInfo(finalZip).Length,
                    ["workflow_run"] = new JsonObject { ["id"] = 123, ["head_sha"] = "failed-sha" },
                });
            }
        }
        if (scenario == "wrong-artifact-run")
        {
            artifacts[0]!["artifacts"]![0]!["workflow_run"]!["id"] = 999;
        }
        if (scenario is "optional-download-failure" or "optional-malformed" or "interrupted-missing")
        {
            adapter.AdditionalJobs["Secondary tests"] = new TestArtifactExpectation(
                "Secondary tests",
                "secondary-2",
                TestArtifactFormat.Trx,
                scenario == "interrupted-missing" ? TestEvidencePolicy.RequiredForInterruptedExecution : TestEvidencePolicy.OptionalDiagnostics);
            jobs[0]!["jobs"]!.AsArray().Add(new JsonObject
            {
                ["id"] = 79,
                ["name"] = "Secondary tests",
                ["conclusion"] = "failure",
                ["steps"] = new JsonArray(),
            });
            if (scenario != "interrupted-missing")
            {
                var secondaryZip = Path.Combine(responses, "secondary.zip");
                using (var archive = ZipFile.Open(secondaryZip, ZipArchiveMode.Create))
                {
                    await WriteZipEntryAsync(archive, "results.trx", "malformed");
                }
                artifacts[0]!["artifacts"]!.AsArray().Add(new JsonObject
                {
                    ["id"] = 11,
                    ["name"] = "secondary-2",
                    ["expired"] = false,
                    ["created_at"] = "2026-09-04T12:01:00Z",
                    ["size_in_bytes"] = new FileInfo(secondaryZip).Length,
                });
            }
        }
        _alternateFixture = CollectionGitHubFixture.CreateAlternate(responses, scenario, run, jobs, artifacts);
        var client = CreateGitHubClient(_alternateFixture, disposeHandler: true);
        Assert.AreEqual(0, (await RunProcessAsync("git", ["--no-pager", "init"])).ExitCode);
        Assert.AreEqual(0, (await RunProcessAsync("git", ["--no-pager", "init", "--bare", "remote.git"])).ExitCode);
        Assert.AreEqual(0, (await RunProcessAsync("git", ["--no-pager", "remote", "add", "origin", Path.Combine(_workspace.Path, "remote.git")])).ExitCode);
        var progress = new AnalysisProgress();
        using var scratch = new AnalysisScratchWorkspace();
        if (scenario == "archive-directory-file")
        {
            await File.WriteAllTextAsync(scratch.Archives, "not a directory");
        }
        var collector = new WorkflowRunEvidenceCollector(
            _workspace.Path,
            "microsoft/aspire",
            scratch,
            new InvocationCapture(),
            adapter,
            new Dictionary<string, string>(),
            client);

        return (await collector.CollectAsync(new EvidenceCollectionRequest("microsoft/aspire", RunId: 123, Attempt: 2), progress, CancellationToken.None), progress);
    }

    private static string CreateMochaReportWithManyHooks()
        => new JsonObject
        {
            ["tests"] = new JsonArray(new JsonObject { ["fullTitle"] = "Alternate test" }),
            ["failures"] = new JsonArray(Enumerable.Range(0, 2000).Select(index => new JsonObject
            {
                ["fullTitle"] = $"after each hook {index:D4}",
                ["err"] = new JsonObject
                {
                    ["name"] = "Error",
                    ["message"] = new string('x', 1000) + "; token=hook-secret",
                },
            }).Append(new JsonObject
            {
                ["fullTitle"] = "Alternate test",
                ["err"] = new JsonObject { ["name"] = "AssertionError", ["message"] = "assertion failed" },
            }).ToArray()),
        }.ToJsonString();
}
