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
            var value = configuration.GetValueWithNormalizedKey(configurationKey);
            return !string.IsNullOrEmpty(value)
                ? value
                : !string.IsNullOrEmpty(fallbackValue)
                    ? fallbackValue
                    : null;
        }

        ObjectDisposedException? lastException = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var providers = configurationRoot.Providers.Reverse().ToArray();
            var currentProviders = providers
                .Where(provider => provider is not DeploymentStateConfigurationProvider)
                .ToArray();
            if (TryGetValueWithNormalizedKey(
                currentProviders,
                configurationKey,
                out var currentValue,
                out lastException))
            {
                return currentValue;
            }

            if (lastException is not null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(fallbackValue))
            {
                return fallbackValue;
            }

            var deploymentStateProviders = providers
                .Where(provider => provider is DeploymentStateConfigurationProvider)
                .ToArray();
            if (TryGetValueWithNormalizedKey(
                deploymentStateProviders,
                configurationKey,
                out var deploymentStateValue,
                out lastException))
            {
                return deploymentStateValue;
            }

            if (lastException is null)
            {
                return null;
            }
        }

        throw lastException!;
    }

    public static string? GetExactValue(IConfiguration configuration, string configurationKey)
    {
        if (configuration is not IConfigurationRoot configurationRoot)
        {
            var value = configuration[configurationKey];
            return !string.IsNullOrEmpty(value) ? value : null;
        }

        ObjectDisposedException? lastException = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var providers = configurationRoot.Providers.Reverse().ToArray();
            var currentProviders = providers
                .Where(provider => provider is not DeploymentStateConfigurationProvider)
                .ToArray();
            if (TryGetValue(
                currentProviders,
                configurationKey,
                out var currentValue,
                out lastException))
            {
                return currentValue;
            }

            if (lastException is not null)
            {
                continue;
            }

            var deploymentStateProviders = providers
                .Where(provider => provider is DeploymentStateConfigurationProvider)
                .ToArray();
            if (TryGetValue(
                deploymentStateProviders,
                configurationKey,
                out var deploymentStateValue,
                out lastException))
            {
                return deploymentStateValue;
            }

            if (lastException is null)
            {
                return null;
            }
        }

        throw lastException!;
    }

    private static bool TryGetValueWithNormalizedKey(
        IConfigurationProvider[] providers,
        string configurationKey,
        out string? value,
        out ObjectDisposedException? exception)
    {
        if (TryGetValue(providers, configurationKey, out value, out exception) ||
            exception is not null)
        {
            return exception is null;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        if (string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal))
        {
            return false;
        }

        return TryGetValue(providers, normalizedKey, out value, out exception);
    }

    private static bool TryGetValue(
        IConfigurationProvider[] providers,
        string configurationKey,
        out string? value,
        out ObjectDisposedException? exception)
    {
        foreach (var provider in providers)
        {
            try
            {
                if (provider.TryGet(configurationKey, out value) &&
                    !string.IsNullOrEmpty(value))
                {
                    exception = null;
                    return true;
                }
            }
            catch (ObjectDisposedException ex)
            {
                value = null;
                exception = ex;
                return false;
            }
        }

        value = null;
        exception = null;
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
