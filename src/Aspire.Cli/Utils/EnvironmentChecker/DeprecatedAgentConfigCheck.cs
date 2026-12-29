// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.OpenCode;
using Aspire.Cli.Git;
using Aspire.Cli.Resources;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Utils.EnvironmentChecker;

/// <summary>
/// Checks for deprecated 'mcp start' command usage in agent environment configurations.
/// </summary>
internal sealed class DeprecatedAgentConfigCheck(
    CliExecutionContext executionContext,
    IEnvironment environment,
    IGitRepository gitRepository,
    ILogger<DeprecatedAgentConfigCheck> logger) : IEnvironmentCheck
{
    internal static string GetCheckName(string agentName) => $"agent-config-{agentName.ToLowerInvariant().Replace(" ", "-")}";

    // Define the agent config locations and their detection patterns
    private static readonly AgentConfigLocation[] s_configLocations =
    [
        new AgentConfigLocation("Claude Code", ".mcp.json", ConfigFormat.McpServersWithArgs, "mcpServers", static () => AgentCommandStrings.Environment_ClaudeCode),
        new AgentConfigLocation("VS Code", ".vscode/mcp.json", ConfigFormat.McpServersWithArgs, "servers", static () => AgentCommandStrings.Environment_Copilot),
        new AgentConfigLocation("Copilot CLI", ".github/copilot/mcp.json", ConfigFormat.McpServersWithArgs, "servers", static () => AgentCommandStrings.Environment_Copilot),
        new AgentConfigLocation("OpenCode", "opencode.jsonc", ConfigFormat.McpWithCommandArray, "mcp", static () => AgentCommandStrings.Environment_OpenCode),
    ];

    /// <inheritdoc />
    public int Order => 100; // Run after core checks

    /// <inheritdoc />
    public async Task<IReadOnlyList<EnvironmentCheckResult>> CheckAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<EnvironmentCheckResult>();
        var workingDirectory = executionContext.WorkingDirectory;
        DirectoryInfo? workspaceRoot = null;

        foreach (var location in s_configLocations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var configPath = Path.Combine(workingDirectory.FullName, location.RelativePath);

            if (!File.Exists(configPath))
            {
                continue;
            }

            try
            {
                var content = await File.ReadAllTextAsync(configPath, cancellationToken);
                var options = location.Format is ConfigFormat.McpWithCommandArray || location.AgentName is "VS Code"
                    ? ConfigurationHelper.ParseOptions : default;
                // Reject duplicates during parsing so they don't throw when JsonObject materializes its properties.
                options.AllowDuplicateProperties = false;
                if (JsonNode.Parse(content, documentOptions: options) is not JsonObject config)
                {
                    logger.LogDebug("Skipping MCP configuration {ConfigPath} because its root is not a JSON object.", configPath);
                    continue;
                }

                if (HasDeprecatedMcpCommand(config, location))
                {
                    // agent init serializes the parsed object, which would discard JSONC comments.
                    var canRepair = McpConfigFileHelper.CanUpdateDeprecatedCommand(config, location.ServersKey) &&
                        !HasComments(content, options);
                    if (canRepair)
                    {
                        // agent init defaults to the repository root, which may differ from the directory doctor scans.
                        workspaceRoot ??= await gitRepository.GetRootAsync(cancellationToken) ?? workingDirectory;
                        var defaultPath = Path.Combine(workspaceRoot.FullName, location.RelativePath);
                        // agent init refuses to write through a symbolic link, so a linked config needs manual migration.
                        canRepair = StringComparers.FileSystemPath.Equals(configPath, defaultPath) &&
                            new FileInfo(configPath).LinkTarget is null &&
                            (location.Format is not ConfigFormat.McpWithCommandArray ||
                                await CanRepairOpenCodeCommandAsync(configPath, workspaceRoot, cancellationToken));
                    }

                    results.Add(new EnvironmentCheckResult
                    {
                        Category = EnvironmentCheckCategories.Environment,
                        Name = GetCheckName(location.AgentName),
                        Status = EnvironmentCheckStatus.Warning,
                        Message = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigWarning, location.AgentName, "mcp start"),
                        Fix = canRepair
                            ? string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigFix, "aspire agent init", location.GetPickerLabel())
                            : string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigManualFix, location.RelativePath, "mcp start", "agent mcp")
                    });
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // Lazy decoding of values such as "\uD800" throws InvalidOperationException.
                // One malformed file must not suppress warnings from the remaining clients.
                logger.LogDebug(ex, "Could not inspect MCP configuration {ConfigPath}.", configPath);
            }
        }

        return results;
    }

    private static bool HasComments(string content, JsonDocumentOptions options)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(content), new JsonReaderOptions
        {
            AllowTrailingCommas = options.AllowTrailingCommas,
            CommentHandling = JsonCommentHandling.Allow
        });
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.Comment)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> CanRepairOpenCodeCommandAsync(
        string configPath, DirectoryInfo workspaceRoot, CancellationToken cancellationToken)
    {
        try
        {
            var client = new OpenCodeAgentClient(executionContext, environment);
            var targetPath = client.GetMcpConfigPath(AgentConfigurationScope.Project, workspaceRoot);
            var (effectiveConfig, ownerPath) = await client.ReadMcpConfigAsync(
                targetPath, workspaceRoot, AgentConfigurationScope.Project, new AgentConfiguration(), cancellationToken);
            return StringComparers.FileSystemPath.Equals(configPath, ownerPath) &&
                OpenCodeAgentClient.CanRepairLegacyMcpCommand(effectiveConfig, ownerPath);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not determine the automatic repair target for OpenCode configuration {ConfigPath}.", configPath);
            return false;
        }
    }

    /// <summary>
    /// Checks for deprecated MCP command patterns in the config.
    /// </summary>
    private static bool HasDeprecatedMcpCommand(JsonObject config, AgentConfigLocation location)
    {
        return location.Format switch
        {
            ConfigFormat.McpServersWithArgs => HasDeprecatedMcpServersArgs(config, location.ServersKey),
            ConfigFormat.McpWithCommandArray => HasDeprecatedMcpCommandArray(config, location.ServersKey),
            _ => false
        };
    }

    /// <summary>
    /// Checks for deprecated pattern: {serversKey}.aspire.args = ["mcp", "start"]
    /// Used by Claude Code (mcpServers), VS Code (servers), Copilot CLI (servers)
    /// </summary>
    private static bool HasDeprecatedMcpServersArgs(JsonObject config, string serversKey)
    {
        if (!config.TryGetPropertyValue(serversKey, out var serversNode) || serversNode is not JsonObject servers)
        {
            return false;
        }

        if (!servers.TryGetPropertyValue("aspire", out var aspireNode) || aspireNode is not JsonObject aspire)
        {
            return false;
        }

        if (!aspire.TryGetPropertyValue("args", out var argsNode) || argsNode is not JsonArray args)
        {
            return false;
        }

        // Check if args is ["mcp", "start"]
        if (args.Count >= 2 &&
            McpConfigFileHelper.MatchesArgument(args[0], "mcp") &&
            McpConfigFileHelper.MatchesArgument(args[1], "start"))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks for deprecated pattern: {serversKey}.aspire.command = ["aspire", "mcp", "start"]
    /// Used by OpenCode
    /// </summary>
    private static bool HasDeprecatedMcpCommandArray(JsonObject config, string serversKey)
    {
        if (!config.TryGetPropertyValue(serversKey, out var mcpNode) || mcpNode is not JsonObject mcp)
        {
            return false;
        }

        if (!mcp.TryGetPropertyValue("aspire", out var aspireNode) || aspireNode is not JsonObject aspire)
        {
            return false;
        }

        if (!aspire.TryGetPropertyValue("command", out var commandNode) || commandNode is not JsonArray command)
        {
            return false;
        }

        // Check if command is ["aspire", "mcp", "start"]
        if (command.Count >= 3 &&
            McpConfigFileHelper.MatchesArgument(command[0], "aspire") &&
            McpConfigFileHelper.MatchesArgument(command[1], "mcp") &&
            McpConfigFileHelper.MatchesArgument(command[2], "start"))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Represents a known agent configuration file location.
    /// </summary>
    private sealed record AgentConfigLocation(string AgentName, string RelativePath, ConfigFormat Format, string ServersKey, Func<string> GetPickerLabel);

    /// <summary>
    /// Configuration file format for detecting deprecated commands.
    /// </summary>
    private enum ConfigFormat
    {
        /// <summary>
        /// Format: {serversKey}.aspire.args = ["mcp", "start"]
        /// </summary>
        McpServersWithArgs,

        /// <summary>
        /// Format: {serversKey}.aspire.command = ["aspire", "mcp", "start"]
        /// </summary>
        McpWithCommandArray
    }
}
