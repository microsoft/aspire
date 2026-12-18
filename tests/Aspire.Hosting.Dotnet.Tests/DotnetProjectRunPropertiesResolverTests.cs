// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Dotnet.Tests;

public class DotnetProjectRunPropertiesResolverTests(ITestOutputHelper outputHelper)
{
    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedResolutionPreservesBuildEnvironmentValuesInMsBuildOutput()
    {
        const string errorMarker = "RUN_PROPERTIES_ERROR_MARKER";

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = Path.Combine(workspace.Path, "Broken.csproj");
        File.WriteAllText(projectPath, $$"""
            <Project>
              <Target Name="ComputeRunArguments">
                <Error Text="$(BUILD_SECRET)" />
              </Target>
            </Project>
            """);
        var sink = new TestSink();
        var logger = new TestLogger(nameof(DotnetProjectRunPropertiesResolverTests), sink, enabled: true);

        await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            DotnetProjectRunPropertiesResolver.ResolveAsync(
                projectPath,
                buildConfiguration: null,
                new Dictionary<string, string>
                {
                    ["BUILD_SECRET"] = errorMarker,
                },
                removeInheritedMsBuildPaths: true,
                workspace.Path,
                new TestFileSystemService().TempDirectory,
                logger,
                TestContext.Current.CancellationToken));

        var log = Assert.Single(sink.Writes);
        Assert.Equal(LogLevel.Debug, log.LogLevel);
        Assert.Contains("Standard output:", log.Message, StringComparison.Ordinal);
        Assert.Contains(errorMarker, log.Message, StringComparison.Ordinal);
        Assert.Contains("Standard error:", log.Message, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedResolutionReportsMsBuildErrorsInExceptionMessage()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = Path.Combine(workspace.Path, "Tool.csproj");
        File.WriteAllText(projectPath, """
            <Project>
              <Target Name="ComputeRunArguments">
                <Error Text="Unable to launch the required tool." />
              </Target>
            </Project>
            """);

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            DotnetProjectRunPropertiesResolver.ResolveAsync(
                projectPath,
                buildConfiguration: null,
                new Dictionary<string, string>(),
                removeInheritedMsBuildPaths: true,
                workspace.Path,
                new TestFileSystemService().TempDirectory,
                NullLogger.Instance,
                TestContext.Current.CancellationToken));

        Assert.Equal(
            $"dotnet msbuild failed with exit code 1 while resolving the run command for project '{projectPath}'.{Environment.NewLine}" +
            $"{projectPath}(3,5): error : Unable to launch the required tool.",
            exception.Message);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task SuccessfulResolutionReadsDedicatedResultWhenMsBuildEmitsDiagnostics()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = Path.Combine(workspace.Path, "Warning.csproj");
        File.WriteAllText(projectPath, """
            <Project>
              <PropertyGroup>
                <RunCommand>dotnet</RunCommand>
                <RunArguments>exec app.dll</RunArguments>
                <RunWorkingDirectory>bin</RunWorkingDirectory>
                <TargetPath>$(MSBuildProjectDirectory)/bin/app.dll</TargetPath>
                <UseAppHost>false</UseAppHost>
              </PropertyGroup>
              <Target Name="ComputeRunArguments">
                <Warning Text="A build diagnostic." />
              </Target>
            </Project>
            """);

        var result = await DotnetProjectRunPropertiesResolver.ResolveAsync(
            projectPath,
            buildConfiguration: null,
            new Dictionary<string, string>(),
            removeInheritedMsBuildPaths: true,
            workspace.Path,
            new TestFileSystemService().TempDirectory,
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            new(
                "dotnet",
                "exec app.dll",
                Path.Combine(workspace.Path, "bin"),
                Path.Combine(workspace.Path, "bin", "app.dll"),
                UseAppHost: false),
            result);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public void ResolutionRemovingInheritedMsBuildPathsMatchesEvaluationWithoutThem()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = WriteMsBuildPathsProbeProject(workspace.Path);
        var (inheritedSdksPath, inheritedExtensionsPath, options) = CreateInheritedMsBuildPathsOptions(workspace.Path);

        // The child process inherits marker values, as an AppHost started by the .NET CLI inherits that CLI's SDK paths.
        RemoteExecutor.Invoke(static async (projectPath, inheritedSdksPath, inheritedExtensionsPath) =>
        {
            Assert.Equal(inheritedSdksPath, Environment.GetEnvironmentVariable("MSBuildSDKsPath"));
            Assert.Equal(inheritedExtensionsPath, Environment.GetEnvironmentVariable("MSBuildExtensionsPath"));
            var withInheritedValues = await ResolveMsBuildPathsAsync(projectPath, removeInheritedMsBuildPaths: true, new Dictionary<string, string>());

            // Without inherited values, the .NET CLI derives both paths from the SDK it runs. That is the evaluation a
            // coordinated build performs when DCP doesn't pass the variables on.
            Environment.SetEnvironmentVariable("MSBuildSDKsPath", null);
            Environment.SetEnvironmentVariable("MSBuildExtensionsPath", null);
            var withoutInheritedValues = await ResolveMsBuildPathsAsync(projectPath, removeInheritedMsBuildPaths: true, new Dictionary<string, string>());

            Assert.Equal(withoutInheritedValues, withInheritedValues);
            Assert.All(withoutInheritedValues.Split('|'), path => Assert.True(Directory.Exists(path), $"'{path}' should be a directory of the SDK that ran."));
        }, projectPath, inheritedSdksPath, inheritedExtensionsPath, options).Dispose();
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public void ResolutionKeepsInheritedMsBuildPathsWhenNotRemovingThem()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = WriteMsBuildPathsProbeProject(workspace.Path);
        var (inheritedSdksPath, inheritedExtensionsPath, options) = CreateInheritedMsBuildPathsOptions(workspace.Path);

        RemoteExecutor.Invoke(static async (projectPath, inheritedSdksPath, inheritedExtensionsPath) =>
        {
            var paths = await ResolveMsBuildPathsAsync(projectPath, removeInheritedMsBuildPaths: false, new Dictionary<string, string>());

            Assert.Equal($"{inheritedSdksPath}|{inheritedExtensionsPath}", paths);
        }, projectPath, inheritedSdksPath, inheritedExtensionsPath, options).Dispose();
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public void ResolutionAppliesExplicitMsBuildPathsInsteadOfInheritedOnes()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = WriteMsBuildPathsProbeProject(workspace.Path);
        var (_, _, options) = CreateInheritedMsBuildPathsOptions(workspace.Path);
        var explicitSdksPath = Path.Combine(workspace.Path, "explicit-sdk", "Sdks");
        var explicitExtensionsPath = Path.Combine(workspace.Path, "explicit-sdk");

        RemoteExecutor.Invoke(static async (projectPath, explicitSdksPath, explicitExtensionsPath) =>
        {
            var paths = await ResolveMsBuildPathsAsync(projectPath, removeInheritedMsBuildPaths: true, new Dictionary<string, string>
            {
                ["MSBuildSDKsPath"] = explicitSdksPath,
                ["MSBuildExtensionsPath"] = explicitExtensionsPath,
            });

            Assert.Equal($"{explicitSdksPath}|{explicitExtensionsPath}", paths);
        }, projectPath, explicitSdksPath, explicitExtensionsPath, options).Dispose();
    }

    private static string WriteMsBuildPathsProbeProject(string directory)
    {
        // RunArguments reports the MSBuild SDK path variables that `dotnet msbuild` sees as "<MSBuildSDKsPath>|<MSBuildExtensionsPath>".
        // Read the process environment rather than $(MSBuildSDKsPath): explicit build environment values also arrive as
        // global properties through the response file, which would hide whether the variables themselves were applied.
        var projectPath = Path.Combine(directory, "Probe.csproj");
        File.WriteAllText(projectPath, """
            <Project>
              <PropertyGroup>
                <RunCommand>dotnet</RunCommand>
                <RunArguments>$([System.Environment]::GetEnvironmentVariable('MSBuildSDKsPath'))|$([System.Environment]::GetEnvironmentVariable('MSBuildExtensionsPath'))</RunArguments>
                <TargetPath>$(MSBuildProjectDirectory)/bin/app.dll</TargetPath>
                <UseAppHost>false</UseAppHost>
              </PropertyGroup>
              <Target Name="ComputeRunArguments" />
            </Project>
            """);
        return projectPath;
    }

    private static (string SdksPath, string ExtensionsPath, RemoteInvokeOptions Options) CreateInheritedMsBuildPathsOptions(string directory)
    {
        var sdksPath = Path.Combine(directory, "inherited-sdk", "Sdks");
        var extensionsPath = Path.Combine(directory, "inherited-sdk");

        // Cold `dotnet msbuild` runs can approach RemoteExecutor's default one-minute timeout on slow agents.
        var options = new RemoteInvokeOptions { TimeOut = (int)TimeSpan.FromMinutes(3).TotalMilliseconds };
        options.StartInfo.Environment["MSBuildSDKsPath"] = sdksPath;
        options.StartInfo.Environment["MSBuildExtensionsPath"] = extensionsPath;
        return (sdksPath, extensionsPath, options);
    }

    private static async Task<string> ResolveMsBuildPathsAsync(
        string projectPath,
        bool removeInheritedMsBuildPaths,
        IReadOnlyDictionary<string, string> buildEnvironment)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await DotnetProjectRunPropertiesResolver.ResolveAsync(
            projectPath,
            buildConfiguration: null,
            buildEnvironment,
            removeInheritedMsBuildPaths,
            Path.GetDirectoryName(projectPath)!,
            new TestFileSystemService().TempDirectory,
            NullLogger.Instance,
            cancellation.Token);
        return result.Arguments;
    }
}
