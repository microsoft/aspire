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
    [InlineData("ASPIRE_SLICE_SELECTION")]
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
    [InlineData("aspire__slice", true)]
    [InlineData("Aspire:Slice", true)]
    [InlineData("Aspire__Slice:0", true)]
    [InlineData("ASPIRE_Aspire:Slice__0", true)]
    [InlineData("DOTNET_Aspire__Slice", true)]
    [InlineData("Aspire__SliceOther", false)]
    [InlineData("DOTNET_Aspire__SliceOther", false)]
    public void FiltersOnlyAppHostSliceConfiguration(string name, bool excluded)
    {
        Assert.Equal(excluded, DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: true));
        Assert.Equal(excluded, DcpEnvironmentVariables.IsExcluded(name, excludeMsBuildPaths: false));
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
