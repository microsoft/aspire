// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class SyncWinGetForkTests(ITestOutputHelper output)
{
    private const string UpstreamSha = "0123456789abcdef0123456789abcdef01234567";
    private const string FixtureToken = "fixture-token-not-a-secret";

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task CurrentForkSkipsSync()
    {
        var result = await RunSync(behind: 0);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["GET user", "GET compare"], Requests(result));
        Assert.Contains($"contains upstream commit {UpstreamSha}", result.Output);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task StaleForkIsSyncedAndRecheckedBeforeContinuing()
    {
        var result = await RunSync(behind: 22937);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["GET user", "GET compare", "POST sync master", "GET compare"], Requests(result));
        Assert.Contains($"contains upstream commit {UpstreamSha}", result.Output);
    }

    [Theory]
    [InlineData(409)]
    [InlineData(422)]
    [RequiresTools(["pwsh"])]
    public async Task GitHubSyncRejectionPreservesStatusAndRecoveryWithoutToken(int status)
    {
        var result = await RunSync(behind: 22937, syncStatus: status);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(["GET user", "GET compare", "POST sync master"], Requests(result));
        var diagnostic = Regex.Replace(result.Output, @"\s+", " ");
        Assert.Contains($"HTTP {status}", diagnostic);
        Assert.Contains("Use Sync fork at https://github.com/aspire-winget-bot/winget-pkgs, then rerun", diagnostic);
        Assert.Contains("check aspire-winget-bot-pat for workflow (classic) or Workflows: Read and write", diagnostic);
        Assert.Contains("Fixture sync rejection", diagnostic);
        Assert.DoesNotContain(FixtureToken, diagnostic);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SuccessfulSyncDoesNotAllowSubmissionIfForkIsStillBehind()
    {
        var result = await RunSync(behind: 22937, behindAfterSync: 1);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(["GET user", "GET compare", "POST sync master", "GET compare"], Requests(result));
        Assert.Contains("still 1 commit(s) behind", Regex.Replace(result.Output, @"\s+", " "));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task LostSyncResponseTellsOperatorToCheckForkBeforeRetrying()
    {
        var result = await RunSync(behind: 22937, syncTransportFailure: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(["GET user", "GET compare", "POST sync master"], Requests(result));
        var diagnostic = Regex.Replace(result.Output, @"\s+", " ");
        Assert.Contains("GitHub may already have updated the fork", diagnostic);
        Assert.Contains("Check https://github.com/aspire-winget-bot/winget-pkgs before retrying", diagnostic);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task TokenForAnotherUserDoesNotTouchTheFork()
    {
        var result = await RunSync(behind: 22937, login: "other-user");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(["GET user"], Requests(result));
        Assert.Contains("must authenticate as aspire-winget-bot", Regex.Replace(result.Output, @"\s+", " "));
    }

    private static string[] Requests(CommandResult result) => result.Output
        .Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(line => line.StartsWith("REQUEST ", StringComparison.Ordinal))
        .Select(line => line["REQUEST ".Length..])
        .ToArray();

    private async Task<CommandResult> RunSync(int behind, int syncStatus = 200, int behindAfterSync = 0, string login = "aspire-winget-bot", bool syncTransportFailure = false)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var runner = Path.Combine(workspace.Path, "run-sync.ps1");
        await File.WriteAllTextAsync(runner, $$"""
            $ErrorActionPreference = 'Stop'
            $PSStyle.OutputRendering = 'PlainText'
            $ErrorView = 'NormalView'
            $script:comparisonCount = 0
            function Invoke-WebRequest {
                param($Method, $Uri, $Body, $ContentType, $Authentication, $Token, $Headers, $MaximumRedirection, $TimeoutSec, [switch]$SkipHttpErrorCheck)
                switch ("$Method $Uri") {
                    'Get https://api.github.com/user' {
                        Write-Host 'REQUEST GET user'
                        $content = @{ login = '{{login}}' }
                    }
                    'Get https://api.github.com/repos/microsoft/winget-pkgs/compare/master...aspire-winget-bot:master?per_page=1' {
                        Write-Host 'REQUEST GET compare'
                        $behind = if ($script:comparisonCount++ -eq 0) { {{behind}} } else { {{behindAfterSync}} }
                        $content = @{ behind_by = $behind; base_commit = @{ sha = '{{UpstreamSha}}' } }
                    }
                    'Post https://api.github.com/repos/aspire-winget-bot/winget-pkgs/merge-upstream' {
                        Write-Host "REQUEST POST sync $((ConvertFrom-Json $Body).branch)"
                        if ({{(syncTransportFailure ? "$true" : "$false")}}) {
                            throw [System.Net.Http.HttpRequestException]::new('Connection lost.')
                        }
                        if ({{syncStatus}} -ne 200) {
                            return @{ StatusCode = {{syncStatus}}; Content = '{"message":"Fixture sync rejection {{FixtureToken}}"}' }
                        }
                        $content = @{ merge_type = 'fast-forward'; merge_commit_sha = '{{UpstreamSha}}' }
                    }
                    default { throw "Unexpected GitHub request: $Method $Uri" }
                }
                return @{ StatusCode = 200; Content = ($content | ConvertTo-Json -Compress) }
            }
            & $env:SYNC_SCRIPT
            """, TestContext.Current.CancellationToken);

        using var command = new PowerShellCommand(runner, output)
            .WithTimeout(TimeSpan.FromSeconds(30))
            .WithEnvironmentVariable("WINGET_CREATE_GITHUB_TOKEN", FixtureToken)
            .WithEnvironmentVariable("SYNC_SCRIPT", Path.Combine(RepoRoot.Path, "eng", "pipelines", "scripts", "sync-winget-fork.ps1"));
        return await command.ExecuteAsync();
    }
}
