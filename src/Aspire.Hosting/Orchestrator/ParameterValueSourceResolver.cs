// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Resolves configuration values together with their providers and classifies parameter sources.
/// </summary>
internal static class ParameterValueSourceResolver
{
    /// <summary>
    /// Gets the stable source ID and optional file path, or <see langword="null"/> if the source is unknown.
    /// </summary>
    public static ParameterValueSourceInfo? GetSourceInfo(ParameterValueResult result, string? userSecretsFilePath, string? legacyUserSecretsFilePath, string parameterName, ILogger logger)
    {
        if (result.Provider is { } provider)
        {
            return GetProviderSourceInfo(provider, userSecretsFilePath, legacyUserSecretsFilePath, parameterName, logger);
        }

        return result.Source;
    }

    /// <summary>
    /// Looks up a configuration value and returns its provider when it can be identified.
    /// </summary>
    public static (string? Value, IConfigurationProvider? Provider) GetConfigurationValue(IConfiguration configuration, string key, bool normalizeKey)
    {
        var exactMatch = GetConfigurationValue(configuration, key);
        // Match GetValueWithNormalizedKey: only the exact value is tested for emptiness before falling back.
        if (normalizeKey && string.IsNullOrEmpty(exactMatch.Value))
        {
            return GetConfigurationValue(configuration, key.Replace("-", "_", StringComparison.Ordinal));
        }

        return exactMatch;
    }

    private static (string? Value, IConfigurationProvider? Provider) GetConfigurationValue(IConfiguration configuration, string key)
    {
        // Custom configurations can implement their indexer independently of a provider list.
        return configuration is IConfigurationRoot root && IsBuiltInRoot(root)
            ? FindProviderWithValue(root, key)
            : (configuration[key], null);
    }

    private static bool IsBuiltInRoot(IConfigurationRoot root) =>
        root is ConfigurationManager || root.GetType() == typeof(ConfigurationRoot);

    private static (string? Value, IConfigurationProvider? Provider) FindProviderWithValue(IConfigurationRoot root, string key)
    {
        // Later providers override earlier ones, so search from the last provider. A provider's TryGet returning true
        // with a null value still wins, matching how IConfigurationRoot resolves a key.
        foreach (var provider in root.Providers.Reverse())
        {
            if (provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot chainedRoot } &&
                provider.GetType() == typeof(ChainedConfigurationProvider) && IsBuiltInRoot(chainedRoot))
            {
                var match = FindProviderWithValue(chainedRoot, key);
                if (match.Value is null)
                {
                    continue;
                }

                if (match.Value.Length > 0)
                {
                    return match;
                }

                // .NET 10 treats chained empty strings as absent; newer providers can accept them.
                // Let the chain decide in that case and attribute any value to the provider that returned it.
                // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Configuration/src/ChainedConfigurationProvider.cs
            }

            if (provider.TryGet(key, out var value))
            {
                return (value, provider);
            }
        }

        return default;
    }

    private static ParameterValueSourceInfo GetProviderSourceInfo(IConfigurationProvider provider, string? userSecretsFilePath, string? legacyUserSecretsFilePath, string parameterName, ILogger logger)
    {
        switch (provider)
        {
            case EnvironmentVariablesConfigurationProvider:
                return new(KnownParameterValueSources.EnvironmentVariable);
            case CommandLineConfigurationProvider:
                return new(KnownParameterValueSources.CommandLine);
            case MemoryConfigurationProvider:
                return new(KnownParameterValueSources.InMemoryConfiguration);
            case FileConfigurationProvider fileProvider:
                // The provider already supplied the value. Failure to look up its path only affects dashboard metadata.
                try
                {
                    var path = fileProvider.Source.Path;
                    var physicalPath = path is not null ? fileProvider.Source.FileProvider?.GetFileInfo(path).PhysicalPath : null;
                    if (physicalPath is not null &&
                        (MatchesFilePath(physicalPath, userSecretsFilePath) || MatchesFilePath(physicalPath, legacyUserSecretsFilePath)))
                    {
                        return new(KnownParameterValueSources.UserSecrets, physicalPath);
                    }

                    return new(KnownParameterValueSources.ConfigurationFile, physicalPath ?? path);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to determine the configuration file path for parameter {ParameterName}.", parameterName);
                    return new(KnownParameterValueSources.ConfigurationFile);
                }
            default:
                return new(KnownParameterValueSources.OtherConfigurationProvider);
        }
    }

    private static bool MatchesFilePath(string physicalPath, string? knownPath) =>
        !string.IsNullOrEmpty(knownPath) && string.Equals(Path.GetFullPath(physicalPath), Path.GetFullPath(knownPath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
