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
            var value = GetValueWithNormalizedKeyPreservingEmpty(configuration, configurationKey);
            if (value is not null)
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
            var currentResult = GetValueWithNormalizedKey(
                currentProviders,
                configurationKey,
                out var currentValue,
                out lastException);
            if (currentResult == ConfigurationValueResult.FoundValue)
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
            var deploymentStateResult = GetValueWithNormalizedKey(
                deploymentStateProviders,
                configurationKey,
                out var deploymentStateValue,
                out lastException);
            if (deploymentStateResult == ConfigurationValueResult.FoundValue)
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
            var currentResult = GetValue(
                currentProviders,
                configurationKey,
                ignoreEmptyValue: false,
                out var currentValue,
                out lastException);
            if (currentResult == ConfigurationValueResult.FoundValue)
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
            var deploymentStateResult = GetValue(
                deploymentStateProviders,
                configurationKey,
                ignoreEmptyValue: false,
                out var deploymentStateValue,
                out lastException);
            if (deploymentStateResult == ConfigurationValueResult.FoundValue)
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

    private static ConfigurationValueResult GetValueWithNormalizedKey(
        IConfigurationProvider[] providers,
        string configurationKey,
        out string? value,
        out ObjectDisposedException? exception)
    {
        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        if (string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal))
        {
            return GetValue(providers, configurationKey, ignoreEmptyValue: false, out value, out exception);
        }

        var exactKeyMasked = false;
        var normalizedKeyMasked = false;
        var emptyValueFound = false;
        foreach (var provider in providers)
        {
            if (!exactKeyMasked)
            {
                var result = GetValue(provider, configurationKey, ignoreEmptyValue: true, out value, out exception);
                if (exception is not null || result == ConfigurationValueResult.FoundValue)
                {
                    return result;
                }

                exactKeyMasked = result == ConfigurationValueResult.IgnoredValue;
                emptyValueFound |= value is not null;
            }

            if (!normalizedKeyMasked)
            {
                var result = GetValue(provider, normalizedKey, ignoreEmptyValue: true, out value, out exception);
                if (exception is not null || result == ConfigurationValueResult.FoundValue)
                {
                    return result;
                }

                normalizedKeyMasked = result == ConfigurationValueResult.IgnoredValue;
                emptyValueFound |= value is not null;
            }

            if (exactKeyMasked && normalizedKeyMasked)
            {
                break;
            }
        }

        if (emptyValueFound)
        {
            value = string.Empty;
            exception = null;
            return ConfigurationValueResult.FoundValue;
        }

        value = null;
        exception = null;
        return exactKeyMasked || normalizedKeyMasked
            ? ConfigurationValueResult.IgnoredValue
            : ConfigurationValueResult.NotFound;
    }

    private static ConfigurationValueResult GetValue(
        IConfigurationProvider[] providers,
        string configurationKey,
        bool ignoreEmptyValue,
        out string? value,
        out ObjectDisposedException? exception)
    {
        foreach (var provider in providers)
        {
            var result = GetValue(provider, configurationKey, ignoreEmptyValue, out value, out exception);
            if (result != ConfigurationValueResult.NotFound || exception is not null)
            {
                return result;
            }
        }

        value = null;
        exception = null;
        return ConfigurationValueResult.NotFound;
    }

    private static ConfigurationValueResult GetValue(
        IConfigurationProvider provider,
        string configurationKey,
        bool ignoreEmptyValue,
        out string? value,
        out ObjectDisposedException? exception)
    {
        try
        {
            if (provider.TryGet(configurationKey, out value))
            {
                exception = null;
                return value is not null && (!ignoreEmptyValue || value.Length > 0)
                    ? ConfigurationValueResult.FoundValue
                    : ConfigurationValueResult.IgnoredValue;
            }
        }
        catch (ObjectDisposedException ex)
        {
            value = null;
            exception = ex;
            return ConfigurationValueResult.NotFound;
        }

        value = null;
        exception = null;
        return ConfigurationValueResult.NotFound;
    }

    private enum ConfigurationValueResult
    {
        NotFound,
        FoundValue,
        IgnoredValue
    }

    private static string? GetValueWithNormalizedKeyPreservingEmpty(
        IConfiguration configuration,
        string configurationKey)
    {
        var value = configuration[configurationKey];
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        var normalizedKey = configurationKey.Replace("-", "_", StringComparison.Ordinal);
        if (!string.Equals(configurationKey, normalizedKey, StringComparison.Ordinal))
        {
            value = configuration[normalizedKey] ?? value;
        }

        return value;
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
