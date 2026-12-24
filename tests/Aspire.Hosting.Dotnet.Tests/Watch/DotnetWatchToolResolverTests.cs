// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Hosting.Dotnet.Watch;
using Aspire.Shared.DotnetWatch;
using Microsoft.Extensions.Configuration;
using Semver;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class DotnetWatchToolResolverTests(ITestOutputHelper outputHelper)
{
    private const string RestoreAndRebuild = "Restore and rebuild the AppHost project.";
    private const string SupportedSdkHint = "Select a .NET SDK with major version 10 or 11 for the project, for example in its global.json.";
    private const string OverrideHint =
        "Set ASPIRE_DOTNET_WATCH_TOOL_PATH to a .NET watcher folder or its Microsoft.DotNet.HotReload.Watch.Aspire.dll, or remove the setting.";

    [Theory]
    [InlineData("10.0.405", 10)]
    [InlineData("10.0.100", 10)]
    [InlineData("10.0.300", 10)]
    [InlineData("11.0.101", 11)]
    [InlineData("11.0.200", 11)]
    public void ReleaseSdksUseTheShippedWatcherOfTheirMajor(string sdkVersion, int major)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);

        var result = layout.CreateResolver().ResolveTool(sdkVersion);

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        var directory = Path.Combine(layout.ToolsDirectory, major.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(major, result.Value.SdkMajor);
        Assert.Equal(WatchLayout.PinnedVersions[major].ToString(), result.Value.PinnedVersion);
        Assert.False(result.Value.IsOverride);
        Assert.Equal(
            [
                "exec",
                "--roll-forward", "Minor",
                "--runtimeconfig", Path.Combine(directory, DotnetWatchPayload.VersionsRuntimeConfigFileName),
                "--depsfile", Path.Combine(directory, "Microsoft.DotNet.HotReload.Watch.Aspire.deps.json"),
                Path.Combine(directory, DotnetWatchPayload.ToolAssemblyFileName),
            ],
            result.Value.Watcher.GetExecArguments());
    }

    [Theory]
    [InlineData("11.0.100-rc.2.26504.105", "11.0.101", false)]
    [InlineData("11.0.101-preview.1.26101.1", "11.0.101", false)]
    [InlineData("12.0.100-rc.1.26420.1", "12.0.100-rc.2.26475.1", false)]
    [InlineData("12.0.100-rc.2.26475.1", "12.0.100-rc.2.26475.1", true)]
    [InlineData("12.0.100-rc.3.26500.1", "12.0.100-rc.2.26475.1", true)]
    [InlineData("12.0.100", "12.0.100-rc.2.26475.1", true)]
    [InlineData("11.0.102-servicing.26601.1", "11.0.101", true)]
    public void PrereleaseSdkOlderThanItsMajorsWatcherIsUnsupported(string sdkVersion, string pinnedVersion, bool supported)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var pin = SemVersion.Parse(pinnedVersion, SemVersionStyles.Strict);
        var major = (int)pin.Major;
        var toolsDirectory = Path.Combine(workspace.Path, "dotnet-watch");
        var watcherDirectory = Path.Combine(toolsDirectory, $"{major}");
        DotnetWatchTestPayloads.CreateWatcher(watcherDirectory, runtimeVersion: $"{major}.0.0", versionsRuntimeVersion: pin.IsPrerelease ? null : $"{major}.0.0");
        var resolver = CreateResolver(
            new Dictionary<int, SemVersion> { [major] = pin },
            hostingAssemblyPath: null,
            new Dictionary<string, string> { [DotnetWatchToolResolver.ToolsDirectoryMetadataKey] = toolsDirectory },
            workspace.Path);

        var result = resolver.ResolveTool(sdkVersion);

        if (supported)
        {
            Assert.True(result.IsAvailable, result.Unavailable?.Details);
            Assert.Equal(Path.Combine(watcherDirectory, DotnetWatchPayload.ToolAssemblyFileName), result.Value.Watcher.AssemblyPath);
        }
        else
        {
            Assert.False(result.IsAvailable);
            Assert.Equal(DotnetWatchUnavailableReason.UnsupportedSdk, result.Unavailable.Reason);
            Assert.Equal(
                $"The project selects the prerelease .NET SDK {sdkVersion}, which is older than the .NET watcher {pinnedVersion} that Aspire.Hosting.Dotnet has for SDK major {major}.",
                result.Unavailable.Details);
            Assert.Equal(
                $"Select a release .NET SDK {major}.x, or a prerelease that is not older than {pinnedVersion}, for the project, for example in its global.json.",
                result.Unavailable.FixHint);
        }
    }

    [Theory]
    [InlineData("9.0.311", "The project selects the .NET SDK 9.0.311, and Aspire.Hosting.Dotnet has .NET watchers for SDK majors 10 and 11 only.")]
    [InlineData("12.0.100-preview.1.26101.1", "The project selects the .NET SDK 12.0.100-preview.1.26101.1, and Aspire.Hosting.Dotnet has .NET watchers for SDK majors 10 and 11 only.")]
    [InlineData("10.0", "The project selects the .NET SDK '10.0', which is not a valid SDK version.")]
    public void SdkWithoutAShippedWatcherIsUnsupported(string sdkVersion, string expectedDetails)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);

        var result = layout.CreateResolver().ResolveTool(sdkVersion);

        Assert.False(result.IsAvailable);
        Assert.Equal(new DotnetWatchUnavailable(DotnetWatchUnavailableReason.UnsupportedSdk, expectedDetails, SupportedSdkHint), result.Unavailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PackageBuiltWithoutTheWatchToolsIsReported(bool loadedFromPackage)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        // Loaded from a package, the package is the only location, so even valid AppHost metadata is not used.
        var resolver = layout.CreateResolver(
            hostingAssemblyPath: loadedFromPackage ? layout.CreatePackage(withNuspec: true) : layout.BuildOutputAssemblyPath,
            appHostMetadata: loadedFromPackage ? layout.Metadata : new Dictionary<string, string>(),
            packed: false);

        var tool = resolver.ResolveTool("10.0.405");
        var watchHost = resolver.ResolveWatchHost();

        Assert.False(tool.IsAvailable);
        Assert.False(watchHost.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.PayloadsNotPacked, tool.Unavailable.Reason);
        Assert.Equal(tool.Unavailable, watchHost.Unavailable);
        Assert.Equal("Use an Aspire.Hosting.Dotnet package that includes the .NET watch tools.", tool.Unavailable.FixHint);
    }

    [Fact]
    public void AppHostWithoutLocationMetadataIsReported()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var resolver = layout.CreateResolver(appHostMetadata: new Dictionary<string, string>());

        var tool = resolver.ResolveTool("10.0.405");
        var watchHost = resolver.ResolveWatchHost();

        Assert.False(tool.IsAvailable);
        Assert.False(watchHost.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.AppHostMetadataMissing, tool.Unavailable.Reason);
        Assert.Contains(DotnetWatchToolResolver.ToolsDirectoryMetadataKey, tool.Unavailable.Details);
        Assert.Equal(DotnetWatchUnavailableReason.AppHostMetadataMissing, watchHost.Unavailable.Reason);
        Assert.Contains(DotnetWatchToolResolver.WatchHostDirectoryMetadataKey, watchHost.Unavailable.Details);
    }

    [Theory]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.dll")]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.deps.json")]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json")]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.versions.runtimeconfig.json")]
    [InlineData(DotnetWatchTestPayloads.RuntimeAssetFileName)]
    [InlineData("hotreload/net6.0/Microsoft.AspNetCore.Watch.BrowserRefresh.dll")]
    [InlineData("hotreload/net6.0/Microsoft.Extensions.DotNetDeltaApplier.dll")]
    [InlineData("hotreload/net10.0/Microsoft.Extensions.DotNetDeltaApplier.dll")]
    public void IncompleteShippedWatcherIsReported(string missingFile)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var missingPath = Path.Combine(layout.ToolsDirectory, "10", missingFile.Replace('/', Path.DirectorySeparatorChar));
        File.Delete(missingPath);

        var result = layout.CreateResolver().ResolveTool("10.0.405");

        Assert.False(result.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.PayloadIncomplete, result.Unavailable.Reason);
        Assert.StartsWith("The .NET watcher 10.0.405 for SDK major 10 is incomplete. ", result.Unavailable.Details);
        Assert.Contains(missingPath, result.Unavailable.Details);
        Assert.Equal(RestoreAndRebuild, result.Unavailable.FixHint);
    }

    [Fact]
    public void ShippedWatcherWithAnUnreadableVersionsRuntimeConfigIsIncomplete()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var versionsRuntimeConfig = Path.Combine(layout.ToolsDirectory, "11", DotnetWatchPayload.VersionsRuntimeConfigFileName);
        File.WriteAllText(versionsRuntimeConfig, "{ \"runtimeOptions\": [] }");

        var result = layout.CreateResolver().ResolveTool("11.0.101");

        Assert.False(result.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.PayloadIncomplete, result.Unavailable.Reason);
        Assert.Contains($"The runtime configuration '{versionsRuntimeConfig}' has no 'runtimeOptions' object.", result.Unavailable.Details);
    }

    [Theory]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json")]
    [InlineData("Microsoft.DotNet.HotReload.Watch.Aspire.versions.runtimeconfig.json")]
    public void ShippedWatcherWhoseRuntimeConfigDoesNotReferenceTheRuntimeIsIncomplete(string runtimeConfigFileName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var runtimeConfig = Path.Combine(layout.ToolsDirectory, "10", runtimeConfigFileName);
        // A valid file, with which the .NET host would run the watcher as a self-contained application and fail.
        File.WriteAllText(runtimeConfig, """{ "runtimeOptions": {} }""");

        var result = layout.CreateResolver().ResolveTool("10.0.405");

        Assert.False(result.IsAvailable);
        Assert.Equal(
            new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.PayloadIncomplete,
                $"The .NET watcher 10.0.405 for SDK major 10 is incomplete. The runtime configuration '{runtimeConfig}' does not reference Microsoft.NETCore.App.",
                RestoreAndRebuild),
            result.Unavailable);
    }

    [Fact]
    public void PrereleaseWatcherWithoutAVersionsRuntimeConfigUsesItsOwn()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var toolsDirectory = Path.Combine(workspace.Path, "dotnet-watch");
        var watcherDirectory = Path.Combine(toolsDirectory, "11");
        DotnetWatchTestPayloads.CreateWatcher(watcherDirectory, runtimeVersion: "11.0.0-rc.2.26504.105", versionsRuntimeVersion: null);
        var resolver = CreateResolver(
            new Dictionary<int, SemVersion> { [11] = SemVersion.Parse("11.0.100-rc.2.26504.105", SemVersionStyles.Strict) },
            hostingAssemblyPath: null,
            new Dictionary<string, string> { [DotnetWatchToolResolver.ToolsDirectoryMetadataKey] = toolsDirectory },
            workspace.Path);

        var result = resolver.ResolveTool("11.0.100");

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        Assert.Equal(Path.Combine(watcherDirectory, "Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json"), result.Value.Watcher.RuntimeConfig.Path);
        Assert.Equal(["11.0.0-rc.2.26504.105", "11.0.0-rc.2.26504.105"], result.Value.Watcher.RuntimeConfig.Frameworks.Select(static f => f.Version.ToString()));
    }

    [Fact]
    public void PackageLocationBeatsAppHostMetadata()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var hostingAssemblyPath = layout.CreatePackage(withNuspec: true);
        var packageTools = Path.Combine(layout.PackageRoot, "tools");
        var resolver = layout.CreateResolver(hostingAssemblyPath: hostingAssemblyPath);

        var tool = resolver.ResolveTool("10.0.405");
        var watchHost = resolver.ResolveWatchHost();

        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);
        Assert.Equal(Path.Combine(packageTools, "dotnet-watch", "10", DotnetWatchPayload.ToolAssemblyFileName), tool.Value.Watcher.AssemblyPath);
        Assert.Equal(Path.Combine(packageTools, "dotnet-watch-host", DotnetWatchHostProtocol.AssemblyFileName), watchHost.Value.AssemblyPath);
    }

    [Fact]
    public void LibFolderWithoutANuspecIsNotAPackage()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var resolver = layout.CreateResolver(hostingAssemblyPath: layout.CreatePackage(withNuspec: false));

        var tool = resolver.ResolveTool("10.0.405");

        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);
        Assert.Equal(Path.Combine(layout.ToolsDirectory, "10", DotnetWatchPayload.ToolAssemblyFileName), tool.Value.Watcher.AssemblyPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OverrideReplacesTheShippedWatcher(bool namesTheAssembly, bool relative)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        // An upstream tool folder: no Aspire versions runtimeconfig, so the watcher's own one applies.
        var overrideDirectory = Path.Combine(workspace.Path, "override");
        var overrideAssembly = DotnetWatchTestPayloads.CreateWatcher(overrideDirectory, runtimeVersion: "10.0.17", versionsRuntimeVersion: null);
        var value = namesTheAssembly ? overrideAssembly : overrideDirectory;
        if (relative)
        {
            value = Path.GetRelativePath(layout.AppHostDirectory, value);
        }

        var result = layout.CreateResolver(toolPathOverride: value).ResolveTool("10.0.405");

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        Assert.True(result.Value.IsOverride);
        Assert.Null(result.Value.PinnedVersion);
        Assert.Equal(10, result.Value.SdkMajor);
        Assert.Equal(overrideAssembly, result.Value.Watcher.AssemblyPath);
        Assert.Equal(Path.Combine(overrideDirectory, "Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json"), result.Value.Watcher.RuntimeConfig.Path);
    }

    [Fact]
    public void OverrideThatNamesAShippedWatcherFolderUsesItsVersionsRuntimeConfig()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var directory = Path.Combine(layout.ToolsDirectory, "10");

        var result = layout.CreateResolver(appHostMetadata: new Dictionary<string, string>(), toolPathOverride: directory).ResolveTool("10.0.405");

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        Assert.True(result.Value.IsOverride);
        Assert.Equal(Path.Combine(directory, DotnetWatchPayload.VersionsRuntimeConfigFileName), result.Value.Watcher.RuntimeConfig.Path);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("incomplete")]
    public void InvalidOverrideIsNeverReplacedByTheShippedWatcher(string kind)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var overrideDirectory = Path.Combine(workspace.Path, "override");
        if (kind != "missing")
        {
            Directory.CreateDirectory(overrideDirectory);
        }

        if (kind == "incomplete")
        {
            DotnetWatchTestPayloads.CreateWatcher(overrideDirectory, runtimeVersion: "10.0.16", versionsRuntimeVersion: null);
            File.Delete(Path.Combine(overrideDirectory, "hotreload", "net10.0", "Microsoft.Extensions.DotNetDeltaApplier.dll"));
        }

        var result = layout.CreateResolver(toolPathOverride: overrideDirectory).ResolveTool("10.0.405");

        Assert.False(result.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.InvalidOverride, result.Unavailable.Reason);
        Assert.StartsWith(
            kind == "incomplete"
                ? $"ASPIRE_DOTNET_WATCH_TOOL_PATH names the .NET watcher '{Path.Combine(overrideDirectory, DotnetWatchPayload.ToolAssemblyFileName)}', which is incomplete."
                : $"ASPIRE_DOTNET_WATCH_TOOL_PATH is '{overrideDirectory}', but '{(kind == "missing" ? overrideDirectory : Path.Combine(overrideDirectory, DotnetWatchPayload.ToolAssemblyFileName))}' does not exist.",
            result.Unavailable.Details);
        Assert.Equal(OverrideHint, result.Unavailable.FixHint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverrideRuntimeAssetsAreCheckedAtTheirLocalPath(bool atLocalPath)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var overrideDirectory = Path.Combine(workspace.Path, "override");
        DotnetWatchTestPayloads.CreateWatcher(overrideDirectory, runtimeVersion: "10.0.17", versionsRuntimeVersion: null, runtimeAssetLocalPath: $"lib/{DotnetWatchTestPayloads.RuntimeAssetFileName}");
        var assetPath = Path.Combine(overrideDirectory, "lib", DotnetWatchTestPayloads.RuntimeAssetFileName);
        if (!atLocalPath)
        {
            // The .NET host loads the asset from its localPath, not a file of the same name next to the watcher.
            File.Move(assetPath, Path.Combine(overrideDirectory, DotnetWatchTestPayloads.RuntimeAssetFileName));
        }

        var result = layout.CreateResolver(toolPathOverride: overrideDirectory).ResolveTool("10.0.405");

        if (atLocalPath)
        {
            Assert.True(result.IsAvailable, result.Unavailable?.Details);
        }
        else
        {
            Assert.False(result.IsAvailable);
            Assert.Equal(DotnetWatchUnavailableReason.InvalidOverride, result.Unavailable.Reason);
            Assert.Contains($"The runtime asset '{assetPath}'", result.Unavailable.Details);
        }
    }

    [Fact]
    public void OverrideForAnotherSdkMajorIsReported()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var overrideAssembly = DotnetWatchTestPayloads.CreateWatcher(Path.Combine(workspace.Path, "override"), runtimeVersion: "11.0.1", versionsRuntimeVersion: "11.0.0");

        var result = layout.CreateResolver(toolPathOverride: overrideAssembly).ResolveTool("10.0.405");

        Assert.False(result.IsAvailable);
        Assert.Equal(
            new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.OverrideForAnotherMajor,
                $"ASPIRE_DOTNET_WATCH_TOOL_PATH names the .NET watcher '{overrideAssembly}', which works with .NET 11 SDKs, but the project selects the .NET SDK 10.0.405.",
                "Set ASPIRE_DOTNET_WATCH_TOOL_PATH to a .NET watcher for .NET 10 SDKs, or remove the setting."),
            result.Unavailable);
    }

    [Fact]
    public void OverrideWorksForAnSdkMajorWithoutAShippedWatcher()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var overrideAssembly = DotnetWatchTestPayloads.CreateWatcher(Path.Combine(workspace.Path, "override"), runtimeVersion: "12.0.0-rc.1.26420.1", versionsRuntimeVersion: null);

        var result = layout.CreateResolver(toolPathOverride: overrideAssembly).ResolveTool("12.0.100-rc.1.26420.1");

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        Assert.Equal(12, result.Value.SdkMajor);
        Assert.Equal(overrideAssembly, result.Value.Watcher.AssemblyPath);
    }

    [Fact]
    public void OverrideIsReadFromTheAppHostConfiguration()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var appHostDirectory = Path.Combine(workspace.Path, "apphost");
        var overrideAssembly = DotnetWatchTestPayloads.CreateWatcher(Path.Combine(appHostDirectory, "tools", "watcher"), runtimeVersion: "10.0.16", versionsRuntimeVersion: null);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DotnetWatchToolResolver.ToolPathConfigurationKey] = Path.Combine("tools", "watcher") })
            .Build();

        var result = new DotnetWatchToolResolver(appHostAssembly: null, appHostDirectory, configuration, new DotnetWatchRuntimeInventory()).ResolveTool("10.0.405");

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        Assert.Equal(overrideAssembly, result.Value.Watcher.AssemblyPath);
    }

    [Fact]
    public void ResolvesTheWatchHost()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);

        var result = layout.CreateResolver().ResolveWatchHost();

        Assert.True(result.IsAvailable, result.Unavailable?.Details);
        var hostPath = Path.Combine(layout.WatchHostDirectory, DotnetWatchHostProtocol.AssemblyFileName);
        Assert.Equal(
            [
                "exec",
                "--roll-forward", "Major",
                "--runtimeconfig", Path.ChangeExtension(hostPath, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(hostPath, ".deps.json"),
                hostPath,
            ],
            result.Value.GetExecArguments());
    }

    [Theory]
    [InlineData(DotnetWatchTestPayloads.RuntimeAssetFileName)]
    [InlineData(DotnetWatchProjectEvaluationProtocol.AssemblyFileName)]
    [InlineData(DotnetWatchProjectEvaluationProtocol.SdkQueryProjectFileName)]
    public void IncompleteWatchHostIsReported(string missingFileName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var missingPath = Path.Combine(layout.WatchHostDirectory, missingFileName);
        File.Delete(missingPath);

        var result = layout.CreateResolver().ResolveWatchHost();

        Assert.False(result.IsAvailable);
        Assert.Equal(DotnetWatchUnavailableReason.WatchHostMissing, result.Unavailable.Reason);
        Assert.Contains(missingPath, result.Unavailable.Details);
        Assert.Equal(RestoreAndRebuild, result.Unavailable.FixHint);
    }

    [Fact]
    public void WatchHostWhoseRuntimeConfigDoesNotReferenceTheRuntimeIsIncomplete()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var runtimeConfig = Path.Combine(layout.WatchHostDirectory, "Aspire.Hosting.Dotnet.WatchHost.runtimeconfig.json");
        File.WriteAllText(runtimeConfig, """{ "runtimeOptions": { "frameworks": [] } }""");

        var result = layout.CreateResolver().ResolveWatchHost();

        Assert.False(result.IsAvailable);
        Assert.Equal(
            new DotnetWatchUnavailable(
                DotnetWatchUnavailableReason.WatchHostMissing,
                $"The .NET watch host in '{layout.WatchHostDirectory}{Path.DirectorySeparatorChar}' is incomplete. The runtime configuration '{runtimeConfig}' does not reference Microsoft.NETCore.App.",
                RestoreAndRebuild),
            result.Unavailable);
    }

    [Theory]
    [InlineData("Microsoft.NETCore.App 10.0.5 [/dotnet/shared/Microsoft.NETCore.App]\nMicrosoft.AspNetCore.App 10.0.5 [/dotnet/shared/Microsoft.AspNetCore.App]", true)]
    [InlineData("Microsoft.NETCore.App 10.0.0-rc.2.25502.107 [/dotnet/shared/Microsoft.NETCore.App]\nMicrosoft.AspNetCore.App 10.0.0-rc.2.25502.107 [/dotnet/shared/Microsoft.AspNetCore.App]", false)]
    [InlineData("Microsoft.NETCore.App 10.0.5 [/dotnet/shared/Microsoft.NETCore.App]", false)]
    [InlineData("Microsoft.NETCore.App 11.0.1 [/dotnet/shared/Microsoft.NETCore.App]\nMicrosoft.AspNetCore.App 11.0.1 [/dotnet/shared/Microsoft.AspNetCore.App]", false)]
    public async Task ShippedWatcherRunsOnAnyRuntimePatchOfItsMajor(string listRuntimesOutput, bool available)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var resolver = layout.CreateResolver(runtimeInventory: new DotnetWatchRuntimeInventory((_, _) => Task.FromResult(listRuntimesOutput)));
        var tool = resolver.ResolveTool("10.0.405");
        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);

        var unavailable = await resolver.CheckRuntimeAsync(tool.Value.Watcher, layout.DotnetExecutablePath, CancellationToken.None);

        if (available)
        {
            Assert.Null(unavailable);
        }
        else
        {
            Assert.NotNull(unavailable);
            Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, unavailable.Reason);
            Assert.Contains("Microsoft.AspNetCore.App 10.0.0", unavailable.Details);
            Assert.Contains("roll-forward policy Minor", unavailable.Details);
        }
    }

    [Fact]
    public async Task ShippedWatcherNeedsTheRuntimeThatTheSelectedAspNetCoreRequires()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var listRuntimesOutput = CreateAspNetCoreInstallation(
            layout,
            """{ "runtimeOptions": { "rollForward": "LatestPatch", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.16" } } }""",
            netCoreVersion: "10.0.2",
            out _);
        var resolver = layout.CreateResolver(runtimeInventory: new DotnetWatchRuntimeInventory((_, _) => Task.FromResult(listRuntimesOutput)));
        var tool = resolver.ResolveTool("10.0.405");
        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);

        var unavailable = await resolver.CheckRuntimeAsync(tool.Value.Watcher, layout.DotnetExecutablePath, CancellationToken.None);

        Assert.NotNull(unavailable);
        Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, unavailable.Reason);
        Assert.Equal(
            $"'{tool.Value.Watcher.AssemblyPath}' needs Microsoft.NETCore.App 10.0.16 (which Microsoft.AspNetCore.App 10.0.16 requires), or a newer version that the roll-forward policy Minor allows, and the .NET installation of '{layout.DotnetExecutablePath}' has none.",
            unavailable.Details);
    }

    [Fact]
    public async Task InvalidRuntimeConfigOfAnInstalledFrameworkIsReported()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var listRuntimesOutput = CreateAspNetCoreInstallation(
            layout,
            """{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App" } } }""",
            netCoreVersion: "10.0.16",
            out var aspNetCoreRuntimeConfig);
        var resolver = layout.CreateResolver(runtimeInventory: new DotnetWatchRuntimeInventory((_, _) => Task.FromResult(listRuntimesOutput)));
        var tool = resolver.ResolveTool("10.0.405");
        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);

        var unavailable = await resolver.CheckRuntimeAsync(tool.Value.Watcher, layout.DotnetExecutablePath, CancellationToken.None);

        Assert.NotNull(unavailable);
        Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, unavailable.Reason);
        Assert.StartsWith(
            $"The .NET installation of '{layout.DotnetExecutablePath}' cannot resolve the shared frameworks of '{tool.Value.Watcher.AssemblyPath}': ",
            unavailable.Details);
        Assert.Contains(aspNetCoreRuntimeConfig, unavailable.Details);
    }

    [Fact]
    public async Task WatchHostRollsForwardToNewerRuntimeMajors()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var resolver = layout.CreateResolver(runtimeInventory: new DotnetWatchRuntimeInventory(
            (_, _) => Task.FromResult("Microsoft.NETCore.App 11.0.1 [/dotnet/shared/Microsoft.NETCore.App]")));
        var watchHost = resolver.ResolveWatchHost();
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);

        Assert.Null(await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None));
    }

    [Fact]
    public async Task RuntimesAreListedOncePerDotnetExecutable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var listings = new ConcurrentDictionary<string, int>();
        var inventory = new DotnetWatchRuntimeInventory((dotnetExecutablePath, _) =>
        {
            listings.AddOrUpdate(dotnetExecutablePath, 1, static (_, count) => count + 1);
            return Task.FromResult("Microsoft.NETCore.App 10.0.16 [/dotnet/shared/Microsoft.NETCore.App]");
        });
        var first = Path.Combine(workspace.Path, "first", "dotnet");
        var second = Path.Combine(workspace.Path, "second", "dotnet");

        await inventory.GetInstalledFrameworksAsync(first, CancellationToken.None);
        await inventory.GetInstalledFrameworksAsync(Path.Combine(workspace.Path, "first", ".", "dotnet"), CancellationToken.None);
        await inventory.GetInstalledFrameworksAsync(second, CancellationToken.None);

        Assert.Equal(1, listings[first]);
        Assert.Equal(1, listings[second]);
        Assert.Equal(2, listings.Count);
    }

    [Fact]
    public async Task FailedRuntimeListingIsReportedAndRetried()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var attempts = 0;
        var resolver = layout.CreateResolver(runtimeInventory: new DotnetWatchRuntimeInventory((dotnetExecutablePath, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<string>(new InvalidOperationException($"'{dotnetExecutablePath} --list-runtimes' exited with code 1."))
            : Task.FromResult("Microsoft.NETCore.App 10.0.16 [/dotnet/shared/Microsoft.NETCore.App]")));
        var watchHost = resolver.ResolveWatchHost();
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);

        var failed = await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None);
        var retried = await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None);

        Assert.NotNull(failed);
        Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, failed.Reason);
        Assert.Equal(
            $"The runtimes of the .NET installation of '{layout.DotnetExecutablePath}' could not be listed: '{layout.DotnetExecutablePath} --list-runtimes' exited with code 1.",
            failed.Details);
        Assert.Null(retried);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ARuntimeThatIsInstalledAfterItsListingIsFound()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var layout = new WatchLayout(workspace.Path);
        var installed = "8.0.1";
        var listings = 0;
        var inventory = new DotnetWatchRuntimeInventory((_, _) =>
        {
            Interlocked.Increment(ref listings);
            return Task.FromResult($"Microsoft.NETCore.App {installed} [/dotnet/shared/Microsoft.NETCore.App]");
        });
        var resolver = layout.CreateResolver(runtimeInventory: inventory);
        var watchHost = resolver.ResolveWatchHost();
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);

        await inventory.GetInstalledFrameworksAsync(layout.DotnetExecutablePath, CancellationToken.None);
        var missing = await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None);

        // The cached listing lacks the runtime, so the check lists once more before it reports the runtime as missing.
        Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, missing?.Reason);
        Assert.Equal(2, listings);

        installed = "10.0.16";

        Assert.Null(await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None));
        Assert.Null(await resolver.CheckRuntimeAsync(watchHost.Value, layout.DotnetExecutablePath, CancellationToken.None));
        Assert.Equal(3, listings);
    }

    [Fact]
    public async Task RuntimeListingThatFailsAfterItsCallersStoppedWaitingIsRetried()
    {
        var listings = 0;
        var firstListing = new TaskCompletionSource<string>();
        var inventory = new DotnetWatchRuntimeInventory((_, _) => Interlocked.Increment(ref listings) == 1
            ? firstListing.Task
            : Task.FromResult("Microsoft.NETCore.App 10.0.16 [/dotnet/shared/Microsoft.NETCore.App]"));
        using var cancellation = new CancellationTokenSource();

        var canceled = inventory.GetInstalledFrameworksAsync("dotnet", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        // On a thread without a synchronization context the listing's continuations, which remove the failed listing, run
        // before SetException returns; the test runner's context could queue them instead.
        await Task.Run(() => firstListing.SetException(new InvalidOperationException("'dotnet --list-runtimes' exited with code 1.")));

        var frameworks = await inventory.GetInstalledFrameworksAsync("dotnet", CancellationToken.None);

        Assert.Equal("10.0.16", Assert.Single(frameworks).Version.ToString());
        Assert.Equal(2, listings);
    }

    // Lays out ASP.NET Core 10.0.16 with the given runtime configuration in the layout's .NET installation, and returns what
    // --list-runtimes reports for it with the .NET runtime netCoreVersion, for example:
    //   Microsoft.AspNetCore.App 10.0.16 [/tmp/x/dotnet/shared/Microsoft.AspNetCore.App]
    //   Microsoft.NETCore.App 10.0.2 [/tmp/x/dotnet/shared/Microsoft.NETCore.App]
    private static string CreateAspNetCoreInstallation(WatchLayout layout, string aspNetCoreRuntimeConfig, string netCoreVersion, out string aspNetCoreRuntimeConfigPath)
    {
        var shared = Path.Combine(Path.GetDirectoryName(layout.DotnetExecutablePath)!, "shared");
        var aspNetCore = Directory.CreateDirectory(Path.Combine(shared, "Microsoft.AspNetCore.App", "10.0.16"));
        aspNetCoreRuntimeConfigPath = Path.Combine(aspNetCore.FullName, "Microsoft.AspNetCore.App.runtimeconfig.json");
        File.WriteAllText(aspNetCoreRuntimeConfigPath, aspNetCoreRuntimeConfig);
        return
            $"Microsoft.AspNetCore.App 10.0.16 [{Path.Combine(shared, "Microsoft.AspNetCore.App")}]\n" +
            $"Microsoft.NETCore.App {netCoreVersion} [{Path.Combine(shared, "Microsoft.NETCore.App")}]";
    }

    private static DotnetWatchToolResolver CreateResolver(
        IReadOnlyDictionary<int, SemVersion> pinnedVersions,
        string? hostingAssemblyPath,
        IReadOnlyDictionary<string, string> appHostMetadata,
        string appHostDirectory,
        string? toolPathOverride = null,
        bool packed = true,
        DotnetWatchRuntimeInventory? runtimeInventory = null) =>
        new(
            new DotnetWatchShippedPayloads(pinnedVersions, packed),
            hostingAssemblyPath,
            appHostMetadata,
            appHostDirectory,
            toolPathOverride,
            runtimeInventory ?? new DotnetWatchRuntimeInventory((_, _) => Task.FromResult(string.Empty)));

    /// <summary>
    /// The layout that the build stamps on an AppHost (watchers for SDK 10 and 11 and the watch host), an AppHost
    /// directory, and the build output folder of Aspire.Hosting.Dotnet; optionally also a restored package.
    /// </summary>
    private sealed class WatchLayout
    {
        public static readonly IReadOnlyDictionary<int, SemVersion> PinnedVersions = new Dictionary<int, SemVersion>
        {
            [10] = SemVersion.Parse("10.0.405", SemVersionStyles.Strict),
            [11] = SemVersion.Parse("11.0.101", SemVersionStyles.Strict),
        };

        private readonly string _root;

        public WatchLayout(string root)
        {
            _root = root;
            ToolsDirectory = Path.Combine(root, "layout", "dotnet-watch");
            WatchHostDirectory = Path.Combine(root, "layout", "dotnet-watch-host");
            AppHostDirectory = Path.Combine(root, "apphost");
            Directory.CreateDirectory(AppHostDirectory);
            DotnetWatchTestPayloads.CreateLayout(ToolsDirectory, WatchHostDirectory);
        }

        public string ToolsDirectory { get; }

        public string WatchHostDirectory { get; }

        public string AppHostDirectory { get; }

        public string PackageRoot => Path.Combine(_root, "package");

        public string BuildOutputAssemblyPath => Path.Combine(_root, "bin", "Aspire.Hosting.Dotnet.dll");

        public string DotnetExecutablePath => Path.Combine(_root, "dotnet", "dotnet");

        public Dictionary<string, string> Metadata => new()
        {
            [DotnetWatchToolResolver.ToolsDirectoryMetadataKey] = ToolsDirectory + Path.DirectorySeparatorChar,
            [DotnetWatchToolResolver.WatchHostDirectoryMetadataKey] = WatchHostDirectory + Path.DirectorySeparatorChar,
        };

        /// <summary>
        /// Writes a restored Aspire.Hosting.Dotnet package (as NuGet extracts it) and returns the path of its assembly.
        /// </summary>
        public string CreatePackage(bool withNuspec)
        {
            var assemblyPath = Path.Combine(PackageRoot, "lib", "net10.0", "Aspire.Hosting.Dotnet.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
            File.WriteAllText(assemblyPath, string.Empty);
            if (withNuspec)
            {
                File.WriteAllText(Path.Combine(PackageRoot, "aspire.hosting.dotnet.nuspec"), "<package />");
            }

            DotnetWatchTestPayloads.CreateLayout(
                Path.Combine(PackageRoot, "tools", "dotnet-watch"),
                Path.Combine(PackageRoot, "tools", "dotnet-watch-host"));
            return assemblyPath;
        }

        public DotnetWatchToolResolver CreateResolver(
            string? hostingAssemblyPath = null,
            IReadOnlyDictionary<string, string>? appHostMetadata = null,
            string? toolPathOverride = null,
            bool packed = true,
            DotnetWatchRuntimeInventory? runtimeInventory = null) =>
            DotnetWatchToolResolverTests.CreateResolver(
                PinnedVersions,
                hostingAssemblyPath ?? BuildOutputAssemblyPath,
                appHostMetadata ?? Metadata,
                AppHostDirectory,
                toolPathOverride,
                packed,
                runtimeInventory);
    }
}
