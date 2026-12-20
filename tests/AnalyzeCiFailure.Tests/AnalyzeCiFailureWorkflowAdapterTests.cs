// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Checks workflow completion, output and rerun adapters against explicit environment inputs.</summary>
[TestClass]
public sealed class AnalyzeCiFailureWorkflowAdapterTests
{
    [TestMethod]
    [DataRow("Tests / No-package tests / Infrastructure (ubuntu-latest)", false, "logs-Infrastructure-ubuntu-latest", "Trx", "Required")]
    [DataRow("Custom / Other (windows-latest)", true, "logs-Other-windows-latest", "Trx", "Required")]
    [DataRow("Tests / VS Code extension E2E (Linux, debug)", false, "extension-e2e-diagnostics-linux-x64-debug-attempt2", "Mocha", "OptionalDiagnostics")]
    [DataRow("VS Code extension E2E (Windows, browser)", false, "extension-e2e-diagnostics-win-x64-browser-attempt2", "Mocha", "OptionalDiagnostics")]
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

        var plan = Assert.ContainsSingle(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.IsNotNull(plan);
        Assert.AreEqual(name, plan.JobName);
        Assert.AreEqual(artifact, plan.ArtifactName);
        Assert.AreEqual(format, plan.Format.ToString());
        Assert.AreEqual(policy, plan.EvidencePolicy.ToString());
    }

    [TestMethod]
    [DataRow("cancelled", "completed", "failure", "RequiredForInterruptedExecution")]
    [DataRow("timed_out", "completed", "failure", "RequiredForInterruptedExecution")]
    [DataRow("success", "completed", "failure", "OptionalDiagnostics")]
    [DataRow("success", "in_progress", "failure", "RequiredForInterruptedExecution")]
    [DataRow("cancelled", "completed", "success", "RequiredForInterruptedExecution")]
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

        var plan = Assert.ContainsSingle(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.IsNotNull(plan);
        Assert.AreEqual(expected, plan.EvidencePolicy.ToString());
    }

    [TestMethod]
    [DataRow("skipped", "skipped", "OptionalDiagnostics")]
    [DataRow("skipped", "failure", "Required")]
    [DataRow("success", "skipped", "Required")]
    [DataRow("skipped", null, "Required")]
    public void DefaultAdapterMakesLogsOptionalWhenTestsNeverRan(string nugetTests, string? tests, string expected)
    {
        var job = new JsonObject
        {
            ["name"] = "Tests / No-package tests / Hosting (windows-latest)",
            ["steps"] = new JsonArray(
                new JsonObject { ["name"] = "Build test project", ["conclusion"] = "failure" },
                new JsonObject { ["name"] = "Run nuget dependent tests (Windows)", ["conclusion"] = nugetTests },
                new JsonObject { ["name"] = "Run tests (Windows)", ["conclusion"] = tests },
                new JsonObject { ["name"] = "Upload logs, and test results", ["conclusion"] = "success" }),
        };

        var plan = Assert.ContainsSingle(new AspireCiWorkflowConventions().DescribeTestArtifacts(job, runAttempt: 2));

        Assert.AreEqual("logs-Hosting-windows-latest", plan.ArtifactName);
        Assert.AreEqual(expected, plan.EvidencePolicy.ToString());
    }

    [TestMethod]
    [DataRow("Build")]
    [DataRow("Unrelated tests (ubuntu-latest)")]
    public void DefaultAdapterDoesNotInventTestArtifacts(string name)
        => Assert.IsEmpty(new AspireCiWorkflowConventions().DescribeTestArtifacts(
            new JsonObject { ["name"] = name },
            runAttempt: 2));

    [TestMethod]
    [DataRow("Tests / No-package tests / malformed")]
    [DataRow("Tests / VS Code extension E2E (unknown, debug)")]
    public void DefaultAdapterRejectsMalformedRecognizedJobs(string name)
        => Assert.ThrowsExactly<ValidationException>(() => new AspireCiWorkflowConventions().DescribeTestArtifacts(
            new JsonObject { ["name"] = name },
            runAttempt: 2));

    [TestMethod]
    [DataRow("Final Results", "", true)]
    [DataRow("Gate", "Check dependent jobs failed", true)]
    [DataRow("Gate", "Fail if any of the dependent jobs failed", true)]
    [DataRow("Build", "Build", false)]
    public void DefaultAdapterRecognizesAggregationWithoutDroppingRealFailures(string name, string step, bool expected)
    {
        var job = new JsonObject
        {
            ["name"] = name,
            ["steps"] = new JsonArray(new JsonObject { ["name"] = step, ["conclusion"] = "failure" }),
        };

        Assert.AreEqual(expected, new AspireCiWorkflowConventions().IsAggregationJob(job));
    }

    [TestMethod]
    [DataRow("Trx", "OptionalDiagnostics", false)]
    [DataRow("Mocha", "Required", true)]
    public void MissingArtifactPolicyDoesNotComeFromResultFormat(string format, string policy, bool rejects)
    {
        var plan = new TestArtifactExpectation(
            "Alternate tests",
            "alternate-results",
            Enum.Parse<TestArtifactFormat>(format),
            Enum.Parse<TestEvidencePolicy>(policy));
        if (rejects)
        {
            Assert.ThrowsExactly<ValidationException>(() => TestResultArtifacts.Select(
                [],
                [plan],
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z"));
        }
        else
        {
            Assert.IsEmpty(TestResultArtifacts.Select(
                [],
                [plan],
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z"));
        }
    }

    [TestMethod]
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

        Assert.AreEqual("Required", Assert.ContainsSingle(selected).JobName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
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

        Assert.AreEqual("Z interrupted", Assert.ContainsSingle(selected).JobName);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UndefinedConventionValuesCannotRelaxArtifactRequirements(bool invalidFormat)
    {
        var plan = new TestArtifactExpectation(
            "Tests",
            "results",
            invalidFormat ? (TestArtifactFormat)99 : TestArtifactFormat.Trx,
            invalidFormat ? TestEvidencePolicy.Required : (TestEvidencePolicy)99);

        var error = Assert.ThrowsExactly<ValidationException>(() => TestResultArtifacts.Select(
            [],
            [plan],
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z"));

        Assert.AreEqual("Workflow conventions returned an invalid test artifact plan: job='Tests' artifact='results'", error.Message);
    }

    [TestMethod]
    public void MissingArtifactDiagnosticsKeepContextBoundedAndRedacted()
    {
        var plan = new TestArtifactExpectation(
            "Tests token=secret\n::error::injected",
            "results-" + new string('x', count: 1000),
            TestArtifactFormat.Trx,
            TestEvidencePolicy.Required);

        var error = Assert.ThrowsExactly<ValidationException>(() => TestResultArtifacts.Select(
            [],
            [plan],
            "2026-09-04T12:00:00Z",
            "2026-09-04T12:02:00Z"));

        Assert.Contains("token=[REDACTED]", error.Message, StringComparison.Ordinal);
        Assert.Contains("artifact=", error.Message, StringComparison.Ordinal);
        Assert.ContainsSingle(error.Message.Split('\n'));
        Assert.IsInRange(1, 500, error.Message.Length);
    }
}
