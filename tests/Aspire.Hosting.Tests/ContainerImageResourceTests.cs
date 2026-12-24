// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREPIPELINES001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREPIPELINES003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable CS0618 // Uses the AddProject<TProject> test project metadata.

using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ContainerImageResourceTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public void AsContainerImageRejectsPrebuiltContainerImage()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        var container = builder.AddContainer("redis", "redis");

        var exception = Assert.Throws<InvalidOperationException>(() => container.AsContainerImage(registry));
        Assert.Equal(
            "Resource 'redis' cannot be converted into a container image because it does not build one. " +
            "Only .NET projects and Dockerfile-backed resources with an entrypoint are supported.",
            exception.Message);
    }

    [Fact]
    public void AsContainerImageRejectsSecondConversion()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        var worker = builder.AddProject<Projects.ServiceA>("worker");
        worker.AsContainerImage(registry);

        var exception = Assert.Throws<InvalidOperationException>(() => worker.AsContainerImage(registry, "worker-image2"));
        Assert.Equal("Resource 'worker' has already been converted into a container image.", exception.Message);
    }

    [Fact]
    public void AsContainerImageExcludesSourceFromComputeResourcesInPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        var image = builder.AddProject<Projects.ServiceA>("worker").AsContainerImage(registry);
        builder.AddProject<Projects.ServiceB>("dispatcher").WithReference(image);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.Equal("worker-image", image.Resource.Name);
        Assert.Equal("worker", image.Resource.Source.Name);
        Assert.Same(registry.Resource, image.Resource.Registry);
        Assert.Contains(image.Resource.Source, model.Resources);
        Assert.Collection(model.GetComputeResources(), r => Assert.Equal("dispatcher", r.Name));
        Assert.Collection(model.GetBuildAndPushResources(),
            r => Assert.Equal("worker", r.Name),
            r => Assert.Equal("dispatcher", r.Name));
    }

    [Fact]
    public async Task AsContainerImageAddsDeployStepThatDependsOnSourcePush()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        builder.AddProject<Projects.ServiceA>("worker").AsContainerImage(registry);

        using var app = builder.Build();
        var context = new PipelineContext(
            app.Services.GetRequiredService<DistributedApplicationModel>(),
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            app.Services,
            NullLogger.Instance,
            CancellationToken.None);

        var steps = await new DistributedApplicationPipeline().ResolveStepsAsync(context).DefaultTimeout();

        var publishStep = Assert.Single(steps, s => s.Name == "publish-container-image-worker-image");
        Assert.Contains("push-worker", publishStep.DependsOnSteps);
        Assert.Contains(publishStep.Name, steps.Single(s => s.Name == WellKnownPipelineSteps.Deploy).DependsOnSteps);
    }

    [Fact]
    public async Task AsContainerImageRemovesSourceAndInjectsImageReferenceInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com", "team");

        var image = builder.AddProject<Projects.ServiceA>("worker").AsContainerImage(registry);
        var dispatcher = builder.AddContainer("dispatcher", "dispatcher").WithReference(image);
        var custom = builder.AddContainer("custom", "custom").WithReference(image, "SANDBOX_IMAGE");

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        Assert.DoesNotContain(image.Resource.Source, model.Resources);
        Assert.Contains(image.Resource, model.Resources);

        var dispatcherEnv = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(dispatcher.Resource, serviceProvider: app.Services).DefaultTimeout();
        Assert.Matches(@"^myregistry\.example\.com/team/worker:aspire-run-\d{14}-[0-9a-f]{8}$", dispatcherEnv["WORKER_IMAGE"]);

        var customEnv = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(custom.Resource, serviceProvider: app.Services).DefaultTimeout();
        Assert.Equal(dispatcherEnv["WORKER_IMAGE"], customEnv["SANDBOX_IMAGE"]);

        Assert.True(dispatcher.Resource.TryGetAnnotationsOfType<WaitAnnotation>(out var waits));
        Assert.Contains(waits, w => w.Resource == image.Resource);
    }

    [Fact]
    public async Task AsContainerImageRunTagCanBeOverriddenByPushOptions()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        var worker = builder.AddProject<Projects.ServiceA>("worker");
        var image = worker.AsContainerImage(registry);
        worker.WithImagePushOptions(context => context.Options.RemoteImageTag = "custom");

        IValueProvider reference = image.Resource.Image;
        Assert.Equal("myregistry.example.com/worker:custom", await reference.GetValueAsync().DefaultTimeout());
    }

    [Fact]
    public async Task AsContainerImageRunTagsDifferAcrossImagesBuiltInTheSameSecond()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var registry = builder.AddContainerRegistry("registry", "myregistry.example.com");

        // Both conversions happen within the same second, so only the random suffix can separate the tags.
        IValueProvider first = builder.AddProject<Projects.ServiceA>("worker").AsContainerImage(registry).Resource.Image;
        IValueProvider second = builder.AddProject<Projects.ServiceB>("worker2").AsContainerImage(registry).Resource.Image;

        var firstTag = (await first.GetValueAsync().DefaultTimeout())!.Split(':')[^1];
        var secondTag = (await second.GetValueAsync().DefaultTimeout())!.Split(':')[^1];

        Assert.NotEqual(firstTag, secondTag);
    }
}
