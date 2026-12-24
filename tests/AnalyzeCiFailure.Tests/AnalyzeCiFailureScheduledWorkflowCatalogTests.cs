// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AnalyzeCiFailure;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>Checks that the scheduled-workflow catalogue drives admission and artifact selection, and stays aligned with its triggers.</summary>
public sealed partial class AnalyzeCiFailureScheduledWorkflowCatalogTests
{
    private static readonly string s_analyzerWorkflow = Path.Combine(RepoRoot.Path, ".github", "workflows", "analyze-ci-failure.md");

    // gh-aw frontmatter cannot read the catalogue, so a workflow added to only one side would either never trigger
    // analysis or be admitted and then rejected as an unsupported scope.
    [Fact]
    public void CatalogueNamesMatchBothAnalyzerTriggerLists()
    {
        var markdown = File.ReadAllText(s_analyzerWorkflow);
        var expected = ScheduledWorkflowCatalog.Entries.Select(entry => entry.Name).Order(StringComparer.Ordinal).ToArray();

        // workflows: ["CI", "Outerloop Tests", ...]
        var triggerNames = ReadJsonStringArray(WorkflowRunNamesRegex().Match(markdown).Groups["names"].Value);
        Assert.Equal(expected.Append("CI").Order(StringComparer.Ordinal), triggerNames.Order(StringComparer.Ordinal));

        // contains(fromJSON('["Outerloop Tests", ...]'), github.event.workflow_run.name)
        var admittedNames = ReadJsonStringArray(ScheduledAdmissionNamesRegex().Match(markdown).Groups["names"].Value);
        Assert.Equal(expected, admittedNames.Order(StringComparer.Ordinal));
    }

    // workflow_run matches the producing workflow by its display name, so a rename silently stops analysis.
    [Fact]
    public void CatalogueNamesMatchEachWorkflowDisplayName()
    {
        Assert.All(ScheduledWorkflowCatalog.Entries, entry =>
        {
            var yaml = File.ReadAllLines(Path.Combine(RepoRoot.Path, entry.Path));
            var name = yaml.Select(line => WorkflowNameRegex().Match(line)).First(match => match.Success).Groups["name"].Value;
            Assert.Equal(entry.Name, name.Trim().Trim('"', '\''));
        });
    }

    [Theory]
    [InlineData(".github/workflows/tests-outerloop.yml", true)]
    [InlineData(".github/workflows/tests-quarantine.yml", true)]
    [InlineData(".github/workflows/deployment-tests.yml", true)]
    [InlineData(".github/workflows/ci.yml", false)]
    [InlineData(".github/workflows/unlisted.yml", false)]
    [InlineData(null, false)]
    public void CatalogueAdmitsOnlyListedScheduledWorkflows(string? path, bool admitted)
    {
        Assert.Equal(admitted, ScheduledWorkflowCatalog.IsSupportedPath(path));
        Assert.Equal(admitted, ScheduledWorkflowCatalog.ForPath(path) is not null);
    }

    [Theory]
    [InlineData("Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "Run deployment test (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "failure",
        "deployment-test-results-Deployment.EndToEnd-AzureSandboxesDeploymentTests")]
    [InlineData("Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "Run deployment test (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "skipped", null)]
    [InlineData("Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "Run deployment test (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", null,
        "deployment-test-results-Deployment.EndToEnd-AzureSandboxesDeploymentTests")]
    [InlineData("Deploy (Deployment.EndToEnd-AzureSandboxesDeploymentTests)", "Azure Login (OIDC)", "failure", null)]
    [InlineData("Provision subscription", "Run deployment test (x)", "failure", null)]
    public void MatrixJobConventionRequiresResultsForStartedOrInterruptedTests(string job, string step, string? conclusion, string? artifact)
    {
        var conventions = ScheduledWorkflowCatalog.ForPath(".github/workflows/deployment-tests.yml")!;
        var plans = conventions.DescribeTestArtifacts(new JsonObject
        {
            ["name"] = job,
            ["steps"] = new JsonArray(new JsonObject { ["name"] = step, ["status"] = conclusion is null ? "in_progress" : "completed", ["conclusion"] = conclusion }),
        }, runAttempt: 1);

        Assert.Equal(artifact is null ? [] : [artifact], plans.Select(plan => plan.ArtifactName));
        Assert.All(plans, plan => Assert.Equal(TestEvidencePolicy.Required, plan.EvidencePolicy));
    }

    [Fact]
    public void NonGatingJobIsNotTreatedAsAFailedProducer()
    {
        var deployment = ScheduledWorkflowCatalog.ForPath(".github/workflows/deployment-tests.yml")!;
        var outerloop = ScheduledWorkflowCatalog.ForPath(".github/workflows/tests-outerloop.yml")!;
        var job = new JsonObject
        {
            ["name"] = "Provision subscription",
            ["steps"] = new JsonArray(new JsonObject { ["name"] = "Azure Login (OIDC)", ["conclusion"] = "failure" }),
        };

        Assert.True(deployment.IsAggregationJob(job));
        Assert.False(outerloop.IsAggregationJob(job));
    }

    [Theory]
    [InlineData("""{"workflows":[{"path":".github/workflows/a.yml"}]}""", "bracket-free titleTag")]
    [InlineData("""{"workflows":[{"path":"a.yml","name":"A","titleTag":"A"}]}""", ".github/workflows/ path")]
    [InlineData("""{"workflows":[{"path":".github/workflows/ci.yml","name":"CI","titleTag":"CI"}]}""", "duplicated or is the CI workflow")]
    [InlineData("""{"workflows":[{"path":".github/workflows/a.yml","name":"A","titleTag":"A"},{"path":".github/workflows/a.yml","name":"B","titleTag":"B"}]}""", "duplicated or is the CI workflow")]
    [InlineData("""{"workflows":[{"path":".github/workflows/a.yml","name":"A","titleTag":"A","testJobs":{"kind":"unknown"}}]}""", "unsupported testJobs kind")]
    [InlineData("""{"workflows":[{"path":".github/workflows/a.yml","name":"A","titleTag":"A","testJobs":{"kind":"reusable-run-tests"}}]}""", "missing a field required by its kind")]
    [InlineData("""{"workflows":[{"path":".github/workflows/a.yml","name":"A","titleTag":"A","testJobs":{"kind":"matrix-job-artifact","jobName":"J"}}]}""", "missing a field required by its kind")]
    public void MalformedCatalogueFailsInsteadOfDroppingAWorkflow(string json, string diagnostic)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ScheduledWorkflowCatalog.Parse(JsonNode.Parse(json)));
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    private static string[] ReadJsonStringArray(string json)
        => JsonNode.Parse(json)!.AsArray().Select(node => node!.GetValue<string>()).ToArray();

    [GeneratedRegex(@"^\s*workflows:\s*(?<names>\[[^\]]*\])", RegexOptions.Multiline)]
    private static partial Regex WorkflowRunNamesRegex();

    [GeneratedRegex(@"contains\(fromJSON\('(?<names>\[[^\]]*\])'\),\s*github\.event\.workflow_run\.name\)")]
    private static partial Regex ScheduledAdmissionNamesRegex();

    [GeneratedRegex(@"^name:\s*(?<name>.+)$")]
    private static partial Regex WorkflowNameRegex();
}
