// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for the pure decision/formatting helpers in
/// .github/workflows/monitor-scheduled-workflows.js.
/// </summary>
public sealed class MonitorScheduledWorkflowsTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TemporaryWorkspace _workspace;
    private readonly string _repoRoot;
    private readonly string _harnessPath;
    private readonly ITestOutputHelper _output;

    public MonitorScheduledWorkflowsTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _repoRoot = RepoRoot.Path;
        _harnessPath = Path.Combine(_repoRoot, "tests", "Infrastructure.Tests", "WorkflowScripts", "monitor-scheduled-workflows.harness.js");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["node"])]
    public async Task BuildMarkerEmbedsWorkflowFile()
    {
        var marker = await InvokeHarnessAsync<string>("buildMarker", new { workflowFile = "generate-api-diffs.yml" });

        Assert.Equal("<!-- automation-broken:generate-api-diffs.yml -->", marker);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task SelectEnabledDropsDisabledEntries()
    {
        var enabled = await InvokeHarnessAsync<WatchEntry[]>(
            "selectEnabled",
            new
            {
                config = new
                {
                    watched = new object[]
                    {
                        new { file = "a.yml", name = "A", enabled = true },
                        new { file = "b.yml", name = "B", enabled = false },
                        new { file = "c.yml", name = "C" },
                    }
                }
            });

        Assert.Equal(2, enabled.Length);
        Assert.Contains(enabled, e => e.File == "a.yml");
        Assert.Contains(enabled, e => e.File == "c.yml");
        Assert.DoesNotContain(enabled, e => e.File == "b.yml");
    }

    [Theory]
    [InlineData("backstop", "[API Diffs] Scheduled workflow did not complete: Generate API Diffs")]
    [InlineData("unanalyzed", "[API Diffs] Failed scheduled runs were not analyzed: Generate API Diffs")]
    [InlineData("reporting", "[API Diffs] Reporting workflow failing")]
    [RequiresTools(["node"])]
    public async Task BuildIssueTitleLeadsWithWorkflowTag(string kind, string expected)
    {
        var title = await InvokeHarnessAsync<string>(
            "buildIssueTitle",
            new { kind, titleTag = "API Diffs", displayName = "Generate API Diffs" });

        Assert.Equal(expected, title);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task BuildUnanalyzedMarkerIsDistinctFromBackstopMarker()
    {
        var marker = await InvokeHarnessAsync<string>("buildUnanalyzedMarker", new { workflowFile = "generate-api-diffs.yml" });

        Assert.Equal("<!-- automation-broken:generate-api-diffs.yml:unanalyzed -->", marker);
    }

    // Plain `failure` of a scheduled workflow is reported by Analyze CI Failure, so the watchdog
    // records only the conclusions the analyzer's trigger cannot see. The analyzer's own entry
    // records every unsuccessful conclusion.
    [Theory]
    [InlineData("schedule", "startup_failure", "backstop")]
    [InlineData("schedule", "timed_out", "backstop")]
    [InlineData("schedule", "failure", null)]
    [InlineData("schedule", "success", null)]
    [InlineData("schedule", "cancelled", null)]
    [InlineData("workflow_run", "failure", "reporting")]
    [InlineData("workflow_run", "timed_out", "reporting")]
    [InlineData("workflow_run", "startup_failure", "reporting")]
    [InlineData("workflow_run", "success", null)]
    [RequiresTools(["node"])]
    public async Task ClassifyRunRecordsOnlyWhatAnalysisCannotReport(string @event, string conclusion, string? expected)
    {
        var result = await InvokeHarnessAsync<ClassifyResult>(
            "classifyRun",
            new { entry = new { file = "x.yml", @event }, conclusion });

        Assert.Equal(expected, result.Kind);
    }

    [Theory]
    [InlineData("backstop", "A scheduled run failed to start or timed out")]
    [InlineData("unanalyzed", "A failed scheduled run has no Analyze CI Failure record")]
    [InlineData("reporting", "The reporting workflow failed.")]
    [RequiresTools(["node"])]
    public async Task BuildIssueBodyNamesWorkflowBranchAndManualClosure(string kind, string expectedLead)
    {
        var body = await InvokeHarnessAsync<string>(
            "buildIssueBody",
            new
            {
                kind,
                marker = "<!-- automation-broken:generate-api-diffs.yml -->",
                displayName = "Generate API Diffs",
                workflowFile = "generate-api-diffs.yml",
            });

        var lines = body.Split('\n');
        Assert.Equal("<!-- automation-broken:generate-api-diffs.yml -->", lines[0]);
        Assert.Equal("Workflow: **Generate API Diffs** ([`generate-api-diffs.yml`](../../actions/workflows/generate-api-diffs.yml))", lines[2]);
        Assert.Equal(kind == "reporting" ? "Source branch: `main`" : "Branch: `main`", lines[3]);
        Assert.StartsWith(expectedLead, lines[5]);
        Assert.Contains("Close this issue manually", body);
        Assert.Contains("a later\nfailure starts a new issue that links this one.", body);
        Assert.DoesNotContain("Previous issue:", body);
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task BuildIssueBodyLinksPreviousIssue()
    {
        var body = await InvokeHarnessAsync<string>(
            "buildIssueBody",
            new
            {
                kind = "backstop",
                marker = "<!-- automation-broken:generate-api-diffs.yml -->",
                displayName = "Generate API Diffs",
                workflowFile = "generate-api-diffs.yml",
                previousIssue = new { number = 77 },
            });

        Assert.EndsWith("\n\nPrevious issue: #77\n", body);
    }

    [Theory]
    [InlineData("backstop", "The scheduled run concluded `timed_out` in [run #42](https://github.com/microsoft/aspire/actions/runs/123) (commit `abcdef12`).")]
    [InlineData("reporting", "The reporting run concluded `timed_out` in [run #42](https://github.com/microsoft/aspire/actions/runs/123) (commit `abcdef12`).")]
    [InlineData("unanalyzed", "The scheduled [run #42](https://github.com/microsoft/aspire/actions/runs/123) (commit `abcdef12`) failed, but Analyze CI Failure has no record of it.")]
    [RequiresTools(["node"])]
    public async Task FormatCommentDescribesRun(string kind, string expected)
    {
        var comment = await InvokeHarnessAsync<string>(
            "formatComment",
            new
            {
                kind,
                runUrl = "https://github.com/microsoft/aspire/actions/runs/123",
                runNumber = 42,
                sha = "abcdef1234567890",
                conclusion = "timed_out",
            });

        Assert.Equal(expected, comment);
    }

    // The config `name` is shown in issue titles and bodies, so it must be the workflow's real
    // display name, and every entry needs the bracketed tag its issues are titled with.
    [Fact]
    public void ConfigNamesMatchWorkflowDisplayNamesAndEveryEntryHasATitleTag()
    {
        var workflows = Path.Combine(_repoRoot, ".github", "workflows");
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(workflows, "monitor-scheduled-workflows.config.json")));
        var entries = config.RootElement.GetProperty("watched").EnumerateArray().ToArray();
        Assert.NotEmpty(entries);
        foreach (var entry in entries)
        {
            var file = entry.GetProperty("file").GetString()!;
            var workflowText = File.ReadAllText(Path.Combine(workflows, file));
            // Top-level workflow name, e.g. `name: Generate API Diffs` or `name: "Labeler: Cache Retention"`.
            var match = System.Text.RegularExpressions.Regex.Match(workflowText, "^name:\\s*(?:\"(?<q>[^\"]*)\"|(?<p>.+?))\\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);
            Assert.True(match.Success, $"{file} has no top-level name.");
            var displayName = match.Groups["q"].Success ? match.Groups["q"].Value : match.Groups["p"].Value;
            Assert.Equal(displayName, entry.GetProperty("name").GetString());
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("titleTag").GetString()), $"{file} has no titleTag.");
        }
    }

    private async Task<T> InvokeHarnessAsync<T>(string operation, object payload)
    {
        var requestPath = Path.Combine(_workspace.Path, $"{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new { operation, payload }, s_jsonOptions));

        using var command = new NodeCommand(_output, "monitor-scheduled-workflows");
        command.WithWorkingDirectory(_repoRoot);

        var result = await command.ExecuteScriptAsync(_harnessPath, requestPath);
        Assert.Equal(0, result.ExitCode);

        var response = JsonSerializer.Deserialize<HarnessResponse<T>>(result.Output, s_jsonOptions);
        Assert.NotNull(response);
        return response!.Result;
    }

    private sealed record HarnessResponse<T>(T Result);

    private sealed record ClassifyResult(string? Kind);

    private sealed record WatchEntry(string File, string? Name, bool? Enabled);
}