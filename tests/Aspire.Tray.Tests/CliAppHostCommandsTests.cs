// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class CliAppHostCommandsTests
{
    public TestContext TestContext { get; set; } = null!;

    public static bool SupportsShell => !OperatingSystem.IsWindows();

    [TestMethod]
    public void StopPreservesTheDiscoveredSourcePathCasing()
    {
        var path = Path.GetFullPath(Path.Combine("MyWorktree", "Shop.AppHost", "AppHost.cs"));
        var host = new AppHostInfo(path, 42, null) { ProcessStartTimeUnixMilliseconds = 1000 };

        var startInfo = CliAppHostCommands.CreateStopStartInfo(Path.GetFullPath("aspire"), host.Id);

        Assert.AreSequenceEqual(Arguments(new AppHostId(path, 42, 1000)), startInfo.ArgumentList);
    }

    [TestMethod]
    public void StopAlwaysSuppliesExactIdentityAndUsesNoShell()
    {
        var executable = Path.GetFullPath("cli path/aspire");
        var host = Host();
        var startInfo = CliAppHostCommands.CreateStopStartInfo(executable, host);

        Assert.AreEqual(executable, startInfo.FileName);
        Assert.AreSequenceEqual(Arguments(host), startInfo.ArgumentList);
        Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), startInfo.WorkingDirectory);
        Assert.IsFalse(startInfo.UseShellExecute);
        Assert.IsTrue(startInfo.CreateNoWindow);
        Assert.IsTrue(startInfo.RedirectStandardOutput);
        Assert.IsTrue(startInfo.RedirectStandardError);
        Assert.IsTrue(startInfo.RedirectStandardInput);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void StopRejectsInvalidPid(int pid)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            CliAppHostCommands.CreateStopStartInfo(Path.GetFullPath("aspire"), Host() with { AppHostPid = pid }));
    }

    [TestMethod]
    public void StopRejectsRelativePaths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => CliAppHostCommands.CreateStopStartInfo("aspire", Host()));
        Assert.ThrowsExactly<ArgumentException>(() =>
            CliAppHostCommands.CreateStopStartInfo(Path.GetFullPath("aspire"), Host() with { AppHostPath = "apphost.cs" }));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(0L)]
    [DataRow(-1L)]
    public void StopNeverFallsBackToPidOnlyIdentity(long? startedAt)
    {
        Assert.ThrowsExactly<ArgumentException>(() => CliAppHostCommands.CreateStopStartInfo(
            Path.GetFullPath("aspire"), Host() with { ProcessStartTimeUnixMilliseconds = startedAt }));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow(0)]
    [DataRow(17)]
    public async Task StopDrainsBothPipesAndPreservesTypedOutcomeAndExitCode(int exitCode)
    {
        var outcome = exitCode == 0 ? "stopped" : "stop_failed";
        using var cli = new FixtureCli($$"""
            printf '{"version":1,"outcome":"{{outcome}}","exitCode":{{exitCode}},"padding":"'
            i=0
            while [ "$i" -lt 4096 ]; do
                printf '%080d' "$i"
                printf '%080d\n' "$i" >&2
                i=$((i + 1))
            done
            printf '"}\n'
            exit {{exitCode}}
            """);
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30));
        var host = Host();

        Assert.AreEqual(new StopResult(exitCode == 0 ? StopOutcome.Stopped : StopOutcome.Failed, exitCode),
            await commands.StopAsync(host, TestContext.CancellationToken));
        Assert.AreSequenceEqual(Arguments(host), cli.ReadArguments());
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task CancellationTerminatesOnlyTheOwnedCliChild()
    {
        using var cli = new FixtureCli("exec /bin/sleep 60");
        using var otherCli = new FixtureCli("exec /bin/sleep 60");
        using var otherProcess = Process.Start(CliProcess.CreateStartInfo(otherCli.Path))
            ?? throw new InvalidOperationException("The other fixture process could not be started.");
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30));
        var task = commands.StopAsync(Host(), shutdown.Token);
        try
        {
            var pid = await cli.WaitForPidAsync(TestContext.CancellationToken);
            using var process = Process.GetProcessById(pid);
            await shutdown.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(() => task);
            Assert.IsTrue(process.HasExited);
            Assert.IsFalse(otherProcess.HasExited);
        }
        finally
        {
            try
            {
                await shutdown.CancelAsync();
                try
                {
                    await task.ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                }
            }
            finally
            {
                await CliProcess.TerminateOwnedChildAsync(otherProcess);
            }
        }
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task TimeoutReportsUncertainShutdownAndCleansUpTheChild()
    {
        using var cli = new FixtureCli("exec /bin/sleep 60");
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(5));
        var task = commands.StopAsync(Host(), TestContext.CancellationToken);
        var pid = await cli.WaitForPidAsync(TestContext.CancellationToken);
        using var process = Process.GetProcessById(pid);

        Assert.AreEqual(new StopResult(StopOutcome.TimedOut, null), await task.ConfigureAwait(true));
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow("exit 0")]
    [DataRow("printf 'Stopped successfully\\n'")]
    [DataRow("printf '{\"version\":2,\"outcome\":\"stopped\",\"exitCode\":0}\\n'")]
    [DataRow("printf '{\"version\":1,\"outcome\":\"stopped\",\"exitCode\":0}\\n'; exit 7")]
    [DataRow("printf '{\"version\":1,\"outcome\":\"stopped\",\"exitCode\":0}\\n{\"version\":1,\"outcome\":\"stopped\",\"exitCode\":0}\\n'")]
    public async Task InvalidOutputIsNotSuccessfulEvenWhenTheProcessExitsZero(string script)
    {
        using var cli = new FixtureCli(script);
        var result = await new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30))
            .StopAsync(Host(), TestContext.CancellationToken);
        Assert.AreEqual(StopOutcome.Incompatible, result.Outcome);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task SuccessPayloadStillRequiresTheCliProcessToExit()
    {
        using var cli = new FixtureCli("""
            printf '{"version":1,"outcome":"stopped","exitCode":0}\n'
            exec 1>&-
            exec /bin/sleep 60
            """);
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(2));
        var task = commands.StopAsync(Host(), TestContext.CancellationToken);
        using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));

        Assert.AreEqual(new StopResult(StopOutcome.TimedOut, null), await task.ConfigureAwait(true));
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow("not_found", "NotFound")]
    [DataRow("ambiguous", "Ambiguous")]
    [DataRow("identity_mismatch", "IdentityMismatch")]
    [DataRow("identity_unavailable", "IdentityUnavailable")]
    public async Task StructuredFailuresDoNotRequireParsingDiagnosticText(string outcome, string expected)
    {
        using var cli = new FixtureCli($$"""
            printf 'Localized diagnostic text is not the contract\n' >&2
            printf '{"version":1,"outcome":"{{outcome}}","exitCode":7}\n'
            exit 7
            """);
        var result = await new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30))
            .StopAsync(Host(), TestContext.CancellationToken);
        Assert.AreEqual(expected, result.Outcome.ToString());
        Assert.AreEqual(7, result.ExitCode);
    }

    [TestMethod]
    public async Task CanceledRequestDoesNotStartTheCli()
    {
        var commands = new CliAppHostCommands(Path.GetFullPath("does-not-exist"), TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<OperationCanceledException>(() => commands.StopAsync(Host(), new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public void StopRequiresAFinitePositiveTimeout()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CliAppHostCommands(Path.GetFullPath("aspire"), TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CliAppHostCommands(Path.GetFullPath("aspire"), Timeout.InfiniteTimeSpan));
    }

    [TestMethod]
    public void StartUsesConfiguredExecutableAndExplicitArgumentsWithoutAShell()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("project with spaces & apostrophe's/apphost.cs");
        var executable = Path.GetFullPath("configured cli path/aspire");

        var info = CliAppHostCommands.CreateStartStartInfo(executable, appHost);

        Assert.AreEqual(executable, info.FileName);
        Assert.AreSequenceEqual(["start", "--apphost", appHost, "--non-interactive", "--nologo"], info.ArgumentList);
        Assert.AreEqual(Path.GetDirectoryName(appHost), info.WorkingDirectory);
        Assert.IsFalse(info.UseShellExecute);
        Assert.IsTrue(info.CreateNoWindow);
        Assert.IsTrue(info.RedirectStandardInput);
        Assert.IsTrue(info.RedirectStandardOutput);
        Assert.IsTrue(info.RedirectStandardError);
    }

    [TestMethod]
    public async Task StartRequiresAnExistingAbsoluteFileAndDoesNotLaunchForMissingPaths()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("apphost.cs");
        var commands = new CliAppHostCommands(Path.GetFullPath("missing-cli"), TimeSpan.FromSeconds(60));
        Assert.ThrowsExactly<ArgumentException>(() => CliAppHostCommands.CreateStartStartInfo("aspire", appHost));
        Assert.ThrowsExactly<ArgumentException>(() => CliAppHostCommands.CreateStartStartInfo(Path.GetFullPath("aspire"), "apphost.cs"));
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            CliAppHostCommands.CreateStartStartInfo(Path.GetFullPath("aspire"), Path.GetDirectoryName(appHost)!));
        File.Delete(appHost);

        Assert.AreEqual(new StartResult(StartOutcome.NotFound, null),
            await commands.StartAsync(appHost, TestContext.CancellationToken));
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    [DataRow(0)]
    [DataRow(17)]
    public async Task StartDrainsBothStreamsWithoutParsingOrExposingDiagnostics(int exitCode)
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("project with spaces & apostrophe's/apphost.cs");
        using var cli = new FixtureCli($$"""
            i=0
            while [ "$i" -lt 4096 ]; do
                printf 'https://localhost/?token=private%080d\n' "$i"
                printf 'localized error with private credentials %080d\n' "$i" >&2
                i=$((i + 1))
            done
            exit {{exitCode}}
            """);
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30));

        var result = await commands.StartAsync(appHost, TestContext.CancellationToken);

        Assert.AreEqual(new StartResult(exitCode == 0 ? StartOutcome.Started : StartOutcome.Failed, exitCode), result);
        Assert.AreSequenceEqual(["start", "--apphost", appHost, "--non-interactive", "--nologo"], cli.ReadArguments());
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task StartCancellationTerminatesOnlyCliAndLeavesDetachedAppHostRunning()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("apphost.cs");
        using var cli = new FixtureCli("""
            /bin/sleep 60 </dev/null >/dev/null 2>&1 &
            printf '%s\n' "$!" > "$0.detached.pid"
            exec /bin/sleep 60
            """);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(30));
        var task = commands.StartAsync(appHost, shutdown.Token);
        Process? detached = null;
        try
        {
            detached = Process.GetProcessById(await cli.WaitForDetachedPidAsync(TestContext.CancellationToken));
            using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));
            await shutdown.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(() => task);
            Assert.IsTrue(process.HasExited);
            Assert.IsFalse(detached.HasExited);
        }
        finally
        {
            try
            {
                await shutdown.CancelAsync();
                try
                {
                    await task.ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                }
            }
            finally
            {
                if (detached is not null)
                {
                    using (detached)
                    {
                        await CliProcess.TerminateOwnedChildAsync(detached);
                    }
                }
            }
        }
    }

    [TestMethod,MemberCondition(ConditionMode.Include, typeof(CliAppHostCommandsTests), nameof(SupportsShell), IgnoreMessage = "The fixture requires /bin/sh.")]
    public async Task StartTimeoutReportsUncertainResultAndWaitsForCliExit()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("apphost.cs");
        using var cli = new FixtureCli("exec /bin/sleep 60");
        var commands = new CliAppHostCommands(cli.Path, TimeSpan.FromSeconds(5));
        var task = commands.StartAsync(appHost, TestContext.CancellationToken);
        using var process = Process.GetProcessById(await cli.WaitForPidAsync(TestContext.CancellationToken));

        Assert.AreEqual(new StartResult(StartOutcome.TimedOut, null), await task.ConfigureAwait(true));
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod]
    public async Task MissingCliReturnsSafeTypedStartFailure()
    {
        using var directory = new TestTrayStateDirectory();
        var appHost = directory.CreateAppHost("apphost.cs");
        var commands = new CliAppHostCommands(Path.GetFullPath("missing-cli"), TimeSpan.FromSeconds(60));

        Assert.AreEqual(new StartResult(StartOutcome.Failed, null),
            await commands.StartAsync(appHost, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task CanceledStartDoesNotLaunchCli()
    {
        var commands = new CliAppHostCommands(Path.GetFullPath("missing-cli"), TimeSpan.FromSeconds(60));

        await Assert.ThrowsAsync<OperationCanceledException>(() => commands.StartAsync(
            Path.GetFullPath("missing-apphost.cs"), new CancellationToken(canceled: true)));
    }

    private static AppHostId Host() => new(Path.GetFullPath("project with spaces & apostrophe's/apphost.cs"), 42, 1000);

    private static string[] Arguments(AppHostId host) =>
        ["stop", "--apphost", host.AppHostPath, "--pid", "42", "--started-at", "1000",
        "--format", "json", "--protocol-version", "1", "--non-interactive", "--nologo"];
}
