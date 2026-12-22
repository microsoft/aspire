// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Shared;

internal static partial class MsBuildPathEnvironmentVariables
{
    /// <summary>
    /// Determines whether the processes that Aspire starts, and Aspire's own evaluation of their build output, drop
    /// these variables instead of inheriting them from the AppHost process.
    /// </summary>
    /// <param name="session">The session that launched the AppHost.</param>
    public static bool ShouldRemoveInherited(AppHostLaunchSession session) => session.Launcher switch
    {
        // Nothing but Aspire evaluates the output of Aspire's builds: no IDE launched the AppHost, or `dotnet watch`
        // did, which builds every project it launches itself, with its own environment.
        AppHostLauncherKind.None or AppHostLauncherKind.DotnetWatch => true,

        // An IDE evaluates the output of Aspire's builds with its own environment, which an AppHost that the IDE
        // launched inherits. Unless the IDE promises to suppress these variables too, keep inheriting them so the
        // builds and the IDE's evaluation of their output use the same SDK paths. This applies to IDEs that send no
        // capabilities at all (for example, Visual Studio) and to Aspire VS Code extensions that predate the capability.
        _ => session.Supports(SuppressCapability),
    };
}
