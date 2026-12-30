// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Integration tests for the run() orchestrator in
/// .github/workflows/monitor-scheduled-workflows.js, driven against an
/// in-memory octokit fake via monitor-scheduled-workflows.integration.harness.js. These
/// cover the dry-run no-mutation contract, comment-based dedup, never closing or
/// reopening issues, and the analysis-record check, which the pure-helper tests cannot reach.
/// </summary>
public sealed class MonitorScheduledWorkflowsIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    // Serialize the request verbatim so the Web camelCase policy does not rename the
    // run fields (html_url, run_number, ...) the runner reads.
    private static readonly JsonSerializerOptions s_requestOptions = new();

    // A watched workflow (see .github/workflows/monitor-scheduled-workflows.config.json).
    private const string WatchedFile = "generate-api-diffs.yml";
    private const string Marker = "<!-- automation-broken:generate-api-diffs.yml -->";
    private const string UnanalyzedMarker = "<!-- automation-broken:generate-api-diffs.yml:unanalyzed -->";
    private const string AnalyzerFile = "analyze-ci-failure.lock.yml";

    private readonly TemporaryWorkspace _workspace;
    private readonly string _repoRoot;
    private readonly string _harnessPath;
    private readonly ITestOutputHelper _output;

    public MonitorScheduledWorkflowsIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _repoRoot = RepoRoot.Path;
        _harnessPath = Path.Combine(_repoRoot, "tests", "Infrastructure.Tests", "WorkflowScripts", "monitor-scheduled-workflows.integration.harness.js");
    }

    public void Dispose() => _workspace.Dispose();

    // `id` is the stable run identifier the runner uses as the comment dedup key.
    private static object FailingRun(int id = 9, int runNumber = 9, string? updatedAt = null, int attempt = 1) => new
    {
        id,
        conclusion = "failure",
        html_url = $"https://github.com/microsoft/aspire/actions/runs/{id}",
        run_number = runNumber,
        run_attempt = attempt,
        head_sha = "abcdef1234567890",
        updated_at = updatedAt ?? MinutesAgo(30),
    };

    private static object SucceedingRun(int id = 10, int runNumber = 10, string? updatedAt = null) => new
    {
        id,
        conclusion = "success",
        html_url = $"https://github.com/microsoft/aspire/actions/runs/{id}",
        run_number = runNumber,
        head_sha = "0123456789abcdef",
        updated_at = updatedAt ?? MinutesAgo(30),
    };

    private static object StartupFailureRun(int id = 11, int runNumber = 11, string? updatedAt = null) => new
    {
        id,
        conclusion = "startup_failure",
        html_url = $"https://github.com/microsoft/aspire/actions/runs/{id}",
        run_number = runNumber,
        head_sha = "fedcba9876543210",
        updated_at = updatedAt ?? MinutesAgo(30),
    };

    private static string MinutesAgo(int minutes) => DateTimeOffset.UtcNow.AddMinutes(-minutes).ToString("O");

    [Fact]
    [RequiresTools(["node"])]
    public async Task FailedAnalyzerExecutionIsReportedOnTaggedIssue()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [AnalyzerFile] = FailingRun() },
        });

        Assert.False(result.Threw);
        var issue = Assert.Single(result.Issues);
        Assert.Equal("[Analyze CI Failure] Reporting workflow failing", issue.Title);
        Assert.StartsWith("<!-- automation-broken:analyze-ci-failure.lock.yml -->", issue.Body);
        Assert.Contains("<!-- run:9 -->", Assert.Single(issue.Comments));
        Assert.Equal("workflow_run", Assert.Single(result.ListRunRequests, request => request.WorkflowId == AnalyzerFile).Event);
        Assert.Equal("schedule", Assert.Single(result.ListRunRequests, request => request.WorkflowId == WatchedFile).Event);
    }

    // Analyze CI Failure reports plain failures of every scheduled workflow, including the
    // automation workflows the watchdog used to file directly.
    [Theory]
    [InlineData(WatchedFile)]
    [InlineData("tests-outerloop.yml")]
    [RequiresTools(["node"])]
    public async Task PlainScheduledFailureFilesNoWatchdogIssueWhileAnalysisIsDue(string workflowFile)
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [workflowFile] = FailingRun(updatedAt: MinutesAgo(30)) },
        });

        Assert.False(result.Threw);
        Assert.Equal(["createLabel"], result.Calls);
        Assert.Empty(result.Issues);
        Assert.Empty(result.ContentRequests);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task StartupFailureFilesTaggedBackstopIssueWithEntryLabels()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { ["deployment-tests.yml"] = StartupFailureRun() },
        });

        var issue = Assert.Single(result.Issues);
        Assert.Equal("[Deployment E2E] Scheduled workflow did not complete: Deployment E2E Tests", issue.Title);
        Assert.StartsWith("<!-- automation-broken:deployment-tests.yml -->", issue.Body);
        Assert.Contains("Branch: `main`", issue.Body);
        Assert.Equal(["automation-broken", "area-testing", "deployment-e2e"], issue.Labels);
        Assert.Equal("The scheduled run concluded `startup_failure` in [run #11](https://github.com/microsoft/aspire/actions/runs/11) (commit `fedcba98`).\n\n<!-- run:11 -->", Assert.Single(issue.Comments));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DryRunDoesNotMutateGitHub()
    {
        // The workflow_dispatch dry_run input promises no GitHub mutation, not even the label.
        var result = await InvokeAsync(new
        {
            dryRun = true,
            runsByFile = new Dictionary<string, object> { [WatchedFile] = StartupFailureRun() },
        });

        Assert.Empty(result.Calls);
        Assert.Empty(result.Issues);
        Assert.Contains(result.Logs, log => log.Contains("would CREATE '[API Diffs] Scheduled workflow did not complete: Generate API Diffs' for run 11", StringComparison.Ordinal));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DryRunRecordsSecondRunOnPlaceholderWithoutReadingItsComments()
    {
        var result = await InvokeAsync(new
        {
            dryRun = true,
            runsByFile = new Dictionary<string, object>
            {
                [WatchedFile] = new[]
                {
                    StartupFailureRun(id: 11, runNumber: 11, updatedAt: MinutesAgo(75)),
                    StartupFailureRun(id: 12, runNumber: 12, updatedAt: MinutesAgo(15)),
                },
            },
        });

        Assert.False(result.Threw);
        Assert.Empty(result.Calls);
        Assert.Contains(result.Logs, log => log.Contains("would CREATE", StringComparison.Ordinal) && log.Contains("run 11", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("would RECORD run 12 for generate-api-diffs.yml on the new issue", StringComparison.Ordinal));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DedupsWhenRunAlreadyRecorded()
    {
        // The watchdog runs every 2h over a 3h window, so the same run is seen twice.
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [WatchedFile] = StartupFailureRun() },
            issues = new[]
            {
                new { number = 55, body = Marker, state = "open", comments = new[] { "earlier <!-- run:11 -->" } },
            },
        });

        Assert.Equal(["createLabel"], result.Calls);
        Assert.Single(Assert.Single(result.Issues).Comments);
    }

    // Successful runs never close an issue: green runs of an automation workflow do not show that
    // the recorded failure was understood, and auto-closing made issues flap.
    [Fact]
    [RequiresTools(["node"])]
    public async Task GreenRunDoesNotCloseOpenIssue()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object>
            {
                [WatchedFile] = SucceedingRun(),
                [AnalyzerFile] = SucceedingRun(),
            },
            issues = new[]
            {
                new { number = 55, body = $"{Marker}\n<!-- autoclose:true -->", state = "open", comments = new[] { "earlier <!-- run:11 -->" } },
                new { number = 56, body = "<!-- automation-broken:analyze-ci-failure.lock.yml -->", state = "open", comments = new[] { "earlier <!-- run:9 -->" } },
            },
        });

        Assert.False(result.Threw);
        Assert.Equal(["createLabel"], result.Calls);
        Assert.All(result.Issues, issue => Assert.Equal("open", issue.State));
    }

    // A closed issue is never reopened. A later occurrence files a new issue linked to it, so
    // a workflow alternating between red and green cannot flap one issue open and closed.
    [Fact]
    [RequiresTools(["node"])]
    public async Task RecurrenceAfterManualCloseFilesNewLinkedIssue()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [WatchedFile] = StartupFailureRun(id: 12, runNumber: 12) },
            issues = new[]
            {
                new { number = 55, body = Marker, state = "closed", comments = new[] { "earlier <!-- run:11 -->" } },
            },
        });

        Assert.False(result.Threw);
        Assert.Equal(["createLabel", "create", "createComment"], result.Calls);
        Assert.Equal("closed", Assert.Single(result.Issues, issue => issue.Number == 55).State);
        var created = Assert.Single(result.Issues, issue => issue.Number != 55);
        Assert.Equal("open", created.State);
        Assert.Equal("[API Diffs] Scheduled workflow did not complete: Generate API Diffs", created.Title);
        Assert.EndsWith("Previous issue: #55\n", created.Body);
        Assert.Contains("<!-- run:12 -->", Assert.Single(created.Comments));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task RunAlreadyRecordedOnClosedIssueIsNotRefiled()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [WatchedFile] = StartupFailureRun() },
            issues = new[]
            {
                new { number = 55, body = Marker, state = "closed", comments = new[] { "earlier <!-- run:11 -->" } },
            },
        });

        Assert.Equal(["createLabel"], result.Calls);
        Assert.Equal("closed", Assert.Single(result.Issues).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["node"])]
    public async Task RunRecordedOnAnOlderEpisodeDoesNotReachTheOpenIssue(bool dryRun)
    {
        var result = await InvokeAsync(new
        {
            dryRun,
            runsByFile = new Dictionary<string, object> { [WatchedFile] = StartupFailureRun() },
            issues = new[]
            {
                new { number = 55, body = Marker, state = "closed", comments = new[] { "earlier <!-- run:11 -->" } },
                new { number = 56, body = Marker, state = "open", comments = new[] { "later <!-- run:12 -->" } },
            },
        });

        Assert.False(result.Threw);
        Assert.Equal(dryRun ? [] : ["createLabel"], result.Calls);
        Assert.Contains(result.Logs, log => log.Contains("already recorded in #55", StringComparison.Ordinal));
        Assert.Equal("later <!-- run:12 -->", Assert.Single(Assert.Single(result.Issues, issue => issue.Number == 56).Comments));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task ProcessesEveryRunInPollingWindow()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object>
            {
                [WatchedFile] = new[]
                {
                    SucceedingRun(id: 10, runNumber: 10, updatedAt: MinutesAgo(15)),
                    StartupFailureRun(id: 11, runNumber: 11, updatedAt: MinutesAgo(75)),
                },
            },
        });

        Assert.All(result.ListRunRequests, request => Assert.True(request.PerPage > 1, "The watchdog must fetch more than one run per workflow."));
        var issue = Assert.Single(result.Issues);
        Assert.Equal("open", issue.State);
        Assert.Contains("<!-- run:11 -->", Assert.Single(issue.Comments));
    }

    // A plain failure past the grace period without runs/<id>.json on the analyzer history branch
    // means its workflow_run event never produced a published analysis. This applies to every
    // scheduled entry, including automation workflows such as generate-api-diffs.yml.
    [Theory]
    [InlineData(WatchedFile, "[API Diffs] Failed scheduled runs were not analyzed: Generate API Diffs")]
    [InlineData("tests-outerloop.yml", "[Outerloop] Failed scheduled runs were not analyzed: Outerloop Tests")]
    [RequiresTools(["node"])]
    public async Task FailedScheduledRunWithoutAnalysisRecordIsReported(string workflowFile, string expectedTitle)
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [workflowFile] = FailingRun(id: 41, updatedAt: MinutesAgo(7 * 60)) },
        });

        Assert.False(result.Threw);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(expectedTitle, issue.Title);
        Assert.StartsWith($"<!-- automation-broken:{workflowFile}:unanalyzed -->", issue.Body);
        Assert.Contains("<!-- run:41 -->", Assert.Single(issue.Comments));
        Assert.Equal(new ContentRequest("runs/41.json", "memory/ci-failure-analysis"), Assert.Single(result.ContentRequests));
    }

    [Theory]
    [InlineData(7 * 60, true, false)]   // analyzed: record present
    [InlineData(60, false, false)]      // still inside the grace period
    [InlineData(10 * 60, false, false)] // older than grace + polling window; an earlier tick owned it
    [InlineData(7 * 60, false, true)]   // record lookup failed: no conclusion, warning only
    [RequiresTools(["node"])]
    public async Task ScheduledRunIsNotReportedWhenAnalyzedOutsideTheCheckedSliceOrUnknown(int minutesAgo, bool recorded, bool lookupFails)
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [WatchedFile] = FailingRun(id: 41, updatedAt: MinutesAgo(minutesAgo)) },
            analysisRecords = recorded ? new Dictionary<int, int> { [41] = 1 } : [],
            analysisRecordError = lookupFails,
        });

        Assert.False(result.Threw);
        Assert.Empty(result.Issues);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [RequiresTools(["node"])]
    public async Task WatchdogRequiresAnalysisOfTheFailedAttempt(int recordedAttempt, bool shouldReport)
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object> { [WatchedFile] = FailingRun(id: 41, updatedAt: MinutesAgo(7 * 60), attempt: 2) },
            analysisRecords = new Dictionary<int, int> { [41] = recordedAttempt },
            issues = new[] { new { number = 55, body = UnanalyzedMarker, state = "open", comments = new[] { "earlier <!-- run:41 -->" } } },
        });

        Assert.False(result.Threw);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(shouldReport ? 2 : 1, issue.Comments.Length);
        if (shouldReport)
        {
            Assert.Contains("<!-- run:41/attempts/2 -->", issue.Comments[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task AnalysisRecordCheckSkipsSucceededRunsAndTheAnalyzerEntry()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object>
            {
                [WatchedFile] = SucceedingRun(updatedAt: MinutesAgo(7 * 60)),
                [AnalyzerFile] = FailingRun(updatedAt: MinutesAgo(7 * 60)),
            },
        });

        Assert.Empty(result.ContentRequests);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task UnanalyzedAndBackstopIssuesAreSeparate()
    {
        var result = await InvokeAsync(new
        {
            runsByFile = new Dictionary<string, object>
            {
                [WatchedFile] = new[]
                {
                    FailingRun(id: 41, runNumber: 41, updatedAt: MinutesAgo(7 * 60)),
                    StartupFailureRun(id: 42, runNumber: 42, updatedAt: MinutesAgo(30)),
                },
            },
            issues = new[]
            {
                new { number = 55, body = Marker, state = "open", comments = Array.Empty<string>() },
            },
        });

        Assert.Contains("<!-- run:42 -->", Assert.Single(Assert.Single(result.Issues, issue => issue.Number == 55).Comments));
        var unanalyzed = Assert.Single(result.Issues, issue => issue.Number != 55);
        Assert.StartsWith(UnanalyzedMarker, unanalyzed.Body);
        Assert.Contains("<!-- run:41 -->", Assert.Single(unanalyzed.Comments));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task DryRunLogsUnanalyzedRunWithoutMutatingGitHub()
    {
        var result = await InvokeAsync(new
        {
            dryRun = true,
            runsByFile = new Dictionary<string, object> { ["tests-quarantine.yml"] = FailingRun(id: 42, updatedAt: MinutesAgo(7 * 60)) },
        });

        Assert.Empty(result.Calls);
        Assert.Contains(result.Logs, line => line.Contains("would CREATE '[Quarantine] Failed scheduled runs were not analyzed: Quarantined Tests' for run 42", StringComparison.Ordinal));
    }

    private async Task<MonitorResult> InvokeAsync(object scenario)
    {
        var requestPath = Path.Combine(_workspace.Path, $"{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(scenario, s_requestOptions));

        using var command = new NodeCommand(_output, "monitor-scheduled-workflows-integration");
        command.WithWorkingDirectory(_repoRoot);

        var result = await command.ExecuteScriptAsync(_harnessPath, requestPath);
        Assert.Equal(0, result.ExitCode);

        var response = JsonSerializer.Deserialize<HarnessResponse>(result.Output, s_jsonOptions);
        Assert.NotNull(response);
        return response!.Result;
    }

    private sealed record HarnessResponse(MonitorResult Result);

    private sealed record MonitorResult(bool Threw, string[] Calls, MonitorIssue[] Issues, string[] Logs, ListRunRequest[] ListRunRequests, ContentRequest[] ContentRequests);

    private sealed record ContentRequest(string Path, string Ref);

    private sealed record MonitorIssue(int Number, string? Title, string State, string Body, string[] Labels, string[] Comments);

    private sealed record ListRunRequest(string WorkflowId, int? PerPage, string Event);
}