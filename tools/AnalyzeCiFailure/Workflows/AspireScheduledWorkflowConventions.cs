// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Recognizes scheduled producers without treating non-gating tests or automation as test failures.</summary>
internal sealed class AspireScheduledWorkflowConventions(string workflowPath) : IGitHubWorkflowConventions
{
    public string WorkflowPath => workflowPath;

    internal static bool IsSupportedPath(string? path) => path is
        AspireOuterloopWorkflowConventions.Path or
        ".github/workflows/tests-quarantine.yml" or
        ".github/workflows/tests-daily-smoke.yml" or
        ".github/workflows/deployment-tests.yml" or
        ".github/workflows/update-actionlint.yml";

    internal static IGitHubWorkflowConventions? ForPath(string? path) => path switch
    {
        AspireOuterloopWorkflowConventions.Path => new AspireOuterloopWorkflowConventions(),
        not null when IsSupportedPath(path) => new AspireScheduledWorkflowConventions(path),
        _ => null,
    };

    public bool IsAggregationJob(JsonObject job)
        => new AspireCiWorkflowConventions().IsAggregationJob(job) ||
            WorkflowPath == ".github/workflows/tests-quarantine.yml" &&
                Text(job["name"]) == "quarantine_tests / Final Results" ||
            WorkflowPath == ".github/workflows/deployment-tests.yml" &&
                Text(job["name"]) == "Provision subscription";

    public IReadOnlyList<TestArtifactExpectation> DescribeTestArtifacts(JsonObject job, int runAttempt)
    {
        var name = Text(job["name"]) ?? "";
        var steps = (job["steps"] as JsonArray ?? []).Where(step =>
            Text(Field(step, "conclusion")) is "success" or "failure" or "cancelled" or "timed_out").ToArray();
        // Quarantine outcomes are deliberately non-gating; a red job there is
        // infrastructure, even when its archive also contains known failing tests.
        // Actionlint has no structured tests. Both are diagnosed from jobs and logs.
        if (WorkflowPath == ".github/workflows/tests-daily-smoke.yml" &&
            name.StartsWith("CLI Smoke Test (", StringComparison.Ordinal) && name.EndsWith(')') &&
            steps.Any(step => Text(Field(step, "name")) == "Run smoke tests against daily build"))
        {
            return [new(name, $"smoke-test-results-{name["CLI Smoke Test (".Length..^1]}",
                TestArtifactFormat.Trx, TestEvidencePolicy.Required)];
        }
        // Matrix shortname "Deployment.EndToEnd-AzureSandboxesDeploymentTests"
        // appears in both "Deploy (<shortname>)" and "deployment-test-results-<shortname>".
        if (WorkflowPath == ".github/workflows/deployment-tests.yml" &&
            name.StartsWith("Deploy (", StringComparison.Ordinal) && name.EndsWith(')') &&
            steps.Any(step => (Text(Field(step, "name")) ?? "").StartsWith("Run deployment test (", StringComparison.Ordinal)))
        {
            return [new(name, $"deployment-test-results-{name["Deploy (".Length..^1]}",
                TestArtifactFormat.Trx, TestEvidencePolicy.Required)];
        }

        return [];
    }
}
