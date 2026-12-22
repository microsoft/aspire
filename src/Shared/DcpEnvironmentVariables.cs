// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting;

namespace Aspire.Shared;

/// <summary>Defines which AppHost process environment variables must not be inherited by DCP or the processes it launches.</summary>
internal static class DcpEnvironmentVariables
{
    private static readonly string[] s_excluded =
    [
        KnownAspNetCoreConfigNames.Urls,
        "DOTNET_LAUNCH_PROFILE",
        KnownAspNetCoreConfigNames.Environment,
        KnownAspNetCoreConfigNames.DotNetEnvironment,
        KnownConfigNames.AspireLogLevel
    ];

    /// <summary>Determines whether DCP must not inherit the named AppHost environment variable.</summary>
    public static bool IsExcluded(string name, bool excludeMsBuildPaths)
    {
        if (s_excluded.Contains(name, StringComparers.EnvironmentVariableName))
        {
            return true;
        }

        // Resource-watch variables configure the AppHost's own run; resources launched by DCP must not inherit them.
        if (ResourceWatch.IsPrivateEnvironmentVariable(name))
        {
            return true;
        }

        // Callers decide whether to drop the MSBuild path variables (see MsBuildPathEnvironmentVariables.ShouldRemoveInherited).
        // Dropping them applies to every process DCP launches, not only Aspire's builds, because DCP can't remove a
        // variable for individual executables. A resource can still set explicit values for its process with
        // WithEnvironment, and for its coordinated .NET build with WithBuildEnvironment or WithDotnetBuildEnvironment.
        return excludeMsBuildPaths && MsBuildPathEnvironmentVariables.IsName(name);
    }
}
