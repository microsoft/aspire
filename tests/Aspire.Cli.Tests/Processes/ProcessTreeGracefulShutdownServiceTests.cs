// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Layout;
using Aspire.Cli.Processes;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Processes;

public class ProcessTreeGracefulShutdownServiceTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAppHostByConnectionAsync_DoesNotStopLauncher(bool rpcResult)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The shell process is Unix-specific.");
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childProcessFactory = new TestChildProcessFactory();
        var signaler = CreateService(workspace, workspace.WorkspaceRoot.FullName, childProcessFactory);
        using var cliProcess = StartTerminatingShellProcess();
        try
        {
            var requests = 0;
            var result = await signaler.StopAppHostByConnectionAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = int.MaxValue,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                _ =>
                {
                    requests++;
                    return Task.FromResult(rpcResult);
                },
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(rpcResult, result);
            Assert.Equal(1, requests);
            Assert.False(cliProcess.HasExited);
            Assert.Empty(childProcessFactory.CreatedExecutions);
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostByConnectionAsync_TimeoutDoesNotEscalate()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The shell processes are Unix-specific.");
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var childProcessFactory = new TestChildProcessFactory();
        var timeProvider = new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(20) };
        var signaler = CreateService(workspace, workspace.WorkspaceRoot.FullName, childProcessFactory, timeProvider: timeProvider);
        using var appHostProcess = StartTerminatingShellProcess();
        using var cliProcess = StartTerminatingShellProcess();
        try
        {
            var result = await signaler.StopAppHostByConnectionAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = appHostProcess.Id,
                    StartedAt = GetRuntimeProcessStartTime(appHostProcess),
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                _ => Task.FromResult(true),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(result);
            Assert.False(appHostProcess.HasExited);
            Assert.False(cliProcess.HasExited);
            Assert.Empty(childProcessFactory.CreatedExecutions);
        }
        finally
        {
            await StopProcessAsync(appHostProcess);
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task TryStopProcessTreeWithDcpAsync_UsesDcpStopProcessTreeArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        string[]? capturedArguments = null;
        DirectoryInfo? capturedWorkingDirectory = null;
        var childProcessFactory = new TestChildProcessFactory
        {
            AssertionCallback = (arguments, _, workingDirectory, _) =>
            {
                capturedArguments = arguments;
                capturedWorkingDirectory = workingDirectory;
            }
        };
        var startTime = ProcessStartTimeHelper.GetCurrentProcessStartTime();
        var signaler = CreateService(workspace, dcpDirectory.FullName, childProcessFactory);

        var result = await signaler.TryStopProcessTreeWithDcpAsync(Environment.ProcessId, startTime, includeStartTime: true, CancellationToken.None);

        Assert.True(result);
        Assert.Equal(1, childProcessFactory.AttemptCount);
        Assert.NotNull(capturedArguments);
        Assert.NotNull(capturedWorkingDirectory);
        Assert.Equal(workspace.WorkspaceRoot.FullName, capturedWorkingDirectory.FullName);
        Assert.Equal([
            "stop-process-tree",
            "--skip-descendants",
            "--pid",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            "--process-start-time",
            ProcessTreeGracefulShutdownService.FormatDcpProcessStartTime(startTime)
        ], capturedArguments);
    }

    [Fact]
    public async Task TryStopProcessTreeWithDcpAsync_OmitsStartTimeWhenRequested()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        string[]? capturedArguments = null;
        var childProcessFactory = new TestChildProcessFactory
        {
            AssertionCallback = (arguments, _, _, _) => capturedArguments = arguments
        };
        var signaler = CreateService(workspace, dcpDirectory.FullName, childProcessFactory);

        var result = await signaler.TryStopProcessTreeWithDcpAsync(
            Environment.ProcessId,
            ProcessStartTimeHelper.GetCurrentProcessStartTime(),
            includeStartTime: false,
            CancellationToken.None);

        Assert.True(result);
        Assert.NotNull(capturedArguments);
        Assert.DoesNotContain("--process-start-time", capturedArguments);
    }

    [Fact]
    public async Task TryStopProcessTreeWithDcpAsync_UsesLeasedBundleDcpPathWhenAvailable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var mutableDcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("bundle").CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(mutableDcpDirectory.FullName), string.Empty);

        var versionRoot = workspace.WorkspaceRoot.CreateSubdirectory("versions").CreateSubdirectory("active-version");
        var leasedDcpDirectory = versionRoot.CreateSubdirectory("dcp");
        var leasedDcpPath = BundleDiscovery.GetDcpExecutablePath(leasedDcpDirectory.FullName);
        File.WriteAllText(leasedDcpPath, string.Empty);

        var childProcessFactory = new TestChildProcessFactory();
        var bundleService = new TestBundleService(isBundle: true)
        {
            Layout = new LayoutConfiguration { LayoutPath = versionRoot.FullName }
        };
        var signaler = CreateService(workspace, mutableDcpDirectory.FullName, childProcessFactory, bundleService);

        var result = await signaler.TryStopProcessTreeWithDcpAsync(Environment.ProcessId, ProcessStartTimeHelper.GetCurrentProcessStartTime(), includeStartTime: false, CancellationToken.None);

        Assert.True(result);
        Assert.Equal(leasedDcpPath, childProcessFactory.LastFileName);
    }

    [Fact]
    public void CreateAppHostProcessTarget_PrefersStableStartedAt()
    {
        var runtimeStartedAt = DateTimeOffset.FromUnixTimeSeconds(1000);
        var stableStartedAt = DateTimeOffset.FromUnixTimeSeconds(2000);

        var target = ProcessTreeGracefulShutdownService.CreateAppHostProcessTarget(new AppHostInformation
        {
            AppHostPath = "apphost.cs",
            ProcessId = 1234,
            StartedAt = runtimeStartedAt,
            StableStartedAt = stableStartedAt
        });

        Assert.Equal(1234, target.Pid);
        Assert.Equal(stableStartedAt, target.StartTime);
        Assert.False(target.UseRuntimeStartTime);
    }

    [Fact]
    public void CreateAppHostProcessTarget_UsesRuntimeStartedAtWhenStableStartedAtIsMissing()
    {
        var runtimeStartedAt = DateTimeOffset.FromUnixTimeSeconds(1000);

        var target = ProcessTreeGracefulShutdownService.CreateAppHostProcessTarget(new AppHostInformation
        {
            AppHostPath = "apphost.cs",
            ProcessId = 1234,
            StartedAt = runtimeStartedAt
        });

        Assert.Equal(1234, target.Pid);
        Assert.Equal(runtimeStartedAt, target.StartTime);
        Assert.True(target.UseRuntimeStartTime);
    }

    [Fact]
    public async Task StopAppHostAsync_PassesRuntimeStartTimeToDcpForLegacyAppHostOnWindows()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test uses a Unix sleep process while simulating the Windows shutdown path.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        using var appHostProcess = StartTerminatingShellProcess();
        try
        {
            var runtimeStartedAt = GetRuntimeProcessStartTime(appHostProcess);
            string[]? capturedArguments = null;
            var childProcessFactory = new TestChildProcessFactory
            {
                AssertionCallback = (arguments, _, _, _) =>
                {
                    capturedArguments = arguments;
                    appHostProcess.Kill(entireProcessTree: true);
                    appHostProcess.WaitForExit(5000);
                }
            };
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                childProcessFactory,
                environment: TestEnvironment.CreateWindows());

            var result = await signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = appHostProcess.Id,
                    StartedAt = runtimeStartedAt
                },
                requestRpcStopAsync: null,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(result);
            Assert.NotNull(capturedArguments);
            Assert.Equal([
                "stop-process-tree",
                "--skip-descendants",
                "--pid",
                appHostProcess.Id.ToString(CultureInfo.InvariantCulture),
                "--process-start-time",
                ProcessTreeGracefulShutdownService.FormatDcpProcessStartTime(runtimeStartedAt)
            ], capturedArguments);
        }
        finally
        {
            await StopProcessAsync(appHostProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_CleansUpCliProcessWithoutWaitingForItAsSuccessCondition()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The signal-ignoring shell process is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        using var cliProcess = StartSignalIgnoringShellProcess();
        try
        {
            var timeProvider = new FakeTimeProvider();
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                new TestChildProcessFactory(),
                timeProvider: timeProvider);

            // StopAppHostAsync runs synchronously through the already-stopped AppHost monitor and
            // parks on the fake timer before returning, so this Advance releases the grace window.
            var stopTask = signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = int.MaxValue,
                    StartedAt = null,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                requestRpcStopAsync: null,
                CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(3));
            var result = await stopTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(result);
            await cliProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_CleansUpCliProcessWithAdjacentRuntimeStartTime()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The signal-ignoring shell process is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        using var cliProcess = StartSignalIgnoringShellProcess();
        try
        {
            var timeProvider = new FakeTimeProvider();
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                new TestChildProcessFactory(),
                timeProvider: timeProvider);

            // StopAppHostAsync runs synchronously through the already-stopped AppHost monitor and
            // parks on the fake timer before returning, so this Advance releases the grace window.
            var stopTask = signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = int.MaxValue,
                    StartedAt = null,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess).AddSeconds(1)
                },
                requestRpcStopAsync: null,
                CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(3));
            var result = await stopTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(result);
            await cliProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_StopsLegacyAppHostWithAdjacentRuntimeStartTime()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The SIGTERM-based AppHost stop path is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);

        using var appHostProcess = StartTerminatingShellProcess();
        try
        {
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                new TestChildProcessFactory());

            var result = await signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    ProcessId = appHostProcess.Id,
                    // Released AppHosts report StartedAt from Process.StartTime and do not send
                    // StableStartedAt. The stop path must still signal the AppHost when the runtime
                    // value lands on an adjacent Unix second.
                    StartedAt = GetRuntimeProcessStartTime(appHostProcess).AddSeconds(1),
                },
                requestRpcStopAsync: null,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(result);
            await appHostProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await StopProcessAsync(appHostProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_LauncherCliExitsOnItsOwnAfterAppHostStops()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The shell processes are Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);
        var pollInterval = TimeSpan.FromMilliseconds(250);
        var timeProvider = new SignalingFakeTimeProvider(pollInterval);
        var signaler = CreateService(workspace, dcpDirectory.FullName, new TestChildProcessFactory(), timeProvider: timeProvider);

        using var appHostProcess = StartShellProcess("read -r release", redirectStandardInput: true);
        using var cliProcess = StartShellProcess("read -r release", redirectStandardInput: true);
        try
        {
            var appHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                ProcessId = appHostProcess.Id,
                StartedAt = GetRuntimeProcessStartTime(appHostProcess),
                CliProcessId = cliProcess.Id,
                CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
            };
            appHostProcess.StandardInput.WriteLine("exit");
            await appHostProcess.WaitForExitAsync().DefaultTimeout();

            var stopTask = signaler.StopAppHostAsync(appHostInfo, requestRpcStopAsync: null, CancellationToken.None);
            // With the AppHost gone, the first poll means the service observed the launcher alive.
            var firstPoll = timeProvider.TimerCreated.Task;
            Assert.Same(firstPoll, await Task.WhenAny(firstPoll, stopTask).DefaultTimeout());
            Assert.False(cliProcess.HasExited);

            cliProcess.StandardInput.WriteLine("exit");
            await cliProcess.WaitForExitAsync().DefaultTimeout();
            Assert.Equal(0, cliProcess.ExitCode);

            timeProvider.Advance(pollInterval);
            Assert.True(await stopTask.DefaultTimeout());
        }
        finally
        {
            await StopProcessAsync(appHostProcess);
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_ForceKillsLauncherCliAfterShutdownHandleGracePeriod()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The signal-ignoring shell process is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);
        using var cliProcess = StartSignalIgnoringShellProcess();
        try
        {
            var timeProvider = new FakeTimeProvider();
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                new TestChildProcessFactory(),
                timeProvider: timeProvider);

            var stopTask = signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    // The AppHost is already gone, so only the launcher shutdown handle remains.
                    ProcessId = int.MaxValue,
                    StartedAt = null,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                requestRpcStopAsync: null,
                CancellationToken.None);
            // Skip the grace window deterministically; this test only covers the fallback kill.
            timeProvider.Advance(TimeSpan.FromSeconds(3));
            var result = await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(result);
            await cliProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotEqual(0, cliProcess.ExitCode);
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_CancellationDuringShutdownHandleWaitStillForceKillsLauncherCli()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The signal-ignoring shell process is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);
        using var cliProcess = StartSignalIgnoringShellProcess();
        try
        {
            var timeProvider = new SignalingFakeTimeProvider(TimeSpan.FromMilliseconds(250));
            var signaler = CreateService(workspace, dcpDirectory.FullName, new TestChildProcessFactory(), timeProvider: timeProvider);
            using var cancellationTokenSource = new CancellationTokenSource();

            var stopTask = signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    // The AppHost is already gone, so the stop path reaches the launcher wait immediately.
                    ProcessId = int.MaxValue,
                    StartedAt = null,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                requestRpcStopAsync: null,
                cancellationTokenSource.Token);

            // Leave fake time frozen: only cancellation can end the pending poll.
            await timeProvider.TimerCreated.Task.DefaultTimeout();
            cancellationTokenSource.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopTask).DefaultTimeout();

            // Cancellation must not leak the launcher: cleanup still runs before the exception surfaces.
            await cliProcess.WaitForExitAsync().DefaultTimeout();
            Assert.NotEqual(0, cliProcess.ExitCode);
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    [Fact]
    public async Task StopAppHostAsync_ForceKillsLauncherCliWhenGracePeriodElapsesDuringLivenessCheck()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The signal-ignoring shell process is Unix-specific.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dcpDirectory = workspace.WorkspaceRoot.CreateSubdirectory("dcp");
        File.WriteAllText(BundleDiscovery.GetDcpExecutablePath(dcpDirectory.FullName), string.Empty);
        using var cliProcess = StartSignalIgnoringShellProcess();
        try
        {
            // The first elapsed-time read is inside the window; the next one lands past it,
            // simulating a deadline crossed while the liveness probe runs.
            var timeProvider = new ElapsedTimeJumpingProvider();
            var signaler = CreateService(
                workspace,
                dcpDirectory.FullName,
                new TestChildProcessFactory(),
                timeProvider: timeProvider);

            var result = await signaler.StopAppHostAsync(
                new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs"),
                    // The AppHost is already gone, so only the launcher shutdown handle remains.
                    ProcessId = int.MaxValue,
                    StartedAt = null,
                    CliProcessId = cliProcess.Id,
                    CliStartedAt = GetRuntimeProcessStartTime(cliProcess)
                },
                requestRpcStopAsync: null,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(result);
            await cliProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotEqual(0, cliProcess.ExitCode);
        }
        finally
        {
            await StopProcessAsync(cliProcess);
        }
    }

    private static ProcessTreeGracefulShutdownService CreateService(
        TemporaryWorkspace workspace,
        string dcpDirectory,
        TestChildProcessFactory childProcessFactory,
        IBundleService? bundleService = null,
        TimeProvider? timeProvider = null,
        IEnvironment? environment = null)
    {
        var executionContext = new CliExecutionContext(
            workspace.WorkspaceRoot,
            workspace.WorkspaceRoot.CreateSubdirectory("hives"),
            workspace.WorkspaceRoot.CreateSubdirectory("cache"),
            workspace.WorkspaceRoot.CreateSubdirectory("sdks"),
            workspace.WorkspaceRoot.CreateSubdirectory("logs"),
            Path.Combine(workspace.WorkspaceRoot.FullName, "test.log"),
            identityChannel: "local");

        return new ProcessTreeGracefulShutdownService(
            new FixedLayoutDiscovery(dcpDirectory),
            bundleService ?? new NullBundleService(),
            new LayoutProcessRunner(childProcessFactory),
            executionContext, environment ?? new TestEnvironment(),
            NullLogger<ProcessTreeGracefulShutdownService>.Instance,
            timeProvider ?? TimeProvider.System);
    }

    private static Process StartSignalIgnoringShellProcess() => StartShellProcess("trap '' TERM; exec sleep 60");

    private static Process StartTerminatingShellProcess() => StartShellProcess("exec sleep 60");

    private static Process StartShellProcess(string command, bool redirectStandardInput = false)
    {
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);

        var process = Process.Start(startInfo);
        Assert.NotNull(process);
        return process;
    }

    private static DateTimeOffset GetRuntimeProcessStartTime(Process process)
    {
        var startTime = ProcessStartTimeHelper.TryGetRuntimeProcessStartTimeUnixSeconds(process.Id);
        Assert.NotNull(startTime);
        return DateTimeOffset.FromUnixTimeSeconds(startTime.Value);
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException)
        {
            // The process exited between the HasExited check and Kill/WaitForExitAsync.
        }
    }

    private sealed class FixedLayoutDiscovery(string dcpDirectory) : ILayoutDiscovery
    {
        public LayoutConfiguration? DiscoverLayout(string? projectDirectory = null) => null;

        public string? GetComponentPath(LayoutComponent component, string? projectDirectory = null)
        {
            return component == LayoutComponent.Dcp ? dcpDirectory : null;
        }

        public bool IsBundleModeAvailable(string? projectDirectory = null) => true;
    }

    private sealed class ElapsedTimeJumpingProvider : TimeProvider
    {
        private int _timestampReads;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            // The first two reads anchor and enter the grace window; the next read jumps past it so
            // the deadline is crossed between the loop check and the remaining-time calculation.
            return _timestampReads++ < 2 ? 0 : 4 * TimeSpan.TicksPerSecond;
        }
    }
}
