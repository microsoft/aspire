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
        KnownConfigNames.AspireLogLevel,
        // The selection applies to this AppHost only; a nested AppHost started as a resource must not inherit it.
        KnownConfigNames.SliceSelection
    ];

    /// <summary>Determines whether DCP must not inherit the named AppHost environment variable.</summary>
    public static bool IsExcluded(string name, bool excludeMsBuildPaths)
    {
        if (s_excluded.Contains(name, StringComparers.EnvironmentVariableName) || KnownConfigNames.IsSliceEnvironmentVariable(name))
        {
            return true;
        }

        // Callers decide whether to drop the MSBuild SDK paths (see MsBuildPathEnvironmentVariables.ShouldRemoveInherited).
        // Dropping them applies to every process DCP launches, not only Aspire's builds, because DCP can't remove a
        // variable for individual executables. A resource can still set explicit values for its process with
        // WithEnvironment, and for its coordinated .NET build with WithBuildEnvironment or WithDotnetBuildEnvironment.
        return excludeMsBuildPaths && MsBuildPathEnvironmentVariables.IsName(name);
    }
}
