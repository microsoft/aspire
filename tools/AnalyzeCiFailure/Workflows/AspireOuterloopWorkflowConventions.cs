// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>Recognizes scheduled Outerloop test jobs and their result artifacts.</summary>
internal sealed partial class AspireOuterloopWorkflowConventions : IGitHubWorkflowConventions
{
    internal const string Path = ".github/workflows/tests-outerloop.yml";

    public string WorkflowPath => Path;

    public bool IsAggregationJob(JsonObject job)
        => AspireCiWorkflowConventions.OnlyPropagatesDependencyFailure(job);

    public IReadOnlyList<TestArtifactExpectation> DescribeTestArtifacts(JsonObject job, int runAttempt)
    {
        var name = Text(job["name"]) ?? "";
        // Reusable test jobs are named "outerloop_tests / Cli / Cli (macos-latest)".
        // The runsheet also uploads logs, but its artifact is not a test result.
        if (!name.StartsWith("outerloop_tests / ", StringComparison.Ordinal) ||
            name == "outerloop_tests / Generate test runsheet")
        {
            return [];
        }

        var match = TestJobNameRegex().Match(name);
        if (!match.Success || match.Groups["project"].Value != match.Groups["short"].Value)
        {
            if ((job["steps"] as JsonArray ?? []).Any(step => Text(Field(step, "name")) == AspireCiWorkflowConventions.ResultsUploadStep))
            {
                throw new ValidationException("failed test job name does not match the artifact naming contract: " +
                    Display(DiagnosticTextSanitizer.Sanitize(name, limit: 500)));
            }
            return [];
        }

        return [new(name, $"logs-{match.Groups["short"].Value}-{match.Groups["runner"].Value}",
            TestArtifactFormat.Trx, AspireCiWorkflowConventions.ReusableTestEvidencePolicy(job))];
    }

    [GeneratedRegex(@"^outerloop_tests / (?<project>[^/]+) / (?<short>[^/()]+) \((?<runner>[^/()]+)\)\z")]
    private static partial Regex TestJobNameRegex();
}
