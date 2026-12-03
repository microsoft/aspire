// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for Aspire CLI stop --wait, which returns only after DCP has torn down the AppHost resources.
/// </summary>
public sealed class StopWaitTests(ITestOutputHelper output)
{
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task StopWaitRemovesFixedNameContainerBeforeReturning()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        if (strategy.Mode == CliInstallMode.InstallScript && strategy.Quality is null && strategy.Version is null)
        {
            Assert.Skip("This test validates unreleased stop --wait behavior. Build a local Aspire CLI bundle or run in CI so the test uses current PR bits instead of the GA CLI.");
        }

        var projectSuffix = Guid.NewGuid().ToString("N")[..6].ToLowerInvariant();
        var projectName = $"StopWait{projectSuffix}";
        var resourceName = $"waitcache{projectSuffix}";
        using var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace, enableDcpDiagnostics: true);
        await auto.InstallAspireCliAsync(strategy, counter);

        await auto.AspireNewAsync(projectName, counter, template: AspireTemplate.EmptyAppHost);

        var appHostFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, projectName, "apphost.cs");
        var content = File.ReadAllText(appHostFilePath);
        var sdkLine = content.Split('\n', 2)[0].TrimEnd('\r');

        // A transient container with a fixed name is the shape that conflicts on an immediate restart
        // when stop returns before DCP has removed the previous container.
        File.WriteAllText(appHostFilePath, $$"""
            {{sdkLine}}

            var builder = DistributedApplication.CreateBuilder(args);

            builder.AddContainer("{{resourceName}}", "redis")
                .WithContainerName("{{resourceName}}");

            builder.Build().Run();
            """);

        await auto.RunCommandAsync($"cd {projectName}", counter);

        await auto.AspireStartAsync(counter, TimeSpan.FromMinutes(5), skipDashboardCheck: true);
        await auto.RunCommandAsync($"aspire wait {resourceName} --status up --timeout 300", counter, TimeSpan.FromMinutes(6));
        await auto.RunCommandAsync($"docker ps -a --format '{{{{.Names}}}}' | grep -qx '{resourceName}'", counter);

        await auto.TypeAsync("aspire stop --wait");
        await auto.EnterAsync();
        await auto.WaitUntilAppHostStoppedSuccessfullyAsync(timeout: TimeSpan.FromMinutes(5));
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(5));

        // Check once, without polling: stop --wait must not return until the container is gone.
        // The listing is captured first so a failing `docker ps` fails the command instead of
        // looking like an empty listing.
        await auto.RunCommandAsync(
            GetContainerAbsentCommand(resourceName),
            counter);

        await auto.AspireStartAsync(counter, TimeSpan.FromMinutes(5), skipDashboardCheck: true);
        await auto.RunCommandAsync($"aspire wait {resourceName} --status up --timeout 300", counter, TimeSpan.FromMinutes(6));

        // Observe briefly after restart so a container that starts and then fails because of a name
        // conflict with a leftover container is caught, not just the initial Running transition.
        await auto.RunCommandAsync(
            $"sleep 10; test \"$(docker inspect --format '{{{{.State.Running}}}}' {resourceName})\" = true",
            counter,
            TimeSpan.FromMinutes(1));
        await auto.RunCommandAsync($"aspire wait {resourceName} --status up --timeout 30", counter, TimeSpan.FromMinutes(1));

        await auto.TypeAsync("aspire stop --wait");
        await auto.EnterAsync();
        await auto.WaitUntilAppHostStoppedSuccessfullyAsync(timeout: TimeSpan.FromMinutes(5));
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(5));

        await auto.RunCommandAsync(
            GetContainerAbsentCommand(resourceName),
            counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task ConcurrentStopWaitCallersShareTeardown()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);

        if (strategy.Mode == CliInstallMode.InstallScript && strategy.Quality is null && strategy.Version is null)
        {
            Assert.Skip("This test validates unreleased stop --wait behavior. Build a local Aspire CLI bundle or run in CI so the test uses current PR bits instead of the GA CLI.");
        }

        var projectSuffix = Guid.NewGuid().ToString("N")[..6].ToLowerInvariant();
        var projectName = $"StopWaitShared{projectSuffix}";
        var resourceName = $"slowstop{projectSuffix}";
        using var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace, enableDcpDiagnostics: true);
        await auto.InstallAspireCliAsync(strategy, counter);

        await auto.AspireNewAsync(projectName, counter, template: AspireTemplate.EmptyAppHost);

        var appHostFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, projectName, "apphost.cs");
        var content = File.ReadAllText(appHostFilePath);
        var sdkLine = content.Split('\n', 2)[0].TrimEnd('\r');

        // `sleep` runs as PID 1 and ignores SIGTERM, so removing the container waits for the stop grace period before
        // the container is killed. That keeps the shared cleanup running long enough for the callers below to overlap.
        File.WriteAllText(appHostFilePath, $$"""
            {{sdkLine}}

            var builder = DistributedApplication.CreateBuilder(args);

            builder.AddContainer("{{resourceName}}", "redis")
                .WithContainerName("{{resourceName}}")
                .WithEntrypoint("sleep")
                .WithArgs("infinity");

            builder.Build().Run();
            """);

        await auto.RunCommandAsync($"cd {projectName}", counter);

        await auto.AspireStartAsync(counter, TimeSpan.FromMinutes(5), skipDashboardCheck: true);
        await auto.RunCommandAsync($"aspire wait {resourceName} --status up --timeout 300", counter, TimeSpan.FromMinutes(6));

        // Background commands read from /dev/null: a background job that touches the terminal's input is suspended.
        // Two callers wait on one AppHost at the same time. They share its cleanup, so both must receive the
        // confirmation and succeed, and the container must be gone when they return.
        await auto.RunCommandAsync(
            "aspire stop --wait --non-interactive < /dev/null > stop-wait-1.log 2>&1 & first=$!; " +
            "aspire stop --wait --non-interactive > stop-wait-2.log 2>&1; second=$?; " +
            "wait $first; first=$?; cat stop-wait-1.log stop-wait-2.log; echo \"exit codes: $first $second\"; " +
            "test $first -eq 0 && test $second -eq 0",
            counter,
            TimeSpan.FromMinutes(5));
        await auto.RunCommandAsync(GetContainerAbsentCommand(resourceName), counter);

        await auto.AspireStartAsync(counter, TimeSpan.FromMinutes(5), skipDashboardCheck: true);
        await auto.RunCommandAsync($"aspire wait {resourceName} --status up --timeout 300", counter, TimeSpan.FromMinutes(6));

        // One caller waits for the teardown, a second gives up after one second, and then a plain stop, which the
        // second caller's message recommends, stops the AppHost while the first caller is still waiting. The plain stop
        // succeeds, the waiting caller reports an unconfirmed teardown (exit code 2) rather than an unexpected error, and
        // the caller that gave up exits with code 17 once the AppHost has stopped (or 2 if it saw the AppHost go away
        // before its own deadline). Each step starts once the previous caller's output shows it has reached its state:
        // "... to be torn down..." when its teardown request is sent, and "Stopping ..." once its wait is over and it
        // watches the AppHost. The caller that gave up is still watching when the plain stop runs: its watch lasts
        // about as long as the slow container removal, so waiting for it to finish could find the AppHost already gone.
        await auto.RunCommandAsync(
            "aspire stop --wait --non-interactive < /dev/null > stop-waiter.log 2>&1 & waiter=$!; " +
            "for i in $(seq 1 600); do grep -q 'to be torn down' stop-waiter.log && break; sleep 0.1; done; " +
            "aspire stop --wait --timeout 1 --non-interactive < /dev/null > stop-timeout.log 2>&1 & timedout=$!; " +
            "for i in $(seq 1 600); do grep -q 'Stopping .*\\.\\.\\.' stop-timeout.log && break; sleep 0.1; done; " +
            "aspire stop --non-interactive; stopped=$?; " +
            "wait $waiter; waiter=$?; wait $timedout; timedout=$?; cat stop-waiter.log stop-timeout.log; " +
            "echo \"exit codes: waiter=$waiter timeout=$timedout stop=$stopped\"; " +
            "test $stopped -eq 0 && test $waiter -eq 2 && { test $timedout -eq 17 || test $timedout -eq 2; }",
            counter,
            TimeSpan.FromMinutes(5));

        // The AppHost stopped before its cleanup completed, so DCP removes the container after the AppHost has exited.
        await auto.RunCommandAsync(
            $"for i in $(seq 1 120); do {GetContainerAbsentCommand(resourceName)} >/dev/null 2>&1 && break; sleep 1; done; {GetContainerAbsentCommand(resourceName)}",
            counter,
            TimeSpan.FromMinutes(3));
    }

    private static string GetContainerAbsentCommand(string containerName) =>
        $"names=\"$(docker ps -a --format '{{{{.Names}}}}')\" && if printf '%s\\n' \"$names\" | grep -qx '{containerName}'; then docker ps -a --filter name={containerName}; false; fi";
}
