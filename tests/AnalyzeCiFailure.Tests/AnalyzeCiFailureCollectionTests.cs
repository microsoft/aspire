// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.TestUtilities;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Exercises workflow-run admission, evidence acquisition and incomplete-result handling through the CLI.</summary>
public sealed partial class AnalyzeCiFailureCollectionTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [InlineData("Build test project", "failure", "empty", "success")]
    [InlineData("Set up .NET Core", "failure", "missing", "success")]
    [InlineData("Build test project", "failure", "stale", "success")]
    [InlineData("Build test project", "failure", "missing", "failure")]
    [InlineData("Download prebuilt CLI E2E polyglot Docker image", "cancelled", "empty", "success")]
    [InlineData("Set up .NET Core", "timed_out", "missing", "skipped")]
    [RequiresTools(["git"])]
    public async Task PreTestFailureDoesNotBlockOtherObservedFailures(string failedStep, string conclusion, string artifact, string uploadConclusion)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob(failedStep);
        job["conclusion"] = conclusion;
        job["steps"]![0]!["conclusion"] = conclusion;
        job["steps"]![5]!["conclusion"] = uploadConclusion;
        var result = await RunCollectionAsync("pre-test-" + artifact, useWorkflowAdapter: true, testJob: job);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=true", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.EvidenceBundle>(
            await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.Equal(AnalyzeCiFailure.EvidenceState.Complete, evidence.TestEvidence.State);
        Assert.Empty(evidence.TestEvidence.Problems);
        Assert.Equal([77L, 79L], evidence.Jobs.Select(job => job.Id));
        var failure = Assert.Single(evidence.TestEvidence.Failures);
        Assert.Equal("Other.Failure", failure.Name);
        Assert.Equal(79, failure.JobId);
        Assert.Equal(11, Assert.Single(failure.Sources).ArtifactId);
        var diagnostics = JsonNode.Parse(await File.ReadAllTextAsync(DiagnosticSummary))!;
        var plan = Assert.Single(diagnostics["events"]!.AsArray(), entry =>
            entry!["action"]!.GetValue<string>() == "artifact-plan" &&
            entry["detail"]!["artifact"]!.GetValue<string>() == "logs-Infrastructure-ubuntu-latest")!;
        Assert.False(plan["detail"]!["results_required"]!.GetValue<bool>());
        Assert.Equal(artifact == "empty" ? ["10"] : Array.Empty<string>(),
            plan["detail"]!["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
    }

    [Theory]
    [InlineData("completed", "failure")]
    [InlineData("completed", "success")]
    [InlineData("completed", "cancelled")]
    [InlineData("completed", "timed_out")]
    [InlineData("in_progress", null)]
    [InlineData("completed", null)]
    [RequiresTools(["git"])]
    public async Task MissingReportsAfterTestExecutionStillBlockOtherObservedFailures(string status, string? conclusion)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        job["steps"]![3]!["status"] = status;
        job["steps"]![3]!["conclusion"] = conclusion;

        var result = await RunCollectionAsync("pre-test-empty", useWorkflowAdapter: true, testJob: job);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.EvidenceBundle>(
            await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.Equal(AnalyzeCiFailure.EvidenceState.Unavailable, evidence.TestEvidence.State);
        Assert.NotEmpty(evidence.TestEvidence.Problems);
        Assert.Equal("Other.Failure", Assert.Single(evidence.TestEvidence.Failures).Name);
    }

    [Theory]
    [InlineData("missing-test")]
    [InlineData("extra-test-failure")]
    [InlineData("bare-test-ran")]
    [InlineData("unnamed-failure")]
    [RequiresTools(["git"])]
    public async Task MissingReportsBlockAnalysisWhenStepMetadataCannotProveTestsWereSkipped(string scenario)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        var steps = job["steps"]!.AsArray();
        switch (scenario)
        {
            case "missing-test":
                steps.RemoveAt(3);
                break;
            case "extra-test-failure":
                steps[0]!["name"] = "Run tests (Linux ARM64)";
                break;
            case "bare-test-ran":
                steps.Add(new JsonObject { ["number"] = 7, ["name"] = "Run tests", ["status"] = "completed", ["conclusion"] = "success" });
                break;
            case "unnamed-failure":
                steps[0]!.AsObject().Remove("name");
                break;
        }

        var result = await RunCollectionAsync("pre-test-missing", useWorkflowAdapter: true, testJob: job);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.EvidenceBundle>(
            await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.Equal(AnalyzeCiFailure.EvidenceState.Unavailable, evidence.TestEvidence.State);
        Assert.Equal("Other.Failure", Assert.Single(evidence.TestEvidence.Failures).Name);
    }

    [Theory]
    [InlineData("combined-rerun-sibling", false)]
    [InlineData("combined-rerun-sibling-only", true)]
    [InlineData("combined-rerun-history-unavailable", true)]
    [InlineData("combined-rerun-duplicate-name", false)]
    [InlineData("combined-rerun-equal-specificity", true)]
    [RequiresTools(["git"])]
    public async Task RerunCombinedResultsRequireOwnershipAcrossAllAttempts(string scenario, bool fallback)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal("complete", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Equal("77", Assert.Single(evidence["jobs"]!.AsArray())!["id"]!.GetValue<string>());
        var failures = evidence["test_evidence"]!["failures"]!.AsArray();
        Assert.NotEmpty(failures);
        Assert.All(failures, failure =>
        {
            Assert.Equal("77", failure!["job_id"]!.GetValue<string>());
            Assert.Equal("Suite.Case(value: a/b)", failure["name"]!.GetValue<string>());
        });
        if (scenario is "combined-rerun-sibling-only" or "combined-rerun-history-unavailable" or "combined-rerun-equal-specificity")
        {
            Assert.Equal("10", Assert.Single(failures)!["sources"]![0]!["artifact_id"]!.GetValue<string>());
        }
        var calls = CollectionRequests.ToArray();
        Assert.Contains(calls, call => call.Contains("actions/runs/123/jobs?filter=all", StringComparison.Ordinal));
        Assert.Equal(fallback, calls.Any(call => call.Contains("actions/artifacts/10/zip", StringComparison.Ordinal)));
        if (scenario == "combined-rerun-history-unavailable")
        {
            Assert.Equal(["GET /repos/microsoft/aspire/actions/artifacts/10/zip"],
                calls.Where(call => call.Contains("actions/artifacts/", StringComparison.Ordinal)));
            var diagnostics = JsonNode.Parse(await File.ReadAllTextAsync(DiagnosticSummary))!;
            Assert.Contains(diagnostics["events"]!.AsArray(), item =>
                item!["action"]!.GetValue<string>() == "combined-results" &&
                item["result"]!.GetValue<string>() == "fallback" &&
                item["detail"]!["reason"]!.GetValue<string>().Contains("ownership", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            var ownershipRequest = Array.FindIndex(calls, call => call.Contains("actions/runs/123/jobs?filter=all", StringComparison.Ordinal));
            var combinedDownload = Array.FindIndex(calls, call => call.Contains("actions/artifacts/12/zip", StringComparison.Ordinal));
            Assert.True(ownershipRequest >= 0 && combinedDownload > ownershipRequest,
                "Historical producer ownership must be loaded before downloading combined results.");
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CombinedResultsPreferTheSpecificSplitProducerOverItsPassingBase()
    {
        var result = await RunCollectionAsync("combined-split-producer");

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal("complete", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Equal("77", Assert.Single(evidence["jobs"]!.AsArray())!["id"]!.GetValue<string>());
        var failure = Assert.Single(evidence["test_evidence"]!["failures"]!.AsArray())!;
        Assert.Equal("Suite.Case(value: a/b)", failure["name"]!.GetValue<string>());
        Assert.Equal("77", failure["job_id"]!.GetValue<string>());
        Assert.Equal("12", failure["sources"]![0]!["artifact_id"]!.GetValue<string>());
        Assert.Equal(["GET /repos/microsoft/aspire/actions/artifacts/12/zip"],
            CollectionRequests.Where(call => call.Contains("actions/artifacts/", StringComparison.Ordinal)));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CombinedCoverageOnlySkipsTheCoveredJobsLogArtifact()
    {
        var result = await RunCollectionAsync("combined-two-jobs");

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal("complete", evidence["test_evidence"]!["state"]!.GetValue<string>());
        var failures = evidence["test_evidence"]!["failures"]!.AsArray();
        Assert.Equal(3, failures.Count);
        Assert.Equal(2, failures.Count(failure => failure!["job_id"]!.GetValue<string>() == "77"));
        var other = Assert.Single(failures, failure => failure!["job_id"]!.GetValue<string>() == "79")!;
        Assert.Equal("Other.Failure", other["name"]!.GetValue<string>());
        Assert.Equal("11", other["sources"]![0]!["artifact_id"]!.GetValue<string>());
        Assert.Equal(
            ["GET /repos/microsoft/aspire/actions/artifacts/12/zip", "GET /repos/microsoft/aspire/actions/artifacts/11/zip"],
            CollectionRequests.Where(call => call.Contains("actions/artifacts/", StringComparison.Ordinal)));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CombinedAttemptDoesNotReduceTheTwentyJobArchiveAllowance()
    {
        var result = await RunCollectionAsync("combined-twenty-uncovered-jobs");

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Empty(evidence["test_evidence"]!["problems"]!.AsArray().Select(problem => problem!["message"]!.GetValue<string>()));
        Assert.Equal("complete", evidence["test_evidence"]!["state"]!.GetValue<string>());
        var failures = evidence["test_evidence"]!["failures"]!.AsArray().Select(failure => failure!["name"]!.GetValue<string>()).ToHashSet();
        Assert.All(Enumerable.Range(101, 20), id => Assert.Contains($"Extra{id}.Failure", failures));
        Assert.Equal(
            ["GET /repos/microsoft/aspire/actions/artifacts/12/zip", .. Enumerable.Range(101, 20).Select(id => $"GET /repos/microsoft/aspire/actions/artifacts/{id}/zip")],
            CollectionRequests.Where(call => call.Contains("actions/artifacts/", StringComparison.Ordinal)));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CombinedReportsSurviveJobFallbackDownloadFailure()
    {
        var result = await RunCollectionAsync("combined-fallback-download-failure");

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        var testEvidence = evidence["test_evidence"]!;
        Assert.Equal("unavailable", testEvidence["state"]!.GetValue<string>());
        var failure = Assert.Single(testEvidence["failures"]!.AsArray())!;
        Assert.Equal("Suite.Case(value: a/b)", failure["name"]!.GetValue<string>());
        var source = Assert.Single(failure["sources"]!.AsArray())!;
        Assert.Equal("12", source["artifact_id"]!.GetValue<string>());
        Assert.Equal("net10-execution", source["execution_id"]!.GetValue<string>());
        var problem = Assert.Single(testEvidence["problems"]!.AsArray())!;
        Assert.Equal("artifacts", problem["stage"]!.GetValue<string>());
        Assert.Contains("id=10", problem["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var calls = CollectionRequests.ToArray();
        var combinedDownload = Array.FindIndex(calls, call => call.Contains("actions/artifacts/12/zip", StringComparison.Ordinal));
        var fallbackDownload = Array.FindIndex(calls, call => call.Contains("actions/artifacts/10/zip", StringComparison.Ordinal));
        Assert.True(combinedDownload >= 0 && fallbackDownload > combinedDownload,
            "Job artifact fallback must follow combined result acquisition.");
    }

    [Theory]
    [InlineData("combined", "complete", false)]
    [InlineData("combined-custom-runner", "complete", false)]
    [InlineData("combined-missing-job", "complete", true)]
    [InlineData("combined-malformed", "complete", true)]
    [InlineData("combined-partial", "complete", false)]
    [InlineData("combined-upload-failure", "complete", false)]
    [InlineData("combined-stale", "complete", true)]
    [InlineData("combined-wrong-sha", "complete", true)]
    [InlineData("combined-wrong-run", "complete", true)]
    [InlineData("combined-ambiguous", "complete", true)]
    [InlineData("combined-invalid-zip", "complete", true)]
    [InlineData("combined-empty", "complete", true)]
    [InlineData("combined-source-stale", "unavailable", true)]
    [InlineData("combined-no-fallback", "unavailable", true)]
    [RequiresTools(["git"])]
    public async Task CollectionPrefersCombinedResultsAndFallsBackForUncoveredJobs(string scenario, string state, bool fallback)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal(state, evidence["test_evidence"]!["state"]!.GetValue<string>());
        if (state == "complete")
        {
            Assert.Empty(evidence["test_evidence"]!["problems"]!.AsArray());
        }
        var failures = evidence["test_evidence"]!["failures"]!.AsArray();
        Assert.All(failures, failure => Assert.Equal("77", failure!["job_id"]!.GetValue<string>()));
        if (scenario == "combined-source-stale")
        {
            Assert.Empty(failures);
        }
        else
        {
            Assert.Contains(failures, failure => failure!["name"]!.GetValue<string>() == "Suite.Case(value: a/b)");
        }
        if (scenario == "combined-custom-runner")
        {
            Assert.Equal("Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)",
                Assert.Single(evidence["jobs"]!.AsArray())!["name"]!.GetValue<string>());
        }
        if (scenario is "combined" or "combined-custom-runner" or "combined-partial" or "combined-upload-failure")
        {
            Assert.Equal(2, failures.Count);
            var sources = failures.Select(failure => Assert.Single(failure!["sources"]!.AsArray())!).ToArray();
            Assert.All(sources, source => Assert.Equal("12", source["artifact_id"]!.GetValue<string>()));
            Assert.Equal(["net10-execution", "net11-execution"],
                sources.Select(source => source["execution_id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        }
        if (scenario is "combined-malformed" or "combined-empty")
        {
            var net10 = Assert.Single(failures)!;
            Assert.Equal("Suite.Case(value: a/b)", net10["name"]!.GetValue<string>());
            var net10Sources = net10["sources"]!.AsArray();
            Assert.Equal(["10", "12"], net10Sources.Select(source => source!["artifact_id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
            Assert.All(net10Sources, source => Assert.Equal("net10-execution", source!["execution_id"]!.GetValue<string>()));
        }
        if (scenario == "combined-no-fallback")
        {
            var source = Assert.Single(Assert.Single(failures)!["sources"]!.AsArray())!;
            Assert.Equal("12", source["artifact_id"]!.GetValue<string>());
            Assert.Equal("net10-execution", source["execution_id"]!.GetValue<string>());
        }
        var calls = CollectionRequests;
        Assert.Equal(fallback && scenario is not "combined-no-fallback" and not "combined-source-stale", calls.Any(call => call.Contains("actions/artifacts/10/zip", StringComparison.Ordinal)));
        Assert.Equal(scenario is not ("combined-stale" or "combined-wrong-sha" or "combined-wrong-run" or "combined-ambiguous"),
            calls.Any(call => call.Contains("actions/artifacts/12/zip", StringComparison.Ordinal)));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CompletedJobsCannotClaimRunnerLossFromMatchingWorkflowAnnotations()
    {
        var result = await RunCollectionAsync("runner-confirmed-loss-completed-missing-artifact", useWorkflowAdapter: true);

        Assert.True(result.ExitCode == 0, result.Output);
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        var job = Assert.Single(evidence["jobs"]!.AsArray(), job => job!["id"]!.GetValue<string>() == "77")!;
        Assert.Null(job["runner_failure"]);
        Assert.Equal("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ConfirmedRunnerLossExplainsMissingRequiredTrxWithoutArtifactProblem()
    {
        var result = await RunCollectionAsync("runner-confirmed-loss-required-missing-artifact", useWorkflowAdapter: true);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=true", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        var job = Assert.Single(evidence["jobs"]!.AsArray(), job => job!["id"]!.GetValue<string>() == "77")!;
        Assert.Equal("The hosted runner lost communication with the server.", job["runner_failure"]!.GetValue<string>());
        var testEvidence = evidence["test_evidence"]!;
        Assert.Equal("complete", testEvidence["state"]!.GetValue<string>());
        Assert.Empty(testEvidence["problems"]!.AsArray());
        Assert.Equal("Other.Failure", Assert.Single(testEvidence["failures"]!.AsArray())!["name"]!.GetValue<string>());
        var diagnostics = JsonNode.Parse(await File.ReadAllTextAsync(DiagnosticSummary))!;
        var runnerLoss = Assert.Single(diagnostics["events"]!.AsArray(), item =>
            item!["action"]!.GetValue<string>() == "artifact-selection" &&
            item["result"]!.GetValue<string>() == "runner-loss")!;
        Assert.Equal("logs-Infrastructure-ubuntu-latest", runnerLoss["detail"]!["artifact"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("invalid-size")]
    [InlineData("ambiguous")]
    [InlineData("expired")]
    [InlineData("ambiguous-job")]
    [RequiresTools(["git"])]
    public async Task RunnerLossDoesNotExcuseAnExistingUnusableArtifact(string kind)
    {
        var result = await RunCollectionAsync("runner-confirmed-loss-" + kind, useWorkflowAdapter: true);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("analysis_ready=false", await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")));
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Equal("Other.Failure", Assert.Single(evidence["test_evidence"]!["failures"]!.AsArray())!["name"]!.GetValue<string>());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ConfirmedRunnerLossExplainsMissingResultsWithoutBlockingAnalysis()
    {
        var result = await RunCollectionAsync("runner-confirmed-loss", useWorkflowAdapter: true);

        Assert.True(result.ExitCode == 0, result.Output);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("analysis_ready=true", outputs);
        var json = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json"));
        var bundle = AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.EvidenceBundle>(json);
        Assert.Equal("The hosted runner lost communication with the server.", JsonNode.Parse(json)!["jobs"]![0]!["runner_failure"]!.GetValue<string>());
        var accepted = AnalyzeCiFailure.AnalysisValidator.Validate(
            bundle,
            AnalyzeCiFailureFixtures.CreateInfrastructureProposal(bundle),
            "microsoft/aspire");
        Assert.Equal(AnalyzeCiFailure.AnalysisVerdict.TransientInfrastructure, accepted.Report.Verdict);
        Assert.Empty(accepted.Report.Tests);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task MalformedJobRowsFailCollectionInsteadOfReportingNoWork()
    {
        var result = await RunCollectionAsync("malformed-job-rows");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("expected an object", result.Output, StringComparison.Ordinal);
        Assert.Contains("actions/runs/123/attempts/2/jobs", result.Output, StringComparison.Ordinal);
        var outcome = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.Equal("failed", outcome["status"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
    }
    [Theory]
    [InlineData("")]
    [InlineData("invalid/repository/name")]
    public void CollectorRejectsInvalidRepositoryDuringConstruction(string repository)
    {
        var paths = new AnalyzeCiFailure.EvidencePaths(EvidenceDirectory);
        using var scratch = new AnalyzeCiFailure.AnalysisScratchWorkspace();

        var error = Assert.Throws<AnalyzeCiFailure.ValidationException>(() =>
            new AnalyzeCiFailure.WorkflowRunEvidenceCollector(
                _workspace.Path,
                repository,
                scratch,
                new AnalyzeCiFailure.InvocationCapture(),
                new AnalyzeCiFailure.AspireCiWorkflowConventions(),
                commandEnvironment: null,
                CreateGitHubClient()));

        Assert.Equal("Invalid analysis repository", error.Message);
        Assert.False(Directory.Exists(paths.RootDirectory));
    }

    [Theory]
    [InlineData("valid", 0, true)]
    [InlineData("healthy", 0, false)]
    [InlineData("history-transport", 1, true)]
    [RequiresTools(["git"])]
    public async Task CollectionWritesSummaryIncludingProgressBeforeFailure(string scenario, int exitCode, bool hasFailures)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(exitCode == result.ExitCode, result.Output);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.Equal("123", summary["run_id"]!.GetValue<string>());
        Assert.Equal(2, summary["run_attempt"]!.GetValue<int>());
        Assert.Equal(hasFailures, summary["has_work"]!.GetValue<bool>());
        var pathOutputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "invocation-paths"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, pathOutputs);
        Assert.Contains(hasFailures ? "has_work=true" : "has_work=false", pathOutputs);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CollectionSkipsPullRequestRunsWhoseCommitAlreadyPassed()
    {
        var result = await RunCollectionAsync("commit-already-passed");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("::notice::Skipping analysis because commit failed-sha already passed CI in attempt 1 of run 123.", result.Output, StringComparison.Ordinal);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.False(summary["has_work"]!.GetValue<bool>());
        Assert.Equal("GET /repos/microsoft/aspire/actions/runs/123/attempts/1", CollectionRequests.Last());
    }

    [Fact]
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

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2", CollectionRequests);
    }

    [Theory]
    [InlineData("valid", 0, true)]
    [InlineData("healthy", 0, false)]
    [InlineData("history-transport", 1, true)]
    [RequiresTools(["git"])]
    public async Task CollectionWritesOutputsAtCompletionIncludingFailures(string scenario, int exitCode, bool hasWork)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "require-final-outputs"), "");

        var result = await RunCollectionAsync(scenario, useWorkflowAdapter: true);

        Assert.Equal(exitCode, result.ExitCode);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains($"has_work={hasWork.ToString().ToLowerInvariant()}", outputs);
        Assert.Contains("run_id=123", outputs);
        if (scenario == "history-transport")
        {
            Assert.Contains("Unable to load CI failure history", result.Output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("runner-missing-diagnostics")]
    [RequiresTools(["git"])]
    public async Task WorkflowAdapterPreservesLatestAttemptAndDegradedEvidencePaths(string scenario)
    {
        var result = await RunCollectionAsync(scenario, useWorkflowAdapter: true);

        Assert.True(result.ExitCode == 0, result.Output);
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
            Assert.Equal("unavailable", evidence["test_evidence"]!["state"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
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

        Assert.Equal(1, result.ExitCode);
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(EvidenceDirectory, "collection-outcome.json")))!;
        Assert.Null(summary["has_work"]);
        var pathOutputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, pathOutputs);
        Assert.All(pathOutputs, line => Assert.False(line.StartsWith("has_work=", StringComparison.Ordinal)));
    }

    [Fact]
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

    [Fact]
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

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--github-output must name a nonempty file path", result.Output, StringComparison.Ordinal);
        Assert.Empty(CollectionRequests);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task LocalCollectionDoesNotRequireWorkflowOutputFile()
    {
        var result = await RunCollectionAsync(environment: new Dictionary<string, string>
        {
            ["GITHUB_ACTIONS"] = "",
            ["GITHUB_OUTPUT"] = "",
        });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "workflow-output")));
    }

    [Fact]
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

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--github-output must name a file", result.Output, StringComparison.Ordinal);
        Assert.Empty(CollectionRequests);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("history-transport")]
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

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("workflow-output", result.Output, StringComparison.Ordinal);
        Assert.Empty(CollectionRequests);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("history-transport")]
    [RequiresTools(["git"])]
    public async Task CollectionReportsSummaryWriteFailureWithoutLosingCollectionError(string scenario)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "fail-outcome-write"), "");

        var result = await RunCollectionAsync(scenario);

        Assert.Equal(1, result.ExitCode);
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

    [Fact]
    [RequiresTools(["git"])]
    public async Task CollectionRejectsNewlinesBeforeWritingAnyOutputs()
    {
        var result = await RunCollectionAsync("newline-output", useWorkflowAdapter: true);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Invalid workflow output value", result.Output, StringComparison.Ordinal);
        var paths = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("evidence_dir=" + EvidenceDirectory, paths);
        Assert.All(paths, line => Assert.False(line.StartsWith("has_work=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("runner-failure")]
    [InlineData("runner-cancelled")]
    [InlineData("runner-fail-fast")]
    [InlineData("runner-cancelled-step")]
    [InlineData("runner-interrupted-with-failed-post")]
    [InlineData("runner-cancelled-test-with-failed-post")]
    [InlineData("runner-timed-out-test-with-failed-post")]
    [InlineData("runner-timed-out")]
    [InlineData("runner-missing-diagnostics")]
    [InlineData("runner-empty-artifact")]
    [InlineData("runner-download-failure")]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsRunnerFailuresWithoutFailedSteps(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.Equal(0, result.ExitCode);
        var data = EvidenceDirectory;
        var job = Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.Equal(77, job["id"]!.GetValue<int>());
        Assert.Equal(
            scenario switch
            {
                "runner-cancelled" or "runner-fail-fast" or "runner-cancelled-step" => "cancelled",
                "runner-timed-out" => "timed_out",
                _ => "failure",
            },
            job["conclusion"]!.GetValue<string>());
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.Equal("unavailable", state["state"]!.GetValue<string>());
        Assert.Empty(state["failures"]!.AsArray());
        Assert.True(File.Exists(Path.Combine(data, "analysis-summary.md")));
        var annotations = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/annotations-77.json")))!.AsArray();
        if (scenario == "runner-missing-diagnostics")
        {
            Assert.Empty(annotations);
            Assert.Contains("Unable to load job annotations", result.Output, StringComparison.Ordinal);
            Assert.Contains("Failed to fetch complete logs for job 77", await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/job-77.log")), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(
                scenario == "runner-fail-fast" ? "Cancelled after another matrix job failed" : "Runner lost communication",
                Assert.Single(annotations)!["message"]!.GetValue<string>());
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareSkipsHealthyJobsAndDependencyFailureWrappers()
    {
        var result = await RunCollectionAsync("healthy");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.False(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.False(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareIndependentlyExcludesFinalResultsAndDependencyFailureWrappers()
    {
        var result = await RunCollectionAsync("independent-wrappers");

        var jobs = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/failed-jobs.json")))!.AsArray();
        Assert.Equal([77], jobs.Select(job => job!["id"]!.GetValue<int>()));
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsNeverStartedCancelledBuildWithoutInventingTestEvidence()
    {
        var result = await RunCollectionAsync("cancelled-build");

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var job = Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.Equal("Build", job["name"]!.GetValue<string>());
        Assert.Equal("cancelled", job["conclusion"]!.GetValue<string>());
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.Equal("not-applicable", JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["failures"]!.AsArray());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareKeepsCompletedSuccessfulTestsDistinctFromInterruptedTestsWhenCleanupFails()
    {
        var result = await RunCollectionAsync("runner-successful-tests-with-failed-post");

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var job = Assert.Single(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray())!;
        Assert.Equal("failure", job["conclusion"]!.GetValue<string>());
        Assert.Equal("success", job["steps"]![1]!["conclusion"]!.GetValue<string>());
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.Equal("not-applicable", JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["state"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!["failures"]!.AsArray());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareCollectsPinnedAttemptPagedEvidenceAndExactProvenance()
    {
        var result = await RunCollectionAsync();

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!;
        var failures = bundle["test_evidence"]!["failures"]!.AsArray();
        var failure = Assert.Single(failures);
        Assert.Equal("Suite.Case(value: a/b)", failure!["name"]!.GetValue<string>());
        Assert.Equal("77", failure["job_id"]!.GetValue<string>());
        Assert.Equal("00001.trx", failure["sources"]![0]!["result_file"]!.GetValue<string>());
        Assert.Equal("trx", failure["sources"]![0]!["format"]!.GetValue<string>());
        Assert.Equal("stderr evidence", failure["diagnostics"]!["standard_error"]!.GetValue<string>());
        Assert.Equal(2, bundle["run"]!["attempt"]!.GetValue<int>());
        Assert.Equal("42", bundle["subject_pr"]!["number"]!.GetValue<string>());
        var jobs = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/failed-jobs.json")))!.AsArray();
        Assert.Equal(77, Assert.Single(jobs)!["id"]!.GetValue<int>());
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123/attempts/2/jobs?page=2", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/actions/artifacts/10/zip", CollectionRequests);
        Assert.Contains("GET /repos/microsoft/aspire/commits/failed-sha/pulls?per_page=100&page=2", CollectionRequests);
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        Assert.Contains("Error: token=[REDACTED]", await File.ReadAllTextAsync(Path.Combine(data, "diagnostics/job-77.log")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-run", "requested run")]
    [InlineData("wrong-attempt", "requested attempt")]
    [InlineData("history-transport", "Unable to load CI failure history")]
    [RequiresTools(["git"])]
    public async Task PrepareSurfacesRunIdentityAndHistoryTransportFailures(string scenario, string error)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(error, result.Output, StringComparison.Ordinal);
        if (scenario == "history-transport")
        {
            Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")))!["has_work"]!.GetValue<bool>());
        }
    }

    [Theory]
    [InlineData("wrong-artifact-run")]
    [InlineData("wrong-artifact-sha")]
    [InlineData("missing-artifact")]
    [InlineData("duplicate-artifact")]
    [InlineData("unsafe-archive")]
    [InlineData("encrypted-archive")]
    [InlineData("zip64-archive")]
    [InlineData("wrong-entry-count")]
    [InlineData("wrong-crc")]
    [InlineData("malformed-trx")]
    [InlineData("missing-trx")]
    [InlineData("malformed-mocha")]
    [RequiresTools(["git"])]
    public async Task PrepareRetainsUnavailableStateForWrongMissingOrMalformedRequiredEvidence(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.Equal(0, result.ExitCode);
        var data = EvidenceDirectory;
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.Equal("unavailable", state["state"]!.GetValue<string>());
        Assert.Empty(state["failures"]!.AsArray());
        Assert.True(File.Exists(Path.Combine(data, "analysis-summary.md")));
    }

    [Theory]
    [InlineData("optional-empty-mocha")]
    [InlineData("optional-missing-mocha")]
    [RequiresTools(["git"])]
    public async Task PrepareKeepsOptionalEmptyExtensionEvidenceAtJobLevel(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!["test_evidence"]!;
        Assert.Equal(scenario == "optional-missing-mocha" ? "not-applicable" : "complete", state["state"]!.GetValue<string>());
        if (scenario == "optional-empty-mocha")
        {
            Assert.Empty(state["failures"]!.AsArray());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("not-a-run")]
    [InlineData("9223372036854775808")]
    [RequiresTools(["git"])]
    public async Task PrepareRejectsInvalidRunIdentifierBeforeAnyGitHubCalls(string runId)
    {
        var result = await RunCollectionAsync("manual", runId: runId);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("canonical positive 64-bit decimal text", result.Output, StringComparison.Ordinal);
        Assert.Empty(CollectionRequests);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareParsesExplicitRunIdentifiersAndAttemptsOnce()
    {
        var result = await RunCollectionAsync(runId: "123", runAttempt: "02");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains(
            "GET /repos/microsoft/aspire/actions/runs/123/attempts/2",
            CollectionRequests);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("manual")]
    [RequiresTools(["git"])]
    public async Task PrepareCollectsMainComparisonAndManualLatestAttempt(string scenario)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "evidence.json")))!;
        Assert.Equal(2, bundle["run"]!["attempt"]!.GetValue<int>());
        if (scenario == "main")
        {
            Assert.Equal("main", bundle["run"]!["scope"]!.GetValue<string>());
            Assert.Null(bundle["subject_pr"]);
            var history = bundle["main_context"]!["candidate_history"]!;
            Assert.Equal("available", history["state"]!.GetValue<string>());
            Assert.Equal("41", Assert.Single(history["candidates"]!.AsArray())!["pull_request"]!["number"]!.GetValue<string>());
        }
        else
        {
            Assert.Contains("GET /repos/microsoft/aspire/actions/runs/123", CollectionRequests);
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PreparePreservesPartialLogAndSafeDownloadFailureAsEvidence()
    {
        var result = await RunCollectionAsync("failed-logs");

        Assert.True(result.ExitCode == 0, result.Output);
        var log = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "diagnostics/job-77.log"));
        Assert.Equal(
            "Error: token=[REDACTED]\n\nFailed to fetch complete logs for job 77.\n" +
            "GET /repos/microsoft/aspire/actions/jobs/77/logs: response body could not be read completely.",
            log.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("fork", "42")]
    [InlineData("fork-wrong-sha", "")]
    [InlineData("ambiguous", "")]
    [RequiresTools(["git"])]
    public async Task PrepareUsesExactForkHeadAndNeverGuessesAmbiguousSubject(string scenario, string expected)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.True(result.ExitCode == 0, result.Output);
        var bundle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "evidence.json")))!;
        Assert.Equal(expected, bundle["subject_pr"]?["number"]?.GetValue<string>() ?? "");
        if (scenario.StartsWith("fork", StringComparison.Ordinal))
        {
            Assert.Contains("GET /repos/microsoft/aspire/pulls?state=all&per_page=100&head=fork-owner%3Afeature", CollectionRequests);
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PrepareReadsCompleteStoredCausesFromMemoryRemote()
    {
        var result = await RunCollectionAsync("stored-history");

        Assert.True(result.ExitCode == 0, result.Output);
        var data = EvidenceDirectory;
        var index = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "history/cause-index.json")))!.AsArray();
        Assert.Equal(2, index.Count);
        Assert.Equal(
            """{"id":"keyless-infra","type":"infra-failure","error_pattern":"HTTP 504","occurrences":[{"run_id":11}]}""",
            await File.ReadAllTextAsync(Path.Combine(data, "history/causes", "keyless-infra.json")));
        Assert.Equal(
            """{"id":"opaque-test","type":"flaky-test","test_name":"Opaque/A/B","occurrences":[{"run_id":12}]}""",
            await File.ReadAllTextAsync(Path.Combine(data, "history/causes", "opaque-test.json")));
    }
}
