// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Dashboard.Model;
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
        var frontendSlice = builder.AddSlice("frontend")
            .WithDisplayName("Frontend services")
            .WithDescription("Resources used by the storefront.");
        var backendSlice = builder.AddSlice("backend");
        builder.AddSlice("empty");
        builder.Configuration["Aspire:Slice"] = "FRONTEND";
        var callbacks = 0;
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithEnvironment(_ => callbacks++);
        var server = builder.AddPostgres("server").WithSlices(frontendSlice);
        server.AddDatabase("database").WithSlices(backendSlice);
        builder.AddExecutable("explicit", "unused", ".")
            .WithSlices(backendSlice)
            .WithExplicitStart();
        builder.AddExecutable("helper", "unused", ".")
            .ExcludeFromSlices();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();

        Assert.Equal(["FRONTEND"], info.SelectedSlices);
        Assert.Equal(["backend", "empty", "frontend"], info.Slices);
        Assert.Equal(["database", "explicit", "frontend", "helper", "server"], info.Resources.Select(r => r.Name));
        var database = Assert.Single(info.Resources, r => r.Name == "database");
        Assert.Equal(["backend", "frontend"], database.Slices);
        Assert.Equal("server", database.InheritedFrom);
        Assert.False(database.ExplicitStart);
        Assert.Equal(SliceExclusionReason.None, database.ExclusionReason);
        var explicitResource = Assert.Single(info.Resources, r => r.Name == "explicit");
        Assert.True(explicitResource.ExplicitStart);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, explicitResource.ExclusionReason);
        var helper = Assert.Single(info.Resources, r => r.Name == "helper");
        Assert.Equal(SliceExclusionReason.ExemptFromSelection, helper.ExclusionReason);
        Assert.Equal(SliceBuildType.NotCoordinated, helper.BuildType);
        var frontendMetadata = Assert.Single(info.SliceMetadata!, slice => slice.Name == "frontend");
        Assert.Equal("slice:frontend", frontendMetadata.Id);
        Assert.Equal("Frontend services", frontendMetadata.DisplayName);
        Assert.Equal("Resources used by the storefront.", frontendMetadata.Description);
        var definition = Assert.Single(builder.Resources.OfType<SliceDefinitionResource>(), definition => definition.Definition == frontendSlice);
        Assert.Same(ManifestPublishingCallbackAnnotation.Ignore, Assert.Single(definition.Annotations.OfType<ManifestPublishingCallbackAnnotation>()));
        Assert.Equal(HiddenBehavior.Always, Assert.Single(definition.Annotations.OfType<HiddenAnnotation>()).Behavior);
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task FinalizedModelPublishesSliceFactsAsResourceProperties()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(frontendSlice);
        var database = server.AddDatabase("database").WithSlices(backendSlice);
        var manual = builder.AddExecutable("manual", "unused", ".")
            .WithSlices(backendSlice)
            .WithExplicitStart();
        var helper = builder.AddExecutable("helper", "unused", ".")
            .ExcludeFromSlices();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                new(KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice, new[] { "backend", "frontend" }),
                new(KnownProperties.Resource.SliceInheritedFrom, "server")
            ],
            GetSliceProperties(database.Resource));
        Assert.Equal(
            [
                new(KnownProperties.Resource.TraitPrefix + KnownResourceTraits.Slice, new[] { "backend" }),
                new(KnownProperties.Resource.SliceExplicitStart, true),
                new(KnownProperties.Resource.SliceExclusion, "not-in-selected-slices")
            ],
            GetSliceProperties(manual.Resource));
        Assert.Equal(
            [new(KnownProperties.Resource.SliceExclusion, "excluded-from-slices")],
            GetSliceProperties(helper.Resource));

        static List<KeyValuePair<string, object?>> GetSliceProperties(IResource resource) =>
            SliceSnapshotProperties.AddSliceProperties(resource, ResourceTraitSnapshotProperties.AddTraitProperties(resource, []))
                .Select(property => new KeyValuePair<string, object?>(property.Name, property.Value))
                .ToList();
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

        Assert.Empty(info.SelectedSlices);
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
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Services.AddSingleton<ILogger<SliceMetadataService>>(
            new TestLogger<SliceMetadataService>(new TestLoggerFactory(sink, enabled: true)));
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithArgs("argument-secret")
            .WithEnvironment("PASSWORD", "environment-secret");
        builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        builder.AddExecutable("manual", "unused", ".").WithSlices(backendSlice).WithExplicitStart();
        builder.AddExecutable("hidden", "unused", ".")
            .WithAnnotation(new HiddenAnnotation(HiddenBehavior.Always));
        builder.AddExecutable("snapshot-hidden", "unused", ".")
            .WithInitialState(new CustomResourceSnapshot { ResourceType = "Helper", Properties = [], IsHidden = true });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "Slice 'frontend': starts automatically: frontend; not in slice: backend, manual; explicit start: manual."
            ],
            sink.Writes.Select(write => write.Message));
        Assert.Equal(
            [("backend", false), ("frontend", false), ("hidden", true), ("manual", false), ("snapshot-hidden", true)],
            app.Services.GetRequiredService<SliceMetadataService>().GetInformation().Resources.Select(resource => (resource.Name, resource.Hidden)));
    }
}
