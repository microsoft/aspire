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

    public string WorkflowPath => CiWorkflowPath;

    // Match an All-TestResults entry to a producing job's runner and short name.
    // Return 0 for no match, otherwise the short-name length so the caller can
    // prefer Hosting-2 over Hosting for Hosting-2_*.trx; tied matches stay ambiguous.
    internal static int GetMatchingTestShortNameLength(TestArtifactExpectation plan, string entry)
    {
        var match = TestArtifactJobNameRegex().Match(plan.JobName);
        if (plan.Format != TestArtifactFormat.Trx || !match.Success)
        {
            return 0;
        }
        // All-TestResults retains runner/testresults/<short>_<TFM>_<time>.trx,
        // plus <short>.trx (CLI tests) and <short>-<class>.trx (template batches).
        var prefix = match.Groups["runner"].Value + "/testresults/";
        if (!entry.StartsWith(prefix, StringComparison.Ordinal))
        {
            return 0;
        }
        var name = entry[prefix.Length..];
        var shortName = match.Groups["short"].Value;
        return !name.Contains('/') && (name == shortName + ".trx" ||
            name.StartsWith(shortName + "_", StringComparison.Ordinal) ||
            name.StartsWith(shortName + "-", StringComparison.Ordinal)) ? shortName.Length : 0;
    }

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
            // A job that failed before running tests, e.g. at "Build test project" after a compile error, produces
            // no TRX files, so its logs artifact is optional. A broad compile error fails dozens of test jobs, and
            // requiring their logs would exceed the download budget and skip the analysis entirely. Require results
            // unless the test-execution steps from run-tests.yml are present and were all skipped; a missing step
            // list or an interrupted step leaves the job ambiguous.
            var testSteps = steps.Where(step => TestExecutionStepNameRegex().IsMatch(Text(Field(step, "name")) ?? "")).ToArray();
            var testsNeverRan = testSteps.Length > 0 && testSteps.All(step => Text(Field(step, "conclusion")) == "skipped");

            return [new(
                name,
                $"logs-{match.Groups["short"].Value}-{match.Groups["runner"].Value}",
                TestArtifactFormat.Trx,
                testsNeverRan ? TestEvidencePolicy.OptionalDiagnostics : TestEvidencePolicy.Required)];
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

    [GeneratedRegex(@"^Tests / (No-package tests|Package tests - (Linux|Windows|macOS)|CLI archive tests)( \(| / )")]
    private static partial Regex RequiredTestJobNameRegex();

    // Matches run-tests.yml steps such as "Run tests (Windows)" and "Run nuget dependent tests (Linux/macOS)".
    [GeneratedRegex(@"^Run (nuget dependent )?tests \(")]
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
