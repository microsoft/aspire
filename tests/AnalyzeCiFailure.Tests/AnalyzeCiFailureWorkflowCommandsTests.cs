// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Checks Actions output protocol, completion policy and limited-evidence finalization.</summary>
[TestClass, UsesVerify]
public sealed partial class AnalyzeCiFailureWorkflowCommandsTests(TestContext output) : AnalyzeCiFailureScenario(output)
{
    [TestMethod]
    [RequiresTools(["git"])]
    public async Task UnavailableSourceResultsProduceLimitedReportInsteadOfRequestingAgentDiagnosis()
    {
        var summary = Path.Combine(_workspace.Path, "step-summary");
        var result = await RunCollectionAsync(
            "runner-missing-diagnostics",
            new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = summary },
            useWorkflowAdapter: true);

        Assert.AreEqual(0, result.ExitCode);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("analysis_ready=false", outputs);
        Assert.Contains("collection_status=degraded", outputs);
        Assert.Contains("has_work=true", outputs);
        var report = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "limited-analysis.md"));
        Assert.AreEqual(report, await File.ReadAllTextAsync(summary));
        await Verifier.Verify(report, "md").UseDirectory("Snapshots");
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task LimitedReportWriteFailureDoesNotBecomeSuccessfulCollection()
    {
        var summary = Directory.CreateDirectory(Path.Combine(_workspace.Path, "step-summary")).FullName;
        var result = await RunCollectionAsync(
            "runner-missing-diagnostics",
            new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = summary },
            useWorkflowAdapter: true);

        Assert.AreEqual(1, result.ExitCode);
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")));
        Assert.AreEqual("failed", outcome.Status);
    }

    [TestMethod]
    public async Task CSharpOutputWriterEmitsExactUtf8WithoutBomOrPlatformNewlines()
    {
        var path = Path.Combine(_workspace.Path, "workflow-output");
        var outcome = new AnalysisProgress
        {
            RunId = 9007199254740993, RunAttempt = 2, HeadSha = "sha-\u03BB",
            RunUrl = "https://github.com/microsoft/aspire/actions/runs/9007199254740993",
            RunScope = RunScope.PullRequest, SubjectPrNumber = 9007199254740995, HasRelevantFailures = true,
        }.CreateOutcome("ready");

        await GitHubActionsIntegration.WriteOutputsAsync(path, outcome, CancellationToken.None);

        var expected = "run_id=9007199254740993\nrun_attempt=2\nhead_sha=sha-\u03BB\n" +
            "run_url=https://github.com/microsoft/aspire/actions/runs/9007199254740993\n" +
            "run_scope=pull-request\npr_numbers=9007199254740995\nhas_work=true\nanalysis_ready=true\ncollection_status=ready\n";
        Assert.AreSequenceEqual(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public async Task CSharpPreparationCancellationAfterCollectionFailsWithoutOutput()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        var paths = invocation.Evidence;
        Directory.CreateDirectory(paths.RootDirectory);
        var progress = invocation.Progress;
        progress.HasRelevantFailures = true;
        progress.RunId = 123;
        progress.RunAttempt = 1;
        var outcome = progress.CreateOutcome("ready");
        await File.WriteAllTextAsync(paths.Outcome, TransientJson.Write(outcome));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var output = Path.Combine(_workspace.Path, "workflow-output");

        var exitCode = await EvidencePreparation.CompleteCollectionAsync(invocation, outcome, output, cancellation.Token);

        Assert.AreEqual(1, exitCode);
        Assert.IsFalse(File.Exists(output));
        var failed = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(paths.Outcome));
        Assert.AreEqual("failed", failed.Status);
        Assert.IsTrue(failed.HasRelevantFailures);
        Assert.Contains(problem => problem.Stage == "workflow-output", failed.Problems);
        var recovery = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(
            invocation.RecoveryDirectory("collection"),
            "collection-outcome.json")));
        Assert.AreEqual("failed", recovery.Status);
        Assert.IsTrue(recovery.HasRelevantFailures);
    }

    [TestMethod]
    public async Task CSharpOutputWriterValidatesWholeBatchBeforeAppending()
    {
        var output = Path.Combine(_workspace.Path, "workflow-output");
        await File.WriteAllTextAsync(output, "previous=value\n");
        var outcome = new AnalysisProgress
        {
            HasRelevantFailures = true, RunId = 123, RunAttempt = 1, HeadSha = "valid",
            RunUrl = "https://github.com/microsoft/aspire/actions/runs/123\ninjected=true",
        }.CreateOutcome("failed");

        var error = await Assert.ThrowsExactlyAsync<ValidationException>(() =>
            GitHubActionsIntegration.WriteOutputsAsync(output, outcome, CancellationToken.None));

        Assert.Contains("run_url", error.Message, StringComparison.Ordinal);
        Assert.AreEqual("previous=value\n", await File.ReadAllTextAsync(output));
    }

    [TestMethod]
    [DataRow("true", "success", "ready", "success", null, true)]
    [DataRow("true", "success", "failed", "cancelled", null, true)]
    [DataRow("true", "success", "failed", "failure", null, true)]
    [DataRow("true", "skipped", "degraded", "success", null, true)]
    [DataRow("true", "failure", "degraded", "success", null, true)]
    [DataRow("true", "skipped", "degraded", "failure", null, false)]
    [DataRow("true", "skipped", "degraded", "cancelled", null, false)]
    [DataRow("true", "skipped", "degraded", "skipped", null, false)]
    [DataRow("true", "skipped", "ready", "success", null, false)]
    [DataRow("true", "skipped", "failed", "success", null, false)]
    [DataRow("true", "failure", null, null, null, false)]
    [DataRow("true", "skipped", null, null, null, false)]
    [DataRow("true", "cancelled", null, null, null, false)]
    [DataRow("true", "", null, null, null, false)]
    [DataRow("true", "failure", "ready", "success", "success", true)]
    [DataRow("true", "skipped", "ready", "success", "success", true)]
    [DataRow("true", "failure", "ready", "success", "failure", false)]
    [DataRow("true", "failure", "ready", "success", "skipped", false)]
    [DataRow("true", "failure", "ready", "success", "cancelled", false)]
    [DataRow("false", "failure", "failed", "failure", null, true)]
    [DataRow(null, "failure", "failed", "failure", null, true)]
    [DataRow("", "failure", "failed", "failure", null, true)]
    [DataRow("invalid", "success", "degraded", "success", null, false)]
    public void CompletionPolicyRequiresAnAcceptedTerminalOutcome(
        string? hasWork, string publication, string? status, string? collection, string? fallback, bool accepted)
    {
        if (accepted)
        {
            GitHubActionsIntegration.EnsureExpectedCompletion(hasWork, publication, status, collection, fallback);
            return;
        }

        var exception = Assert.ThrowsExactly<ValidationException>(() =>
            GitHubActionsIntegration.EnsureExpectedCompletion(hasWork, publication, status, collection, fallback));
        Assert.StartsWith(hasWork == "invalid" ? "HAS_WORK must be" : "CI failure analysis did not reach an accepted terminal outcome", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("check-completion", "ready", "success", "success", 0, "the pull-request fallback handled the failed run instead.")]
    [DataRow("check-completion", "degraded", "success", "skipped", 0, "Collection completed with a limited-evidence report")]
    [DataRow("require-publication", "degraded", "failure", "cancelled", 1,
        "collection status: degraded; collection result: failure; publication result: skipped; pull-request fallback outcome: cancelled")]
    public async Task CompletionCommandBindsWorkflowInputsAndReportsOutcome(
        string command, string status, string collection, string fallback, int exitCode, string diagnostic)
    {
        var result = await RunCommandProcessAsync(
            ["workflow", command],
            new Dictionary<string, string>
            {
                ["HAS_WORK"] = "true",
                ["PUBLICATION_RESULT"] = "skipped",
                ["COLLECTION_STATUS"] = status,
                ["COLLECTION_RESULT"] = collection,
                ["FALLBACK_OUTCOME"] = fallback,
            });

        Assert.AreEqual(exitCode, result.ExitCode);
        Assert.Contains(diagnostic, result.Output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task CollectionRejectsValuelessOutputBeforeAcquisition()
    {
        var result = await RunCommandAsync(
            ["collect", "--repo", "microsoft/aspire", "--run-id", "123", "--working-dir", _workspace.Path, "--github-output"],
            new Dictionary<string, string>
            {
                ["GITHUB_OUTPUT"] = "",
                ["EVENT_NAME"] = "workflow_run",
                ["WORKFLOW_RUN_ID"] = "123",
                ["WORKFLOW_RUN_ATTEMPT"] = "1",
            });

        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("Required argument missing for option: '--github-output'", result.Output, StringComparison.Ordinal);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [TestMethod]
    public async Task CollectionRequiresExplicitRunDespiteAmbientWorkflowInputs()
    {
        var result = await RunCommandAsync(
            ["collect", "--repo", "microsoft/aspire", "--working-dir", _workspace.Path],
            new Dictionary<string, string>
            {
                ["GITHUB_OUTPUT"] = Path.Combine(_workspace.Path, "workflow-output"),
                ["EVENT_NAME"] = "push",
                ["WORKFLOW_RUN_ID"] = "123",
                ["WORKFLOW_RUN_ATTEMPT"] = "1",
            });

        Assert.AreEqual(2, result.ExitCode);
        Assert.Contains("Option '--run-id' is required", result.Output, StringComparison.Ordinal);
        Assert.IsFalse(File.Exists(Path.Combine(_workspace.Path, "workflow-output")));
    }
}
