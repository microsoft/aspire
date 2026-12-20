// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using AnalyzeCiFailure;
using System.Text.Json;

namespace Infrastructure.Tests;

/// <summary>Verifies published Markdown layouts and literal-safe template substitution.</summary>
[TestClass, UsesVerify]
public sealed partial class AnalyzeCiFailureTemplateTests
{
    [TestMethod]
    [DataRow("TransientInfrastructure")]
    [DataRow("FlakyTest")]
    [DataRow("UnmatchedFlakyTest")]
    [DataRow("CodeIssue")]
    [DataRow("Mixed")]
    public async Task VerdictCommentsRetainTheirPublishedLayout(string verdict)
    {
        var id = JsonSerializer.SerializeToElement(value: 123);
        var classification = verdict switch
        {
            "TransientInfrastructure" => JobClassification.TransientInfrastructure,
            "CodeIssue" => JobClassification.CodeIssue,
            _ => JobClassification.FlakyTest,
        };
        // A flaky-test failure that matches no tracked cause has a new cause, which has no issue link or history yet.
        var unmatched = verdict == "UnmatchedFlakyTest";
        var report = new AnalysisReport
        {
            Verdict = unmatched ? AnalysisVerdict.FlakyTest : Enum.Parse<AnalysisVerdict>(verdict),
            Jobs = [new AnalysisJob { Id = id, Classification = classification, Reason = "Classified failure" }],
            Tests =
            [
                new AnalysisTest
                {
                    Name = "Aspire.Tests.SampleTests.Fails", Job = "Tests", Classification = TestClassification.Flaky, Reason = "Classified test failure",
                    Error = "Assert.Equal() Failure", StackTrace = "at Aspire.Tests.SampleTests.Fails()\nat System.RuntimeMethodHandle.Invoke()",
                },
            ],
            Causes = ["sample-cause"],
        };
        var body = PrCommentRenderer.RenderFinalReport(
            report,
            [new WorkflowJob { Id = id, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            new PrCommentDetails
            {
                Summary = "Tests failed after a classified failure.",
                ErrorExcerpts = new Dictionary<long, string> { [123] = "error: classified failure" },
                TrackedCauses = unmatched ? new Dictionary<string, TrackedCauseDetails>() : new Dictionary<string, TrackedCauseDetails>
                {
                    ["sample-cause"] = new(new("https://github.com/microsoft/aspire/issues/456", "Sample cause"), SampleOccurrences),
                },
                Outcome = "**Not retried automatically**: retry limit reached.",
                AllTestFailureCausesTracked = verdict == "FlakyTest",
            });

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(verdict);
    }

    [TestMethod]
    [DataRow("Network timeout while running `dotnet restore`.")]
    [DataRow(null)]
    public async Task RetryCommentRetainsItsPublishedLayout(string? summary)
    {
        var id = JsonSerializer.SerializeToElement(value: 123);
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.TransientInfrastructure,
            Jobs = [new AnalysisJob { Id = id, Classification = JobClassification.TransientInfrastructure, Reason = "Package restore timed out" }],
            Causes = ["sample-cause"],
        };

        var body = PrCommentRenderer.RenderRetry(
            report,
            [new WorkflowJob { Id = id, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            new PrCommentDetails
            {
                Summary = summary,
                ErrorExcerpts = new Dictionary<long, string> { [123] = "error NU1301: Unable to load the service index for source." },
                TrackedCauses = new Dictionary<string, TrackedCauseDetails> { ["sample-cause"] = new(null, SampleOccurrences) },
            },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(summary is null ? "NoSummary" : "Summary");
    }

    [TestMethod]
    [DataRow(true, "Cause")]
    [DataRow(false, "Partial cause")]
    public void RetryCommentListsUniqueLinkedCauseNumbersBelowSummary(bool allTracked, string label)
    {
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.FlakyTest,
            Causes = ["debugger-timeout", "missing-issue", "socket-timeout", "another-socket-timeout"],
        };
        var details = new PrCommentDetails
        {
            Summary = "`Tests.Connect` timed out",
            AllTestFailureCausesTracked = allTracked,
            TrackedCauses = new Dictionary<string, TrackedCauseDetails>
            {
                ["debugger-timeout"] = new(new("https://github.com/microsoft/aspire/issues/456", "[CI Failure] Debugger timeout"), null),
                ["socket-timeout"] = new(new("https://github.com/microsoft/aspire/issues/789", "Socket timeout"), null),
                ["another-socket-timeout"] = new(new("https://github.com/microsoft/aspire/issues/789", "Socket timeout"), null),
                ["unrelated"] = new(new("https://github.com/microsoft/aspire/issues/999", null), null),
            },
        };

        var body = PrCommentRenderer.RenderRetry(
            report, [], "https://github.com/microsoft/aspire/actions/runs/123", details, retryNumber: 1);

        Assert.AreEqual(
            $$"""
            **Summary**: ` Tests.Connect ` timed out\
            **{{label}}:** [\[CI Failure\] Debugger timeout (#456)](https://github.com/microsoft/aspire/issues/456), [Socket timeout (#789)](https://github.com/microsoft/aspire/issues/789)
            """.ReplaceLineEndings("\n"),
            body.Split("\n\n")[1]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FlakyRetryCommentWithoutSummaryStatesWhetherAllCausesAreTracked(bool allTracked)
    {
        var id = JsonSerializer.SerializeToElement(value: 123);
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.FlakyTest,
            Jobs = [new AnalysisJob { Id = id, Classification = JobClassification.FlakyTest, Reason = "Test timed out" }],
            Tests =
            [
                new AnalysisTest
                {
                    Name = "Aspire.Tests.SampleTests.Fails", Job = "Tests", Classification = TestClassification.Flaky, Reason = "Test timed out",
                    Error = "Timed out after 30 seconds.",
                },
            ],
            Causes = ["sample-cause"],
        };

        var body = PrCommentRenderer.RenderRetry(
            report,
            [new WorkflowJob { Id = id, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            new PrCommentDetails
            {
                AllTestFailureCausesTracked = allTracked,
                TrackedCauses = allTracked ? new Dictionary<string, TrackedCauseDetails>
                {
                    ["sample-cause"] = new(new("https://github.com/microsoft/aspire/issues/456", "Sample cause"), null),
                } : new Dictionary<string, TrackedCauseDetails>(),
            },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(allTracked ? "Tracked" : "Unmatched");
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void TestFailureCauseMatchIncludesInfrastructureCausesOnlyForJobsWithFailedTests(bool hasInfrastructureTest, bool infrastructureCauseTracked)
    {
        const long infrastructureJob = 123;
        const long flakyJob = 124;
        var flakyTest = new CollectedTestFailure
        {
            Ref = "test-1", JobId = flakyJob, Name = "Tests.Connect", DisplayName = "Tests.Connect",
            Diagnostics = new CollectedDiagnostics { Error = "Test timed out", StackTrace = "", StandardOutput = "", StandardError = "" },
            Sources = [new TestResultSource { ArtifactId = 10, ResultFile = "results.trx", Format = TestArtifactFormat.Trx, ExecutionId = "execution" }],
        };
        var infrastructureTest = flakyTest with
        {
            Ref = "test-2", JobId = infrastructureJob, Name = "Tests.StartFixture", DisplayName = "Tests.StartFixture",
            Diagnostics = flakyTest.Diagnostics with { Error = "Runner lost" },
        };
        var evidence = AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest);
        var infrastructureProposal = AnalyzeCiFailureFixtures.CreateInfrastructureProposal(evidence);
        var flakyCause = new PriorCauseIdentity { Id = "test-timeout", Type = CauseType.FlakyTest };
        var infrastructureCause = new PriorCauseIdentity { Id = "runner-lost", Type = CauseType.InfrastructureFailure };
        evidence = evidence with
        {
            Jobs = [evidence.Jobs[0], evidence.Jobs[0] with { Id = flakyJob, Name = "Integration tests" }],
            TestEvidence = evidence.TestEvidence with { Failures = hasInfrastructureTest ? [flakyTest, infrastructureTest] : [flakyTest] },
            PriorCauseIdentities = infrastructureCauseTracked ? [flakyCause, infrastructureCause] : [flakyCause],
        };
        var flakyDecision = new ProposedTestDecision { Ref = flakyTest.Ref, Classification = TestClassification.Flaky, Reason = "Test timed out" };
        var proposal = infrastructureProposal with
        {
            Jobs =
            [
                .. infrastructureProposal.Jobs,
                new ProposedJobDecision { JobId = flakyJob, Classification = JobClassification.FlakyTest, Reason = "Test timed out" },
            ],
            Tests = hasInfrastructureTest
                ? [flakyDecision, new ProposedTestDecision { Ref = infrastructureTest.Ref, Classification = TestClassification.TransientInfrastructure, Reason = "Runner lost" }]
                : [flakyDecision],
            Causes =
            [
                new ExistingCauseProposal { Id = flakyCause.Id, JobIds = [flakyJob], TestRefs = [flakyTest.Ref], Reason = "Test timed out" },
                infrastructureCauseTracked
                    ? new ExistingCauseProposal { Id = infrastructureCause.Id, JobIds = [infrastructureJob], TestRefs = [], Reason = "Runner lost" }
                    : infrastructureProposal.Causes[0],
            ],
        };

        var analysis = AnalysisValidator.Validate(evidence, proposal, evidence.Run.Repository);
        Assert.AreEqual(AnalysisVerdict.FlakyTest, analysis.Report.Verdict);
        var details = PrCommentDetails.From(analysis, "");
        var retry = PrCommentRenderer.RenderRetry(analysis.Report, analysis.Evidence.Jobs, analysis.Run.Url, details, retryNumber: 1);
        var final = PrCommentRenderer.RenderFinalReport(analysis.Report, analysis.Evidence.Jobs, analysis.Run.Url, details);

        var expected = hasInfrastructureTest && !infrastructureCauseTracked
            ? "At least one suspected test failure cause did not match a tracked cause."
            : "All suspected test failure causes match previously tracked causes.";
        Assert.AreEqual(expected, retry.Split("\n\n")[1]);
        Assert.AreEqual(expected, final.Split("\n\n")[1]);
    }

    private static CauseOccurrences SampleOccurrences => new(Total: 3,
    [
        new CauseOccurrenceRow("2026-05-12T08:00:00Z", "789", "https://github.com/microsoft/aspire/actions/runs/789", "Tests / Linux", "main"),
        new CauseOccurrenceRow("2026-05-10T08:00:00Z", "456", "https://github.com/microsoft/aspire/actions/runs/456", "Tests / Windows", "#100"),
    ]);

    [TestMethod]
    public async Task TestsLinkToTheirJobByIdAndKeepDiagnosticsWithoutAnErrorMessage()
    {
        var first = JsonSerializer.SerializeToElement(value: 1);
        var second = JsonSerializer.SerializeToElement(value: 2);
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.CodeIssue,
            Jobs =
            [
                new AnalysisJob { Id = first, Classification = JobClassification.CodeIssue, Reason = "Test host crashed" },
                new AnalysisJob { Id = second, Classification = JobClassification.CodeIssue, Reason = "Assertion failed" },
            ],
            Tests =
            [
                new AnalysisTest
                {
                    Name = "Aspire.Tests.SampleTests.Asserts", Job = "Tests", JobId = second, Classification = TestClassification.CodeIssue,
                    Reason = "Assertion failed", Error = "Assert.Equal() Failure",
                },
                new AnalysisTest
                {
                    Name = "Aspire.Tests.SampleTests.Crashes", Job = "Tests", JobId = first, Classification = TestClassification.CodeIssue,
                    Reason = "Test host crashed", Error = "", StackTrace = "at Aspire.Tests.SampleTests.Crashes()", StandardError = "Fatal error.",
                },
                new AnalysisTest
                {
                    Name = "Aspire.Tests.SampleTests.Silent", Job = "Tests", Classification = TestClassification.CodeIssue,
                    Reason = "Test host crashed", Error = "",
                },
            ],
        };

        var body = PrCommentRenderer.RenderFinalReport(
            report,
            [new WorkflowJob { Id = first, Name = "Tests" }, new WorkflowJob { Id = second, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            new PrCommentDetails { Outcome = "**Not retried automatically**: code issue." });

        await Verifier.Verify(body, "md").UseDirectory("Snapshots");
    }

    [TestMethod]
    public async Task AnalysisUnavailableCommentRetainsItsPublishedLayout()
    {
        var body = PrCommentRenderer.RenderAnalysisUnavailable(
            "**Not retried automatically**: the failure analysis did not complete.");

        await Verifier.Verify(body, "md").UseDirectory("Snapshots");
    }

    [TestMethod]
    public void SubstitutedTextIsNotInterpretedAsAnotherPlaceholder()
    {
        var result = MarkdownTemplate.Render(
            "CommentCodeIssue",
            ("SUMMARY_SECTION", ""),
            ("DETAILS_SECTION", "diagnostic ##OUTCOME## $1 ${name}"),
            ("OUTCOME", "The Microsoft compiler reported an error."));

        Assert.Contains("diagnostic ##OUTCOME## $1 ${name}", result, StringComparison.Ordinal);
        Assert.Contains("The Microsoft compiler reported an error. Please fix the issue", result, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("missing-template")]
    [DataRow("missing-value")]
    [DataRow("unused-value")]
    public void InvalidTemplateBindingsFailExplicitly(string scenario)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => scenario switch
        {
            "missing-template" => MarkdownTemplate.Render("NotAnEmbeddedTemplate"),
            "missing-value" => MarkdownTemplate.Render("CommentCodeIssue"),
            "unused-value" => MarkdownTemplate.Render("CommentCodeIssue", ("DETAILS_SECTION", ""), ("UNUSED", "")),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        });
    }
}
