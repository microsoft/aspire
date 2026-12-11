// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Cli.EndToEnd.Tests.Helpers;
using Aspire.Cli.Resources;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for the aspire logs command.
/// Each test class runs as a separate CI job for parallelization.
/// </summary>
public sealed class LogsCommandTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LogsCommandShowsResourceLogs()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Create a new project using aspire new
        await auto.AspireNewAsync("AspireLogsTestApp", counter);

        // Navigate to the AppHost directory
        await auto.TypeAsync("cd AspireLogsTestApp/AspireLogsTestApp.AppHost");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Start the AppHost in the background using aspire start
        await auto.TypeAsync("aspire start");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync(RunCommandStrings.AppHostStartedSuccessfully, timeout: TimeSpan.FromMinutes(3));
        await auto.WaitForSuccessPromptAsync(counter);

        // Wait for resources to fully start and produce logs
        await auto.TypeAsync("sleep 15");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Test aspire logs for a specific resource (apiservice) - non-follow mode gets logs and exits
        await auto.TypeAsync("aspire logs apiservice > logs.txt 2>&1");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Debug: show file size and first few lines
        await auto.TypeAsync("wc -l logs.txt && head -5 logs.txt");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify the log file contains expected output
        await auto.TypeAsync("cat logs.txt | grep -E '\\[apiservice\\]' | head -3");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("[apiservice]", timeout: TimeSpan.FromSeconds(10));
        await auto.WaitForSuccessPromptAsync(counter);

        // Test aspire logs --format json for a specific resource
        await auto.TypeAsync("aspire logs apiservice --format json > logs_json.txt 2>&1");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify the JSON log file contains expected output
        await auto.TypeAsync("cat logs_json.txt | grep '\"resourceName\"' | head -3");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("\"resourceName\":", timeout: TimeSpan.FromSeconds(10));
        await auto.WaitForSuccessPromptAsync(counter);

        // Stop the AppHost using aspire stop
        await auto.TypeAsync("aspire stop");
        await auto.EnterAsync();
        await auto.WaitUntilAppHostStoppedSuccessfullyAsync(timeout: TimeSpan.FromMinutes(1));
        await auto.WaitForSuccessPromptAsync(counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task LogsCommandHeadReturnsFirstMatchingLinesAcrossReplicas()
    {
        const int linesPerReplica = 10;

        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        using var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);
        await auto.AspireNewAsync("AspireLogsHeadApp", counter, useRedisCache: false);

        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "AspireLogsHeadApp");
        var appHostDir = Path.Combine(projectDir, "AspireLogsHeadApp.AppHost");

        // Run two replicas of apiservice (the first health check in the file), and clear the fixed target ports so DCP
        // can assign unique ports to each replica.
        ReplaceFirst(
            Path.Combine(appHostDir, "AppHost.cs"),
            ".WithHttpHealthCheck(\"/health\");",
            """
            .WithHttpHealthCheck("/health")
                .WithReplicas(2)
                .WithEndpoint("http", e => e.TargetPort = null, createIfNotExists: false)
                .WithEndpoint("https", e => e.TargetPort = null, createIfNotExists: false);
            """);

        // Each replica writes its lines over several seconds, so the replicas' lines interleave in log order.
        ReplaceFirst(
            Path.Combine(projectDir, "AspireLogsHeadApp.ApiService", "Program.cs"),
            "app.Run();",
            $$"""
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                for (var i = 1; i <= {{linesPerReplica}}; i++)
                {
                    Console.WriteLine($"headmarker line {i} {(i <= {{linesPerReplica / 2}} ? "early" : "late")}");
                    await Task.Delay(500);
                }
            }));

            app.Run();
            """);

        await auto.RunCommandAsync("cd AspireLogsHeadApp/AspireLogsHeadApp.AppHost", counter);
        await auto.AspireStartAsync(counter);

        // Wait until both replicas wrote all their lines, so the snapshots below read the same log.
        await auto.RunCommandAsync(
            $"timeout 180 bash -c 'until [ $(aspire logs apiservice --search headmarker --format json 2>/dev/null | grep -o headmarker | wc -l) -eq {linesPerReplica * 2} ]; do sleep 1; done'",
            counter,
            TimeSpan.FromMinutes(4));

        // The words are in a different order than in the lines, so they only match as separate fragments.
        await auto.RunCommandAsync("aspire logs apiservice --search 'line headmarker' --timestamps --format json > all.json", counter);
        await auto.RunCommandAsync($"aspire logs apiservice --head {linesPerReplica} --search 'line headmarker' --timestamps --format json > head.json", counter);
        await auto.RunCommandAsync("aspire logs apiservice --head 3 --search 'late headmarker' --timestamps --format json > late.json", counter);

        var all = ReadLogs(Path.Combine(appHostDir, "all.json"));
        Assert.Equal(linesPerReplica * 2, all.Count);
        Assert.Equal(2, all.Select(log => log.ResourceName).Distinct().Count());
        Assert.Equal(all.Select(log => log.Timestamp).Order(), all.Select(log => log.Timestamp));

        // DCP timestamps have millisecond precision and the replicas write at the same pace, so they often tie. The
        // full log keeps tied lines in arrival order, which varies between runs, but a bounded snapshot orders them by
        // replica name.
        var ordered = all.OrderBy(log => log.Timestamp).ThenBy(log => log.ResourceName, StringComparer.Ordinal).ToList();
        Assert.Equal(ordered.Take(linesPerReplica), ReadLogs(Path.Combine(appHostDir, "head.json")));
        Assert.Equal(ordered.Where(log => log.Content.EndsWith("late", StringComparison.Ordinal)).Take(3), ReadLogs(Path.Combine(appHostDir, "late.json")));

        await auto.AspireStopAsync(counter);
    }

    private static void ReplaceFirst(string path, string oldText, string newText)
    {
        var content = File.ReadAllText(path);
        var index = content.IndexOf(oldText, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{oldText}' was not found in '{path}'.");
        File.WriteAllText(path, content[..index] + newText + content[(index + oldText.Length)..]);
    }

    private static List<LogLine> ReadLogs(string path)
    {
        // aspire logs --format json writes one object:
        //   { "logs": [ { "resourceName": "apiservice-abc", "timestamp": "2026-01-01T00:00:01.000Z", "content": "..." } ] }
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("logs").EnumerateArray()
            .Select(log => new LogLine(
                log.GetProperty("resourceName").GetString()!,
                log.GetProperty("timestamp").GetDateTime(),
                log.GetProperty("content").GetString()!))
            .ToList();
    }

    private sealed record LogLine(string ResourceName, DateTime Timestamp, string Content);
}
