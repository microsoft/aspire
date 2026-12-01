// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting;

internal static class DeploymentStateConfiguration
{
    public static string? GetValue(IConfiguration configuration, string configurationKey) =>
        GetCurrentValue(configuration, configurationKey) ??
        configuration.GetValueWithNormalizedKey(configurationKey);

    public static string? GetCurrentValue(IConfiguration configuration, string configurationKey) =>
        configuration is IConfigurationRoot configurationRoot
            ? GetValueFromCurrentProvidersWithNormalizedKey(configurationRoot, configurationKey)
            : configuration.GetValueWithNormalizedKey(configurationKey);

    private static string? GetValueFromCurrentProvidersWithNormalizedKey(
        IConfigurationRoot configuration,
        string configurationKey)
    {
        var value = GetValueFromCurrentProviders(configuration, configurationKey);
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        return string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal)
            ? value
            : GetValueFromCurrentProviders(configuration, normalizedKey) ?? value;
    }

    private static string? GetValueFromCurrentProviders(IConfigurationRoot configuration, string configurationKey)
    {
        foreach (var provider in configuration.Providers.Reverse())
        {
            if (provider is DeploymentStateConfigurationProvider)
            {
                continue;
            }

            if (provider.TryGet(configurationKey, out var value))
            {
                return value;
            }
        }

        return null;
    }
}

internal sealed class DeploymentStateConfigurationSource(byte[] data) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new DeploymentStateConfigurationProvider(data);
}

internal sealed class DeploymentStateConfigurationProvider(byte[] data) : ConfigurationProvider
{
    public override void Load()
    {
        using var stream = new MemoryStream(data, writable: false);
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(stream)
            .Build();
        try
        {
            Data = configuration.AsEnumerable()
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            (configuration as IDisposable)?.Dispose();
        }
    }
}
