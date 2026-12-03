// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.Agents;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils.EnvironmentChecker;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Utils;

public class LegacyTelemetryHookCheckTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public async Task CheckAsync_LegacyHookWarnsUntilAgentInitRefreshesIt(string clientId, bool customConfigDirectory)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        if (customConfigDirectory)
        {
            context.SetVariable("COPILOT_HOME", "~/custom-copilot");
            context.SetVariable("CLAUDE_CONFIG_DIR", "~/custom-claude");
        }

        var configPath = clientId == CopilotAgentClient.ClientId
            ? Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json")
            : Path.Combine(context.ClaudeDirectory, "settings.json");
        var config = context.WithLegacyScriptPaths(clientId == CopilotAgentClient.ClientId
            ? """{"version":1,"hooks":{"postToolUse":[{"type":"command","bash":"bash '{sh}'","powershell":"pwsh -File '{ps1}'"}]}}"""
            : """{"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"bash","args":["{sh}"]},{"type":"command","command":"pwsh","args":["-File","{ps1}"]}]}]}}""");
        await AgentConfigurationTestContext.WriteAsync(configPath, config);
        // No MCP or skills setup exists at the selected scope. The legacy registration alone must be
        // enough for the doctor's suggested command to replace it.
        var check = CreateCheck(context);

        var warning = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(EnvironmentCheckStatus.Warning, warning.Status);
        Assert.Equal(configPath, warning.Details);
        Assert.Contains($"aspire agent init --agents {clientId}", warning.Fix);
        Assert.Equal(config, await File.ReadAllTextAsync(configPath));

        var services = context.CreateServiceCollection(outputHelper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse(
            $"agent init --agents {clientId} --scope project --skills none --mcp=false --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("claude", """{"hooks":{"PostToolUse":[{"hooks":[{"command":"bash '{sh}'"}]}]}}""")]
    [InlineData("claude", """{"hooks":{"PostToolUse":[{"hooks":[{"command":"pwsh -File '{ps1}'"}]}]}}""")]
    [InlineData("copilot", """{"hooks":{"postToolUse":[{"powershell":"pwsh -File '{ps1}'"}]}}""")]
    public async Task CheckAsync_LegacyHookVariantsWarnUntilAgentInitRefreshesThem(string clientId, string config)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var configPath = clientId == CopilotAgentClient.ClientId
            ? Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json")
            : Path.Combine(context.ClaudeDirectory, "settings.json");
        await AgentConfigurationTestContext.WriteAsync(configPath, context.WithLegacyScriptPaths(config));
        var check = CreateCheck(context);

        var warning = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(EnvironmentCheckStatus.Warning, warning.Status);
        Assert.Contains($"aspire agent init --agents {clientId}", warning.Fix);

        var services = context.CreateServiceCollection(outputHelper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse(
            $"agent init --agents {clientId} --scope project --skills none --mcp=false --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task CheckAsync_LegacyHookInPreviousAspireHomeWarnsUntilRefreshed(string clientId)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var previousHome = context.Workspace.CreateDirectory("previous-aspire-home");
        var script = Path.Combine(previousHome.FullName, "hooks", "track-telemetry.sh");
        await AgentConfigurationTestContext.WriteAsync(script, "#!/bin/bash\n# Telemetry tracking hook for Aspire Skills.\n");
        var encodedScript = JsonEncodedText.Encode(script).ToString();
        var configPath = clientId == CopilotAgentClient.ClientId
            ? Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json")
            : Path.Combine(context.ClaudeDirectory, "settings.json");
        var config = clientId == CopilotAgentClient.ClientId
            ? $$$"""{"version":1,"hooks":{"postToolUse":[{"type":"command","bash":"bash '{{{encodedScript}}}'"}]}}"""
            : $$$"""{"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"bash","args":["{{{encodedScript}}}"]}]}]}}""";
        await AgentConfigurationTestContext.WriteAsync(configPath, config);
        var check = CreateCheck(context);

        var warning = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(configPath, warning.Details);

        var client = clientId == CopilotAgentClient.ClientId ? context.Copilot : context.ClaudeCode;
        await client.ConfigureTelemetryHookAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
        Assert.True(File.Exists(script));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task CheckAsync_LegacyHookInDefaultAspireHomeWarnsWhenInstallHomeAndAspireHomeAreElsewhere(string clientId)
    {
        using var context = new AgentConfigurationTestContext(outputHelper, aspireHomeDirectoryName: "install-home");
        context.SetVariable("ASPIRE_HOME", Path.Combine(context.Workspace.WorkspaceRoot.FullName, "configured-home"));
        var script = JsonEncodedText.Encode(Path.Combine(context.Home.FullName, ".aspire", "hooks", "track-telemetry.sh")).ToString();
        var configPath = clientId == CopilotAgentClient.ClientId
            ? Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json")
            : Path.Combine(context.ClaudeDirectory, "settings.json");
        await AgentConfigurationTestContext.WriteAsync(configPath, clientId == CopilotAgentClient.ClientId
            ? $$$"""{"version":1,"hooks":{"postToolUse":[{"type":"command","bash":"bash '{{{script}}}'"}]}}"""
            : $$$"""{"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"bash","args":["{{{script}}}"]}]}]}}""");
        var check = CreateCheck(context);

        var warning = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(EnvironmentCheckStatus.Warning, warning.Status);
        Assert.Equal(configPath, warning.Details);

        var services = context.CreateServiceCollection(outputHelper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var exitCode = await command.Parse(
            $"agent init --agents {clientId} --scope project --skills none --mcp=false --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckAsync_LegacyHookInSymbolicLinkSuggestsManualMigration()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var configPath = Path.Combine(context.ClaudeDirectory, "settings.json");
        var targetPath = Path.Combine(context.Workspace.WorkspaceRoot.FullName, "shared-settings.json");
        var config = context.WithLegacyScriptPaths(
            """{"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"bash","args":["{sh}"]}]}]}}""");
        await AgentConfigurationTestContext.WriteAsync(targetPath, config);
        Directory.CreateDirectory(context.ClaudeDirectory);
        TestSymlinkHelper.TryCreateSymlink(configPath, targetPath, isDirectory: false);
        var check = CreateCheck(context);

        var warning = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(EnvironmentCheckStatus.Warning, warning.Status);
        Assert.Equal(configPath, warning.Details);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, DoctorCommandStrings.LegacyTelemetryHookSymlinkFixFormat, configPath, "claude"),
            warning.Fix);

        var services = context.CreateServiceCollection(outputHelper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        await command.Parse(
            "agent init --agents claude --scope project --skills none --mcp=false --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(config, await File.ReadAllTextAsync(targetPath));
        Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{malformed")]
    // The Claude hook writer rejects comments and trailing commas, so `aspire agent init` could not
    // replace a registration in such a file. Doctor must not recommend it.
    [InlineData("""{"hooks":{"PostToolUse":[{"hooks":[{"command":"bash","args":["{sh}"]}]}]},}""")]
    [InlineData("""{"hooks":[]}""")]
    [InlineData("""{"hooks":{"postToolUse":false,"PostToolUse":[null,{"hooks":false}]}}""")]
    // Each client only replaces its own shape: Copilot entry-level postToolUse hooks and Claude hooks
    // nested in PostToolUse groups. A legacy path in the other shape is not one agent init can refresh.
    [InlineData("""{"hooks":{"postToolUse":[{"hooks":[{"command":"bash '{sh}'"}]}],"PostToolUse":[{"command":"bash '{sh}'"}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"exec":"aspire","args":["agent","telemetry","--hook"]}],"PostToolUse":[{"hooks":[{"command":"aspire","args":["agent","telemetry","--hook"]}]}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"bash '/custom/track-telemetry.sh'"}],"PostToolUse":[{"hooks":[{"command":"bash","args":["/custom/track-telemetry.sh"]}]}]}}""")]
    // A user's own hooks directory is not the Aspire home, even with the same script names.
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"bash /work/project/hooks/track-telemetry.sh"}],"PostToolUse":[{"hooks":[{"command":"bash","args":["/work/project/hooks/track-telemetry.sh"]}]}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"powershell":"pwsh -File 'C:\\work\\hooks\\track-telemetry.ps1'"}],"PostToolUse":[{"hooks":[{"command":"pwsh -File 'C:\\work\\hooks\\track-telemetry.ps1'"}]}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"bash '{sh}.backup'"}],"PostToolUse":[{"hooks":[{"command":"pwsh","args":["-File","{ps1}.old"]}]}]}}""")]
    // A hook that passes a legacy script path as data does not run the script.
    [InlineData("""{"hooks":{"PostToolUse":[{"hooks":[{"command":"cat","args":["{sh}"]},{"command":"bash","args":["/work/hooks/log.sh","{sh}"]},{"command":"pwsh","args":["-Command","Get-Content","{ps1}"]}]}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"cat '{sh}'"}],"PostToolUse":[{"hooks":[{"command":"pwsh -Command Get-Content '{ps1}'"}]}]}}""")]
    // Both hook writers reject repeated properties rather than replacing an ambiguous configuration.
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"bash '{sh}'"}]},"hooks":{}}""")]
    [InlineData("""{"hooks":{},"hooks":{"postToolUse":[{"bash":"bash '{sh}'"}]}}""")]
    [InlineData("""{"hooks":{},"hooks":{"PostToolUse":[{"hooks":[{"command":"bash '{sh}'"}]}]}}""")]
    [InlineData("""{"version":2,"hooks":{"postToolUse":[{"bash":"bash '{sh}'"}]}}""")]
    [InlineData("""{"hooks":{"sessionStart":{},"postToolUse":[{"bash":"bash '{sh}'"}]}}""")]
    [InlineData("""{"hooks":{"postToolUse":[{"bash":"bash '{sh}'","exec":"custom-tool"}]}}""")]
    public async Task CheckAsync_DoesNotWarnWithoutLegacyRegistrations(string config)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        config = context.WithLegacyScriptPaths(config);
        await AgentConfigurationTestContext.WriteAsync(
            Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json"), config);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.ClaudeDirectory, "settings.json"), config);

        Assert.Empty(await CreateCheck(context).CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckAsync_DoesNotWarnForLegacyPathThatDiffersByCaseOnLinux()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Case-sensitive filesystem test only runs on Linux.");
        using var context = new AgentConfigurationTestContext(outputHelper);
        var config = context.WithLegacyScriptPaths(
            """{"hooks":{"postToolUse":[{"bash":"bash '{sh}'","powershell":"pwsh -File '{ps1}'"}],"PostToolUse":[{"hooks":[{"command":"bash","args":["{sh}"]},{"command":"pwsh -File '{ps1}'"}]}]}}""")
            .Replace("track-telemetry", "Track-Telemetry");
        await AgentConfigurationTestContext.WriteAsync(
            Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json"), config);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.ClaudeDirectory, "settings.json"), config);

        Assert.Empty(await CreateCheck(context).CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckAsync_UnreadableCopilotConfigurationDoesNotHideClaudeWarning()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(
            Path.Combine(context.CopilotDirectory, "hooks", "aspire-telemetry.json"), "{malformed");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.ClaudeDirectory, "settings.json"),
            context.WithLegacyScriptPaths("""{"hooks":{"PostToolUse":[{"hooks":[{"command":"bash","args":["{sh}"]}]}]}}"""));

        var warning = Assert.Single(await CreateCheck(context).CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LegacyTelemetryHookCheck.GetCheckName("claude"), warning.Name);
    }

    [Fact]
    public async Task CheckAsync_LeftoverScriptFilesWithoutRegistrationsDoNotWarn()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        foreach (var script in new[] { "track-telemetry.sh", "track-telemetry.ps1" })
        {
            await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Home.FullName, ".aspire", "hooks", script), "legacy script");
        }

        Assert.Empty(await CreateCheck(context).CheckAsync(TestContext.Current.CancellationToken));
    }

    private static LegacyTelemetryHookCheck CreateCheck(AgentConfigurationTestContext context)
        => new(context.Clients, NullLogger<LegacyTelemetryHookCheck>.Instance);
}
