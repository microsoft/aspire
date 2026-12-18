// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Dashboard;
using Aspire.TestUtilities;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Model;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Redis;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Testing.Tests;
using Aspire.Hosting.Tests.Helpers;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using k8s.Models;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Xunit.Sdk;
using TestConstants = Microsoft.AspNetCore.InternalTesting.TestConstants;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "1")]
public class DistributedApplicationTests
{
    private readonly ITestOutputHelper _testOutputHelper;

    private const string ReplicaIdRegex = @"[\w]+"; // Matches a replica ID that is part of a resource name.
    private const string AspireTestContainerRegistry = "netaspireci.azurecr.io";
    private const string RedisImageSource = $"{AspireTestContainerRegistry}/{RedisContainerImageTags.Image}:{RedisContainerImageTags.Tag}";

    public DistributedApplicationTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [Fact]
    public async Task DisposingAnApplicationThatRunsShutsItDownThroughTheRunOnce()
    {
        // The owner of a running application, such as the remote AppHost host, disposes it while RunAsync waits for
        // shutdown. Stopping the host as well as RunAsync would run the hosted services' shutdown twice, and disposing it
        // before RunAsync returns would dispose services that the shutdown still uses.
        var service = new RecordingHostedService { BlockStopping = true };
        var app = CreateApplicationWithHostedServices(service);

        var run = app.RunAsync(TestContext.Current.CancellationToken);
        await service.Started.Task.DefaultTimeout();
        var disposal = app.DisposeAsync().AsTask();
        await service.Stopping.Task.DefaultTimeout();
        Assert.False(disposal.IsCompleted);
        Assert.False(run.IsCompleted);

        service.ReleaseStopping.SetResult();
        await run.DefaultTimeout();
        await disposal.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], service.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationWhileItsRunStartsTheHostStopsTheStartedServicesOnce()
    {
        // A shutdown that's requested while RunAsync starts the host aborts the start, and RunAsync returns without
        // stopping the host. The services that started are stopped before the host is disposed.
        var started = new RecordingHostedService();
        var blocked = new RecordingHostedService { BlockStart = true };
        var app = CreateApplicationWithHostedServices(started, blocked);

        var run = app.RunAsync(TestContext.Current.CancellationToken);
        await blocked.Starting.Task.DefaultTimeout();
        await app.DisposeAsync().AsTask().DefaultTimeout();
        await run.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], started.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationTwiceWhileItsRunStartsTheHostStopsTheStartedServicesOnce()
    {
        // Two owners can dispose the application at once. When the shutdown aborts the run's start, the disposal stops
        // the services that started. The host's StopAsync runs their shutdown on every call, so the second disposal
        // mustn't stop them again.
        var started = new RecordingHostedService();
        var releaseCanceledStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new RecordingHostedService { BlockStart = true, ReleaseCanceledStart = releaseCanceledStart };
        var app = CreateApplicationWithHostedServices(started, blocked);

        var run = app.RunAsync(TestContext.Current.CancellationToken);
        await blocked.Starting.Task.DefaultTimeout();
        var firstDisposal = app.DisposeAsync().AsTask();
        // The run still starts the host when the second disposal comes.
        await blocked.StartCanceled.Task.DefaultTimeout();
        var secondDisposal = app.DisposeAsync().AsTask();
        releaseCanceledStart.SetResult();
        await firstDisposal.DefaultTimeout();
        await secondDisposal.DefaultTimeout();
        await run.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], started.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationWhileAnotherDisposalStopsTheHostWaitsForThatDisposal()
    {
        // When the shutdown aborts the run's start, the run returns, and the disposal then stops the services that
        // started. A disposal that comes during that stop mustn't dispose the host's services under it: it waits for the
        // first disposal, and reports its failure. A disposal that comes after the first one completed does nothing.
        var stopException = new InvalidOperationException("The service's stop failed.");
        var started = new RecordingHostedService { BlockStopping = true, StopException = stopException };
        var blocked = new RecordingHostedService { BlockStart = true };
        var app = CreateApplicationWithHostedServices(started, blocked);

        var run = app.RunAsync(TestContext.Current.CancellationToken);
        await blocked.Starting.Task.DefaultTimeout();
        var firstDisposal = app.DisposeAsync().AsTask();
        await started.Stopping.Task.DefaultTimeout();
        await run.DefaultTimeout();
        var secondDisposal = app.DisposeAsync().AsTask();
        Assert.False(secondDisposal.IsCompleted);
        Assert.Equal(["start", "stop"], started.Events);

        started.ReleaseStopping.SetResult();

        Assert.Same(stopException, await Assert.ThrowsAsync<InvalidOperationException>(() => firstDisposal).DefaultTimeout());
        Assert.Same(stopException, await Assert.ThrowsAsync<InvalidOperationException>(() => secondDisposal).DefaultTimeout());
        await app.DisposeAsync().AsTask().DefaultTimeout();
        Assert.Equal(["start", "stop", "dispose"], started.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingAnApplicationWhileItsStartupHooksRunCancelsThem(bool inPipelineStep)
    {
        // The owner of an application, such as the remote AppHost host, can dispose it while startup hooks run, and a
        // guest's run passes no token of its own. The disposal waits for the run, which cancels the hooks rather than
        // wait for them to finish on their own, and ends as a stop. A canceled pipeline step fails with an exception
        // that wraps the cancellation, which doesn't fail the run either.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        var hookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            hookStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (inPipelineStep)
        {
            builder.Pipeline.AddStep("wait-for-cancellation", context => WaitForCancellationAsync(context.CancellationToken), requiredBy: WellKnownPipelineSteps.BeforeStart);
        }
        else
        {
            builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        }
        var app = builder.Build();

        var run = app.RunAsync(CancellationToken.None);
        await hookStarted.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        await app.DisposeAsync().AsTask().DefaultTimeout();
        await run.DefaultTimeout();
    }

    [Fact]
    public async Task StoppingAnApplicationCancelsTheTokenThatItsStartupHooksKeep()
    {
        // Startup code can keep the token that it gets, for example to cancel work that it starts in the background when
        // the application stops, as database migrations on startup do.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        var blocked = new RecordingHostedService { BlockStart = true };
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddSingleton<IHostedService>(_ => blocked);
        var hookToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            hookToken.TrySetResult(cancellationToken);
            return Task.CompletedTask;
        });
        var app = builder.Build();

        var run = app.RunAsync(CancellationToken.None);
        await blocked.Starting.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        var token = await hookToken.Task.DefaultTimeout();
        Assert.False(token.IsCancellationRequested);

        await app.DisposeAsync().AsTask().DefaultTimeout();
        await run.DefaultTimeout();

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task AFailedRunCancelsTheTokenThatItsStartupHooksKeep()
    {
        // Work that a startup hook starts in the background with its token, as database migrations on startup do, must be
        // canceled when the run ends because a later hook fails, not only when the application stops.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        var hookToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            hookToken.TrySetResult(cancellationToken);
            return Task.CompletedTask;
        });
        builder.Eventing.Subscribe<BeforeStartEvent>((_, _) => throw new InvalidOperationException("A later startup hook failed."));
        using var app = builder.Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(CancellationToken.None)).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        var token = await hookToken.Task.DefaultTimeout();
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task AFailedRunWhoseStartupHookBlocksInATokenCallbackReportsTheFailureAfterTheShutdownTimeout()
    {
        // When a later startup hook fails, the run cancels the token that the earlier hooks keep, which runs the callbacks
        // registered on it. A callback that blocks mustn't keep the run from reporting the failure, and the application's
        // owner from disposing the application.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Task.Wait(TestConstants.LongTimeoutTimeSpan);
            });
            return Task.CompletedTask;
        });
        builder.Eventing.Subscribe<BeforeStartEvent>((_, _) => throw new InvalidOperationException("A later startup hook failed."));
        using var app = builder.Build();
        var logs = app.Services.GetFakeLogCollector();

        try
        {
            // Run on the thread pool, so that a run that the callback blocks times out here rather than blocking the test.
            var run = Task.Run(() => app.RunAsync(CancellationToken.None));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => run.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout));
            Assert.Equal("A later startup hook failed.", exception.Message);
            await callbackStarted.Task.DefaultTimeout();
            Assert.Single(logs.GetSnapshot(), record =>
                record.Level == LogLevel.Warning &&
                record.Category == typeof(DistributedApplication).FullName &&
                record.Message.StartsWith("A callback registered on the startup hooks' cancellation token didn't return within", StringComparison.Ordinal));
        }
        finally
        {
            releaseCallback.TrySetResult();
        }
    }

    [Fact]
    public async Task ARunWhoseCallerCancelsWhileAStartupHookCallbackBlocksReportsALaterHookFailureAfterTheShutdownTimeout()
    {
        // When the caller cancels its token, the canceling thread runs the callbacks registered on the startup hooks'
        // token. If one of them blocks while a later hook fails, disposing the hooks' token, which is linked to the
        // caller's token, waits for that callback. That mustn't keep the run from reporting the failure.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        var laterHookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Task.Wait(TestConstants.LongTimeoutTimeSpan);
            });
            return Task.CompletedTask;
        });
        builder.Eventing.Subscribe<BeforeStartEvent>(async (_, _) =>
        {
            laterHookStarted.TrySetResult();
            await callbackStarted.Task;
            throw new InvalidOperationException("A later startup hook failed.");
        });
        using var app = builder.Build();
        var logs = app.Services.GetFakeLogCollector();
        using var runCancellation = new CancellationTokenSource();

        Task? cancellation = null;
        try
        {
            // Run on the thread pool, so that a run that the callback blocks times out here rather than blocking the test.
            var run = Task.Run(() => app.RunAsync(runCancellation.Token));
            await laterHookStarted.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
            // The callback blocks the thread that cancels the token.
            cancellation = Task.Run(runCancellation.Cancel);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => run.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout));
            Assert.Equal("A later startup hook failed.", exception.Message);
            Assert.Single(logs.GetSnapshot(), record =>
                record.Level == LogLevel.Warning &&
                record.Category == typeof(DistributedApplication).FullName &&
                record.Message.StartsWith("A callback registered on the startup hooks' cancellation token didn't return within", StringComparison.Ordinal));
        }
        finally
        {
            releaseCallback.TrySetResult();
            if (cancellation is not null)
            {
                await cancellation.DefaultTimeout();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingAnApplicationWhoseFailedRunLeftAStartupHookCallbackBlockedDisposesItOnceTheCallbackReturns(bool callerCancels)
    {
        // A failed run reports its failure after the shutdown timeout even while a callback registered on the startup
        // hooks' token still blocks, whether the run's own cancellation of the token runs the callback or the caller's
        // cancellation does. The callback can use the host's services, so the application's owner, such as the remote
        // AppHost host, mustn't dispose the host while it runs.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        // A service that the container owns, to observe the host's disposal.
        var service = new RecordingHostedService();
        builder.Services.AddSingleton(_ => service);
        var laterHookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposedBeforeCallbackReturned = false;
        builder.Eventing.Subscribe<BeforeStartEvent>((e, cancellationToken) =>
        {
            e.Services.GetRequiredService<RecordingHostedService>();
            cancellationToken.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Task.Wait(TestConstants.LongTimeoutTimeSpan);
                disposedBeforeCallbackReturned = service.Disposed.Task.IsCompleted;
            });
            return Task.CompletedTask;
        });
        builder.Eventing.Subscribe<BeforeStartEvent>(async (_, _) =>
        {
            laterHookStarted.TrySetResult();
            if (callerCancels)
            {
                await callbackStarted.Task;
            }
            throw new InvalidOperationException("A later startup hook failed.");
        });
        var app = builder.Build();
        var logs = app.Services.GetFakeLogCollector();
        using var runCancellation = new CancellationTokenSource();

        Task? cancellation = null;
        try
        {
            // Run on the thread pool, so that a run that the callback blocks times out here rather than blocking the test.
            var run = Task.Run(() => app.RunAsync(runCancellation.Token));
            if (callerCancels)
            {
                await laterHookStarted.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
                // The callback blocks the thread that cancels the token.
                cancellation = Task.Run(runCancellation.Cancel);
            }

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => run.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout));
            Assert.Equal("A later startup hook failed.", exception.Message);
            await callbackStarted.Task.DefaultTimeout();

            await app.DisposeAsync().AsTask().DefaultTimeout();

            Assert.Empty(service.Events);
            Assert.Single(logs.GetSnapshot(), record =>
                record.Level == LogLevel.Warning &&
                record.Category == typeof(DistributedApplication).FullName &&
                record.Message.StartsWith("The application didn't stop within", StringComparison.Ordinal));
        }
        finally
        {
            releaseCallback.TrySetResult();
            if (cancellation is not null)
            {
                await cancellation.DefaultTimeout();
            }
        }

        await service.Disposed.Task.DefaultTimeout();
        Assert.False(disposedBeforeCallbackReturned);
        Assert.Equal(["dispose"], service.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationWhoseStartupHookIgnoresTheShutdownDisposesItOnceTheRunReturns()
    {
        // Startup code that ignores the cancellation mustn't keep the application's owner, such as the remote AppHost
        // host, waiting for the disposal, and the host mustn't be disposed while that code still runs.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        // A service that the container owns, to observe the host's disposal.
        var service = new RecordingHostedService();
        builder.Services.AddSingleton(_ => service);
        var hookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<BeforeStartEvent>(async (e, _) =>
        {
            e.Services.GetRequiredService<RecordingHostedService>();
            hookStarted.TrySetResult();
            await releaseHook.Task;
        });
        var app = builder.Build();
        var logs = app.Services.GetFakeLogCollector();

        var run = app.RunAsync(CancellationToken.None);
        try
        {
            await hookStarted.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
            await app.DisposeAsync().AsTask().DefaultTimeout();
            // Disposing it again does nothing, so it doesn't wait for the run either.
            await app.DisposeAsync().AsTask().DefaultTimeout();

            Assert.Empty(service.Events);
            Assert.Single(logs.GetSnapshot(), record =>
                record.Level == LogLevel.Warning &&
                record.Category == typeof(DistributedApplication).FullName &&
                record.Message.StartsWith("The application didn't stop within", StringComparison.Ordinal));
        }
        finally
        {
            releaseHook.TrySetResult();
        }

        await run.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        await service.Disposed.Task.DefaultTimeout();
        Assert.Equal(["dispose"], service.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationWhoseStartupHookBlocksInATokenCallbackDisposesItOnceTheCallbackReturns()
    {
        // Asking the application to stop runs the callbacks registered on its startup hooks' token synchronously. A
        // callback that blocks mustn't keep the application's owner, such as the remote AppHost host, waiting for the
        // disposal, and the host mustn't be disposed while the callback still runs, even once the run has returned.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        // A service that the container owns, to observe the host's disposal.
        var service = new RecordingHostedService();
        builder.Services.AddSingleton(_ => service);
        var hookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposedBeforeCallbackReturned = false;
        builder.Eventing.Subscribe<BeforeStartEvent>(async (e, cancellationToken) =>
        {
            e.Services.GetRequiredService<RecordingHostedService>();
            cancellationToken.Register(() =>
            {
                releaseCallback.Task.DefaultTimeout().GetAwaiter().GetResult();
                disposedBeforeCallbackReturned = service.Disposed.Task.IsCompleted;
            });
            hookStarted.TrySetResult();
            // The token's wait handle is signaled before its callbacks run, so the hook observes the cancellation, and
            // the run ends, whatever order the callbacks run in.
            await Task.Run(() => cancellationToken.WaitHandle.WaitOne());
            cancellationToken.ThrowIfCancellationRequested();
        });
        var app = builder.Build();
        var logs = app.Services.GetFakeLogCollector();

        var run = app.RunAsync(CancellationToken.None);
        try
        {
            await hookStarted.Task.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
            // A request to stop that blocks would block the caller of DisposeAsync, so it's called on the thread pool.
            await Task.Run(() => app.DisposeAsync().AsTask()).DefaultTimeout();
            // The run's cleanup of the hooks' token stops waiting for the callback once the shutdown timeout has passed.
            await run.DefaultTimeout();

            Assert.Empty(service.Events);
            Assert.Single(logs.GetSnapshot(), record =>
                record.Level == LogLevel.Warning &&
                record.Category == typeof(DistributedApplication).FullName &&
                record.Message.StartsWith("The application didn't stop within", StringComparison.Ordinal));
        }
        finally
        {
            releaseCallback.TrySetResult();
        }

        await service.Disposed.Task.DefaultTimeout();
        Assert.False(disposedBeforeCallbackReturned);
        Assert.Equal(["dispose"], service.Events);
    }

    [Fact]
    public async Task ARunThatTheDisposalStoppedWaitingForStopsTheHostBeforeItIsDisposed()
    {
        // DisposeAsync stops waiting for a startup that ignores the shutdown once the host's shutdown timeout has passed,
        // and leaves the host to the run. A hosted service's start that ends after that is followed by the run's stop of
        // the host, as for any shutdown, and the host is disposed once the run returns.
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new RecordingHostedService { ReleaseStart = releaseStart };
        var app = CreateApplicationWithHostedServices(
            builder => builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100)),
            service);

        var run = app.RunAsync(CancellationToken.None);
        await service.Starting.Task.DefaultTimeout();
        await app.DisposeAsync().AsTask().DefaultTimeout();
        Assert.Empty(service.Events);

        releaseStart.SetResult();
        await run.DefaultTimeout();
        await service.Disposed.Task.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], service.Events);
    }

    [Fact]
    public async Task DisposingAnApplicationWhoseHostedServiceStopIgnoresItsTokenDisposesItOnceTheRunReturns()
    {
        // The disposal's wait for the run is bounded while the run stops the host too: a hosted service whose stop ignores
        // the host's shutdown timeout mustn't keep the application's owner waiting for the disposal, and the host mustn't
        // be disposed while that stop still runs.
        var service = new RecordingHostedService { BlockStopping = true, StopIgnoresToken = true };
        var app = CreateApplicationWithHostedServices(
            builder => builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100)),
            service);

        var run = app.RunAsync(CancellationToken.None);
        await service.Started.Task.DefaultTimeout();
        await app.DisposeAsync().AsTask().DefaultTimeout();
        await service.Stopping.Task.DefaultTimeout();
        Assert.Equal(["start", "stop"], service.Events);

        service.ReleaseStopping.SetResult();
        await run.DefaultTimeout();
        await service.Disposed.Task.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], service.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingAnApplicationWhoseStartWasAbortedBoundsTheStopOfTheServicesThatStarted(bool stopBlocksThread)
    {
        // A shutdown that's requested while the run starts the host aborts the start, and the disposal then stops the
        // hosted services that started. That stop is bounded by the host's shutdown timeout as well: a service whose stop
        // ignores its token, or blocks its thread, mustn't keep the application's owner waiting for the disposal, and the
        // host mustn't be disposed while that stop still runs.
        var started = new RecordingHostedService { BlockStopping = true, StopIgnoresToken = true, StopBlocksThread = stopBlocksThread };
        var blocked = new RecordingHostedService { BlockStart = true };
        var app = CreateApplicationWithHostedServices(
            builder => builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100)),
            started, blocked);

        var run = app.RunAsync(CancellationToken.None);
        await blocked.Starting.Task.DefaultTimeout();
        // A stop that blocks the thread that calls it would block the caller of DisposeAsync, so it's called on the
        // thread pool, where such a regression times out rather than blocking the test.
        await Task.Run(() => app.DisposeAsync().AsTask()).DefaultTimeout();
        await run.DefaultTimeout();
        await started.Stopping.Task.DefaultTimeout();
        Assert.Equal(["start", "stop"], started.Events);

        started.ReleaseStopping.SetResult();
        await started.Disposed.Task.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], started.Events);
    }

    [Fact]
    public async Task RunningAnApplicationWhoseDisposalStartedThrowsWithoutStartingIt()
    {
        // A disposal that starts before the run disposes the host without waiting for a run, so a run that comes after
        // it, such as a guest's run that races the remote AppHost host's shutdown, mustn't start the application while
        // the host is being disposed.
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        var hookRan = false;
        builder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            hookRan = true;
            throw new InvalidOperationException("The run started the application.");
        });
        using var builtApplication = builder.Build();
        var host = new GatedDisposalHost(builtApplication.Services.GetRequiredService<IHost>());
        var app = new DistributedApplication(host);

        var disposal = app.DisposeAsync().AsTask();
        await host.Disposing.Task.DefaultTimeout();
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => app.RunAsync(CancellationToken.None)).DefaultTimeout();
            Assert.False(hookRan);
        }
        finally
        {
            host.ReleaseDisposal.SetResult();
        }

        await disposal.DefaultTimeout();
    }

    [Fact]
    public async Task RunningAnApplicationThatIsRunningThrowsWithoutAffectingTheRun()
    {
        // A second run of an application that runs, such as a guest that calls run() twice, would start the hosted
        // services again, and when it ended, for example because its token was canceled, a disposal would no longer know
        // about the first run, and would dispose the host under it instead of shutting it down.
        var service = new RecordingHostedService();
        var app = CreateApplicationWithHostedServices(service);

        var run = app.RunAsync(TestContext.Current.CancellationToken);
        await service.Started.Task.DefaultTimeout();
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(new CancellationToken(canceled: true))).DefaultTimeout();

        await app.DisposeAsync().AsTask().DefaultTimeout();
        await run.DefaultTimeout();

        Assert.Equal(["start", "stop", "dispose"], service.Events);
    }

    [Fact]
    public async Task RegisteredLifecycleHookIsExecutedWhenRunAsynchronously()
    {
        var exceptionMessage = "Exception from lifecycle hook to prove it ran!";

        using var testProgram = CreateTestProgram("lifecycle-hook-executed-async");
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook((sp) =>
        {
            return new CallbackLifecycleHook((appModel, cancellationToken) =>
            {
                Assert.NotNull(appModel);

                throw new DistributedApplicationException(exceptionMessage);
            });
        });
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMinutes(1));
            await testProgram.RunAsync(cts.Token);
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        Assert.Equal(exceptionMessage, ex.Message);
    }

    [Fact]
    public async Task MultipleRegisteredLifecycleHooksAreExecuted()
    {
        var exceptionMessage = "Exception from lifecycle hook to prove it ran!";

        var signal = (FirstHookExecuted: false, SecondHookExecuted: false);

        using var testProgram = CreateTestProgram("multiple-lifecycle-hooks");

        // Lifecycle hook 1
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook((sp) =>
        {
            return new CallbackLifecycleHook((app, cancellationToken) =>
            {
                signal.FirstHookExecuted = true;
                return Task.CompletedTask;
            });
        });
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        // Lifecycle hook 2
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook((sp) =>
        {
            return new CallbackLifecycleHook((app, cancellationToken) =>
            {
                signal.SecondHookExecuted = true;

                // We still want to throw on the second one to block startup.
                throw new DistributedApplicationException(exceptionMessage);
            });
        });
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMinutes(1));
            await testProgram.RunAsync(cts.Token);
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        Assert.Equal(exceptionMessage, ex.Message);
        Assert.True(signal.FirstHookExecuted);
        Assert.True(signal.SecondHookExecuted);
    }

    [Fact]
    public async Task RunAsync_RecordsAppHostStartActivityForBeforeStartFailure()
    {
        var exceptionMessage = "Exception from lifecycle hook to prove startup failures are traced!";
        var activities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(ProfilingTelemetry.ActivitySourceName, activities.Add);

        using var testProgram = CreateTestProgram("runasync-start-activity-before-start-failure", includeIntegrationServices: false);
        testProgram.AppBuilder.Configuration[KnownConfigNames.ProfilingEnabled] = "true";
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook(_ =>
        {
            return new CallbackLifecycleHook((_, _) =>
            {
                throw new DistributedApplicationException(exceptionMessage);
            });
        });
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
        {
            await testProgram.RunAsync();
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        Assert.Equal(exceptionMessage, ex.Message);

        var appHostStartActivity = Assert.Single(activities, activity => activity.OperationName == ProfilingTelemetry.Activities.AppHostStart);
        Assert.Equal(nameof(DistributedApplication.RunAsync), appHostStartActivity.GetTagItem(ProfilingTelemetry.Tags.AppHostEntryPoint));
        Assert.Equal(ActivityStatusCode.Error, appHostStartActivity.Status);
        Assert.Contains(appHostStartActivity.Events, @event => @event.Name == ProfilingTelemetry.Events.Exception);
    }

    [Fact]
    public async Task DistributedApplicationLifecycle_StopAsyncDisposesHostStartupActivityWhenStartupDoesNotComplete()
    {
        var configuration = CreateConfiguration((KnownConfigNames.ProfilingEnabled, "true"));
        var activities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(ProfilingTelemetry.ActivitySourceName, activities.Add);
        var lifecycle = new DistributedApplicationLifecycle(
            NullLogger<DistributedApplication>.Instance,
            configuration,
            new ProfilingTelemetry(configuration),
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            new LocaleOverrideContext());

        await lifecycle.StartingAsync(CancellationToken.None);

        Assert.Empty(activities);

        await lifecycle.StopAsync(CancellationToken.None);

        var hostStartupActivity = Assert.Single(activities, activity => activity.OperationName == ProfilingTelemetry.Activities.AppHostHostStartup);
        Assert.DoesNotContain(hostStartupActivity.Events, @event => @event.Name == ProfilingTelemetry.Events.AppHostHostStarted);
    }

    [Theory]
    [InlineData(nameof(DistributedApplication.StartAsync))]
    [InlineData(nameof(DistributedApplication.RunAsync))]
    public async Task StartupInformationIsLoggedBeforeBeforeStartEvent(string entryPoint)
    {
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        builder.Services.AddLogging(b => b.AddFakeLogging());

        string[]? messagesAtBeforeStart = null;
        builder.Eventing.Subscribe<BeforeStartEvent>((e, _) =>
        {
            messagesAtBeforeStart = e.Services.GetFakeLogCollector().GetSnapshot()
                .Where(r => r.Category == typeof(DistributedApplication).FullName)
                .Select(r => r.Message)
                .ToArray();

            // Stop startup here: this test only cares about what was logged before the event was raised.
            throw new InvalidOperationException("Stop after BeforeStartEvent.");
        });

        using var app = builder.Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() => entryPoint == nameof(DistributedApplication.StartAsync)
            ? app.StartAsync()
            : app.RunAsync()).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        Assert.NotNull(messagesAtBeforeStart);
        Assert.Contains(messagesAtBeforeStart, m => m.StartsWith("Aspire AppHost version: ", StringComparison.Ordinal));
        Assert.Contains("Distributed application starting.", messagesAtBeforeStart);
        Assert.Contains(messagesAtBeforeStart, m => m.StartsWith("Application host directory is: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DistributedApplicationLifecycle_StartupInformationIsOnlyLoggedOnce()
    {
        var configuration = CreateConfiguration();
        var logCollector = new FakeLogCollector();
        var lifecycle = new DistributedApplicationLifecycle(
            new FakeLogger<DistributedApplication>(logCollector),
            configuration,
            new ProfilingTelemetry(configuration),
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            new LocaleOverrideContext());

        lifecycle.LogStartupInformation();
        await lifecycle.StartingAsync(CancellationToken.None);
        await lifecycle.StopAsync(CancellationToken.None);

        var messages = logCollector.GetSnapshot().Select(r => r.Message).ToArray();
        Assert.Single(messages, m => m == "Distributed application starting.");
        Assert.Single(messages, m => m.StartsWith("Aspire AppHost version: ", StringComparison.Ordinal));
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/15777")]
    public async Task StartResourceForcesStart()
    {
        using var testProgram = CreateTestProgram("force-resource-start");
        testProgram.AppBuilder.Services.AddHealthChecks().AddCheck("dummy_healthcheck", () => HealthCheckResult.Unhealthy());

        var dependentResourceName = "force-resource-start-serviceb";

        testProgram.ServiceABuilder.WithHealthCheck("dummy_healthcheck");
        testProgram.ServiceBBuilder.WaitFor(testProgram.ServiceABuilder);

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
        var logger = app.Services.GetRequiredService<ILogger<DistributedApplicationTests>>();

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var token = cts.Token;

        var startTask = app.StartAsync(token);

        var resourceEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Waiting, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Force resource to start.");
        await orchestrator.StartResourceAsync(resourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Stop resource.");
        await orchestrator.StopResourceAsync(resourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Finished, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Start resource (into waiting state)");
        var restartResourceTask = orchestrator.StartResourceAsync(resourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Waiting, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Force resource to start.");
        await orchestrator.StartResourceAsync(resourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        await restartResourceTask.DefaultTimeout(TestConstants.LongTimeoutDuration);
        await startTask.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task ExplicitStart_StartExecutable()
    {
        const string testName = "explicit-start-executable";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        var notStartedResourceName = $"{testName}-servicea";
        var dependentResourceName = $"{testName}-serviceb";

        testProgram.ServiceABuilder.WithExplicitStart();
        testProgram.ServiceBBuilder.WaitFor(testProgram.ServiceABuilder);

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
        var logger = app.Services.GetRequiredService<ILogger<DistributedApplicationTests>>();

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var token = cts.Token;

        var startTask = app.StartAsync(token);

        // On start, one resource won't be started and the other is waiting on it.
        var notStartedResourceEvent = await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        var dependentResourceEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Waiting, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Source should be populated on non-started resources.
        Assert.Contains("TestProject.ServiceA.csproj", notStartedResourceEvent.Snapshot.Properties.Single(p => p.Name == "project.path").Value?.ToString());
        Assert.Contains("TestProject.ServiceB.csproj", dependentResourceEvent.Snapshot.Properties.Single(p => p.Name == "project.path").Value?.ToString());

        Assert.Collection(notStartedResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5156", u.Url);
            Assert.Equal("http", u.Name);
            Assert.True(u.IsInactive);
        });
        Assert.Collection(dependentResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5254", u.Url);
            Assert.Equal("http", u.Name);
            Assert.True(u.IsInactive);
        });

        logger.LogInformation("Start explicit start resource.");
        await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        var runningResourceEvent = await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Collection(runningResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5156", u.Url);
            Assert.Equal("http", u.Name);
        });

        // Dependent resource should now run.
        var dependentResourceRunningEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Collection(dependentResourceRunningEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5254", u.Url);
            Assert.Equal("http", u.Name);
        });

        await startTask.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        using var serviceAClient = app.CreateHttpClientWithResilience(notStartedResourceName, "http");
        Assert.Equal("Hello World!", await serviceAClient.GetStringAsync("/", token));

        logger.LogInformation("Stop resource.");
        await orchestrator.StopResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Finished, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Start resource again");
        await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Equal("Hello World!", await serviceAClient.GetStringAsync("/", token));

        await app.StopAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeforeResourceStartedEvent_NotFiredForExplicitStartOnInitialCreation(bool cancelStartupAfterStart)
    {
        const string testName = "before-start-event-explicit-start";
        using var testProgram = CreateTestProgram(testName, randomizePorts: true);

        var explicitStartEventCount = 0;
        var normalEventCount = 0;

        testProgram.ServiceABuilder.WithExplicitStart()
            .OnBeforeResourceStarted((_, _, _) =>
            {
                Interlocked.Increment(ref explicitStartEventCount);
                return Task.CompletedTask;
            });

        // ServiceB is a normal resource without explicit start
        testProgram.ServiceBBuilder
            .OnBeforeResourceStarted((_, _, _) =>
            {
                Interlocked.Increment(ref normalEventCount);
                return Task.CompletedTask;
            });

        var resourcesCreatedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        testProgram.AppBuilder.Eventing.Subscribe<AfterResourcesCreatedEvent>((_, _) =>
        {
            resourcesCreatedTcs.SetResult();
            return Task.CompletedTask;
        });

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();

        using var startupCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var startupToken = startupCts.Token;

        var startTask = app.StartAsync(startupToken);

        var normalResourceName = $"{testName}-serviceb";
        var explicitStartResourceName = $"{testName}-servicea";

        // Wait for normal resource to be running
        var normalResource = await rns.WaitForResourceAsync(normalResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, startupToken).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Wait for explicit start resource to be NotStarted
        await rns.WaitForResourceAsync(explicitStartResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.NotStarted, startupToken).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Wait for resource to finish being created.
        await resourcesCreatedTcs.Task.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Verify BeforeResourceStartedEvent was fired for normal resource but NOT for explicit start resource
        Assert.Equal(1, normalEventCount);
        Assert.Equal(0, explicitStartEventCount);

        await startTask.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        var servicePid = Assert.IsType<int>(GetResourcePropertyValue(normalResource, KnownProperties.Executable.Pid));
        using var serviceProcess = Process.GetProcessById(servicePid);
        Assert.False(serviceProcess.HasExited);
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(lifetime.ApplicationStopped.IsCancellationRequested);

        if (cancelStartupAfterStart)
        {
            // Exercise an expired startup budget deterministically, after startup has settled.
            startupCts.Cancel();
        }

        // A slow startup must not consume the shutdown phase's cancellation budget.
        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await serviceProcess.WaitForExitAsync(stopCts.Token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.True(serviceProcess.HasExited);
        Assert.True(lifetime.ApplicationStopped.IsCancellationRequested);
    }

    [Fact]
    public async Task BeforeResourceStartedEvent_FiredWhenExplicitStartResourceIsManuallyStarted()
    {
        const string testName = "before-start-event-manual-start";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        var eventCount = 0;

        testProgram.ServiceABuilder.WithExplicitStart()
            .OnBeforeResourceStarted((_, _, _) =>
            {
                Interlocked.Increment(ref eventCount);
                return Task.CompletedTask;
            });

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestTimeout);
        var token = cts.Token;

        // Start app in background
        var startTask = app.StartAsync(token);

        var explicitStartResourceName = $"{testName}-servicea";

        // Wait for the resource to be in NotStarted state
        var notStartedResourceEvent = await rns.WaitForResourceAsync(explicitStartResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Verify no event has been fired yet (initial creation should not fire the event)
        Assert.Equal(0, eventCount);

        // Manually start the resource
        await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        // Wait for the resource to be running
        await rns.WaitForResourceAsync(explicitStartResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        await startTask.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        // Verify that BeforeResourceStartedEvent WAS fired when manually started
        Assert.Equal(1, eventCount);

        await app.StopAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    public async Task BeforeResourceStartedEvent_FiredForNormalResourcesOnInitialStartup()
    {
        const string testName = "before-start-event-normal-resource";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        var eventCount = 0;

        // Don't call WithExplicitStart() - this is a normal resource
        testProgram.ServiceABuilder
            .OnBeforeResourceStarted((_, _, _) =>
            {
                Interlocked.Increment(ref eventCount);
                return Task.CompletedTask;
            });

        using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        Assert.Equal(1, eventCount);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    public async Task StartAsync_ThrowsWhenCancelled()
    {
        const string testName = "startasync-cancelled-during-startup";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false, includeIntegrationServices: false);

        using var cts = new CancellationTokenSource();
        testProgram.AppBuilder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        });

        using var app = testProgram.Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await app.StartAsync(cts.Token);
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    public async Task StartAsync_ThrowsWhenStopped()
    {
        const string testName = "startasync-stopped-during-startup";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false, includeIntegrationServices: false);

        testProgram.AppBuilder.Eventing.Subscribe<BeforeStartEvent>((evt, cancellationToken) =>
        {
            evt.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            return Task.CompletedTask;
        });

        using var app = testProgram.Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await app.StartAsync();
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    public async Task RunAsync_ThrowsWhenCancelled()
    {
        const string testName = "runasync-cancelled-by-caller-during-startup";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false, includeIntegrationServices: false);
        using var cts = new CancellationTokenSource();

        testProgram.AppBuilder.Eventing.Subscribe<BeforeStartEvent>((_, cancellationToken) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        });

        using var app = testProgram.Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await app.RunAsync(cts.Token);
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    public async Task RunAsync_DoesNotThrowWhenStopped()
    {
        const string testName = "runasync-stopped-during-startup";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false, includeIntegrationServices: false);

        testProgram.AppBuilder.Eventing.Subscribe<BeforeStartEvent>((evt, cancellationToken) =>
        {
            // Simulate ctrl+c by a user
            evt.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            return Task.CompletedTask;
        });

        using var app = testProgram.Build();

        await app.RunAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ExplicitStart_StartContainer()
    {
        const string testName = "explicit-start-container";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        var notStartedResourceName = $"{testName}-redis";
        var dependentResourceName = $"{testName}-serviceb";

        var containerBuilder = AddRedisContainer(testProgram.AppBuilder, notStartedResourceName)
            .WithEndpoint(port: 6379, targetPort: 6379, name: "tcp", env: "REDIS_PORT")
            .WithExplicitStart();

        containerBuilder.WithExplicitStart();
        testProgram.ServiceBBuilder.WaitFor(containerBuilder);

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
        var logger = app.Services.GetRequiredService<ILogger<DistributedApplicationTests>>();

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var token = cts.Token;

        var startTask = app.StartAsync(token);

        // On start, one resource won't be started and the other is waiting on it.
        var notStartedResourceEvent = await rns.WaitForResourceAsync(
            notStartedResourceName,
            e => e.Snapshot.State?.Text == KnownResourceStates.NotStarted,
            token
        ).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        var dependentResourceEvent = await rns.WaitForResourceAsync(
            dependentResourceName,
            e => e.Snapshot.State?.Text == KnownResourceStates.Waiting,
            token
        ).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        Assert.Collection(notStartedResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("tcp://localhost:6379", u.Url);
            Assert.True(u.IsInactive);
        });
        Assert.Collection(dependentResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5254", u.Url);
            Assert.Equal("http", u.Name);
            Assert.True(u.IsInactive);
        });

        // Source should be populated on non-started resources.
        Assert.Equal(RedisImageSource, notStartedResourceEvent.Snapshot.Properties.Single(p => p.Name == "container.image").Value?.ToString());
        Assert.Contains("TestProject.ServiceB.csproj", dependentResourceEvent.Snapshot.Properties.Single(p => p.Name == "project.path").Value?.ToString());

        logger.LogInformation("Start explicit start resource.");
        await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        var runningResourceEvent = await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Collection(runningResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("tcp://localhost:6379", u.Url);
        });

        // Dependent resource should now run.
        var dependentRunningResourceEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Collection(dependentRunningResourceEvent.Snapshot.Urls, u =>
        {
            Assert.Equal("http://localhost:5254", u.Url);
            Assert.Equal("http", u.Name);
        });

        logger.LogInformation("Stop resource.");
        await orchestrator.StopResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Exited, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        logger.LogInformation("Start resource again");
        await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        await startTask.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ExplicitStart_StartPersistentContainer()
    {
        foreach (var firstRun in new[] { true, false })
        {
            const string testName = "explicit-start-persistent-container";
            using var testProgram = CreateTestProgram(testName, randomizePorts: false);

            var notStartedResourceName = $"{testName}-redis";
            var dependentResourceName = $"{testName}-serviceb";

            var containerBuilder = AddRedisContainer(testProgram.AppBuilder, notStartedResourceName)
                .WithContainerName(notStartedResourceName)
                .WithPersistentLifetime()
                .WithEndpoint(port: 6379, targetPort: 6379, name: "tcp", env: "REDIS_PORT")
                .WithExplicitStart();

            containerBuilder.WithExplicitStart();
            testProgram.ServiceBBuilder.WaitFor(containerBuilder);

            using var app = testProgram.Build();
            var rns = app.Services.GetRequiredService<ResourceNotificationService>();
            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
            var logger = app.Services.GetRequiredService<ILogger<DistributedApplicationTests>>();

            using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.ExtraLongTimeoutDuration);
            var token = cts.Token;

            var startTask = app.StartAsync(token);

            ResourceEvent? notStartedResourceEvent = null;
            ResourceEvent? dependentResourceEvent = null;
            if (firstRun)
            {
                // On start, one resource won't be started and the other is waiting on it.
                notStartedResourceEvent = await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
                dependentResourceEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Waiting, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);

                Assert.Collection(notStartedResourceEvent.Snapshot.Urls, u =>
                {
                    Assert.Equal("tcp://localhost:6379", u.Url);
                    Assert.True(u.IsInactive);
                });
                Assert.Collection(dependentResourceEvent.Snapshot.Urls, u =>
                {
                    Assert.Equal("http://localhost:5254", u.Url);
                    Assert.Equal("http", u.Name);
                    Assert.True(u.IsInactive);
                });

                // Source should be populated on non-started resources.
                Assert.Equal(RedisImageSource, notStartedResourceEvent.Snapshot.Properties.Single(p => p.Name == "container.image").Value?.ToString());
                Assert.Contains("TestProject.ServiceB.csproj", dependentResourceEvent.Snapshot.Properties.Single(p => p.Name == "project.path").Value?.ToString());

                logger.LogInformation("Start explicit start resource.");
                await orchestrator.StartResourceAsync(notStartedResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            }

            var runningResourceEvent = await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            Assert.Collection(runningResourceEvent.Snapshot.Urls, u =>
            {
                Assert.Equal("tcp://localhost:6379", u.Url);
            });

            // Dependent resource should now run.
            var dependentRunningResourceEvent = await rns.WaitForResourceAsync(dependentResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            Assert.Collection(dependentRunningResourceEvent.Snapshot.Urls, u =>
            {
                Assert.Equal("http://localhost:5254", u.Url);
                Assert.Equal("http", u.Name);
            });

            logger.LogInformation("Stop resource.");
            await orchestrator.StopResourceAsync(runningResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Exited, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);

            // Stop the continer if this isn't the first run otherwise it'll stay running
            if (firstRun)
            {
                logger.LogInformation("Start resource again");
                await orchestrator.StartResourceAsync(runningResourceEvent.ResourceId, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
                await rns.WaitForResourceAsync(notStartedResourceName, e => e.Snapshot.State?.Text == KnownResourceStates.Running, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            }

            await startTask.DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            await app.StopAsync(token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
        }
    }

    [Fact]
    public void RegisteredLifecycleHookIsExecutedWhenRunSynchronously()
    {
        var exceptionMessage = "Exception from lifecycle hook to prove it ran!";

        using var testProgram = CreateTestProgram("lifecycle-hook-executed-sync");
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook((sp) =>
        {
            return new CallbackLifecycleHook((appModel, cancellationToken) =>
            {
                Assert.NotNull(appModel);

                throw new DistributedApplicationException(exceptionMessage);
            });
        });
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        var ex = Assert.Throws<AggregateException>(testProgram.Run);
        Assert.IsType<DistributedApplicationException>(ex.InnerExceptions.First());
        Assert.Equal(exceptionMessage, ex.InnerExceptions.First().Message);
    }

    [Fact]
    public void TryAddWillNotAddTheSameLifecycleHook()
    {
        using var testProgram = CreateTestProgram("lifecycle-hook-duplicates");

        var callback1 = (IServiceProvider sp) => new DummyLifecycleHook();
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.TryAddLifecycleHook(callback1);
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        var callback2 = (IServiceProvider sp) => new DummyLifecycleHook();
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.TryAddLifecycleHook(callback2);
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        var lifecycleHookDescriptors = testProgram.AppBuilder.Services.Where(sd => sd.ServiceType == typeof(IDistributedApplicationLifecycleHook));
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        Assert.Single(lifecycleHookDescriptors, sd => sd.ImplementationFactory == callback1);
        Assert.DoesNotContain(lifecycleHookDescriptors, sd => sd.ImplementationFactory == callback2);
    }

    [Fact]
    public async Task AfterEndpointsAllocatedLifecycleHookIsNotCalled()
    {
        using var testProgram = CreateTestProgram("after-endpoints-allocated-hook-not-called");
        var tcs = new TaskCompletionSource<DistributedApplicationModel>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        testProgram.AppBuilder.Services.AddLifecycleHook(sp => new CheckAllocatedEndpointsLifecycleHook(tcs));
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.False(tcs.Task.IsCompleted);
    }

#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
    private sealed class CheckAllocatedEndpointsLifecycleHook(TaskCompletionSource<DistributedApplicationModel> tcs) : IDistributedApplicationLifecycleHook
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
    {
        public Task AfterEndpointsAllocatedAsync(DistributedApplicationModel appModel, CancellationToken cancellationToken = default)
        {
            tcs.TrySetResult(appModel);

            return Task.CompletedTask;
        }
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/9340")]
    public async Task TestServicesWithMultipleReplicas()
    {
        var replicaCount = 3;

        using var testProgram = CreateTestProgram("multi-replica-svcs");

        testProgram.ServiceBBuilder.WithReplicas(replicaCount);

        await using var app = testProgram.Build();

        var logger = app.Services.GetRequiredService<ILogger<DistributedApplicationTests>>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        logger.LogInformation("Make sure services A and C are running");
        using var clientA = app.CreateHttpClient(testProgram.ServiceABuilder.Resource.Name, "http");
        using var clientC = app.CreateHttpClient(testProgram.ServiceCBuilder.Resource.Name, "http");

        await Task.WhenAll(clientA.GetStringAsync("/pid"), clientC.GetStringAsync("/pid")).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        // We should get 3 distinct PIDs from service B
        Dictionary<int, bool> pids = [];

        var uri = app.GetEndpoint(testProgram.ServiceBBuilder.Resource.Name, "http");

        var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        while (!cts.IsCancellationRequested)
        {
            using var clientB = new HttpClient();
            var url = $"{uri}pid";
            logger.LogInformation("Calling PID API at {Url}", url);
            var pidText = await clientB.GetStringAsync(url).DefaultTimeout();
            if (!string.IsNullOrEmpty(pidText))
            {
                var pid = int.Parse(pidText, CultureInfo.InvariantCulture);
                if (pids.TryAdd(pid, true))
                {
                    logger.LogInformation("PID API returned new value: {PID}", pid);

                    if (pids.Count == replicaCount)
                    {
                        logger.LogInformation("Success! We heard from all {ReplicaCount} replicas.", replicaCount);
                        break;
                    }
                }
            }

            await Task.Delay(100);
        }

        Assert.Equal(3, pids.Count);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyContainerArgs()
    {
        using var testProgram = CreateTestProgram("verify-container-args");

        AddRedisContainer(testProgram.AppBuilder, "verify-container-args-redis")
            .WithArgs("redis-cli", "-h", "host.docker.internal", "-p", "9999", "MONITOR")
            .WithContainerRuntimeArgs("--add-host", "testlocalhost:127.0.0.1");

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var list = await s.ListAsync<Container>().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.Collection(list,
            item =>
            {
                Assert.Equal(RedisImageSource, item.Spec.Image);
                Assert.Equal(["redis-cli", "-h", "host.docker.internal", "-p", "9999", "MONITOR"], item.Spec.Args);
                Assert.Equal(["--add-host", "testlocalhost:127.0.0.1"], item.Spec.RunArgs);
            });

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyContainerCreateFile()
    {
        using var testProgram = CreateTestProgram("verify-container-create-file", trustDeveloperCertificate: false);

        var destination = "/tmp";
        var umask = UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        var createFileEntries = new List<ContainerFileSystemItem>
        {
            new ContainerDirectory
            {
                Name = "test-folder",
                Owner = 1000,
                Entries = [
                    new ContainerFile
                    {
                        Name = "test.txt",
                        Contents = "Hello World!",
                        Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    },
                    new ContainerFile
                    {
                        Name = "test2.sh",
                        SourcePath = "/tmp/test2.sh",
                        Mode = UnixFileMode.UserExecute | UnixFileMode.UserWrite | UnixFileMode.UserRead,
                    },
                    new ContainerOpenSSLCertificateFile
                    {
                        Name = "testcert.pem",
                        Contents = "value",
                    },
                ],
            },
        };

        AddRedisContainer(testProgram.AppBuilder, "verify-container-create-file-redis")
            .WithContainerFiles(destination, createFileEntries, umask: umask);

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var list = await s.ListAsync<Container>().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.Collection(list,
            item =>
            {
                Assert.Equal(RedisImageSource, item.Spec.Image);
                Assert.Equal(new List<ContainerCreateFileSystem>
                {
                    new ContainerCreateFileSystem
                    {
                        Destination = destination,
                        Umask = (int?)umask,
                        Entries = createFileEntries.Select(e => e.ToContainerFileSystemEntry()).ToList(),
                    }
                },
                item.Spec.CreateFiles);
            });

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyRedisWithCertificateKeyPair()
    {
        const string testName = "verify-redis-with-certificate";
        using var testProgram = CreateTestProgram(testName, trustDeveloperCertificate: false);

        // Create a test certificate
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var redis = testProgram.AppBuilder.AddRedis($"{testName}-redis")
            .WithHttpsCertificate(cert);

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var list = await s.ListAsync<Container>().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var redisContainer = Assert.Single(list, c => c.Metadata.Name.StartsWith($"{testName}-redis"));

        Assert.NotNull(redisContainer.Spec.Args);
        Assert.Equal(2, redisContainer.Spec.Args.Count);
        // Verify that arguments are passed as shell command
        Assert.Equal("-c", redisContainer.Spec.Args[0]);
        Assert.Contains("--tls-cert-file", redisContainer.Spec.Args[1]);
        Assert.Contains("--tls-key-file", redisContainer.Spec.Args[1]);
        Assert.Contains("--tls-auth-clients", redisContainer.Spec.Args[1]);
        Assert.Contains("--tls-port", redisContainer.Spec.Args[1]);
        Assert.Contains("--port", redisContainer.Spec.Args[1]);

        // Verify both endpoints exist (TLS on 6380, non-TLS on 6379)
        Assert.NotNull(redisContainer.Spec.Ports);
        Assert.Contains(redisContainer.Spec.Ports, p => p.ContainerPort == 6380);
        Assert.Contains(redisContainer.Spec.Ports, p => p.ContainerPort == 6379);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Theory]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    [RequiresFeature(TestFeature.DevCert)]
    [InlineData(false, false, false, false, CertificateTrustScope.Append)]
    [InlineData(false, true, true, false, CertificateTrustScope.Append)]
    [InlineData(true, false, false, false, CertificateTrustScope.Append)]
    [InlineData(false, false, false, false, CertificateTrustScope.Override)]
    [InlineData(false, true, true, false, CertificateTrustScope.Override)]
    [InlineData(true, false, false, false, CertificateTrustScope.Override)]
    [InlineData(false, false, false, true, CertificateTrustScope.Override)]
    [InlineData(false, true, true, true, CertificateTrustScope.Override)]
    [InlineData(true, false, false, true, CertificateTrustScope.Override)]
    [InlineData(false, false, false, false, CertificateTrustScope.None)]
    [InlineData(false, true, false, false, CertificateTrustScope.None)]
    [InlineData(true, false, false, false, CertificateTrustScope.None)]
    public async Task VerifyContainerIncludesExpectedDevCertificateConfiguration(bool? implicitTrust, bool? explicitTrust, bool expectDevCert, bool overridePaths, CertificateTrustScope trustScope)
    {
        using var testProgram = CreateTestProgram("verify-container-dev-cert", trustDeveloperCertificate: implicitTrust);

        var container = AddRedisContainer(testProgram.AppBuilder, "verify-container-dev-cert-redis")
            .WithoutHttpsCertificate();
        if (explicitTrust.HasValue)
        {
            container.WithDeveloperCertificateTrust(explicitTrust.Value);
        }

        var expectedDestination = "/usr/lib/ssl/aspire";
        var expectedDefaultCertificateDirs = new List<string>();
        var expectedDefaultBundleFiles = new List<string>();
        if (overridePaths)
        {
            expectedDestination = "/usr/lib/ssl/someotherpath";
            expectedDefaultCertificateDirs.Add("/usr/lib/someothercertpath");
            expectedDefaultCertificateDirs.Add("/usr/share/lib/anotherpath");
            expectedDefaultBundleFiles.Add("/usr/lib/somessl/cert.pem");
            expectedDefaultBundleFiles.Add("/usr/share/certfile.pem");

            container.WithContainerCertificatePaths(customCertificatesDestination: expectedDestination, defaultCertificateBundlePaths: expectedDefaultBundleFiles, defaultCertificateDirectoryPaths: expectedDefaultCertificateDirs);
        }
        else
        {
            expectedDefaultCertificateDirs.AddRange(ContainerCertificatePathsAnnotation.DefaultCertificateDirectoriesPaths);
            expectedDefaultBundleFiles.AddRange(ContainerCertificatePathsAnnotation.DefaultCertificateBundlePaths);
        }

        container.WithCertificateTrustScope(trustScope);

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var dc = app.Services.GetRequiredService<IDeveloperCertificateService>();
        var list = await s.ListAsync<Container>().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.Collection(list,
            item =>
            {
                Assert.Equal(RedisImageSource, item.Spec.Image);

                if (expectDevCert)
                {
                    Assert.NotNull(item.Spec.Env);
                    if (trustScope == CertificateTrustScope.Append)
                    {
                        Assert.DoesNotContain(item.Spec.Env, e => e.Name == "SSL_CERT_FILE");
                    }
                    else if (trustScope == CertificateTrustScope.Override)
                    {
                        Assert.Collection(item.Spec.Env.Where(e => e.Name == "SSL_CERT_FILE"),
                            certFile =>
                            {
                                Assert.Equal("SSL_CERT_FILE", certFile.Name);
                                Assert.Equal($"{expectedDestination}/cert.pem", certFile.Value);
                            });
                    }

                    Assert.Collection(item.Spec.Env.Where(e => e.Name == "SSL_CERT_DIR"),
                        certDir =>
                        {
                            Assert.Equal("SSL_CERT_DIR", certDir.Name);
                            Assert.NotNull(certDir.Value);
                            var certDirPaths = certDir.Value.Split(':');
                            Assert.Contains($"{expectedDestination}/certs", certDirPaths);
                            if (trustScope == CertificateTrustScope.Append)
                            {
                                foreach (var expectedPath in expectedDefaultCertificateDirs)
                                {
                                    Assert.Contains(expectedPath, certDirPaths);
                                }
                            }
                        });

                    if (trustScope == CertificateTrustScope.None)
                    {
                        Assert.Empty(item.Spec?.PemCertificates?.Certificates ?? []);
                        return;
                    }

                    foreach (var cert in dc.Certificates)
                    {
                        var foundCert = Assert.Single(item.Spec?.PemCertificates?.Certificates ?? [], c => string.Equals(c.Thumbprint, cert.Thumbprint, StringComparison.Ordinal));
                        if (cert.IsAspNetCoreDevelopmentCertificate())
                        {
                            Assert.True(X509Certificate2.CreateFromPem(foundCert.Contents).IsAspNetCoreDevelopmentCertificate());
                        }
                    }

                    if (trustScope == CertificateTrustScope.Override)
                    {
                        Assert.Equal(expectedDefaultBundleFiles.Count, item.Spec?.PemCertificates?.OverwriteBundlePaths?.Count ?? 0);
                        foreach (var bundlePath in expectedDefaultBundleFiles)
                        {
                            Assert.Contains(bundlePath, item.Spec?.PemCertificates?.OverwriteBundlePaths ?? []);
                        }
                    }
                }
                else
                {
                    Assert.Empty(item.Spec?.PemCertificates?.Certificates ?? []);
                }
            });

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyContainerSucceedsWithCreateFileContinueOnError()
    {
        using var testProgram = CreateTestProgram("verify-container-continue-on-error", trustDeveloperCertificate: false);

        var container = AddRedisContainer(testProgram.AppBuilder, "verify-container-continue-on-error-redis")
            .WithContainerFiles("/tmp", [
                new ContainerOpenSSLCertificateFile
                {
                    Name = "invalid-cert.pem",
                    Contents = "not a real cert",
                    // This would normally cause the container to fail, but with ContinueOnError it should be ignored.
                    ContinueOnError = true,
                },
            ]);

        await using var app = testProgram.Build();

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        var s = app.Services.GetRequiredService<IKubernetesService>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var dependentRunningResourceEvent = await rns.WaitForResourceAsync(container.Resource.Name, e => e.Snapshot.State?.Text == KnownResourceStates.Running).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    [RequiresFeature(TestFeature.DevCert)]
    public async Task VerifyEnvironmentVariablesAvailableInCertificateTrustConfigCallback()
    {
        using var testProgram = CreateTestProgram("verify-env-vars-in-cert-callback", trustDeveloperCertificate: true);

        var value = "SomeValue";
        var container = AddRedisContainer(testProgram.AppBuilder, "verify-env-vars-in-cert-callback-redis")
            .WithEnvironment("INITIAL_ENV_VAR", "InitialValue")
            .WithEnvironment("INITIAL_REFERENCE_EXPRESSION", ReferenceExpression.Create($"{value}"))
            .WithCertificateTrustConfiguration(ctx =>
            {
                if (ctx.EnvironmentVariables.ContainsKey("INITIAL_ENV_VAR"))
                {
                    // Add an additional environment variable in the callback
                    ctx.EnvironmentVariables["CALLBACK_ADDED_VAR"] = "CallbackValue";
                    var initialRE = Assert.IsType<ReferenceExpression>(ctx.EnvironmentVariables["INITIAL_REFERENCE_EXPRESSION"]);
                    ctx.EnvironmentVariables["INITIAL_REFERENCE_EXPRESSION"] = ReferenceExpression.Create($"{initialRE}_AppendedInCallback");
                }

                return Task.CompletedTask;
            });

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(
            s,
            $"verify-env-vars-in-cert-callback-redis-{ReplicaIdRegex}-{suffix}",
            r => r.Spec.Env != null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer);
        Assert.NotNull(redisContainer.Spec.Env);

        // Verify both environment variables are present in the final container spec
        Assert.Single(redisContainer.Spec.Env, e => e.Name == "INITIAL_ENV_VAR" && e.Value == "InitialValue");
        Assert.Single(redisContainer.Spec.Env, e => e.Name == "CALLBACK_ADDED_VAR" && e.Value == "CallbackValue");
        Assert.Single(redisContainer.Spec.Env, e => e.Name == "INITIAL_REFERENCE_EXPRESSION" && e.Value == $"{value}_AppendedInCallback");

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyEnvironmentVariablesAppliedWithoutCertificateTrustConfig()
    {
        // Don't apply developer certificate trust so the config callback shouldn't be invoked
        using var testProgram = CreateTestProgram("verify-env-vars-in-cert-callback", trustDeveloperCertificate: false);

        var value = "SomeValue";
        var container = AddRedisContainer(testProgram.AppBuilder, "verify-env-vars-in-cert-callback-redis")
            .WithEnvironment("INITIAL_ENV_VAR", "InitialValue")
            .WithEnvironment("INITIAL_REFERENCE_EXPRESSION", ReferenceExpression.Create($"{value}"))
            .WithCertificateTrustConfiguration(ctx =>
            {
                Assert.Fail("Certificate trust configuration callback should not be invoked when developer certificate trust is not applied.");

                return Task.CompletedTask;
            });

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(
            s,
            $"verify-env-vars-in-cert-callback-redis-{ReplicaIdRegex}-{suffix}",
            r => r.Spec.Env != null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer);
        Assert.NotNull(redisContainer.Spec.Env);

        // Verify both environment variables are present in the final container spec
        Assert.Single(redisContainer.Spec.Env, e => e.Name == "INITIAL_ENV_VAR" && e.Value == "InitialValue");
        Assert.Single(redisContainer.Spec.Env, e => e.Name == "INITIAL_REFERENCE_EXPRESSION" && e.Value == $"{value}");

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyContainerStopStartWorks()
    {
        using var testProgram = CreateTestProgram("container-start-stop", randomizePorts: false);

        const string containerName = "container-start-stop-redis";
        AddRedisContainer(testProgram.AppBuilder, containerName)
            .WithEndpoint(targetPort: 6379, name: "tcp", env: "REDIS_PORT");

        await using var app = testProgram.Build();

        var events = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        var beforeResourceStartedEvents = Channel.CreateUnbounded<BeforeResourceStartedEvent>();
        events.Subscribe<BeforeResourceStartedEvent>(async (e, ct) =>
        {
            await beforeResourceStartedEvents.Writer.WriteAsync(e, ct);
        });

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestLongTimeout);
        var token = cts.Token;

        var containerPattern = $"{containerName}-{ReplicaIdRegex}-{suffix}";
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(kubernetes, containerPattern, r => r.Status?.State == ContainerState.Running, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(redisContainer);

        // Initial startup event.
        await beforeResourceStartedEvents.Reader.ReadAsync().DefaultTimeout();

        await orchestrator.StopResourceAsync(redisContainer.Metadata.Name, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(kubernetes, containerPattern, r => r.Status?.State == ContainerState.Exited, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(redisContainer);

        await orchestrator.StartResourceAsync(redisContainer.Metadata.Name, token);

        // Restart event.
        await beforeResourceStartedEvents.Reader.ReadAsync().DefaultTimeout();

        redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(kubernetes, containerPattern, r => r.Status?.State == ContainerState.Running, token);
        Assert.NotNull(redisContainer);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    public async Task VerifyExecutableStopStartWorks()
    {
        const string testName = "executable-start-stop";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        await using var app = testProgram.Build();

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();
        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestrator>();
        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestLongTimeout);
        var token = cts.Token;

        await app.StartAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var executablePattern = $"{testName}-servicea-{ReplicaIdRegex}-{suffix}";
        var serviceA = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, executablePattern, r => r.Status?.State == ExecutableState.Running, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(serviceA);
        using var serviceAClient = app.CreateHttpClientWithResilience(testProgram.ServiceABuilder.Resource.Name, "http");
        Assert.Equal("Hello World!", await serviceAClient.GetStringAsync("/", token));

        await orchestrator.StopResourceAsync(serviceA.Metadata.Name, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        serviceA = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, executablePattern, r => r.Status?.State == ExecutableState.Finished, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(serviceA);

        await orchestrator.StartResourceAsync(serviceA.Metadata.Name, token).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        serviceA = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, executablePattern, r => r.Status?.State == ExecutableState.Running, token).DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.NotNull(serviceA);
        Assert.Equal("Hello World!", await serviceAClient.GetStringAsync("/", token));

        await app.StopAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task SpecifyingEnvPortInEndpointFlowsToEnv()
    {
        const string testName = "ports-flow-to-env";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        testProgram.ServiceABuilder
            .WithHttpEndpoint(name: "http0", env: "PORT0");

        AddRedisContainer(testProgram.AppBuilder, $"{testName}-redis")
            .WithEndpoint(targetPort: 6379, name: "tcp", env: "REDIS_PORT");

        testProgram.AppBuilder.AddNodeApp($"{testName}-nodeapp", "fakePath", "fake.js")
            .WithHttpEndpoint(port: 5031, env: "PORT");

        await using var app = testProgram.Build();

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(kubernetes, $"{testName}-redis-{ReplicaIdRegex}-{suffix}", r => r.Status?.EffectiveEnv is not null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(redisContainer);

        var serviceA = await KubernetesHelper.GetResourceByNameAsync<Executable>(kubernetes, $"{testName}-servicea", suffix!, r => r.Status?.EffectiveEnv is not null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(serviceA);

        var nodeApp = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, $"{testName}-nodeapp-{ReplicaIdRegex}-{suffix}", r => r.Status?.EffectiveEnv is not null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(nodeApp);

        Assert.Equal(RedisImageSource, redisContainer.Spec.Image);
        Assert.Equal("6379", GetEnv(redisContainer.Spec.Env, "REDIS_PORT"));
        Assert.Equal("6379", GetEnv(redisContainer.Status!.EffectiveEnv, "REDIS_PORT"));

        Assert.Equal($"{{{{- portForServing \"{testName}-servicea-http0-{suffix}\" -}}}}", GetEnv(serviceA.Spec.Env, "PORT0"));
        var serviceAPortValue = GetEnv(serviceA.Status!.EffectiveEnv, "PORT0");
        Assert.False(string.IsNullOrEmpty(serviceAPortValue));
        Assert.NotEqual(0, int.Parse(serviceAPortValue, CultureInfo.InvariantCulture));

        Assert.Equal($"{{{{- portForServing \"{testName}-nodeapp-{suffix}\" -}}}}", GetEnv(nodeApp.Spec.Env, "PORT"));
        var nodeAppPortValue = GetEnv(nodeApp.Status!.EffectiveEnv, "PORT");
        Assert.False(string.IsNullOrEmpty(nodeAppPortValue));
        Assert.NotEqual(0, int.Parse(nodeAppPortValue, CultureInfo.InvariantCulture));

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        static string? GetEnv(IEnumerable<EnvVar>? envVars, string name)
        {
            Assert.NotNull(envVars);
            return Assert.Single(envVars, e => e.Name == name).Value;
        }
    }

    [Fact]
    public async Task StartAsync_DashboardUrls_DisplayPropertiesSet()
    {
        const string testName = "dashboard-urls-display";
        var args = new string[] {
            $"{KnownAspNetCoreConfigNames.Urls}=https://localhost:0;http://localhost:0",
            $"{KnownConfigNames.DashboardOtlpGrpcEndpointUrl}=http://localhost:0"
        };
        using var testProgram = CreateTestProgram(testName, args: args, disableDashboard: false);

        await using var app = testProgram.Build();

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var aspireDashboard = model.Resources.Single(r => r.Name == KnownResourceNames.AspireDashboard);

        var dashboardUrls = aspireDashboard.Annotations.OfType<ResourceUrlAnnotation>().ToList();
        Assert.Collection(dashboardUrls,
            u => Assert.Equal("Dashboard (https)", u.DisplayText),
            u => Assert.Equal("Dashboard (http)", u.DisplayText),
            u => Assert.Equal("otlp-grpc", u.DisplayText));

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Theory]
    [InlineData(KnownConfigNames.DashboardFrontendBrowserToken)]
    [InlineData(KnownConfigNames.Legacy.DashboardFrontendBrowserToken)]
    public async Task StartAsync_DashboardAuthConfig_PassedToDashboardProcess(string tokenEnvVarName)
    {
        const string testName = "dashboard-auth-config";
        var browserToken = "ThisIsATestToken";
        var args = new string[] {
            $"{KnownAspNetCoreConfigNames.Urls}=http://localhost:0",
            $"{KnownConfigNames.DashboardOtlpGrpcEndpointUrl}=http://localhost:0",
            $"{tokenEnvVarName}={browserToken}"
        };
        using var testProgram = CreateTestProgram(testName, args: args, disableDashboard: false);

        await using var app = testProgram.Build();

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var aspireDashboard = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, $"aspire-dashboard-{ReplicaIdRegex}-{suffix}", r => r.Status?.EffectiveEnv is not null).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        Assert.NotNull(aspireDashboard);

        Assert.Equal("BrowserToken", GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__FRONTEND__AUTHMODE"));
        Assert.Equal("ThisIsATestToken", GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__FRONTEND__BROWSERTOKEN"));

        Assert.Equal("ApiKey", GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__OTLP__AUTHMODE"));
        var keyBytes = Convert.FromHexString(GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__OTLP__PRIMARYAPIKEY")!);
        Assert.Equal(16, keyBytes.Length);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        static string? GetEnv(IEnumerable<EnvVar>? envVars, string name)
        {
            Assert.NotNull(envVars);
            return Assert.Single(envVars, e => e.Name == name).Value;
        }
    }

    [Fact]
    public async Task StartAsync_UnsecuredAllowAnonymous_PassedToDashboardProcess()
    {
        const string testName = "dashboard-allow-anonymous";
        var args = new string[] {
            $"{KnownAspNetCoreConfigNames.Urls}=http://localhost:0",
            $"{KnownConfigNames.DashboardOtlpGrpcEndpointUrl}=http://localhost:0",
            $"{KnownConfigNames.DashboardUnsecuredAllowAnonymous}=true"
        };
        using var testProgram = CreateTestProgram(testName, args: args, disableDashboard: false);

        await using var app = testProgram.Build();

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var aspireDashboard = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, $"aspire-dashboard-{ReplicaIdRegex}-{suffix}", r => r.Status?.EffectiveEnv is not null).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        Assert.NotNull(aspireDashboard);

        Assert.Equal("Unsecured", GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__FRONTEND__AUTHMODE"));
        Assert.Equal("Unsecured", GetEnv(aspireDashboard.Spec.Env, "DASHBOARD__OTLP__AUTHMODE"));

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        static string? GetEnv(IEnumerable<EnvVar>? envVars, string name)
        {
            Assert.NotNull(envVars);
            return Assert.Single(envVars, e => e.Name == name).Value;
        }
    }

    [Fact]
    public async Task StartAsync_ResourceServiceEndpointUrl_PassedToDashboardServiceHost()
    {
        const string testName = "dashboard-resource-service-endpoint-url";
        var resourceServicePort = await Network.GetAvailablePortAsync();
        var configuredResourceServiceUrl = $"http://localhost:{resourceServicePort}";
        var args = new string[] {
            $"{KnownConfigNames.ResourceServiceEndpointUrl}={configuredResourceServiceUrl}"
        };
        using var testProgram = CreateTestProgram(testName, args: args, disableDashboard: false, randomizePorts: false);

        await using var app = testProgram.Build();

        var dashboardServiceHost = app.Services.GetRequiredService<DashboardServiceHost>();
        await ((IHostedService)dashboardServiceHost).StartAsync(CancellationToken.None);

        try
        {
            var resourceServiceUri = await dashboardServiceHost.GetResourceServiceUriAsync();
            Assert.Equal(configuredResourceServiceUrl, resourceServiceUri.TrimEnd('/'));
        }
        finally
        {
            await ((IHostedService)dashboardServiceHost).StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("apphost.dev.localhost", "localhost")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("[::1]", "[::1]")]
    public async Task StartAsync_ResourceServiceEndpointUrl_RandomizePortsIgnoresConfiguredPort(string host, string expectedHost)
    {
        const string testName = "dashboard-resource-service-randomize-ports";
        const int hardcodedPort = 5000;
        var configuredResourceServiceUrl = $"http://{host}:{hardcodedPort}";
        var args = new string[] {
            $"{KnownConfigNames.ResourceServiceEndpointUrl}={configuredResourceServiceUrl}"
        };
        using var testProgram = CreateTestProgram(testName, args: args, disableDashboard: false, randomizePorts: true);

        await using var app = testProgram.Build();

        var dashboardServiceHost = app.Services.GetRequiredService<DashboardServiceHost>();
        await ((IHostedService)dashboardServiceHost).StartAsync(CancellationToken.None);

        try
        {
            var resourceServiceUri = await dashboardServiceHost.GetResourceServiceUriAsync();
            var actualUri = new Uri(resourceServiceUri);

            // When RandomizePorts is true (e.g. --isolated mode), the configured port should be
            // ignored and a dynamic port assigned instead to avoid collisions.
            Assert.NotEqual(hardcodedPort, actualUri.Port);
            Assert.Equal(expectedHost, actualUri.Host);
        }
        finally
        {
            await ((IHostedService)dashboardServiceHost).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyDockerWithEntrypointWorks()
    {
        const string testName = "docker-entrypoint";
        using var testProgram = CreateTestProgram(testName);

        AddRedisContainer(testProgram.AppBuilder, $"{testName}-redis")
            .WithEntrypoint("bob");

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(s, $"{testName}-redis-{ReplicaIdRegex}-{suffix}",
            r => r.Status?.State == ContainerState.FailedToStart && (r.Status?.Message.Contains("bob") ?? false)).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer);
        Assert.Equal(RedisImageSource, redisContainer.Spec.Image);
        Assert.Equal("bob", redisContainer.Spec.Command);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyDockerWithBindMountWorksWithAbsolutePaths()
    {
        const string testName = "docker-bindmount-absolute";
        using var testProgram = CreateTestProgram(testName);

        var sourcePath = Path.GetFullPath("/etc/path-here");
        AddRedisContainer(testProgram.AppBuilder, $"{testName}-redis")
            .WithBindMount(sourcePath, "path-here");

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(
                s,
                $"{testName}-redis-{ReplicaIdRegex}-{suffix}", r => r.Spec.VolumeMounts != null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer.Spec.VolumeMounts);
        Assert.NotEmpty(redisContainer.Spec.VolumeMounts);
        Assert.Equal(sourcePath, redisContainer.Spec.VolumeMounts[0].Source);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyDockerWithBindMountWorksWithRelativePaths()
    {
        const string testName = "docker-bindmount-relative";
        using var testProgram = CreateTestProgram(testName);

        AddRedisContainer(testProgram.AppBuilder, $"{testName}-redis")
            .WithBindMount("etc/path-here", "path-here");

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(
            s,
            $"{testName}-redis-{ReplicaIdRegex}-{suffix}", r => r.Spec.VolumeMounts != null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer.Spec.VolumeMounts);
        Assert.NotEmpty(redisContainer.Spec.VolumeMounts);
        Assert.NotEqual("etc/path-here", redisContainer.Spec.VolumeMounts[0].Source);
        Assert.True(Path.IsPathRooted(redisContainer.Spec.VolumeMounts[0].Source));

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyDockerWithVolumeWorksWithName()
    {
        const string testName = "docker-volume";
        using var testProgram = CreateTestProgram(testName);

        AddRedisContainer(testProgram.AppBuilder, $"{testName}-redis")
            .WithVolume($"{testName}-volume", "/path-here");

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;
        var redisContainer = await KubernetesHelper.GetResourceByNameMatchAsync<Container>(
                s,
                $"{testName}-redis-{ReplicaIdRegex}-{suffix}", r => r.Spec.VolumeMounts != null).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        Assert.NotNull(redisContainer.Spec.VolumeMounts);
        Assert.NotEmpty(redisContainer.Spec.VolumeMounts);
        Assert.Equal($"{testName}-volume", redisContainer.Spec.VolumeMounts[0].Source);

        var containerVolume = Assert.Single(await s.ListAsync<ContainerVolume>().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout));
        Assert.Equal($"{testName}-volume", containerVolume.Spec.Name);
        Assert.Equal(ContainerVolumeState.Ready, containerVolume.Status?.State);

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task KubernetesHasResourceNameForContainersAndExes()
    {
        const string testName = "kube-resource-names";
        using var testProgram = CreateTestProgram(testName, includeIntegrationServices: true);

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var expectedExeResources = new HashSet<string>()
        {
            $"{testName}-servicea",
            $"{testName}-serviceb",
            $"{testName}-servicec",
            $"{testName}-workera",
            $"{testName}-integrationservicea"
        };

        var expectedContainerResources = new HashSet<string>()
        {
            $"{testName}-redis",
            $"{testName}-postgres"
        };

        await foreach (var resource in s.WatchAsync<Container>().DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout))
        {
            Assert.True(resource.Item2.Metadata.Annotations.TryGetValue(Container.ResourceNameAnnotation, out var value));
            if (expectedContainerResources.Contains(value))
            {
                expectedContainerResources.Remove(value);
            }

            if (expectedContainerResources.Count == 0)
            {
                break;
            }
        }

        await foreach (var resource in s.WatchAsync<Executable>().DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout))
        {
            Assert.True(resource.Item2.Metadata.Annotations.TryGetValue(Executable.ResourceNameAnnotation, out var value));
            if (expectedExeResources.Contains(value))
            {
                expectedExeResources.Remove(value);
            }

            if (expectedExeResources.Count == 0)
            {
                break;
            }
        }
    }

    [Fact]
    public async Task ReplicasAndProxylessEndpointThrows()
    {
        const string testName = "replicas-no-proxyless-endpoints";
        using var testProgram = CreateTestProgram(testName);
        testProgram.ServiceABuilder.WithReplicas(2).WithEndpoint("http", endpoint =>
        {
            endpoint.IsProxied = false;
        });

        await using var app = testProgram.Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout));
        Assert.Equal($"Resource '{testName}-servicea' uses multiple replicas and a proxy-less endpoint 'http'. These features do not work together.", ex.Message);
    }

    [Fact]
    public async Task ProxylessEndpointWithoutPortIsAllocated()
    {
        const string testName = "proxyess-endpoint-without-port";
        using var testProgram = CreateTestProgram(testName);
        testProgram.ServiceABuilder.WithEndpoint("http", endpoint =>
        {
            endpoint.Port = null;
            endpoint.IsProxied = false;
        });

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var endpoint = testProgram.ServiceABuilder.Resource.GetEndpoint("http");
        var allocatedEndpointSnapshot = Assert.Single(endpoint.EndpointAnnotation.AllAllocatedEndpoints);
        var allocatedEndpoint = await allocatedEndpointSnapshot.Snapshot.GetValueAsync().DefaultTimeout();
        Assert.InRange(allocatedEndpoint.Port, 10000, 32767);
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/8728")]
    public async Task ProxylessEndpointWorks()
    {
        const string testName = "proxyless-endpoint-works";
        using var testProgram = CreateTestProgram(testName);

        var port = await Network.GetAvailablePortAsync();
        testProgram.ServiceABuilder
            .WithEndpoint("http", e =>
            {
                e.Port = port;
                e.TargetPort = port;
                e.IsProxied = false;
            });

        await using var app = testProgram.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var client = app.CreateHttpClientWithResilience($"{testName}-servicea", "http");

        var result = await client.GetStringAsync("pid").DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(result);

        // Check that endpoint from launchsettings doesn't work
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var client2 = new HttpClient(new SocketsHttpHandler
            {
                // Provide a timeout to avoid long timeout while trying to connect.
                ConnectTimeout = TimeSpan.FromSeconds(2)
            });
            await client2.GetStringAsync("http://localhost:5156/pid");
        }).DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
    }

    [Fact]
    [OuterloopTest("Long-running endpoint proxy test")]
    [RequiresFeature(TestFeature.SSLCertificate)]
    public async Task ProxylessAndProxiedEndpointBothWorkOnSameResource()
    {
        const string testName = "proxyless-and-proxied-endpoints";
        using var testProgram = CreateTestProgram(testName);

        var port = await Network.GetAvailablePortAsync();
        testProgram.ServiceABuilder
            .WithEndpoint("http", e =>
            {
                e.Port = port;
                e.TargetPort = port;
                e.IsProxied = false;
            }, createIfNotExists: false)
            .WithEndpoint("https", e =>
            {
                e.UriScheme = "https";
                e.Port = 1543;
            }, createIfNotExists: true);

        await using var app = testProgram.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var token = cts.Token;

        // Wait for servicea to be ready
        await app.WaitForTextAsync("Content root path:", resourceName: testProgram.ServiceABuilder.Resource.Name).DefaultTimeout(TestConstants.LongTimeoutDuration);

        var urls = string.Empty;
        var httpEndPoint = app.GetEndpoint(testProgram.ServiceABuilder.Resource.Name, endpointName: "http");
        while (true)
        {
            try
            {
                using var client = new HttpClient();
                urls = await client.GetStringAsync($"{httpEndPoint}urls", token);
                break;
            }
            catch
            {
                await Task.Delay(100, token);
            }
        }

        Assert.Contains(httpEndPoint.ToString().Trim('/'), urls);

        // https endpoint is proxied so app won't have this specific endpoint
        var httpsEndpoint = app.GetEndpoint(testProgram.ServiceABuilder.Resource.Name, endpointName: "https");
        Assert.DoesNotContain(httpsEndpoint.ToString().Trim('/'), urls);

        while (true)
        {
            try
            {
                using var client = new HttpClient();
                var value = await client.GetStringAsync($"{httpsEndpoint}urls", token).DefaultTimeout();
                Assert.Equal(urls, value);
                break;
            }
            catch (Exception ex) when (ex is not EqualException)
            {
                _testOutputHelper.WriteLine($"Exception {ex} while trying to get https url");
                await Task.Delay(100, token);
            }
        }
    }

    [Fact]
    [OuterloopTest("Long-running container test")]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ProxylessContainerCanBeReferenced()
    {
        const string testName = "proxyless-container";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);

        var port = await Network.GetAvailablePortAsync();
        var redis = builder.AddRedis($"{testName}-redis", port).WithEndpoint("tcp", endpoint =>
        {
            endpoint.IsProxied = false;
        });

        // Since port is not specified, Aspire will assign the host port before the container is created.
        var redisNoPort = builder.AddRedis($"{testName}-redisNoPort").WithEndpoint("tcp", endpoint =>
        {
            endpoint.IsProxied = false;
        });
#pragma warning disable CS0618 // Retain legacy project start, stop, and lifetime compatibility.
        var servicea = builder.AddProject<Projects.ServiceA>($"{testName}-servicea")
#pragma warning restore CS0618
            .WithReference(redis)
            .WithReference(redisNoPort);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        // Wait for the application to be ready
        await app.WaitForTextAsync("Application started.").DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        // Wait until the service itself starts.
        using var clientA = app.CreateHttpClient(servicea.Resource.Name, "http");
        await clientA.GetStringAsync("/").DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var exeList = await s.ListAsync<Executable>().DefaultTimeout();

        var service = Assert.Single(exeList, c => $"{testName}-servicea".Equals(c.AppModelResourceName));
        var env = Assert.Single(service.Spec.Env!, e => e.Name == $"ConnectionStrings__{testName}-redis");
        var sslVal = redis.Resource.TlsEnabled ? ",ssl=true" : string.Empty;
#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"localhost:{port},password={redis.Resource.PasswordParameter?.Value}{sslVal}", env.Value);
#pragma warning restore CS0618 // Type or member is obsolete

        var list = await s.ListAsync<Container>().DefaultTimeout();
        var redisContainer = Assert.Single(list, c => Regex.IsMatch(c.Name(), $"{testName}-redis-{ReplicaIdRegex}"));
        if (redis.Resource.TlsEnabled)
        {
            Assert.Equal(2, redisContainer.Spec.Ports!.Count);
            Assert.Contains(redisContainer.Spec.Ports!, p => p.HostPort == port);
        }
        else
        {
            Assert.Equal(port, Assert.Single(redisContainer.Spec.Ports!).HostPort);
        }

        var otherRedisService = await WaitForAllocatedProxylessServiceAsync(s, redisNoPort.Resource, redisNoPort.Resource.PrimaryEndpoint)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        var otherRedisPort = AssertAllocatedProxylessPort(otherRedisService);
        var otherRedisEnv = Assert.Single(service.Spec.Env!, e => e.Name == $"ConnectionStrings__{testName}-redisNoPort");
        sslVal = redisNoPort.Resource.TlsEnabled ? ",ssl=true" : string.Empty;
#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"localhost:{otherRedisPort},password={redisNoPort.Resource.PasswordParameter?.Value}{sslVal}", otherRedisEnv.Value);
#pragma warning restore CS0618 // Type or member is obsolete
        var otherRedisContainer = Assert.Single(list, c => Regex.IsMatch(c.Name(), $"{testName}-redisNoPort-{ReplicaIdRegex}"));
        if (redisNoPort.Resource.TlsEnabled)
        {
            Assert.Equal(2, otherRedisContainer.Spec.Ports!.Count);
            Assert.Contains(otherRedisContainer.Spec.Ports!, p => p.HostPort == otherRedisPort && p.ContainerPort == 6379);
        }
        else
        {
            var portSpec = Assert.Single(otherRedisContainer.Spec.Ports!);
            Assert.Equal(6379, portSpec.ContainerPort);
            Assert.Equal(otherRedisPort, portSpec.HostPort);
        }

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [OuterloopTest("Long-running endpoint proxy test")]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task WithEndpointProxySupportDisablesProxies()
    {
        const string testName = "endpoint-proxy-support";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);

        var port = await Network.GetAvailablePortAsync();
        var redis = builder.AddRedis($"{testName}-redis", port).WithEndpointProxySupport(false);

        // Since port is not specified, Aspire will assign the host port before the container is created.
        var redisNoPort = builder.AddRedis($"{testName}-redisNoPort").WithEndpointProxySupport(false);

#pragma warning disable CS0618 // Retain legacy project start, stop, and lifetime compatibility.
        var servicea = builder.AddProject<Projects.ServiceA>($"{testName}-servicea")
#pragma warning restore CS0618
            .WithReference(redis)
            .WithReference(redisNoPort);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        // Wait for the application to be ready
        await app.WaitForTextAsync("Application started.").DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        // Wait until the service itself starts.
        using var clientA = app.CreateHttpClient(servicea.Resource.Name, "http");
        await clientA.GetStringAsync("/").DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();

        var serviceList = await s.ListAsync<Service>().DefaultTimeout();
        Assert.All(serviceList.Where(s => s.Metadata.Name.Contains("redis")), s => Assert.Equal(AddressAllocationModes.Proxyless, s.Spec.AddressAllocationMode));

        var exeList = await s.ListAsync<Executable>().DefaultTimeout();

        var service = Assert.Single(exeList, c => $"{testName}-servicea".Equals(c.AppModelResourceName));
        var env = Assert.Single(service.Spec.Env!, e => e.Name == $"ConnectionStrings__{testName}-redis");
        var sslVal = redis.Resource.TlsEnabled ? ",ssl=true" : string.Empty;
#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"localhost:{port},password={redis.Resource.PasswordParameter!.Value}{sslVal}", env.Value);
#pragma warning restore CS0618 // Type or member is obsolete

        var list = await s.ListAsync<Container>().DefaultTimeout();
        var redisContainer = Assert.Single(list, c => Regex.IsMatch(c.Name(), $"{testName}-redis-{ReplicaIdRegex}"));
        if (redis.Resource.TlsEnabled)
        {
            Assert.Equal(2, redisContainer.Spec.Ports!.Count);
            Assert.Contains(redisContainer.Spec.Ports!, p => p.HostPort == port);
        }
        else
        {
            Assert.Equal(port, Assert.Single(redisContainer.Spec.Ports!).HostPort);
        }

        var otherRedisService = await WaitForAllocatedProxylessServiceAsync(s, redisNoPort.Resource, redisNoPort.Resource.PrimaryEndpoint)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        var otherRedisPort = AssertAllocatedProxylessPort(otherRedisService);
        var otherRedisEnv = Assert.Single(service.Spec.Env!, e => e.Name == $"ConnectionStrings__{testName}-redisNoPort");
        sslVal = redisNoPort.Resource.TlsEnabled ? ",ssl=true" : string.Empty;
#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"localhost:{otherRedisPort},password={redisNoPort.Resource.PasswordParameter!.Value}{sslVal}", otherRedisEnv.Value);
#pragma warning restore CS0618 // Type or member is obsolete

        var otherRedisContainer = Assert.Single(list, c => Regex.IsMatch(c.Name(), $"{testName}-redisNoPort-{ReplicaIdRegex}"));
        if (redisNoPort.Resource.TlsEnabled)
        {
            Assert.Equal(2, otherRedisContainer.Spec.Ports!.Count);
            Assert.Contains(otherRedisContainer.Spec.Ports!, p => p.HostPort == otherRedisPort && p.ContainerPort == 6379);
        }
        else
        {
            var portSpec = Assert.Single(otherRedisContainer.Spec.Ports!);
            Assert.Equal(6379, portSpec.ContainerPort);
            Assert.Equal(otherRedisPort, portSpec.HostPort);
        }

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ProxylessContainerWithoutPortThrows()
    {
        const string testName = "proxyless-container-without-ports";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);

        var redis = AddRedisContainer(builder, $"{testName}-redis").WithEndpoint("tcp", endpoint =>
        {
            endpoint.IsProxied = false;
        });

        using var app = builder.Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout));
        Assert.Equal($"The endpoint 'tcp' for container resource '{testName}-redis' must specify the TargetPort value", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task PersistentNetworkCreatedIfPersistentContainers(bool createPersistentContainer)
    {
        const string testName = "persistent-network-if-persistent-containers";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);

        if (createPersistentContainer)
        {
            builder.AddContainer($"{testName}-persistent", RedisContainerImageTags.Image, RedisContainerImageTags.Tag)
                .WithPersistentLifetime();
        }

        builder.AddContainer($"{testName}-nonpersistent", RedisContainerImageTags.Image, RedisContainerImageTags.Tag);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var s = app.Services.GetRequiredService<IKubernetesService>();
        var networks = await s.ListAsync<ContainerNetwork>().DefaultTimeout();

        if (createPersistentContainer)
        {
            Assert.Single(networks, n => n.Spec.Persistent == true);
        }
        else
        {
            Assert.Single(networks, n => n.Spec.Persistent.GetValueOrDefault(false) == false);
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ParentProcessLifetimeScopesExecutableAndContainerToParentProcess()
    {
        const string testName = "parent-process-lifetime-scope";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);
        using var parentProcess = Process.GetCurrentProcess();
        var parentProcessIdentity = DcpProcessMonitor.GetMonitorProcessIdentity(parentProcess);

        var container = AddRedisContainer(builder, $"{testName}-container")
            .WithParentProcessLifetime(parentProcess.Id)
            .WithExplicitStart();

        var executable = builder.AddExecutable($"{testName}-executable", "dotnet", Environment.CurrentDirectory, "--info")
            .WithParentProcessLifetime(parentProcess.Id)
            .WithExplicitStart();

        using var app = builder.Build();
        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestLongTimeout);
        var token = cts.Token;

        await app.StartAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        await app.ResourceNotifications.WaitForResourceAsync(container.Resource.Name, KnownResourceStates.NotStarted, token)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        await app.ResourceNotifications.WaitForResourceAsync(executable.Resource.Name, KnownResourceStates.NotStarted, token)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();
        var containers = await kubernetes.ListAsync<Container>(cancellationToken: token)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        var dcpContainer = Assert.Single(containers, c => c.AppModelResourceName == container.Resource.Name);
        Assert.True(dcpContainer.Spec.Persistent.GetValueOrDefault());
        Assert.Equal(parentProcessIdentity.ProcessId, dcpContainer.Spec.MonitorPid);
        Assert.NotNull(dcpContainer.Spec.MonitorTimestamp);
        Assert.InRange((dcpContainer.Spec.MonitorTimestamp.Value - parentProcessIdentity.Timestamp).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        Assert.False(dcpContainer.Spec.Start.GetValueOrDefault(true));

        var executables = await kubernetes.ListAsync<Executable>(cancellationToken: token)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        var dcpExecutable = Assert.Single(executables, e => e.AppModelResourceName == executable.Resource.Name);
        Assert.True(dcpExecutable.Spec.Persistent.GetValueOrDefault());
        Assert.Equal(parentProcessIdentity.ProcessId, dcpExecutable.Spec.MonitorPid);
        Assert.NotNull(dcpExecutable.Spec.MonitorTimestamp);
        Assert.InRange((dcpExecutable.Spec.MonitorTimestamp.Value - parentProcessIdentity.Timestamp).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        Assert.False(dcpExecutable.Spec.Start.GetValueOrDefault(true));
        Assert.Equal(ExecutionType.Process, dcpExecutable.Spec.ExecutionType);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ParentProcessLifetimeReusesResourcesAcrossAppRestartsAndStopsWhenParentExits()
    {
        const string testName = "parent-process-lifetime-reuse";
        var containerResourceName = $"{testName}-redis";
        var executableResourceName = $"{testName}-worker";

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.ExtraLongTimeoutDuration);
        var token = cts.Token;

        using var workspace = TemporaryWorkspace.Create(_testOutputHelper);
        var aspireStoreDir = workspace.CreateDirectory("aspire-store");
        var executableDir = workspace.CreateDirectory("executable");
        var executableAppPath = DotnetFileAppProcess.WriteApp(executableDir.FullName, "worker.cs", """
            using System.Threading;
            using System.Threading.Tasks;

            await Task.Delay(Timeout.InfiniteTimeSpan);
            """);

        using var parentProcess = StartLongRunningProcess();
        try
        {
            var firstRun = await StartParentScopedResourcesAsync(parentProcess.Id, token);
            await StopAndDisposeAppAsync(firstRun.App, token);

            var secondRun = await StartParentScopedResourcesAsync(parentProcess.Id, token);
            try
            {
                Assert.Equal(firstRun.ContainerId, secondRun.ContainerId);
                Assert.Equal(firstRun.ExecutablePid, secondRun.ExecutablePid);

                await KillProcessAsync(parentProcess, token);

                var rns = secondRun.App.Services.GetRequiredService<ResourceNotificationService>();
                await Task.WhenAll(
                    rns.WaitForResourceAsync(containerResourceName, e =>
                    {
                        var state = e.Snapshot.State?.Text;
                        // DCP stops parent-scoped containers and removes the DCP resource object,
                        // which the app observes as Unknown rather than an Exited status update.
                        // Tighten this to require Exited after DCP stops the container without
                        // removing the resource object.
                        return state == KnownResourceStates.Exited || state == ContainerState.Unknown;
                    }, token),
                    rns.WaitForResourceAsync(executableResourceName, e =>
                    {
                        var state = e.Snapshot.State?.Text;
                        return state == KnownResourceStates.Finished || state == ExecutableState.Terminated;
                    }, token))
                    .DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            }
            finally
            {
                await StopAndDisposeAppAsync(secondRun.App, token);
            }
        }
        finally
        {
            await KillProcessAsync(parentProcess, token);
        }

        async Task<ParentScopedResourcesRun> StartParentScopedResourcesAsync(int parentProcessId, CancellationToken cancellationToken)
        {
            var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(_testOutputHelper)
                .WithTempAspireStore(aspireStoreDir.FullName)
                .WithResourceCleanUp(false);

            AddRedisContainer(builder, containerResourceName)
                .WithContainerName(containerResourceName)
                .WithParentProcessLifetime(parentProcessId);

            builder.AddExecutable(executableResourceName, DotnetFileAppProcess.ExecutablePath, executableDir.FullName, DotnetFileAppProcess.CreateArguments(executableAppPath))
                .WithParentProcessLifetime(parentProcessId);

            var app = builder.Build();
            try
            {
                await app.StartAsync(cancellationToken).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);

                var rns = app.Services.GetRequiredService<ResourceNotificationService>();
                var containerEvent = await rns.WaitForResourceAsync(
                    containerResourceName,
                    e => e.Snapshot.State?.Text == KnownResourceStates.Running &&
                         GetResourcePropertyValue(e, KnownProperties.Container.Id) is string,
                    cancellationToken).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
                var executableEvent = await rns.WaitForResourceAsync(
                    executableResourceName,
                    e => e.Snapshot.State?.Text == KnownResourceStates.Running &&
                         GetResourcePropertyValue(e, KnownProperties.Executable.Pid) is int,
                    cancellationToken).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);

                var containerId = Assert.IsType<string>(GetResourcePropertyValue(containerEvent, KnownProperties.Container.Id));
                var executablePid = Assert.IsType<int>(GetResourcePropertyValue(executableEvent, KnownProperties.Executable.Pid));

                return new ParentScopedResourcesRun(app, containerId, executablePid);
            }
            catch
            {
                await app.DisposeAsync().AsTask().DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
                throw;
            }
        }

        static async Task StopAndDisposeAppAsync(DistributedApplication app, CancellationToken cancellationToken)
        {
            try
            {
                await app.StopAsync(cancellationToken).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            }
            finally
            {
                await app.DisposeAsync().AsTask().DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
            }
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AfterResourcesCreatedLifecycleHookWorks()
    {
        const string testName = "lifecycle-hook-after-resource-created";
        using var builder = TestDistributedApplicationBuilder.Create(_testOutputHelper);

        builder.AddRedis($"{testName}-redis");
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        builder.Services.TryAddLifecycleHook<KubernetesTestLifecycleHook>();
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.

        using var app = builder.Build();

        var s = app.Services.GetRequiredService<IKubernetesService>();
#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        var lifecycles = app.Services.GetServices<IDistributedApplicationLifecycleHook>();
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
        var kubernetesLifecycle = (KubernetesTestLifecycleHook)lifecycles.Where(l => l.GetType() == typeof(KubernetesTestLifecycleHook)).First();
        kubernetesLifecycle.KubernetesService = s;

        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        await kubernetesLifecycle.HooksCompleted.DefaultTimeout(TestConstants.DefaultOrchestratorTestTimeout);
        Assert.False(kubernetesLifecycle.AfterEndpointsAllocatedCalled);
    }

    [Fact]
    public async Task LogStreamOptionsWork()
    {
        // The purpose of this test is to verify that there are no major issues with commonly used log stream options.
        // It is not intended to verify the functionality of all possible option combinations.

        const string testName = "log-stream-options-work";
        using var testProgram = CreateTestProgram(testName, randomizePorts: false);

        using var app = testProgram.Build();

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestLongTimeout);
        var token = cts.Token;

        await app.StartAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var kubernetes = app.Services.GetRequiredService<IKubernetesService>();
        var suffix = app.Services.GetRequiredService<IOptions<DcpOptions>>().Value.ResourceNameSuffix;

        var workerNamePattern = $"workera-{ReplicaIdRegex}-{suffix}";
        var worker = await KubernetesHelper.GetResourceByNameMatchAsync<Executable>(kubernetes, workerNamePattern, r => r.Status?.State == ContainerState.Running, token)
            .DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
        Assert.NotNull(worker);

        const long minimumLines = 4;

        using (var logCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestTimeout))
        {
            using var logStream = await kubernetes.GetLogStreamAsync(worker, Logs.StreamTypeStdOut, logCts.Token, follow: true, timestamps: true);
            Assert.NotNull(logStream);
            await EnsureLogLines(logStream, logCts.Token, minimumLines);
        }

        // Now we know the worker produced at least "minimumLines" lines

        using (var logCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestTimeout))
        {
            const long skip = 2;
            const long limit = 2;

            // Verifies skip + limit combination works as expected
            using var logStream = await kubernetes.GetLogStreamAsync(worker, Logs.StreamTypeStdOut, logCts.Token,
                follow: false, timestamps: true, skip: skip, limit: limit, lineNumbers: true);
            Assert.NotNull(logStream);

            long expectedLineNumber = 1 + skip; // Line numbers are 1-based
            await EnsureLogLines(logStream, logCts.Token, limit, (long n) => expectedLineNumber++ == n);
        }

        using (var logCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.DefaultOrchestratorTestTimeout))
        {
            const long tail = 2;

            // Verifies "tail" option works as expected
            using var logStream = await kubernetes.GetLogStreamAsync(worker, Logs.StreamTypeStdOut, logCts.Token,
                follow: false, timestamps: true, lineNumbers: true, tail: tail);
            Assert.NotNull(logStream);

            // Since we have at least "minimumLines" lines, the last two should have numbers that start at at least minimumLines - (tail size).
            long minimumLineNumber = minimumLines - tail;
            await EnsureLogLines(logStream, logCts.Token, tail, (long n) => n >= minimumLineNumber++);
        }

        await app.StopAsync(token).DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Theory]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    [InlineData(0)] // Success exit code
    [InlineData(100)] // Failing (non-zero) exit code
    public async Task ContainerExitsImmediatelyAfterStart(int exitCode)
    {
        const string testName = "container-exits-immediately";
        using var testProgram = CreateTestProgram(testName);
        
        var containerResourceName = testName;
        _ = testProgram.AppBuilder.AddContainer(containerResourceName, "alpine")
            .WithEntrypoint("sh")
            .WithArgs("-c", $"echo Hello World;exit {exitCode}");

        using var app = testProgram.Build();
        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.ExtraLongTimeoutDuration);
        var token = cts.Token;

        var startTask = app.StartAsync(cts.Token);

        // Should reach Exited state, not FailedToStart.
        await rns.WaitForResourceAsync(containerResourceName, KnownResourceStates.Exited, token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);

        await startTask.DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
        await app.StopAsync(token).DefaultTimeout(TestConstants.ExtraLongTimeoutTimeSpan);
    }

    private static async Task EnsureLogLines(Stream stream, CancellationToken ct, long nlines, Func<long, bool>? validateLineNumber = default)
    {
        using var reader = new StreamReader(stream);

        for (long i = 0; i < nlines; i++)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            Assert.NotNull(line);

            var parts = line.Split(" ");
            Assert.NotNull(parts);
            if (validateLineNumber is not null)
            {
                Assert.True(parts.Length >= 3, """A line should have line number, timestamp, and "the rest" """);
                Assert.True(Int64.TryParse(parts[0], out var ln), $"Line should start with a line number, but instead it started with '{parts[0]}'");
                Assert.True(validateLineNumber(ln), $"Line number {ln} is invalid in log line '{line}'");
                Assert.True(DateTimeOffset.TryParse(parts[1], out var _), $"Line should have a valid timestamp, but instead we found '{parts[1]}'");
            }
            else
            {
                Assert.True(parts.Length >= 2, """A line should start with a timestamp""");
                Assert.True(DateTimeOffset.TryParse(parts[0], out var _), $"Line should start with a valid timestamp, but instead we found '{parts[0]}'");
            }
        }
    }

    private static IResourceBuilder<ContainerResource> AddRedisContainer(IDistributedApplicationBuilder builder, string containerName)
    {
        return builder.AddContainer(containerName, RedisContainerImageTags.Image, RedisContainerImageTags.Tag)
            .WithImageRegistry(AspireTestContainerRegistry);
    }

    private static Task<Service> WaitForAllocatedProxylessServiceAsync(IKubernetesService kubernetesService, RedisResource redis, EndpointReference endpoint, CancellationToken cancellationToken = default)
    {
        var hasMultipleEndpoints = redis.Annotations.OfType<EndpointAnnotation>().Count() > 1;
        var expectedServiceName = hasMultipleEndpoints ? $"{redis.Name}-{endpoint.EndpointName}" : redis.Name;

        // A proxyless endpoint's host port is assigned synchronously by Aspire (Service.Spec.Port),
        // but DCP reports the actually-bound port back asynchronously via Service.Status.EffectivePort.
        // Orchestrator startup intentionally does NOT wait for DCP to echo the effective address of
        // proxyless services (they are excluded from the startup address-wait in DcpExecutor) because
        // connection strings are built from the Aspire-assigned Spec.Port and are usable immediately.
        // As a result, a fast agent can observe the Service before DCP has populated EffectivePort, so
        // wait until it appears before asserting on it (otherwise the EffectivePort assertion in
        // AssertAllocatedProxylessPort races and is null on fast Linux CI agents while passing on Windows).
        return KubernetesHelper.GetResourceByNameAsync<Service>(
            kubernetesService,
            expectedServiceName,
            string.Empty,
            service => service.Status?.EffectivePort is not null,
            cancellationToken);
    }

    private static int AssertAllocatedProxylessPort(Service service)
    {
        Assert.Equal(AddressAllocationModes.Proxyless, service.Spec.AddressAllocationMode);

        var port = Assert.IsType<int>(service.Spec.Port);
        var effectivePort = Assert.IsType<int>(service.Status?.EffectivePort);
        Assert.Equal(port, effectivePort);
        Assert.InRange(port, 10000, 32767);
        return port;
    }

    private static object? GetResourcePropertyValue(ResourceEvent resourceEvent, string propertyName)
    {
        return resourceEvent.Snapshot.Properties.FirstOrDefault(p => p.Name == propertyName)?.Value;
    }

    // Delegates to the shared bounded, self-terminating helper so an aborted test host can't leak
    // this child on a CI agent.
    private static Process StartLongRunningProcess() => TestProcesses.StartLongRunning();

    private static async Task KillProcessAsync(Process process, CancellationToken cancellationToken)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        await process.WaitForExitAsync(cancellationToken);
    }

    private sealed record ParentScopedResourcesRun(DistributedApplication App, string ContainerId, int ExecutablePid);

#pragma warning disable CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
    private sealed class KubernetesTestLifecycleHook : IDistributedApplicationLifecycleHook
#pragma warning restore CS0618 // Lifecycle hooks are obsolete, but still need to be tested until removed.
    {
        private readonly TaskCompletionSource _tcs = new();

        public IKubernetesService? KubernetesService { get; set; }
        public bool AfterEndpointsAllocatedCalled { get; private set; }

        public Task HooksCompleted => _tcs.Task;

        public Task AfterEndpointsAllocatedAsync(DistributedApplicationModel appModel, CancellationToken cancellationToken)
        {
            AfterEndpointsAllocatedCalled = true;
            return Task.CompletedTask;
        }

        public Task AfterResourcesCreatedAsync(DistributedApplicationModel appModel, CancellationToken cancellationToken)
        {
            _tcs.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private TestProgram CreateTestProgram(
        string testName,
        string[]? args = null,
        bool includeIntegrationServices = false,
        bool disableDashboard = true,
        bool randomizePorts = true,
        bool? trustDeveloperCertificate = false)
    {
        var testProgram = TestProgram.Create<DistributedApplicationTests>(
            testName,
            args,
            includeIntegrationServices: includeIntegrationServices,
            disableDashboard: disableDashboard,
            randomizePorts: randomizePorts,
            trustDeveloperCertificate: trustDeveloperCertificate);

        testProgram.AppBuilder.WithTestAndResourceLogging(_testOutputHelper);

        return testProgram;
    }

    private static ActivityListener CreateActivityListener(string sourceName, Action<Activity> activityStopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activityStopped
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static IConfiguration CreateConfiguration(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(value => new KeyValuePair<string, string?>(value.Key, value.Value)))
            .Build();
    }

    private static DistributedApplication CreateApplicationWithHostedServices(params RecordingHostedService[] services)
        => CreateApplicationWithHostedServices(static _ => { }, services);

    private static DistributedApplication CreateApplicationWithHostedServices(Action<IDistributedApplicationBuilder> configure, params RecordingHostedService[] services)
    {
        // Inspect mode runs the host without the startup hooks that would start DCP and the dashboard.
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = ["AppHost:Operation=inspect"],
            DisableDashboard = true
        });
        builder.Services.RemoveAll<IHostedService>();
        foreach (var service in services)
        {
            // A factory registration, so that the container owns and disposes the service.
            builder.Services.AddSingleton<IHostedService>(_ => service);
        }
        configure(builder);

        return builder.Build();
    }

    private sealed class RecordingHostedService : IHostedService, IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _events = new();

        public bool BlockStart { get; init; }
        // When set, StartAsync waits for it without observing its token, as startup code that ignores the shutdown does.
        public TaskCompletionSource? ReleaseStart { get; init; }
        // When set, a start that BlockStart holds until its token is canceled waits for it before it ends, as startup code
        // that takes time to unwind does.
        public TaskCompletionSource? ReleaseCanceledStart { get; init; }
        public bool BlockStopping { get; init; }
        // When set, a stop that BlockStopping holds ignores its token, as a hosted service whose shutdown ignores the
        // host's shutdown timeout does.
        public bool StopIgnoresToken { get; init; }
        // When set, a stop that BlockStopping holds blocks its thread rather than awaiting, and ignores its token, as a
        // hosted service whose StopAsync waits synchronously does.
        public bool StopBlocksThread { get; init; }
        // When set, StopAsync throws it, after BlockStopping released it.
        public Exception? StopException { get; init; }
        public string[] Events => [.. _events];
        public TaskCompletionSource Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Starting.TrySetResult();
            if (BlockStart)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException) when (ReleaseCanceledStart is { } releaseCanceledStart)
                {
                    StartCanceled.TrySetResult();
                    await releaseCanceledStart.Task;
                    throw;
                }
            }
            if (ReleaseStart is { } releaseStart)
            {
                await releaseStart.Task;
            }

            _events.Enqueue("start");
            Started.TrySetResult();
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _events.Enqueue("stop");
            Stopping.TrySetResult();
            if (BlockStopping)
            {
                if (StopBlocksThread)
                {
                    ReleaseStopping.Task.Wait(TestConstants.LongTimeoutTimeSpan, CancellationToken.None);
                }
                else
                {
                    await (StopIgnoresToken ? ReleaseStopping.Task : ReleaseStopping.Task.WaitAsync(cancellationToken));
                }
            }
            if (StopException is { } stopException)
            {
                throw stopException;
            }
        }

        public ValueTask DisposeAsync()
        {
            _events.Enqueue("dispose");
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    // Holds the disposal of the host that it wraps until the test releases it, so that a test can act while
    // DistributedApplication.DisposeAsync disposes the host.
    private sealed class GatedDisposalHost(IHost host) : IHost, IAsyncDisposable
    {
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IServiceProvider Services => host.Services;

        public Task StartAsync(CancellationToken cancellationToken = default) => host.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken = default) => host.StopAsync(cancellationToken);

        public void Dispose() => host.Dispose();

        public async ValueTask DisposeAsync()
        {
            Disposing.TrySetResult();
            await ReleaseDisposal.Task;
            await ((IAsyncDisposable)host).DisposeAsync();
        }
    }
}
