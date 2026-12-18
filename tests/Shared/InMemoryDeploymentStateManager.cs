// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Aspire.Hosting.Pipelines;

namespace Aspire.Hosting.Tests;

/// <summary>
/// In-memory deployment state manager for testing destroy scenarios.
/// </summary>
internal sealed class InMemoryDeploymentStateManager : IDeploymentStateManager
{
    private readonly ConcurrentDictionary<string, (JsonObject Data, long Version)> _sections = new();

    public string? StateFilePath => null;

    public void SetSection(string name, JsonObject data)
    {
        _sections[name] = (data, 1);
    }

    public Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, CancellationToken cancellationToken = default)
    {
        if (_sections.TryGetValue(sectionName, out var section))
        {
            return Task.FromResult(new DeploymentStateSection(sectionName, section.Data, section.Version));
        }
        return Task.FromResult(new DeploymentStateSection(sectionName, [], 0));
    }

    public Task SaveSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        _sections[section.SectionName] = (section.Data, section.Version + 1);
        return Task.CompletedTask;
    }

    public Task DeleteSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        _sections.TryRemove(section.SectionName, out _);
        return Task.CompletedTask;
    }

    public Task ClearAllStateAsync(CancellationToken cancellationToken = default)
    {
        _sections.Clear();
        return Task.CompletedTask;
    }
}
