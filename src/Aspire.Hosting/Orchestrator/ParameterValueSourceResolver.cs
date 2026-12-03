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
/// Describes where a parameter's initial value came from, for display in the dashboard.
/// </summary>
internal static class ParameterValueSourceResolver
{
    private const string UserSecretsFileName = "secrets.json";

    /// <summary>
    /// Gets a display name for the source of the parameter's value, or <see langword="null"/> if it can't be determined.
    /// </summary>
    /// <remarks>
    /// This mirrors how <see cref="ParameterResourceBuilderExtensions.GetParameterValue"/> resolves a value: configuration
    /// is read first, then the parameter's <see cref="ParameterResource.Default"/> is used.
    /// </remarks>
    public static string? GetValueSource(ParameterResource parameterResource, string? userSecretsFilePath)
    {
        if (parameterResource.IsValueFromCode)
        {
            return MessageStrings.ParameterValueSourceCode;
        }

        if (parameterResource.ValueConfiguration is not { } configuration)
        {
            return null;
        }

        if (configuration is IConfigurationRoot configurationRoot &&
            FindConfigurationProvider(configurationRoot, parameterResource.ConfigurationKey) is { } provider)
        {
            return GetProviderDisplayName(provider, userSecretsFilePath);
        }

        // A missing or null configuration value falls back to the default.
        var parameterDefault = parameterResource.Default is UserSecretsParameterDefault userSecretsDefault
            ? userSecretsDefault.InnerDefault
            : parameterResource.Default;

        return parameterDefault switch
        {
            null => null,
            GenerateParameterDefault => MessageStrings.ParameterValueSourceGenerated,
            _ => MessageStrings.ParameterValueSourceDefaultValue
        };
    }

    private static IConfigurationProvider? FindConfigurationProvider(IConfigurationRoot configurationRoot, string configurationKey)
    {
        // Match IConfigurationExtensions.GetValueWithNormalizedKey: an empty value for the exact key falls back to the
        // key with dashes replaced by underscores, and that key's value is used even when it is empty.
        if (FindProviderWithValue(configurationRoot, configurationKey) is { } exactMatch && !string.IsNullOrEmpty(exactMatch.Value))
        {
            return exactMatch.Provider;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        return FindProviderWithValue(configurationRoot, normalizedKey) is { Value: not null } normalizedMatch
            ? normalizedMatch.Provider
            : null;
    }

    private static (IConfigurationProvider Provider, string? Value)? FindProviderWithValue(IConfigurationRoot configurationRoot, string key)
    {
        // Later providers override earlier ones, so search from the last provider. A provider's TryGet returning true
        // with a null value still wins, matching how IConfigurationRoot resolves a key.
        foreach (var provider in configurationRoot.Providers.Reverse())
        {
            if (!provider.TryGet(key, out var value))
            {
                continue;
            }

            // Chained providers can treat null or empty as absent even when an inner provider has the key.
            if (provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot chainedRoot } &&
                FindProviderWithValue(chainedRoot, key) is { } chainedMatch)
            {
                return chainedMatch;
            }

            return (provider, value);
        }

        return null;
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
