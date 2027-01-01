// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using Aspire.Hosting.Dotnet.Watch;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

/// <summary>
/// Checks the .NET watch layout that the Aspire.Hosting.Dotnet build creates from the pinned watcher packages, which is
/// stamped on this test assembly under the metadata names that AppHosts get (see the project file).
/// </summary>
public class DotnetWatchPayloadLayoutTests(ITestOutputHelper outputHelper)
{
    private const string UpstreamRuntimeConfigFileName = "Microsoft.DotNet.HotReload.Watch.Aspire.runtimeconfig.json";

    private static readonly Assembly s_testAssembly = typeof(DotnetWatchPayloadLayoutTests).Assembly;

    public static TheoryData<int> PinnedSdkMajors => new(ShippedPayloads.PinnedVersions.Keys.Order());

    private static DotnetWatchShippedPayloads ShippedPayloads =>
        DotnetWatchShippedPayloads.FromAssembly(typeof(DotnetWatchToolResolver).Assembly);

    private static string ToolsDirectory =>
        DotnetWatchToolResolver.GetToolsDirectory(s_testAssembly) ?? throw new InvalidOperationException("The test assembly has no .NET watch tools metadata.");

    [Fact]
    public void LayoutHasAWatcherForEachPinnedSdkMajor()
    {
        var pinnedVersions = ShippedPayloads.PinnedVersions;

        Assert.NotEmpty(pinnedVersions);
        Assert.All(pinnedVersions, static pin => Assert.Equal(pin.Key, (int)pin.Value.Major));
        Assert.Equal(
            pinnedVersions.Keys.Order().Select(static major => major.ToString(CultureInfo.InvariantCulture)),
            Directory.GetDirectories(ToolsDirectory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void LayoutHasNoSatelliteResourceAssemblies()
    {
        Assert.Empty(Directory.GetFiles(ToolsDirectory, "*.resources.dll", SearchOption.AllDirectories));
    }

    [Fact]
    public void ShippedWatchersAndTheWatchHostResolve()
    {
        var resolver = CreateResolver();

        foreach (var (major, version) in ShippedPayloads.PinnedVersions)
        {
            var result = resolver.ResolveTool(version.ToString());

            Assert.True(result.IsAvailable, result.Unavailable?.Details);
            var directory = Path.Combine(ToolsDirectory, major.ToString(CultureInfo.InvariantCulture));
            // Prerelease watchers keep only their own runtimeconfig.
            var runtimeConfig = version.IsPrerelease ? UpstreamRuntimeConfigFileName : DotnetWatchPayload.VersionsRuntimeConfigFileName;
            Assert.Equal(Path.Combine(directory, runtimeConfig), result.Value.Watcher.RuntimeConfig.Path);
        }

        var watchHost = resolver.ResolveWatchHost();
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);
    }

    [Fact]
    public void VersionsRuntimeConfigLowersOnlyTheFrameworkVersions()
    {
        foreach (var (major, _) in ShippedPayloads.PinnedVersions.Where(static pin => !pin.Value.IsPrerelease))
        {
            var directory = Path.Combine(ToolsDirectory, major.ToString(CultureInfo.InvariantCulture));
            var versionsPath = Path.Combine(directory, DotnetWatchPayload.VersionsRuntimeConfigFileName);
            var lowered = $"{major}.0.0";

            Assert.Equal(
                [("Microsoft.NETCore.App", lowered), ("Microsoft.AspNetCore.App", lowered)],
                DotnetWatchPayload.ReadRuntimeConfig(versionsPath).Frameworks.Select(static f => (f.Name, f.Version.ToString())));

            var upstream = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, UpstreamRuntimeConfigFileName)))!;
            var versions = JsonNode.Parse(File.ReadAllText(versionsPath))!;
            Assert.NotNull(upstream["runtimeOptions"]?["configProperties"]);
            foreach (var framework in upstream["runtimeOptions"]!["frameworks"]!.AsArray())
            {
                framework!["version"] = lowered;
            }

            Assert.True(JsonNode.DeepEquals(upstream, versions), $"'{versionsPath}' differs from upstream's runtimeconfig in more than the framework versions:{Environment.NewLine}{versions}");
        }
    }

    [Fact]
    public void UpstreamFilesAreLaidOutUnchanged()
    {
        var packageFolder = ReadTestMetadata("AspireDotnetWatchPackageFolder");

        foreach (var (major, version) in ShippedPayloads.PinnedVersions)
        {
            var restored = Assert.Single(Directory.GetFiles(
                Path.Combine(packageFolder, version.ToString().ToLowerInvariant(), "tools"),
                UpstreamRuntimeConfigFileName,
                SearchOption.AllDirectories));
            var restoredDirectory = Path.GetDirectoryName(restored)!;
            var directory = Path.Combine(ToolsDirectory, major.ToString(CultureInfo.InvariantCulture));

            foreach (var file in new[] { UpstreamRuntimeConfigFileName, "Microsoft.DotNet.HotReload.Watch.Aspire.deps.json", DotnetWatchPayload.ToolAssemblyFileName })
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(restoredDirectory, file)), File.ReadAllBytes(Path.Combine(directory, file)));
            }
        }
    }

    [Theory]
    [MemberData(nameof(PinnedSdkMajors))]
    public async Task ShippedWatcherStartsThroughItsExecDescriptor(int major)
    {
        var sdk = TestSdkLocator.Require(major);
        var resolver = CreateResolver();
        var tool = resolver.ResolveTool(ShippedPayloads.PinnedVersions[major].ToString());
        Assert.True(tool.IsAvailable, tool.Unavailable?.Details);
        var runtime = await resolver.CheckRuntimeAsync(tool.Value.Watcher, sdk.DotnetExecutablePath, TestContext.Current.CancellationToken);
        Assert.SkipWhen(runtime is not null, $"The .NET installation '{sdk.DotnetRoot}' has no runtime for the .NET {major} watcher: {runtime?.Details}");

        var result = await RunAsync(sdk, [.. tool.Value.Watcher.GetExecArguments(), "server"]);

        // The watcher's own command-line parser reports its missing options, so the .NET host started it.
        Assert.False(IsHostFailure(result.ExitCode), $"The .NET host failed to start the watcher (exit code {result.ExitCode}):{Environment.NewLine}{result.Output}");
        Assert.Contains("Option '--sdk' is required.", result.Output);
    }

    [Fact]
    public async Task WatchHostStartsThroughItsExecDescriptor()
    {
        // The watch host targets the lowest supported runtime major.
        var sdk = TestSdkLocator.Require(ShippedPayloads.PinnedVersions.Keys.Min());
        var watchHostDirectory = DotnetWatchToolResolver.GetWatchHostDirectory(s_testAssembly);
        var watchHost = CreateResolver().ResolveWatchHost();
        Assert.True(watchHost.IsAvailable, watchHost.Unavailable?.Details);
        Assert.Equal(Path.Combine(watchHostDirectory!, DotnetWatchHostProtocol.AssemblyFileName), watchHost.Value.AssemblyPath);

        var result = await RunAsync(sdk, [.. watchHost.Value.GetExecArguments()]);

        Assert.True(result.ExitCode == DotnetWatchHostProtocol.UsageExitCode, $"Exit code {result.ExitCode}:{Environment.NewLine}{result.Output}");
    }

    private static DotnetWatchToolResolver CreateResolver() =>
        new(
            ShippedPayloads,
            typeof(DotnetWatchToolResolver).Assembly.Location,
            DotnetWatchToolResolver.ReadAssemblyMetadata(s_testAssembly),
            AppContext.BaseDirectory,
            toolPathOverride: null,
            new DotnetWatchRuntimeInventory());

    private static string ReadTestMetadata(string key) =>
        DotnetWatchToolResolver.ReadAssemblyMetadata(s_testAssembly).TryGetValue(key, out var value)
            ? value
            : throw new InvalidOperationException($"The test assembly has no '{key}' metadata.");

    // .NET host failures exit with 0x800080xx status codes, which Unix truncates to their low byte
    // (https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/docs/design/features/host-error-codes.md).
    private static bool IsHostFailure(int exitCode) =>
        OperatingSystem.IsWindows()
            ? (uint)exitCode is >= 0x80008081 and <= 0x800080ff
            : exitCode is >= 0x81 and <= 0xb0;

    private async Task<(int ExitCode, string Output)> RunAsync(TestSdk sdk, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(sdk.DotnetExecutablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        sdk.ApplyTo(startInfo.Environment);
        // A user's roll-forward settings must not decide whether the launch works: the descriptor passes --roll-forward.
        startInfo.Environment["DOTNET_ROLL_FORWARD"] = "Disable";

        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"'{sdk.DotnetExecutablePath} {string.Join(' ', arguments)}' did not exit within a minute.");
        }

        var combined = await output + await error;
        outputHelper.WriteLine($"{sdk.DotnetExecutablePath} {string.Join(' ', arguments)} exited with {process.ExitCode}:{Environment.NewLine}{combined}");
        return (process.ExitCode, combined);
    }
}
