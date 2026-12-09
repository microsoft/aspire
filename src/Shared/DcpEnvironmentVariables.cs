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
        // The MSBuild SDK paths describe the AppHost's SDK rather than the SDK a child `dotnet` resolves (see
        // MsBuildPathEnvironmentVariables). This deliberately applies to every process DCP launches, not only
        // Aspire's builds: DCP cannot remove a variable for individual executables. A resource that needs explicit
        // values can still set them with WithEnvironment.
        .. MsBuildPathEnvironmentVariables.Names
    ];

    public static bool IsExcluded(string name) =>
        s_excluded.Contains(name, StringComparers.EnvironmentVariableName);
}
