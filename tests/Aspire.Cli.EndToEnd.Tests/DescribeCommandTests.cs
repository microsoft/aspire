// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Cli.EndToEnd.Tests.Helpers;
using Aspire.Cli.Resources;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for the aspire describe command.
/// Each test class runs as a separate CI job for parallelization.
/// </summary>
public sealed class DescribeCommandTests(ITestOutputHelper output)
{
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task DescribeWithTwoRunningAppHostsRequiresAnExplicitTargetWhenRedirected()
    {
        const string firstAppHost = "PickerFirst/apphost.cs";
        const string secondAppHost = "PickerSecond/apphost.cs";
        const string firstResource = "picker-first-marker";
        const string secondResource = "picker-second-marker";

        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        using var workspace = TemporaryWorkspace.Create(output);
        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);
        await auto.AspireNewCSharpEmptyAppHostAsync("PickerFirst", counter);
        await auto.AspireNewCSharpEmptyAppHostAsync("PickerSecond", counter);
        AddMarkerResource(firstAppHost, firstResource);
        AddMarkerResource(secondAppHost, secondResource);

        await auto.AspireStartAsync(counter, isolated: true, apphost: firstAppHost);
        await auto.AspireStartAsync(counter, isolated: true, apphost: secondAppHost);

        // Exercise normal terminal detection, not the E2E harness's forced playground settings.
        await auto.RunCommandAsync("unset ASPIRE_PLAYGROUND", counter);
        await auto.RunCommandAsync(
            $"aspire describe --format json --nologo </dev/null > redirected.json 2> redirected.stderr; " +
            $"result=$?; cat redirected.stderr; test \"$result\" -eq {CliExitCodes.MissingRequiredArgument}",
            counter, TimeSpan.FromSeconds(30));

        Assert.Empty(File.ReadAllBytes(Path.Combine(workspace.WorkspaceRoot.FullName, "redirected.json")));
        var stderr = File.ReadAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "redirected.stderr"));
        Assert.Contains(SharedCommandStrings.RunningAppHostSelectionUnavailable,
            string.Join(' ', stderr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        await auto.TypeAsync("aspire describe --format json --nologo");
        await auto.EnterAsync();
        var pickerTitle = new CellPatternSearcher().Find("Select an AppHost to describe:");
        await auto.WaitUntilAsync(snapshot => pickerTitle.Search(snapshot).Count > 0,
            TimeSpan.FromSeconds(30), description: "waiting for the running AppHost picker");
        // The picker defaults to the most recently started AppHost.
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync(secondResource, timeout: TimeSpan.FromSeconds(30));
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.RunCommandAsync(
            $"aspire describe --apphost {firstAppHost} --format json --nologo </dev/null > explicit.json",
            counter, TimeSpan.FromSeconds(30));
        using var explicitJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "explicit.json")));
        var resources = explicitJson.RootElement.GetProperty("resources").EnumerateArray();
        Assert.Equal([firstResource], resources.Select(resource => resource.GetProperty("name").GetString())
            .Where(name => name is firstResource or secondResource));

        await auto.AspireStopAsync(counter, apphost: firstAppHost);
        await auto.AspireStopAsync(counter, apphost: secondAppHost);

        void AddMarkerResource(string appHost, string resource)
        {
            var path = Path.Combine(workspace.WorkspaceRoot.FullName, appHost);
            var content = File.ReadAllText(path);
            const string builderDeclaration = "var builder = DistributedApplication.CreateBuilder(args);";
            Assert.Contains(builderDeclaration, content);
            File.WriteAllText(path, content.Replace(builderDeclaration,
                $"{builderDeclaration}\nbuilder.AddParameter(\"{resource}\", \"test-value\");", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DescribeCommandShowsRunningResources()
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
        await auto.AspireNewAsync("AspireResourcesTestApp", counter);

        // Navigate to the AppHost directory
        await auto.TypeAsync("cd AspireResourcesTestApp/AspireResourcesTestApp.AppHost");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Override the type label on apiservice. The first .WithHttpHealthCheck("/health"); in the
        // starter AppHost belongs to apiservice; the template's cache keeps the Redis class default
        // and webfrontend has no label, so it falls back to its technical type.
        var appHostDir = Path.Combine(workspace.WorkspaceRoot.FullName, "AspireResourcesTestApp", "AspireResourcesTestApp.AppHost");
        var appHostFilePath = Path.Combine(appHostDir, "AppHost.cs");
        var content = File.ReadAllText(appHostFilePath);
        const string originalPattern = ".WithHttpHealthCheck(\"/health\");";
        var index = content.IndexOf(originalPattern, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Expected to find '{originalPattern}' in {appHostFilePath}.");
        const string replacement = """
            .WithHttpHealthCheck("/health")
            .WithResourceTypeDisplayName("Orders API");
            """;
        File.WriteAllText(appHostFilePath, content[..index] + replacement + content[(index + originalPattern.Length)..]);

        // Start the AppHost in the background using aspire start
        await auto.TypeAsync("aspire start");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync(RunCommandStrings.AppHostStartedSuccessfully, timeout: TimeSpan.FromMinutes(3));
        await auto.WaitForSuccessPromptAsync(counter);

        // Wait a bit for resources to stabilize
        await auto.TypeAsync("sleep 5");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Now verify aspire describe shows the running resources (human-readable table)
        await auto.TypeAsync("aspire describe");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Name", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitUntilTextAsync("webfrontend", timeout: TimeSpan.FromSeconds(5));
        await auto.WaitUntilTextAsync("apiservice", timeout: TimeSpan.FromSeconds(5));

        // The Type column shows the label on the same row as its resource:
        //   │ cache      │ Redis      │ Running │ Healthy │ tcp://localhost:6379 │
        // Match with .* so the checks don't depend on the table's border characters or column widths.
        foreach (var (resourceName, expectedType) in new[] { ("cache", "Redis"), ("apiservice", "Orders API"), ("webfrontend", "Project") })
        {
            var typeRow = new CellPatternSearcher().FindPattern($"{resourceName}.*{expectedType}");
            await auto.WaitUntilAsync(s => typeRow.Search(s).Count > 0, timeout: TimeSpan.FromSeconds(5), description: $"describe table showing {resourceName} with type {expectedType}");
        }

        await auto.WaitForSuccessPromptAsync(counter);

        // The connect command targets the running container's ID, so wait for Redis to run before capturing the JSON.
        // Wait for "up", not "healthy": in this test the containers run on the host's Docker daemon, which the AppHost's
        // Redis health check cannot reach, so the resource stays unhealthy. Every other test here waits for "up" too.
        // The PING below retries until Redis accepts connections instead.
        await auto.TypeAsync("aspire wait cache --status up --timeout 300");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(6));

        // Test aspire describe --format json output - pipe to file to avoid terminal buffer issues
        await auto.TypeAsync("aspire describe --format json > resources.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify the JSON file contains expected resources
        await auto.TypeAsync("cat resources.json | grep webfrontend");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("webfrontend", timeout: TimeSpan.FromSeconds(10));
        await auto.WaitForSuccessPromptAsync(counter);

        // The label travels through the real backchannel while resourceType stays the technical discriminator.
        // The workspace is a bind mount, so the file written inside the container is readable from here.
        using var resourcesJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(appHostDir, "resources.json")));
        var resources = resourcesJson.RootElement.GetProperty("resources").EnumerateArray().ToList();
        AssertResourceTypes(resources, "cache", "Container", "Redis");
        AssertResourceTypes(resources, "apiservice", "Project", "Orders API");
        AssertResourceTypes(resources, "webfrontend", "Project", "Project");

        // Run the Redis connect command exactly as describe emitted it, so a regression in the container ID or
        // runtime that real DCP snapshots report shows up here. Unit tests supply both values themselves. The command
        // looks like:
        //   docker exec -i 3f9c2a6b1d4e sh -c '[ -n "$REDIS_PASSWORD" ] && ...; exec redis-cli -h 127.0.0.1 -p 6379 "$@"' sh
        // and the caller appends the redis-cli command. It is written to a script on the bind-mounted workspace so
        // that its quotes reach the container's shell unchanged instead of being typed through the terminal.
        var cache = Assert.Single(resources, r => r.GetProperty("displayName").GetString() == "cache");
        var connect = cache.GetProperty("connect");
        Assert.Equal("container", connect.GetProperty("runs").GetString());
        var connectCommand = connect.GetProperty("command").GetString();
        Assert.NotNull(connectCommand);
        // Redis can be running before it accepts connections, so the script retries PING for up to 30 seconds. Every
        // attempt still runs the emitted command unchanged; only a PONG reply ends the loop, so "PONG" appears in the
        // terminal only from redis-cli, never from the typed command line.
        File.WriteAllText(Path.Combine(appHostDir, "redis-ping.sh"), $$"""
            i=0
            while [ "$i" -lt 30 ]; do
              out=$({{connectCommand}} PING 2>&1)
              if [ "$out" = "PONG" ]; then echo "$out"; exit 0; fi
              i=$((i + 1))
              sleep 1
            done
            echo "$out"
            exit 1

            """);

        await auto.TypeAsync("sh redis-ping.sh");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("PONG", timeout: TimeSpan.FromSeconds(60));
        await auto.WaitForSuccessPromptAsync(counter);

        // Stop the AppHost using aspire stop
        await auto.TypeAsync("aspire stop");
        await auto.EnterAsync();
        await auto.WaitUntilAppHostStoppedSuccessfullyAsync(timeout: TimeSpan.FromMinutes(1));
        await auto.WaitForSuccessPromptAsync(counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task DescribeCommandReportsOtlpConfiguredResourcesThatSentNoTelemetry()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        using var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // The starter's apiservice and webfrontend export telemetry through their ServiceDefaults.
        await auto.AspireNewAsync("AspireOtlpStatusApp", counter, useRedisCache: false);

        await auto.TypeAsync("cd AspireOtlpStatusApp/AspireOtlpStatusApp.AppHost");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.TypeAsync("aspire add Aspire.Hosting.JavaScript --non-interactive");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // A Node app without an OpenTelemetry SDK receives the OTEL_* variables from AddNodeApp but exports nothing.
        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "AspireOtlpStatusApp");
        var appHostDir = Path.Combine(projectDir, "AspireOtlpStatusApp.AppHost");
        Directory.CreateDirectory(Path.Combine(projectDir, "silent"));
        File.WriteAllText(Path.Combine(projectDir, "silent", "server.js"), "setInterval(() => {}, 60_000);\n");

        var appHostFilePath = Path.Combine(appHostDir, "AppHost.cs");
        var content = File.ReadAllText(appHostFilePath);
        const string runCall = "builder.Build().Run();";
        Assert.Contains(runCall, content);
        File.WriteAllText(appHostFilePath, content.Replace(runCall, $"""
            builder.AddNodeApp("silent", "../silent", "server.js");

            {runCall}
            """, StringComparison.Ordinal));

        await auto.AspireStartAsync(counter);

        await auto.TypeAsync("aspire wait apiservice --status up --timeout 300 && aspire wait silent --status up --timeout 300");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, timeout: TimeSpan.FromMinutes(11));

        // The instrumented apps export their first logs shortly after start; poll until the dashboard has them.
        await auto.TypeAsync(
            "for i in $(seq 1 60); do aspire describe --format json > resources.json && " +
            "jq -e '[.resources[] | select(.displayName == \"apiservice\" or .displayName == \"webfrontend\") | .telemetryReceived == true] | length == 2 and all' resources.json > /dev/null && break; " +
            "sleep 2; done");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, timeout: TimeSpan.FromMinutes(5));

        await auto.TypeAsync("aspire describe > describe-table.txt 2>&1");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // The workspace is a bind mount, so files written inside the container are readable from here.
        using var resourcesJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(appHostDir, "resources.json")));
        var telemetryReceived = resourcesJson.RootElement.GetProperty("resources").EnumerateArray()
            .Where(r => r.GetProperty("displayName").GetString() is "apiservice" or "webfrontend" or "silent")
            .Select(r => (r.GetProperty("displayName").GetString(), r.GetProperty("telemetryReceived").GetBoolean()))
            .OrderBy(r => r.Item1, StringComparer.Ordinal);
        Assert.Equal(new (string?, bool)[] { ("apiservice", true), ("silent", false), ("webfrontend", true) }, telemetryReceived);

        // The redirected output keeps ANSI styling and OSC 8 hyperlinks, and the note can wrap at the console
        // width, so strip escape sequences and collapse whitespace before matching:
        //   \e[38;5;12mℹ️\e[0m  OpenTelemetry export is configured, but no telemetry has been received from: silent
        //   \e[2mThe OTEL_* settings only take effect when the app registers an OpenTelemetry SDK. ...\e[0m
        var table = File.ReadAllText(Path.Combine(appHostDir, "describe-table.txt"));
        table = Regex.Replace(table, @"\x1B(\[[0-9;]*[A-Za-z]|\][^\x1B\x07]*(\x1B\\|\x07))", string.Empty);
        table = Regex.Replace(table, @"\s+", " ");
        var note = Regex.Match(table, "no telemetry has been received from: (?<names>.*?) The OTEL_\\* settings");
        Assert.True(note.Success, $"Expected the no-telemetry note in the describe table output:{Environment.NewLine}{table}");
        Assert.Equal("silent", note.Groups["names"].Value);

        await auto.AspireStopAsync(counter);
    }

    private static void AssertResourceTypes(List<JsonElement> resources, string displayName, string expectedResourceType, string expectedTypeDisplayName)
    {
        var resource = Assert.Single(resources, r => r.GetProperty("displayName").GetString() == displayName);
        Assert.Equal(expectedResourceType, resource.GetProperty("resourceType").GetString());
        Assert.Equal(expectedTypeDisplayName, resource.GetProperty("resourceTypeDisplayName").GetString());
    }

    [Fact]
    public async Task DescribeCommandResolvesReplicaNames()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);

        // Pattern for describe output showing a specific replica
        var waitForApiserviceReplicaName = new CellPatternSearcher()
            .FindPattern("apiservice-[a-z0-9]+");

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Create a new project using aspire new
        await auto.AspireNewAsync("AspireReplicaTestApp", counter);

        // Navigate to the AppHost directory
        await auto.TypeAsync("cd AspireReplicaTestApp/AspireReplicaTestApp.AppHost");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Add .WithReplicas(2) to the apiservice resource in the AppHost
        var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, "AspireReplicaTestApp");
        var appHostDir = Path.Combine(projectDir, "AspireReplicaTestApp.AppHost");
        var appHostFilePath = Path.Combine(appHostDir, "AppHost.cs");

        output.WriteLine($"Looking for AppHost.cs at: {appHostFilePath}");

        var content = File.ReadAllText(appHostFilePath);

        // Add .WithReplicas(2) to the first .WithHttpHealthCheck("/health"); occurrence (apiservice)
        // and clear the fixed target ports so DCP can assign unique ports to each replica.
        var originalPattern = ".WithHttpHealthCheck(\"/health\");";
        var replacement = """
            .WithHttpHealthCheck("/health")
            .WithReplicas(2)
            .WithEndpoint("http", e => e.TargetPort = null, createIfNotExists: false)
            .WithEndpoint("https", e => e.TargetPort = null, createIfNotExists: false);
            """;

        // Only replace the first occurrence (apiservice), not the second (webfrontend)
        var index = content.IndexOf(originalPattern);
        if (index >= 0)
        {
            content = content[..index] + replacement + content[(index + originalPattern.Length)..];
        }

        File.WriteAllText(appHostFilePath, content);

        output.WriteLine("Modified AppHost.cs to add .WithReplicas(2) to apiservice and clear fixed endpoint target ports");

        // Start the AppHost in the background using aspire start
        await auto.TypeAsync("aspire start");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync(RunCommandStrings.AppHostStartedSuccessfully, timeout: TimeSpan.FromMinutes(3));
        await auto.WaitForSuccessPromptAsync(counter);

        // Wait for resources to stabilize
        await auto.TypeAsync("sleep 10");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 1: aspire describe with friendly name for a non-replicated resource (cache)
        // This should resolve via DisplayName since cache has only one instance
        await auto.TypeAsync("aspire describe cache --format json > cache-describe.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify cache resource was found in the output
        await auto.TypeAsync("cat cache-describe.json | grep cache");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("cache", timeout: TimeSpan.FromSeconds(10));
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 2: Get all resources to find an apiservice replica name
        await auto.TypeAsync("aspire describe --format json > all-resources.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Extract a replica name from the JSON - apiservice replicas have names like apiservice-<suffix>
        await auto.TypeAsync("REPLICA_NAME=$(cat all-resources.json | grep -o '\"name\": *\"apiservice-[a-z0-9]*\"' | head -1 | sed 's/.*\"\\(apiservice-[a-z0-9]*\\)\"/\\1/')");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify we captured a replica name
        await auto.TypeAsync("echo \"Found replica: $REPLICA_NAME\"");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(s => waitForApiserviceReplicaName.Search(s).Count > 0, timeout: TimeSpan.FromSeconds(10), description: "waiting for apiservice replica name");
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 3: aspire describe with the replica name
        // This should resolve via exact Name match
        await auto.TypeAsync("aspire describe $REPLICA_NAME --format json > replica-describe.json");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Verify the replica was found and output contains the replica name
        await auto.TypeAsync("cat replica-describe.json | grep apiservice");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(s => waitForApiserviceReplicaName.Search(s).Count > 0, timeout: TimeSpan.FromSeconds(10), description: "waiting for apiservice replica in describe output");
        await auto.WaitForSuccessPromptAsync(counter);

        // Stop the AppHost using aspire stop
        await auto.TypeAsync("aspire stop");
        await auto.EnterAsync();
        await auto.WaitUntilAppHostStoppedSuccessfullyAsync(timeout: TimeSpan.FromMinutes(1));
        await auto.WaitForSuccessPromptAsync(counter);
    }
}
