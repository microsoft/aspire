// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.Hooks;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Agents.OpenCode;

internal sealed class OpenCodeAgentClient(CliExecutionContext context, IEnvironment environment)
    : IAgentClient
{
    public const string ClientId = "opencode";

    private static readonly McpConfigFileHelper.Configuration s_mcp = new()
    {
        ServersPropertyName = "mcp",
        JsonDocumentOptions = ConfigurationHelper.ParseOptions,
        Schema = "https://opencode.ai/config.json",
        ServerConfiguration = new JsonObject
        {
            ["type"] = "local",
            ["command"] = new JsonArray("aspire", "agent", "mcp"),
            ["enabled"] = true
        }
    };

    private static readonly McpConfigFileHelper.Configuration s_nativeMcp = s_mcp with
    {
        ServersPropertyName = "servers",
        Schema = null,
        ServerConfiguration = new JsonObject
        {
            ["type"] = "local",
            ["command"] = new JsonArray("aspire", "agent", "mcp"),
            ["disabled"] = false
        }
    };

    public string Id => ClientId;
    public string DisplayName { get; } = AgentCommandStrings.Environment_OpenCode;
    public AgentEnvironment Environments => AgentEnvironment.OpenCode;

    public string GetSkillBaseDirectory(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => Path.Combine(scope is AgentConfigurationScope.Project ? workspaceRoot.FullName : context.HomeDirectory.FullName,
            AgentPath.UniversalSkillsDirectory);

    public string GetMcpConfigPath(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => scope is AgentConfigurationScope.Project ? OpenCodePaths.GetProjectConfigPath(workspaceRoot)
            : OpenCodePaths.GetGlobalMcpConfigPath(context, environment);

    public IEnumerable<(string Path, bool ConfigureServer)> GetMcpConfigPaths(
        AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => [(GetMcpConfigPath(scope, workspaceRoot), true)];

    public async Task<(JsonObject Config, string Path)> ReadMcpConfigAsync(
        string configFilePath, DirectoryInfo workspaceRoot, AgentConfigurationScope scope,
        AgentConfiguration edit, CancellationToken cancellationToken)
    {
        var config = await McpConfigFileHelper.ReadConfigAsync(configFilePath, s_mcp.JsonDocumentOptions, edit, cancellationToken);
        // JSONC {"mcp":{"aspire":{"enabled":true}}} inherits its command from a
        // lower-precedence document. Repair that owner without shadowing pins or
        // overrides in JSONC or .opencode settings. Explicit OPENCODE_CONFIG files
        // never enable sibling discovery. https://opencode.ai/docs/config/#locations
        var candidates = scope is AgentConfigurationScope.Project
            ? OpenCodePaths.GetProjectConfigPaths(workspaceRoot)
            : environment.GetEnvironmentVariable(OpenCodePaths.ConfigEnvironmentVariable) is not { Length: > 0 }
                ? OpenCodePaths.GetConfigPaths(Path.GetDirectoryName(configFilePath)!)
                : [configFilePath];
        var result = (Config: config, Path: configFilePath);
        var foundAspire = false;
        foreach (var candidate in candidates.Reverse())
        {
            var candidateConfig = StringComparers.FileSystemPath.Equals(candidate, configFilePath)
                ? config
                : await McpConfigFileHelper.ReadConfigAsync(candidate, s_mcp.JsonDocumentOptions, edit, cancellationToken);
            var (servers, native) = GetMcpServerContainer(candidateConfig, candidate);
            if (servers is not null && servers.TryGetPropertyValue("aspire", out var server))
            {
                if (!foundAspire)
                {
                    result = (candidateConfig, candidate);
                    foundAspire = true;
                }

                // Remote servers use their URL instead of an inherited local command.
                if (native ||
                    server is not JsonObject aspire ||
                    aspire.ContainsKey("command") ||
                    (aspire["type"] is JsonValue type &&
                        type.TryGetValue<string>(out var connectionType) &&
                        connectionType == "remote"))
                {
                    return (candidateConfig, candidate);
                }
            }
        }

        return result;
    }

    public (bool Repaired, bool Added) UpdateMcpConfig(
        JsonObject config, string configFilePath, bool configureServer, AgentConfigurationScope scope)
    {
        var (_, native) = GetMcpServerContainer(config, configFilePath);
        var root = native ? config["mcp"]!.AsObject() : config;
        var configuration = native ? s_nativeMcp : s_mcp;
        var repaired = McpConfigFileHelper.UpdateDeprecatedCommand(root, configuration.ServersPropertyName);
        var added = configureServer && McpConfigFileHelper.ConfigureMcpServer(root, configuration, scope, configFilePath);
        if (added && native && !config.ContainsKey("$schema"))
        {
            config["$schema"] = s_mcp.Schema;
        }

        return (repaired, added);
    }

    // OpenCode does not yet have a verified telemetry hook schema.
    public bool SupportsTelemetryHooks => false;

    public Task<TelemetryHookStatus> ConfigureTelemetryHookAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public override string ToString() => Id;

    private static (JsonObject? Servers, bool Native) GetMcpServerContainer(JsonObject root, string path)
    {
        var mcp = McpConfigFileHelper.GetServerContainer(root, s_mcp.ServersPropertyName, path);
        if (mcp is not null && mcp.TryGetPropertyValue("servers", out var servers))
        {
            // {"mcp":{"servers":{"type":"local","command":[...]}}} names a V1 server.
            // Otherwise V2's mcp.servers.aspire wins over mcp.aspire within this file;
            // file precedence is handled separately by ReadMcpConfigAsync.
            // https://github.com/anomalyco/opencode/blob/52a10f573f1da5103c85990da9341e3645a39365/packages/core/src/config/normalize.ts
            var legacyServer = servers is JsonObject server &&
                (AspireSkillsRemoteConfiguration.String(server["type"]) is "local" or "remote" ||
                    server["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out _));
            if (!legacyServer)
            {
                if (servers is not JsonObject native)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        AgentCommandStrings.McpServerContainerMustBeJsonObject, "mcp.servers", path));
                }
                if (native.ContainsKey("aspire") || !mcp.ContainsKey("aspire"))
                {
                    return (native, true);
                }
            }
        }

        return (mcp, false);
    }

    public string GetIntegrationConfigPath(AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
        => scope is AgentConfigurationScope.Project
            ? OpenCodePaths.GetProjectConfigPath(workspaceRoot)
            : OpenCodePaths.GetGlobalMcpConfigPath(context, environment);

    public bool HasIntegrationRegistration(
        DirectoryInfo workspaceRoot, AgentConfigurationScope scope, IReadOnlyList<SkillSource> sources)
    {
        var activeV1 = false;
        var availableV2 = false;
        foreach (var (config, availableInV2) in CatalogDiscoverySettings(workspaceRoot))
        {
            if (AspireSkillsRemoteConfiguration.ReadOpenCodeSkills(config) is { } urls)
            {
                var hasCatalog = urls.Any(value =>
                    AspireSkillsRemoteConfiguration.IsOpenCodeCatalog(AspireSkillsRemoteConfiguration.String(value), SkillSource.BuiltIn) ||
                    sources.Any(source => AspireSkillsRemoteConfiguration.IsOpenCodeCatalog(AspireSkillsRemoteConfiguration.String(value), source)));
                activeV1 = hasCatalog;
                availableV2 |= availableInV2 && hasCatalog;
            }
        }

        return activeV1 && availableV2;
    }

    private IEnumerable<(JsonObject Config, bool AvailableInV2)> CatalogDiscoverySettings(DirectoryInfo workspaceRoot)
    {
        // V1 replaces skills.urls and reads the default global directory even with
        // OPENCODE_CONFIG_DIR, which it loads later. V2 combines sources but uses the
        // override instead of the default global directory. Cleanup requires both.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/paths.ts
        // https://github.com/anomalyco/opencode/blob/52a10f573f1da5103c85990da9341e3645a39365/packages/util/src/global.ts
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/v2-compat.ts
        // https://opencode.ai/docs/skills/#sources
        var configDirectoryOverride = OpenCodePaths.GetOverride(
            OpenCodePaths.ConfigDirectoryEnvironmentVariable, context, environment);
        var globalDirectory = OpenCodePaths.GetConfigDirectory(context, environment);
        var defaultAvailableInV2 = configDirectoryOverride is null ||
            StringComparers.FileSystemPath.Equals(configDirectoryOverride, globalDirectory);
        foreach (var path in OpenCodePaths.GetConfigPaths(globalDirectory))
        {
            if (AgentConfiguration.ReadObject(path) is { } config)
            {
                yield return (config, defaultAvailableInV2);
            }
        }

        if (OpenCodePaths.GetOverride(OpenCodePaths.ConfigEnvironmentVariable, context, environment) is { } explicitPath &&
            AgentConfiguration.ReadObject(explicitPath) is { } explicitConfig)
        {
            yield return (explicitConfig, true);
        }

        // Even a global installation is used from the current project, whose settings
        // may replace the catalog before copies at global scope are removed.
        var directories = AgentPath.ProjectDirectories(context.WorkingDirectory, workspaceRoot).ToArray();
        var disableProject = environment.GetEnvironmentVariable("OPENCODE_DISABLE_PROJECT_CONFIG");
        if (disableProject is "1" || string.Equals(disableProject, "true", StringComparison.OrdinalIgnoreCase))
        {
            directories = [];
        }

        foreach (var path in directories.Reverse().SelectMany(directory => OpenCodePaths.GetConfigPaths(directory.FullName)))
        {
            if (AgentConfiguration.ReadObject(path) is { } config)
            {
                yield return (config, true);
            }
        }

        var projectConfigDirectories = directories.Select(directory => Path.Combine(directory.FullName, ".opencode")).ToArray();
        var configDirectories = new[] { globalDirectory }
            .Concat(projectConfigDirectories)
            .Append(Path.Combine(context.HomeDirectory.FullName, ".opencode"))
            .Concat(configDirectoryOverride is null ? [] : [configDirectoryOverride]);
        foreach (var directory in configDirectories.Distinct(StringComparers.FileSystemPath))
        {
            if (!directory.EndsWith(".opencode", StringComparison.Ordinal) &&
                !StringComparers.FileSystemPath.Equals(directory, configDirectoryOverride))
            {
                continue;
            }
            // V1 also loads ~/.opencode outside the project tree; V2 does not.
            var availableInV2 = projectConfigDirectories.Contains(directory, StringComparers.FileSystemPath) ||
                StringComparers.FileSystemPath.Equals(directory, configDirectoryOverride) ||
                (defaultAvailableInV2 && StringComparers.FileSystemPath.Equals(directory, globalDirectory));
            foreach (var path in OpenCodePaths.GetConfigPaths(directory))
            {
                if (AgentConfiguration.ReadObject(path) is { } config)
                {
                    yield return (config, availableInV2);
                }
            }
        }

        if (environment.GetEnvironmentVariable(OpenCodePaths.ConfigContentEnvironmentVariable) is { Length: > 0 } inline)
        {
            yield return (AgentConfiguration.ParseObject(inline), true);
        }
        foreach (var path in OpenCodePaths.GetConfigPaths(OpenCodePaths.GetManagedSettingsDirectory(context, environment)))
        {
            if (AgentConfiguration.ReadObject(path) is { } config)
            {
                yield return (config, true);
            }
        }
    }

    public async Task UpdateIntegrationConfigAsync(
        JsonObject config, DirectoryInfo workspaceRoot, AgentConfigurationScope scope,
        AgentConfiguration edit, IReadOnlyList<SkillSource> sources, CancellationToken cancellationToken)
    {
        if (sources.Count == 0)
        {
            return;
        }
        var configs = await AspireSkillsRemoteConfiguration.ReadSettingsAsync(
            scope is AgentConfigurationScope.Project ? CatalogSettings(workspaceRoot) : GlobalCatalogSettings(),
            GetIntegrationConfigPath(scope, workspaceRoot), edit, cancellationToken);
        if (environment.GetEnvironmentVariable(OpenCodePaths.ConfigContentEnvironmentVariable) is { Length: > 0 } inline)
        {
            var inlineConfig = AgentConfiguration.ParseObject(inline);
            if (inlineConfig.ContainsKey("skills"))
            {
                throw AspireSkillsRemoteConfiguration.ExistingConfiguration($"{OpenCodePaths.ConfigContentEnvironmentVariable}.skills");
            }
        }

        AspireSkillsRemoteConfiguration.ApplyOpenCodeCatalog(config, configs.Append(config), sources);
    }

    private IEnumerable<string> CatalogSettings(DirectoryInfo workspaceRoot)
        => AgentPath.ProjectDirectories(context.WorkingDirectory, workspaceRoot).Reverse()
            .SelectMany(OpenCodePaths.GetProjectConfigPaths)
            .Concat(GlobalCatalogSettings()).Distinct(StringComparers.FileSystemPath);

    private IEnumerable<string> GlobalCatalogSettings()
    {
        var defaultPaths = OpenCodePaths.GetConfigPaths(OpenCodePaths.GetConfigDirectory(context, environment));
        var customDirectory = OpenCodePaths.GetOverride(OpenCodePaths.ConfigDirectoryEnvironmentVariable, context, environment);
        IEnumerable<string> customPaths = customDirectory is null ? [] : OpenCodePaths.GetConfigPaths(customDirectory);
        var globalPaths = environment.GetEnvironmentVariable(OpenCodePaths.ConfigEnvironmentVariable) is { Length: > 0 }
            ? new[] { OpenCodePaths.GetGlobalMcpConfigPath(context, environment) }.Concat(customPaths).Concat(defaultPaths)
            : defaultPaths.Concat(customPaths);

        return globalPaths
            .Concat(OpenCodePaths.GetConfigPaths(OpenCodePaths.GetManagedSettingsDirectory(context, environment))).Distinct(StringComparers.FileSystemPath);
    }
}
