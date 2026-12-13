// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for .github/workflows/auto-rerun-transient-ci-failures.js.
/// </summary>
public sealed class AutoRerunTransientCiFailuresTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TemporaryWorkspace _workspace;
    private readonly string _repoRoot;
    private readonly string _harnessPath;
    private readonly ITestOutputHelper _output;

    public AutoRerunTransientCiFailuresTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _repoRoot = RepoRoot.Path;
        _harnessPath = Path.Combine(_repoRoot, "tests", "Infrastructure.Tests", "WorkflowScripts", "auto-rerun-transient-ci-failures.harness.js");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["node"])]
    public async Task DispatcherAttemptCapPreventsJobReadsAndWrites()
    {
        JsonElement result = await InvokeHarnessAsync<JsonElement>(
            "dispatchWorkflow",
            new
            {
                execute = true,
                workflowRun = new
                {
                    id = 123,
                    name = "CI",
                    @event = "push",
                    conclusion = "failure",
                    run_attempt = 2,
                    head_branch = "main",
                    html_url = "https://github.com/microsoft/aspire/actions/runs/123"
                }
            });

        Assert.False(result.GetProperty("analysis").GetProperty("executionEligible").GetBoolean());
        Assert.Empty(result.GetProperty("requests").EnumerateArray());
        Assert.Contains(
            result.GetProperty("messages").EnumerateArray(),
            message => message.GetString()?.Contains("attempt", StringComparison.OrdinalIgnoreCase) is true);
        Assert.Contains(
            result.GetProperty("events").EnumerateArray(),
            e => e.GetProperty("type").GetString() == "raw" &&
                e.GetProperty("text").GetString()?.Contains("attempt", StringComparison.OrdinalIgnoreCase) is true);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DispatcherMainPolicyRunsFreshnessChecksBeforeWriting()
    {
        object run = new
        {
            id = 123,
            name = "CI",
            @event = "push",
            conclusion = "failure",
            run_attempt = 1,
            run_number = 7,
            workflow_id = 42,
            path = ".github/workflows/ci.yml",
            head_branch = "main",
            head_sha = "main-sha",
            html_url = "https://github.com/microsoft/aspire/actions/runs/123"
        };
        JsonElement result = await InvokeHarnessAsync<JsonElement>(
            "dispatchWorkflow",
            new
            {
                workflowRun = run,
                execute = true,
                jobs = new[]
                {
                    new
                    {
                        id = 11,
                        name = "Build packages",
                        conclusion = "failure",
                        check_run_url = "https://api.github.com/repos/microsoft/aspire/check-runs/99",
                        steps = Array.Empty<object>()
                    }
                },
                annotations = new[] { new { message = "The hosted runner lost communication with the server." } },
                currentRun = run,
                currentMainSha = "main-sha",
                mainWorkflowRuns = new[] { new { id = 123, run_number = 7 } }
            });

        JsonElement analysis = result.GetProperty("analysis");
        Assert.Equal("main", analysis.GetProperty("policy").GetString());
        Assert.True(analysis.GetProperty("executionEligible").GetBoolean());
        Assert.Collection(
            result.GetProperty("analysisRequests").EnumerateArray(),
            r => Assert.Equal("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}/jobs", r.GetProperty("route").GetString()),
            r => Assert.Equal("GET /repos/{owner}/{repo}/check-runs/{check_run_id}/annotations", r.GetProperty("route").GetString()));
        Assert.Collection(
            result.GetProperty("requests").EnumerateArray().Skip(2),
            r => Assert.Equal("GET /repos/{owner}/{repo}/actions/runs/{run_id}", r.GetProperty("route").GetString()),
            r => Assert.Equal("GET /repos/{owner}/{repo}/git/ref/{ref}", r.GetProperty("route").GetString()),
            r => Assert.Equal("GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}/runs", r.GetProperty("route").GetString()),
            r => Assert.Equal("GET /repos/{owner}/{repo}/git/ref/{ref}", r.GetProperty("route").GetString()),
            r => Assert.Equal("GET /repos/{owner}/{repo}/actions/runs/{run_id}", r.GetProperty("route").GetString()),
            r => Assert.Equal("POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs", r.GetProperty("route").GetString()));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DispatcherMainAllowlistVetoReportsLogAndSummary()
    {
        JsonElement result = await InvokeHarnessAsync<JsonElement>(
            "dispatchWorkflow",
            new
            {
                workflowRun = new
                {
                    id = 123,
                    name = "CI",
                    @event = "push",
                    status = "completed",
                    conclusion = "failure",
                    run_attempt = 1,
                    run_number = 7,
                    workflow_id = 42,
                    path = ".github/workflows/ci.yml",
                    head_branch = "main",
                    head_sha = "main-sha",
                    html_url = "https://github.com/microsoft/aspire/actions/runs/123"
                },
                jobs = new[]
                {
                    new
                    {
                        id = 11,
                        name = "Tests / No-package tests / Hosting-6 (ubuntu-latest)",
                        conclusion = "failure",
                        check_run_url = "https://api.github.com/repos/microsoft/aspire/check-runs/99",
                        steps = new[] { new { name = "Run tests (Linux/macOS)", conclusion = "failure" } }
                    }
                },
                annotations = new[] { new { message = "A deterministic test assertion failed." } }
            });

        Assert.False(result.GetProperty("analysis").GetProperty("executionEligible").GetBoolean());
        Assert.Contains(
            result.GetProperty("messages").EnumerateArray(),
            message => message.GetString()?.Contains(
                "narrow current-main transient infrastructure allowlist",
                StringComparison.Ordinal) is true);
        Assert.DoesNotContain(
            result.GetProperty("messages").EnumerateArray(),
            message => message.GetString()?.Contains("Failed to fetch logs", StringComparison.Ordinal) is true);
        Assert.Contains(
            result.GetProperty("events").EnumerateArray(),
            e => e.GetProperty("type").GetString() == "heading" &&
                e.GetProperty("text").GetString() == "Rerun skipped");
    }

    [Theory]
    [InlineData("workflow_run", "push", "main", "completed", "failure", "main")]
    [InlineData("workflow_run", "pull_request", "feature", "completed", "failure", null)]
    [InlineData("workflow_dispatch", "push", "main", "completed", "failure", null)]
    [InlineData("workflow_run", "push", "release/13", "completed", "failure", null)]
    [InlineData("workflow_run", "schedule", "main", "completed", "failure", null)]
    [InlineData("workflow_run", "push", "main", "completed", "success", null)]
    [RequiresTools(["node"])]
    public async Task DispatcherSelectsPolicyFromTrustedRunContext(
        string eventName, string sourceEvent, string branch, string status, string? conclusion, string? expectedPolicy)
    {
        string? policy = await InvokeHarnessAsync<string?>(
            "selectPolicy",
            new
            {
                eventName,
                owner = "microsoft",
                repo = "aspire",
                workflowRun = new { name = "CI", @event = sourceEvent, head_branch = branch, status, conclusion }
            });

        Assert.Equal(expectedPolicy, policy);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DispatcherRejectsAutomaticMainRunsOutsideAspireRepository()
    {
        string? policy = await InvokeHarnessAsync<string?>(
            "selectPolicy",
            new
            {
                eventName = "workflow_run",
                owner = "microsoft",
                repo = "another-repository",
                workflowRun = new { name = "CI", @event = "push", head_branch = "main", conclusion = "failure" }
            });

        Assert.Null(policy);
    }

    [Theory]
    [InlineData("Hosting-1")]
    [InlineData("Hosting-5")]
    [InlineData("Hosting-6")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRetriesExactHostedRunnerLoss(string hostingShard)
    {
        WorkflowJob job = CreateJob(
            name: $"Tests / No-package tests / {hostingShard} (windows-latest)",
            failedSteps: []);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string>
            {
                ["1"] = "The hosted runner lost communication with the server. Anything in your workflow that terminates the runner process can cause this error."
            });

        Assert.True(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Equal("The job annotation matched GitHub's hosted-runner communication-loss signal.", result.RetryableJobs[0].Reason);
        Assert.Equal([1], result.AnnotationRequestJobIds);
        Assert.Empty(result.LogRequestJobIds);
    }

    [Theory]
    [InlineData("connect: connection refused")]
    [InlineData("Connection reset by peer")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRetriesOnlyNarrowAzureContainerRegistryTransportFailures(string transportFailure)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string>
            {
                ["1"] = $"Get \"https://netaspireci.azurecr.io/v2/aspire/testimage/manifests/latest\": dial tcp 10.0.0.1:443: {transportFailure}"
            });

        Assert.True(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Equal("The job diagnostics matched an Azure Container Registry transport failure.", result.RetryableJobs[0].Reason);
        Assert.Equal([1], result.LogRequestJobIds);
    }

    [Theory]
    [InlineData("HTTP 503")]
    [InlineData("503 Service Unavailable")]
    [InlineData("ServiceUnavailable")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRetriesMicrosoftContainerRegistryOnlyWithServiceUnavailableStatus(string serviceUnavailable)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string>
            {
                ["1"] = $"Head \"https://mcr.microsoft.com/v2/dotnet/aspnet/manifests/latest\": {serviceUnavailable}"
            });

        Assert.True(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Equal("The job diagnostics matched a Microsoft Container Registry service-unavailable response.", result.RetryableJobs[0].Reason);
    }

    [Theory]
    [InlineData("connect: connection refused while contacting netaspireci.azurecr.io/aspire/testimage:latest")]
    [InlineData("ServiceUnavailable response from mcr.microsoft.com/dotnet/aspnet:latest")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRejectsRegistrySignalsWithoutFailedRequest(string jobLogText)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string> { ["1"] = jobLogText });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Theory]
    [InlineData(
        "Get \"https://netaspireci.azurecr.io/v2/aspire/testimage/manifests/latest\": connect: connection refused",
        "The job diagnostics matched an Azure Container Registry transport failure.")]
    [InlineData(
        "Head \"https://mcr.microsoft.com/v2/dotnet/aspnet/manifests/latest\": HTTP 503",
        "The job diagnostics matched a Microsoft Container Registry service-unavailable response.")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRegistryDiagnosticsCanMatchAnnotationsWithoutFetchingLogs(
        string annotationText,
        string expectedReason)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = annotationText });

        Assert.True(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Equal(expectedReason, result.RetryableJobs[0].Reason);
        Assert.Empty(result.LogRequestJobIds);
    }

    [Theory]
    [InlineData("-1073741502")]
    [InlineData("0xC0000142")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRetriesWindowsProcessInitializationFailureOnlyAfterTestsCompleted(string exitCode)
    {
        WorkflowJob job = CreateJob(failedSteps:
        [
            "Check for hang dump files",
            "Upload logs, and test results",
            "Copy CLI E2E recordings for upload",
            "Upload CLI E2E recordings",
            "Generate test results summary",
            "Post Checkout code"
        ], successfulSteps: ["Run tests (Windows)"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = $"Process completed with exit code {exitCode}." });

        Assert.True(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Equal(
            "Post-test/reporting steps 'Check for hang dump files | Upload logs, and test results | Copy CLI E2E recordings for upload | Upload CLI E2E recordings | Generate test results summary | Post Checkout code' matched the Windows process initialization failure signal.",
            result.RetryableJobs[0].Reason);
        Assert.Empty(result.LogRequestJobIds);
    }

    [Theory]
    [InlineData("Run tests")]
    [InlineData("Run tests (Linux/macOS)")]
    [InlineData("Run tests (Windows)")]
    [InlineData("Run nuget dependent tests (Linux/macOS)")]
    [InlineData("Run nuget dependent tests (Windows)")]
    [MemberData(nameof(CurrentMainValidationStepNames))]
    [RequiresTools(["node"])]
    public async Task CurrentMainVetoesRegistryRetriesWhenTestsFailedInTheSameJob(string testStep)
    {
        WorkflowJob job = CreateJob(
            failedSteps: ["Pull container image", testStep]);

        string[] diagnostics =
        [
            "Get \"https://netaspireci.azurecr.io/v2/aspire/testimage/manifests/latest\": connect: connection refused",
            "Head \"https://mcr.microsoft.com/v2/dotnet/aspnet/manifests/latest\": HTTP 503"
        ];
        foreach (string diagnostic in diagnostics)
        {
            foreach (bool useAnnotation in new[] { true, false })
            {
                AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
                    [job],
                    new Dictionary<string, string> { ["1"] = useAnnotation ? diagnostic : "" },
                    new Dictionary<string, string> { ["1"] = useAnnotation ? "" : diagnostic });

                Assert.False(result.RerunEligible, $"{testStep}: {diagnostic} (annotation: {useAnnotation})");
                Assert.Empty(result.RetryableJobs);
                Assert.Single(result.SkippedJobs);
                Assert.Equal([1], result.AnnotationRequestJobIds);
                Assert.Equal([1], result.LogRequestJobIds);
            }
        }
    }

    public static TheoryData<string> CurrentMainValidationStepNames =>
    [
        "Run extension E2E tests",
        "Run Python SDK validation",
        "Run Go SDK validation",
        "Run Java SDK validation",
        "Run Rust SDK validation",
        "Run TypeScript SDK validation",
        "Create starter app and validate startup",
        "Test Native AOT Dashboard",
        "Test Native AOT Dashboard interactivity",
        "Extract and smoke test Native AOT Dashboard",
        "Smoke test packaged CLI"
    ];

    [Theory]
    [MemberData(nameof(CurrentMainValidationStepNames))]
    [RequiresTools(["node"])]
    public async Task CurrentMainValidationSuccessDoesNotEnableWindowsPostTestRetry(string testStep)
    {
        WorkflowJob job = CreateJob(
            failedSteps: ["Check for hang dump files"],
            successfulSteps: [testStep]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code -1073741502." });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Theory]
    [InlineData("Get \"https://netaspireci.azurecr.io/v2/library/redis/manifests/latest\": connect: connection refused")]
    [InlineData("Head \"https://mcr.microsoft.com/v2/dotnet/runtime/manifests/latest\": 503 Service Unavailable")]
    [RequiresTools(["node"])]
    public async Task DispatcherMainVetoesExtensionTestFailureDespiteRegistryDiagnostics(string diagnostic)
    {
        JsonElement result = await InvokeHarnessAsync<JsonElement>(
            "dispatchWorkflow",
            new
            {
                workflowRun = CreateCurrentMainRun(),
                execute = true,
                jobs = new[]
                {
                    CreateJob(name: "Tests / Extension E2E (ubuntu-latest)", failedSteps: ["Run extension E2E tests"]),
                    CreateJob(id: 2, name: "Tests / Final Test Results"),
                    CreateJob(id: 3, name: "Final Results")
                },
                jobLogTextByJobId = new Dictionary<string, string> { ["1"] = diagnostic },
                currentRun = CreateCurrentMainRun(),
                currentMainSha = "main-sha",
                mainWorkflowRuns = new[] { CreateCurrentMainWorkflowRun() }
            });

        JsonElement analysis = result.GetProperty("analysis");
        Assert.Equal("main", analysis.GetProperty("policy").GetString());
        Assert.False(analysis.GetProperty("executionEligible").GetBoolean());
        Assert.Empty(analysis.GetProperty("retryableJobs").EnumerateArray());
        Assert.Equal(
            result.GetProperty("analysisRequests").GetArrayLength(),
            result.GetProperty("requests").GetArrayLength());
    }

    [Theory]
    [InlineData("netaspireci.azurecr.io/aspire/testimage:latest: Operation timed out")]
    [InlineData("CONTAINER1014: failed to pull mcr.microsoft.com/dotnet/aspnet:latest")]
    [InlineData("CONTAINER1014: ServiceUnavailable while pulling docker.io/library/redis:latest")]
    [InlineData("netaspireci.azurecr.io/redis:latest: Connection reset by peer")]
    [InlineData("mcr.microsoft.com/dotnet/aspnet:latest: ServiceUnavailable")]
    [InlineData("Get \"https://docker.io/v2/library/redis/manifests/latest\": connect: connection refused")]
    [InlineData("Get \"https://netaspireci.azurecr.io.example.com/v2/image\": connect: connection refused")]
    [InlineData("Get \"https://netaspireci.azurecr.io/v2/image\": succeeded\nRedis: Connection reset by peer")]
    [InlineData("Get \"https://mcr.microsoft.com/v2/image\": succeeded\nUnrelated endpoint: HTTP 503")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRejectsGenericRegistryAndContainerFailures(string jobLogText)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string> { ["1"] = jobLogText });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Theory]
    [InlineData("netaspireci.azurecr.io", "connect: connection refused", 500, true)]
    [InlineData("netaspireci.azurecr.io", "connect: connection refused", 501, false)]
    [InlineData("mcr.microsoft.com", "HTTP 503", 500, true)]
    [InlineData("mcr.microsoft.com", "HTTP 503", 501, false)]
    [RequiresTools(["node"])]
    public async Task CurrentMainBoundsRegistryRequestErrorDistance(
        string registry, string error, int distance, bool expectedEligible)
    {
        WorkflowJob job = CreateJob(failedSteps: ["Pull container image"]);
        string jobLogText = $"Get \"https://{registry}/v2/image\": {new string(' ', distance)}{error}";

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["1"] = jobLogText });

        Assert.Equal(expectedEligible, result.RerunEligible);
        Assert.Equal(expectedEligible ? 1 : 0, result.RetryableJobs.Length);
        Assert.Equal(expectedEligible ? 0 : 1, result.SkippedJobs.Length);
    }

    [Theory]
    [InlineData("Get \"https://netaspireci.azurecr.io/v2/image\": connect: connection refused")]
    [InlineData("Head \"https://mcr.microsoft.com/v2/image\": HTTP 503")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRejectsRegistryRetriesWithoutFailedStepMetadata(string diagnostic)
    {
        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [CreateJob(failedSteps: [])],
            new Dictionary<string, string> { ["1"] = diagnostic },
            new Dictionary<string, string> { ["1"] = diagnostic });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainDoesNotCorrelateDistantAcrHostnameWithAnotherEndpointsTransportFailure()
    {
        WorkflowJob job = CreateJob(failedSteps: ["Run tests (Linux/macOS)"]);
        string jobLogText =
            $"Successfully authenticated to netaspireci.azurecr.io.{new string('x', 501)}" +
            "Failed to pull docker.io/library/redis:latest: connect: connection refused";

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string> { ["1"] = jobLogText });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainDoesNotCorrelateAnotherEndpointsServiceFailureWithDistantMcrHostname()
    {
        WorkflowJob job = CreateJob(failedSteps: ["Run tests (Linux/macOS)"]);
        string jobLogText =
            $"docker.io/library/redis:latest returned HTTP 503.{new string('x', 501)}" +
            "Successfully pulled mcr.microsoft.com/dotnet/aspnet:latest";

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code 1." },
            new Dictionary<string, string> { ["1"] = jobLogText });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRejectsWindowsProcessInitializationFailureDuringTestExecution()
    {
        WorkflowJob job = CreateJob(failedSteps:
        [
            "Run tests (Windows)",
            "Upload logs, and test results"
        ]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code -1073741502." });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("skipped")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRejectsWindowsProcessInitializationFailureWithoutSuccessfulTests(string testStepState)
    {
        string[] reportingFailures =
        [
            "Upload logs, and test results",
            "Generate test results summary"
        ];
        WorkflowJob job = testStepState switch
        {
            "skipped" => CreateJob(
                failedSteps: reportingFailures,
                skippedSteps: ["Run tests (Windows)"]),
            _ => CreateJob(failedSteps: reportingFailures),
        };

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string> { ["1"] = "Process completed with exit code -1073741502." });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
        Assert.Equal(
            "The job did not match the narrow current-main transient infrastructure allowlist.",
            result.SkippedJobs[0].Reason);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainVetoesWholeRunWhenTransientInfrastructureAndRealTestFailuresAreMixed()
    {
        WorkflowJob infrastructureFailure = CreateJob(
            id: 1,
            name: "Tests / No-package tests / Hosting-6 (windows-latest)",
            failedSteps: []);
        WorkflowJob testFailure = CreateJob(
            id: 2,
            name: "Tests / No-package tests / Sample (ubuntu-latest)",
            failedSteps: ["Run tests (Linux/macOS)"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [infrastructureFailure, testFailure],
            new Dictionary<string, string>
            {
                ["1"] = "The hosted runner lost communication with the server. Anything in your workflow that terminates the runner process can cause this error.",
                ["2"] = "Process completed with exit code 1."
            },
            new Dictionary<string, string>
            {
                ["2"] = "Test Run Failed. Failed: 1."
            });

        Assert.False(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
        Assert.Single(result.SkippedJobs);
        Assert.Equal(2, result.SkippedJobs[0].Id);
    }

    [Theory]
    [InlineData("Final Results")]
    [InlineData("Tests / Final Test Results")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRequiresRealFailedJobsAfterIgnoringAggregateResults(string aggregateJobName)
    {
        WorkflowJob job = CreateJob(name: aggregateJobName, failedSteps: ["Set up job"]);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string>
            {
                ["1"] = "The hosted runner lost communication with the server."
            });

        Assert.False(result.RerunEligible);
        Assert.Empty(result.FailedJobs);
        Assert.Empty(result.RetryableJobs);
        Assert.Empty(result.SkippedJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainPreservesRetryableJobCapForStrictWholeRunEligibility()
    {
        WorkflowJob[] jobs = Enumerable.Range(1, 6)
            .Select(id => CreateJob(
                id: id,
                name: $"Tests / No-package tests / Sample-{id} (ubuntu-latest)",
                failedSteps: []))
            .ToArray();
        Dictionary<string, string> annotations = jobs.ToDictionary(
            job => job.Id.ToString(),
            _ => "The hosted runner lost communication with the server.");

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(jobs, annotations, maxRetryableJobs: 5);

        Assert.False(result.RerunEligible);
        Assert.Equal(6, result.RetryableJobs.Length);
        Assert.Empty(result.SkippedJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainSourceAttemptTwoCannotBecomeEligibleAfterClassification()
    {
        WorkflowJob job = CreateJob(failedSteps: []);

        AnalyzeFailedJobsResult result = await AnalyzeMainJobsAsync(
            [job],
            new Dictionary<string, string>
            {
                ["1"] = "The hosted runner lost communication with the server."
            },
            runAttempt: 2);

        Assert.False(result.RerunEligible);
        Assert.Single(result.RetryableJobs);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GetCheckRunIdForJobParsesCheckRunIdFromWorkflowJobPayload()
    {
        int? checkRunId = await InvokeHarnessAsync<int?>(
            "getCheckRunIdForJob",
            new
            {
                job = new WorkflowJob
                {
                    Id = 10,
                    CheckRunUrl = "https://api.github.com/repos/microsoft/aspire/check-runs/123456789"
                }
            });

        Assert.Equal(123456789, checkRunId);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GetCheckRunIdForJobFallsBackToLoadingWorkflowJobWhenNeeded()
    {
        int? checkRunId = await InvokeHarnessAsync<int?>(
            "getCheckRunIdForJob",
            new
            {
                job = new WorkflowJob { Id = 42 },
                workflowJob = new WorkflowJob
                {
                    CheckRunUrl = "https://api.github.com/repos/microsoft/aspire/check-runs/987654321"
                }
            });

        Assert.Equal(987654321, checkRunId);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task GetCheckRunIdForJobReturnsNullWhenNoCheckRunIdCanBeResolved()
    {
        int? checkRunId = await InvokeHarnessAsync<int?>(
            "getCheckRunIdForJob",
            new
            {
                job = new WorkflowJob
                {
                    Id = 42,
                    CheckRunUrl = "https://api.github.com/repos/microsoft/aspire/actions/jobs/42"
                },
                workflowJob = new WorkflowJob()
            });

        Assert.Null(checkRunId);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task AutomaticRerunRequiresAtLeastOneRetryableJob()
    {
        bool rerunEligible = await InvokeHarnessAsync<bool>(
            "computeRerunEligibility",
            new
            {
                retryableCount = 0,
                maxRunAttempt = 1
            });

        Assert.False(rerunEligible);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task AutomaticRerunIsEligibleWhenRetryableJobsStayWithinTheCap()
    {
        bool rerunEligible = await InvokeHarnessAsync<bool>(
            "computeRerunEligibility",
            new
            {
                retryableCount = 2,
                maxRunAttempt = 1
            });

        Assert.True(rerunEligible);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task AutomaticRerunIsSuppressedWhenMatchedJobsExceedTheCap()
    {
        bool rerunEligible = await InvokeHarnessAsync<bool>(
            "computeRerunEligibility",
            new
            {
                retryableCount = 6,
                maxRunAttempt = 1
            });

        Assert.False(rerunEligible);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task WriteAnalysisSummaryUsesExplicitOutcomeHeadingAndClickableAnalyzedRunLink()
    {
        SummaryResult result = await InvokeHarnessAsync<SummaryResult>(
            "writeAnalysisSummary",
            new
            {
                failedJobs = new[]
                {
                    new SummaryJob { Id = 11, Name = "Tests / One", Reason = "Reason one" }
                },
                retryableJobs = new[]
                {
                    new SummaryJob { Id = 11, Name = "Tests / One", Reason = "Reason one" }
                },
                skippedJobs = Array.Empty<SummaryJob>(),
                rerunEligible = true,
                sourceRunAttempt = 1,
                sourceRunUrl = "https://github.com/microsoft/aspire/actions/runs/123"
            });

        SummaryEvent headingEvent = Assert.Single(result.Events, e => e.Type == "heading" && e.Level == 1);
        Assert.Equal("Rerun eligible", headingEvent.Text);

        SummaryEvent linkEvent = Assert.Single(result.Events, e => e.Type == "link" && e.Text == "workflow run attempt 1");
        Assert.Equal("https://github.com/microsoft/aspire/actions/runs/123/attempts/1", linkEvent.Href);

        SummaryEvent rawEvent = Assert.Single(result.Events, e => e.Type == "raw" && e.Text == "Matched 1 retry-safe job for rerun.");
        Assert.Equal("Matched 1 retry-safe job for rerun.", rawEvent.Text);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunSkipsWhenMainShaAdvanced()
    {
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(("currentMainSha", "newer-sha")));

        Assert.DoesNotContain(
            result.Requests,
            r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
        Assert.Equal("not-requested", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("main-sha-changed", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunSkipsWhenANewerMainCiRunExistsEvenIfSourceIsMissing()
    {
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("mainWorkflowRuns", new[] { CreateCurrentMainWorkflowRun(id: 124, runNumber: 101) })));

        Assert.DoesNotContain(
            result.Requests,
            r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
        Assert.Equal("superseded", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRejectsInvalidOrMissingTrustedSourceRunList()
    {
        (object? MainWorkflowRuns, int ExpectedRequests)[] invalidRunLists =
        [
            (null, 4),
            (Array.Empty<object>(), 4),
            (new[] { new { id = 122, run_number = 99 } }, 4),
            (new[] { new { id = 123, run_number = 99 } }, 4),
            (new[] { new { id = 122, run_number = 100 } }, 4),
            (new { id = 123, run_number = 100 }, 1),
            ("invalid", 1),
            (new[] { new { id = "123", run_number = 100 } }, 1),
            (new[] { new { id = 123, run_number = "100" } }, 1),
        ];

        foreach ((object? mainWorkflowRuns, int expectedRequests) in invalidRunLists)
        {
            RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
                "rerunMainFailures",
                CreateCurrentMainRerunInput(("mainWorkflowRuns", mainWorkflowRuns)));

            Assert.DoesNotContain(
                result.Requests,
                r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
            Assert.Equal(
                expectedRequests,
                result.Requests.Count(
                    r => r.Route == "GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}/runs"));
            Assert.Equal("not-requested", result.ReturnValue.GetProperty("outcome").GetString());
            Assert.Equal("invalid-main-run-list", result.ReturnValue.GetProperty("reason").GetString());
        }
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunSkipsWhenRunAttemptAdvanced()
    {
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("currentRunResponses", new[] { CreateCurrentMainRun(), CreateCurrentMainRun(runAttempt: 2) })));

        Assert.Equal("attempt-changed", result.ReturnValue.GetProperty("reason").GetString());
        Assert.DoesNotContain(
            result.Requests,
            r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunSkipsWhenAttemptCapIsExceeded()
    {
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("sourceRunAttempt", 2),
                ("currentRun", CreateCurrentMainRun(runAttempt: 2))));

        Assert.DoesNotContain(
            result.Requests,
            r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
        Assert.Equal("attempt-cap-reached", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRequestsFailedJobsOnceWhenLiveStateIsCurrent()
    {
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput());

        Assert.Single(
            result.Requests,
            r => r.Route == rerunRoute);
        Assert.Equal(rerunRoute, result.Requests[^1].Route);
        Assert.Equal("requested", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("eligible", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRechecksMainShaImmediatelyBeforeRequest()
    {
        const string mainRefRoute = "GET /repos/{owner}/{repo}/git/ref/{ref}";
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("currentMainShas", new[] { "main-sha", "new-main-sha" })));

        Assert.Equal(2, result.Requests.Count(r => r.Route == mainRefRoute));
        Assert.DoesNotContain(result.Requests, r => r.Route == rerunRoute);
        Assert.Equal("not-requested", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("main-sha-changed", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRechecksExactRunAfterRunListPolling()
    {
        const string currentRunRoute = "GET /repos/{owner}/{repo}/actions/runs/{run_id}";
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("currentRunResponses", new[] { CreateCurrentMainRun(), CreateCurrentMainRun(runAttempt: 2) }),
                ("mainWorkflowRunResponses", new object?[]
                {
                    Array.Empty<object>(),
                    new[] { CreateCurrentMainWorkflowRun() },
                })));

        Assert.Equal(2, result.Requests.Count(r => r.Route == currentRunRoute));
        Assert.DoesNotContain(result.Requests, r => r.Route == rerunRoute);
        Assert.Equal("not-requested", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("attempt-changed", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("in_progress", null)]
    [InlineData("completed", "success")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRequiresCompletedFailure(string status, string? conclusion)
    {
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("currentRun", CreateCurrentMainRun(status: status, conclusion: conclusion))));

        Assert.DoesNotContain(result.Requests, r => r.Route == rerunRoute);
        Assert.Equal("not-requested", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("invalid-live-run", result.ReturnValue.GetProperty("reason").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunRetriesUntilTrustedSourceAppearsInRunList()
    {
        const string runListRoute = "GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}/runs";
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("mainWorkflowRunResponses", new object?[]
                {
                    Array.Empty<object>(),
                    Array.Empty<object>(),
                    Array.Empty<object>(),
                    new[] { CreateCurrentMainWorkflowRun() },
                })));

        Assert.Equal(4, result.Requests.Count(r => r.Route == runListRoute));
        Assert.Single(result.Requests, r => r.Route == rerunRoute);
        Assert.Equal("requested", result.ReturnValue.GetProperty("outcome").GetString());
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunStopsRunListRetriesWhenLaterResponseIsIneligible()
    {
        const string runListRoute = "GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}/runs";
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        object?[][] responses =
        [
            [
                Array.Empty<object>(),
                new[] { new { id = 124, run_number = 101 } },
            ],
            [
                Array.Empty<object>(),
                "invalid",
            ],
        ];
        string[] expectedReasons = ["superseded", "invalid-main-run-list"];

        for (var i = 0; i < responses.Length; i++)
        {
            RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
                "rerunMainFailures",
                CreateCurrentMainRerunInput(("mainWorkflowRunResponses", responses[i])));

            Assert.Equal(2, result.Requests.Count(r => r.Route == runListRoute));
            Assert.DoesNotContain(result.Requests, r => r.Route == rerunRoute);
            Assert.Equal(expectedReasons[i], result.ReturnValue.GetProperty("reason").GetString());
        }
    }

    [Theory]
    [InlineData(403, "Resource not accessible by integration", "HTTP 403: Resource not accessible by integration")]
    [InlineData(429, "API rate limit exceeded", "HTTP 429: API rate limit exceeded")]
    [InlineData(null, "Connection reset", "Connection reset")]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunReturnsFailedOutcomeWhenRequestIsRejected(int? status, string message, string expectedError)
    {
        const string rerunRoute = "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs";
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(("requestErrorsByRoute", new Dictionary<string, object>
            {
                [rerunRoute] = new { status, message }
            })));

        Assert.Single(result.Requests, r => r.Route == rerunRoute);
        Assert.Equal("failed", result.ReturnValue.GetProperty("outcome").GetString());
        Assert.Equal("request-failed", result.ReturnValue.GetProperty("reason").GetString());
        string expectedMessage = $"The failed-job rerun request did not complete successfully: {expectedError}. GitHub may still have started a rerun.";
        Assert.Equal([expectedMessage], result.Messages);
        SummaryEvent errorSummary = Assert.Single(result.Events, e => e.Type == "raw" && e.Text == expectedMessage);
        Assert.Equal(expectedMessage, errorSummary.Text);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CurrentMainRerunSkipsWhenLiveRunShaDoesNotMatchTrustedSource()
    {
        RerunMainFailuresResult result = await InvokeHarnessAsync<RerunMainFailuresResult>(
            "rerunMainFailures",
            CreateCurrentMainRerunInput(
                ("sourceHeadSha", "trusted-main-sha"),
                ("currentRun", CreateCurrentMainRun(headSha: "different-sha")),
                ("currentMainSha", "trusted-main-sha")));

        Assert.DoesNotContain(
            result.Requests,
            r => r.Route == "POST /repos/{owner}/{repo}/actions/runs/{run_id}/rerun-failed-jobs");
        Assert.Equal("invalid-live-run", result.ReturnValue.GetProperty("reason").GetString());
    }

    // --- Test retry pattern config validation tests ---

    [Fact]
    public async Task TestRetryPatternsJsonIsValidAndWellFormed()
    {
        string configJson = await ReadRepoFileAsync("eng/test-retry-patterns.json");

        using JsonDocument doc = JsonDocument.Parse(configJson);
        JsonElement root = doc.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("version", out JsonElement version));
        Assert.Equal(1, version.GetInt32());
        Assert.True(root.TryGetProperty("testFailurePatterns", out JsonElement testPatterns));
        Assert.Equal(JsonValueKind.Array, testPatterns.ValueKind);
        Assert.True(root.TryGetProperty("jobFailurePatterns", out JsonElement jobPatterns));
        Assert.Equal(JsonValueKind.Array, jobPatterns.ValueKind);

        // Validate no unknown top-level properties
        HashSet<string> allowedTopLevel = ["version", "testFailurePatterns", "jobFailurePatterns"];
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            Assert.Contains(prop.Name, allowedTopLevel);
        }
    }

    [Fact]
    public async Task TestRetryPatternsJsonHasValidRuleStructure()
    {
        string configJson = await ReadRepoFileAsync("eng/test-retry-patterns.json");

        using JsonDocument doc = JsonDocument.Parse(configJson);
        JsonElement root = doc.RootElement;

        HashSet<string> testPatternAllowedFields = ["testName", "testProject", "output", "reason", "enabled"];
        HashSet<string> jobPatternAllowedFields = ["jobName", "output", "reason", "enabled"];
        HashSet<string> testPatternMatcherFields = ["testName", "testProject", "output"];
        HashSet<string> jobPatternMatcherFields = ["jobName", "output"];

        foreach (JsonElement rule in root.GetProperty("testFailurePatterns").EnumerateArray())
        {
            ValidatePatternRule(rule, testPatternAllowedFields, testPatternMatcherFields);
        }

        foreach (JsonElement rule in root.GetProperty("jobFailurePatterns").EnumerateArray())
        {
            ValidatePatternRule(rule, jobPatternAllowedFields, jobPatternMatcherFields);
        }
    }

    private static void ValidatePatternRule(JsonElement rule, HashSet<string> allowedFields, HashSet<string> matcherFields)
    {
        Assert.Equal(JsonValueKind.Object, rule.ValueKind);

        foreach (JsonProperty prop in rule.EnumerateObject())
        {
            Assert.Contains(prop.Name, allowedFields);
        }

        Assert.True(
            rule.TryGetProperty("reason", out JsonElement reason) && reason.ValueKind == JsonValueKind.String && reason.GetString()!.Length > 0,
            "Each rule must have a non-empty 'reason' string.");

        if (rule.TryGetProperty("enabled", out JsonElement enabled))
        {
            Assert.True(
                enabled.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "'enabled' must be a boolean.");
        }

        bool hasMatcherField = false;
        foreach (string field in matcherFields)
        {
            if (rule.TryGetProperty(field, out JsonElement fieldValue))
            {
                hasMatcherField = true;
                ValidatePatternValue(fieldValue, $"{field}");
            }
        }

        Assert.True(hasMatcherField, $"Rule must contain at least one matcher field ({string.Join(", ", matcherFields)}).");
    }

    private static void ValidatePatternValue(JsonElement value, string fieldName)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            Assert.True(value.GetString()!.Length > 0, $"{fieldName}: string pattern must be non-empty.");
            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            Assert.True(
                value.TryGetProperty("regex", out JsonElement regex) && regex.ValueKind == JsonValueKind.String && regex.GetString()!.Length > 0,
                $"{fieldName}: regex pattern must have a non-empty 'regex' string.");
            return;
        }

        Assert.Fail($"{fieldName}: must be a string or {{ \"regex\": \"...\" }} object.");
    }

    private Task<AnalyzeFailedJobsResult> AnalyzeMainJobsAsync(
        WorkflowJob[] jobs,
        Dictionary<string, string> annotationTextByJobId,
        Dictionary<string, string>? jobLogTextByJobId = null,
        int? maxRetryableJobs = null,
        int runAttempt = 1)
        => InvokeHarnessAsync<AnalyzeFailedJobsResult>(
            "analyzeMainFailedJobs",
            new AnalyzeFailedJobsRequest
            {
                Jobs = jobs,
                AnnotationTextByJobId = annotationTextByJobId,
                JobLogTextByJobId = jobLogTextByJobId,
                MaxRetryableJobs = maxRetryableJobs,
                RunAttempt = runAttempt
            });

    private async Task<T> InvokeHarnessAsync<T>(string operation, object payload)
    {
        string inputPath = Path.Combine(_workspace.Path, $"{Guid.NewGuid():N}.json");
        string requestJson = JsonSerializer.Serialize(new HarnessRequest
        {
            Operation = operation,
            Payload = payload
        }, s_jsonOptions);

        await File.WriteAllTextAsync(inputPath, requestJson);

        using NodeCommand command = new(_output, label: operation);
        command.WithWorkingDirectory(_repoRoot).WithTimeout(TimeSpan.FromMinutes(1));

        CommandResult result = await command.ExecuteScriptAsync(_harnessPath, inputPath);
        result.EnsureSuccessful();

        HarnessResponse<T>? response = JsonSerializer.Deserialize<HarnessResponse<T>>(result.Output, s_jsonOptions);
        Assert.NotNull(response);

        return response.Result!;
    }

    private static WorkflowJob CreateJob(
        int id = 1,
        string name = "Tests / Sample / Sample (ubuntu-latest)",
        string conclusion = "failure",
        string[]? failedSteps = null,
        string[]? successfulSteps = null,
        string[]? skippedSteps = null)
        => new()
        {
            Id = id,
            Name = name,
            Conclusion = conclusion,
            Steps = (failedSteps ?? [])
                .Select(stepName => new WorkflowStep { Name = stepName, Conclusion = "failure" })
                .Concat((successfulSteps ?? [])
                    .Select(stepName => new WorkflowStep { Name = stepName, Conclusion = "success" }))
                .Concat((skippedSteps ?? [])
                    .Select(stepName => new WorkflowStep { Name = stepName, Conclusion = "skipped" }))
                .ToArray()
        };

    private static RetryableJobInput[] CreateMainRetryableJobs() =>
    [
        new()
        {
            Id = 1,
            Name = "Tests / Sample / Sample (ubuntu-latest)",
            Reason = "Matched the current-main transient infrastructure allowlist."
        }
    ];

    private static Dictionary<string, object?> CreateCurrentMainRerunInput(
        params (string Name, object? Value)[] overrides)
    {
        Dictionary<string, object?> input = new()
        {
            ["owner"] = "dotnet",
            ["repo"] = "aspire",
            ["retryableJobs"] = CreateMainRetryableJobs(),
            ["sourceRunId"] = 123,
            ["sourceRunAttempt"] = 1,
            ["sourceRunUrl"] = "https://github.com/microsoft/aspire/actions/runs/123",
            ["sourceHeadSha"] = "main-sha",
            ["maxRunAttempt"] = 1,
            ["currentRun"] = CreateCurrentMainRun(),
            ["currentMainSha"] = "main-sha",
            ["mainWorkflowRuns"] = new[] { CreateCurrentMainWorkflowRun() },
        };

        foreach ((string name, object? value) in overrides)
        {
            input[name] = value;
        }

        return input;
    }

    private static object CreateCurrentMainRun(
        int runAttempt = 1,
        string headSha = "main-sha",
        string status = "completed",
        string? conclusion = "failure")
        => new
        {
            id = 123,
            run_attempt = runAttempt,
            run_number = 100,
            workflow_id = 456,
            @event = "push",
            head_branch = "main",
            head_sha = headSha,
            path = ".github/workflows/ci.yml",
            status,
            conclusion,
        };

    private static object CreateCurrentMainWorkflowRun(
        int id = 123,
        int runNumber = 100,
        string headSha = "main-sha")
        => new
        {
            id,
            run_number = runNumber,
            @event = "push",
            head_branch = "main",
            head_sha = headSha,
        };

    private Task<string> ReadRepoFileAsync(string relativePath)
        => File.ReadAllTextAsync(Path.Combine(_repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private sealed class HarnessRequest
    {
        public string Operation { get; init; } = string.Empty;
        public object? Payload { get; init; }
    }

    private sealed class HarnessResponse<T>
    {
        public T? Result { get; init; }
    }

    private sealed class AnalyzeFailedJobsRequest
    {
        public WorkflowJob[] Jobs { get; init; } = [];
        public Dictionary<string, string> AnnotationTextByJobId { get; init; } = [];
        public Dictionary<string, string>? JobLogTextByJobId { get; init; }
        public int? MaxRetryableJobs { get; init; }
        public int RunAttempt { get; init; } = 1;
    }

    private sealed class AnalyzeFailedJobsResult
    {
        public AnalyzedJob[] FailedJobs { get; init; } = [];
        public AnalyzedJob[] RetryableJobs { get; init; } = [];
        public AnalyzedJob[] SkippedJobs { get; init; } = [];
        public bool RerunEligible { get; init; }
        public int[] AnnotationRequestJobIds { get; init; } = [];
        public int[] LogRequestJobIds { get; init; } = [];
    }

    private sealed class AnalyzedJob
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string? HtmlUrl { get; init; }
        public string[] FailedSteps { get; init; } = [];
        public string Reason { get; init; } = string.Empty;
    }

    private sealed class WorkflowJob
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Conclusion { get; init; } = string.Empty;
        public WorkflowStep[] Steps { get; init; } = [];

        [JsonPropertyName("check_run_url")]
        public string? CheckRunUrl { get; init; }
    }

    private sealed class WorkflowStep
    {
        public string Name { get; init; } = string.Empty;
        public string Conclusion { get; init; } = string.Empty;
    }

    private sealed class SummaryResult
    {
        public SummaryEvent[] Events { get; init; } = [];
    }

    private sealed class SummaryEvent
    {
        public string Type { get; init; } = string.Empty;
        public string? Text { get; init; }
        public string? Href { get; init; }
        public int? Level { get; init; }
        public bool? AddEol { get; init; }
        public JsonElement[][] Rows { get; init; } = [];
    }

    private sealed class SummaryJob
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
    }

    private sealed class RetryableJobInput
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string? HtmlUrl { get; init; }
        public string Reason { get; init; } = string.Empty;
    }

    private sealed class RerunMainFailuresResult
    {
        public RequestRecord[] Requests { get; init; } = [];
        public string[] Messages { get; init; } = [];
        public SummaryEvent[] Events { get; init; } = [];
        public JsonElement ReturnValue { get; init; }
    }

    private sealed class RequestRecord
    {
        public string Route { get; init; } = string.Empty;
        public JsonElement Payload { get; init; }
    }

}