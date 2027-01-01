// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dotnet.Watch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class SharedQueryCacheTests
{
    [Fact]
    public async Task CallersShareOneRunAndKeepItsResult()
    {
        var cache = new SharedQueryCache<string>(StringComparer.Ordinal);
        var runs = 0;
        var result = new TaskCompletionSource<string>();
        Task<string> Query()
        {
            Interlocked.Increment(ref runs);
            return result.Task;
        }

        var first = cache.GetAsync("key", Query, CancellationToken.None);
        var second = cache.GetAsync("key", Query, CancellationToken.None);
        result.SetResult("value");

        Assert.Equal("value", await first);
        Assert.Equal("value", await second);
        Assert.Equal("value", await cache.GetAsync("key", Query, CancellationToken.None));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task ForgettingAResultStartsOneNewRunAndKeepsANewerResult()
    {
        var cache = new SharedQueryCache<string>(StringComparer.Ordinal);
        await cache.GetAsync("other", static () => Task.FromResult("other"), CancellationToken.None);
        var old = await cache.GetAsync("key", static () => Task.FromResult("old"), CancellationToken.None);

        cache.Forget("key", old);
        var current = await cache.GetAsync("key", static () => Task.FromResult("new"), CancellationToken.None);

        // Another caller that still holds the old result must not discard what replaced it.
        cache.Forget("key", old);
        cache.Forget("missing", old);

        Assert.Equal("new", current);
        Assert.Equal("new", await cache.GetAsync("key", static () => throw new InvalidOperationException("Another run started."), CancellationToken.None));
        Assert.Equal("other", await cache.GetAsync("other", static () => throw new InvalidOperationException("Another run started."), CancellationToken.None));
    }

    [Fact]
    public async Task ACallersCancellationStopsOnlyItsOwnWait()
    {
        var cache = new SharedQueryCache<string>(StringComparer.Ordinal);
        var result = new TaskCompletionSource<string>();
        using var cancellation = new CancellationTokenSource();

        var canceled = cache.GetAsync("key", () => result.Task, cancellation.Token);
        var waiting = cache.GetAsync("key", static () => throw new InvalidOperationException("A second run started."), CancellationToken.None);
        cancellation.Cancel();
        result.SetResult("value");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal("value", await waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatEndsWithoutAResultAfterItsCallersStoppedWaitingIsNotKept(bool canceled)
    {
        var cache = new SharedQueryCache<string>(StringComparer.Ordinal);
        var run = new TaskCompletionSource<string>();
        using var cancellation = new CancellationTokenSource();

        var wait = cache.GetAsync("key", () => run.Task, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        await EndOnAThreadWithoutASynchronizationContextAsync(() =>
        {
            if (canceled)
            {
                run.SetCanceled();
            }
            else
            {
                run.SetException(new InvalidOperationException("The query failed."));
            }
        });

        Assert.Equal("value", await cache.GetAsync("key", static () => Task.FromResult("value"), CancellationToken.None));
    }

    [Fact]
    public async Task AFailureThatNoCallerWaitsForIsObserved()
    {
        // Only this test's failure counts: other tests in the process can leave unobserved faulted tasks too.
        var unobserved = new List<Exception>();
        void Handler(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(static ex => ex is InvalidOperationException { Message: "The orphaned query failed." }))
            {
                unobserved.Add(e.Exception);
                e.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += Handler;
        try
        {
            // A separate method, so that no reference on this stack keeps the failed run alive when the collector runs.
            await FailAfterTheCallerStoppedWaitingAsync();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Handler;
        }

        Assert.Empty(unobserved);

        static async Task FailAfterTheCallerStoppedWaitingAsync()
        {
            var cache = new SharedQueryCache<string>(StringComparer.Ordinal);
            var run = new TaskCompletionSource<string>();
            using var cancellation = new CancellationTokenSource();

            var wait = cache.GetAsync("key", () => run.Task, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            await EndOnAThreadWithoutASynchronizationContextAsync(() => run.SetException(new InvalidOperationException("The orphaned query failed.")));
        }
    }

    [Fact]
    public async Task ARunThatFailsWhileCallersWaitIsRetriedByTheNextCaller()
    {
        var cache = new SharedQueryCache<string>(StringComparer.Ordinal);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.GetAsync("key", static () => Task.FromException<string>(new InvalidOperationException("The query failed.")), CancellationToken.None));

        Assert.Equal("The query failed.", failure.Message);
        Assert.Equal("value", await cache.GetAsync("key", static () => Task.FromResult("value"), CancellationToken.None));
    }

    // Ends a run where its continuations, which remove a failed run from the cache, run before the end returns: a thread
    // with a synchronization context, such as a test runner's, would queue them instead.
    private static Task EndOnAThreadWithoutASynchronizationContextAsync(Action end) => Task.Run(end);
}
