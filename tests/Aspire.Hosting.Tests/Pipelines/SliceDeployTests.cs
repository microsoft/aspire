// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.
#pragma warning disable ASPIREPIPELINES003 // Tests deploy image tagging.

using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Pipelines;

[Trait("Partition", "4")]
public class SliceDeployTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(null)]
    [InlineData("catalog")]
    public async Task DeploymentRequiresAnExplicitPipelineSelection(string? runDefault)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputHelper, step: "inspect");
        builder.Services.AddSingleton<IPipelineActivityReporter>(new TestPipelineActivityReporter(outputHelper));
        builder.Configuration["Aspire:Slice"] = runDefault;
        using var settings = new MemoryStream("""{"Pipeline":{"Slice":"catalog","AllowDependencyChanges":true}}"""u8.ToArray());
        builder.Configuration.AddJsonStream(settings);
        builder.AddSlice("catalog");
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep("inspect", context =>
        {
            Assert.Null(context.PipelineContext.SliceSelection);
            return Task.CompletedTask;
        });

        await pipeline.ExecuteAsync(CreateContext(app));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AmbientConfigurationDoesNotSelectOrAuthorizeASlice(bool explicitSelection, bool useAppSettings)
    {
        using var builder = explicitSelection
            ? CreateScopedBuilder()
            : TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputHelper, step: "inspect");
        if (!explicitSelection)
        {
            builder.Services.AddSingleton<IPipelineActivityReporter>(new TestPipelineActivityReporter(outputHelper));
        }
        if (useAppSettings)
        {
            using var settings = new MemoryStream("""{"Pipeline":{"Slice":"unexpected","AllowDependencyChanges":true}}"""u8.ToArray());
            builder.Configuration.AddJsonStream(settings);
        }
        else
        {
            var prefix = $"AspireTest_{Guid.NewGuid():N}_";
            Environment.SetEnvironmentVariable($"{prefix}Pipeline__Slice", "unexpected");
            Environment.SetEnvironmentVariable($"{prefix}Pipeline__AllowDependencyChanges", "true");
            try
            {
                builder.Configuration.AddEnvironmentVariables(prefix);
            }
            finally
            {
                Environment.SetEnvironmentVariable($"{prefix}Pipeline__Slice", null);
                Environment.SetEnvironmentVariable($"{prefix}Pipeline__AllowDependencyChanges", null);
            }
        }

        var resource = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        var executed = false;
        pipeline.AddStep(new PipelineStep
        {
            Name = "inspect",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = resource,
            Action = context =>
            {
                executed = true;
                var selection = context.PipelineContext.SliceSelection;
                if (explicitSelection)
                {
                    Assert.NotNull(selection);
                    Assert.Equal(["catalog"], selection.Slices);
                    Assert.False(selection.AllowDependencyChanges);
                }
                else
                {
                    Assert.Null(selection);
                }
                return Task.CompletedTask;
            }
        });

        await pipeline.ExecuteAsync(CreateContext(app));

        Assert.True(executed);
    }

    [Fact]
    public async Task ScopedStepWithoutExplicitSelectorDoesNotFallBackToFullDeploy()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper, "--operation", "publish", "--step", "deploy-slice");
        builder.Configuration["Pipeline:Slice"] = "catalog";
        using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            new DistributedApplicationPipeline().ExecuteAsync(CreateContext(app)));

        Assert.Equal("A scoped deployment requires --slice.", exception.Message);
    }

    [Fact]
    public void UnknownSliceUsesTheRunDiagnostic()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddSlice("catalog");
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var exception = Assert.Throws<DistributedApplicationException>(() =>
            DistributedApplicationPipeline.ResolveSliceSelection(model, SliceDeploymentInvocation.Parse(["--slice", "unknown"])));

        Assert.Equal("Slice 'unknown' is invalid. Select one of: catalog.", exception.Message);
    }

    [Fact]
    public void SelectionIncludesTheDeploymentTargetEvenWhenItIsAbsentFromTheModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var slice = builder.AddSlice("catalog");
        var selected = builder.AddContainer("selected", "image").WithSlices(slice);
        builder.AddContainer("unselected", "image");
        var target = new ContainerResource("target");
        selected.Resource.Annotations.Add(new DeploymentTargetAnnotation(target));
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var selection = DistributedApplicationPipeline.ResolveSliceSelection(model, SliceDeploymentInvocation.Parse(["--slice", "catalog", "--allow-dependency-changes", "true"]));

        Assert.NotNull(selection);
        Assert.Equal(["catalog"], selection.Slices);
        Assert.True(selection.AllowDependencyChanges);
        Assert.True(selection.Resources.SetEquals([selected.Resource, target]));
    }

    [Fact]
    public void SelectionOfSeveralSlicesIsTheUnionOfTheirMembersWithDeclaredNames()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalog = builder.AddSlice("Catalog");
        var orders = builder.AddSlice("orders");
        var first = builder.AddContainer("first", "image").WithSlices(catalog);
        var second = builder.AddContainer("second", "image").WithSlices(orders);
        builder.AddContainer("unselected", "image");
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var selection = DistributedApplicationPipeline.ResolveSliceSelection(model, SliceDeploymentInvocation.Parse(["--slice", "catalog,ORDERS"]));

        Assert.NotNull(selection);
        Assert.Equal(["Catalog", "orders"], selection.Slices);
        Assert.Equal("slices 'Catalog', 'orders'", DistributedApplicationPipeline.FormatSlices(selection));
        Assert.True(selection.Resources.SetEquals([first.Resource, second.Resource]));
    }

    [Fact]
    public async Task ListStepsPreviewsTheScopedPlanAndMarksOutOfSliceSteps()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper,
            "--operation", "publish", "--step", "deploy-slice", "--slice", "catalog,orders");
        var catalog = builder.AddSlice("catalog");
        var orders = builder.AddSlice("orders");
        var first = builder.AddContainer("first", "image").WithSlices(catalog).Resource;
        var second = builder.AddContainer("second", "image").WithSlices(orders).Resource;
        var shared = builder.AddResource(new TestInfrastructureResource("shared")).Resource;
        var other = builder.AddContainer("other", "image").Resource;
        builder.Pipeline.AddStep(new PipelineStep { Name = "shared-step", RequiredBySteps = [WellKnownPipelineSteps.Deploy], Resource = shared, Action = _ => Task.CompletedTask });
        builder.Pipeline.AddStep(new PipelineStep { Name = "first-step", RequiredBySteps = [WellKnownPipelineSteps.Deploy], Resource = first, DependsOnSteps = ["shared-step"], Action = _ => Task.CompletedTask });
        builder.Pipeline.AddStep(new PipelineStep { Name = "second-step", RequiredBySteps = [WellKnownPipelineSteps.Deploy], Resource = second, Action = _ => Task.CompletedTask });
        builder.Pipeline.AddStep(new PipelineStep { Name = "other-step", RequiredBySteps = [WellKnownPipelineSteps.Deploy], Resource = other, Action = _ => Task.CompletedTask });
        first.Annotations.Add(new PipelineStepAnnotation(context => context.PipelineContext.SliceSelection is null
            ? []
            : [new PipelineStep { Name = "first-scoped-step", RequiredBySteps = [WellKnownPipelineSteps.Deploy], Resource = first, Action = _ => Task.CompletedTask }]));
        using var app = builder.Build();
        var target = app.Services.GetRequiredService<AppHostRpcTarget>();

        var response = await target.GetPipelineStepsAsync(new GetPipelineStepsRequest { Step = "deploy" }, TestContext.Current.CancellationToken);

        Assert.Equal(
            [("first-scoped-step", PipelineStepInfo.SliceScopeSelected), ("first-step", PipelineStepInfo.SliceScopeSelected), ("second-step", PipelineStepInfo.SliceScopeSelected), ("shared-step", PipelineStepInfo.SliceScopeDependency)],
            response.Steps.Select(step => (step.Name, step.SliceScope)).OrderBy(step => step.Name));
    }

    [Fact]
    public async Task ListStepsWithoutASliceDoesNotReportSliceScope()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper, "--operation", "publish", "--step", "deploy");
        builder.AddSlice("catalog");
        builder.Pipeline.AddStep("custom-step", _ => Task.CompletedTask);
        using var app = builder.Build();
        var target = app.Services.GetRequiredService<AppHostRpcTarget>();

        var response = await target.GetPipelineStepsAsync(new GetPipelineStepsRequest(), TestContext.Current.CancellationToken);

        Assert.All(response.Steps, step => Assert.Null(step.SliceScope));
    }

    [Fact]
    public async Task ListStepsWithASliceThatHasNoDeployableResourcesFails()
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper,
            "--operation", "publish", "--step", "deploy-slice", "--slice", "catalog,orders");
        builder.AddSlice("catalog");
        builder.AddSlice("orders");
        using var app = builder.Build();
        var target = app.Services.GetRequiredService<AppHostRpcTarget>();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            target.GetPipelineStepsAsync(new GetPipelineStepsRequest(), TestContext.Current.CancellationToken));

        Assert.Equal("Slices 'catalog', 'orders' have no deployable resources.", exception.Message);
    }

    [Fact]
    public async Task ScopedDeployExecutesOnlyMemberStepsAndTheirTransitiveDependencies()
    {
        using var builder = CreateScopedBuilder();
        var slice = builder.AddSlice("catalog");
        var selected = builder.AddContainer("selected", "image").WithSlices(slice).Resource;
        var other = builder.AddContainer("other", "image").Resource;
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep("first", _ => Task.CompletedTask);
        pipeline.AddStep("second", _ => Task.CompletedTask, dependsOn: "first");
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = selected,
            DependsOnSteps = ["second"],
            Action = context =>
            {
                Assert.NotNull(context.PipelineContext.SliceSelection);
                Assert.Equal(["first", "second", "selected-step"], context.PipelineContext.SelectedSteps.Select(step => step.Name));
                return Task.CompletedTask;
            }
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "other-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = other,
            Action = _ => throw new InvalidOperationException("An unselected step executed.")
        });

        await pipeline.ExecuteAsync(CreateContext(app));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeployInitializesParametersForTheExecutionScope(bool scoped)
    {
        using var builder = scoped
            ? CreateScopedBuilder()
            : TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputHelper, step: "selected-step");
        if (!scoped)
        {
            builder.Services.AddSingleton<IPipelineActivityReporter>(new TestPipelineActivityReporter(outputHelper));
            builder.Configuration["Parameters:unrelated-secret"] = "configured";
        }

        var slice = builder.AddSlice("catalog");
        var direct = builder.AddParameter("direct", () => "direct-value");
        var transitive = builder.AddParameter("transitive", () => "transitive-value");
        var explicitMember = builder.AddParameter("explicit-member", () => "explicit-value").WithSlices(slice);
        var prerequisiteParameter = builder.AddParameter("prerequisite-parameter", () => "prerequisite-value");
        var unrelated = builder.AddParameter("unrelated-secret", secret: true);
        var prerequisite = builder.AddConnectionString("prerequisite", ReferenceExpression.Create($"connection-string"))
            .WithReferenceRelationship(prerequisiteParameter.Resource);
        var dependency = builder.AddContainer("dependency", "image").WithEnvironment("TRANSITIVE", transitive);
        var selected = builder.AddContainer("selected", "image").WithSlices(slice)
            .WithEnvironment("DIRECT", direct)
            .WaitFor(dependency);
        builder.AddContainer("other", "image").WithEnvironment("SECRET", unrelated);

        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep(new PipelineStep
        {
            Name = "prerequisite-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = prerequisite.Resource,
            DependsOnSteps = [WellKnownPipelineSteps.ProcessParameters],
            Action = _ => Task.CompletedTask,
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = selected.Resource,
            DependsOnSteps = ["prerequisite-step"],
            Action = _ => Task.CompletedTask,
        });

        await pipeline.ExecuteAsync(CreateContext(app));

        Assert.Equal("direct-value", await GetInitializedValueAsync(direct.Resource));
        Assert.Equal("transitive-value", await GetInitializedValueAsync(transitive.Resource));
        Assert.Equal("explicit-value", await GetInitializedValueAsync(explicitMember.Resource));
        Assert.Equal("prerequisite-value", await GetInitializedValueAsync(prerequisiteParameter.Resource));
        if (scoped)
        {
            Assert.Null(unrelated.Resource.WaitForValueTcs);
        }
        else
        {
            Assert.Equal("configured", await GetInitializedValueAsync(unrelated.Resource));
        }

        static async Task<string?> GetInitializedValueAsync(ParameterResource parameter)
        {
            Assert.NotNull(parameter.WaitForValueTcs);
            return await parameter.WaitForValueTcs.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("destroy", false, "A slice can only be selected for the 'deploy-slice' pipeline step.")]
    [InlineData("publish", false, "A slice can only be selected for the 'deploy-slice' pipeline step.")]
    [InlineData("deploy-slice", true, "A scoped deployment cannot use --clear-cache.")]
    [InlineData("deploy-slice", false, "Slice 'catalog' has no deployable resources.")]
    public async Task ScopedDeployRejectsUnsupportedOptionsOrAnEmptySelection(string step, bool clearCache, string message)
    {
        using var builder = CreateScopedBuilder(step);
        builder.Configuration["Pipeline:ClearCache"] = clearCache.ToString();
        builder.AddSlice("catalog");
        using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            new DistributedApplicationPipeline().ExecuteAsync(CreateContext(app)));

        Assert.Equal(message, exception.Message);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("push")]
    [InlineData("publish")]
    [InlineData("publish-example")]
    [InlineData("destroy-example")]
    [InlineData("provision-azure-bicep-resources")]
    public async Task ScopedDeployRejectsUnscopedStepInTheDependencyClosure(string dependency)
    {
        using var builder = CreateScopedBuilder();
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        if (dependency is not ("deploy" or "build" or "push" or "publish"))
        {
            pipeline.AddStep(dependency, _ => throw new InvalidOperationException("An unscoped step executed."));
        }
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            Resource = selected,
            DependsOnSteps = [dependency],
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Action = _ => throw new InvalidOperationException("The selected step ran despite its unscoped dependency.")
        });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => pipeline.ExecuteAsync(CreateContext(app)));

        Assert.Equal($"Deploying slice 'catalog' cannot run pipeline step '{dependency}' because it is not scoped to the slice.", exception.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ScopedDeployNeverRedeploysOutOfSliceCompute(bool useDeploymentTarget, bool selectTargetDirectly)
    {
        using var builder = CreateScopedBuilder(allowChanges: true);
        var slice = builder.AddSlice("catalog");
        var selected = builder.AddContainer("selected", "image").WithSlices(slice).Resource;
        var other = builder.AddContainer("other", "image").Resource;
        var target = new ContainerResource("other-target");
        other.Annotations.Add(new DeploymentTargetAnnotation(target));
        if (selectTargetDirectly)
        {
            builder.AddResource(target).WithSlices(slice);
        }
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        var dependency = useDeploymentTarget ? target : other;
        pipeline.AddStep(new PipelineStep
        {
            Name = "dependency-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = dependency,
            Action = _ => throw new InvalidOperationException("Out-of-slice compute was redeployed.")
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = selected,
            DependsOnSteps = ["dependency-step"],
            Action = _ => Task.CompletedTask
        });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => pipeline.ExecuteAsync(CreateContext(app)));

        Assert.Equal($"Deploying slice 'catalog' requires deploying '{dependency.Name}', which is outside the slice. Add it to a selected slice or run a full 'aspire deploy'.", exception.Message);
    }

    [Fact]
    public async Task ScopedDeployRejectsAnEnvironmentThatHasNotOptedIn()
    {
        using var builder = CreateScopedBuilder();
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        var environment = new TestComputeEnvironmentResource("unsupported");
        var target = new ContainerResource("target");
        selected.Annotations.Add(new DeploymentTargetAnnotation(target) { ComputeEnvironment = environment });
        using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            new DistributedApplicationPipeline().ExecuteAsync(CreateContext(app)));

        Assert.Equal("Compute environment 'unsupported' does not support scoped deployment.", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedDeployRejectsEnvironmentOwnedTeardownBeforeScheduling(bool environmentOptedIn)
    {
        using var builder = CreateScopedBuilder(allowChanges: true);
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        var environment = builder.AddResource(new TestComputeEnvironmentResource("compose")).Resource;
        if (environmentOptedIn)
        {
            environment.Annotations.Add(new SliceDeploymentSupportAnnotation(["prepare-compose"], ["provision-compose"]));
        }
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        var executed = false;
        const string teardownStep = "docker-compose-down-compose";
        pipeline.AddStep(new PipelineStep
        {
            Name = teardownStep,
            Resource = environment,
            Action = _ =>
            {
                executed = true;
                return Task.CompletedTask;
            }
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = selected,
            DependsOnSteps = [teardownStep],
            Action = _ =>
            {
                executed = true;
                return Task.CompletedTask;
            }
        });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => pipeline.ExecuteAsync(CreateContext(app)));

        Assert.Equal(environmentOptedIn
            ? "Deploying slice 'catalog' cannot run pipeline step 'docker-compose-down-compose' owned by compute environment 'compose' because the step does not support scoped deployment."
            : "Compute environment 'compose' does not support scoped deployment.", exception.Message);
        Assert.False(executed);
    }

    [Fact]
    public async Task AppHostStartupRejectsUnsupportedEnvironmentBeforePreparingItsTargets()
    {
        using var builder = CreateScopedBuilder();
        builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog"));
        var environment = builder.AddResource(new TestComputeEnvironmentResource("compose"));
        var called = false;
        environment.Resource.Annotations.Add(new PipelineStepAnnotation(_ =>
        {
            called = true;
            return new PipelineStep
            {
                Name = "prepare-deployment-targets-compose",
                RequiredBySteps = [WellKnownPipelineSteps.BeforeStart],
                Action = _ => Task.CompletedTask
            };
        }));
        using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => app.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Compute environment 'compose' does not support scoped deployment.", exception.Message);
        Assert.False(called);
    }

    [Fact]
    public async Task ScopedDeployRunsOnlySelectedStepsThatAFullDeployRuns()
    {
        using var builder = CreateScopedBuilder();
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            Resource = selected,
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Action = _ => Task.CompletedTask
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "purge-cache",
            Resource = selected,
            RequiredBySteps = [WellKnownPipelineSteps.Destroy],
            Action = _ => throw new InvalidOperationException("A teardown-only step ran during a scoped deploy.")
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "after-deploy",
            Resource = selected,
            DependsOnSteps = [WellKnownPipelineSteps.Deploy],
            Action = _ => throw new InvalidOperationException("A step outside the deploy closure ran during a scoped deploy.")
        });

        var context = CreateContext(app);
        await pipeline.ExecuteAsync(context);

        Assert.Equal(["selected-step"], context.SelectedSteps.Where(step => step.Resource == selected).Select(step => step.Name));
    }

    [Fact]
    public async Task PushPrerequisiteIgnoresUnselectedBuildableResourcesWithoutARegistry()
    {
        using var builder = CreateScopedBuilder();
        builder.AddResource(CreateBuildableContainer("outside"));
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = selected,
            DependsOnSteps = [WellKnownPipelineSteps.PushPrereq],
            Action = _ => Task.CompletedTask
        });

        var context = CreateContext(app);
        await pipeline.ExecuteAsync(context);

        Assert.Equal([WellKnownPipelineSteps.PushPrereq, "selected-step"], context.SelectedSteps.Select(step => step.Name));
    }

    [Fact]
    public async Task DeployPrerequisiteTagsTheSelectedTargetOwnerAndIgnoresUnselectedBuildOnlyContainers()
    {
        using var builder = CreateScopedBuilder();
        var selected = builder.AddResource(CreateBuildableContainer("selected")).WithSlices(builder.AddSlice("catalog")).Resource;
        var outside = builder.AddResource(CreateBuildableContainer("outside", hasEntrypoint: false)).Resource;
        var target = new ContainerResource("target");
        var environment = new TestComputeEnvironmentResource("supported");
        environment.Annotations.Add(new SliceDeploymentSupportAnnotation([], []));
        selected.Annotations.Add(new DeploymentTargetAnnotation(target) { ComputeEnvironment = environment });
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        pipeline.AddStep(new PipelineStep
        {
            Name = "target-step",
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = target,
            DependsOnSteps = [WellKnownPipelineSteps.DeployPrereq],
            Action = _ => Task.CompletedTask
        });

        await pipeline.ExecuteAsync(CreateContext(app));

        Assert.Single(selected.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
        Assert.Empty(outside.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>());
    }

    private static ContainerResource CreateBuildableContainer(string name, bool hasEntrypoint = true)
    {
        var resource = new ContainerResource(name);
        resource.Annotations.Add(new DockerfileBuildAnnotation(".", "Dockerfile", stage: null) { HasEntrypoint = hasEntrypoint });
        return resource;
    }

    private IDistributedApplicationTestingBuilder CreateScopedBuilder(string step = "deploy-slice", bool allowChanges = false)
    {
        var builder = TestDistributedApplicationBuilder.Create(outputHelper,
            ["--operation", "publish", "--step", step, "--slice", "catalog",
             .. (allowChanges ? new[] { "--allow-dependency-changes", "true" } : [])]);
        builder.Services.AddSingleton<IPipelineActivityReporter>(new TestPipelineActivityReporter(outputHelper));
        return builder;
    }

    private static PipelineContext CreateContext(DistributedApplication app) => new(
        app.Services.GetRequiredService<DistributedApplicationModel>(),
        app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
        app.Services,
        NullLogger.Instance,
        TestContext.Current.CancellationToken);

    private sealed class TestComputeEnvironmentResource(string name) : Resource(name), IComputeEnvironmentResource;

    private sealed class TestInfrastructureResource(string name) : Resource(name);
}
