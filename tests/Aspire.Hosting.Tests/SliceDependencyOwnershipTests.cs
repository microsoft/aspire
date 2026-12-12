// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class SliceDependencyOwnershipTests
{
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
            server.WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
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
}
