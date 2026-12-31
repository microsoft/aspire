// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Hosting.Health;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests.Health;

[Trait("Partition", "6")]
public class ResourceHealthCheckServiceTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task ResourcesWithoutHealthCheck_HealthyWhenRunning()
    {
        var testSink = new TestSink();

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));

        var resource = builder.AddResource(new ParentResource("resource"));

        await using var app = await builder.BuildAsync().DefaultTimeout();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, null)
        }).DefaultTimeout();

        var startingEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Starting).DefaultTimeout();
        Assert.Null(startingEvent.Snapshot.HealthStatus);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        var healthyEvent = await app.ResourceNotifications.WaitForResourceHealthyAsync("resource").DefaultTimeout();
        Assert.Equal(HealthStatus.Healthy, healthyEvent.Snapshot.HealthStatus);

        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);

        Assert.Contains(testSink.Writes, w => w.Message == "Resource 'resource' has no health checks to monitor.");
    }

    [Fact]
    public async Task ResourcesWithHealthCheck_NotHealthyUntilCheckSucceeds()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddHealthChecks().AddAsyncCheck("healthcheck_a", async () =>
        {
            await tcs.Task;
            return HealthCheckResult.Healthy();
        });

        var resource = builder.AddResource(new ParentResource("resource"))
            .WithHealthCheck("healthcheck_a");

        await using var app = await builder.BuildAsync().DefaultTimeout();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, null)
        }).DefaultTimeout();

        var startingEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Starting).DefaultTimeout();
        Assert.Null(startingEvent.Snapshot.HealthStatus);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        var runningEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Running).DefaultTimeout();
        // Resource is unhealthy because it has health reports that haven't run yet.
        Assert.Equal(HealthStatus.Unhealthy, runningEvent.Snapshot.HealthStatus);

        // Allow health check to report success.
        tcs.SetResult();

        await app.ResourceNotifications.WaitForResourceHealthyAsync("resource").DefaultTimeout();

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResourcesWithHealthCheck_CreationErrorIsReported()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
            "healthcheck_a",
            services => throw new InvalidOperationException("An error!"),
            null,
            null,
            null));

        var resource = builder.AddResource(new ParentResource("resource"))
            .WithHealthCheck("healthcheck_a");

        await using var app = await builder.BuildAsync().DefaultTimeout();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, null)
        }).DefaultTimeout();

        var startingEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Starting).DefaultTimeout();
        Assert.Null(startingEvent.Snapshot.HealthStatus);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        var runningEvent = await app.ResourceNotifications.WaitForResourceAsync("resource",
            e => e.Snapshot.State?.Text == KnownResourceStates.Running && e.Snapshot.HealthReports.Single().Status == HealthStatus.Unhealthy).DefaultTimeout();

        Assert.Equal(HealthStatus.Unhealthy, runningEvent.Snapshot.HealthStatus);
        Assert.Equal("Error calling HealthCheckService.", runningEvent.Snapshot.HealthReports.Single().Description);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResourcesWithHealthCheck_StopsAndRestartsMonitoringWithResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        builder.Services.AddHealthChecks().AddCheck("healthcheck_a", () =>
        {
            return HealthCheckResult.Healthy();
        });

        var channel = Channel.CreateUnbounded<ResourceReadyEvent>();
        var resource = builder.AddResource(new ParentResource("resource"))
            .WithHealthCheck("healthcheck_a")
            .OnResourceReady((_, @event, _) =>
            {
                channel.Writer.TryWrite(@event);
                return Task.CompletedTask;
            });

        await using var app = await builder.BuildAsync().DefaultTimeout();

        var healthService = app.Services.GetRequiredService<ResourceHealthCheckService>();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        await app.ResourceNotifications.WaitForResourceHealthyAsync("resource").DefaultTimeout();

        // Verify resource ready event called.
        var e1 = await channel.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal(resource.Resource, e1.Resource);

        var monitor1 = healthService.GetResourceMonitorState("resource")!;
        var monitorStoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor1.CancellationToken.Register(monitorStoppedTcs.SetResult);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Exited, null)
        });

        // Wait for the health monitor to be stopped.
        await monitorStoppedTcs.Task.DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null),
            HealthReports = [new HealthReportSnapshot("healthcheck_a", Status: null, Description: null, ExceptionText: null)]
        });

        await app.ResourceNotifications.WaitForResourceHealthyAsync("resource").DefaultTimeout();

        var monitor2 = healthService.GetResourceMonitorState("resource")!;
        Assert.NotEqual(monitor1, monitor2);
        Assert.False(monitor2.CancellationToken.IsCancellationRequested);

        // Verify resource ready event called after restart.
        var e2 = await channel.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal(resource.Resource, e2.Resource);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task HealthCheckIntervalSlowsAfterSteadyHealthyState()
    {
        var testSink = new TestSink();

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));

        builder.Services.AddHealthChecks().AddCheck("resource_check", () =>
        {
            return HealthCheckResult.Healthy();
        });

        var resource = builder.AddResource(new ParentResource("resource"))
                              .WithHealthCheck("resource_check");

        using var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILogger<ResourceHealthCheckServiceTests>>();
        var rhcs = app.Services.GetRequiredService<ResourceHealthCheckService>();

        var abortTokenSource = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);

        await app.StartAsync(abortTokenSource.Token).DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = KnownResourceStates.Running
        }).DefaultTimeout();
        await app.ResourceNotifications.WaitForResourceHealthyAsync(resource.Resource.Name, abortTokenSource.Token).DefaultTimeout();

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () =>
            {
                return testSink.Writes.Any(w => w.Message?.Contains($"Resource 'resource' health check monitoring loop starting delay of {rhcs.HealthyHealthCheckInterval}.") ?? false);
            },
            "Wait for healthy delay.", logger);

        await app.StopAsync(abortTokenSource.Token).TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 1)]
    [InlineData(6, 2)]
    [InlineData(12, 4)]
    [InlineData(15, 5)]
    [InlineData(600, 5)]
    public void NonHealthyDelay_IsThirdOfNonHealthyDurationWithinLimits(double nonHealthySeconds, double expectedSeconds)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var app = builder.Build();
        var rhcs = app.Services.GetRequiredService<ResourceHealthCheckService>();

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), rhcs.GetNonHealthyDelay(TimeSpan.FromSeconds(nonHealthySeconds)));
    }

    [Fact]
    public async Task HealthCheckIntervalIncreasesWithNonHealthyDurationAndResetsWhenHealthy()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var timeProvider = new RecordingFakeTimeProvider();
        var checks = Channel.CreateUnbounded<TaskCompletionSource<HealthCheckResult>>();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddHealthChecks().AddAsyncCheck("resource_check", async cancellationToken =>
        {
            var result = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await checks.Writer.WriteAsync(result, cancellationToken);
            return await result.Task.WaitAsync(cancellationToken);
        });

        var resource = builder.AddResource(new ParentResource("resource"))
                              .WithHealthCheck("resource_check");

        using var app = builder.Build();
        var rhcs = app.Services.GetRequiredService<ResourceHealthCheckService>();
        rhcs.HealthyHealthCheckInterval = TimeSpan.FromMilliseconds(5);
        rhcs.MinNonHealthyHealthCheckInterval = TimeSpan.FromMilliseconds(10);
        rhcs.MaxNonHealthyHealthCheckInterval = TimeSpan.FromMilliseconds(50);

        var abortTokenSource = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);

        await app.StartAsync(abortTokenSource.Token).DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = KnownResourceStates.Running
        }).DefaultTimeout();

        var minimum = rhcs.MinNonHealthyHealthCheckInterval;
        var check = await ReadCheckAsync();
        check.SetResult(HealthCheckResult.Unhealthy());

        check = await AdvanceToNextCheckAsync(minimum);
        // Advance while a check is in progress to exercise the backoff without running extra checks.
        timeProvider.Advance(TimeSpan.FromMilliseconds(80));
        check.SetResult(HealthCheckResult.Unhealthy());

        check = await AdvanceToNextCheckAsync(TimeSpan.FromMilliseconds(30));
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        check.SetResult(HealthCheckResult.Unhealthy());

        check = await AdvanceToNextCheckAsync(rhcs.MaxNonHealthyHealthCheckInterval);
        check.SetResult(HealthCheckResult.Healthy());

        check = await AdvanceToNextCheckAsync(rhcs.HealthyHealthCheckInterval);
        check.SetResult(HealthCheckResult.Unhealthy());

        await AdvanceToNextCheckAsync(minimum);

        await app.StopAsync(abortTokenSource.Token).DefaultTimeout();

        Task<TaskCompletionSource<HealthCheckResult>> ReadCheckAsync() =>
            checks.Reader.ReadAsync(abortTokenSource.Token).DefaultTimeout();

        async Task<TaskCompletionSource<HealthCheckResult>> AdvanceToNextCheckAsync(TimeSpan interval)
        {
            var dueTime = await timeProvider.ScheduledDelays.ReadAsync(abortTokenSource.Token).DefaultTimeout();
            Assert.Equal(interval, dueTime);
            var finalStep = TimeSpan.FromMilliseconds(1);
            timeProvider.Advance(interval - finalStep);
            Assert.False(checks.Reader.TryRead(out _));
            timeProvider.Advance(finalStep);
            return await ReadCheckAsync();
        }
    }

    [Fact]
    public async Task HealthCheckIntervalDoesNotSlowBeforeSteadyHealthyState()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var channel = Channel.CreateUnbounded<DateTimeOffset>();

        var timeProvider = new RecordingFakeTimeProvider();

        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddHealthChecks().AddAsyncCheck("resource_check", async () =>
        {
            await channel.Writer.WriteAsync(timeProvider.GetUtcNow());
            return HealthCheckResult.Unhealthy();
        });

        var resource = builder.AddResource(new ParentResource("resource"))
                              .WithHealthCheck("resource_check");

        using var app = builder.Build();

        var abortTokenSource = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);

        await app.StartAsync(abortTokenSource.Token).DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = KnownResourceStates.Running
        }).DefaultTimeout();
        await app.ResourceNotifications.WaitForResourceAsync(resource.Resource.Name, KnownResourceStates.Running, abortTokenSource.Token).DefaultTimeout();

        var firstCheck = await channel.Reader.ReadAsync(abortTokenSource.Token).DefaultTimeout();
        await timeProvider.ScheduledDelays.ReadAsync(abortTokenSource.Token).DefaultTimeout();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var secondCheck = await channel.Reader.ReadAsync(abortTokenSource.Token).DefaultTimeout();
        await timeProvider.ScheduledDelays.ReadAsync(abortTokenSource.Token).DefaultTimeout();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var thirdCheck = await channel.Reader.ReadAsync(abortTokenSource.Token).DefaultTimeout();

        await app.StopAsync(abortTokenSource.Token).DefaultTimeout();

        var duration = thirdCheck - firstCheck;
        Assert.Equal(TimeSpan.FromSeconds(10), duration);
    }

    [Fact]
    public async Task StateChangeAfterProbeBeforeSnapshotReadTriggersAnotherHealthCheck()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var resumeMonitor = new ManualResetEventSlim();
        var probeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var testSink = new TestSink();
        builder.Services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));

        // The report log runs after the probe returns, before the monitor reads the snapshot for reporting.
        testSink.MessageLogged += context =>
        {
            if (TestSink.EnableWithTypeName<ResourceHealthCheckService>(context) &&
                context.State is IReadOnlyList<KeyValuePair<string, object?>> properties &&
                properties.Any(p => p is { Key: "HealthReportStatus", Value: HealthStatus.Healthy }) &&
                probeFinished.TrySetResult() &&
                !resumeMonitor.Wait(TestConstants.LongTimeoutTimeSpan))
            {
                throw new TimeoutException("Timed out waiting to resume the health monitor.");
            }
        };

        var timeProvider = new RecordingFakeTimeProvider();
        var checks = Channel.CreateUnbounded<DateTimeOffset>();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddHealthChecks().AddAsyncCheck("resource_check", async cancellationToken =>
        {
            await checks.Writer.WriteAsync(timeProvider.GetUtcNow(), cancellationToken);
            return HealthCheckResult.Healthy();
        });
        var resource = builder.AddResource(new ParentResource("resource")).WithHealthCheck("resource_check").Resource;

        await using var app = await builder.BuildAsync().DefaultTimeout();
        var healthService = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await app.StartAsync().DefaultTimeout();

        try
        {
            await app.ResourceNotifications.PublishUpdateAsync(resource, s => s with { State = KnownResourceStates.Running }).DefaultTimeout();
            await probeFinished.Task.DefaultTimeout();

            await app.ResourceNotifications.PublishUpdateAsync(resource, s => s with { State = KnownResourceStates.Starting }).DefaultTimeout();
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () => healthService.GetResourceMonitorState(resource.Name)?.LatestEvent.Snapshot.State?.Text == KnownResourceStates.Starting,
                "Wait for the health monitor to receive the state change.");
        }
        finally
        {
            resumeMonitor.Set();
        }

        var firstCheck = await checks.Reader.ReadAsync().DefaultTimeout();
        var delay = await timeProvider.ScheduledDelays.ReadAsync().DefaultTimeout();
        Assert.Equal(TimeSpan.FromSeconds(1), delay);
        timeProvider.Advance(delay);
        var secondCheck = await checks.Reader.ReadAsync().DefaultTimeout();
        Assert.Equal(delay, secondCheck - firstCheck);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResourcesWithoutHealthCheckAnnotationsGetReadyEventFired()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var blockAssert = new TaskCompletionSource<ResourceReadyEvent>();
        var resource = builder.AddResource(new ParentResource("resource"))
                              .OnResourceReady((_, @event, _) =>
                              {
                                  blockAssert.SetResult(@event);
                                  return Task.CompletedTask;
                              });

        using var app = builder.Build();
        var pendingStart = app.StartAsync();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        var @event = await blockAssert.Task.DefaultTimeout();
        Assert.Equal(resource.Resource, @event.Resource);

        await pendingStart.DefaultTimeout();
        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task PoorlyImplementedHealthChecksDontCauseMonitoringLoopToCrashout()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var hitCount = 0;
        builder.Services.AddHealthChecks().AddCheck("resource_check", (check) =>
        {
            Interlocked.Increment(ref hitCount);
            throw new InvalidOperationException("Random failure instead of result!");
        });

        var resource = builder.AddResource(new ParentResource("resource"))
                              .WithHealthCheck("resource_check");

        using var app = builder.Build();

        var pendingStart = app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        while (!pendingStart.IsCanceled)
        {
            if (hitCount > 2)
            {
                break;
            }
            await Task.Delay(100);
        }

        await pendingStart; // already has a timeout
        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResourceHealthCheckServiceDoesNotRunHealthChecksUnlessResourceIsRunning()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        // The custom resource we are using for our test.
        var hitCount = 0;
        var checkStatus = HealthCheckResult.Unhealthy();
        builder.Services.AddHealthChecks().AddCheck("parent_test", () =>
        {
            Interlocked.Increment(ref hitCount);
            return checkStatus;
        });

        // Handle ResourceReadyEvent and use it to control when we drop through to do our assert
        // on the health test being executed.
        var resourceReadyEventFired = new TaskCompletionSource<ResourceReadyEvent>();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithHealthCheck("parent_test")
                            .OnResourceReady((_, @event, _) =>
                            {
                                resourceReadyEventFired.SetResult(@event);
                                return Task.CompletedTask;
                            });

        using var app = builder.Build();
        var pendingStart = app.StartAsync().DefaultTimeout(TestConstants.LongTimeoutDuration);

        // Verify that the health check does not get run before we move the resource into the
        // the running state. There isn't a great way to do this using a completition source
        // so I'm just going to spin for up to ten seconds to be sure that no local perf
        // issues lead to a false pass here.
        var giveUpAfter = DateTime.UtcNow.AddSeconds(5);
        while (!pendingStart.IsCanceled)
        {
            Assert.Equal(0, hitCount);
            await Task.Delay(100);

            if (DateTime.UtcNow > giveUpAfter)
            {
                break;
            }
        }

        await app.ResourceNotifications.PublishUpdateAsync(parent.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        // Wait for the ResourceReadyEvent
        checkStatus = HealthCheckResult.Healthy();
        await Task.WhenAll([resourceReadyEventFired.Task]).DefaultTimeout();
        Assert.True(hitCount > 0);

        await pendingStart; // already has a timeout
        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ResourceHealthCheckServiceOnlyRaisesResourceReadyOnce()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        // The custom resource we are using for our test.
        var healthCheckHits = 0;
        builder.Services.AddHealthChecks().AddCheck("parent_test", () =>
        {
            Interlocked.Increment(ref healthCheckHits);
            return HealthCheckResult.Healthy();
        });

        // Handle ResourceReadyEvent and use it to control when we drop through to do our assert
        // on the health test being executed.
        var eventHits = 0;
        var resourceReadyEventFired = new TaskCompletionSource<ResourceReadyEvent>();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithHealthCheck("parent_test")
                            .OnResourceReady((_, @event, _) =>
                            {
                                Interlocked.Increment(ref eventHits);
                                return Task.CompletedTask;
                            });

        using var app = builder.Build();
        var pendingStart = app.StartAsync().DefaultTimeout();
        var rhcs = app.Services.GetRequiredService<ResourceHealthCheckService>();
        rhcs.HealthyHealthCheckInterval = TimeSpan.FromSeconds(1);

        // Get the custom resource to a running state.
        await app.ResourceNotifications.PublishUpdateAsync(parent.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        while (!pendingStart.IsCanceled)
        {
            // We wait for this hit count to reach 3
            // because it means that we've had a chance
            // to fire the ready event twice.
            if (healthCheckHits > 2)
            {
                break;
            }
            await Task.Delay(100);
        }

        Assert.Equal(1, eventHits);

        await pendingStart; // already has a timeout
        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task VerifyThatChildResourceWillBecomeHealthyOnceParentBecomesHealthy()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        builder.Services.AddHealthChecks().AddCheck("parent_test", () => HealthCheckResult.Healthy());

        var parentReady = new TaskCompletionSource<ResourceReadyEvent>();
        var parent = builder.AddResource(new ParentResource("parent"))
                            .WithHealthCheck("parent_test")
                            .OnResourceReady((_, @event, _) =>
                            {
                                parentReady.SetResult(@event);
                                return Task.CompletedTask;
                            });

        var childReady = new TaskCompletionSource<ResourceReadyEvent>();
        var child = builder.AddResource(new ChildResource("child", parent.Resource))
                           .OnResourceReady((_, @event, _) =>
                           {
                               childReady.SetResult(@event);
                               return Task.CompletedTask;
                           });

        using var app = builder.Build();
        var pendingStart = app.StartAsync();

        // Get the custom resource to a running state.
        await app.ResourceNotifications.PublishUpdateAsync(parent.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        // ... only need to do this with custom resources, for containers this
        // is handled by app executor. When we get operators we won't need to do
        // this at all.
        await app.ResourceNotifications.PublishUpdateAsync(child.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        var parentReadyEvent = await parentReady.Task.DefaultTimeout();
        Assert.Equal(parentReadyEvent.Resource, parent.Resource);

        var childReadyEvent = await childReady.Task.DefaultTimeout();
        Assert.Equal(childReadyEvent.Resource, child.Resource);

        await pendingStart; // already has a timeout
        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task ResourceNotHealthyIfResourceReadyEventIsRunning()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        // Create a healthcheck that waits before returning healthy
        builder.Services.AddHealthChecks().AddAsyncCheck("healthcheck_a", async () =>
        {
            await tcs.Task;
            return HealthCheckResult.Healthy();
        });

        var resource = builder.AddResource(new ParentResource("resource"))
            .WithHealthCheck("healthcheck_a");

        await using var app = await builder.BuildAsync().DefaultTimeout();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, null)
        }).DefaultTimeout();

        var startingEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Starting).DefaultTimeout();
        Assert.Null(startingEvent.Snapshot.HealthStatus);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        // Resource is unhealthy because ResourceReadyEvent is running.
        var runningEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Running).DefaultTimeout();
        Assert.Equal(HealthStatus.Unhealthy, runningEvent.Snapshot.HealthStatus);

        // Allow health check to complete successfully
        tcs.SetResult();

        // Resource is now healthy
        var healthyEvent = await app.ResourceNotifications.WaitForResourceHealthyAsync("resource").DefaultTimeout();
        Assert.Equal(HealthStatus.Healthy, healthyEvent.Snapshot.HealthStatus);

        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task ResourceRemainsUnhealthyIfResourceReadyEventFails()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddHealthChecks().AddAsyncCheck("healthcheck_a", async () =>
        {
            await tcs.Task;
            return HealthCheckResult.Healthy();
        });

        var resource = builder.AddResource(new ParentResource("resource"))
            .WithHealthCheck("healthcheck_a");

        await using var app = await builder.BuildAsync().DefaultTimeout();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, null)
        }).DefaultTimeout();

        var startingEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Starting).DefaultTimeout();
        Assert.Null(startingEvent.Snapshot.HealthStatus);

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        });

        var runningEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.State?.Text == KnownResourceStates.Running).DefaultTimeout();
        // Resource is unhealthy because ResourceReadyEvent is running.
        Assert.Equal(HealthStatus.Unhealthy, runningEvent.Snapshot.HealthStatus);

        // Fail the ResourceReadyEvent
        tcs.SetException(new InvalidOperationException("ResourceReadyEvent failed"));

        // Resource is still unhealthy
        var unhealthyEvent = await app.ResourceNotifications.WaitForResourceAsync("resource", e => e.Snapshot.HealthStatus == HealthStatus.Unhealthy).DefaultTimeout();
        Assert.Equal(HealthStatus.Unhealthy, unhealthyEvent.Snapshot.HealthStatus);

        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task ResourceReadyEventFailureIsLoggedToResourceLogger()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var resource = builder.AddResource(new ParentResource("resource"));
        builder.Eventing.Subscribe<ResourceReadyEvent>(resource.Resource, (_, _) => throw new InvalidOperationException("ResourceReadyEvent failed"));

        await using var app = await builder.BuildAsync().DefaultTimeout();
        var resourceLoggerService = app.Services.GetRequiredService<ResourceLoggerService>();

        await app.StartAsync().DefaultTimeout();

        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Running, null)
        }).DefaultTimeout();

        await foreach (var batch in resourceLoggerService.WatchAsync(resource.Resource).DefaultTimeout())
        {
            var errorLine = batch.FirstOrDefault(l => l.IsErrorMessage && l.Content.Contains("ResourceReadyEvent subscriber for 'resource' failed."));
            if (errorLine.Content is not null)
            {
                Assert.Contains("ResourceReadyEvent failed", errorLine.Content);
                break;
            }
        }

        await app.StopAsync().TimeoutAfter(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task CompletedResourceCommandStateCancellationDoesNotStopHealthMonitoring()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var commandCancellation = new CancellationTokenSource();
        commandCancellation.Cancel();
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .WithCommand("custom", "Custom", _ => Task.FromResult(CommandResults.Success()), new CommandOptions
            {
                UpdateState = context => context.ResourceSnapshot.ResourceReadyEvent is null
                    ? ResourceCommandState.Enabled
                    : throw new OperationCanceledException(commandCancellation.Token)
            });
        var other = builder.AddResource(new ParentResource("other"));
        using var app = builder.Build();
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;
        await health.StartAsync(token).DefaultTimeout();

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        var ready = await notifications.WaitForResourceAsync(migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token).DefaultTimeout();
        await ready.Snapshot.ResourceReadyEvent!.EventTask.DefaultTimeout();

        await notifications.PublishUpdateAsync(other.Resource, s => s with { State = KnownResourceStates.Running }).DefaultTimeout();
        await notifications.WaitForResourceHealthyAsync(other.Resource.Name, token).DefaultTimeout();
    }

    [Fact]
    public async Task InvalidatingCompletedResourceReadinessCancelsOnlyThatCallback()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var callbackTokens = Channel.CreateUnbounded<CancellationToken>();
        var callbackCount = 0;
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .OnResourceReady((_, _, ct) =>
            {
                var first = Interlocked.Increment(ref callbackCount) == 1;
                callbackTokens.Writer.TryWrite(ct);
                return first ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
            });
        using var app = builder.Build();
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;
        await health.StartAsync(token).DefaultTimeout();

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        var firstToken = await callbackTokens.Reader.ReadAsync(token).DefaultTimeout();
        Assert.True(notifications.TryGetCurrentState(migrations.Resource.Name, out var first));
        var firstTask = first.Snapshot.ResourceReadyEvent!.EventTask;

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Waiting }).DefaultTimeout();
        Assert.True(firstToken.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTask).DefaultTimeout();

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        var retryToken = await callbackTokens.Reader.ReadAsync(token).DefaultTimeout();
        Assert.NotEqual(firstToken, retryToken);
        Assert.False(retryToken.IsCancellationRequested);
        var retry = await notifications.WaitForResourceAsync(migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token).DefaultTimeout();
        await retry.Snapshot.ResourceReadyEvent!.EventTask.DefaultTimeout();
    }

    [Fact]
    public async Task CompletedResourceCannotReuseHealthReportsAfterRetry()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        builder.Services.AddHealthChecks().AddCheck("schema", () => HealthCheckResult.Healthy());
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .WithHealthCheck("schema");
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0,
            HealthReports = [new HealthReportSnapshot("schema", HealthStatus.Healthy, null, null)]
        }).DefaultTimeout();
        await notifications.PublishUpdateAsync(migrations.Resource, s => s with
        {
            State = KnownResourceStates.Waiting,
            ExitCode = null
        }).DefaultTimeout();
        await notifications.PublishUpdateAsync(migrations.Resource, s => s with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        }).DefaultTimeout();

        Assert.True(notifications.TryGetCurrentState(migrations.Resource.Name, out var completed));
        using var claim = notifications.TryClaimCompletedResourceReadyEvent(completed, TestContext.Current.CancellationToken);
        Assert.Null(claim);
    }

    [Fact]
    public async Task CompletedResourceRejectsInFlightHealthCheckFromPreviousAttempt()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var timeProvider = new RecordingFakeTimeProvider();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        var token = TestContext.Current.CancellationToken;
        var oldCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFreshCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkCount = 0;
        builder.Services.AddHealthChecks().AddAsyncCheck("schema", async () =>
        {
            var first = Interlocked.Increment(ref checkCount) == 1;
            (first ? oldCheckStarted : freshCheckStarted).TrySetResult();
            await (first ? releaseOldCheck : releaseFreshCheck).Task.WaitAsync(token).DefaultTimeout();
            return HealthCheckResult.Healthy();
        });
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .WithHealthCheck("schema");
        var worker = builder.AddContainer("worker", "image").WaitFor(migrations);
        using var app = builder.Build();
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var notifications = app.ResourceNotifications;

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        await health.StartAsync(token).DefaultTimeout();
        await oldCheckStarted.Task.DefaultTimeout();
        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Waiting }).DefaultTimeout();
        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();

        var dependent = notifications.WaitForDependenciesAsync(worker.Resource, token);
        var healthy = notifications.WaitForResourceAsync(migrations.Resource.Name,
            e => e.Snapshot.HealthReports.Any(r => r.Status == HealthStatus.Healthy), token);
        releaseOldCheck.SetResult();
        // A healthy result from the old attempt must not postpone checking the new attempt.
        var delay = await timeProvider.ScheduledDelays.ReadAsync(token).DefaultTimeout();
        Assert.Equal(health.MinNonHealthyHealthCheckInterval, delay);
        timeProvider.Advance(delay);
        Assert.Same(freshCheckStarted.Task, await Task.WhenAny(freshCheckStarted.Task, healthy).DefaultTimeout());
        Assert.False(healthy.IsCompleted);
        Assert.False(dependent.IsCompleted);

        releaseFreshCheck.SetResult();
        await dependent.DefaultTimeout();
    }

    [Fact]
    public async Task CompletedResourceWaitsForRegisteredHealthChecksOnReplay()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var schemaReady = 0;
        builder.Services.AddHealthChecks().AddCheck("schema", () => Volatile.Read(ref schemaReady) == 0
            ? HealthCheckResult.Unhealthy()
            : HealthCheckResult.Healthy());
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .WithHealthCheck("schema")
            .OnResourceReady((_, _, _) =>
            {
                callback.SetResult();
                return Task.CompletedTask;
            });
        using var app = builder.Build();
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;
        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        await health.StartAsync(token).DefaultTimeout();

        var unhealthy = await notifications.WaitForResourceAsync(migrations.Resource.Name,
            e => e.Snapshot.HealthReports.Any(r => r.Status == HealthStatus.Unhealthy), token).DefaultTimeout();
        Assert.Null(unhealthy.Snapshot.ResourceReadyEvent);
        Assert.False(callback.Task.IsCompleted);

        Volatile.Write(ref schemaReady, 1);
        await callback.Task.DefaultTimeout();
        Assert.True(notifications.TryGetCurrentState(migrations.Resource.Name, out var ready));
        Assert.Equal(HealthStatus.Healthy, Assert.Single(ready.Snapshot.HealthReports).Status);
        Assert.NotNull(ready.Snapshot.ResourceReadyEvent);
    }

    [Fact]
    public async Task CompletingReadyCallbackRefreshesCommandState()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migrations = builder.AddResource(new ParentResource("migrations"))
            .WithAnnotation(new WaitForCompletionByDefaultAnnotation())
            .OnResourceReady((_, _, ct) => releaseCallback.Task.WaitAsync(ct))
            .WithCommand("custom", "Custom", _ => Task.FromResult(CommandResults.Success()), new CommandOptions
            {
                UpdateState = context => context.ResourceSnapshot.ResourceReadyEvent?.EventTask.IsCompletedSuccessfully == true
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Disabled
            });
        using var app = builder.Build();
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;
        await health.StartAsync(token).DefaultTimeout();

        await notifications.PublishUpdateAsync(migrations.Resource, s => s with { State = KnownResourceStates.Finished }).DefaultTimeout();
        var claimed = await notifications.WaitForResourceAsync(migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token).DefaultTimeout();
        Assert.Equal(ResourceCommandState.Disabled, Assert.Single(claimed.Snapshot.Commands).State);

        releaseCallback.SetResult();
        var refreshed = await notifications.WaitForResourceAsync(migrations.Resource.Name,
            e => e.Snapshot.Commands.Any(command => command.State == ResourceCommandState.Enabled), token).DefaultTimeout();
        Assert.Same(claimed.Snapshot.ResourceReadyEvent, refreshed.Snapshot.ResourceReadyEvent);
        Assert.True(refreshed.Snapshot.ResourceReadyEvent!.EventTask.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("Running", true)]
    [InlineData("Starting", false)]
    public async Task DelayAsync_EventReceivedBeforeDelayStarts_InterruptsOnlyWhenStateChanged(string newState, bool expectedInterrupted)
    {
        var timeProvider = new RecordingFakeTimeProvider();
        var resource = new ParentResource("resource");
        var checkedEvent = new ResourceEvent(resource, "resource", new CustomResourceSnapshot
        {
            ResourceType = "Custom",
            Properties = [],
            State = KnownResourceStates.Starting,
            Version = 1
        });
        var newerEvent = new ResourceEvent(resource, "resource", checkedEvent.Snapshot with
        {
            State = newState,
            Version = 2
        });

        var state = new ResourceHealthCheckService.ResourceMonitorState(NullLogger.Instance, checkedEvent, timeProvider, CancellationToken.None);

        // The monitor loop has checked health against checkedEvent, and a newer event arrives before the delay starts.
        state.SetLatestEvent(newerEvent);

        var delay = TimeSpan.FromSeconds(30);
        var delayTask = state.DelayAsync(checkedEvent, delay, CancellationToken.None);

        if (expectedInterrupted)
        {
            Assert.True(delayTask.IsCompleted);
        }
        else
        {
            Assert.Equal(delay, await timeProvider.ScheduledDelays.ReadAsync().AsTask().DefaultTimeout());
            Assert.False(delayTask.IsCompleted);
            timeProvider.Advance(delay);
        }

        Assert.Equal(expectedInterrupted, await delayTask.DefaultTimeout());
    }

    private sealed class ParentResource(string name) : Resource(name)
    {
    }

    private sealed class ChildResource(string name, ParentResource parent) : Resource(name), IResourceWithParent<ParentResource>
    {
        public ParentResource Parent => parent;
    }
}
