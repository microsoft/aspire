// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using AnalyzeCiFailure;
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
        var report = new AnalysisReport
        {
            Verdict = Enum.Parse<AnalysisVerdict>(verdict),
            Jobs = [new AnalysisJob { Id = id, Classification = classification, Reason = "Classified failure" }],
        };
        var body = PrCommentRenderer.RenderFinalReport(
            report,
            [new WorkflowJob { Id = id, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            new PrCommentDetails
            {
                Summary = "Tests failed after a classified failure.",
                ErrorExcerpts = new Dictionary<long, string> { [123] = "error: classified failure" },
                Outcome = "**Not retried automatically**: retry limit reached.",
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
        };

        var body = PrCommentRenderer.RenderRetry(
            report,
            [new WorkflowJob { Id = id, Name = "Tests" }],
            "https://github.com/microsoft/aspire/actions/runs/123",
            summary,
            retryNumber: 1);

        await Verifier.Verify(body, "md").UseDirectory("Snapshots").UseParameters(summary is null ? "NoSummary" : "Summary");
    }

    [Fact]
    public async Task AnalysisUnavailableCommentRetainsItsPublishedLayout()
    {
        var body = PrCommentRenderer.RenderAnalysisUnavailable(
            "https://github.com/microsoft/aspire/actions/runs/123",
            "**Not retried automatically**: the failure analysis did not complete.");

        await Verifier.Verify(body, "md").UseDirectory("Snapshots");
    }

    [Fact]
    public void SubstitutedTextIsNotInterpretedAsAnotherPlaceholder()
    {
        var result = MarkdownTemplate.Render(
            "CommentTransientInfrastructure",
            ("SUMMARY_SECTION", ""),
            ("FAILED_JOBS", "diagnostic ##RUN_URL## $1 ${name}"),
            ("TEST_SECTION", ""),
            ("CAUSE_SECTION", ""),
            ("OUTCOME", ""),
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
            "unused-value" => MarkdownTemplate.Render("CommentCodeIssue", ("FAILED_JOBS", ""), ("UNUSED", "")),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        });
    }
}
