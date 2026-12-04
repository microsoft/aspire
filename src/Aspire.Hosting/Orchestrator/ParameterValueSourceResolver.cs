// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;

namespace Aspire.Hosting;

/// <summary>
/// Resolves configuration values together with their providers and formats parameter sources for display.
/// </summary>
internal static class ParameterValueSourceResolver
{
    private const string UserSecretsFileName = "secrets.json";

    /// <summary>
    /// Gets a display name for the recorded value source, or <see langword="null"/> if it is unknown.
    /// </summary>
    public static string? GetDisplayName(ParameterValueResult result, string? userSecretsFilePath)
    {
        if (result.Provider is { } provider)
        {
            return GetProviderDisplayName(provider, userSecretsFilePath);
        }

        return result.SourceKind switch
        {
            ParameterValueSourceKind.Unknown => null,
            ParameterValueSourceKind.Code => MessageStrings.ParameterValueSourceCode,
            ParameterValueSourceKind.SetByCode => MessageStrings.ParameterValueSourceSetByCode,
            ParameterValueSourceKind.Default => MessageStrings.ParameterValueSourceDefaultValue,
            ParameterValueSourceKind.Generated => MessageStrings.ParameterValueSourceGenerated,
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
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

    private static string GetProviderDisplayName(IConfigurationProvider provider, string? userSecretsFilePath)
    {
        switch (provider)
        {
            case EnvironmentVariablesConfigurationProvider:
                return MessageStrings.ParameterValueSourceEnvironmentVariable;
            case CommandLineConfigurationProvider:
                return MessageStrings.ParameterValueSourceCommandLine;
            case MemoryConfigurationProvider:
                return MessageStrings.ParameterValueSourceInMemoryConfiguration;
            case FileConfigurationProvider fileProvider when fileProvider.Source.Path is { } path:
                var fullPath = fileProvider.Source.FileProvider?.GetFileInfo(path).PhysicalPath ?? path;
                if (IsUserSecretsFile(fullPath, userSecretsFilePath))
                {
                    return MessageStrings.ParameterValueSourceUserSecrets;
                }

                return Path.GetFileName(fullPath);
            default:
                var typeName = provider.GetType().Name;
                const string providerSuffix = "ConfigurationProvider";
                return typeName.EndsWith(providerSuffix, StringComparison.Ordinal) && typeName.Length > providerSuffix.Length
                    ? typeName[..^providerSuffix.Length]
                    : typeName;
        }
    }

    private static bool IsUserSecretsFile(string filePath, string? userSecretsFilePath)
    {
        if (!string.IsNullOrEmpty(userSecretsFilePath))
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(userSecretsFilePath), comparison))
            {
                return true;
            }
        }

        // User secrets are stored in a file named secrets.json under the user secrets directory:
        // https://learn.microsoft.com/aspnet/core/security/app-secrets#how-the-secret-manager-tool-works
        return string.Equals(Path.GetFileName(filePath), UserSecretsFileName, StringComparison.OrdinalIgnoreCase);
    }
}
