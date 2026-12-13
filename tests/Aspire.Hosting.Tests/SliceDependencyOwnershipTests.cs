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
    public async Task ReferencesDoNotCreateSliceBlockers()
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
        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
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

        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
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

        var blockers = Assert.Single(frontend.Resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers;
        // WaitForStart(database) also adds a wait on the server. Keep both paths so
        // the blocker can be reported while either authored wait is still pending.
        Assert.Collection(blockers,
            blocker =>
            {
                Assert.Same(server.Resource, blocker.Resource);
                Assert.Same(server.Resource, blocker.FirstHop);
                Assert.False(blocker.Excluded);
                Assert.Equal("frontend --wait--> server", blocker.Path);
            },
            blocker =>
            {
                Assert.Same(server.Resource, blocker.Resource);
                Assert.Same(database.Resource, blocker.FirstHop);
                Assert.False(blocker.Excluded);
                Assert.Equal("frontend --wait--> database --lifetime owner--> server", blocker.Path);
            });
    }

    [Fact]
    public async Task DatabaseReferenceAndServerWaitShareABlocker()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(backendSlice);
        var database = server.AddDatabase("database").WithSlices(frontendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(database)
            .WaitFor(server);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, "frontend --health wait--> server");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransitiveCompletionBlockerDoesNotChangeTheConsumersWait(bool referencesSetupDirectly)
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
        AssertBlockedBy(frontend.Resource, setup.Resource, "frontend --wait--> api --wait-for-completion--> setup");
    }

    [Fact]
    public async Task PathIncludesThePassiveDependencyAndItsLifetimeOwner()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(backendSlice);
        var database = server.AddDatabase("database");
        var redirect = builder.AddPostgres("redirect").WithSlices(frontendSlice)
            .WithConnectionStringRedirection(database.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForStart(redirect);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, "frontend --wait--> redirect --redirect--> database --lifetime owner--> server");
        Assert.Same(redirect.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
    }

    private static void AssertBlockedBy(IResource resource, IResource dependency, string path, bool excluded = true)
    {
        var blocker = Assert.Single(Assert.Single(resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers);
        Assert.Same(dependency, blocker.Resource);
        Assert.Equal(path, blocker.Path);
        Assert.Equal(excluded, blocker.Excluded);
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
