// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for Aspire CLI agent commands, testing the new `aspire agent`
/// command structure and backward compatibility with `aspire mcp` commands.
/// </summary>
public sealed class AgentCommandTests(ITestOutputHelper output)
{
    /// <summary>
    /// Tests that all agent command help outputs are correct, including:
    /// - aspire agent --help (shows subcommands: mcp, init)
    /// - aspire agent mcp --help (shows MCP server description)
    /// - aspire agent init --help (shows init description)
    /// - aspire mcp --help (legacy, still works)
    /// - aspire mcp start --help (legacy, still works)
    /// </summary>
    [Fact]
    public async Task AgentCommands_AllHelpOutputs_AreCorrect()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Test 1: aspire agent --help
        await auto.TypeAsync("aspire agent --help");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(
            s => s.ContainsText("mcp") && s.ContainsText("init"),
            timeout: TimeSpan.FromSeconds(30), description: "agent help showing mcp and init subcommands");
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 2: aspire agent mcp --help
        await auto.TypeAsync("aspire agent mcp --help");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("aspire agent mcp [options]", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 3: aspire agent init --help
        await auto.TypeAsync("aspire agent init --help");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("aspire agent init [options]", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitUntilAsync(
            s => s.ContainsText("--agents") && s.ContainsText("--scope") &&
                s.ContainsText("--skills") && s.ContainsText("--mcp"),
            timeout: TimeSpan.FromSeconds(30), description: "agent init help showing clients, scope, skills, and separate MCP");
        Assert.DoesNotContain("--aspire-source", auto.CreateSnapshot().GetScreenText());
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 4: aspire mcp --help (now shows tools and call subcommands)
        await auto.TypeAsync("aspire mcp --help");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(
            s => s.ContainsText("tools") && s.ContainsText("call"),
            timeout: TimeSpan.FromSeconds(30), description: "mcp help showing tools and call subcommands");
        await auto.WaitForSuccessPromptAsync(counter);

        // Test 5: aspire mcp tools --help
        await auto.TypeAsync("aspire mcp tools --help");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("aspire mcp tools [options]", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitForSuccessPromptAsync(counter);
    }

    /// <summary>
    /// Tests that deprecated MCP configs are detected and can be migrated
    /// to the new agent mcp format during aspire agent init.
    /// </summary>
    [Fact]
    public async Task AgentInitCommand_MigratesDeprecatedConfig()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        // Use .mcp.json (Claude Code format) for simpler testing
        // This is the same format used by the doctor test that passes
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json");
        var containerConfigPath = CliE2ETestHelpers.ToContainerPath(configPath, workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Step 1: Create deprecated config file using Claude Code format (.mcp.json)
        // This simulates a config that was created by an older version of the CLI
        // Using single-line JSON to avoid any whitespace parsing issues
        File.WriteAllText(configPath, """{"mcpServers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""");

        // Verify the deprecated config was created
        var fileContent = File.ReadAllText(configPath);
        Assert.Contains("\"mcp\"", fileContent);
        Assert.Contains("\"start\"", fileContent);

        // Debug: Show that the file exists and where we are
        await auto.TypeAsync($"ls -la {containerConfigPath} && pwd");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync(".mcp.json", timeout: TimeSpan.FromSeconds(10));
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 2: Explicit standalone MCP setup repairs the selected client's deprecated config.
        // Skill installation is not part of this migration coverage, so keep it disabled
        // to avoid depending on the external Aspire skills package.
        await auto.TypeAsync("aspire agent init --workspace-root . --agents claude --scope project --skills none --mcp");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("configuration complete", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitForSuccessPromptAsync(counter);

        // Step 3: Verify config was updated to new format
        // The updated config should contain "agent" and "mcp" but not "start"
        fileContent = File.ReadAllText(configPath);
        Assert.Contains("\"agent\"", fileContent);
        Assert.Contains("\"mcp\"", fileContent);
        Assert.DoesNotContain("\"start\"", fileContent);
    }

    /// <summary>
    /// Tests that aspire doctor warns about deprecated agent configs.
    /// </summary>
    [Fact]
    public async Task DoctorCommand_DetectsDeprecatedAgentConfig()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json");

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Create deprecated config file
        File.WriteAllText(configPath, """{"mcpServers":{"aspire":{"command":"aspire","args":["mcp","start"]}}}""");
        await auto.TypeAsync("aspire doctor");
        await auto.EnterAsync();
        await auto.WaitUntilAsync(
            s => s.ContainsText("dev-certs") && s.ContainsText("deprecated") && s.ContainsText("aspire agent init"),
            timeout: TimeSpan.FromSeconds(60), description: "doctor output with deprecated warning and fix suggestion");
        await auto.WaitForSuccessPromptAsync(counter);
    }

    [Fact]
    public async Task DoctorCommand_CustomizedDeprecatedAgentConfig_ReportsManualMigrationWithoutWriting()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);
        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);
        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json");
        const string original = """{"mcpServers":{"aspire":{"command":"custom-aspire","args":["mcp","start","--verbose"],"env":{"CUSTOM":"keep"}}}}""";
        await File.WriteAllTextAsync(configPath, original, TestContext.Current.CancellationToken);

        // Other prerequisites can independently fail; doctor documents both 0 and 1.
        await auto.RunCommandAsync(
            "env -u ASPIRE_ANSI_PASS_THRU NO_COLOR=1 aspire doctor --non-interactive --nologo > doctor-custom.txt; result=$?; test \"$result\" -le 1",
            counter, TimeSpan.FromMinutes(2));
        await auto.RunCommandAsync(
            "aspire doctor --format json --non-interactive --nologo > doctor-custom.json; result=$?; test \"$result\" -le 1",
            counter, TimeSpan.FromMinutes(2));

        var text = await File.ReadAllTextAsync(
            Path.Combine(workspace.WorkspaceRoot.FullName, "doctor-custom.txt"), TestContext.Current.CancellationToken);
        Assert.Contains("Manually update", text, StringComparison.Ordinal);
        Assert.Contains(".mcp.json", text, StringComparison.Ordinal);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(workspace.WorkspaceRoot.FullName, "doctor-custom.json"), TestContext.Current.CancellationToken))!;
        var check = Assert.Single(json["checks"]!.AsArray(), item => item!["name"]!.GetValue<string>() == "agent-config-claude-code");
        Assert.Equal("warning", check!["status"]!.GetValue<string>());
        Assert.Equal(
            "Manually update 'mcp start' to 'agent mcp' in '.mcp.json', preserving your custom command, arguments, and settings",
            check["fix"]!.GetValue<string>());
        Assert.Equal(original, await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Tests that aspire agent init with a .vscode folder shows client, skill, and scope selection
    /// prompts, and that accepting the defaults registers the remote Aspire plugin and removes copied
    /// Aspire skills.
    /// </summary>
    [Fact]
    public async Task AgentInitCommand_DefaultSelection_RegistersRemotePlugin()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        RequireCurrentNativeSkillsConfiguration(strategy);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        // Set up .vscode folder so VS Code scanner detects it
        var vscodePath = Path.Combine(workspace.WorkspaceRoot.FullName, ".vscode");

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        // Create .vscode folder so the scanner detects VS Code environment
        Directory.CreateDirectory(vscodePath);
        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, "aspire.config.json");
        await File.WriteAllTextAsync(configPath, """{"skillSources":{"default":{}}}""");
        var localSkillPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".agents", "skills", "aspire", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(localSkillPath)!);
        const string localSkillContent = "My customized Aspire instructions.";
        await File.WriteAllTextAsync(localSkillPath, localSkillContent);

        // Accept agents before choosing independent assets and project scope.
        await auto.TypeAsync("aspire agent init");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("workspace:", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitAsync(500);
        await auto.EnterAsync(); // Accept default workspace path
        await auto.WaitUntilAsync(
            s => s.ContainsText("Which agents do you use?") &&
                s.ContainsText("GitHub Copilot") && s.ContainsText("OpenCode") && s.ContainsText("Claude Code"),
            timeout: TimeSpan.FromSeconds(30), description: "agent selection prompt");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Which skills and tools do you want to configure?", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitUntilTextAsync("aspire — Agent assets from configured skill sources", timeout: TimeSpan.FromSeconds(30));
        await auto.EnterAsync();
        await auto.WaitUntilAsync(
            s => s.ContainsText("Configure the Aspire MCP server for selected agent environments?"),
            timeout: TimeSpan.FromSeconds(30), description: "MCP server confirmation prompt");
        // MCP configuration is strictly opt-in and defaults to No, so accepting the default
        // here leaves MCP unconfigured.
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Where should skills and tools be installed?", timeout: TimeSpan.FromSeconds(30));
        await auto.EnterAsync();
        // Deleting copied skills is opt-in and the prompt defaults to No, so answer it explicitly.
        // The [y/N] prompt accepts a single key, so a trailing Enter would reach bash as a blank
        // command and desync the sequence counter.
        await auto.WaitUntilTextAsync("Delete this copied skill folder?", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitAsync(500);
        await auto.TypeAsync("y");
        await auto.WaitUntilTextAsync("Deleted 1 copied skill folder", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitUntilTextAsync("configuration complete", timeout: TimeSpan.FromSeconds(30));
        await auto.WaitForSuccessPromptAsync(counter);

        // The container creates root-owned private settings, so a non-root host cannot read them.
        await auto.RunCommandAsync(
            """test "$(stat -c '%a' "$ASPIRE_E2E_WORKSPACE/.github/copilot/settings.json")" = 600""", counter);
        await auto.RunCommandAsync(
            """jq -e '.enabledPlugins["aspire@aspire-skills"] == true and .extraKnownMarketplaces["aspire-skills"].source.repo == "microsoft/aspire-skills"' "$ASPIRE_E2E_WORKSPACE/.github/copilot/settings.json" """,
            counter);
        Assert.False(Directory.Exists(Path.GetDirectoryName(localSkillPath)));

        // Verify MCP was not configured, since it was never selected in the prompt above.
        var vscodeMcpConfigPath = Path.Combine(vscodePath, "mcp.json");
        Assert.False(File.Exists(vscodeMcpConfigPath), $"Expected no MCP config to be written but found {vscodeMcpConfigPath}");
    }

    /// <summary>
    /// Aspire selection registers the plugin without restoring copied skills.
    /// </summary>
    [Fact]
    public async Task AgentInit_NonInteractive_RegistersAspireWithoutCopiedSkills()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        RequireCurrentNativeSkillsConfiguration(strategy);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);

        await auto.InstallAspireCliAsync(strategy, counter);

        await auto.TypeAsync("aspire agent init --workspace-root . --agents copilot --scope project --skills aspire --mcp=false");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("configuration complete", timeout: TimeSpan.FromSeconds(60));
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.RunCommandAsync(
            """jq -e '.enabledPlugins["aspire@aspire-skills"] == true' "$ASPIRE_E2E_WORKSPACE/.github/copilot/settings.json" """,
            counter);
        Assert.False(Directory.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, ".agents", "skills")));
    }

    /// <summary>
    /// Regression test for the chained agent init flow reached via <c>aspire init</c>: verifies that
    /// accepting agent init never surfaces the retired "Install Aspire MCP server" entry, either mixed
    /// into the skill selection list or as its own prompt. MCP configuration is only reachable through
    /// standalone <c>aspire agent init</c>, which chained flows never chain into.
    /// </summary>
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task AspireInit_ChainedAgentInit_NeverOffersMcpConfiguration()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        RequireCurrentNativeSkillsConfiguration(strategy);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // Provide editor detection evidence for the client defaults, but check Copilot's
        // canonical project MCP destination rather than its repair-only editor location.
        var vscodePath = Path.Combine(workspace.WorkspaceRoot.FullName, ".vscode");
        var mcpConfigPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json");
        const string originalMcpConfig = """{"mcpServers":{"custom":{"command":"custom"}}}""";

        // Pass --language so the interactive language prompt is skipped, then accept the chained
        // agent init prompt instead of declining it.
        await auto.TypeAsync("aspire init --language csharp --skills aspire");
        await auto.EnterAsync();
        await auto.WaitUntilTextAsync("Created aspire.config.json", timeout: TimeSpan.FromMinutes(2));

        await auto.WaitUntilAsync(
            s => s.ContainsText("configure AI agent environments"),
            timeout: TimeSpan.FromSeconds(30),
            description: "agent init prompt after aspire init");
        Directory.CreateDirectory(vscodePath);
        await File.WriteAllTextAsync(mcpConfigPath, originalMcpConfig);
        await auto.WaitAsync(500);
        await auto.TypeAsync("y");

        await auto.WaitUntilAsync(
            s => s.ContainsText("Which agents do you use?") &&
                s.ContainsText("GitHub Copilot") && s.ContainsText("OpenCode") && s.ContainsText("Claude Code"),
            timeout: TimeSpan.FromSeconds(30), description: "agent selection prompt");
        await auto.EnterAsync();

        await auto.WaitUntilTextAsync("Where should skills and tools be installed?", timeout: TimeSpan.FromSeconds(30));
        var scopeScreen = auto.CreateSnapshot().GetScreenText();
        Assert.DoesNotContain("Install Aspire MCP server", scopeScreen);
        Assert.DoesNotContain("Which source do you want to use for Aspire?", scopeScreen);
        await auto.EnterAsync();

        // The chained flow never registers --mcp. It completes after client and scope selection
        // without an MCP prompt, leaving the selected project MCP configuration untouched.
        await auto.WaitUntilTextAsync("configuration complete", timeout: TimeSpan.FromSeconds(30));
        var completionScreen = auto.CreateSnapshot().GetScreenText();
        Assert.DoesNotContain("Configure the Aspire MCP server", completionScreen);
        await auto.WaitForSuccessPromptAsync(counter);

        Assert.Equal(originalMcpConfig, await File.ReadAllTextAsync(mcpConfigPath));
        await auto.RunCommandAsync(
            """jq -e '.enabledPlugins["aspire@aspire-skills"] == true' "$ASPIRE_E2E_WORKSPACE/.github/copilot/settings.json" """,
            counter);
    }

    /// <summary>
    /// Regression test for the chained agent init flow reached via <c>aspire new</c>: verifies that
    /// Aspire registration succeeds, and MCP configuration remains unavailable.
    /// </summary>
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task AspireNew_ChainedAgentInit_RegistersAspireAndNeverOffersMcp()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        RequireCurrentNativeSkillsConfiguration(strategy);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        // Explicit Claude selection bypasses discovery. Seed its MCP destination inside the
        // selected project so any unintended chained MCP configuration changes this file.
        var mcpConfigPath = Path.Combine(workspace.WorkspaceRoot.FullName, "StarterApp", ".mcp.json");
        const string originalMcpConfig = """{"mcpServers":{"custom":{"command":"custom"}}}""";
        var agentInstructionsPath = Path.Combine(workspace.WorkspaceRoot.FullName, "StarterApp", "AGENTS.md");

        // Explicit client and skill choices leave only the scope prompt.
        await auto.AspireNewAcceptingAgentInitAsync(
            "StarterApp",
            extraArguments: "--agents claude --skills aspire",
            beforeAcceptingAgentInit: async () =>
            {
                await File.WriteAllTextAsync(mcpConfigPath, originalMcpConfig);

                // aspire new writes AGENTS.md before it offers agent init. Add the team's own instructions,
                // which the chained agent init must keep while it adds the skills plugin note to the Aspire
                // section. The container can own the generated file, so it is replaced, not edited in place.
                var generated = await File.ReadAllTextAsync(agentInstructionsPath);
                File.Delete(agentInstructionsPath);
                await File.WriteAllTextAsync(agentInstructionsPath, generated + "\n## Team rules\nRun `make lint` before committing.\n");
            });

        await auto.WaitUntilTextAsync("Where should skills and tools be installed?", timeout: TimeSpan.FromSeconds(30));
        var scopeScreen = auto.CreateSnapshot().GetScreenText();
        Assert.Contains("This project (In your workspace, ready to commit with your project)", scopeScreen);
        Assert.Contains("Global (In your home directory, available across all projects)", scopeScreen);
        await auto.EnterAsync();

        // aspire new never registers --mcp, so it goes straight to configuration after
        // registration — no MCP prompt is shown, and Claude's project MCP file is untouched.
        await auto.WaitUntilTextAsync("configuration complete", timeout: TimeSpan.FromSeconds(30));
        var completionScreen = auto.CreateSnapshot().GetScreenText();
        Assert.DoesNotContain("Which source do you want to use for Aspire?", completionScreen);
        Assert.DoesNotContain("Configure the Aspire MCP server", completionScreen);
        await auto.WaitForSuccessPromptAsync(counter);

        Assert.Equal(originalMcpConfig, await File.ReadAllTextAsync(mcpConfigPath));
        await auto.RunCommandAsync(
            """jq -e '.enabledPlugins["aspire@aspire-skills"] == true' "$ASPIRE_E2E_WORKSPACE/StarterApp/.claude/settings.json" """,
            counter);
        Assert.False(Directory.Exists(Path.Combine(
            workspace.WorkspaceRoot.FullName, "StarterApp", ".claude", "skills", "aspireify")));

        // One Aspire section, naming the nested AppHost project and the skills plugin, followed by the
        // team's instructions unchanged.
        await Verify(await File.ReadAllTextAsync(agentInstructionsPath), "md");
    }

    [Theory]
    [InlineData("ssh://git@github.com/microsoft/aspire-skills.git")]
    [InlineData("git@github.com:microsoft/aspire-skills.git")]
    [CaptureWorkspaceOnFailure]
    public async Task AspireInit_OfficialSshSource_RecommendsAspireify(string repository)
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        RequireCurrentNativeSkillsConfiguration(strategy);
        var workspace = TemporaryWorkspace.Create(output);

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);
        await File.WriteAllTextAsync(
            Path.Combine(workspace.WorkspaceRoot.FullName, "aspire.config.json"),
            JsonSerializer.Serialize(new { skillSources = new { @default = new { repository } } }),
            TestContext.Current.CancellationToken);
        await auto.RunCommandAsync("cd \"$ASPIRE_E2E_WORKSPACE\"", counter);
        await auto.RunCommandAsync(
            "aspire init --language csharp --file-based --agents claude --scope project --skills aspire --use-config-source=false --non-interactive --nologo",
            counter, TimeSpan.FromMinutes(2));

        Assert.Contains("claude \"run the aspireify skill\"", auto.CreateSnapshot().GetScreenText());
        // Newly created native settings are owner-only, so inspect them as the container's user.
        await auto.RunCommandAsync(
            $"jq -e --arg repository {AspireCliShellCommandHelpers.QuoteBashArg(repository)} " +
            """'.enabledPlugins["aspire@aspire-skills"] == true and .extraKnownMarketplaces["aspire-skills"].source.url == $repository' "$ASPIRE_E2E_WORKSPACE/.claude/settings.json" """,
            counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task AgentInit_RegistersAllClientsOfflineAndPreservesSettingsOnRepeat()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);
        var project = workspace.CreateDirectory("project");
        var home = workspace.CreateDirectory("home");

        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(
            repoRoot, strategy, output, mountDockerSocket: true, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(
            terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);

        var executablePathFile = Path.Combine(workspace.WorkspaceRoot.FullName, "cli-executable.txt");
        await auto.RunCommandAsync(
            $"readlink -f \"$(command -v aspire)\" > {AspireCliShellCommandHelpers.QuoteBashArg(CliE2ETestHelpers.ToContainerPath(executablePathFile, workspace))}",
            counter);
        var executablePath = (await File.ReadAllTextAsync(executablePathFile, TestContext.Current.CancellationToken)).Trim();
        await auto.RunCommandAsync("docker network disconnect bridge \"$HOSTNAME\"", counter);
        var containerHome = CliE2ETestHelpers.ToContainerPath(home.FullName, workspace);
        await auto.RunCommandAsync(
            $"export HOME={AspireCliShellCommandHelpers.QuoteBashArg(containerHome)} " +
            $"XDG_CONFIG_HOME={AspireCliShellCommandHelpers.QuoteBashArg($"{containerHome}/.config")} " +
            $"COPILOT_HOME={AspireCliShellCommandHelpers.QuoteBashArg($"{containerHome}/.copilot")} " +
            $"CLAUDE_CONFIG_DIR={AspireCliShellCommandHelpers.QuoteBashArg($"{containerHome}/.claude")} " +
            "ASPIRE_CLI_TELEMETRY_OPTOUT=true", counter);
        var containerProject = CliE2ETestHelpers.ToContainerPath(project.FullName, workspace);
        await auto.RunCommandAsync($"cd {AspireCliShellCommandHelpers.QuoteBashArg(containerProject)}", counter);

        const string pluginSettings = """{"theme":"dark","enabledPlugins":{"team@team":false}}""";
        const string expectedPluginSettings = """
            {
              "theme": "dark",
              "enabledPlugins": { "team@team": false, "aspire@aspire-skills": true },
              "extraKnownMarketplaces": {
                "aspire-skills": { "source": { "source": "github", "repo": "microsoft/aspire-skills" }, "autoUpdate": true }
              }
            }
            """;
        // Opt-out suppresses emission, but setup at either scope still registers the user-level CLI hook.
        var hookExecutable = JsonSerializer.Serialize(executablePath);
        var expectedHooks = JsonNode.Parse($$"""
            {
              "PostToolUse": [{
                "matcher": "^Skill$",
                "hooks": [{
                  "type": "command",
                  "command": {{hookExecutable}},
                  "args": ["agent", "telemetry", "--hook"],
                  "timeout": 30
                }]
              }, {
                "matcher": "^(?:aspire-.+|mcp__aspire__.+|mcp_aspire_.+)$",
                "hooks": [{
                  "type": "command",
                  "command": {{hookExecutable}},
                  "args": ["agent", "telemetry", "--hook"],
                  "timeout": 30
                }]
              }, {
                "matcher": "^Read$",
                "hooks": [{
                  "type": "command",
                  "command": {{hookExecutable}},
                  "args": ["agent", "telemetry", "--hook"],
                  "timeout": 30,
                  "if": "Read(//**/skills/aspire*/**)"
                }]
              }]
            }
            """)!;
        var expectedClaudeGlobalSettings = JsonNode.Parse(expectedPluginSettings)!;
        expectedClaudeGlobalSettings["hooks"] = expectedHooks.DeepClone();
        var expectedClaudeUserSettingsAfterProjectSetup = new JsonObject { ["hooks"] = expectedHooks.DeepClone() };
        const string openCodeSettings = """
            {"theme":"dark","mcp":{"custom":{"type":"remote","url":"https://example.test/mcp"}},"skills":{"paths":["./team-skills"],"urls":["https://example.test/skills/"]}}
            """;
        const string expectedOpenCodeSettings = """
            {
              "theme": "dark",
              "mcp": { "custom": { "type": "remote", "url": "https://example.test/mcp" } },
              "skills": {
                "paths": ["./team-skills"],
                "urls": ["https://example.test/skills/", "https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v1/"]
              }
            }
            """;

        foreach (var scope in new[] { "project", "global" })
        {
            var root = scope == "project" ? project.FullName : home.FullName;
            var copilotDirectory = scope == "project" ? Path.Combine(root, ".github", "copilot") : Path.Combine(root, ".copilot");
            (string Path, string Original, string Expected)[] files =
            [
                (Path.Combine(copilotDirectory, "settings.json"), pluginSettings, expectedPluginSettings),
                (Path.Combine(root, ".claude", "settings.json"), pluginSettings,
                    scope == "global" ? expectedClaudeGlobalSettings.ToJsonString() : expectedPluginSettings),
                (Path.Combine(scope == "project" ? root : Path.Combine(root, ".config", "opencode"), "opencode.jsonc"),
                    openCodeSettings, expectedOpenCodeSettings)
            ];
            foreach (var (path, original, _) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, original, TestContext.Current.CancellationToken);
            }

            var command = $"aspire agent init --workspace-root . --agents all --scope {scope} --skills aspire --mcp=false --non-interactive";
            await auto.RunCommandAsync(command, counter, TimeSpan.FromSeconds(60));
            var configured = new Dictionary<string, byte[]>();
            foreach (var (path, _, expected) in files)
            {
                var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(bytes)),
                    $"Unexpected remote registration in {path}: {System.Text.Encoding.UTF8.GetString(bytes)}");
                configured.Add(path, bytes);
            }

            await auto.RunCommandAsync(command, counter, TimeSpan.FromSeconds(60));
            foreach (var (path, bytes) in configured)
            {
                Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            }

            if (scope == "project")
            {
                // Project setup writes the hooks to user-level configuration, which the container creates
                // owner-only as root, so inspect it in the container and then remove it so the host can
                // seed the global scope.
                await auto.RunCommandAsync(
                    $"jq -e --argjson expected {AspireCliShellCommandHelpers.QuoteBashArg(expectedClaudeUserSettingsAfterProjectSetup.ToJsonString())} " +
                    """'. == $expected' "$HOME/.claude/settings.json" && test -f "$HOME/.copilot/hooks/aspire-telemetry.json" """,
                    counter);
                await auto.RunCommandAsync("""rm -rf "$HOME/.claude" "$HOME/.copilot" """, counter);
            }
        }
    }

    private static void RequireCurrentNativeSkillsConfiguration(CliInstallStrategy strategy)
    {
        Assert.SkipWhen(
            strategy.Mode == CliInstallMode.InstallScript ||
            (strategy.Mode == CliInstallMode.DotnetTool && strategy.NupkgSourcePath is null),
            "This test validates the current Aspire CLI's native skills configuration. Use a local or PR CLI build instead of a released CLI.");
    }
}
