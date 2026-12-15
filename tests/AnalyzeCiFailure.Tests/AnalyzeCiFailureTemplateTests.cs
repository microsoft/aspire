// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using AnalyzeCiFailure;
using System.Collections.Immutable;
using System.Text.Json;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Verifies published Markdown layouts and literal-safe template substitution.</summary>
public sealed class AnalyzeCiFailureTemplateTests
{
    [Theory]
    [InlineData("TransientInfrastructure")]
    [InlineData("FlakyTest")]
    [InlineData("UnmatchedFlakyTest")]
    [InlineData("CodeIssue")]
    [InlineData("Mixed")]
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
                CauseIssueUrls = unmatched ? new Dictionary<string, string>() : new Dictionary<string, string> { ["sample-cause"] = "https://github.com/microsoft/aspire/issues/456" },
                CauseOccurrences = unmatched ? new Dictionary<string, CauseOccurrences>() : new Dictionary<string, CauseOccurrences> { ["sample-cause"] = SampleOccurrences },
                Outcome = "**Not retried automatically**: retry limit reached.",
                MatchesKnownFlakyTests = verdict == "FlakyTest",
            });

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(verdict);
    }

    [Theory]
    [InlineData("Network timeout while restoring packages.")]
    [InlineData(null)]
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
                CauseOccurrences = new Dictionary<string, CauseOccurrences> { ["sample-cause"] = SampleOccurrences },
            },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(summary is null ? "NoSummary" : "Summary");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlakyRetryCommentWithoutSummaryStatesWhetherFailuresMatchKnownFlakyTests(bool matchesKnownFlakyTests)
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
            new PrCommentDetails { MatchesKnownFlakyTests = matchesKnownFlakyTests },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(matchesKnownFlakyTests ? "Known" : "Unmatched");
    }

    [Theory]
    [InlineData("existing-flaky", true)]
    [InlineData("existing-flaky,new-infra", true)]
    [InlineData("new-flaky", false)]
    [InlineData("existing-flaky,new-flaky", false)]
    [InlineData("existing-infra", false)]
    public void FailuresAreKnownFlakyOnlyWhenEveryFlakyCauseIsTracked(string causes, bool expected)
    {
        var evidence = AnalyzeCiFailureFixtures.CreateEvidence(RunScope.PullRequest);
        var analysis = AnalysisValidator.Validate(evidence, AnalyzeCiFailureFixtures.CreateInfrastructureProposal(evidence), "microsoft/aspire");
        analysis = analysis with
        {
            Causes = causes.Split(',').Select((cause, index) =>
                new FailureCause($"cause-{index}", $"cause-{index}.json", cause.EndsWith("-flaky", StringComparison.Ordinal) ? CauseType.FlakyTest : CauseType.InfrastructureFailure, [], [])
                {
                    IsExistingProposal = cause.StartsWith("existing-", StringComparison.Ordinal),
                }).ToImmutableArray(),
        };

        Assert.Equal(expected, PrCommentDetails.From(analysis, "").MatchesKnownFlakyTests);
    }

    private static CauseOccurrences SampleOccurrences => new(Total: 3,
    [
        new CauseOccurrenceRow("2026-05-12T08:00:00Z", "789", "https://github.com/microsoft/aspire/actions/runs/789", "Tests / Linux", "main"),
        new CauseOccurrenceRow("2026-05-10T08:00:00Z", "456", "https://github.com/microsoft/aspire/actions/runs/456", "Tests / Windows", "#100"),
    ]);

    [Fact]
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

    [Fact]
    public async Task AnalysisUnavailableCommentRetainsItsPublishedLayout()
    {
        var body = PrCommentRenderer.RenderAnalysisUnavailable(
            "**Not retried automatically**: the failure analysis did not complete.");

        await Verifier.Verify(body, "md").UseDirectory("Snapshots");
    }

    [Fact]
    public void SubstitutedTextIsNotInterpretedAsAnotherPlaceholder()
    {
        var result = MarkdownTemplate.Render(
            "CommentTransientInfrastructure",
            ("SUMMARY_SECTION", ""),
            ("DETAILS_SECTION", "diagnostic ##RUN_URL## $1 ${name}"),
            ("RUN_URL", "https://example.invalid/run"));

        Assert.Contains("diagnostic ##RUN_URL## $1 ${name}", result, StringComparison.Ordinal);
        Assert.Contains("[workflow run page](https://example.invalid/run)", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-template")]
    [InlineData("missing-value")]
    [InlineData("unused-value")]
    public void InvalidTemplateBindingsFailExplicitly(string scenario)
    {
        Assert.Throws<InvalidOperationException>(() => scenario switch
        {
            "missing-template" => MarkdownTemplate.Render("NotAnEmbeddedTemplate"),
            "missing-value" => MarkdownTemplate.Render("CommentCodeIssue"),
            "unused-value" => MarkdownTemplate.Render("CommentCodeIssue", ("DETAILS_SECTION", ""), ("UNUSED", "")),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        });
    }
}
