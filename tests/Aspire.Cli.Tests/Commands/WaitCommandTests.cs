// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using StreamJsonRpc;

namespace Aspire.Cli.Tests.Commands;

public class WaitCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task WaitCommand_Help_Works()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_RequiresResourceArgument()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public async Task WaitCommand_ResourceNamesWithAll_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait api --all");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public async Task WaitCommand_IncludeHiddenWithoutAll_ReturnsInvalidCommand()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait api --include-hidden");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Fact]
    public async Task WaitCommand_AcceptsResourceArgument()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myresource --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_AcceptsProjectOption()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myresource --apphost /path/to/project.csproj --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_AcceptsStatusOption()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myresource --status up --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_AcceptsTimeoutOption()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myresource --timeout 60 --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("up")]
    [InlineData("down")]
    public async Task WaitCommand_AcceptsAllStatusValues(string status)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"wait myresource --status {status} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("Healthy")]
    [InlineData("UP")]
    [InlineData("Down")]
    public async Task WaitCommand_StatusIsCaseInsensitive(string status)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"wait myresource --status {status} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_ResourceNotFound_ReturnsFailure()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse
            {
                Success = false,
                ResourceNotFound = true,
                ErrorMessage = "Resource 'nonexistent' was not found."
            }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);
        var interactionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait nonexistent --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResource, "nonexistent", "healthy")
            ],
            interactionService.ShownStatuses);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceNotFound, "nonexistent")],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedPlainText);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_ResourceRunning_WaitForUp_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var timeProvider = new FakeTimeProvider();
        var backchannel = new TestAppHostAuxiliaryBackchannel();
        backchannel.WaitForResourceHandler = (_, _, _, _) =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(2.5));
            return Task.FromResult(new WaitForResourceResponse { Success = true, State = "Running" });
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);
        var interactionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
            options.TimeProvider = timeProvider;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myapp --status up --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResource, "myapp", "up (running)")
            ],
            interactionService.ShownStatuses);
        Assert.Empty(interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedPlainText);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceReachedTargetStatus, "myapp", "up (running)", 2.5)],
            interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_ResourceHealthy_WaitForHealthy_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait mydb --status healthy --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_Timeout_ReturnsTimeoutExitCode()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse
            {
                Success = false,
                TimedOut = true,
                ErrorMessage = "Timed out waiting for resource 'mydb'."
            }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);
        var interactionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait mydb --status healthy --timeout 2");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.WaitTimeout, exitCode);
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResource, "mydb", "healthy")
            ],
            interactionService.ShownStatuses);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitTimedOut, "mydb", "healthy", 2)],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedPlainText);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_ResourceExited_WaitForDown_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse { Success = true, State = "Exited" }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait worker --status down --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task WaitCommand_ResourceFailedToStart_WaitForUp_ReturnsFailure()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse
            {
                Success = false,
                State = "FailedToStart",
                ErrorMessage = "Resource 'myapp' failed to start."
            }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);
        var interactionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myapp --status up --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResource, "myapp", "up (running)")
            ],
            interactionService.ShownStatuses);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceEnteredFailedState, "myapp", "FailedToStart")],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedPlainText);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_ResourceFailedToStart_WaitForDown_ReturnsFailure()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WaitForResourceResult = new WaitForResourceResponse
            {
                Success = true,
                State = "FailedToStart"
            }
        };
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);
        var interactionService = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("wait myapp --status down --timeout 5");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResource, "myapp", "down")
            ],
            interactionService.ShownStatuses);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceEnteredFailedState, "myapp", "FailedToStart")],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedPlainText);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_SingleResourceExitedWithZero_ReturnsSuccess()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots = [new ResourceSnapshot { Name = "migrations", State = "Finished", ExitCode = 0 }],
            WaitForResourceResult = new WaitForResourceResponse
            {
                Success = false,
                ErrorMessage = "Stopped waiting for resource 'migrations' to become healthy because it failed to start."
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait migrations --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(interactionService.DisplayedErrors);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceCompleted, "migrations", 0.0)],
            interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_SingleResourceStoppedWithoutExitCode_ReportsUnknownOutcome()
    {
        // The watch ends after replaying the stop, so the exit code can no longer arrive.
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots = [new ResourceSnapshot { Name = "tunnel", State = "Finished" }],
            WaitForResourceResult = new WaitForResourceResponse { Success = false, State = "Finished" }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait tunnel --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceOutcomeUnknown, "tunnel", "Finished")],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_MultipleResources_ReportsUnknownOutcomeInJsonAndFails()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" },
                new ResourceSnapshot { Name = "tunnel", State = "Finished" }
            ],
            WaitForResourceHandler = (resourceName, _, _, _) => Task.FromResult(resourceName == "api"
                ? new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" }
                : new WaitForResourceResponse { Success = false, State = "Finished" })
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api tunnel --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        var (json, _) = Assert.Single(interactionService.DisplayedRawText);
        Assert.Equal(
            """
            {
              "outcome": "failure",
              "status": "healthy",
              "resources": [
                {
                  "name": "api",
                  "outcome": "success",
                  "state": "Running",
                  "healthStatus": "Healthy",
                  "urls": []
                },
                {
                  "name": "tunnel",
                  "outcome": "unknown",
                  "state": "Finished",
                  "urls": []
                }
              ]
            }
            """.ReplaceLineEndings(),
            json.ReplaceLineEndings());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitCommand_MultipleResources_ReportsEachResourceWithEndpoints(bool interactiveOutput)
    {
        var requests = new ConcurrentQueue<string>();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot
                {
                    Name = "api",
                    State = "Running",
                    HealthStatus = "Healthy",
                    Urls =
                    [
                        new ResourceSnapshotUrl { Name = "http", Url = "http://localhost:5000" },
                        new ResourceSnapshotUrl { Name = "https", Url = "https://localhost:5001" },
                        new ResourceSnapshotUrl { Name = "management", Url = "http://localhost:9000", IsInternal = true }
                    ]
                },
                new ResourceSnapshot { Name = "migrations", State = "Finished", ExitCode = 0 }
            ],
            WaitForResourceHandler = (resourceName, status, _, _) =>
            {
                requests.Enqueue($"{resourceName}:{status}");
                return Task.FromResult(resourceName == "api"
                    ? new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" }
                    : new WaitForResourceResponse
                    {
                        Success = false,
                        ErrorMessage = "Stopped waiting for resource 'migrations' to become healthy because it failed to start."
                    });
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync(
            "wait api migrations api --timeout 5",
            backchannel,
            interactionService,
            hostEnvironment: interactiveOutput ? TestHelpers.CreateInteractiveHostEnvironment() : TestHelpers.CreateNonInteractiveHostEnvironment());

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["api:healthy", "migrations:healthy"], requests.Order());
        Assert.Equal(
            [
                SharedCommandStrings.ScanningForRunningAppHosts,
                string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.WaitingForResources, 2, "healthy")
            ],
            interactionService.ShownStatuses);
        Assert.Empty(interactionService.DisplayedMessages);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.AllResourcesDone, 2, 0.0)],
            interactionService.DisplayedSuccess);
        Assert.Empty(interactionService.DisplayedErrors);
        await Verify(RenderTable(interactionService), "txt").UseParameters(interactiveOutput);
    }

    [Fact]
    public async Task WaitCommand_MultipleResources_FailsFastWhenResourceExitsWithNonZeroCode()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Starting" },
                new ResourceSnapshot { Name = "worker", State = "Exited", ExitCode = 1 }
            ],
            WaitForResourceHandler = async (resourceName, _, _, cancellationToken) =>
            {
                if (resourceName == "api")
                {
                    // Never becomes healthy on its own; only the worker failure can end this wait.
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return new WaitForResourceResponse
                {
                    Success = false,
                    ErrorMessage = "Stopped waiting for resource 'worker' to become healthy because it failed to start."
                };
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api worker", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            """
            Name   Outcome   State                 URLs
            api    cancelled Starting              -
            worker failure   Exited (exit code: 1) -
            """.ReplaceLineEndings("\n"),
            RenderTable(interactionService));
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourcesFailed, 1, 2)],
            interactionService.DisplayedErrors);
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Theory]
    [InlineData("Exited", 3)]
    [InlineData("Terminated", null)]
    public async Task WaitCommand_MultipleResources_FailsWhenHealthyResourceLaterStops(string stoppedState, int? exitCode)
    {
        var workerHealthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var apiCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<ResourceSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new ResourceSnapshot { Name = "api", State = "Starting" };
            yield return new ResourceSnapshot { Name = "worker", State = "Running", HealthStatus = "Healthy" };

            // Stop the worker only once its own healthy wait has succeeded, so only the watch can fail it.
            await workerHealthy.Task.WaitAsync(cancellationToken);
            yield return new ResourceSnapshot { Name = "worker", State = stoppedState, ExitCode = exitCode };

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            WatchResourceSnapshotsHandler = (_, cancellationToken) => WatchAsync(cancellationToken),
            WaitForResourceHandler = async (resourceName, _, _, cancellationToken) =>
            {
                if (resourceName == "api")
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        apiCancelled.TrySetResult();
                        throw;
                    }
                }

                // Without health checks, "worker" is healthy while it runs, so its own wait succeeds.
                workerHealthy.TrySetResult();
                return new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" };
            }
        };
        var interactionService = new TestInteractionService();

        var exitCodeResult = await RunWaitAsync("wait api worker", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCodeResult);
        Assert.True(apiCancelled.Task.IsCompleted);
        await Verify(RenderTable(interactionService), "txt").UseParameters(stoppedState, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourcesFailed, 1, 2)],
            interactionService.DisplayedErrors);

        // The watched snapshots already describe both resources, so no extra read is needed to report them.
        Assert.Equal(0, backchannel.GetResourceSnapshotsCallCount);
    }

    [Fact]
    public async Task WaitCommand_SingleResourceAmbiguousReplicas_ShowsAppHostError()
    {
        const string ambiguousError = "Resource 'api' is ambiguous because it has multiple replicas. Specify the exact instance name.";
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api-abc", DisplayName = "api", State = "Running" },
                new ResourceSnapshot { Name = "api-def", DisplayName = "api", State = "Running" }
            ],
            WaitForResourceResult = new WaitForResourceResponse { Success = false, ErrorMessage = ambiguousError }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceEnteredFailedState, "api", ambiguousError)],
            interactionService.DisplayedErrors);
    }

    [Fact]
    public async Task WaitCommand_MultipleResources_ReturnsTimeoutExitCode()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" },
                new ResourceSnapshot { Name = "cache", State = "Running", HealthStatus = "Unhealthy" }
            ],
            WaitForResourceHandler = (resourceName, _, _, _) => Task.FromResult(resourceName == "api"
                ? new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" }
                : new WaitForResourceResponse { Success = false, TimedOut = true })
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api cache --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitTimeout, exitCode);
        Assert.Equal(
            """
            Name  Outcome State   URLs
            api   success Running -
            cache timeout Running -
            """.ReplaceLineEndings("\n"),
            RenderTable(interactionService));
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourcesTimedOut, 1, 2, "healthy", 5)],
            interactionService.DisplayedErrors);
    }

    [Fact]
    public async Task WaitCommand_MultipleResources_WaitForDownReportsTerminalStateFromResponse()
    {
        static async IAsyncEnumerable<ResourceSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // The watch never catches up with the stops, so the snapshots stay at Running.
            yield return new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" };
            yield return new ResourceSnapshot { Name = "worker", State = "Running", HealthStatus = "Healthy" };
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" },
                new ResourceSnapshot { Name = "worker", State = "Running", HealthStatus = "Healthy" }
            ],
            WatchResourceSnapshotsHandler = (_, cancellationToken) => WatchAsync(cancellationToken),
            WaitForResourceHandler = (resourceName, _, _, _) => Task.FromResult(resourceName == "api"
                ? new WaitForResourceResponse { Success = true, State = "Exited", ExitCode = 0 }
                : new WaitForResourceResponse { Success = true, State = "Finished", ExitCode = 0 })
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api worker --status down --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        var (json, _) = Assert.Single(interactionService.DisplayedRawText);
        Assert.Equal(
            """
            {
              "outcome": "success",
              "status": "down",
              "resources": [
                {
                  "name": "api",
                  "outcome": "success",
                  "state": "Exited",
                  "exitCode": 0,
                  "urls": []
                },
                {
                  "name": "worker",
                  "outcome": "success",
                  "state": "Finished",
                  "exitCode": 0,
                  "urls": []
                }
              ]
            }
            """.ReplaceLineEndings(),
            json.ReplaceLineEndings());
    }

    [Fact]
    public async Task WaitCommand_All_SkipsHiddenAndExplicitStartResourcesAndWritesJson()
    {
        var requests = new ConcurrentQueue<string>();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot
                {
                    Name = "api-abc123",
                    DisplayName = "api",
                    State = "Running",
                    HealthStatus = "Healthy",
                    Urls = [new ResourceSnapshotUrl { Name = "http", Url = "http://localhost:5000" }]
                },
                new ResourceSnapshot { Name = "admin", DisplayName = "admin", State = "NotStarted" },
                new ResourceSnapshot { Name = "internal", DisplayName = "internal", State = "Running", IsHidden = true }
            ],
            WaitForResourceHandler = (resourceName, _, _, _) =>
            {
                requests.Enqueue(resourceName);
                return Task.FromResult(new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" });
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["api-abc123"], requests);
        var (json, consoleOutput) = Assert.Single(interactionService.DisplayedRawText);
        Assert.Equal(ConsoleOutput.Standard, consoleOutput);
        Assert.Equal(
            """
            {
              "outcome": "success",
              "status": "healthy",
              "resources": [
                {
                  "name": "api-abc123",
                  "displayName": "api",
                  "outcome": "success",
                  "state": "Running",
                  "healthStatus": "Healthy",
                  "urls": [
                    {
                      "name": "http",
                      "url": "http://localhost:5000"
                    }
                  ]
                },
                {
                  "name": "admin",
                  "displayName": "admin",
                  "outcome": "skipped",
                  "state": "NotStarted",
                  "urls": []
                }
              ]
            }
            """.ReplaceLineEndings(),
            json.ReplaceLineEndings());
        Assert.Empty(interactionService.DisplayedMessages);
    }

    [Fact]
    public async Task WaitCommand_AllIncludeHidden_WaitsForHiddenResourcesAndSkipsExplicitStart()
    {
        var requests = new ConcurrentQueue<string>();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" },
                new ResourceSnapshot { Name = "internal", State = "Running", IsHidden = true },
                new ResourceSnapshot { Name = "hidden-tool", State = "NotStarted", IsHidden = true, IsExplicitStart = true },
                // Resources without a lifetime never run, so waiting on them would only time out.
                new ResourceSnapshot { Name = "certs", State = "Active", IsHidden = true },
                // DCP has not created this container yet, so its empty state must not be mistaken for a missing lifetime.
                new ResourceSnapshot { Name = "pending-container", IsHidden = true }
            ],
            WaitForResourceHandler = (resourceName, _, _, _) =>
            {
                requests.Enqueue(resourceName);
                return Task.FromResult(new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" });
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --include-hidden --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["api", "internal", "pending-container"], requests.Order(StringComparer.Ordinal));
        var (json, _) = Assert.Single(interactionService.DisplayedRawText);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            [("api", "success"), ("certs", "skipped"), ("hidden-tool", "skipped"), ("internal", "success"), ("pending-container", "success")],
            document.RootElement.GetProperty("resources").EnumerateArray()
                .Select(static r => (r.GetProperty("name").GetString(), r.GetProperty("outcome").GetString()))
                .OrderBy(static r => r.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task WaitCommand_AllWithOnlySkippedResources_ReportsNoResourcesToWaitFor()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            ResourceSnapshots = [new ResourceSnapshot { Name = "admin", DisplayName = "admin", State = "NotStarted", IsExplicitStart = true }],
            WaitForResourceHandler = (_, _, _, _) => throw new InvalidOperationException("No resource should be waited on.")
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            """
            Name  Outcome State      URLs
            admin skipped NotStarted -
            """.ReplaceLineEndings("\n"),
            RenderTable(interactionService));
        Assert.Equal([WaitCommandStrings.NoResourcesToWaitFor], interactionService.DisplayedMessages.Select(static m => m.Message));
        Assert.Empty(interactionService.DisplayedSuccess);
    }

    [Fact]
    public async Task WaitCommand_All_WaitsForResourceInventoryBeforeSelectingResources()
    {
        var requests = new ConcurrentQueue<string>();
        TestAppHostAuxiliaryBackchannel? backchannel = null;
        backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            // Only "api" has published a state when the command connects; "cache" publishes before the
            // AppHost confirms its inventory.
            ResourceSnapshots = [new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" }],
            WaitForResourcesInitializedHandler = _ =>
            {
                backchannel!.ResourceSnapshots =
                [
                    new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" },
                    new ResourceSnapshot { Name = "cache", State = "Starting" }
                ];
                return Task.CompletedTask;
            },
            WaitForResourceHandler = (resourceName, _, _, _) =>
            {
                requests.Enqueue(resourceName);
                return Task.FromResult(new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" });
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["api", "cache"], requests.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WaitCommand_All_SkipsOnlyExplicitStartResourcesThatAreNotRunning()
    {
        var requests = new ConcurrentQueue<string>();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            ResourceSnapshots =
            [
                // Connection strings start NotStarted and initialize on their own, so they are waited on.
                new ResourceSnapshot { Name = "db-connection", State = "NotStarted" },
                new ResourceSnapshot { Name = "admin", State = "NotStarted", IsExplicitStart = true },
                new ResourceSnapshot { Name = "tool", IsExplicitStart = true },
                new ResourceSnapshot { Name = "worker", State = "Running", IsExplicitStart = true },
                // A closed tracked browser stops without an exit code, and an earlier manual run can have failed.
                // Both stay idle until started again.
                new ResourceSnapshot { Name = "browser-logs", State = "Finished", IsExplicitStart = true },
                new ResourceSnapshot { Name = "job", State = "Exited", ExitCode = 1, IsExplicitStart = true },
                new ResourceSnapshot { Name = "stopped", State = "Terminated", IsExplicitStart = true }
            ],
            WaitForResourceHandler = (resourceName, _, _, _) =>
            {
                requests.Enqueue(resourceName);
                return Task.FromResult(new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" });
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["db-connection", "worker"], requests.Order(StringComparer.Ordinal));
        var (json, _) = Assert.Single(interactionService.DisplayedRawText);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            [("admin", "skipped"), ("browser-logs", "skipped"), ("db-connection", "success"), ("job", "skipped"), ("stopped", "skipped"), ("tool", "skipped"), ("worker", "success")],
            document.RootElement.GetProperty("resources").EnumerateArray()
                .Select(static r => (r.GetProperty("name").GetString(), r.GetProperty("outcome").GetString()))
                .OrderBy(static r => r.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task WaitCommand_All_ResourceInventoryTimeout_ReturnsTimeoutExitCode()
    {
        var timeProvider = new FakeTimeProvider();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            WaitForResourcesInitializedHandler = async cancellationToken =>
            {
                timeProvider.Advance(TimeSpan.FromSeconds(6));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --timeout 5", backchannel, interactionService, timeProvider);

        Assert.Equal(CliExitCodes.WaitTimeout, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceInventoryTimedOut, 5)],
            interactionService.DisplayedErrors);
    }

    [Fact]
    public async Task WaitCommand_All_ResourceListingSharesInventoryTimeout()
    {
        var timeProvider = new FakeTimeProvider();
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            GetResourceSnapshotsHandler = async cancellationToken =>
            {
                timeProvider.Advance(TimeSpan.FromSeconds(2));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return [];
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --timeout 1", backchannel, interactionService, timeProvider);

        Assert.Equal(CliExitCodes.WaitTimeout, exitCode);
        Assert.Equal(
            [string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceInventoryTimedOut, 1)],
            interactionService.DisplayedErrors);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("--format json --status UP", "up")]
    public async Task WaitCommand_SingleResourceAppHostDisconnects_ReportsLostConnection(string arguments, string? jsonStatus)
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots = [new ResourceSnapshot { Name = "api", State = "Starting" }],
            WaitForResourceHandler = (_, _, _, _) => Task.FromException<WaitForResourceResponse>(new ConnectionLostException())
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync($"wait api --timeout 5 {arguments}", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal([InteractionServiceStrings.AppHostConnectionLostGeneric], interactionService.DisplayedErrors);
        if (jsonStatus is not null)
        {
            AssertDisconnectedWaitJson(interactionService, jsonStatus);
        }
    }

    [Fact]
    public async Task WaitCommand_All_AppHostDisconnectsDuringInventory_ReportsLostConnection()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            SupportsResourceInventoryV1 = true,
            WaitForResourcesInitializedHandler = _ => Task.FromException(new ConnectionLostException())
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait --all --timeout 5 --format json", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal([InteractionServiceStrings.AppHostConnectionLostGeneric], interactionService.DisplayedErrors);
        AssertDisconnectedWaitJson(interactionService, "healthy");
    }

    [Fact]
    public async Task WaitCommand_MultipleResourcesAppHostDisconnects_ReportsLostConnectionOnce()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api", State = "Starting" },
                new ResourceSnapshot { Name = "worker", State = "Starting" }
            ],
            // Only one wait observes the lost connection; the other would wait out the timeout on its own.
            WaitForResourceHandler = async (resourceName, _, _, cancellationToken) =>
            {
                if (resourceName == "api")
                {
                    throw new ConnectionLostException();
                }

                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new UnreachableException();
            }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api worker --timeout 300 --format json", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal([InteractionServiceStrings.AppHostConnectionLostGeneric], interactionService.DisplayedErrors);
        AssertDisconnectedWaitJson(interactionService, "healthy");
    }

    private static void AssertDisconnectedWaitJson(TestInteractionService interactionService, string status)
    {
        var (json, output) = Assert.Single(interactionService.DisplayedRawText);
        Assert.Equal(ConsoleOutput.Standard, output);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("failure", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(status, document.RootElement.GetProperty("status").GetString());
        Assert.Empty(document.RootElement.GetProperty("resources").EnumerateArray());
    }

    [Fact]
    public async Task WaitCommand_MultipleResources_ShowsErrorWhenFailureHasNoState()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots = [new ResourceSnapshot { Name = "api", State = "Running", HealthStatus = "Healthy" }],
            WaitForResourceHandler = (resourceName, _, _, _) => Task.FromResult(resourceName == "api"
                ? new WaitForResourceResponse { Success = true, State = "Running", HealthStatus = "Healthy" }
                : new WaitForResourceResponse { Success = false, ResourceNotFound = true })
        };
        var interactionService = new TestInteractionService();

        // The brackets check that the name is escaped rather than parsed as Spectre markup.
        var exitCode = await RunWaitAsync("wait [missing] --timeout 5 zebra", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        Assert.Equal(
            """
            Name      Outcome State                               URLs
            [missing] failure Resource '[missing]' was not found. -
            zebra     failure Resource 'zebra' was not found.     -
            """.ReplaceLineEndings("\n"),
            RenderTable(interactionService));
    }

    [Fact]
    public async Task WaitCommand_JsonAmbiguousReplicas_UsesLocalizedError()
    {
        var backchannel = new TestAppHostAuxiliaryBackchannel
        {
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "api-1", DisplayName = "api", State = "Running", HealthStatus = "Healthy" },
                new ResourceSnapshot { Name = "api-2", DisplayName = "api", State = "Running", HealthStatus = "Healthy" }
            ],
            WaitForResourceResult = new WaitForResourceResponse { Success = false, ResourceAmbiguous = true, ErrorMessage = "Unlocalized AppHost text." }
        };
        var interactionService = new TestInteractionService();

        var exitCode = await RunWaitAsync("wait api --format json --timeout 5", backchannel, interactionService);

        Assert.Equal(CliExitCodes.WaitResourceFailed, exitCode);
        var (json, _) = Assert.Single(interactionService.DisplayedRawText);
        using var document = JsonDocument.Parse(json);
        var resource = Assert.Single(document.RootElement.GetProperty("resources").EnumerateArray());
        Assert.Equal("failure", resource.GetProperty("outcome").GetString());
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, WaitCommandStrings.ResourceAmbiguous, "api"),
            resource.GetProperty("error").GetString());
    }

    // Trailing padding is trimmed so that expected tables can be written as plain text.
    private static string RenderTable(TestInteractionService interactionService)
    {
        var table = Assert.Single(interactionService.DisplayedRenderables);
        using var writer = new StringWriter();
        CliServiceCollectionTestOptions.CreateAnsiConsole(writer, ansi: false).Write(table);
        return string.Join('\n', writer.ToString().ReplaceLineEndings("\n").TrimEnd().Split('\n').Select(static line => line.TrimEnd()));
    }

    private async Task<int> RunWaitAsync(string commandLine, TestAppHostAuxiliaryBackchannel backchannel, TestInteractionService interactionService, FakeTimeProvider? timeProvider = null, ICliHostEnvironment? hostEnvironment = null)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("/tmp/test.sock", backchannel);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
            options.TimeProvider = timeProvider ?? new FakeTimeProvider();
            // Tables have no borders when output is not interactive, which keeps the expected text short.
            options.CliHostEnvironmentFactory = _ => hostEnvironment ?? TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        return await command.Parse(commandLine).InvokeAsync().DefaultTimeout();
    }
}
