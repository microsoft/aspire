// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class SliceDependencyOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedDatabaseDoesNotBlockRegardlessOfChildMembership(bool childSelected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(backendSlice);
        var database = server.AddDatabase("database");
        if (childSelected)
        {
            database.WithSlices(frontendSlice);
        }
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertNotBlocked(frontend.Resource);
    }

    [Fact]
    public async Task ReferencedDatabaseDoesNotNeedMembershipWhenItsServerIsSelected()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(frontendSlice);
        var database = server.AddDatabase("database");
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(database.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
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
    public async Task ReferencedDatabaseCanUseServerExcludedFromSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server")
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        var database = server.AddDatabase("database");
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        // The database inherits its server's exemption, the same way it would inherit a slice.
        Assert.False(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task SelectedPassiveChildIsNotAnAutomaticStartRoot()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(backendSlice);
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices(backendSlice);
        server.AddDatabase("database")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(dependency);
        builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferencedPassiveChildDependenciesDoNotBlock()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices(frontendSlice);
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices(backendSlice);
        var database = server.AddDatabase("database").WithReferenceRelationship(dependency);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertNotBlocked(frontend.Resource);
    }

    [Fact]
    public async Task ReferencedExecutableChildDoesNotRequireItsStructuralParent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource))
            .WithSlices(frontendSlice);
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(child);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferencedExecutableChildInheritsItsParentsMembership()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(frontendSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(child);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(child.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
    }

    [Fact]
    public async Task ChildKeepsInheritedSliceFromParentOutsideModelAlongsideExplicitSlice()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(catalogSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource)).WithSlices(basketSlice);
        builder.Resources.Remove(parent.Resource);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(basketSlice, Assert.Single(child.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedChildrenDoNotBlockWhenParentIsOutsideModel(bool passive)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var owner = builder.AddExecutable("owner", "unused", ".");
        IResource childResource = passive
            ? new ChildWithoutLifetime("child", owner.Resource)
            : new ChildExecutableResource("child", owner.Resource);
        var child = builder.AddResource(childResource).WithSlices(frontendSlice);
        builder.Resources.Remove(owner.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(child);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertNotBlocked(frontend.Resource);
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        if (!passive)
        {
            Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        }
    }

    [Fact]
    public async Task EmptySliceDoesNotIncludeMembershipInheritedFromParentOutsideModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "other";
        builder.AddSlice("other");
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(catalogSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        builder.Resources.Remove(parent.Resource);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("CATALOG", false, false, false, false, false, false)]
    [InlineData("basket", true, true, true, false, false, false)]
    [InlineData("shared", false, false, false, false, false, false)]
    public async Task StructuralChildrenInheritNearestDeclaredGroups(
        string selection,
        bool parentExplicit,
        bool childExplicit,
        bool grandchildExplicit,
        bool overrideExplicit,
        bool overrideChildExplicit,
        bool explicitLeafExplicit)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var sharedSlice = builder.AddSlice("shared");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = selection;
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(catalogSlice, sharedSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        var grandchild = builder.AddResource(new ChildExecutableResource("grandchild", child.Resource));
        var overridden = builder.AddResource(new ChildExecutableResource("overridden", parent.Resource))
            .WithSlices(basketSlice, sharedSlice).WithSlices(basketSlice);
        var overrideChild = builder.AddResource(new ChildExecutableResource("override-child", overridden.Resource));
        var explicitLeaf = builder.AddResource(new ChildExecutableResource("explicit-leaf", overridden.Resource))
            .WithSlices(catalogSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [parentExplicit, childExplicit, grandchildExplicit, overrideExplicit, overrideChildExplicit, explicitLeafExplicit],
            new[]
            {
                parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                grandchild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                overridden.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                overrideChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>(),
                explicitLeaf.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()
            });
        Assert.Equal(["catalog", "shared"], parent.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice).Select(slice => slice.Name));
        Assert.Equal(["basket", "shared"], overridden.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice).Select(slice => slice.Name));
        Assert.Empty(child.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
        Assert.Empty(grandchild.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
        Assert.Empty(overrideChild.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
    }

    [Fact]
    public void ResolveSliceIncludesStructuralChildrenWithoutApplyingStartupPolicy()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "CATALOG";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(catalogSlice).WithExplicitStart();
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        var unrelated = builder.AddContainer("unrelated", "unused").WithSlices(basketSlice);

        var selection = SliceMembership.Resolve(new DistributedApplicationModel(builder.Resources), builder.Configuration);

        Assert.Equal(["CATALOG"], selection.Names);
        Assert.Equal(["basket", "catalog"], selection.DefinedNames.Order(StringComparer.Ordinal));
        Assert.Equal(["child", "parent"], selection.Members.Select(resource => resource.Name).Order(StringComparer.Ordinal));
        Assert.True(parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(unrelated.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("catalog", false)]
    [InlineData("backend", true)]
    public async Task StructuralAndDisplayParentMembershipsAreAdditive(string selection, bool rootExplicit)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = selection;
        var root = builder.AddExecutable("root", "unused", ".").WithSlices(catalogSlice);
        var nearest = builder.AddResource(new ChildExecutableResource("nearest", root.Resource))
            .WithSlices(backendSlice);
        var displayParent = builder.AddExecutable("display", "unused", ".").WithSlices(catalogSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", nearest.Resource))
            .WithParentRelationship(displayParent);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(nearest.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(rootExplicit, root.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(rootExplicit, displayParent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(child.Resource.Annotations.OfType<SliceMembershipAnnotation>().Select(annotation => annotation.Slice));
    }

    [Fact]
    public void InheritedNamesIncludeAncestorsOutsideTheModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var catalogSlice = builder.AddSlice("catalog");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "catalog";
        var root = builder.AddExecutable("root", "unused", ".").WithSlices(catalogSlice);
        var nearest = builder.AddResource(new ChildExecutableResource("nearest", root.Resource))
            .WithSlices(backendSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", nearest.Resource));

        builder.Resources.Remove(root.Resource);
        builder.Resources.Remove(nearest.Resource);

        var selection = SliceMembership.Resolve(new DistributedApplicationModel(builder.Resources), builder.Configuration);

        Assert.Equal(["backend", "catalog"], selection.DefinedNames.Order(StringComparer.Ordinal));
        Assert.Same(child.Resource, Assert.Single(selection.Members));
    }

    [Fact]
    public async Task InheritedChildStillRequiresItsDeclaredDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(frontendSlice);
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices(backendSlice);
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource))
            .WaitForStart(dependency);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(child.Resource, dependency.Resource, "child --wait--> dependency");
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task InheritedMembershipPreservesExplicitStartAndSelectionExclusions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var selectedParent = builder.AddExecutable("selected-parent", "unused", ".").WithSlices(frontendSlice);
        var otherParent = builder.AddExecutable("other-parent", "unused", ".").WithSlices(backendSlice);
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices(backendSlice);
        var explicitChild = builder.AddResource(new ChildExecutableResource("explicit-child", selectedParent.Resource))
            .WithExplicitStart().WithReferenceRelationship(dependency);
        var excludedChild = builder.AddResource(new ChildExecutableResource("excluded-child", otherParent.Resource))
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(selectedParent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(otherParent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(explicitChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(excludedChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task CyclicStructuralParentsFailBeforeChangingSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(frontendSlice);
        var first = builder.AddResource(new ChildExecutableResource("first", parent.Resource));
        var second = builder.AddResource(new ChildExecutableResource("second", first.Resource));
        first.Resource.Parent = second.Resource;
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("A circular structural parent chain prevents determining slice membership for resource 'first'.", exception.Message);
        Assert.False(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockerPathReportsOnlyTheHealthWait(bool alsoReferenced)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitFor(backend);
        if (alsoReferenced)
        {
            frontend.WithReferenceRelationship(backend);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, backend.Resource, "frontend --health wait--> backend");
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
    public async Task CompletionWaitOnResourceWithoutLifetimeDoesNotRequireItsOwner(bool alsoReferenced)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddExecutable("server", "unused", ".").WithSlices(backendSlice);
        var child = builder.AddResource(new ChildWithoutLifetime("child", server.Resource));
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForCompletion(child);
        if (alsoReferenced)
        {
            frontend.WithReferenceRelationship(child);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.Same(child.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.True(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitOnResourceWithoutLifetimeStillRequiresItsExplicitParentWait(bool waitForStart)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddExecutable("server", "unused", ".").WithSlices(backendSlice);
        var child = builder.AddResource(new ChildWithoutLifetime("child", server.Resource));
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        if (waitForStart)
        {
            frontend.WaitForStart(child);
        }
        else
        {
            frontend.WaitFor(child);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, $"frontend --{(waitForStart ? "wait" : "health wait")}--> server");
    }

    [Fact]
    public async Task RedirectsContributeToTheBlockerPath()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var target = builder.AddRedis("target").WithSlices(backendSlice);
        var redirect = builder.AddRedis("redirect").WithSlices(frontendSlice)
            .WithConnectionStringRedirection(target.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice).WaitForStart(redirect);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, target.Resource, "frontend --wait--> redirect --redirect--> target");
        Assert.Same(redirect.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitStartBlockerIsNotReportedAsExcluded(bool wait)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var dependency = builder.AddExecutable("dependency", "unused", ".")
            .WithSlices(frontendSlice).WithExplicitStart();
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice).WithReferenceRelationship(dependency);
        if (wait)
        {
            frontend.WaitFor(dependency);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        if (wait)
        {
            AssertBlockedBy(frontend.Resource, dependency.Resource, "frontend --health wait--> dependency", excluded: false);
        }
        else
        {
            AssertNotBlocked(frontend.Resource);
        }
    }

    [Fact]
    public async Task TransitiveBlockerReportsTheFullPathFromTheDependentRoot()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var backendSlice = builder.AddSlice("backend");
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddExecutable("database", "unused", ".").WithSlices(backendSlice);
        var api = builder.AddExecutable("api", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForStart(database);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WaitForStart(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, database.Resource, "frontend --wait--> api --wait--> database");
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
    public async Task WaitCycleReportsTheDirectBlockerButNotTheTransitiveBlocker()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices(backendSlice)
            .WaitForStart(frontend);
        var api = builder.AddExecutable("api", "unused", ".").WithSlices(frontendSlice)
            .WaitForStart(backend);
        frontend.WaitForStart(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(frontend.Resource.HasAnnotationOfType<SliceBlockAnnotation>());
        Assert.Same(api.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        AssertBlockedBy(api.Resource, backend.Resource, "api --wait--> backend");
        Assert.Same(frontend.Resource, Assert.Single(backend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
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

    [Fact]
    public async Task WaitCyclesStillReportTheReachableMissingDependency()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var api = builder.AddExecutable("api", "unused", ".").WithSlices(frontendSlice);
        var database = builder.AddExecutable("database", "unused", ".").WithSlices(backendSlice);
        frontend.WaitForStart(api);
        api.WaitForStart(frontend).WaitForStart(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, database.Resource, "frontend --wait--> api --wait--> database");
    }

    [Fact]
    public async Task SharedPathsAndCycleReportTheMissingEdgeWithoutEvaluatingCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        var backendSlice = builder.AddSlice("backend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices(frontendSlice);
        var left = builder.AddExecutable("left", "unused", ".").WithSlices(frontendSlice);
        var right = builder.AddExecutable("right", "unused", ".").WithSlices(frontendSlice);
        var shared = builder.AddExecutable("shared", "unused", ".").WithSlices(frontendSlice);
        var missing = builder.AddExecutable("missing", "unused", ".").WithSlices(backendSlice);
        frontend.WaitForStart(left).WaitForStart(right);
        left.WaitForStart(shared);
        shared.WaitForStart(left);
        right.WaitForStart(shared).WaitForStart(missing);
        var argumentCallbacks = 0;
        var environmentCallbacks = 0;
        frontend.WithArgs(_ => Interlocked.Increment(ref argumentCallbacks))
            .WithEnvironment(_ => Interlocked.Increment(ref environmentCallbacks));
        IResource[] resources = [frontend.Resource, left.Resource, right.Resource, shared.Resource, missing.Resource];
        var annotationsBefore = new List<IResourceAnnotation[]>();
        // DCP initializes instance annotations before the pipeline, so capture the model before
        // BeforeStart completes and slice validation runs.
        builder.Pipeline.AddStep("capture-slice-annotations", _ =>
        {
            annotationsBefore.AddRange(resources.Select(resource => resource.Annotations.ToArray()));
            return Task.CompletedTask;
        }, requiredBy: WellKnownPipelineSteps.BeforeStart);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, missing.Resource, "frontend --wait--> right --wait--> missing");
        Assert.Equal(resources.Length, annotationsBefore.Count);
        for (var index = 0; index < resources.Length; index++)
        {
            Assert.Equal(annotationsBefore[index], resources[index].Annotations.Take(annotationsBefore[index].Length));
        }
        Assert.Equal(0, argumentCallbacks);
        Assert.Equal(0, environmentCallbacks);
    }

    [Fact]
    public async Task PassiveLifetimeOwnerCyclesFailInsteadOfHanging()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var frontendSlice = builder.AddSlice("frontend");
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices(frontendSlice);
        var first = builder.AddResource(new ChildWithoutLifetime("first", parent.Resource)).WithSlices(frontendSlice);
        var second = builder.AddResource(new ChildWithoutLifetime("second", first.Resource)).WithSlices(frontendSlice);
        first.Resource.Parent = second.Resource;
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices(frontendSlice)
            .WithReferenceRelationship(first);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("circular structural parent chain", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertNotBlocked(IResource resource)
    {
        Assert.Empty(resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(resource.HasAnnotationOfType<SliceBlockAnnotation>());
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
