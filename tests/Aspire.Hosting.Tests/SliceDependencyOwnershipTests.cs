// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class SliceDependencyOwnershipTests
{
    [Theory]
    [InlineData("catalog", false)]
    [InlineData("operations", true)]
    public async Task StructuralChildrenInheritAndAddSliceMemberships(string selection, bool parentExplicit)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var operationsSlice = builder.AddSlice("operations");
        builder.Configuration["Aspire:Slice"] = selection;
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(catalogSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource))
            .WithSlices(operationsSlice);
        var grandchild = builder.AddResource(new ChildExecutableResource("grandchild", child.Resource));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(parentExplicit, parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(grandchild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task InheritedMembershipPreservesExplicitStartAndExclusion()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var selectedParent = builder.AddExecutable("selected-parent", "unused", ".").WithSlices(selectedSlice);
        var otherParent = builder.AddExecutable("other-parent", "unused", ".").WithSlices(otherSlice);
        var explicitChild = builder.AddResource(new ChildExecutableResource("explicit-child", selectedParent.Resource))
            .WithExplicitStart();
        var excludedChild = builder.AddResource(new ChildExecutableResource("excluded-child", otherParent.Resource))
            .ExcludeFromSlices();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(explicitChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(excludedChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferencesDoNotWaitForUnselectedResources()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(backend);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task CompletionWaitWithoutLifetimeDoesNotRequireOwner()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var owner = builder.AddExecutable("owner", "unused", ".").WithSlices(backendSlice);
        var child = builder.AddResource(new ChildWithoutLifetime("child", owner.Resource));
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForCompletion(child);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Same(child.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.True(owner.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseWaitRequiresItsExplicitStartServer(bool excludedFromSelection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(frontendSlice).WithExplicitStart();
        if (excludedFromSelection)
        {
            server.ExcludeFromSlices();
        }
        var database = server.AddDatabase("database");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForStart(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal([server.Resource.Name, database.Resource.Name],
            frontend.Resource.Annotations.OfType<WaitAnnotation>().Select(wait => wait.Resource.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SliceSelectionDoesNotChangeAuthoredWaits(bool referencesSetupDirectly)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var setup = builder.AddExecutable("setup", "unused", ".").WithSlices(backendSlice);
        var api = builder.AddExecutable("api", "unused", ".").WithSlices(frontendSlice)
            .WaitForCompletion(setup, exitCode: 42);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice)
            .WaitForStart(api);
        if (referencesSetupDirectly)
        {
            frontend.WithReferenceRelationship(setup);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var frontendWait = Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Same(api.Resource, frontendWait.Resource);
        Assert.Equal(WaitType.WaitUntilStarted, frontendWait.WaitType);

        var apiWait = Assert.Single(api.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Same(setup.Resource, apiWait.Resource);
        Assert.Equal(WaitType.WaitForCompletion, apiWait.WaitType);
        Assert.Equal(42, apiWait.ExitCode);
    }

    private sealed class ChildExecutableResource(string name, IResource parent)
        : ExecutableResource(name, "unused", "."), IResourceWithParent
    {
        public IResource Parent { get; set; } = parent;
    }

    private sealed class ChildWithoutLifetime(string name, IResource parent)
        : Resource(name), IResourceWithParent, IResourceWithoutLifetime
    {
        public IResource Parent { get; set; } = parent;
    }
}
