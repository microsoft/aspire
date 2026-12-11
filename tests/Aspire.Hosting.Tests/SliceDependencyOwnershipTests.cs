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
    public async Task ReferencedDatabaseRequiresItsServerRegardlessOfChildMembership(bool childSelected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("backend");
        var database = server.AddDatabase("database");
        if (childSelected)
        {
            database.WithSlices("frontend");
        }
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, "frontend --reference--> database --lifetime owner--> server");
    }

    [Fact]
    public async Task ReferencedDatabaseDoesNotNeedMembershipWhenItsServerIsSelected()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("frontend");
        var database = server.AddDatabase("database");
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(database.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedDatabaseRequiresItsExplicitStartServer(bool excludedFromSelection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("frontend").WithExplicitStart();
        if (excludedFromSelection)
        {
            server.WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        }
        var database = server.AddDatabase("database");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, "frontend --reference--> database --lifetime owner--> server", excluded: false);
    }

    [Fact]
    public async Task ReferencedDatabaseCanUseServerExcludedFromSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server")
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        var database = server.AddDatabase("database");
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task SelectedPassiveChildIsNotAnAutomaticStartRoot()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("backend");
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices("backend");
        server.AddDatabase("database")
            .WithSlices("frontend")
            .WithReferenceRelationship(dependency);
        builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferencedPassiveChildDependenciesAreValidated()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("frontend");
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices("backend");
        var database = server.AddDatabase("database").WithReferenceRelationship(dependency);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, dependency.Resource, "frontend --reference--> database --reference--> dependency");
    }

    [Fact]
    public async Task ReferencedExecutableChildDoesNotRequireItsStructuralParent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource))
            .WithSlices("frontend");
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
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
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("frontend");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(child);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(child.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildInheritsGroupsFromParentOutsideModel(bool configureGroup)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        if (configureGroup)
        {
            builder.Configuration["Aspire:Slices:0"] = "catalog";
        }
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("catalog");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        builder.Resources.Remove(parent.Resource);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(child.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedChildrenRespectLifetimeWhenParentIsOutsideModel(bool passive)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var owner = builder.AddExecutable("owner", "unused", ".");
        IResource childResource = passive
            ? new ChildWithoutLifetime("child", owner.Resource)
            : new ChildExecutableResource("child", owner.Resource);
        var child = builder.AddResource(childResource).WithSlices("frontend");
        builder.Resources.Remove(owner.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(child);
        await using var app = builder.Build();

        if (passive)
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

            AssertBlockedBy(frontend.Resource, owner.Resource, "frontend --reference--> child --lifetime owner--> owner");
        }
        else
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

            Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
            Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task UndefinedInheritedGroupFromParentOutsideModelFails(string? selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        builder.Configuration["Aspire:Slices:0"] = "other";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("catalog");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        builder.Resources.Remove(parent.Resource);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Resource 'child' belongs to undefined slice 'catalog'.", exception.Message);
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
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
        builder.Configuration["Aspire:Slice"] = selection;
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("catalog", "shared");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        var grandchild = builder.AddResource(new ChildExecutableResource("grandchild", child.Resource));
        var overridden = builder.AddResource(new ChildExecutableResource("overridden", parent.Resource))
            .WithSlices("basket", "shared").WithSlices("BASKET");
        var overrideChild = builder.AddResource(new ChildExecutableResource("override-child", overridden.Resource));
        var explicitLeaf = builder.AddResource(new ChildExecutableResource("explicit-leaf", overridden.Resource))
            .WithSlices("catalog");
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
        Assert.Equal(["catalog", "shared"], parent.Resource.Annotations.OfType<SliceAnnotation>().Select(a => a.SliceName));
        Assert.Equal(["basket", "shared"], overridden.Resource.Annotations.OfType<SliceAnnotation>().Select(a => a.SliceName));
        Assert.Empty(child.Resource.Annotations.OfType<SliceAnnotation>());
        Assert.Empty(grandchild.Resource.Annotations.OfType<SliceAnnotation>());
        Assert.Empty(overrideChild.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Fact]
    public void ResolveSliceIncludesStructuralChildrenWithoutApplyingStartupPolicy()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "CATALOG";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("catalog").WithExplicitStart();
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource));
        var unrelated = builder.AddContainer("unrelated", "unused").WithSlices("basket");

        var selection = SliceResolver.Resolve(builder.Resources, builder.Configuration);

        Assert.Equal("CATALOG", selection.Name);
        Assert.Equal(["basket", "catalog"], selection.DefinedNames.Order(StringComparer.Ordinal));
        Assert.Equal(["child", "parent"], selection.Members.Select(resource => resource.Name).Order(StringComparer.Ordinal));
        Assert.True(parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(unrelated.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("catalog", false, false)]
    [InlineData("backend", false, true)]
    public async Task NearestStructuralSlicesWinOverConflictingDisplayParent(string selection, bool childExplicit, bool rootExplicit)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        var root = builder.AddExecutable("root", "unused", ".").WithSlices("catalog");
        var nearest = builder.AddResource(new ChildExecutableResource("nearest", root.Resource))
            .WithSlices("backend");
        var displayParent = builder.AddExecutable("display", "unused", ".").WithSlices("catalog");
        var child = builder.AddResource(new ChildExecutableResource("child", nearest.Resource))
            .WithParentRelationship(displayParent);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(childExplicit, nearest.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(childExplicit, child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(rootExplicit, root.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(rootExplicit, displayParent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Empty(child.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Fact]
    public async Task InheritedChildStillRequiresItsDeclaredDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("frontend");
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices("backend");
        var child = builder.AddResource(new ChildExecutableResource("child", parent.Resource))
            .WithReferenceRelationship(dependency);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(child.Resource, dependency.Resource, "child --reference--> dependency");
        Assert.False(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task InheritedMembershipPreservesExplicitStartAndSelectionExclusions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var selectedParent = builder.AddExecutable("selected-parent", "unused", ".").WithSlices("frontend");
        var otherParent = builder.AddExecutable("other-parent", "unused", ".").WithSlices("backend");
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices("backend");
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
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("frontend");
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
    public async Task BlockerPathDistinguishesAHealthWaitFromAReference(bool alsoReferenced)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WaitFor(backend);
        if (alsoReferenced)
        {
            frontend.WithReferenceRelationship(backend);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, backend.Resource, $"frontend --{(alsoReferenced ? "reference/health wait" : "health wait")}--> backend");
    }

    [Fact]
    public async Task DatabaseReferenceAndServerWaitShareABlocker()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddPostgres("server").WithSlices("backend");
        var database = server.AddDatabase("database").WithSlices("frontend");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database)
            .WaitFor(server);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, server.Resource, "frontend --reference--> database --lifetime owner--> server");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionWaitOnResourceWithoutLifetimeDoesNotRequireItsOwner(bool alsoReferenced)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddExecutable("server", "unused", ".").WithSlices("backend");
        var child = builder.AddResource(new ChildWithoutLifetime("child", server.Resource));
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WaitForCompletion(child);
        if (alsoReferenced)
        {
            frontend.WithReferenceRelationship(child);
        }
        await using var app = builder.Build();

        if (alsoReferenced)
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

            AssertBlockedBy(frontend.Resource, server.Resource, "frontend --reference--> child --lifetime owner--> server");
        }
        else
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
            Assert.True(server.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitOnResourceWithoutLifetimeStillRequiresItsExplicitParentWait(bool waitForStart)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var server = builder.AddExecutable("server", "unused", ".").WithSlices("backend");
        var child = builder.AddResource(new ChildWithoutLifetime("child", server.Resource));
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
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
        builder.Configuration["Aspire:Slice"] = "frontend";
        var target = builder.AddRedis("target").WithSlices("backend");
        var redirect = builder.AddRedis("redirect").WithSlices("frontend")
            .WithConnectionStringRedirection(target.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend").WithReference(redirect);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, target.Resource, "frontend --reference--> redirect --redirect--> target");
    }

    [Fact]
    public async Task OptionalReferenceDoesNotRemoveRequiredConnectionStringRedirection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var target = builder.AddRedis("target").WithSlices("backend");
        var redirect = builder.AddRedis("redirect").WithSlices("frontend")
            .WithOptionalSliceReference(target)
            .WithConnectionStringRedirection(target.Resource);
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend").WithReference(redirect);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, target.Resource, "frontend --reference--> redirect --redirect--> target");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitStartBlockerIsNotReportedAsExcluded(bool wait)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var dependency = builder.AddExecutable("dependency", "unused", ".")
            .WithSlices("frontend").WithExplicitStart();
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend").WithReferenceRelationship(dependency);
        if (wait)
        {
            frontend.WaitFor(dependency);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, dependency.Resource, $"frontend --{(wait ? "reference/health wait" : "reference")}--> dependency", excluded: false);
    }

    [Fact]
    public async Task TransitiveBlockerReportsTheFullPathFromTheDependentRoot()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddExecutable("database", "unused", ".").WithSlices("backend");
        var api = builder.AddExecutable("api", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(database);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, database.Resource, "frontend --reference--> api --reference--> database");
    }

    [Fact]
    public async Task PathDistinguishesAnOptionalReferenceFromARequiredWait()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var target = builder.AddExecutable("target", "unused", ".").WithSlices("backend");
        var api = builder.AddExecutable("api", "unused", ".")
            .WithSlices("frontend")
            .WithOptionalSliceReference(target)
            .WaitFor(target);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, target.Resource, "frontend --reference--> api --health wait--> target");
    }

    [Fact]
    public async Task PathIncludesThePassiveDependencyAndItsLifetimeOwner()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var cache = builder.AddExecutable("cache", "unused", ".").WithSlices("backend");
        var server = builder.AddPostgres("server")
            .WithSlices("frontend")
            .WithReferenceRelationship(cache);
        var database = server.AddDatabase("database");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReference(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, cache.Resource, "frontend --reference--> database --lifetime owner--> server --reference--> cache");
    }

    [Fact]
    public async Task ReferenceCyclesStillReportTheReachableMissingDependency()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var api = builder.AddExecutable("api", "unused", ".").WithSlices("frontend");
        var database = builder.AddExecutable("database", "unused", ".").WithSlices("backend");
        frontend.WithReferenceRelationship(api);
        api.WithReferenceRelationship(frontend).WithReferenceRelationship(database);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        AssertBlockedBy(frontend.Resource, database.Resource, "frontend --reference--> api --reference--> database");
    }

    [Fact]
    public async Task SharedPathsAndCycleReportTheMissingEdgeWithoutEvaluatingCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var left = builder.AddExecutable("left", "unused", ".").WithSlices("frontend");
        var right = builder.AddExecutable("right", "unused", ".").WithSlices("frontend");
        var shared = builder.AddExecutable("shared", "unused", ".").WithSlices("frontend");
        var missing = builder.AddExecutable("missing", "unused", ".").WithSlices("backend");
        frontend.WithReferenceRelationship(left).WithReferenceRelationship(right);
        left.WithReferenceRelationship(shared);
        shared.WithReferenceRelationship(left);
        right.WithReferenceRelationship(shared).WithReferenceRelationship(missing);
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

        AssertBlockedBy(frontend.Resource, missing.Resource, "frontend --reference--> right --reference--> missing");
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
        builder.Configuration["Aspire:Slice"] = "frontend";
        var parent = builder.AddExecutable("parent", "unused", ".").WithSlices("frontend");
        var first = builder.AddResource(new ChildWithoutLifetime("first", parent.Resource)).WithSlices("frontend");
        var second = builder.AddResource(new ChildWithoutLifetime("second", first.Resource)).WithSlices("frontend");
        first.Resource.Parent = second.Resource;
        builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithReferenceRelationship(first);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("circular structural parent chain", exception.Message, StringComparison.OrdinalIgnoreCase);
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
