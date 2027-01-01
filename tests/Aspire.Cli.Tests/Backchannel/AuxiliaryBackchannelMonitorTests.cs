// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting.Backchannel;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Backchannel;

public class AuxiliaryBackchannelMonitorTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task DelayedCommandSelectionIsStillObserved()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            var executionContext = CreateExecutionContext(homeDirectory);
            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(logger, executionContext, new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            await monitor.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                // Command selection can follow a first-run banner lasting longer than the
                // former one-second timeout. Keep the command unresolved across that boundary.
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                executionContext.CommandSelected.SetResult(new Command("other"));
                await monitor.ExecuteTask!.WaitAsync(TestContext.Current.CancellationToken);

                Assert.Contains(logger.Entries, entry => entry.Message ==
                    "Current command is not an MCP server command. Auxiliary backchannel monitoring disabled.");
            }
            finally
            {
                await monitor.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ShutdownBeforeCommandSelectionStopsMonitor()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            await monitor.StartAsync(TestContext.Current.CancellationToken);
            await monitor.StopAsync(TestContext.Current.CancellationToken);

            Assert.True(monitor.ExecuteTask!.IsCompleted);
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    // Both MCP server spellings must keep discovering: a server that only scans while it knows no
    // AppHost never learns about one started later.
    [Theory]
    [InlineData(typeof(AgentMcpCommand))]
    [InlineData(typeof(McpStartCommand))]
    public async Task McpServerCommandDiscoversAppHostStartedAfterFirstConnection(Type commandType)
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
            using var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
            var executionContext = CreateExecutionContext(homeDirectory);
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), executionContext, TimeProvider.System, profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);
            using var first = new TestAuxiliaryBackchannelServer(socketPath, Path.Combine(homeDirectory.FullName, "First.AppHost.csproj"));
            var firstAccepted = first.AcceptAsync(cancellation.Token);

            executionContext.Command = (Command)services.GetRequiredService(commandType);
            await monitor.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await firstAccepted.DefaultTimeout();
                await AsyncTestHelpers.AssertIsTrueRetryAsync(() => monitor.Connections.Count() == 1, "First AppHost was not discovered.");

                // Nothing calls ScanAsync from here on, so only background monitoring can find it.
                using var second = new TestAuxiliaryBackchannelServer(
                    socketPath.Replace("a1b2C3d4", "e5f6G7h8", StringComparison.Ordinal),
                    Path.Combine(homeDirectory.FullName, "Second.AppHost.csproj"));
                await second.AcceptAsync(cancellation.Token).DefaultTimeout(TestConstants.LongTimeoutDuration);
                await AsyncTestHelpers.AssertIsTrueRetryAsync(() => monitor.Connections.Count() == 2, "Second AppHost was not discovered.");
            }
            finally
            {
                await cancellation.CancelAsync();
                await monitor.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task McpServerMonitorRetriesUnreachableSocketWithoutFileChanges()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
            using var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);

            // Bound but not listening, so every connection is refused and the socket file never changes.
            using var unreachableSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            unreachableSocket.Bind(new UnixDomainSocketEndPoint(socketPath));

            var executionContext = CreateExecutionContext(homeDirectory);
            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            var timeProvider = new FakeTimeProvider();
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(logger, executionContext, timeProvider, profiling, FileLoggerProvider.CreateDisabled("unused.log"));

            executionContext.Command = services.GetRequiredService<AgentMcpCommand>();
            await monitor.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await PumpUntilCompletedAsync(WaitForConnectAttemptsAsync(logger, socketPath, expectedAttempts: 2), timeProvider).DefaultTimeout(TestConstants.LongTimeoutDuration);
            }
            finally
            {
                await monitor.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScanRetriesConnectionAbandonedByCancelledScan()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);
            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(logger, CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            using var abandonment = new CancellationTokenSource();
            using var server = new TestAuxiliaryBackchannelServer(socketPath, Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));

            // Cancel while the connection waits for a server that hasn't answered yet.
            var abandonedScan = monitor.ScanAsync(abandonment.Token);
            await server.AcceptAndCloseAsync(cancellation.Token, abandonment.CancelAsync).DefaultTimeout();
            try
            {
                await abandonedScan.DefaultTimeout();
            }
            catch (OperationCanceledException) when (abandonment.IsCancellationRequested)
            {
            }
            Assert.Empty(monitor.Connections);

            var retry = monitor.ScanAsync(cancellation.Token);
            await server.AcceptAsync(cancellation.Token).DefaultTimeout();
            await retry.DefaultTimeout();

            Assert.Single(monitor.Connections);
            Assert.Equal(2, CountConnectAttempts(logger, socketPath));
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OverlappingScanWaitsForConnectionStartedByEarlierScan()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            using var server = new TestAuxiliaryBackchannelServer(
                CreateLiveOwnerSocketPath(homeDirectory), Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));

            // The server doesn't answer until it accepts, which holds the first scan's connection open.
            var firstScan = monitor.ScanAsync(cancellation.Token);
            var overlappingScan = monitor.ScanAsync(cancellation.Token);
            try
            {
                await Assert.ThrowsAsync<TimeoutException>(() => overlappingScan.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));

                await server.AcceptAsync(cancellation.Token).DefaultTimeout();
                await overlappingScan.DefaultTimeout();

                Assert.Single(monitor.Connections);
                await firstScan.DefaultTimeout();
            }
            finally
            {
                await cancellation.CancelAsync();
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScanCancelledWhileWaitingForEarlierScanReleasesAbandonedSocket()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            using var abandonment = new CancellationTokenSource();
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);
            using var slow = new TestAuxiliaryBackchannelServer(socketPath, Path.Combine(homeDirectory.FullName, "Slow.AppHost.csproj"));

            // The slow server doesn't answer until it accepts, which keeps the first scan's connection pending.
            var firstScan = monitor.ScanAsync(cancellation.Token);
            try
            {
                using var abandoned = new TestAuxiliaryBackchannelServer(
                    socketPath.Replace("a1b2C3d4", "e5f6G7h8", StringComparison.Ordinal),
                    Path.Combine(homeDirectory.FullName, "Abandoned.AppHost.csproj"));

                // The second scan gives up on its own socket and is also cancelled while waiting for the first.
                var abandonedScan = monitor.ScanAsync(abandonment.Token);
                await abandoned.AcceptAndCloseAsync(cancellation.Token, abandonment.CancelAsync).DefaultTimeout();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandonedScan.DefaultTimeout());

                var retry = monitor.ScanAsync(cancellation.Token);
                await abandoned.AcceptAsync(cancellation.Token).DefaultTimeout();
                await slow.AcceptAsync(cancellation.Token).DefaultTimeout();
                await retry.DefaultTimeout();
                await firstScan.DefaultTimeout();

                Assert.Equal(2, monitor.Connections.Count());
            }
            finally
            {
                await cancellation.CancelAsync();
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScanRetriesSocketAbandonedWhileStillConnecting()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);

            // Bound but not listening, so the connection is refused and the scan waits to try again.
            using var unreachableSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            unreachableSocket.Bind(new UnixDomainSocketEndPoint(socketPath));

            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                logger, CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));

            // The fake clock never advances, so each scan stays in its retry delay until cancelled.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var abandonment = new CancellationTokenSource();
                var scan = monitor.ScanAsync(abandonment.Token);
                await WaitForConnectAttemptsAsync(logger, socketPath, attempt).DefaultTimeout();
                await abandonment.CancelAsync();
                await scan.DefaultTimeout();
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DefaultWatchEmitsInitialConnectionOnlyOnce()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            using var server = new TestAuxiliaryBackchannelServer(
                CreateLiveOwnerSocketPath(homeDirectory), Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));
            var accepted = server.AcceptAsync(cancellation.Token);
            await using var watch = monitor.WatchConnectionsAsync(cancellation.Token).GetAsyncEnumerator();

            Assert.True(await watch.MoveNextAsync().AsTask().DefaultTimeout());
            await accepted.DefaultTimeout();
            Assert.Single(watch.Current);

            var next = watch.MoveNextAsync().AsTask();
            try
            {
                Assert.False(next.IsCompleted, "The initial scan's connection notification must not repeat the initial snapshot.");
            }
            finally
            {
                await cancellation.CancelAsync();
            }

            try
            {
                // Cancellation can complete the watcher channel before its pending read is canceled.
                Assert.False(await next.DefaultTimeout());
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DefaultWatchEmitsReplacementConnectionForSameAppHost()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);
            var appHostPath = Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj");
            using var first = new TestAuxiliaryBackchannelServer(socketPath, appHostPath);
            var accepted = first.AcceptAsync(cancellation.Token);
            await using var watch = monitor.WatchConnectionsAsync(cancellation.Token).GetAsyncEnumerator();

            Assert.True(await watch.MoveNextAsync().AsTask().DefaultTimeout());
            await accepted.DefaultTimeout();
            var firstConnection = Assert.Single(watch.Current);

            // Leave the reader at its first yield until replacement completes, so the next
            // snapshot has a new connection but the same AppHost path, PID, and count.
            first.Dispose();
            using var replacement = new TestAuxiliaryBackchannelServer(
                socketPath.Replace("a1b2C3d4", "e5f6G7h8", StringComparison.Ordinal), appHostPath);
            accepted = replacement.AcceptAsync(cancellation.Token);
            await monitor.ScanAsync(cancellation.Token).DefaultTimeout();
            await accepted.DefaultTimeout();

            var next = watch.MoveNextAsync().AsTask();
            try
            {
                Assert.True(await next.DefaultTimeout());
            }
            finally
            {
                if (!next.IsCompleted)
                {
                    await cancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
                }
            }

            var replacementConnection = Assert.Single(watch.Current);
            Assert.NotSame(firstConnection, replacementConnection);
            Assert.Equal(firstConnection.AppHostInfo!.AppHostPath, replacementConnection.AppHostInfo!.AppHostPath);
            Assert.Equal(firstConnection.AppHostInfo.ProcessId, replacementConnection.AppHostInfo.ProcessId);
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Dispose_ClosesMonitorOwnedConnections()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var server = new TestAuxiliaryBackchannelServer(
                CreateLiveOwnerSocketPath(homeDirectory), Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));
            var accepted = server.AcceptAsync(TestContext.Current.CancellationToken);

            await monitor.ScanAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            await accepted.DefaultTimeout();
            Assert.Single(monitor.Connections);
            Assert.False(server.WaitForClientDisconnectAsync().IsCompleted);

            // The CLI host disposes the monitor before exit. One-shot commands such as `aspire ps`
            // borrow its connections, so leaving them open would reset the AppHost's side at exit.
            monitor.Dispose();

            await server.WaitForClientDisconnectAsync().DefaultTimeout();
            Assert.Empty(monitor.Connections);
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DisposeAsync_ClosesMonitorOwnedConnectionsGracefully()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var server = new TestAuxiliaryBackchannelServer(
                CreateLiveOwnerSocketPath(homeDirectory), Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));
            server.CloseOnClientDisconnect = false;
            var accepted = server.AcceptAsync(TestContext.Current.CancellationToken);

            await monitor.ScanAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            await accepted.DefaultTimeout();
            var connection = Assert.IsType<AppHostAuxiliaryBackchannel>(Assert.Single(monitor.Connections));
            connection.GracefulCloseTimeout = Timeout.InfiniteTimeSpan;

            // The CLI host disposes the monitor asynchronously before exit. The AppHost must read a clean
            // end of stream, and the CLI must keep its socket until the AppHost closes its side.
            var disposeTask = monitor.DisposeAsync().AsTask();

            await server.WaitForClientDisconnectAsync().DefaultTimeout();
            Assert.False(disposeTask.IsCompleted);

            server.CloseConnection();

            await disposeTask.DefaultTimeout();
            Assert.Empty(monitor.Connections);
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StopAsync_ClosesMonitorOwnedConnectionsGracefully()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var server = new TestAuxiliaryBackchannelServer(
                CreateLiveOwnerSocketPath(homeDirectory), Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));
            server.CloseOnClientDisconnect = false;
            var accepted = server.AcceptAsync(TestContext.Current.CancellationToken);

            await monitor.ScanAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            await accepted.DefaultTimeout();
            var connection = Assert.IsType<AppHostAuxiliaryBackchannel>(Assert.Single(monitor.Connections));
            connection.GracefulCloseTimeout = Timeout.InfiniteTimeSpan;

            // Hosted shutdown (for example 'aspire mcp start') stops the monitor before the host disposes it,
            // so stopping must perform the same graceful close as DisposeAsync rather than drop the socket.
            await monitor.StartAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            var stopTask = monitor.StopAsync(TestContext.Current.CancellationToken);

            await server.WaitForClientDisconnectAsync().DefaultTimeout();
            // The CLI has only shut down its sending side, so it can still receive from the AppHost.
            server.SendNotificationToClient();
            Assert.False(stopTask.IsCompleted);

            server.CloseConnection();

            await stopTask.DefaultTimeout();
            Assert.Empty(monitor.Connections);
            await monitor.DisposeAsync().AsTask().DefaultTimeout();
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindConnectionByAppHostPath_WithCaseVariant_FollowsCurrentVolumeBehavior()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot.CreateSubdirectory("CaseSensitiveAppHost");
        var actualPath = Path.Combine(directory.FullName, "CaseSensitive.AppHost.csproj");
        File.WriteAllText(actualPath, "<Project />");
        var caseVariant = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            "casesensitiveapphost",
            "casesensitive.apphost.csproj");
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = actualPath,
                ProcessId = 1
            }
        };

        var result = AppHostConnectionHelper.FindConnectionByAppHostPath(
            [connection],
            caseVariant);

        Assert.Equal(File.Exists(caseVariant), result is not null);
    }

    [Fact]
    public void AppHostPathComparer_WithDistinctCaseSensitivePaths_DoesNotUseCaseInsensitiveFallback()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var lowercaseDirectory = workspace.WorkspaceRoot.CreateSubdirectory("case-sensitive-apphost");
        var uppercaseDirectoryPath = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            "CASE-SENSITIVE-APPHOST");

        Assert.SkipWhen(
            Directory.Exists(uppercaseDirectoryPath),
            "The current temporary filesystem does not allow case-distinct directories.");

        var uppercaseDirectory = Directory.CreateDirectory(uppercaseDirectoryPath);
        var lowercaseAppHostPath = Path.Combine(lowercaseDirectory.FullName, "AppHost.csproj");
        var uppercaseAppHostPath = Path.Combine(uppercaseDirectory.FullName, "AppHost.csproj");
        File.WriteAllText(lowercaseAppHostPath, "<Project />");
        File.WriteAllText(uppercaseAppHostPath, "<Project />");

        Assert.False(AppHostPathComparer.PathsEqual(
            lowercaseAppHostPath,
            uppercaseAppHostPath,
            StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppHostPathComparer_WithExactText_UsesFastPathBeforeFallback()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var missingPath = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            "missing",
            "AppHost.csproj");

        Assert.True(AppHostPathComparer.PathsEqual(
            missingPath,
            missingPath,
            NeverEqualStringComparer.Instance));
    }

    [Fact]
    public void AppHostPathComparer_WhenOnlyOnePathCanonicalizes_DoesNotUseFallback()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var existingPath = Path.Combine(workspace.WorkspaceRoot.FullName, "Existing.AppHost.csproj");
        var missingPath = Path.Combine(workspace.WorkspaceRoot.FullName, "Missing.AppHost.csproj");
        File.WriteAllText(existingPath, "<Project />");

        Assert.False(AppHostPathComparer.PathsEqual(
            existingPath,
            missingPath,
            AlwaysEqualStringComparer.Instance));
    }

    [Fact]
    public async Task FindConnectionByAppHostPath_WithWindowsCaseSensitiveDirectory_DoesNotMatchCaseVariant()
    {
        Assert.SkipUnless(
            OperatingSystem.IsWindows(),
            "Per-directory case sensitivity is only available on Windows.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var caseSensitiveDirectory = workspace.WorkspaceRoot.CreateSubdirectory("case-sensitive");
        var (caseSensitivityEnabled, failureReason) = await TryEnableWindowsCaseSensitivityAsync(
            caseSensitiveDirectory.FullName,
            TestContext.Current.CancellationToken);

        Assert.SkipUnless(
            caseSensitivityEnabled,
            $"The environment could not enable per-directory case sensitivity: {failureReason}");

        var actualPath = Path.Combine(caseSensitiveDirectory.FullName, "CaseSensitive.AppHost.csproj");
        var caseVariant = Path.Combine(caseSensitiveDirectory.FullName, "casesensitive.apphost.csproj");
        File.WriteAllText(actualPath, "<Project />");

        Assert.SkipWhen(
            File.Exists(caseVariant),
            "The environment did not create a case-sensitive directory.");

        var connection = new TestAppHostAuxiliaryBackchannel
        {
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = actualPath,
                ProcessId = 1
            }
        };

        var result = AppHostConnectionHelper.FindConnectionByAppHostPath(
            [connection],
            caseVariant);

        Assert.Null(result);
    }

    [Fact]
    public void AppHostPathComparer_ObservesRetargetedSymlink()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Symlink mutation test only runs on Linux/macOS where unprivileged symlink creation is reliable.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var firstTarget = Path.Combine(workspace.WorkspaceRoot.FullName, "first.csproj");
        var secondTarget = Path.Combine(workspace.WorkspaceRoot.FullName, "second.csproj");
        File.WriteAllText(firstTarget, "<Project />");
        File.WriteAllText(secondTarget, "<Project />");
        var linkPath = Path.Combine(workspace.WorkspaceRoot.FullName, "current.csproj");
        File.CreateSymbolicLink(linkPath, firstTarget);

        Assert.True(AppHostPathComparer.PathsEqual(linkPath, firstTarget));

        File.Delete(linkPath);
        File.CreateSymbolicLink(linkPath, secondTarget);

        // Canonical path results cannot be memoized: the same lexical path can identify
        // a different AppHost after an ordinary filesystem mutation.
        Assert.False(AppHostPathComparer.PathsEqual(linkPath, firstTarget));
        Assert.True(AppHostPathComparer.PathsEqual(linkPath, secondTarget));
    }

    [Fact]
    public async Task ReadOnlyWatchEmitsOnlyConnectionReferenceChanges()
    {
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            await using var watch = monitor.WatchConnectionsAsync(cancellation.Token, readOnly: true).GetAsyncEnumerator();

            Assert.True(await watch.MoveNextAsync().AsTask().DefaultTimeout());
            Assert.Empty(watch.Current);
            var next = watch.MoveNextAsync().AsTask();
            for (var tick = 0; tick < 3; tick++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                Assert.False(next.IsCompleted);
            }

            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);
            var appHostPath = Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj");
            using var first = new TestAuxiliaryBackchannelServer(socketPath, appHostPath);
            var accepted = first.AcceptAsync(cancellation.Token);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await next.DefaultTimeout());
            await accepted.DefaultTimeout();
            var firstConnection = Assert.Single(watch.Current);

            next = watch.MoveNextAsync().AsTask();
            for (var tick = 0; tick < 3; tick++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                Assert.False(next.IsCompleted);
            }

            var secondSocketPath = socketPath.Replace("a1b2C3d4", "e5f6G7h8", StringComparison.Ordinal);
            using var second = new TestAuxiliaryBackchannelServer(secondSocketPath, appHostPath);
            accepted = second.AcceptAsync(cancellation.Token);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await next.DefaultTimeout());
            await accepted.DefaultTimeout();
            Assert.Equal(2, watch.Current.Count);
            Assert.Contains(firstConnection, watch.Current);
            var secondConnection = Assert.Single(watch.Current, connection => !ReferenceEquals(connection, firstConnection));

            next = watch.MoveNextAsync().AsTask();
            first.RemoveSocketFile();
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await next.DefaultTimeout());
            Assert.Same(secondConnection, Assert.Single(watch.Current));

            // Replace the only connection between polls with another connection for the same
            // AppHost identity. Comparing identities or connection counts would miss this.
            next = watch.MoveNextAsync().AsTask();
            second.RemoveSocketFile();
            var replacementSocketPath = socketPath.Replace("a1b2C3d4", "i9j0K1l2", StringComparison.Ordinal);
            using var replacement = new TestAuxiliaryBackchannelServer(replacementSocketPath, appHostPath);
            accepted = replacement.AcceptAsync(cancellation.Token);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await next.DefaultTimeout());
            await accepted.DefaultTimeout();
            var replacementConnection = Assert.Single(watch.Current);
            Assert.NotSame(secondConnection, replacementConnection);
            Assert.Equal(secondConnection.AppHostInfo!.AppHostPath, replacementConnection.AppHostInfo!.AppHostPath);
            Assert.Equal(secondConnection.AppHostInfo.ProcessId, replacementConnection.AppHostInfo.ProcessId);

            next = watch.MoveNextAsync().AsTask();
            replacement.RemoveSocketFile();
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await next.DefaultTimeout());
            Assert.Empty(watch.Current);

            next = watch.MoveNextAsync().AsTask();
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.False(next.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadOnlyWatchEmitsInitialEmptyStateWithoutCreatingDirectories()
    {
        var homeDirectory = Directory.CreateTempSubdirectory("tray-readonly-");
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            using var cancellation = new CancellationTokenSource();
            await using var watch = monitor.WatchConnectionsAsync(cancellation.Token, readOnly: true).GetAsyncEnumerator();

            Assert.True(await watch.MoveNextAsync().AsTask().DefaultTimeout());
            Assert.Empty(watch.Current);
            Assert.All(AppHostSocketManager.GetSocketDirectories(homeDirectory.FullName),
                directory => Assert.False(Directory.Exists(directory.DirectoryPath)));

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.MoveNextAsync().AsTask()).DefaultTimeout();
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanAsyncPrunesDeadSocketsOnlyWhenRequested(bool prune)
    {
        var homeDirectory = Directory.CreateTempSubdirectory("tray-orphans-");
        try
        {
            var compactDirectory = BackchannelConstants.GetBackchannelsDirectory(homeDirectory.FullName);
            var legacyDirectory = BackchannelConstants.GetLegacyBackchannelsDirectory(homeDirectory.FullName);
            Directory.CreateDirectory(compactDirectory);
            Directory.CreateDirectory(legacyDirectory);
            var compactPath = Path.Combine(compactDirectory, $"{BackchannelConstants.ComputeAppHostId("AppHost.cs")}a1b2C3d4.{int.MaxValue}");
            var legacyPath = Path.Combine(legacyDirectory, $"auxi.sock.abc123def4567890.{int.MaxValue}");
            File.WriteAllText(compactPath, "orphan");
            File.WriteAllText(legacyPath, "orphan");
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, FileLoggerProvider.CreateDisabled("unused.log"));

            await monitor.ScanAsync(pruneOrphanedSockets: prune, throwOnDiscoveryFailure: true).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Assert.Equal(!prune, File.Exists(compactPath));
            Assert.Equal(!prune, File.Exists(legacyPath));
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyWatchPropagatesDirectoryFailuresBeforeOrAfterInitialState(bool afterInitial)
    {
        var homeDirectory = Directory.CreateTempSubdirectory("tray-discovery-");
        try
        {
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, FileLoggerProvider.CreateDisabled("unused.log"));
            await using var watch = monitor.WatchConnectionsAsync(readOnly: true).GetAsyncEnumerator();
            if (afterInitial)
            {
                Assert.True(await watch.MoveNextAsync().AsTask().DefaultTimeout());
                Assert.Empty(watch.Current);
            }

            var legacyDirectory = BackchannelConstants.GetLegacyBackchannelsDirectory(homeDirectory.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(legacyDirectory)!);
            File.WriteAllText(legacyDirectory, "Not a directory.");
            var next = watch.MoveNextAsync().AsTask();
            time.Advance(TimeSpan.FromSeconds(1));

            await Assert.ThrowsAnyAsync<IOException>(() => next).DefaultTimeout();
            Assert.True(File.Exists(legacyDirectory));

            // Preserve the legacy scanner's permissive handling of unavailable directories.
            await monitor.ScanAsync().DefaultTimeout();
            Assert.Empty(monitor.Connections);
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedConnectionCleanupHonorsReadOnlyForPidlessAndDeadSockets(bool pidQualified, bool prune)
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("tray-connect-"));
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "stale-socket");
        File.WriteAllText(socketPath, "stale");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = pidQualified ? int.MaxValue : null,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused))
        };
        using var fileLoggerProvider = new FileLoggerProvider(
            Path.Combine(homeDirectory.FullName, "cli.log"), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
        using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        using var monitor = new AuxiliaryBackchannelMonitor(
            new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, fileLoggerProvider);

        await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
            socket, new ConcurrentBag<string>(), prune, CancellationToken.None), time).DefaultTimeout();

        Assert.Equal(prune ? 1 : 0, socket.TryDeleteCallCount);
        Assert.Equal(!prune, File.Exists(socketPath));
        Assert.Empty(monitor.Connections);

        // Only its age marks a pidless socket stale, so the log is kept whether the socket is deleted or
        // parked. A socket whose owner is verifiably dead is just stale.
        Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
        Assert.Equal(!pidQualified, File.Exists(fileLoggerProvider.LogFilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupFailureReportingIsIndependentOfReadOnlyDiscovery(bool mayDiscardLog)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var homeDirectory = workspace.WorkspaceRoot;
        var executionContext = CreateExecutionContext(homeDirectory);
        var socketPath = Path.Combine(homeDirectory.FullName, "stale-socket");
        File.WriteAllText(socketPath, "stale");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = null,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused)),
            DeleteFailure = new IOException("Socket file is locked.")
        };
        using var fileLoggerProvider = new FileLoggerProvider(
            Path.Combine(homeDirectory.FullName, "cli.log"), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
        fileLoggerProvider.MayDiscardLogOnSuccess = mayDiscardLog;
        using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
        var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
        using var monitor = new AuxiliaryBackchannelMonitor(
            logger, executionContext, time, profiling, fileLoggerProvider);

        Assert.True(UnreachableSocketReports.TryRecordFirstReport(executionContext.LogsDirectory.FullName, socketPath));
        await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
            socket, new ConcurrentBag<string>(), true, CancellationToken.None), time).DefaultTimeout();
        await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
            socket, new ConcurrentBag<string>(), true, CancellationToken.None), time).DefaultTimeout();

        var fullReport = $"Failed to clean up backchannel socket file: {socketPath}";
        var repeatReport = $"Failed to clean up previously reported backchannel socket file {socketPath}: Socket file is locked.";
        Assert.Equal(
            [fullReport, mayDiscardLog ? repeatReport : fullReport],
            logger.Entries.Where(e => e.Message.StartsWith("Failed to clean up", StringComparison.Ordinal)).Select(e => e.Message));
    }

    [Fact]
    public async Task FilteredCleanupFailureDoesNotSuppressLaterDiagnostic()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "stale-socket");
        File.WriteAllText(socketPath, "stale");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = null,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused)),
            DeleteFailure = new IOException("Socket file is locked.")
        };

        // Cleanup failures are reported at Debug, so a Warning run can't record the failure in its log.
        Assert.Null(await RunMonitorAsync(LogLevel.Warning));
        Assert.Contains($"Failed to clean up backchannel socket file: {socketPath}", await RunMonitorAsync(LogLevel.Debug));

        async Task<string?> RunMonitorAsync(LogLevel minimumLevel)
        {
            var executionContext = CreateExecutionContext(homeDirectory);
            var logPath = Path.Combine(homeDirectory.FullName, $"{minimumLevel}.log");
            using var fileLoggerProvider = new FileLoggerProvider(logPath, logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = true;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(minimumLevel).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(1));
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), executionContext, time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), true, CancellationToken.None), time).DefaultTimeout();
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : null;
        }
    }

    [Fact]
    public async Task FailedConnectionRetainsLogFileWhenSocketOwnerIsAlive()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("tray-connect-"));
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "unreachable-socket");
        File.WriteAllText(socketPath, "unreachable");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused))
        };
        // A refused socket whose owner is alive is kept but left out of the results, so a successful
        // one-shot command keeps its automatic log to explain the omission.
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("first.log"));

        // Polling commands would otherwise keep a log on every run while the socket stays unreachable.
        Assert.False(await RunMonitorAndCheckLogRetainedAsync("second.log"));

        // A socket recreated at the same path is a new AppHost, so it is reported again.
        var previousCreationTime = File.GetCreationTimeUtc(socketPath);
        File.Delete(socketPath);
        File.WriteAllText(socketPath, "unreachable");
        if (!OperatingSystem.IsLinux())
        {
            // Linux can't set a creation time, but it records it with nanosecond precision on the filesystems CI uses.
            File.SetCreationTimeUtc(socketPath, previousCreationTime.AddMinutes(1));
        }

        Assert.NotEqual(previousCreationTime, File.GetCreationTimeUtc(socketPath));
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("third.log"));

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName)
        {
            using var fileLoggerProvider = new FileLoggerProvider(
                Path.Combine(homeDirectory.FullName, logFileName), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                new CapturingLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, CancellationToken.None), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Theory]
    [InlineData(LogLevel.Warning, false)]
    [InlineData(LogLevel.Debug, true)]
    public async Task UnavailableSocketDiagnosticDoesNotSuppressLaterReport(LogLevel firstRunMinimumLevel, bool disableFileLogging)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "unreachable-socket");
        File.WriteAllText(socketPath, "unreachable");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused))
        };

        Assert.False(await RunMonitorAndCheckLogRetainedAsync("unavailable.log", firstRunMinimumLevel, disableFileLogging));
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("reported.log", LogLevel.Debug));
        Assert.Contains("Socket unreachable", File.ReadAllText(Path.Combine(homeDirectory.FullName, "reported.log")));
        Assert.False(await RunMonitorAndCheckLogRetainedAsync("repeat.log", LogLevel.Debug));

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName, LogLevel minimumLevel, bool disabled = false)
        {
            var logPath = Path.Combine(homeDirectory.FullName, logFileName);
            using var fileLoggerProvider = disabled
                ? FileLoggerProvider.CreateDisabled(logPath)
                : new FileLoggerProvider(logPath, logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = true;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(minimumLevel).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory, minimumLevel), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, CancellationToken.None), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Fact]
    public async Task ScanAsync_ReportsFailedDeadSocketCleanupOnce()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows enforces delete sharing on an open file.");
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.WorkspaceRoot;
        var backchannelsDirectory = BackchannelConstants.GetBackchannelsDirectory(homeDirectory.FullName);
        Directory.CreateDirectory(backchannelsDirectory);
        var socketPath = Path.Combine(backchannelsDirectory, $"{BackchannelConstants.ComputeAppHostId("AppHost.cs")}a1b2C3d4.{int.MaxValue}");
        File.WriteAllText(socketPath, "orphan");
        using var open = new FileStream(socketPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());

        var firstReport = await ScanAndGetRetainedLogAsync("first.log");
        Assert.NotNull(firstReport);
        Assert.Contains($"Failed to clean up backchannel socket file: {socketPath}", firstReport);
        Assert.Null(await ScanAndGetRetainedLogAsync("repeat.log"));
        Assert.True(File.Exists(socketPath));

        async Task<string?> ScanAndGetRetainedLogAsync(string name)
        {
            var logPath = Path.Combine(homeDirectory.FullName, name);
            using var fileLoggerProvider = new FileLoggerProvider(logPath, logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = true;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(fileLoggerProvider));
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), new FakeTimeProvider(), profiling, fileLoggerProvider);

            await monitor.ScanAsync().DefaultTimeout();
            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : null;
        }
    }

    [Fact]
    public async Task FailedHandshakeRetainsLogFileOnlyForFirstReport()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, CreateSocketSafeHomeDirectory());
        var homeDirectory = workspace.WorkspaceRoot;
        var listenerPath = Path.Combine(homeDirectory.FullName, "l");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(listenerPath));
        listener.Listen();

        // Accept and immediately close every connection, so the connect succeeds but the RPC handshake fails.
        using var acceptCancellation = new CancellationTokenSource();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var accepted = await listener.AcceptAsync(acceptCancellation.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        });

        var socketPath = Path.Combine(homeDirectory.FullName, "handshake-socket");
        File.WriteAllText(socketPath, "handshake");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = async cancellationToken =>
            {
                var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await client.ConnectAsync(new UnixDomainSocketEndPoint(listenerPath), cancellationToken).ConfigureAwait(false);
                return client;
            }
        };

        Assert.True(await RunMonitorAndCheckLogRetainedAsync("first.log"));

        // Logging the handshake exception would keep the log, so a later run must not log it again.
        Assert.False(await RunMonitorAndCheckLogRetainedAsync("second.log"));

        // A user who asked for console logging still sees repeated handshake errors.
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("third.log", LogLevel.Error));

        // A command that always keeps its log also keeps the full repeated exception.
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("fourth.log", mayDiscardLogOnSuccess: false));
        Assert.Contains("Failed to connect to socket:", File.ReadAllText(Path.Combine(homeDirectory.FullName, "fourth.log")));

        acceptCancellation.Cancel();
        listener.Close();
        await acceptLoop.DefaultTimeout();

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName, LogLevel? consoleLogLevel = null, bool mayDiscardLogOnSuccess = true)
        {
            var fileLoggerProvider = new FileLoggerProvider(
                Path.Combine(homeDirectory.FullName, logFileName), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = mayDiscardLogOnSuccess;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory, consoleLogLevel), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, CancellationToken.None), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Fact]
    public async Task FailedConnectionWithUnexpectedErrorRetainsLogFileOnlyForFirstReport()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("tray-connect-error-"));
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "denied-socket");
        File.WriteAllText(socketPath, "denied");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.AccessDenied))
        };

        Assert.True(await RunMonitorAndCheckLogRetainedAsync("first.log"));

        // The error repeats on every poll, so logging the exception again would keep every poll's log.
        Assert.False(await RunMonitorAndCheckLogRetainedAsync("second.log"));

        // A run that requested console logging still sees the error.
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("third.log", LogLevel.Error));

        // A non-discardable command must still record the repeated exception.
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("fourth.log", mayDiscardLogOnSuccess: false));
        var retainedLog = File.ReadAllText(Path.Combine(homeDirectory.FullName, "fourth.log"));
        Assert.Contains("Failed to connect to socket:", retainedLog);
        Assert.Contains(nameof(SocketException), retainedLog);

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName, LogLevel? consoleLogLevel = null, bool mayDiscardLogOnSuccess = true)
        {
            var fileLoggerProvider = new FileLoggerProvider(
                Path.Combine(homeDirectory.FullName, logFileName), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = mayDiscardLogOnSuccess;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory, consoleLogLevel), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, CancellationToken.None), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Fact]
    public async Task FilteredConnectionErrorReportDoesNotSuppressLaterDiagnostic()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("tray-connect-error-"));
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "denied-socket");
        File.WriteAllText(socketPath, "denied");
        var socket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.AccessDenied))
        };

        // The connection error is reported at Error, so a run filtered above Error can't hold it and must not
        // record that the socket was already reported.
        Assert.False(await RunMonitorAndCheckLogRetainedAsync("filtered.log", LogLevel.Critical));
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("reported.log", LogLevel.Trace));
        Assert.Contains("Failed to connect to socket:", File.ReadAllText(Path.Combine(homeDirectory.FullName, "reported.log")));

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName, LogLevel minimumLevel)
        {
            using var fileLoggerProvider = new FileLoggerProvider(
                Path.Combine(homeDirectory.FullName, logFileName), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            fileLoggerProvider.MayDiscardLogOnSuccess = true;
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(minimumLevel).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, CancellationToken.None), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Fact]
    public void TryRecordFirstReport_TreatsUnwritableMarkerStorageAsFirstReport()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("unreachable-reports-"));
        // A file where the CLI metadata directory should be makes every marker read and write fail.
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "cli"), "not a directory");
        var socketPath = Path.Combine(workspace.WorkspaceRoot.FullName, "socket");
        File.WriteAllText(socketPath, "socket");

        // Without a marker the CLI can't prove an earlier run kept a log, so every run keeps its log.
        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));
        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));
    }

    [Fact]
    public async Task CancelledConnectionDoesNotRecordReport()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("tray-connect-cancel-"));
        var homeDirectory = workspace.WorkspaceRoot;
        var socketPath = Path.Combine(homeDirectory.FullName, "cancelled-socket");
        File.WriteAllText(socketPath, "cancelled");
        using var cancellation = new CancellationTokenSource();
        var cancelledSocket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ =>
            {
                cancellation.Cancel();
                return ValueTask.FromException<Socket>(new OperationCanceledException(cancellation.Token));
            }
        };

        Assert.False(await RunMonitorAndCheckLogRetainedAsync("cancelled.log", cancelledSocket, cancellation.Token));
        Assert.False(Directory.Exists(UnreachableSocketReports.GetMarkerDirectory(Path.Combine(homeDirectory.FullName, "logs"))));

        // The cancelled run recorded nothing, so the first run that actually fails still keeps its log.
        var deniedSocket = new TestAppHostSocket(socketPath)
        {
            ProcessId = Environment.ProcessId,
            ConnectAsyncCallback = _ => ValueTask.FromException<Socket>(new SocketException((int)SocketError.AccessDenied))
        };
        Assert.True(await RunMonitorAndCheckLogRetainedAsync("denied.log", deniedSocket, CancellationToken.None));

        async Task<bool> RunMonitorAndCheckLogRetainedAsync(string logFileName, TestAppHostSocket socket, CancellationToken cancellationToken)
        {
            var fileLoggerProvider = new FileLoggerProvider(
                Path.Combine(homeDirectory.FullName, logFileName), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
            using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(fileLoggerProvider));
            using var profiling = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var time = new FakeTimeProvider();
            using var monitor = new AuxiliaryBackchannelMonitor(
                loggerFactory.CreateLogger<AuxiliaryBackchannelMonitor>(), CreateExecutionContext(homeDirectory), time, profiling, fileLoggerProvider);

            await PumpUntilCompletedAsync(monitor.TryConnectToSocketAsync(
                socket, new ConcurrentBag<string>(), pruneOrphanedSockets: false, cancellationToken), time).DefaultTimeout();

            Assert.Empty(monitor.Connections);
            Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
            return File.Exists(fileLoggerProvider.LogFilePath);
        }
    }

    [Fact]
    public void TryRecordFirstReport_KeepsFilesThatAreNotMarkers()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("unreachable-reports-"));
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        var markerDirectory = Directory.CreateDirectory(UnreachableSocketReports.GetMarkerDirectory(logsDirectory));

        // Files whose name isn't the hash of the recorded path, or whose first line isn't ticks, aren't markers.
        var missingPath = Path.Combine(workspace.WorkspaceRoot.FullName, "missing");
        var wrongName = Path.Combine(markerDirectory.FullName, "notes.txt");
        File.WriteAllText(wrongName, "638745840000000000\n" + missingPath);
        var wrongHash = Path.Combine(markerDirectory.FullName, "0123456789abcdef");
        File.WriteAllText(wrongHash, "638745840000000000\n" + missingPath);
        var socketPath = Path.Combine(workspace.WorkspaceRoot.FullName, "socket");
        File.WriteAllText(socketPath, "socket");

        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));

        Assert.True(File.Exists(wrongName));
        Assert.True(File.Exists(wrongHash));
        Assert.Equal(3, markerDirectory.GetFiles().Length);
    }

    [Fact]
    public void TryRecordFirstReport_SuppressesRepeatReportForPathContainingNewline()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows file names can't contain a newline.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("unreachable-reports-"));
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        var socketPath = Path.Combine(workspace.WorkspaceRoot.FullName, "sock\net");
        File.WriteAllText(socketPath, "socket");

        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));
        Assert.False(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));

        // Pruning parses the recorded path back out, so the marker survives while its socket exists.
        var otherSocket = Path.Combine(workspace.WorkspaceRoot.FullName, "other");
        File.WriteAllText(otherSocket, "other");
        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, otherSocket));
        Assert.False(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));
    }

    [Fact]
    public void TryRecordFirstReport_CreatesOwnerOnlyDirectories()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("unreachable-reports-"));
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        var socketPath = Path.Combine(workspace.WorkspaceRoot.FullName, "socket");
        File.WriteAllText(socketPath, "socket");

        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketPath));

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(ownerOnly, File.GetUnixFileMode(Path.Combine(workspace.WorkspaceRoot.FullName, "cli")));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(AutomaticLogFiles.GetRetentionDirectory(logsDirectory)));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(UnreachableSocketReports.GetMarkerDirectory(logsDirectory)));
    }

    [Fact]
    public void TryRecordFirstReport_RemovesMarkersOnlyForDeletedSockets()
    {
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("unreachable-reports-"));
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        var markerDirectory = UnreachableSocketReports.GetMarkerDirectory(logsDirectory);
        var socketA = CreateSocketFile("a");
        var socketB = CreateSocketFile("b");
        var socketC = CreateSocketFile("c");

        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketA));
        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketB));
        Assert.Equal(2, Directory.GetFiles(markerDirectory).Length);

        // A marker for a deleted socket is removed the next time any socket is first reported.
        File.Delete(socketA);
        Assert.True(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketC));
        Assert.Equal(2, Directory.GetFiles(markerDirectory).Length);

        // The surviving markers still suppress repeat reports.
        Assert.False(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketB));
        Assert.False(UnreachableSocketReports.TryRecordFirstReport(logsDirectory, socketC));

        string CreateSocketFile(string name)
        {
            var path = Path.Combine(workspace.WorkspaceRoot.FullName, name);
            File.WriteAllText(path, name);
            return path;
        }
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_WithSymlinkedPaths_IsInScope()
    {
        // The OS reports a process's current directory physically (for example macOS temp dirs under
        // /var -> /private/var), while a file-based AppHost reports its path unresolved. The in-scope check
        // must resolve symlinks on both operands or it treats an in-scope AppHost as out of scope, which made
        // CWD-based 'aspire describe' report "No running AppHost found". See https://github.com/microsoft/aspire/issues/17618.
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Symlink resolution test only runs on Linux/macOS where unprivileged symlink creation is reliable.");

        var tempRoot = Directory.CreateTempSubdirectory("aspire-scope-symlink-");
        try
        {
            var realDirectory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "real"));
            var symlinkDirectory = Path.Combine(tempRoot.FullName, "link");
            Directory.CreateSymbolicLink(symlinkDirectory, realDirectory.FullName);

            // AppHost reported through the real directory, working directory reached through the symlink.
            var appHostPathViaReal = Path.Combine(realDirectory.FullName, "apphost.cs");
            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(appHostPathViaReal, symlinkDirectory));

            // And the reverse: AppHost reached through the symlink, working directory the real path.
            var appHostPathViaSymlink = Path.Combine(symlinkDirectory, "apphost.cs");
            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(appHostPathViaSymlink, realDirectory.FullName));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_AppHostOutsideWorkingDirectory_IsNotInScope()
    {
        var tempRoot = Directory.CreateTempSubdirectory("aspire-scope-");
        try
        {
            var workingDirectory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "wd")).FullName;
            var outsideAppHost = Path.Combine(tempRoot.FullName, "other", "apphost.cs");

            Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(outsideAppHost, workingDirectory));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_NullOrEmptyAppHostPath_IsNotInScope()
    {
        Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(null, Path.GetTempPath()));
        Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(string.Empty, Path.GetTempPath()));
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_NestedLinkedWorktree_IsNotInScopeOfPrimary()
    {
        var tempRoot = Directory.CreateTempSubdirectory("aspire-scope-worktree-");
        try
        {
            var primaryRoot = tempRoot.FullName;
            Directory.CreateDirectory(Path.Combine(primaryRoot, ".git"));
            var worktreeRoot = Directory.CreateDirectory(Path.Combine(primaryRoot, ".worktrees", "feature")).FullName;
            TestGitWorktree.WriteLinkedWorktreeMetadata(worktreeRoot, Path.Combine(primaryRoot, ".git"));

            var primaryAppHost = Path.Combine(primaryRoot, "AppHost.csproj");
            var nestedAppHost = Path.Combine(worktreeRoot, "AppHost.csproj");

            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(primaryAppHost, primaryRoot));
            Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(nestedAppHost, primaryRoot));
            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(nestedAppHost, worktreeRoot));
            Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(primaryAppHost, worktreeRoot));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_Submodule_IsInScopeOfPrimary()
    {
        var tempRoot = Directory.CreateTempSubdirectory("aspire-scope-submodule-");
        try
        {
            var primaryRoot = tempRoot.FullName;
            Directory.CreateDirectory(Path.Combine(primaryRoot, ".git"));
            var submoduleRoot = Directory.CreateDirectory(Path.Combine(primaryRoot, "extern", "dep")).FullName;
            TestGitWorktree.WriteGitDirFile(
                submoduleRoot,
                Path.Combine(primaryRoot, ".git", "modules", "dep"));

            var submoduleAppHost = Path.Combine(submoduleRoot, "AppHost.csproj");
            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(submoduleAppHost, primaryRoot));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void IsAppHostInScopeOfDirectory_SubmoduleInsideLinkedWorktree_UsesEnclosingWorktree()
    {
        var tempRoot = Directory.CreateTempSubdirectory("aspire-scope-linked-submodule-");
        try
        {
            var primaryRoot = tempRoot.FullName;
            Directory.CreateDirectory(Path.Combine(primaryRoot, ".git"));
            var worktreeRoot = Directory.CreateDirectory(Path.Combine(primaryRoot, ".worktrees", "feature")).FullName;
            var adminDirectory = TestGitWorktree.WriteLinkedWorktreeMetadata(worktreeRoot, Path.Combine(primaryRoot, ".git"));
            var submoduleRoot = Directory.CreateDirectory(Path.Combine(worktreeRoot, "extern", "dep")).FullName;
            TestGitWorktree.WriteGitDirFile(submoduleRoot, Path.Combine(adminDirectory, "modules", "dep"));
            var submoduleAppHost = Path.Combine(submoduleRoot, "AppHost.csproj");

            Assert.True(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(submoduleAppHost, worktreeRoot));
            Assert.False(AuxiliaryBackchannelMonitor.IsAppHostInScopeOfDirectory(submoduleAppHost, primaryRoot));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScanAsync_UnreachableSocketWithLiveProcess_IsNotRetriedUntilBackoffExpires()
    {
        // A socket file whose PID is alive but that refuses connections is the PID-reuse shape:
        // the AppHost is gone, yet its PID was recycled by an unrelated process, so the monitor is
        // not allowed to delete the file (deleting a socket whose AppHost is actually alive makes
        // that AppHost undiscoverable for the rest of its lifetime). Before the backoff was added,
        // such a socket was pushed back onto the "new sockets" list on every scan, so every single
        // scan paid the full connect retry budget. MCP tools scan frequently, so that was seconds
        // of dead time per call, forever.
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);

            // Bound but never listening, so every connect attempt is refused while the file stays on disk.
            using var unreachableSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            unreachableSocket.Bind(new UnixDomainSocketEndPoint(socketPath));

            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            var timeProvider = new FakeTimeProvider();
            using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                logger, CreateExecutionContext(homeDirectory), timeProvider, profilingTelemetry, FileLoggerProvider.CreateDisabled("unused.log"));

            // The socket is discovered and the connect retry budget is burned down once.
            await PumpUntilCompletedAsync(monitor.ScanAsync(), timeProvider).DefaultTimeout();
            Assert.Equal(1, CountConnectAttempts(logger, socketPath));

            // The file must survive: its PID is alive, so the monitor cannot prove the socket is dead.
            Assert.True(File.Exists(socketPath));

            // The regression: a second scan inside the backoff window must not touch the socket at all.
            // If it did, this await would hang because the retry loop's delays run on the fake clock.
            await monitor.ScanAsync().DefaultTimeout();
            Assert.Equal(1, CountConnectAttempts(logger, socketPath));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                monitor.ScanAsync(pruneOrphanedSockets: false, throwOnDiscoveryFailure: true, requireIdentifiedLiveAppHosts: true)).DefaultTimeout();
            Assert.StartsWith($"Could not identify the running AppHost with process ID {Environment.ProcessId}.", failure.Message);
            Assert.True(File.Exists(socketPath));

            // Once the backoff expires the socket is reconsidered, so a genuinely restarted AppHost
            // reusing the same socket path is still picked up.
            timeProvider.Advance(TimeSpan.FromMinutes(1));
            await PumpUntilCompletedAsync(monitor.ScanAsync(), timeProvider).DefaultTimeout();
            Assert.Equal(2, CountConnectAttempts(logger, socketPath));
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScanAsync_ConcurrentScansDoNotFanOutRetriesForTheSameSocket()
    {
        // Retry candidates are selected under _scanLock, but the connect attempts are awaited after the
        // lock is released and the backoff is only escalated once the retry budget is exhausted. That
        // leaves a window, as wide as the whole retry budget, in which another scan re-selects the same
        // socket and starts its own connect loop. MCP tools scan frequently enough to overlap, so a
        // single stale socket could still fan out concurrent retries and undo the backoff.
        var homeDirectory = CreateSocketSafeHomeDirectory();
        try
        {
            var socketPath = CreateLiveOwnerSocketPath(homeDirectory);

            using var unreachableSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            unreachableSocket.Bind(new UnixDomainSocketEndPoint(socketPath));

            var logger = new CapturingLogger<AuxiliaryBackchannelMonitor>();
            var timeProvider = new FakeTimeProvider();
            using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            using var monitor = new AuxiliaryBackchannelMonitor(
                logger, CreateExecutionContext(homeDirectory), timeProvider, profilingTelemetry, FileLoggerProvider.CreateDisabled("unused.log"));

            await PumpUntilCompletedAsync(monitor.ScanAsync(), timeProvider).DefaultTimeout();
            Assert.Equal(1, CountConnectAttempts(logger, socketPath));

            timeProvider.Advance(TimeSpan.FromMinutes(1));

            // The first scan claims the due retry and parks in its connect loop waiting on the fake clock.
            // Deliberately left unpumped so the claim is still in flight for the whole of the second scan.
            var claimingScan = monitor.ScanAsync();
            await WaitForConnectAttemptsAsync(logger, socketPath, expectedAttempts: 2).DefaultTimeout();

            // The overlapping scan must find nothing to do. Were it to re-select the claimed socket it
            // would start a second connect loop and this await would hang, because those retry delays
            // also run on the fake clock and nothing is advancing it.
            await monitor.ScanAsync().DefaultTimeout();
            Assert.Equal(2, CountConnectAttempts(logger, socketPath));

            await PumpUntilCompletedAsync(claimingScan, timeProvider).DefaultTimeout();
            Assert.Equal(2, CountConnectAttempts(logger, socketPath));
        }
        finally
        {
            homeDirectory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Waits until <paramref name="expectedAttempts"/> connect attempts have been made against
    /// <paramref name="socketPath"/>, failing with the captured log rather than hanging if they never arrive.
    /// </summary>
    private static async Task WaitForConnectAttemptsAsync(CapturingLogger<AuxiliaryBackchannelMonitor> logger, string socketPath, int expectedAttempts)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (CountConnectAttempts(logger, socketPath) < expectedAttempts)
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail(
                    $"Timed out waiting for {expectedAttempts} connect attempt(s) on '{socketPath}'. " +
                    $"Saw {CountConnectAttempts(logger, socketPath)}. Captured log:{Environment.NewLine}" +
                    string.Join(Environment.NewLine, logger.Entries.Select(entry => $"  [{entry.Level}/{entry.EventId}] {entry.Message}")));
            }

            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    private static int CountConnectAttempts(CapturingLogger<AuxiliaryBackchannelMonitor> logger, string socketPath)
        => logger.Entries.Count(entry =>
            entry.EventId == AuxiliaryBackchannelMonitor.ConnectingToSocketEvent &&
            entry.Message.Contains(socketPath, StringComparison.Ordinal));

    /// <summary>
    /// Creates a stand-in home directory whose generated socket paths fit the platform's AF_UNIX byte limit.
    /// </summary>
    /// <remarks>
    /// The path the monitor ends up binding against is <c>{home}/.aspire/cli/bch/{19 chars}.{pid}</c>,
    /// which adds a fixed ~45 bytes on top of the home directory. macOS allows only 104 bytes for the
    /// whole path and its per-user temp root (<c>/var/folders/&lt;2&gt;/&lt;30&gt;/T</c>) already spends 48,
    /// so the prefix here is kept to a single character to stay inside the budget. Lengthening it puts
    /// the generated path over the limit on macOS and silently skips every test that calls this.
    /// </remarks>
    private static DirectoryInfo CreateSocketSafeHomeDirectory() => Directory.CreateTempSubdirectory("a");

    /// <summary>
    /// Builds a socket path under <paramref name="homeDirectory"/> whose embedded PID belongs to a
    /// process that is definitely alive, so the monitor is never permitted to delete the file.
    /// </summary>
    /// <remarks>
    /// The name is composed by hand rather than through <c>ComputeSocketPathFromAppHostId</c> because
    /// that helper throws on an over-long path, and whether the path fits is exactly what the skip below
    /// needs to decide. Callers bind a real AF_UNIX socket here: connecting to a regular file fails with
    /// ENOTSOCK rather than ECONNREFUSED and would take a different code path entirely.
    /// </remarks>
    private static string CreateLiveOwnerSocketPath(DirectoryInfo homeDirectory)
    {
        var backchannelsDirectory = BackchannelConstants.GetBackchannelsDirectory(homeDirectory.FullName);
        Directory.CreateDirectory(backchannelsDirectory);

        var appHostId = BackchannelConstants.ComputeAppHostId(Path.Combine(homeDirectory.FullName, "MyApp.AppHost.csproj"));
        var socketPath = Path.Combine(backchannelsDirectory, $"{appHostId}a1b2C3d4.{Environment.ProcessId}");
        Assert.SkipWhen(
            BackchannelConstants.GetSocketPathByteCountIncludingNull(socketPath) > BackchannelConstants.GetMaxSocketPathBytesIncludingNull(),
            $"The temp directory is too long to host an AF_UNIX socket on this platform: '{socketPath}'.");

        return socketPath;
    }

    /// <summary>
    /// Drives <paramref name="task"/> to completion while advancing <paramref name="timeProvider"/>,
    /// which the monitor's connect retry loop uses for both its elapsed-time budget and its delays.
    /// </summary>
    private static async Task PumpUntilCompletedAsync(Task task, FakeTimeProvider timeProvider)
    {
        while (!task.IsCompleted)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));

            // Yield on the real clock so the retry loop can observe the advance and register its next delay.
            await Task.Delay(1).ConfigureAwait(false);
        }

        await task.ConfigureAwait(false);
    }

    private static CliExecutionContext CreateExecutionContext(DirectoryInfo homeDirectory, LogLevel? consoleLogLevel = null)
        => new(
            workingDirectory: homeDirectory,
            hivesDirectory: homeDirectory,
            cacheDirectory: homeDirectory,
            sdksDirectory: homeDirectory,
            logsDirectory: new DirectoryInfo(Path.Combine(homeDirectory.FullName, "logs")),
            logFilePath: Path.Combine(homeDirectory.FullName, "test.log"),
            identityChannel: "local",
            consoleLogLevel: consoleLogLevel,
            homeDirectory: homeDirectory);

    private static async Task<(bool Success, string FailureReason)> TryEnableWindowsCaseSensitivityAsync(
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "fsutil.exe",
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("file");
        startInfo.ArgumentList.Add("setCaseSensitiveInfo");
        startInfo.ArgumentList.Add(directoryPath);
        startInfo.ArgumentList.Add("enable");

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (false, "fsutil.exe did not start.");
            }

            // Read both streams concurrently because fsutil output can otherwise fill one redirected
            // pipe while the test is waiting for the process to exit.
            var standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var standardErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var standardOutput = await standardOutputTask;
            var standardError = await standardErrorTask;

            return process.ExitCode == 0
                ? (true, string.Empty)
                : (false, $"fsutil.exe exited with code {process.ExitCode}. {standardOutput} {standardError}".Trim());
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }

    private sealed class AlwaysEqualStringComparer : StringComparer
    {
        public static AlwaysEqualStringComparer Instance { get; } = new();

        public override int Compare(string? x, string? y) => 0;

        public override bool Equals(string? x, string? y) => true;

        public override int GetHashCode(string obj) => 0;
    }

    private sealed class NeverEqualStringComparer : StringComparer
    {
        public static NeverEqualStringComparer Instance { get; } = new();

        public override int Compare(string? x, string? y) => string.CompareOrdinal(x, y);

        public override bool Equals(string? x, string? y) => false;

        public override int GetHashCode(string obj) => 0;
    }
}
