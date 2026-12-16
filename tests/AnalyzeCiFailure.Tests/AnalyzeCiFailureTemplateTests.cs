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
                TrackedCauses = unmatched ? new Dictionary<string, TrackedCauseDetails>() : new Dictionary<string, TrackedCauseDetails>
                {
                    ["sample-cause"] = new(new("https://github.com/microsoft/aspire/issues/456", "Sample cause"), SampleOccurrences),
                },
                Outcome = "**Not retried automatically**: retry limit reached.",
                AllFlakyTestCausesTracked = verdict == "FlakyTest",
            });

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(verdict);
    }

    [Theory]
    [InlineData("Network timeout while running `dotnet restore`.")]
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
                TrackedCauses = new Dictionary<string, TrackedCauseDetails> { ["sample-cause"] = new(null, SampleOccurrences) },
            },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(summary is null ? "NoSummary" : "Summary");
    }

    [Fact]
    public void RetryCommentListsUniqueLinkedCauseNumbersBelowSummary()
    {
        var report = new AnalysisReport
        {
            Verdict = AnalysisVerdict.FlakyTest,
            Causes = ["debugger-timeout", "missing-issue", "socket-timeout", "another-socket-timeout"],
        };
        var details = new PrCommentDetails
        {
            Summary = "`Tests.Connect` timed out",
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

        Assert.Equal(
            """
            **Summary**: ` Tests.Connect ` timed out\
            **Cause:** [\[CI Failure\] Debugger timeout (#456)](https://github.com/microsoft/aspire/issues/456), [Socket timeout (#789)](https://github.com/microsoft/aspire/issues/789)
            """.ReplaceLineEndings("\n"),
            body.Split("\n\n")[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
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
                AllFlakyTestCausesTracked = allTracked,
                TrackedCauses = allTracked ? new Dictionary<string, TrackedCauseDetails>
                {
                    ["sample-cause"] = new(new("https://github.com/microsoft/aspire/issues/456", "Sample cause"), null),
                } : new Dictionary<string, TrackedCauseDetails>(),
            },
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(allTracked ? "Tracked" : "Unmatched");
    }

    [Theory]
    [InlineData("existing-flaky,new-infra", true)]
    [InlineData("new-flaky", false)]
    [InlineData("existing-infra", false)]
    public void FlakyCauseMatchIgnoresInfrastructureCauses(string causes, bool expected)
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

        Assert.Equal(expected, PrCommentDetails.From(analysis, "").AllFlakyTestCausesTracked);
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
            "CommentCodeIssue",
            ("SUMMARY_SECTION", ""),
            ("DETAILS_SECTION", "diagnostic ##OUTCOME## $1 ${name}"),
            ("OUTCOME", "The Microsoft compiler reported an error."));

        Assert.Contains("diagnostic ##OUTCOME## $1 ${name}", result, StringComparison.Ordinal);
        Assert.Contains("The Microsoft compiler reported an error. Please fix the issue", result, StringComparison.Ordinal);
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
