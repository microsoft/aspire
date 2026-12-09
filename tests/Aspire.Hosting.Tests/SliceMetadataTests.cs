// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class SliceMetadataTests
{
    [Fact]
    public async Task MetadataReportsEffectiveMembershipAndBothReasonsWithoutEvaluatingCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slices:0"] = "frontend";
        builder.Configuration["Aspire:Slices:1"] = "backend";
        builder.Configuration["Aspire:Slices:2"] = "empty";
        builder.Configuration["Aspire:Slice"] = "FRONTEND";
        var callbacks = 0;
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("Frontend")
            .WithEnvironment(_ => callbacks++);
        var server = builder.AddPostgres("server").WithSlices("frontend");
        server.AddDatabase("database");
        builder.AddExecutable("explicit", "unused", ".")
            .WithSlices("backend")
            .WithExplicitStart();
        builder.AddExecutable("helper", "unused", ".")
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();

        Assert.Equal("FRONTEND", info.SelectedSlice);
        Assert.Equal(["backend", "empty", "frontend"], info.Slices);
        Assert.Equal(["database", "explicit", "frontend", "helper", "server"], info.Resources.Select(r => r.Name));
        var database = Assert.Single(info.Resources, r => r.Name == "database");
        Assert.Equal(["frontend"], database.Slices);
        Assert.Equal("server", database.InheritedFrom);
        Assert.False(database.ExplicitStart);
        Assert.Equal(SliceExclusionReason.None, database.ExclusionReason);
        var explicitResource = Assert.Single(info.Resources, r => r.Name == "explicit");
        Assert.True(explicitResource.ExplicitStart);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, explicitResource.ExclusionReason);
        var helper = Assert.Single(info.Resources, r => r.Name == "helper");
        Assert.Equal(SliceExclusionReason.ExemptFromSelection, helper.ExclusionReason);
        Assert.Equal(SliceBuildType.NotCoordinated, helper.BuildType);
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task AppHostWithoutGroupsStillReportsSupportedEmptyMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddExecutable("automatic", "unused", ".");
        builder.AddExecutable("explicit", "unused", ".").WithExplicitStart();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();

        Assert.Null(info.SelectedSlice);
        Assert.Empty(info.Slices);
        Assert.Equal(["automatic", "explicit"], info.Resources.Select(r => r.Name));
        Assert.False(info.Resources[0].ExplicitStart);
        Assert.True(info.Resources[1].ExplicitStart);
        Assert.All(info.Resources, resource => Assert.Equal(SliceExclusionReason.None, resource.ExclusionReason));
    }

    [Fact]
    public async Task StartupSummarySeparatesSelectionReasonsWithoutLoggingValuesOrHiddenResources()
    {
        var sink = new TestSink();
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Services.AddSingleton<ILogger<SliceMetadataService>>(
            new TestLogger<SliceMetadataService>(new TestLoggerFactory(sink, enabled: true)));
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithArgs("argument-secret")
            .WithEnvironment("PASSWORD", "environment-secret");
        builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        builder.AddExecutable("manual", "unused", ".").WithSlices("backend").WithExplicitStart();
        builder.AddExecutable("hidden", "unused", ".")
            .WithAnnotation(new HiddenAnnotation(HiddenBehavior.Always));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "Slice 'frontend' (visible resources): eligible for automatic startup: frontend; excluded by slice: backend, manual; explicit start: manual.",
                "Coordinated builds: initial: (none); eager for persistent resources: (none); shared with initial builds: (none); deferred: (none). AppHost project-reference builds may also run eagerly."
            ],
            sink.Writes.Select(write => write.Message));
    }
}
