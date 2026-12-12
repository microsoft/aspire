// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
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

    private static PipelineContext CreateContext(DistributedApplication app) => new(
        app.Services.GetRequiredService<DistributedApplicationModel>(),
        app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
        app.Services,
        NullLogger.Instance,
        TestContext.Current.CancellationToken);
}
