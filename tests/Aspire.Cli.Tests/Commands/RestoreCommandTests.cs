// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Configuration;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreCommand_WithRunningTypeScriptAppHost_StopsBeforeDependencyRestore(bool stopSucceeds)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "");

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
            CancellationToken.None);

        Assert.Equal(stopSucceeds, stopSucceeded);
        Assert.Single(stopper.StopRequests);
        Assert.Equal(appHostFile.FullName, stopper.StopRequests[0]?.AppHostPath);
        Assert.Equal(1, monitor.ScanCallCount);
        Assert.False(monitor.LastPruneOrphanedSockets);
        Assert.True(monitor.LastThrowOnDiscoveryFailure);
    }
}
