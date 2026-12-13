// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
[Collection(nameof(SliceEnvironmentCollection))]
public class SliceTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void PublicSliceApisUseSharedExperimentalDiagnostic()
    {
        var types = new[] { typeof(SliceExtensions), typeof(SliceHandle) };
        var methods = typeof(SliceExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal(
            [
                nameof(SliceExtensions.AddSlice),
                nameof(SliceExtensions.ExcludeFromSlices),
                nameof(SliceExtensions.WithSlices)
            ],
            methods.Select(method => method.Name).Order(StringComparer.Ordinal));

        foreach (var member in types.Cast<MemberInfo>().Concat(methods))
        {
            var attribute = Assert.Single(member.GetCustomAttributes<ExperimentalAttribute>());
            Assert.Equal("ASPIRESLICES001", attribute.DiagnosticId);
            Assert.Equal("https://aka.ms/aspire/diagnostics/{0}", attribute.UrlFormat);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CATALOG")]
    [InlineData("basket")]
    public async Task AppSettingsSelectsCodeDefinedSlices(string? selection)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var settings = JsonSerializer.Serialize(new
        {
            Aspire = new
            {
                Slice = selection
            }
        });
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "appsettings.json"),
            settings, TestContext.Current.CancellationToken);
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            ContentRootPath = workspace.Path,
            DisableDashboard = true
        });
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        var catalog = builder.AddExecutable("catalog", "unused", ".")
            .WithSlices(catalogSlice);
        var basket = builder.AddExecutable("basket", "unused", ".")
            .WithSlices(basketSlice);
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        var explicitResource = builder.AddExecutable("explicit", "unused", ".").WithExplicitStart();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Single(app.Services.GetServices<SliceService>());
        Assert.Equal(selection == "basket", catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection == "CATALOG", basket.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection is not null, ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(explicitResource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ConfigurationCanSelectAnEmptyDeclaredSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backgroundSlice = builder.AddSlice("background");
        var resource = builder.AddExecutable("worker", "unused", ".")
            .WithSlices(backgroundSlice);
        builder.AddSlice("empty");
        builder.Configuration["Aspire:Slice"] = "empty";
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("backend", false)]
    [InlineData("frontend", true)]
    public async Task LegacyProjectRespectsSliceSelection(string selectedSlice, bool explicitStart)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = selectedSlice;
#pragma warning disable CS0618 // Exercise the legacy ProjectResource path.
        var legacy = builder.AddProject<Projects.ServiceA>("legacy").WithSlices(backendSlice);
#pragma warning restore CS0618
        builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(explicitStart, legacy.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(legacy.Resource, rebuilder.Parent);
        Assert.True(rebuilder.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task BeforeStartMembershipsAreIncludedInSelectionAndMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var lateGroupSlice = builder.AddSlice("late-group");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var early = builder.AddExecutable("early", "unused", ".");
        var other = builder.AddExecutable("other", "unused", ".");
        builder.OnBeforeStart((_, _) =>
        {
            frontend.WithSlices(lateGroupSlice);
            early.WithSlices(frontendSlice);
            other.WithSlices(lateGroupSlice);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var earlyInfo = Assert.Single(info.Resources, resource => resource.Name == "early");
        var otherInfo = Assert.Single(info.Resources, resource => resource.Name == "other");
        Assert.Multiple(
            () => Assert.Equal(["frontend", "late-group"], info.Slices),
            () => Assert.Equal(["frontend", "late-group"], frontendInfo.Slices),
            () => Assert.Equal(["frontend"], earlyInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, earlyInfo.ExclusionReason),
            () => Assert.False(early.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(["late-group"], otherInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, otherInfo.ExclusionReason),
            () => Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task LateRegistrationsKeepSelectionAndMetadataConsistent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var lateGroupSlice = builder.AddSlice("late-group");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var early = builder.AddExecutable("early", "unused", ".");
        var late = new ExecutableResource("late", "unused", ".");
        late.Annotations.Add(new SliceMembershipAnnotation(lateGroupSlice));
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            frontend.WithSlices(lateGroupSlice);
            early.WithSlices(frontendSlice);
            context.Model.Resources.Add(late);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var earlyInfo = Assert.Single(info.Resources, resource => resource.Name == "early");
        var lateInfo = Assert.Single(info.Resources, resource => resource.Name == "late");
        Assert.Multiple(
            () => Assert.Equal(["frontend", "late-group"], info.Slices),
            () => Assert.Equal(["frontend", "late-group"], frontendInfo.Slices),
            () => Assert.Equal(["frontend"], earlyInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, earlyInfo.ExclusionReason),
            () => Assert.False(early.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(["late-group"], lateInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, lateInfo.ExclusionReason),
            () => Assert.True(late.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task FinalActionCanAddMembershipToTheSelectedSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".");
        var other = builder.AddExecutable("other", "unused", ".");
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            frontend.WithSlices(frontendSlice);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var otherInfo = Assert.Single(info.Resources, resource => resource.Name == "other");
        Assert.Multiple(
            () => Assert.Equal(["frontend"], info.SelectedSlices),
            () => Assert.Equal(["frontend"], info.Slices),
            () => Assert.Equal(["frontend"], frontendInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, frontendInfo.ExclusionReason),
            () => Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, otherInfo.ExclusionReason),
            () => Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task FinalActionWaitAddsBlockerWithoutEvaluatingCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var argumentCallbacks = 0;
        var environmentCallbacks = 0;
        var finalActionRan = false;
        frontend.WithArgs(_ => Interlocked.Increment(ref argumentCallbacks))
            .WithEnvironment(_ => Interlocked.Increment(ref environmentCallbacks));
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            finalActionRan = true;
            frontend.WaitForStart(backend);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Multiple(
            () => Assert.True(finalActionRan),
            () => Assert.Same(backend.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource),
            () => Assert.Same(backend.Resource, Assert.Single(Assert.Single(frontend.Resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers).Resource),
            () => Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(0, argumentCallbacks),
            () => Assert.Equal(0, environmentCallbacks));
    }

    [Fact]
    public async Task MemberWaitsForAllBlockersIncludingInstallerCompletion()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice).WaitForStart(backend, WaitBehavior.WaitOnResourceUnavailable);
        var installer = builder.AddExecutable("installer", "unused", ".")
            .WithParentRelationship(frontend).WithExplicitStart();
        frontend.WaitForCompletion(installer);
        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var notifications = app.ResourceNotifications;
        var dependencies = notifications.WaitForDependenciesAsync(frontend.Resource, timeout.Token);
        var waiting = await notifications.WaitForResourceAsync(frontend.Resource.Name,
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Waiting, timeout.Token);
        Assert.False(dependencies.IsCompleted);
        Assert.Equal(["backend", "installer"], GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedBy));
        Assert.Equal(["not-in-slice", "explicit-start"], GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedByReason));
        Assert.Equal(
            ["frontend --wait--> backend", "frontend --wait-for-completion--> installer"],
            GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedByPath));
        var hops = Assert.Single(waiting.Snapshot.Properties, property => property.Name == KnownProperties.Resource.SliceBlockedByHops);
        Assert.Equal(
            """[ [ [ "frontend", "" ], [ "backend", "wait" ] ], [ [ "frontend", "" ], [ "installer", "wait-for-completion" ] ] ]""",
            Google.Protobuf.JsonFormatter.Default.Format(Aspire.Hosting.Dashboard.ResourceSnapshot.ConvertToValue(hops.Value)));

        await notifications.PublishUpdateAsync(installer.Resource, snapshot => snapshot with { State = KnownResourceStates.Running });
        await notifications.PublishUpdateAsync(backend.Resource, snapshot => snapshot with { State = KnownResourceStates.Running });
        var waitingForInstaller = await notifications.WaitForResourceAsync(frontend.Resource.Name,
            resourceEvent => resourceEvent.Snapshot.Properties.Any(property =>
                property.Name == KnownProperties.Resource.SliceBlockedBy &&
                property.Value is string[] blockers && blockers is ["installer"]),
            timeout.Token);
        Assert.False(dependencies.IsCompleted);
        Assert.Equal(KnownResourceStates.Waiting, waitingForInstaller.Snapshot.State?.Text);

        await notifications.PublishUpdateAsync(installer.Resource, snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 0 });
        await dependencies;

        await notifications.WaitForResourceAsync(frontend.Resource.Name, resourceEvent =>
            !resourceEvent.Snapshot.Properties.Any(property =>
                property.Name is KnownProperties.Resource.SliceBlockedBy or KnownProperties.Resource.SliceBlockedByReason
                    or KnownProperties.Resource.SliceBlockedByPath or KnownProperties.Resource.SliceBlockedByHops),
            timeout.Token);

        static string[] GetValues(CustomResourceSnapshot snapshot, string name) =>
            Assert.IsType<string[]>(Assert.Single(snapshot.Properties, property => property.Name == name).Value);
    }

    [Fact]
    public async Task SliceBlockerRefreshDoesNotInvokeUnrelatedWaiterCommandCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        var first = builder.AddExecutable("first", "unused", ".");
        var second = builder.AddExecutable("second", "unused", ".");
        var waiter = builder.AddExecutable("waiter", "unused", ".").WaitForStart(first, WaitBehavior.WaitOnResourceUnavailable);
        var unrelated = builder.AddExecutable("unrelated", "unused", ".").WaitForStart(second, WaitBehavior.WaitOnResourceUnavailable);
        builder.AddSlice("selected", waiter, unrelated);
        var throwOnUpdate = false;
        unrelated.WithCommand("test", "Test", _ => Task.FromResult(new ExecuteCommandResult { Success = true }), new CommandOptions
        {
            UpdateState = _ => Volatile.Read(ref throwOnUpdate) ? throw new InvalidOperationException("Unexpected command update.") : ResourceCommandState.Enabled
        });

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var notifications = app.ResourceNotifications;
        var unrelatedWait = notifications.WaitForDependenciesAsync(unrelated.Resource, timeout.Token);

        Volatile.Write(ref throwOnUpdate, true);
        try
        {
            var wait = notifications.WaitForDependenciesAsync(waiter.Resource, timeout.Token);
            await notifications.PublishUpdateAsync(first.Resource, s => s with { State = KnownResourceStates.Running });
            await wait;
            Assert.False(unrelatedWait.IsCompleted);
        }
        finally
        {
            Volatile.Write(ref throwOnUpdate, false);
            await notifications.PublishUpdateAsync(second.Resource, s => s with { State = KnownResourceStates.Running });
            await unrelatedWait;
        }
    }

    [Fact]
    public async Task SliceBlockersShowOnlyPendingWaitKindsOnTheSameDependency()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        const WaitBehavior wait = WaitBehavior.WaitOnResourceUnavailable;
        var setup = builder.AddExecutable("setup", "unused", ".");
        var intermediate = builder.AddExecutable("intermediate", "unused", ".")
            .WaitForStart(setup, wait).WaitForCompletion(setup);
        var root = builder.AddExecutable("root", "unused", ".").WaitForStart(intermediate, wait);
        builder.AddSlice("selected", root, intermediate);
        var throwOnUpdate = false;
        root.WithCommand("test", "Test", _ => Task.FromResult(new ExecuteCommandResult { Success = true }), new CommandOptions
        {
            UpdateState = _ => Volatile.Read(ref throwOnUpdate) ? throw new InvalidOperationException("Unexpected command update.") : ResourceCommandState.Enabled
        });

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var notifications = app.ResourceNotifications;
        var intermediateWait = notifications.WaitForDependenciesAsync(intermediate.Resource, timeout.Token);
        var rootWait = notifications.WaitForDependenciesAsync(root.Resource, timeout.Token);

        Volatile.Write(ref throwOnUpdate, true);
        try
        {
            Assert.True(notifications.TryGetCurrentState(root.Resource.Name, out var initial));
            Assert.Equal(["root --wait--> intermediate --wait/wait-for-completion--> setup"], GetPaths(initial));

            await notifications.PublishUpdateAsync(setup.Resource, s => s with { State = KnownResourceStates.Running });
            using var pathTimeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
            await Task.WhenAll(
                notifications.WaitForResourceAsync(intermediate.Resource.Name,
                    e => GetPaths(e).SequenceEqual(["intermediate --wait-for-completion--> setup"]), pathTimeout.Token),
                notifications.WaitForResourceAsync(root.Resource.Name,
                    e => GetPaths(e).SequenceEqual(["root --wait--> intermediate --wait-for-completion--> setup"]), pathTimeout.Token));
            Assert.False(intermediateWait.IsCompleted);
            Assert.False(rootWait.IsCompleted);
        }
        finally
        {
            Volatile.Write(ref throwOnUpdate, false);
            await notifications.PublishUpdateAsync(setup.Resource, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
            await notifications.PublishUpdateAsync(intermediate.Resource, s => s with { State = KnownResourceStates.Running });
        }

        await Task.WhenAll(intermediateWait, rootWait);

        static string[] GetPaths(ResourceEvent e) =>
            e.Snapshot.Properties.FirstOrDefault(p => p.Name == KnownProperties.Resource.SliceBlockedByPath)?.Value as string[] ?? [];
    }

    [Fact]
    public async Task SliceBlockersFollowTheReplicaThatIsStillWaiting()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        const WaitBehavior wait = WaitBehavior.WaitOnResourceUnavailable;
        var database = builder.AddExecutable("database", "unused", ".").WithExplicitStart();
        var service = builder.AddExecutable("service", "unused", ".").WithExplicitStart().WaitForStart(database, wait)
            .WithAnnotation(new DcpInstancesAnnotation([
                new DcpInstance("service-aaaa", "aaaa", 0),
                new DcpInstance("service-bbbb", "bbbb", 1)
            ]));
        var root = builder.AddExecutable("root", "unused", ".").WaitForStart(service, wait);
        builder.AddSlice("selected", root, service);

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var notifications = app.ResourceNotifications;
        var serviceWait = notifications.WaitForDependenciesAsync(service.Resource, timeout.Token);
        var rootWait = notifications.WaitForDependenciesAsync(root.Resource, timeout.Token);
        try
        {
            // The service was started manually. One replica is running, so only the other replica
            // still waits for the database, which is the real blocker.
            await notifications.PublishUpdateAsync(service.Resource, "service-aaaa", s => s with
            {
                State = KnownResourceStates.Running,
                PendingDependencyWaits = null,
                Properties = s.Properties.RemoveResourceProperty(KnownProperties.Resource.WaitingFor)
            });

            var state = await notifications.WaitForResourceAsync(root.Resource.Name, e =>
                e.Snapshot.State?.Text == KnownResourceStates.Waiting &&
                (e.Snapshot.Properties.FirstOrDefault(p => p.Name == KnownProperties.Resource.SliceBlockedBy)?.Value as string[] ?? [])
                    .SequenceEqual(["database"]), timeout.Token);
            Assert.Equal(["root --wait--> service --wait--> database"],
                state.Snapshot.Properties.Single(p => p.Name == KnownProperties.Resource.SliceBlockedByPath).Value as string[] ?? []);
        }
        finally
        {
            await notifications.PublishUpdateAsync(database.Resource, s => s with { State = KnownResourceStates.Running });
            await notifications.PublishUpdateAsync(service.Resource, s => s with { State = KnownResourceStates.Running });
            await Task.WhenAll(serviceWait, rootWait);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SliceBlockersFollowPendingWaitsOnIntermediateResources(bool intermediateExcluded, bool forceStarted)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        const WaitBehavior wait = WaitBehavior.WaitOnResourceUnavailable;
        var first = builder.AddExecutable("first", "unused", ".");
        var second = builder.AddExecutable("second", "unused", ".");
        var intermediate = builder.AddExecutable("intermediate", "unused", ".")
            .WaitForStart(first, wait).WaitForStart(second, wait);
        var root = builder.AddExecutable("root", "unused", ".").WaitForStart(intermediate, wait);
        var slice = builder.AddSlice("selected", root);
        if (!intermediateExcluded)
        {
            intermediate.WithSlices(slice);
        }

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var notifications = app.ResourceNotifications;

        var rootWait = notifications.WaitForDependenciesAsync(root.Resource, timeout.Token);
        if (intermediateExcluded)
        {
            await AssertBlockersAsync(root.Resource, ["intermediate"]);
            await notifications.PublishUpdateAsync(intermediate.Resource, s => s with { State = KnownResourceStates.Starting });
        }

        var intermediateWait = notifications.WaitForDependenciesAsync(intermediate.Resource, timeout.Token);
        try
        {
            await AssertBlockersAsync(intermediate.Resource, ["first", "second"]);
            await AssertBlockersAsync(root.Resource, ["first", "second"]);

            if (forceStarted)
            {
                // Force Start moves the resource out of Waiting without satisfying its dependencies.
                await notifications.PublishUpdateAsync(intermediate.Resource, s => s with { State = KnownResourceStates.Starting });
                await AssertBlockersAsync(root.Resource, []);
            }
            else
            {
                await notifications.PublishUpdateAsync(first.Resource, s => s with { State = KnownResourceStates.Running });
                await AssertBlockersAsync(root.Resource, ["second"]);
                Assert.False(rootWait.IsCompleted);
            }
        }
        finally
        {
            await notifications.PublishUpdateAsync(first.Resource, s => s with { State = KnownResourceStates.Running });
            await notifications.PublishUpdateAsync(second.Resource, s => s with { State = KnownResourceStates.Running });
            await notifications.PublishUpdateAsync(intermediate.Resource, s => s with { State = KnownResourceStates.Running });
            await Task.WhenAll(rootWait, intermediateWait);
        }

        async Task AssertBlockersAsync(IResource resource, string[] expected)
        {
            var state = await notifications.WaitForResourceAsync(resource.Name, resourceEvent =>
                resourceEvent.Snapshot.State?.Text == KnownResourceStates.Waiting &&
                (resourceEvent.Snapshot.Properties.FirstOrDefault(p => p.Name == KnownProperties.Resource.SliceBlockedBy)?.Value as string[] ?? [])
                    .SequenceEqual(expected), timeout.Token);
            Assert.Equal(KnownResourceStates.Waiting, state.Snapshot.State?.Text);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualStartResumesSelectedResourceWithoutChangingMembership(bool forceStart)
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper);
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = AddLongRunningExecutable("backend").WithSlices(backendSlice);
        var frontend = AddLongRunningExecutable("frontend")
            .WaitForStart(backend, WaitBehavior.WaitOnResourceUnavailable);
        var independent = AddLongRunningExecutable("independent");
        builder.AddSlice("frontend", frontend, independent);

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var startTask = app.StartAsync(timeout.Token);

        await app.ResourceNotifications.WaitForResourceAsync(frontend.Resource.Name, KnownResourceStates.Waiting, timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync(backend.Resource.Name, KnownResourceStates.NotStarted, timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync(independent.Resource.Name, KnownResourceStates.Running, timeout.Token);

        var startResource = forceStart ? frontend.Resource : backend.Resource;
        var result = await app.ResourceCommands.ExecuteCommandAsync(startResource, KnownResourceCommands.StartCommand, timeout.Token);
        Assert.True(result.Success, result.Message);
        await startTask;
        var running = await app.ResourceNotifications.WaitForResourceAsync(frontend.Resource.Name,
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Running, timeout.Token);
        Assert.DoesNotContain(running.Snapshot.Properties, property => property.Name == KnownProperties.Resource.SliceBlockedBy);
        Assert.True(app.ResourceNotifications.TryGetCurrentState(backend.Resource.Name, out var backendState));
        Assert.Equal(forceStart ? KnownResourceStates.NotStarted : KnownResourceStates.Running, backendState.Snapshot.State?.Text);
        var metadata = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var backendInfo = Assert.Single(metadata.Resources, info => info.Name == backend.Resource.Name);
        Assert.Equal(["backend"], backendInfo.Slices);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, backendInfo.ExclusionReason);

        IResourceBuilder<ExecutableResource> AddLongRunningExecutable(string name) =>
            OperatingSystem.IsWindows()
                ? builder.AddExecutable(name, "ping.exe", ".", "-n", "120", "127.0.0.1")
                : builder.AddExecutable(name, "/bin/sleep", ".", "120");
    }

    [Fact]
    public async Task ForceStartingIntermediateResourceReleasesSliceDependent()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper);
        builder.Configuration["Aspire:Slice"] = "selected";
        var excluded = AddExecutable("excluded");
        var intermediate = AddExecutable("intermediate").WaitForStart(excluded, WaitBehavior.WaitOnResourceUnavailable);
        var dependent = AddExecutable("dependent").WaitForStart(intermediate, WaitBehavior.WaitOnResourceUnavailable);
        builder.AddSlice("selected", intermediate, dependent);
        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var startTask = app.StartAsync(timeout.Token);

        var waiting = await app.ResourceNotifications.WaitForResourceAsync(dependent.Resource.Name,
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Waiting &&
                resourceEvent.Snapshot.Properties.Any(property =>
                    property.Name == KnownProperties.Resource.SliceBlockedByPath &&
                    property.Value is string[] paths && paths.SequenceEqual(["dependent --wait--> intermediate --wait--> excluded"])),
            timeout.Token);
        Assert.Equal(KnownResourceStates.Waiting, waiting.Snapshot.State?.Text);
        await app.ResourceNotifications.WaitForResourceAsync(intermediate.Resource.Name, KnownResourceStates.Waiting, timeout.Token);

        var result = await app.ResourceCommands.ExecuteCommandAsync(intermediate.Resource, KnownResourceCommands.StartCommand, timeout.Token);
        Assert.True(result.Success, result.Message);
        await app.ResourceNotifications.WaitForResourceAsync(intermediate.Resource.Name, KnownResourceStates.Running, timeout.Token);
        Assert.Same(intermediate.Resource, Assert.Single(dependent.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        await app.ResourceNotifications.WaitForResourceAsync(dependent.Resource.Name, KnownResourceStates.Running, timeout.Token);
        await startTask;
        Assert.True(app.ResourceNotifications.TryGetCurrentState(excluded.Resource.Name, out var state));
        Assert.Equal(KnownResourceStates.NotStarted, state.Snapshot.State?.Text);

        IResourceBuilder<ExecutableResource> AddExecutable(string name) =>
            OperatingSystem.IsWindows()
                ? builder.AddExecutable(name, "ping.exe", ".", "-n", "120", "127.0.0.1")
                : builder.AddExecutable(name, "/bin/sleep", ".", "120");
    }

    [Fact]
    public async Task ConsumerRestartOnlyWaitsForTheCompletedSetupJob()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper);
        builder.Configuration["Aspire:Slice"] = "selected";
        var database = builder.AddExecutable("database", "unused", ".");
        var setup = builder.AddExecutable("setup", "unused", ".").WaitForStart(database);
        var consumer = builder.AddExecutable("consumer", "unused", ".").WaitForCompletion(setup);
        builder.AddSlice("selected", setup, consumer);
        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var notifications = app.ResourceNotifications;

        await notifications.PublishUpdateAsync(setup.Resource, s => s with { State = KnownResourceStates.Exited, ExitCode = 0 });
        await notifications.PublishUpdateAsync(database.Resource, s => s with { State = KnownResourceStates.NotStarted });
        await notifications.PublishUpdateAsync(consumer.Resource, s => s with { State = KnownResourceStates.Starting });

        // The restart uses the same dependency evaluation as startup.
        Assert.Same(setup.Resource, Assert.Single(consumer.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        await notifications.WaitForDependenciesAsync(consumer.Resource, timeout.Token);
    }

    [Fact]
    public async Task ExplicitSelectionStartsItsUnionInsteadOfTheConfiguredSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.Configuration[KnownConfigNames.SliceSelection] = "frontend";
        var catalog = builder.AddExecutable("catalog", "unused", ".");
        var checkout = builder.AddExecutable("checkout", "unused", ".");
        var frontend = builder.AddExecutable("frontend", "unused", ".");
        builder.AddSlice("catalog", catalog);
        builder.AddSlice("checkout", checkout);
        builder.AddSlice("frontend", frontend);
        checkout.WithReferenceRelationship(frontend);
        await using var app = builder.Build();
        await ExecuteWithSliceEnvironmentAsync(app, "\u00a0catalog\u00a0, CHECKOUT catalog");

        var metadata = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Equal(["catalog", "CHECKOUT"], metadata.SelectedSlices);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, Assert.Single(metadata.Resources, resource => resource.Name == "frontend").ExclusionReason);
        Assert.False(catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(checkout.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(checkout.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(checkout.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalActionExplicitStartIsPreservedForPreviouslyExcludedResource(bool becomesSelected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var explicitStart = new ExplicitStartupAnnotation();
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            backend.WithAnnotation(explicitStart);
            if (becomesSelected)
            {
                backend.WithSlices(frontendSlice);
            }
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var backendInfo = Assert.Single(info.Resources, resource => resource.Name == "backend");
        Assert.Multiple(
            () => Assert.Equal(becomesSelected ? new[] { "backend", "frontend" } : ["backend"], backendInfo.Slices),
            () => Assert.Equal(!becomesSelected ? SliceExclusionReason.NotInSelectedSlice : SliceExclusionReason.None, backendInfo.ExclusionReason),
            () => Assert.True(backendInfo.ExplicitStart),
            () => Assert.Contains(explicitStart, backend.Resource.Annotations));
    }

    [Fact]
    public async Task RepeatedBeforeStartRefreshesSelectionAndPreservesUserExplicitStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var promoted = builder.AddExecutable("promoted", "unused", ".").WithSlices(backendSlice);
        var manual = builder.AddExecutable("manual", "unused", ".").WithSlices(backendSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var explicitStart = new ExplicitStartupAnnotation();
        promoted.WithSlices(frontendSlice);
        manual.WithSlices(frontendSlice).WithAnnotation(explicitStart);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var promotedInfo = Assert.Single(information.Resources, resource => resource.Name == "promoted");
        var manualInfo = Assert.Single(information.Resources, resource => resource.Name == "manual");
        Assert.Multiple(
            () => Assert.False(promoted.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.None, promotedInfo.ExclusionReason),
            () => Assert.False(promotedInfo.ExplicitStart),
            () => Assert.Same(explicitStart, Assert.Single(manual.Resource.Annotations.OfType<ExplicitStartupAnnotation>())),
            () => Assert.Equal(SliceExclusionReason.None, manualInfo.ExclusionReason),
            () => Assert.True(manualInfo.ExplicitStart));
    }

    [Fact]
    public async Task FailedRepeatedBeforeStartPreservesSelectionAndMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var metadata = app.Services.GetRequiredService<SliceMetadataService>();
        var originalInformation = metadata.GetInformation();
        var originalAnnotation = Assert.Single(backend.Resource.Annotations.OfType<ExplicitStartupAnnotation>());
        builder.Configuration["Aspire:Slice"] = "undefined";

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("undefined", exception.Message);
        Assert.Same(originalInformation, metadata.GetInformation());
        Assert.Same(originalAnnotation, Assert.Single(backend.Resource.Annotations.OfType<ExplicitStartupAnnotation>()));
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ClearingSelectionRemovesOnlySyntheticExplicitStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var automatic = builder.AddExecutable("automatic", "unused", ".").WithSlices(backendSlice);
        var manual = builder.AddExecutable("manual", "unused", ".").WithSlices(backendSlice);
        var explicitStart = new ExplicitStartupAnnotation();
        manual.WithAnnotation(explicitStart);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        builder.Configuration["Aspire:Slice"] = null;
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var automaticInfo = Assert.Single(information.Resources, resource => resource.Name == "automatic");
        var manualInfo = Assert.Single(information.Resources, resource => resource.Name == "manual");
        Assert.Multiple(
            () => Assert.Empty(information.SelectedSlices),
            () => Assert.False(automatic.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.None, automaticInfo.ExclusionReason),
            () => Assert.False(automaticInfo.ExplicitStart),
            () => Assert.Same(explicitStart, Assert.Single(manual.Resource.Annotations.OfType<ExplicitStartupAnnotation>())),
            () => Assert.True(manualInfo.ExplicitStart));
    }

    [Fact]
    public async Task InvalidSelectionListsEmptyDeclaredSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddSlice("local");
        builder.Configuration["Aspire:Slice"] = "missing";
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slice 'missing' is invalid. Select one of: local.", exception.Message);
    }

    [Fact]
    public async Task InvalidSelectionListsEveryUnknownSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddSlice("local");
        builder.Configuration["Aspire:Slice"] = "missing local other";
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slices 'missing', 'other' are invalid. Select one of: local.", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectionWithoutDefinitionsOrMembershipsFailsBeforeStarting(bool commandLine)
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            commandLine ? ["--Aspire:Slice=catalog"] : []);
        if (!commandLine)
        {
            builder.Configuration["Aspire:Slice"] = "catalog";
        }
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slice 'catalog' is invalid. No slices have been defined.", exception.Message);
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NoSelectionWithoutDefinitionsPreservesFullRun(string? selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Empty(information.SelectedSlices);
        Assert.Empty(information.Slices);
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("{\"name\": \"catalog\"}", null, false)]
    [InlineData("{\"name\": \"catalog\"}", null, true)]
    [InlineData("[[\"catalog\"]]", null, false)]
    [InlineData("{\"name\": \"catalog\"}", "catalog", true)]
    [InlineData("[\"catalog\", \"basket\"]", null, false)]
    [InlineData("[\"catalog\", \"basket\"]", null, true)]
    [InlineData("[\"catalog\", \"basket\"]", "", false)]
    [InlineData("[\"catalog\", \"basket\"]", "catalog", true)]
    public async Task NonStringSelectionsFailBeforeStarting(string selection, string? scalarValue, bool useMembershipApi)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        builder.AddSlice("basket");
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"Aspire": {"Slice": {{{selection}}}}}"""));
        builder.Configuration.AddJsonStream(json);
        if (scalarValue is not null)
        {
            // A higher-precedence scalar override cannot remove array entries from a lower provider.
            builder.Configuration["Aspire:Slice"] = scalarValue;
        }
        var resource = builder.AddExecutable("catalog", "unused", ".");
        if (useMembershipApi)
        {
            resource.WithSlices(catalogSlice);
        }
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            "Configuration key 'Aspire:Slice' must be a single string of slice names separated by spaces or commas, for example \"catalog basket\". " +
            "Arrays and nested values, such as 'Aspire:Slice:0' or the environment variable 'Aspire__Slice__0', are not supported.",
            exception.Message);
        Assert.Single(app.Services.GetServices<SliceService>());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(" \t\u00a0")]
    [InlineData(", \u00a0, ")]
    public async Task ExplicitSelectionWithoutNamesFailsInsteadOfUsingTheDefault(string selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddSlice("catalog", builder.AddExecutable("catalog", "unused", "."));
        builder.Configuration["Aspire:Slice"] = "catalog";
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => ExecuteWithSliceEnvironmentAsync(app, selection));

        Assert.Equal("Environment variable 'ASPIRE_SLICE_SELECTION' must contain at least one slice name, for example \"catalog basket\".", exception.Message);
    }

    private static async Task ExecuteWithSliceEnvironmentAsync(DistributedApplication app, string selection)
    {
        var original = Environment.GetEnvironmentVariable(KnownConfigNames.SliceSelection);
        Environment.SetEnvironmentVariable(KnownConfigNames.SliceSelection, selection);
        try
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KnownConfigNames.SliceSelection, original);
        }
    }
    [Theory]
    [InlineData("\"catalog,basket\"")]
    [InlineData("\" catalog \\t basket \"")]
    [InlineData("\"catalog BASKET Catalog\"")]
    public async Task ListSelectionsStartTheUnionOfSlices(string selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"Aspire": {"Slice": {{{selection}}}}}"""));
        builder.Configuration.AddJsonStream(json);
        var catalog = builder.AddExecutable("catalog", "unused", ".");
        var basket = builder.AddExecutable("basket", "unused", ".");
        var frontend = builder.AddExecutable("frontend", "unused", ".");
        builder.AddSlice("catalog", catalog);
        builder.AddSlice("basket", basket);
        builder.AddSlice("frontend", frontend);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var metadata = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Equal(["catalog", "basket"], metadata.SelectedSlices.Select(name => name.ToLowerInvariant()));
        Assert.False(catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(basket.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("frontend", new[] { "frontend" })]
    [InlineData("", new string[0])]
    [InlineData(" ", new string[0])]
    public async Task ScalarOverrideReplacesOrClearsConfiguredSelection(string overrideValue, string[] expected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"Aspire": {"Slice": "catalog basket"}}"""));
        builder.Configuration.AddJsonStream(json);
        builder.Configuration["Aspire:Slice"] = overrideValue;
        var catalog = builder.AddExecutable("catalog", "unused", ".");
        builder.AddSlice("catalog", catalog);
        builder.AddSlice("basket", builder.AddExecutable("basket", "unused", "."));
        builder.AddSlice("frontend", builder.AddExecutable("frontend", "unused", "."));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expected, app.Services.GetRequiredService<SliceMetadataService>().GetInformation().SelectedSlices);
        Assert.Equal(expected.Length > 0, catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishingIgnoresNonScalarSelection(bool useMembershipApi)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice:0"] = "catalog";
        var resource = builder.AddExecutable("catalog", "unused", ".");
        if (useMembershipApi)
        {
            resource.WithSlices(catalogSlice);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Null(app.Services.GetRequiredService<SliceMetadataService>().GetInformationOrDefault());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("\"local\"")]
    [InlineData("[null]")]
    [InlineData("[[\"local\"]]")]
    [InlineData("{\"name\":\"local\"}")]
    public async Task LegacyConfigurationDefinitionsAreIgnored(string definitions)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"Aspire": {"Slices": {{{definitions}}}}}"""));
        builder.Configuration.AddJsonStream(json);
        builder.Configuration["Aspire:Slice"] = "local";
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Slice 'local' is invalid. No slices have been defined.", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishingIgnoresConfigurationOnlySlices(bool defineGroups)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        if (defineGroups)
        {
            builder.AddSlice("local");
        }
        builder.Configuration["Aspire:Slice"] = "missing";
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Null(app.Services.GetRequiredService<SliceMetadataService>().GetInformationOrDefault());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingReferencedResourcesDoNotBlockOrEvaluateCallbacks(bool expression)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var dependency = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices(backendSlice);
        var endpoint = dependency.GetEndpoint("http");
        object argument = expression ? ReferenceExpression.Create($"--server={endpoint}") : endpoint;
        var frontend = builder.AddExecutable("frontend", "unused", ".", new object[] { argument }).WithSlices(frontendSlice);
        var callbacks = 0;
        frontend.WithArgs(context => { Interlocked.Increment(ref callbacks); });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CallbackOnlyReferencesCanBeDeclaredWithoutEvaluatingCallbacks(bool argumentCallback, bool declareRelationship)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var callbacks = 0;
        if (argumentCallback)
        {
            frontend.WithArgs(context =>
            {
                Interlocked.Increment(ref callbacks);
                context.Args.Add(backend.GetEndpoint("http"));
            });
        }
        else
        {
            frontend.WithEnvironment(context =>
            {
                Interlocked.Increment(ref callbacks);
                context.EnvironmentVariables["BACKEND"] = backend.GetEndpoint("http");
            });
        }
        if (declareRelationship)
        {
            frontend.WithReferenceRelationship(backend);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedReferencesDoNotAddReadinessWaits(bool expression)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices(frontendSlice);
        var endpoint = backend.GetEndpoint("http");
        object argument = expression ? ReferenceExpression.Create($"--server={endpoint}") : endpoint;
        var frontend = builder.AddExecutable("frontend", "unused", ".", new object[] { argument }).WithSlices(frontendSlice);
        var callbacks = 0;
        frontend.WithArgs(context => Interlocked.Increment(ref callbacks));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var relationship = Assert.Single(frontend.Resource.Annotations.OfType<ResourceRelationshipAnnotation>());
        Assert.Same(backend.Resource, relationship.Resource);
        Assert.Equal(KnownRelationshipTypes.Reference, relationship.Type);
        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task ReferenceToExcludedResourceDoesNotBlockStartup()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var logs = new TestSink();
        builder.Services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(logs)));
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithHttpEndpoint().WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(backend.GetEndpoint("http"));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Contains(
            frontend.Resource.Annotations.OfType<ResourceRelationshipAnnotation>(),
            annotation => ReferenceEquals(annotation.Resource, backend.Resource) &&
                annotation.Type == KnownRelationshipTypes.Reference);
        var notifications = app.ResourceNotifications;
        await notifications.PublishUpdateAsync(frontend.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        await notifications.WaitForDependenciesAsync(frontend.Resource, TestContext.Current.CancellationToken);
        Assert.True(notifications.TryGetCurrentState(frontend.Resource.Name, out var state));
        Assert.Equal(KnownResourceStates.Starting, state.Snapshot.State?.Text);
        var warning = Assert.Single(logs.Writes, entry => entry.LoggerName == typeof(SliceService).FullName && entry.LogLevel == LogLevel.Warning);
        Assert.Equal("Resource 'frontend' references 'backend', but 'backend' isn't in a selected slice. Add it to the slice or start it with 'aspire resource backend start'.",
            warning.Message);
    }

    [Fact]
    public async Task SelectedResourceWaitsForExplicitlyStartedDependencyEvenWhenBothAreMembers()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithSlices(frontendSlice).WithExplicitStart();
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice).WaitForStart(backend);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var blocker = Assert.Single(Assert.Single(frontend.Resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers);
        Assert.Same(backend.Resource, blocker.Resource);
        Assert.False(blocker.Excluded);
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(WaitType.WaitUntilHealthy)]
    [InlineData(WaitType.WaitUntilStarted)]
    [InlineData(WaitType.WaitForCompletion)]
    public async Task SelectedResourcePreservesAuthoredWaitForExcludedDependency(WaitType waitType)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        switch (waitType)
        {
            case WaitType.WaitUntilHealthy:
                frontend.WaitFor(backend, WaitBehavior.StopOnResourceUnavailable);
                break;
            case WaitType.WaitUntilStarted:
                frontend.WaitForStart(backend);
                break;
            case WaitType.WaitForCompletion:
                frontend.WaitForCompletion(backend, exitCode: 42);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(waitType));
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var wait = Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Same(backend.Resource, wait.Resource);
        Assert.Equal(waitType, wait.WaitType);
    }

    [Fact]
    public async Task ConnectionStringReferencesDoNotBlockTransitively()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddContainer("database", "image").WithSlices(backendSlice)
            .WithEndpoint(name: "tcp", scheme: "tcp", targetPort: 1234);
        var connection = builder.AddConnectionString("connection", ReferenceExpression.Create($"{database.GetEndpoint("tcp")}"));
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice).WithReference(connection, optional: true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("catalog")]
    [InlineData("CATALOG")]
    [InlineData("basket")]
    public async Task SelectionStartsOnlyDirectMembersAndPreservesFullRuns(string? selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = selection;
        var catalog = builder.AddContainer("catalog", "image").WithSlices(catalogSlice);
        var basket = builder.AddExecutable("basket", "unused", ".").WithSlices(basketSlice);
        var shared = builder.AddExecutable("shared", "unused", ".").WithSlices(basketSlice, catalogSlice);
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(selection == "basket", catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection is "catalog" or "CATALOG", basket.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(shared.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(!string.IsNullOrEmpty(selection), ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task SelectionDoesNotModifyOptedOutResources()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddExecutable("catalog", "unused", ".").WithSlices(catalogSlice);
        var automatic = builder.AddExecutable("automatic", "unused", ".")
            .ExcludeFromSlices();
        var manual = builder.AddExecutable("manual", "unused", ".").WithExplicitStart()
            .ExcludeFromSlices();
        var differentGroup = builder.AddExecutable("different-group", "unused", ".").WithSlices(basketSlice)
            .ExcludeFromSlices();
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        await using var app = builder.Build();
        var originalAnnotations = new[] { automatic.Resource, manual.Resource, differentGroup.Resource }
            .ToDictionary(resource => resource, resource => resource.Annotations.ToArray());

        app.Services.GetRequiredService<SliceService>()
            .Configure(app.Services.GetRequiredService<DistributedApplicationModel>());

        foreach (var (resource, annotations) in originalAnnotations)
        {
            Assert.Equal(annotations, resource.Annotations);
        }
        Assert.True(ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task AddSliceAndWithSlicesAreAdditive()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("worker", "unused", ".");
        var firstSlice = builder.AddSlice("first", resource);
        var secondSlice = builder.AddSlice("second");
        builder.Configuration["Aspire:Slice"] = "second";
        resource.WithSlices(firstSlice, secondSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["first", "second"], resource.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice.Name));
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task GroupNamesUseOrdinalIgnoreCaseUnderTurkishCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            using var builder = TestDistributedApplicationBuilder.Create();
            builder.Configuration["Aspire:Slice"] = "FILE";
            var fileSlice = builder.AddSlice("file");
            var otherSlice = builder.AddSlice("fıle");
            var selected = builder.AddExecutable("selected", "unused", ".").WithSlices(fileSlice);
            var other = builder.AddExecutable("other", "unused", ".").WithSlices(otherSlice);
            await using var app = builder.Build();

            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

            Assert.False(selected.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
            Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
            Assert.Equal(["file"], selected.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice.Name));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task SelectionWaitsForTheFirstExcludedDependencyOnAPath()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddContainer("database", "image").WithSlices(backendSlice);
        var child = builder.AddConnectionString("connection", ReferenceExpression.Create($"{database.GetEndpoint("tcp")}"));
        database.WithEndpoint(name: "tcp", scheme: "tcp", targetPort: 1234);
        var migration = builder.AddExecutable("migration", "unused", ".")
            .WithSlices(backendSlice).WaitFor(database);
        var api = builder.AddExecutable("api", "unused", ".")
            .WithSlices(backendSlice).WaitForCompletion(migration).WithReference(child);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice).WaitForStart(api);
        var unrelated = builder.AddContainer("unrelated", "image").WithSlices(backendSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        foreach (var resource in new IResource[] { database.Resource, child.Resource, migration.Resource, api.Resource, unrelated.Resource })
        {
            Assert.True(resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        }
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(api.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.Same(api.Resource, Assert.Single(Assert.Single(frontend.Resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers).Resource);
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("basket")]
    public async Task DisplayChildrenInheritMembershipButReferencesDoNot(string parentGroup)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        var parent = builder.AddContainer("cache", "image").WithSlices(parentGroup == "catalog" ? catalogSlice : basketSlice);
        var child = builder.AddExecutable("admin", "unused", ".").WithParentRelationship(parent);
        var grandchild = builder.AddExecutable("nested-admin", "unused", ".").WithParentRelationship(child);
        var overrideChild = builder.AddExecutable("other-admin", "unused", ".")
            .WithParentRelationship(parent).WithSlices(catalogSlice);
        var reference = builder.AddExecutable("reference", "unused", ".").WithReferenceRelationship(parent);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(parentGroup != "catalog", child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(parentGroup != "catalog", grandchild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(reference.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(overrideChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(parentGroup != "catalog", parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ExplicitStartIsPreservedAndDoesNotSelectItsDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var basketSlice = builder.AddSlice("basket");
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "catalog";
        var dependency = builder.AddContainer("cache", "image").WithSlices(basketSlice);
        var explicitResource = builder.AddExecutable("explicit", "unused", ".")
            .WithSlices(catalogSlice).WithExplicitStart().WaitFor(dependency);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(explicitResource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task AddSliceCanDeclareAnEmptySlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "BASKET";
        builder.AddSlice("basket");
        var resource = builder.AddExecutable("catalog", "unused", ".").WithSlices(catalogSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("catalog,missing")]
    [InlineData("catalog;basket")]
    public async Task InvalidSelectionsFailBeforeStarting(string selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = selection;
        builder.AddSlice("basket");
        var resource = builder.AddExecutable("catalog", "unused", ".").WithSlices(catalogSlice);
        await using var app = builder.Build();

        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ConfigurationDoesNotDeclareSlices()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddExecutable("basket", "unused", ".").WithSlices(basketSlice);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Slice 'catalog' is invalid. Select one of: basket.", exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" catalog")]
    [InlineData("catalog ")]
    [InlineData("catalog,basket")]
    [InlineData("catalog;basket")]
    [InlineData("catalog basket")]
    [InlineData("catalog\tbasket")]
    public void AddSliceRejectsInvalidNames(string? name)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var exception = Assert.ThrowsAny<ArgumentException>(() => builder.AddSlice(name!));

        Assert.Equal("name", exception.ParamName);
        Assert.Equal(name is null ? typeof(ArgumentNullException) : typeof(ArgumentException), exception.GetType());
        Assert.Empty(builder.Resources.OfType<SliceDefinitionResource>());
    }

    [Fact]
    public void AddSliceRejectsDuplicateNamesIgnoringCase()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var slice = builder.AddSlice("catalog");

        var exception = Assert.Throws<DistributedApplicationException>(() => builder.AddSlice("CATALOG"));

        Assert.Equal("A slice named 'CATALOG' has already been declared.", exception.Message);
        Assert.Same(slice, Assert.Single(builder.Resources.OfType<SliceDefinitionResource>()).Definition);
    }

    [Fact]
    public void WithSlicesRejectsForeignHandlesWithoutAssigningMembership()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var otherBuilder = TestDistributedApplicationBuilder.Create();
        var slice = builder.AddSlice("catalog");
        var foreignSlice = otherBuilder.AddSlice("catalog");
        var worker = builder.AddExecutable("worker", "unused", ".");

        Assert.Throws<ArgumentException>("slices", () => worker.WithSlices(slice, foreignSlice));
        Assert.Empty(worker.Resource.Annotations.OfType<SliceMembershipAnnotation>());
    }

    [Fact]
    public async Task PublishingIgnoresSliceSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "invalid";
        var resource = builder.AddContainer("catalog", "image").WithSlices(catalogSlice);
        await using var app = builder.Build();

        app.Services.GetRequiredService<SliceService>().Configure(app.Services.GetRequiredService<DistributedApplicationModel>());

        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferenceCycleDoesNotWaitForExcludedMember()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        var first = builder.AddExecutable("first", "unused", ".").WithSlices(selectedSlice);
        var second = builder.AddExecutable("second", "unused", ".");
        first.WithReferenceRelationship(second);
        second.WithReferenceRelationship(first);

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(first.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(first.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.False(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferenceCycleWithSelectedMembersSucceeds()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        var first = builder.AddExecutable("first", "unused", ".").WithSlices(selectedSlice);
        var second = builder.AddExecutable("second", "unused", ".").WithSlices(selectedSlice);
        first.WithReferenceRelationship(second);
        second.WithReferenceRelationship(first);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("NotStarted")]
    [InlineData("Exited")]
    [InlineData("Running")]
    public async Task StartingExcludedResourceDoesNotStartDependenciesOrPrepareSnapshots(string dependencyState)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddSlice("catalog");
        var started = new ConcurrentQueue<string>();
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices(basketSlice);
        var resource = builder.AddExecutable("worker", "unused", ".").WithSlices(basketSlice).WaitFor(dependency);
        foreach (var member in new[] { dependency, resource })
        {
            member.WithCommand(KnownResourceCommands.StartCommand, "Start", _ =>
            {
                started.Enqueue(member.Resource.Name);
                return Task.FromResult(CommandResults.Success());
            });
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        await app.ResourceNotifications.PublishUpdateAsync(dependency.Resource, snapshot => snapshot with { State = dependencyState });
        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, snapshot => snapshot with { State = KnownResourceStates.NotStarted });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(dependency.Resource.Name, out var dependencyBefore));
        Assert.True(app.ResourceNotifications.TryGetCurrentState(resource.Resource.Name, out var resourceBefore));

        var result = await app.ResourceCommands.ExecuteCommandAsync(resource.Resource, KnownResourceCommands.StartCommand, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["worker"], started);
        Assert.True(app.ResourceNotifications.TryGetCurrentState(dependency.Resource.Name, out var dependencyAfter));
        Assert.True(app.ResourceNotifications.TryGetCurrentState(resource.Resource.Name, out var resourceAfter));
        Assert.Same(dependencyBefore.Snapshot, dependencyAfter.Snapshot);
        Assert.Same(resourceBefore.Snapshot, resourceAfter.Snapshot);
    }
}

// Slice selection reads the process environment, which is shared by all AppHosts in the test process.
[CollectionDefinition(nameof(SliceEnvironmentCollection), DisableParallelization = true)]
public class SliceEnvironmentCollection;
