// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.Agents;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils.EnvironmentChecker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Utils;

public class DeprecatedAgentConfigCheckTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(".mcp.json", "mcpServers", """{"command":"aspire","args":["mcp","start","--apphost","app.cs"],"env":{"CUSTOM":"keep"}}""")]
    [InlineData(".mcp.json", "mcpServers", """{"command":"custom-aspire","args":["mcp","start"],"unknown":true}""")]
    [InlineData(".vscode/mcp.json", "servers", """{"command":"aspire","args":["mcp","start","--verbose"]}""")]
    [InlineData(".github/copilot/mcp.json", "servers", """{"command":"aspire","args":["mcp","start","--verbose"]}""")]
    [InlineData("opencode.jsonc", "mcp", """{"type":"local","command":["aspire","mcp","start","--apphost","app.cs"],"enabled":false}""")]
    public async Task CheckAsync_CustomizedDeprecatedCommand_RequiresManualMigration(
        string relativePath, string serversKey, string server)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, relativePath);
        var original = $$"""{ "preference": true, "{{serversKey}}": { "aspire": {{server}}, "other": { "command": "keep" } } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, original);
        var config = JsonNode.Parse(original)!.AsObject();
        Assert.False(McpConfigFileHelper.UpdateDeprecatedCommand(config, serversKey));
        var check = CreateCheck(workspace.WorkspaceRoot);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(EnvironmentCheckStatus.Warning, result.Status);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, relativePath, "mcp start", "agent mcp"),
            result.Fix);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(".mcp.json", "mcpServers", """{"command":"aspire","args":["mcp","start"],"env":{"CUSTOM":"keep"}}""", nameof(AgentCommandStrings.Environment_ClaudeCode))]
    [InlineData(".vscode/mcp.json", "servers", """{"command":"aspire","args":["mcp","start"],"env":{"CUSTOM":"keep"}}""", nameof(AgentCommandStrings.Environment_Copilot))]
    [InlineData(".github/copilot/mcp.json", "servers", """{"command":"aspire","args":["mcp","start"],"env":{"CUSTOM":"keep"}}""", nameof(AgentCommandStrings.Environment_Copilot))]
    [InlineData("opencode.jsonc", "mcp", """{"type":"local","command":["aspire","mcp","start"],"enabled":false}""", nameof(AgentCommandStrings.Environment_OpenCode))]
    public async Task CheckAsync_ExactDeprecatedCommand_OffersWorkingAutomaticRepair(
        string relativePath, string serversKey, string server, string pickerLabelResource)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, relativePath);
        var original = $$"""{ "{{serversKey}}": { "aspire": {{server}} } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, original);
        var check = CreateCheck(workspace.WorkspaceRoot);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        var pickerLabel = AgentCommandStrings.ResourceManager.GetString(pickerLabelResource, CultureInfo.CurrentUICulture);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigFix, "aspire agent init", pickerLabel), result.Fix);
        var config = JsonNode.Parse(original)!.AsObject();
        Assert.True(McpConfigFileHelper.UpdateDeprecatedCommand(config, serversKey));
        var updated = config[serversKey]!["aspire"]!;
        if (relativePath is "opencode.jsonc")
        {
            Assert.Equal(new[] { "aspire", "agent", "mcp" },
                updated["command"]!.AsArray().Select(argument => argument!.GetValue<string>()));
            Assert.False(updated["enabled"]!.GetValue<bool>());
        }
        else
        {
            Assert.Equal("aspire", updated["command"]!.GetValue<string>());
            Assert.Equal(new[] { "agent", "mcp" },
                updated["args"]!.AsArray().Select(argument => argument!.GetValue<string>()));
            Assert.Equal("keep", updated["env"]!["CUSTOM"]!.GetValue<string>());
        }
        await File.WriteAllTextAsync(path, config.ToJsonString());
        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckAsync_SymbolicLinkConfig_RequiresManualMigration()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Symlink test only runs on Linux/macOS where unprivileged symlink creation is reliable.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var targetPath = Path.Combine(workspace.WorkspaceRoot.FullName, "shared-mcp.json");
        await File.WriteAllTextAsync(targetPath, """{ "mcpServers": { "aspire": {"command":"aspire","args":["mcp","start"]} } }""");
        File.CreateSymbolicLink(Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json"), targetPath);
        var check = CreateCheck(workspace.WorkspaceRoot);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, ".mcp.json", "mcp start", "agent mcp"),
            result.Fix);
    }

    [Theory]
    [InlineData("opencode.jsonc", "mcp", """["aspire","mcp","start"]""")]
    [InlineData("opencode.jsonc", "mcp", """["aspire","mcp","start","--verbose"]""")]
    [InlineData(".vscode/mcp.json", "servers", "\"aspire\",\"args\":[\"mcp\",\"start\"]")]
    [InlineData(".vscode/mcp.json", "servers", "\"custom-aspire\",\"args\":[\"mcp\",\"start\",\"--verbose\"]")]
    public async Task CheckAsync_CommentedJsonc_ReportsManualMigrationWithoutWriting(
        string relativePath, string serversKey, string command)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, relativePath);
        var original =
            $$"""
            {
                // Keep this comment and the surrounding JSONC.
                "{{serversKey}}": {
                    "aspire": { "command": {{command}}, },
                    "other": { "url": "https://example.test/a//b" },
                },
                "preference": true,
            }
            """;
        await AgentConfigurationTestContext.WriteAsync(path, original);
        var check = CreateCheck(workspace.WorkspaceRoot);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, relativePath, "mcp start", "agent mcp"),
            result.Fix);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("opencode.json", """{"mcp":{"aspire":{"type":"local","command":["aspire","agent","mcp"]}}}""")]
    [InlineData("opencode.jsonc", """{"mcp":{"servers":{"aspire":{"type":"local","command":["aspire","agent","mcp"]}}}}""")]
    public async Task CheckAsync_ShadowedOpenCodeCommand_RequiresManualMigration(string higherFileName, string higherConfig)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var path = Path.Combine(context.Project.FullName, "opencode.jsonc");
        var higherPath = Path.Combine(context.Project.FullName, ".opencode", higherFileName);
        const string original = """{"mcp":{"aspire":{"command":["aspire","mcp","start"]}}}""";
        await AgentConfigurationTestContext.WriteAsync(path, original);
        await AgentConfigurationTestContext.WriteAsync(higherPath, higherConfig);
        var check = CreateCheck(context.Project);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));
        var repair = await context.ConfigureMcpAsync(context.OpenCode, AgentConfigurationScope.Project);

        Assert.False(repair.Repaired);
        Assert.Equal(higherPath, repair.Path);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, "opencode.jsonc", "mcp start", "agent mcp"),
            result.Fix);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(higherConfig, await File.ReadAllTextAsync(higherPath));
    }

    [Theory]
    [InlineData("""{"mcp":{"aspire":{"command":["aspire","mcp","start"]}}}""", true)]
    [InlineData("""{"mcp":""", false)]
    public async Task CheckAsync_OpenCodeHigherPrecedenceOwner_RequiresManualMigration(
        string higherConfig, bool repairable)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var path = Path.Combine(context.Project.FullName, "opencode.jsonc");
        var higherPath = Path.Combine(context.Project.FullName, ".opencode", "opencode.jsonc");
        const string original = """{"mcp":{"aspire":{"command":["aspire","mcp","start"]}}}""";
        await AgentConfigurationTestContext.WriteAsync(path, original);
        await AgentConfigurationTestContext.WriteAsync(higherPath, higherConfig);
        var check = CreateCheck(context.Project);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, "opencode.jsonc", "mcp start", "agent mcp"),
            result.Fix);
        if (repairable)
        {
            var repair = await context.ConfigureMcpAsync(context.OpenCode, AgentConfigurationScope.Project);
            Assert.True(repair.Repaired);
            Assert.Equal(higherPath, repair.Path);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => context.ConfigureMcpAsync(context.OpenCode, AgentConfigurationScope.Project));
        }
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("agent", "mcp", false)]
    [InlineData("mcp", "start", true)]
    public async Task CheckAsync_OpenCodeNativeServerShadowsLegacyEntry_RequiresManualMigration(
        string nativeVerb, string nativeSubcommand, bool repairsNativeServer)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var path = Path.Combine(context.Project.FullName, "opencode.jsonc");
        var original =
            $$"""
            {
                "mcp": {
                    "aspire": { "command": ["aspire", "mcp", "start"] },
                    "servers": {
                        "aspire": { "type": "local", "command": ["aspire", "{{nativeVerb}}", "{{nativeSubcommand}}"] }
                    }
                }
            }
            """;
        await AgentConfigurationTestContext.WriteAsync(path, original);
        var check = CreateCheck(context.Project);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));
        var repair = await context.ConfigureMcpAsync(context.OpenCode, AgentConfigurationScope.Project);

        Assert.Equal(repairsNativeServer, repair.Repaired);
        var manualFix = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, "opencode.jsonc", "mcp start", "agent mcp");
        Assert.Equal(manualFix, result.Fix);
        Assert.Equal(manualFix, Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken)).Fix);
    }

    [Fact]
    public async Task CheckAsync_OpenCodeInheritedCommand_OffersWorkingAutomaticRepair()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var path = Path.Combine(context.Project.FullName, "opencode.jsonc");
        var higherPath = Path.Combine(context.Project.FullName, ".opencode", "opencode.jsonc");
        await AgentConfigurationTestContext.WriteAsync(path, """{"mcp":{"aspire":{"command":["aspire","mcp","start"]}}}""");
        await AgentConfigurationTestContext.WriteAsync(higherPath, """{"mcp":{"aspire":{"enabled":false}}}""");
        var check = CreateCheck(context.Project);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));
        var repair = await context.ConfigureMcpAsync(context.OpenCode, AgentConfigurationScope.Project);

        Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigFix, "aspire agent init", AgentCommandStrings.Environment_OpenCode), result.Fix);
        Assert.True(repair.Repaired);
        Assert.Equal(path, repair.Path);
        Assert.Empty(await check.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(".mcp.json", """{"mcpServers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""")]
    [InlineData(".vscode/mcp.json", """{"servers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""")]
    [InlineData(".github/copilot/mcp.json", """{"servers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""")]
    [InlineData("opencode.jsonc", """{"mcp":{"aspire":{"command":["aspire","mcp","start"]}}}""")]
    public async Task CheckAsync_DeprecatedCommandOutsideDefaultWorkspaceRoot_RequiresManualMigration(
        string relativePath, string config)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot;
        var workingDirectory = root.CreateSubdirectory("apps");
        var path = Path.Combine(workingDirectory.FullName, relativePath);
        await AgentConfigurationTestContext.WriteAsync(path, config);
        var check = CreateCheck(workingDirectory, root);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, relativePath, "mcp start", "agent mcp"),
            result.Fix);
    }

    [Theory]
    [InlineData(".mcp.json", """{"mcpServers":{"aspire":{"args":[{},"start"]}}}""")]
    [InlineData(".mcp.json", """{"mcpServers":{"aspire":{"args":["mcp",true]}}}""")]
    [InlineData(".mcp.json", """[]""")]
    [InlineData(".mcp.json", """{"mcpServers":{},"mcpServers":{}}""")]
    [InlineData(".mcp.json", """{"mcpServers":{"aspire":{"args":["\uD800","start"]}}}""")]
    [InlineData(".mcp.json", """{"mcpServers":{"aspire":{"command":"\uD800","args":["mcp","start"]}}}""")]
    [InlineData("opencode.jsonc", """{"mcp":{"aspire":{"command":["aspire",{},"start",],},},}""")]
    [InlineData("opencode.jsonc", """{"mcp":{"aspire":{"command":["aspire","mcp",[]]}}}""")]
    public async Task CheckAsync_MalformedConfig_DoesNotSuppressOtherWarnings(string invalidPath, string invalidConfig)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        await File.WriteAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, invalidPath), invalidConfig);
        var validPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".vscode", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(validPath)!);
        await File.WriteAllTextAsync(validPath, """{"servers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""");
        var check = CreateCheck(workspace.WorkspaceRoot);

        var result = Assert.Single(await check.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal(DeprecatedAgentConfigCheck.GetCheckName("VS Code"), result.Name);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigFix, "aspire agent init", AgentCommandStrings.Environment_Copilot), result.Fix);
    }

    private static DeprecatedAgentConfigCheck CreateCheck(DirectoryInfo workingDirectory, DirectoryInfo? gitRoot = null)
        => new(
            TestExecutionContextHelper.CreateExecutionContext(workingDirectory),
            new TestEnvironment(),
            new TestGitRepository { GetRootAsyncCallback = _ => Task.FromResult(gitRoot) },
            NullLogger<DeprecatedAgentConfigCheck>.Instance);
}
