// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Verifies bounded diagnostics, progress events and preserved publication receipts.</summary>
[TestClass]
public sealed partial class AnalyzeCiFailureDiagnosticsTests(TestContext output) : AnalyzeCiFailureScenario(output)
{
    [TestMethod]
    public async Task FailedLogAcquisitionSurvivesFocusingAndCreatesOptionalProblem()
    {
        var result = await RunCollectionAsync("failed-noisy-logs", useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains("Unable to fetch complete logs for job 77", result.Output, StringComparison.Ordinal);
        var outcome = TransientJson.Read<AnalysisOutcome>(File.ReadAllText(Path.Combine(EvidenceDirectory, "collection-outcome.json")));
        Assert.AreEqual("ready", outcome.Status);
        Assert.Contains(
            problem => problem.Stage == "logs" &&
            problem.Message.Contains("GET /repos/microsoft/aspire/actions/jobs/77/logs: response body could not be read completely.", StringComparison.Ordinal),
            outcome.Problems);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        var log = Assert.ContainsSingle(item => item!["action"]!.GetValue<string>() == "job-log", summary["events"]!.AsArray())!;
        Assert.AreEqual("partial", log["result"]!.GetValue<string>());
        Assert.AreEqual(300, log["detail"]!["source_lines"]!.GetValue<int>());
        Assert.AreEqual(150, log["detail"]!["retained_lines"]!.GetValue<int>());
        Assert.IsTrue(log["detail"]!["truncated"]!.GetValue<bool>());
        Assert.IsTrue(File.Exists(Path.Combine(RecoveryDirectory("collection"), "manifest.json")));
        Assert.Contains("response body could not be read completely", File.ReadAllText(Path.Combine(EvidenceDirectory, "diagnostics", "job-77.log")), StringComparison.Ordinal);
        Assert.IsFalse(File.ReadAllText(DiagnosticSummary).Contains("collector-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NoWorkSummaryExplainsJobSelectionWithoutAuthorizingPublication()
    {
        var result = await RunCollectionAsync("healthy", useWorkflowAdapter: true);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.AreEqual("no-work", summary["status"]!.GetValue<string>());
        var jobs = Assert.ContainsSingle(item => item!["action"]!.GetValue<string>() == "jobs", summary["events"]!.AsArray())!;
        Assert.AreEqual("no-actionable-jobs", jobs["result"]!.GetValue<string>());
        Assert.AreEqual(0, jobs["detail"]!["actionable"]!.GetValue<int>());
        Assert.IsTrue(jobs["detail"]!["total"]!.GetValue<int>() > 0);
        Assert.IsFalse(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        Assert.Contains(
            "diagnostics_dir=" + Path.GetDirectoryName(DiagnosticSummary),
            File.ReadAllLines(Path.Combine(_workspace.Path, "workflow-output")));
    }

    [TestMethod]
    [DataRow("ambiguous", "ambiguous")]
    [DataRow("fork-wrong-sha", "head-sha-mismatch")]
    public async Task SubjectPrResolutionReasonSurvivesReadyCollection(string scenario, string reason)
    {
        var result = await RunCollectionAsync(scenario);

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.Contains(
            item => item!["action"]!.GetValue<string>() == "subject-pr" && item["result"]!.GetValue<string>() == reason,
            summary["events"]!.AsArray());
    }

    [TestMethod]
    [RequiresTools(["git"])]
    public async Task PartialPublicationRetainsConfirmedIssueUrlAfterDefaultScratchDisposal()
    {
        await WriteLaterIssueFailureFixtureAsync();
        await InitializePublicationRemoteAsync(history: null);
        await PrepareFreshPublicationCheckoutAsync();
        AnalyzeCiFailureFixtures.Write(_workspace.Path);
        var result = await RunCommandAsync(
            ["publish", "--repo", "microsoft/aspire", "--evidence-dir", EvidenceDirectory,
            "--analysis-dir", Path.Combine(_workspace.Path, "ci-analysis-output")],
            createGitHubClient: () => CreatePublicationGitHubClient());

        Assert.AreEqual(1, result.ExitCode);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.AreEqual("failed", summary["status"]!.GetValue<string>());
        Assert.Contains(
            receipt =>
            receipt!["action"]!.GetValue<string>() == "issue-create" && receipt["result"]!.GetValue<string>() == "confirmed" &&
            receipt["detail"]!["url"]!.GetValue<string>() == "https://github.com/microsoft/aspire/issues/77",
            summary["receipts"]!.AsArray());
        Assert.Contains(
            receipt =>
            receipt!["action"]!.GetValue<string>() == "issue-create" && receipt["result"]!.GetValue<string>() == "unknown",
            summary["receipts"]!.AsArray());
        var recovery = JsonNode.Parse(File.ReadAllText(Path.Combine(RecoveryDirectory("publication"), "manifest.json")))!;
        Assert.Contains(
            receipt =>
            receipt!["action"]!.GetValue<string>() == "issue-create" && receipt["detail"]!["url"]?.GetValue<string>() ==
                "https://github.com/microsoft/aspire/issues/77",
            recovery["receipts"]!.AsArray());
        Assert.IsFalse(Directory.Exists(Path.Combine(_invocationDirectory!, "scratch")), result.Output);
    }

    [TestMethod]
    public async Task RecoveryFailureUpdatesFinalOutcomeAndDiagnosticSummary()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        Directory.CreateDirectory(Path.Combine(invocation.RootDirectory, "recovery"));
        await File.WriteAllTextAsync(invocation.RecoveryDirectory("collection"), "not a directory");

        await Assert.ThrowsExactlyAsync<ValidationException>(() => AnalyzeCiFailure.EvidencePreparation.CollectEvidenceAndPrepareAnalysisAsync(
            _workspace.Path,
            "microsoft/aspire",
            invocation,
            "invalid",
            "2",
            CreateGitHubClient(),
            CancellationToken.None));

        var outcome = TransientJson.Read<AnalysisOutcome>(File.ReadAllText(invocation.Evidence.Outcome));
        Assert.Contains(problem => problem.Stage == "recovery", outcome.Problems);
        AssertEx.All(outcome.Problems, problem => Assert.AreNotEqual("cleanup", problem.Stage));
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(invocation.RootDirectory, "diagnostics", "summary.json")))!;
        Assert.AreEqual("failed", summary["status"]!.GetValue<string>());
        Assert.Contains(problem => problem!["stage"]!.GetValue<string>() == "recovery", summary["outcome"]!["problems"]!.AsArray());
    }

    [TestMethod]
    public async Task InvalidReplayRetainsExceptionRecoveryWithoutChangingInput()
    {
        var input = Directory.CreateDirectory(Path.Combine(_workspace.Path, "invalid-replay")).FullName;
        await File.WriteAllTextAsync(Path.Combine(input, "evidence.json"), "{}");
        var result = await RunCommandAsync(["replay", "--evidence-dir", input]);

        Assert.AreEqual(1, result.ExitCode);
        Assert.AreEqual("{}", File.ReadAllText(Path.Combine(input, "evidence.json")));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RecoveryDirectory("replay"), "manifest.json")))!;
        Assert.IsNotNull(manifest["exception"]!["type"]);
        Assert.AreEqual("failed", JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task MalformedRetryPatternsWarnWithoutBlockingUsableEvidence()
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "eng"));
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "eng", "test-retry-patterns.json"), "not JSON");

        var result = await RunCollectionAsync();

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        Assert.Contains("Unable to parse retry patterns", result.Output, StringComparison.Ordinal);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.Contains(problem => problem!["stage"]!.GetValue<string>() == "retry-patterns", summary["outcome"]!["problems"]!.AsArray());
    }

    [TestMethod]
    public async Task SuccessfulPublicationRetainsReceiptsAndStageDurations()
    {
        await WriteGroupedFixtureAsync();

        var result = await RunSuccessfulGroupedPublicationAsync();

        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.AreEqual("published", summary["status"]!.GetValue<string>());
        Assert.Contains(
            receipt =>
            receipt!["action"]!.GetValue<string>() == "history-push" && receipt["result"]!.GetValue<string>() == "confirmed" &&
            receipt["detail"]!["commit"]!.GetValue<string>().Length == 40,
            summary["receipts"]!.AsArray());
        AssertEx.All(
            summary["events"]!.AsArray().Where(item => item!["action"]!.GetValue<string>() == "stage"),
            item => Assert.IsTrue(item!["detail"]!["duration_ms"]!.GetValue<long>() >= 0));
    }

    [TestMethod]
    public async Task DiagnosticSummaryLimitsRemainValidJsonAndPreserveReceiptPriority()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        for (var i = 0; i < 1100; i++)
        {
            invocation.Progress.Diagnostics.Record("selection", "matched", new { name = new string('x', count: 5000), secret = "token=private-value" });
        }
        invocation.Progress.Diagnostics.Receipt("issue-create", "confirmed", new { url = "https://github.com/microsoft/aspire/issues/77" });

        await invocation.WriteDiagnosticsAsync("ready");

        var text = File.ReadAllText(Path.Combine(invocation.DiagnosticsDirectory, "summary.json"));
        var summary = JsonNode.Parse(text)!;
        Assert.AreEqual(1024, summary["events"]!.AsArray().Count);
        Assert.IsTrue(summary["omitted_entries"]!.GetValue<int>() >= 76);
        Assert.AreEqual("confirmed", Assert.ContainsSingle(summary["receipts"]!.AsArray())!["result"]!.GetValue<string>());
        Assert.IsFalse(text.Contains("private-value", StringComparison.Ordinal));
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(text) <= AnalysisDiagnostics.MaximumFileBytes);
    }

    [TestMethod]
    public async Task DiagnosticSummaryByteBudgetIncludesUnicodeProblems()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        var message = string.Concat(Enumerable.Repeat("\U00010400", count: 500));
        for (var i = 0; i < 1024; i++)
        {
            invocation.Progress.RecordProblem(AnalysisProblemCategory.OptionalContext, "logs", message);
        }
        invocation.Progress.Diagnostics.Receipt("issue-create", "confirmed", new { url = "https://github.com/microsoft/aspire/issues/77" });

        await invocation.WriteDiagnosticsAsync("ready");

        var text = File.ReadAllText(Path.Combine(invocation.DiagnosticsDirectory, "summary.json"));
        var summary = JsonNode.Parse(text)!;
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(text) <= AnalysisDiagnostics.MaximumFileBytes);
        Assert.IsTrue(summary["omitted_problems"]!.GetValue<int>() > 0);
        Assert.ContainsSingle(summary["receipts"]!.AsArray());
    }

    [TestMethod]
    [DataRow("not a comment URL")]
    [DataRow("https://github.com/other/repository/pull/42#issuecomment-123")]
    [DataRow("https://github.com/microsoft/aspire/pull/43#issuecomment-123")]
    public async Task UnrecognizedCommentCreationResponseIsRecordedAsUnknown(string response)
    {
        await WriteGroupedFixtureAsync(pullRequest: true);
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "comment-response"), response);

        var result = await RunSuccessfulGroupedPublicationAsync(pullRequestMode: "enforce");

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("canonical comment URL", result.Output, StringComparison.Ordinal);
        var summary = JsonNode.Parse(File.ReadAllText(DiagnosticSummary))!;
        Assert.Contains(
            receipt =>
            receipt!["action"]!.GetValue<string>() == "pr-comment-create" && receipt["result"]!.GetValue<string>() == "unknown",
            summary["receipts"]!.AsArray());
    }

    [TestMethod]
    public async Task OutputFailurePreservesEarlierCollectionException()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        invocation.Capture.Failure = new ValidationException("original history failure");
        invocation.Progress.HasRelevantFailures = true;
        invocation.Progress.RecordProblem(AnalysisProblemCategory.Fatal, "history", "original history failure");
        var output = Directory.CreateDirectory(Path.Combine(_workspace.Path, "not-an-output-file")).FullName;

        var exitCode = await EvidencePreparation.CompleteCollectionAsync(
            invocation,
            invocation.Progress.CreateOutcome("failed"),
            output,
            CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(invocation.DiagnosticsDirectory, "summary.json")))!;
        Assert.AreEqual("original history failure", summary["exception"]!["message"]!.GetValue<string>());
        Assert.Contains(problem => problem!["stage"]!.GetValue<string>() == "workflow-output", summary["outcome"]!["problems"]!.AsArray());
    }
}
