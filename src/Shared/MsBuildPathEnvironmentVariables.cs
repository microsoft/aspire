// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

/// <summary>
/// Names the MSBuild SDK path variables that Aspire-managed builds don't inherit from the AppHost process, and decides
/// when that applies.
/// </summary>
internal static class MsBuildPathEnvironmentVariables
{
    // The .NET CLI exports these MSBuild paths to processes it starts, such as AppHosts launched by `dotnet run`
    // and test hosts launched by `dotnet test`. A child `dotnet` keeps inherited values even when it resolves a
    // different SDK (for example, when its working directory has no global.json), mixing that SDK's MSBuild with
    // another SDK's targets. Multithreaded (-mt) builds then launch .NET task hosts from the other SDK, which fail
    // with MSB4216. Without them, each child `dotnet` derives both paths from the SDK it actually runs.
    // https://github.com/dotnet/sdk/blob/07ad70c4daf063dbf07c55eb3642ae30364fbaff/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L334-L365
    public static IReadOnlyList<string> Names { get; } = ["MSBuildSDKsPath", "MSBuildExtensionsPath"];

    /// <summary>
    /// The capability an IDE advertises in <c>DEBUG_SESSION_INFO</c> when it removes the variables listed in a launch
    /// configuration's <c>build_environment_suppress</c> field before it starts <c>dotnet</c> for that resource.
    /// </summary>
    public const string SuppressCapability = "build-environment-suppress.v1";

    // The .NET CLI reads and exports exactly these names, and environment variable names are case-sensitive outside
    // Windows. Match them the way the current OS does, so a distinct variable whose name differs only in case is
    // inherited as usual. (DcpEnvironmentVariables matches its other names case-insensitively because .NET reads them
    // as configuration keys, which ignore case.)
    public static bool IsName(string name) =>
        Names.Contains(name, StringComparers.CurrentOSEnvironmentVariableName);

    /// <summary>
    /// Determines whether the processes that Aspire starts, and Aspire's own evaluation of their build output, drop
    /// these variables instead of inheriting them from the AppHost process.
    /// </summary>
    public static bool ShouldRemoveInherited(bool hasIdeSession, IReadOnlyCollection<string>? ideCapabilities) =>
        // An IDE evaluates the output of Aspire's builds with its own environment, which an AppHost that the IDE
        // launched inherits. Unless the IDE promises to suppress these variables too, keep inheriting them so the
        // builds and the IDE's evaluation of their output use the same SDK paths. This applies to IDEs that send no
        // capabilities at all (for example, Visual Studio) and to Aspire VS Code extensions that predate the capability.
        !hasIdeSession || ideCapabilities?.Contains(SuppressCapability, StringComparer.Ordinal) is true;
}
