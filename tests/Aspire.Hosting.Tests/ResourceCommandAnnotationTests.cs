// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTS001 // ProjectLaunchDefaultsAnnotation is experimental.
#pragma warning disable ASPIRERESOURCELIFECYCLE001 // Lifecycle-command overrides and application-state sources are experimental.

using Aspire.Dashboard.Model;
using Aspire.Hosting.Resources;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ResourceCommandAnnotationTests
{
    [Fact]
    public async Task LifecycleOverridesComposeInAnnotationOrder()
    {
        var resource = new ProjectResource("project");
        var received = new List<string?>();
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.RebuildCommand, command =>
        {
            received.Add(command.DisplayName);
            return CreateCommand(KnownResourceCommands.RebuildCommand, "First", "first");
        }));
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StopCommand, command =>
        {
            received.Add(command.DisplayName);
            return command;
        }));
        var last = CreateCommand(KnownResourceCommands.RebuildCommand, "Second", "second");
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.RebuildCommand, command =>
        {
            received.Add(command.DisplayName);
            return last;
        }));

        resource.AddLifeCycleCommands();

        Assert.Equal([CommandStrings.StopName, CommandStrings.RebuildName, "First"], received);
        var commands = resource.Annotations.OfType<ResourceCommandAnnotation>().ToArray();
        Assert.Equal(
            [KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand, KnownResourceCommands.RebuildCommand],
            commands.Select(command => command.Name));
        Assert.Same(last, commands[^1]);
        Assert.Equal(CommandStrings.StopName, commands[1].DisplayName);
        using var services = new ServiceCollection().BuildServiceProvider();
        var result = await commands[^1].ExecuteCommand(new ExecuteCommandContext
        {
            ResourceName = resource.Name,
            Services = services,
            CancellationToken = CancellationToken.None,
            Logger = NullLogger.Instance,
            Arguments = new([])
        });
        Assert.Equal("second", result.Message);
    }

    [Fact]
    public void LifecycleOverrideDoesNotAddCommandsThatTheResourceDoesNotGet()
    {
        var resource = new ContainerResource("container");
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.RebuildCommand,
            _ => throw new InvalidOperationException("A container has no built-in Rebuild command.")));

        resource.AddLifeCycleCommands();

        Assert.Equal(
            [KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand],
            resource.Annotations.OfType<ResourceCommandAnnotation>().Select(command => command.Name));
    }

    [Fact]
    public void LifecycleOverrideRespectsLifecycleCommandExclusion()
    {
        var resource = new ProjectResource("project");
        resource.Annotations.Add(new ExcludeLifecycleCommandsAnnotation());
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StartCommand,
            _ => throw new InvalidOperationException("Excluded commands must not be created.")));

        resource.AddLifeCycleCommands();

        Assert.Empty(resource.Annotations.OfType<ResourceCommandAnnotation>());
    }

    [Fact]
    public void LifecycleOverrideMustKeepTheCommandName()
    {
        var resource = new ContainerResource("container");
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StopCommand,
            _ => CreateCommand("custom-stop", "Stop", "stopped")));

        var exception = Assert.Throws<InvalidOperationException>(resource.AddLifeCycleCommands);

        Assert.Equal(
            "A ResourceLifecycleCommandOverrideAnnotation for the 'stop' command of resource 'container' must return a command named 'stop'.",
            exception.Message);
    }

    [Fact]
    public async Task LifecycleOverrideAddedAfterTheCommandsAreCreatedLogsOneWarning()
    {
        var resource = new ContainerResource("container");
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StartCommand, command => command));
        resource.AddLifeCycleCommands();
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StopCommand, command => command));
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StopCommand, command => command));
        var logger = new FakeLogger<ResourceNotificationService>();
        var notifications = ResourceNotificationServiceTestHelpers.Create(logger);

        await notifications.PublishUpdateAsync(resource, "container-a", snapshot => snapshot with { State = KnownResourceStates.Running });
        await notifications.PublishUpdateAsync(resource, "container-b", snapshot => snapshot with { State = KnownResourceStates.Running });

        var warning = Assert.Single(logger.Collector.GetSnapshot(), record => record.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal(
            "The lifecycle-command override for the 'stop' command of resource 'container' was added after Aspire created " +
            "the resource's lifecycle commands, so it has no effect. Add lifecycle-command overrides before the application starts.",
            warning.Message);
    }

    [Theory]
    [InlineData(false, "restart")]
    [InlineData(true, "restart, rebuild")]
    public void ApplicationStateSourceRequiresLifecycleCommandOverrides(bool isProject, string missingCommands)
    {
        IResource resource = isProject ? new ProjectResource("app") : new ExecutableResource("app", "command", ".");
        resource.Annotations.Add(new ResourceApplicationStateAnnotation(_ => null));
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StartCommand, command => command));
        resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(KnownResourceCommands.StopCommand, command => command));

        var exception = Assert.Throws<DistributedApplicationException>(resource.AddLifeCycleCommands);

        Assert.Equal(
            "Resource 'app' reports its state with a ResourceApplicationStateAnnotation, so it must replace the built-in " +
            $"lifecycle commands, but it has no ResourceLifecycleCommandOverrideAnnotation for these commands: {missingCommands}.",
            exception.Message);
        Assert.Empty(resource.Annotations.OfType<ResourceCommandAnnotation>());
    }

    [Fact]
    public void ApplicationStateSourceWithEveryLifecycleCommandReplacedCreatesTheCommands()
    {
        var resource = new ProjectResource("app");
        resource.Annotations.Add(new ResourceApplicationStateAnnotation(_ => null));
        foreach (var commandName in new[] { KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand, KnownResourceCommands.RebuildCommand })
        {
            resource.Annotations.Add(new ResourceLifecycleCommandOverrideAnnotation(commandName, command => command));
        }

        resource.AddLifeCycleCommands();

        Assert.Equal(
            [KnownResourceCommands.StartCommand, KnownResourceCommands.StopCommand, KnownResourceCommands.RestartCommand, KnownResourceCommands.RebuildCommand],
            resource.Annotations.OfType<ResourceCommandAnnotation>().Select(command => command.Name));
    }

    [Theory]
    [InlineData("start", "Starting", ResourceCommandState.Disabled)]
    [InlineData("start", "UnresolvedParameters", ResourceCommandState.Disabled)]
    [InlineData("start", "Stopping", ResourceCommandState.Hidden)]
    [InlineData("start", "Running", ResourceCommandState.Hidden)]
    [InlineData("start", "Exited", ResourceCommandState.Enabled)]
    [InlineData("start", "Finished", ResourceCommandState.Enabled)]
    [InlineData("start", "FailedToStart", ResourceCommandState.Enabled)]
    [InlineData("start", "Unknown", ResourceCommandState.Enabled)]
    [InlineData("start", "Waiting", ResourceCommandState.Enabled)]
    [InlineData("start", "Building", ResourceCommandState.Disabled)]
    [InlineData("start", "RuntimeUnhealthy", ResourceCommandState.Disabled)]
    [InlineData("start", "", ResourceCommandState.Disabled)]
    [InlineData("start", null, ResourceCommandState.Disabled)]
    [InlineData("stop", "Starting", ResourceCommandState.Hidden)]
    [InlineData("stop", "UnresolvedParameters", ResourceCommandState.Hidden)]
    [InlineData("stop", "Stopping", ResourceCommandState.Disabled)]
    [InlineData("stop", "Running", ResourceCommandState.Enabled)]
    [InlineData("stop", "Exited", ResourceCommandState.Hidden)]
    [InlineData("stop", "Finished", ResourceCommandState.Hidden)]
    [InlineData("stop", "FailedToStart", ResourceCommandState.Hidden)]
    [InlineData("stop", "Unknown", ResourceCommandState.Hidden)]
    [InlineData("stop", "Waiting", ResourceCommandState.Enabled)]
    [InlineData("stop", "Building", ResourceCommandState.Hidden)]
    [InlineData("stop", "RuntimeUnhealthy", ResourceCommandState.Hidden)]
    [InlineData("stop", "", ResourceCommandState.Hidden)]
    [InlineData("stop", null, ResourceCommandState.Hidden)]
    [InlineData("restart", "Starting", ResourceCommandState.Disabled)]
    [InlineData("restart", "UnresolvedParameters", ResourceCommandState.Disabled)]
    [InlineData("restart", "Stopping", ResourceCommandState.Disabled)]
    [InlineData("restart", "Running", ResourceCommandState.Enabled)]
    [InlineData("restart", "Exited", ResourceCommandState.Disabled)]
    [InlineData("restart", "Finished", ResourceCommandState.Disabled)]
    [InlineData("restart", "FailedToStart", ResourceCommandState.Disabled)]
    [InlineData("restart", "Unknown", ResourceCommandState.Disabled)]
    [InlineData("restart", "Waiting", ResourceCommandState.Disabled)]
    [InlineData("restart", "Building", ResourceCommandState.Disabled)]
    [InlineData("restart", "RuntimeUnhealthy", ResourceCommandState.Disabled)]
    [InlineData("restart", "", ResourceCommandState.Disabled)]
    [InlineData("restart", null, ResourceCommandState.Disabled)]
    public void LifeCycleCommands_CommandState(string commandName, string? resourceState, ResourceCommandState commandState)
    {
        // Arrange
        var builder = DistributedApplication.CreateBuilder();
        var resourceBuilder = builder.AddContainer("name", "image");
        resourceBuilder.Resource.AddLifeCycleCommands();

        var startCommand = resourceBuilder.Resource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == commandName);

        // Act
        var state = startCommand.UpdateState(new UpdateCommandStateContext
        {
            ResourceSnapshot = new CustomResourceSnapshot
            {
                Properties = [],
                ResourceType = "test",
                State = resourceState
            },
            Services = new ServiceCollection().BuildServiceProvider()
        });

        // Assert
        Assert.Equal(commandState, state);
    }

    [Fact]
    public void RestartCommand_ContainerResource_HasGenericDescription()
    {
        // Arrange
        var builder = DistributedApplication.CreateBuilder();
        var resourceBuilder = builder.AddContainer("name", "image");
        resourceBuilder.Resource.AddLifeCycleCommands();

        // Act
        var restartCommand = resourceBuilder.Resource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == KnownResourceCommands.RestartCommand);

        // Assert - Container resources should have the generic description
        Assert.Equal(CommandStrings.RestartDescription, restartCommand.DisplayDescription);
    }

    [Fact]
    public void RestartCommand_ProjectResource_HasDetailedDescription()
    {
        // Arrange
        var builder = DistributedApplication.CreateBuilder();
        var projectResource = new ProjectResource("testproject");
        projectResource.AddLifeCycleCommands();

        // Act
        var restartCommand = projectResource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == KnownResourceCommands.RestartCommand);

        // Assert - Project resources should have the detailed description mentioning source code is not recompiled
        Assert.Equal(CommandStrings.RestartProjectDescription, restartCommand.DisplayDescription);
    }

    [Fact]
    public void RestartCommand_CSharpAppResource_HasDetailedDescription()
    {
        // Arrange
        var builder = DistributedApplication.CreateBuilder();
        var csharpAppResource = new CSharpAppResource("testapp");
        csharpAppResource.AddLifeCycleCommands();

        // Act
        var restartCommand = csharpAppResource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == KnownResourceCommands.RestartCommand);

        // Assert - Single file C# app resources should have the detailed description mentioning source code is not recompiled
        Assert.Equal(CommandStrings.RestartProjectDescription, restartCommand.DisplayDescription);
    }

    [Theory]
    [InlineData("rebuild", "Starting", ResourceCommandState.Disabled)]
    [InlineData("rebuild", "Stopping", ResourceCommandState.Disabled)]
    [InlineData("rebuild", "Running", ResourceCommandState.Enabled)]
    [InlineData("rebuild", "Exited", ResourceCommandState.Enabled)]
    [InlineData("rebuild", "Finished", ResourceCommandState.Enabled)]
    [InlineData("rebuild", "FailedToStart", ResourceCommandState.Enabled)]
    [InlineData("rebuild", "Unknown", ResourceCommandState.Disabled)]
    [InlineData("rebuild", "Waiting", ResourceCommandState.Enabled)]
    [InlineData("rebuild", "RuntimeUnhealthy", ResourceCommandState.Disabled)]
    [InlineData("rebuild", "Building", ResourceCommandState.Disabled)]
    [InlineData("rebuild", "", ResourceCommandState.Disabled)]
    [InlineData("rebuild", null, ResourceCommandState.Disabled)]
    public void RebuildCommand_CommandState(string commandName, string? resourceState, ResourceCommandState commandState)
    {
        var projectResource = new ProjectResource("testproject");
        projectResource.AddLifeCycleCommands();

        var rebuildCommand = projectResource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == commandName);

        var state = rebuildCommand.UpdateState(new UpdateCommandStateContext
        {
            ResourceSnapshot = new CustomResourceSnapshot
            {
                Properties = [],
                ResourceType = "test",
                State = resourceState
            },
            Services = new ServiceCollection().BuildServiceProvider()
        });

        Assert.Equal(commandState, state);
    }

    [Fact]
    public void RebuildCommand_OnlyAddedToProjectResources()
    {
        var builder = DistributedApplication.CreateBuilder();

        var containerResource = builder.AddContainer("container", "image");
        containerResource.Resource.AddLifeCycleCommands();

        var projectResource = new ProjectResource("testproject");
        projectResource.AddLifeCycleCommands();

        Assert.DoesNotContain(containerResource.Resource.Annotations.OfType<ResourceCommandAnnotation>(), a => a.Name == KnownResourceCommands.RebuildCommand);
        Assert.Contains(projectResource.Annotations.OfType<ResourceCommandAnnotation>(), a => a.Name == KnownResourceCommands.RebuildCommand);
    }

    [Fact]
    public void RebuildCommand_ProjectResource_HasDescription()
    {
        var projectResource = new ProjectResource("testproject");
        projectResource.AddLifeCycleCommands();

        var rebuildCommand = projectResource.Annotations.OfType<ResourceCommandAnnotation>().Single(a => a.Name == KnownResourceCommands.RebuildCommand);

        Assert.Equal(CommandStrings.RebuildName, rebuildCommand.DisplayName);
        Assert.Equal(CommandStrings.RebuildDescription, rebuildCommand.DisplayDescription);
    }

    [Theory]
    [InlineData("aspire-dashboard", false)]
    [InlineData("project", true)]
    public void ProjectCommandCancellationToken_UsesAppHostLifetimeForDashboard(string resourceName, bool expectedCanceled)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var app = builder.Build();
        using var commandCancellation = new CancellationTokenSource();
        commandCancellation.Cancel();

        var projectResource = new ProjectResource(resourceName);
        projectResource.Annotations.Add(new ProjectLaunchDefaultsAnnotation());
        var context = new ExecuteCommandContext
        {
            ResourceName = resourceName,
            Services = app.Services,
            CancellationToken = commandCancellation.Token,
            Arguments = new InteractionInputCollection([]),
            Logger = NullLogger.Instance
        };

        var cancellationToken = CommandsConfigurationExtensions.GetCommandCancellationToken(context, projectResource);

        Assert.Equal(expectedCanceled, cancellationToken.IsCancellationRequested);
        if (!expectedCanceled)
        {
            Assert.Equal(app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping, cancellationToken);
        }
    }

    [Theory]
    [InlineData("Exited", null, false)]
    [InlineData("Exited", 0, true)]
    [InlineData("Finished", 1, true)]
    [InlineData("FailedToStart", null, true)]
    [InlineData("Running", null, false)]
    public void IsRebuildComplete_RequiresExitCodeForTerminalState(string state, int? exitCode, bool expected)
    {
        var resource = new ProjectResource("project");
        var resourceEvent = new ResourceEvent(resource, "project-rebuilder", new CustomResourceSnapshot
        {
            ResourceType = KnownResourceTypes.Executable,
            State = new ResourceStateSnapshot(state, null),
            ExitCode = exitCode,
            Properties = []
        });

        Assert.Equal(expected, CommandsConfigurationExtensions.IsRebuildComplete(resourceEvent, "project-rebuilder"));
    }

    [Theory]
    [InlineData("Running", true)]
    [InlineData("Starting", true)]
    [InlineData("Waiting", false)]
    [InlineData("NotStarted", false)]
    [InlineData("Finished", false)]
    [InlineData("Exited", false)]
    [InlineData("FailedToStart", false)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("Stopping", false)]
    public void ShouldRestartAfterRebuild_RestartsReplicasThatWereRunningOrStarting(string? preRebuildState, bool expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.ShouldRestartAfterRebuild(preRebuildState));
    }

    [Theory]
    [InlineData(true, "Running", "Restart")]
    [InlineData(true, "Starting", "Restart")]
    [InlineData(true, "", "Restart")]
    [InlineData(true, null, "Restart")]
    [InlineData(true, "Waiting", "LeaveWaiting")]
    [InlineData(true, "UnresolvedParameters", "LeaveWaiting")]
    [InlineData(true, "Finished", "RestorePriorState")]
    [InlineData(true, "Exited", "RestorePriorState")]
    [InlineData(true, "FailedToStart", "RestorePriorState")]
    [InlineData(true, "NotStarted", "RestorePriorState")]
    [InlineData(false, null, "None")]
    public void GetReplicaActionAfterRebuild_ReturnsActionForPreRebuildState(bool hasPreRebuildState, string? preRebuildState, string expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.GetReplicaActionAfterRebuild(hasPreRebuildState, preRebuildState).ToString());
    }

    [Theory]
    [InlineData("Stopping", "Finished", "Finished")]
    [InlineData("Stopping", "Exited", "Exited")]
    [InlineData("Stopping", "Stopping", "Stopping")]
    [InlineData("Finished", "Finished", "Finished")]
    [InlineData("FailedToStart", "FailedToStart", "FailedToStart")]
    [InlineData("NotStarted", "NotStarted", "NotStarted")]
    [InlineData("Finished", null, "Finished")]
    public void GetRestoredStateAfterRebuild_PrefersTerminalStateReachedAfterStopping(string preRebuildState, string? postStopState, string expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.GetRestoredStateAfterRebuild(preRebuildState, postStopState));
    }

    [Theory]
    [InlineData("Building", "Finished")]
    [InlineData("Starting", "Starting")]
    [InlineData("Running", "Running")]
    [InlineData("Exited", "Exited")]
    public void RestoreIfStillBuilding_OnlyReplacesBuildingState(string currentState, string expected)
    {
        var snapshot = new CustomResourceSnapshot
        {
            ResourceType = KnownResourceTypes.Project,
            State = new ResourceStateSnapshot(currentState, null),
            Properties = []
        };

        var restored = CommandsConfigurationExtensions.RestoreIfStillBuilding(snapshot, KnownResourceStates.Finished);

        Assert.Equal(expected, restored.State?.Text);
    }

    private static ResourceCommandAnnotation CreateCommand(string name, string displayName, string message) =>
        new(name: name,
            displayName: displayName,
            updateState: _ => ResourceCommandState.Enabled,
            executeCommand: _ => Task.FromResult(new ExecuteCommandResult { Success = true, Message = message }),
            displayDescription: null,
            arguments: null,
            confirmationMessage: null,
            iconName: null,
            iconVariant: null,
            isHighlighted: false);
}
