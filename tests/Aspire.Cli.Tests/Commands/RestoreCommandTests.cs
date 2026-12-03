// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Resources;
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

    [Fact]
    public async Task RestoreCommand_WithMultipleAppHostsAndPickerUnavailable_ReturnsMissingRequiredArgument()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        foreach (var name in new[] { "First", "Second" })
        {
            var directory = workspace.WorkspaceRoot.CreateSubdirectory(name);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, $"{name}.AppHost.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }

        var restoreCalled = false;
        var interaction = new TestInteractionService { SupportsSelectionPrompts = false };
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger, executionContext: workspace.CreateExecutionContext());
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AppHostProjectFactory = _ => new TestAppHostProjectFactory();
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                RestoreAsyncCallback = (_, _, _) =>
                {
                    restoreCalled = true;
                    return (int)Aspire.Cli.CliExitCodes.Success;
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("restore").InvokeAsync().DefaultTimeout();

        Assert.Equal(Aspire.Cli.CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.False(restoreCalled);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.SelectionPromptUnavailableWithAlternative, InteractionServiceStrings.SelectAppHostToUse.Trim(), "'--apphost <path>'"),
            Assert.Single(interaction.DisplayedErrors));
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
    }
}
