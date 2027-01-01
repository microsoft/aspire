// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Caching;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Aspire.Tests;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Sockets;

namespace Aspire.Cli.Tests.DotNet;

public class DotNetCliRunnerTests(ITestOutputHelper outputHelper)
{
    private static Aspire.Cli.CliExecutionContext CreateExecutionContext(DirectoryInfo workingDirectory)
    {
        return TestExecutionContextHelper.CreateExecutionContext(workingDirectory);
    }

    private static string GetDotNetExecutablePath()
    {
        // Launch the same dotnet host that is running the tests. `dotnet test` sets DOTNET_HOST_PATH to
        // the muxer it was started with (e.g. the repo-local .dotnet/dotnet). Falling back to `dotnet`
        // on PATH can pick up a system installation while inheriting the runner's repo-local MSBuild
        // environment (MSBuildExtensionsPath, MSBuildSDKsPath), and the mixed child `dotnet msbuild`
        // fails with MSB4216/MSB4027.
        var dotnetHostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(dotnetHostPath) && File.Exists(dotnetHostPath))
        {
            return dotnetHostPath;
        }

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            return Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        }

        // Direct test-executable invocation may set neither variable. Resolve the host from
        // the loaded runtime so SDK paths derived from it remain absolute, not relative to a workspace.
        return Path.GetFullPath(Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReadRestoreConfiguration_DoesNotRunLegacyValidationBeforeCandidateRestore(
        bool fileBased, bool hasConfiguredSources)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot;
        var validationTargets = Path.Combine(root.FullName, "LegacySdk.targets");
        // Older Aspire SDKs validate the AppHost reference before CollectPackageReferences.
        // An update must be able to inspect policy before repairing that reference.
        await File.WriteAllTextAsync(validationTargets, """
            <Project>
              <Target Name="LegacyAppHostValidation" BeforeTargets="CollectPackageReferences">
                <Error Text="Legacy SDK validation requires an AppHost package reference." />
              </Target>
            </Project>
            """);
        var projectFile = new FileInfo(Path.Combine(root.FullName, fileBased ? "apphost.cs" : "AppHost.csproj"));
        var sources = hasConfiguredSources ? "https://custom.example/v3/index.json" : string.Empty;
        await File.WriteAllTextAsync(projectFile.FullName, fileBased
            ? $$"""
                #:property CustomAfterMicrosoftCommonTargets={{MSBuildEscaping.Escape(validationTargets)}}
                #:property RestoreSources={{sources}}
                #:property DisableImplicitFrameworkReferences=true
                #:property PublishAot=false
                #:property PublishTrimmed=false
                #:property SelfContained=false
                #:property UseAppHost=false
                Console.WriteLine("Candidate");
                """
            : $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                    <RestoreSources>{{sources}}</RestoreSources>
                    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                  </PropertyGroup>
                  <Import Project="{{MSBuildEscaping.Escape(validationTargets)}}" />
                </Project>
                """);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ =>
                new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<CliChildProcessFactory>.Instance);
        }).BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();

        var settings = await DotNetRestoreConfiguration.ReadAsync(
            runner, projectFile, TestContext.Current.CancellationToken);

        Assert.Equal(fileBased ? projectFile.FullName + ".csproj" : projectFile.FullName, settings.ProjectIdentity);
        Assert.Equal(!hasConfiguredSources, settings.UsesAmbientConfiguration);
        Assert.Equal(hasConfiguredSources ? ["RestoreSources"] : [], settings.ConfigurationOverrides);
        Assert.Equal("NuGet.targets", Path.GetFileName(settings.RestoreTargets));

        var output = new ConcurrentQueue<string>();
        var restoreExitCode = await runner.RestoreAsync(projectFile, new DotNetCliOptions
        {
            StandardOutputCallback = output.Enqueue,
            StandardErrorCallback = output.Enqueue
        }, TestContext.Current.CancellationToken);

        Assert.NotEqual(0, restoreExitCode);
        Assert.Contains(output, line => line.Contains(
            "Legacy SDK validation requires an AppHost package reference.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReadRestoreConfiguration_AdditionalProjectSourcesDoNotOverrideConfiguration(
        bool fileBased, bool hasConfiguredSources)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var libraryPacks = workspace.CreateDirectory("library-packs");
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, fileBased ? "apphost.cs" : "AppHost.csproj"));
        var sources = hasConfiguredSources ? "https://custom.example/v3/index.json" : string.Empty;
        // Point the real SDK's offline-cache import at an isolated folder so the test
        // exercises its implicit source without changing the installed SDK.
        await File.WriteAllTextAsync(projectFile.FullName, fileBased
            ? $$"""
                #:property _WorkloadLibraryPacksFolder={{MSBuildEscaping.Escape(libraryPacks.FullName)}}
                #:property DisableImplicitLibraryPacksFolder=false
                #:property RestoreAdditionalProjectSources={{sources}}
                #:property DisableImplicitFrameworkReferences=true
                #:property PublishAot=false
                #:property PublishTrimmed=false
                #:property SelfContained=false
                #:property UseAppHost=false
                Console.WriteLine("Candidate");
                """
            : $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                    <_WorkloadLibraryPacksFolder>{{MSBuildEscaping.Escape(libraryPacks.FullName)}}</_WorkloadLibraryPacksFolder>
                    <DisableImplicitLibraryPacksFolder>false</DisableImplicitLibraryPacksFolder>
                    <RestoreAdditionalProjectSources>{{sources}}</RestoreAdditionalProjectSources>
                    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                  </PropertyGroup>
                </Project>
                """);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ =>
                new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<CliChildProcessFactory>.Instance);
        }).BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var cancellationToken = TestContext.Current.CancellationToken;
        var (exitCode, output) = await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            items: [],
            properties: ["RestoreAdditionalProjectSources"],
            targets: [],
            new DotNetCliOptions { NoRestore = true, ExcludeRestorePackageImports = true },
            cancellationToken);

        Assert.Equal(0, exitCode);
        Assert.NotNull(output);
        using (output)
        {
            Assert.Equal($"{sources};{libraryPacks.FullName}",
                output.RootElement.GetProperty("Properties").GetProperty("RestoreAdditionalProjectSources").GetString());
        }

        var settings = await DotNetRestoreConfiguration.ReadAsync(runner, projectFile, cancellationToken);

        Assert.True(settings.UsesAmbientConfiguration);
        Assert.Empty(settings.ConfigurationOverrides);

        var (afterExitCode, afterOutput) = await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            items: [],
            properties: ["RestoreAdditionalProjectSources"],
            targets: [],
            new DotNetCliOptions { NoRestore = true, ExcludeRestorePackageImports = true },
            cancellationToken);
        Assert.Equal(0, afterExitCode);
        Assert.NotNull(afterOutput);
        using (afterOutput)
        {
            Assert.Equal($"{sources};{libraryPacks.FullName}",
                afterOutput.RootElement.GetProperty("Properties").GetProperty("RestoreAdditionalProjectSources").GetString());
        }
    }

    [Theory]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, true, false, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, true, true, false, true)]
    public async Task CandidateRestore_AcquiresSdkAndRestoresUpdatedVersionsBeforePersisting(
        bool fileBased, bool childOwnPolicy, bool customChildTargets, bool escapedPath, bool isolated)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = escapedPath ? workspace.CreateDirectory("app ('literal')%@$") : workspace.WorkspaceRoot;
        var oldFeed = workspace.CreateDirectory("old-feed");
        var newFeed = workspace.CreateDirectory("new-feed");
        var childFeed = workspace.CreateDirectory("child-feed");
        var rootCache = workspace.CreateDirectory("root-cache");
        var childCache = workspace.CreateDirectory("child-cache");
        var suffix = Guid.NewGuid().ToString("N");
        var rootPackage = $"Aspire.UpdateGraph.Root.{suffix}";
        var childPackage = $"Aspire.UpdateGraph.Child.{suffix}";
        var sdkVersion = $"9.4.2-native-{suffix}";
        NuGetTestHelper.CreatePackage(oldFeed, rootPackage, "1.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        NuGetTestHelper.CreatePackage(newFeed, rootPackage, "2.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        NuGetTestHelper.CreatePackage(newFeed, childPackage, "1.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        NuGetTestHelper.CreatePackage(childFeed, childPackage, "1.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        NuGetTestHelper.CreatePackage(newFeed, "Aspire.AppHost.Sdk", sdkVersion, new Dictionary<string, string>
        {
            ["lib/net99.0/_._"] = "",
            ["Sdk/Sdk.props"] = """<Project><Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" /></Project>""",
            ["Sdk/Sdk.targets"] = """<Project><Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" /></Project>"""
        });
        var configFile = new FileInfo(Path.Combine(root.FullName, "NuGet.Config"));
        await File.WriteAllTextAsync(configFile.FullName, $$"""
            <configuration>
              <packageSources><clear /><add key="old" value="{{oldFeed.FullName}}" /></packageSources>
              <packageSourceMapping><clear /><packageSource key="old"><package pattern="Aspire*" /></packageSource></packageSourceMapping>
              <config><add key="globalPackagesFolder" value="{{rootCache.FullName}}" /></config>
            </configuration>
            """);
        var originalConfig = await File.ReadAllBytesAsync(configFile.FullName);
        var (versionExitCode, versionOutput, versionError) = await RunNativeDotNetAsync(root, null, ["--version"]);
        Assert.True(versionExitCode == 0, versionOutput + versionError);
        var sdkDirectory = Path.Combine(Path.GetDirectoryName(GetDotNetExecutablePath())!, "sdk", versionOutput.Trim());
        var childDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, "child"));
        var childFile = new FileInfo(Path.Combine(childDirectory.FullName, "Child.csproj"));
        var childTargets = customChildTargets ? Path.Combine(childDirectory.FullName, "Custom;NuGet.targets") : string.Empty;
        if (customChildTargets)
        {
            await File.WriteAllTextAsync(childTargets, $$"""
                <Project>
                  <Import Project="{{MSBuildEscaping.Escape(Path.Combine(sdkDirectory, "NuGet.targets"))}}" />
                  <Target Name="CheckCustomNuGetTargets" BeforeTargets="_GetRestoreSettings">
                    <WriteLinesToFile File="$(MSBuildProjectDirectory)/custom-targets-ran" Lines="preserved" Overwrite="true" />
                  </Target>
                </Project>
                """);
        }
        await File.WriteAllTextAsync(childFile.FullName, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework><RestorePackagesPath>{{childCache.FullName}}</RestorePackagesPath><DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences><NuGetRestoreTargets>{{MSBuildEscaping.Escape(childTargets)}}</NuGetRestoreTargets></PropertyGroup>
              <ItemGroup><PackageReference Include="{{childPackage}}" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        if (childOwnPolicy)
        {
            await File.WriteAllTextAsync(Path.Combine(childDirectory.FullName, "NuGet.Config"), $$"""
                <configuration>
                  <packageSources><clear /><add key="child" value="{{childFeed.FullName}}" /></packageSources>
                  <packageSourceMapping><clear /><packageSource key="child"><package pattern="Aspire*" /></packageSource></packageSourceMapping>
                </configuration>
                """);
        }
        var projectFile = new FileInfo(Path.Combine(root.FullName, fileBased ? "apphost.cs" : "Root.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, fileBased
            ? $$"""
                #:sdk Aspire.AppHost.Sdk@{{sdkVersion}}
                #:package {{rootPackage}}@2.0.0
                #:property RestorePackagesPath={{MSBuildEscaping.Escape(rootCache.FullName)}}
                #:property DisableImplicitFrameworkReferences=true
                #:property PublishAot=false
                #:property PublishTrimmed=false
                #:property SelfContained=false
                #:property UseAppHost=false
                Console.WriteLine("Candidate");
                """
            : $$"""
                <Project Sdk="Aspire.AppHost.Sdk/{{sdkVersion}}">
                  <PropertyGroup><TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework><RestorePackagesPath>{{MSBuildEscaping.Escape(rootCache.FullName)}}</RestorePackagesPath><DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences><RestorePackagesWithLockFile>true</RestorePackagesWithLockFile></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="{{rootPackage}}" Version="2.0.0" />
                    <ProjectReference Include="child/Child.csproj" />
                  </ItemGroup>
                </Project>
                """);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var nuGetService = NuGetTestHelper.CreateService();
        var channel = PackageChannel.CreateExplicitChannel(
            "daily", PackageChannelQuality.Both, [new("Aspire*", newFeed.FullName)],
            provider.GetRequiredService<INuGetPackageCache>(), new TestFeatures(), NullLogger.Instance);
        var configuration = nuGetService.BuildChannelConfiguration(
            root, "native-update", channel, null, null, TestContext.Current.CancellationToken);
        var candidate = await new DotNetAppHostNuGetConfigMerger(nuGetService).PrepareAsync(
            root, configuration, createIfMissing: true, globalPackagesFolder: null, TestContext.Current.CancellationToken);
        Assert.NotNull(candidate);
        var settings = new DotNetRestoreSettings(
            fileBased ? projectFile.FullName + ".csproj" : projectFile.FullName,
            Path.Combine(sdkDirectory, "NuGet.targets"), []);
        var isolatedDirectory = isolated ? workspace.CreateDirectory("validation") : null;
        var isolatedOutputDirectory = isolated ? isolatedDirectory!.CreateSubdirectory("restore-output") : null;
        var sdkCache = isolated ? Path.Combine(isolatedDirectory!.FullName, "packages") : nuGetService.GetGlobalPackagesFolder(root);
        var sdkPackageDirectory = Path.Combine(sdkCache, "aspire.apphost.sdk", sdkVersion);
        Assert.False(Directory.Exists(sdkPackageDirectory));
        var childRestoreTargets = childTargets;
        if (customChildTargets)
        {
            var (inspectionExitCode, inspectionOutput, inspectionError) = await RunNativeDotNetAsync(childDirectory, null,
                ["msbuild", childFile.FullName, "-getProperty:NuGetRestoreTargets", "-property:ExcludeRestorePackageImports=true"]);
            Assert.True(inspectionExitCode == 0, inspectionOutput + inspectionError);
            childRestoreTargets = inspectionOutput.Trim();
            Assert.Equal(childTargets, childRestoreTargets);
        }
        try
        {
            using (var preview = await DotNetAppHostRestorePreview.CreateAsync(
                nuGetService, candidate, settings, projectFile,
                fileBased ? new Dictionary<string, string>() : new Dictionary<string, string> { [childFile.FullName] = childRestoreTargets },
                isolatedOutputDirectory, TestContext.Current.CancellationToken))
            {
                await nuGetService.AcquirePackageAsync(
                    ("Aspire.AppHost.Sdk", sdkVersion), preview.RootConfiguration!, sdkCache,
                    bypassCaches: isolated, TestContext.Current.CancellationToken);
                Assert.True(File.Exists(Path.Combine(sdkPackageDirectory, "Sdk", "Sdk.props")));
                // SDK-only packages have no runtime-asset manifest to invalidate. A deleted
                // package directory must be acquired again rather than treated as cached.
                Directory.Delete(sdkPackageDirectory, recursive: true);
                await nuGetService.AcquirePackageAsync(
                    ("Aspire.AppHost.Sdk", sdkVersion), preview.RootConfiguration!, sdkCache,
                    bypassCaches: isolated, TestContext.Current.CancellationToken);
                Assert.True(File.Exists(Path.Combine(sdkPackageDirectory, "Sdk", "Sdk.props")));
                string[] restoreArguments =
                    ["restore", projectFile.FullName, $"-property:NuGetRestoreTargets={MSBuildEscaping.Escape(preview.TargetsFile.FullName)}"];
                if (isolated)
                {
                    restoreArguments = [.. restoreArguments, "--packages", sdkCache, "--no-http-cache", "--force"];
                }
                var (exitCode, stdout, stderr) = await RunNativeDotNetAsync(root, sdkCache, restoreArguments);
                Assert.True(exitCode == 0, stdout + stderr);
                Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configFile.FullName));
                if (isolated)
                {
                    Assert.False(Directory.Exists(Path.Combine(root.FullName, "obj")));
                    Assert.False(Directory.Exists(Path.Combine(childDirectory.FullName, "obj")));
                    Assert.False(File.Exists(Path.Combine(root.FullName, "packages.lock.json")));
                }
                if (!fileBased)
                {
                    var rootOutput = isolated ? FindRestoreOutput(isolatedOutputDirectory!, "Root.csproj") : Path.Combine(root.FullName, "obj");
                    var childOutput = isolated ? FindRestoreOutput(isolatedOutputDirectory!, "Child.csproj") : Path.Combine(childDirectory.FullName, "obj");
                    using var graph = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(rootOutput, "Root.csproj.nuget.dgspec.json")));
                    var projects = graph.RootElement.GetProperty("projects");
                    Assert.Equal([newFeed.FullName, oldFeed.FullName], projects.GetProperty(projectFile.FullName).GetProperty("restore").GetProperty("sources")
                        .EnumerateObject().Select(static source => source.Name).ToArray());
                    using var childGraph = JsonDocument.Parse(await File.ReadAllTextAsync(
                        Path.Combine(childOutput, "Child.csproj.nuget.dgspec.json")));
                    var childProject = childGraph.RootElement.GetProperty("projects").EnumerateObject().Single().Value;
                    string[] expectedChildSources = childOwnPolicy ? [childFeed.FullName] : [newFeed.FullName, oldFeed.FullName];
                    Assert.Equal(expectedChildSources, childProject.GetProperty("restore").GetProperty("sources")
                        .EnumerateObject().Select(static source => source.Name).ToArray());
                    Assert.Equal(isolated ? sdkCache : childCache.FullName,
                        childProject.GetProperty("restore").GetProperty("packagesPath").GetString()?.TrimEnd(Path.DirectorySeparatorChar));
                    if (isolated)
                    {
                        Assert.Empty(rootCache.EnumerateFileSystemInfos());
                        Assert.Empty(childCache.EnumerateFileSystemInfos());
                        Assert.True(File.Exists(Path.Combine(rootOutput, "project.assets.json")));
                        Assert.True(File.Exists(Path.Combine(childOutput, "project.assets.json")));
                        Assert.True(File.Exists(Path.Combine(rootOutput, "packages.lock.json")));
                    }
                    if (customChildTargets)
                    {
                        Assert.Equal("preserved" + Environment.NewLine,
                            await File.ReadAllTextAsync(Path.Combine(childDirectory.FullName, "custom-targets-ran")));
                    }
                }
            }
            if (isolated)
            {
                return;
            }
            await DotNetAppHostNuGetConfigMerger.ApplyAsync(candidate, TestContext.Current.CancellationToken);
            if (customChildTargets)
            {
                File.Delete(Path.Combine(childDirectory.FullName, "custom-targets-ran"));
            }
            var (nativeExitCode, nativeOutput, nativeError) = await RunNativeDotNetAsync(root, sdkCache, ["restore", projectFile.FullName]);
            Assert.True(nativeExitCode == 0, nativeOutput + nativeError);
            if (customChildTargets)
            {
                Assert.Equal("preserved" + Environment.NewLine,
                    await File.ReadAllTextAsync(Path.Combine(childDirectory.FullName, "custom-targets-ran")));
            }
        }
        finally
        {
            if (Directory.Exists(sdkPackageDirectory))
            {
                Directory.Delete(sdkPackageDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ChannelConfigWithoutMappings_RestoresFromAmbientAndSelectedFeeds()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var ambientFeed = workspace.CreateDirectory("ambient-feed");
        var selectedFeed = workspace.CreateDirectory("selected-feed");
        var cache = workspace.CreateDirectory("package-cache");
        var suffix = Guid.NewGuid().ToString("N");
        var integrationPackage = $"Aspire.SourceOnly.{suffix}";
        var dependencyPackage = $"Other.Dependency.{suffix}";
        var packageFiles = new Dictionary<string, string> { ["lib/net10.0/_._"] = "" };
        NuGetTestHelper.CreatePackage(selectedFeed, integrationPackage, "1.0.0", packageFiles);
        NuGetTestHelper.CreatePackage(ambientFeed, dependencyPackage, "1.0.0", packageFiles);
        var configPath = Path.Combine(workspace.Path, "NuGet.Config");
        await File.WriteAllTextAsync(configPath, $$"""
            <configuration>
              <packageSources><clear /><add key="company" value="{{ambientFeed.FullName}}" /></packageSources>
            </configuration>
            """);
        var project = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        await File.WriteAllTextAsync(project.FullName, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="{{integrationPackage}}" Version="1.0.0" />
                <PackageReference Include="{{dependencyPackage}}" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var service = NuGetTestHelper.CreateService();
        var channel = PackageChannel.CreateExplicitChannel(
            "daily", PackageChannelQuality.Both, [new("Aspire*", selectedFeed.FullName)],
            new FakeNuGetPackageCache(), new TestFeatures(), NullLogger.Instance);
        var configuration = service.BuildChannelConfiguration(
            workspace.WorkspaceRoot, "source-only", channel, null, null, TestContext.Current.CancellationToken);
        await new DotNetAppHostNuGetConfigMerger(service).CreateOrUpdateAsync(
            workspace.WorkspaceRoot, configuration, createIfMissing: true, globalPackagesFolder: null,
            confirmationCallback: null, TestContext.Current.CancellationToken);

        var (exitCode, stdout, stderr) = await RunNativeDotNetAsync(
            workspace.WorkspaceRoot, cache.FullName, ["restore", project.FullName]);

        Assert.True(exitCode == 0, stdout + stderr);
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "obj", "project.assets.json")));
        Assert.Equal([integrationPackage + "/1.0.0", dependencyPackage + "/1.0.0"],
            assets.RootElement.GetProperty("libraries").EnumerateObject().Select(static package => package.Name));
    }

    [Theory]
    [InlineData(null, "packages.lock.json", false)]
    [InlineData(null, "packages.App.lock.json", false)]
    [InlineData("locks/custom.lock.json", "locks/custom.lock.json", false)]
    [InlineData(null, "packages.App.lock.json", true)]
    public async Task IsolatedRestoreOutputs_HonorExistingLockFileWithoutChangingProject(string? lockFileProperty, string lockFile, bool lockedMode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var feed = workspace.CreateDirectory("feed");
        var cache = workspace.CreateDirectory("cache");
        var project = workspace.CreateDirectory("project");
        var package = $"Aspire.LockedRestore.{Guid.NewGuid():N}";
        NuGetTestHelper.CreatePackage(feed, package, "1.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        NuGetTestHelper.CreatePackage(feed, package, "2.0.0", new Dictionary<string, string> { ["lib/net10.0/_._"] = "" });
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "NuGet.Config"), $$"""
            <configuration><packageSources><clear /><add key="feed" value="{{feed.FullName}}" /></packageSources></configuration>
            """);
        var projectFile = new FileInfo(Path.Combine(project.FullName, "App.csproj"));
        async Task WriteProjectAsync(string version) => await File.WriteAllTextAsync(projectFile.FullName, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                <PackageId>Contoso App</PackageId>
                <AssemblyName>DifferentAssembly</AssemblyName>
                <RestoreLockedMode>{{lockedMode.ToString().ToLowerInvariant()}}</RestoreLockedMode>
                <NuGetLockFilePath>{{lockFileProperty}}</NuGetLockFilePath>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="{{package}}" Version="{{version}}" /></ItemGroup>
            </Project>
            """);
        // Generate a real lockfile at the original version in the location NuGet would choose,
        // then move to the candidate version and discard the original restore outputs.
        await WriteProjectAsync("1.0.0");
        var lockFilePath = Path.Combine(project.FullName, lockFile);
        var (seedExitCode, seedOutput, seedError) = await RunNativeDotNetAsync(project, cache.FullName,
            ["restore", projectFile.FullName, "-property:RestoreLockedMode=false", "-property:RestorePackagesWithLockFile=true"]);
        Assert.True(seedExitCode == 0, seedOutput + seedError);
        if (lockFileProperty is null && lockFile != "packages.lock.json")
        {
            File.Move(Path.Combine(project.FullName, "packages.lock.json"), lockFilePath);
        }
        Assert.Contains($"\"{package}\"", await File.ReadAllTextAsync(lockFilePath));
        Directory.Delete(Path.Combine(project.FullName, "obj"), recursive: true);
        await WriteProjectAsync("2.0.0");
        var originalLockFile = await File.ReadAllBytesAsync(lockFilePath);
        var outputDirectory = workspace.CreateDirectory("validation");
        var (versionExitCode, versionOutput, versionError) = await RunNativeDotNetAsync(project, null, ["--version"]);
        Assert.True(versionExitCode == 0, versionOutput + versionError);
        var restoreTargets = Path.Combine(Path.GetDirectoryName(GetDotNetExecutablePath())!, "sdk", versionOutput.Trim(), "NuGet.targets");

        using var preview = await DotNetAppHostRestorePreview.CreateAsync(
            NuGetTestHelper.CreateService(), candidate: null, new DotNetRestoreSettings(projectFile.FullName, restoreTargets, []),
            projectFile, new Dictionary<string, string>(), outputDirectory, TestContext.Current.CancellationToken);
        var (exitCode, stdout, stderr) = await RunNativeDotNetAsync(project, cache.FullName,
            ["restore", projectFile.FullName, $"-property:NuGetRestoreTargets={MSBuildEscaping.Escape(preview.TargetsFile.FullName)}"]);

        Assert.Equal(originalLockFile, await File.ReadAllBytesAsync(lockFilePath));
        Assert.False(Directory.Exists(Path.Combine(project.FullName, "obj")));
        if (lockedMode)
        {
            // Locked mode is the project's policy, so validation reports the mismatch, e.g.:
            //   error NU1004: The package reference Aspire.LockedRestore.<id> version has changed from [1.0.0, ) to [2.0.0, ).
            Assert.NotEqual(0, exitCode);
            Assert.Contains("NU1004", stdout + stderr);
            var existingLockFile = await File.ReadAllTextAsync(
                Path.Combine(FindRestoreOutput(outputDirectory, "App.csproj"), "packages.lock.json"));
            Assert.Contains("\"resolved\": \"1.0.0\"", existingLockFile);
            return;
        }

        Assert.True(exitCode == 0, stdout + stderr);
        var updatedLockFile = await File.ReadAllTextAsync(
            Path.Combine(FindRestoreOutput(outputDirectory, "App.csproj"), "packages.lock.json"));
        Assert.Contains($"\"resolved\": \"2.0.0\"", updatedLockFile);
    }

    private static string FindRestoreOutput(DirectoryInfo outputDirectory, string projectFileName)
        => Path.GetDirectoryName(Directory.EnumerateFiles(
            outputDirectory.FullName, projectFileName + ".nuget.dgspec.json", SearchOption.AllDirectories).Single())!;

    [Fact]
    public async Task NamedIntegrationMappingRoutesDuplicatePackageToSelectedFeedAndRestoresPrivateDependency()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var ambientFeed = workspace.CreateDirectory("ambient-feed");
        var selectedFeed = workspace.CreateDirectory("selected-feed");
        var suffix = Guid.NewGuid().ToString("N");
        var integrationPackage = $"Contoso.Hosting.{suffix}";
        var dependencyPackage = $"Other.Dependency.{suffix}";
        NuGetTestHelper.CreatePackage(ambientFeed, integrationPackage, "1.0.0", new Dictionary<string, string>
        {
            ["lib/net10.0/_._"] = "",
            ["content/origin.txt"] = ambientFeed.Name
        });
        NuGetTestHelper.CreatePackage(selectedFeed, integrationPackage, "1.0.0", new Dictionary<string, string>
        {
            ["lib/net10.0/_._"] = "",
            ["content/origin.txt"] = selectedFeed.Name
        }, [(dependencyPackage, "[1.0.0]")]);
        NuGetTestHelper.CreatePackage(selectedFeed, dependencyPackage, "1.0.0", new Dictionary<string, string>
        {
            ["lib/net10.0/_._"] = "",
            ["content/origin.txt"] = selectedFeed.Name
        });
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "NuGet.Config"), $$"""
            <configuration>
              <packageSources><clear /><add key="company" value="{{ambientFeed.FullName}}" /></packageSources>
              <packageSourceMapping><packageSource key="company"><package pattern="*" /></packageSource></packageSourceMapping>
            </configuration>
            """);
        var project = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        await File.WriteAllTextAsync(project.FullName, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="{{integrationPackage}}" Version="1.0.0" /></ItemGroup>
            </Project>
            """);

        var service = NuGetTestHelper.CreateService();
        var configuration = service.BuildAppHostConfiguration(workspace.WorkspaceRoot, "integration-add",
            [new(integrationPackage, selectedFeed.FullName) { SourceKey = "team" }],
            overrideIntegrationSources: false, TestContext.Current.CancellationToken);
        await new DotNetAppHostNuGetConfigMerger(service).CreateOrUpdateAsync(
            workspace.WorkspaceRoot, configuration, createIfMissing: true, globalPackagesFolder: null,
            confirmationCallback: null, TestContext.Current.CancellationToken);

        Assert.Equal([selectedFeed.FullName], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, integrationPackage));
        var dependencySources = NuGetTestHelper.GetEligiblePackageSources(workspace.Path, dependencyPackage);
        Assert.Contains(selectedFeed.FullName, dependencySources);
        Assert.Contains(ambientFeed.FullName, dependencySources);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var cache = workspace.CreateDirectory($"package-cache-{attempt}");
            var (exitCode, stdout, stderr) = await RunNativeDotNetAsync(
                workspace.WorkspaceRoot, cache.FullName, ["restore", project.FullName, "--force", "--no-http-cache"]);
            Assert.True(exitCode == 0, stdout + stderr);
            Assert.Equal(selectedFeed.Name, await ReadOriginAsync(integrationPackage));
            Assert.Equal(selectedFeed.Name, await ReadOriginAsync(dependencyPackage));

            Task<string> ReadOriginAsync(string package) => File.ReadAllTextAsync(
                Path.Combine(cache.FullName, package.ToLowerInvariant(), "1.0.0", "content", "origin.txt"));
        }
    }

    [Fact]
    public async Task NamedIntegrationFeedWithoutAmbientMappingRestoresPrivateTransitiveDependencies()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var ambientFeed = workspace.CreateDirectory("ambient-feed");
        var selectedFeed = workspace.CreateDirectory("selected-feed");
        var suffix = Guid.NewGuid().ToString("N");
        var integrationPackage = $"Contoso.Hosting.{suffix}";
        var dependencyPackage = $"Other.Dependency.{suffix}";
        NuGetTestHelper.CreatePackage(selectedFeed, integrationPackage, "1.0.0", new Dictionary<string, string>
        {
            ["lib/net10.0/_._"] = "",
            ["content/origin.txt"] = selectedFeed.Name
        }, [(dependencyPackage, "[1.0.0]")]);
        NuGetTestHelper.CreatePackage(selectedFeed, dependencyPackage, "1.0.0", new Dictionary<string, string>
        {
            ["lib/net10.0/_._"] = "",
            ["content/origin.txt"] = selectedFeed.Name
        });
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "NuGet.Config"), $$"""
            <configuration>
              <packageSources><clear /><add key="company" value="{{ambientFeed.FullName}}" /></packageSources>
            </configuration>
            """);
        var project = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        await File.WriteAllTextAsync(project.FullName, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{{Environment.Version.Major}}.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="{{integrationPackage}}" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        var service = NuGetTestHelper.CreateService();
        var configuration = service.BuildAppHostConfiguration(workspace.WorkspaceRoot, "integration-add",
            [new(integrationPackage, selectedFeed.FullName) { SourceKey = "team" }],
            overrideIntegrationSources: false, TestContext.Current.CancellationToken);
        await new DotNetAppHostNuGetConfigMerger(service).CreateOrUpdateAsync(
            workspace.WorkspaceRoot, configuration, createIfMissing: true, globalPackagesFolder: null,
            confirmationCallback: null, TestContext.Current.CancellationToken);

        var eligibleIntegrationSources = NuGetTestHelper.GetEligiblePackageSources(workspace.Path, integrationPackage);
        Assert.Contains(ambientFeed.FullName, eligibleIntegrationSources);
        Assert.Contains(selectedFeed.FullName, eligibleIntegrationSources);
        Assert.Equal(2, eligibleIntegrationSources.Length);
        var eligibleDependencySources = NuGetTestHelper.GetEligiblePackageSources(workspace.Path, dependencyPackage);
        Assert.Contains(ambientFeed.FullName, eligibleDependencySources);
        Assert.Contains(selectedFeed.FullName, eligibleDependencySources);
        Assert.Equal(2, eligibleDependencySources.Length);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var cache = workspace.CreateDirectory($"package-cache-{attempt}");
            var (exitCode, stdout, stderr) = await RunNativeDotNetAsync(
                workspace.WorkspaceRoot, cache.FullName, ["restore", project.FullName, "--force"]);
            Assert.True(exitCode == 0, stdout + stderr);
            Assert.Equal(selectedFeed.Name, await ReadOriginAsync(integrationPackage));
            Assert.Equal(selectedFeed.Name, await ReadOriginAsync(dependencyPackage));

            Task<string> ReadOriginAsync(string package) => File.ReadAllTextAsync(
                Path.Combine(cache.FullName, package.ToLowerInvariant(), "1.0.0", "content", "origin.txt"));
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunNativeDotNetAsync(
        DirectoryInfo workingDirectory, string? packagesDirectory, string[] arguments)
    {
        var startInfo = new ProcessStartInfo(GetDotNetExecutablePath())
        {
            WorkingDirectory = workingDirectory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        if (packagesDirectory is not null)
        {
            startInfo.Environment["NUGET_PACKAGES"] = packagesDirectory;
        }
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start dotnet.");
        // Read both pipes concurrently; SDK restore diagnostics can fill either pipe.
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output, await error);
    }

    [Fact]
    public async Task DotNetCliCorrectlyAppliesNoLaunchProfileArgumentWhenSpecifiedInOptions()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = true,
            LaunchProfile = "E2E"
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                Assert.Equal(
                    ["run", "--no-launch-profile", "--project", projectFile.FullName, "--", "--operation", "inspect"],
                    args);
            },
            42);

        // This is what we are really testing here - that RunAsync reads
        // the NoLaunchProfile property from the invocation options and
        // correctly applies it to the command-line arguments for the
        // dotnet run command.
        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
    }

    [Theory]
    [InlineData("AppHost.csproj", false)]
    [InlineData("AppHost.csproj", true)]
    [InlineData("apphost.cs", false)]
    public async Task RunAsyncAppliesSelectedLaunchProfile(string appHostFileName, bool watch)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, appHostFileName));
        await File.WriteAllTextAsync(appHostFile.FullName, "Not a real AppHost.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                string[] expectedArgs = appHostFile.Extension == ".cs"
                    ? ["run", "--launch-profile=--no-build", $"/p:{KnownConfigNames.SuppressCliRunHook}=true", "--file", appHostFile.FullName, "--"]
                    : watch
                        ? ["watch", "--non-interactive", "--launch-profile=--no-build", "--project", appHostFile.FullName, "--"]
                        : ["run", "--launch-profile=--no-build", "--project", appHostFile.FullName, "--"];
                Assert.Equal(expectedArgs, args);
            },
            42);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch,
            noBuild: false,
            noRestore: false,
            args: [],
            env: null,
            backchannelCompletionSource: null,
            new DotNetCliOptions { LaunchProfile = "--no-build" },
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
    }

    [Fact]
    public async Task RunAsyncPreservesApplicationArgumentBoundaries()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var appHostArguments = new[] { "--custom", "value with spaces", "", "literal \"quote\"", @"C:\tools\backslash\path" };
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) => Assert.Equal(
                ["run", "--project", projectFile.FullName, "--", .. appHostArguments],
                args),
            42);

        var exitCode = await runner.RunAsync(
            projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            appHostArguments,
            env: null,
            backchannelCompletionSource: null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
    }

    [Fact]
    public async Task RunAppHostCommandAsyncUsesNativeCommandWithoutRunDelimiter()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var appHostCommand = Path.Combine(workspace.WorkspaceRoot.FullName, "bin", "Debug", "net10.0", "AppHost");
        var runWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "run-cwd"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (fileName, args, env, workingDirectory, _) =>
            {
                Assert.Equal(appHostCommand, fileName);
                Assert.Collection(args,
                    arg => Assert.Equal("--operation", arg),
                    arg => Assert.Equal("inspect", arg));
                Assert.DoesNotContain("--", args);
                Assert.Equal(runWorkingDirectory.FullName, workingDirectory.FullName);
                Assert.NotNull(env);
                Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
            },
            42);

        var exitCode = await runner.RunAppHostCommandAsync(
            projectFile,
            appHostCommand,
            runWorkingDirectory,
            ["--operation", "inspect"],
            new Dictionary<string, string>(),
            null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
    }

    [Fact]
    public async Task RunAppHostCommandAsyncResolvesDotnetMuxerCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var appHostAssembly = Path.Combine(workspace.WorkspaceRoot.FullName, "bin", "Debug", "net10.0", "AppHost.dll");
        var runWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "run-cwd"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (fileName, args, _, workingDirectory, _) =>
            {
                Assert.Equal("dotnet", Path.GetFileNameWithoutExtension(fileName));
                Assert.Collection(args,
                    arg => Assert.Equal("exec", arg),
                    arg => Assert.Equal(appHostAssembly, arg),
                    arg => Assert.Equal("--operation", arg),
                    arg => Assert.Equal("inspect", arg));
                Assert.Equal(runWorkingDirectory.FullName, workingDirectory.FullName);
            },
            42);

        var exitCode = await runner.RunAppHostCommandAsync(
            projectFile,
            "dotnet.exe",
            runWorkingDirectory,
            ["exec", appHostAssembly, "--operation", "inspect"],
            new Dictionary<string, string>(),
            null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
    }

    [Fact]
    public async Task BuildAsyncDoesNotInjectDotnetCliUseMsBuildServerEnvironmentVariable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
            },
            0);

        var exitCode = await runner.BuildAsync(projectFile, noRestore: false, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsyncDisposesExecutionWhetherOrNotItStarts(bool starts)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var execution = new TestChildProcess("dotnet", [], null, new DotNetCliOptions(),
            (_, _, _) => Task.FromResult((0, (string?)null)), () => 1)
        {
            StartReturnValue = starts
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionFromStartInfoCallback = (_, _) => execution
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();

        await runner.BuildAsync(projectFile, noRestore: false, new DotNetCliOptions(), TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(1, execution.DisposeCount);
    }

    [Fact]
    public async Task BuildAsyncPreservesExecutionAndDisposalFailures()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var runFailure = new AggregateException(new OperationCanceledException(), new InvalidOperationException("Failed to stop process."));
        var cleanupFailure = new InvalidOperationException("Failed to clean up process.");
        var execution = new TestChildProcess("dotnet", [], null, new DotNetCliOptions(),
            (_, _, _) => Task.FromResult((0, (string?)null)), () => 1)
        {
            WaitForExitAsyncCallback = (_, _) => Task.FromException<int>(runFailure),
            DisposeCallback = () => throw cleanupFailure
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionFromStartInfoCallback = (_, _) => execution
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();

        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            runner.BuildAsync(projectFile, noRestore: false, new DotNetCliOptions(), TestContext.Current.CancellationToken).DefaultTimeout());

        Assert.Equal<Exception>([runFailure, cleanupFailure], error.InnerExceptions);
    }

    [Fact]
    public async Task BuildAsyncSupportsDataOutputCallbacksWithoutConflictingLineWrappers()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionWithFileNameCallback = (fileName, args, env, _, processOptions) =>
                    new TestChildProcess(fileName, args, env, processOptions, (_, _, _) => Task.FromResult((0, (string?)null)), () => 1)
                    {
                        WaitForExitAsyncCallback = (effectiveOptions, _) =>
                        {
                            Assert.Null(effectiveOptions.StandardOutputCallback);
                            Assert.Null(effectiveOptions.StandardErrorCallback);
                            Assert.NotNull(effectiveOptions.StandardOutputDataCallback);
                            Assert.NotNull(effectiveOptions.StandardErrorDataCallback);
                            effectiveOptions.StandardOutputDataCallback!("raw\0out"u8);
                            effectiveOptions.StandardErrorDataCallback!("raw\0err"u8);
                            return Task.FromResult(0);
                        }
                    }
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();

        var exitCode = await runner.BuildAsync(
            projectFile,
            noRestore: true,
            new DotNetCliOptions
            {
                StandardOutputDataCallback = data => stdout.Write(data),
                StandardErrorDataCallback = data => stderr.Write(data)
            },
            TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal("raw\0out"u8.ToArray(), stdout.ToArray());
        Assert.Equal("raw\0err"u8.ToArray(), stderr.ToArray());
    }

    [Fact]
    public async Task BuildAsyncSupportsDiscardStandardErrorWithoutConflictingLineWrapper()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var stdout = new List<string>();
        var realFactory = new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<CliChildProcessFactory>.Instance);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionWithFileNameCallback = (fileName, args, env, workingDirectory, processOptions) =>
                {
                    // Validate against the real factory so ChildProcess's option checks run.
                    var validated = realFactory.Create(fileName, args, env, workingDirectory, processOptions);
                    validated.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    Assert.True(processOptions.DiscardStandardError);
                    Assert.Null(processOptions.StandardErrorCallback);
                    Assert.Null(processOptions.StandardErrorDataCallback);
                    return new TestChildProcess(fileName, args, env, processOptions, (_, _, _) => Task.FromResult((0, (string?)"line-out")), () => 1);
                }
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();

        var exitCode = await runner.BuildAsync(
            projectFile,
            noRestore: true,
            new DotNetCliOptions
            {
                DiscardStandardError = true,
                StandardOutputCallback = stdout.Add
            },
            TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal(["line-out"], stdout);
    }

    [Fact]
    public async Task BuildAsyncPreservesCallerEnvironmentAndSuppressesCliRunHook()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.Equal("bundle-path", env["AspireCliBundlePath"]);
                Assert.Equal("true", env[KnownConfigNames.SuppressCliRunHook]);
            },
            0);

        var exitCode = await runner.BuildAsync(
            projectFile,
            noRestore: false,
            env: new Dictionary<string, string> { ["AspireCliBundlePath"] = "bundle-path" },
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task BuildAsyncPassesCurrentAspireCliPathToMSBuild()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, _) =>
            {
                Assert.NotNull(env);
                if (Environment.ProcessPath is { } processPath && DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(processPath))
                {
                    Assert.Equal(processPath, env["AspireCliPath"]);
                }
                else
                {
                    Assert.False(env.ContainsKey("AspireCliPath"));
                }
            },
            0);

        var exitCode = await runner.BuildAsync(projectFile, noRestore: false, new DotNetCliOptions(), CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void ShouldForwardProcessPathAsAspireCliPathRejectsUnbundledFrameworkDependentCliBuild()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "artifacts", "bin", "Aspire.Cli", "Debug", "net10.0"));
        var cliPath = Path.Combine(cliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.exe" : "aspire");
        File.WriteAllText(cliPath, string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "aspire.dll"), string.Empty);

        Assert.False(DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(cliPath));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "Symlink resolution test only runs on Linux/macOS where unprivileged symlink creation is reliable.")]
    public void ShouldForwardProcessPathAsAspireCliPathRejectsSymlinkToUnbundledFrameworkDependentCliBuild()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "artifacts", "bin", "Aspire.Cli", "Debug", "net10.0"));
        var cliPath = Path.Combine(cliDirectory.FullName, "aspire");
        File.WriteAllText(cliPath, string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "aspire.dll"), string.Empty);

        var linkDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "bin"));
        var linkPath = Path.Combine(linkDirectory.FullName, "aspire");
        File.CreateSymbolicLink(linkPath, cliPath);

        Assert.False(DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(linkPath));
    }

    [Fact]
    public void ShouldForwardProcessPathAsAspireCliPathRejectsDotNetMuxerPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dotnetDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "dotnet"));
        var dotnetPath = Path.Combine(dotnetDirectory.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        File.WriteAllText(dotnetPath, string.Empty);

        Assert.False(DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(dotnetPath));
    }

    [Fact]
    public void ShouldForwardProcessPathAsAspireCliPathAllowsFrameworkDependentCliWithInstallSidecar()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "bin"));
        var cliPath = Path.Combine(cliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.exe" : "aspire");
        File.WriteAllText(cliPath, string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "aspire.dll"), string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, ".aspire-install.json"), """{"source":"script"}""");

        Assert.True(DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(cliPath));
    }

    [Fact]
    public void ShouldForwardProcessPathAsAspireCliPathAllowsAdjacentBundleLayout()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cliDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "bin"));
        var cliPath = Path.Combine(cliDirectory.FullName, OperatingSystem.IsWindows() ? "aspire.exe" : "aspire");
        File.WriteAllText(cliPath, string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "aspire.dll"), string.Empty);
        Directory.CreateDirectory(Path.Combine(cliDirectory.FullName, "dcp"));
        Directory.CreateDirectory(Path.Combine(cliDirectory.FullName, "managed"));
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "dcp", OperatingSystem.IsWindows() ? "dcp.exe" : "dcp"), string.Empty);
        File.WriteAllText(Path.Combine(cliDirectory.FullName, "managed", OperatingSystem.IsWindows() ? "aspire-managed.exe" : "aspire-managed"), string.Empty);

        Assert.True(DotNetCliRunner.ShouldForwardProcessPathAsAspireCliPath(cliPath));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RestoreAsyncRunsDotnetRestoreCommand(bool candidate, bool isolated, bool noAutoResponse)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var targets = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "candidate;targets%('literal')@$?.targets"));
        var packages = new DirectoryInfo(Path.Combine(workspace.Path, "restore packages"));
        var options = new DotNetCliOptions
        {
            NoAutoResponse = noAutoResponse,
            NuGetRestoreTargetsFile = candidate ? targets : null,
            IsolatedRestorePackagesDirectory = isolated ? packages : null
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                string[] expected = ["restore", projectFile.FullName];
                if (isolated)
                {
                    expected = [.. expected, "--packages", packages.FullName, "--no-http-cache", "--force"];
                }
                if (noAutoResponse)
                {
                    expected = [.. expected, "-noAutoResponse"];
                }
                if (candidate)
                {
                    expected = [.. expected, $"-property:NuGetRestoreTargets={MSBuildEscaping.Escape(targets.FullName)}"];
                }
                Assert.Equal(expected, args);
            },
            0);

        var exitCode = await runner.RestoreAsync(projectFile, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BuildAndRestoreAsync_ControlAutomaticResponseFiles(bool build, bool noAutoResponse)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectDirectory = workspace.CreateDirectory("generated");
        var projectFile = new FileInfo(Path.Combine(projectDirectory.FullName, "Generated.csproj"));
        var resultPath = Path.Combine(projectDirectory.FullName, "result.txt");
        await File.WriteAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "Directory.Build.rsp"),
            "-property:ResponseFileValue=from-response-file");
        // No SDK or packages are needed: both commands execute a target that records the
        // property supplied by the parent response file, or its project-defined default.
        await File.WriteAllTextAsync(projectFile.FullName, """
            <Project>
              <PropertyGroup>
                <ResponseFileValue>from-project</ResponseFileValue>
              </PropertyGroup>
              <Target Name="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/result.txt" Lines="$(ResponseFileValue)" Overwrite="true" />
              </Target>
              <Target Name="Build" DependsOnTargets="Restore" />
            </Project>
            """);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ =>
                new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<CliChildProcessFactory>.Instance);
        }).BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var options = new DotNetCliOptions { NoAutoResponse = noAutoResponse };

        var exitCode = build
            ? await runner.BuildAsync(projectFile, noRestore: false, options, TestContext.Current.CancellationToken).DefaultTimeout()
            : await runner.RestoreAsync(projectFile, options, TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal(noAutoResponse ? "from-project" : "from-response-file",
            (await File.ReadAllTextAsync(resultPath)).Trim());
    }

    [Fact]
    public async Task BuildAsyncDoesNotInjectConfiguredDotnetCliUseMsBuildServer()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        services.AddSingleton<IConfiguration>(sp =>
        {
            var configBuilder = new ConfigurationBuilder();
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false"
            });
            return configBuilder.Build();
        });
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
            },
            0);

        var exitCode = await runner.BuildAsync(projectFile, noRestore: false, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BuildAsyncRunsDotnetBuildCommand(bool noRestore, bool noAutoResponse)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions { NoAutoResponse = noAutoResponse };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                var expected = new List<string> { "build" };
                if (noRestore)
                {
                    expected.Add("--no-restore");
                }
                expected.Add(projectFile.FullName);
                if (noAutoResponse)
                {
                    expected.Add("-noAutoResponse");
                }
                Assert.Equal(expected, args);
            },
            0);

        var exitCode = await runner.BuildAsync(projectFile, noRestore, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task BuildAsyncDoesNotIncludeNoRestoreFlagWhenNoRestoreIsFalse()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify that --no-restore is NOT included when noRestore is false
                Assert.Contains("build", args);
                Assert.DoesNotContain("--no-restore", args);
            },
            0);

        var exitCode = await runner.BuildAsync(projectFile, noRestore: false, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task BuildAsyncAddsBinlogWhenBinlogDirectoryIsConfigured()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var binlogDirectory = workspace.WorkspaceRoot.CreateSubdirectory("binlogs");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KnownConfigNames.CliDotnetBinlogDirectory] = binlogDirectory.FullName
            })
            .Build();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                var binlogArgument = Assert.Single(args, arg => arg.StartsWith("/bl:", StringComparison.Ordinal));
                var binlogPath = binlogArgument["/bl:".Length..];
                Assert.Equal(binlogDirectory.FullName, Path.GetDirectoryName(binlogPath));
                Assert.EndsWith(".binlog", binlogPath);
                Assert.Contains("build", Path.GetFileName(binlogPath));
                Assert.Contains("AppHost", Path.GetFileName(binlogPath));
            },
            0,
            configuration: configuration);

        var exitCode = await runner.BuildAsync(projectFile, noRestore: false, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task NewProjectAsyncDoesNotAddBinlogWhenBinlogDirectoryIsConfigured()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KnownConfigNames.CliDotnetBinlogDirectory] = workspace.WorkspaceRoot.CreateSubdirectory("binlogs").FullName
            })
            .Build();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                Assert.DoesNotContain(args, arg => arg.StartsWith("/bl:", StringComparison.Ordinal));
            },
            0,
            configuration: configuration);

        var exitCode = await runner.NewProjectAsync("aspire", "TestProject", "/tmp/test", [], options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotInjectDotnetCliUseMsBuildServerWhenNoBuildIsFalse()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotInjectDotnetCliUseMsBuildServerWhenNoBuildIsTrue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // When noBuild is true, the original env should be passed through unchanged
                // or should be null if no env was provided
                if (env != null)
                {
                    Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
                }
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: true, // This should NOT inject the environment variable
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncPreservesExistingEnvironmentVariables()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.False(env.ContainsKey("DOTNET_CLI_USE_MSBUILD_SERVER"));
                // Verify existing environment variable is preserved
                Assert.True(env.ContainsKey("EXISTING_VAR"));
                Assert.Equal("existing_value", env["EXISTING_VAR"]);
            },
            0);

        var existingEnv = new Dictionary<string, string>
        {
            ["EXISTING_VAR"] = "existing_value"
        };

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: existingEnv,
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncPropagatesProcessProfilingContextToChildEnvironment()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ConfigurationCallback += config =>
            {
                config[ProfilingTelemetry.EnvironmentVariables.Enabled] = "true";
                config[ProfilingTelemetry.EnvironmentVariables.SessionId] = "session-1";
            };
        });
        using var provider = services.BuildServiceProvider();
        var profilingTelemetry = provider.GetRequiredService<ProfilingTelemetry>();
        using var listener = ActivityListenerHelper.Create(profilingTelemetry.ActivitySource);

        var options = new DotNetCliOptions();
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, _) =>
            {
                var currentActivity = Activity.Current;
                Assert.NotNull(currentActivity);
                Assert.Equal(ProfilingTelemetry.ActivitySourceName, currentActivity.Source.Name);
                Assert.NotNull(env);
                Assert.Equal("true", env[ProfilingTelemetry.EnvironmentVariables.Enabled]);
                Assert.Equal("true", env[KnownConfigNames.Legacy.StartupProfilingEnabled]);
                Assert.Equal("session-1", env[ProfilingTelemetry.EnvironmentVariables.SessionId]);
                Assert.Equal("session-1", env[KnownConfigNames.Legacy.StartupOperationId]);
                Assert.Equal(currentActivity.Id, env[ProfilingTelemetry.EnvironmentVariables.TraceParent]);
                Assert.Equal(currentActivity.Id, env[KnownConfigNames.Legacy.StartupTraceParent]);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncOmitsLineCountTelemetryForStreamsReadAsData()
    {
        const string sessionId = "data-stream-session";
        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ConfigurationCallback += config =>
            {
                config[ProfilingTelemetry.EnvironmentVariables.Enabled] = "true";
                config[ProfilingTelemetry.EnvironmentVariables.SessionId] = sessionId;
            };
        });
        using var provider = services.BuildServiceProvider();
        var profilingTelemetry = provider.GetRequiredService<ProfilingTelemetry>();
        using var listener = ActivityListenerHelper.Create(profilingTelemetry.ActivitySource, onActivityStopped: stoppedActivities.Enqueue);
        var runner = DotNetCliRunnerTestHelper.Create(provider, CreateExecutionContext(workspace.WorkspaceRoot), (_, _, _, _) => { }, 0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            new DotNetCliOptions { StandardOutputDataCallback = _ => { } },
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
        var processActivity = Assert.Single(stoppedActivities, activity =>
            activity.OperationName == ProfilingTelemetry.Activities.Process &&
            activity.Tags.Any(tag => tag.Key == ProfilingTelemetry.Tags.ProfilingSessionId && tag.Value == sessionId));
        Assert.Null(processActivity.GetTagItem(ProfilingTelemetry.Tags.DotNetStdoutLines));
        Assert.Equal(0, processActivity.GetTagItem(ProfilingTelemetry.Tags.DotNetStderrLines));
    }

    [Fact]
    public async Task RunAsyncStopsConnectingBeforeDisposingExitedProcess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCallback = async (_, cancellationToken) =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cleanup.Token);
                connecting.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
                }
                finally
                {
                    connectStopped.SetResult();
                }
            }
        };
        var execution = new TestChildProcess("dotnet", [], null, new DotNetCliOptions(),
            (_, _, _) => Task.FromResult((0, (string?)null)), () => 1)
        {
            WaitForExitAsyncCallback = async (_, cancellationToken) =>
            {
                await connecting.Task.WaitAsync(cancellationToken);
                return 42;
            },
            DisposeCallback = () => Assert.True(connectStopped.Task.IsCompletedSuccessfully)
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AppHostBackchannelFactory = _ => backchannel;
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionFromStartInfoCallback = (_, _) => execution
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var completion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var exitCode = await runner.RunAsync(projectFile, watch: false, noBuild: false, noRestore: false, args: [],
                env: new Dictionary<string, string> { [KnownConfigNames.UnixSocketPath] = "cli.sock" },
                completion, new DotNetCliOptions(), cleanup.Token).DefaultTimeout();

            var error = await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(() => completion.Task.DefaultTimeout());
            Assert.Equal(42, exitCode);
            Assert.Equal(exitCode, error.ExitCode);
            Assert.Equal(1, execution.DisposeCount);
        }
        finally
        {
            await cleanup.CancelAsync();
        }
    }

    [Fact]
    public async Task RunAsyncParentsBackchannelConnectToRunOperationInsteadOfDotnetProcess()
    {
        const string sessionId = "backchannel-parent-session";
        var startedActivities = new ConcurrentQueue<Activity>();
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ConfigurationCallback += config =>
            {
                config[ProfilingTelemetry.EnvironmentVariables.Enabled] = "true";
                config[ProfilingTelemetry.EnvironmentVariables.SessionId] = sessionId;
            };
            options.AppHostBackchannelFactory = _ => backchannel;
        });
        using var provider = services.BuildServiceProvider();

        var profilingTelemetry = provider.GetRequiredService<ProfilingTelemetry>();
        using var listener = ActivityListenerHelper.Create(profilingTelemetry.ActivitySource, onActivityStarted: startedActivities.Enqueue);
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, _, _, _) => { },
            0);

        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        ActivitySpanId runSpanId;
        using (profilingTelemetry.StartRunCommand())
        {
            runSpanId = Activity.Current!.SpanId;

            var exitCode = await runner.RunAsync(
                projectFile: projectFile,
                watch: false,
                noBuild: false,
                noRestore: false,
                args: ["--operation", "inspect"],
                env: new Dictionary<string, string>
                {
                    [KnownConfigNames.UnixSocketPath] = "cli.sock"
                },
                backchannelCompletionSource,
                new DotNetCliOptions(),
                CancellationToken.None).DefaultTimeout();

            Assert.Equal(0, exitCode);
            await backchannel.ConnectAsyncCalled.Task.DefaultTimeout();
            Assert.Same(backchannel, await backchannelCompletionSource.Task.DefaultTimeout());
        }

        var sessionActivities = startedActivities
            .Where(activity => activity.Tags.Any(tag => tag.Key == ProfilingTelemetry.Tags.ProfilingSessionId && tag.Value == sessionId))
            .ToArray();
        var processActivity = Assert.Single(sessionActivities, activity => activity.OperationName == ProfilingTelemetry.Activities.Process);
        var backchannelActivity = Assert.Single(sessionActivities, activity => activity.OperationName == ProfilingTelemetry.Activities.BackchannelConnect);
        Assert.Equal(runSpanId, backchannelActivity.ParentSpanId);
        Assert.NotEqual(processActivity.SpanId, backchannelActivity.ParentSpanId);
    }

    [Fact]
    public async Task NewProjectAsyncReturnsExitCode73WhenProjectAlreadyExists()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify the arguments are correct for dotnet new
                Assert.Contains("new", args);
                Assert.Contains("aspire", args);
                Assert.Contains("--name", args);
                Assert.Contains("TestProject", args);
                Assert.Contains("--output", args);
                Assert.Contains("/tmp/test", args);
            },
            73); // Return exit code 73 to simulate project already exists

        // Act
        var exitCode = await runner.NewProjectAsync("aspire", "TestProject", "/tmp/test", [], options, CancellationToken.None).DefaultTimeout();

        // Assert
        Assert.Equal(73, exitCode);
    }

    [Fact]
    public async Task RunAsyncSetsVersionCheckDisabledWhenUpdateNotificationsFeatureIsDisabled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DisabledFeatures = [KnownFeatures.UpdateNotificationsEnabled];
        });
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            provider.GetRequiredService<CliExecutionContext>(),
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.True(env.ContainsKey("ASPIRE_VERSION_CHECK_DISABLED"));
                Assert.Equal("true", env["ASPIRE_VERSION_CHECK_DISABLED"]);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotSetVersionCheckDisabledWhenUpdateNotificationsFeatureIsEnabled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.EnabledFeatures = [KnownFeatures.UpdateNotificationsEnabled];
        });
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            provider.GetRequiredService<CliExecutionContext>(),
            (args, env, _, _) =>
            {
                // When the feature is enabled (default), the version check env var should NOT be set
                if (env != null)
                {
                    Assert.False(env.ContainsKey("ASPIRE_VERSION_CHECK_DISABLED"));
                }
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotOverrideUserProvidedVersionCheckDisabledValue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DisabledFeatures = [KnownFeatures.UpdateNotificationsEnabled];
        });
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            provider.GetRequiredService<CliExecutionContext>(),
            (args, env, _, _) =>
            {
                Assert.NotNull(env);
                Assert.True(env.ContainsKey("ASPIRE_VERSION_CHECK_DISABLED"));
                // Should preserve user's value, not override with "true"
                Assert.Equal("false", env["ASPIRE_VERSION_CHECK_DISABLED"]);
            },
            0);

        // User explicitly sets the environment variable to false
        var userEnv = new Dictionary<string, string>
        {
            ["ASPIRE_VERSION_CHECK_DISABLED"] = "false"
        };

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: ["--operation", "inspect"],
            env: userEnv,
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncKeepsExtensionLaunchedAppHostAliveUntilBackchannelDisconnects()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var launchAppHostStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLaunchAppHostToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extensionLaunchCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        TestExtensionInteractionService? testExtensionInteractionService = null;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = sp =>
            {
                testExtensionInteractionService = new TestExtensionInteractionService(sp)
                {
                    LaunchAppHostAsyncCallback = async () =>
                    {
                        launchAppHostStarted.TrySetResult();
                        await allowLaunchAppHostToComplete.Task;
                    },
                };
                return testExtensionInteractionService;
            };
            options.ConfigurationCallback = configBuilder =>
            {
                configBuilder["ASPIRE_EXTENSION_TOKEN"] = "extension-token";
            };
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "devkit" or "project"),
            };
            options.AppHostBackchannelFactory = _ => backchannel;
        });

        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>
            {
                [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock")
            },
            backchannelCompletionSource,
            options: new DotNetCliOptions
            {
                ExtensionAppHostLaunchCompletedAsync = () =>
                {
                    extensionLaunchCompleted.TrySetResult();
                    return Task.CompletedTask;
                }
            },
            cancellationToken: CancellationToken.None);

        await launchAppHostStarted.Task.DefaultTimeout();
        Assert.False(extensionLaunchCompleted.Task.IsCompleted);
        Assert.False(backchannel.ConnectAsyncCalled.Task.IsCompleted);

        allowLaunchAppHostToComplete.TrySetResult();
        await extensionLaunchCompleted.Task.DefaultTimeout();
        await backchannel.ConnectAsyncCalled.Task.DefaultTimeout();
        Assert.Same(backchannel, await backchannelCompletionSource.Task.DefaultTimeout());

        var completedTask = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.NotSame(runTask, completedTask);

        backchannel.DisconnectCompletionSource.SetResult();
        Assert.Equal(CliExitCodes.Success, await runTask.DefaultTimeout());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncCanKeepLifecycleOwnershipInsteadOfDelegatingToExtension(bool singleFile)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, singleFile ? "AppHost.cs" : "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");
        var outputPath = Path.Combine(workspace.WorkspaceRoot.FullName, "test results");
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionCallback = (args, env, _, _) =>
                {
                    var environmentIndex = Array.IndexOf(args, "--environment");
                    Assert.True(environmentIndex >= 0);
                    Assert.Equal($"{KnownConfigNames.TestOutputPath}={outputPath}", args[environmentIndex + 1]);
                    return new ExitedProcessExecution(args, env, exitCode: 42);
                }
            };
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp)
            {
                LaunchAppHostCallback = () => throw new InvalidOperationException("The CLI must own this process.")
            };
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (_, _) => Task.FromResult(true)
            };
            options.AppHostBackchannelFactory = _ => new TestAppHostBackchannel
            {
                ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannel = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocationOptions = new DotNetCliOptions { DisableExtensionLaunch = true };

        var exitCode = await runner.RunAsync(projectFile, watch: false, noBuild: false, noRestore: false, args: [],
            env: new Dictionary<string, string>
            {
                [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock"),
                [KnownConfigNames.TestOutputPath] = outputPath
            }, backchannel, invocationOptions, TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(42, exitCode);
        await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(() => backchannel.Task).DefaultTimeout();
    }

    [Fact]
    public async Task RunAsyncFailsBackchannelWhenExtensionLaunchedAppHostDoesNotConnectBeforeTimeout()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ConfigurationCallback = configBuilder =>
            {
                configBuilder["ASPIRE_EXTENSION_TOKEN"] = "extension-token";
                configBuilder[KnownConfigNames.CliBackchannelConnectTimeoutSeconds] = "0";
            };
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "devkit" or "project"),
            };
            options.AppHostBackchannelFactory = _ => new TestAppHostBackchannel
            {
                ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
            };
        });

        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => runner.RunAsync(
                projectFile: projectFile,
                watch: false,
                noBuild: false,
                noRestore: false,
                args: [],
                env: new Dictionary<string, string>
                {
                    [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock")
                },
                backchannelCompletionSource,
                new DotNetCliOptions(),
                CancellationToken.None).DefaultTimeout());
        Assert.Contains("Timed out waiting for AppHost backchannel", exception.Message);
    }

    [Fact]
    public async Task RunAsyncFailsBackchannelWhenAppHostExitsWithSuccessBeforeBackchannelConnects()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionCallback = (args, env, _, _) => new ExitedProcessExecution(args, env, exitCode: 0)
            };
            options.AppHostBackchannelFactory = _ => new TestAppHostBackchannel
            {
                ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>
            {
                [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock")
            },
            backchannelCompletionSource,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var exception = await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(
            () => backchannelCompletionSource.Task).DefaultTimeout();
        Assert.Equal("The AppHost process exited", exception.Message);
    }

    [Fact]
    public async Task RunAsyncFailsBackchannelWithExitCodeWhenAppHostExitsUnexpectedlyBeforeBackchannelConnects()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionCallback = (args, env, _, _) => new ExitedProcessExecution(args, env, exitCode: 42)
            };
            options.AppHostBackchannelFactory = _ => new TestAppHostBackchannel
            {
                ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
            };
        });
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>
            {
                [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock")
            },
            backchannelCompletionSource,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(42, exitCode);
        var exception = await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(
            () => backchannelCompletionSource.Task).DefaultTimeout();
        Assert.Equal("The AppHost process exited unexpectedly with exit code 42", exception.Message);
    }

    [Fact]
    public async Task RunAsyncCancelsBackchannelWithoutErrorWhenRunIsCanceledDuringHandshake()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var sink = new TestSink();
        var handshakeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                CreateExecutionCallback = (args, env, _, invocationOptions) => new TestChildProcess("dotnet", args, env, invocationOptions, (_, _, _) => Task.FromResult((0, (string?)null)), () => 1)
                {
                    WaitForExitAsyncCallback = async (_, ct) =>
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                        return 0;
                    }
                }
            };
            options.AppHostBackchannelFactory = _ => new TestAppHostBackchannel
            {
                // Simulates the socket connect / capabilities RPC observing the run token mid-handshake.
                ConnectAsyncCallback = async (_, ct) =>
                {
                    handshakeStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
            };
        });
        services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(sink)));
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var runTask = runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>
            {
                [KnownConfigNames.UnixSocketPath] = Path.Combine(workspace.WorkspaceRoot.FullName, "cli.sock")
            },
            backchannelCompletionSource,
            new DotNetCliOptions(),
            cts.Token);

        await handshakeStarted.Task.DefaultTimeout();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask).DefaultTimeout();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backchannelCompletionSource.Task).DefaultTimeout();
        Assert.True(backchannelCompletionSource.Task.IsCanceled);
        Assert.All(sink.Writes, write => Assert.True(write.LogLevel < LogLevel.Error, $"Unexpected {write.LogLevel} log: {write.Message}"));
    }

    [Fact]
    public async Task AddPackageAsyncUseFilesSwitchForSingleFileAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify arguments are correct for single-file AppHost
                Assert.Contains("add", args);
                Assert.Contains("package", args);
                Assert.Contains("--file", args);
                Assert.Contains(appHostFile.FullName, args);
                Assert.Contains("Aspire.Hosting.Redis@9.2.0", args);
                Assert.Contains("--no-restore", args);

                // Verify the order: package add PackageName --file FilePath --version Version --no-restore
                var packageIndex = Array.IndexOf(args, "package");
                var addIndex = Array.IndexOf(args, "add");
                var fileIndex = Array.IndexOf(args, "--file");
                var filePathIndex = Array.IndexOf(args, appHostFile.FullName);
                var packageNameIndex = Array.IndexOf(args, "Aspire.Hosting.Redis@9.2.0");

                Assert.True(packageIndex < addIndex);
                Assert.True(packageIndex < fileIndex);
                Assert.True(fileIndex < filePathIndex);
                Assert.True(filePathIndex < packageNameIndex);
            },
            0);

        var exitCode = await runner.AddPackageAsync(
            appHostFile,
            "Aspire.Hosting.Redis",
            "9.2.0",
            nugetSource: null,
            noRestore: true, // should use --no-restore
            options,
            CancellationToken.None
            );

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task AddPackageAsyncUsesPositionalArgumentForCsprojFile()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "<Project></Project>");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify arguments are correct for .csproj file (new behavior with --version)
                Assert.Contains("add", args);
                Assert.Contains("package", args);
                Assert.Contains(projectFile.FullName, args);
                Assert.Contains("Aspire.Hosting.Redis", args);
                Assert.Contains("--version", args);
                Assert.Contains("9.2.0", args);
                Assert.Contains("--source", args);
                Assert.Contains("https://api.nuget.org/v3/index.json", args);

                // Verify the order: package add PackageName --version Version --source Source --project ProjectFile 
                var packageIndex = Array.IndexOf(args, "package");
                var addIndex = Array.IndexOf(args, "add");
                var projectFlagIndex = Array.IndexOf(args, "--project");
                var projectValueIndex = Array.IndexOf(args, projectFile.FullName);
                var packageNameIndex = Array.IndexOf(args, "Aspire.Hosting.Redis");
                var versionFlagIndex = Array.IndexOf(args, "--version");
                var versionValueIndex = Array.IndexOf(args, "9.2.0");
                var sourceFlagIndex = Array.IndexOf(args, "--source");
                var sourceValueIndex = Array.IndexOf(args, "https://api.nuget.org/v3/index.json");

                Assert.True(packageIndex < addIndex);
                Assert.True(addIndex < packageNameIndex);
                Assert.True(packageNameIndex < versionFlagIndex);
                Assert.True(versionFlagIndex < versionValueIndex);
                Assert.True(packageNameIndex < projectFlagIndex);
                Assert.True(projectFlagIndex < projectValueIndex);
                Assert.True(packageNameIndex < sourceFlagIndex);
                Assert.True(sourceFlagIndex < sourceValueIndex);

                // Should NOT contain --file or the @version format
                Assert.DoesNotContain("--file", args);
                Assert.DoesNotContain("Aspire.Hosting.Redis@9.2.0", args);
            },
            0);

        var exitCode = await runner.AddPackageAsync(
            projectFile,
            "Aspire.Hosting.Redis",
            "9.2.0",
            "https://api.nuget.org/v3/index.json", // provide source, should use --source
            noRestore: false,
            options,
            CancellationToken.None
            );

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task AddPackageAsyncUsesPositionalArgumentForCsprojFileWithNoRestore()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "<Project></Project>");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify arguments are correct for .csproj file with --no-restore (no source provided)
                Assert.Contains("package", args);
                Assert.Contains("add", args);
                Assert.Contains("Aspire.Hosting.Redis", args);
                Assert.Contains("--version", args);
                Assert.Contains("9.2.0", args);
                Assert.Contains("--project", args);
                Assert.Contains(projectFile.FullName, args);
                Assert.Contains("--no-restore", args);

                // Verify the order: package add PackageName --version Version --project ProjectFile --no-restore
                var packageIndex = Array.IndexOf(args, "package");
                var addIndex = Array.IndexOf(args, "add");
                var packageNameIndex = Array.IndexOf(args, "Aspire.Hosting.Redis");
                var versionFlagIndex = Array.IndexOf(args, "--version");
                var versionValueIndex = Array.IndexOf(args, "9.2.0");
                var projectFlagIndex = Array.IndexOf(args, "--project");
                var projectValueIndex = Array.IndexOf(args, projectFile.FullName);
                var noRestoreIndex = Array.IndexOf(args, "--no-restore");

                Assert.True(packageIndex < addIndex);
                Assert.True(addIndex < packageNameIndex);
                Assert.True(packageNameIndex < versionFlagIndex);
                Assert.True(versionFlagIndex < versionValueIndex);
                Assert.True(packageNameIndex < projectFlagIndex);
                Assert.True(projectFlagIndex < projectValueIndex);
                Assert.True(versionValueIndex < noRestoreIndex);

                // Should NOT contain --file, --source, or the @version format
                Assert.DoesNotContain("--file", args);
                Assert.DoesNotContain("--source", args);
                Assert.DoesNotContain("Aspire.Hosting.Redis@9.2.0", args);
            },
            0);

        var exitCode = await runner.AddPackageAsync(
            projectFile,
            "Aspire.Hosting.Redis",
            "9.2.0",
            nugetSource: null,
            noRestore: true,
            options,
            CancellationToken.None
            );

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task AddPackageAsyncWithSourceAndNoRestoreHasArgumentSourceAndNoRestore()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "<Project></Project>");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify arguments are correct for .csproj file with --source and --no-restore
                Assert.Contains("package", args);
                Assert.Contains("add", args);
                Assert.Contains("Aspire.Hosting.Redis", args);
                Assert.Contains("--version", args);
                Assert.Contains("9.2.0", args);
                Assert.Contains("--project", args);
                Assert.Contains(projectFile.FullName, args);
                Assert.Contains("--source", args);
                Assert.Contains("https://api.nuget.org/v3/index.json", args);
                Assert.Contains("--no-restore", args);

                // Verify the order: package add PackageName --version Version --project ProjectFile --no-restore --source Source
                var packageIndex = Array.IndexOf(args, "package");
                var addIndex = Array.IndexOf(args, "add");
                var packageNameIndex = Array.IndexOf(args, "Aspire.Hosting.Redis");
                var versionFlagIndex = Array.IndexOf(args, "--version");
                var versionValueIndex = Array.IndexOf(args, "9.2.0");
                var projectFlagIndex = Array.IndexOf(args, "--project");
                var projectValueIndex = Array.IndexOf(args, projectFile.FullName);
                var sourceFlagIndex = Array.IndexOf(args, "--source");
                var sourceValueIndex = Array.IndexOf(args, "https://api.nuget.org/v3/index.json");
                var noRestoreIndex = Array.IndexOf(args, "--no-restore");

                Assert.True(packageIndex < addIndex);
                Assert.True(addIndex < packageNameIndex);
                Assert.True(packageNameIndex < versionFlagIndex);
                Assert.True(versionFlagIndex < versionValueIndex);
                Assert.True(packageNameIndex < projectFlagIndex);
                Assert.True(projectFlagIndex < projectValueIndex);
                Assert.True(packageNameIndex < noRestoreIndex);
                Assert.True(packageNameIndex < sourceFlagIndex);
                Assert.True(sourceFlagIndex < sourceValueIndex);

                // Should NOT contain --file or the @version format
                Assert.DoesNotContain("--file", args);
                Assert.DoesNotContain("Aspire.Hosting.Redis@9.2.0", args);
            },
            0);

        var exitCode = await runner.AddPackageAsync(
            projectFile,
            "Aspire.Hosting.Redis",
            "9.2.0",
            "https://api.nuget.org/v3/index.json", // provide source, should use --source
            noRestore: true,
            options,
            CancellationToken.None
            );

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task GetSolutionProjectsAsync_ParsesOutputCorrectly()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create a fake solution file
        var solutionFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "Test.sln"));
        await File.WriteAllTextAsync(solutionFile.FullName, "Not a real solution file.");

        // Create project files
        var project1Dir = workspace.WorkspaceRoot.CreateSubdirectory("Project1");
        var project1File = new FileInfo(Path.Combine(project1Dir.FullName, "Project1.csproj"));
        await File.WriteAllTextAsync(project1File.FullName, "Not a real project file.");

        var project2Dir = workspace.WorkspaceRoot.CreateSubdirectory("Project2");
        var project2File = new FileInfo(Path.Combine(project2Dir.FullName, "Project2.csproj"));
        await File.WriteAllTextAsync(project2File.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions
        {
            StandardOutputCallback = (line) => outputHelper.WriteLine($"stdout: {line}")
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                // Simulate dotnet sln list output
                invocationOptions.StandardOutputCallback?.Invoke("Project(s)");
                invocationOptions.StandardOutputCallback?.Invoke("----------");
                invocationOptions.StandardOutputCallback?.Invoke($"Project1{Path.DirectorySeparatorChar}Project1.csproj");
                invocationOptions.StandardOutputCallback?.Invoke($"Project2{Path.DirectorySeparatorChar}Project2.csproj");
            },
            0);

        var (exitCode, projects) = await runner.GetSolutionProjectsAsync(solutionFile, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal(2, projects.Count);
        Assert.Contains(projects, p => p.Name == "Project1.csproj");
        Assert.Contains(projects, p => p.Name == "Project2.csproj");
    }

    [Fact]
    public async Task AddProjectReferenceAsync_ExecutesCorrectCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var referencedProject = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "Service.csproj"));
        await File.WriteAllTextAsync(referencedProject.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                Assert.Contains("add", args);
                Assert.Contains(projectFile.FullName, args);
                Assert.Contains("reference", args);
                Assert.Contains(referencedProject.FullName, args);
            },
            0);

        var exitCode = await runner.AddProjectReferenceAsync(projectFile, referencedProject, options, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncAppliesNoLaunchProfileForSingleFileAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = true
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // For single-file .cs files, should include --no-launch-profile
                Assert.Collection(args,
                    arg => Assert.Equal("run", arg),
                    arg => Assert.Equal("--no-launch-profile", arg),
                    arg => Assert.Equal($"/p:{KnownConfigNames.SuppressCliRunHook}=true", arg),
                    arg => Assert.Equal("--file", arg),
                    arg => Assert.Equal(appHostFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotIncludeNoLaunchProfileForSingleFileAppHostWhenNotSpecified()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = false
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // For single-file .cs files, should NOT include --no-launch-profile when false
                Assert.Collection(args,
                    arg => Assert.Equal("run", arg),
                    arg => Assert.Equal($"/p:{KnownConfigNames.SuppressCliRunHook}=true", arg),
                    arg => Assert.Equal("--file", arg),
                    arg => Assert.Equal(appHostFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncSuppressesCliRunHookForProjectAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        Dictionary<string, string>? capturedEnv = null;
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, _) =>
            {
                capturedEnv = env?.ToDictionary();
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.NotNull(capturedEnv);
        Assert.Equal("true", capturedEnv[KnownConfigNames.SuppressCliRunHook]);
    }

    [Fact]
    public async Task RunAsyncSuppressesCliRunHookForSingleFileAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        Dictionary<string, string>? capturedEnv = null;
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, _) =>
            {
                capturedEnv = env?.ToDictionary();
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.NotNull(capturedEnv);
        Assert.Equal("true", capturedEnv[KnownConfigNames.SuppressCliRunHook]);
    }

    [Fact]
    public async Task RunAsyncIncludesNoBuildFlagForSingleFileAppHostWhenNoBuildIsTrue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                Assert.Collection(args,
                    arg => Assert.Equal("run", arg),
                    arg => Assert.Equal("--no-build", arg),
                    arg => Assert.Equal("--file", arg),
                    arg => Assert.Equal(appHostFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch: false,
            noBuild: true,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            new DotNetCliOptions(),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncFiltersOutEmptyAndWhitespaceArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        // Use watch=true and NoLaunchProfile=false to ensure some empty strings are generated
        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = false,
            Debug = false
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify no empty or whitespace-only arguments exist
                foreach (var arg in args)
                {
                    Assert.False(string.IsNullOrWhiteSpace(arg), $"Found empty or whitespace argument in args: [{string.Join(", ", args)}]");
                }
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: true, // This will generate empty strings for verboseSwitch when Debug=false
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncFiltersOutEmptyArgumentsForSingleFileAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = false // This will generate an empty string for noProfileSwitch
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // Verify no empty or whitespace-only arguments exist in single-file AppHost scenario
                foreach (var arg in args)
                {
                    Assert.False(string.IsNullOrWhiteSpace(arg), $"Found empty or whitespace argument in args: [{string.Join(", ", args)}]");
                }

                // Ensure the correct arguments are present
                Assert.Collection(args,
                    arg => Assert.Equal("run", arg),
                    arg => Assert.Equal($"/p:{KnownConfigNames.SuppressCliRunHook}=true", arg),
                    arg => Assert.Equal("--file", arg),
                    arg => Assert.Equal(appHostFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: appHostFile,
            watch: false,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncIncludesAllNonEmptyFlagsWhenEnabled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = true,
            Debug = true
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // With watch=true and Debug=true, should include --verbose
                Assert.Collection(args,
                    arg => Assert.Equal("watch", arg),
                    arg => Assert.Equal("--non-interactive", arg),
                    arg => Assert.Equal("--verbose", arg),
                    arg => Assert.Equal("--no-launch-profile", arg),
                    arg => Assert.Equal("--project", arg),
                    arg => Assert.Equal(projectFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: true,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncCorrectlyHandlesWatchWithoutDebug()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions()
        {
            NoLaunchProfile = true,
            Debug = false // No debug, so no --verbose
        };

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, _) =>
            {
                // With watch=true but Debug=false, should NOT include --verbose
                Assert.Collection(args,
                    arg => Assert.Equal("watch", arg),
                    arg => Assert.Equal("--non-interactive", arg),
                    arg => Assert.Equal("--no-launch-profile", arg),
                    arg => Assert.Equal("--project", arg),
                    arg => Assert.Equal(projectFile.FullName, arg),
                    arg => Assert.Equal("--", arg)
                );
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: true,
            noBuild: false,
            noRestore: false,
            args: [],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Theory]
    [InlineData(nameof(DotNetCliOptions.StandardOutputDataCallback))]
    [InlineData(nameof(DotNetCliOptions.StandardErrorDataCallback))]
    [InlineData(nameof(DotNetCliOptions.DiscardStandardError))]
    public async Task GetProjectItemsAndPropertiesAsyncRejectsConflictingStreamOptionsBeforeCreatingExecution(string option)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        var factory = new TestChildProcessFactory();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper,
            options => options.DotNetCliExecutionFactoryFactory = _ => factory);
        using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IDotNetCliRunner>();
        var processOptions = new DotNetCliOptions
        {
            StandardOutputDataCallback = option == nameof(DotNetCliOptions.StandardOutputDataCallback) ? static _ => { } : null,
            StandardErrorDataCallback = option == nameof(DotNetCliOptions.StandardErrorDataCallback) ? static _ => { } : null,
            DiscardStandardError = option == nameof(DotNetCliOptions.DiscardStandardError)
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() => runner.GetProjectItemsAndPropertiesAsync(
            projectFile, items: [], properties: ["MSBuildVersion"], targets: [], processOptions, TestContext.Current.CancellationToken));

        Assert.Contains(option, error.Message);
        Assert.Empty(factory.CreatedExecutions);
    }

    [Fact]
    public async Task GetProjectItemsAndPropertiesAsync_UsesBuild_ForSingleFileAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// Single-file AppHost");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                // Verify that "build" command is used for single-file app host
                Assert.Contains("build", args);
                Assert.DoesNotContain("msbuild", args);

                // Provide valid JSON output
                invocationOptions.StandardOutputCallback?.Invoke("{\"Properties\":{\"MSBuildVersion\":\"17.0.0\",\"AspireHostingSDKVersion\":\"9.0.0\"},\"Items\":{\"PackageReference\":[]}}");
            },
            0);

        await runner.GetProjectItemsAndPropertiesAsync(
            appHostFile,
            ["PackageReference"],
            ["AspireHostingSDKVersion"],
            targets: [],
            options,
            CancellationToken.None
        );
    }

    [Theory]
    [InlineData("apphost.cs", true)]
    [InlineData("AppHost.csproj", false)]
    public async Task GetProjectItemsAndPropertiesAsync_NoRestoreSettingsProbe(string fileName, bool isSingleFile)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, fileName));
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            CreateExecutionContext(workspace.WorkspaceRoot),
            (args, _, _, options) =>
            {
                Assert.Equal(isSingleFile
                    ? ["build", "--no-restore", "-property:ExcludeRestorePackageImports=true", "-getProperty:MSBuildVersion,RestoreSources", projectFile.FullName]
                    : ["msbuild", "-property:ExcludeRestorePackageImports=true", "-getProperty:MSBuildVersion,RestoreSources", projectFile.FullName], args);
                options.StandardOutputCallback?.Invoke("""{"Properties":{"MSBuildVersion":"17.0.0","RestoreSources":""},"Items":{}}""");
            },
            0);

        var (exitCode, output) = await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            items: [],
            properties: ["RestoreSources"],
            targets: [],
            new DotNetCliOptions { NoRestore = true, ExcludeRestorePackageImports = true },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.NotNull(output);
        output.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetProjectItemsAndPropertiesAsync_FailureDiagnosticsHonorLoggingSuppression(bool suppressLogging)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var logger = new FakeLogger<DotNetCliRunner>();
        const string stdout = """{"Properties":{"RestoreSources":"https://user:password@feed.example/v3/index.json"}}""";
        const string stderr = "Restore settings failed for https://user:password@feed.example/v3/index.json.";
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            CreateExecutionContext(workspace.WorkspaceRoot),
            (_, _, _, options) =>
            {
                options.StandardOutputCallback?.Invoke(stdout);
                options.StandardErrorCallback?.Invoke(stderr);
            },
            exitCode: 1,
            logger: logger);

        var result = await runner.GetProjectItemsAndPropertiesAsync(
            projectFile, items: [], properties: ["RestoreSources"], targets: [],
            new DotNetCliOptions { SuppressLogging = suppressLogging },
            TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Null(result.Output);
        Assert.Equal(suppressLogging ? null : stderr + Environment.NewLine, result.FailureStandardError);
        var error = Assert.Single(logger.Collector.GetSnapshot(), record => record.Level == LogLevel.Error);
        Assert.Equal(
            $"Failed to get items and properties from project. Exit code was: 1. See debug logs for more details. Stderr: {(suppressLogging ? string.Empty : stderr + Environment.NewLine)}, Stdout: {(suppressLogging ? string.Empty : stdout + Environment.NewLine)}",
            error.Message);
    }

    [Fact]
    public async Task GetProjectItemsAndPropertiesAsyncSuppressesCliRunHook()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        Dictionary<string, string>? capturedEnv = null;
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, env, _, invocationOptions) =>
            {
                capturedEnv = env?.ToDictionary();
                invocationOptions.StandardOutputCallback?.Invoke("{\"Properties\":{\"MSBuildVersion\":\"17.0.0\",\"AspireHostingSDKVersion\":\"9.0.0\"},\"Items\":{\"PackageReference\":[]}}");
            },
            0);

        await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            ["PackageReference"],
            ["AspireHostingSDKVersion"],
            targets: [],
            new DotNetCliOptions(),
            CancellationToken.None
        );

        Assert.NotNull(capturedEnv);
        Assert.Equal("true", capturedEnv[KnownConfigNames.SuppressCliRunHook]);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("", true)]
    [InlineData("false", false)]
    public async Task GetAppHostInformationAsync_UsesAspireHostingAppHostPackageVersion(string hostProperty, bool expectedHost)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                Assert.Contains("-getItem:PackageReference,AspireProjectOrPackageReference,PackageVersion", args);
                invocationOptions.StandardOutputCallback?.Invoke($$"""
                    {
                      "Properties": {
                        "MSBuildVersion": "17.0.0",
                        "IsAspireHost": "{{hostProperty}}"
                      },
                      "Items": {
                        "PackageReference": [
                          {
                            "Identity": "Aspire.Hosting.AppHost",
                            "Version": "13.0.0"
                          }
                        ]
                      }
                    }
                    """);
            },
            0);

        var result = await runner.GetAppHostInformationAsync(projectFile, new DotNetCliOptions(), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expectedHost, result.IsAspireHost);
        Assert.Equal(expectedHost ? "13.0.0" : null, result.AspireHostingVersion);
    }

    [Fact]
    public async Task GetAppHostInformationAsync_UsesAspireHostingAppHostCentralPackageVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (_, _, _, invocationOptions) =>
            {
                invocationOptions.StandardOutputCallback?.Invoke("""
                    {
                      "Properties": {
                        "MSBuildVersion": "17.0.0",
                        "IsAspireHost": "true"
                      },
                      "Items": {
                        "PackageVersion": [
                          {
                            "Identity": "Aspire.Hosting.AppHost",
                            "Version": "13.0.1"
                          }
                        ]
                      }
                    }
                    """);
            },
            0);

        var result = await runner.GetAppHostInformationAsync(projectFile, new DotNetCliOptions(), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.IsAspireHost);
        Assert.Equal("13.0.1", result.AspireHostingVersion);
    }

    [Fact]
    public async Task GetProjectItemsAndPropertiesAsync_UsesMsBuild_ForCsProjFile()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, invocationOptions) =>
            {
                // Verify that "msbuild" command is used for .csproj files
                Assert.Contains("msbuild", args);
                Assert.DoesNotContain("build", args);
                Assert.NotNull(env);
                Assert.Equal("1", env["DOTNET_CLI_TELEMETRY_OPTOUT"]);
                Assert.Equal("1", env["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"]);

                // Provide valid JSON output
                invocationOptions.StandardOutputCallback?.Invoke("{\"Properties\":{\"MSBuildVersion\":\"17.0.0\",\"AspireHostingSDKVersion\":\"9.0.0\"},\"Items\":{\"PackageReference\":[]}}");
            },
            0);

        await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            ["PackageReference"],
            ["AspireHostingSDKVersion"],
            targets: [],
            options,
            CancellationToken.None
        );
    }

    [Fact]
    public async Task GetProjectItemsAndPropertiesAsync_EmitsTargetSwitch_WhenTargetsRequested()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                // The Run* properties need ComputeRunArguments to have executed before
                // -getProperty reads them, so the runner must add -t:ComputeRunArguments.
                Assert.Contains("-t:ComputeRunArguments;Build", args);

                invocationOptions.StandardOutputCallback?.Invoke("{\"Properties\":{\"MSBuildVersion\":\"17.0.0\",\"RunCommand\":\"/bin/AppHost\"},\"Items\":{}}");
            },
            0);

        var (exitCode, output) = await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            items: [],
            properties: ["RunCommand"],
            targets: ["ComputeRunArguments", "Build"],
            options,
            CancellationToken.None
        );

        Assert.Equal(0, exitCode);
        Assert.NotNull(output);
    }

    [Fact]
    public async Task ComputeRunArgumentsPopulatesRunPropertiesForSdkProject()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "RunPropertiesApp"));
        var projectFile = new FileInfo(Path.Combine(projectDirectory.FullName, "RunPropertiesApp.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <StartArguments>--from-msbuild</StartArguments>
                <RunWorkingDirectory>relative-working-directory</RunWorkingDirectory>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory.FullName, "Program.cs"), "Console.WriteLine(\"Hello\");");

        var processStartInfo = new ProcessStartInfo(GetDotNetExecutablePath())
        {
            WorkingDirectory = projectDirectory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        processStartInfo.ArgumentList.Add("msbuild");
        processStartInfo.ArgumentList.Add(projectFile.FullName);
        processStartInfo.ArgumentList.Add("-restore");
        processStartInfo.ArgumentList.Add("-t:ComputeRunArguments");
        processStartInfo.ArgumentList.Add("-getProperty:RunCommand,RunArguments,RunWorkingDirectory");
        processStartInfo.ArgumentList.Add("-nologo");
        // -getProperty sends all MSBuild logging to stderr, and NuGet audit fetches vulnerability
        // data over the network. A transient feed failure then surfaces as warning NU1900 on stderr
        // even though restore and ComputeRunArguments succeed, so keep this test off the network.
        processStartInfo.ArgumentList.Add("-p:NuGetAudit=false");
        // When a newly launched MSBuild server misses the client's connect window (common on loaded CI
        // runners), MSBuild writes "MSBuild server unavailable: ..." to stderr and falls back to an
        // in-process build. Build in-process so the stderr assertion only sees diagnostics from this project.
        processStartInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        using var process = Process.Start(processStartInfo) ?? throw new InvalidOperationException("Failed to start dotnet msbuild.");
        var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, process.ExitCode);
        using var jsonDocument = JsonDocument.Parse(stdout);
        var properties = jsonDocument.RootElement.GetProperty("Properties");
        Assert.False(string.IsNullOrWhiteSpace(properties.GetProperty("RunCommand").GetString()));
        Assert.Equal("--from-msbuild", properties.GetProperty("RunArguments").GetString());
        Assert.Equal(Path.Combine(projectDirectory.FullName, "relative-working-directory"), properties.GetProperty("RunWorkingDirectory").GetString());
        Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
    }

    [Fact]
    public async Task GetProjectItemsAndPropertiesAsync_OmitsTargetSwitch_WhenNoTargetsRequested()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                // No targets requested means no -t: switch should be added so MSBuild only
                // evaluates the project (the existing fast property/item probe behavior).
                Assert.DoesNotContain(args, a => a.StartsWith("-t:", StringComparison.Ordinal));

                invocationOptions.StandardOutputCallback?.Invoke("{\"Properties\":{\"MSBuildVersion\":\"17.0.0\",\"AspireHostingSDKVersion\":\"9.0.0\"},\"Items\":{\"PackageReference\":[]}}");
            },
            0);

        await runner.GetProjectItemsAndPropertiesAsync(
            projectFile,
            ["PackageReference"],
            ["AspireHostingSDKVersion"],
            targets: [],
            options,
            CancellationToken.None
        );
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 1)]
    public async Task SearchPackagesAsync_ResolvesSourceNamesInLiveAndCachedResults(
        bool exactMatch, bool sharedLocation, int take)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var otherSource = sharedLocation
            ? "https://selected.example/v3/index.json"
            : "https://other.example/v3/index.json";
        var configFile = new FileInfo(Path.Combine(workspace.Path, "NuGet.Config"));
        await File.WriteAllTextAsync(configFile.FullName, $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="selected" value="https://selected.example/v3/index.json" />
                <add key="https://selected.example/v3/index.json" value="{otherSource}" />
              </packageSources>
            </configuration>
            """);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var executionContext = workspace.CreateExecutionContext();
        var diskCache = new DiskCache(
            NullLogger<DiskCache>.Instance, executionContext, provider.GetRequiredService<IConfiguration>());
        var (runner, executor) = DotNetCliRunnerTestHelper.CreateWithRetry(
            provider,
            executionContext,
            (_, _) => (0, """
                {
                  "version": 2,
                  "searchResult": [
                    {"sourceName":"selected","packages":[{"id":"Aspire.Hosting.SourceProbe","latestVersion":"1.0.0"}]},
                    {"sourceName":"https://selected.example/v3/index.json","packages":[{"id":"Aspire.Hosting.SourceProbe","latestVersion":"9.0.0"}]}
                  ]
                }
                """),
            diskCache: diskCache);

        for (var iteration = 0; iteration < 2; iteration++)
        {
            var result = await runner.SearchPackagesAsync(
                workspace.WorkspaceRoot, "Aspire.Hosting.SourceProbe", exactMatch, prerelease: false,
                take, skip: 0, configFile, useCache: true,
                new DotNetCliOptions { SuppressLogging = true }, NuGetTestHelper.CreateClient(), TestContext.Current.CancellationToken);

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.NotNull(result.Packages);
            Assert.Equal(
                [("Aspire.Hosting.SourceProbe", "1.0.0", "https://selected.example/v3/index.json"),
                 ("Aspire.Hosting.SourceProbe", "9.0.0", otherSource)],
                result.Packages.Select(package => (package.Id, package.Version, package.Source)));
            Assert.Empty(result.FailedSources);
            Assert.Equal(!exactMatch && take == 1, result.HasFullSourcePage);
            Assert.Equal(1, executor.AttemptCount);
        }
    }

    [Fact]
    public async Task SearchPackagesAsyncRetriesOnFailureAndSucceedsOnSecondAttempt()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DotNetCliRunner>>();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var (runner, executor) = DotNetCliRunnerTestHelper.CreateWithRetry(
            provider,
            executionContext,
            (attempt, options) =>
            {
                // First attempt fails, second succeeds
                if (attempt == 1)
                {
                    return (1, null);
                }

                return (0, "{\"version\":1,\"searchResult\":[{\"sourceName\":\"nuget.org\",\"packages\":[{\"id\":\"Aspire.Hosting.Redis\",\"latestVersion\":\"9.0.0\"}]}]}");
            },
            logger: logger
        );

        var options = new DotNetCliOptions { SuppressLogging = true };

        var result = await runner.SearchPackagesAsync(
            workspace.WorkspaceRoot,
            "Aspire.Hosting",
            exactMatch: false,
            prerelease: false,
            take: 100,
            skip: 0,
            nugetConfigFile: null,
            useCache: false,
            options,
            NuGetTestHelper.CreateClient(),
            CancellationToken.None
        );

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Packages);
        Assert.Equal(2, executor.AttemptCount);
    }

    [Fact]
    public async Task SearchPackagesAsyncRetriesMaxTimesAndReturnsFailure()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DotNetCliRunner>>();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var (runner, executor) = DotNetCliRunnerTestHelper.CreateWithRetry(
            provider,
            executionContext,
            (attempt, options) =>
            {
                // Always fail
                return (1, null);
            },
            logger: logger
        );

        var options = new DotNetCliOptions { SuppressLogging = true };

        var result = await runner.SearchPackagesAsync(
            workspace.WorkspaceRoot,
            "Aspire.Hosting",
            exactMatch: false,
            prerelease: false,
            take: 100,
            skip: 0,
            nugetConfigFile: null,
            useCache: false,
            options,
            NuGetTestHelper.CreateClient(),
            CancellationToken.None
        );

        Assert.Equal(1, result.ExitCode);
        Assert.Null(result.Packages);
        Assert.Equal(3, executor.AttemptCount); // Should have attempted 3 times
    }

    [Fact]
    public async Task SearchPackagesAsyncSucceedsOnFirstAttemptWithoutRetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DotNetCliRunner>>();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var (runner, executor) = DotNetCliRunnerTestHelper.CreateWithRetry(
            provider,
            executionContext,
            (attempt, options) =>
            {
                // Always succeed
                return (0, "{\"version\":1,\"searchResult\":[{\"sourceName\":\"nuget.org\",\"packages\":[{\"id\":\"Aspire.Hosting.Redis\",\"latestVersion\":\"9.0.0\"}]}]}");
            },
            logger: logger
        );

        var options = new DotNetCliOptions { SuppressLogging = true };

        var result = await runner.SearchPackagesAsync(
            workspace.WorkspaceRoot,
            "Aspire.Hosting",
            exactMatch: false,
            prerelease: false,
            take: 100,
            skip: 0,
            nugetConfigFile: null,
            useCache: false,
            options,
            NuGetTestHelper.CreateClient(),
            CancellationToken.None
        );

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Packages);
        Assert.Equal(1, executor.AttemptCount); // Should have attempted only once
    }

    [Fact]
    public async Task SearchPackagesAsyncPreservesRedactedSourceFailures()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var configFile = new FileInfo(Path.Combine(workspace.Path, "NuGet.Config"));
        await File.WriteAllTextAsync(configFile.FullName, """
            <configuration>
              <packageSources>
                <clear />
                <add key="public-feed" value="https://public.example/v3/index.json" />
              </packageSources>
            </configuration>
            """);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            CreateExecutionContext(workspace.WorkspaceRoot),
            (_, _, _, options) => options.StandardOutputCallback?.Invoke(
                """
                {
                  "version": 2,
                  "problems": [],
                  "searchResult": [
                    {
                      "sourceName": "https://private.example/v3/index.json?sig=secret",
                      "problems": [{"problemType": "Error", "text": "Diagnostic with secret"}],
                      "packages": []
                    },
                    {
                      "sourceName": "public-feed",
                      "problems": [{"problemType": "Warning", "text": "A warning"}],
                      "packages": [{"id": "Aspire.Hosting.Redis", "latestVersion": "1.0.0"}]
                    }
                  ]
                }
                """),
            0);

        var result = await runner.SearchPackagesAsync(
            workspace.WorkspaceRoot, "Aspire.Hosting", exactMatch: false, prerelease: false,
            take: 100, skip: 0, nugetConfigFile: configFile, useCache: false,
            new DotNetCliOptions { SuppressLogging = true }, NuGetTestHelper.CreateClient(), TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(["https://private.example/v3/index.json"], result.FailedSources);
        Assert.Equal("Aspire.Hosting.Redis", Assert.Single(result.Packages!).Id);
    }

    [Fact]
    public async Task SearchPackagesAsync_WithExactMatch_UsesExactMatchFlagWithoutPaginationArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions { SuppressLogging = true };
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, _, invocationOptions) =>
            {
                Assert.Contains("package", args);
                Assert.Contains("search", args);
                Assert.Contains("Aspire.Hosting.Redis", args);
                Assert.Contains("--exact-match", args);
                Assert.DoesNotContain("--take", args);
                Assert.DoesNotContain("--skip", args);

                invocationOptions.StandardOutputCallback?.Invoke(
                    """
                    {"version":1,"searchResult":[{"sourceName":"nuget.org","packages":[{"id":"Aspire.Hosting.Redis","latestVersion":"13.3.0"}]}]}
                    """);
            },
            0);

        var result = await runner.SearchPackagesAsync(
            workspace.WorkspaceRoot,
            "Aspire.Hosting.Redis",
            exactMatch: true,
            prerelease: false,
            take: 100,
            skip: 200,
            nugetConfigFile: null,
            useCache: false,
            options,
            NuGetTestHelper.CreateClient(),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Collection(
            result.Packages!,
            package =>
            {
                Assert.Equal("Aspire.Hosting.Redis", package.Id);
                Assert.Equal("13.3.0", package.Version);
            });
    }

    [Fact]
    public async Task InstallTemplateAsync_UsesLocalPackagePathForLocalFolderSource()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var packageVersion = "13.3.0-local.1";
        var packagesDirectory = workspace.WorkspaceRoot.CreateSubdirectory("packages");
        var packagePath = Path.Combine(packagesDirectory.FullName, $"Aspire.ProjectTemplates.{packageVersion}.nupkg");
        await File.WriteAllTextAsync(packagePath, string.Empty);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        var provider = services.BuildServiceProvider();
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var invocationCount = 0;
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, _, workingDirectory, _) =>
            {
                invocationCount++;
                Assert.Equal(workspace.WorkspaceRoot.FullName, workingDirectory.FullName);
                Assert.Equal("new", args[0]);

                switch (invocationCount)
                {
                    case 1:
                        Assert.Equal("uninstall", args[1]);
                        Assert.Equal("Aspire.ProjectTemplates", args[2]);
                        Assert.DoesNotContain("--force", args);
                        Assert.DoesNotContain("--nuget-source", args);
                        break;
                    case 2:
                        Assert.Equal("install", args[1]);
                        Assert.Equal(packagePath, args[2]);
                        Assert.DoesNotContain("--force", args);
                        Assert.DoesNotContain("--nuget-source", args);
                        break;
                    default:
                        Assert.Fail($"Unexpected dotnet invocation {invocationCount}.");
                        break;
                }
            },
            0);

        var result = await runner.InstallTemplateAsync(
            "Aspire.ProjectTemplates",
            packageVersion,
            nugetConfigFile: null,
            nugetSource: "packages",
            force: true,
            new DotNetCliOptions(),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(packageVersion, result.TemplateVersion);
        Assert.Equal(2, invocationCount);
    }

    [Theory]
    [InlineData("Success: Aspire.ProjectTemplates@13.2.0-preview.1.26101.12 installed the following templates:", true, "13.2.0-preview.1.26101.12")] // New .NET 10.0 SDK format with @ separator
    [InlineData("Success: Aspire.ProjectTemplates::13.2.0-preview.1.26101.12 installed the following templates:", true, "13.2.0-preview.1.26101.12")] // Old SDK format with :: separator
    [InlineData("Some other output", false, null)] // Missing success line
    [InlineData("Success: Aspire.ProjectTemplates installed the following templates:", false, null)] // Invalid format without version separator
    public void TryParsePackageVersionFromStdout_ParsesCorrectly(string stdout, bool expectedResult, string? expectedVersion)
    {
        // Act
        var result = DotNetCliRunner.TryParsePackageVersionFromStdout(stdout, out var version);

        // Assert
        Assert.Equal(expectedResult, result);
        Assert.Equal(expectedVersion, version);
    }

    [Fact]
    public async Task RunAsyncIncludesNoBuildFlagWhenNoBuildIsTrue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify that --no-build is included when noBuild is true
                Assert.Contains("run", args);
                Assert.Contains("--no-build", args);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: true, // This should add --no-build
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotIncludeNoBuildFlagWhenNoBuildIsFalse()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify that --no-build is NOT included when noBuild is false
                Assert.Contains("run", args);
                Assert.DoesNotContain("--no-build", args);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false, // This should NOT add --no-build
            noRestore: false,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncIncludesNoRestoreFlagWhenNoRestoreIsTrueAndNoBuildIsFalse()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify that --no-restore is included when noRestore is true and noBuild is false
                Assert.Contains("run", args);
                Assert.Contains("--no-restore", args);
                Assert.DoesNotContain("--no-build", args);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: false,
            noRestore: true, // This should add --no-restore
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncDoesNotIncludeNoRestoreFlagWhenNoBuildIsTrue()
    {
        // --no-build implies --no-restore, so we should not include --no-restore when --no-build is specified
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                // Verify that --no-restore is NOT included when noBuild is true (because --no-build implies --no-restore)
                Assert.Contains("run", args);
                Assert.Contains("--no-build", args);
                Assert.DoesNotContain("--no-restore", args);
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: true, // --no-build implies --no-restore
            noRestore: true, // This should be ignored because noBuild is true
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunAsyncSetsCliLogFilePathEnvironmentVariable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(projectFile.FullName, "Not a real project file.");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var options = new DotNetCliOptions();

        Dictionary<string, string>? capturedEnv = null;
        var executionContext = CreateExecutionContext(workspace.WorkspaceRoot);
        var runner = DotNetCliRunnerTestHelper.Create(
            provider,
            executionContext,
            (args, env, _, _) =>
            {
                capturedEnv = env?.ToDictionary();
            },
            0);

        var exitCode = await runner.RunAsync(
            projectFile: projectFile,
            watch: false,
            noBuild: true,
            noRestore: true,
            args: ["--operation", "inspect"],
            env: new Dictionary<string, string>(),
            null,
            options,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.NotNull(capturedEnv);
        Assert.Equal(executionContext.LogFilePath, capturedEnv[KnownConfigNames.CliLogFilePath]);
    }

    private sealed class ExitedProcessExecution(
        IReadOnlyList<string> arguments,
        IDictionary<string, string>? environmentVariables,
        int exitCode) : IChildProcess
    {
        private bool _started;

        public string FileName => "dotnet";

        public IReadOnlyList<string> Arguments { get; } = arguments;

        public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; } = environmentVariables?.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value)
            ?? new Dictionary<string, string?>();

        public int ProcessId => Environment.ProcessId;

        public DateTimeOffset? StartTime => DateTimeOffset.UtcNow;

        public bool HasExited => _started;

        public int ExitCode => exitCode;

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _started = true;
            return Task.FromResult(true);
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Task.FromResult(exitCode);

        public void Kill(bool entireProcessTree)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
