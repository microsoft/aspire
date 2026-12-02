// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace Aspire.Hosting;

internal static class DeploymentStateConfiguration
{
    public static string? GetValue(
        IConfiguration configuration,
        string configurationKey,
        string? fallbackValue = null)
    {
        if (configuration is not IConfigurationRoot configurationRoot)
        {
            return configuration.GetValueWithNormalizedKey(configurationKey) ?? fallbackValue;
        }

        var currentValue = GetValueWithNormalizedKey(
            configurationRoot,
            configurationKey);
        if (!string.IsNullOrEmpty(currentValue))
        {
            return currentValue;
        }

        if (!string.IsNullOrEmpty(fallbackValue))
        {
            return fallbackValue;
        }

        return configuration.GetValueWithNormalizedKey(configurationKey) ?? fallbackValue;
    }

    public static string? GetExactValue(IConfiguration configuration, string configurationKey)
    {
        if (configuration is not IConfigurationRoot configurationRoot)
        {
            return configuration[configurationKey];
        }

        if (TryGetValue(configurationRoot, configurationKey, out var currentValue) &&
            !string.IsNullOrEmpty(currentValue))
        {
            return currentValue;
        }

        return configuration[configurationKey];
    }

    private static string? GetValueWithNormalizedKey(
        IConfigurationRoot configuration,
        string configurationKey)
    {
        TryGetValue(
            configuration,
            configurationKey,
            out var value);
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        if (string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal))
        {
            return value;
        }

        TryGetValue(
            configuration,
            normalizedKey,
            out var normalizedValue);
        return normalizedValue;
    }

    private static bool TryGetValue(
        IConfigurationRoot configuration,
        string configurationKey,
        out string? value)
    {
        foreach (var provider in configuration.Providers.Reverse())
        {
            if (provider is DeploymentStateConfigurationProvider)
            {
                continue;
            }

            try
            {
                if (provider.TryGet(configurationKey, out value))
                {
                    return true;
                }
            }
            catch (ObjectDisposedException)
            {
                // ConfigurationManager can dispose replaced providers during concurrent source updates.
            }
        }

        value = null;
        return false;
    }
}

internal sealed class DeploymentStateConfigurationSource(byte[] data) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new DeploymentStateConfigurationProvider(data);
}

internal sealed class DeploymentStateConfigurationProvider(byte[] data)
    : JsonStreamConfigurationProvider(new JsonStreamConfigurationSource())
{
    public override void Load()
    {
        using var stream = new MemoryStream(data, writable: false);
        Load(stream);
    }
}
