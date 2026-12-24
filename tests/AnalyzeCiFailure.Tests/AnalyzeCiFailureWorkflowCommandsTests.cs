// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using AnalyzeCiFailure;
using Aspire.TestUtilities;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks Actions output protocol, completion policy and limited-evidence finalization.</summary>
public sealed partial class AnalyzeCiFailureWorkflowCommandsTests(ITestOutputHelper output) : AnalyzeCiFailureScenario(output)
{
    [Theory]
    [InlineData("complete", 0, 1, 0)]
    [InlineData("continue", 0, 2, 1)]
    [InlineData("pending", 1, 12, 11)]
    [InlineData("fail", 2, 1, 0)]
    [InlineData("fail-after-pending", 2, 2, 1)]
    [RequiresTools(["bash"])]
    public async Task PublicationBatchRunnerPacesPendingWorkAndFailsAtItsBudget(string scenario, int exitCode, int publications, int sleeps)
    {
        var bin = Directory.CreateDirectory(Path.Combine(_workspace.Path, "batch-bin")).FullName;
        var publishLog = Path.Combine(_workspace.Path, "publish.log");
        var sleepLog = Path.Combine(_workspace.Path, "sleep.log");
        await File.WriteAllTextAsync(publishLog, "");
        await File.WriteAllTextAsync(sleepLog, "");
        foreach (var command in new[] { "dotnet", "sleep" })
        {
            var path = Path.Combine(bin, command);
            await File.WriteAllTextAsync(path, command == "sleep" ? """
                #!/usr/bin/env bash
                printf '%s\n' "$1" >> "$SLEEP_LOG"
                """ : """
                #!/usr/bin/env bash
                printf 'publish\n' >> "$PUBLISH_LOG"
                if [ "$SCENARIO" = complete ] || { [ "$SCENARIO" = continue ] && [ -s "$SLEEP_LOG" ]; }; then exit 0; fi
                if [ "$SCENARIO" = fail ] || { [ "$SCENARIO" = fail-after-pending ] && [ -s "$SLEEP_LOG" ]; }; then exit 2; fi
                exit 3
                """);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var result = await RunProcessAsync(
            "bash", [Path.Combine(RepoRoot.Path, ".github/workflows/analyze-ci-failure-publish.sh"), "--repo", "microsoft/aspire"],
            new Dictionary<string, string>
            {
                ["PATH"] = $"{bin}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
                ["SCENARIO"] = scenario, ["PUBLISH_LOG"] = publishLog, ["SLEEP_LOG"] = sleepLog,
            });

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(publications, (await File.ReadAllLinesAsync(publishLog)).Length);
        Assert.Equal(Enumerable.Repeat("300", sleeps), await File.ReadAllLinesAsync(sleepLog));
        if (scenario == "pending")
        {
            Assert.Contains("pending state is durable", result.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task UnavailableSourceResultsProduceLimitedReportInsteadOfRequestingAgentDiagnosis()
    {
        var summary = Path.Combine(_workspace.Path, "step-summary");
        var result = await RunCollectionAsync(
            "runner-missing-diagnostics",
            new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = summary },
            useWorkflowAdapter: true);

        Assert.Equal(0, result.ExitCode);
        var outputs = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output"));
        Assert.Contains("analysis_ready=false", outputs);
        Assert.Contains("collection_status=degraded", outputs);
        Assert.Contains("has_work=true", outputs);
        var report = await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "limited-analysis.md"));
        Assert.Equal(report, await File.ReadAllTextAsync(summary));
        await Verifier.Verify(report, "md").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task LimitedReportWriteFailureDoesNotBecomeSuccessfulCollection()
    {
        var summary = Directory.CreateDirectory(Path.Combine(_workspace.Path, "step-summary")).FullName;
        var result = await RunCollectionAsync(
            "runner-missing-diagnostics",
            new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = summary },
            useWorkflowAdapter: true);

        Assert.Equal(1, result.ExitCode);
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(EvidenceDirectory, "collection-outcome.json")));
        Assert.Equal("failed", outcome.Status);
    }

    [Fact]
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
        Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
    }

    [Fact]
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

        Assert.Equal(1, exitCode);
        Assert.False(File.Exists(output));
        var failed = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(paths.Outcome));
        Assert.Equal("failed", failed.Status);
        Assert.True(failed.HasRelevantFailures);
        Assert.Contains(failed.Problems, problem => problem.Stage == "workflow-output");
        var recovery = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(
            invocation.RecoveryDirectory("collection"),
            "collection-outcome.json")));
        Assert.Equal("failed", recovery.Status);
        Assert.True(recovery.HasRelevantFailures);
    }

    [Fact]
    public async Task CSharpOutputWriterValidatesWholeBatchBeforeAppending()
    {
        var output = Path.Combine(_workspace.Path, "workflow-output");
        await File.WriteAllTextAsync(output, "previous=value\n");
        var outcome = new AnalysisProgress
        {
            HasRelevantFailures = true, RunId = 123, RunAttempt = 1, HeadSha = "valid",
            RunUrl = "https://github.com/microsoft/aspire/actions/runs/123\ninjected=true",
        }.CreateOutcome("failed");

        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            GitHubActionsIntegration.WriteOutputsAsync(output, outcome, CancellationToken.None));

        Assert.Contains("run_url", error.Message, StringComparison.Ordinal);
        Assert.Equal("previous=value\n", await File.ReadAllTextAsync(output));
    }

    [Theory]
    [InlineData("true", "success", "ready", "success", null, true)]
    [InlineData("true", "success", "failed", "cancelled", null, true)]
    [InlineData("true", "success", "failed", "failure", null, true)]
    [InlineData("true", "skipped", "degraded", "success", null, true)]
    [InlineData("true", "failure", "degraded", "success", null, true)]
    [InlineData("true", "skipped", "degraded", "failure", null, false)]
    [InlineData("true", "skipped", "degraded", "cancelled", null, false)]
    [InlineData("true", "skipped", "degraded", "skipped", null, false)]
    [InlineData("true", "skipped", "ready", "success", null, false)]
    [InlineData("true", "skipped", "failed", "success", null, false)]
    [InlineData("true", "failure", null, null, null, false)]
    [InlineData("true", "skipped", null, null, null, false)]
    [InlineData("true", "cancelled", null, null, null, false)]
    [InlineData("true", "", null, null, null, false)]
    [InlineData("true", "failure", "ready", "success", "success", true)]
    [InlineData("true", "skipped", "ready", "success", "success", true)]
    [InlineData("true", "failure", "ready", "success", "failure", false)]
    [InlineData("true", "failure", "ready", "success", "skipped", false)]
    [InlineData("true", "failure", "ready", "success", "cancelled", false)]
    [InlineData("false", "failure", "failed", "failure", null, true)]
    [InlineData(null, "failure", "failed", "failure", null, true)]
    [InlineData("", "failure", "failed", "failure", null, true)]
    [InlineData("invalid", "success", "degraded", "success", null, false)]
    public void CompletionPolicyRequiresAnAcceptedTerminalOutcome(
        string? hasWork, string publication, string? status, string? collection, string? fallback, bool accepted)
    {
        if (accepted)
        {
            GitHubActionsIntegration.EnsureExpectedCompletion(hasWork, publication, status, collection, fallback, sourceEvent: null);
            return;
        }

        var exception = Assert.Throws<ValidationException>(() =>
            GitHubActionsIntegration.EnsureExpectedCompletion(hasWork, publication, status, collection, fallback, sourceEvent: null));
        Assert.StartsWith(hasWork == "invalid" ? "HAS_WORK must be" : "CI failure analysis did not reach an accepted terminal outcome", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("check-completion", "pull_request", "ready", "success", "success", 0, "the pull-request fallback handled the failed run instead.")]
    [InlineData("check-completion", "pull_request", "degraded", "success", "skipped", 0, "Collection completed with a limited-evidence report")]
    [InlineData("check-completion", "push", "degraded", "success", "skipped", 1, "CI failure analysis did not reach an accepted terminal outcome")]
    [InlineData("require-publication", "", "degraded", "failure", "cancelled", 1,
        "collection status: degraded; collection result: failure; publication result: skipped; pull-request fallback outcome: cancelled")]
    public async Task CompletionCommandBindsWorkflowInputsAndReportsOutcome(
        string command, string sourceEvent, string status, string collection, string fallback, int exitCode, string diagnostic)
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
                ["SOURCE_EVENT"] = sourceEvent,
            });

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Contains(diagnostic, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ManualDispatchForScheduledRunFailsCompletionWhenEvidenceIsUnavailable()
    {
        var collected = await RunCollectionAsync("outerloop-manual-missing-artifact", useWorkflowAdapter: true);
        Assert.True(collected.ExitCode == 0, collected.Output);
        var outputs = (await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "workflow-output")))
            .Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

        var result = await RunCommandAsync(["workflow", "check-completion"], new Dictionary<string, string>
        {
            ["HAS_WORK"] = outputs["has_work"],
            ["COLLECTION_STATUS"] = outputs["collection_status"],
            ["SOURCE_EVENT"] = outputs["source_event"],
            ["COLLECTION_RESULT"] = "success",
            ["PUBLICATION_RESULT"] = "skipped",
            ["FALLBACK_OUTCOME"] = "skipped",
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("CI failure analysis did not reach an accepted terminal outcome", result.Output, StringComparison.Ordinal);
    }

    [Fact]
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

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Required argument missing for option: '--github-output'", result.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [Fact]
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

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Option '--run-id' is required", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "workflow-output")));
    }
}
