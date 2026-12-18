// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.Shared.DotnetWatch;
using Aspire.Tests.Utils;
using Xunit;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// The .NET watch payload scenario. The packed Aspire.Hosting.Dotnet package ships one .NET watcher per supported SDK major,
/// the watch host and the project evaluation adapter; AppHosts on each SDK major that restore it record its tools folders,
/// its executables start, and nothing is downloaded or installed after restore.
/// </summary>
public sealed class WatchPayloadTests(ITestOutputHelper output)
{
    private const string AppHostName = "WatchPayload.AppHost";

    private const string ToolsFolder = $"tools/{DotnetWatchPayload.ToolsFolderName}/";
    private const string WatchHostFolder = $"tools/{DotnetWatchPayload.WatchHostFolderName}/";
    private const string WatcherDepsFileName = DotnetWatchPayload.ToolName + ".deps.json";
    private const string WatcherRuntimeConfigFileName = DotnetWatchPayload.ToolName + ".runtimeconfig.json";

    public static TheoryData<int> SdkMajors => new(PinnedWatchers.Versions.Keys);

    [Fact]
    public void PackageShipsEachPinnedWatcherTheWatchHostAndTheBuildTargets()
    {
        using var package = NuGetPackage.Open(PackedPackages.Current.DotnetPackagePath);

        Assert.True(package.Contains("buildTransitive/Aspire.Hosting.Dotnet.targets"), $"'{package.Path}' has no buildTransitive targets.");

        // One folder per pinned SDK major, and nothing else.
        Assert.Equal(
            PinnedWatchers.Versions.Keys.Select(static major => major.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal),
            package.Files
                .Where(static file => file.StartsWith(ToolsFolder, StringComparison.Ordinal))
                .Select(static file => file[ToolsFolder.Length..].Split('/')[0])
                .Distinct()
                .Order(StringComparer.Ordinal));

        // Satellite resource assemblies are left out of every payload (the watchers' messages are English).
        Assert.All(
            package.Files.Where(static file => file.StartsWith("tools/", StringComparison.Ordinal)),
            file => Assert.False(file.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase), $"'{package.Path}' has the satellite assembly '{file}'."));

        foreach (var (major, version) in PinnedWatchers.Versions)
        {
            var folder = $"{ToolsFolder}{major}/";
            string[] requiredFiles =
            [
                DotnetWatchPayload.ToolAssemblyFileName,
                WatcherDepsFileName,
                WatcherRuntimeConfigFileName,
                .. DotnetWatchPayload.HotReloadAgentPaths,
            ];
            Assert.All(requiredFiles, file => Assert.True(package.Contains(folder + file), $"'{package.Path}' has no '{folder}{file}'."));

            var depsJson = package.ReadAllText(folder + WatcherDepsFileName);
            Assert.Equal(version, DotnetAppManifests.GetLibraryVersion(depsJson, DotnetWatchPayload.ToolName));
            Assert.All(
                DotnetAppManifests.GetRuntimeAssetFiles(depsJson),
                file => Assert.True(package.Contains(folder + file), $"'{package.Path}' has no '{folder}{file}', a runtime asset of the .NET {major} watcher."));
        }

        // The watch host with its runtime assets, and the evaluation adapter with its SDK query project.
        var watchHostDepsJson = package.ReadAllText(WatchHostFolder + Path.ChangeExtension(DotnetWatchHostProtocol.AssemblyFileName, ".deps.json"));
        Assert.Equal(
            new[]
            {
                DotnetWatchHostProtocol.AssemblyFileName,
                Path.ChangeExtension(DotnetWatchHostProtocol.AssemblyFileName, ".deps.json"),
                Path.ChangeExtension(DotnetWatchHostProtocol.AssemblyFileName, ".runtimeconfig.json"),
                DotnetWatchProjectEvaluationProtocol.AssemblyFileName,
                DotnetWatchProjectEvaluationProtocol.SdkQueryProjectFileName,
            }
            .Concat(DotnetAppManifests.GetRuntimeAssetFiles(watchHostDepsJson))
            .Distinct()
            .Order(StringComparer.Ordinal),
            package.Files
                .Where(static file => file.StartsWith(WatchHostFolder, StringComparison.Ordinal))
                .Select(static file => file[WatchHostFolder.Length..])
                .Order(StringComparer.Ordinal));

        // The watchers ship inside the package, so a dependency on the watcher tool package would only make NuGet acquire
        // it as well (or fail, since a tool package cannot be a dependency).
        Assert.All(
            package.Dependencies,
            dependency => Assert.False(
                string.Equals(dependency.Id, DotnetWatchPayload.ToolName, StringComparison.OrdinalIgnoreCase),
                $"'{package.Path}' depends on the watcher tool package ({dependency})."));
    }

    [Fact]
    public void VersionsRuntimeConfigsLowerOnlyTheFrameworkVersions()
    {
        using var package = NuGetPackage.Open(PackedPackages.Current.DotnetPackagePath);

        foreach (var (major, version) in PinnedWatchers.Versions)
        {
            var folder = $"{ToolsFolder}{major}/";
            // The test project copies upstream's runtimeconfig of each pinned watcher into its output.
            var upstreamPath = Path.Combine(AppContext.BaseDirectory, "upstream-watchers", version, WatcherRuntimeConfigFileName);

            Assert.True(
                File.ReadAllBytes(upstreamPath).AsSpan().SequenceEqual(package.ReadAllBytes(folder + WatcherRuntimeConfigFileName)),
                $"'{package.Path}' has a '{folder}{WatcherRuntimeConfigFileName}' that differs from the one in the .NET {major} watcher package '{upstreamPath}'.");

            var versionsFile = folder + DotnetWatchPayload.VersionsRuntimeConfigFileName;
            if (PinnedWatchers.IsPrerelease(version))
            {
                // A prerelease watcher needs its own prerelease runtime or a newer one, so it keeps only upstream's file.
                Assert.False(package.Contains(versionsFile), $"'{package.Path}' has '{versionsFile}' for the prerelease watcher {version}.");
                continue;
            }

            var versions = DotnetAppManifests.ParseRuntimeConfig(package.ReadAllText(versionsFile));
            var lowered = $"{major}.0.0";
            Assert.Equal(
                new (string Name, string Version)[] { ("Microsoft.NETCore.App", lowered), ("Microsoft.AspNetCore.App", lowered) },
                DotnetAppManifests.GetFrameworks(versions));

            var upstream = DotnetAppManifests.ParseRuntimeConfig(File.ReadAllText(upstreamPath));
            Assert.True(
                JsonNode.DeepEquals(upstream["runtimeOptions"]?["configProperties"], versions["runtimeOptions"]?["configProperties"]),
                $"The configProperties of '{versionsFile}' differ from upstream's:{Environment.NewLine}{versions}{Environment.NewLine}{upstream}");

            // Apart from the two framework versions, the file is upstream's.
            foreach (var framework in upstream["runtimeOptions"]?["frameworks"]?.AsArray() ?? new JsonArray())
            {
                framework!["version"] = lowered;
            }

            Assert.True(
                JsonNode.DeepEquals(upstream, versions),
                $"'{versionsFile}' differs from upstream's runtimeconfig in more than the framework versions:{Environment.NewLine}{versions}");
        }
    }

    [Theory]
    [MemberData(nameof(SdkMajors))]
    public async Task RestoredToolsAreRecordedByTheAppHostAndStartWithoutAcquisition(int sdkMajor)
    {
        var sdk = TestSdkLocator.Require(sdkMajor);
        var packages = PackedPackages.Current;
        var log = TestLog.Create($"{nameof(WatchPayloadTests)}-sdk{sdkMajor}");
        using var workspace = AppHostWorkspace.Create(output, log, sdk, packages);
        try
        {
            await RunScenarioAsync(workspace, log, sdkMajor, TestContext.Current.CancellationToken);
        }
        catch
        {
            workspace.CaptureForDiagnosis();
            throw;
        }
    }

    private static async Task RunScenarioAsync(AppHostWorkspace workspace, TestLog log, int sdkMajor, CancellationToken cancellationToken)
    {
        var appHost = workspace.WriteAppHost(AppHostName, $"net{sdkMajor}.0");
        var assetsFile = Path.Combine(Path.GetDirectoryName(appHost)!, "obj", "project.assets.json");

        var restore = await workspace.RunDotnetAsync(
            ["restore", appHost, "--configfile", workspace.NuGetConfigPath, "-nologo", "-v:minimal", $"-bl:{log.GetPath("restore.binlog")}"],
            TimeSpan.FromMinutes(10),
            cancellationToken);
        Assert.True(restore.Succeeded, $"The AppHost did not restore:{Environment.NewLine}{restore.Describe()}");
        var afterRestore = CaptureState("after-restore");

        // The steps after restore. The tools start even when the build fails, so that every check below reports.
        var build = await workspace.RunDotnetAsync(
            ["build", appHost, "--no-restore", "-nologo", "-v:minimal", $"-bl:{log.GetPath("build.binlog")}"],
            TimeSpan.FromMinutes(5),
            cancellationToken);
        IReadOnlyDictionary<string, string>? properties = null;
        IReadOnlyDictionary<string, string?>? metadata = null;
        if (build.Succeeded)
        {
            properties = await workspace.GetPropertiesAsync(appHost, ["TargetPath", "NETCoreSdkVersion"], cancellationToken);
            metadata = AssemblyMetadataReader.Read(properties["TargetPath"]);
        }

        // NuGet extracts the package into <global packages folder>/<lowercase id>/<lowercase version>/.
        var packageFolder = Path.Combine(
            workspace.NuGetPackagesDirectory,
            PackedPackages.DotnetPackageId.ToLowerInvariant(),
            workspace.Packages.Version.ToLowerInvariant());
        var toolsDirectory = Path.Combine(packageFolder, "tools", DotnetWatchPayload.ToolsFolderName) + Path.DirectorySeparatorChar;
        var watchHostDirectory = Path.Combine(packageFolder, "tools", DotnetWatchPayload.WatchHostFolderName) + Path.DirectorySeparatorChar;

        var watcherPath = Path.Combine(toolsDirectory, sdkMajor.ToString(CultureInfo.InvariantCulture), DotnetWatchPayload.ToolAssemblyFileName);
        var watcherProblems = DotnetWatchPayload.FindToolProblems(watcherPath);
        var watcher = DotnetWatchPayload.CreateWatcherExecTarget(watcherPath);
        // The server command without its options: the watcher's own command line parser reports the missing ones, which a
        // failure that the watcher handles before parsing would not.
        var watcherStart = await workspace.RunDotnetAsync([.. watcher.GetExecArguments(), "server"], TimeSpan.FromMinutes(1), cancellationToken);

        var watchHostProblems = DotnetWatchPayload.FindWatchHostProblems(watchHostDirectory);
        var watchHost = DotnetWatchPayload.CreateWatchHostExecTarget(watchHostDirectory);
        var watchHostStart = await workspace.RunDotnetAsync([.. watchHost.GetExecArguments()], TimeSpan.FromMinutes(1), cancellationToken);

        var afterSteps = CaptureState("after-build-and-starts");

        Assert.Multiple(
            () =>
            {
                // The AppHost restored the packed packages with the pinned SDK, and records the restored package's tools.
                var assets = JsonNode.Parse(afterRestore.RestoreOutput!)!;
                Assert.Equal(
                    new[] { workspace.NuGetPackagesDirectory },
                    assets["packageFolders"]!.AsObject().Select(static folder => Path.TrimEndingDirectorySeparator(folder.Key)));
                Assert.All(
                    new[] { "Aspire.Hosting", "Aspire.Hosting.AppHost", PackedPackages.DotnetPackageId },
                    id => Assert.Equal("package", (string?)assets["libraries"]?[$"{id}/{workspace.Packages.Version}"]?["type"]));
                var restoredPackage = Path.Combine(packageFolder, $"{PackedPackages.DotnetPackageId}.{workspace.Packages.Version}.nupkg".ToLowerInvariant());
                Assert.True(
                    File.ReadAllBytes(restoredPackage).AsSpan().SequenceEqual(File.ReadAllBytes(workspace.Packages.DotnetPackagePath)),
                    $"The restored '{restoredPackage}' differs from the packed '{workspace.Packages.DotnetPackagePath}'.");

                Assert.True(build.Succeeded, $"The AppHost did not build:{Environment.NewLine}{build.Describe()}");
                Assert.Equal(workspace.Sdk.Version, properties!["NETCoreSdkVersion"]);
                Assert.Equal(toolsDirectory, metadata!.GetValueOrDefault("aspiredotnetwatchtoolsdir"));
                Assert.Equal(watchHostDirectory, metadata!.GetValueOrDefault("aspiredotnetwatchhostdir"));
            },
            () =>
            {
                // The restored watcher of this SDK major and the watch host pass Aspire's checks and start through the exec
                // descriptors that Aspire launches them with, far enough to report their usage errors.
                Assert.True(watcherProblems.Count == 0, $"The .NET {sdkMajor} watcher is incomplete:{Environment.NewLine}{string.Join(Environment.NewLine, watcherProblems)}");
                Assert.Equal(
                    Path.Combine(Path.GetDirectoryName(watcherPath)!, PinnedWatchers.IsPrerelease(PinnedWatchers.Versions[sdkMajor])
                        ? WatcherRuntimeConfigFileName
                        : DotnetWatchPayload.VersionsRuntimeConfigFileName),
                    watcher.RuntimeConfig.Path);
                Assert.False(
                    watcherStart.TimedOut || DotnetHostExitCodes.IsHostFailureOrCrash(watcherStart.ExitCode),
                    $"The .NET host did not start the .NET {sdkMajor} watcher:{Environment.NewLine}{watcherStart.Describe()}");
                // The same message as from the watcher of the build-time layout (DotnetWatchPayloadLayoutTests); the
                // watchers' messages are English, because the payload has no satellite resource assemblies.
                Assert.True(
                    watcherStart.Output.Contains("Option '--sdk' is required.", StringComparison.Ordinal),
                    $"The .NET {sdkMajor} watcher did not report the missing '--sdk' option of its server command:{Environment.NewLine}{watcherStart.Describe()}");

                Assert.True(watchHostProblems.Count == 0, $"The watch host is incomplete:{Environment.NewLine}{string.Join(Environment.NewLine, watchHostProblems)}");
                Assert.True(
                    !watchHostStart.TimedOut && watchHostStart.ExitCode == DotnetWatchHostProtocol.UsageExitCode,
                    $"The watch host did not report its usage (exit code {DotnetWatchHostProtocol.UsageExitCode}):{Environment.NewLine}{watchHostStart.Describe()}");
            },
            () =>
            {
                // Nothing was downloaded or installed after restore.
                Assert.Equal(afterRestore.Packages, afterSteps.Packages);
                Assert.Equal(afterRestore.ToolFiles, afterSteps.ToolFiles);
                Assert.Equal(afterRestore.AspireHomeFiles, afterSteps.AspireHomeFiles);
                Assert.Equal(afterRestore.RestoreOutput, afterSteps.RestoreOutput);

                // The watchers come inside Aspire.Hosting.Dotnet: restore neither fetched nor lists the watcher tool package.
                Assert.All(
                    afterSteps.Packages,
                    package => Assert.False(
                        package.StartsWith(DotnetWatchPayload.ToolName.ToLowerInvariant() + "/", StringComparison.Ordinal),
                        $"The NuGet global packages folder has the watcher tool package '{package}'."));
                Assert.All(
                    GetRestoredPackageIds(afterSteps.RestoreOutput!),
                    id => Assert.False(
                        string.Equals(id, DotnetWatchPayload.ToolName, StringComparison.OrdinalIgnoreCase),
                        $"The restore output lists the watcher tool package '{id}'."));
            });

        AcquisitionState CaptureState(string name)
        {
            var state = AcquisitionState.Capture(workspace, assetsFile);
            File.WriteAllText(log.GetPath($"state-{name}.txt"), state.Describe());
            return state;
        }
    }

    // project.assets.json lists the restored packages as libraries and the PackageDownload items of each framework:
    //   {
    //     "libraries": { "Aspire.Hosting.Dotnet/17.1.0-dev": { "type": "package", "path": "aspire.hosting.dotnet/17.1.0-dev" } },
    //     "project": { "frameworks": { "net10.0": { "downloadDependencies": [ { "name": "Some.Package", "version": "[1.0.0]" } ] } } }
    //   }
    private static IEnumerable<string> GetRestoredPackageIds(string assetsJson)
    {
        var assets = JsonNode.Parse(assetsJson)!;
        foreach (var library in assets["libraries"]?.AsObject() ?? new JsonObject())
        {
            yield return library.Key[..library.Key.IndexOf('/')];
        }

        foreach (var framework in assets["project"]?["frameworks"]?.AsObject() ?? new JsonObject())
        {
            foreach (var download in framework.Value?["downloadDependencies"]?.AsArray() ?? new JsonArray())
            {
                yield return download?["name"]?.GetValue<string>() ?? string.Empty;
            }
        }
    }
}
