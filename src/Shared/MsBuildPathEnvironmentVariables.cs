// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

/// <summary>
/// Names the MSBuild path variables that Aspire-managed builds don't inherit from the AppHost process, and decides when
/// that applies.
/// </summary>
internal static partial class MsBuildPathEnvironmentVariables
{
    // The tools that start an AppHost export these variables for their own SDK, and a child `dotnet` keeps inherited
    // values even when it resolves a different SDK (for example, when its working directory has no global.json):
    // - The .NET CLI exports MSBuildSDKsPath and MSBuildExtensionsPath to processes it starts, such as AppHosts
    //   launched by `dotnet run` and test hosts launched by `dotnet test`. The child then mixes its SDK's MSBuild with
    //   the other SDK's targets, and multithreaded (-mt) builds launch .NET task hosts from the other SDK, which fail
    //   with MSB4216.
    //   https://github.com/dotnet/sdk/blob/07ad70c4daf063dbf07c55eb3642ae30364fbaff/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L334-L365
    // - `dotnet watch` registers its SDK with MSBuildLocator, which also sets MSBUILD_EXE_PATH for the watcher and the
    //   AppHost it runs. MSBuild reads that variable before anything else to locate itself, so the child loads the
    //   watcher's MSBuild tools and SDK resolvers instead of its own, and evaluation fails with MSB4242 when they
    //   need a newer runtime than the child's.
    //   https://github.com/dotnet/sdk/blob/e0fd7ebdbe751e8bdd43a0b5a58cd7998fe98920/src/Dotnet.Watch/dotnet-watch/Program.cs#L43
    //   https://github.com/microsoft/MSBuildLocator/blob/ff0b9004f2548ba616d4d1a0f901c842b1d7f993/src/MSBuildLocator/MSBuildLocator.cs#L329-L346
    //   https://github.com/dotnet/msbuild/blob/6fa67873a7975f48c6fc636d8a76f9f810bec5d9/src/Framework/BuildEnvironmentHelper.cs#L77-L80
    // Without them, each child `dotnet` locates MSBuild and derives its paths from the SDK it actually runs.
    public static IReadOnlyList<string> Names { get; } =
        ["MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH"];

    /// <summary>
    /// The capability an IDE advertises in <c>DEBUG_SESSION_INFO</c> when it removes the variables listed in a launch
    /// configuration's <c>build_environment_suppress</c> field before it starts <c>dotnet</c> for that resource.
    /// </summary>
    public const string SuppressCapability = "build-environment-suppress.v1";

    // The .NET CLI and MSBuild read exactly these names, and environment variable names are case-sensitive outside
    // Windows. Match them the way the current OS does, so a distinct variable whose name differs only in case is
    // inherited as usual. (DcpEnvironmentVariables matches its other names case-insensitively because .NET reads them
    // as configuration keys, which ignore case.)
    public static bool IsName(string name) =>
        Names.Contains(name, StringComparers.CurrentOSEnvironmentVariableName);

    // ShouldRemoveInherited, which decides when the variables are dropped, is in
    // MsBuildPathEnvironmentVariables.LaunchSession.cs. Only projects that read the AppHost's launch session compile it.
}
