// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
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
        builder.Services.AddSingleton<IPipelineActivityReporter, TestPipelineActivityReporter>();
        builder.Configuration["Aspire:Slice"] = runDefault;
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

    [Fact]
    public void UnknownSliceUsesTheRunDiagnostic()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddSlice("catalog");
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var exception = Assert.Throws<DistributedApplicationException>(() =>
            DistributedApplicationPipeline.ResolveSliceSelection(model, new() { Slice = "unknown" }));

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

        var selection = DistributedApplicationPipeline.ResolveSliceSelection(model, new() { Slice = "catalog", AllowDependencyChanges = true });

        Assert.NotNull(selection);
        Assert.Equal("slice 'catalog'", selection.Description);
        Assert.True(selection.AllowDependencyChanges);
        Assert.True(selection.Resources.SetEquals([selected.Resource, target]));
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
            Resource = other,
            Action = _ => throw new InvalidOperationException("An unselected step executed.")
        });

        await pipeline.ExecuteAsync(CreateContext(app));
    }

    [Theory]
    [InlineData("destroy", false, "A slice can only be selected for the 'deploy' pipeline step.")]
    [InlineData("publish", false, "A slice can only be selected for the 'deploy' pipeline step.")]
    [InlineData("deploy", true, "A scoped deployment cannot use --clear-cache.")]
    [InlineData("deploy", false, "Slice 'catalog' has no deployable resources.")]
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
    [InlineData("deploy")]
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
            Action = _ => throw new InvalidOperationException("The selected step ran despite its unscoped dependency.")
        });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => pipeline.ExecuteAsync(CreateContext(app)));

        Assert.Equal($"Deploying slice 'catalog' cannot run pipeline step '{dependency}' because it is not scoped to the slice.", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedDeployNeverRedeploysOutOfSliceCompute(bool useDeploymentTarget)
    {
        using var builder = CreateScopedBuilder();
        builder.Configuration["Pipeline:AllowDependencyChanges"] = "true";
        var selected = builder.AddContainer("selected", "image").WithSlices(builder.AddSlice("catalog")).Resource;
        var other = builder.AddContainer("other", "image").Resource;
        var target = new ContainerResource("other-target");
        other.Annotations.Add(new DeploymentTargetAnnotation(target));
        using var app = builder.Build();
        var pipeline = new DistributedApplicationPipeline();
        var dependency = useDeploymentTarget ? target : other;
        pipeline.AddStep(new PipelineStep
        {
            Name = "dependency-step",
            Resource = dependency,
            Action = _ => throw new InvalidOperationException("Out-of-slice compute was redeployed.")
        });
        pipeline.AddStep(new PipelineStep
        {
            Name = "selected-step",
            Resource = selected,
            DependsOnSteps = ["dependency-step"],
            Action = _ => Task.CompletedTask
        });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => pipeline.ExecuteAsync(CreateContext(app)));

        Assert.Equal($"Deploying slice 'catalog' requires deploying '{dependency.Name}', which is outside the slice. Add it to the slice or run a full 'aspire deploy'.", exception.Message);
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

    private IDistributedApplicationTestingBuilder CreateScopedBuilder(string step = "deploy")
    {
        var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, outputHelper, step: step);
        builder.Configuration["Pipeline:Slice"] = "catalog";
        builder.Services.AddSingleton<IPipelineActivityReporter, TestPipelineActivityReporter>();
        return builder;
    }

    private static PipelineContext CreateContext(DistributedApplication app) => new(
        app.Services.GetRequiredService<DistributedApplicationModel>(),
        app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
        app.Services,
        NullLogger.Instance,
        TestContext.Current.CancellationToken);

    private sealed class TestComputeEnvironmentResource(string name) : Resource(name), IComputeEnvironmentResource;
}
