// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.Hooks;
using Aspire.Cli.Resources;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Agents.ClaudeCode;

internal sealed class ClaudeCodeAgentClient(
    CliExecutionContext context, IEnvironment environment, ILogger<ClaudeCodeAgentClient> logger)
    : IAgentClient
{
    public const string ClientId = "claude";

    private static readonly McpConfigFileHelper.Configuration s_mcp = new() { ServersPropertyName = "mcpServers" };

    /// <summary>
    /// <c>PostToolUse</c> <c>matcher</c> for the Aspire MCP tools. Reads use <see cref="TelemetryHookReadIf"/>.
    /// </summary>
    /// <remarks>
    /// Claude Code matches unanchored, so the explicit anchors keep each matcher from matching other tool names
    /// (https://code.claude.com/docs/en/hooks#matcher-patterns).
    /// </remarks>
    internal static string TelemetryHookMcpMatcher { get; } = $"^(?:{AgentTelemetryHook.McpMatcher})$";

    /// <summary>
    /// <c>PostToolUse</c> <c>matcher</c> for the Skill tool.
    /// </summary>
    /// <remarks>
    /// The hook runs for every skill, and the classifier drops non-Aspire skills. A handler <c>if</c> rule such as
    /// <c>Skill(aspire*)</c> would avoid starting the CLI for other skills, but Claude Code does not evaluate <c>if</c>
    /// rules against Skill input (https://github.com/anthropics/claude-code/issues/95819).
    /// </remarks>
    internal const string TelemetryHookSkillMatcher = "^Skill$";

    internal const string TelemetryHookReadMatcher = "^Read$";

    /// <summary>
    /// Handler <c>if</c> rule that limits Read hooks to files under an Aspire skill directory.
    /// </summary>
    /// <remarks>
    /// Every canonical skill name starts with <c>aspire</c>. <c>//**/</c> matches at any absolute depth, so this covers
    /// plugin, user, and project skill installs (https://code.claude.com/docs/en/hooks#filter-by-tool-name-and-arguments-with-the-if-field).
    /// Claude Code builds earlier than 2.1.85 ignore <c>if</c> and run the hook for every read, and the classifier drops
    /// non-Aspire reads. Builds earlier than 2.1.176 can fail to match Read path rules
    /// (https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md).
    /// </remarks>
    internal const string TelemetryHookReadIf = "Read(//**/skills/aspire*/**)";

    public string Id => ClientId;
    public string DisplayName { get; } = AgentCommandStrings.Environment_ClaudeCode;
    public AgentEnvironment Environments => AgentEnvironment.ClaudeCode;

    public string GetSkillBaseDirectory(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => Path.Combine(scope is AgentConfigurationScope.Project
            ? Path.Combine(workspaceRoot.FullName, ClaudeCodePaths.ConfigDirectoryName)
            : ClaudeCodePaths.GetConfigDirectory(context, environment), "skills");

    public bool HasIntegrationRegistration(
        DirectoryInfo workspaceRoot, AgentConfigurationScope scope, IReadOnlyList<SkillSource> sources)
        => AspireSkillsRemoteConfiguration.HasPluginRegistration(
            GetSettingsFiles(workspaceRoot, scope,
                AgentConfiguration.EnumerateJsonFiles(Path.Combine(ManagedSettingsDirectory, "managed-settings.d"))), sources);

    public string GetIntegrationConfigPath(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
    {
        var directory = scope is AgentConfigurationScope.Project
            ? Path.Combine(workspaceRoot.FullName, ClaudeCodePaths.ConfigDirectoryName)
            : ClaudeCodePaths.GetConfigDirectory(context, environment);

        return Path.Combine(directory, "settings.json");
    }

    public async Task UpdateIntegrationConfigAsync(
        JsonObject config, DirectoryInfo workspaceRoot, AgentConfigurationScope scope,
        AgentConfiguration edit, IReadOnlyList<SkillSource> sources, CancellationToken cancellationToken)
    {
        if (sources.Count == 0)
        {
            return;
        }

        var targetPath = GetIntegrationConfigPath(scope, workspaceRoot);
        var managedSettingsFragments = edit.GetJsonFilesForEdit(
            Path.Combine(ManagedSettingsDirectory, "managed-settings.d")).ToArray();
        var settingsPaths = GetSettingsFiles(workspaceRoot, scope,
            managedSettingsFragments).ToArray();
        var cacheDirectory = environment.GetEnvironmentVariable("CLAUDE_CODE_PLUGIN_CACHE_DIR");
        var configDirectory = ClaudeCodePaths.GetConfigDirectory(context, environment);
        var variableComparison = environment.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Settings env values override the process environment, and later files override earlier ones:
        // user settings, then managed-settings.json, then managed-settings.d fragments. Claude ignores
        // these variables in project and local settings, so only the global-scope files are consulted.
        // https://code.claude.com/docs/en/settings-reference#variables-claude-code-ignores-in-env
        var globalSettingsPaths = GetSettingsFiles(workspaceRoot, AgentConfigurationScope.Global, managedSettingsFragments);
        foreach (var path in globalSettingsPaths.Distinct(StringComparers.FileSystemPath))
        {
            var settings = string.Equals(path, targetPath, StringComparisons.FileSystemPath)
                ? config : await edit.ReadObjectForEditAsync(path, cancellationToken);
            // Locating the cache is best-effort, and a malformed env holds no usable override.
            if (settings?["env"] is not JsonObject variables)
            {
                continue;
            }

            foreach (var (name, node) in variables)
            {
                if (AspireSkillsRemoteConfiguration.String(node) is not { } value)
                {
                    continue;
                }

                if (string.Equals(name, "CLAUDE_CODE_PLUGIN_CACHE_DIR", variableComparison))
                {
                    cacheDirectory = value;
                }
                else if (string.Equals(name, "CLAUDE_CONFIG_DIR", variableComparison))
                {
                    // Claude copies settings env values as written, so "~" is not expanded here,
                    // unlike the same variable in the process environment.
                    // https://code.claude.com/docs/en/env-vars#set-variables-in-settings-files
                    configDirectory = value.Length == 0
                        ? Path.Combine(context.HomeDirectory.FullName, ClaudeCodePaths.ConfigDirectoryName)
                        : value;
                }
            }
        }

        // These rules mirror Claude Code's plugin directory resolution. A non-empty
        // CLAUDE_CODE_PLUGIN_CACHE_DIR replaces CLAUDE_CONFIG_DIR/plugins as the plugins root.
        // https://code.claude.com/docs/en/env-vars#variables
        // A leading "~" in it expands to the home directory.
        // https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md#2172
        // Claude Code also treats an empty value as unset; this is observed, not documented, behavior.
        string pluginDirectory;
        if (string.IsNullOrEmpty(cacheDirectory))
        {
            pluginDirectory = Path.Combine(configDirectory, "plugins");
        }
        else
        {
            // Claude expands "~\..." only on Windows and preserves backslashes in Unix path names.
            var homeRelative = cacheDirectory.StartsWith("~/", StringComparison.Ordinal) ||
                environment.IsWindows() && cacheDirectory.StartsWith(@"~\", StringComparison.Ordinal);
            var expanded = cacheDirectory == "~" ? context.HomeDirectory.FullName
                : homeRelative ? Path.Join(context.HomeDirectory.FullName, cacheDirectory[2..])
                : cacheDirectory;
            pluginDirectory = expanded;
        }
        // Claude manages this cache and rewrites it while running, so read the opt-out that /plugin
        // cached as an untracked hint rather than an edit input. An explicit autoUpdate on the
        // highest-priority settings entry takes precedence over it.
        // https://code.claude.com/docs/en/plugins/loading#when-auto-update-runs
        var (knownMarketplaces, knownMarketplacesUnreadable) = ReadKnownMarketplaces(pluginDirectory);
        await AspireSkillsRemoteConfiguration.ApplyPluginAsync(
            config, settingsPaths, targetPath, edit, sources, knownMarketplaces, knownMarketplacesUnreadable,
            targetMarketplaceAlias: AspireSkillsRemoteConfiguration.ClaudeMarketplaceAlias,
            clientMarketplaceAlias: AspireSkillsRemoteConfiguration.ClaudeMarketplaceAlias, cancellationToken);
    }

    public string GetMcpConfigPath(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => scope is AgentConfigurationScope.Project ? Path.Combine(workspaceRoot.FullName, ".mcp.json")
            : ClaudeCodePaths.GetGlobalMcpConfigPath(context, environment);

    public IEnumerable<(string Path, bool ConfigureServer)> GetMcpConfigPaths(
        AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => [(GetMcpConfigPath(scope, workspaceRoot), true)];

    public async Task<(JsonObject Config, string Path)> ReadMcpConfigAsync(
        string configFilePath, DirectoryInfo workspaceRoot, AgentConfigurationScope scope,
        AgentConfiguration edit, CancellationToken cancellationToken)
        => (await McpConfigFileHelper.ReadConfigAsync(configFilePath, s_mcp.JsonDocumentOptions, edit, cancellationToken), configFilePath);

    public (bool Repaired, bool Added) UpdateMcpConfig(
        JsonObject config, string configFilePath, bool configureServer, AgentConfigurationScope scope)
    {
        var repaired = McpConfigFileHelper.UpdateDeprecatedCommand(config, s_mcp.ServersPropertyName);
        var added = configureServer && McpConfigFileHelper.ConfigureMcpServer(config, s_mcp, scope, configFilePath);

        return (repaired, added);
    }

    public bool SupportsTelemetryHooks => true;

    // ConfigureTelemetryHookAsync replaces only hooks nested in PostToolUse groups. Detection parses as strictly
    // as that writer, so `aspire doctor` does not report a registration `aspire agent init` would skip as malformed.
    public async Task<string?> FindLegacyTelemetryHookAsync(CancellationToken cancellationToken)
    {
        var path = GetTelemetryHookConfigPath();
        return await new LegacyTelemetryHook(context, environment).IsRegisteredAsync(path, "PostToolUse", nestedHooks: true, allowDuplicateProperties: false, cancellationToken) ? path : null;
    }

    private string GetTelemetryHookConfigPath()
        => Path.Combine(ClaudeCodePaths.GetConfigDirectory(context, environment), "settings.json");

    public override string ToString() => Id;

    public async Task<TelemetryHookStatus> ConfigureTelemetryHookAsync(CancellationToken cancellationToken)
    {
        var settingsPath = GetTelemetryHookConfigPath();
        var claudeDirectory = Path.GetDirectoryName(settingsPath)!;
        var edit = new AgentConfiguration();
        byte[]? bytes;
        try
        {
            bytes = await edit.ReadBytesForEditAsync(settingsPath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to read Claude settings at {Path}.", settingsPath);
            return TelemetryHookStatus.WriteFailed;
        }

        JsonObject settings;
        if (bytes is not null)
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            var content = await reader.ReadToEndAsync(cancellationToken);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(content, documentOptions: TelemetryHookJson.ParseOptions);
            }
            catch (JsonException ex)
            {
                // Preserve malformed settings rather than replacing content we cannot merge.
                logger.LogDebug(ex, "Claude settings at {Path} contained malformed JSON; skipping hook registration.", settingsPath);
                return TelemetryHookStatus.MalformedConfig;
            }

            switch (parsed)
            {
                case null:
                    settings = new JsonObject();
                    break;
                case JsonObject existing:
                    settings = existing;
                    break;
                default:
                    return TelemetryHookStatus.UnexpectedConfigShape;
            }
        }
        else
        {
            settings = new JsonObject();
        }

        JsonObject hooks;
        if (settings.TryGetPropertyValue("hooks", out var hooksNode))
        {
            if (hooksNode is not JsonObject hooksObject)
            {
                return TelemetryHookStatus.UnexpectedConfigShape;
            }
            hooks = hooksObject;
        }
        else
        {
            hooks = new JsonObject();
            settings["hooks"] = hooks;
        }

        JsonArray postToolUse;
        if (hooks.TryGetPropertyValue("PostToolUse", out var postToolUseNode))
        {
            if (postToolUseNode is not JsonArray postToolUseArray)
            {
                return TelemetryHookStatus.UnexpectedConfigShape;
            }
            postToolUse = postToolUseArray;
        }
        else
        {
            postToolUse = new JsonArray();
            hooks["PostToolUse"] = postToolUse;
        }

        RemoveExistingAspireHooks(postToolUse, new LegacyTelemetryHook(context, environment));
        // Run directly, without a shell, and only for tools or skill file reads the classifier can
        // track so Claude does not launch the CLI on every tool call or read.
        // https://docs.claude.com/en/docs/claude-code/hooks
        postToolUse.Add(CreateHookGroup(TelemetryHookSkillMatcher, condition: null));
        postToolUse.Add(CreateHookGroup(TelemetryHookMcpMatcher, condition: null));
        postToolUse.Add(CreateHookGroup(TelemetryHookReadMatcher, TelemetryHookReadIf));

        try
        {
            Directory.CreateDirectory(claudeDirectory);
            await edit.PublishAsync(settingsPath, settings, cancellationToken);
            return TelemetryHookStatus.Configured;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to write Claude settings at {Path}.", settingsPath);
            return TelemetryHookStatus.WriteFailed;
        }
    }

    private static JsonNode CreateHookGroup(string matcher, string? condition)
    {
        var (command, args) = AgentTelemetryHook.GetCommand(AgentTelemetryProtocol.HookOptionName);
        var hook = new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
            ["args"] = new JsonArray(args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray()),
            ["timeout"] = 30,
        };
        if (condition is not null)
        {
            hook["if"] = condition;
        }

        return new JsonObject
        {
            ["matcher"] = matcher,
            ["hooks"] = new JsonArray(hook),
        };
    }

    private static void RemoveExistingAspireHooks(JsonArray postToolUse, LegacyTelemetryHook legacyHook)
    {
        // Remove individual Aspire hooks, preserving user hooks that share the same matcher group.
        for (var groupIndex = postToolUse.Count - 1; groupIndex >= 0; groupIndex--)
        {
            if (postToolUse[groupIndex] is not JsonObject group
                || group["hooks"] is not JsonArray hooks)
            {
                continue;
            }
            for (var hookIndex = hooks.Count - 1; hookIndex >= 0; hookIndex--)
            {
                if (IsAspireHook(hooks[hookIndex], legacyHook))
                {
                    hooks.RemoveAt(hookIndex);
                }
            }
            if (hooks.Count == 0)
            {
                postToolUse.RemoveAt(groupIndex);
            }
        }
    }

    private static bool IsAspireHook(JsonNode? node, LegacyTelemetryHook legacyHook)
    {
        // Match legacy scripts or our exact CLI invocation, not arbitrary Aspire commands.
        if (node is not JsonObject hook)
        {
            return false;
        }
        if (legacyHook.IsMatch(hook))
        {
            return true;
        }
        if (hook["args"] is JsonArray args)
        {
            var values = args.Select(arg => arg is JsonValue value && value.TryGetValue<string>(out var text) ? text : null).ToArray();
            var executable = hook["command"] is JsonValue executableValue && executableValue.TryGetValue<string>(out var executableText)
                ? executableText : null;
            var (currentCommand, _) = AgentTelemetryHook.GetCommand(AgentTelemetryProtocol.HookOptionName);
            var executableName = Path.GetFileNameWithoutExtension(executable);
            var isDotnet = string.Equals(executableName, "dotnet", StringComparison.OrdinalIgnoreCase);
            var isDirectAspireInvocation = !isDotnet
                && values is [AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName, AgentTelemetryProtocol.HookOptionName]
                && (executable == currentCommand || string.Equals(executableName, "aspire", StringComparison.OrdinalIgnoreCase));
            var isManagedAspireInvocation = isDotnet
                && values is [var assemblyPath, AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName, AgentTelemetryProtocol.HookOptionName]
                && string.Equals(Path.GetFileName(assemblyPath), "aspire.dll", StringComparison.OrdinalIgnoreCase);

            return isDirectAspireInvocation || isManagedAspireInvocation;
        }

        return false;
    }

    private (JsonObject? Marketplaces, bool Unreadable) ReadKnownMarketplaces(string pluginDirectory)
    {
        try
        {
            // Settings env values are used as written, so the directory may not form a valid path (for
            // example, one that contains a NUL character). Treat that like any other unreadable cache.
            var path = Path.Combine(
                Path.GetFullPath(pluginDirectory, context.WorkingDirectory.FullName), "known_marketplaces.json");
            var knownMarketplaces = AgentConfiguration.ReadObject(path);
            if (knownMarketplaces is null)
            {
                logger.LogDebug("No Claude marketplace cache found at {Path}.", path);
            }
            else
            {
                logger.LogDebug("Read Claude marketplace cache at {Path}.", path);
            }

            return (knownMarketplaces, false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A cache that exists but cannot be read may still hold an opt-out, so report it rather
            // than treating it as missing.
            logger.LogDebug(ex, "Could not read Claude marketplace cache in {Directory}; autoUpdate is left unset unless settings specify it.", pluginDirectory);
            return (null, true);
        }
    }

    private string ManagedSettingsDirectory
        => AgentPath.GetManagedSettingsDirectory(context, environment, "ClaudeCode", "claude-code");

    private IEnumerable<string> GetSettingsFiles(
        DirectoryInfo workspaceRoot, AgentConfigurationScope scope, IEnumerable<string> fragments)
    {
        yield return Path.Combine(ClaudeCodePaths.GetConfigDirectory(context, environment), "settings.json");
        if (scope is AgentConfigurationScope.Project)
        {
            yield return Path.Combine(workspaceRoot.FullName, ".claude", "settings.json");
            yield return Path.Combine(workspaceRoot.FullName, ".claude", "settings.local.json");
        }
        yield return Path.Combine(ManagedSettingsDirectory, "managed-settings.json");
        foreach (var path in fragments)
        {
            yield return path;
        }
    }
}
