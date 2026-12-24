// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AnalyzeCiFailure.CiFailureJson;

namespace AnalyzeCiFailure;

/// <summary>How a scheduled workflow's failed jobs map to structured test-result artifacts.</summary>
internal enum ScheduledTestJobKind
{
    /// <summary>The workflow has no structured test results; failures are diagnosed from job logs.</summary>
    None,

    /// <summary>
    /// Jobs come from the reusable run-tests.yml workflow under one caller job, for example
    /// "outerloop_tests / Cli / Cli (macos-latest)", and upload "logs-&lt;short&gt;-&lt;runner&gt;".
    /// </summary>
    ReusableRunTests,

    /// <summary>
    /// A matrix job named "&lt;jobName&gt; (&lt;key&gt;)" runs a test step and uploads "&lt;artifactPrefix&gt;&lt;key&gt;".
    /// </summary>
    MatrixJobArtifact,
}

/// <summary>Declares how one scheduled workflow is admitted and how its test artifacts are located.</summary>
internal sealed record ScheduledWorkflowEntry(
    string Path,
    string Name,
    string TitleTag,
    IReadOnlyList<string> NonGatingJobs,
    ScheduledTestJobKind TestJobKind,
    string? JobPrefix,
    string? JobName,
    string? TestStepPrefix,
    string? ArtifactPrefix);

/// <summary>
/// Reads the embedded scheduled-workflows.json catalogue. Adding a scheduled workflow to analysis is a catalogue
/// entry plus the matching workflow_run names in analyze-ci-failure.md, not a new code path.
/// </summary>
internal static class ScheduledWorkflowCatalog
{
    internal const string ResourceName = "AnalyzeCiFailure.Workflows.scheduled-workflows.json";

    private static readonly Lazy<IReadOnlyList<ScheduledWorkflowEntry>> s_entries = new(() =>
    {
        using var stream = typeof(ScheduledWorkflowCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{ResourceName}'.");
        return Parse(JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }));
    });

    internal static IReadOnlyList<ScheduledWorkflowEntry> Entries => s_entries.Value;

    internal static bool IsSupportedPath(string? path) => Find(path) is not null;

    internal static IGitHubWorkflowConventions? ForPath(string? path)
        => Find(path) is { } entry ? new AspireScheduledWorkflowConventions(entry) : null;

    internal static ScheduledWorkflowEntry? EntryForPath(string? path) => Find(path);

    private static ScheduledWorkflowEntry? Find(string? path)
        => path is null ? null : Entries.FirstOrDefault(entry => entry.Path == path);

    // The catalogue is trusted tool content, so malformed entries are programming errors that must fail every
    // invocation rather than silently dropping a workflow from analysis.
    internal static IReadOnlyList<ScheduledWorkflowEntry> Parse(JsonNode? root)
    {
        if (root?["workflows"] is not JsonArray workflows)
        {
            throw new InvalidOperationException("Scheduled workflow catalogue must contain a 'workflows' array.");
        }

        var entries = new List<ScheduledWorkflowEntry>();
        foreach (var node in workflows)
        {
            if (node is not JsonObject workflow ||
                Text(workflow["path"]) is not { Length: > 0 } path || !path.StartsWith(".github/workflows/", StringComparison.Ordinal) ||
                Text(workflow["name"]) is not { Length: > 0 } name ||
                Text(workflow["titleTag"]) is not { Length: > 0 } titleTag || titleTag.IndexOfAny(['[', ']', '\n', '\r']) >= 0)
            {
                throw new InvalidOperationException("Each scheduled workflow needs a .github/workflows/ path, a name and a bracket-free titleTag.");
            }
            if (path == AspireCiWorkflowConventions.CiWorkflowPath || entries.Any(entry => entry.Path == path || entry.Name == name))
            {
                throw new InvalidOperationException($"Scheduled workflow '{path}' is duplicated or is the CI workflow.");
            }

            var nonGating = (workflow["nonGatingJobs"] as JsonArray ?? []).Select(job => Text(job) is { Length: > 0 } jobName
                ? jobName : throw new InvalidOperationException($"'{path}' has an empty non-gating job name.")).ToArray();
            var testJobs = workflow["testJobs"] as JsonObject;
            var kind = Text(testJobs?["kind"]) switch
            {
                null when testJobs is null => ScheduledTestJobKind.None,
                "reusable-run-tests" => ScheduledTestJobKind.ReusableRunTests,
                "matrix-job-artifact" => ScheduledTestJobKind.MatrixJobArtifact,
                var other => throw new InvalidOperationException($"'{path}' has unsupported testJobs kind '{other}'."),
            };
            var entry = new ScheduledWorkflowEntry(path, name, titleTag, nonGating, kind,
                Text(testJobs?["jobPrefix"]), Text(testJobs?["jobName"]), Text(testJobs?["testStepPrefix"]), Text(testJobs?["artifactPrefix"]));
            var complete = kind switch
            {
                ScheduledTestJobKind.ReusableRunTests => entry.JobPrefix is { Length: > 0 },
                ScheduledTestJobKind.MatrixJobArtifact => entry.JobName is { Length: > 0 } &&
                    entry.TestStepPrefix is { Length: > 0 } && entry.ArtifactPrefix is { Length: > 0 },
                _ => true,
            };
            if (!complete)
            {
                throw new InvalidOperationException($"'{path}' testJobs is missing a field required by its kind.");
            }
            entries.Add(entry);
        }
        return entries;
    }
}

/// <summary>Recognizes a catalogued scheduled workflow's test jobs without treating non-gating jobs as failures.</summary>
internal sealed partial class AspireScheduledWorkflowConventions(ScheduledWorkflowEntry entry) : IGitHubWorkflowConventions
{
    public string WorkflowPath => entry.Path;

    public bool IsAggregationJob(JsonObject job)
        => AspireCiWorkflowConventions.OnlyPropagatesDependencyFailure(job) ||
            entry.NonGatingJobs.Contains(Text(job["name"]) ?? "", StringComparer.Ordinal);

    public IReadOnlyList<TestArtifactExpectation> DescribeTestArtifacts(JsonObject job, int runAttempt) => entry.TestJobKind switch
    {
        ScheduledTestJobKind.ReusableRunTests => DescribeReusableRunTests(job),
        ScheduledTestJobKind.MatrixJobArtifact => DescribeMatrixJob(job),
        _ => [],
    };

    private IReadOnlyList<TestArtifactExpectation> DescribeReusableRunTests(JsonObject job)
    {
        var name = Text(job["name"]) ?? "";
        var prefix = entry.JobPrefix + " / ";
        // The runsheet job also uploads logs, but its artifact is not a test result.
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name == prefix + "Generate test runsheet")
        {
            return [];
        }

        // Reusable test jobs are named "<caller> / <project> / <short> (<runner>)", for example
        // "outerloop_tests / Hosting / Hosting (8-core-ubuntu-latest)", and run-tests.yml uploads
        // "logs-<short>-<runner>". Nested reusable jobs such as
        // "outerloop_tests / Build native CLI archives / Build CLI (linux-x64)" have no results upload.
        var match = ReusableTestJobNameRegex().Match(name[prefix.Length..]);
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

    private IReadOnlyList<TestArtifactExpectation> DescribeMatrixJob(JsonObject job)
    {
        // "Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)" uploads
        // "deployment-test-results-Deployment.EndToEnd-AzureSandboxesDeploymentTests" from its test step.
        // An interrupted test step can have status "in_progress" and no conclusion.
        // Only an explicitly skipped test step proves no results were expected.
        var name = Text(job["name"]) ?? "";
        var prefix = entry.JobName + " (";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(')') || name.Length == prefix.Length + 1)
        {
            return [];
        }
        var requiresResults = (job["steps"] as JsonArray ?? []).Any(step =>
            Text(Field(step, "conclusion")) != "skipped" &&
            (Text(Field(step, "name")) ?? "").StartsWith(entry.TestStepPrefix!, StringComparison.Ordinal));
        return requiresResults
            ? [new(name, entry.ArtifactPrefix + name[prefix.Length..^1], TestArtifactFormat.Trx, TestEvidencePolicy.Required)]
            : [];
    }

    [GeneratedRegex(@"^(?<project>[^/]+) / (?<short>[^/()]+) \((?<runner>[^/()]+)\)\z")]
    private static partial Regex ReusableTestJobNameRegex();
}
