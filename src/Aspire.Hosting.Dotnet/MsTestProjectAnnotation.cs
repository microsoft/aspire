// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Dotnet;

/// <summary>
/// Records the test project that an MSTest resource builds and runs with <c>dotnet run</c>, and the build selection that
/// its launch passes, so that other features can evaluate the project that the resource builds.
/// </summary>
/// <remarks>
/// The resource is an executable that runs <c>dotnet run --project &lt;ProjectPath&gt; [--configuration ...]
/// [--framework ...]</c>, outside Aspire's coordinated builds. This annotation only describes that launch; unlike
/// <see cref="IProjectMetadata"/>, it does not change how the resource is built or started.
/// </remarks>
/// <param name="projectPath">The full path of the test project.</param>
/// <param name="configuration">The configuration that the launch passes, or <see langword="null"/> when it passes none
/// and the project builds its default configuration or, with SDK 11 and later, the configuration of a
/// <c>Configuration</c> environment variable that the launch inherits.</param>
/// <param name="targetFramework">The target framework that the launch selects, or <see langword="null"/>.</param>
internal sealed class MsTestProjectAnnotation(string projectPath, string? configuration, string? targetFramework) : IResourceAnnotation
{
    /// <summary>
    /// Gets the full path of the test project.
    /// </summary>
    public string ProjectPath { get; } = projectPath;

    /// <summary>
    /// Gets the configuration that the launch passes (<c>--configuration</c>), or <see langword="null"/>.
    /// </summary>
    public string? Configuration { get; } = configuration;

    /// <summary>
    /// Gets the target framework that the launch selects (<c>--framework</c>), or <see langword="null"/>.
    /// </summary>
    public string? TargetFramework { get; } = targetFramework;
}
