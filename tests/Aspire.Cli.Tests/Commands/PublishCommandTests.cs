// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Exceptions;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Tests.TestServices;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Tests.Commands;

public class PublishCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task PublishCommandWithHelpArgumentReturnsZero()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("publish --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task PublishCommandFailsWithInvalidProjectFile()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                {
                    return (1, false, null); // Simulate failure to retrieve app host information
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish --apphost invalid.csproj");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.FailedToFindProject, exitCode); // Ensure the command fails
    }

    [Fact]
    public async Task PublishCommandFailsWhenAppHostIsNotCompatible()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                {
                    return (0, false, "9.0.0"); // Simulate an incompatible app host
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish --apphost valid.csproj");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode); // Ensure the command fails
    }

    [Fact]
    public async Task PublishCommandReportsAppHostBuildFailureOnceWithBuildOutput()
    {
        var result = await RunPublishWithStartupFailureAsync(runner =>
        {
            runner.BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) =>
            {
                options.StandardErrorCallback?.Invoke("Program.cs(1,1): error CS1002: ; expected");
                return 1;
            };
        });

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal([InteractionServiceStrings.PipelineAppHostBuildFailed], result.Interaction.DisplayedErrors);
        Assert.Equal([(OutputLineStream.StdErr, "Program.cs(1,1): error CS1002: ; expected")], result.Interaction.DisplayedLines);
        AssertSingleStartupErrorEvent(result.TelemetryLogger, "The AppHost build failed.");
    }

    [Fact]
    public async Task PublishCommandReportsAppHostExitCodeWhenRunCompletesBeforeHandshake()
    {
        var result = await RunPublishWithStartupFailureAsync(runner =>
        {
            runner.RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
            {
                options.StandardErrorCallback?.Invoke("Unhandled exception. System.InvalidOperationException: Missing configuration.");
                return Task.FromResult(42);
            };
        });

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal([string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.PipelineAppHostExitedWithExitCode, 42)], result.Interaction.DisplayedErrors);
        Assert.Equal([(OutputLineStream.StdErr, "Unhandled exception. System.InvalidOperationException: Missing configuration.")], result.Interaction.DisplayedLines);
        AssertSingleStartupErrorEvent(result.TelemetryLogger, "The AppHost process exited before the CLI connected to it.");
    }

    [Fact]
    public async Task PublishCommandReportsAppHostExitCodeWhenConnectionLoopObservesExitBeforeRunCompletes()
    {
        // The backchannel connection loop and the run task race to observe an AppHost that exits
        // before the handshake. Keep the run task pending so the connection loop deterministically wins.
        var appHostExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backchannelFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishTask = RunPublishWithStartupFailureAsync(runner =>
        {
            runner.RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
            {
                options.StandardErrorCallback?.Invoke("Unhandled exception. System.InvalidOperationException: Missing configuration.");
                backchannelCompletionSource!.SetException(
                    new FailedToConnectBackchannelConnection(
                        "The AppHost process exited unexpectedly with exit code 42",
                        new InvalidOperationException(),
                        exitCode: 42,
                        requiresProcessOutputDrain: true));
                backchannelFailed.TrySetResult();
                return appHostExit.Task;
            };
        });
        await backchannelFailed.Task.DefaultTimeout();
        appHostExit.SetResult(42);
        var result = await publishTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal([string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.PipelineAppHostExitedWithExitCode, 42)], result.Interaction.DisplayedErrors);
        Assert.Equal([(OutputLineStream.StdErr, "Unhandled exception. System.InvalidOperationException: Missing configuration.")], result.Interaction.DisplayedLines);
        AssertSingleStartupErrorEvent(result.TelemetryLogger, "The AppHost process exited before the CLI connected to it.");
    }

    [Fact]
    public async Task PublishCommandWaitsForProcessOutputAfterConnectionFailure()
    {
        var backchannelFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRunToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishTask = RunPublishWithStartupFailureAsync(runner =>
        {
            runner.RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
            {
                backchannelCompletionSource!.SetException(
                    new FailedToConnectBackchannelConnection(
                        "The AppHost process exited unexpectedly with exit code 42",
                        new InvalidOperationException(),
                        exitCode: 42,
                        requiresProcessOutputDrain: true));
                backchannelFailed.TrySetResult();
                await allowRunToFinish.Task.WaitAsync(cancellationToken);
                options.StandardErrorCallback?.Invoke("Final diagnostic after backchannel failure.");
                return 42;
            };
        });

        await backchannelFailed.Task.DefaultTimeout();
        allowRunToFinish.TrySetResult();
        var result = await publishTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal([string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.PipelineAppHostExitedWithExitCode, 42)], result.Interaction.DisplayedErrors);
        Assert.Equal([(OutputLineStream.StdErr, "Final diagnostic after backchannel failure.")], result.Interaction.DisplayedLines);
    }

    [Fact]
    public async Task PublishCommandTreatsCancellationSentinelAsCancellationBeforeHandshake()
    {
        using var cancellationSource = new CancellationTokenSource();
        var result = await RunPublishWithStartupFailureAsync(runner =>
        {
            runner.RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
            {
                cancellationSource.Cancel();
                return Task.FromResult(CliExitCodes.Cancelled);
            };
        }, cancellationSource.Token);

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Empty(result.Interaction.DisplayedErrors);
    }

    [Fact]
    public async Task PublishCommandDoesNotReportCodeGenerationFailureTwice()
    {
        var exception = new AppHostCodeGenerationException(
            "Code generation failed.",
            new AppHostCodeGenerationDiagnostic());
        var result = await RunPublishWithStartupFailureAsync(
            runner =>
            {
                runner.RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource!.SetException(exception);
                    return Task.FromResult(CliExitCodes.FailedToDotnetRunAppHost);
                };
            },
            configureInteraction: interaction => interaction.DisplayError("Code generation failed."));

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal(["Code generation failed."], result.Interaction.DisplayedErrors);
        var errorEvent = Assert.Single(result.TelemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
        Assert.NotNull(errorEvent.StructuredState);
        Assert.Equal(typeof(AppHostCodeGenerationException).FullName,
            errorEvent.StructuredState.Single(t => t.Key == TelemetryConstants.Tags.ExceptionType).Value);
    }

    [Fact]
    public async Task PublishCommandReportsConnectionTimeoutWhileAppHostIsStillRunning()
    {
        var appHostExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await RunPublishWithStartupFailureAsync(runner =>
        {
            runner.RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
            {
                options.StandardOutputCallback?.Invoke("Waiting for a slow dependency...");
                backchannelCompletionSource!.SetException(new TimeoutException("Timed out waiting for the AppHost to connect."));
                return appHostExit.Task;
            };
        });
        appHostExit.SetResult(0);

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, result.ExitCode);
        Assert.Equal([InteractionServiceStrings.PipelineAppHostConnectionTimedOut], result.Interaction.DisplayedErrors);
        Assert.Equal([(OutputLineStream.StdOut, "Waiting for a slow dependency...")], result.Interaction.DisplayedLines);
        AssertSingleStartupErrorEvent(result.TelemetryLogger, "Timed out waiting for the AppHost to connect to the CLI.");
    }

    [Fact]
    public async Task PublishCommandSucceedsEndToEnd()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();

                // Simulate a successful build
                runner.BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0;

                // Simulate a successful app host information retrieval
                runner.GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                {
                    return (0, true, VersionHelper.GetDefaultTemplateVersion()); // Compatible app host with backchannel support
                };

                // Simulate apphost running successfully and establishing a backchannel
                runner.RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    Assert.True(options.NoLaunchProfile);

                    if (args.Any(a => a == "inspect"))
                    {
                        var inspectModeCompleted = new TaskCompletionSource();
                        var backchannel = new TestAppHostBackchannel();
                        backchannel.RequestStopAsyncCalled = inspectModeCompleted;
                        backchannelCompletionSource?.SetResult(backchannel);
                        await inspectModeCompleted.Task.DefaultTimeout();
                        return 0;
                    }
                    else
                    {
                        var publishModeCompleted = new TaskCompletionSource();
                        var backchannel = new TestAppHostBackchannel();
                        backchannel.RequestStopAsyncCalled = publishModeCompleted;
                        backchannelCompletionSource?.SetResult(backchannel);
                        await publishModeCompleted.Task.DefaultTimeout();
                        return 0; // Simulate successful run
                    }
                };

                return runner;
            };

            options.PublishCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestPublishCommandPrompter(interactionService);
                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("publish");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode); // Ensure the command succeeds
    }

    private async Task<PublishStartupFailureResult> RunPublishWithStartupFailureAsync(
        Action<TestDotNetCliRunner> configureRunner,
        CancellationToken cancellationToken = default,
        Action<TestInteractionService>? configureInteraction = null)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var interaction = new TestInteractionService();
        configureInteraction?.Invoke(interaction);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner
                {
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0
                };
                configureRunner(runner);
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse("publish --apphost valid.csproj").InvokeAsync(cancellationToken: cancellationToken).DefaultTimeout();

        return new PublishStartupFailureResult(exitCode, interaction, telemetryLogger);
    }

    private static void AssertSingleStartupErrorEvent(FakeLogger<AspireCliTelemetry> telemetryLogger, string expectedExceptionMessage)
    {
        // The exception message is part of the error fingerprint, so each startup phase must report a
        // stable message without per-run details such as the AppHost exit code.
        var errorEvent = Assert.Single(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
        Assert.NotNull(errorEvent.StructuredState);
        Assert.Equal(typeof(AppHostStartupException).FullName,
            errorEvent.StructuredState.Single(t => t.Key == TelemetryConstants.Tags.ExceptionType).Value);
        Assert.Equal(expectedExceptionMessage,
            errorEvent.StructuredState.Single(t => t.Key == TelemetryConstants.Tags.ExceptionMessage).Value);
    }

    private sealed record PublishStartupFailureResult(int ExitCode, TestInteractionService Interaction, FakeLogger<AspireCliTelemetry> TelemetryLogger);
}

internal sealed class TestPublishCommandPrompter(IInteractionService interactionService) : PublishCommandPrompter(interactionService)
{
    public Func<IEnumerable<string>, string>? PromptForPublisherCallback { get; set; }

    public override Task<string> PromptForPublisherAsync(IEnumerable<string> publishers, CancellationToken cancellationToken)
    {
        return PromptForPublisherCallback switch
        {
            { } callback => Task.FromResult(callback(publishers)),
            _ => Task.FromResult(publishers.First()) // Default to the first publisher if no callback is provided.
        };
    }
}
