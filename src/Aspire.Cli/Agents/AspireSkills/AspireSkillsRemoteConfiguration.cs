// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.Cli.Resources;

namespace Aspire.Cli.Agents.AspireSkills;

/// <summary>
/// Aspire plugin and OpenCode catalog registration without acquiring their content.
/// </summary>
internal static class AspireSkillsRemoteConfiguration
{
    internal const string MarketplaceName = "aspire-skills";
    internal const string PluginName = "aspire@aspire-skills";
    internal const string Repository = "microsoft/aspire-skills";
    internal const string RepositoryUrl = "https://github.com/" + Repository;
    internal const string ClaudeMarketplaceAlias = "additionalMarketplaces";

    public static bool HasPluginRegistration(IEnumerable<string> settings, IReadOnlyList<SkillSource> sources)
    {
        // Disabling new registrations does not disable a plugin already active in an agent.
        var pluginNames = sources.SelectMany(source => source.GetPluginNames()).Prepend(PluginName).Distinct(StringComparer.Ordinal).ToArray();
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in settings)
        {
            // A JSON null registers nothing, so it reads like a missing key. Other wrong types throw
            // InvalidOperationException from AsObject or GetValue, which is prefixed with the path so
            // the user knows which file to repair, matching the parse errors from ReadObject.
            if (AgentConfiguration.ReadObject(path)?["enabledPlugins"] is { } pluginsNode)
            {
                try
                {
                    var plugins = pluginsNode.AsObject();
                    foreach (var pluginName in pluginNames)
                    {
                        if (plugins[pluginName] is { } valueNode)
                        {
                            if (valueNode.GetValue<bool>())
                            {
                                enabled.Add(pluginName);
                            }
                            else
                            {
                                enabled.Remove(pluginName);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException)
                {
                    throw new InvalidOperationException($"{path}: {ex.Message}", ex);
                }
            }
        }

        return enabled.Count > 0;
    }

    public static void ApplyOpenCodeCatalog(JsonObject root, IEnumerable<JsonObject> configs, IReadOnlyList<SkillSource> skillSources)
    {
        var target = ReadOpenCodeSkills(root);
        var settings = configs.ToArray();
        foreach (var source in skillSources)
        {
            var catalog = root["skills"] is JsonArray
                ? source.OpenCodeV2Catalog ?? source.OpenCodeV1Catalog
                : source.OpenCodeV1Catalog ?? source.OpenCodeV2Catalog;
            if (catalog is null)
            {
                continue;
            }
            string? preferred = null;
            foreach (var config in settings)
            {
                var sources = ReadOpenCodeSkills(config);
                if (sources?.Select(String).FirstOrDefault(value => IsOpenCodeCatalog(value, source)) is { } existing &&
                    (preferred is null || preferred.Contains("/main/opencode/", StringComparison.Ordinal)))
                {
                    preferred = existing;
                }
            }

            // V2 accepts V1 skills objects and native arrays independently of MCP.
            // Catalog URLs identify content and pins, not the surrounding JSON syntax.
            // https://github.com/anomalyco/opencode/blob/52a10f573f1da5103c85990da9341e3645a39365/services/www/src/docs/content/migrate-v1.mdx#skills
            preferred ??= catalog;
            if (target is null)
            {
                // With no skills setting, use the object form supported by both clients.
                target = new JsonArray();
                Object(root, "skills")["urls"] = target;
            }
            if (!target.Any(value => IsOpenCodeCatalog(String(value), source)))
            {
                target.Add((JsonNode?)preferred);
            }
        }
    }

    public static bool HasOpenCodeCatalog(JsonObject root, IReadOnlyList<SkillSource> sources)
        => HasOpenCodeCatalog(ReadOpenCodeSkills(root), sources);

    public static bool HasOpenCodeCatalog(JsonArray? urls, IReadOnlyList<SkillSource> sources)
        => urls?.Any(value =>
            IsOpenCodeCatalog(String(value), SkillSource.BuiltIn) ||
            sources.Any(source => IsOpenCodeCatalog(String(value), source))) is true;

    internal static JsonArray? ReadOpenCodeSkills(JsonObject root)
    {
        if (!root.TryGetPropertyValue("skills", out var skills))
        {
            return null;
        }

        if (skills is JsonObject v1)
        {
            OptionalStrings(v1, "paths");
            return OptionalStrings(v1, "urls");
        }
        ArgumentNullException.ThrowIfNull(skills);
        return Strings(skills.AsArray());
    }

    internal static bool IsOpenCodeCatalog(string? source, SkillSource configuration)
    {
        if (source is null)
        {
            return false;
        }
        if (source == configuration.OpenCodeV1Catalog || source == configuration.OpenCodeV2Catalog)
        {
            return true;
        }
        // Recognize existing official release/commit pins only when using the built-in
        // catalog. Custom catalog URLs are identities and must match exactly.
        if (configuration.OpenCodeV1Catalog != SkillSource.DefaultV1Catalog &&
            configuration.OpenCodeV2Catalog != SkillSource.DefaultV2Catalog)
        {
            return false;
        }
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith("/microsoft/aspire-skills/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return configuration.OpenCodeV1Catalog == SkillSource.DefaultV1Catalog && path.EndsWith("/opencode/v1", StringComparison.Ordinal) ||
            configuration.OpenCodeV2Catalog == SkillSource.DefaultV2Catalog && path.EndsWith("/opencode/v2", StringComparison.Ordinal);
    }

    public static async Task ApplyPluginAsync(
        JsonObject root, IEnumerable<string> settingsPaths, string targetPath,
        AgentConfiguration edit, IReadOnlyList<SkillSource> sources, JsonObject? knownMarketplaces,
        bool knownMarketplacesUnreadable, string? targetMarketplaceAlias, string? clientMarketplaceAlias,
        CancellationToken cancellationToken)
    {
        if (sources.Count == 0)
        {
            return;
        }
        // Read the target from disk at its precedence position so its existing preferences and pins
        // count like any other settings file; root holds the pending edits. The target can also be
        // Claude's settings file, so it uses targetMarketplaceAlias; other files use the configured
        // client's alias, if any.
        var paths = settingsPaths.ToArray();
        var settings = new List<(JsonObject Config, string? MarketplaceAlias)>();
        foreach (var path in paths.Distinct(StringComparers.FileSystemPath))
        {
            if (await edit.ReadObjectForEditAsync(path, cancellationToken) is { } config)
            {
                settings.Add((config, string.Equals(path, targetPath, StringComparisons.FileSystemPath)
                    ? targetMarketplaceAlias : clientMarketplaceAlias));
            }
        }
        var original = await edit.ReadObjectForEditAsync(targetPath, cancellationToken);
        if (targetMarketplaceAlias is not null)
        {
            CopyMarketplaceAlias(root, original, targetMarketplaceAlias);
        }

        // Only layers that outrank the target can override the enable written to it. A single
        // file can occupy more than one layer (for example, COPILOT_HOME can point at the
        // project settings directory), so start after the target's last position.
        var targetIndex = Array.FindLastIndex(paths, path => string.Equals(path, targetPath, StringComparisons.FileSystemPath));
        var higherSettings = new List<JsonObject>();
        foreach (var path in paths.Skip(targetIndex + 1))
        {
            if (await edit.ReadObjectForEditAsync(path, cancellationToken) is { } config)
            {
                higherSettings.Add(config);
            }
        }

        // Leave marketplace policy enforcement to the client rather than matching its rules.
        foreach (var config in settings.Select(setting => setting.Config).Append(root))
        {
            foreach (var policy in new[] { "strictKnownMarketplaces", "blockedMarketplaces" })
            {
                if (config.ContainsKey(policy))
                {
                    throw ExistingConfiguration(policy);
                }
            }
        }
        foreach (var skillSource in sources)
        {
            ApplyPlugin(root, original, settings, higherSettings, knownMarketplaces, knownMarketplacesUnreadable,
                targetMarketplaceAlias, skillSource);
        }
    }

    private static void CopyMarketplaceAlias(JsonObject root, JsonObject? original, string marketplaceAlias)
    {
        if (original is null || original.ContainsKey("extraKnownMarketplaces") ||
            original[marketplaceAlias] is not JsonObject aliases)
        {
            return;
        }

        // The canonical key hides the alias in Claude. Copy all entries, including unrelated
        // marketplaces, before adding the canonical key to the target.
        // https://code.claude.com/docs/en/settings-reference#marketplace-key-aliases
        var target = Object(root, "extraKnownMarketplaces");
        foreach (var (name, value) in aliases)
        {
            var copy = value?.DeepClone();
            if (copy is JsonObject marketplace && !marketplace.ContainsKey("autoUpdate") &&
                target[name] is JsonObject existing && existing["autoUpdate"] is JsonValue pending &&
                pending.TryGetValue<bool>(out var autoUpdate))
            {
                // Copilot and Claude each copy the alias into a target they share, so keep the preference
                // the first client added; the result then does not depend on client order.
                marketplace["autoUpdate"] = autoUpdate;
            }
            target[name] = copy;
        }
    }

    private static void ApplyPlugin(
        JsonObject root, JsonObject? original, IReadOnlyList<(JsonObject Config, string? MarketplaceAlias)> settings,
        IReadOnlyList<JsonObject> higherSettings, JsonObject? knownMarketplaces, bool knownMarketplacesUnreadable,
        string? targetMarketplaceAlias, SkillSource skillSource)
    {
        var marketplaceName = skillSource.Marketplace!;
        var pluginNames = skillSource.GetPluginNames().ToArray();
        var rootPlugins = OptionalObject(root, "enabledPlugins");
        foreach (var pluginName in pluginNames)
        {
            // Validate the value in every layer, including outranked ones, so malformed settings
            // fail registration instead of being ignored.
            foreach (var (config, _) in settings)
            {
                if (OptionalObject(config, "enabledPlugins") is { } plugins)
                {
                    Boolean(plugins, pluginName);
                }
            }

            // Never overwrite an explicit disable in the target. A lower-precedence disable is
            // fine because the target's enable wins, but the last explicit value in a higher
            // layer still decides whether the plugin is active.
            var higherValue = higherSettings
                .Select(config => OptionalObject(config, "enabledPlugins") is { } plugins ? Boolean(plugins, pluginName) : null)
                .LastOrDefault(value => value is not null);
            if ((rootPlugins is not null && Boolean(rootPlugins, pluginName) is false) || higherValue is false)
            {
                throw ExistingConfiguration($"enabledPlugins.{pluginName}");
            }
        }

        JsonObject? selectedSource = null;
        // Claude owns this cache, so an entry in an unexpected shape is ignored rather than failing
        // registration; only a boolean autoUpdate on an object entry counts. Entries look like:
        //   "aspire-skills": { "source": { ... }, "installLocation": "...", "lastUpdated": "...", "autoUpdate": false }
        // https://code.claude.com/docs/en/plugins/loading#check-which-stage-a-plugin-reached
        var cachedAutoUpdateDisabled = knownMarketplaces?[marketplaceName] is JsonObject known &&
            IsExplicitlyFalse(known["autoUpdate"]);
        var settingsAutoUpdateDisabled = false;
        bool? effectiveSettingsAutoUpdate = null;
        foreach (var (config, marketplaceAlias) in settings.Append((root, targetMarketplaceAlias)))
        {
            var marketplaces = GetMarketplaceSettings(config, marketplaceAlias);
            if (marketplaces is not null && marketplaces.TryGetPropertyValue(marketplaceName, out var marketplaceNode))
            {
                // Name the key the client reads, which is the alias when the canonical key is absent.
                var marketplacesKey = config.ContainsKey("extraKnownMarketplaces") ? "extraKnownMarketplaces" : marketplaceAlias;
                var key = $"{marketplacesKey}.{marketplaceName}";
                if (marketplaceNode is not JsonObject marketplace)
                {
                    throw ExistingConfiguration(key);
                }
                if (!ReferenceEquals(config, root))
                {
                    var preference = AutoUpdate(marketplace, key);
                    settingsAutoUpdateDisabled |= preference is false;
                    effectiveSettingsAutoUpdate = preference;
                }

                var source = OptionalObject(marketplace, "source");
                ArgumentNullException.ThrowIfNull(source);

                if (!IsMatchingSource(source, skillSource))
                {
                    throw ExistingConfiguration($"{key}.source");
                }

                // Keep inherited release/commit pins unless the destination declares its own source.
                if (ReferenceEquals(config, root) || source.ContainsKey("ref") || source.ContainsKey("sha") || selectedSource is null)
                {
                    selectedSource = source;
                }
            }
        }

        // Keep an explicit false from any consulted settings file, even when a higher-priority true
        // shadows it. This is deliberately conservative: registration never overrides an opt-out in
        // a file it reads.
        // Claude applies the highest-priority marketplace entry as a whole. When that entry omits
        // autoUpdate, Claude uses the preference /plugin cached, even if a lower-priority entry sets autoUpdate.
        // https://code.claude.com/docs/en/settings-reference#extraknownmarketplaces
        // https://code.claude.com/docs/en/plugins/loading#when-auto-update-runs
        var autoUpdateDisabled = settingsAutoUpdateDisabled ||
            (effectiveSettingsAutoUpdate is null && cachedAutoUpdateDisabled);
        if (selectedSource is null)
        {
            selectedSource = SkillSource.IsGitHubRepository(skillSource.Repository!)
                ? new JsonObject { ["source"] = "github", ["repo"] = skillSource.Repository }
                : new JsonObject { ["source"] = "git", ["url"] = skillSource.Repository };
            if (skillSource.Ref is not null)
            {
                selectedSource["ref"] = skillSource.Ref;
            }
        }

        var targetMarketplaces = Object(root, "extraKnownMarketplaces");
        if (!targetMarketplaces.ContainsKey(marketplaceName))
        {
            targetMarketplaces[marketplaceName] = new JsonObject
            {
                ["source"] = selectedSource.DeepClone()
            };
        }

        var target = targetMarketplaces[marketplaceName]!.AsObject();
        var originalMarketplaces = original is null ? null : GetMarketplaceSettings(original, targetMarketplaceAlias);
        var originalMarketplace = originalMarketplaces is null ? null : OptionalObject(originalMarketplaces, marketplaceName);
        if (originalMarketplace?.ContainsKey("autoUpdate") is not true)
        {
            // Copilot and Claude can process a shared target in either order, and only Claude reads
            // its cache, so the first client may have added a default that the second client's
            // opt-out must replace. An opt-out the first client found is kept. A Claude cache that
            // exists but cannot be read may hold an opt-out, so Claude adds no default unless settings
            // specify a preference; a later registration adds it once the cache can be read. Copilot,
            // which does not read that cache, still adds its default to a target it shares with Claude.
            if (autoUpdateDisabled)
            {
                target["autoUpdate"] = false;
            }
            else if (Boolean(target, "autoUpdate") is null &&
                !(knownMarketplacesUnreadable && effectiveSettingsAutoUpdate is null))
            {
                target["autoUpdate"] = true;
            }
        }

        // Registration edits only settings; it writes no installed-plugin or cache metadata.
        var targetPlugins = Object(root, "enabledPlugins");
        foreach (var pluginName in pluginNames)
        {
            if (!targetPlugins.ContainsKey(pluginName))
            {
                targetPlugins[pluginName] = true;
            }
        }
    }

    // Claude reads the alias only when the canonical key is absent. A malformed alias map holds no
    // usable preference, so ignore it rather than failing registration.
    private static JsonObject? GetMarketplaceSettings(JsonObject config, string? marketplaceAlias)
        => config.ContainsKey("extraKnownMarketplaces")
            ? OptionalObject(config, "extraKnownMarketplaces")
            : marketplaceAlias is null ? null : config[marketplaceAlias] as JsonObject;

    public static async Task<IReadOnlyList<JsonObject>> ReadSettingsAsync(
        IEnumerable<string> paths, string? excludedPath, AgentConfiguration edit, CancellationToken cancellationToken)
    {
        var settings = new List<JsonObject>();
        foreach (var path in paths.Distinct(StringComparers.FileSystemPath))
        {
            if (!string.Equals(path, excludedPath, StringComparisons.FileSystemPath) &&
                await edit.ReadObjectForEditAsync(path, cancellationToken) is { } root)
            {
                settings.Add(root);
            }
        }

        return settings;
    }

    public static JsonObject? OptionalObject(JsonObject parent, string key)
    {
        if (!parent.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(node, key);
        return node.AsObject();
    }

    public static JsonObject Object(JsonObject parent, string key)
    {
        var value = OptionalObject(parent, key);
        if (value is null)
        {
            value = new JsonObject();
            parent[key] = value;
        }

        return value;
    }

    public static JsonArray? OptionalStrings(JsonObject parent, string key)
    {
        if (!parent.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(node, key);
        return Strings(node.AsArray());
    }

    public static JsonArray Strings(JsonArray array)
    {
        foreach (var value in array)
        {
            ArgumentNullException.ThrowIfNull(value);
            _ = value.GetValue<string>();
        }

        return array;
    }

    public static string? String(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static bool? Boolean(JsonObject parent, string key)
    {
        if (!parent.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(node, key);
        return node.GetValue<bool>();
    }

    private static bool? AutoUpdate(JsonObject marketplace, string key)
    {
        if (!marketplace.TryGetPropertyValue("autoUpdate", out var node))
        {
            return null;
        }

        // A non-boolean preference has no clear intent, so refuse to guess.
        return node is JsonValue value && value.TryGetValue<bool>(out var autoUpdate)
            ? autoUpdate
            : throw ExistingConfiguration($"{key}.autoUpdate");
    }

    private static bool IsExplicitlyFalse(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && !flag;

    internal static InvalidOperationException ExistingConfiguration(string key)
        => new(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ExistingConfigurationConflict, key));

    private static bool IsMatchingSource(JsonObject source, SkillSource configuration)
    {
        return String(source["source"]) switch
        {
            "github" => String(source["repo"]) is { } repository &&
                string.Equals(NormalizeRepositoryUrl($"https://github.com/{repository}"),
                    NormalizeRepositoryUrl(configuration.GetRepositoryUrl()), StringComparison.OrdinalIgnoreCase),
            "git" => String(source["url"]) is { } url &&
                string.Equals(NormalizeRepositoryUrl(url), NormalizeRepositoryUrl(configuration.GetRepositoryUrl()),
                    Uri.TryCreate(configuration.GetRepositoryUrl(), UriKind.Absolute, out var repositoryUri) &&
                        repositoryUri.Scheme == Uri.UriSchemeHttps && repositoryUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            _ => false
        };
    }

    internal static string NormalizeRepositoryUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "ssh")
        {
            // AbsoluteUri normalizes HTTPS://GIT.EXAMPLE.COM/team/skills to lowercase scheme/host,
            // preserving case-sensitive repository paths and SSH usernames.
            // https://www.rfc-editor.org/rfc/rfc3986#section-6.2.2.1
            url = uri.AbsoluteUri;
        }

        url = url.TrimEnd('/');
        return url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
    }
}
