// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Shares one run of an asynchronous query per key among its callers and keeps a successful result; a run that fails
/// or is canceled is forgotten when it ends, so the next caller starts a new one.
/// </summary>
internal sealed class SharedQueryCache<TResult>(IEqualityComparer<string> keyComparer) where TResult : class
{
    private readonly ConcurrentDictionary<string, Lazy<Task<TResult>>> _runs = new(keyComparer);

    /// <summary>
    /// Returns the result of the run for <paramref name="key"/>, starting <paramref name="query"/> when there is none.
    /// <paramref name="cancellationToken"/> stops only this caller's wait; the run is shared, so it must end on its own,
    /// for example with a timeout.
    /// </summary>
    public Task<TResult> GetAsync(string key, Func<Task<TResult>> query, CancellationToken cancellationToken) =>
        _runs.GetOrAdd(key, static (key, state) => state.Self.CreateRun(key, state.Query), (Self: this, Query: query))
            .Value
            .WaitAsync(cancellationToken);

    /// <summary>
    /// Forgets <paramref name="result"/>, a result of <see cref="GetAsync"/> for <paramref name="key"/> that turned out to
    /// be out of date, so that the next caller starts a new run. A newer run that another caller started is kept.
    /// </summary>
    public void Forget(string key, TResult result)
    {
        if (_runs.TryGetValue(key, out var run) &&
            run.IsValueCreated &&
            run.Value is { IsCompletedSuccessfully: true } task &&
            ReferenceEquals(task.Result, result))
        {
            _runs.TryRemove(KeyValuePair.Create(key, run));
        }
    }

    private Lazy<Task<TResult>> CreateRun(string key, Func<Task<TResult>> query)
    {
        Lazy<Task<TResult>>? run = null;
        run = new(
            () =>
            {
                var task = RunAsync(key, query, run!);

                // A run that fails after every caller stopped waiting is no longer cached, so nothing else would observe its
                // exception. An unobserved faulted task surfaces on TaskScheduler.UnobservedTaskException, which is a
                // process-wide event an AppHost may treat as fatal.
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return task;
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
        return run;
    }

    private async Task<TResult> RunAsync(string key, Func<Task<TResult>> query, Lazy<Task<TResult>> run)
    {
        try
        {
            return await query().ConfigureAwait(false);
        }
        catch
        {
            // The run removes itself when it fails, rather than a caller that sees the failure: every caller may have stopped
            // waiting by then, and the next one must start a new run, because what failed (a .NET installation or a
            // global.json, for example) can be fixed while the AppHost runs. Only this run's entry is removed, never one
            // that a later caller added.
            _runs.TryRemove(KeyValuePair.Create(key, run));
            throw;
        }
    }
}
