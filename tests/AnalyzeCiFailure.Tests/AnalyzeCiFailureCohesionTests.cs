// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Pins lifecycle facts, completion aliases, exact report bytes and early-failure finalization.</summary>
public sealed partial class AnalyzeCiFailureWorkflowCommandsTests
{
    [TestMethod]
    public async Task EarlyClientFactoryFailureRetainsUnknownFactsAndOriginalError()
    {
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);
        var output = Path.Combine(_workspace.Path, "workflow-output");
        var error = new ValidationException("client factory failed");

        var exitCode = await EvidencePreparation.CollectAsync(
            _workspace.Path,
            "microsoft/aspire",
            invocation,
            "123",
            runAttemptText: null,
            output,
            () => throw error,
            CancellationToken.None);

        Assert.AreEqual(1, exitCode);
        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(invocation.Evidence.Outcome));
        Assert.IsNull(outcome.HasRelevantFailures);
        Assert.IsNull(outcome.RunId);
        Assert.AreSame(error, invocation.Capture.Failure);
        Assert.AreEqual("client factory failed", Assert.ContainsSingle(outcome.Problems).Message);
        Assert.IsTrue(File.Exists(Path.Combine(invocation.RecoveryDirectory("collection"), "manifest.json")));
        Assert.AreEqual("analysis_ready=false\ncollection_status=failed\n", await File.ReadAllTextAsync(output));
    }

    [TestMethod]
    public async Task InvalidDecodedReplayRetainsRunFactsWithoutAuthorizingEvidence()
    {
        var input = new EvidencePaths(Path.Combine(_workspace.Path, "input"));
        Directory.CreateDirectory(input.RootDirectory);
        var bundle = AnalyzeCiFailureFixtures.CreateEvidence(RunScope.Main) with { Jobs = [] };
        await File.WriteAllTextAsync(input.Bundle, TransientJson.Write(bundle));
        using var invocation = new AnalysisInvocation();
        _invocationDirectories.Add(invocation.RootDirectory);

        await Assert.ThrowsExactlyAsync<ValidationException>(() => EvidencePreparation.ReplayAsync(input, invocation, CancellationToken.None));

        var outcome = TransientJson.Read<AnalysisOutcome>(await File.ReadAllTextAsync(invocation.Replay.Outcome));
        Assert.IsTrue(outcome.HasRelevantFailures);
        Assert.AreEqual(bundle.Run.Id, outcome.RunId);
        Assert.AreEqual(bundle.Run.Attempt, outcome.RunAttempt);
        Assert.AreEqual(bundle.Run.HeadSha, outcome.HeadSha);
        Assert.AreEqual(bundle.Run.Url, outcome.RunUrl);
        Assert.AreEqual("failed", outcome.Status);
        Assert.IsFalse(File.Exists(invocation.Replay.Bundle));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(false)]
    [DataRow(true)]
    public void RenamedFailureFlagKeepsCompleteOutcomeWireShape(bool? relevantFailures)
    {
        var outcome = new AnalysisProgress { HasRelevantFailures = relevantFailures }.CreateOutcome("ready");
        var json = JsonNode.Parse(TransientJson.Write(outcome))!.AsObject();
        Assert.AreSequenceEqual(
            ["schema_version", "status", "has_work", "run_id", "run_attempt", "head_sha", "run_url", "run_scope", "subject_pr_number", "problems"],
            json.Select(property => property.Key));
        Assert.AreEqual(relevantFailures, json["has_work"]?.GetValue<bool>());
    }

    [TestMethod]
    [DataRow("check-completion")]
    [DataRow("require-publication")]
    public async Task CompletionHelpDoesNotAcquireCredentials(string command)
    {
        var result = await RunCommandAsync(["workflow", command, "--help"]);
        Assert.AreEqual(0, result.ExitCode);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_workspace.Path));
    }

    [TestMethod]
    [DataRow("populated")]
    [DataRow("empty")]
    [RequiresTools(["git"])]
    public async Task LimitedReportUsesExactUtf8LayoutAndAppendsWithoutRewritingSummary(string summaryKind)
    {
        var summary = Path.Combine(_workspace.Path, "summary.md");
        var prefix = new byte[] { 0xef, 0xbb, 0xbf, 0x41, 0x0d, 0x0a };
        await File.WriteAllBytesAsync(summary, prefix);
        var environment = new Dictionary<string, string>
        {
            ["GITHUB_STEP_SUMMARY"] = summaryKind == "empty" ? "" : summary
        };
        var result = await RunCollectionAsync("runner-missing-diagnostics", environment, useWorkflowAdapter: true);
        Assert.IsTrue(result.ExitCode == 0, result.Output);
        var expected = """
            # Limited CI analysis

            [Source CI run, attempt 2](https://github.com/microsoft/aspire/actions/runs/123/attempts/2)

            Structured test results are unavailable. This is a limited-evidence outcome, not a complete diagnosis.

            - Captured failed jobs: 1
            - Captured structured test failures: 0
            - Confirmed runner-loss jobs: 0
            - Artifact acquisition/selection problems: 1
            - Test-result parsing problems: 0

            No causal history, issues, or PR analysis comments were published. Reruns are not authorized.

            Inspect the `ci-failure-evidence`, collection recovery, and collection diagnostics artifacts for source job annotations and acquisition details.
            """.ReplaceLineEndings("\n") + "\n";
        var bytes = Encoding.UTF8.GetBytes(expected);
        Assert.AreSequenceEqual(bytes, await File.ReadAllBytesAsync(Path.Combine(EvidenceDirectory, "limited-analysis.md")));
        Assert.AreSequenceEqual(
            summaryKind == "populated" ? prefix.Concat(bytes).ToArray() : prefix,
            await File.ReadAllBytesAsync(summary));
    }
}
