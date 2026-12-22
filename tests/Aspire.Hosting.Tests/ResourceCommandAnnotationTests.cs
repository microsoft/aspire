// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTS001 // ProjectLaunchDefaultsAnnotation is experimental.

using Aspire.Dashboard.Model;
using Aspire.Hosting.Resources;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ResourceCommandAnnotationTests
{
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
    [InlineData("stop", "Waiting", ResourceCommandState.Hidden)]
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
    [InlineData("Running", "Restart")]
    [InlineData("Starting", "Restart")]
    [InlineData("", "Restart")]
    [InlineData(null, "Restart")]
    [InlineData("Waiting", "LeaveWaiting")]
    [InlineData("UnresolvedParameters", "LeaveWaiting")]
    [InlineData("Finished", "RestorePriorState")]
    [InlineData("Exited", "RestorePriorState")]
    [InlineData("FailedToStart", "RestorePriorState")]
    [InlineData("NotStarted", "RestorePriorState")]
    public void GetReplicaActionAfterRebuild_ReturnsActionForPreRebuildState(string? preRebuildState, string expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.GetReplicaActionAfterRebuild(preRebuildState).ToString());
    }

    [Theory]
    [InlineData("Running", true)]
    [InlineData("Starting", true)]
    [InlineData("Stopping", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("Waiting", false)]
    [InlineData("UnresolvedParameters", false)]
    [InlineData("Finished", false)]
    [InlineData("Exited", false)]
    [InlineData("FailedToStart", false)]
    [InlineData("NotStarted", false)]
    [InlineData("Unknown", true)]
    [InlineData("Terminated", false)]
    [InlineData("RuntimeUnhealthy", false)]
    [InlineData("Degraded", true)]
    [InlineData("Building", false)]
    public void IsActiveForRebuild_OnlyReplicasThatCanBeStoppedAreActive(string? preRebuildState, bool expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.IsActiveForRebuild(preRebuildState));
    }

    [Fact]
    public void GetSnapshotAfterUnsuccessfulRebuild_KeepsStateOfNewerProcessThatExited()
    {
        var stoppedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var postStopSnapshot = new CustomResourceSnapshot
        {
            ResourceType = KnownResourceTypes.Project,
            CreationTimeStamp = stoppedAt,
            State = KnownResourceStates.Finished,
            Properties = []
        };
        var failedToStart = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error);

        var sameProcess = CommandsConfigurationExtensions.GetSnapshotAfterUnsuccessfulRebuild(postStopSnapshot, KnownResourceStates.Running, postStopSnapshot, failedToStart);
        Assert.Equal(KnownResourceStates.FailedToStart, sameProcess.State?.Text);

        var newerSnapshot = postStopSnapshot with { CreationTimeStamp = stoppedAt.AddSeconds(5) };
        var newerProcess = CommandsConfigurationExtensions.GetSnapshotAfterUnsuccessfulRebuild(newerSnapshot, KnownResourceStates.Running, postStopSnapshot, failedToStart);
        Assert.Equal(KnownResourceStates.Finished, newerProcess.State?.Text);
    }

    [Theory]
    // Stopped by the rebuild. The DCP watcher can publish the terminal state late.
    [InlineData("Running", "Finished", true)]
    [InlineData("Running", "Stopping", true)]
    [InlineData("Running", "Running", true)]
    [InlineData(null, "Finished", true)]
    // Already stopped.
    [InlineData("Finished", "Finished", true)]
    [InlineData("NotStarted", "NotStarted", true)]
    [InlineData("Building", "Building", true)]
    // Started while its siblings were being stopped.
    [InlineData("Finished", "Starting", false)]
    [InlineData("Finished", "Running", false)]
    [InlineData("NotStarted", "Running", false)]
    [InlineData("Finished", null, false)]
    // Waiting for startup.
    [InlineData("Finished", "Waiting", false)]
    [InlineData("Running", "Waiting", false)]
    [InlineData("Running", "UnresolvedParameters", false)]
    public void ShouldShowBuilding_KeepsStateOfReplicasThatStarted(string? preRebuildState, string? currentState, bool expected)
    {
        Assert.Equal(expected, CommandsConfigurationExtensions.ShouldShowBuilding(preRebuildState, currentState));
    }

    [Theory]
    [InlineData("RestorePriorState", "Finished", "Finished", "RestorePriorState")]
    [InlineData("RestorePriorState", "Finished", "Terminated", "RestorePriorState")]
    [InlineData("RestorePriorState", "Finished", "NotStarted", "RestorePriorState")]
    [InlineData("RestorePriorState", "Finished", "Unknown", "None")]
    [InlineData("RestorePriorState", "Unknown", "Finished", "None")]
    [InlineData("RestorePriorState", "Finished", "Stopping", "RestorePriorState")]
    [InlineData("RestorePriorState", "Finished", "Starting", "None")]
    [InlineData("RestorePriorState", "Finished", "Running", "None")]
    [InlineData("RestorePriorState", "Finished", "Waiting", "LeaveWaiting")]
    [InlineData("RestorePriorState", "Finished", "Building", "None")]
    [InlineData("RestorePriorState", "Finished", "Degraded", "None")]
    [InlineData("RestorePriorState", "Finished", null, "None")]
    [InlineData("RestorePriorState", "Stopping", "Finished", "RestorePriorState")]
    [InlineData("RestorePriorState", "Building", "Finished", "RestorePriorState")]
    [InlineData("RestorePriorState", "Degraded", "Finished", "None")]
    [InlineData("LeaveWaiting", "Waiting", "Waiting", "LeaveWaiting")]
    [InlineData("LeaveWaiting", "Waiting", "UnresolvedParameters", "LeaveWaiting")]
    [InlineData("LeaveWaiting", "Waiting", "Running", "None")]
    [InlineData("LeaveWaiting", "Waiting", "FailedToStart", "None")]
    [InlineData("Restart", "Running", "Building", "Restart")]
    [InlineData("Restart", "Running", "Waiting", "LeaveWaiting")]
    [InlineData("Restart", "Running", "UnresolvedParameters", "LeaveWaiting")]
    [InlineData("None", null, "Building", "None")]
    public void GetReportedActionAfterRebuild_ReportsOnlyOutcomesThatHold(string actionName, string? preRebuildState, string? currentState, string expected)
    {
        var action = Enum.Parse<CommandsConfigurationExtensions.RebuildReplicaAction>(actionName);

        Assert.Equal(expected, CommandsConfigurationExtensions.GetReportedActionAfterRebuild(action, preRebuildState, currentState).ToString());
    }

    public static TheoryData<string[], string[], bool> RebuildSucceededOutcomes => new()
    {
        {
            ["Restart"],
            ["Build succeeded. Restarting resource..."],
            false
        },
        {
            ["LeaveWaiting"],
            ["Build succeeded. Resource will start with the updated binary when dependencies and parameters are ready."],
            false
        },
        {
            ["RestorePriorState"],
            ["Build succeeded. Resource remains stopped. Start it to run the updated binary."],
            true
        },
        {
            ["RestorePriorState", "RestorePriorState"],
            ["Build succeeded. Resource remains stopped. Start it to run the updated binary."],
            true
        },
        {
            ["Restart", "Restart"],
            ["Build succeeded. Restarting resource..."],
            false
        },
        {
            ["RestorePriorState", "Restart"],
            ["Build succeeded. Restarting resource...", "Build succeeded. Some replicas remain stopped."],
            false
        },
        {
            ["LeaveWaiting", "RestorePriorState"],
            ["Build succeeded. Resource will start with the updated binary when dependencies and parameters are ready.", "Build succeeded. Some replicas remain stopped."],
            false
        },
        {
            ["None", "RestorePriorState"],
            ["Build succeeded. Some replicas remain stopped."],
            false
        },
        {
            ["None"],
            ["Build succeeded."],
            false
        },
    };

    [Theory]
    [MemberData(nameof(RebuildSucceededOutcomes))]
    public void GetRebuildSucceededMessages_LogsOnlyOutcomesThatHappen(string[] replicaActionNames, string[] expectedMessages, bool expectedRemainsStopped)
    {
        var replicaActions = replicaActionNames.Select(Enum.Parse<CommandsConfigurationExtensions.RebuildReplicaAction>).ToArray();

        Assert.Equal(expectedMessages, CommandsConfigurationExtensions.GetRebuildSucceededMessages(replicaActions));
        Assert.Equal(expectedRemainsStopped, CommandsConfigurationExtensions.RemainsStoppedAfterRebuild(replicaActions));
    }

    [Theory]
    [InlineData("Stopping", "Finished", "Finished")]
    [InlineData("Stopping", "Exited", "Exited")]
    [InlineData("Stopping", "Terminated", "Terminated")]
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

    [Theory]
    // Stopped by the rebuild and still stopped.
    [InlineData("Running", "Finished", "Building", "FailedToStart")]
    [InlineData("Running", "Stopping", "Finished", "FailedToStart")]
    [InlineData("Starting", "Finished", "Building", "FailedToStart")]
    [InlineData(null, "Finished", "Building", "FailedToStart")]
    [InlineData("Degraded", "Finished", "Building", "FailedToStart")]
    [InlineData("Building", "Building", "Building", "FailedToStart")]
    // Already stopped before the rebuild.
    [InlineData("Finished", "Finished", "Building", "Finished")]
    [InlineData("Exited", "Exited", "Building", "Exited")]
    [InlineData("NotStarted", "NotStarted", "Building", "NotStarted")]
    [InlineData("Stopping", "Finished", "Building", "Finished")]
    // Started again since.
    [InlineData("Running", "Finished", "Running", "Running")]
    [InlineData("Running", "Finished", "Starting", "Starting")]
    [InlineData("Running", "Finished", "Waiting", "Waiting")]
    [InlineData("Finished", "Finished", "Running", "Running")]
    public void GetSnapshotAfterUnsuccessfulRebuild_OnlyChangesReplicasTheRebuildStopped(string? preRebuildState, string? postStopState, string currentState, string expected)
    {
        var snapshot = new CustomResourceSnapshot
        {
            ResourceType = KnownResourceTypes.Project,
            State = new ResourceStateSnapshot(currentState, null),
            Properties = []
        };

        var postStopSnapshot = snapshot with { State = postStopState is null ? null : new ResourceStateSnapshot(postStopState, null) };

        var updated = CommandsConfigurationExtensions.GetSnapshotAfterUnsuccessfulRebuild(snapshot, preRebuildState, postStopSnapshot, new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error));

        Assert.Equal(expected, updated.State?.Text);
    }
}
