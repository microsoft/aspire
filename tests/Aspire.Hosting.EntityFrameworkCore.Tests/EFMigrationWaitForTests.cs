// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retains legacy project migration wait behavior.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;
using Aspire.Hosting.Health;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationWaitForTests
{
    [Fact]
    public void ResourceCanWaitForEFMigration()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        // Another resource can wait for the migrations
        var anotherProject = builder.AddProject<Projects.ServiceB>("anotherproject")
            .WaitFor(migrations);

        // Verify WaitAnnotation was added
        var waitAnnotation = anotherProject.Resource.Annotations.OfType<WaitAnnotation>().FirstOrDefault();
        Assert.NotNull(waitAnnotation);
        Assert.Equal(migrations.Resource, waitAnnotation.Resource);
        Assert.False(migrations.Resource.HasAnnotationOfType<WaitForCompletionByDefaultAnnotation>());
    }

    [Fact]
    public void MultipleResourcesCanWaitForSameEFMigration()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        var project1 = builder.AddProject<Projects.ServiceB>("project1")
            .WaitFor(migrations);
        var project2 = builder.AddProject<Projects.ServiceC>("project2")
            .WaitFor(migrations);

        var wait1 = project1.Resource.Annotations.OfType<WaitAnnotation>().FirstOrDefault(w => w.Resource == migrations.Resource);
        var wait2 = project2.Resource.Annotations.OfType<WaitAnnotation>().FirstOrDefault(w => w.Resource == migrations.Resource);

        Assert.NotNull(wait1);
        Assert.NotNull(wait2);
    }

    [Fact]
    public void ResourceCanWaitForMultipleEFMigrations()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations1 = project.AddEFMigrations("migrations1", typeof(TestDbContext).FullName!);
        var migrations2 = project.AddEFMigrations("migrations2", typeof(AnotherDbContext).FullName!);

        var anotherProject = builder.AddProject<Projects.ServiceB>("anotherproject")
            .WaitFor(migrations1)
            .WaitFor(migrations2);

        var waitAnnotations = anotherProject.Resource.Annotations.OfType<WaitAnnotation>().ToList();
        Assert.Equal(2, waitAnnotations.Count);
        Assert.Contains(waitAnnotations, w => w.Resource == migrations1.Resource);
        Assert.Contains(waitAnnotations, w => w.Resource == migrations2.Resource);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitForAutomaticMigrationWaitsForSuccessAndAllowsRestart(bool configureWaitFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations");

        if (configureWaitFirst)
        {
            project.WaitFor(migrations);
        }

        migrations.RunDatabaseUpdateOnStart();

        if (!configureWaitFirst)
        {
            project.WaitFor(migrations);
        }

        var token = TestContext.Current.CancellationToken;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<ResourceReadyEvent>(migrations.Resource, (_, ct) =>
        {
            callbackStarted.SetResult();
            return finishCallback.Task.WaitAsync(ct);
        });
        var tool = new TestEfTool { EmitArtifactAsync = _ => finish.Task.WaitAsync(token) };
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Running, token);

        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);

        ResourceHealthCheckService.ResourceMonitorState? monitor;
        while ((monitor = health.GetResourceMonitorState(migrations.Resource.Name)) is null)
        {
            await Task.Delay(10, token);
        }
        var monitorStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopRegistration = monitor.CancellationToken.Register(monitorStopped.SetResult);

        var startup = notifications.WaitForDependenciesAsync(project.Resource, token);
        Assert.False(startup.IsCompleted);
        finish.SetResult();

        await callbackStarted.Task.WaitAsync(token);
        await monitorStopped.Task.WaitAsync(token);
        var lateStartup = notifications.WaitForDependenciesAsync(project.Resource, token);
        Assert.False(startup.IsCompleted);
        Assert.False(lateStartup.IsCompleted);
        finishCallback.SetResult();
        await Task.WhenAll(startup, lateStartup).WaitAsync(token);
        Assert.True(notifications.TryGetCurrentState(migrations.Resource.Name, out var state));
        Assert.Equal(KnownResourceStates.Finished, state.Snapshot.State?.Text);

        // Restarting the dependent must not require another transition to Running.
        await notifications.WaitForDependenciesAsync(project.Resource, token);
        Assert.Single(tool.Invocations);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateAutomaticMigrationWaitsForReadyCallbackOnReplay(bool callbackFails)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        project.WaitFor(migrations);
        var completion = builder.AddContainer("completion", "image").WaitForCompletion(migrations);
        var finishCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<ResourceReadyEvent>(migrations.Resource, (_, ct) => finishCallback.Task.WaitAsync(ct));
        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);
        await notifications.WaitForDependenciesAsync(completion.Resource, token);

        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        var startup = notifications.WaitForDependenciesAsync(project.Resource, token);
        await health.StartAsync(token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token);
        Assert.False(startup.IsCompleted);

        if (callbackFails)
        {
            var failure = new InvalidOperationException("Ready callback failed.");
            finishCallback.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => startup.WaitAsync(token)));
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => notifications.WaitForDependenciesAsync(project.Resource, token)));
        }
        else
        {
            finishCallback.SetResult();
            await startup.WaitAsync(token);
        }

        Assert.Single(tool.Invocations);
    }

    [Fact(Timeout = 30_000)]
    public async Task DroppingDatabaseInvalidatesInProgressMigrationReadiness()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        var retry = builder.AddContainer("retry", "image").WaitFor(migrations, WaitBehavior.WaitOnResourceUnavailable);
        var stop = builder.AddContainer("stop", "image").WaitFor(migrations, WaitBehavior.StopOnResourceUnavailable);
        var firstCallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        builder.Eventing.Subscribe<ResourceReadyEvent>(migrations.Resource, (_, ct) =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                firstCallbackStarted.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return secondCallback.Task.WaitAsync(ct);
        });
        migrations.Resource.ToolResource = new TestEfTool().Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);
        var first = await notifications.WaitForResourceAsync(migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token);
        await firstCallbackStarted.Task.WaitAsync(token);
        var retryWait = notifications.WaitForDependenciesAsync(retry.Resource, token);
        var stopWait = notifications.WaitForDependenciesAsync(stop.Resource, token);
        Assert.False(stopWait.IsCompleted);

        var drop = await commands.ExecuteCommandAsync(migrations.Resource, "ef-database-drop", token);
        Assert.True(drop.Success, drop.Message);
        await Assert.ThrowsAsync<DistributedApplicationException>(() => stopWait.WaitAsync(token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Snapshot.ResourceReadyEvent!.EventTask.WaitAsync(token));
        Assert.False(retryWait.IsCompleted);

        var update = await commands.ExecuteCommandAsync(migrations.Resource, "ef-database-update", token);
        Assert.True(update.Success, update.Message);
        // The waiter must observe the new callback's outcome, not the one from before the drop.
        var failure = new InvalidOperationException("Second ready callback failed.");
        secondCallback.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => retryWait.WaitAsync(token)));
    }

    [Fact(Timeout = 30_000)]
    public async Task CommandStateCallbackFailureDoesNotStopMigrationReadinessOrHealthWatch()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        project.WaitFor(migrations);
        var other = builder.AddContainer("other", "image");
        var failure = new InvalidOperationException("Command state update failed.");
        migrations.WithCommand("custom", "Custom", _ => Task.FromResult(CommandResults.Success()),
            new CommandOptions
            {
                UpdateState = context => context.ResourceSnapshot.ResourceReadyEvent is null ? ResourceCommandState.Enabled : throw failure
            });
        migrations.Resource.ToolResource = new TestEfTool().Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        var startup = notifications.WaitForDependenciesAsync(project.Resource, token);
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);
        await startup.WaitAsync(token);

        await notifications.PublishUpdateAsync(other.Resource, snapshot => snapshot with { State = KnownResourceStates.Running });
        await notifications.WaitForResourceHealthyAsync(other.Resource.Name, token);
    }

    [Fact(Timeout = 30_000)]
    public async Task ThrowingCommandStateCallbackDoesNotBlockMigrationReadinessAcrossRetries()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        migrations.WithCommand("throwing", "Throwing", _ => Task.FromResult(CommandResults.Success()),
            new CommandOptions
            {
                UpdateState = context => context.ResourceSnapshot.ResourceReadyEvent is not null ||
                    context.ResourceSnapshot.StartupTaskState == KnownResourceStates.Waiting
                    ? throw new InvalidOperationException("Command state update failed.")
                    : ResourceCommandState.Enabled
            });
        migrations.WithCommand("observe-readiness", "Observe readiness", _ => Task.FromResult(CommandResults.Success()),
            new CommandOptions
            {
                UpdateState = context => context.ResourceSnapshot.ResourceReadyEvent is null
                    ? ResourceCommandState.Disabled
                    : ResourceCommandState.Enabled
            });
        migrations.Resource.ToolResource = new TestEfTool().Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);
        var firstReady = await notifications.WaitForResourceAsync(
            migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token);
        var firstReadyTask = firstReady.Snapshot.ResourceReadyEvent!.EventTask;
        await firstReadyTask.WaitAsync(token);
        Assert.Equal(ResourceCommandState.Enabled, Assert.Single(firstReady.Snapshot.Commands, command => command.Name == "observe-readiness").State);

        var dropStarted = notifications.WaitForResourceAsync(
            migrations.Resource.Name, e => e.Snapshot.StartupTaskState == KnownResourceStates.Waiting, token);
        var drop = await commands.ExecuteCommandAsync(migrations.Resource, "ef-database-drop", token);
        Assert.True(drop.Success, drop.Message);
        var dropping = await dropStarted.WaitAsync(token);
        Assert.Null(dropping.Snapshot.ResourceReadyEvent);
        Assert.Equal(ResourceCommandState.Disabled, Assert.Single(dropping.Snapshot.Commands, command => command.Name == "observe-readiness").State);
        Assert.True(notifications.TryGetCurrentState(migrations.Resource.Name, out var droppedState));
        Assert.Null(droppedState.Snapshot.ResourceReadyEvent);

        var update = await commands.ExecuteCommandAsync(migrations.Resource, "ef-database-update", token);
        Assert.True(update.Success, update.Message);
        var retried = await notifications.WaitForResourceAsync(
            migrations.Resource.Name, e => e.Snapshot.ResourceReadyEvent is not null, token);
        var retriedReadyTask = retried.Snapshot.ResourceReadyEvent!.EventTask;
        Assert.NotSame(firstReadyTask, retriedReadyTask);
        await retriedReadyTask.WaitAsync(token);
    }

    [Fact(Timeout = 30_000)]
    public async Task FailFastHealthWaitObservesMigrationFailureAfterRunning()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        var token = TestContext.Current.CancellationToken;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new TestEfTool
        {
            EmitArtifactAsync = _ => finish.Task.WaitAsync(token),
            Result = CommandResults.Failure("Database unavailable")
        };
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Running, token);
        var wait = notifications.WaitForResourceHealthyAsync(migrations.Resource.Name, WaitBehavior.StopOnResourceUnavailable, token);
        Assert.False(wait.IsCompleted);

        finish.SetResult();
        await Assert.ThrowsAsync<DistributedApplicationException>(() => wait.WaitAsync(token));
    }

    [Fact(Timeout = 30_000)]
    public async Task ShutdownBeforeMigrationReadyCallbackCancelsReadiness()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        project.WaitFor(migrations);
        var token = TestContext.Current.CancellationToken;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackInvoked = false;
        builder.Eventing.Subscribe<ResourceReadyEvent>(migrations.Resource, (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        });
        migrations.Resource.ToolResource = new TestEfTool { EmitArtifactAsync = _ => finish.Task.WaitAsync(token) }.Resource;
        Task? stopped = null;
        migrations.WithCommand("stop-health", "Stop health", _ => Task.FromResult(CommandResults.Success()),
            new CommandOptions
            {
                UpdateState = context =>
                {
                    if (context.ResourceSnapshot.ResourceReadyEvent is not null)
                    {
                        stopped ??= context.Services.GetRequiredService<ResourceHealthCheckService>().StopAsync(token);
                    }

                    return ResourceCommandState.Enabled;
                }
            });
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Running, token);
        var startup = notifications.WaitForDependenciesAsync(project.Resource, token);
        finish.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(token));
        Assert.NotNull(stopped);
        await stopped.WaitAsync(token);
        Assert.False(callbackInvoked);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("ef-database-status", "ef-database-update")]
    [InlineData("ef-database-drop", "ef-database-reset")]
    public async Task WaitForAutomaticMigrationRespectsWaitBehaviorAcrossRetries(string otherCommand, string retryCommand)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Services.Configure<ResourceNotificationServiceOptions>(options =>
            options.DefaultWaitBehavior = WaitBehavior.WaitOnResourceUnavailable);
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        project.WaitFor(migrations);
        var worker = builder.AddContainer("worker", "image").WaitFor(migrations, WaitBehavior.WaitOnResourceUnavailable);
        var stop = builder.AddContainer("stop", "image").WaitFor(migrations, WaitBehavior.StopOnResourceUnavailable);
        var completion = builder.AddContainer("completion", "image").WaitForCompletion(migrations);
        var tool = new TestEfTool { Result = CommandResults.Failure("Database unavailable") };
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await notifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.FailedToStart, token);
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);

        var startup = notifications.WaitForDependenciesAsync(project.Resource, token);
        await Assert.ThrowsAsync<DistributedApplicationException>(() => notifications.WaitForDependenciesAsync(stop.Resource, token));
        await Assert.ThrowsAsync<DistributedApplicationException>(() => notifications.WaitForDependenciesAsync(completion.Resource, token));
        Assert.False(startup.IsCompleted);

        tool.Result = CommandResults.Success();
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var other = await commands.ExecuteCommandAsync(migrations.Resource, otherCommand, token);
        Assert.True(other.Success, other.Message);

        // A command can finish with exit code zero without applying the migrations.
        // A dependent starting now must keep waiting just like the original dependent.
        var lateStartup = notifications.WaitForDependenciesAsync(worker.Resource, token);
        Assert.False(lateStartup.IsCompleted);

        var retry = await commands.ExecuteCommandAsync(migrations.Resource, retryCommand, token);
        Assert.True(retry.Success, retry.Message);
        await startup.WaitAsync(token);
        await lateStartup.WaitAsync(token);
    }

    [Fact(Timeout = 30_000)]
    public async Task AutomaticMigrationPreservesExplicitWaitOptions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("api");
        var migrations = project.AddEFMigrations("migrations").RunDatabaseUpdateOnStart();
        project.WaitFor(migrations);
        var onStart = builder.AddContainer("on-start", "image").WaitForStart(migrations);
        var onExit = builder.AddContainer("on-exit", "image").WaitForCompletion(migrations, exitCode: 2);
        var retry = builder.AddContainer("retry", "image").WaitFor(migrations, WaitBehavior.WaitOnResourceUnavailable);
        using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        await notifications.PublishUpdateAsync(migrations.Resource, snapshot => snapshot with
        {
            State = KnownResourceStates.Running
        });
        await notifications.WaitForDependenciesAsync(onStart.Resource, token);

        await notifications.PublishUpdateAsync(migrations.Resource, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 2
        });
        await notifications.WaitForDependenciesAsync(onExit.Resource, token);
        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => notifications.WaitForDependenciesAsync(project.Resource, token));

        var startup = notifications.WaitForDependenciesAsync(retry.Resource, token);
        Assert.False(startup.IsCompleted);
        using var health = app.Services.GetRequiredService<ResourceHealthCheckService>();
        await health.StartAsync(token);
        await notifications.PublishUpdateAsync(migrations.Resource, snapshot => snapshot with { ExitCode = 0 });
        await startup.WaitAsync(token);
    }

    [Fact]
    public void ContainerResourceCanWaitForEFMigration()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        var container = builder.AddContainer("mycontainer", "someimage")
            .WaitFor(migrations);

        var waitAnnotation = container.Resource.Annotations.OfType<WaitAnnotation>().FirstOrDefault();
        Assert.NotNull(waitAnnotation);
        Assert.Equal(migrations.Resource, waitAnnotation.Resource);
    }

    [Fact]
    public void EFMigrationResourceInAppModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        _ = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Verify migration resource is in the app model
        var migrationResource = appModel.Resources.OfType<EFMigrationResource>().FirstOrDefault();
        Assert.NotNull(migrationResource);
        Assert.Equal("mymigrations", migrationResource.Name);
    }

    // Test classes for DbContext types
    private sealed class TestDbContext { }
    private sealed class AnotherDbContext { }
}
