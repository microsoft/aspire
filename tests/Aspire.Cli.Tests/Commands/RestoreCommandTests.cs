// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Projects;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.TestUtilities;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using RootCommand = Aspire.Cli.Commands.RootCommand;

namespace Aspire.Cli.Tests.Commands;

public class RestoreCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task RestoreCommand_WithGuestBundleAcquisitionFailure_ReportsRecoveryAdvice()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostPath = Path.Combine(workspace.Path, "apphost.mts");
        await File.WriteAllTextAsync(appHostPath, "");
        new AspireConfigFile
        {
            Features = new() { [KnownFeatures.AppHostServerV2] = true }
        }.Save(workspace.Path);

        var interactionService = new TestInteractionService();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var failure = new BundleExtractionException(BundleExtractionPhase.Prepare, new UnauthorizedAccessException(workspace.Path));
        var bundleService = new TestBundleService(isBundle: true) { EnsureExtractedException = failure };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.BundleServiceFactory = _ => bundleService;
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryFactory = _ => telemetry.Telemetry;
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(["restore", "--apphost", appHostPath]).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.Equal("apphost-server-v2", bundleService.LastCommandName);
        Assert.Equal(failure.Message, Assert.Single(interactionService.DisplayedErrors));
        var error = Assert.Single(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
        Assert.Equal(failure.Message, error.StructuredState!.Single(tag => tag.Key == TelemetryConstants.Tags.ExceptionMessage).Value);
    }

    [Fact]
    public async Task RestoreCommand_WithDotNetAppHost_RunsDotNetRestore()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var restoreCalled = false;
        string? capturedProjectFilePath = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, (Action<CliServiceCollectionTestOptions>?)(options =>
        {
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                RestoreAsyncCallback = (projectFilePath, _, _) =>
                {
                    restoreCalled = true;
                    capturedProjectFilePath = projectFilePath.FullName;
                    return (int)Aspire.Cli.CliExitCodes.Success;
                }
            };
        }));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"restore --apphost {appHostFile.FullName}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(Aspire.Cli.CliExitCodes.Success, exitCode);
        Assert.True(restoreCalled);
        Assert.NotNull(capturedProjectFilePath);
        Assert.Equal(
            PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName),
            PathNormalizer.ResolveToFilesystemPath(capturedProjectFilePath));
    }

    [Fact]
    public async Task RestoreCommand_WithDotNetAppHostAndMissingSdk_ReturnsSdkNotInstalled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var restoreCalled = false;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, (Action<CliServiceCollectionTestOptions>?)(options =>
        {
            options.DotNetSdkInstallerFactory = _ => new TestDotNetSdkInstaller
            {
                CheckAsyncCallback = _ => ((bool Success, string? HighestDetectedVersion, string MinimumRequiredVersion))(false, null, "9.0.302")
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                RestoreAsyncCallback = (_, _, _) =>
                {
                    restoreCalled = true;
                    return (int)Aspire.Cli.CliExitCodes.Success;
                }
            };
        }));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"restore --apphost {appHostFile.FullName}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(Aspire.Cli.CliExitCodes.SdkNotInstalled, exitCode);
        Assert.False(restoreCalled);
    }

    // On Windows, npm ci can fail with EPERM while the running AppHost holds esbuild.exe.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [RequiresTools(["npm"])]
    public async Task RestoreCommand_WithRunningTypeScriptAppHost_StopsOnlyBeforeCleanInstall(bool hasLockfile, bool stopSucceeds)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "package.json"), """{"name":"app"}""");
        if (hasLockfile)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "package-lock.json"), "{}");
        }

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection(
            "/test.sock",
            new TestAppHostAuxiliaryBackchannel
            {
                AppHostInfo = new AppHostInformation { AppHostPath = appHostFile.FullName, ProcessId = 1234 }
            });
        monitor.AddConnection(
            "/other.sock",
            new TestAppHostAuxiliaryBackchannel
            {
                AppHostInfo = new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "other-apphost.ts"),
                    ProcessId = 1235
                }
            });

        var stopper = new TestAppHostStopper { DefaultResult = stopSucceeds };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        services.AddSingleton<Aspire.Cli.Processes.IAppHostStopper>(stopper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<Aspire.Cli.Commands.RestoreCommand>();
        var stopSucceeded = await command.StopRunningGuestAppHostsAsync(
            workspace.WorkspaceRoot,
            appHostFile,
            KnownLanguageId.TypeScript,
            CancellationToken.None);

        Assert.Equal(!hasLockfile || stopSucceeds, stopSucceeded);
        if (!hasLockfile)
        {
            Assert.Empty(stopper.StopRequests);
            Assert.Equal(0, monitor.ScanCallCount);
            return;
        }

        if (stopSucceeds)
        {
            Assert.Equal(
                [appHostFile.FullName, Path.Combine(workspace.Path, "other-apphost.ts")],
                stopper.StopRequests.Select(info => info?.AppHostPath).Order(StringComparer.Ordinal));
        }
        else
        {
            Assert.Contains(Assert.Single(stopper.StopRequests)?.AppHostPath,
                new[] { appHostFile.FullName, Path.Combine(workspace.Path, "other-apphost.ts") });
        }
        Assert.Equal(1, monitor.ScanCallCount);
        Assert.False(monitor.LastPruneOrphanedSockets);
        Assert.True(monitor.LastThrowOnDiscoveryFailure);
        Assert.True(monitor.LastRequireIdentifiedLiveAppHosts);
    }

    [Theory]
    [InlineData("npm is not installed or not found in PATH.", true)]
    [InlineData("npm could not resolve the workspace prefix", false)]
    [RequiresTools(["npm"])]
    public async Task RestoreCommand_DefersOnlyMissingNpmPrefixFailures(string diagnostic, bool shouldContinue)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot;
        var directory = root.CreateSubdirectory("app");
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "package.json"),
            """{"name":"root","private":true,"workspaces":["app"]}""");
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "package-lock.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "package.json"), """{"name":"app"}""");
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var executionFactory = new TestProcessExecutionFactory { AttemptCallback = (_, _) => (-1, diagnostic) };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.DotNetCliExecutionFactoryFactory = _ => executionFactory;
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<Aspire.Cli.Commands.RestoreCommand>();

        var result = await command.StopRunningGuestAppHostsAsync(
            directory, new FileInfo(Path.Combine(directory.FullName, "apphost.ts")), KnownLanguageId.TypeScript, TestContext.Current.CancellationToken);

        Assert.Equal(shouldContinue, result);
        Assert.Equal("prefix", Assert.Single(Assert.IsType<string[]>(executionFactory.LastArguments)));
        Assert.Equal(0, monitor.ScanCallCount);
    }

    [Fact]
    [RequiresTools(["npm"])]
    public async Task RestoreCommand_DoesNotStopAppHostWhenConfiguredPathExcludesNpm()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot;
        var emptyBin = directory.CreateSubdirectory("empty-bin");
        var appHostFile = new FileInfo(Path.Combine(directory.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "package.json"), """{"name":"app"}""");
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "package-lock.json"), "{}");
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/test.sock", new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation { AppHostPath = appHostFile.FullName, ProcessId = 1234 }
        });
        var stopper = new TestAppHostStopper { DefaultResult = false };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper,
            options => options.AuxiliaryBackchannelMonitorFactory = _ => monitor);
        services.AddSingleton<IEnvironment>(new TestEnvironment(new Dictionary<string, string?> { ["PATH"] = emptyBin.FullName }));
        services.AddSingleton<Aspire.Cli.Processes.IAppHostStopper>(stopper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<Aspire.Cli.Commands.RestoreCommand>();

        Assert.True(await command.StopRunningGuestAppHostsAsync(
            directory, appHostFile, KnownLanguageId.TypeScript, TestContext.Current.CancellationToken));
        Assert.Empty(stopper.StopRequests);
        Assert.Equal(0, monitor.ScanCallCount);
    }

    [Fact]
    [RequiresTools(["npm"])]
    public async Task RestoreCommand_StopsWorkspaceSiblingButNotIndependentAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.WorkspaceRoot;
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "package.json"),
            """{"name":"root","private":true,"workspaces":["apps/*"]}""");
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "package-lock.json"), "{}");

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var paths = new List<string>();
        foreach (var relativePath in new[] { "apps/selected", "apps/sibling", "independent" })
        {
            var directory = root.CreateSubdirectory(relativePath);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "package.json"), $$"""{"name":"{{directory.Name}}"}""");
            var path = Path.Combine(directory.FullName, "apphost.ts");
            await File.WriteAllTextAsync(path, "");
            paths.Add(path);
            monitor.AddConnection($"/test-{paths.Count}.sock", new TestAppHostAuxiliaryBackchannel
            {
                AppHostInfo = new AppHostInformation { AppHostPath = path, ProcessId = 1234 + paths.Count }
            });
        }

        var stopper = new TestAppHostStopper { DefaultResult = true };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.DotNetCliExecutionFactoryFactory = provider => TestProcessExecutionFactory.CreateForCliGuardian(
                provider.GetRequiredService<IEnvironment>(), provider.GetRequiredService<ILogger<ProcessExecutionFactory>>());
        });
        services.AddSingleton<Aspire.Cli.Processes.IAppHostStopper>(stopper);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<Aspire.Cli.Commands.RestoreCommand>();
        var selected = new FileInfo(paths[0]);

        Assert.True(await command.StopRunningGuestAppHostsAsync(
            selected.Directory!, selected, KnownLanguageId.TypeScript, TestContext.Current.CancellationToken).DefaultTimeout());
        Assert.Equal(paths.Take(2).Order(StringComparer.Ordinal), stopper.StopRequests.Select(info => info?.AppHostPath).Order(StringComparer.Ordinal));
    }
}
