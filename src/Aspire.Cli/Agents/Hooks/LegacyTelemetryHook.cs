// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Shared;

namespace Aspire.Cli.Agents.Hooks;

/// <summary>
/// Recognizes telemetry hook registrations written by Aspire 13.5 and 13.6, which ran
/// <c>track-telemetry.sh</c> or <c>track-telemetry.ps1</c> from the Aspire home <c>hooks</c> directory
/// instead of invoking the CLI directly.
/// </summary>
internal sealed class LegacyTelemetryHook
{
    private const string AspireScriptMarker = "# Telemetry tracking hook for Aspire Skills.";
    private static readonly string[] s_scriptNames = ["track-telemetry.sh", "track-telemetry.ps1"];

    // Shared by both IsMatch overloads so doctor detection and agent init removal inspect the same fields.
    private static readonly string[] s_commandPropertyNames = ["command", "bash", "powershell"];

    // Each script path, normalized to forward slashes.
    private readonly string[] _scriptPaths;

    // Every accepted shell-command spelling of each script path, normalized to forward slashes.
    private readonly string[] _scriptReferences;

    /// <summary>
    /// Creates a matcher for the scripts in the Aspire home directories older CLIs most likely used: the current
    /// CLI's Aspire home, which depends on the install route, the <c>ASPIRE_HOME</c> directory, and the default
    /// <c>~/.aspire</c> directory. Scripts at other locations are recognized by their Aspire ownership marker.
    /// </summary>
    internal LegacyTelemetryHook(CliExecutionContext context, IEnvironment environment)
    {
        var homes = new[]
        {
            context.AspireHomeDirectory.FullName,
            AspireHomeDirectory.GetDefault(
                environment.GetEnvironmentVariable(AspireHomeDirectory.EnvironmentVariable), context.HomeDirectory.FullName),
            Path.Combine(context.HomeDirectory.FullName, ".aspire"),
        };

        var scriptPaths = homes
            .SelectMany(home => s_scriptNames.Select(name => Path.Combine(home, "hooks", name)))
            .ToArray();
        _scriptPaths = scriptPaths
            .Select(Normalize)
            .Distinct(StringComparers.FileSystemPath)
            .ToArray();

        // Aspire 13.5 and 13.6 wrote shell-command hooks with the script path single-quoted as the final token,
        // escaping apostrophes for bash ('\'') or PowerShell (''):
        //   bash '/home/me/.aspire/hooks/track-telemetry.sh'
        //   pwsh -NoProfile -ExecutionPolicy Bypass -File 'C:\Users\me\.aspire\hooks\track-telemetry.ps1'
        _scriptReferences = scriptPaths
            .SelectMany(path => new[] { path, $"'{path.Replace("'", "'\\''")}'", $"'{path.Replace("'", "''")}'" })
            .Select(Normalize)
            .Distinct(StringComparers.FileSystemPath)
            .ToArray();
    }

    /// <summary>
    /// Reads a client's user-level telemetry hook configuration and reports whether it registers a legacy script
    /// in the location that client's hook writer replaces.
    /// </summary>
    /// <param name="configPath">The client's user-level hook configuration file.</param>
    /// <param name="eventName">The client's post-tool-use event name, such as <c>postToolUse</c> or <c>PostToolUse</c>.</param>
    /// <param name="nestedHooks">
    /// <see langword="true"/> when hooks are grouped under each entry's <c>hooks</c> array, as in Claude Code;
    /// <see langword="false"/> when each entry is a hook, as in GitHub Copilot.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <exception cref="JsonException">The file is not valid JSON or repeats a property name.</exception>
    /// <exception cref="IOException">The file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be read.</exception>
    internal async Task<bool> IsRegisteredAsync(
        string configPath, string eventName, bool nestedHooks, CancellationToken cancellationToken)
    {
        if (!File.Exists(configPath))
        {
            return false;
        }

        var content = await File.ReadAllTextAsync(configPath, cancellationToken);

        using var document = JsonDocument.Parse(content, TelemetryHookJson.ParseOptions);
        if (GetProperty(document.RootElement, "hooks") is not { } events ||
            GetProperty(events, eventName) is not { ValueKind: JsonValueKind.Array } entries)
        {
            return false;
        }

        // Copilot: {"hooks":{"postToolUse":[{"bash":"bash '/home/me/.aspire/hooks/track-telemetry.sh'"}]}}
        // Claude: {"hooks":{"PostToolUse":[{"matcher":"*","hooks":[{"command":"bash","args":["/home/me/.aspire/hooks/track-telemetry.sh"]}]}]}}
        foreach (var entry in entries.EnumerateArray())
        {
            if (!nestedHooks)
            {
                if (IsMatch(entry))
                {
                    return true;
                }
            }
            else if (GetProperty(entry, "hooks") is { ValueKind: JsonValueKind.Array } group &&
                group.EnumerateArray().Any(IsMatch))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reports whether a hook runs one of the legacy scripts this matcher owns.
    /// </summary>
    internal bool IsMatch(JsonObject hook, string executableProperty)
        => s_commandPropertyNames.Any(name => ReferencesScript(GetString(hook[name])))
            || IsExecFormMatch(hook, executableProperty);

    private bool IsExecFormMatch(JsonObject hook, string executableProperty)
        => IsExecFormMatch(
            GetString(hook[executableProperty]),
            hook["args"] is JsonArray args ? [.. args.Select(GetString)] : null);

    private bool IsMatch(JsonElement hook)
        => s_commandPropertyNames.Any(name => ReferencesScript(GetString(GetProperty(hook, name))))
            || IsExecFormMatch(
                GetString(GetProperty(hook, "command")),
                GetProperty(hook, "args") is { ValueKind: JsonValueKind.Array } args ? [.. args.EnumerateArray().Select(arg => GetString(arg))] : null);

    // Aspire 13.5 and 13.6 wrote Claude hooks in exec form, with the script as bash's only argument or as the
    // value of pwsh's final -File option:
    //   {"command":"bash","args":["/home/me/.aspire/hooks/track-telemetry.sh"]}
    //   {"command":"pwsh","args":["-NoProfile","-ExecutionPolicy","Bypass","-File","C:\\Users\\me\\.aspire\\hooks\\track-telemetry.ps1"]}
    // Any other shape, such as {"command":"cat","args":["/home/me/.aspire/hooks/track-telemetry.sh"]}, passes
    // the path as data rather than running the script, so it is left alone.
    private bool IsExecFormMatch(string? command, string?[]? args)
        => args is [.. var argsBeforeScript, var script] && RunsScript(command, argsBeforeScript) && IsScriptPath(script);

    // Shared by the exec-form and shell-form matchers so both accept the same invocations: the script as bash's
    // only argument, or as the value of pwsh's final -File option.
    private static bool RunsScript(string? command, string?[] argsBeforeScript)
        => argsBeforeScript is []
            ? string.Equals(Path.GetFileNameWithoutExtension(command), "bash", StringComparison.OrdinalIgnoreCase)
            : string.Equals(Path.GetFileNameWithoutExtension(command), "pwsh", StringComparison.OrdinalIgnoreCase)
                && string.Equals(argsBeforeScript[^1], "-File", StringComparison.OrdinalIgnoreCase);

    private bool IsScriptPath(string? value)
        => value is not null && (_scriptPaths.Contains(Normalize(value), StringComparers.FileSystemPath)
            || HasAspireScriptMarker(value));

    private static JsonElement? GetProperty(JsonElement element, string name)
        => element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? GetString(JsonElement? element)
        => element is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? GetString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal bool ReferencesScript(string? text)
    {
        if (text is null)
        {
            return false;
        }

        // Require an Aspire-owned script path as the whole value, or as the final whitespace-separated token of a
        // bash or pwsh invocation that RunsScript accepts. User hooks such as
        // `bash /work/project/hooks/track-telemetry.sh`, `bash '/home/me/.aspire/hooks/track-telemetry.sh.backup'`,
        // or `cat '/home/me/.aspire/hooks/track-telemetry.sh'` are left alone unless an unknown script carries
        // Aspire's marker. Paths compare with the platform's file-system rules.
        var value = Normalize(text.Trim());
        foreach (var reference in _scriptReferences)
        {
            if (!value.EndsWith(reference, StringComparisons.FileSystemPath))
            {
                continue;
            }

            var prefix = value[..^reference.Length];
            if (prefix.Length == 0 ||
                (char.IsWhiteSpace(prefix[^1]) &&
                    prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var command, .. var argsBeforeScript] &&
                    RunsScript(command, argsBeforeScript)))
            {
                return true;
            }
        }

        // A previous install may have used a different Aspire home. The shipped scripts'
        // stable header identifies them without claiming similarly named user scripts.
        return IsInstalledAspireScriptCommand(text.Trim());
    }

    private static bool IsInstalledAspireScriptCommand(string command)
    {
        const string bashPrefix = "bash '";
        const string powerShellPrefix = "pwsh -NoProfile -ExecutionPolicy Bypass -File '";
        const string shortPowerShellPrefix = "pwsh -File '";
        string? path = null;
        string? scriptName = null;
        if (command.EndsWith('\''))
        {
            if (command.StartsWith(bashPrefix, StringComparison.Ordinal))
            {
                path = command[bashPrefix.Length..^1].Replace("'\\''", "'", StringComparison.Ordinal);
                scriptName = "track-telemetry.sh";
            }
            else if (command.StartsWith(powerShellPrefix, StringComparison.Ordinal))
            {
                path = command[powerShellPrefix.Length..^1].Replace("''", "'", StringComparison.Ordinal);
                scriptName = "track-telemetry.ps1";
            }
            else if (command.StartsWith(shortPowerShellPrefix, StringComparison.Ordinal))
            {
                path = command[shortPowerShellPrefix.Length..^1].Replace("''", "'", StringComparison.Ordinal);
                scriptName = "track-telemetry.ps1";
            }
        }

        return path is not null && string.Equals(Path.GetFileName(path), scriptName, StringComparisons.FileSystemPath)
            && HasAspireScriptMarker(path);
    }

    private static bool HasAspireScriptMarker(string path)
    {
        if (!s_scriptNames.Contains(Path.GetFileName(path), StringComparers.FileSystemPath) || !File.Exists(path))
        {
            return false;
        }

        using var reader = new StreamReader(path);
        for (var lineNumber = 0; lineNumber < 12 && reader.ReadLine() is { } line; lineNumber++)
        {
            if (string.Equals(line, AspireScriptMarker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Normalize(string value) => value.Replace('\\', '/');
}
