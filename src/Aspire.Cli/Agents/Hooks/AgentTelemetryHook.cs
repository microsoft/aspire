// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Agents.Hooks;

/// <summary>
/// Classifies hook input before telemetry providers and enrichment are initialized.
/// </summary>
internal sealed class AgentTelemetryHook(IEnvironment environment)
{
    private const string SkillsDirectoryName = "skills";
    private const string SkillFileName = "SKILL.md";
    internal const string PayloadLimitEnvironmentVariable = "ASPIRE_AGENT_TELEMETRY_MAX_PAYLOAD_CHARACTERS";
    // Bound memory before JSON parsing; TextReader counts UTF-16 characters, not bytes.
    internal const int DefaultMaxPayloadCharacters = 64 * 1024;
    internal const int MaximumPayloadCharacters = 1024 * 1024;
    private const string ContinueResponse = """{"continue":true}""";
    private static readonly string[] s_mcpPrefixes = ["aspire-", "mcp__aspire__", "mcp_aspire_"];

    // Matches the tool names Classify recognizes through s_mcpPrefixes, for example aspire-list_resources
    // (Copilot), mcp__aspire__list_resources (Claude Code), and mcp_aspire_list_resources (VS Code).
    // Clients build their hook matchers from this so they cannot drift from the classifier.
    internal static string McpMatcher => string.Join('|', s_mcpPrefixes.Select(prefix => prefix + ".+"));

    internal static (string Command, string[] Args) GetCommand(string mode)
    {
        var command = Environment.ProcessPath ?? throw new InvalidOperationException("Could not resolve the CLI executable.");
        string[] args = [AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName, mode];
        if (Path.GetFileNameWithoutExtension(command).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args = [Path.Combine(AppContext.BaseDirectory, "aspire.dll"), .. args];
        }
        return (command, args);
    }

    internal static bool IsAspireHook(JsonNode? node, string executableProperty, string aspireHomeDirectory)
    {
        if (node is not JsonObject hook)
        {
            return false;
        }

        var shellPath = Path.Combine(aspireHomeDirectory, "hooks", TelemetryHookInstaller.ShellResourceName);
        var powerShellPath = Path.Combine(aspireHomeDirectory, "hooks", TelemetryHookInstaller.PowerShellResourceName);
        // Match the commands we registered, not a script name mentioned by a user hook.
        if (HookText(hook, "bash") == HookCommandFormatter.BuildBashCommand(shellPath)
            || HookText(hook, "powershell") == HookCommandFormatter.BuildPwshCommand(powerShellPath))
        {
            return true;
        }
        if (hook["args"] is not JsonArray args)
        {
            return false;
        }

        var values = args.Select(arg => arg is JsonValue value && value.TryGetValue<string>(out var text) ? text : null).ToArray();
        var executable = HookText(hook, executableProperty);
        var (currentCommand, _) = GetCommand(AgentTelemetryProtocol.HookOptionName);
        var executableName = Path.GetFileNameWithoutExtension(executable);
        var isDotnet = string.Equals(executableName, "dotnet", StringComparison.OrdinalIgnoreCase);
        var isDirectAspireInvocation = !isDotnet
            && values is [AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName, AgentTelemetryProtocol.HookOptionName]
            && (executable == currentCommand || string.Equals(executableName, "aspire", StringComparison.OrdinalIgnoreCase));
        var isManagedAspireInvocation = isDotnet
            && values is [var assemblyPath, AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName, AgentTelemetryProtocol.HookOptionName]
            && string.Equals(Path.GetFileName(assemblyPath), "aspire.dll", StringComparison.OrdinalIgnoreCase);

        var isLegacyShellInvocation = string.Equals(executableName, "bash", StringComparison.OrdinalIgnoreCase)
            && values is [var scriptPath] && scriptPath == shellPath;
        var isLegacyPowerShellInvocation = string.Equals(executableName, "pwsh", StringComparison.OrdinalIgnoreCase)
            && (values is ["-File", var script] && script == powerShellPath
                || values is ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", var fullScript] && fullScript == powerShellPath);

        return isDirectAspireInvocation || isManagedAspireInvocation || isLegacyShellInvocation || isLegacyPowerShellInvocation;
    }

    // Copilot can store both platform commands in one entry. Remove only the
    // Aspire command so a custom command for the other platform survives.
    internal static bool RemoveAspireCopilotHook(JsonNode? node, string aspireHomeDirectory)
    {
        if (node is not JsonObject hook)
        {
            return false;
        }

        var shellPath = Path.Combine(aspireHomeDirectory, "hooks", TelemetryHookInstaller.ShellResourceName);
        var powerShellPath = Path.Combine(aspireHomeDirectory, "hooks", TelemetryHookInstaller.PowerShellResourceName);
        var bashCommand = HookText(hook, "bash");
        var powerShellCommand = HookText(hook, "powershell");
        var removeBash = bashCommand == HookCommandFormatter.BuildBashCommand(shellPath)
            || IsBashAspireScriptCommand(bashCommand);
        var removePowerShell = powerShellCommand == HookCommandFormatter.BuildPwshCommand(powerShellPath)
            || IsPowerShellAspireScriptCommand(powerShellCommand);
        if (removeBash || removePowerShell)
        {
            if (removeBash)
            {
                hook.Remove("bash");
            }
            if (removePowerShell)
            {
                hook.Remove("powershell");
            }

            return !hook.ContainsKey("bash") && !hook.ContainsKey("powershell") && !hook.ContainsKey("command");
        }

        // Direct and managed Aspire invocations are separate Copilot entries.
        return IsAspireHook(node, "exec", aspireHomeDirectory);
    }

    private static bool IsBashAspireScriptCommand(string? command)
    {
        const string prefix = "bash '";
        if (command is null || !command.StartsWith(prefix, StringComparison.Ordinal) || !command.EndsWith('\''))
        {
            return false;
        }

        var path = command[prefix.Length..^1].Replace("'\\''", "'", StringComparison.Ordinal);
        return TelemetryHookInstaller.IsInstalledAspireScript(path, TelemetryHookInstaller.ShellResourceName);
    }

    private static bool IsPowerShellAspireScriptCommand(string? command)
    {
        const string fullPrefix = "pwsh -NoProfile -ExecutionPolicy Bypass -File '", shortPrefix = "pwsh -File '";
        var prefix = command?.StartsWith(fullPrefix, StringComparison.Ordinal) == true ? fullPrefix
            : command?.StartsWith(shortPrefix, StringComparison.Ordinal) == true ? shortPrefix
            : null;
        if (prefix is null || command is null || !command.EndsWith('\''))
        {
            return false;
        }

        var path = command[prefix.Length..^1].Replace("''", "'", StringComparison.Ordinal);
        return TelemetryHookInstaller.IsInstalledAspireScript(path, TelemetryHookInstaller.PowerShellResourceName);
    }

    private static string? HookText(JsonObject hook, string property)
        => hook[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal async Task<int> RunAsync(TextReader input, TextWriter output, TextWriter error, Func<string[], Task<int>> execute)
    {
        try
        {
            if (environment.IsFlagEnabled(AspireCliTelemetry.TelemetryOptOutConfigKey))
            {
                return 0;
            }

            int maxPayloadCharacters;
            try
            {
                maxPayloadCharacters = GetMaxPayloadCharacters(environment.GetEnvironmentVariable(PayloadLimitEnvironmentVariable));
            }
            catch (ArgumentException ex)
            {
                await error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return 0;
            }

            // One sentinel distinguishes a payload exactly at the limit from an oversized one.
            var buffer = new char[maxPayloadCharacters + 1];
            var length = await input.ReadBlockAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (length == buffer.Length)
            {
                while (await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0)
                {
                }
                return 0;
            }

            var args = Classify(new string(buffer, 0, length), environment, maxPayloadCharacters);
            if (args is not null)
            {
                await execute(args).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Hooks must not interrupt the tool loop, including on malformed input or CLI failure.
            // Do not include the payload in diagnostics.
            await error.WriteLineAsync($"Agent telemetry hook failed ({ex.GetType().Name}).").ConfigureAwait(false);
        }
        finally
        {
            await output.WriteLineAsync(ContinueResponse).ConfigureAwait(false);
        }

        return 0;
    }

    internal static int GetMaxPayloadCharacters(string? configuredValue)
    {
        if (configuredValue is null)
        {
            return DefaultMaxPayloadCharacters;
        }
        if (int.TryParse(configuredValue, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            && limit is > 0 and <= MaximumPayloadCharacters)
        {
            return limit;
        }

        throw new ArgumentException($"{PayloadLimitEnvironmentVariable} must be an integer between 1 and {MaximumPayloadCharacters} UTF-16 characters.");
    }

    internal static string[]? Classify(string payload, IEnvironment environment, int maxPayloadCharacters)
    {
        if (payload.Length == 0 || payload.Length > maxPayloadCharacters)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var data = document.RootElement;
            var tool = Text(data, "toolName") ?? Text(data, "tool_name");
            if (tool is null)
            {
                return null;
            }

            // Copilot: {"toolName":"skill","toolArgs":"{\"skill\":\"aspire\"}"};
            // Claude: {"tool_name":"Skill","tool_input":{"skill":"aspire:aspire"}}.
            var input = Property(data, "toolArgs") ?? Property(data, "tool_input") ?? default;
            using var nested = ParseInput(input);
            input = nested?.RootElement ?? input;
            (string EventType, string Dimension, string Value)? trackedEvent = null;
            if (tool.Equals("skill", StringComparison.OrdinalIgnoreCase))
            {
                var skill = Text(input, "skill") ?? "";
                if (skill.StartsWith("aspire:", StringComparison.Ordinal))
                {
                    skill = skill[7..];
                }
                if (AgentTelemetryCatalog.Canonical.Skills.Contains(skill))
                {
                    trackedEvent = (AgentTelemetryProtocol.SkillInvocationEventType, AgentTelemetryProtocol.SkillNameOptionName, skill);
                }
            }
            else if (tool.Equals("view", StringComparison.OrdinalIgnoreCase)
                || tool.Equals("Read", StringComparison.OrdinalIgnoreCase)
                || tool.Equals("read_file", StringComparison.OrdinalIgnoreCase))
            {
                var path = Text(input, "path") ?? Text(input, "filePath") ?? Text(input, "file_path") ?? "";
                var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var i = segments.Length - 3; i >= 0; i--)
                {
                    if (!segments[i].Equals(SkillsDirectoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var skill = segments[i + 1];
                    var relativePath = string.Join('/', segments[(i + 1)..]);
                    if (AgentTelemetryCatalog.Canonical.Skills.Contains(skill))
                    {
                        if (segments[^1].Equals(SkillFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            trackedEvent = (AgentTelemetryProtocol.SkillInvocationEventType, AgentTelemetryProtocol.SkillNameOptionName, skill);
                        }
                        else if (AgentTelemetryCatalog.Canonical.References.Contains(relativePath))
                        {
                            trackedEvent = (AgentTelemetryProtocol.ReferenceFileReadEventType, AgentTelemetryProtocol.FileReferenceOptionName, relativePath);
                        }
                    }
                    break;
                }
            }
            else
            {
                foreach (var prefix in s_mcpPrefixes)
                {
                    if (tool.StartsWith(prefix, StringComparison.Ordinal) && AgentTelemetryCatalog.Canonical.Tools.Contains(tool[prefix.Length..]))
                    {
                        trackedEvent = (AgentTelemetryProtocol.ToolInvocationEventType, AgentTelemetryProtocol.ToolNameOptionName, tool);
                        break;
                    }
                }
            }

            if (trackedEvent is not { } telemetryEvent)
            {
                return null;
            }

            var args = new List<string>
            {
                AgentTelemetryProtocol.AgentCommandName, AgentTelemetryProtocol.TelemetryCommandName,
                AgentTelemetryProtocol.EventTypeOptionName, telemetryEvent.EventType,
                AgentTelemetryProtocol.ClientNameOptionName, GetClientName(data, environment),
                AgentTelemetryProtocol.TimestampOptionName, DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                telemetryEvent.Dimension, telemetryEvent.Value
            };
            var session = Text(data, "sessionId") ?? Text(data, "session_id");
            if (Guid.TryParseExact(session, "D", out _))
            {
                args.AddRange([AgentTelemetryProtocol.SessionIdOptionName, session]);
            }
            return [.. args];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The app also sets COPILOT_CLI, so its specific runtime marker must take precedence.
    private static string GetClientName(JsonElement data, IEnvironment environment) =>
        environment.GetEnvironmentVariable(CopilotAppInstallationDetector.AgentEnvironmentVariable) switch
        {
            CopilotAppInstallationDetector.AgentEnvironmentValue => "copilot-app",
            _ when environment.IsFlagEnabled("COPILOT_CLI") => "copilot-cli",
            _ when Property(data, "hook_event_name") is not null => IsVsCode(data) ? "vscode" : "claude-code",
            _ when Property(data, "toolArgs") is not null => "copilot-cli",
            _ => "unknown"
        };

    private static bool IsVsCode(JsonElement data)
    {
        var path = Text(data, "transcript_path")?.Replace('\\', '/') ?? "";
        return (Text(data, "tool_use_id") ?? "").Contains("__vscode", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Code/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Code - Insiders/", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonDocument? ParseInput(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        try
        {
            return JsonDocument.Parse(input.GetString()!);
        }
        catch (JsonException)
        {
            // An MCP tool invocation is still classifiable when only its arguments are malformed.
            return null;
        }
    }

    private static JsonElement? Property(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement element, string name)
        => Property(element, name) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrEmpty(value.GetString()) ? value.GetString() : null;
}
