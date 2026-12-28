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

    internal Func<IEnvironment, bool> ManagedPreferencesExist { private get; init; } = OpenCodePaths.HasManagedPreferences;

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

    internal static bool CanRepairLegacyMcpCommand(JsonObject config, string configFilePath)
        => !GetMcpServerContainer(config, configFilePath).Native &&
            McpConfigFileHelper.CanUpdateDeprecatedCommand(config, s_mcp.ServersPropertyName);

    // OpenCode does not yet have a verified telemetry hook schema.
    public bool SupportsTelemetryHooks => false;

    // Aspire never wrote an OpenCode telemetry hook, so there is nothing to migrate.
    public Task<string?> FindLegacyTelemetryHookAsync(CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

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
        => HasIntegrationRegistration(workspaceRoot, scope, sources, out _);

    internal bool HasIntegrationRegistration(
        DirectoryInfo workspaceRoot, AgentConfigurationScope scope, IReadOnlyList<SkillSource> sources, out bool blockedByManagedPreferences)
    {
        blockedByManagedPreferences = ManagedPreferencesExist(environment);
        if (blockedByManagedPreferences)
        {
            return false;
        }

        // V1 replaces skills.urls, including when a native array such as {"skills":["./team"]}
        // translates to an empty URL list. {"skills":{"paths":["./team"]}} inherits URLs.
        // V2 combines sources. Cleanup needs a replacement in both versions.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/v2-compat.ts
        // https://opencode.ai/docs/skills/#sources
        var activeV1 = false;
        var availableV2 = false;
        void Apply(JsonObject? config, bool visibleToV2)
        {
            if (config is not null && AspireSkillsRemoteConfiguration.ReadOpenCodeSkills(config) is { } urls)
            {
                activeV1 = AspireSkillsRemoteConfiguration.HasOpenCodeCatalog(urls, sources);
                availableV2 |= visibleToV2 && activeV1;
            }
        }

        void ApplyDirectory(string directory, bool visibleToV2)
        {
            foreach (var path in OpenCodePaths.GetConfigPaths(directory))
            {
                Apply(AgentConfiguration.ReadObject(path), visibleToV2);
            }
        }

        // Follow V1 load order. OPENCODE_CONFIG_DIR supplements the default directory
        // in V1 but replaces it in V2. Only V1 independently loads ~/.opencode.
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/config.ts#L412-L538
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/opencode/src/config/paths.ts
        // https://github.com/anomalyco/opencode/blob/v1.19.6/packages/core/src/global.ts
        var global = OpenCodePaths.GetConfigDirectory(context, environment);
        var custom = environment.GetEnvironmentVariable(OpenCodePaths.ConfigDirectoryEnvironmentVariable);
        ApplyDirectory(global, visibleToV2: string.IsNullOrEmpty(custom) || string.Equals(global, custom, StringComparison.Ordinal));
        if (OpenCodePaths.GetOverride(OpenCodePaths.ConfigEnvironmentVariable, context, environment) is { } explicitPath)
        {
            Apply(AgentConfiguration.ReadObject(explicitPath), visibleToV2: true);
        }

        var disabled = environment.GetEnvironmentVariable(OpenCodePaths.DisableProjectConfigEnvironmentVariable);
        var disableProject = disabled is "1" || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase);
        DirectoryInfo[] project = scope is AgentConfigurationScope.Project && !disableProject
            ? OpenCodePaths.GetCatalogProjectDirectories(context.WorkingDirectory, workspaceRoot).ToArray()
            : [];
        foreach (var directory in project.Reverse())
        {
            ApplyDirectory(directory.FullName, visibleToV2: true);
        }

        foreach (var (directory, visibleToV2) in OpenCodePaths.GetCatalogDirectories(project, context, global, custom))
        {
            ApplyDirectory(directory, visibleToV2);
        }
        if (environment.GetEnvironmentVariable(OpenCodePaths.ConfigContentEnvironmentVariable) is { Length: > 0 } inline)
        {
            Apply(AgentConfiguration.ParseObject(inline), visibleToV2: true);
        }
        ApplyDirectory(OpenCodePaths.GetManagedSettingsDirectory(context, environment), visibleToV2: true);

        return activeV1 && availableV2;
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
