// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Layout;
using Aspire.Cli.Processes;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Tests;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Commands;

public class AppHostLauncherTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void GetDetachedFailureMessage_ReturnsBuildSpecificMessage_ForBuildFailureExitCode()
    {
        var message = AppHostLauncher.GetDetachedFailureMessage(CliExitCodes.FailedToBuildArtifacts);

        Assert.Equal(RunCommandStrings.AppHostFailedToBuild, message);
    }

    [Fact]
    public void GetDetachedFailureMessage_ReturnsExitCodeMessage_ForUnknownExitCode()
    {
        var message = AppHostLauncher.GetDetachedFailureMessage(123);

        Assert.Contains("123", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CliExitCodes.Success, true)]
    [InlineData(CliExitCodes.FailedToDotnetRunAppHost, false)]
    public void IsSuccessfulDetachedEarlyExit_OnlyTreatsZeroAsSuccess(int exitCode, bool expected)
    {
        var result = AppHostLauncher.IsSuccessfulDetachedEarlyExit(exitCode);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void GenerateDetachedChildLogFilePath_UsesDetachChildNamingWithoutProcessId()
    {
        var logsDirectory = Path.Combine(Path.GetTempPath(), "aspire-cli-tests");
        var now = new DateTimeOffset(2026, 02, 12, 18, 00, 00, TimeSpan.Zero);
        var timeProvider = new FixedTimeProvider(now);

        var path = AutomaticLogFiles.GenerateDetachedChildLogFilePath(logsDirectory, timeProvider);
        var fileName = Path.GetFileName(path);

        Assert.StartsWith(logsDirectory, path, StringComparison.OrdinalIgnoreCase);
        Assert.Matches("^cli_20260212T180000000_detach-child_[0-9a-f]{32}\\.log$", fileName);
    }

    [Fact]
    public async Task WaitForAppHostReadyAsync_ReturnsNullWhenReadinessIsUnavailable()
    {
        var connection = new TestAppHostAuxiliaryBackchannel();

        var ready = await AppHostLauncher.WaitForAppHostReadyAsync(connection, CancellationToken.None).DefaultTimeout();

        Assert.Null(ready);
    }

    [Fact]
    public async Task WaitForAppHostReadyAsync_PropagatesReadinessFailures()
    {
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            WaitForAppHostReadyHandler = _ => throw new IOException("connection lost")
        };

        var exception = await Assert.ThrowsAsync<IOException>(() => AppHostLauncher.WaitForAppHostReadyAsync(connection, CancellationToken.None)).DefaultTimeout();
        Assert.Equal("connection lost", exception.Message);
    }

    [Fact]
    public async Task WaitForLegacyDetachedStartupStabilityAsync_ReturnsFalseWhenChildExitsDuringStabilityWindow()
    {
        var stable = await AppHostLauncher.WaitForLegacyDetachedStartupStabilityAsync(
            new TestAppHostAuxiliaryBackchannel { SupportsV2 = false },
            Task.CompletedTask,
            TimeSpan.FromSeconds(120),
            TimeProvider.System,
            CancellationToken.None).DefaultTimeout();

        Assert.False(stable);
    }

    [Fact]
    public async Task WaitForLegacyDetachedStartupStabilityAsync_ReturnsTrueWhenChildStaysAliveForStabilityWindow()
    {
        var childExitTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        var stable = await AppHostLauncher.WaitForLegacyDetachedStartupStabilityAsync(
            new TestAppHostAuxiliaryBackchannel { SupportsV2 = false },
            childExitTask,
            TimeSpan.FromMilliseconds(1),
            TimeProvider.System,
            CancellationToken.None).DefaultTimeout();

        Assert.True(stable);
    }

    [Fact]
    public async Task LaunchDetachedAsync_WaitsForReadinessRpcBeforeReportingSuccess()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var readiness = new TaskCompletionSource<WaitForAppHostReadyResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = ct => readiness.Task.WaitAsync(ct)
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None);

        await harness.ProcessFactory.Started.Task.DefaultTimeout();
        Assert.NotSame(launchTask, await Task.WhenAny(launchTask, Task.Delay(TimeSpan.FromMilliseconds(100))).DefaultTimeout());
        var statusFile = Assert.IsType<string>(harness.ProcessFactory.CreatedEnvironmentVariables[KnownConfigNames.CliStartupStatusFile]);
        Assert.StartsWith(harness.TemporaryStoragePath, statusFile, StringComparison.Ordinal);
        Assert.True(File.Exists(statusFile));
        var childArguments = Assert.IsAssignableFrom<IReadOnlyList<string>>(harness.ProcessFactory.CreatedArguments);
        var logFileIndex = Array.IndexOf(childArguments.ToArray(), "--log-file");
        Assert.InRange(logFileIndex, 0, childArguments.Count - 2);
        Assert.True(AutomaticLogFiles.IsDetachedChildLogFileName(Path.GetFileName(childArguments[logFileIndex + 1])));

        readiness.SetResult(new WaitForAppHostReadyResponse { IsReady = true });

        var result = await launchTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.False(File.Exists(statusFile));
        Assert.Contains(RunCommandStrings.StartingAppHostInBackground, harness.InteractionService.DynamicStatusTexts);
        Assert.Empty(harness.InteractionService.DisplayedErrors);
    }

    [Theory]
    [InlineData("cli-requested-id")]
    [InlineData("profile-id")]
    [InlineData(null)]
    public async Task LaunchDetachedAsync_ReportsPublishedIdIncludingLaunchProfileOverride(string? publishedRunId)
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState
            {
                RunId = publishedRunId,
                DashboardHealthy = true
            },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        };
        connection.GetDashboardUrlsHandler = _ =>
        {
            connection.AppHostInfo = new AppHostInformation
            {
                AppHostPath = harness.AppHostFile.FullName,
                ProcessId = harness.ProcessFactory.StartedProcess!.Id
            };
            return Task.FromResult<DashboardUrlsState?>(connection.DashboardUrlsState);
        };
        connection.StopAppHostHandler = _ =>
        {
            harness.ProcessFactory.StopStartedProcess();
            return Task.FromResult(true);
        };
        harness.AddConnection(connection);

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: "cli-requested-id",
            format: OutputFormat.Json,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(publishedRunId is null ? CliExitCodes.FailedToDotnetRunAppHost : CliExitCodes.Success, result.ExitCode);
        if (publishedRunId is null)
        {
            Assert.Empty(harness.InteractionService.DisplayedRawText);
        }
        else
        {
            using var output = JsonDocument.Parse(Assert.Single(harness.InteractionService.DisplayedRawText).Text);
            Assert.Equal(publishedRunId, output.RootElement.GetProperty("runId").GetString());
        }
    }

    [Theory]
    [InlineData(null, "run_id_already_exists", CliExitCodes.RunIdAlreadyExists)]
    [InlineData("incident-42", "run_id_already_exists", CliExitCodes.RunIdAlreadyExists)]
    [InlineData(null, "dashboard_run_startup_failed", CliExitCodes.FailedToDotnetRunAppHost)]
    public async Task LaunchDetachedAsync_RejectsDashboardRunFailure(string? runId, string errorCode, int expectedExitCode)
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState
            {
                DataDirectory = harness.AppHostFile.DirectoryName,
                RunErrorCode = errorCode,
                RunErrorMessage = "Dashboard rejected the run."
            }
        };
        connection.GetDashboardUrlsHandler = _ =>
        {
            connection.AppHostInfo = new AppHostInformation
            {
                AppHostPath = harness.AppHostFile.FullName,
                ProcessId = harness.ProcessFactory.StartedProcess!.Id
            };
            return Task.FromResult<DashboardUrlsState?>(connection.DashboardUrlsState);
        };
        connection.StopAppHostHandler = _ =>
        {
            harness.ProcessFactory.StopStartedProcess();
            return Task.FromResult(true);
        };
        harness.AddConnection(connection);
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.True(harness.ProcessFactory.Started.Task.IsCompletedSuccessfully);
        Assert.True(harness.ProcessFactory.StartedProcess!.HasExited);
        Assert.Contains(errorCode, result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchDetachedAsync_PreservesDuplicateRunExitCodeWhenChildExitsBeforeBackchannel()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.ProcessFactory.StartHandler = async (fileName, arguments, _, _, _, cancellationToken) =>
        {
            var child = new TestChildProcess(fileName, arguments.ToArray(), null, new ChildProcessOptions(),
                (_, _, _) => Task.FromResult((CliExitCodes.RunIdAlreadyExists, (string?)null)), () => 1)
            {
                ProcessId = int.MaxValue - 12345
            };
            await child.StartAsync(cancellationToken);
            await child.WaitForExitAsync(cancellationToken);
            return child;
        };

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: "incident-42",
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 5,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(CliExitCodes.RunIdAlreadyExists, result.ExitCode);
        Assert.Collection(harness.InteractionService.DisplayedErrors,
            error => Assert.Equal(RunCommandStrings.FailedToStartAppHost, error),
            error => Assert.Equal(string.Format(CultureInfo.CurrentCulture, RunCommandStrings.AppHostExitedWithCode, CliExitCodes.RunIdAlreadyExists), error));
    }

    [Theory]
    [InlineData(false, null, false, "default-discovery")]
    [InlineData(false, "", false, "default-discovery")]
    [InlineData(true, null, false, null)]
    [InlineData(true, "", false, null)]
    [InlineData(false, "user-selection", false, "user-selection")]
    [InlineData(true, "explicit-launch-configuration", false, "explicit-launch-configuration")]
    [InlineData(true, null, true, "user-selection")]
    [InlineData(true, "explicit-cli", true, "user-selection")]
    public async Task LaunchDetachedAsync_PropagatesPersistentSelectionOriginToChild(
        bool passedAppHost,
        string? inheritedOrigin,
        bool selectionWasPrompted,
        string? expectedOrigin)
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper, inheritedOrigin, selectionWasPrompted);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        var result = await harness.Launcher.LaunchDetachedAsync(
            passedAppHost ? harness.AppHostFile : null,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        var hasOrigin = harness.ProcessFactory.CreatedEnvironmentVariables.TryGetValue(
            KnownConfigNames.CliAppHostSelectionOrigin,
            out var actualOrigin);
        Assert.Equal(expectedOrigin is not null, hasOrigin);
        Assert.Equal(expectedOrigin, actualOrigin);
    }

    [Fact]
    public async Task LaunchDetachedAsync_ExplicitFalseFromLinkedWorktree_ForwardsFalse()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.SetLinkedWorktree();
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(["--isolated", "false"], harness.ProcessFactory.CreatedArguments!.TakeLast(2));
    }

    [Fact]
    public async Task LaunchDetachedAsync_OmittedFromLinkedWorktree_DoesNotInferIsolation()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.SetLinkedWorktree();
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: null,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(0, harness.ProcessFactory.CreatedArguments!.Count(argument => argument == "--isolated"));
    }

    [Fact]
    public async Task LaunchDetachedAsync_AppHostLocatedThroughSymlink_AdoptsConnectionReportingRealPath()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Creating symlinks on Windows requires elevation or developer mode.");

        // The launcher matches the AppHost it spawned by path. The located path and the path the
        // AppHost reports are produced independently, so a symlinked checkout only matches if both
        // sides are canonicalized. Without that, the launcher never adopts its own AppHost and falls
        // through to the launch-timeout path.
        using var harness = AppHostLauncherHarness.CreateWithSymlinkedAppHostPath(outputHelper);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        Assert.NotEqual(
            harness.LocatedAppHostFile.FullName,
            PathNormalizer.ResolveToFilesystemPath(harness.LocatedAppHostFile.FullName));

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.LocatedAppHostFile,
            runId: null,
            format: null,
            isolated: null,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 15,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout(TimeSpan.FromSeconds(60));

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
    }

    [Fact]
    public async Task LaunchDetachedAsync_ExplicitTrue_ForwardsFlag()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: true,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("--isolated", harness.ProcessFactory.CreatedArguments![^1]);
    }

    [Fact]
    public async Task LaunchDetachedAsync_OmittedFromPrimaryCheckout_DoesNotForwardOption()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: null,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(0, harness.ProcessFactory.CreatedArguments!.Count(argument => argument == "--isolated"));
    }

    [Fact]
    public async Task LaunchDetachedAsync_DeletesDeadPidSocketBeforeStartingChildProcess()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var socketPath = harness.CreateMatchingSocketFile(int.MaxValue - 1);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task LaunchDetachedAsync_ReportsFailureWhenReadinessWaitIsInterruptedByChildExit()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            }
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.ExitWithFailure;
        harness.ProcessFactory.ChildLogLines =
        [
            "[2026-05-15 17:07:30.501] [INFO] [AppHost] apphost.ts(5,22): error TS1109: Expression expected.",
            "[2026-05-15 17:07:30.521] [FAIL] [GuestAppHostProject] TypeScript (Node.js) apphost exited with code 2"
        ];

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
        Assert.Contains(RunCommandStrings.FailedToStartAppHost, harness.InteractionService.DisplayedErrors);
        Assert.Contains(RunCommandStrings.AppHostFailedToBuild, harness.InteractionService.DisplayedErrors);
        Assert.Contains(harness.InteractionService.DisplayedMessages, m => m.Message == $"{RunCommandStrings.RecentAppHostStartupOutput}:");
        Assert.Contains(harness.InteractionService.DisplayedLines, line => line.Line == "apphost.ts(5,22): error TS1109: Expression expected.");
    }

    [Fact]
    public async Task LaunchDetachedAsync_UpdatesStatusAndWaitsForChildExitWhenReadinessRpcFails()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var connectionLostStatusDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.InteractionService.ShowDynamicStatusCallback = status =>
        {
            if (status == RunCommandStrings.AppHostConnectionLostWaitingForExit)
            {
                connectionLostStatusDisplayed.TrySetResult();
            }
        };
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => throw new IOException("connection lost")
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;
        harness.ProcessFactory.ChildLogLines =
        [
            "[2026-05-15 17:07:30.501] [FAIL] [GuestAppHostProject] AppHost failed after the backchannel was established."
        ];

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None);

        await connectionLostStatusDisplayed.Task.DefaultTimeout();
        Assert.NotSame(launchTask, await Task.WhenAny(launchTask, Task.Delay(TimeSpan.FromMilliseconds(100))).DefaultTimeout());

        harness.ProcessFactory.StopStartedProcess();
        var result = await launchTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
        Assert.Contains(RunCommandStrings.StartingAppHostInBackground, harness.InteractionService.DynamicStatusTexts);
        Assert.Contains(RunCommandStrings.AppHostConnectionLostWaitingForExit, harness.InteractionService.DynamicStatusTexts);
        Assert.Contains(RunCommandStrings.FailedToStartAppHost, harness.InteractionService.DisplayedErrors);
        Assert.Contains(harness.InteractionService.DisplayedMessages, m => m.Message == $"{RunCommandStrings.RecentAppHostStartupOutput}:");
        Assert.Contains(harness.InteractionService.DisplayedLines, line => line.Line.Contains("AppHost failed after the backchannel was established.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WaitForLegacyDetachedStartupStabilityAsync_UsesV2ResourceSnapshotProbeWhenAvailable()
    {
        var probeCount = 0;
        var childExitTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            SupportsV2 = true,
            GetResourceSnapshotsHandler = _ =>
            {
                probeCount++;
                return Task.FromResult<List<ResourceSnapshot>>([]);
            }
        };

        var stable = await AppHostLauncher.WaitForLegacyDetachedStartupStabilityAsync(
            connection,
            childExitTask,
            TimeSpan.FromSeconds(120),
            TimeProvider.System,
            CancellationToken.None).DefaultTimeout();

        Assert.True(stable);
        Assert.Equal(1, probeCount);
    }

    [Fact]
    public async Task WaitForLegacyDetachedStartupStabilityAsync_RetriesV2ProbeUntilChildExits()
    {
        var probeCount = 0;
        var childExitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            SupportsV2 = true,
            GetResourceSnapshotsHandler = _ =>
            {
                probeCount++;
                // Signal child exit after the first probe so the method observes the exit
                // during the retry delay, making the test deterministic.
                childExitTcs.TrySetResult();
                throw new IOException("model unavailable");
            }
        };

        // Use FakeTimeProvider so the test never waits for real time and is fully deterministic.
        var timeProvider = new FakeTimeProvider();

        var stable = await AppHostLauncher.WaitForLegacyDetachedStartupStabilityAsync(
            connection,
            childExitTcs.Task,
            TimeSpan.FromSeconds(120),
            timeProvider,
            CancellationToken.None).DefaultTimeout();

        Assert.False(stable);
        Assert.True(probeCount > 0);
    }

    [Fact]
    public async Task LaunchDetachedAsync_ReportsSuccessWhenLegacyV2ProbeSucceeds()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        var probeCount = 0;
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = false,
            SupportsV2 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            GetResourceSnapshotsHandler = _ =>
            {
                probeCount++;
                return Task.FromResult<List<ResourceSnapshot>>([]);
            }
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Empty(harness.InteractionService.DisplayedErrors);
        Assert.False(harness.ProcessFactory.StartedProcess?.HasExited);
        Assert.Equal(1, probeCount);
    }

    [Fact]
    public async Task LaunchDetachedAsync_ReportsFailureWhenLegacyV2ProbeDoesNotSucceedBeforeChildExit()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = false,
            SupportsV2 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            GetResourceSnapshotsHandler = _ => throw new IOException("model unavailable")
        });
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.ExitWithFailure;
        harness.ProcessFactory.ChildLogLines =
        [
            "[2026-05-16 19:07:52.383] [INFO] [Build] /work/BrokenAppHost/Program.cs(3,41): error CS1002: ; expected [/work/BrokenAppHost/BrokenAppHost.csproj]",
            "[2026-05-16 19:07:52.392] [INFO] [Build] Build FAILED."
        ];

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
        Assert.Contains(RunCommandStrings.FailedToStartAppHost, harness.InteractionService.DisplayedErrors);
        Assert.Contains(RunCommandStrings.AppHostFailedToBuild, harness.InteractionService.DisplayedErrors);
        Assert.Contains(harness.InteractionService.DisplayedLines, line => line.Line.Contains("error CS1002", StringComparison.Ordinal));
        Assert.Contains(harness.InteractionService.DisplayedLines, line => line.Line == "Build FAILED.");
    }

    [Fact]
    public async Task LaunchDetachedAsync_ReportsForkProcessExitCodeWhenChildExitsBeforeMonitorAndStartTimeIsUnavailable()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix-only test.");

        using var harness = AppHostLauncherHarness.Create(outputHelper);
        Process? startedProcess = null;
        Process? detachedHandle = null;
        Process? forkProcess = null;
        harness.ProcessFactory.StartHandler = async (_, _, _, _, _, cancellationToken) =>
        {
            startedProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardInput = true,
                ArgumentList = { "-c", "read value; exit 11" }
            }) ?? throw new InvalidOperationException("Failed to start test child process.");

            detachedHandle = Process.GetProcessById(startedProcess.Id);

            forkProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardInput = true,
                ArgumentList = { "-c", "read value; exit 11" }
            }) ?? throw new InvalidOperationException("Failed to start test DCP monitor process.");

            startedProcess.StandardInput.Close();
            await startedProcess.WaitForExitAsync(cancellationToken).DefaultTimeout();
            forkProcess.StandardInput.Close();

            return new MonitoredProcessExecutionAdapter(detachedHandle, forkProcess, startTime: null, useSuppliedStartTime: true);
        };

        try
        {
            var result = await harness.Launcher.LaunchDetachedAsync(
                harness.AppHostFile,
                runId: null,
                format: null,
                isolated: false,
                launchProfile: null,
                isExtensionHost: false,
                waitForDebugger: false,
                timeoutSeconds: 5,
                globalArgs: [],
                additionalArgs: [],
                stopAfterLaunchDelay: null,
                CancellationToken.None).DefaultTimeout();

            Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
            Assert.Collection(harness.InteractionService.DisplayedErrors,
                error => Assert.Equal(RunCommandStrings.FailedToStartAppHost, error),
                error => Assert.Equal(string.Format(CultureInfo.CurrentCulture, RunCommandStrings.AppHostExitedWithCode, 11), error));
        }
        finally
        {
            if (startedProcess is { HasExited: false })
            {
                startedProcess.Kill(entireProcessTree: true);
                await startedProcess.WaitForExitAsync().DefaultTimeout();
            }

            if (forkProcess is { HasExited: false })
            {
                forkProcess.Kill(entireProcessTree: true);
                await forkProcess.WaitForExitAsync().DefaultTimeout();
            }

            detachedHandle?.Dispose();
            forkProcess?.Dispose();
            startedProcess?.Dispose();
        }
    }

    [Fact]
    public async Task LaunchDetachedAsync_ForwardsCancellationTokenToDetachedLauncher()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().DefaultTimeout();

        var launcherCalled = false;
        var observedToken = default(CancellationToken);
        harness.ProcessFactory.StartHandler = (_, _, _, _, _, cancellationToken) =>
        {
            launcherCalled = true;
            observedToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();

            throw new InvalidOperationException("Expected the cancelled token to stop launch.");
        };

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            cts.Token).DefaultTimeout();

        Assert.True(launcherCalled);
        Assert.Equal(cts.Token, observedToken);
        Assert.True(observedToken.IsCancellationRequested);
        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Empty(harness.InteractionService.DisplayedErrors);
        Assert.Equal(1, harness.ProcessFactory.CreatedExecutionDisposeCount);
    }

    [Fact]
    public async Task LaunchDetachedAsync_DisposesExecutionWhenDetachedStartFails()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        harness.ProcessFactory.StartHandler = (_, _, _, _, _, _) =>
        {
            throw new InvalidOperationException("start failed");
        };

        var result = await harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
        Assert.Contains(RunCommandStrings.FailedToStartAppHost, harness.InteractionService.DisplayedErrors);
        Assert.Equal(1, harness.ProcessFactory.CreatedExecutionDisposeCount);
    }

    [Fact]
    public async Task LaunchDetachedAsync_CleansUpChildProcessWhenCancelledAfterStart()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        using var cts = new CancellationTokenSource();

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 120,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            cts.Token);

        await harness.ProcessFactory.Started.Task.DefaultTimeout();
        var startedProcess = harness.ProcessFactory.StartedProcess ?? throw new InvalidOperationException("Expected child process to start.");

        try
        {
            Assert.False(startedProcess.HasExited);

            await cts.CancelAsync().DefaultTimeout();
            var result = await launchTask.DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.Empty(harness.InteractionService.DisplayedErrors);
            await startedProcess.WaitForExitAsync().DefaultTimeout();
            Assert.True(startedProcess.HasExited);
        }
        finally
        {
            harness.ProcessFactory.StopStartedProcess();
        }
    }

    [Fact]
    public async Task LaunchDetachedAsync_DoesNotConsumeStartupTimeoutBeforeBackchannelConnects()
    {
        var timeProvider = new FakeTimeProvider();
        using var harness = AppHostLauncherHarness.Create(outputHelper, timeProvider);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Monitor.ScanAsyncCallback = async cancellationToken =>
        {
            scanStarted.TrySetResult();
            await continueScan.Task.WaitAsync(cancellationToken);
        };
        harness.ProcessFactory.Mode = TestDetachedProcessFactory.ChildProcessMode.StayAlive;

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 1,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None);

        await scanStarted.Task.DefaultTimeout();
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = _ => Task.FromResult<WaitForAppHostReadyResponse?>(new WaitForAppHostReadyResponse { IsReady = true })
        });
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        continueScan.SetResult();

        var result = await launchTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Empty(harness.InteractionService.DisplayedErrors);
        Assert.False(harness.ProcessFactory.StartedProcess?.HasExited);
    }

    [Fact]
    public async Task LaunchDetachedAsync_EnforcesStartupTimeoutAfterBackchannelConnects()
    {
        var timeProvider = new SignalingFakeTimeProvider(TimeSpan.FromSeconds(1));
        var cleanupStarted = new TaskCompletionSource<(int Pid, DateTimeOffset? StartTime, bool IncludeStartTimeForDcp)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCleanupToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processShutdownService = new TestAppHostStopper
        {
            ProcessTreeStopAsyncCallback = async (pid, startTime, includeStartTimeForDcp, cancellationToken) =>
            {
                cleanupStarted.TrySetResult((pid, startTime, includeStartTimeForDcp));
                await allowCleanupToComplete.Task.WaitAsync(cancellationToken);
                return true;
            }
        };
        using var harness = AppHostLauncherHarness.Create(outputHelper, timeProvider, processShutdownService);
        var readinessWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AddConnection(new TestAppHostAuxiliaryBackchannel
        {
            SupportsV3 = true,
            DashboardUrlsState = new DashboardUrlsState { BaseUrlWithLoginToken = "https://localhost:18888/login?t=test" },
            WaitForAppHostReadyHandler = async cancellationToken =>
            {
                readinessWaitStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            }
        });
        var childStartedAt = new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);
        var execution = new NonExitingProcessExecution { StartTime = childStartedAt };
        harness.ProcessFactory.StartHandler = (_, _, _, _, _, _) => Task.FromResult<IChildProcess>(execution);

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 1,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            CancellationToken.None);

        await readinessWaitStarted.Task.DefaultTimeout();
        await timeProvider.TimerCreated.Task.DefaultTimeout();
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        var cleanupRequest = await cleanupStarted.Task.DefaultTimeout();
        Assert.Equal(execution.ProcessId, cleanupRequest.Pid);
        Assert.Equal(childStartedAt, cleanupRequest.StartTime);
        Assert.True(cleanupRequest.IncludeStartTimeForDcp);
        Assert.False(launchTask.IsCompleted);

        allowCleanupToComplete.TrySetResult();
        var result = await launchTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, result.ExitCode);
        Assert.Contains(RunCommandStrings.FailedToStartAppHost, harness.InteractionService.DisplayedErrors);
        Assert.Contains(
            string.Format(CultureInfo.CurrentCulture, RunCommandStrings.TimeoutWaitingForAppHost, 1, CliConfigNames.AppHostStartupTimeout),
            harness.InteractionService.DisplayedErrors);
        Assert.Equal(1, execution.WaitForExitCallCount);
    }

    [Fact]
    public async Task LaunchDetachedAsync_UsesSingleUncancelledChildExitObservationWhileWaitingForBackchannel()
    {
        using var harness = AppHostLauncherHarness.Create(outputHelper);
        using var cts = new CancellationTokenSource();
        var execution = new NonExitingProcessExecution();
        harness.ProcessFactory.StartHandler = (_, _, _, _, _, _) => Task.FromResult<IChildProcess>(execution);

        var launchTask = harness.Launcher.LaunchDetachedAsync(
            harness.AppHostFile,
            runId: null,
            format: null,
            isolated: false,
            launchProfile: null,
            isExtensionHost: false,
            waitForDebugger: false,
            timeoutSeconds: 1,
            globalArgs: [],
            additionalArgs: [],
            stopAfterLaunchDelay: null,
            cts.Token);

        await execution.WaitForExitCalled.Task.DefaultTimeout();
        await cts.CancelAsync().DefaultTimeout();
        var result = await launchTask.DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(1, execution.WaitForExitCallCount);
        Assert.Equal(0, execution.WaitForExitWithCancelableTokenCount);
    }

    [Fact]
    public void DetachedChildEnvironmentFilter_PreservesDebugSessionVariables()
    {
        Assert.True(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.ExtensionEndpoint));
        Assert.True(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.ExtensionDebugSessionId));

        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DebugSessionInfo));
        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DebugSessionRunMode));
        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DebugSessionPort));
        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DebugSessionToken));
        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DebugSessionServerCertificate));
        Assert.False(AppHostLauncher.IsExtensionEnvironmentVariable(KnownConfigNames.DcpInstanceIdPrefix));
    }

    [Fact]
    public void DetachedChildEnvironment_IncludesProfilingTelemetryContext()
    {
        using var source = new ActivitySource("test-detached-child-environment");
        using var listener = ActivityListenerHelper.Create(source);
        using var activity = source.StartActivity("parent");
        Assert.NotNull(activity);
        activity.SetBaggage(ProfilingTelemetry.Baggage.SessionId, "session-1");
        activity.TraceStateString = "state-1";

        var environment = AppHostLauncher.CreateDetachedChildEnvironment(activity, appHostSelectionOrigin: null);

        Assert.Equal("true", environment[KnownConfigNames.CliRunDetached]);
        Assert.Equal("true", environment[ProfilingTelemetry.EnvironmentVariables.Enabled]);
        Assert.Equal("session-1", environment[ProfilingTelemetry.EnvironmentVariables.SessionId]);
        Assert.Equal("session-1", environment[KnownConfigNames.Legacy.StartupOperationId]);
        Assert.Equal(activity.Id, environment[ProfilingTelemetry.EnvironmentVariables.TraceParent]);
        Assert.Equal("state-1", environment[ProfilingTelemetry.EnvironmentVariables.TraceState]);
    }

    [Fact]
    public void DetachedChildEnvironment_ForwardsAppHostSelectionOriginToChildCli()
    {
        // The detached child re-resolves the AppHost, so it needs the same selection origin to avoid
        // clobbering the workspace default in aspire.config.json.
        var environment = AppHostLauncher.CreateDetachedChildEnvironment(null, appHostSelectionOrigin: "explicit-launch-configuration");

        Assert.Equal("explicit-launch-configuration", environment[KnownConfigNames.CliAppHostSelectionOrigin]);
    }

    [Fact]
    public void DetachedChildEnvironment_OmitsAppHostSelectionOriginWhenNoOriginWasRecorded()
    {
        var environment = AppHostLauncher.CreateDetachedChildEnvironment(null, appHostSelectionOrigin: null);

        Assert.False(environment.ContainsKey(KnownConfigNames.CliAppHostSelectionOrigin));
    }

    [Fact]
    public void DetachedChildEnvironment_DoesNotIncludeStartupStatusFile()
    {
        var environment = AppHostLauncher.CreateDetachedChildEnvironment(null, appHostSelectionOrigin: null);

        Assert.False(environment.ContainsKey("ASPIRE_CLI_START_READY_FILE"));
    }

    [Fact]
    public void DetachedChildEnvironment_StampsLauncherIdentityForLivenessMonitor()
    {
        // The detached child's LauncherLivenessMonitor watches this launcher identity (PID + start time)
        // to tear the AppHost down if the foreground launcher dies before readiness. Without it the child
        // cannot detect a dead launcher and the AppHost + dashboard leak as orphaned processes.
        var environment = AppHostLauncher.CreateDetachedChildEnvironment(null, appHostSelectionOrigin: null);

        Assert.Equal("true", environment[KnownConfigNames.CliRunDetached]);
        Assert.Equal(
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            environment[KnownConfigNames.CliLauncherProcessId]);
        Assert.NotNull(ProcessStartTimeHelper.TryParseStartTimeUnixSeconds(environment[KnownConfigNames.CliLauncherProcessStarted]));
    }

    [Fact]
    public void DetachedChildEnvironment_IncludesProfilingTelemetryContextFromActiveProfilingSpan()
    {
        using var profilingTelemetry = new ProfilingTelemetry(CreateConfiguration(
            (ProfilingTelemetry.EnvironmentVariables.Enabled, "true")));
        using var listener = ActivityListenerHelper.Create(profilingTelemetry.ActivitySource);

        using var activity = profilingTelemetry.StartDetachedSpawnChild("aspire", ["run"], childCommand: "run");
        Assert.True(activity.IsRunning);

        var environment = AppHostLauncher.CreateDetachedChildEnvironment(Activity.Current, appHostSelectionOrigin: null);

        Assert.Equal("true", environment[KnownConfigNames.CliRunDetached]);
        Assert.Equal("true", environment[ProfilingTelemetry.EnvironmentVariables.Enabled]);
        var sessionId = environment[ProfilingTelemetry.EnvironmentVariables.SessionId];
        Assert.False(string.IsNullOrWhiteSpace(sessionId));
        Assert.Equal(sessionId, environment[KnownConfigNames.Legacy.StartupOperationId]);
        Assert.Equal(Activity.Current?.Id, environment[ProfilingTelemetry.EnvironmentVariables.TraceParent]);
    }

    [Fact]
    public void DetachedChildEnvironment_DoesNotEnableProfilingForNonProfilingActivity()
    {
        using var source = new ActivitySource("test-detached-child-environment");
        using var listener = ActivityListenerHelper.Create(source);
        using var activity = source.StartActivity("parent");
        Assert.NotNull(activity);

        var environment = AppHostLauncher.CreateDetachedChildEnvironment(activity, appHostSelectionOrigin: null);

        Assert.Equal("true", environment[KnownConfigNames.CliRunDetached]);
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.Enabled));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.SessionId));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.TraceParent));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.TraceState));
    }

    [Fact]
    public void DetachedChildEnvironment_AllowsMissingProfilingTelemetryContext()
    {
        var environment = AppHostLauncher.CreateDetachedChildEnvironment(null, appHostSelectionOrigin: null);

        Assert.Equal("true", environment[KnownConfigNames.CliRunDetached]);
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.Enabled));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.SessionId));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.TraceParent));
        Assert.False(environment.ContainsKey(ProfilingTelemetry.EnvironmentVariables.TraceState));
    }

    [Fact]
    public async Task ReadChildLogTail_ReturnsBoundedRelevantNonEmptyTail()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childLogFile = Path.Combine(workspace.WorkspaceRoot.FullName, "child.log");
        await File.WriteAllLinesAsync(childLogFile, [
            "[2026-05-15 17:07:24.674] [DBUG] [Features] Feature updateNotificationsEnabled = True (default: True)",
            "[2026-05-15 17:07:25.069] [INFO] [Stdout] :gear: Preparing Aspire server...",
            "[2026-05-15 17:07:27.381] [INFO] [Stdout] Connecting to AppHost...",
            "[2026-05-15 17:07:28.618] [DBUG] [GuestAppHostProject] Executing: /opt/homebrew/bin/npm install",
            "[2026-05-15 17:07:29.512] [INFO] [AppHost] up to date, audited 116 packages in 619ms",
            "[2026-05-15 17:07:29.520] [DBUG] [GuestAppHostProject] Executing: /opt/homebrew/bin/npx --no-install tsc --noEmit -p tsconfig.apphost.json",
            "[2026-05-15 17:07:30.501] [INFO] [AppHost] apphost.ts(5,22): error TS1109: Expression expected.",
            "[2026-05-15 17:07:30.521] [FAIL] [GuestAppHostProject] TypeScript (Node.js) apphost exited with code 2",
            "[2026-05-15 17:07:30.522] [FAIL] [GuestAppHostProject] AppHost server process has exited. Unable to connect to backchannel at /tmp/cli.sock",
            "[2026-05-15 17:07:30.528] [FAIL] [AspireCliTelemetry] An unexpected error occurred: The TypeScript (Node.js) apphost failed.",
            "System.InvalidOperationException: The TypeScript (Node.js) apphost failed.",
            "[2026-05-15 17:07:30.534] [INFO] [Stdout] An unexpected error occurred: The TypeScript (Node.js) apphost failed.",
            "[2026-05-15 17:07:30.540] [INFO] [Stdout] See logs at /tmp/child.log"
        ]).DefaultTimeout();

        var lines = AppHostLauncher.ReadChildLogTail(childLogFile, maxLines: 5);

        Assert.Equal([
            "apphost.ts(5,22): error TS1109: Expression expected."
        ], lines);
    }

    [Fact]
    public async Task ReadChildLogTail_IncludesBuildOutput()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childLogFile = Path.Combine(workspace.WorkspaceRoot.FullName, "child.log");
        await File.WriteAllLinesAsync(childLogFile, [
            "[2026-05-16 19:07:51.709] [INFO] [Build]   Determining projects to restore...",
            "[2026-05-16 19:07:51.743] [INFO] [Build]   All projects are up-to-date for restore.",
            "[2026-05-16 19:07:52.383] [INFO] [Build] /work/BrokenAppHost/Program.cs(3,41): error CS1002: ; expected [/work/BrokenAppHost/BrokenAppHost.csproj]",
            "[2026-05-16 19:07:52.392] [INFO] [Build] Build FAILED.",
            "[2026-05-16 19:07:52.392] [INFO] [Build]     1 Error(s)"
        ]).DefaultTimeout();

        var lines = AppHostLauncher.ReadChildLogTail(childLogFile, maxLines: 4);

        Assert.Equal([
            "  All projects are up-to-date for restore.",
            "/work/BrokenAppHost/Program.cs(3,41): error CS1002: ; expected [/work/BrokenAppHost/BrokenAppHost.csproj]",
            "Build FAILED.",
            "    1 Error(s)"
        ], lines);
    }

    [Fact]
    public async Task ReadChildLogReplayTail_ReturnsRicherBoundedRelevantTail()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childLogFile = Path.Combine(workspace.WorkspaceRoot.FullName, "child.log");
        await File.WriteAllLinesAsync(childLogFile, [
            "[2026-05-15 17:07:24.674] [DBUG] [Features] Feature updateNotificationsEnabled = True (default: True)",
            "[2026-05-15 17:07:25.069] [INFO] [Stdout] :gear: Preparing Aspire server...",
            "[2026-05-15 17:07:27.381] [INFO] [Stdout] Connecting to AppHost...",
            "[2026-05-15 17:07:28.618] [DBUG] [GuestAppHostProject] Executing: /opt/homebrew/bin/npm install",
            "[2026-05-15 17:07:29.512] [INFO] [AppHost] up to date, audited 116 packages in 619ms",
            "[2026-05-15 17:07:29.520] [DBUG] [GuestAppHostProject] Executing: /opt/homebrew/bin/npx --no-install tsc --noEmit -p tsconfig.apphost.json",
            "[2026-05-15 17:07:30.501] [INFO] [AppHost] apphost.ts(5,22): error TS1109: Expression expected.",
            "[2026-05-15 17:07:30.521] [FAIL] [GuestAppHostProject] TypeScript (Node.js) apphost exited with code 2",
            "[2026-05-15 17:07:30.522] [FAIL] [GuestAppHostProject] AppHost server process has exited. Unable to connect to backchannel at /tmp/cli.sock",
            "[2026-05-15 17:07:30.528] [FAIL] [AspireCliTelemetry] An unexpected error occurred: The TypeScript (Node.js) apphost failed.",
            "System.InvalidOperationException: The TypeScript (Node.js) apphost failed.",
            "[2026-05-15 17:07:30.534] [INFO] [Stdout] An unexpected error occurred: The TypeScript (Node.js) apphost failed.",
            "[2026-05-15 17:07:30.540] [INFO] [Stdout] See logs at /tmp/child.log"
        ]).DefaultTimeout();

        var entries = AppHostLauncher.ReadChildLogReplayTail(childLogFile, maxLines: 6);

        Assert.Collection(entries,
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Debug, entry.Level);
                Assert.Equal(CliLogFormat.Categories.GuestAppHostProject, entry.Category);
                Assert.Equal("Executing: /opt/homebrew/bin/npm install", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Information, entry.Level);
                Assert.Equal(CliLogFormat.Categories.AppHost, entry.Category);
                Assert.Equal("up to date, audited 116 packages in 619ms", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Debug, entry.Level);
                Assert.Equal(CliLogFormat.Categories.GuestAppHostProject, entry.Category);
                Assert.Equal("Executing: /opt/homebrew/bin/npx --no-install tsc --noEmit -p tsconfig.apphost.json", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Information, entry.Level);
                Assert.Equal(CliLogFormat.Categories.AppHost, entry.Category);
                Assert.Equal("apphost.ts(5,22): error TS1109: Expression expected.", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Error, entry.Level);
                Assert.Equal(CliLogFormat.Categories.GuestAppHostProject, entry.Category);
                Assert.Equal("TypeScript (Node.js) apphost exited with code 2", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Error, entry.Level);
                Assert.Equal(CliLogFormat.Categories.GuestAppHostProject, entry.Category);
                Assert.Equal("AppHost server process has exited. Unable to connect to backchannel at /tmp/cli.sock", entry.Message);
            });
    }

    [Fact]
    public async Task ReadChildLogReplayTail_IncludesBuildOutput()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childLogFile = Path.Combine(workspace.WorkspaceRoot.FullName, "child.log");
        await File.WriteAllLinesAsync(childLogFile, [
            "[2026-05-16 19:07:51.709] [INFO] [Build]   Determining projects to restore...",
            "[2026-05-16 19:07:52.383] [INFO] [Build] /work/BrokenAppHost/Program.cs(3,41): error CS1002: ; expected [/work/BrokenAppHost/BrokenAppHost.csproj]",
            "[2026-05-16 19:07:52.392] [INFO] [Build] Build FAILED."
        ]).DefaultTimeout();

        var entries = AppHostLauncher.ReadChildLogReplayTail(childLogFile, maxLines: 3);

        Assert.Collection(entries,
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Information, entry.Level);
                Assert.Equal(CliLogFormat.Categories.Build, entry.Category);
                Assert.Equal("  Determining projects to restore...", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Information, entry.Level);
                Assert.Equal(CliLogFormat.Categories.Build, entry.Category);
                Assert.Equal("/work/BrokenAppHost/Program.cs(3,41): error CS1002: ; expected [/work/BrokenAppHost/BrokenAppHost.csproj]", entry.Message);
            },
            entry =>
            {
                Assert.Equal(CliLogFormat.FileLevelTokens.Information, entry.Level);
                Assert.Equal(CliLogFormat.Categories.Build, entry.Category);
                Assert.Equal("Build FAILED.", entry.Message);
            });
    }

    private static IConfiguration CreateConfiguration(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(value => new KeyValuePair<string, string?>(value.Key, value.Value)))
            .Build();
    }

    private sealed class AppHostLauncherHarness : IDisposable
    {
        private readonly TemporaryWorkspace _workspace;
        private readonly DirectoryInfo _homeDirectory;
        private readonly FileLoggerProvider _fileLoggerProvider;
        private readonly PrivateTemporaryStorage _temporaryStorage;

        private AppHostLauncherHarness(
            TemporaryWorkspace workspace,
            DirectoryInfo homeDirectory,
            FileLoggerProvider fileLoggerProvider,
            PrivateTemporaryStorage temporaryStorage,
            AppHostLauncher launcher,
            FileInfo appHostFile,
            FileInfo locatedAppHostFile,
            TestInteractionService interactionService,
            TestAuxiliaryBackchannelMonitor monitor,
            TestDetachedProcessFactory processFactory)
        {
            _workspace = workspace;
            _homeDirectory = homeDirectory;
            _fileLoggerProvider = fileLoggerProvider;
            _temporaryStorage = temporaryStorage;
            Launcher = launcher;
            AppHostFile = appHostFile;
            LocatedAppHostFile = locatedAppHostFile;
            InteractionService = interactionService;
            Monitor = monitor;
            ProcessFactory = processFactory;
        }

        public AppHostLauncher Launcher { get; }

        /// <summary>
        /// Gets the AppHost file as it exists on disk after symlink resolution.
        /// </summary>
        public FileInfo AppHostFile { get; }

        /// <summary>
        /// Gets the spelling of the AppHost file that project location hands to the launcher. This
        /// differs from <see cref="AppHostFile"/> only for the symlinked harness variant.
        /// </summary>
        public FileInfo LocatedAppHostFile { get; }

        public TestInteractionService InteractionService { get; }

        public TestAuxiliaryBackchannelMonitor Monitor { get; }

        public TestDetachedProcessFactory ProcessFactory { get; }

        public string TemporaryStoragePath => _temporaryStorage.GetTempPath();

        public static AppHostLauncherHarness Create(ITestOutputHelper outputHelper) =>
            Create(outputHelper, appHostSelectionOrigin: null, selectionWasPrompted: false, TimeProvider.System);

        public static AppHostLauncherHarness Create(ITestOutputHelper outputHelper, TimeProvider timeProvider) =>
            Create(outputHelper, appHostSelectionOrigin: null, selectionWasPrompted: false, timeProvider);

        public static AppHostLauncherHarness Create(
            ITestOutputHelper outputHelper,
            TimeProvider timeProvider,
            IAppHostStopper processShutdownService) =>
            Create(outputHelper, appHostSelectionOrigin: null, selectionWasPrompted: false, timeProvider, processShutdownService, locateThroughSymlink: false);

        public static AppHostLauncherHarness Create(ITestOutputHelper outputHelper, string? appHostSelectionOrigin)
        {
            return Create(outputHelper, appHostSelectionOrigin, selectionWasPrompted: false, TimeProvider.System);
        }

        /// <summary>
        /// Creates a harness where project location resolves the AppHost through a directory symlink
        /// while the running AppHost reports its real path, which is how the launcher sees an AppHost
        /// started from a symlinked checkout.
        /// </summary>
        public static AppHostLauncherHarness CreateWithSymlinkedAppHostPath(ITestOutputHelper outputHelper) =>
            Create(outputHelper, appHostSelectionOrigin: null, selectionWasPrompted: false, locateThroughSymlink: true);

        public static AppHostLauncherHarness Create(
            ITestOutputHelper outputHelper,
            string? appHostSelectionOrigin,
            bool selectionWasPrompted) =>
            Create(outputHelper, appHostSelectionOrigin, selectionWasPrompted, locateThroughSymlink: false);

        private static AppHostLauncherHarness Create(
            ITestOutputHelper outputHelper,
            string? appHostSelectionOrigin,
            bool selectionWasPrompted,
            bool locateThroughSymlink)
        {
            return Create(outputHelper, appHostSelectionOrigin, selectionWasPrompted, TimeProvider.System, processShutdownService: null, locateThroughSymlink);
        }

        private static AppHostLauncherHarness Create(
            ITestOutputHelper outputHelper,
            string? appHostSelectionOrigin,
            bool selectionWasPrompted,
            TimeProvider timeProvider)
        {
            return Create(outputHelper, appHostSelectionOrigin, selectionWasPrompted, timeProvider, processShutdownService: null, locateThroughSymlink: false);
        }

        private static AppHostLauncherHarness Create(
            ITestOutputHelper outputHelper,
            string? appHostSelectionOrigin,
            bool selectionWasPrompted,
            TimeProvider timeProvider,
            IAppHostStopper? processShutdownService,
            bool locateThroughSymlink)
        {
            var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
            var homeDirectory = workspace.WorkspaceRoot.CreateSubdirectory("home");
            var hivesDirectory = workspace.WorkspaceRoot.CreateSubdirectory("hives");
            var cacheDirectory = workspace.WorkspaceRoot.CreateSubdirectory("cache");
            var sdkDirectory = workspace.WorkspaceRoot.CreateSubdirectory("sdks");
            var logsDirectory = workspace.WorkspaceRoot.CreateSubdirectory("logs");
            var appHostDirectory = locateThroughSymlink
                ? workspace.WorkspaceRoot.CreateSubdirectory("real")
                : workspace.WorkspaceRoot;
            var appHostFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"));
            File.WriteAllText(appHostFile.FullName, "<Project />");

            var locatedAppHostFile = appHostFile;
            if (locateThroughSymlink)
            {
                var linkPath = Path.Combine(workspace.WorkspaceRoot.FullName, "link");
                Directory.CreateSymbolicLink(linkPath, appHostDirectory.FullName);
                locatedAppHostFile = new FileInfo(Path.Combine(linkPath, "AppHost.csproj"));
            }

            var executionContext = new CliExecutionContext(
                workspace.WorkspaceRoot,
                hivesDirectory,
                cacheDirectory,
                sdkDirectory,
                logsDirectory,
                Path.Combine(logsDirectory.FullName, "parent.log"),
                identityChannel: "local",
                homeDirectory: homeDirectory);
            var interactionService = new TestInteractionService();
            var monitor = new TestAuxiliaryBackchannelMonitor();
            var processFactory = new TestDetachedProcessFactory();
            var fileLoggerProvider = new FileLoggerProvider(executionContext.LogFilePath, new TestStartupErrorWriter());
            processShutdownService ??= new ProcessTreeGracefulShutdownService(
                new FixedLayoutDiscovery(),
                new NullBundleService(),
                new LayoutProcessRunner(new TestChildProcessFactory()),
                executionContext, new TestEnvironment(),
                NullLogger<ProcessTreeGracefulShutdownService>.Instance,
                timeProvider);
            var projectLocator = new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                    Task.FromResult(new AppHostProjectSearchResult(locatedAppHostFile, [locatedAppHostFile])
                    {
                        WasExplicitDirectorySelectionPrompted = selectionWasPrompted
                    })
            };
            var projectFactory = new TestAppHostProjectFactory();
            var configuration = CreateConfiguration((KnownConfigNames.CliAppHostSelectionOrigin, appHostSelectionOrigin));
            var temporaryStorage = new PrivateTemporaryStorage(homeDirectory.FullName, configuration);
            var launcher = new AppHostLauncher(
                projectLocator,
                projectFactory,
                executionContext,
                interactionService,
                monitor,
                TestHelpers.CreateInteractiveHostEnvironment(),
                TestTelemetryHelper.CreateInitializedTelemetry(),
                new ProfilingTelemetry(new ConfigurationBuilder().Build()),
                fileLoggerProvider,
                processShutdownService,
                processFactory,
                temporaryStorage,
                configuration,
                NullLogger<AppHostLauncher>.Instance,
                timeProvider);

            return new AppHostLauncherHarness(
                workspace,
                homeDirectory,
                fileLoggerProvider,
                temporaryStorage,
                launcher,
                appHostFile,
                locatedAppHostFile,
                interactionService,
                monitor,
                processFactory);
        }

        public void AddConnection(TestAppHostAuxiliaryBackchannel connection)
        {
            var socketPath = CreateMatchingSocketFile(Environment.ProcessId);
            connection.AppHostInfo ??= new AppHostInformation
            {
                AppHostPath = AppHostFile.FullName,
                ProcessId = Environment.ProcessId,
                StartedAt = DateTimeOffset.UtcNow
            };

            Monitor.AddConnection(socketPath, connection);
        }

        public void SetLinkedWorktree()
        {
            TestGitWorktree.WriteLinkedWorktreeMetadata(
                _workspace.WorkspaceRoot.FullName,
                Path.Combine(_workspace.WorkspaceRoot.FullName, "common", ".git"));
        }

        public string CreateMatchingSocketFile(int pid)
        {
            var backchannelsDir = Path.Combine(_homeDirectory.FullName, ".aspire", "cli", "bch");
            Directory.CreateDirectory(backchannelsDir);

            var resolvedAppHostPath = PathNormalizer.ResolveToFilesystemPath(AppHostFile.FullName);
            var prefix = BackchannelConstants.ComputeSocketPrefix(resolvedAppHostPath, _homeDirectory.FullName);
            var appHostId = Path.GetFileName(prefix);
            var socketPath = Path.Combine(
                backchannelsDir,
                $"{appHostId}a1b2C3d4.{pid.ToString(CultureInfo.InvariantCulture)}");
            File.WriteAllText(socketPath, "");
            return socketPath;
        }

        public void Dispose()
        {
            ProcessFactory.Dispose();
            _fileLoggerProvider.Dispose();
            _temporaryStorage.Dispose();
            _workspace.Dispose();
        }
    }

    private sealed class TestDetachedProcessFactory : IChildProcessFactory, IDisposable
    {
        public enum ChildProcessMode
        {
            StayAlive,
            ExitWithFailure
        }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChildProcessMode Mode { get; set; } = ChildProcessMode.StayAlive;

        public IReadOnlyList<string> ChildLogLines { get; set; } = [];

        public Process? StartedProcess { get; private set; }

        private TestDetachedProcessExecution? CreatedExecution { get; set; }

        public IReadOnlyList<string>? CreatedArguments => CreatedExecution?.Arguments;

        public int CreatedExecutionDisposeCount => CreatedExecution?.DisposeCount ?? 0;

        public IReadOnlyDictionary<string, string?> CreatedEnvironmentVariables =>
            CreatedExecution?.EnvironmentVariables ?? throw new InvalidOperationException("Expected a detached process execution.");

        public Func<string, IReadOnlyList<string>, string, Func<string, bool>?, IReadOnlyDictionary<string, string>?, CancellationToken, Task<IChildProcess>>? StartHandler { get; set; }

        public void StopStartedProcess()
        {
            if (StartedProcess is { HasExited: false })
            {
                StartedProcess.Kill(entireProcessTree: true);
                StartedProcess.WaitForExit(TimeSpan.FromSeconds(10));
            }
        }

        public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
        {
            var environment = options.EnvironmentVariables is { } environmentVariables
                ? new Dictionary<string, string>(environmentVariables)
                : startInfo.Environment
                    .Where(static kvp => kvp.Value is not null)
                    .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value!);
            var workingDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? Directory.GetCurrentDirectory() : startInfo.WorkingDirectory;

            CreatedExecution = new TestDetachedProcessExecution(this, startInfo.FileName, startInfo.ArgumentList.ToArray(), workingDirectory, environment, options);
            return CreatedExecution;
        }

        private Task<IChildProcess> StartCoreAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            ChildProcessOptions options,
            IReadOnlyDictionary<string, string>? additionalEnvironmentVariables,
            CancellationToken cancellationToken)
        {
            if (StartHandler is not null)
            {
                return StartHandler(fileName, arguments, workingDirectory, options.EnvironmentVariableFilter, additionalEnvironmentVariables, cancellationToken);
            }

            _ = fileName;
            _ = options;
            _ = additionalEnvironmentVariables;
            _ = cancellationToken;

            var childLogFile = GetChildLogFile(arguments);
            if (ChildLogLines.Count > 0)
            {
                File.WriteAllLines(childLogFile, ChildLogLines);
            }

            StartedProcess = Process.Start(CreateProcessStartInfo(workingDirectory)) ?? throw new InvalidOperationException("Failed to start test child process.");
            Started.SetResult();
            return Task.FromResult<IChildProcess>(new MonitoredProcessExecutionAdapter(StartedProcess));
        }

        public void Dispose()
        {
            StopStartedProcess();

            StartedProcess?.Dispose();
        }

        private ProcessStartInfo CreateProcessStartInfo(string workingDirectory)
        {
            var (fileName, arguments) = OperatingSystem.IsWindows()
                ? CreateWindowsProcessCommand()
                : CreateUnixProcessCommand();

            return new ProcessStartInfo(fileName)
            {
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
        }

        private (string FileName, string Arguments) CreateWindowsProcessCommand()
            => Mode switch
            {
                ChildProcessMode.StayAlive => ("cmd.exe", "/c ping -n 60 127.0.0.1 >NUL"),
                ChildProcessMode.ExitWithFailure => ("cmd.exe", "/c ping -n 1 127.0.0.1 >NUL & exit /b 6"),
                _ => throw new InvalidOperationException($"Unexpected child process mode: {Mode}")
            };

        private (string FileName, string Arguments) CreateUnixProcessCommand()
            => Mode switch
            {
                ChildProcessMode.StayAlive => ("/bin/sh", "-c \"sleep 60\""),
                ChildProcessMode.ExitWithFailure => ("/bin/sh", "-c \"sleep 0.1; exit 6\""),
                _ => throw new InvalidOperationException($"Unexpected child process mode: {Mode}")
            };

        private static string GetChildLogFile(IReadOnlyList<string> arguments)
        {
            var logFileIndex = -1;
            for (var i = 0; i < arguments.Count; i++)
            {
                if (arguments[i] == "--log-file")
                {
                    logFileIndex = i;
                    break;
                }
            }

            if (logFileIndex < 0 || logFileIndex + 1 >= arguments.Count)
            {
                throw new InvalidOperationException("Expected child arguments to include --log-file.");
            }

            return arguments[logFileIndex + 1];
        }

        private sealed class TestDetachedProcessExecution(
            TestDetachedProcessFactory launcher,
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environment,
            ChildProcessOptions options) : IChildProcess
        {
            private IChildProcess? _inner;

            public string FileName => fileName;

            public IReadOnlyList<string> Arguments => arguments;

            public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; } =
                environment?.ToDictionary(static kvp => kvp.Key, static kvp => (string?)kvp.Value)
                ?? new Dictionary<string, string?>();

            public int ProcessId => Inner.ProcessId;

            public DateTimeOffset? StartTime => Inner.StartTime;

            public bool HasExited => Inner.HasExited;

            public int ExitCode => Inner.ExitCode;

            public int DisposeCount { get; private set; }

            private IChildProcess Inner =>
                _inner ?? throw new InvalidOperationException("Test detached process has not been started.");

            public async Task<bool> StartAsync(CancellationToken cancellationToken)
            {
                _inner = await launcher.StartCoreAsync(fileName, arguments, workingDirectory, options, environment, cancellationToken).ConfigureAwait(false);
                return true;
            }

            public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Inner.WaitForExitAsync(cancellationToken);

            public void Kill(bool entireProcessTree) => Inner.Kill(entireProcessTree);

            public ValueTask DisposeAsync()
            {
                DisposeCount++;
                return _inner?.DisposeAsync() ?? ValueTask.CompletedTask;
            }
        }
    }

    private sealed class MonitoredProcessExecutionAdapter(Process process, Process? exitMonitorProcess = null, DateTimeOffset? startTime = null, bool useSuppliedStartTime = false) : IChildProcess
    {
        public string FileName => string.Empty;

        public IReadOnlyList<string> Arguments => [];

        public IReadOnlyDictionary<string, string?> EnvironmentVariables => new Dictionary<string, string?>();

        public int ProcessId { get; } = process.Id;

        public DateTimeOffset? StartTime { get; } = useSuppliedStartTime ? startTime : startTime ?? GetStartTime(process);

        public bool HasExited => exitMonitorProcess?.HasExited ?? process.HasExited;

        public int ExitCode
        {
            get
            {
                if (exitMonitorProcess is { HasExited: true } monitorProcess)
                {
                    return monitorProcess.ExitCode;
                }

                return process.ExitCode;
            }
        }

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            if (exitMonitorProcess is not null)
            {
                await exitMonitorProcess.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }

            return ExitCode;
        }

        public void Kill(bool entireProcessTree) => process.Kill(entireProcessTree);

        public ValueTask DisposeAsync()
        {
            process.Dispose();
            exitMonitorProcess?.Dispose();
            return ValueTask.CompletedTask;
        }

        private static DateTimeOffset? GetStartTime(Process process)
        {
            try
            {
                return ProcessStartTimeHelper.TryGetProcessStartTime(process.Id) ?? new DateTimeOffset(process.StartTime);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }

    private sealed class NonExitingProcessExecution : IChildProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waitForExitCallCount;
        private int _waitForExitWithCancelableTokenCount;

        public string FileName => string.Empty;

        public IReadOnlyList<string> Arguments => [];

        public IReadOnlyDictionary<string, string?> EnvironmentVariables => new Dictionary<string, string?>();

        public int ProcessId => int.MaxValue - 12345;

        public DateTimeOffset? StartTime { get; init; }

        public bool HasExited => false;

        public int ExitCode => 0;

        public int WaitForExitCallCount => Volatile.Read(ref _waitForExitCallCount);

        public int WaitForExitWithCancelableTokenCount => Volatile.Read(ref _waitForExitWithCancelableTokenCount);

        public TaskCompletionSource WaitForExitCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _waitForExitCallCount);
            WaitForExitCalled.TrySetResult();
            if (cancellationToken.CanBeCanceled)
            {
                Interlocked.Increment(ref _waitForExitWithCancelableTokenCount);
            }

            return _exit.Task;
        }

        public void Kill(bool entireProcessTree)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedLayoutDiscovery : ILayoutDiscovery
    {
        public LayoutConfiguration? DiscoverLayout(string? projectDirectory = null) => null;

        public string? GetComponentPath(LayoutComponent component, string? projectDirectory = null) => null;

        public bool IsBundleModeAvailable(string? projectDirectory = null) => false;
    }

    [Fact]
    public void IsLaunchedByChildCli_StableStartTimeMatches_ReturnsTrue()
    {
        var childPid = Environment.ProcessId;
        var childStableStartedAt = ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(childPid);
        Assert.NotNull(childStableStartedAt);

        var candidate = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = "/tmp/AppHost.csproj",
                ProcessId = 4242,
                CliProcessId = childPid,
                CliStableStartedAt = DateTimeOffset.FromUnixTimeMilliseconds(childStableStartedAt.Value),
            },
        };

        Assert.True(AppHostLauncher.IsLaunchedByChildCli(candidate, childPid, childStableStartedAt));
    }

    [Fact]
    public void IsLaunchedByChildCli_StableStartTimeMismatch_ReturnsFalse()
    {
        // An AppHost outlives the CLI that launched it and keeps reporting that CLI's PID. Once the OS
        // recycles the PID onto our freshly launched child, the PID alone matches a completely unrelated
        // orphan, so the launcher would adopt it and report its dashboard URLs.
        var childPid = Environment.ProcessId;
        var childStableStartedAt = ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(childPid);
        Assert.NotNull(childStableStartedAt);

        var candidate = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = "/tmp/OtherAppHost.csproj",
                ProcessId = 4242,
                CliProcessId = childPid,
                CliStableStartedAt = DateTimeOffset.FromUnixTimeMilliseconds(childStableStartedAt.Value - 60_000),
            },
        };

        Assert.False(AppHostLauncher.IsLaunchedByChildCli(candidate, childPid, childStableStartedAt));
    }

    [Fact]
    public void IsLaunchedByChildCli_OlderAppHostWithoutStableStartTime_ReturnsTrue()
    {
        // AppHosts launched by older CLIs never report CliStableStartedAt. Falling back to the PID-only
        // match keeps them discoverable rather than making every pre-upgrade AppHost unreachable.
        var childPid = Environment.ProcessId;

        var candidate = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = "/tmp/AppHost.csproj",
                ProcessId = 4242,
                CliProcessId = childPid,
                CliStableStartedAt = null,
            },
        };

        Assert.True(AppHostLauncher.IsLaunchedByChildCli(candidate, childPid, ProcessStartTimeHelper.TryGetProcessStartTimeUnixMilliseconds(childPid)));
    }

    [Fact]
    public void IsLaunchedByChildCli_DifferentCliProcessId_ReturnsFalse()
    {
        var candidate = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = "/tmp/AppHost.csproj",
                ProcessId = 4242,
                CliProcessId = Environment.ProcessId + 1,
            },
        };

        Assert.False(AppHostLauncher.IsLaunchedByChildCli(candidate, Environment.ProcessId, childStableStartedAt: null));
    }

    [Fact]
    public void IsUnattributedAppHostAtPath_MatchingPathWithoutCliProcessId_ReturnsTrue()
    {
        // The fallback exists for AppHosts too old to report which CLI launched them. Narrowing it
        // must not make that population unlaunchable.
        var candidate = CreateCandidate("/tmp/AppHost.csproj", cliProcessId: null, stableStartedAt: null);

        Assert.True(AppHostLauncher.IsUnattributedAppHostAtPath(
            candidate,
            PathNormalizer.ResolveToFilesystemPath("/tmp/AppHost.csproj"),
            childProcessId: 4242,
            childStableStartedAt: null));
    }

    [Fact]
    public void IsUnattributedAppHostAtPath_DifferentCliProcessId_ReturnsFalse()
    {
        // StopExistingInstancesAsync only finds sockets keyed on a spelling derived from the caller's
        // path, so a previously launched AppHost at this path can still be running. It is already
        // listening while the AppHost we just spawned is still starting, so it would win this match and
        // the launcher would report its dashboard while leaving the new AppHost running unattended.
        var candidate = CreateCandidate("/tmp/AppHost.csproj", cliProcessId: 4243, stableStartedAt: null);

        Assert.False(AppHostLauncher.IsUnattributedAppHostAtPath(
            candidate,
            PathNormalizer.ResolveToFilesystemPath("/tmp/AppHost.csproj"),
            childProcessId: 4242,
            childStableStartedAt: null));
    }

    [Fact]
    public void IsUnattributedAppHostAtPath_StartedBeforeChild_ReturnsFalse()
    {
        // Same stale-instance scenario, but for an AppHost old enough that it never reports a launching
        // CLI. It cannot be ours because it was already running before our child existed.
        var childStableStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var candidate = CreateCandidate(
            "/tmp/AppHost.csproj",
            cliProcessId: null,
            stableStartedAt: DateTimeOffset.FromUnixTimeMilliseconds(childStableStartedAt - 60_000));

        Assert.False(AppHostLauncher.IsUnattributedAppHostAtPath(
            candidate,
            PathNormalizer.ResolveToFilesystemPath("/tmp/AppHost.csproj"),
            childProcessId: 4242,
            childStableStartedAt: childStableStartedAt));
    }

    [Fact]
    public void IsUnattributedAppHostAtPath_StartedAfterChild_ReturnsTrue()
    {
        // The AppHost our child launches necessarily starts after it, so the ordering check must not
        // reject the instance we are actually waiting for.
        var childStableStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var candidate = CreateCandidate(
            "/tmp/AppHost.csproj",
            cliProcessId: null,
            stableStartedAt: DateTimeOffset.FromUnixTimeMilliseconds(childStableStartedAt + 500));

        Assert.True(AppHostLauncher.IsUnattributedAppHostAtPath(
            candidate,
            PathNormalizer.ResolveToFilesystemPath("/tmp/AppHost.csproj"),
            childProcessId: 4242,
            childStableStartedAt: childStableStartedAt));
    }

    [Fact]
    public void IsUnattributedAppHostAtPath_DifferentPath_ReturnsFalse()
    {
        var candidate = CreateCandidate("/tmp/OtherAppHost.csproj", cliProcessId: null, stableStartedAt: null);

        Assert.False(AppHostLauncher.IsUnattributedAppHostAtPath(
            candidate,
            PathNormalizer.ResolveToFilesystemPath("/tmp/AppHost.csproj"),
            childProcessId: 4242,
            childStableStartedAt: null));
    }

    private static TestAppHostAuxiliaryBackchannel CreateCandidate(string appHostPath, int? cliProcessId, DateTimeOffset? stableStartedAt)
        => new()
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = 4444,
                CliProcessId = cliProcessId,
                StableStartedAt = stableStartedAt,
            },
        };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
