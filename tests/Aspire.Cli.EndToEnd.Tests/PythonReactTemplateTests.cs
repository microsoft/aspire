// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for Aspire CLI with Python/React (FastAPI/Vite) template.
/// Each test class runs as a separate CI job for parallelization.
/// </summary>
public sealed class PythonReactTemplateTests(ITestOutputHelper output)
{
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task CreateAndRunPythonReactProject()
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

        // Step 1: Create project using aspire new, selecting the FastAPI/React template
        await auto.AspireNewAsync("AspirePyReactApp", counter, template: AspireTemplate.PythonReact, useRedisCache: false);

        GitIgnoreAssertions.AssertContainsEntry(
            Path.Combine(workspace.WorkspaceRoot.FullName, "AspirePyReactApp"),
            ".aspire/");

        // Step 2: Navigate into the project directory so config resolution finds the
        // project-level aspire.config.json (which has the packages section).
        // See https://github.com/microsoft/aspire/issues/15623
        await auto.TypeAsync("cd AspirePyReactApp");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 3: Verify the generated TypeScript AppHost builds successfully.
        await auto.RunCommandAsync("npm run build", counter, TimeSpan.FromMinutes(2));

        // Step 4: Start the project and wait for the Python app's /health check. A failure in the
        // FastAPI lifespan, such as OpenTelemetry setup raising on import, keeps the app unhealthy.
        await auto.AspireStartAsync(counter);
        try
        {
            await auto.RunCommandAsync("aspire wait app --status healthy --timeout 300", counter, TimeSpan.FromMinutes(6));
        }
        finally
        {
            await auto.AspireStopAsync(counter);
        }
    }
}
