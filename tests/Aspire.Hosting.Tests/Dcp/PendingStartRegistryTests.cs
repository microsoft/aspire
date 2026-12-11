// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dcp;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Hosting.Tests.Dcp;

[Trait("Partition", "4")]
public class PendingStartRegistryTests
{
    [Fact]
    public async Task CancelingEveryReplicaOfAGroupCancelsTheGroupsWait()
    {
        // Replicas that start together share one wait. Canceling one only takes it out of the group's start.
        var registry = new PendingStartRegistry();
        using var group = registry.Begin(["app-a", "app-b"], CancellationToken.None);

        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app-a", stopsObject: false, out var firstGroups, out _, out _));
        Assert.Empty(firstGroups);
        Assert.False(group.Token.IsCancellationRequested);

        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app-b", stopsObject: false, out var lastGroups, out var unwound, out _));
        Assert.Same(group, Assert.Single(lastGroups));
        group.Cancel();

        Assert.True(group.Token.IsCancellationRequested);
        Assert.False(group.TryCommit("app-a"));
        Assert.False(group.TryCommit("app-b"));
        Assert.True(registry.IsCanceled("app-a"));
        Assert.True(registry.IsCanceled("app-b"));
        Assert.False(unwound.IsCompleted);
        group.Dispose();
        await unwound.DefaultTimeout();
    }

    [Fact]
    public void StopAfterTheStartReachedDcpFindsSomethingToStop()
    {
        var registry = new PendingStartRegistry();
        using var start = registry.Begin(["app"], CancellationToken.None);
        Assert.True(start.TryCommit("app"));

        Assert.Equal(PendingStartCancellation.Committed, registry.Cancel("app", stopsObject: false, out var groups, out _, out _));

        Assert.Empty(groups);
        Assert.False(registry.IsCanceled("app"));
        Assert.True(registry.HasObject("app"));
    }

    [Fact]
    public void StopOfAnExplicitStartObjectFindsSomethingToStop()
    {
        // The first start of an explicit-start persistent resource starts the object that the AppHost created without
        // starting it, and DCP may have found that resource already running. Only DCP knows, so the Stop stops the object.
        var registry = new PendingStartRegistry();
        registry.ObjectCreated("app");
        using var start = registry.Begin(["app"], CancellationToken.None);

        Assert.Equal(PendingStartCancellation.Committed, registry.Cancel("app", stopsObject: true, out var groups, out _, out _));

        Assert.Same(start, Assert.Single(groups));
        Assert.False(start.TryEndCanceled("app"));
        Assert.False(registry.IsCanceled("app"));
    }

    [Fact]
    public void StopOfAStartQueuedBehindALaunchedObjectStopsThatObject()
    {
        // A start reached DCP and ended, so its object runs. A queued start (for example, a Start command that waited for
        // the AppHost's startup of the instance) would replace that object, but hasn't begun to delete it: canceling the
        // queued start alone would leave the object running.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        using var queued = registry.Begin(["app"], CancellationToken.None);

        Assert.Equal(PendingStartCancellation.Committed, registry.Cancel("app", stopsObject: false, out var groups, out _, out var replacement));

        Assert.Null(replacement);
        Assert.Same(queued, Assert.Single(groups));
        Assert.False(queued.TryEndCanceled("app"));
        Assert.False(registry.IsCanceled("app"));
    }

    [Fact]
    public void StopOfAStartThatBeganToReplaceTheLaunchedObjectCancelsTheStart()
    {
        // A Stop doesn't interrupt the deletion of the object that the start replaces, so nothing runs once it completes.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        using var replacing = registry.Begin(["app"], CancellationToken.None);
        using var deletion = BeginDeletion(replacing, "app");

        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out var replacement));
        Assert.NotNull(replacement);
        deletion.Complete();

        Assert.False(replacement.LeftObjectToStop());
        Assert.True(replacing.TryEndCanceled("app"));
        Assert.True(registry.IsCanceled("app"));
    }

    [Fact]
    public void AnObjectThatACanceledStartFailedToDeleteIsLeftToANewerStartInProgress()
    {
        // The Stop stops the object that the canceled start failed to delete, unless a newer start of the instance is in
        // progress: that start replaces the object. One whose caller gave up before it deleted the object doesn't.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        var canceled = registry.Begin(["app"], CancellationToken.None);
        var deletion = BeginDeletion(canceled, "app");
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out var replacement));
        Assert.NotNull(replacement);
        using var caller = new CancellationTokenSource();
        var newer = registry.Begin(["app"], caller.Token);
        // The canceled start's deletion fails, and the canceled start ends.
        deletion.Dispose();
        canceled.Dispose();

        Assert.False(replacement.LeftObjectToStop());
        caller.Cancel();
        Assert.False(newer.TryEndCanceled("app"));
        newer.Dispose();
        Assert.True(replacement.LeftObjectToStop());
    }

    [Fact]
    public void AnObjectThatACanceledStartFailedToDeleteIsLeftToANewerStartThatReplacedIt()
    {
        // The newer start deleted the object, reached DCP and ended: the object that the instance has now is its own.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        var canceled = registry.Begin(["app"], CancellationToken.None);
        var deletion = BeginDeletion(canceled, "app");
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out var replacement));
        Assert.NotNull(replacement);
        deletion.Dispose();
        canceled.Dispose();
        using (var newer = registry.Begin(["app"], CancellationToken.None))
        {
            using (var replaced = BeginDeletion(newer, "app"))
            {
                replaced.Complete();
            }
            Assert.True(newer.TryCommit("app"));
        }

        Assert.True(registry.IsLaunched("app"));
        Assert.False(replacement.LeftObjectToStop());
    }

    [Fact]
    public void AStartWhoseCallerGaveUpBeforeItReplacedTheLaunchedObjectLeavesTheStateToThatObject()
    {
        // The object that an earlier start launched still runs, so the instance didn't become not started.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        using var caller = new CancellationTokenSource();
        using var queued = registry.Begin(["app"], caller.Token);
        caller.Cancel();

        Assert.False(queued.TryEndCanceled("app"));
        Assert.False(registry.IsCanceled("app"));
    }

    [Fact]
    public void AStartCanceledWhileItReplacedWhatTheStartsBeforeItLaunchedReportsThatTheInstanceDidNotStart()
    {
        // A Start command began while the AppHost's startup of the instance was in progress, and waited for it. The startup
        // reached DCP, then the Start took the instance's lock, and a Stop canceled it while it deleted the startup's
        // object. That commit was before the Start's turn, so it doesn't mean that another start determines the state.
        var registry = new PendingStartRegistry();
        using var queued = registry.Begin(["app"], CancellationToken.None);
        using (var startup = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(startup.TryCommit("app"));
        }
        queued.HoldsInstanceLock("app");
        using (var deletion = BeginDeletion(queued, "app"))
        {
            Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out _));
            deletion.Complete();
        }

        Assert.True(queued.TryEndCanceled("app"));
        Assert.True(registry.IsCanceled("app"));
    }

    [Fact]
    public void AStartCanceledBeforeANewerStartFailedLeavesTheStateToTheNewerStart()
    {
        // The canceled start releases the instance's lock before it ends. A newer start can take the lock, fail before it
        // reaches DCP, and end first; its failure is the instance's state, not the earlier start's cancellation.
        var registry = new PendingStartRegistry();
        using var canceled = registry.Begin(["app"], CancellationToken.None);
        canceled.HoldsInstanceLock("app");
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out _));
        using (var failed = registry.Begin(["app"], CancellationToken.None))
        {
            failed.HoldsInstanceLock("app");
        }

        Assert.False(canceled.TryEndCanceled("app"));
        Assert.False(registry.IsCanceled("app"));
    }

    [Fact]
    public void AStartCanceledWhileItWaitedLeavesTheStateToAStartThatTookTheLockMeanwhile()
    {
        var registry = new PendingStartRegistry();
        using var waiting = registry.Begin(["app"], CancellationToken.None);
        using (var failed = registry.Begin(["app"], CancellationToken.None))
        {
            failed.HoldsInstanceLock("app");
        }
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out _));

        Assert.False(waiting.TryEndCanceled("app"));
    }

    [Fact]
    public void StartsWhoseCallersAllGaveUpReportThatTheInstanceDidNotStart()
    {
        // Neither start reached DCP, so whichever ends first mustn't leave the state to the other one.
        var registry = new PendingStartRegistry();
        using var firstCaller = new CancellationTokenSource();
        using var secondCaller = new CancellationTokenSource();
        using var first = registry.Begin(["app"], firstCaller.Token);
        using var second = registry.Begin(["app"], secondCaller.Token);
        firstCaller.Cancel();
        secondCaller.Cancel();

        Assert.True(first.TryEndCanceled("app"));
        Assert.True(second.TryEndCanceled("app"));
        Assert.True(registry.IsCanceled("app"));
    }

    [Fact]
    public void ANewStartClearsTheCancellationOfAnEarlierOne()
    {
        var registry = new PendingStartRegistry();
        using (var canceled = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out _));
            Assert.True(canceled.TryEndCanceled("app"));
        }
        Assert.True(registry.IsCanceled("app"));

        using var newer = registry.Begin(["app"], CancellationToken.None);

        Assert.False(registry.IsCanceled("app"));
        Assert.Equal(PendingStartCancellation.None, registry.Cancel("other", stopsObject: false, out _, out _, out _));
    }

    [Fact]
    public void AGroupKeepsAStoppedReplicaCanceledAfterANewerStartOfItBegins()
    {
        // For example, the Start of a Restart: the replica's newer start isn't canceled, but the replicas that started
        // together with it still leave it out of their wait.
        var registry = new PendingStartRegistry();
        using var group = registry.Begin(["app-a", "app-b"], CancellationToken.None);
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app-a", stopsObject: false, out _, out _, out _));

        using var restart = registry.Begin(["app-a"], CancellationToken.None);

        Assert.False(registry.IsCanceled("app-a"));
        Assert.False(restart.IsCanceled("app-a"));
        Assert.True(group.IsCanceled("app-a"));
        Assert.False(group.IsCanceled("app-b"));
        Assert.False(group.IsCanceled("other"));
    }

    [Fact]
    public void StopBeforeTheStartupBeginsAStartCancelsItInAdvance()
    {
        // Resources are visible, and can be stopped, before the AppHost's startup begins to start them.
        var registry = new PendingStartRegistry();
        registry.AwaitStartup(["app-a", "app-b", "single"]);

        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app-a", stopsObject: false, out var groups, out var unwound, out _));
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("single", stopsObject: false, out _, out _, out _));

        Assert.Empty(groups);
        Assert.True(unwound.IsCompleted);
        Assert.True(registry.IsCanceled("app-a"));
        using var replicas = registry.BeginStartup(["app-a", "app-b"], CancellationToken.None);
        Assert.False(replicas.Token.IsCancellationRequested);
        Assert.False(replicas.TryCommit("app-a"));
        Assert.True(replicas.TryCommit("app-b"));
        Assert.True(registry.IsCanceled("app-a"));
        using var single = registry.BeginStartup(["single"], CancellationToken.None);
        Assert.True(single.Token.IsCancellationRequested);
        Assert.False(single.TryCommit("single"));
    }

    [Fact]
    public void StopBeforeTheStartupBeginsAStartCancelsAQueuedStartAndTheStartupsStart()
    {
        // A Start command waits for the AppHost's startup of the instance. Canceling only the queued start would leave the
        // startup to start the instance.
        var registry = new PendingStartRegistry();
        registry.AwaitStartup(["app"]);
        using var queued = registry.Begin(["app"], CancellationToken.None);

        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out var groups, out _, out _));

        Assert.Same(queued, Assert.Single(groups));
        using var startup = registry.BeginStartup(["app"], CancellationToken.None);
        Assert.False(startup.TryCommit("app"));
    }

    [Fact]
    public void StartBeforeTheStartupBeginsAStartSupersedesAnEarlierStop()
    {
        var registry = new PendingStartRegistry();
        registry.AwaitStartup(["app"]);
        Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app", stopsObject: false, out _, out _, out _));

        using var queued = registry.Begin(["app"], CancellationToken.None);

        Assert.False(registry.IsCanceled("app"));
        using var startup = registry.BeginStartup(["app"], CancellationToken.None);
        Assert.True(startup.TryCommit("app"));
    }

    [Fact]
    public void AStartThatAStopCanceledDoesNotBeginToReplaceTheLaunchedObject()
    {
        // The Stop found the launched object to stop when it canceled the start, so the start must leave the object.
        var registry = new PendingStartRegistry();
        using (var launched = registry.Begin(["app"], CancellationToken.None))
        {
            Assert.True(launched.TryCommit("app"));
        }
        using var queued = registry.Begin(["app"], CancellationToken.None);
        Assert.Equal(PendingStartCancellation.Committed, registry.Cancel("app", stopsObject: false, out _, out _, out _));

        Assert.Null(queued.TryBeginDeletion("app"));
        Assert.True(registry.IsLaunched("app"));
    }

    [Fact]
    public void AStartReportsTheMostRecentStartOfInstancesThatItDoesNotStart()
    {
        // A replica that a Stop left NotStarted stays out of a later start of its sibling.
        var registry = new PendingStartRegistry();
        using (var startup = registry.Begin(["app-a", "app-b"], CancellationToken.None))
        {
            Assert.Equal(PendingStartCancellation.Canceled, registry.Cancel("app-b", stopsObject: false, out _, out _, out _));
            Assert.True(startup.TryEndCanceled("app-b"));
            Assert.True(startup.TryCommit("app-a"));
        }

        using var restart = registry.Begin(["app-a"], CancellationToken.None);

        Assert.False(restart.IsStartCanceled("app-a"));
        Assert.True(restart.IsStartCanceled("app-b"));
        Assert.False(restart.IsCanceled("app-b"));
    }

    [Fact]
    public void AStartupThatEndsWithoutBeginningAStartDoesNotCancelLaterStarts()
    {
        // For example, the startup failed before it began the start. A Stop of the instance once a Start made it run must
        // stop it, not report that its start was canceled.
        var registry = new PendingStartRegistry();
        registry.AwaitStartup(["app"]);

        registry.EndStartup(["app"]);

        Assert.Equal(PendingStartCancellation.None, registry.Cancel("app", stopsObject: false, out _, out _, out _));
        Assert.False(registry.IsCanceled("app"));
    }

    [Fact]
    public void AStartWhoseCallerGaveUpBeforeTheStartupLeavesTheStateToTheStartup()
    {
        // The AppHost's startup will still start the instance.
        var registry = new PendingStartRegistry();
        registry.AwaitStartup(["app"]);
        using var caller = new CancellationTokenSource();
        using var queued = registry.Begin(["app"], caller.Token);
        caller.Cancel();

        Assert.False(queued.TryEndCanceled("app"));
        Assert.False(registry.IsCanceled("app"));
    }

    private static ObjectDeletion BeginDeletion(PendingStartGroup start, string dcpResourceName) =>
        Assert.IsType<ObjectDeletion>(start.TryBeginDeletion(dcpResourceName));
}
