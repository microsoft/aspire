// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Checks retained captures, immutable inputs and scratch-only cleanup after failures.</summary>
public sealed partial class AnalyzeCiFailureWorkflowCommandsTests
{
    [TestMethod]
    public async Task CollectorCannotBeInvokedAgainAfterCancellation()
    {
        using var scratch = new AnalysisScratchWorkspace();
        var collector = new WorkflowRunEvidenceCollector(
            _workspace.Path,
            "microsoft/aspire",
            scratch,
            new InvocationCapture(),
            new AspireCiWorkflowConventions(),
            commandEnvironment: null,
            CreateGitHubClient());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var firstProgress = new AnalysisProgress();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            collector.CollectAsync(new("microsoft/aspire", RunId: 123, Attempt: 1), firstProgress, cancellation.Token));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            collector.CollectAsync(new("microsoft/aspire", RunId: 456, Attempt: 1), new AnalysisProgress(), cancellation.Token));

        Assert.IsNull(firstProgress.RunId);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [TestMethod]
    public async Task FailedCollectionRetainsPartialCapturesOutsidePublicationEvidence()
    {
        var result = await RunCollectionAsync("history-transport");

        Assert.AreEqual(1, result.ExitCode);
        var recovery = RecoveryDirectory("collection");
        var capturedRun = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(recovery, "diagnostics", "run.json")));
        Assert.AreEqual(123, capturedRun.RootElement.GetProperty("id").GetInt64());
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(recovery, "collection-outcome.json")));
        Assert.AreEqual("failed", outcome.Status);
        Assert.AreEqual("history", Assert.ContainsSingle(outcome.Problems).Stage);
        Assert.IsFalse(File.Exists(Path.Combine(EvidenceDirectory, "evidence.json")));
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(recovery, "manifest.json")));
        Assert.AreEqual("AnalyzeCiFailure.ValidationException", manifest.RootElement.GetProperty("exception").GetProperty("type").GetString());
        Assert.Contains(
            "CopyPriorCauseHistoryAsync",
            manifest.RootElement.GetProperty("exception").GetProperty("stack_trace").GetString()!,
            StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task RejectedEvidenceCannotReplaceTheOriginalFailureWithARecoverySerializationError()
    {
        var result = await RunCollectionAsync("nonpositive-step");

        Assert.AreEqual(1, result.ExitCode);
        Assert.Contains("Evidence jobs must be a nonempty array", result.Output, StringComparison.Ordinal);
        var recovery = RecoveryDirectory("collection");
        using var rejected = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(recovery, "rejected-or-degraded-evidence.json")));
        Assert.AreEqual(0, rejected.RootElement.GetProperty("jobs")[0].GetProperty("steps")[0].GetProperty("number").GetInt32());
        Assert.IsTrue(File.Exists(Path.Combine(recovery, "manifest.json")));
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(new EvidencePaths(EvidenceDirectory).Outcome));
        Assert.AreEqual("failed", outcome.Status);
        Assert.IsFalse(File.Exists(new EvidencePaths(EvidenceDirectory).Bundle));
    }

    [TestMethod]
    public async Task RecoveryManifestBoundsItsInventory()
    {
        using var scratch = new AnalysisScratchWorkspace();
        Directory.CreateDirectory(scratch.Results);
        for (var i = 0; i < 1025; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(scratch.Results, $"{i:D5}.trx"), "malformed");
        }
        var directory = RecoveryDirectory("collection");

        await RecoveryCaptureWriter.WriteAsync(directory, new AnalysisProgress { Stage = "parsing" }, "failed", new InvocationCapture(), scratch);

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "manifest.json")));
        Assert.AreEqual(1024, manifest.RootElement.GetProperty("files").GetArrayLength());
        Assert.IsTrue(manifest.RootElement.GetProperty("inventory_limited").GetBoolean());
        Assert.AreEqual(1024, Directory.GetFiles(Path.Combine(directory, "extracted-results")).Length);
    }

    [TestMethod]
    public async Task DegradedCollectionRetainsSanitizedReportForDiagnosis()
    {
        var result = await RunCollectionAsync("malformed-trx");

        Assert.AreEqual(0, result.ExitCode);
        var recovery = RecoveryDirectory("collection");
        var report = Assert.ContainsSingle(Directory.GetFiles(Path.Combine(recovery, "extracted-results"), "*.trx", SearchOption.AllDirectories));
        Assert.AreEqual("malformed", await File.ReadAllTextAsync(report));
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(recovery, "collection-outcome.json")));
        Assert.AreEqual("degraded", outcome.Status);
        Assert.IsTrue(File.Exists(Path.Combine(recovery, "diagnostics", "selected-test-result-artifacts.json")));
    }

    [TestMethod]
    public async Task OptionalAcquisitionFailureRetainsRecoveryWithoutBlockingUsableEvidence()
    {
        var result = await RunCollectionAsync("missing-pr-metadata");

        Assert.AreEqual(0, result.ExitCode);
        var recovery = RecoveryDirectory("collection");
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(Path.Combine(recovery, "collection-outcome.json")));
        Assert.AreEqual("ready", outcome.Status);
        Assert.Contains(problem => problem.Stage == "pr-metadata", outcome.Problems);
        Assert.IsTrue(File.Exists(Path.Combine(recovery, "diagnostics", "all-jobs.json")));
        Assert.IsTrue(File.Exists(new EvidencePaths(EvidenceDirectory).Bundle));
    }

    [TestMethod]
    public async Task RejectedRunIdentityRetainsReturnedMetadataOnlyAsRecovery()
    {
        var result = await RunCollectionAsync("wrong-run");

        Assert.AreEqual(1, result.ExitCode);
        var recovery = RecoveryDirectory("collection");
        using var run = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(recovery, "diagnostics", "run.json")));
        Assert.AreEqual(999, run.RootElement.GetProperty("id").GetInt64());
        Assert.IsFalse(File.Exists(new EvidencePaths(EvidenceDirectory).Bundle));
    }

    [TestMethod]
    public async Task RecoveryRedactsAndBoundsIntermediatesWithoutMutatingTheirInputs()
    {
        using var scratch = new AnalysisScratchWorkspace();
        Directory.CreateDirectory(scratch.Results);
        await File.WriteAllTextAsync(Path.Combine(scratch.Results, "failed.trx"), "<error>token=private-value</error>");
        await File.WriteAllTextAsync(Path.Combine(scratch.Results, "oversized.trx"), new string('x', AnalysisDiagnostics.MaximumFileBytes + 1));
        var capture = new InvocationCapture();
        capture.Documents.Add("diagnostics/run.json", System.Text.Json.Nodes.JsonNode.Parse("""{"message":"password=private-value"}"""));
        for (var i = 0; i < 10; i++)
        {
            capture.Attachments.Add($"diagnostics/job-{i}.log", CollectedAttachment.FromText(new string('x', AnalysisDiagnostics.MaximumFileBytes)));
        }
        var directory = RecoveryDirectory("collection");

        await RecoveryCaptureWriter.WriteAsync(directory, new AnalysisProgress { Stage = "parsing" }, "failed", capture, scratch);

        AssertEx.All(
            Directory.GetFiles(directory, "*", SearchOption.AllDirectories),
            file => Assert.DoesNotMatchRegex("private-value", File.ReadAllText(file)));
        Assert.IsTrue(Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is not ("manifest.json" or "collection-outcome.json"))
            .Sum(file => new FileInfo(file).Length) <= RecoveryCaptureWriter.MaximumTotalBytes);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "manifest.json")));
        Assert.Contains(
            entry => entry.GetProperty("file").GetString() == "extracted-results/oversized.trx" && entry.GetProperty("state").GetString() == "omitted",
            manifest.RootElement.GetProperty("files").EnumerateArray());
        Assert.AreEqual("<error>token=private-value</error>", await File.ReadAllTextAsync(Path.Combine(scratch.Results, "failed.trx")));
    }

    [TestMethod]
    public async Task ReplayUsesRelocatedDiagnosticsAndHistoryWithoutReadingNeighboringFiles()
    {
        var collected = await RunCollectionAsync("stored-history");
        Assert.IsTrue(collected.ExitCode == 0, collected.Output);
        var paths = new EvidencePaths(EvidenceDirectory);
        var summary = await File.ReadAllTextAsync(paths.Summary);
        await File.WriteAllTextAsync(Path.Combine(paths.RootDirectory, "unexpected.json"), "not JSON");

        var replay = await RunCommandAsync(["replay", "--evidence-dir", EvidenceDirectory]);

        Assert.IsTrue(replay.ExitCode == 0, replay.Output);
        var output = new EvidencePaths(ReplayDirectory);
        Assert.AreEqual(summary, await File.ReadAllTextAsync(output.Summary));
        using var index = JsonDocument.Parse(await File.ReadAllTextAsync(output.PriorCauseIndex));
        AssertEx.All(
            index.RootElement.EnumerateArray(),
            entry => Assert.IsTrue(File.Exists(Path.Combine(output.RootDirectory, entry.GetProperty("file").GetString()!))));
        Assert.IsFalse(File.Exists(Path.Combine(output.RootDirectory, "unexpected.json")));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows, IgnoreMessage = "Creating directory symlinks requires elevated privileges on Windows.")]
    public async Task PreviousOutputSymlinkNeverChangesItsTarget(bool collection, bool recovery)
    {
        var paths = new EvidencePaths(EvidenceDirectory);
        var target = collection ? Path.Combine(_workspace.Path, "saved-evidence") : paths.RootDirectory;
        Directory.CreateDirectory(Path.Combine(target, "history"));
        await File.WriteAllTextAsync(
            Path.Combine(target, "evidence.json"),
            TransientJson.Write(AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest)));
        await File.WriteAllTextAsync(Path.Combine(target, "analysis-summary.md"), "original summary");
        await File.WriteAllTextAsync(Path.Combine(target, "collection-outcome.json"), "original outcome");
        await File.WriteAllTextAsync(Path.Combine(target, "history", "cause-index.json"), "original catalogue");
        var before = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(target, file), File.ReadAllText);
        var destination = recovery ? RecoveryDirectory("collection") :
            collection ? paths.RootDirectory : new EvidencePaths(ReplayDirectory).RootDirectory;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.CreateSymbolicLink(destination, target);

        if (collection)
        {
            using var invocation = new AnalysisInvocation();
            _invocationDirectories.Add(invocation.RootDirectory);
            await Assert.ThrowsExactlyAsync<ValidationException>(() => AnalyzeCiFailure.EvidencePreparation.CollectEvidenceAndPrepareAnalysisAsync(
                _workspace.Path,
                "microsoft/aspire",
                invocation,
                "invalid",
                "1",
                CreateGitHubClient(),
                CancellationToken.None));
        }
        else
        {
            var result = await RunCommandAsync(["replay", "--evidence-dir", EvidenceDirectory]);
            Assert.IsTrue(result.ExitCode == 0, result.Output);
        }

        AssertEx.All(before, pair => Assert.AreEqual(pair.Value, File.ReadAllText(Path.Combine(target, pair.Key))));
        Assert.AreSequenceEqual(
            before.Keys.Order(),
            Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(target, file)).Order());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplayNeverModifiesCapturedInputs(bool invalid)
    {
        var paths = new EvidencePaths(EvidenceDirectory);
        Directory.CreateDirectory(paths.RootDirectory);
        var text = invalid ? "{}" : TransientJson.Write(AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest));
        await File.WriteAllTextAsync(paths.Bundle, text);
        await File.WriteAllTextAsync(paths.Summary, "original summary");
        var before = Directory.GetFiles(paths.RootDirectory).ToDictionary(path => Path.GetFileName(path), File.ReadAllText);

        var result = await RunCommandAsync(["replay", "--evidence-dir", EvidenceDirectory]);

        Assert.AreEqual(invalid ? 1 : 0, result.ExitCode);
        AssertEx.All(before, pair => Assert.AreEqual(pair.Value, File.ReadAllText(Path.Combine(paths.RootDirectory, pair.Key!))));
        Assert.AreSequenceEqual(before.Keys.Order(), Directory.GetFiles(paths.RootDirectory).Select(Path.GetFileName).Order());
        Assert.IsTrue(File.Exists(Path.Combine(ReplayDirectory, "collection-outcome.json")));
    }
}
