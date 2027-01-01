// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Recognizes Aspire CI jobs and their required, optional and interrupted-execution result artifacts.</summary>
internal sealed partial class AspireCiWorkflowConventions : IGitHubWorkflowConventions
{
    internal const string ResultsUploadStep = "Upload logs, and test results";
    internal const string ExtensionTestStep = "Run extension E2E tests";
    internal const string FinalResultsJob = "Final Results";
    internal const string CiWorkflowPath = ".github/workflows/ci.yml";

    private const string WindowsTestStep = "Run tests (Windows)";
    private const string WindowsPackageTestStep = "Run nuget dependent tests (Windows)";
    private const string MarkIgnoredResultsStep = "Mark ignored test results";
    private const string VerifyIgnoredResultsStep = "Verify test results exist";
    private const string WindowsProcessInitializationError = "Process completed with exit code -1073741502.";

    public string WorkflowPath => CiWorkflowPath;

    public bool IsAggregationJob(JsonObject job)
    {
        if (Text(job["name"]) == FinalResultsJob)
        {
            return true;
        }
        var firstFailure = (job["steps"] as JsonArray ?? [])
            .FirstOrDefault(step => Text(Field(step, "conclusion")) is "failure" or "cancelled" or "timed_out");

        return firstFailure is not null && AggregationStepNameRegex().IsMatch(Text(Field(firstFailure, "name")) ?? "");
    }

    public IReadOnlyList<TestArtifactExpectation> DescribeTestArtifacts(JsonObject job, int runAttempt)
    {
        var name = Text(job["name"]);
        if (name is null)
        {
            return [];
        }
        var steps = job["steps"] as JsonArray ?? [];
        var required = steps.Any(step => Text(Field(step, "name")) == ResultsUploadStep) ||
            RequiredTestJobNameRegex().IsMatch(name);
        var extension = ExtensionTestJobNameRegex().IsMatch(name);
        if (!required && !extension)
        {
            return [];
        }

        // Reusable workflow jobs appear as "... / Infrastructure (ubuntu-latest)".
        // Their logs artifacts are "logs-Infrastructure-ubuntu-latest"; extension
        // artifacts instead contain a runtime ID, shard and explicit attempt.
        var match = (required ? TestArtifactJobNameRegex() : ExtensionArtifactJobNameRegex()).Match(name);
        if (!match.Success)
        {
            throw new ValidationException("failed test job name does not match the artifact naming contract: " +
                Display(DiagnosticTextSanitizer.Sanitize(name, limit: 500)));
        }
        if (required)
        {
            // A broad compile failure can skip dozens of test jobs. Requiring their logs would
            // exhaust the download budget even though they never produced TRX files.
            return [new(
                name,
                $"logs-{match.Groups["short"].Value}-{match.Groups["runner"].Value}",
                TestArtifactFormat.Trx,
                TestsWereSkippedAfterFailure(job, steps)
                    ? TestEvidencePolicy.OptionalDiagnostics : TestEvidencePolicy.Required)];
        }

        var interrupted = !steps.Any(step => Text(Field(step, "conclusion")) == "failure") ||
            steps.Any(step => Text(Field(step, "status")) == "in_progress") ||
            steps.Any(step => Text(Field(step, "name")) == ExtensionTestStep &&
                Text(Field(step, "conclusion")) is "cancelled" or "timed_out");

        // Extension diagnostics are optional after setup failure or completed tests,
        // but runner loss/cancelled tests must not be interpreted as zero failures.
        return [new(
            name,
            $"extension-e2e-diagnostics-{(match.Groups["os"].Value == "Windows" ? "win-x64" : "linux-x64")}-{match.Groups["shard"].Value}-attempt{runAttempt}",
            TestArtifactFormat.Mocha,
            interrupted
                ? TestEvidencePolicy.RequiredForInterruptedExecution : TestEvidencePolicy.OptionalDiagnostics)];
    }

    public bool IsPostTestUploadFailure(JsonObject job, JsonArray annotations)
    {
        var match = TestArtifactJobNameRegex().Match(Text(job["name"]) ?? "");
        if (!match.Groups["runner"].Value.StartsWith("windows-", StringComparison.Ordinal) ||
            Text(job["conclusion"]) != "failure" || job["steps"] is not JsonArray steps ||
            !HasCompletedStepInventory(job, steps) || steps.Any(step => string.IsNullOrWhiteSpace(Text(Field(step, "name")))))
        {
            return false;
        }

        var testSteps = KnownTestSteps(steps);
        var executed = steps.Where(step => IsTestExecutionOrUnnamed(step) && Text(Field(step, "conclusion")) != "skipped").ToArray();
        var upload = steps.Where(step => Text(Field(step, "name")) == ResultsUploadStep).ToArray();
        if (!HasCompleteTestInventory(testSteps) ||
            executed is not [var test] || Text(Field(test, "name")) is not (WindowsTestStep or WindowsPackageTestStep) ||
            Text(Field(test, "conclusion")) != "success" ||
            upload is not [var uploadStep] || Text(Field(uploadStep, "conclusion")) != "failure" ||
            !WasSkipped(MarkIgnoredResultsStep) || !WasSkipped(VerifyIgnoredResultsStep))
        {
            return false;
        }

        // An exit-code annotation by itself could come from a test or setup step. The
        // step timeline must show only failures after the successful test execution.
        var testNumber = StepNumber(test);
        if (steps.Any(step => IsFailureOrInterruption(Text(Field(step, "conclusion"))) &&
            (StepNumber(step) <= testNumber || Text(Field(step, "conclusion")) != "failure")))
        {
            return false;
        }

        var errors = annotations.Where(annotation => Text(Field(annotation, "annotation_level")) == "failure").ToArray();
        return errors.Length > 0 && errors.All(annotation => Text(Field(annotation, "message")) == WindowsProcessInitializationError);

        // With ignored outcomes enabled, a successful shell step would not prove the tests passed.
        bool WasSkipped(string name) => steps.Where(step => Text(Field(step, "name")) == name).ToArray()
            is [var step] && Text(Field(step, "conclusion")) == "skipped";
    }

    private static bool TestsWereSkippedAfterFailure(JsonObject job, JsonArray steps)
    {
        if (!IsFailureOrInterruption(Text(job["conclusion"])) || !HasCompletedStepInventory(job, steps))
        {
            return false;
        }

        var tests = KnownTestSteps(steps);
        if (!HasCompleteTestInventory(tests) ||
            steps.Any(step => Text(Field(step, "conclusion")) != "skipped" && IsTestExecutionOrUnnamed(step)))
        {
            return false;
        }

        var firstTest = tests.Min(StepNumber);

        // A later diagnostics upload can fail even when setup prevented test execution.
        return steps.Any(step => IsFailureOrInterruption(Text(Field(step, "conclusion"))) && StepNumber(step) < firstTest);
    }

    private static bool HasCompletedStepInventory(JsonObject job, JsonArray steps) =>
        Text(job["status"]) == "completed" &&
        steps.All(step => Text(Field(step, "status")) == "completed" &&
            IsKnownStepConclusion(Text(Field(step, "conclusion"))) &&
            Field(step, "number") is JsonValue number && number.TryGetValue<int>(out var value) && value > 0) &&
        steps.Select(StepNumber).Distinct().Count() == steps.Count;

    // Require all four execution steps from run-tests.yml. GitHub gives skipped steps a
    // started_at too: {"status":"completed","conclusion":"skipped",...}.
    private static JsonNode?[] KnownTestSteps(JsonArray steps) => steps.Where(step => Text(Field(step, "name")) is
        "Run tests (Linux/macOS)" or WindowsTestStep or
        "Run nuget dependent tests (Linux/macOS)" or WindowsPackageTestStep).ToArray();

    private static bool HasCompleteTestInventory(JsonNode?[] tests) =>
        tests.Length == 4 && tests.Select(step => Text(Field(step, "name"))).Distinct().Count() == 4;

    private static int StepNumber(JsonNode? step) => Field(step, "number")!.GetValue<int>();

    private static bool IsKnownStepConclusion(string? conclusion) =>
        conclusion is "success" or "skipped" || IsFailureOrInterruption(conclusion);

    private static bool IsFailureOrInterruption(string? conclusion) =>
        conclusion is "failure" or "cancelled" or "timed_out";

    private static bool IsTestExecutionOrUnnamed(JsonNode? step)
    {
        var name = Text(Field(step, "name"));
        return string.IsNullOrWhiteSpace(name) || TestExecutionStepNameRegex().IsMatch(name);
    }

    [GeneratedRegex(@"^Tests / (No-package tests|Package tests - (Linux|Windows|macOS)|CLI archive tests)( \(| / )")]
    private static partial Regex RequiredTestJobNameRegex();

    [GeneratedRegex(@"^Run (nuget dependent )?tests(?:\z| \()")]
    private static partial Regex TestExecutionStepNameRegex();

    [GeneratedRegex(@"^(Fail if|Check ).*(depend|failed)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AggregationStepNameRegex();

    [GeneratedRegex(@"(^| / )VS Code extension E2E( \(|$)")]
    private static partial Regex ExtensionTestJobNameRegex();

    [GeneratedRegex(@"(^| / )(?<short>[^/]+) \((?<runner>[^()]*)\)\z")]
    private static partial Regex TestArtifactJobNameRegex();

    [GeneratedRegex(@"(^| / )VS Code extension E2E \((?<os>Windows|Linux), (?<shard>[^()]+)\)\z")]
    private static partial Regex ExtensionArtifactJobNameRegex();
}
