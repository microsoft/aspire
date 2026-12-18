// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias WatchHost;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using WatchHost::Aspire.Hosting.Dotnet.WatchHost;
using WatchHost::Aspire.Shared;

namespace Aspire.Hosting.Dotnet.Tests.WatchHost;

public class ServerHostTests(ITestOutputHelper outputHelper)
{
    private const string CleanupMarkerVariable = "ASPIRE_DOTNET_WATCH_CLEANUP_MARKER";
    private const string ShutdownGraceVariable = "ASPIRE_DOTNET_WATCH_SERVER_SHUTDOWN_GRACE_MS";
    private const string CleanupMarkerContent = "contained-cleanup-complete";
    private const string ServerUsage = "dotnet-watch server: usage: server -- <executable> [arguments]";

    [Theory]
    [InlineData("", "usage: Aspire.Hosting.Dotnet.WatchHost.dll proxy|server ...")]
    [InlineData("watch", "usage: Aspire.Hosting.Dotnet.WatchHost.dll proxy|server ...")]
    [InlineData("server", ServerUsage)]
    [InlineData("server --", ServerUsage)]
    [InlineData("server dotnet", ServerUsage)]
    public async Task InvalidCommandLineExitsWithUsage(string commandLine, string expectedError)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");

        using var host = WatchHostProcess.Start(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries), new() { [CleanupMarkerVariable] = marker });

        Assert.Equal(64, await host.WaitForExitAsync());
        Assert.Empty(host.OutputLines);
        Assert.Equal([expectedError], host.ErrorLines);

        // The server command started nothing, so nothing can be left to clean up.
        Assert.Equal(expectedError == ServerUsage, File.Exists(marker));
    }

    [Fact]
    public async Task MissingWatcherExitsWithLaunchFailure()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");

        using var host = WatchHostProcess.Start(["server", "--", Path.Combine(workspace.Path, "missing-watcher")], new() { [CleanupMarkerVariable] = marker });

        Assert.Equal(69, await host.WaitForExitAsync());
        Assert.Empty(host.OutputLines);
        Assert.Equal("dotnet-watch server: the watcher process did not start or did not report its completion.", host.ErrorLines[^1]);
        Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task PassesTheWatcherExitCodeAndOutputThrough(int exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");

        using var host = WatchHostProcess.Start(
            ["server", "--", .. WatchHostProcess.FakeWatcher("echo", exitCode.ToString(CultureInfo.InvariantCulture), "watcher output")],
            new() { [CleanupMarkerVariable] = marker });

        Assert.Equal(exitCode, await host.WaitForExitAsync());

        // Standard input is redirected and already at its end, so the watcher can neither read a console nor block.
        Assert.Equal(["stdin:True:0", "watcher output"], host.OutputLines);

        // Of the supervisor's records, only warnings reach the output, such as a non-zero exit.
        var errorLines = host.ErrorLines;
        Assert.Equal("error:watcher output", errorLines[0]);
        Assert.Equal(exitCode == 0 ? 1 : 2, errorLines.Length);
        if (exitCode != 0)
        {
            Assert.Matches(@"^dotnet-watch server: Process supervisor \d+: Supervised command '.+' exited with code 7\.$", errorLines[1]);
        }

        Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));

        // The supervisor reported the exit code through a file next to the marker, which is gone again.
        Assert.Equal([marker], Directory.GetFileSystemEntries(workspace.Path));
    }

    [Fact]
    public async Task SupervisorStartsDespiteARestrictiveRollForwardVariable()
    {
        // Disable binds only to the exact runtime version that the host and the fake watcher were built against, 10.0.0,
        // which machines with serviced runtimes do not have. The host and the watcher are started with --roll-forward,
        // which takes precedence over the variable, and the supervisor's re-execution of the host must be too.
        using var host = WatchHostProcess.Start(
            ["server", "--", WatchHostProcess.DotnetExecutablePath, "exec", "--roll-forward", "Major", WatchHostProcess.FakeWatcherPath, "exit", "7"],
            new() { ["DOTNET_ROLL_FORWARD"] = "Disable" });

        Assert.Equal(7, await host.WaitForExitAsync());
    }

    [Fact]
    public async Task NonAsciiOutputRoundTrips()
    {
        const string text = "héllo wörld ✓ 日本語 😀";

        using var host = WatchHostProcess.Start(["server", "--", .. WatchHostProcess.FakeWatcher("echo", "0", text)]);

        Assert.Equal(0, await host.WaitForExitAsync());
        Assert.Equal(["stdin:True:0", text], host.OutputLines);
        Assert.Equal([$"error:{text}"], host.ErrorLines);
    }

    [Fact]
    public async Task StopEndsTheWatcherTreeAfterTheGracePeriod()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var identities = workspace.CreateDirectory("identities").FullName;

        // The fake watcher ignores the stop request, as the watcher does for web projects, and has a worker child of
        // its own.
        using var host = WatchHostProcess.Start(
            ["server", "--", .. WatchHostProcess.FakeWatcher("tree", identities)],
            new() { [CleanupMarkerVariable] = marker, [ShutdownGraceVariable] = "200" });
        var watcher = await ProcessIdentity.ReadAsync(Path.Combine(identities, "target.id"));
        var worker = await ProcessIdentity.ReadAsync(Path.Combine(identities, "worker.id"));
        try
        {
            await host.StopAsync();

            await host.WaitForFileAsync(marker);
            AssertNotRunning(watcher, worker);

            Assert.Equal(0, await host.WaitForExitAsync());
            Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
            Assert.Empty(host.OutputLines);
            Assert.Equal(["dotnet-watch server: stopping the watcher; its process tree ends unless it exits within 200 ms."], host.ErrorLines);
        }
        finally
        {
            watcher.KillIfRunning();
            worker.KillIfRunning();
        }
    }

    [Fact]
    public async Task WatcherExitEndsTheRestOfItsTreeBeforeTheMarker()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var identities = workspace.CreateDirectory("identities").FullName;

        // The fake watcher exits on its own and leaves its worker child running.
        using var host = WatchHostProcess.Start(
            ["server", "--", .. WatchHostProcess.FakeWatcher("tree", identities, "3")],
            new() { [CleanupMarkerVariable] = marker });
        var watcher = await ProcessIdentity.ReadAsync(Path.Combine(identities, "target.id"));
        var worker = await ProcessIdentity.ReadAsync(Path.Combine(identities, "worker.id"));
        try
        {
            await host.WaitForFileAsync(marker);
            AssertNotRunning(watcher, worker);

            Assert.Equal(3, await host.WaitForExitAsync());
            Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
        }
        finally
        {
            watcher.KillIfRunning();
            worker.KillIfRunning();
        }
    }

    [Fact]
    public async Task StopLetsTheWatcherExitDuringTheGracePeriod()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var identities = workspace.CreateDirectory("identities").FullName;
        using var host = WatchHostProcess.Start(
            ["server", "--", .. WatchHostProcess.FakeWatcher("cooperative-exit", identities)],
            new() { [CleanupMarkerVariable] = marker, [ShutdownGraceVariable] = "600000" });
        var watcher = await ProcessIdentity.ReadAsync(Path.Combine(identities, "target.id"));
        try
        {
            await host.StopAsync();
            await host.WaitForErrorLineAsync("dotnet-watch server: stopping the watcher; its process tree ends unless it exits within 600000 ms.");

            // The watcher is asked to exit only once the grace period has begun, so it exits cleanly only if the host
            // waits for it instead of ending its tree.
            await File.WriteAllTextAsync(Path.Combine(identities, "exit-request"), "");

            await host.WaitForFileAsync(marker);
            AssertNotRunning(watcher);

            Assert.Equal(0, await host.WaitForExitAsync());
            Assert.Equal("clean", await File.ReadAllTextAsync(Path.Combine(identities, "clean-exit")));
            Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
        }
        finally
        {
            watcher.KillIfRunning();
        }
    }

    [Fact]
    public async Task StopRequestDoesNotReachTheWatcher()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var identities = workspace.CreateDirectory("identities").FullName;

        // The fake watcher keeps the default handling of stop signals, as the watcher does without web projects. A stop
        // request that reached it would end it at once, and its tree with it, before the grace period. On Windows the
        // request is a console control event, which reaches every process attached to the host's console.
        using var host = WatchHostProcess.Start(
            ["server", "--", .. WatchHostProcess.FakeWatcher("--default-stop-signals", "cooperative-exit", identities)],
            new() { [CleanupMarkerVariable] = marker, [ShutdownGraceVariable] = "600000" });
        var watcher = await ProcessIdentity.ReadAsync(Path.Combine(identities, "target.id"));
        try
        {
            await host.StopAsync();
            await host.WaitForErrorLineAsync("dotnet-watch server: stopping the watcher; its process tree ends unless it exits within 600000 ms.");

            // Only a watcher that the stop request left running can still exit cleanly.
            await File.WriteAllTextAsync(Path.Combine(identities, "exit-request"), "");

            await host.WaitForFileAsync(marker);
            AssertNotRunning(watcher);

            Assert.Equal(0, await host.WaitForExitAsync());
            Assert.Equal("clean", await File.ReadAllTextAsync(Path.Combine(identities, "clean-exit")));
            Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
        }
        finally
        {
            watcher.KillIfRunning();
        }
    }

    [Fact]
    public async Task KilledHostTakesTheWatcherTreeWithIt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var identities = workspace.CreateDirectory("identities").FullName;
        using var host = WatchHostProcess.Start(["server", "--", .. WatchHostProcess.FakeWatcher("tree", identities)], new() { [CleanupMarkerVariable] = marker });
        var watcher = await ProcessIdentity.ReadAsync(Path.Combine(identities, "target.id"));
        var worker = await ProcessIdentity.ReadAsync(Path.Combine(identities, "worker.id"));
        try
        {
            // A killed host cannot clean up: the supervisor notices that its owner is gone and ends the tree.
            host.Kill();

            await host.WaitForExitAsync();
            await watcher.WaitForExitAsync();
            await worker.WaitForExitAsync();
            Assert.False(File.Exists(marker));
        }
        finally
        {
            watcher.KillIfRunning();
            worker.KillIfRunning();
        }
    }

    [Fact]
    public async Task WatcherEnvironmentHasNoPrivateVariables()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        using var host = WatchHostProcess.Start(["server", "--", .. WatchHostProcess.FakeWatcher("dump-env", "ASPIRE_")], new()
        {
            [CleanupMarkerVariable] = Path.Combine(workspace.Path, "cleanup"),
            ["ASPIRE_DOTNET_WATCH_FORWARD_ENV"] = """["APPLICATION_SETTING"]""",
            ["ASPIRE_DOTNET_WATCH_TOOL_PATH"] = "/tools/watch",
            ["Aspire_Dotnet_Watch_Mixed_Case"] = "private",
            ["ASPIRE_DOTNET_WATCHER"] = "kept",
            ["ASPIRE_TEST_SETTING"] = "kept",
        });

        Assert.Equal(0, await host.WaitForExitAsync());
        Assert.Equal(["ASPIRE_DOTNET_WATCHER=kept", "ASPIRE_TEST_SETTING=kept"], host.OutputLines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupFailureExitsWithoutMarker(bool stopRequested)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        using var stop = new CancellationTokenSource();
        var cleanupFailure = new TimeoutException("Process group 4242 still exists after cleanup timeout 00:00:05.");
        var waitError = CreateWaitError(stopRequested, stop.Token, cleanupFailure);
        var factory = new TestWatcherProcessFactory
        {
            ReportedExitCode = 0,
            OnWait = stopRequested ? stop.Cancel : null,
            WaitError = waitError,
            DisposeError = cleanupFailure,
        };
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, processTreeCounter: null, new WorkspaceStorage(workspace), TextWriter.Null, error, stop.Token);

        Assert.Equal(71, exitCode);
        Assert.Equal(
            [
                $"dotnet-watch server: {waitError.Message}",
                $"dotnet-watch server: could not verify that the watcher's process tree has exited: {cleanupFailure.Message}"
            ],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        // No marker, and the exit code report next to it is deleted too.
        Assert.Empty(Directory.GetFileSystemEntries(workspace.Path));
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public async Task CleanupVerifiedOnDisposalWritesMarker(bool stopRequested, int expectedExitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        using var stop = new CancellationTokenSource();
        var factory = new TestWatcherProcessFactory
        {
            ReportedExitCode = 5,
            OnWait = stopRequested ? stop.Cancel : null,
            WaitError = CreateWaitError(stopRequested, stop.Token, new TimeoutException("Process group 4242 still exists after cleanup timeout 00:00:05.")),
        };

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, processTreeCounter: null, new WorkspaceStorage(workspace), TextWriter.Null, new StringWriter(), stop.Token);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitCodeReportIsPrivateAndDeletedAfterTheRun(bool withMarker)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var runDirectory = workspace.CreateDirectory("run").FullName;
        var marker = Path.Combine(runDirectory, "server-1.cleanup");
        var factory = new TestWatcherProcessFactory { ReportedExitCode = 5 };

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"],
            name => withMarker && name == CleanupMarkerVariable ? marker : null,
            factory,
            processTreeCounter: null,
            new WorkspaceStorage(workspace),
            TextWriter.Null,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(5, exitCode);
        if (withMarker)
        {
            // Next to the marker, in the caller's private run directory, named after the marker.
            Assert.Equal(marker + ".exit-code", factory.CompletionPath);
            Assert.Equal([marker], Directory.GetFileSystemEntries(runDirectory));
        }
        else
        {
            // In a private temporary directory, which is deleted with the report.
            Assert.Equal("exit-code", Path.GetFileName(factory.CompletionPath));
            Assert.StartsWith("aspire-watch-host-", Path.GetFileName(Path.GetDirectoryName(factory.CompletionPath)));
            Assert.Equal([runDirectory], Directory.GetFileSystemEntries(workspace.Path));
            Assert.Empty(Directory.GetFileSystemEntries(runDirectory));
        }
    }

    [Fact]
    public async Task StaleExitCodeReportIsNotRead()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");

        // Left by an earlier server for the same marker that was killed after its watcher had exited.
        await File.WriteAllTextAsync(marker + ".exit-code", "3");

        // This watcher's supervisor reports nothing.
        var factory = new TestWatcherProcessFactory();
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, processTreeCounter: null, new WorkspaceStorage(workspace), TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(69, exitCode);
        Assert.Equal(
            ["dotnet-watch server: the watcher process did not start or did not report its completion."],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal([marker], Directory.GetFileSystemEntries(workspace.Path));
    }

    [Fact]
    public async Task ExistingCleanupMarkerIsRefusedBeforeAnythingStarts()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");

        // An earlier server's marker would otherwise confirm this server's cleanup at once.
        await File.WriteAllTextAsync(marker, "earlier server");
        var factory = new TestWatcherProcessFactory { ReportedExitCode = 0 };
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, processTreeCounter: null, new WorkspaceStorage(workspace), TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(64, exitCode);
        Assert.Null(factory.CompletionPath);
        Assert.Equal(
            [$"dotnet-watch server: the cleanup marker '{marker}' already exists; each server needs a marker that does not exist yet."],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal([marker], Directory.GetFileSystemEntries(workspace.Path));
        Assert.Equal("earlier server", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task ProcessCountingFailureExitsBeforeStartingTheWatcher()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var factory = new TestWatcherProcessFactory();
        var counter = new TestProcessTreeCounter { StartError = new Win32Exception(5, "AssignProcessToJobObject failed with Win32 error 5: Access is denied.") };
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, counter, new WorkspaceStorage(workspace), TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(69, exitCode);
        Assert.Null(factory.CompletionPath);
        Assert.Equal(
            ["dotnet-watch server: could not count the processes that it starts: AssignProcessToJobObject failed with Win32 error 5: Access is denied."],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        // No process was started, so none can be left.
        Assert.Equal(CleanupMarkerContent, await File.ReadAllTextAsync(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessesLeftAfterCleanupExitWithoutMarker(bool withMarker)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var factory = new TestWatcherProcessFactory { ReportedExitCode = 0 };
        var counter = new TestProcessTreeCounter { RunningAfterWait = 2 };
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"],
            name => withMarker && name == CleanupMarkerVariable ? marker : null,
            factory,
            counter,
            new WorkspaceStorage(workspace),
            TextWriter.Null,
            error,
            CancellationToken.None);

        // The same exit code without a marker, so that it means the same either way.
        Assert.Equal(71, exitCode);

        // The wait has the same bound as the tree's own cleanup.
        var timeout = new ChildProcessOptions().TerminationTimeout;
        Assert.Equal(timeout, counter.WaitTimeout);
        Assert.Equal(
            [$"dotnet-watch server: could not verify that the watcher's process tree has exited: 2 of its processes still running after {(long)timeout.TotalMilliseconds} ms."],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        // No marker, and the exit code report is deleted.
        Assert.Empty(Directory.GetFileSystemEntries(workspace.Path));
    }

    [Fact]
    public async Task FailureToCountRemainingProcessesExitsWithoutMarker()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var marker = Path.Combine(workspace.Path, "cleanup");
        var factory = new TestWatcherProcessFactory { ReportedExitCode = 0 };
        var counter = new TestProcessTreeCounter { WaitError = new Win32Exception(6, "QueryInformationJobObject failed with Win32 error 6: The handle is invalid.") };
        var error = new StringWriter();

        var exitCode = await ServerHost.RunAsync(
            ["--", "watcher"], name => name == CleanupMarkerVariable ? marker : null, factory, counter, new WorkspaceStorage(workspace), TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(71, exitCode);
        Assert.Equal(
            ["dotnet-watch server: could not verify that the watcher's process tree has exited: QueryInformationJobObject failed with Win32 error 6: The handle is invalid."],
            error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(Directory.GetFileSystemEntries(workspace.Path));
    }

    [Fact]
    public void SupervisorRunsTheHostWithItsRollForwardPolicy()
    {
        var startInfo = new ProcessStartInfo(WatchHostProcess.DotnetExecutablePath)
        {
            ArgumentList = { WatchHostProcess.HostPath, "server", "--", "dotnet", "exec", "watcher.dll" }
        };

        ServerHost.ApplyHostRollForward(startInfo, WatchHostProcess.HostPath);

        Assert.Equal(WatchHostProcess.DotnetExecutablePath, startInfo.FileName);
        Assert.Equal(["exec", "--roll-forward", "Major", WatchHostProcess.HostPath, "server", "--", "dotnet", "exec", "watcher.dll"], startInfo.ArgumentList);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupervisorKeepsOtherCommands(bool runByDotnet)
    {
        // A command that is not dotnet, and dotnet running another application.
        var startInfo = runByDotnet
            ? new ProcessStartInfo(WatchHostProcess.DotnetExecutablePath) { ArgumentList = { WatchHostProcess.FakeWatcherPath, "exit", "0" } }
            : new ProcessStartInfo(Path.ChangeExtension(WatchHostProcess.HostPath, null)) { ArgumentList = { WatchHostProcess.HostPath, "server" } };
        string[] arguments = [.. startInfo.ArgumentList];

        ServerHost.ApplyHostRollForward(startInfo, WatchHostProcess.HostPath);

        Assert.Equal(arguments, startInfo.ArgumentList);
    }

    [Theory]
    [InlineData(null, 1500)]
    [InlineData("250", 250)]
    [InlineData("0", 0)]
    [InlineData("-5", 1500)]
    [InlineData("soon", 1500)]
    public void ShutdownGraceOverrideFallsBackToTheDefault(string? value, int expectedMilliseconds)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), ServerHost.GetShutdownGrace(value));
    }

    // Checked once, the moment the cleanup marker exists: it promises that no process of the watcher's tree is left.
    private static void AssertNotRunning(params ProcessIdentity[] processes) =>
        Assert.All(processes, process =>
            Assert.False(process.IsRunning, $"Process {process.ProcessId} was still running when the cleanup marker appeared."));

    // The exceptions ChildProcess throws when it cannot verify the tree's cleanup: after the watcher exited on its own,
    // or after a stop request, together with the cancellation.
    private static Exception CreateWaitError(bool stopRequested, CancellationToken stopToken, TimeoutException cleanupFailure) =>
        stopRequested
            ? new AggregateException("Cancelled execution of watcher could not complete shutdown.", new OperationCanceledException(stopToken), cleanupFailure)
            : cleanupFailure;

    /// <summary>
    /// Creates watcher processes that report an exit code and fail as configured, in place of real process trees.
    /// </summary>
    private sealed class TestWatcherProcessFactory : IChildProcessFactory
    {
        public int? ReportedExitCode { get; init; }

        // Runs when the host waits for the watcher, for example to request a stop while the watcher runs.
        public Action? OnWait { get; init; }

        public Exception? WaitError { get; init; }

        public Exception? DisposeError { get; init; }

        // The file through which the host asked the supervisor to report the watcher's exit code.
        public string? CompletionPath { get; private set; }

        public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
        {
            CompletionPath = options.CompletionPath;
            return new TestWatcherProcess(this, startInfo, options);
        }

        private sealed class TestWatcherProcess(TestWatcherProcessFactory factory, ProcessStartInfo startInfo, ChildProcessOptions options) : IChildProcess
        {
            public string FileName => startInfo.FileName;

            public IReadOnlyList<string> Arguments => startInfo.ArgumentList;

            public IReadOnlyDictionary<string, string?> EnvironmentVariables => new ReadOnlyDictionary<string, string?>(startInfo.Environment);

            public int ProcessId => 4242;

            public DateTimeOffset? StartTime => null;

            public bool HasExited => true;

            public int ExitCode => factory.ReportedExitCode ?? 0;

            public Task<bool> StartAsync(CancellationToken cancellationToken) => Task.FromResult(true);

            // Like the supervisor, report the watcher's exit code through the completion path, then fail if configured.
            public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
            {
                factory.OnWait?.Invoke();
                if (factory.ReportedExitCode is { } exitCode)
                {
                    await File.WriteAllTextAsync(options.CompletionPath!, exitCode.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                }

                return factory.WaitError is { } error ? throw error : ExitCode;
            }

            public void Kill(bool entireProcessTree)
            {
            }

            public ValueTask DisposeAsync() => factory.DisposeError is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Counts the watcher's processes as configured, in place of the Windows job object, which would count every process
    /// that the test host starts.
    /// </summary>
    private sealed class TestProcessTreeCounter : IProcessTreeCounter
    {
        public Exception? StartError { get; init; }

        // The counted processes that are still running when the wait ends.
        public int RunningAfterWait { get; init; }

        public Exception? WaitError { get; init; }

        public TimeSpan? WaitTimeout { get; private set; }

        public void StartCounting()
        {
            if (StartError is not null)
            {
                throw StartError;
            }
        }

        public Task<int> WaitForExitAsync(TimeSpan timeout)
        {
            WaitTimeout = timeout;
            return WaitError is { } error ? Task.FromException<int>(error) : Task.FromResult(RunningAfterWait);
        }
    }

    /// <summary>
    /// Allocates the watch host's temporary directories in the test's workspace.
    /// </summary>
    private sealed class WorkspaceStorage(TemporaryWorkspace workspace) : ITemporaryStorage
    {
        public string GetTempPath() => workspace.Path;

        public string GetTempFileName()
        {
            var path = Path.Combine(workspace.Path, Path.GetRandomFileName());
            File.Create(path).Dispose();
            return path;
        }

        public DirectoryInfo CreateTempSubdirectory(string? prefix = null) => workspace.CreateDirectory($"{prefix}{Guid.NewGuid():N}");
    }
}
