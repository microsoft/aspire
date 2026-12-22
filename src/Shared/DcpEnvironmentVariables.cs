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

    // Invocation-specific Dashboard run settings (DashboardConfigNames.DashboardRunIdName and the
    // DashboardRunMetadataName children, such as DASHBOARD__RUN__METADATA__appHostPath). The AppHost passes
    // them to its Dashboard explicitly. If resources inherited them, a nested AppHost or testing builder
    // launched as a resource would reuse the parent's run ID and record its runs under the parent's AppHost.
    private const string DashboardRunIdName = "DASHBOARD__RUN__RUNID";
    private const string DashboardRunMetadataPrefix = "DASHBOARD__RUN__METADATA__";

    // An AppHost also reads configuration from ASPIRE_- and DOTNET_-prefixed environment variables.
    private static readonly string[] s_configurationPrefixes = ["ASPIRE_", "DOTNET_"];

    /// <summary>Determines whether DCP must not inherit the named AppHost environment variable.</summary>
    public static bool IsExcluded(string name, bool excludeMsBuildPaths)
    {
        if (s_excluded.Contains(name, StringComparers.EnvironmentVariableName) || IsDashboardRunSetting(name))
        {
            return true;
        }

        // Callers decide whether to drop the MSBuild SDK paths (see MsBuildPathEnvironmentVariables.ShouldRemoveInherited).
        // Dropping them applies to every process DCP launches, not only Aspire's builds, because DCP can't remove a
        // variable for individual executables. A resource can still set explicit values for its process with
        // WithEnvironment, and for its coordinated .NET build with WithBuildEnvironment or WithDotnetBuildEnvironment.
        return excludeMsBuildPaths && MsBuildPathEnvironmentVariables.IsName(name);
    }

    private static bool IsDashboardRunSetting(string name)
    {
        // .NET configuration keys are case-insensitive, so match names that differ only in case on every platform.
        foreach (var prefix in s_configurationPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[prefix.Length..];
                break;
            }
        }

        return name.Equals(DashboardRunIdName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(DashboardRunMetadataPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
