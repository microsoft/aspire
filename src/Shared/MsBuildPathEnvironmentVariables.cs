// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

/// <summary>Names the MSBuild SDK path variables that Aspire-managed builds don't inherit from the AppHost process.</summary>
internal static class MsBuildPathEnvironmentVariables
{
    // The .NET CLI exports these MSBuild paths to processes it starts, such as AppHosts launched by `dotnet run`
    // and test hosts launched by `dotnet test`. A child `dotnet` keeps inherited values even when it resolves a
    // different SDK (for example, when its working directory has no global.json), mixing that SDK's MSBuild with
    // another SDK's targets. Multithreaded (-mt) builds then launch .NET task hosts from the other SDK, which fail
    // with MSB4216. Without them, each child `dotnet` derives both paths from the SDK it actually runs.
    // https://github.com/dotnet/sdk/blob/07ad70c4daf063dbf07c55eb3642ae30364fbaff/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L334-L365
    public static IReadOnlyList<string> Names { get; } = ["MSBuildSDKsPath", "MSBuildExtensionsPath"];
}
