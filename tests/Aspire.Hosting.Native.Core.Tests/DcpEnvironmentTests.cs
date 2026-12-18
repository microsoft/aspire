// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;

namespace Aspire.Hosting.Native.Core.Tests;

public class DcpEnvironmentTests
{
    [Theory]
    [InlineData("ASPNETCORE_URLS")]
    [InlineData("DOTNET_LAUNCH_PROFILE")]
    [InlineData("ASPNETCORE_ENVIRONMENT")]
    [InlineData("DOTNET_ENVIRONMENT")]
    [InlineData("ASPIRE_LOGLEVEL")]
    public void ExcludesOnlyExactHostRuntimeNamesUsingHostingComparisonRules(string name)
    {
        foreach (var excludeMsBuildPaths in new[] { false, true })
        {
            Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths));
            Assert.True(DcpEnvironmentVariables.IsExcluded(name.ToLowerInvariant(), excludeMsBuildPaths));
            Assert.False(DcpEnvironmentVariables.IsExcluded(name + "_EXTRA", excludeMsBuildPaths));
        }
    }

    [Theory]
    [InlineData("MSBuildSDKsPath")]
    [InlineData("MSBuildExtensionsPath")]
    public void ExcludesMsBuildSdkPathsOnlyWhenRequested(string name)
    {
        // The native server runs DCP executables only as processes and always requests this exclusion.
        Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name + "_EXTRA", excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));

        // Outside Windows, a name that differs only in case is a different variable, which the .NET CLI doesn't read.
        Assert.Equal(OperatingSystem.IsWindows(), DcpEnvironmentVariables.IsExcluded(name.ToUpperInvariant(), excludeMsBuildPaths: true));
    }

    [Theory]
    [InlineData("DASHBOARD__RUN__RUNID")]
    [InlineData("Dashboard__Run__RunId")]
    [InlineData("ASPIRE_DASHBOARD__RUN__RUNID")]
    [InlineData("DOTNET_DASHBOARD__RUN__RUNID")]
    [InlineData("DASHBOARD__RUN__METADATA__appHostPath")]
    [InlineData("DASHBOARD__RUN__METADATA__gitCommit")]
    [InlineData("ASPIRE_DASHBOARD__RUN__METADATA__buildId")]
    public void ExcludesInvocationSpecificDashboardRunSettings(string name)
    {
        // The AppHost passes these to its Dashboard explicitly; a nested AppHost must not inherit the parent's run identity.
        Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));
        Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("APPLICATION_SETTING")]
    [InlineData("ASPIRE_PARAMETER_PASSWORD")]
    [InlineData("ASPIRE_NATIVE_RPC_TOKEN")]
    [InlineData("ASPIRE_REMOTE_APPHOST_TOKEN")]
    [InlineData("AppHost__BrowserToken")]
    [InlineData("DASHBOARD__RUN__RUNID_EXTRA")]
    [InlineData("ASPIRE_DASHBOARD_PERSISTENCE_MODE")]
    [InlineData("ASPIRE_DASHBOARD_DATA_DIRECTORY")]
    public void PreservesAmbientEnvironmentWithinTheSameUserTrustBoundary(string name)
    {
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));
    }
}
