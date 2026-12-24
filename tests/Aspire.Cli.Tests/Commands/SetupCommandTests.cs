// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Bundles;
using Aspire.Cli.Commands;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Cli.Tests.Commands;

public class SetupCommandTests(ITestOutputHelper outputHelper)
{
    // Unlike auto-extraction, setup defaults to the parent of the CLI binary's directory
    // regardless of the install route.
    [Fact]
    public void GetDefaultInstallPath_ScriptRouteLayout_ReturnsParentOfBinaryDirectory()
    {
        var processPath = Path.Combine("home", ".aspire", "bin", "aspire");

        var result = SetupCommand.GetDefaultInstallPath(processPath);

        Assert.Equal(Path.Combine("home", ".aspire"), result);
    }

    [Fact]
    public void GetDefaultInstallPath_PRRouteLayout_ReturnsParentOfBinaryDirectory()
    {
        var processPath = Path.Combine("home", ".aspire", "dogfood", "pr-12345", "bin", "aspire");

        var result = SetupCommand.GetDefaultInstallPath(processPath);

        Assert.Equal(Path.Combine("home", ".aspire", "dogfood", "pr-12345"), result);
    }

    [Fact]
    public void GetDefaultInstallPath_ManagedRouteFlatLayout_ReturnsParentOfBinaryDirectory()
    {
        // Managed-route layout is flat (no bin/ subdir). `BundleService.GetDefaultExtractDir`
        // diverges here and keeps the payload inside the binary's dir so package-manager uninstall reaches it.
        var processPath = Path.Combine("Program Files", "WindowsApps", "Microsoft.Aspire_xyz", "aspire.exe");

        var result = SetupCommand.GetDefaultInstallPath(processPath);

        Assert.Equal(Path.Combine("Program Files", "WindowsApps"), result);
    }

    [Fact]
    public void GetDefaultInstallPath_BareFilename_ReturnsNull()
    {
        var result = SetupCommand.GetDefaultInstallPath("aspire");

        Assert.Null(result);
    }

    [Fact]
    public void GetDefaultInstallPath_EmptyProcessPath_ReturnsNull()
    {
        var result = SetupCommand.GetDefaultInstallPath(string.Empty);

        Assert.Null(result);
    }

    [Fact]
    public void GetDefaultInstallPath_NullProcessPath_ReturnsNull()
    {
        var result = SetupCommand.GetDefaultInstallPath(null);

        Assert.Null(result);
    }

    [Fact]
    public async Task SetupCommand_OnBundleExtractionException_DisplaysRecoveryAdviceAndRecordsBoundedTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var bundleService = new TestBundleService(isBundle: true)
        {
            ExtractException = new BundleExtractionException(
                BundleExtractionPhase.Prepare,
                new UnauthorizedAccessException($"Access to '{workspace.Path}' was denied."))
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.BundleServiceFactory = _ => bundleService;
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryFactory = _ => telemetry.Telemetry;
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(["setup", "--install-path", workspace.Path]).InvokeAsync().DefaultTimeout();

        const string expectedMessage = "The Aspire CLI could not prepare its bundle directory. Access was denied. Check that you can write to the Aspire installation directory and that antivirus software is not blocking it. Retry the same command. If it still fails, reinstall the Aspire CLI using your original installer or package manager (such as WinGet).";
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.Equal(expectedMessage, Assert.Single(interactionService.DisplayedErrors));

        var errorEvent = Assert.Single(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
        Assert.NotNull(errorEvent.StructuredState);
        Assert.Equal(typeof(BundleExtractionException).FullName,
            errorEvent.StructuredState.Single(tag => tag.Key == TelemetryConstants.Tags.ExceptionType).Value);
        Assert.Equal(expectedMessage,
            errorEvent.StructuredState.Single(tag => tag.Key == TelemetryConstants.Tags.ExceptionMessage).Value);
    }
}
