// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents launch profile options for an Azure Functions project added with <c>AddDotnetAzureFunction</c>.
/// </summary>
/// <remarks>
/// The launch profile selected when the Functions project is added determines its HTTP endpoint, the Core Tools
/// options passed to the Functions host, and the profile's environment variables. Select or exclude the launch
/// profile with these options. Launch profile annotations that change the selection after the resource is added
/// make the application fail when it starts. After the selected profile's <c>--port</c> or <c>--useHttps</c> options
/// change in the project's launch settings, the resource fails to start until the AppHost restarts. Multiple replicas
/// of a profile that sets the port keep the profile arguments captured when the application started instead, so they
/// ignore later changes to the profile until the AppHost restarts.
/// </remarks>
[AspireDto]
public sealed class DotnetAzureFunctionOptions
{
    /// <summary>
    /// Gets the name of the launch profile to use, or <see langword="null"/> to use the default launch profile.
    /// </summary>
    /// <remarks>
    /// The default launch profile is the one named by the <c>AppHost:DefaultLaunchProfileName</c> or
    /// <c>DOTNET_LAUNCH_PROFILE</c> configuration when the project defines it, and otherwise the first project launch
    /// profile in the project's launch settings. A named launch profile must be defined in the project's launch
    /// settings; <c>AddDotnetAzureFunction</c> throws when it isn't, including when the project has no launch settings file.
    /// </remarks>
    public string? LaunchProfileName { get; init; }

    /// <summary>
    /// Gets a value indicating whether the Functions project runs without a launch profile.
    /// </summary>
    /// <remarks>When <see langword="true"/>, <see cref="LaunchProfileName"/> is ignored.</remarks>
    public bool ExcludeLaunchProfile { get; init; }
}
