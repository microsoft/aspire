// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace Aspire.Shared.Tests;

[RequiresTools(["dotnet"])]
[Collection(ProcessTestCollection.Name)]
public class ChildProcessTests(ProcessTestFixture fixture)
{
    [Fact]
    public async Task StartAsync_CancellationAndDisposalDoNotLaunch()
    {
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"), new ChildProcessOptions());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.StartAsync(cancellation.Token));
        Assert.Throws<InvalidOperationException>(() => process.ProcessId);
        await process.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => process.StartAsync(TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => process.ProcessId);
    }

    [Fact]
    public async Task WaitForExitAsync_ThrowingCallbackStillDrainsBothStreams()
    {
        var stdout = new ConcurrentQueue<string>();
        var stderr = new ConcurrentQueue<string>();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "23"),
            new ChildProcessOptions
            {
                TimeProvider = new FakeTimeProvider(),
                StandardOutputCallback = line =>
                {
                    stdout.Enqueue(line);
                    if (line == "stdout:0")
                    {
                        throw new InvalidOperationException("Test callback failure.");
                    }
                },
                StandardErrorCallback = stderr.Enqueue
            });
        await process.StartAsync(TestContext.Current.CancellationToken);

        var exitCode = await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(23, exitCode);
        Assert.Equal([$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")], stdout.ToArray());
        Assert.Equal(Enumerable.Range(0, 256).Select(i => $"stderr:{i}"), stderr);
    }

    [Fact]
    public async Task WaitForExitAsync_DrainsBufferedTailAfterLongIdlePeriod()
    {
        var clock = new FakeTimeProvider();
        var stdout = new ConcurrentQueue<string>();
        var stderr = new ConcurrentQueue<string>();
        var firstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"),
            new ChildProcessOptions
            {
                TimeProvider = clock,
                StandardOutputCallback = line =>
                {
                    if (line.StartsWith("runtime:", StringComparison.Ordinal))
                    {
                        firstLine.TrySetResult();
                        releaseConsumer.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                    }
                    stdout.Enqueue(line);
                },
                StandardErrorCallback = stderr.Enqueue
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await firstLine.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));
            // Exceed the five-second idle window before observing exit. Exit must reset that
            // budget, and completing the reader must wake it without advancing the clock again.
            clock.Advance(TimeSpan.FromSeconds(10));
            var exit = process.WaitForExitAsync(TestContext.Current.CancellationToken);

            Assert.False(exit.IsCompleted);
            releaseConsumer.TrySetResult();
            Assert.Equal(0, await exit.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal([$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")], stdout.ToArray());
            Assert.Equal(Enumerable.Range(0, 256).Select(i => $"stderr:{i}"), stderr);
        }
        finally
        {
            releaseConsumer.TrySetResult();
        }
    }

    [Fact]
    public async Task WaitForExitAsync_SlowCallbackAfterExitDoesNotExhaustIdleBudget()
    {
        var clock = new FakeTimeProvider();
        var stdout = new ConcurrentQueue<string>();
        var firstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"),
            new ChildProcessOptions
            {
                TimeProvider = clock,
                StandardOutputCallback = line =>
                {
                    if (line.StartsWith("runtime:", StringComparison.Ordinal))
                    {
                        firstLine.TrySetResult();
                        releaseConsumer.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                    }
                    stdout.Enqueue(line);
                }
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await firstLine.Task.DefaultTimeout();
            await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            var exit = process.WaitForExitAsync(TestContext.Current.CancellationToken);

            // The callback is still processing output, so passing the five-second idle window
            // (but not the total budget) must not end the drain.
            clock.Advance(TimeSpan.FromSeconds(10));
            await Task.WhenAny(exit, Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
            Assert.False(exit.IsCompleted);

            releaseConsumer.TrySetResult();
            Assert.Equal(0, await exit.DefaultTimeout());
            Assert.True(process.HasDrainedOutput);
            Assert.Equal([$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")], stdout.ToArray());
        }
        finally
        {
            releaseConsumer.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsyncDoesNotDispatchOutputBlockedInTraceLogging(bool raw)
    {
        var clock = new FakeTimeProvider();
        var logging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestSink();
        sink.MessageLogged += entry =>
        {
            if (entry.LogLevel == LogLevel.Trace &&
                entry.Formatter?.Invoke(entry.State, entry.Exception).Contains(" stdout: ", StringComparison.Ordinal) == true)
            {
                logging.TrySetResult();
                releaseLog.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            }
        };
        var logger = new TestLogger(nameof(ChildProcess), sink, enabled: true);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"), logger,
            new ChildProcessOptions
            {
                TimeProvider = clock,
                OutputDrainIdleTimeout = TimeSpan.FromMilliseconds(100),
                TerminationTimeout = TimeSpan.FromMilliseconds(100),
                StandardOutputCallback = raw ? null : _ => callbackStarted.TrySetResult(),
                StandardOutputDataCallback = raw ? _ => callbackStarted.TrySetResult() : null
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await logging.Task.DefaultTimeout();
            await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            var dispose = process.DisposeAsync().AsTask();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!dispose.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(31));
                await Task.WhenAny(dispose, Task.Delay(20, timeout.Token));
                timeout.Token.ThrowIfCancellationRequested();
            }
            await dispose;
        }
        finally
        {
            releaseLog.TrySetResult();
        }

        await Assert.ThrowsAsync<TimeoutException>(() => callbackStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartAsync_RejectsSecondLaunch()
    {
        using var readiness = new ProcessTestReadiness();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name), new ChildProcessOptions());
        await process.StartAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => process.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WaitForExitAsync_BoundsTotalDrainDespiteContinuingOutput()
    {
        var clock = new FakeTimeProvider();
        var firstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "23"),
            new ChildProcessOptions
            {
                TimeProvider = clock,
                StandardOutputCallback = line =>
                {
                    if (line.StartsWith("runtime:", StringComparison.Ordinal))
                    {
                        firstLine.TrySetResult();
                        releaseConsumer.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                    }
                    else if (line == "stdout:40")
                    {
                        deadlineReached.TrySetResult();
                        releaseTail.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                    }
                    else
                    {
                        clock.Advance(TimeSpan.FromSeconds(1));
                    }
                }
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await firstLine.Task.DefaultTimeout();
            await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            var exit = process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.False(exit.IsCompleted);

            releaseConsumer.TrySetResult();
            await deadlineReached.Task.DefaultTimeout();
            clock.Advance(TimeSpan.FromMilliseconds(100));

            Assert.Equal(23, await exit.DefaultTimeout());
        }
        finally
        {
            releaseConsumer.TrySetResult();
            releaseTail.TrySetResult();
        }
    }

    [Fact]
    public async Task WaitForExitAsync_CancellationTerminatesStartedProcess()
    {
        using var readiness = new ProcessTestReadiness();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name), new ChildProcessOptions());
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identity = await readiness.ReadTargetAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            process.WaitForExitAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(30)));

        await ProcessTestFixture.AssertExitedAsync(identity);
    }

    [Fact]
    public async Task DisposeAsync_TerminatesStartedProcessWithoutAnExitWait()
    {
        using var readiness = new ProcessTestReadiness();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name), new ChildProcessOptions());
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identity = await readiness.ReadTargetAsync();
        using var observedProcess = Process.GetProcessById(identity.ProcessId);

        await process.DisposeAsync();

        await observedProcess.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(observedProcess.HasExited);
        await process.DisposeAsync();
    }

    [Fact]
    public async Task OwnedTree_DisposalRacingRootExitObserverPreservesCommandStatus()
    {
        // ProcessScope observes root exit while its owner disposes on a disconnect
        // (https://github.com/microsoft/aspire/issues/21940). Neither path may lose the
        // reported status or fail cleanup because the other is using the completion file.
        await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
        {
            for (var i = 0; i < 4; i++)
            {
                await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("argv"),
                    new ChildProcessOptions
                    {
                        Lifetime = ChildProcessLifetime.OwnedTree,
                        TemporaryStorage = TestTemporaryStorage.Create(),
                        CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo
                    });
                await process.StartAsync(TestContext.Current.CancellationToken);
                var rootExit = process.WaitForRootExitAsync(CancellationToken.None);
                try
                {
                    using var supervisor = Process.GetProcessById(process.ProcessId);
                    await supervisor.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));
                }
                catch (ArgumentException)
                {
                    // The root-exit observer already reaped the supervisor.
                }

                // Dispose explicitly, while the observer may still be reading the completion report.
                await process.DisposeAsync();

                Assert.Equal(0, await rootExit.WaitAsync(TimeSpan.FromSeconds(30)));
            }
        }));
    }

    [Fact]
    public async Task OwnedTree_DecodesRuntimeOutputWithCallerEncoding()
    {
        // The runtime writes UTF-8 "é" through the guardian's inherited pipe. Latin-1 decodes those
        // two bytes as "Ã©", whereas the platform default would decode "é", so this distinguishes a
        // propagated encoding from the default on every OS.
        var startInfo = fixture.CreateStartInfo("utf8");
        startInfo.StandardOutputEncoding = System.Text.Encoding.Latin1;
        var stdout = new ConcurrentQueue<string>();
        await using var process = ProcessTestFixture.CreateProcess(startInfo, new ChildProcessOptions
        {
            Lifetime = ChildProcessLifetime.OwnedTree,
            TemporaryStorage = TestTemporaryStorage.Create(),
            CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo,
            StandardOutputCallback = stdout.Enqueue
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());
        Assert.Equal(["\u00c3\u00a9"], stdout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task OwnedTree_CommandExitPreservesStatusAndReapsOrphanedWorkers(int exitCode)
    {
        using var readiness = new ProcessTestReadiness();
        await using var process = ProcessTestFixture.CreateProcess(
            fixture.CreateStartInfo("tree-exit", readiness.Name, exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new ChildProcessOptions
            {
                Lifetime = ChildProcessLifetime.OwnedTree,
                TemporaryStorage = TestTemporaryStorage.Create(),
                CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo
            });
        ProcessTestIdentity[] identities = [];
        try
        {
            await process.StartAsync(TestContext.Current.CancellationToken);
            identities = await readiness.ReadTreeAsync();

            Assert.Equal(exitCode, await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30)));
            await process.DisposeAsync();
            await Task.WhenAll(identities.Select(ProcessTestFixture.AssertExitedAsync));
        }
        finally
        {
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedTree_ShutdownReapsWorkersWhenRootExitsBeforeThem(bool dispose)
    {
        using var readiness = new ProcessTestReadiness();
        ProcessTestIdentity[] identities = [];
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("tree", readiness.Name),
            new ChildProcessOptions
            {
                Lifetime = ChildProcessLifetime.OwnedTree,
                TemporaryStorage = TestTemporaryStorage.Create(),
                CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo,
                BeginGracefulShutdown = () => CancellationToken.None,
                RequestGracefulShutdownAsync = async (pid, token) =>
                {
                    Assert.NotEqual(pid, identities[0].ProcessId);
                    using var root = Process.GetProcessById(identities[0].ProcessId);
                    root.Kill(entireProcessTree: false);
                    await root.WaitForExitAsync(token);
                }
            });
        try
        {
            await process.StartAsync(TestContext.Current.CancellationToken);
            identities = await readiness.ReadTreeAsync();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            if (dispose)
            {
                await process.DisposeAsync();
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(cancellation.Token));
            }
            await Task.WhenAll(identities.Select(ProcessTestFixture.AssertExitedAsync));
        }
        finally
        {
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Fact]
    public async Task OwnedTree_ForwardsGracefulSignalAndReapsWorkersAfterRuntimeExit()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "POSIX signals require Unix.");
        using var readiness = new ProcessTestReadiness();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("tree-graceful", readiness.Name),
            new ChildProcessOptions
            {
                Lifetime = ChildProcessLifetime.OwnedTree,
                TemporaryStorage = TestTemporaryStorage.Create(),
                CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo
            });
        ProcessTestIdentity[] identities = [];
        try
        {
            await process.StartAsync(TestContext.Current.CancellationToken);
            identities = await readiness.ReadTreeAsync();

            ProcessTestFixture.RequestGracefulShutdown(process.ProcessId);

            Assert.Equal(23, await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30)));
            await Task.WhenAll(identities.Select(ProcessTestFixture.AssertExitedAsync));
        }
        finally
        {
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Shutdown_UsesSharedGracefulBudgetAndEscalates(bool dispose, bool signalFailure, bool ownedTree)
    {
        using var readiness = new ProcessTestReadiness();
        using var gracefulBudget = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource();
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestSink();
        var signalCount = 0;
        var budgetCount = 0;
        var signaledPid = 0;
        var signalToken = CancellationToken.None;
        await using var lifetime = AsyncTestHelpers.WithDisposeTimeout(() => ProcessTestFixture.CreateProcess(fixture.CreateStartInfo(ownedTree ? "tree" : "wait", readiness.Name),
            new TestLogger("shared shutdown", sink, enabled: true),
            new ChildProcessOptions
            {
                Lifetime = ownedTree ? ChildProcessLifetime.OwnedTree : ChildProcessLifetime.CallerManaged,
                TemporaryStorage = TestTemporaryStorage.Create(),
                CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo,
                BeginGracefulShutdown = () =>
                {
                    Interlocked.Increment(ref budgetCount);
                    return gracefulBudget.Token;
                },
                RequestGracefulShutdownAsync = (pid, token) =>
                {
                    Interlocked.Increment(ref signalCount);
                    signaledPid = pid;
                    signalToken = token;
                    signaled.TrySetResult();
                    return signalFailure
                        ? Task.FromException(new InvalidOperationException("test signal failure"))
                        : Task.CompletedTask;
                }
            }));
        var process = lifetime.Instance;
        await process.StartAsync(TestContext.Current.CancellationToken);
        ProcessTestIdentity[] identities = ownedTree ? await readiness.ReadTreeAsync() : [await readiness.ReadTargetAsync()];
        cancellation.Cancel();
        var shutdown = dispose
            ? process.DisposeAsync().AsTask()
            : Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(cancellation.Token));
        try
        {
            await signaled.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(1, budgetCount);
            Assert.Equal(1, signalCount);
            Assert.Equal(process.ProcessId, signaledPid);
            // The signaler runs under the shared graceful budget: not cancelled while the budget
            // is live, and cancelled as soon as the budget expires.
            Assert.False(signalToken.IsCancellationRequested);
            gracefulBudget.Cancel();
            Assert.True(signalToken.IsCancellationRequested);
        }
        finally
        {
            gracefulBudget.Cancel();
        }
        await shutdown.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await Task.WhenAll(identities.Select(ProcessTestFixture.AssertExitedAsync));
        if (signalFailure)
        {
            var entry = Assert.Single(sink.Writes, entry => entry.Exception?.Message == "test signal failure");
            Assert.Equal(LogLevel.Warning, entry.LogLevel);
        }
    }

    [Fact]
    public async Task Shutdown_CancelsBlockedSignalerOnceChildExits()
    {
        // Regression for https://github.com/microsoft/aspire/issues/18880: a signaler that delivers
        // the signal and then blocks (DCP stop-process-tree) must be cancelled once the child has
        // exited instead of holding shutdown for the whole TerminationTimeout drain.
        using var readiness = new ProcessTestReadiness();
        using var cancellation = new CancellationTokenSource();
        var signalerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name),
            new ChildProcessOptions
            {
                // Far beyond the wait below, so a drain that waits for the signaler cannot pass.
                TerminationTimeout = TimeSpan.FromMinutes(5),
                BeginGracefulShutdown = () => CancellationToken.None,
                RequestGracefulShutdownAsync = async (pid, token) =>
                {
                    using (var root = Process.GetProcessById(pid))
                    {
                        root.Kill(entireProcessTree: true);
                    }
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        signalerCancelled.TrySetResult();
                        throw;
                    }
                }
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identity = await readiness.ReadTargetAsync();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(cancellation.Token))
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(signalerCancelled.Task.IsCompleted);
        await ProcessTestFixture.AssertExitedAsync(identity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Windows_GracefulTimeoutPreservesAppHostCleanupWorkerButReapsOwnedTrees(bool dispose, bool ownedTree)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DCP-safe AppHost escalation is Windows-specific.");
        using var readiness = new ProcessTestReadiness();
        using var gracefulBudget = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource();
        using var cleanup = new NamedPipeServerStream($"{readiness.Name}-cleanup", PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var cleanupPath = Path.Combine(fixture.CreateDirectory().FullName, "cleanup-completed");
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("tree-cleanup", readiness.Name, cleanupPath),
            new ChildProcessOptions
            {
                Lifetime = ownedTree ? ChildProcessLifetime.OwnedTree : ChildProcessLifetime.AppHost,
                TemporaryStorage = TestTemporaryStorage.Create(),
                KillEntireProcessTreeOnCancel = false,
                CreateSupervisorStartInfo = fixture.CreateSupervisorStartInfo,
                BeginGracefulShutdown = () => gracefulBudget.Token,
                RequestGracefulShutdownAsync = (_, _) =>
                {
                    signaled.TrySetResult();
                    return Task.CompletedTask;
                }
            });
        ProcessTestIdentity[] identities = [];
        try
        {
            await process.StartAsync(TestContext.Current.CancellationToken);
            identities = await readiness.ReadTreeAsync();
            cancellation.Cancel();
            var shutdown = dispose
                ? process.DisposeAsync().AsTask()
                : Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(cancellation.Token));
            await signaled.Task.DefaultTimeout();
            Assert.False(shutdown.IsCompleted);
            gracefulBudget.Cancel();

            // Owned-tree escalation can consume the supervisor's five-second termination timeout.
            await shutdown.DefaultTimeout(TestConstants.LongTimeoutDuration);
            await ProcessTestFixture.AssertExitedAsync(identities[0]);
            if (ownedTree)
            {
                await ProcessTestFixture.AssertExitedAsync(identities[1]);
            }
            else
            {
                using var worker = Process.GetProcessById(identities[1].ProcessId);
                Assert.False(worker.HasExited);
                // Register the exit wait before releasing cleanup so it retains the handle
                // required to read ExitCode even if the worker exits immediately.
                var workerExitTask = worker.WaitForExitAsync(TestContext.Current.CancellationToken);
                await cleanup.WaitForConnectionAsync(TestContext.Current.CancellationToken).DefaultTimeout();
                using var writer = new StreamWriter(cleanup, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync("cleanup");
                await workerExitTask.DefaultTimeout();
                Assert.Equal(0, worker.ExitCode);
                Assert.Equal("completed", await File.ReadAllTextAsync(cleanupPath, TestContext.Current.CancellationToken));
            }
        }
        finally
        {
            gracefulBudget.Cancel();
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Fact]
    public async Task WaitForExitAsync_PreservesCancellationAndShutdownFailure()
    {
        using var readiness = new ProcessTestReadiness();
        using var cancellation = new CancellationTokenSource();
        var shutdownFailure = new InvalidOperationException("test graceful window failure");
        var sink = new TestSink();
        var budgetCount = 0;
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name),
            new TestLogger("failed shutdown", sink, enabled: true),
            new ChildProcessOptions
            {
                BeginGracefulShutdown = () => Interlocked.Increment(ref budgetCount) == 1
                    ? throw shutdownFailure
                    : null,
                RequestGracefulShutdownAsync = (_, _) => Task.CompletedTask
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identity = await readiness.ReadTargetAsync();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<AggregateException>(() => process.WaitForExitAsync(cancellation.Token));

        Assert.Collection(exception.InnerExceptions,
            failure => Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken),
            failure => Assert.Same(shutdownFailure, failure));
        var entry = Assert.Single(sink.Writes, entry => ReferenceEquals(entry.Exception, shutdownFailure));
        Assert.Equal(LogLevel.Error, entry.LogLevel);
        await process.DisposeAsync();
        await ProcessTestFixture.AssertExitedAsync(identity);
    }

    [Fact]
    public async Task DisposeAsync_StopsBlockedStandardInputWhenShutdownFails()
    {
        using var readiness = new ProcessTestReadiness();
        var shutdownFailure = new InvalidOperationException("test graceful window failure");
        var sink = new TestSink();
        var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("wait", readiness.Name),
            new TestLogger("failed disposal", sink, enabled: true),
            new ChildProcessOptions
            {
                TerminationTimeout = TimeSpan.FromSeconds(2),
                BeginGracefulShutdown = () => throw shutdownFailure,
                RequestGracefulShutdownAsync = (_, _) => Task.CompletedTask,
                // Larger than any pipe buffer, so the write blocks while the child runs without reading.
                StandardInput = new byte[8 * 1024 * 1024]
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identity = await readiness.ReadTargetAsync();
        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => process.DisposeAsync().AsTask()).DefaultTimeout();

            Assert.Same(shutdownFailure, exception);
            // Only stopping the write reports it, because the child never reads or exits.
            Assert.Single(sink.Writes, write =>
                write.LogLevel == LogLevel.Debug &&
                write.Message?.EndsWith(") standard input was not fully delivered", StringComparison.Ordinal) == true);
        }
        finally
        {
            ProcessTestFixture.KillIfRunning(identity);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForExitAsync_DataCallbacksReceiveExactBytesWhileInputIsWritten(bool standardErrorAsLines)
    {
        // Larger than any pipe buffer, so the child cannot finish echoing unless input is written
        // concurrently with output reads. Every byte value appears, including NUL, CR, and LF, and
        // the payload does not end with a newline.
        var payload = Enumerable.Range(0, 1024 * 1024).Select(static i => (byte)(i % 251)).ToArray();
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var stderrLines = new List<string>();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("echo"), new ChildProcessOptions
        {
            StandardInput = payload,
            StandardOutputDataCallback = data => stdout.Write(data),
            StandardErrorDataCallback = standardErrorAsLines ? null : data => stderr.Write(data),
            StandardErrorCallback = standardErrorAsLines ? stderrLines.Add : null
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        var exitCode = await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Equal(payload, stdout.ToArray());
        if (standardErrorAsLines)
        {
            Assert.Equal(["\0err", "", "tail"], stderrLines);
        }
        else
        {
            Assert.Equal("\0err\r\n\rtail"u8.ToArray(), stderr.ToArray());
        }
    }

    [Fact]
    public async Task WaitForExitAsync_ThrowingDataCallbackSerializesAndStillDrainsBothStreams()
    {
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var activeCallbacks = 0;
        var maxConcurrentCallbacks = 0;
        var stdoutChunks = 0;

        void EnterCallback()
        {
            var current = Interlocked.Increment(ref activeCallbacks);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxConcurrentCallbacks);
            }
            while (current > observed && Interlocked.CompareExchange(ref maxConcurrentCallbacks, current, observed) != observed);
        }

        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "17"), new ChildProcessOptions
        {
            TimeProvider = new FakeTimeProvider(),
            StandardOutputDataCallback = data =>
            {
                EnterCallback();
                try
                {
                    stdout.Write(data);
                    if (Interlocked.Increment(ref stdoutChunks) == 1)
                    {
                        throw new InvalidOperationException("Test data callback failure.");
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeCallbacks);
                }
            },
            StandardErrorDataCallback = data =>
            {
                EnterCallback();
                try
                {
                    stderr.Write(data);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCallbacks);
                }
            }
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        var exitCode = await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(17, exitCode);
        Assert.Equal(1, maxConcurrentCallbacks);
        var stdoutLines = System.Text.Encoding.UTF8.GetString(stdout.ToArray())
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var stderrLines = System.Text.Encoding.UTF8.GetString(stderr.ToArray())
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")], stdoutLines);
        Assert.Equal(Enumerable.Range(0, 256).Select(i => $"stderr:{i}"), stderrLines);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(1_000_000, true)]
    public async Task WaitForExitAsync_StandardOutputLimitAppliesWhenStandardErrorIsData(int limit, bool fits)
    {
        var stdout = new ConcurrentQueue<string>();
        var stderr = new MemoryStream();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"), new ChildProcessOptions
        {
            StandardOutputCharacterLimit = limit,
            StandardOutputCallback = stdout.Enqueue,
            StandardErrorDataCallback = data => stderr.Write(data)
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());

        Assert.Equal(fits, process.HasDrainedOutput);
        // Oversized stdout forwards no prefix that could be mistaken for a complete result.
        Assert.Equal(fits ? [$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")] : [], stdout.ToArray());
        Assert.Equal(Enumerable.Range(0, 256).Select(i => $"stderr:{i}"),
            System.Text.Encoding.UTF8.GetString(stderr.ToArray()).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task WaitForExitAsync_DiscardsStandardErrorWhenStandardOutputIsData()
    {
        var sink = new TestSink();
        var stdout = new MemoryStream();
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"),
            new TestLogger("discarded stderr", sink, enabled: true),
            new ChildProcessOptions
            {
                DiscardStandardError = true,
                StandardOutputDataCallback = data => stdout.Write(data)
            });
        await process.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());

        Assert.True(process.HasDrainedOutput);
        Assert.Equal([$"runtime:{ProcessTestFixture.RuntimeMajor}", "stdin:0", .. Enumerable.Range(0, 256).Select(i => $"stdout:{i}")],
            System.Text.Encoding.UTF8.GetString(stdout.ToArray()).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries));
        // Trace logging is enabled, so a decoded stderr line would have been logged next to the stdout byte counts.
        var traces = sink.Writes.Where(write => write.LogLevel == LogLevel.Trace).Select(write => write.Message).ToArray();
        Assert.NotEmpty(traces);
        Assert.All(traces, message => Assert.Matches(@"\(\d+\) stdout: \d+ bytes$", message));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task WaitForExitAsync_AbandonsInputHeldOpenByDescendantAndDisposesWithoutSecondWait(int exitCode)
    {
        using var readiness = new ProcessTestReadiness();
        var process = ProcessTestFixture.CreateProcess(
            fixture.CreateStartInfo("hold-stdin", readiness.Name, exitCode.ToString(CultureInfo.InvariantCulture)),
            new ChildProcessOptions
            {
                OutputDrainIdleTimeout = TimeSpan.FromMilliseconds(200),
                TerminationTimeout = TimeSpan.FromSeconds(2),
                // Larger than any pipe buffer, so the write blocks while the descendant holds stdin open.
                StandardInput = new byte[8 * 1024 * 1024]
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identities = await readiness.ReadTreeAsync();
        try
        {
            Assert.Equal(exitCode, await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());

            await process.DisposeAsync().AsTask().DefaultTimeout();
        }
        finally
        {
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Shutdown_StopsBlockedStandardInputWriteAndCleansUpChild(bool dispose, bool descendantHoldsPipe)
    {
        using var readiness = new ProcessTestReadiness();
        using var cancellation = new CancellationTokenSource();
        var process = ProcessTestFixture.CreateProcess(
            fixture.CreateStartInfo(descendantHoldsPipe ? "tree" : "wait", readiness.Name),
            new ChildProcessOptions
            {
                OutputDrainIdleTimeout = descendantHoldsPipe ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromMinutes(5),
                TerminationTimeout = TimeSpan.FromSeconds(2),
                KillEntireProcessTreeOnCancel = !descendantHoldsPipe,
                // Larger than any pipe buffer, so WriteStandardInputAsync is blocked while the child runs.
                StandardInput = new byte[8 * 1024 * 1024]
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        ProcessTestIdentity[] identities = descendantHoldsPipe
            ? await readiness.ReadTreeAsync()
            : [await readiness.ReadTargetAsync()];
        try
        {
            cancellation.Cancel();
            if (dispose)
            {
                await process.DisposeAsync().AsTask().DefaultTimeout();
            }
            else
            {
                var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => process.WaitForExitAsync(cancellation.Token)).DefaultTimeout();
                Assert.Equal(cancellation.Token, exception.CancellationToken);
                await process.DisposeAsync().AsTask().DefaultTimeout();
            }

            await ProcessTestFixture.AssertExitedAsync(identities[0]);
        }
        finally
        {
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task WaitForExitAsync_UnreadInputReturnsExitCode(int exitCode)
    {
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("exit", exitCode.ToString(CultureInfo.InvariantCulture)), new ChildProcessOptions
        {
            // Larger than any pipe buffer, so the write fails with a broken pipe once the child exits.
            StandardInput = new byte[8 * 1024 * 1024]
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(exitCode, await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task WaitForExitAsync_StrictInputReportsWriteFailureOnlyForSuccessfulExit(int exitCode)
    {
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("exit", exitCode.ToString(CultureInfo.InvariantCulture)), new ChildProcessOptions
        {
            StandardInput = new byte[8 * 1024 * 1024],
            RequireStandardInputWrite = true
        });
        await process.StartAsync(TestContext.Current.CancellationToken);

        var exit = process.WaitForExitAsync(TestContext.Current.CancellationToken);
        if (exitCode == 0)
        {
            await Assert.ThrowsAsync<IOException>(() => exit.DefaultTimeout());
        }
        else
        {
            Assert.Equal(exitCode, await exit.DefaultTimeout());
        }
    }

    [Fact]
    public async Task WaitForExitAsync_CancellationEndsInputGraceAfterRootExit()
    {
        using var readiness = new ProcessTestReadiness();
        using var cancellation = new CancellationTokenSource();
        var process = ProcessTestFixture.CreateProcess(
            fixture.CreateStartInfo("hold-stdin", readiness.Name, "0"),
            new ChildProcessOptions
            {
                // Long enough that only cancellation can end the input grace within the test timeout.
                OutputDrainIdleTimeout = TimeSpan.FromMinutes(5),
                TerminationTimeout = TimeSpan.FromSeconds(2),
                // Larger than any pipe buffer, so the write blocks while the descendant holds stdin open.
                StandardInput = new byte[8 * 1024 * 1024]
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identities = await readiness.ReadTreeAsync();
        try
        {
            Assert.Equal(0, await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());

            var exit = process.WaitForExitAsync(cancellation.Token);
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

            Assert.Equal(0, await exit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Release the inherited pipes so disposal's own output drain reaches EOF.
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
            await process.DisposeAsync().AsTask().DefaultTimeout();
        }
        finally
        {
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 1024)]
    [InlineData(true, null)]
    public async Task DisposeAsync_StopsReadingOutputHeldOpenByDescendant(bool readAsData, int? characterLimit)
    {
        using var readiness = new ProcessTestReadiness();
        using var writeRequest = new NamedPipeServerStream($"{readiness.Name}-cleanup", PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var resultPath = Path.Combine(fixture.CreateDirectory().FullName, "write-result");
        var output = new ConcurrentQueue<string>();
        var holderReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOutput(string text)
        {
            output.Enqueue(text);
            if (text.StartsWith("holder:ready", StringComparison.Ordinal))
            {
                holderReady.TrySetResult();
            }
        }
        var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("hold-pipe", readiness.Name, resultPath), new ChildProcessOptions
        {
            // The descendant keeps stdout open, so draining ends at this idle budget rather than EOF.
            OutputDrainIdleTimeout = TimeSpan.FromMilliseconds(200),
            StandardOutputCharacterLimit = characterLimit,
            StandardOutputCallback = readAsData ? null : OnOutput,
            StandardOutputDataCallback = readAsData ? data => OnOutput(System.Text.Encoding.UTF8.GetString(data)) : null
        });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identities = await readiness.ReadTreeAsync();
        try
        {
            // pipe-holder writes "holder:ready\n" before connecting to the control pipe; character-limited
            // capture withholds stdout until EOF, so wait for the pipe connection in that mode.
            var holderConnected = writeRequest.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            if (characterLimit is null)
            {
                await holderReady.Task.DefaultTimeout();
            }
            else
            {
                await holderConnected.DefaultTimeout();
            }

            Assert.Equal(0, await process.WaitForExitAsync(TestContext.Current.CancellationToken).DefaultTimeout());
            Assert.False(process.HasDrainedOutput);

            await process.DisposeAsync().AsTask().DefaultTimeout();
            Assert.False(process.HasDrainedOutput);

            // Disposal must close this end of the pipe: a later write by the descendant fails
            // rather than being read and delivered to a callback after disposal returned.
            await holderConnected.DefaultTimeout();
            await writeRequest.WriteAsync("write\n"u8.ToArray(), TestContext.Current.CancellationToken);
            await writeRequest.FlushAsync(TestContext.Current.CancellationToken);
            using var resultTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            resultTimeout.CancelAfter(TestConstants.LongTimeoutTimeSpan);
            while (!File.Exists(resultPath) || new FileInfo(resultPath).Length == 0)
            {
                await Task.Delay(50, resultTimeout.Token);
            }
            Assert.Equal("broken", await File.ReadAllTextAsync(resultPath, TestContext.Current.CancellationToken));
            Assert.Equal(characterLimit is not null ? [] : [readAsData ? "holder:ready\n" : "holder:ready"], output);
        }
        finally
        {
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_ZeroCanceledDrainStopsReadingOutputHeldOpenByDescendant(bool rootExited)
    {
        using var readiness = new ProcessTestReadiness();
        using var cancellation = new CancellationTokenSource();
        var process = ProcessTestFixture.CreateProcess(
            rootExited ? fixture.CreateStartInfo("tree-exit", readiness.Name, "0") : fixture.CreateStartInfo("tree", readiness.Name),
            new ChildProcessOptions
            {
                // The surviving worker holds stdout, so the regular idle window would run the drain to the
                // 30-second total cap; the zero canceled-drain window must end it well before that.
                OutputDrainIdleTimeout = TimeSpan.FromMinutes(5),
                CanceledOutputDrainIdleTimeout = TimeSpan.Zero,
                KillEntireProcessTreeOnCancel = false
            });
        await process.StartAsync(TestContext.Current.CancellationToken);
        var identities = await readiness.ReadTreeAsync();
        try
        {
            if (rootExited)
            {
                await process.WaitForRootExitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
                var exit = process.WaitForExitAsync(cancellation.Token);
                Assert.False(exit.IsCompleted);
                cancellation.Cancel();
                Assert.Equal(0, await exit.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            else
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(cancellation.Token)).WaitAsync(TimeSpan.FromSeconds(10));
            }

            await process.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(process.HasDrainedOutput);
        }
        finally
        {
            await process.DisposeAsync();
            foreach (var identity in identities)
            {
                ProcessTestFixture.KillIfRunning(identity);
            }
        }
    }

    [Theory]
    [InlineData("both-stdout-modes")]
    [InlineData("both-stderr-modes")]
    [InlineData("detached-streams")]
    [InlineData("owned-stderr-data")]
    [InlineData("owned-stdin")]
    [InlineData("limited-stdout-data")]
    [InlineData("discarded-stderr-read")]
    public void Constructor_RejectsUnsupportedStreamOptions(string scenario)
    {
        var options = scenario switch
        {
            "both-stdout-modes" => new ChildProcessOptions { StandardOutputCallback = _ => { }, StandardOutputDataCallback = _ => { } },
            "both-stderr-modes" => new ChildProcessOptions { StandardErrorCallback = _ => { }, StandardErrorDataCallback = _ => { } },
            "detached-streams" => new ChildProcessOptions { Detached = true, StandardOutputDataCallback = _ => { } },
            "owned-stderr-data" => new ChildProcessOptions { Lifetime = ChildProcessLifetime.OwnedTree, CompletionPath = "exit-code", StandardErrorDataCallback = _ => { } },
            "limited-stdout-data" => new ChildProcessOptions { StandardOutputCharacterLimit = 16, StandardOutputDataCallback = _ => { } },
            "discarded-stderr-read" => new ChildProcessOptions { DiscardStandardError = true, StandardErrorCallback = _ => { } },
            _ => new ChildProcessOptions { Lifetime = ChildProcessLifetime.OwnedTree, CompletionPath = "exit-code", StandardInput = new byte[1] }
        };

        Assert.Throws<ArgumentException>(() => ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("exit", "0"), options));
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task StartAsync_DetachedExecutionUsesNullStandardHandles()
    {
        var startInfo = fixture.CreateStartInfo("output", "0");
        startInfo.RedirectStandardOutput = false;
        startInfo.RedirectStandardError = false;
        var forwardedLines = new ConcurrentQueue<string>();
        await using var process = ProcessTestFixture.CreateProcess(startInfo, new ChildProcessOptions
        {
            Detached = true,
            StandardOutputCallback = forwardedLines.Enqueue,
            StandardErrorCallback = forwardedLines.Enqueue
        });

        await process.StartAsync(TestContext.Current.CancellationToken);
        var exitCode = await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Empty(forwardedLines);
    }
#else
    [Fact]
    public async Task StartAsync_DetachedExecutionIsExplicitlyUnsupported()
    {
        await using var process = ProcessTestFixture.CreateProcess(fixture.CreateStartInfo("output", "0"),
            new ChildProcessOptions { Detached = true });

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => process.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Detached process execution requires .NET 11.", exception.Message);
        Assert.Throws<InvalidOperationException>(() => process.ProcessId);
    }
#endif
}
