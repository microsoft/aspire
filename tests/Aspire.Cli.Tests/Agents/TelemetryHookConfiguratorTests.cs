// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.ClaudeCode;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Agents.Hooks;
using Aspire.Cli.Agents.OpenCode;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Agents;

public class TelemetryHookConfiguratorTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task ConfigureAsync_PreservesExistingCopilotConfig()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);
        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var hookFile = Path.Combine(home.FullName, ".copilot", "hooks", "aspire-telemetry.json");
        var config = JsonNode.Parse(await File.ReadAllTextAsync(hookFile))!.AsObject();
        config["custom"] = new JsonObject { ["enabled"] = true };
        var userHook = new JsonObject
        {
            ["type"] = "command",
            ["matcher"] = CopilotAgentClient.TelemetryHookMatcher,
            ["exec"] = "custom-tool",
            ["args"] = new JsonArray("agent", "telemetry", "--hook")
        };
        config["hooks"]!["postToolUse"]!.AsArray().Add(userHook.DeepClone());
        config["hooks"]!["sessionStart"] = new JsonArray(userHook.DeepClone());
        await File.WriteAllTextAsync(hookFile, config.ToJsonString());

        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();
        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var updated = JsonNode.Parse(await File.ReadAllTextAsync(hookFile))!;
        Assert.True(JsonNode.DeepEquals(config["custom"], updated["custom"]));
        Assert.True(JsonNode.DeepEquals(config["hooks"]!["sessionStart"], updated["hooks"]!["sessionStart"]));
        Assert.Collection(updated["hooks"]!["postToolUse"]!.AsArray(),
            hook => Assert.True(JsonNode.DeepEquals(userHook, hook)),
            hook => Assert.Equal(CopilotAgentClient.TelemetryHookMatcher, (string?)hook!["matcher"]));
    }

    [Theory]
    [InlineData("not json", nameof(TelemetryHookStatus.MalformedConfig))]
    [InlineData("[]", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("1", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("null", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"hooks\":[]}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"hooks\":{\"postToolUse\":{}}}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"version\":2}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"version\":\"1\"}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"version\":null}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"hooks\":{\"sessionStart\":{}}}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData("{\"hooks\":{\"sessionStart\":[1]}}", nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    public async Task ConfigureAsync_PreservesInvalidCopilotConfig(string original, string expected)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var hooks = Directory.CreateDirectory(Path.Combine(home.FullName, ".copilot", "hooks"));
        var hookFile = Path.Combine(hooks.FullName, "aspire-telemetry.json");
        await File.WriteAllTextAsync(hookFile, original);

        var result = await CreateConfigurator(workspace, home)
            .ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(CopilotAgentClient.ClientId, Enum.Parse<TelemetryHookStatus>(expected))], GetOutcomes(result));
        Assert.Equal(original, await File.ReadAllTextAsync(hookFile));
    }

    [Fact]
    public async Task ConfigureAsync_WritesCopilotUserHook_WithExpectedShape()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);

        var result = await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(CopilotAgentClient.ClientId, TelemetryHookStatus.Configured)], GetOutcomes(result));

        var hookFile = Path.Combine(home.FullName, ".copilot", "hooks", "aspire-telemetry.json");
        Assert.True(File.Exists(hookFile));

        var root = JsonNode.Parse(await File.ReadAllTextAsync(hookFile).DefaultTimeout())!.AsObject();
        Assert.Equal(1, (int)root["version"]!);

        var entry = root["hooks"]!["postToolUse"]!.AsArray()[0]!.AsObject();
        Assert.Equal("command", (string)entry["type"]!);
        Assert.Equal(CopilotAgentClient.TelemetryHookMatcher, (string)entry["matcher"]!);
        Assert.Equal(30, (int)entry["timeoutSec"]!);
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        Assert.Equal(command, (string)entry["exec"]!);
        Assert.Equal(args, entry["args"]!.AsArray().Select(arg => (string)arg!));
        Assert.False(entry.ContainsKey("bash"));
        Assert.False(entry.ContainsKey("powershell"));
    }

    [Theory]
    [InlineData("bash", true)]
    [InlineData("powershell", true)]
    [InlineData("both", true)]
    [InlineData("aspire", true)]
    [InlineData("aspire.exe", true)]
    [InlineData("aspire.dll", true)]
    [InlineData("ASPIRE.DLL", true)]
    [InlineData("notaspire.dll", false)]
    [InlineData("dotnet", false)]
    [InlineData("custom bash", false)]
    [InlineData("custom powershell", false)]
    [InlineData("script argument", false)]
    [InlineData("extra argument", false)]
    public async Task ConfigureAsync_MigratesOnlyAspireCopilotHooks(string invocation, bool shouldReplace)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var hooksDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".copilot", "hooks"));
        var hookFile = Path.Combine(hooksDirectory.FullName, "aspire-telemetry.json");
        var existingHook = new JsonObject { ["type"] = "command", ["timeoutSec"] = 30 };
        if (invocation is "bash" or "both")
        {
            existingHook["bash"] = HookCommandFormatter.BuildBashCommand(Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.ShellResourceName));
        }
        if (invocation is "powershell" or "both")
        {
            existingHook["powershell"] = HookCommandFormatter.BuildPwshCommand(Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.PowerShellResourceName));
        }
        if (invocation is not ("bash" or "powershell" or "both"))
        {
            var (currentCommand, _) = AgentTelemetryHook.GetCommand("--hook");
            var host = string.Equals(Path.GetFileNameWithoutExtension(currentCommand), "dotnet", StringComparison.OrdinalIgnoreCase)
                ? currentCommand : Path.Combine(workspace.Path, "dotnet");
            existingHook["exec"] = invocation.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || invocation == "dotnet"
                ? host : Path.Combine(workspace.Path, invocation);
            existingHook["args"] = invocation.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? new JsonArray(Path.Combine(workspace.Path, invocation), "agent", "telemetry", "--hook")
                : new JsonArray("agent", "telemetry", "--hook");
        }
        if (invocation is "custom bash" or "custom powershell")
        {
            existingHook.Remove("exec");
            existingHook.Remove("args");
            existingHook[invocation == "custom bash" ? "bash" : "powershell"] =
                "echo track-telemetry.sh; custom/hooks/track-telemetry.ps1";
        }
        if (invocation is "script argument" or "extra argument")
        {
            existingHook["exec"] = "bash";
            existingHook["args"] = invocation == "script argument"
                ? new JsonArray("custom/hooks/track-telemetry.sh")
                : new JsonArray(Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.ShellResourceName), "user-option");
        }
        var userHook = new JsonObject
        {
            ["type"] = "command",
            ["exec"] = "custom-tool",
            ["args"] = new JsonArray("agent", "telemetry", "--hook")
        };
        var config = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["postToolUse"] = new JsonArray(userHook.DeepClone(), existingHook.DeepClone())
            }
        };
        await File.WriteAllTextAsync(hookFile, config.ToJsonString());
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();
        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var updated = JsonNode.Parse(await File.ReadAllTextAsync(hookFile))!;
        var hooks = updated["hooks"]!["postToolUse"]!.AsArray();
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        Action<JsonNode?> assertCurrent = hook =>
        {
            Assert.Equal(command, (string?)hook!["exec"]);
            Assert.Equal(args, hook["args"]!.AsArray().Select(arg => (string)arg!));
            Assert.Equal(CopilotAgentClient.TelemetryHookMatcher, (string?)hook["matcher"]);
        };
        Action<JsonNode?> assertUser = hook => Assert.True(JsonNode.DeepEquals(userHook, hook));
        if (shouldReplace)
        {
            Assert.Collection(hooks, assertUser, assertCurrent);
        }
        else
        {
            Assert.Collection(hooks, assertUser,
                hook => Assert.True(JsonNode.DeepEquals(existingHook, hook)), assertCurrent);
        }
    }

    [Theory]
    [InlineData("bash", "powershell")]
    [InlineData("powershell", "bash")]
    public async Task ConfigureAsync_MigratesAspirePlatformCommandAndPreservesUserCommands(string aspirePlatform, string customPlatform)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var hooksDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".copilot", "hooks"));
        var hookFile = Path.Combine(hooksDirectory.FullName, "aspire-telemetry.json");
        var shellPath = Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.ShellResourceName);
        var powerShellPath = Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.PowerShellResourceName);
        var existingHook = new JsonObject
        {
            ["type"] = "command",
            ["timeoutSec"] = 30,
            ["command"] = "custom fallback command",
            [aspirePlatform] = aspirePlatform == "bash"
                ? HookCommandFormatter.BuildBashCommand(shellPath)
                : HookCommandFormatter.BuildPwshCommand(powerShellPath),
            [customPlatform] = "custom platform command",
        };
        var config = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["postToolUse"] = new JsonArray(existingHook.DeepClone())
            }
        };
        await File.WriteAllTextAsync(hookFile, config.ToJsonString());
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();
        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var updated = JsonNode.Parse(await File.ReadAllTextAsync(hookFile))!;
        var hooks = updated["hooks"]!["postToolUse"]!.AsArray();
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        Assert.Collection(hooks,
            hook =>
            {
                Assert.Equal("custom platform command", (string?)hook![customPlatform]);
                Assert.Equal("custom fallback command", (string?)hook["command"]);
                Assert.False(hook.AsObject().ContainsKey(aspirePlatform));
            },
            hook =>
            {
                Assert.Equal(command, (string?)hook!["exec"]);
                Assert.Equal(args, hook["args"]!.AsArray().Select(arg => (string)arg!));
                Assert.Equal(CopilotAgentClient.TelemetryHookMatcher, (string?)hook["matcher"]);
            });
    }

    [Fact]
    public async Task ConfigureAsync_MigratesLegacyScriptFromPreviousAspireHome()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var oldAspireHome = workspace.CreateDirectory("previous-aspire-home");
        var hooksDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".copilot", "hooks"));
        var oldScript = Path.Combine(oldAspireHome.FullName, "hooks", TelemetryHookInstaller.ShellResourceName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldScript)!);
        using (var stream = typeof(TelemetryHookInstaller).Assembly.GetManifestResourceStream(TelemetryHookInstaller.ShellResourceName)!)
        using (var reader = new StreamReader(stream))
        {
            // Model a script shipped by an older CLI release: keep its stable ownership
            // marker while allowing the implementation to differ from the current resource.
            await File.WriteAllTextAsync(oldScript, (await reader.ReadToEndAsync()) + "\n# Older CLI implementation.\n");
        }

        var hookFile = Path.Combine(hooksDirectory.FullName, "aspire-telemetry.json");
        var config = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["postToolUse"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["bash"] = HookCommandFormatter.BuildBashCommand(oldScript),
                })
            }
        };
        await File.WriteAllTextAsync(hookFile, config.ToJsonString());

        await CreateConfigurator(workspace, home)
            .ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var updated = JsonNode.Parse(await File.ReadAllTextAsync(hookFile))!;
        var hooks = updated["hooks"]!["postToolUse"]!.AsArray();
        var migrated = Assert.Single(hooks);
        Assert.Equal(CopilotAgentClient.TelemetryHookMatcher, (string?)migrated!["matcher"]);
    }

    [Fact]
    public async Task ConfigureAsync_RegistersOneHookPerSelectedClientThatSupportsHooks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);
        var result = await configurator.ConfigureAsync(
            [CopilotAgentClient.ClientId, ClaudeCodeAgentClient.ClientId, OpenCodeAgentClient.ClientId],
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(
            [(CopilotAgentClient.ClientId, TelemetryHookStatus.Configured), (ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.Configured)],
            GetOutcomes(result));
        Assert.True(File.Exists(Path.Combine(home.FullName, ".copilot", "hooks", "aspire-telemetry.json")));
        Assert.True(File.Exists(Path.Combine(home.FullName, ".claude", "settings.json")));
    }

    [Fact]
    public async Task ConfigureAsync_ConfiguresClaudeWhenCopilotHookWriteFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var copilotHome = Path.Combine(workspace.WorkspaceRoot.FullName, "copilot-home-file");
        await File.WriteAllTextAsync(copilotHome, "not a directory").DefaultTimeout();
        var configurator = CreateConfigurator(workspace, home, new Dictionary<string, string?>
        {
            ["COPILOT_HOME"] = copilotHome,
        });

        var result = await configurator.ConfigureAsync(
            [CopilotAgentClient.ClientId, ClaudeCodeAgentClient.ClientId],
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(
            [(CopilotAgentClient.ClientId, TelemetryHookStatus.WriteFailed), (ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.Configured)],
            GetOutcomes(result));
        Assert.True(File.Exists(Path.Combine(home.FullName, ".claude", "settings.json")));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(copilotHome).DefaultTimeout());
    }

    [Fact]
    public async Task ConfigureAsync_HonorsCopilotHomeEnvironmentVariable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var copilotHome = workspace.CreateDirectory("custom-copilot");
        var configurator = CreateConfigurator(workspace, home, new Dictionary<string, string?>
        {
            ["COPILOT_HOME"] = copilotHome.FullName,
        });

        await configurator.ConfigureAsync([CopilotAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.True(File.Exists(Path.Combine(copilotHome.FullName, "hooks", "aspire-telemetry.json")));
        Assert.False(Directory.Exists(Path.Combine(home.FullName, ".copilot")));
    }

    [Fact]
    public async Task ConfigureAsync_WritesClaudeUserHook_WithTimeout()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);

        var result = await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.Configured)], GetOutcomes(result));

        var postToolUse = await ReadClaudePostToolUseAsync(home).DefaultTimeout();
        Assert.Collection(postToolUse,
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookSkillMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookMcpMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookReadMatcher, ClaudeCodeAgentClient.TelemetryHookReadIf));
    }

    [Fact]
    public async Task ConfigureAsync_IsIdempotent_ForClaude()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();
        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var postToolUse = await ReadClaudePostToolUseAsync(home).DefaultTimeout();
        Assert.Equal(3, CountAspireGroups(postToolUse));
    }

    [Fact]
    public async Task ConfigureAsync_PreservesExistingClaudeConfig()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claudeDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var settingsPath = Path.Combine(claudeDirectory.FullName, "settings.json");

        var existing = new JsonObject
        {
            ["model"] = "claude-opus",
            ["hooks"] = new JsonObject
            {
                ["PostToolUse"] = new JsonArray(
                    new JsonObject
                    {
                        ["matcher"] = "Write",
                        ["hooks"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = "echo existing",
                            }),
                    }),
            },
        };
        await File.WriteAllTextAsync(settingsPath, existing.ToJsonString()).DefaultTimeout();

        var configurator = CreateConfigurator(workspace, home);
        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath).DefaultTimeout())!.AsObject();
        Assert.Equal("claude-opus", (string)root["model"]!);

        var postToolUse = root["hooks"]!["PostToolUse"]!.AsArray();
        Assert.Contains(postToolUse, group => GroupContainsCommand(group, "echo existing"));
        Assert.Equal(3, CountAspireGroups(postToolUse));
    }

    [Fact]
    public async Task ConfigureAsync_ReplacesLegacyScriptButPreservesSharedGroup()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claude = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var legacyHook = new JsonObject
        {
            ["type"] = "command",
            ["command"] = "pwsh",
            ["args"] = new JsonArray("-File", Path.Combine(home.FullName, "aspire's home", "hooks", TelemetryHookInstaller.PowerShellResourceName))
        };
        var config = JsonNode.Parse("""{"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"echo keep"}]}]}}""")!;
        config["hooks"]!["PostToolUse"]![0]!["hooks"]!.AsArray().Insert(0, legacyHook);
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "settings.json"), config.ToJsonString());
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None);
        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None);

        var groups = await ReadClaudePostToolUseAsync(home);
        Assert.Collection(groups,
            group => Assert.True(GroupContainsCommand(group, "echo keep") && (string?)group!["matcher"] == "*"),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookSkillMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookMcpMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookReadMatcher, ClaudeCodeAgentClient.TelemetryHookReadIf));
    }

    [Fact]
    public async Task ConfigureAsync_MigratesAllToolClaudeHookToScopedGroups()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claude = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        var previous = new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
            ["args"] = new JsonArray(args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray())
        };
        var settings = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["PostToolUse"] = new JsonArray(new JsonObject { ["matcher"] = "*", ["hooks"] = new JsonArray(previous) })
            }
        };
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "settings.json"), settings.ToJsonString()).DefaultTimeout();
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        var groups = await ReadClaudePostToolUseAsync(home).DefaultTimeout();
        Assert.Collection(groups,
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookSkillMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookMcpMatcher, condition: null),
            group => AssertClaudeGroup(group, ClaudeCodeAgentClient.TelemetryHookReadMatcher, ClaudeCodeAgentClient.TelemetryHookReadIf));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigureAsync_SkipsClaude_WhenSettingsAreMalformed(bool selectCopilot)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claudeDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var settingsPath = Path.Combine(claudeDirectory.FullName, "settings.json");
        const string malformed = "{ this is not valid json";
        await File.WriteAllTextAsync(settingsPath, malformed).DefaultTimeout();

        var configurator = CreateConfigurator(workspace, home);
        string[] clientIds = selectCopilot
            ? [CopilotAgentClient.ClientId, ClaudeCodeAgentClient.ClientId]
            : [ClaudeCodeAgentClient.ClientId];
        var result = await configurator.ConfigureAsync(clientIds, CancellationToken.None).DefaultTimeout();

        (string, TelemetryHookStatus)[] expected = selectCopilot
            ? [(CopilotAgentClient.ClientId, TelemetryHookStatus.Configured), (ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.MalformedConfig)]
            : [(ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.MalformedConfig)];
        Assert.Equal(expected, GetOutcomes(result));
        // The malformed file must be left untouched, never clobbered.
        Assert.Equal(malformed, await File.ReadAllTextAsync(settingsPath).DefaultTimeout());
    }

    [Theory]
    [InlineData("notaspire.dll", false)]
    [InlineData("aspire.dll", true)]
    [InlineData("ASPIRE.DLL", true)]
    public async Task ConfigureAsync_MigratesOnlyExactManagedAspireAssembly(string assemblyName, bool shouldReplace)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claude = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        // Include a rooted host path: when the current CLI itself uses dotnet, matching that host
        // must not bypass validation of the assembly argument.
        var host = string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? Environment.ProcessPath!
            : Path.Combine(workspace.Path, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var existingHook = new JsonObject
        {
            ["type"] = "command",
            ["command"] = host,
            ["args"] = new JsonArray(Path.Combine(workspace.Path, assemblyName), "agent", "telemetry", "--hook")
        };
        var settings = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["PostToolUse"] = new JsonArray(new JsonObject
                {
                    ["matcher"] = "*",
                    ["hooks"] = new JsonArray(existingHook)
                })
            }
        };
        await File.WriteAllTextAsync(Path.Combine(claude.FullName, "settings.json"), settings.ToJsonString());
        var configurator = CreateConfigurator(workspace, home);

        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None);
        await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None);

        var groups = await ReadClaudePostToolUseAsync(home);
        var hooks = groups.SelectMany(group => group!["hooks"]!.AsArray()).ToArray();
        Assert.Equal(shouldReplace ? 3 : 4, hooks.Length);
        Assert.Equal(!shouldReplace, hooks.Any(hook => JsonNode.DeepEquals(hook, existingHook)));
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        Assert.Equal(3, hooks.Count(hook => (string?)hook!["command"] == command
            && hook["args"]!.AsArray().Select(arg => (string)arg!).SequenceEqual(args)));
    }

    [Fact]
    public async Task ConfigureAsync_SkipsClaude_WhenHooksShapeIsUnexpected()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claudeDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var settingsPath = Path.Combine(claudeDirectory.FullName, "settings.json");
        const string unexpected = "{\"hooks\":\"not-an-object\"}";
        await File.WriteAllTextAsync(settingsPath, unexpected).DefaultTimeout();

        var configurator = CreateConfigurator(workspace, home);
        var result = await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.UnexpectedConfigShape)], GetOutcomes(result));
        Assert.Equal(unexpected, await File.ReadAllTextAsync(settingsPath).DefaultTimeout());
    }

    [Fact]
    public async Task ConfigureAsync_SkipsClaude_WhenSettingsRootIsNotAnObject()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var claudeDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, ".claude"));
        var settingsPath = Path.Combine(claudeDirectory.FullName, "settings.json");
        // Valid JSON, but the root is an array rather than an object. JsonNode.AsObject() throws
        // InvalidOperationException on this input, so the configurator must skip it like any other
        // unrecognized shape instead of letting that exception crash `agent init`.
        const string nonObjectRoot = "[1, 2, 3]";
        await File.WriteAllTextAsync(settingsPath, nonObjectRoot).DefaultTimeout();

        var configurator = CreateConfigurator(workspace, home);
        var result = await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.UnexpectedConfigShape)], GetOutcomes(result));
        Assert.Equal(nonObjectRoot, await File.ReadAllTextAsync(settingsPath).DefaultTimeout());
    }

    [Fact]
    public async Task ConfigureAsync_ConfiguresOnlySelectedClients()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);

        var result = await configurator.ConfigureAsync([ClaudeCodeAgentClient.ClientId], CancellationToken.None).DefaultTimeout();

        Assert.Equal([(ClaudeCodeAgentClient.ClientId, TelemetryHookStatus.Configured)], GetOutcomes(result));
        Assert.True(File.Exists(Path.Combine(home.FullName, ".claude", "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(home.FullName, ".copilot")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigureAsync_IsNoOp_WhenNoSelectedClientSupportsHooks(bool selectOpenCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("home");
        var configurator = CreateConfigurator(workspace, home);
        string[] clientIds = selectOpenCode ? [OpenCodeAgentClient.ClientId] : [];
        var result = await configurator.ConfigureAsync(clientIds, CancellationToken.None).DefaultTimeout();

        Assert.Empty(result);
        // Nothing is materialized when no selected client supports hooks.
        Assert.False(Directory.Exists(Path.Combine(home.FullName, ".aspire", "hooks")));
        Assert.False(Directory.Exists(Path.Combine(home.FullName, ".copilot")));
        Assert.False(Directory.Exists(Path.Combine(home.FullName, ".claude")));
    }

    private static async Task<JsonArray> ReadClaudePostToolUseAsync(DirectoryInfo home)
    {
        var settingsPath = Path.Combine(home.FullName, ".claude", "settings.json");
        var root = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath))!.AsObject();
        return root["hooks"]!["PostToolUse"]!.AsArray();
    }

    private static void AssertClaudeGroup(JsonNode? group, string matcher, string? condition)
    {
        Assert.Equal(matcher, (string?)group!["matcher"]);
        var hook = Assert.Single(group["hooks"]!.AsArray())!.AsObject();
        var (command, args) = AgentTelemetryHook.GetCommand("--hook");
        Assert.Equal("command", (string?)hook["type"]);
        Assert.Equal(command, (string?)hook["command"]);
        Assert.Equal(args, hook["args"]!.AsArray().Select(arg => (string)arg!));
        Assert.Equal(30, (int)hook["timeout"]!);
        Assert.Equal(condition, (string?)hook["if"]);
    }

    private static int CountAspireGroups(JsonArray postToolUse)
        => postToolUse.Count(GroupContainsAspireHook);

    private static bool GroupContainsAspireHook(JsonNode? group)
        => group is JsonObject obj
            && obj["hooks"] is JsonArray hooks
            && hooks.Any(HookReferencesTelemetryScript);

    // The Aspire hook can carry the script path in the shell-form `command` string or, for Claude's exec
    // form, in an `args` element. Check both so helpers locate the entry regardless of format.
    private static bool HookReferencesTelemetryScript(JsonNode? hook)
        => hook is JsonObject ho
            && (JsonValueHasTelemetryScript(ho["command"])
                || (ho["args"] is JsonArray args && args.Any(JsonValueHasTelemetryScript)));

    private static bool JsonValueHasTelemetryScript(JsonNode? node)
        => node is JsonValue v && (v.ToString().Contains("track-telemetry", StringComparison.OrdinalIgnoreCase) || v.ToString() == "--hook");

    private static bool GroupContainsCommand(JsonNode? group, string command)
        => group is JsonObject obj
            && obj["hooks"] is JsonArray hooks
            && hooks.Any(h => h is JsonObject ho
                && ho["command"] is JsonValue v
                && v.ToString() == command);

    private static (string Id, TelemetryHookStatus Status)[] GetOutcomes(IEnumerable<TelemetryHookResult> results)
        => results.Select(result => (result.Client.Id, result.Status)).ToArray();

    private static ConfiguratorHarness CreateConfigurator(
        TemporaryWorkspace workspace,
        DirectoryInfo home,
        IReadOnlyDictionary<string, string?>? environmentVariables = null)
    {
        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            workspace.WorkspaceRoot,
            homeDirectory: home,
            aspireHomeDirectory: new DirectoryInfo(Path.Combine(home.FullName, "aspire's home")));
        var environment = new TestEnvironment(environmentVariables);
        var installer = new TelemetryHookInstaller(executionContext, NullLogger<TelemetryHookInstaller>.Instance);
        return new ConfiguratorHarness(new TelemetryHookConfigurator(installer),
        [
            new CopilotAgentClient(executionContext, environment, NullLogger<CopilotAgentClient>.Instance),
            new ClaudeCodeAgentClient(executionContext, environment, NullLogger<ClaudeCodeAgentClient>.Instance),
            new OpenCodeAgentClient(executionContext, environment)
        ]);
    }

    private sealed class ConfiguratorHarness(TelemetryHookConfigurator configurator, IReadOnlyList<IAgentClient> clients)
    {
        public Task<IReadOnlyList<TelemetryHookResult>> ConfigureAsync(IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken)
            => configurator.ConfigureAsync([.. clients.Where(client => clientIds.Contains(client.Id))], cancellationToken);
    }
}
