// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Agents.OpenCode;

internal static class OpenCodePaths
{
    internal const string ConfigEnvironmentVariable = "OPENCODE_CONFIG";
    internal const string ConfigDirectoryEnvironmentVariable = "OPENCODE_CONFIG_DIR";
    internal const string ConfigContentEnvironmentVariable = "OPENCODE_CONFIG_CONTENT";
    internal const string DisableProjectConfigEnvironmentVariable = "OPENCODE_DISABLE_PROJECT_CONFIG";

    public static string GetMcpConfigPath(DirectoryInfo directory)
        => SelectConfigPath(GetConfigPaths(directory.FullName), directory);

    public static string GetProjectConfigPath(DirectoryInfo directory)
        => SelectConfigPath(GetProjectConfigPaths(directory), directory);

    public static IEnumerable<string> GetProjectConfigPaths(DirectoryInfo directory)
        => GetConfigPaths(directory.FullName).Concat(GetConfigPaths(Path.Combine(directory.FullName, ".opencode")));

    public static IEnumerable<DirectoryInfo> GetCatalogProjectDirectories(DirectoryInfo workingDirectory, DirectoryInfo workspaceRoot)
    {
        // --workspace-root selects where Aspire writes, but OpenCode walks to the
        // worktree root (or filesystem root outside Git). A parent .opencode file
        // can therefore override the selected workspace's catalog.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/paths.ts
        var start = AgentPath.ProjectDirectories(workingDirectory, workspaceRoot).First();
        for (var directory = start; directory is not null; directory = directory.Parent)
        {
            yield return directory;
            if (Path.Exists(Path.Combine(directory.FullName, ".git")))
            {
                yield break;
            }
        }
    }

    public static IEnumerable<(string Directory, bool VisibleToV2)> GetCatalogDirectories(
        IEnumerable<DirectoryInfo> project, CliExecutionContext context, string global, string? custom)
    {
        // V1 deduplicates raw strings before resolving paths. An absolute override
        // matching the global directory is loaded before .opencode directories,
        // while a relative alias such as "../home/.config/opencode" is loaded last.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/paths.ts
        var seen = new HashSet<string>(StringComparer.Ordinal) { global };
        if (string.Equals(global, custom, StringComparison.Ordinal))
        {
            yield return (global, true);
        }

        foreach (var directory in project)
        {
            var path = Path.Combine(directory.FullName, ".opencode");
            if (seen.Add(path))
            {
                yield return (path, true);
            }
        }

        var homeConfig = Path.Combine(context.HomeDirectory.FullName, ".opencode");
        if (seen.Add(homeConfig))
        {
            yield return (homeConfig, string.Equals(homeConfig, custom, StringComparison.Ordinal));
        }
        if (!string.IsNullOrEmpty(custom) && seen.Add(custom))
        {
            yield return (Path.GetFullPath(custom, context.WorkingDirectory.FullName), true);
        }
    }

    public static IEnumerable<string> GetConfigPaths(string directory)
    {
        // OpenCode loads JSON first, then JSONC, merging the latter with higher precedence.
        // https://github.com/anomalyco/opencode/blob/dev/packages/core/src/config.ts
        yield return Path.Combine(directory, "opencode.json");
        yield return Path.Combine(directory, "opencode.jsonc");
    }

    public static string GetConfigDirectory(CliExecutionContext context, IEnvironment environment)
        => Path.Combine(GetOverride("XDG_CONFIG_HOME", context, environment) ??
            Path.Combine(context.HomeDirectory.FullName, ".config"), "opencode");

    public static bool HasManagedPreferences(IEnvironment environment)
    {
        // macOS profiles override even managed JSON. Until we can evaluate the plist,
        // we cannot prove that the configured catalog is still active.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/managed.ts
        const string directory = "/Library/Managed Preferences";
        const string file = "ai.opencode.managed.plist";
        return environment.IsMacOS() &&
            (File.Exists(Path.Combine(directory, Environment.UserName, file)) || File.Exists(Path.Combine(directory, file)));
    }

    // https://opencode.ai/docs/config/#managed-settings
    public static string GetManagedSettingsDirectory(CliExecutionContext context, IEnvironment environment)
        => environment.IsWindows()
            ? Path.Combine(AgentPath.GetOverride("ProgramData", context, environment) ??
                Path.Combine(Path.GetPathRoot(context.HomeDirectory.FullName)!, "ProgramData"), "opencode")
            : environment.IsMacOS()
                ? Path.Combine(Path.DirectorySeparatorChar.ToString(), "Library", "Application Support", "opencode")
                : Path.Combine(Path.DirectorySeparatorChar.ToString(), "etc", "opencode");

    public static string GetGlobalMcpConfigPath(CliExecutionContext executionContext, IEnvironment environment)
    {
        if (GetOverride(ConfigEnvironmentVariable, executionContext, environment) is { } configFile)
        {
            return configFile;
        }

        var configDirectory = GetOverride(ConfigDirectoryEnvironmentVariable, executionContext, environment)
            ?? GetConfigDirectory(executionContext, environment);

        return GetMcpConfigPath(new DirectoryInfo(configDirectory));
    }

    // Match MCP destinations: relative overrides, including a literal "~", use the working directory.
    public static string? GetOverride(string name, CliExecutionContext executionContext, IEnvironment environment)
        => environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? Path.GetFullPath(value, executionContext.WorkingDirectory.FullName)
            : null;

    private static string SelectConfigPath(IEnumerable<string> candidates, DirectoryInfo directory)
        => candidates.LastOrDefault(File.Exists) ?? Path.Combine(directory.FullName, "opencode.jsonc");
}
