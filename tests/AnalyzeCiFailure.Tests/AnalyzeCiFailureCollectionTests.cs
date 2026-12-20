// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;

namespace Infrastructure.Tests;

/// <summary>Exercises workflow-run admission, evidence acquisition and incomplete-result handling through the CLI.</summary>
[TestClass, UsesVerify]
public sealed partial class AnalyzeCiFailureCollectionTests(TestContext output) : AnalyzeCiFailureScenario(output)
{
    [TestMethod]
    [RequiresTools(["git"])]
    public async Task CompletedJobsCannotClaimRunnerLossFromMatchingWorkflowAnnotations()
    {
        var result = await RunCollectionAsync("runner-confirmed-loss-completed-missing-artifact", useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        var job = Assert.ContainsSingle(job => job!["id"]!.GetValue<string>() == "77", evidence["jobs"]!.AsArray())!;
        Assert.IsNull(job["runner_failure"]);
        Assert.AreEqual("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
    }

    [TestMethod]
    [DataRow("invalid-size")]
    [DataRow("ambiguous")]
    [DataRow("expired")]
    [DataRow("ambiguous-job")]
    [RequiresTools(["git"])]
    public async Task RunnerLossDoesNotExcuseAnExistingUnusableArtifact(string kind)
    {
        var result = await RunCollectionAsync("runner-confirmed-loss-" + kind, useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.AreEqual("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.AreEqual("Other.Failure", Assert.ContainsSingle(evidence["test_evidence"]!["failures"]!.AsArray())!["name"]!.GetValue<string>());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task ConfirmedRunnerLossExplainsMissingResultsWithoutBlockingAnalysis()
    {
        var result = await RunCollectionAsync("runner-confirmed-loss", useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("analysis_ready=true", outputs);
        var json = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"));
        var bundle = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.EvidenceBundle>(json);
        Assert.AreEqual("The hosted runner lost communication with the server.", JsonNode.Parse(json)!["jobs"]![0]!["runner_failure"]!.GetValue<string>());
        var accepted = AnalyzeCiFailure.AnalysisValidator.Validate(
            bundle,
            AnalyzeCiFailureFixtures.CreateInfrastructureProposal(bundle),
            "microsoft/aspire");
        Assert.AreEqual(AnalyzeCiFailure.AnalysisVerdict.TransientInfrastructure, accepted.Report.Verdict);
        Assert.IsEmpty(accepted.Report.Tests);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task MalformedJobRowsFailCollectionInsteadOfReportingNoWork()
    {
        var result = await RunCollectionAsync("malformed-job-rows");

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("expected an object", result.Output, StringComparison.Ordinal);
        Assert.Contains("actions/runs/123/attempts/2/jobs", result.Output, StringComparison.Ordinal);
        var outcome = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.AreEqual("failed", outcome["status"]!.GetValue<string>());
        Assert.IsFalse(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
    }
    [TestMethod]
    [DataRow("")]
    [DataRow("invalid/repository/name")]
    public void CollectorRejectsInvalidRepositoryDuringConstruction(string repository)
    {
        var paths = new AnalyzeCiFailure.EvidencePaths(EvidenceDirectory);
        using var scratch = new AnalyzeCiFailure.AnalysisScratchWorkspace();

        var error = Assert.ThrowsExactly<AnalyzeCiFailure.ValidationException>(() =>
            new AnalyzeCiFailure.WorkflowRunEvidenceCollector(
                _workspace.Path,
                repository,
                scratch,
                new AnalyzeCiFailure.InvocationCapture(),
                new AnalyzeCiFailure.AspireCiWorkflowConventions(),
                commandEnvironment: null,
                CreateGitHubClient()));

        Assert.AreEqual("Invalid analysis repository", error.Message);
        Assert.IsFalse(Directory.Exists(paths.RootDirectory));
    }

    [TestMethod]
    [DataRow("valid", 0, true)]
    [DataRow("healthy", 0, false)]
    [DataRow("history-transport", 1, true)]
    [RequiresTools(["git"])]
    public async Task CollectionWritesSummaryIncludingProgressBeforeFailure(string scenario, int exitCode, bool hasFailures)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.IsTrue(exitCode == result.ExitCode, result.Output);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.AreEqual("123", summary["run_id"]!.GetValue<string>());
        Assert.AreEqual(2, summary["run_attempt"]!.GetValue<int>());
        Assert.AreEqual(hasFailures, summary["has_work"]!.GetValue<bool>());
        var pathOutputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "invocation-paths"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, pathOutputs);
        Assert.Contains(hasFailures ? "has_work=true" : "has_work=false", pathOutputs);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task CollectionSkipsPullRequestRunsWhoseCommitAlreadyPassed()
    {
        var result = await RunCollectionAsync("commit-already-passed");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains("::notice::Skipping analysis because commit failed-sha already passed CI in attempt 1 of run 123.", result.Output, StringComparison.Ordinal);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.IsFalse(summary["has_work"]!.GetValue<bool>());
        Assert.AreEqual("GET /repos/microsoft/aspire/actions/runs/123/attempts/1", CollectionRequests.Last());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task CollectionUsesExplicitRunInputsInsteadOfAmbientWorkflowVariables()
    {
        var result = await RunCollectionAsync(environment: new Dictionary<string, string>
        {
            ["EVENT_NAME"] = "workflow_dispatch",
            ["MANUAL_RUN_ID"] = "invalid-ambient-run",
            ["WORKFLOW_RUN_ID"] = "invalid-ambient-run",
            ["WORKFLOW_RUN_ATTEMPT"] = "invalid-ambient-attempt",
        });

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2", CollectionRequests);
    }

    [TestMethod]
    [DataRow("valid", 0, true)]
    [DataRow("healthy", 0, false)]
    [DataRow("history-transport", 1, true)]
    [RequiresTools(["git"])]
    public async Task CollectionWritesOutputsAtCompletionIncludingFailures(string scenario, int exitCode, bool hasWork)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "require-final-outputs"), "");

        var result = await RunCollectionAsync(scenario, useWorkflowAdapter: true);

        Assert.AreEqual(exitCode, result.ExitCode);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains($"has_work={hasWork.ToString().ToLowerInvariant()}", outputs);
        Assert.Contains("run_id=123", outputs);
        if (scenario == "history-transport")
        {
            Assert.Contains("Unable to load CI failure history", result.Output, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow("manual")]
    [DataRow("runner-missing-diagnostics")]
    [RequiresTools(["git"])]
    public async Task WorkflowAdapterPreservesLatestAttemptAndDegradedEvidencePaths(string scenario)
    {
        var result = await RunCollectionAsync(scenario, useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("run_attempt=2", outputs);
        Assert.Contains("has_work=true", outputs);
        if (scenario == "manual")
        {
            Assert.Contains(
                "GET /repos/microsoft/aspire/actions/runs/123",
                CollectionRequests);
        }
        else
        {
            var evidence = JsonNode.Parse(await File.ReadAllTextAsync(
                Path.Combine(EvidenceDirectory, "evidence.json")))!;
            Assert.AreEqual("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [RequiresTools(["git"])]
    public async Task WorkflowAdapterDoesNotInventNoWorkOnEarlyFailure(bool hasStaleResults)
    {
        if (hasStaleResults)
        {
            var directory = Directory.CreateDirectory(EvidenceDirectory).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(directory, "collection-outcome.json"),
                """{"run_id":"999","has_work":true}""");
            await File.WriteAllTextAsync(Path.Combine(directory, "analysis-summary.md"), "Previous run");
            await File.WriteAllTextAsync(Path.Combine(directory, "evidence.json"), """{"test_evidence":{"state":"unavailable"}}""");
        }

        var result = await RunCollectionAsync("wrong-run", useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.IsNull(summary["has_work"]);
        var pathOutputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, pathOutputs);
        AssertEx.All(pathOutputs, line => Assert.IsFalse(line.StartsWith("has_work=", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task WorkflowAdapterPreservesLargeIdentifiersFromCollectionSummary()
    {
        var outcome = new AnalyzeCiFailure.AnalysisOutcome
            {
                SchemaVersion = 1, Status = "ready", HeadSha = null, RunUrl = null, Problems = [],
                RunId = 9007199254740993,
                RunAttempt = 2,
                RunScope = AnalyzeCiFailure.RunScope.PullRequest,
                SubjectPrNumber = 9007199254740995,
                HasRelevantFailures = true,
            };
        await AnalyzeCiFailure.GitHubActionsIntegration.WriteOutputsAsync(
            Path.Combine(_workspace.Path, "workflow-output"),
            outcome,
            CancellationToken.None);

        await Verifier.Verify(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "workflow-output")), "txt")
            .UseDirectory("Snapshots");
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task CollectionRejectsEmptyExplicitOutputBeforeAnyGitHubCalls()
    {
        var result = await RunCollectionAsync(
            environment: new Dictionary<string, string>
            {
                ["GITHUB_ACTIONS"] = "true",
                ["GITHUB_OUTPUT"] = "",
            },
            useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("--github-output must name a nonempty file path", result.Output, StringComparison.Ordinal);
        Assert.IsEmpty(CollectionRequests);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task LocalCollectionDoesNotRequireWorkflowOutputFile()
    {
        var result = await RunCollectionAsync(environment: new Dictionary<string, string>
        {
            ["GITHUB_ACTIONS"] = "",
            ["GITHUB_OUTPUT"] = "",
        });

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.IsTrue(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.IsFalse(File.Exists(Path.Combine(_workspace.Path, "workflow-output")));
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task WorkflowAdapterRejectsOutputDirectoryBeforeCollection()
    {
        var outputDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "output-is-directory")).FullName;

        var result = await RunCollectionAsync(
            environment: new Dictionary<string, string>
            {
                ["GITHUB_OUTPUT"] = outputDirectory,
            },
            useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("--github-output must name a file", result.Output, StringComparison.Ordinal);
        Assert.IsEmpty(CollectionRequests);
    }

    [TestMethod]
    [DataRow("valid")]
    [DataRow("history-transport")]
    [RequiresTools(["git"])]
    public async Task WorkflowAdapterReportsOutputAppendFailureWithoutHidingCollectionFailure(string scenario)
    {
        var result = await RunCollectionAsync(
            scenario,
            new Dictionary<string, string>
            {
                ["GITHUB_OUTPUT"] = Path.Combine(_workspace.Path, "missing-parent", "workflow-output"),
            },
            useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("workflow-output", result.Output, StringComparison.Ordinal);
        Assert.IsEmpty(CollectionRequests);
    }

    [TestMethod]
    [DataRow("valid")]
    [DataRow("history-transport")]
    [RequiresTools(["git"])]
    public async Task CollectionReportsSummaryWriteFailureWithoutLosingCollectionError(string scenario)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-outcome-write"), "");

        var result = await RunCollectionAsync(scenario);

        Assert.AreEqual(1, result.ExitCode);
        if (scenario == "history-transport")
        {
            Assert.Contains("Unable to write collection outcome", result.Output, StringComparison.Ordinal);
            Assert.Contains("Unable to load CI failure history", result.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("collection-outcome.json", result.Output, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task CollectionRejectsNewlinesBeforeWritingAnyOutputs()
    {
        var result = await RunCollectionAsync("newline-output", useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("Invalid workflow output value", result.Output, StringComparison.Ordinal);
        var paths = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, paths);
        AssertEx.All(paths, line => Assert.IsFalse(line.StartsWith("has_work=", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("runner-failure")]
    [DataRow("runner-cancelled")]
    [DataRow("runner-fail-fast")]
    [DataRow("runner-cancelled-step")]
    [DataRow("runner-interrupted-with-failed-post")]
    [DataRow("runner-cancelled-test-with-failed-post")]
    [DataRow("runner-timed-out-test-with-failed-post")]
    [DataRow("runner-timed-out")]
    [DataRow("runner-missing-diagnostics")]
    [DataRow("runner-empty-artifact")]
    [DataRow("runner-download-failure")]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsRunnerFailuresWithoutFailedSteps(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.AreEqual(0, result.ExitCode);
        var data = EvidenceDirectory;
        var job = Assert.ContainsSingle(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.AreEqual(77, job["id"]!.GetValue<int>());
        Assert.AreEqual(
            scenario switch
            {
                "runner-cancelled" or "runner-fail-fast" or "runner-cancelled-step" => "cancelled",
                "runner-timed-out" => "timed_out",
                _ => "failure",
            },
            job["conclusion"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.AreEqual("unavailable", state["state"]!.GetValue<string>());
        Assert.IsEmpty(state["failures"]!.AsArray());
        Assert.IsTrue(File.Exists(Path.Combine(data, "analysis-summary.md")));
        var annotations = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/annotations-77.json")))!.AsArray();
        if (scenario == "runner-missing-diagnostics")
        {
            Assert.IsEmpty(annotations);
            Assert.Contains("Unable to load job annotations", result.Output, StringComparison.Ordinal);
            Assert.Contains("Failed to fetch complete logs for job 77", await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/job-77.log")), StringComparison.Ordinal);
        }
        else
        {
            Assert.AreEqual(
                scenario == "runner-fail-fast" ? "Cancelled after another matrix job failed" : "Runner lost communication",
                Assert.ContainsSingle(annotations)!["message"]!.GetValue<string>());
        }
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareSkipsHealthyJobsAndDependencyFailureWrappers()
    {
        var result = await RunCollectionAsync("healthy");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.IsFalse(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.IsFalse(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareIndependentlyExcludesFinalResultsAndDependencyFailureWrappers()
    {
        var result = await RunCollectionAsync("independent-wrappers");

        var jobs = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/failed-jobs.json")))!.AsArray();
        Assert.AreSequenceEqual([77], jobs.Select(job => job!["id"]!.GetValue<int>()));
        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsNeverStartedCancelledBuildWithoutInventingTestEvidence()
    {
        var result = await RunCollectionAsync("cancelled-build");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var job = Assert.ContainsSingle(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.AreEqual("Build", job["name"]!.GetValue<string>());
        Assert.AreEqual("cancelled", job["conclusion"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.AreEqual("not-applicable", JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["state"]!.GetValue<string>());
        Assert.IsEmpty(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["failures"]!.AsArray());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareKeepsCompletedSuccessfulTestsDistinctFromInterruptedTestsWhenCleanupFails()
    {
        var result = await RunCollectionAsync("runner-successful-tests-with-failed-post");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var job = Assert.ContainsSingle(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.AreEqual("failure", job["conclusion"]!.GetValue<string>());
        Assert.AreEqual("success", job["steps"]![1]!["conclusion"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.AreEqual("not-applicable", JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["state"]!.GetValue<string>());
        Assert.IsEmpty(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["failures"]!.AsArray());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareCollectsPinnedAttemptPagedEvidenceAndExactProvenance()
    {
        var result = await RunCollectionAsync();

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!;
        var failures = bundle["test_evidence"]!["failures"]!.AsArray();
        var failure = Assert.ContainsSingle(failures);
        Assert.AreEqual("Suite.Case(value: a/b)", failure!["name"]!.GetValue<string>());
        Assert.AreEqual("77", failure["job_id"]!.GetValue<string>());
        Assert.AreEqual("00001.trx", failure["sources"]![0]!["result_file"]!.GetValue<string>());
        Assert.AreEqual("trx", failure["sources"]![0]!["format"]!.GetValue<string>());
        Assert.AreEqual("stderr evidence", failure["diagnostics"]!["standard_error"]!.GetValue<string>());
        Assert.AreEqual(2, bundle["run"]!["attempt"]!.GetValue<int>());
        Assert.AreEqual("42", bundle["subject_pr"]!["number"]!.GetValue<string>());
        var jobs = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray();
        Assert.AreEqual(77, Assert.ContainsSingle(jobs)!["id"]!.GetValue<int>());
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2/jobs?page=2", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/actions/artifacts/10/zip", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/commits/failed-sha/pulls?per_page=100&page=2", CollectionRequests);
        Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.Contains("Error: token=[REDACTED]", await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/job-77.log")), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("wrong-run", "requested run")]
    [DataRow("wrong-attempt", "requested attempt")]
    [DataRow("history-transport", "Unable to load CI failure history")]
    [RequiresTools(["git"])]
    public async Task PrepareSurfacesRunIdentityAndHistoryTransportFailures(string scenario, string error)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.AreNotEqual(0, result.ExitCode);
        Assert.Contains(error, result.Output, StringComparison.Ordinal);
        if (scenario == "history-transport")
        {
            Assert.IsTrue(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        }
    }

    [TestMethod]
    [DataRow("wrong-artifact-run")]
    [DataRow("wrong-artifact-sha")]
    [DataRow("missing-artifact")]
    [DataRow("duplicate-artifact")]
    [DataRow("unsafe-archive")]
    [DataRow("encrypted-archive")]
    [DataRow("zip64-archive")]
    [DataRow("wrong-entry-count")]
    [DataRow("wrong-crc")]
    [DataRow("malformed-trx")]
    [DataRow("missing-trx")]
    [DataRow("malformed-mocha")]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsUnavailableStateForWrongMissingOrMalformedRequiredEvidence(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.AreEqual(0, result.ExitCode);
        var data = EvidenceDirectory;
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.AreEqual("unavailable", state["state"]!.GetValue<string>());
        Assert.IsEmpty(state["failures"]!.AsArray());
        Assert.IsTrue(File.Exists(Path.Combine(data, "analysis-summary.md")));
    }

    [TestMethod]
    [DataRow("optional-empty-mocha")]
    [DataRow("optional-missing-mocha")]
    [RequiresTools(["git"])]
    public async Task PrepareKeepsOptionalEmptyExtensionEvidenceAtJobLevel(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.AreEqual(scenario == "optional-missing-mocha" ? "not-applicable" : "complete", state["state"]!.GetValue<string>());
        if (scenario == "optional-empty-mocha")
        {
            Assert.IsEmpty(state["failures"]!.AsArray());
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("1.5")]
    [DataRow("not-a-run")]
    [DataRow("9223372036854775808")]
    [RequiresTools(["git"])]
    public async Task PrepareRejectsInvalidRunIdentifierBeforeAnyGitHubCalls(string runId)
    {
        var result = await RunCollectionAsync("manual", runId: runId);

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("canonical positive 64-bit decimal text", result.Output, StringComparison.Ordinal);
        Assert.IsEmpty(CollectionRequests);
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareParsesExplicitRunIdentifiersAndAttemptsOnce()
    {
        var result = await RunCollectionAsync(runId: "123", runAttempt: "02");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains(
            "GET /repos/microsoft/aspire/actions/runs/123/attempts/2",
            CollectionRequests);
    }

    [TestMethod]
    [DataRow("main")]
    [DataRow("manual")]
    [RequiresTools(["git"])]
    public async Task PrepareCollectsMainComparisonAndManualLatestAttempt(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!;
        Assert.AreEqual(2, bundle["run"]!["attempt"]!.GetValue<int>());
        if (scenario == "main")
        {
            Assert.AreEqual("main", bundle["run"]!["scope"]!.GetValue<string>());
            Assert.IsNull(bundle["subject_pr"]);
            var history = bundle["main_context"]!["candidate_history"]!;
            Assert.AreEqual("available", history["state"]!.GetValue<string>());
            Assert.AreEqual("41", Assert.ContainsSingle(history["candidates"]!.AsArray())!["pull_request"]!["number"]!.GetValue<string>());
        }
        else
        {
            Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123", CollectionRequests);
        }
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PreparePreservesPartialLogAndSafeDownloadFailureAsEvidence()
    {
        var result = await RunCollectionAsync("failed-logs");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var log = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/job-77.log"));
        Assert.AreEqual(
            "Error: token=[REDACTED]\n\nFailed to fetch complete logs for job 77.\n" +
            "GET /repos/microsoft/aspire/actions/jobs/77/logs: response body could not be read completely.",
            log.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    [DataRow("fork", "42")]
    [DataRow("fork-wrong-sha", "")]
    [DataRow("ambiguous", "")]
    [RequiresTools(["git"])]
    public async Task PrepareUsesExactForkHeadAndNeverGuessesAmbiguousSubject(string scenario, string expected)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.AreEqual(expected, bundle["subject_pr"]?["number"]?.GetValue<string>() ?? "");
        if (scenario.StartsWith("fork", StringComparison.Ordinal))
        {
            Assert.Contains("GET /repos/microsoft/aspire/pulls?state=all&per_page=100&head=fork-owner%3Afeature", CollectionRequests);
        }
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PrepareReadsCompleteStoredCausesFromMemoryRemote()
    {
        var result = await RunCollectionAsync("stored-history");

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var index = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "history/cause-index.json")))!.AsArray();
        Assert.AreEqual(2, index.Count);
        Assert.AreEqual(
            """{"id":"keyless-infra","type":"infra-failure","error_pattern":"HTTP 504","occurrences":[{"run_id":11}]}""",
            await File.ReadAllTextAsync(Path.Combine(data, "history/causes", "keyless-infra.json")));
        Assert.AreEqual(
            """{"id":"opaque-test","type":"flaky-test","test_name":"Opaque/A/B","occurrences":[{"run_id":12}]}""",
            await File.ReadAllTextAsync(Path.Combine(data, "history/causes", "opaque-test.json")));
    }
}
