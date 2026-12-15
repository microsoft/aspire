// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailurePullRequestTests
{
    [Theory]
    [InlineData("open")]
    [InlineData("closed")]
    [RequiresTools(["bash", "jq"])]
    public async Task CauseIssueCacheFailsWhenEitherIssueLookupFails(string failingState)
    {
        var fakeGhPath = await CreateFakeGhAsync(
            """
            #!/usr/bin/env bash
            if [[ "$*" == *"-f state=${FAILING_STATE}"* ]]; then
              echo "lookup failed" >&2
              exit 1
            fi
            echo '[]'
            """);
        var openIssuesPath = Path.Combine(_workspace.Path, "open-issues.json");
        var closedIssuesPath = Path.Combine(_workspace.Path, "closed-issues.json");
        await File.WriteAllTextAsync(openIssuesPath, "stale");
        await File.WriteAllTextAsync(closedIssuesPath, "stale");

        var result = await RunIssueInventoryAsync(
            ["microsoft/aspire", openIssuesPath, closedIssuesPath],
            new Dictionary<string, string>
            {
                ["FAILING_STATE"] = failingState,
                ["PATH"] = $"{Path.GetDirectoryName(fakeGhPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"Failed to load {failingState} cause issues", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(openIssuesPath));
        Assert.False(File.Exists(closedIssuesPath));
    }

    [Theory]
    [InlineData("""{"state":"open","locked":false}""", 0, "true")]
    [InlineData("""{"state":"closed","locked":false}""", 0, "false")]
    [InlineData("""{"state":"open","locked":true}""", 0, "false")]
    [InlineData("", 1, "")]
    [InlineData("", 0, "")]
    [InlineData("{}", 0, "")]
    [InlineData("""{"state":"open","locked":"false"}""", 0, "")]
    [InlineData("""{"state":1,"locked":false}""", 0, "")]
    [RequiresTools(["bash", "jq"])]
    public async Task PrActionableLookupRequiresOpenUnlockedResponse(
        string response,
        int ghExitCode,
        string expectedOutput)
    {
        var fakeGhPath = await CreateFakeGhAsync(
            """
            #!/usr/bin/env bash
            printf '%s' "${GH_RESPONSE}"
            exit "${GH_EXIT_CODE}"
            """);

        var result = await RunActionabilityAsync(
            ["microsoft/aspire", "42"],
            new Dictionary<string, string>
            {
                ["GH_EXIT_CODE"] = ghExitCode.ToString(),
                ["GH_RESPONSE"] = response,
                ["PATH"] = $"{Path.GetDirectoryName(fakeGhPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            });

        if (expectedOutput.Length == 0)
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Unable to determine whether PR #42 is actionable", result.Output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expectedOutput, result.Output.Trim());
        }
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task ExistingAnalysisCommentLookupSurfacesApiFailure()
    {
        var fakeGhPath = await CreateFakeGhAsync("#!/usr/bin/env bash\nexit 1");

        var result = await RunCommentLookupAsync(
            ["microsoft/aspire", "42"],
            new Dictionary<string, string>
            {
                ["PATH"] = $"{Path.GetDirectoryName(fakeGhPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Failed to list existing analysis comments", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task ExistingAnalysisCommentLookupReturnsFirstMatchWithoutPipeFailure()
    {
        var responses = Path.Combine(_workspace.Path, "comments.json");
        await File.WriteAllTextAsync(
            responses,
            JsonSerializer.Serialize(new[]
        {
            Enumerable.Range(start: 1, count: 100000).Select(id => new
            {
                id,
                user = new { login = "github-actions[bot]" },
                body = "<!-- analyze-ci-failure -->\nExisting analysis",
            }).ToArray(),
        }));
        var fakeGhPath = await CreateFakeGhAsync(
            """
            #!/usr/bin/env bash
            cat "${COMMENT_RESPONSE}"
            """);

        var result = await RunCommentLookupAsync(
            ["microsoft/aspire", "42"],
            new Dictionary<string, string>
            {
                ["COMMENT_RESPONSE"] = responses,
                ["PATH"] = $"{Path.GetDirectoryName(fakeGhPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1", result.Output.Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CauseIssueCachePaginatesAndExcludesPullRequests()
    {
        var callLogPath = Path.Combine(_workspace.Path, "gh-calls.log");
        var fakeGhPath = await CreateFakeGhAsync(
            """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            case "$*" in
              *"-f state=open"*) echo '[[{"number":1,"body":"open"},{"number":99,"body":"pr","pull_request":{}}],[{"number":3,"body":"second page"}]]' ;;
              *"-f state=closed"*) echo '[[{"number":2,"body":"closed"},{"number":98,"body":"pr","pull_request":{}}],[{"number":4,"body":"second closed page"}]]' ;;
              *) exit 99 ;;
            esac
            """);
        var openIssuesPath = Path.Combine(_workspace.Path, "open-issues.json");
        var closedIssuesPath = Path.Combine(_workspace.Path, "closed-issues.json");

        var result = await RunIssueInventoryAsync(
            ["microsoft/aspire", openIssuesPath, closedIssuesPath],
            new Dictionary<string, string>
            {
                ["GH_CALL_LOG"] = callLogPath,
                ["PATH"] = $"{Path.GetDirectoryName(fakeGhPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("""[{"number":1,"body":"open"},{"number":3,"body":"second page"}]""" + Environment.NewLine, await File.ReadAllTextAsync(openIssuesPath));
        Assert.Equal("""[{"number":2,"body":"closed"},{"number":4,"body":"second closed page"}]""" + Environment.NewLine, await File.ReadAllTextAsync(closedIssuesPath));
        Assert.All(
            await File.ReadAllLinesAsync(callLogPath),
            call => Assert.Contains("api --method GET --paginate --slurp repos/microsoft/aspire/issues", call, StringComparison.Ordinal));
    }
}
