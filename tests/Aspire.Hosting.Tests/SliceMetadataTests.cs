// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Dashboard.Model;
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
    public async Task SelectionPreservesEffectiveMembershipAndDefinitionMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend")
            .WithDisplayName("Frontend services")
            .WithDescription("Resources used by the storefront.");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "FRONTEND";
        var callbacks = 0;
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithEnvironment(_ => callbacks++);
        var server = builder.AddPostgres("server").WithSlices(frontendSlice);
        var database = server.AddDatabase("database").WithSlices(backendSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var membership = SliceMembership.GetMembership(database.Resource);
        Assert.True(membership.Slices.SetEquals([frontendSlice, backendSlice]));
        Assert.Equal("server", membership.InheritedFrom);
        Assert.Equal("slice:frontend", frontendSlice.Id);
        Assert.Equal("Frontend services", frontendSlice.DisplayName);
        Assert.Equal("Resources used by the storefront.", frontendSlice.Description);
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
    public async Task StartupSummarySeparatesSelectionReasonsWithoutLoggingValuesOrHiddenResources()
    {
        var sink = new TestSink();
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Services.AddSingleton<ILogger<SliceService>>(
            new TestLogger<SliceService>(new TestLoggerFactory(sink, enabled: true)));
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
    }
}
