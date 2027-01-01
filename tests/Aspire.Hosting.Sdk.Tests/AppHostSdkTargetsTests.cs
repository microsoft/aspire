// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Hosting.Tasks;
using Aspire.TestUtilities;
using Xunit;

namespace Aspire.Hosting.Sdk.Tests;

public class AppHostSdkTargetsTests(ITestOutputHelper outputHelper)
{
    private const string AspireCliVersion = "13.5.0";
    private const string HangingCommandPidEnvironmentVariable = "ASPIRE_TEST_HANG_PID_PATH";
    private const string SuppressCliRunHookEnvironmentVariable = "ASPIRE_SUPPRESS_CLI_RUN_HOOK";

    private static readonly string[] s_supportedRids =
    [
        "win-x64",
        "win-arm64",
        "linux-x64",
        "linux-arm64",
        "linux-musl-x64",
        "osx-x64",
        "osx-arm64"
    ];

    [Fact]
    public async Task AddReferenceToDashboardAndDcpIsSkippedWhenCliBundleIsDefaulted()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var packageReferences = await RunAddReferenceToDashboardAndDcpAsync(workspace, extraProjectXml: null);

        Assert.Equal(["UseSdkPickBestRid=", "RunRidToolFallback=", "Aspire.Hosting.AppHost=13.4.0"], packageReferences);
    }

    [Fact]
    public async Task AddReferenceToDashboardAndDcpIsSkippedWhenCliBundleIsEnabled()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var packageReferences = await RunAddReferenceToDashboardAndDcpAsync(workspace,
            """
              <PropertyGroup>
                <AspireUseCliBundle>true</AspireUseCliBundle>
              </PropertyGroup>
            """);

        Assert.DoesNotContain(packageReferences, static packageReference => packageReference.StartsWith("Aspire.Dashboard.Sdk.", StringComparison.Ordinal));
        Assert.DoesNotContain(packageReferences, static packageReference => packageReference.StartsWith("Aspire.Hosting.Orchestration.", StringComparison.Ordinal));
        Assert.Contains("Aspire.Hosting.AppHost=13.4.0", packageReferences);
    }

    [Fact]
    public async Task AppHostSdkEmitsObsoleteWarning()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var output = await RunWriteDashboardAndDcpTargetAsync(workspace, extraProjectXml: null);

        Assert.Contains("ASPIRE012", output);
        Assert.Contains("Aspire.AppHost.Sdk", output);
        Assert.Contains("obsolete", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AddDotnetProject", output);
    }

    [Theory]
    [InlineData("<SuppressAspireAppHostSdkObsoleteWarning>true</SuppressAspireAppHostSdkObsoleteWarning>")]
    [InlineData("<NoWarn>$(NoWarn);ASPIRE012</NoWarn>")]
    [InlineData("<NoWarn>ASPIRE001, aspire012</NoWarn>")]
    public async Task AppHostSdkObsoleteWarningCanBeSuppressed(string suppression)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var output = await RunWriteDashboardAndDcpTargetAsync(workspace,
            $$"""
              <PropertyGroup>
                {{suppression}}
              </PropertyGroup>
            """);

        Assert.DoesNotContain("ASPIRE012", output);
    }

    [Fact]
    public async Task AppHostSdkObsoleteWarningDoesNotFireWithoutUsingAspireAppHostSdkMarker()
    {
        // This repo's own test harness (tests/Shared/RepoTesting/Aspire.RepoTesting.targets) imports
        // Sdk.in.targets directly for in-repo IsAspireHost=true test projects, without going through
        // Sdk.in.props (which real Aspire.AppHost.Sdk consumers get via Sdk="Aspire.AppHost.Sdk/x.y.z").
        // ASPIRE012 must not fire in that case, or every in-repo Aspire test AppHost would get an
        // (incorrect) obsolete-SDK warning/error. Regression test for that scenario.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var output = await RunWriteDashboardAndDcpTargetAsync(workspace, extraProjectXml: null, setUsingAspireAppHostSdkMarker: false);

        Assert.DoesNotContain("ASPIRE012", output);
    }

    [Fact]
    public async Task AppHostPackageVersionIsAvailableInProjectBodyWhenSdkIsNotUsed()
    {
        // Simulates a Project Resource v2 / AddDotnetProject AppHost that uses the plain
        // Microsoft.NET.Sdk with an explicit Aspire.Hosting.AppHost PackageReference, and never
        // sets AspireHostingSDKVersion itself (that was previously only set by Aspire.AppHost.Sdk).
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(
            workspace.Path,
            aspireUseCliBundle: true,
            extraProjectXml: """
              <PropertyGroup>
                <VersionedDir>obj/aspire/$(AspireHostingSDKVersion)</VersionedDir>
              </PropertyGroup>
            """,
            includeBundlePaths: false);

        // Remove the test helper's explicit version so the project uses the package default.
        var projectXml = await File.ReadAllTextAsync(project.ProjectFile);
        projectXml = projectXml.Replace($"<AspireHostingSDKVersion>{AspireCliVersion}</AspireHostingSDKVersion>", string.Empty);
        await File.WriteAllTextAsync(project.ProjectFile, projectXml);

        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory,
            ["msbuild", "-nologo", "-getProperty:AspireHostingSDKVersion,IsAspireHost,VersionedDir"]);

        Assert.True(result.ExitCode == 0, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.Equal(AspireCliVersion, properties.GetProperty("AspireHostingSDKVersion").GetString());
        Assert.Equal("true", properties.GetProperty("IsAspireHost").GetString());
        Assert.Equal($"obj/aspire/{AspireCliVersion}", properties.GetProperty("VersionedDir").GetString());
    }

    [Fact]
    public async Task PackagePropsDisableFileBasedAppHostAot()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var propsPath = SecurityElement.Escape(Path.Combine(GetRepoRoot(),
            "src", "Aspire.Hosting.AppHost", "build", "Aspire.Hosting.AppHost.props"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "AppHost.csproj"),
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <FileBasedProgram>true</FileBasedProgram>
                <PublishAot>true</PublishAot>
              </PropertyGroup>
              <Import Project="{{propsPath}}" />
            </Project>
            """);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path,
            ["msbuild", "-nologo", "-getProperty:PublishAot,IsAspireHost"]);

        Assert.True(result.ExitCode == 0, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.Equal("false", properties.GetProperty("PublishAot").GetString());
        Assert.Equal("true", properties.GetProperty("IsAspireHost").GetString());
    }

    [Fact]
    public async Task MinimumSdkVersionErrorDoesNotFireForNonSdkAppHost()
    {
        // A plain Microsoft.NET.Sdk + Aspire.Hosting.AppHost PackageReference AppHost
        // (Project Resource v2 / AddDotnetProject) never sets AspireHostingSDKVersion via an SDK,
        // so the "requires Aspire.AppHost.Sdk >= 9.0.0" check must not apply to it.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(
            workspace.Path,
            aspireUseCliBundle: true,
            extraProjectXml: """
              <Target Name="RunPrepareForBuild" DependsOnTargets="PrepareForBuild" />
            """,
            includeBundlePaths: false);

        var projectXml = await File.ReadAllTextAsync(project.ProjectFile);
        projectXml = projectXml.Replace($"<AspireHostingSDKVersion>{AspireCliVersion}</AspireHostingSDKVersion>", string.Empty);
        await File.WriteAllTextAsync(project.ProjectFile, projectXml);

        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory, ["msbuild", "-nologo", "-restore", "-t:RunPrepareForBuild"]);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain("ASPIRE007", result.Output);
    }

    [Fact]
    public async Task MinimumSdkVersionErrorStillFiresForOldAspireAppHostSdkVersion()
    {
        // A project still using Aspire.AppHost.Sdk with a pre-9.0 version must still get the
        // clear ASPIRE007 error telling it to upgrade the Sdk reference.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(
            workspace.Path,
            aspireUseCliBundle: true,
            extraProjectXml: """
              <Target Name="RunPrepareForBuild" DependsOnTargets="PrepareForBuild" />
            """,
            includeBundlePaths: false);

        var projectXml = await File.ReadAllTextAsync(project.ProjectFile);
        projectXml = projectXml.Replace($"<AspireHostingSDKVersion>{AspireCliVersion}</AspireHostingSDKVersion>", "<AspireHostingSDKVersion>8.0.0</AspireHostingSDKVersion>");
        await File.WriteAllTextAsync(project.ProjectFile, projectXml);

        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory, ["msbuild", "-nologo", "-restore", "-t:RunPrepareForBuild"]);

        Assert.Contains("ASPIRE007", result.Output);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("13.4.0")]
    public async Task PinnedCliVersionMatchesAppHostPackageIndependentlyOfSdk(string? sdkVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var projectXml = await File.ReadAllTextAsync(project.ProjectFile);
        projectXml = projectXml.Replace(
            $"<AspireHostingSDKVersion>{AspireCliVersion}</AspireHostingSDKVersion>",
            sdkVersion is null ? string.Empty : $"<AspireHostingSDKVersion>{sdkVersion}</AspireHostingSDKVersion>");
        await File.WriteAllTextAsync(project.ProjectFile, projectXml);

        var properties = await GetTargetPropertiesAsync(
            project,
            "CollectPackageReferences",
            "AspireHostingSDKVersion,_AspireCliDnxPackageReference,IsAspireHost",
            extraArguments: ["-p:AspireCliInvocationMode=DnxPinned"],
            environment: null);

        Assert.Equal(sdkVersion ?? AspireCliVersion, properties["AspireHostingSDKVersion"]);
        Assert.Equal($"aspire.cli@{AspireCliVersion}", properties["_AspireCliDnxPackageReference"]);
        Assert.Equal("true", properties["IsAspireHost"]);
    }

    [Theory]
    [InlineData("Path", "13.6.0", "aspire.cli@13.5.0")]
    [InlineData("Dnx", "13.6.0", "aspire.cli@13.6.0")]
    [InlineData("Dnx", "13.6.0-preview.1.25001.1+sha.abc", "aspire.cli@13.6.0-preview.1.25001.1+sha.abc")]
    [InlineData("DnxPinned", "13.6.0", "aspire.cli@13.5.0")]
    public async Task DnxCliVersionOverridesPackageReferenceOnlyForDnxMode(string invocationMode, string dnxCliVersion, string expectedPackageReference)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);

        var properties = await GetTargetPropertiesAsync(
            project,
            "CollectPackageReferences",
            "AspireDnxCliVersion,_AspireCliDnxPackageReference",
            extraArguments:
            [
                $"-p:AspireCliInvocationMode={invocationMode}",
                $"-p:AspireDnxCliVersion={dnxCliVersion}"
            ],
            environment: null);

        Assert.Equal(dnxCliVersion, properties["AspireDnxCliVersion"]);
        Assert.Equal(expectedPackageReference, properties["_AspireCliDnxPackageReference"]);
    }

    [Theory]
    [InlineData("Path", "aspire.cli@13.5.0")]
    [InlineData("Dnx", "aspire.cli")]
    [InlineData("DnxPinned", "aspire.cli@13.5.0")]
    public async Task DnxCliVersionIsUnsetByDefault(string invocationMode, string expectedPackageReference)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);

        var properties = await GetTargetPropertiesAsync(
            project,
            "CollectPackageReferences",
            "AspireDnxCliVersion,_AspireCliDnxPackageReference",
            extraArguments: [$"-p:AspireCliInvocationMode={invocationMode}"],
            environment: null);

        Assert.Empty(properties["AspireDnxCliVersion"]);
        Assert.Equal(expectedPackageReference, properties["_AspireCliDnxPackageReference"]);
    }

    private static async Task<string> RunWriteDashboardAndDcpTargetAsync(TemporaryWorkspace workspace, string? extraProjectXml, bool setUsingAspireAppHostSdkMarker = true)
    {
        var repoRoot = GetRepoRoot();

        var projectDirectory = Path.Combine(workspace.Path, "AppHost");
        Directory.CreateDirectory(projectDirectory);

        var sdkTargetsPath = SecurityElement.Escape(Path.Combine(repoRoot, "src", "Aspire.AppHost.Sdk", "SDK", "Sdk.in.targets"));

        // This test imports Sdk.in.targets directly (bypassing Sdk.in.props, which is what real
        // Aspire.AppHost.Sdk consumers get via their Sdk="Aspire.AppHost.Sdk/x.y.z" attribute). Set
        // the marker Sdk.in.props would normally set, so this project is evaluated the same way a
        // genuine Aspire.AppHost.Sdk project would be - unless the test explicitly wants to simulate
        // the in-repo test-harness scenario where that marker is absent.
        var markerPropertyGroup = setUsingAspireAppHostSdkMarker
            ? """
              <PropertyGroup>
                <_UsingAspireAppHostSdk>true</_UsingAspireAppHostSdk>
              </PropertyGroup>
            """
            : string.Empty;

        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "AppHost.csproj"),
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <SkipAspireWorkloadManifest>true</SkipAspireWorkloadManifest>
                <!-- Avoid needing a real package restore for this test; the obsolete-SDK warning
                     doesn't depend on the implicit Aspire.Hosting.AppHost package reference. -->
                <SkipAddAspireDefaultReferences>true</SkipAddAspireDefaultReferences>
              </PropertyGroup>

            {{markerPropertyGroup}}

              <Import Project="{{sdkTargetsPath}}" />

            {{extraProjectXml}}

            </Project>
            """);

        var result = await RunDotNetAsync(projectDirectory, "msbuild -nologo -restore -t:Build");
        Assert.True(result.ExitCode == 0, result.Output);
        return result.Output;
    }

    [Fact]
    public async Task AddReferenceToDashboardAndDcpUsesSdkRidSelectionTask()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var packageReferences = await RunAddReferenceToDashboardAndDcpAsync(workspace,
            """
              <PropertyGroup>
                <AspireUseCliBundle>false</AspireUseCliBundle>
              </PropertyGroup>
            """);

        Assert.Contains("UseSdkPickBestRid=true", packageReferences);
        Assert.Contains("RunRidToolFallback=false", packageReferences);
        AssertDashboardAndOrchestrationReferences(packageReferences);
    }

    [Fact]
    public async Task AddReferenceToDashboardAndDcpFallsBackToRuntimeIdentifierToolForOlderSdks()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        // Force the pre-.NET 10 code path by disabling the in-proc PickBestRid task and pointing the
        // Exec call at the locally-built Aspire.RuntimeIdentifier.Tool assembly (which is normally
        // resolved out of the packed SDK's tools folder).
        var ridToolPath = GetAspireRuntimeIdentifierToolPath();

        var extraProjectXml = $"""
              <PropertyGroup>
                <AspireUseCliBundle>false</AspireUseCliBundle>
                <_AspireUseSdkPickBestRid>false</_AspireUseSdkPickBestRid>
                <AspireRidToolExecutable>{SecurityElement.Escape(ridToolPath)}</AspireRidToolExecutable>
              </PropertyGroup>
            """;

        var packageReferences = await RunAddReferenceToDashboardAndDcpAsync(workspace, extraProjectXml);

        Assert.Contains("UseSdkPickBestRid=false", packageReferences);
        Assert.Contains("RunRidToolFallback=true", packageReferences);
        AssertDashboardAndOrchestrationReferences(packageReferences);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task ComputeRunArgumentsUsesAspireCliWhenCliBundleIsEnabledOrDefaulted(bool? aspireUseCliBundle)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var environment = CreatePathEnvironment(fakeCliDirectory.FullName);
        environment["AspireUseCliBundle"] = string.Empty;

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            environment);

        Assert.Equal("Aspire", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal("13.5.0", properties["_AspireResolvedCliVersion"]);
        Assert.Equal("true", properties["_AspireCliVersionSupportsRunHook"]);
        Assert.Equal(GetExpectedAspireRunCommand(aspireCliPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedAspireRunArguments(aspireCliPath, project, "--custom foo"), properties["RunArguments"]);
        Assert.Equal(project.ProjectDirectory, properties["RunWorkingDirectory"]);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, true)]
    public async Task RepoTestingTargetsResolveHostingTasksForRunHook(bool overrideTasksAssembly, bool buildMissingTasks, bool disableTaskHostFactory, bool designTimeBuild)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sourceRepoRoot = GetRepoRoot();
        var repoRoot = Path.Combine(workspace.Path, "repo");
        var tasksAssembly = GetAspireHostingTasksAssemblyPath();
        var configurationDirectory = Directory.GetParent(tasksAssembly)!.Parent!;
        var repoTestingTargets = SecurityElement.Escape(Path.Combine(sourceRepoRoot, "tests", "Shared", "RepoTesting", "Aspire.RepoTesting.targets"));
        var artifactsPath = Path.Combine(workspace.Path, "artifacts");
        var expectedAssembly = Path.Combine(workspace.Path, "custom-tasks-output", "Aspire.Hosting.Tasks.dll");
        var overrideAssembly = Path.Combine(workspace.Path, "override", "Aspire.Hosting.Tasks.dll");
        var tasksAssemblyOverride = overrideTasksAssembly
            ? $"<_AspireTasksAssembly>{SecurityElement.Escape(overrideAssembly)}</_AspireTasksAssembly>"
            : string.Empty;
        var taskHostFactoryOverride = disableTaskHostFactory
            ? "<_AspireUseTaskHostFactory>false</_AspireUseTaskHostFactory>"
            : string.Empty;

        foreach (var target in new[]
        {
            Path.Combine("src", "Aspire.Hosting.AppHost", "build", "Aspire.Hosting.AppHost.in.targets"),
            Path.Combine("src", "Aspire.AppHost.Sdk", "SDK", "Sdk.in.targets")
        })
        {
            var destination = Path.Combine(repoRoot, target);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(sourceRepoRoot, target), destination);
        }

        var taskProject = Path.Combine(repoRoot, "src", "Aspire.Hosting.Tasks", "Aspire.Hosting.Tasks.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(taskProject)!);
        await File.WriteAllTextAsync(taskProject, $$"""
            <Project>
              <Target Name="Build" Returns="{{SecurityElement.Escape(expectedAssembly)}}">
                <Error Condition="'$(DesignTimeBuild)' == 'true' or '$(BuildingProject)' == 'false' or '$(SkipCompilerExecution)' == 'true'"
                       Text="The tasks project requires a full build." />
                <MakeDir Directories="{{SecurityElement.Escape(Path.GetDirectoryName(expectedAssembly))}}" />
                <Copy SourceFiles="{{SecurityElement.Escape(tasksAssembly)}}" DestinationFiles="{{SecurityElement.Escape(expectedAssembly)}}" />
              </Target>
            </Project>
            """);

        if (overrideTasksAssembly)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(overrideAssembly)!);
            File.Copy(tasksAssembly, overrideAssembly);
        }
        else if (!buildMissingTasks)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(expectedAssembly)!);
            File.Copy(tasksAssembly, expectedAssembly);
        }
        else
        {
            Assert.False(File.Exists(expectedAssembly));
        }

        // A later project-reference build must be able to replace the source assembly
        // after the run hook has loaded its copy.
        var checkUnlockedSource = overrideTasksAssembly ? string.Empty : $$"""
              <Target Name="VerifySourceTasksAreNotLocked" AfterTargets="_ResolveAspireCliInvocation">
                <Copy SourceFiles="{{SecurityElement.Escape(tasksAssembly)}}" DestinationFiles="{{SecurityElement.Escape(expectedAssembly)}}" Retries="0" />
              </Target>
            """;
        var projectFile = Path.Combine(workspace.Path, "AppHost.csproj");
        await File.WriteAllTextAsync(projectFile, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <IsAspireHost>true</IsAspireHost>
                <RepoRoot>{{SecurityElement.Escape(Path.TrimEndingDirectorySeparator(repoRoot) + Path.DirectorySeparatorChar)}}</RepoRoot>
                <ArtifactsBinDir>{{SecurityElement.Escape(Path.TrimEndingDirectorySeparator(artifactsPath) + Path.DirectorySeparatorChar)}}</ArtifactsBinDir>
                <Configuration>{{configurationDirectory.Name}}</Configuration>
                <AspireUseCliBundle>true</AspireUseCliBundle>
                <SkipAddAspireDefaultReferences>true</SkipAddAspireDefaultReferences>
                {{tasksAssemblyOverride}}
                {{taskHostFactoryOverride}}
              </PropertyGroup>
              <Import Project="{{repoTestingTargets}}" />
              {{checkUnlockedSource}}
            </Project>
            """);

        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var environment = CreatePathEnvironment(fakeCliDirectory.FullName);
        environment["AspireCliPath"] = string.Empty;
        environment["_AspireTasksAssembly"] = string.Empty;
        environment["_AspireUseTaskHostFactory"] = string.Empty;
        environment["ASPIRE_SUPPRESS_CLI_RUN_HOOK"] = string.Empty;

        var project = new RunHookProject(workspace.Path, projectFile);
        var properties = await GetTargetPropertiesAsync(
            project,
            "ComputeRunArguments",
            "RunCommand,RunArguments,_AspireResolvedCliInvocationMode,_AspireTasksAssembly,_AspireUseTaskHostFactory",
            extraArguments: designTimeBuild ? ["-p:DesignTimeBuild=true", "-p:BuildingProject=false", "-p:SkipCompilerExecution=true"] : null,
            environment: environment);

        if (overrideTasksAssembly)
        {
            Assert.Equal(overrideAssembly, properties["_AspireTasksAssembly"]);
            Assert.False(File.Exists(expectedAssembly));
        }
        else
        {
            Assert.True(File.Exists(expectedAssembly));
            Assert.True(File.Exists(Path.GetFullPath(properties["_AspireTasksAssembly"], workspace.Path)));
        }
        Assert.Equal(disableTaskHostFactory ? "false" : "true", properties["_AspireUseTaskHostFactory"]);
        Assert.Equal("Aspire", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(GetExpectedAspireRunCommand(aspireCliPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedAspireRunArguments(aspireCliPath, project), properties["RunArguments"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DnxPinned")]
    [InlineData("dNxPiNnEd")]
    public async Task ComputeRunArgumentsUsesPinnedDnxAspireCliWhenSelected(string? invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        if (invocationMode is not null)
        {
            await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        }

        var extraProjectXml = invocationMode is null
            ? null
            : $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """;
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, extraProjectXml);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
            });

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal("13.5.0", properties["_AspireResolvedCliVersion"]);
        Assert.Equal("true", properties["_AspireCliVersionSupportsRunHook"]);
        Assert.Equal(GetExpectedDnxRunCommand(dnxPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedDnxRunArguments(dnxPath, project, "--custom foo"), properties["RunArguments"]);
        Assert.Contains($"aspire.cli@{AspireCliVersion}", properties["_AspireCliVersionCommand"]);
        Assert.Equal(project.ProjectDirectory, properties["RunWorkingDirectory"]);
    }

    [Theory]
    [InlineData("Dnx")]
    [InlineData("dNx")]
    public async Task ComputeRunArgumentsUsesManifestAwareDnxAspireCliWhenSelected(string invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal("13.5.0", properties["_AspireResolvedCliVersion"]);
        Assert.Equal("true", properties["_AspireCliVersionSupportsRunHook"]);
        Assert.Equal(GetExpectedDnxRunCommand(dnxPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedDnxRunArguments(dnxPath, project, "--custom foo", pinned: false), properties["RunArguments"]);
        Assert.Contains("--yes aspire.cli -- --version", properties["_AspireCliVersionCommand"]);
        Assert.Equal(project.ProjectDirectory, properties["RunWorkingDirectory"]);
    }

    [Theory]
    [InlineData("Path", "aspire.cli@13.5.0")]
    [InlineData("Dnx", "aspire.cli@13.6.0")]
    [InlineData("DnxPinned", "aspire.cli@13.5.0")]
    public async Task ComputeRunArgumentsUsesConfiguredDnxCliVersionOnlyForDnxMode(string invocationMode, string expectedPackageReference)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeDnxAsync(fakeCliDirectory.FullName, additionalPackageReference: "aspire.cli@13.6.0");
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [
                $"-p:AspireCliInvocationMode={invocationMode}",
                "-p:AspireDnxCliVersion=13.6.0",
                "-p:RunArguments=--custom foo"
            ],
            new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
            });

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Contains($"--yes {expectedPackageReference} -- --version", properties["_AspireCliVersionCommand"]);
        Assert.Contains($"--yes {expectedPackageReference} -- run", properties["RunArguments"]);
        Assert.Equal(project.ProjectDirectory, properties["RunWorkingDirectory"]);
    }

    [Theory]
    [InlineData("Dnx")]
    [InlineData("DnxPinned")]
    public async Task ComputeRunArgumentsFailsWhenDnxModeIsConfiguredAndDnxIsMissing(string invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var emptyPathDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "empty-path"));
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """);

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:ComputeRunArguments", project.ProjectFile],
            CreatePathEnvironment(emptyPathDirectory.FullName, includeCurrentPath: false));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ASPIRE011", result.Output);
        Assert.Contains($"AspireCliInvocationMode={invocationMode}", result.Output);
        Assert.Contains("dnx command could not be found on PATH", result.Output);
        Assert.Contains("Install or use the .NET SDK 10.0 or later", result.Output);
    }

    [Theory]
    [InlineData("13.6.0 --add-source https://example.invalid")]
    [InlineData("latest")]
    [InlineData("13.6.0\"")]
    public async Task ComputeRunArgumentsFailsWhenDnxCliVersionIsInvalid(string dnxCliVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>Dnx</AspireCliInvocationMode>
                <AspireDnxCliVersion>{{SecurityElement.Escape(dnxCliVersion)}}</AspireDnxCliVersion>
              </PropertyGroup>
            """);

        var result = await RunComputeRunArgumentsAsync(project, CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("error ASPIRE016", result.Output);
        Assert.Contains("which is not a valid NuGet package version", result.Output);
    }

    [Theory]
    [InlineData("DefinitelyInvalid")]
    [InlineData("DnxPinnedd")]
    public async Task ComputeRunArgumentsWarnsAndUsesPathModeWhenInvocationModeIsUnsupported(string invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """);

        var result = await RunComputeRunArgumentsAsync(project, CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("warning ASPIRE014", result.Output);
        Assert.Contains($"AspireCliInvocationMode={invocationMode}, which is not a supported value", result.Output);
        Assert.Contains("Supported values are Path, Dnx, and DnxPinned", result.Output);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            environment: CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.Equal("Aspire", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(GetExpectedAspireRunCommand(aspireCliPath), properties["RunCommand"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Path")]
    [InlineData("pAtH")]
    [InlineData("Dnx")]
    [InlineData("DnxPinned")]
    public async Task ComputeRunArgumentsDoesNotWarnWhenInvocationModeIsSupported(string? invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var extraProjectXml = invocationMode is null
            ? null
            : $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """;
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, extraProjectXml);

        var result = await RunComputeRunArgumentsAsync(project, CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain("ASPIRE014", result.Output);
    }

    [Fact]
    public async Task UnsupportedInvocationModeWarningCanBeSuppressed()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            """
              <PropertyGroup>
                <AspireCliInvocationMode>DefinitelyInvalid</AspireCliInvocationMode>
                <NoWarn>$(NoWarn);ASPIRE014</NoWarn>
              </PropertyGroup>
            """);

        var result = await RunComputeRunArgumentsAsync(project, CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain("ASPIRE014", result.Output);
    }

    [Fact]
    public async Task ComputeRunArgumentsSkipsNonExecutableDnxOnUnix()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix execute permissions are not used on Windows.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var nonExecutableDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "non-executable"));
        var nonExecutableDnxPath = Path.Combine(nonExecutableDirectory.FullName, "dnx");
        await File.WriteAllTextAsync(nonExecutableDnxPath, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(nonExecutableDnxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var executableDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "executable"));
        var executableDnxPath = await CreateFakeDnxAsync(executableDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var path = $"{nonExecutableDirectory.FullName}{Path.PathSeparator}{CreatePathWithoutAspire(executableDirectory.FullName)}";

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            environment: new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = path
            });

        Assert.Equal(executableDnxPath, properties["_AspireResolvedDnxPath"]);
    }

    [Fact]
    public async Task ComputeRunArgumentsNormalizesRelativePathEntries()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        const string RelativeCliDirectory = "relative-cli";
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(project.ProjectDirectory, RelativeCliDirectory));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            environment: new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = CreatePathWithoutDnx(RelativeCliDirectory)
            });

        Assert.Equal(aspireCliPath, properties["_AspireResolvedCliPath"]);
        Assert.True(Path.IsPathFullyQualified(properties["_AspireResolvedCliPath"]));
    }

    [Fact]
    public async Task ComputeRunArgumentsFailsWhenDnxVersionProbeFails()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeDnxThatFailsVersionAsync(fakeCliDirectory.FullName);

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:ComputeRunArguments", project.ProjectFile],
            new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"DNX could not restore or run aspire.cli@{AspireCliVersion}", result.Output);
        Assert.Contains("package sources, authentication, or connectivity", result.Output);
    }

    [Fact]
    public async Task ComputeRunArgumentsUsesConfiguredAspireCliPathWhenCliBundleIsEnabled()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(project, [$"-p:AspireCliPath={aspireCliPath}"]);

        AssertUsesExplicitAspireCli(properties, project, aspireCliPath);
    }

    [Theory]
    [InlineData(".cmd")]
    [InlineData(".BAT")]
    public async Task ComputeRunArgumentsWrapsConfiguredAspireCommandShimOnWindows(string extension)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake cli !& (shim)^,;=+[]{}~@"));
        var aspireCliPath = await CreateFakeAspireCommandShimAsync(fakeCliDirectory.FullName, extension);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:OS=Windows_NT", "-p:RunArguments=--custom foo"],
            new Dictionary<string, string> { ["AspireCliPath"] = aspireCliPath });

        Assert.Equal("cmd", properties["RunCommand"]);
        Assert.Equal(GetExpectedWindowsCommandShimRunArguments(project, aspireCliPath, "--custom foo"), properties["RunArguments"]);
    }

    [Theory]
    [InlineData("Dnx")]
    [InlineData("DnxPinned")]
    public async Task ComputeRunArgumentsUsesConfiguredAspireCliPathWhenDnxModeIsConfigured(string invocationMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var emptyPathDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "empty-path"));
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={aspireCliPath}"],
            new Dictionary<string, string>
            {
                [GetPathEnvironmentVariableName()] = CreatePathWithoutDnx(emptyPathDirectory.FullName)
            });

        AssertUsesExplicitAspireCli(properties, project, aspireCliPath);
    }

    [Theory]
    [InlineData("Dnx")]
    [InlineData("DnxPinned")]
    [InlineData("dNxPiNnEd")]
    public async Task ComputeRunArgumentsWarnsWhenAmbientAspireCliPathOverridesDnxMode(string invocationMode)
    {
        // Regression test for https://github.com/microsoft/aspire/issues/19713: tooling such as the
        // VS Code extension can set AspireCliPath in the environment, which silently overrode an
        // explicitly configured DNX invocation mode.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
              </PropertyGroup>
            """);

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:ComputeRunArguments", "-getProperty:_AspireResolvedCliInvocationMode,RunCommand,RunArguments", project.ProjectFile],
            new Dictionary<string, string>
            {
                ["AspireCliPath"] = aspireCliPath,
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
            });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("warning ASPIRE015", result.Output);
        Assert.Contains($"AspireCliInvocationMode={invocationMode} is ignored because AspireCliPath is set to '{aspireCliPath}'", result.Output);

        // AspireCliPath remains authoritative; the warning only makes the override visible.
        var jsonStart = result.StandardOutput.IndexOf('{');
        var jsonEnd = result.StandardOutput.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput[jsonStart..(jsonEnd + 1)]);
        var properties = document.RootElement.GetProperty("Properties")
            .EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString() ?? string.Empty);
        Assert.Equal("Aspire", properties["_AspireResolvedCliInvocationMode"]);
        AssertUsesExplicitAspireCli(properties, project, aspireCliPath);
    }

    [Theory]
    [InlineData("Path", null)]
    [InlineData("DnxPinned", "ASPIRE015")]
    public async Task ComputeRunArgumentsDoesNotWarnWhenAspireCliPathDoesNotOverrideDnxMode(string invocationMode, string? noWarn)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>{{invocationMode}}</AspireCliInvocationMode>
                <NoWarn>$(NoWarn);{{noWarn}}</NoWarn>
              </PropertyGroup>
            """);

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:ComputeRunArguments", project.ProjectFile],
            new Dictionary<string, string>
            {
                ["AspireCliPath"] = aspireCliPath,
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
            });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.DoesNotContain("ASPIRE015", result.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task ComputeRunArgumentsUsesFileBasedAppHostPathWhenCliBundleIsEnabledOrDefaulted(bool? aspireUseCliBundle)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var appHostDirectory = Path.Combine(workspace.Path, "FileApp");
        Directory.CreateDirectory(appHostDirectory);
        var appHostFile = Path.Combine(appHostDirectory, "apphost.cs");
        await File.WriteAllTextAsync(appHostFile, """
            var builder = DistributedApplication.CreateBuilder(args);
            builder.Build().Run();
            """);

        var extraProjectXml = $$"""
              <PropertyGroup>
                <FileBasedProgram>true</FileBasedProgram>
              </PropertyGroup>

              <ItemGroup>
                <RuntimeHostConfigurationOption Include="EntryPointFileDirectoryPath">
                  <Value>{{SecurityElement.Escape(appHostDirectory)}}</Value>
                </RuntimeHostConfigurationOption>
                <RuntimeHostConfigurationOption Include="EntryPointFilePath">
                  <Value>{{SecurityElement.Escape(appHostFile)}}</Value>
                </RuntimeHostConfigurationOption>
              </ItemGroup>
            """;
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle, extraProjectXml: extraProjectXml);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var environment = CreatePathEnvironment(fakeCliDirectory.FullName);
        environment["AspireUseCliBundle"] = string.Empty;

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            environment);

        Assert.Equal(GetExpectedAspireRunCommand(aspireCliPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedAspireRunArguments(aspireCliPath, appHostFile, "--custom foo"), properties["RunArguments"]);
        Assert.Equal(appHostDirectory, properties["RunWorkingDirectory"]);
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliBundleIsDisabled()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: false);

        var properties = await GetComputeRunArgumentsPropertiesAsync(project);

        AssertUsesDotNetRun(properties, project);
    }

    [Theory]
    [InlineData("C#", false, null, "error ASPIRE013")]
    [InlineData("C#", false, "ASPIRE010", "error ASPIRE013")]
    [InlineData("C#", false, "ASPIRE013", "error ASPIRE013")]
    [InlineData("C#", true, null, null)]
    [InlineData("F#", false, null, "warning ASPIRE010")]
    [InlineData("F#", false, "ASPIRE010", null)]
    [InlineData("F#", false, "ASPIRE013", "warning ASPIRE010")]
    [InlineData("F#", true, null, null)]
    public async Task CliBundleDiagnosticsRespectLanguageAndWarningSuppression(string language, bool aspireUseCliBundle, string? noWarn, string? expectedDiagnostic)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle);
        var arguments = new List<string> { "msbuild", "-nologo", "-restore", "-t:PrepareForBuild", $"-p:Language={language}" };
        if (noWarn is not null)
        {
            arguments.Add($"-p:NoWarn={noWarn}");
        }
        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory, [.. arguments]);

        Assert.Equal(expectedDiagnostic is "error ASPIRE013" ? 1 : 0, result.ExitCode);
        // MSBuild emits lines such as "AppHost.targets(166,5): warning ASPIRE010: ... [AppHost.csproj]".
        // Check every Aspire diagnostic so required-bundle errors do not also emit the optional warning.
        string[] expectedDiagnostics = expectedDiagnostic is null ? [] : [expectedDiagnostic];
        Assert.Equal(expectedDiagnostics, Regex.Matches(result.Output, @"\b(?:warning|error) ASPIRE\d+:").Select(match => match.Value.TrimEnd(':')));

        if (expectedDiagnostic is "warning ASPIRE010")
        {
            Assert.Contains("AppHost is configured with AspireUseCliBundle=false. Some Aspire features require the Aspire CLI bundle. Set AspireUseCliBundle=true to enable those features, or suppress ASPIRE010 to continue without the bundle. See https://aka.ms/aspire/diagnostics/aspire010 for more information.", result.Output);
        }
        else if (expectedDiagnostic is "error ASPIRE013")
        {
            Assert.Contains("AppHost requires the Aspire CLI bundle. Remove AspireUseCliBundle or set it to true, and install the matching Aspire CLI from https://get.aspire.dev. ASPIRE013 cannot be suppressed to disable the bundle. See https://aka.ms/aspire/diagnostics/aspire013 for more information.", result.Output);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CSharpAppHostRespectsInheritedDisabledCliBundle(bool useEnvironmentVariable)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        if (!useEnvironmentVariable)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Directory.Build.props"), """
                <Project>
                  <PropertyGroup>
                    <AspireUseCliBundle>false</AspireUseCliBundle>
                  </PropertyGroup>
                </Project>
                """);
        }

        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: null);
        var environment = new Dictionary<string, string>
        {
            ["AspireUseCliBundle"] = useEnvironmentVariable ? "false" : string.Empty
        };
        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:PrepareForBuild"],
            environment);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["error ASPIRE013"], Regex.Matches(result.Output, @"\b(?:warning|error) ASPIRE\d+:").Select(match => match.Value.TrimEnd(':')));
    }

    [Theory]
    [InlineData(".fsproj", "F#", null)]
    [InlineData(".fsproj", "F#", "ASPIRE010")]
    [InlineData(".fsproj", "F#", "ASPIRE013")]
    [InlineData(".vbproj", "VB", null)]
    [InlineData(".vbproj", "VB", "ASPIRE010")]
    [InlineData(".vbproj", "VB", "ASPIRE013")]
    public async Task NonCSharpAppHostsDefaultToDisabledCliBundle(string projectExtension, string expectedLanguage, string? noWarn)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: null, projectExtension: projectExtension);
        var arguments = new List<string>
        {
            "msbuild",
            "-nologo",
            "-restore",
            "-t:PrepareForBuild",
            "-getProperty:Language,AspireUseCliBundle",
            project.ProjectFile
        };
        if (noWarn is not null)
        {
            arguments.Add($"-p:NoWarn={noWarn}");
        }

        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory, [.. arguments]);

        Assert.True(result.ExitCode == 0, result.Output);
        var jsonStart = result.StandardOutput.IndexOf('{');
        var jsonEnd = result.StandardOutput.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput[jsonStart..(jsonEnd + 1)]);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.Equal(expectedLanguage, properties.GetProperty("Language").GetString());
        Assert.Equal("false", properties.GetProperty("AspireUseCliBundle").GetString());

        // MSBuild prefixes warnings before the property JSON, for example "warning ASPIRE010: ... [AppHost.fsproj]".
        string[] expectedDiagnostics = noWarn is "ASPIRE010" ? [] : ["warning ASPIRE010"];
        Assert.Equal(expectedDiagnostics, Regex.Matches(result.Output, @"\b(?:warning|error) ASPIRE\d+:").Select(match => match.Value.TrimEnd(':')));
    }

    [Theory]
    [InlineData(SuppressCliRunHookEnvironmentVariable, "true")]
    [InlineData(SuppressCliRunHookEnvironmentVariable, "1")]
    [InlineData("_AspireSuppressCliRunHook", "true")]
    [InlineData("_AspireSuppressCliRunHook", "1")]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenHookIsSuppressed(string suppressionPropertyName, string suppressionValue)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);

        Dictionary<string, string>? environment = suppressionPropertyName == SuppressCliRunHookEnvironmentVariable
            ? new Dictionary<string, string> { [SuppressCliRunHookEnvironmentVariable] = suppressionValue }
            : null;
        var extraArguments = suppressionPropertyName == "_AspireSuppressCliRunHook"
            ? new[] { $"-p:_AspireSuppressCliRunHook={suppressionValue}" }
            : [];

        var properties = await GetComputeRunArgumentsPropertiesAsync(project, extraArguments, environment);

        AssertUsesDotNetRun(properties, project);
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliForMtpTestApplications()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(
            workspace.Path,
            aspireUseCliBundle: true,
            extraProjectXml: """
              <PropertyGroup>
                <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
              </PropertyGroup>
            """);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var aspireCliPath = await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={aspireCliPath}", "-p:_AspireSuppressCliRunHook=false", $"-p:{SuppressCliRunHookEnvironmentVariable}=false"]);

        AssertUsesDotNetRun(properties, project);
    }

    [Fact]
    public async Task DotNetRunUsesAspireCliWhenCliBundleIsEnabled()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "selected cli"));
        var captureFile = Path.Combine(workspace.Path, "aspire-args.txt");
        await CreateFakeAspireCliAsync(fakeCliDirectory.FullName);
        var shadowCaptureFile = await CreateFailingWorkingDirectoryShadowAsync(project.ProjectDirectory, "aspire");

        var pathEnvironmentVariable = GetPathEnvironmentVariableName();
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_TEST_CAPTURE_PATH"] = captureFile,
            [pathEnvironmentVariable] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
        };

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["run", "--project", project.ProjectFile, "--", "--custom", "foo"],
            environment);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            [
                "run",
                "--project",
                project.ProjectFile,
                "--no-build",
                "--",
                "--custom",
                "foo"
            ],
            await File.ReadAllLinesAsync(captureFile));
        Assert.False(File.Exists(shadowCaptureFile), "The working-directory Aspire shim was invoked instead of the resolved PATH command.");
    }

    [Fact]
    public async Task DotNetRunUsesDnxAspireCliWhenAspireCliIsUnavailable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "selected cli"));
        var captureFile = Path.Combine(workspace.Path, "dnx-args.txt");
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var shadowCaptureFile = await CreateFailingWorkingDirectoryShadowAsync(project.ProjectDirectory, "dnx");

        var pathEnvironmentVariable = GetPathEnvironmentVariableName();
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_TEST_CAPTURE_PATH"] = captureFile,
            [pathEnvironmentVariable] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
        };

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["run", "--project", project.ProjectFile, "--", "--custom", "https://host/?a=1&b=2", "%ASPIRE_TEST_LITERAL%"],
            environment);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            [
                "--yes",
                $"aspire.cli@{AspireCliVersion}",
                "--",
                "run",
                "--project",
                project.ProjectFile,
                "--no-build",
                "--",
                "--custom",
                "https://host/?a=1&b=2",
                "%ASPIRE_TEST_LITERAL%"
            ],
            await File.ReadAllLinesAsync(captureFile));
        Assert.False(File.Exists(shadowCaptureFile), "The working-directory DNX shim was invoked instead of the resolved PATH command.");
    }

    [Fact]
    public async Task DotNetRunUsesNativeAspireCliWithoutCmdArgumentReparsingOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This test validates native Windows executable argument forwarding.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "native aspire"));
        var captureFile = Path.Combine(workspace.Path, "aspire-native-args.txt");
        CreateFakeNativeAspireCli(fakeCliDirectory.FullName);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_TEST_CAPTURE_PATH"] = captureFile,
            ["ASPIRE_TEST_LITERAL"] = "expanded",
            [GetPathEnvironmentVariableName()] = CreatePathWithoutDnx(fakeCliDirectory.FullName)
        };

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["run", "--project", project.ProjectFile, "--", "--custom", "https://host/?a=1&b=2", "%ASPIRE_TEST_LITERAL%"],
            environment);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            [
                "run",
                "--project",
                project.ProjectFile,
                "--no-build",
                "--",
                "--custom",
                "https://host/?a=1&b=2",
                "%ASPIRE_TEST_LITERAL%"
            ],
            await File.ReadAllLinesAsync(captureFile));
    }

    [Fact]
    public async Task DotNetRunUsesConfiguredAspireCommandShimWhenCliBundleIsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This test validates native cmd.exe command-shim execution.");
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake cli !& (shim)^,;=+[]{}~@"));
        var captureFile = Path.Combine(workspace.Path, "aspire-args.txt");
        var aspireCliPath = await CreateFakeAspireCommandShimAsync(fakeCliDirectory.FullName);

        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_TEST_CAPTURE_PATH"] = captureFile,
            ["AspireCliPath"] = aspireCliPath
        };

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["run", "--project", project.ProjectFile, "--", "--custom", "value with spaces"],
            environment);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            [
                "run",
                "--project",
                project.ProjectFile,
                "--no-build",
                "--",
                "--custom",
                "value with spaces"
            ],
            await File.ReadAllLinesAsync(captureFile));
    }

    [Theory]
    [InlineData("13.4.0")]
    [InlineData("13.4.1")]
    [InlineData("13.4.5")]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliVersionIsBelowMinimum(string cliVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliWithVersionAsync(fakeCliDirectory.FullName, cliVersion);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesDotNetRun(properties, project, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsFallsBackToDnxWhenPathAspireCliVersionIsBelowMinimum()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeAspireCliWithVersionAsync(fakeCliDirectory.FullName, "13.4.5");
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var environment = new Dictionary<string, string>
        {
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
        };
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        environment["ASPIRE_HOME"] = aspireHome;

        var buildResult = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["build", "-nologo", project.ProjectFile],
            environment);
        Assert.True(buildResult.ExitCode == 0, buildResult.Output);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            environment);

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal("13.5.0", properties["_AspireResolvedCliVersion"]);
        Assert.Equal("true", properties["_AspireCliVersionSupportsRunHook"]);
        Assert.Equal(GetExpectedDnxRunCommand(dnxPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedDnxRunArguments(dnxPath, project, "--custom foo"), properties["RunArguments"]);
        AssertCliBundleExists(aspireHome, buildResult.Output);
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsUsesDnxBundleWhenDnxModeIsSelected()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var staleCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "stale-cli"));
        await CreateFakeAspireCliWithVersionAsync(staleCliDirectory.FullName, AspireCliVersion);
        var staleBundle = CreateFakeCliBundle(staleCliDirectory.FullName);
        var dnxDirectoryName = OperatingSystem.IsWindows()
            ? "dnx"
            : "dnx $HOME `aspire-test-command`";
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, dnxDirectoryName));
        await CreateFakeDnxAsync(dnxDirectory.FullName);
        var aspireHomeDirectoryName = OperatingSystem.IsWindows()
            ? "aspire-home"
            : "aspire-home $HOME `aspire-test-command`";
        var aspireHome = Path.Combine(workspace.Path, aspireHomeDirectoryName);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            """
              <PropertyGroup>
                <AspireCliInvocationMode>Dnx</AspireCliInvocationMode>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(staleCliDirectory.FullName, dnxDirectory.FullName)
        };

        // Explicit Dnx mode can use an unversioned package reference so a tool manifest can select
        // the CLI version. Force that shape here because the fake setup must support both forms.
        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(
            project,
            environment,
            ["-p:_AspireCliDnxPackageReference=aspire.cli"]);
        var dnxBundle = GetFakeCliBundlePaths(aspireHome);

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(dnxBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(dnxBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(dnxBundle.DashboardPath, properties["AspireDashboardPath"]);
        Assert.NotEqual(staleBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        AssertCliBundleExists(aspireHome, JsonSerializer.Serialize(properties));
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsUsesPinnedDnxBundleInsteadOfSharedAspireHomeBundle()
    {
        // https://github.com/microsoft/aspire/issues/21463: a complete layout in the shared Aspire home can
        // belong to a different global CLI (and DCP) version than the CLI package pinned to this AppHost.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "dnx"));
        await CreateFakeDnxAsync(dnxDirectory.FullName);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var sharedBundle = CreateFakeCliBundle(aspireHome);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            """
              <PropertyGroup>
                <AspireCliInvocationMode>DnxPinned</AspireCliInvocationMode>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(dnxDirectory.FullName)
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);
        var pinnedLayoutDirectory = GetPinnedDnxLayoutDirectory(aspireHome);
        var pinnedBundle = GetFakeCliBundlePaths(pinnedLayoutDirectory);

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(pinnedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(pinnedBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(pinnedBundle.DashboardPath, properties["AspireDashboardPath"]);
        Assert.NotEqual(sharedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        AssertCliBundleExists(pinnedLayoutDirectory, JsonSerializer.Serialize(properties));
        AssertCliBundleExists(aspireHome, JsonSerializer.Serialize(properties));
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsUsesExactVersionDnxBundleWhenDnxCliVersionIsConfigured()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "dnx"));
        await CreateFakeDnxAsync(dnxDirectory.FullName, additionalPackageReference: "aspire.cli@13.6.0");
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var sharedBundle = CreateFakeCliBundle(aspireHome);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            """
              <PropertyGroup>
                <AspireCliInvocationMode>Dnx</AspireCliInvocationMode>
                <AspireDnxCliVersion>13.6.0</AspireDnxCliVersion>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(dnxDirectory.FullName)
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);
        var pinnedLayoutDirectory = GetPinnedDnxLayoutDirectory(aspireHome, "13.6.0");
        var pinnedBundle = GetFakeCliBundlePaths(pinnedLayoutDirectory);

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(pinnedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.NotEqual(sharedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        AssertCliBundleExists(pinnedLayoutDirectory, JsonSerializer.Serialize(properties));
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsReusesExistingPinnedDnxBundle()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "dnx"));
        await CreateFakeDnxWithSetupExitCodeAsync(dnxDirectory.FullName, 42);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        CreateFakeCliBundle(aspireHome);
        var pinnedBundle = CreateFakeCliBundle(GetPinnedDnxLayoutDirectory(aspireHome));
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            """
              <PropertyGroup>
                <AspireCliInvocationMode>DnxPinned</AspireCliInvocationMode>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(dnxDirectory.FullName)
        };

        // The fake DNX fails setup, so success proves the existing pinned layout was used without setup.
        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);

        Assert.Equal(pinnedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(pinnedBundle.DashboardPath, properties["AspireDashboardPath"]);
    }

    [Theory]
    [InlineData("13.6.4")]
    [InlineData("13.6.4-preview.1+abc")]
    public async Task ResolveAspireCliBundlePathsUsesAppHostPackageVersionForPinnedDnxBundle(string appHostPackageVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "dnx"));
        await CreateFakeDnxAsync(dnxDirectory.FullName, appHostPackageVersion);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var setupArgumentsPath = Path.Combine(workspace.Path, "setup-arguments.txt");
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $$"""
              <PropertyGroup>
                <AspireCliInvocationMode>DnxPinned</AspireCliInvocationMode>
                <_AspireAppHostPackageVersion>{{appHostPackageVersion}}</_AspireAppHostPackageVersion>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            ["ASPIRE_TEST_CAPTURE_PATH"] = setupArgumentsPath,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(dnxDirectory.FullName)
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(
            project,
            environment,
            ["-warnaserror"],
            restore: false);
        var pinnedLayoutDirectory = GetPinnedDnxLayoutDirectory(aspireHome, appHostPackageVersion);
        var pinnedBundle = GetFakeCliBundlePaths(pinnedLayoutDirectory);
        var setupArguments = await File.ReadAllLinesAsync(setupArgumentsPath);

        Assert.Equal(["--yes", $"aspire.cli@{appHostPackageVersion}", "--", "setup", "--install-path", pinnedLayoutDirectory], setupArguments);
        Assert.Equal(pinnedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(pinnedBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(pinnedBundle.DashboardPath, properties["AspireDashboardPath"]);
        AssertCliBundleExists(pinnedLayoutDirectory, JsonSerializer.Serialize(properties));
    }

    [Theory]
    [InlineData("13.5.0", "13.5.0")]
    [InlineData("13.5.0-preview.1.25301.1+abc", "13.5.0-preview.1.25301.1+abc")]
    [InlineData("../evil", ".._evil")]
    [InlineData("..", "__")]
    public void ResolveAspireCliBundlePinnedLayoutDirectoryStaysUnderAspireHome(string version, string expectedDirectoryName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        var directory = Aspire.Shared.AspireCliBundleLayoutResolver.GetPinnedLayoutDirectory(workspace.Path, version);

        Assert.Equal(Path.Combine(workspace.Path, "dnx", "aspire.cli", expectedDirectoryName), directory);
    }

    [Theory]
    [InlineData("Dnx", false)]
    [InlineData("DnxPinned", false)]
    [InlineData("Path", false)]
    [InlineData("Path", true)]
    public async Task ResolveAspireCliBundlePathsIncludesSetupOutputInFailure(string invocationMode, bool includePathCli)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true,
            $"""
              <PropertyGroup>
                <AspireCliInvocationMode>{invocationMode}</AspireCliInvocationMode>
              </PropertyGroup>
            """,
            includeBundlePaths: false);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "cli"));
        await CreateFakeDnxWithSetupExitCodeAsync(cliDirectory.FullName, 42);
        if (includePathCli)
        {
            CreateFakeNativeAspireCli(cliDirectory.FullName);
        }

        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", project.ProjectFile, "-nologo", "-v:q", "-t:ResolveAspireCliBundlePaths", "-warnaserror"],
            new Dictionary<string, string>
            {
                ["ASPIRE_HOME"] = Path.Combine(workspace.Path, "aspire-home"),
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(cliDirectory.FullName)
            });

        Assert.NotEqual(0, result.ExitCode);
        var errorLines = result.Output.Split('\n').Where(line => line.Contains("error ASPIRE009:", StringComparison.Ordinal)).ToArray();
        Assert.Contains(errorLines, line => line.Contains("failed with exit code 42", StringComparison.Ordinal));
        Assert.Contains(errorLines, line => line.Contains("Acquiring Aspire CLI; package source: 'test-feed'.", StringComparison.Ordinal));
        Assert.Contains(errorLines, line => line.Contains("error: Unable to load 'test-feed'; response: 401 (Unauthorized).", StringComparison.Ordinal));
        Assert.Equal(includePathCli ? 2 : 1, errorLines.Count(line => line.Contains("Output from '", StringComparison.Ordinal)));

        // Pinned setup validates its layout only when ASPIRE_LAYOUT_PATH points at it, so the rerun guidance must say so.
        var layoutPathGuidance = $"with the ASPIRE_LAYOUT_PATH environment variable set to '{Path.Combine(workspace.Path, "aspire-home", "dnx", "aspire.cli")}";
        Assert.Equal(invocationMode == "DnxPinned", errorLines.Any(line => line.Contains(layoutPathGuidance, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAspireCliBundlePathsKeepsSuccessfulAndRecoveredSetupOutputQuiet(bool includeFailingPathCli)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var dnxDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "dnx"));
        await CreateFakeDnxWithSetupExitCodeAsync(dnxDirectory.FullName, 0);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "cli"));
        if (includeFailingPathCli)
        {
            CreateFakeNativeAspireCli(cliDirectory.FullName);
            await File.WriteAllTextAsync(Path.Combine(cliDirectory.FullName, "setup-exit-code"), "42");
        }

        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var result = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", project.ProjectFile, "-nologo", "-v:q", "-t:ResolveAspireCliBundlePaths", "-warnaserror"],
            new Dictionary<string, string>
            {
                ["ASPIRE_HOME"] = aspireHome,
                [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(cliDirectory.FullName, dnxDirectory.FullName)
            });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(string.Empty, result.Output.Trim());
        AssertCliBundleExists(aspireHome, result.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveAspireCliBundleResolvesStandaloneTerminalHost(bool executableExists)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        CreateFakeCliBundle(workspace.Path);
        var directory = Path.Combine(workspace.Path, "bundle", "terminalhost");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, OperatingSystem.IsWindows() ? "Aspire.TerminalHost.exe" : "Aspire.TerminalHost");
        if (executableExists)
        {
            File.WriteAllText(path, "native-host");
        }

        var task = new ResolveAspireCliBundle { AspireCliBundlePath = workspace.Path, WarnOnInvalidPaths = false };
        Assert.True(task.Execute());
        Assert.Equal(executableExists ? path : null, task.AspireTerminalHostPath);
        Assert.Equal(executableExists ? string.Empty : null, task.AspireTerminalHostInvocationArgs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveAspireCliBundleRejectsIncompleteDashboard(bool hasTransitionalDashboard)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var bundle = CreateFakeCliBundle(workspace.Path);
        var managedDir = Path.Combine(workspace.Path, "bundle", "managed");
        if (hasTransitionalDashboard)
        {
            File.Move(bundle.DashboardPath, Path.Combine(managedDir, Path.GetFileName(bundle.DashboardPath)));
        }
        else
        {
            File.Delete(bundle.DashboardPath);
        }

        var task = new ResolveAspireCliBundle
        {
            AspireCliBundlePath = workspace.Path,
            WarnOnInvalidPaths = false
        };

        Assert.True(task.Execute());
        Assert.Null(task.DcpDir);
        Assert.Null(task.AspireDashboardDir);
        Assert.Null(task.AspireDashboardPath);
        Assert.Null(task.AspireTerminalHostDir);
        Assert.Null(task.AspireTerminalHostPath);
        Assert.Null(task.AspireTerminalHostInvocationArgs);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("transitional")]
    [InlineData("legacy")]
    public void ResolveAspireCliBundleResolvesSupportedDashboardLayouts(string layout)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var bundle = CreateFakeCliBundle(workspace.Path);
        var managedDir = Path.Combine(workspace.Path, "bundle", "managed");
        var managedPath = Path.Combine(managedDir, OperatingSystem.IsWindows() ? "aspire-managed.exe" : "aspire-managed");
        var expectedDashboardDir = bundle.DashboardDirectory;
        var expectedDashboardPath = bundle.DashboardPath;
        if (layout == "transitional")
        {
            expectedDashboardDir = managedDir;
            expectedDashboardPath = Path.Combine(managedDir, Path.GetFileName(bundle.DashboardPath));
            File.Move(bundle.DashboardPath, expectedDashboardPath);
            Directory.Delete(bundle.DashboardDirectory);
        }
        else if (layout == "legacy")
        {
            expectedDashboardDir = managedDir;
            expectedDashboardPath = managedPath;
            Directory.Delete(bundle.DashboardDirectory, recursive: true);
        }

        var task = new ResolveAspireCliBundle
        {
            AspireCliBundlePath = workspace.Path,
            WarnOnInvalidPaths = false
        };

        Assert.True(task.Execute());
        Assert.Equal(bundle.DcpDirectory + Path.DirectorySeparatorChar, task.DcpDir);
        Assert.Equal(expectedDashboardDir + Path.DirectorySeparatorChar, task.AspireDashboardDir);
        Assert.Equal(expectedDashboardPath, task.AspireDashboardPath);
        Assert.Equal(managedDir + Path.DirectorySeparatorChar, task.AspireTerminalHostDir);
        Assert.Equal(managedPath, task.AspireTerminalHostPath);
        Assert.Equal("terminalhost", task.AspireTerminalHostInvocationArgs);
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsPreservesUnixShellMetacharactersInAspireCliPath()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "This test validates Unix process argument handling.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(
            Path.Combine(workspace.Path, "cli $HOME `aspire-test-command`"));
        var aspireCliPath = await CreateFakeAspireCliThatSetsUpBundleAsync(fakeCliDirectory.FullName);
        var aspireHome = Path.Combine(workspace.Path, "empty-aspire-home");
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            ["AspireCliPath"] = aspireCliPath
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);
        var selectedBundle = GetFakeCliBundlePaths(fakeCliDirectory.FullName);

        Assert.Equal(aspireCliPath, properties["_AspireResolvedCliPath"]);
        Assert.Equal(selectedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(selectedBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(selectedBundle.DashboardPath, properties["AspireDashboardPath"]);
        AssertCliBundleExists(fakeCliDirectory.FullName, JsonSerializer.Serialize(properties));
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsUsesSelectedAspireCliWhenLaterPathCandidateHasBundleWithWarningsAsErrors()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var selectedCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "selected-cli"));
        var selectedCliPath = await CreateFakeAspireCliThatSetsUpBundleAsync(selectedCliDirectory.FullName);
        var staleCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "stale-cli"));
        await CreateFakeAspireCliWithVersionAsync(staleCliDirectory.FullName, AspireCliVersion);
        var staleBundle = CreateFakeCliBundle(staleCliDirectory.FullName);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(selectedCliDirectory.FullName, staleCliDirectory.FullName)
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);
        var selectedBundle = GetFakeCliBundlePaths(selectedCliDirectory.FullName);

        Assert.Equal("Aspire", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal(selectedCliPath, properties["_AspireResolvedCliPath"]);
        Assert.Equal(selectedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(selectedBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(selectedBundle.DashboardPath, properties["AspireDashboardPath"]);
        Assert.NotEqual(staleBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        AssertCliBundleExists(selectedCliDirectory.FullName, JsonSerializer.Serialize(properties));
    }

    [Fact]
    public async Task ResolveAspireCliBundlePathsEscapesPercentSignsInNativeAspireCliPathOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This test validates native Windows executable setup.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "native%ASPIRE_TEST_LITERAL%"));
        var aspireCliPath = CreateFakeNativeAspireCli(fakeCliDirectory.FullName);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            ["ASPIRE_TEST_LITERAL"] = "expanded",
            ["AspireCliPath"] = aspireCliPath
        };

        var properties = await GetResolveAspireCliBundlePathPropertiesAsync(project, environment, ["-warnaserror"]);
        var selectedBundle = GetFakeCliBundlePaths(fakeCliDirectory.FullName);

        Assert.Equal(selectedBundle.DcpDirectory, Path.TrimEndingDirectorySeparator(properties["DcpDir"]));
        Assert.Equal(selectedBundle.DashboardDirectory, Path.TrimEndingDirectorySeparator(properties["AspireDashboardDir"]));
        Assert.Equal(selectedBundle.DashboardPath, properties["AspireDashboardPath"]);
        AssertCliBundleExists(fakeCliDirectory.FullName, JsonSerializer.Serialize(properties));
        Assert.False(Directory.Exists(Path.Combine(workspace.Path, "nativeexpanded")));
    }

    [Fact]
    public async Task BuildFallsBackToDnxWhenPathAspireCliSetupTimesOut()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeAspireCliThatHangsOnSetupAsync(fakeCliDirectory.FullName);
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var aspireHome = Path.Combine(workspace.Path, "aspire-home");
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = aspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
        };

        var buildResult = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["build", "-nologo", project.ProjectFile, "-p:_AspireCliBundleSetupTimeout=1000", "-warnaserror"],
            environment);

        Assert.True(buildResult.ExitCode == 0, buildResult.Output);
        AssertCliBundleExists(aspireHome, buildResult.Output);
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/19517")]
    public async Task RunAspireCliCommandKillsCommandShimProcessTreeOnTimeoutInFullFrameworkMsBuild()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This test validates the net472 task under full-framework MSBuild.");

        var msbuildPath = await FindFullFrameworkMSBuildAsync();
        Assert.SkipUnless(msbuildPath is not null, "Full-framework MSBuild could not be found with vswhere.");

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fakeCommandDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-command"));
        CopyFakeCommandHost(fakeCommandDirectory.FullName);
        var commandShimPath = Path.Combine(fakeCommandDirectory.FullName, "aspire.cmd");
        await File.WriteAllTextAsync(commandShimPath, """
            @echo off
            "%~dp0dotnet.exe" --hang
            """);

        var childPidPath = Path.Combine(workspace.Path, "child.pid");
        var taskAssemblyPath = GetAssemblyMetadataPath("AspireHostingTasksNetFrameworkAssemblyPath");
        var projectPath = Path.Combine(workspace.Path, "RunAspireCliCommand.proj");
        await File.WriteAllTextAsync(projectPath, $$"""
            <Project>
              <UsingTask TaskName="RunAspireCliCommand" AssemblyFile="{{SecurityElement.Escape(taskAssemblyPath)}}" />

              <Target Name="Test">
                <RunAspireCliCommand FileName="{{SecurityElement.Escape(commandShimPath)}}" TimeoutMilliseconds="5000">
                  <Output TaskParameter="TimedOut" PropertyName="CommandTimedOut" />
                  <Output TaskParameter="FailureMessage" PropertyName="CommandFailureMessage" />
                </RunAspireCliCommand>
                <Error Condition="'$(CommandTimedOut)' != 'true'" Text="The command did not report a timeout." />
                <Error Condition="'$(CommandFailureMessage)' == ''" Text="The command did not report a timeout failure." />
                <Message Text="CommandTimedOut=$(CommandTimedOut)" Importance="High" />
                <Message Text="CommandFailureMessage=$(CommandFailureMessage)" Importance="High" />
              </Target>
            </Project>
            """);

        int? childProcessId = null;
        try
        {
            var result = await RunProcessWithArgumentsAsync(
                msbuildPath!,
                workspace.Path,
                [projectPath, "-nologo", "-t:Test"],
                new Dictionary<string, string>
                {
                    [HangingCommandPidEnvironmentVariable] = childPidPath
                },
                TimeSpan.FromSeconds(30));

            Assert.True(result.ExitCode == 0, result.Output);
            Assert.Contains("CommandTimedOut=true", result.Output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CommandFailureMessage=The command timed out", result.Output, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(childPidPath), $"The child process did not record its PID. MSBuild output:{Environment.NewLine}{result.Output}");

            childProcessId = int.Parse(await File.ReadAllTextAsync(childPidPath), CultureInfo.InvariantCulture);
            using var survivingChild = TryGetProcessById(childProcessId.Value);
            Assert.Null(survivingChild);
            childProcessId = null;
        }
        finally
        {
            if (childProcessId is { } processId)
            {
                using var childProcess = TryGetProcessById(processId);
                if (childProcess is not null && !childProcess.HasExited)
                {
                    childProcess.Kill(entireProcessTree: true);
                }
            }
        }
    }

    [Fact]
    public async Task RunAspireCliCommandReportsWhenProcessDoesNotExitAfterTermination()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var commandPath = Path.Combine(workspace.Path, OperatingSystem.IsWindows() ? "hang.cmd" : "hang");
        await File.WriteAllTextAsync(
            commandPath,
            OperatingSystem.IsWindows()
                ? "@echo off\r\nping -n 3601 127.0.0.1 > nul\r\n"
                : "#!/bin/sh\nsleep 3600\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(commandPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var terminationRequested = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = new RunAspireCliCommand
        {
            FileName = commandPath,
            TimeoutMilliseconds = 1,
            TestTerminateProcess = process =>
            {
                terminationRequested.TrySetResult(process.Id);
                return true;
            }
        };

        int? processId = null;
        Task<bool>? executionTask = null;
        try
        {
            executionTask = Task.Run(task.Execute);
            processId = await terminationRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);
            var result = await executionTask.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken);

            using var survivingProcess = TryGetProcessById(processId.Value);
            Assert.NotNull(survivingProcess);
            Assert.False(survivingProcess.HasExited);
            Assert.True(result);
            Assert.True(task.TimedOut);
            Assert.NotNull(task.FailureMessage);
            Assert.Contains($"The command '{commandPath}' timed out", task.FailureMessage, StringComparison.Ordinal);
            Assert.Contains("did not exit within", task.FailureMessage, StringComparison.Ordinal);
            Assert.Contains("after termination was requested", task.FailureMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (processId is { } startedProcessId)
            {
                using var process = TryGetProcessById(startedProcessId);
                if (process is not null && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            if (executionTask is not null)
            {
                _ = await executionTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task BuildUsesEnvironmentAspireHomeWhenMsBuildPropertyDiffers()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true, includeBundlePaths: false);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeDnxAsync(fakeCliDirectory.FullName);
        var environmentAspireHome = Path.Combine(workspace.Path, "environment-aspire-home");
        var propertyAspireHome = Path.Combine(workspace.Path, "property-aspire-home");
        var environment = new Dictionary<string, string>
        {
            ["ASPIRE_HOME"] = environmentAspireHome,
            [GetPathEnvironmentVariableName()] = CreatePathWithoutAspire(fakeCliDirectory.FullName)
        };

        var buildResult = await RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["build", "-nologo", project.ProjectFile, $"-p:ASPIRE_HOME={propertyAspireHome}"],
            environment);

        Assert.True(buildResult.ExitCode == 0, buildResult.Output);
        AssertCliBundleExists(environmentAspireHome, buildResult.Output);
        Assert.False(Directory.Exists(Path.Combine(propertyAspireHome, "bundle")));
    }

    [Fact]
    public async Task ComputeRunArgumentsFallsBackToDnxWhenPathAspireCliVersionCannotBeDetermined()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        await CreateFakeAspireCliThatFailsVersionAsync(fakeCliDirectory.FullName);
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            CreatePathEnvironment(fakeCliDirectory.FullName));

        Assert.Equal("Dnx", properties["_AspireResolvedCliInvocationMode"]);
        Assert.Equal("13.5.0", properties["_AspireResolvedCliVersion"]);
        Assert.Equal("true", properties["_AspireCliVersionSupportsRunHook"]);
        Assert.Equal(GetExpectedDnxRunCommand(dnxPath), properties["RunCommand"]);
        Assert.Equal(GetExpectedDnxRunArguments(dnxPath, project, "--custom foo"), properties["RunArguments"]);
    }

    [Theory]
    [InlineData("13.5.0-preview.1.26319.9")]
    [InlineData("13.5.0+gabcdef")]
    [InlineData("13.5.0")]
    [InlineData("13.6.0")]
    [InlineData("14.0.0")]
    public async Task ComputeRunArgumentsUsesAspireCliWhenCliVersionIsAtOrAboveMinimum(string cliVersion)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliWithVersionAsync(fakeCliDirectory.FullName, cliVersion);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesExplicitAspireCli(properties, project, cliPath, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsUsesAspireCliWhenCliVersionWritesLargeStdErr()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliWithVersionAndLargeStdErrAsync(fakeCliDirectory.FullName, "13.5.0");

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesExplicitAspireCli(properties, project, cliPath, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliVersionCommandTimesOut()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliThatHangsOnVersionAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesDotNetRun(properties, project, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliVersionOutputIsUnparseable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliWithVersionAsync(fakeCliDirectory.FullName, "aspire version 13.5.0");

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesDotNetRun(properties, project, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliVersionCannotBeDetermined()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var fakeCliDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "fake-cli"));
        var cliPath = Path.Combine(fakeCliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        await CreateFakeAspireCliThatFailsVersionAsync(fakeCliDirectory.FullName);

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            [$"-p:AspireCliPath={cliPath}", "-p:RunArguments=--custom foo"]);

        AssertUsesDotNetRun(properties, project, "--custom foo");
    }

    [Fact]
    public async Task ComputeRunArgumentsDoesNotUseAspireCliWhenCliIsUnavailable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var project = await CreateRunHookProjectAsync(workspace.Path, aspireUseCliBundle: true);
        var emptyPathDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "empty-path"));

        var properties = await GetComputeRunArgumentsPropertiesAsync(
            project,
            ["-p:RunArguments=--custom foo"],
            CreatePathEnvironment(emptyPathDirectory.FullName, includeCurrentPath: false));

        AssertUsesDotNetRun(properties, project, "--custom foo");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task DotnetWatchFoldersAreStampedOnAspireHostsOnly(bool packedLayout, bool isAspireHost)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectDirectory = Path.Combine(workspace.Path, "AppHost");
        Directory.CreateDirectory(projectDirectory);
        var targets = Path.Combine(GetRepoRoot(), "src", "Aspire.Hosting.Dotnet", "build", "Aspire.Hosting.Dotnet.targets");
        var presetFolders = string.Empty;
        string expectedToolsDirectory;
        string expectedWatchHostDirectory;
        if (packedLayout)
        {
            var package = Path.Combine(workspace.Path, "package");
            var packedTargets = Path.Combine(package, "buildTransitive", "Aspire.Hosting.Dotnet.targets");
            Directory.CreateDirectory(Path.GetDirectoryName(packedTargets)!);
            File.Copy(targets, packedTargets);
            targets = packedTargets;
            expectedToolsDirectory = Path.Combine(package, "tools", "dotnet-watch") + Path.DirectorySeparatorChar;
            expectedWatchHostDirectory = Path.Combine(package, "tools", "dotnet-watch-host") + Path.DirectorySeparatorChar;
        }
        else
        {
            // In-repo AppHosts import the source file with both folders preset; relative values without a trailing
            // separator are normalized.
            presetFolders = """
                <AspireDotnetWatchToolsDir>layout/dotnet-watch</AspireDotnetWatchToolsDir>
                <AspireDotnetWatchHostDir>layout/dotnet-watch-host</AspireDotnetWatchHostDir>
                """;
            expectedToolsDirectory = Path.Combine(projectDirectory, "layout", "dotnet-watch") + Path.DirectorySeparatorChar;
            expectedWatchHostDirectory = Path.Combine(projectDirectory, "layout", "dotnet-watch-host") + Path.DirectorySeparatorChar;
        }

        var projectFile = Path.Combine(projectDirectory, "AppHost.proj");
        await File.WriteAllTextAsync(projectFile,
            $$"""
            <Project>
              <PropertyGroup>
                <IsAspireHost>{{isAspireHost.ToString().ToLowerInvariant()}}</IsAspireHost>
                {{presetFolders}}
              </PropertyGroup>
              <Import Project="{{SecurityElement.Escape(targets)}}" />
              <!-- Stands in for the SDK target that turns AssemblyAttribute items into the generated assembly info. -->
              <Target Name="GetAssemblyAttributes" />
            </Project>
            """);

        var result = await RunDotNetWithArgumentsAsync(projectDirectory,
            ["msbuild", projectFile, "-nologo", "-t:GetAssemblyAttributes", "-getItem:AssemblyAttribute", "-getProperty:AspireDotnetWatchToolsDir,AspireDotnetWatchHostDir"]);

        Assert.True(result.ExitCode == 0, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.Equal(expectedToolsDirectory, properties.GetProperty("AspireDotnetWatchToolsDir").GetString());
        Assert.Equal(expectedWatchHostDirectory, properties.GetProperty("AspireDotnetWatchHostDir").GetString());
        (string?, string?)[] stamped = document.RootElement.TryGetProperty("Items", out var items) && items.TryGetProperty("AssemblyAttribute", out var attributes)
            ? [.. attributes.EnumerateArray().Select(static a => (a.GetProperty("_Parameter1").GetString(), a.GetProperty("_Parameter2").GetString()))]
            : [];
        Assert.Equal(
            isAspireHost ? [("aspiredotnetwatchtoolsdir", expectedToolsDirectory), ("aspiredotnetwatchhostdir", expectedWatchHostDirectory)] : [],
            stamped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DotnetWatchPayloadsArePackedOnlyWithTheGate(bool includeDotnetWatchPayloads)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage("11.0.100-rc.2.25502.107", "11.0.0-rc.2.25502.107");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.100-rc.2.25502.107")], sdkProject: true);
        var packageDirectory = Path.Combine(workspace.Path, "packages");

        var result = await RunDotNetWithArgumentsAsync(Path.GetDirectoryName(projectFile)!,
            ["pack", projectFile, "-nologo", "-o", packageDirectory, $"-p:IncludeDotnetWatchPayloads={includeDotnetWatchPayloads}"]);

        Assert.True(result.ExitCode == 0, result.Output);
        var package = Assert.Single(Directory.GetFiles(packageDirectory, "*.nupkg"));
        using var archive = ZipFile.OpenRead(package);
        var watchEntries = archive.Entries
            .Select(static entry => entry.FullName)
            .Where(static name => name.StartsWith("tools/", StringComparison.Ordinal) || name.StartsWith("build", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        // Satellites are left out, only the GA watcher gets the versions runtimeconfig, the watch host ships without its
        // documentation file and runtimeconfig.dev.json, and the evaluation adapter ships its assembly and SDK query project.
        string[] expected = includeDotnetWatchPayloads
            ?
            [
                "buildTransitive/Aspire.Hosting.Dotnet.targets",
                .. DotnetWatchPayloadFixture.UpstreamFiles.Select(static file => $"tools/dotnet-watch/10/{file}"),
                $"tools/dotnet-watch/10/{DotnetWatchPayloadFixture.VersionsRuntimeConfigFileName}",
                .. DotnetWatchPayloadFixture.UpstreamFiles.Select(static file => $"tools/dotnet-watch/11/{file}"),
                .. DotnetWatchPayloadFixture.WatchHostFiles.Select(static file => $"tools/dotnet-watch-host/{file}"),
            ]
            : [];
        Assert.Equal(expected.Order(StringComparer.Ordinal), watchEntries);
    }

    [Fact]
    public async Task DotnetWatchLayoutLeavesOutSatellitesAndLowersTheFrameworksOfGaWatchers()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        var gaPackage = fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage("11.0.100-rc.2.25502.107", "11.0.0-rc.2.25502.107");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.100-rc.2.25502.107")], sdkProject: false);
        // Junk in the watch host layout, which mirrors the host's output.
        Directory.CreateDirectory(fixture.WatchHostLayoutDirectory);
        await File.WriteAllTextAsync(Path.Combine(fixture.WatchHostLayoutDirectory, "Removed.dll"), string.Empty);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(
            DotnetWatchPayloadFixture.UpstreamFiles.Append(DotnetWatchPayloadFixture.VersionsRuntimeConfigFileName).Order(StringComparer.Ordinal),
            GetRelativeFiles(Path.Combine(fixture.ToolsLayoutDirectory, "10")));
        Assert.Equal(
            DotnetWatchPayloadFixture.UpstreamFiles.Order(StringComparer.Ordinal),
            GetRelativeFiles(Path.Combine(fixture.ToolsLayoutDirectory, "11")));
        Assert.Equal(DotnetWatchPayloadFixture.WatchHostFiles.Order(StringComparer.Ordinal), GetRelativeFiles(fixture.WatchHostLayoutDirectory));

        var upstreamRuntimeConfig = await File.ReadAllTextAsync(Path.Combine(gaPackage, DotnetWatchPayloadFixture.RuntimeConfigFileName));
        Assert.Equal(
            upstreamRuntimeConfig.Replace("\"version\": \"10.0.16\"", "\"version\": \"10.0.0\"", StringComparison.Ordinal),
            await File.ReadAllTextAsync(Path.Combine(fixture.ToolsLayoutDirectory, "10", DotnetWatchPayloadFixture.VersionsRuntimeConfigFileName)));
        Assert.Equal(upstreamRuntimeConfig, await File.ReadAllTextAsync(Path.Combine(fixture.ToolsLayoutDirectory, "10", DotnetWatchPayloadFixture.RuntimeConfigFileName)));

        // The versions runtimeconfig is written only when its content changes, so incremental builds stay incremental.
        var generated = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(projectFile)!, DotnetWatchPayloadFixture.VersionsRuntimeConfigFileName, SearchOption.AllDirectories));
        var generatedTime = File.GetLastWriteTimeUtc(generated);
        var rebuild = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);
        Assert.True(rebuild.ExitCode == 0, rebuild.Output);
        Assert.Equal(generatedTime, File.GetLastWriteTimeUtc(generated));
    }

    [Fact]
    public async Task ChangedWatcherPinReplacesTheWatcherLayout()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage("10.0.406", "10.0.17");
        fixture.AddPackage("11.0.101", "11.0.1");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.101")], sdkProject: false);
        var firstBuild = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);
        Assert.True(firstBuild.ExitCode == 0, firstBuild.Output);
        // Files that an earlier pin, or an earlier layout, left behind.
        await File.WriteAllTextAsync(Path.Combine(fixture.ToolsLayoutDirectory, "10", "Stale.dll"), string.Empty);
        Directory.CreateDirectory(Path.Combine(fixture.ToolsLayoutDirectory, "9"));
        await fixture.WriteProjectAsync([(10, "10.0.406"), (11, "11.0.101")], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(["10", "11"], Directory.GetDirectories(fixture.ToolsLayoutDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(
            DotnetWatchPayloadFixture.UpstreamFiles.Append(DotnetWatchPayloadFixture.VersionsRuntimeConfigFileName).Order(StringComparer.Ordinal),
            GetRelativeFiles(Path.Combine(fixture.ToolsLayoutDirectory, "10")));
        Assert.Contains("\"version\": \"10.0.17\"", await File.ReadAllTextAsync(Path.Combine(fixture.ToolsLayoutDirectory, "10", DotnetWatchPayloadFixture.RuntimeConfigFileName)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StableBuildFailsWhileAWatcherIsPinnedToAPrerelease(bool prereleasePin, bool includeDotnetWatchPayloads)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        var version11 = prereleasePin ? "11.0.100-rc.2.25502.107" : "11.0.101";
        fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage(version11, prereleasePin ? "11.0.0-rc.2.25502.107" : "11.0.1");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, version11)], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path,
            ["msbuild", projectFile, "-nologo", "-t:Build", "-p:StabilizePackageVersion=true", $"-p:IncludeDotnetWatchPayloads={includeDotnetWatchPayloads}"]);

        if (prereleasePin)
        {
            Assert.True(result.ExitCode != 0, result.Output);
            Assert.Contains(
                "This build produces stable package versions (StabilizePackageVersion=true), but the .NET watcher for SDK 11 is pinned to the prerelease version 11.0.100-rc.2.25502.107.",
                result.Output);
        }
        else
        {
            Assert.True(result.ExitCode == 0, result.Output);
        }
    }

    [Fact]
    public async Task MissingWatcherPackageFailsWithItsVersionAndPath()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        fixture.AddPackage("10.0.405", "10.0.16");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.101")], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);

        Assert.True(result.ExitCode != 0, result.Output);
        var expectedDirectory = Path.Combine(fixture.NuGetPackageRoot, "microsoft.dotnet.hotreload.watch.aspire", "11.0.101", "tools", "net11.0", "any") + Path.DirectorySeparatorChar;
        Assert.Contains(
            $"Microsoft.DotNet.HotReload.Watch.Aspire 11.0.101, the .NET watcher for SDK 11, was not found at '{expectedDirectory}'. Restore Aspire.Hosting.Dotnet.",
            result.Output);
    }

    [Fact]
    public async Task IncompleteWatcherPackageFailsWithItsVersionAndPath()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        var package = fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage("11.0.101", "11.0.1");
        File.Delete(Path.Combine(package, "hotreload", "net10.0", "Microsoft.Extensions.DotNetDeltaApplier.dll"));
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.101")], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);

        Assert.True(result.ExitCode != 0, result.Output);
        Assert.Contains("Microsoft.DotNet.HotReload.Watch.Aspire 10.0.405, the .NET watcher for SDK 10, is incomplete:", result.Output);
        Assert.Contains($"{package}{Path.DirectorySeparatorChar}hotreload/net10.0/Microsoft.Extensions.DotNetDeltaApplier.dll' does not exist.", result.Output);
    }

    [Theory]
    [InlineData("net10.0", true)]
    [InlineData("net9.0", true)]
    [InlineData("net11.0", false)]
    public async Task WatchHostMustNotTargetANewerRuntimeThanTheLowestWatcherMajor(string toolTargetFramework, bool succeeds)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        fixture.AddPackage("10.0.405", "10.0.16");
        fixture.AddPackage("11.0.101", "11.0.1");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.101")], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path,
            ["msbuild", projectFile, "-nologo", "-t:Build", $"-p:AspireDotnetWatchToolTargetFramework={toolTargetFramework}"]);

        if (succeeds)
        {
            Assert.True(result.ExitCode == 0, result.Output);
        }
        else
        {
            Assert.True(result.ExitCode != 0, result.Output);
            Assert.Contains($"AspireDotnetWatchToolTargetFramework ({toolTargetFramework}) is newer than .NET 10, the SDK major of the pinned watcher 10.0.405.", result.Output);
        }
    }

    [Theory]
    [InlineData("third-framework", "it references 3 frameworks instead of Microsoft.NETCore.App and Microsoft.AspNetCore.App")]
    [InlineData("other-major", "it requires Microsoft.AspNetCore.App 11.0.1, which is not a release of .NET 10")]
    [InlineData("prerelease", "it requires Microsoft.NETCore.App 10.0.0-rc.1.25451.107, which is not a release of .NET 10")]
    [InlineData("singular-framework", "it does not reference its shared frameworks through exactly one \"frameworks\" array")]
    [InlineData("framework-roll-forward", "a framework reference has properties other than \"name\" and \"version\"")]
    [InlineData("other-framework", "it references the framework 'Microsoft.WindowsDesktop.App' instead of Microsoft.NETCore.App and Microsoft.AspNetCore.App")]
    public async Task UnexpectedUpstreamRuntimeConfigFailsTheBuild(string shape, string expectedProblem)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var fixture = new DotnetWatchPayloadFixture(workspace.Path);
        var runtimeConfig = shape switch
        {
            "third-framework" => DotnetWatchPayloadFixture.CreateRuntimeConfig(
                """{ "name": "Microsoft.NETCore.App", "version": "10.0.16" }, { "name": "Microsoft.AspNetCore.App", "version": "10.0.16" }, { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.16" }"""),
            "other-major" => DotnetWatchPayloadFixture.CreateRuntimeConfig(
                """{ "name": "Microsoft.NETCore.App", "version": "10.0.16" }, { "name": "Microsoft.AspNetCore.App", "version": "11.0.1" }"""),
            "prerelease" => DotnetWatchPayloadFixture.CreateRuntimeConfig(
                """{ "name": "Microsoft.NETCore.App", "version": "10.0.0-rc.1.25451.107" }, { "name": "Microsoft.AspNetCore.App", "version": "10.0.16" }"""),
            "framework-roll-forward" => DotnetWatchPayloadFixture.CreateRuntimeConfig(
                """{ "name": "Microsoft.NETCore.App", "version": "10.0.16", "rollForward": "Major" }, { "name": "Microsoft.AspNetCore.App", "version": "10.0.16" }"""),
            "other-framework" => DotnetWatchPayloadFixture.CreateRuntimeConfig(
                """{ "name": "Microsoft.NETCore.App", "version": "10.0.16" }, { "name": "Microsoft.WindowsDesktop.App", "version": "10.0.16" }"""),
            _ => """{ "runtimeOptions": { "tfm": "net10.0", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.16" } } }""",
        };
        var package = fixture.AddPackage("10.0.405", "10.0.16", runtimeConfig);
        fixture.AddPackage("11.0.101", "11.0.1");
        var projectFile = await fixture.WriteProjectAsync([(10, "10.0.405"), (11, "11.0.101")], sdkProject: false);

        var result = await RunDotNetWithArgumentsAsync(workspace.Path, ["msbuild", projectFile, "-nologo", "-t:Build"]);

        Assert.True(result.ExitCode != 0, result.Output);
        Assert.Contains(
            $"The .NET watcher runtime configuration '{Path.Combine(package, DotnetWatchPayloadFixture.RuntimeConfigFileName)}' has a shape that the Aspire build does not rewrite: {expectedProblem}.",
            result.Output);
    }

    private static IEnumerable<string> GetRelativeFiles(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);

    private static async Task<string[]> RunAddReferenceToDashboardAndDcpAsync(TemporaryWorkspace workspace, string? extraProjectXml)
    {
        var repoRoot = GetRepoRoot();

        var projectDirectory = Path.Combine(workspace.Path, "AppHost");
        Directory.CreateDirectory(projectDirectory);

        var sdkTargetsPath = SecurityElement.Escape(Path.Combine(repoRoot, "src", "Aspire.AppHost.Sdk", "SDK", "Sdk.in.targets"));
        var packageReferencesPath = Path.Combine(projectDirectory, "obj", "package-references.txt");

        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "AppHost.csproj"),
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <SkipAspireWorkloadManifest>true</SkipAspireWorkloadManifest>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Hosting.AppHost" Version="13.4.0" />
              </ItemGroup>

              <Import Project="{{sdkTargetsPath}}" />

            {{extraProjectXml}}

              <Target Name="WritePackageReferences" DependsOnTargets="AddReferenceToDashboardAndDCP">
                <WriteLinesToFile File="$(BaseIntermediateOutputPath)package-references.txt"
                                  Lines="UseSdkPickBestRid=$(_AspireUseSdkPickBestRid);RunRidToolFallback=$(_AspireRunRidToolFallback);@(PackageReference->'%(Identity)=%(Version)')"
                                  Overwrite="true" />
              </Target>

            </Project>
            """);

        var result = await RunDotNetAsync(projectDirectory, "msbuild -nologo -t:WritePackageReferences");

        Assert.True(result.ExitCode == 0, result.Output);

        return await File.ReadAllLinesAsync(packageReferencesPath);
    }

    private static async Task<RunHookProject> CreateRunHookProjectAsync(
        string workspace,
        bool? aspireUseCliBundle,
        string? extraProjectXml = null,
        bool includeBundlePaths = true,
        string projectExtension = ".csproj")
    {
        var repoRoot = GetRepoRoot();
        var projectDirectory = Path.Combine(workspace, "AppHost");
        Directory.CreateDirectory(projectDirectory);

        var appHostBuildDirectory = Path.Combine(repoRoot, "src", "Aspire.Hosting.AppHost", "build");
        const string appHostPropsFileName = "Aspire.Hosting.AppHost.props";
        File.Copy(Path.Combine(appHostBuildDirectory, appHostPropsFileName), Path.Combine(projectDirectory, "Aspire.Hosting.AppHost.Common.props"), overwrite: true);
        var appHostPropsFile = Path.Combine(projectDirectory, appHostPropsFileName);
        var appHostProps = await File.ReadAllTextAsync(Path.Combine(appHostBuildDirectory, "Aspire.Hosting.AppHost.in.props"));
        await File.WriteAllTextAsync(appHostPropsFile, appHostProps.Replace("@VERSION@", AspireCliVersion));
        var appHostPropsPath = SecurityElement.Escape(appHostPropsFile);
        var appHostTargetsFile = Path.Combine(projectDirectory, "Aspire.Hosting.AppHost.targets");
        var appHostTargets = await File.ReadAllTextAsync(Path.Combine(appHostBuildDirectory, "Aspire.Hosting.AppHost.in.targets"));
        await File.WriteAllTextAsync(appHostTargetsFile, appHostTargets.Replace("@VERSION@", AspireCliVersion));
        var appHostTargetsPath = SecurityElement.Escape(appHostTargetsFile);
        var projectFile = Path.Combine(projectDirectory, $"AppHost{projectExtension}");
        var cliBundleXml = aspireUseCliBundle is { } useCliBundle
            ? $"<AspireUseCliBundle>{useCliBundle.ToString().ToLowerInvariant()}</AspireUseCliBundle>"
            : string.Empty;
        var bundlePathsXml = includeBundlePaths
            ? """
                <AspireDashboardPath>$(MSBuildProjectDirectory)/Aspire.Dashboard.dll</AspireDashboardPath>
                <DcpDir>$(MSBuildProjectDirectory)</DcpDir>
              """
            : string.Empty;

        await File.WriteAllTextAsync(projectFile,
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <Import Project="{{appHostPropsPath}}" />

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <AspireHostingSDKVersion>{{AspireCliVersion}}</AspireHostingSDKVersion>
                {{cliBundleXml}}
            {{bundlePathsXml}}
                <_AspireTasksAssembly>{{SecurityElement.Escape(GetAspireHostingTasksAssemblyPath())}}</_AspireTasksAssembly>
                <SkipAspireWorkloadManifest>true</SkipAspireWorkloadManifest>
                <SkipValidateAspireHostProjectResources>true</SkipValidateAspireHostProjectResources>
              </PropertyGroup>

            {{extraProjectXml}}

              <Import Project="{{appHostTargetsPath}}" />

            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "Program.cs"), """
            System.Console.WriteLine("AppHost should be launched by the Aspire CLI.");
            """);

        return new RunHookProject(projectDirectory, projectFile);
    }

    private static async Task<Dictionary<string, string>> GetComputeRunArgumentsPropertiesAsync(
        RunHookProject project,
        string[]? extraArguments = null,
        IDictionary<string, string>? environment = null)
    {
        return await GetTargetPropertiesAsync(
            project,
            "ComputeRunArguments",
            "RunCommand,RunArguments,RunWorkingDirectory,_AspireResolvedCliInvocationMode,_AspireResolvedCliPath,_AspireResolvedDnxPath,_AspireResolvedDnxHostPath,_AspireResolvedDnxHostArguments,_AspireResolvedCliVersion,_AspireCliVersionSupportsRunHook,_AspireCliVersionCommand",
            extraArguments,
            environment);
    }

    private static Task<DotNetResult> RunComputeRunArgumentsAsync(RunHookProject project, IDictionary<string, string> environment)
        => RunDotNetWithArgumentsAsync(
            project.ProjectDirectory,
            ["msbuild", "-nologo", "-restore", "-t:ComputeRunArguments", project.ProjectFile],
            environment);

    private static async Task<Dictionary<string, string>> GetResolveAspireCliBundlePathPropertiesAsync(
        RunHookProject project,
        IDictionary<string, string> environment,
        string[]? extraArguments = null,
        bool restore = true)
    {
        return await GetTargetPropertiesAsync(
            project,
            "ResolveAspireCliBundlePaths",
            "DcpDir,AspireDashboardDir,AspireDashboardPath,_AspireResolvedCliInvocationMode,_AspireResolvedCliPath",
            extraArguments,
            environment: environment,
            restore: restore);
    }

    private static async Task<Dictionary<string, string>> GetTargetPropertiesAsync(
        RunHookProject project,
        string target,
        string propertyNames,
        string[]? extraArguments,
        IDictionary<string, string>? environment,
        bool restore = true)
    {
        var arguments = new List<string>
        {
            "msbuild",
            "-nologo"
        };

        if (restore)
        {
            arguments.Add("-restore");
        }

        arguments.Add($"-t:{target}");
        arguments.Add($"-getProperty:{propertyNames}");
        arguments.Add(project.ProjectFile);

        if (extraArguments is not null)
        {
            arguments.AddRange(extraArguments);
        }

        var result = await RunDotNetWithArgumentsAsync(project.ProjectDirectory, [.. arguments], environment);
        Assert.True(result.ExitCode == 0, result.Output);

        var jsonStart = result.StandardOutput.IndexOf('{');
        var jsonEnd = result.StandardOutput.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart, result.Output);

        using var document = JsonDocument.Parse(result.StandardOutput[jsonStart..(jsonEnd + 1)]);
        var properties = document.RootElement.GetProperty("Properties");

        return properties.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetString() ?? string.Empty);
    }

    private static async Task<string> CreateFakeAspireCliAsync(string fakeCliDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return await CreateFakeAspireCommandShimAsync(fakeCliDirectory);
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, """
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                echo "13.5.0"
                exit 0
            fi
            printf '%s\n' "$@" > "$ASPIRE_TEST_CAPTURE_PATH"
            """);
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return aspirePath;
    }

    private static async Task<string> CreateFakeAspireCliThatSetsUpBundleAsync(string fakeCliDirectory)
    {
        var aspirePath = Path.Combine(fakeCliDirectory, OperatingSystem.IsWindows() ? "aspire.cmd" : "aspire");
        var contents = OperatingSystem.IsWindows()
            ? """
                @echo off
                if not "%~1"=="setup" exit /b 2
                mkdir "%~dp0bundle\dcp"
                mkdir "%~dp0bundle\managed"
                mkdir "%~dp0bundle\dashboard"
                type nul > "%~dp0bundle\dcp\dcp.exe"
                type nul > "%~dp0bundle\managed\aspire-managed.exe"
                type nul > "%~dp0bundle\dashboard\Aspire.Dashboard.exe"
                """
            : """
                #!/bin/sh
                if [ "$1" != "setup" ]; then
                    exit 2
                fi
                install_path="$(dirname "$0")"
                mkdir -p "$install_path/bundle/dcp" "$install_path/bundle/managed" "$install_path/bundle/dashboard"
                : > "$install_path/bundle/dcp/dcp"
                : > "$install_path/bundle/managed/aspire-managed"
                : > "$install_path/bundle/dashboard/Aspire.Dashboard"
                """;

        await File.WriteAllTextAsync(aspirePath, contents.ReplaceLineEndings(OperatingSystem.IsWindows() ? "\r\n" : "\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return aspirePath;
    }

    private static (string DcpDirectory, string DashboardDirectory, string DashboardPath) CreateFakeCliBundle(string layoutRoot)
    {
        var bundle = GetFakeCliBundlePaths(layoutRoot);
        Directory.CreateDirectory(bundle.DcpDirectory);
        Directory.CreateDirectory(Path.Combine(layoutRoot, "bundle", "managed"));
        Directory.CreateDirectory(bundle.DashboardDirectory);
        File.WriteAllText(Path.Combine(bundle.DcpDirectory, OperatingSystem.IsWindows() ? "dcp.exe" : "dcp"), "");
        File.WriteAllText(
            Path.Combine(layoutRoot, "bundle", "managed", OperatingSystem.IsWindows() ? "aspire-managed.exe" : "aspire-managed"),
            "");
        File.WriteAllText(bundle.DashboardPath, "");
        return bundle;
    }

    private static (string DcpDirectory, string DashboardDirectory, string DashboardPath) GetFakeCliBundlePaths(string layoutRoot)
    {
        var bundleRoot = Path.Combine(layoutRoot, "bundle");
        var dcpDirectory = Path.Combine(bundleRoot, "dcp");
        var dashboardDirectory = Path.Combine(bundleRoot, "dashboard");
        var dashboardPath = Path.Combine(dashboardDirectory, OperatingSystem.IsWindows() ? "Aspire.Dashboard.exe" : "Aspire.Dashboard");
        return (dcpDirectory, dashboardDirectory, dashboardPath);
    }

    private static async Task<string> CreateFakeAspireCommandShimAsync(string fakeCliDirectory, string extension = ".cmd")
    {
        var aspirePath = Path.Combine(fakeCliDirectory, $"aspire{extension}");

        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(aspirePath, """
                @echo off
                if "%~1"=="--version" (
                    echo 13.5.0
                    exit /b 0
                )
                type nul > "%ASPIRE_TEST_CAPTURE_PATH%"
                :loop
                if "%~1"=="" exit /b 0
                >> "%ASPIRE_TEST_CAPTURE_PATH%" echo %~1
                shift
                goto loop
                """);

            return aspirePath;
        }

        await File.WriteAllTextAsync(aspirePath, ("""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                echo "13.5.0"
                exit 0
            fi
            printf '%s\n' "$@" > "$ASPIRE_TEST_CAPTURE_PATH"
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return aspirePath;
    }

    private static async Task<string> CreateFakeDnxAsync(string fakeCliDirectory, string cliVersion = AspireCliVersion, string? additionalPackageReference = null)
    {
        var dnxPath = Path.Combine(fakeCliDirectory, OperatingSystem.IsWindows() ? "dnx.cmd" : "dnx");
        if (OperatingSystem.IsWindows())
        {
            CopyFakeCommandHost(fakeCliDirectory);
            var fakeSdkDirectory = Directory.CreateDirectory(Path.Combine(fakeCliDirectory, "sdk", AspireCliVersion));
            await File.WriteAllTextAsync(Path.Combine(fakeSdkDirectory.FullName, "dotnet.dll"), "");
        }

        additionalPackageReference ??= $"aspire.cli@{AspireCliVersion}";
        await File.WriteAllTextAsync(dnxPath, OperatingSystem.IsWindows()
            ? $$"""
                @echo off
                if "%~1"=="--yes" if "%~2"=="{{additionalPackageReference}}" if "%~3"=="--" if "%~4"=="--version" (
                    echo 13.5.0
                    exit /b 0
                )
                if "%~1"=="--yes" if "%~2"=="aspire.cli@13.5.0" if "%~3"=="--" if "%~4"=="--version" (
                    echo 13.5.0
                    exit /b 0
                )
                if "%~1"=="--yes" if "%~2"=="aspire.cli" if "%~3"=="--" if "%~4"=="--version" (
                    echo 13.5.0
                    exit /b 0
                )
                type nul > "%ASPIRE_TEST_CAPTURE_PATH%"
                :loop
                if "%~1"=="" exit /b 0
                >> "%ASPIRE_TEST_CAPTURE_PATH%" echo %~1
                shift
                goto loop
                """
            : ($$"""
                #!/bin/sh
                if [ "$1" = "--yes" ] && { [ "$2" = "{{additionalPackageReference}}" ] || [ "$2" = "aspire.cli@{{AspireCliVersion}}" ] || [ "$2" = "aspire.cli" ]; } && [ "$3" = "--" ] && [ "$4" = "--version" ]; then
                    echo "13.5.0"
                    exit 0
                fi
                if [ "$1" = "--yes" ] && { [ "$2" = "{{additionalPackageReference}}" ] || [ "$2" = "aspire.cli@{{AspireCliVersion}}" ] || [ "$2" = "aspire.cli" ]; } && [ "$3" = "--" ] && [ "$4" = "setup" ] && [ "$5" = "--install-path" ]; then
                    # Like the real CLI, setup validates the extracted layout through layout discovery,
                    # which only probes ASPIRE_LAYOUT_PATH and the Aspire home for a DNX-hosted CLI.
                    printf '%s\n' "$@" > "$ASPIRE_TEST_CAPTURE_PATH"
                    if [ "$6" != "${ASPIRE_LAYOUT_PATH:-}" ] && [ "$6" != "${ASPIRE_HOME:-$HOME/.aspire}" ]; then
                        echo "Bundle was extracted to $6 but layout validation failed." >&2
                        exit 1
                    fi
                    mkdir -p "$6/bundle/dcp" "$6/bundle/managed" "$6/bundle/dashboard"
                    : > "$6/bundle/dcp/dcp"
                    : > "$6/bundle/managed/aspire-managed"
                    : > "$6/bundle/dashboard/Aspire.Dashboard"
                    exit 0
                fi
                printf '%s\n' "$@" > "$ASPIRE_TEST_CAPTURE_PATH"
                """).ReplaceLineEndings("\n"));
        if (!string.Equals(cliVersion, AspireCliVersion, StringComparison.Ordinal))
        {
            var script = await File.ReadAllTextAsync(dnxPath);
            await File.WriteAllTextAsync(dnxPath, script.Replace(AspireCliVersion, cliVersion, StringComparison.Ordinal));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dnxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return dnxPath;
    }

    private static async Task CreateFakeDnxWithSetupExitCodeAsync(string fakeCliDirectory, int exitCode)
    {
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.Copy(CopyFakeCommandHost(fakeCliDirectory), dnxPath, overwrite: true);
        }

        await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "setup-exit-code"), exitCode.ToString(CultureInfo.InvariantCulture));
    }

    private static async Task CreateFakeDnxThatFailsVersionAsync(string fakeCliDirectory)
    {
        var dnxPath = await CreateFakeDnxAsync(fakeCliDirectory);
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "fail-version"), "");
            return;
        }

        await File.WriteAllTextAsync(dnxPath, ("""
            #!/bin/sh
            exit 42
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(dnxPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string CreateFakeNativeAspireCli(string fakeCliDirectory)
    {
        var fakeDotNetPath = CopyFakeCommandHost(fakeCliDirectory);
        var aspirePath = Path.Combine(fakeCliDirectory, OperatingSystem.IsWindows() ? "aspire.exe" : "aspire");
        File.Copy(fakeDotNetPath, aspirePath, overwrite: true);
        return aspirePath;
    }

    private static string CopyFakeCommandHost(string destinationDirectory)
    {
        var fakeCommandHostPath = GetAssemblyMetadataPath("FakeCommandHostPath");
        var sourceDirectory = Path.GetDirectoryName(fakeCommandHostPath)!;
        foreach (var sourcePath in Directory.EnumerateFiles(sourceDirectory, "dotnet*"))
        {
            File.Copy(sourcePath, Path.Combine(destinationDirectory, Path.GetFileName(sourcePath)), overwrite: true);
        }

        return Path.Combine(destinationDirectory, Path.GetFileName(fakeCommandHostPath));
    }

    private static async Task<string> CreateFailingWorkingDirectoryShadowAsync(string workingDirectory, string command)
    {
        var captureFile = Path.Combine(workingDirectory, $"{command}-shadow-invoked.txt");
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(
                Path.Combine(workingDirectory, $"{command}.cmd"),
                $$"""
                @echo off
                type nul > "{{captureFile}}"
                exit /b 1
                """);
        }

        return captureFile;
    }

    private static async Task CreateFakeAspireCliWithVersionAsync(string fakeCliDirectory, string version)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "aspire.cmd"), $$"""
                @echo off
                if "%~1"=="--version" (
                    echo {{version}}
                    exit /b 0
                )
                exit /b 42
                """);

            return;
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, ($$"""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                echo "{{version}}"
                exit 0
            fi
            exit 42
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task CreateFakeAspireCliWithVersionAndLargeStdErrAsync(string fakeCliDirectory, string version)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "aspire.cmd"), $$"""
                @echo off
                if "%~1"=="--version" (
                    for /L %%i in (1,1,4096) do echo stderr-padding-abcdefghijklmnopqrstuvwxyz-0123456789 1>&2
                    echo {{version}}
                    exit /b 0
                )
                exit /b 0
                """);

            return;
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, ($$"""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                i=0
                while [ "$i" -lt 4096 ]; do
                    echo "stderr-padding-abcdefghijklmnopqrstuvwxyz-0123456789" >&2
                    i=$((i + 1))
                done
                echo "{{version}}"
                exit 0
            fi
            exit 0
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task CreateFakeAspireCliThatHangsOnVersionAsync(string fakeCliDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "aspire.cmd"), """
                @echo off
                if "%~1"=="--version" (
                    :loop
                    ping -n 2 127.0.0.1 > nul
                    goto loop
                )
                exit /b 0
                """);

            return;
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, ("""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                while true; do
                    sleep 1
                done
            fi
            exit 0
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task CreateFakeAspireCliThatHangsOnSetupAsync(string fakeCliDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "aspire.cmd"), """
                @echo off
                if "%~1"=="--version" (
                    echo 13.5.0
                    exit /b 0
                )
                if "%~1"=="setup" (
                    :loop
                    ping -n 2 127.0.0.1 > nul
                    goto loop
                )
                exit /b 0
                """);

            return;
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, ("""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                echo "13.5.0"
                exit 0
            fi
            if [ "$1" = "setup" ]; then
                while true; do
                    sleep 1
                done
            fi
            exit 0
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task CreateFakeAspireCliThatFailsVersionAsync(string fakeCliDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(fakeCliDirectory, "aspire.cmd"), """
                @echo off
                if "%~1"=="--version" (
                    exit /b 1
                )
                type nul > "%ASPIRE_TEST_CAPTURE_PATH%"
                :loop
                if "%~1"=="" exit /b 0
                >> "%ASPIRE_TEST_CAPTURE_PATH%" echo %~1
                shift
                goto loop
                """);

            return;
        }

        var aspirePath = Path.Combine(fakeCliDirectory, "aspire");
        await File.WriteAllTextAsync(aspirePath, ("""
            #!/bin/sh
            if [ "$1" = "--version" ]; then
                exit 1
            fi
            printf '%s\n' "$@" > "$ASPIRE_TEST_CAPTURE_PATH"
            """).ReplaceLineEndings("\n"));
        File.SetUnixFileMode(aspirePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void AssertDashboardAndOrchestrationReferences(string[] packageReferences)
    {
        var dashboardReference = Assert.Single(packageReferences, static packageReference => packageReference.StartsWith("Aspire.Dashboard.Sdk.", StringComparison.Ordinal));
        var orchestrationReference = Assert.Single(packageReferences, static packageReference => packageReference.StartsWith("Aspire.Hosting.Orchestration.", StringComparison.Ordinal));

        var dashboardRid = GetPackageRid(dashboardReference, "Aspire.Dashboard.Sdk.");
        var orchestrationRid = GetPackageRid(orchestrationReference, "Aspire.Hosting.Orchestration.");

        Assert.Equal(dashboardRid, orchestrationRid);
        Assert.Contains(dashboardRid, s_supportedRids);
        Assert.Equal($"Aspire.Dashboard.Sdk.{dashboardRid}=13.4.0", dashboardReference);
        Assert.Equal($"Aspire.Hosting.Orchestration.{dashboardRid}=13.4.0", orchestrationReference);
    }

    private static string GetAspireRuntimeIdentifierToolPath()
    {
        // The path to the locally-built RID tool is baked into the test assembly via AssemblyMetadata
        // so the test can locate it regardless of the configuration the test was built with.
        var assembly = typeof(AppHostSdkTargetsTests).Assembly;
        var toolPath = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => string.Equals(a.Key, "AspireRuntimeIdentifierToolPath", StringComparison.Ordinal))
            .Value;
        Assert.False(string.IsNullOrEmpty(toolPath), "AspireRuntimeIdentifierToolPath assembly metadata is not set.");
        Assert.True(File.Exists(toolPath), $"Aspire.RuntimeIdentifier.Tool was not built at '{toolPath}'. Build the test project to produce it.");
        return toolPath!;
    }

    private static string GetAspireHostingTasksAssemblyPath()
    {
        var assembly = typeof(AppHostSdkTargetsTests).Assembly;
        var taskAssemblyPath = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => string.Equals(a.Key, "AspireHostingTasksAssemblyPath", StringComparison.Ordinal))
            .Value;
        Assert.False(string.IsNullOrEmpty(taskAssemblyPath), "AspireHostingTasksAssemblyPath assembly metadata is not set.");
        Assert.True(File.Exists(taskAssemblyPath), $"Aspire.Hosting.Tasks was not built at '{taskAssemblyPath}'. Build the test project to produce it.");
        return taskAssemblyPath!;
    }

    private static async Task<string?> FindFullFrameworkMSBuildAsync()
    {
        var vswherePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio",
            "Installer",
            "vswhere.exe");
        if (!File.Exists(vswherePath))
        {
            return null;
        }

        var result = await RunProcessWithArgumentsAsync(
            vswherePath,
            Path.GetDirectoryName(vswherePath)!,
            ["-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\**\Bin\MSBuild.exe"],
            environment: null,
            TimeSpan.FromSeconds(30));
        if (result.ExitCode != 0)
        {
            return null;
        }

        return result.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(File.Exists);
    }

    private static string GetAssemblyMetadataPath(string metadataName)
    {
        var path = typeof(AppHostSdkTargetsTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => string.Equals(a.Key, metadataName, StringComparison.Ordinal))
            .Value;
        Assert.False(string.IsNullOrEmpty(path), $"{metadataName} assembly metadata is not set.");
        Assert.True(File.Exists(path), $"The file specified by {metadataName} was not built at '{path}'.");
        return path!;
    }

    private static string GetPackageRid(string packageReference, string prefix)
    {
        var equalsIndex = packageReference.IndexOf('=');
        Assert.True(equalsIndex > prefix.Length, $"Package reference '{packageReference}' did not contain a RID.");

        return packageReference[prefix.Length..equalsIndex];
    }

    private static string GetExpectedAspireRunCommand(string aspireCliPath)
        => OperatingSystem.IsWindows() && IsWindowsCommandShim(aspireCliPath) ? "cmd" : aspireCliPath;

    private static string GetExpectedDnxRunCommand(string dnxPath)
        => OperatingSystem.IsWindows() ? Path.Combine(Path.GetDirectoryName(dnxPath)!, "dotnet.exe") : dnxPath;

    private static string GetExpectedAspireRunArguments(string aspireCliPath, RunHookProject project, string? extraArguments = null)
        => GetExpectedAspireRunArguments(aspireCliPath, project.ProjectFile, extraArguments);

    private static string GetExpectedAspireRunArguments(string aspireCliPath, string projectPath, string? extraArguments = null)
    {
        var prefix = OperatingSystem.IsWindows() && IsWindowsCommandShim(aspireCliPath)
            ? $"/D /V:OFF /C {Regex.Replace(aspireCliPath, """[ \t()[\]{}!^`<>&|;,+="~@]""", "^$0")} "
            : string.Empty;
        var arguments = $"{prefix}run --project \"{projectPath}\" --no-build --";

        return string.IsNullOrEmpty(extraArguments) ? arguments : $"{arguments} {extraArguments}";
    }

    private static string GetExpectedExplicitAspireRunArguments(RunHookProject project, string? extraArguments = null)
    {
        var arguments = $"run --project \"{project.ProjectFile}\" --no-build --";

        return string.IsNullOrEmpty(extraArguments) ? arguments : $"{arguments} {extraArguments}";
    }

    private static string GetExpectedDnxRunArguments(string dnxPath, RunHookProject project, string? extraArguments = null, bool pinned = true)
    {
        var prefix = OperatingSystem.IsWindows()
            ? $"exec \"{Path.Combine(Path.GetDirectoryName(dnxPath)!, "sdk", AspireCliVersion, "dotnet.dll")}\" dnx "
            : string.Empty;
        var packageReference = pinned ? $"aspire.cli@{AspireCliVersion}" : "aspire.cli";
        var arguments = $"{prefix}--yes {packageReference} -- run --project \"{project.ProjectFile}\" --no-build --";

        return string.IsNullOrEmpty(extraArguments) ? arguments : $"{arguments} {extraArguments}";
    }

    private static bool IsWindowsCommandShim(string path)
        => path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private static string GetExpectedWindowsCommandShimRunArguments(RunHookProject project, string cliPath, string? extraArguments = null)
    {
        var escapedCliPath = Regex.Replace(cliPath, """[ \t()[\]{}!^`<>&|;,+="~@]""", "^$0");
        var arguments = $"/D /V:OFF /C {escapedCliPath} run --project \"{project.ProjectFile}\" --no-build --";

        return string.IsNullOrEmpty(extraArguments) ? arguments : $"{arguments} {extraArguments}";
    }

    private static void AssertUsesExplicitAspireCli(
        Dictionary<string, string> properties,
        RunHookProject project,
        string cliPath,
        string? expectedArguments = null)
    {
        if (OperatingSystem.IsWindows()
            && (cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Equal("cmd", properties["RunCommand"]);
            Assert.Equal(GetExpectedWindowsCommandShimRunArguments(project, cliPath, expectedArguments), properties["RunArguments"]);
            return;
        }

        Assert.Equal(cliPath, properties["RunCommand"]);
        Assert.Equal(GetExpectedExplicitAspireRunArguments(project, expectedArguments), properties["RunArguments"]);
    }

    private static void AssertUsesDotNetRun(Dictionary<string, string> properties, RunHookProject project, string expectedArguments = "")
    {
        Assert.Equal(GetExpectedDotNetRunCommand(project), properties["RunCommand"]);
        Assert.Equal(expectedArguments, properties["RunArguments"]);
        Assert.Equal(project.ProjectDirectory, properties["RunWorkingDirectory"]);
    }

    private static string GetPinnedDnxLayoutDirectory(string aspireHome, string version = AspireCliVersion)
        => Path.Combine(aspireHome, "dnx", "aspire.cli", version);

    private static void AssertCliBundleExists(string aspireHome, string output)
    {
        Assert.True(
            File.Exists(Path.Combine(aspireHome, "bundle", "dcp", OperatingSystem.IsWindows() ? "dcp.exe" : "dcp")),
            output);
        Assert.True(
            File.Exists(Path.Combine(aspireHome, "bundle", "managed", OperatingSystem.IsWindows() ? "aspire-managed.exe" : "aspire-managed")),
            output);
    }

    private static string GetExpectedDotNetRunCommand(RunHookProject project)
    {
        var executableName = OperatingSystem.IsWindows() ? "AppHost.exe" : "AppHost";

        return Path.Combine(project.ProjectDirectory, "bin", "Debug", "net10.0", executableName);
    }

    private static string GetPathEnvironmentVariableName() => OperatingSystem.IsWindows() ? "Path" : "PATH";

    private static Dictionary<string, string> CreatePathEnvironment(string directory, bool includeCurrentPath = true)
    {
        var pathEnvironmentVariable = GetPathEnvironmentVariableName();
        var path = includeCurrentPath
            ? $"{directory}{Path.PathSeparator}{Environment.GetEnvironmentVariable(pathEnvironmentVariable)}"
            : directory;

        return new Dictionary<string, string>
        {
            [pathEnvironmentVariable] = path
        };
    }

    private static string CreatePathWithoutAspire(params string[] firstDirectories)
        => CreatePathWithoutCommand(firstDirectories, "aspire");

    private static string CreatePathWithoutDnx(params string[] firstDirectories)
        => CreatePathWithoutCommand(firstDirectories, "dnx");

    private static string CreatePathWithoutCommand(string[] firstDirectories, string commandName)
    {
        var pathEnvironmentVariable = GetPathEnvironmentVariableName();
        var currentPath = Environment.GetEnvironmentVariable(pathEnvironmentVariable) ?? string.Empty;
        var pathDirectories = currentPath
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(directory => !ContainsCommand(directory, commandName));

        return string.Join(Path.PathSeparator, firstDirectories.Concat(pathDirectories));
    }

    private static bool ContainsCommand(string directory, string commandName)
    {
        var executableNames = OperatingSystem.IsWindows()
            ? new[] { $"{commandName}.exe", $"{commandName}.cmd", $"{commandName}.bat", commandName }
            : [commandName];

        return executableNames.Any(executableName => File.Exists(Path.Combine(directory.Trim().Trim('"'), executableName)));
    }

    private static async Task<(int ExitCode, string Output)> RunDotNetAsync(string workingDirectory, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        });

        Assert.NotNull(process);

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet {arguments} timed out after 3 minutes.");
        }

        var output = await outputTask;
        var error = await errorTask;

        return (process.ExitCode, output + error);
    }

    private static Task<DotNetResult> RunDotNetWithArgumentsAsync(string workingDirectory, string[] arguments, IDictionary<string, string>? environment = null)
        => RunProcessWithArgumentsAsync("dotnet", workingDirectory, arguments, environment, TimeSpan.FromMinutes(3));

    private static async Task<DotNetResult> RunProcessWithArgumentsAsync(
        string fileName,
        string workingDirectory,
        string[] arguments,
        IDictionary<string, string>? environment,
        TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };

        startInfo.Environment["MSBUILDTERMINALLOGGER"] = "false";

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = Process.Start(startInfo);

        Assert.NotNull(process);

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeout);

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} timed out after {timeout}.");
        }

        return new DotNetResult(process.ExitCode, await outputTask, await errorTask);
    }

    private static Process? TryGetProcessById(int processId)
    {
        try
        {
            return Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string GetRepoRoot()
    {
        var directory = AppContext.BaseDirectory;

        while (directory is not null && !Directory.Exists(Path.Combine(directory, ".git")) && !File.Exists(Path.Combine(directory, ".git")))
        {
            directory = Directory.GetParent(directory)?.FullName;
        }

        return directory ?? throw new InvalidOperationException("Could not find repository root.");
    }

    private sealed record RunHookProject(string ProjectDirectory, string ProjectFile);

    private sealed record DotNetResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string Output => StandardOutput + StandardError;
    }

    /// <summary>
    /// A hermetic setup for Aspire.Hosting.Dotnet.Watch.Payload.targets: a NuGet package root with fake watcher packages,
    /// fake watch host and evaluation adapter projects and their outputs, and a project that imports the targets with the
    /// watcher items of Aspire.Hosting.Dotnet.csproj.
    /// </summary>
    private sealed class DotnetWatchPayloadFixture
    {
        public const string RuntimeConfigFileName = "Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json";
        public const string VersionsRuntimeConfigFileName = "Microsoft.DotNet.HotReload.Watch.Aspire.versions.runtimeconfig.json";

        // The files of an upstream watcher package's tools/<tfm>/any/ folder, apart from its satellite assemblies.
        public static readonly string[] UpstreamFiles =
        [
            "DotnetToolSettings.xml",
            "Microsoft.CodeAnalysis.dll",
            "Microsoft.DotNet.HotReload.Watch.Aspire.deps.json",
            "Microsoft.DotNet.HotReload.Watch.Aspire.dll",
            "Microsoft.DotNet.HotReload.Watch.Aspire.pdb",
            RuntimeConfigFileName,
            "hotreload/net10.0/Microsoft.Extensions.DotNetDeltaApplier.dll",
            "hotreload/net6.0/Microsoft.AspNetCore.Watch.BrowserRefresh.dll",
            "hotreload/net6.0/Microsoft.Extensions.DotNetDeltaApplier.dll",
        ];

        // The watch host's output files that ship.
        public static readonly string[] WatchHostOutputFiles =
        [
            "Aspire.Hosting.Dotnet.WatchHost.deps.json",
            "Aspire.Hosting.Dotnet.WatchHost.dll",
            "Aspire.Hosting.Dotnet.WatchHost.runtimeconfig.json",
            "Microsoft.Extensions.Logging.Abstractions.dll",
        ];

        // The project evaluation adapter's files that ship next to the watch host. The adapter runs on the runtime and
        // MSBuild of the SDK whose projects it evaluates, so its own deps.json and runtimeconfig.json do not ship.
        public static readonly string[] EvaluationAdapterFiles =
        [
            "Aspire.Hosting.Dotnet.WatchEvaluation.dll",
            "Aspire.Hosting.Dotnet.WatchEvaluation.proj",
        ];

        // The files of the watch host folder.
        public static readonly string[] WatchHostFiles = [.. WatchHostOutputFiles, .. EvaluationAdapterFiles];

        private static readonly string[] s_satelliteFiles = ["de/Microsoft.CodeAnalysis.resources.dll", "zh-Hant/Microsoft.CodeAnalysis.resources.dll"];

        private readonly string _projectDirectory;
        private readonly string _watchHostProject;
        private readonly string _evaluationProject;

        public DotnetWatchPayloadFixture(string root)
        {
            // No trailing separator, which the targets must not assume.
            NuGetPackageRoot = Path.Combine(root, "nuget");
            ToolsLayoutDirectory = Path.Combine(root, "layout", "dotnet-watch");
            WatchHostLayoutDirectory = Path.Combine(root, "layout", "dotnet-watch-host");
            _projectDirectory = Path.Combine(root, "Aspire.Hosting.Dotnet");
            Directory.CreateDirectory(_projectDirectory);

            // The watch host's output also has files that do not ship: its documentation file and the runtimeconfig.dev.json
            // that points at the build machine's NuGet cache.
            var watchHostOutput = Path.Combine(root, "watch-host", "bin");
            Directory.CreateDirectory(watchHostOutput);
            foreach (var file in WatchHostOutputFiles.Append("Aspire.Hosting.Dotnet.WatchHost.runtimeconfig.dev.json").Append("Aspire.Hosting.Dotnet.WatchHost.xml"))
            {
                File.WriteAllText(Path.Combine(watchHostOutput, file), file);
            }

            _watchHostProject = Path.Combine(root, "watch-host", "WatchHost.proj");
            File.WriteAllText(_watchHostProject,
                $$"""
                <Project>
                  <Target Name="GetTargetPath" Returns="{{SecurityElement.Escape(Path.Combine(watchHostOutput, "Aspire.Hosting.Dotnet.WatchHost.dll"))}}" />
                </Project>
                """);

            var evaluationOutput = Path.Combine(root, "watch-evaluation", "bin");
            Directory.CreateDirectory(evaluationOutput);
            string[] unshippedEvaluationFiles =
            [
                "Aspire.Hosting.Dotnet.WatchEvaluation.deps.json",
                "Aspire.Hosting.Dotnet.WatchEvaluation.runtimeconfig.json",
                "Aspire.Hosting.Dotnet.WatchEvaluation.xml",
            ];
            foreach (var file in EvaluationAdapterFiles.Concat(unshippedEvaluationFiles))
            {
                File.WriteAllText(Path.Combine(evaluationOutput, file), file);
            }

            _evaluationProject = Path.Combine(root, "watch-evaluation", "WatchEvaluation.proj");
            File.WriteAllText(_evaluationProject,
                $$"""
                <Project>
                  <Target Name="GetTargetPath" Returns="{{SecurityElement.Escape(Path.Combine(evaluationOutput, "Aspire.Hosting.Dotnet.WatchEvaluation.dll"))}}" />
                </Project>
                """);
        }

        public string NuGetPackageRoot { get; }

        public string ToolsLayoutDirectory { get; }

        public string WatchHostLayoutDirectory { get; }

        /// <summary>
        /// Writes a restored watcher package whose runtimeconfig requires <paramref name="frameworkVersion"/> of both shared
        /// frameworks, unless <paramref name="runtimeConfig"/> replaces it, and returns its tools/&lt;tfm&gt;/any/ folder.
        /// </summary>
        public string AddPackage(string version, string frameworkVersion, string? runtimeConfig = null)
        {
            var major = version[..version.IndexOf('.')];
            var directory = Path.Combine(NuGetPackageRoot, "microsoft.dotnet.hotreload.watch.aspire", version, "tools", $"net{major}.0", "any");
            foreach (var file in UpstreamFiles.Concat(s_satelliteFiles))
            {
                var path = Path.Combine(directory, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file);
            }

            // The shape that the SDK writes for the watcher, for example for 11.0.101.
            File.WriteAllText(Path.Combine(directory, RuntimeConfigFileName), runtimeConfig ??
                $$"""
                {
                  "runtimeOptions": {
                    "tfm": "net{{major}}.0",
                    "frameworks": [
                      {
                        "name": "Microsoft.NETCore.App",
                        "version": "{{frameworkVersion}}"
                      },
                      {
                        "name": "Microsoft.AspNetCore.App",
                        "version": "{{frameworkVersion}}"
                      }
                    ],
                    "configProperties": {
                      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,
                      "System.CommandLine.ExecutableName": "Microsoft.DotNet.HotReload.Watch.Aspire"
                    }
                  }
                }
                """);
            return directory;
        }

        /// <summary>
        /// Returns a .NET 10 watcher runtimeconfig with the given <c>frameworks</c> array content.
        /// </summary>
        public static string CreateRuntimeConfig(string frameworks) =>
            $$"""
            {
              "runtimeOptions": {
                "tfm": "net10.0",
                "frameworks": [ {{frameworks}} ],
                "configProperties": { "System.Reflection.Metadata.MetadataUpdater.IsSupported": false }
              }
            }
            """;

        /// <summary>
        /// Writes the project that imports the payload targets and returns its path: an SDK project that can be packed, or
        /// a plain project whose Build target lays the payloads out under <see cref="ToolsLayoutDirectory"/> and
        /// <see cref="WatchHostLayoutDirectory"/>.
        /// </summary>
        public async Task<string> WriteProjectAsync(IReadOnlyList<(int Major, string Version)> pins, bool sdkProject)
        {
            var payloadTargets = Path.Combine(GetRepoRoot(), "src", "Aspire.Hosting.Dotnet", "build", "Aspire.Hosting.Dotnet.Watch.Payload.targets");
            var payloadItems = string.Join(
                Environment.NewLine,
                pins.Select(static pin => $"""    <_AspireDotnetWatchPayload Include="{pin.Major}" SdkMajor="{pin.Major}" Version="{pin.Version}" ToolTargetFramework="net{pin.Major}.0" />"""));
            var commonProperties =
                $"""
                    <NuGetPackageRoot>{SecurityElement.Escape(NuGetPackageRoot)}</NuGetPackageRoot>
                    <AspireDotnetWatchToolTargetFramework>net10.0</AspireDotnetWatchToolTargetFramework>
                    <_AspireDotnetWatchHostProject>{SecurityElement.Escape(_watchHostProject)}</_AspireDotnetWatchHostProject>
                    <_AspireDotnetWatchEvaluationProject>{SecurityElement.Escape(_evaluationProject)}</_AspireDotnetWatchEvaluationProject>
                """;

            // The SDK project targets the SDK's own framework, whose reference pack ships with the SDK, so restoring it
            // downloads nothing.
            var project = sdkProject
                ? $$"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>$(BundledNETCoreAppTargetFramework)</TargetFramework>
                        <PackageId>Fake.Aspire.Hosting.Dotnet</PackageId>
                        <Version>1.0.0</Version>
                        <EnableDefaultItems>false</EnableDefaultItems>
                    {{commonProperties}}
                      </PropertyGroup>
                      <ItemGroup>
                    {{payloadItems}}
                      </ItemGroup>
                      <Import Project="{{SecurityElement.Escape(payloadTargets)}}" />
                    </Project>
                    """
                : $$"""
                    <Project>
                      <PropertyGroup>
                        <IntermediateOutputPath>obj/</IntermediateOutputPath>
                        <AspireDotnetWatchToolsDir>{{SecurityElement.Escape(ToolsLayoutDirectory)}}</AspireDotnetWatchToolsDir>
                        <AspireDotnetWatchHostDir>{{SecurityElement.Escape(WatchHostLayoutDirectory)}}</AspireDotnetWatchHostDir>
                    {{commonProperties}}
                      </PropertyGroup>
                      <ItemGroup>
                    {{payloadItems}}
                      </ItemGroup>
                      <Import Project="{{SecurityElement.Escape(payloadTargets)}}" />
                      <!-- Stands in for the SDK's Build target, around which the payload targets check the pins and lay the
                           payloads out. -->
                      <Target Name="Build" />
                    </Project>
                    """;

            var projectFile = Path.Combine(_projectDirectory, sdkProject ? "Aspire.Hosting.Dotnet.csproj" : "Aspire.Hosting.Dotnet.proj");
            await File.WriteAllTextAsync(projectFile, project);
            return projectFile;
        }
    }
}