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

    /// <summary>
    /// Branches whose CI pushes are analyzed and published as cause issues: main and servicing branches such as
    /// release/13.2. Pull-request runs are analyzed separately whatever their head branch.
    /// </summary>
    internal static bool IsTrackedPushBranch(string? branch)
        => branch == "main" || branch is { Length: > 8 } && branch.StartsWith("release/", StringComparison.Ordinal);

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
                ReusableTestEvidencePolicy(job))];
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

    /// <summary>The evidence policy for a run-tests.yml job, shared by CI and catalogued scheduled workflows.</summary>
    internal static TestEvidencePolicy ReusableTestEvidencePolicy(JsonObject job)
        => TestsWereSkippedAfterFailure(job, job["steps"] as JsonArray ?? [])
            ? TestEvidencePolicy.OptionalDiagnostics : TestEvidencePolicy.Required;

    internal static bool OnlyPropagatesDependencyFailure(JsonObject job)
    {
        var failedSteps = (job["steps"] as JsonArray ?? [])
            .Where(step => Text(Field(step, "conclusion")) is "failure" or "cancelled" or "timed_out").ToArray();
        return failedSteps.Length > 0 &&
            failedSteps.All(step => Text(Field(step, "name")) is "Fail if any dependency failed" or "Check dependent jobs failed");
    }

    private static bool TestsWereSkippedAfterFailure(JsonObject job, JsonArray steps)
    {
        if (Text(job["status"]) != "completed" || !IsFailureOrInterruption(Text(job["conclusion"])) ||
            steps.Any(step => Text(Field(step, "status")) != "completed" ||
                !IsKnownStepConclusion(Text(Field(step, "conclusion"))) ||
                Field(step, "number") is not JsonValue number || !number.TryGetValue<int>(out var value) || value <= 0))
        {
            return false;
        }

        // Require the complete execution-step inventory from run-tests.yml. Missing or
        // renamed steps cannot prove non-execution. GitHub gives skipped steps a
        // started_at too: {"status":"completed","conclusion":"skipped",...}.
        var tests = steps.Where(step => Text(Field(step, "name")) is
            "Run tests (Linux/macOS)" or "Run tests (Windows)" or
            "Run nuget dependent tests (Linux/macOS)" or "Run nuget dependent tests (Windows)").ToArray();
        if (tests.Length != 4 || tests.Select(step => Text(Field(step, "name"))).Distinct().Count() != 4 ||
            steps.Any(step => Text(Field(step, "conclusion")) != "skipped" && IsTestExecutionOrUnnamed(step)) ||
            steps.Select(step => Field(step, "number")!.GetValue<int>()).Distinct().Count() != steps.Count)
        {
            return false;
        }

        var firstTest = tests.Min(step => Field(step, "number")!.GetValue<int>());

        // A later diagnostics upload can fail even when setup prevented test execution.
        return steps.Any(step => IsFailureOrInterruption(Text(Field(step, "conclusion"))) &&
            Field(step, "number")!.GetValue<int>() < firstTest);
    }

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
