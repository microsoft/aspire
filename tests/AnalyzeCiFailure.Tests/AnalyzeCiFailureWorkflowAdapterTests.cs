// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using AnalyzeCiFailure;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks workflow completion, output and rerun adapters against explicit environment inputs.</summary>
public sealed class AnalyzeCiFailureWorkflowAdapterTests
{
    private static readonly IGitHubWorkflowConventions s_outerloop = ScheduledWorkflowCatalog.ForPath(".github/workflows/tests-outerloop.yml")!;

    [Theory]
    [InlineData("outerloop_tests / Cli / Cli (macos-latest)", "logs-Cli-macos-latest")]
    [InlineData("outerloop_tests / Hosting / Hosting (8-core-ubuntu-latest)", "logs-Hosting-8-core-ubuntu-latest")]
    public void OuterloopAdapterRecognizesTestProducers(string name, string artifact)
    {
        var plan = Assert.Single(s_outerloop.DescribeTestArtifacts(
            new JsonObject { ["name"] = name }, runAttempt: 2));
        Assert.Equal(artifact, plan.ArtifactName);
        Assert.Equal(TestArtifactFormat.Trx, plan.Format);
        Assert.Equal(TestEvidencePolicy.Required, plan.EvidencePolicy);
    }

    [Theory]
    [InlineData("outerloop_tests / Generate test runsheet", true)]
    [InlineData("outerloop_tests / Build native CLI archives / Build CLI (linux-x64)", false)]
    [InlineData("Report failures", false)]
    public void OuterloopAdapterDoesNotInventTestArtifacts(string name, bool uploadStep)
    {
        var job = new JsonObject { ["name"] = name, ["steps"] = new JsonArray(new JsonObject
        {
            ["name"] = uploadStep ? AspireCiWorkflowConventions.ResultsUploadStep : "Build",
        }) };
        Assert.Empty(s_outerloop.DescribeTestArtifacts(job, runAttempt: 2));
    }

    [Fact]
    public void OuterloopAdapterRejectsMalformedTestJob()
    {
        var job = new JsonObject { ["name"] = "outerloop_tests / Cli / malformed", ["steps"] = new JsonArray(new JsonObject
        {
            ["name"] = AspireCiWorkflowConventions.ResultsUploadStep,
        }) };
        Assert.Throws<ValidationException>(() => s_outerloop.DescribeTestArtifacts(job, runAttempt: 2));
    }

    [Theory]
    [InlineData("outerloop_tests", false)]
    [InlineData("outerloop_tests", true)]
    [InlineData("quarantine_tests", false)]
    [InlineData("quarantine_tests", true)]
    public void SpecializedAdapterKeepsIndependentAggregationFailures(string prefix, bool summaryFailed)
    {
        IGitHubWorkflowConventions adapter = prefix == "outerloop_tests" ? s_outerloop
            : ScheduledWorkflowCatalog.ForPath(".github/workflows/tests-quarantine.yml")!;
        var job = new JsonObject
        {
            ["name"] = $"{prefix} / Final Results",
            ["steps"] = new JsonArray(
                new JsonObject { ["name"] = "Generate test results summary", ["conclusion"] = summaryFailed ? "failure" : "success" },
                new JsonObject { ["name"] = "Fail if any dependency failed", ["conclusion"] = "failure" }),
        };

        Assert.Equal(!summaryFailed, adapter.IsAggregationJob(job));
    }

    [Theory]
    [InlineData("Build test project")]
    [InlineData("Set up .NET Core")]
    public void ConfirmedPreTestFailureRetainsProducerWithoutRequiringReports(string failedStep)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob(failedStep);

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.Equal("Tests / No-package tests / Infrastructure (ubuntu-latest)", plan.JobName);
        Assert.Equal("logs-Infrastructure-ubuntu-latest", plan.ArtifactName);
        Assert.Equal(TestArtifactFormat.Trx, plan.Format);
        Assert.False(plan.RequiresResults);
        Assert.False(plan.ReservesBudget);
        Assert.Empty(TestResultArtifacts.Select([], [plan], "2026-09-04T12:00:00Z", "2026-09-04T12:02:00Z"));
    }

    [Theory]
    [InlineData("cancelled", "failure")]
    [InlineData("timed_out", "failure")]
    [InlineData("failure", "cancelled")]
    [InlineData("failure", "timed_out")]
    public void InterruptedSetupKeepsReportsOptionalWhenAllTestsWereSkipped(string jobConclusion, string setupConclusion)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        job["conclusion"] = jobConclusion;
        job["steps"]![0]!["conclusion"] = setupConclusion;

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.Equal(TestEvidencePolicy.OptionalDiagnostics, plan.EvidencePolicy);
    }

    [Theory]
    [InlineData("job", "conclusion", null)]
    [InlineData("job", "status", "in_progress")]
    [InlineData("job", "status", null)]
    [InlineData("setup", "conclusion", "success")]
    [InlineData("setup", "status", "in_progress")]
    [InlineData("setup", "number", null)]
    [InlineData("test", "conclusion", "failure")]
    [InlineData("test", "conclusion", "success")]
    [InlineData("test", "conclusion", "cancelled")]
    [InlineData("test", "conclusion", "timed_out")]
    [InlineData("test", "conclusion", null)]
    [InlineData("test", "status", "in_progress")]
    [InlineData("test", "status", "queued")]
    [InlineData("test", "status", null)]
    [InlineData("test", "name", "Unknown test execution")]
    [InlineData("test", "number", null)]
    [InlineData("upload", "status", "in_progress")]
    [InlineData("upload", "conclusion", null)]
    public void UncertainOrStartedExecutionStillRequiresResults(string target, string field, string? value)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        var steps = job["steps"]!.AsArray();
        var node = target switch
        {
            "setup" => steps[0]!,
            "test" => steps[3]!,
            "upload" => steps[5]!,
            _ => job,
        };
        node[field] = value;

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.True(plan.RequiresResults);
        Assert.Throws<ValidationException>(() =>
            TestResultArtifacts.Select([], [plan], "2026-09-04T12:00:00Z", "2026-09-04T12:02:00Z"));
    }

    [Theory]
    [InlineData("failure", "OptionalDiagnostics")]
    [InlineData("success", "Required")]
    public void FailedUploadDoesNotChangeWhetherAnEarlierFailureProvesTestsWereSkipped(string setupConclusion, string policy)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        job["steps"]![0]!["conclusion"] = setupConclusion;
        job["steps"]![5]!["conclusion"] = "failure";

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.Equal(policy, plan.EvidencePolicy.ToString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("missing-test")]
    [InlineData("duplicate-test")]
    [InlineData("late-failure")]
    public void IncompleteOrInconsistentStepInventoryCannotProveTestsWereSkipped(string scenario)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        var steps = job["steps"]!.AsArray();
        switch (scenario)
        {
            case "missing":
                job.Remove("steps");
                break;
            case "empty":
                steps.Clear();
                break;
            case "missing-test":
                steps.RemoveAt(3);
                break;
            case "duplicate-test":
                steps.Add(steps[3]!.DeepClone());
                break;
            case "late-failure":
                steps[0]!["number"] = 7;
                break;
        }

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.True(plan.RequiresResults);
    }

    [Theory]
    [InlineData("Tests / No-package tests / Infrastructure (ubuntu-latest)", false, "logs-Infrastructure-ubuntu-latest", "Trx", "Required")]
    [InlineData("Custom / Other (windows-latest)", true, "logs-Other-windows-latest", "Trx", "Required")]
    [InlineData("Tests / VS Code extension E2E (Linux, debug)", false, "extension-e2e-diagnostics-linux-x64-debug-attempt2", "Mocha", "OptionalDiagnostics")]
    [InlineData("VS Code extension E2E (Windows, browser)", false, "extension-e2e-diagnostics-win-x64-browser-attempt2", "Mocha", "OptionalDiagnostics")]
    public void DefaultAdapterDescribesTestProducer(
        string name,
        bool uploadStep,
        string artifact,
        string format,
        string policy)
    {
        var job = new JsonObject
        {
            ["name"] = name,
            ["steps"] = new JsonArray(new JsonObject
            {
                ["name"] = uploadStep ? "Upload logs, and test results" : "Set up job",
                ["conclusion"] = "failure",
            }),
        };

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.NotNull(plan);
        Assert.Equal(name, plan.JobName);
        Assert.Equal(artifact, plan.ArtifactName);
        Assert.Equal(format, plan.Format.ToString());
        Assert.Equal(policy, plan.EvidencePolicy.ToString());
    }

    [Theory]
    [InlineData("cancelled", "completed", "failure", "RequiredForInterruptedExecution")]
    [InlineData("timed_out", "completed", "failure", "RequiredForInterruptedExecution")]
    [InlineData("success", "completed", "failure", "OptionalDiagnostics")]
    [InlineData("success", "in_progress", "failure", "RequiredForInterruptedExecution")]
    [InlineData("cancelled", "completed", "success", "RequiredForInterruptedExecution")]
    public void DefaultAdapterSeparatesInterruptedTestsFromFailedCleanup(
        string conclusion,
        string status,
        string cleanup,
        string expected)
    {
        var job = JsonNode.Parse($$"""
            {"name":"Tests / VS Code extension E2E (Linux, debug)","steps":[
              {"name":"Run extension E2E tests","conclusion":"{{conclusion}}","status":"{{status}}"},
              {"name":"Post cleanup","conclusion":"{{cleanup}}"}]}
            """)!.AsObject();

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.NotNull(plan);
        Assert.Equal(expected, plan.EvidencePolicy.ToString());
    }

    [Theory]
    [InlineData("skipped", "skipped", "OptionalDiagnostics")]
    [InlineData("skipped", "failure", "Required")]
    [InlineData("success", "skipped", "Required")]
    [InlineData("skipped", null, "Required")]
    public void DefaultAdapterMakesLogsOptionalWhenTestsNeverRan(string nugetTests, string? tests, string expected)
    {
        var job = AnalyzeCiFailureFixtures.CreatePreTestFailureJob();
        job["name"] = "Tests / No-package tests / Hosting (windows-latest)";
        job["steps"]![2]!["conclusion"] = nugetTests;
        job["steps"]![4]!["conclusion"] = tests;

        var plan = Assert.Single(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));
        Assert.Equal("logs-Hosting-windows-latest", plan.ArtifactName);
        Assert.Equal(expected, plan.EvidencePolicy.ToString());

        job["name"] = "outerloop_tests / Hosting / Hosting (windows-latest)";
        var outerloop = Assert.Single(s_outerloop.DescribeTestArtifacts(job, runAttempt: 2));
        Assert.Equal("logs-Hosting-windows-latest", outerloop.ArtifactName);
        Assert.Equal(expected, outerloop.EvidencePolicy.ToString());
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Unrelated tests (ubuntu-latest)")]
    public void DefaultAdapterDoesNotInventTestArtifacts(string name)
        => Assert.Empty(new AspireCiWorkflowConventions().DescribeTestArtifacts(
            new JsonObject { ["name"] = name },
            runAttempt: 2));

    [Theory]
    [InlineData("Tests / No-package tests / malformed")]
    [InlineData("Tests / VS Code extension E2E (unknown, debug)")]
    public void DefaultAdapterRejectsMalformedRecognizedJobs(string name)
        => Assert.Throws<ValidationException>(() => new AspireCiWorkflowConventions().DescribeTestArtifacts(
            new JsonObject { ["name"] = name },
            runAttempt: 2));

    [Theory]
    [InlineData("Final Results", "", true)]
    [InlineData("Gate", "Check dependent jobs failed", true)]
    [InlineData("Gate", "Fail if any of the dependent jobs failed", true)]
    [InlineData("Build", "Build", false)]
    public void DefaultAdapterRecognizesAggregationWithoutDroppingRealFailures(string name, string step, bool expected)
    {
        var job = new JsonObject
        {
            ["name"] = name,
            ["steps"] = new JsonArray(new JsonObject { ["name"] = step, ["conclusion"] = "failure" }),
        };

        Assert.Equal(expected, new AspireCiWorkflowConventions().IsAggregationJob(job));
    }

    [Theory]
    [InlineData("Trx", "OptionalDiagnostics", false)]
    [InlineData("Mocha", "Required", true)]
    public void MissingArtifactPolicyDoesNotComeFromResultFormat(string format, string policy, bool rejects)
    {
        var plan = new TestArtifactExpectation(
            "Alternate tests",
            "alternate-results",
            Enum.Parse<TestArtifactFormat>(format),
            Enum.Parse<TestEvidencePolicy>(policy));
        if (rejects)
        {
            Assert.Throws<ValidationException>(() => TestResultArtifacts.Select(
                [],
                [plan],
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z"));
        }
        else
        {
            Assert.Empty(TestResultArtifacts.Select(
                [],
                [plan],
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z"));
        }
    }

    [Fact]
    public void RequiredMochaReservesBudgetBeforeOptionalTrx()
    {
        var artifacts = TestResultArtifacts.ReadArtifacts(JsonNode.Parse("""
            [{"id":10,"name":"optional","size_in_bytes":10,"expired":false,"created_at":"2026-09-04T12:01:00Z"},
             {"id":11,"name":"required","size_in_bytes":10,"expired":false,"created_at":"2026-09-04T12:01:00Z"}]
            """)!.AsArray());
        var plans = new[]
        {
            new TestArtifactExpectation("Optional", "optional", TestArtifactFormat.Trx, TestEvidencePolicy.OptionalDiagnostics),
            new TestArtifactExpectation("Required", "required", TestArtifactFormat.Mocha, TestEvidencePolicy.Required),
        };

        var selected = TestResultArtifacts.Select(
            artifacts,
            plans,
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z",
            maxArtifacts: 1,
            maxTotalBytes: 10);

        Assert.Equal("Required", Assert.Single(selected).JobName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpareCapacityPrioritizesNeededResultsOverOptionalDiagnostics(bool reverse)
    {
        var artifacts = TestResultArtifacts.ReadArtifacts(JsonNode.Parse("""
            [{"id":10,"name":"optional","size_in_bytes":10,"expired":false,"created_at":"2026-09-04T12:01:00Z"},
             {"id":11,"name":"interrupted","size_in_bytes":10,"expired":false,"created_at":"2026-09-04T12:01:00Z"}]
            """)!.AsArray());
        var plans = new[]
        {
            new TestArtifactExpectation("A optional", "optional", TestArtifactFormat.Trx, TestEvidencePolicy.OptionalDiagnostics),
            new TestArtifactExpectation("Z interrupted", "interrupted", TestArtifactFormat.Mocha, TestEvidencePolicy.RequiredForInterruptedExecution),
        };
        if (reverse)
        {
            Array.Reverse(plans);
        }

        var selected = TestResultArtifacts.Select(
            artifacts,
            plans,
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z",
            maxArtifacts: 1,
            maxTotalBytes: 10);

        Assert.Equal("Z interrupted", Assert.Single(selected).JobName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndefinedConventionValuesCannotRelaxArtifactRequirements(bool invalidFormat)
    {
        var plan = new TestArtifactExpectation(
            "Tests",
            "results",
            invalidFormat ? (TestArtifactFormat)99 : TestArtifactFormat.Trx,
            invalidFormat ? TestEvidencePolicy.Required : (TestEvidencePolicy)99);

        var error = Assert.Throws<ValidationException>(() => TestResultArtifacts.Select(
            [],
            [plan],
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z"));

        Assert.Equal("Workflow conventions returned an invalid test artifact plan: job='Tests' artifact='results'", error.Message);
    }

    [Fact]
    public void MissingArtifactDiagnosticsKeepContextBoundedAndRedacted()
    {
        var plan = new TestArtifactExpectation(
            "Tests token=secret\n::error::injected",
            "results-" + new string('x', count: 1000),
            TestArtifactFormat.Trx,
            TestEvidencePolicy.Required);

        var error = Assert.Throws<ValidationException>(() => TestResultArtifacts.Select(
            [],
            [plan],
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z"));

        Assert.Contains("token=[REDACTED]", error.Message, StringComparison.Ordinal);
        Assert.Contains("artifact=", error.Message, StringComparison.Ordinal);
        Assert.Single(error.Message.Split('\n'));
        Assert.InRange(error.Message.Length, 1, 500);
    }
}
