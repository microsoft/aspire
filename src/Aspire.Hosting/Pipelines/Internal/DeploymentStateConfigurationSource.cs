// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Pipelines.Internal;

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
