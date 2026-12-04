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
        string? fallbackValue = null,
        bool ignoreEmptyCurrentValue = false)
    {
        if (configuration is not IConfigurationRoot configurationRoot)
        {
            var value = ignoreEmptyCurrentValue
                ? configuration.GetValueWithNormalizedKey(configurationKey)
                : GetValueWithNormalizedKeyPreservingEmpty(configuration, configurationKey);
            if (value is not null && (!ignoreEmptyCurrentValue || value.Length > 0))
            {
                return value;
            }

            return string.IsNullOrEmpty(fallbackValue) ? null : fallbackValue;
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
                ignoreEmptyCurrentValue,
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
                ignoreEmptyValue: true,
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
            return configuration[configurationKey];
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
                ignoreEmptyValue: false,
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
                ignoreEmptyValue: true,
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
        bool ignoreEmptyValue,
        out string? value,
        out ObjectDisposedException? exception)
    {
        if (TryGetValue(providers, configurationKey, ignoreEmptyValue, out value, out exception) ||
            exception is not null)
        {
            return exception is null;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        if (string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal))
        {
            return false;
        }

        return TryGetValue(providers, normalizedKey, ignoreEmptyValue, out value, out exception);
    }

    private static bool TryGetValue(
        IConfigurationProvider[] providers,
        string configurationKey,
        bool ignoreEmptyValue,
        out string? value,
        out ObjectDisposedException? exception)
    {
        foreach (var provider in providers)
        {
            try
            {
                if (provider.TryGet(configurationKey, out value) &&
                    value is not null &&
                    (!ignoreEmptyValue || value.Length > 0))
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

    private static string? GetValueWithNormalizedKeyPreservingEmpty(
        IConfiguration configuration,
        string configurationKey)
    {
        var value = configuration[configurationKey];
        if (value is not null)
        {
            return value;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        return string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal)
            ? null
            : configuration[normalizedKey];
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
