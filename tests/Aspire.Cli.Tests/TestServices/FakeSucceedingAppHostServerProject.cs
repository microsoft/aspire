// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Configuration;
using Aspire.Cli.Projects;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// <see cref="IAppHostServerProject"/> whose <see cref="PrepareAsync"/> returns success.
/// Used with a fake codegen session (<see cref="FakeAppHostServerSession"/> via an injected
/// <see cref="IAppHostServerSessionFactory"/>) that bypasses <see cref="AppHostServerSession"/>,
/// so <see cref="RunAsync"/> is only supported when a callback is supplied.
/// </summary>
internal sealed class FakeSucceedingAppHostServerProject(string appDirectoryPath) : IAppHostServerProject, IDisposable
{
    public string AppDirectoryPath { get; } = appDirectoryPath;

    public string? RequestedChannel { get; private set; }

    public string? PackageSourceOverride { get; private set; }

    public string? PackageSourceOverridePattern { get; private set; }

    public IReadOnlyList<IntegrationReference> Integrations { get; private set; } = [];

    public Func<Task<AppHostServerRunResult>>? RunAsyncCallback { get; init; }

    public string GetInstanceIdentifier() => AppDirectoryPath;

    public Task<AppHostServerPrepareResult> PrepareAsync(
        string sdkVersion,
        IEnumerable<IntegrationReference> integrations,
        string? requestedChannel = null,
        string? packageSourceOverride = null,
        string? packageSourceOverridePattern = null,
        CancellationToken cancellationToken = default,
        bool preserveAmbientAspireMappings = false)
    {
        Integrations = integrations.ToList();
        RequestedChannel = requestedChannel;
        PackageSourceOverride = packageSourceOverride;
        PackageSourceOverridePattern = packageSourceOverridePattern;
        return Task.FromResult(new AppHostServerPrepareResult(Success: true, Output: null));
    }

    public Task<AppHostServerRunResult> RunAsync(
        int hostPid,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string[]? additionalArgs,
        bool debug,
        AppHostServerRunControl? runControl) =>
        RunAsyncCallback?.Invoke() ?? throw new NotSupportedException("Run should not be invoked when using a fake codegen session.");

    public void Dispose()
    {
    }
}
