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
    [InlineData("MSBUILD_EXE_PATH")]
    public void ExcludesMsBuildPathVariablesOnlyWhenRequested(string name)
    {
        // The native server runs DCP executables only as processes and always requests this exclusion.
        Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name + "_EXTRA", excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));

        // Outside Windows, a name that differs only in case is a different variable, which the .NET CLI and MSBuild
        // don't read.
        Assert.Equal(OperatingSystem.IsWindows(), DcpEnvironmentVariables.IsExcluded(name.ToLowerInvariant(), excludeMsBuildPaths: true));
    }

    [Theory]
    [InlineData("ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT")]
    [InlineData("ASPIRE_RESOURCE_WATCH_SUPPRESS")]
    public void ExcludesPrivateResourceWatchVariables(string name)
    {
        foreach (var excludeMsBuildPaths in new[] { false, true })
        {
            Assert.True(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths));
            Assert.True(DcpEnvironmentVariables.IsExcluded(name.ToLowerInvariant(), excludeMsBuildPaths));
            Assert.False(DcpEnvironmentVariables.IsExcluded(name + "_EXTRA", excludeMsBuildPaths));
        }
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("APPLICATION_SETTING")]
    [InlineData("ASPIRE_PARAMETER_PASSWORD")]
    [InlineData("ASPIRE_NATIVE_RPC_TOKEN")]
    [InlineData("ASPIRE_REMOTE_APPHOST_TOKEN")]
    [InlineData("AppHost__BrowserToken")]
    public void PreservesAmbientEnvironmentWithinTheSameUserTrustBoundary(string name)
    {
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
        Assert.False(DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));
    }
}
