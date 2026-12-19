// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Holds the cached results of a callback annotation, one for each resource the callback was evaluated for, without
/// keeping those resources alive.
/// </summary>
/// <typeparam name="TResult">The type of the result produced by the callback.</typeparam>
internal sealed class CallbackResultCache<TResult>
{
    // One annotation instance can be attached to several resources, and its result holds what the earlier callbacks of
    // the resource it was evaluated for produced. Reusing that result for another resource would copy the other
    // resource's arguments or environment variables (including secrets) into it, so each resource gets its own entry.
    //
    // The entries are in a ConditionalWeakTable, which:
    // - compares resources by reference, so an object that replaces a resource never reuses another object's result;
    // - doesn't keep a resource alive, and drops its entry once nothing else references it. An annotation instance can
    //   outlive the resources it was evaluated for, for example when code keeps one and attaches it to the resources of
    //   several AppHosts, so the cache must not keep a disposed AppHost's resources and their values in memory. A
    //   dictionary keyed by weak references wouldn't do that: a cached value can reference its own resource (through an
    //   EndpointReference, for example), and would keep it alive. A ConditionalWeakTable value doesn't keep its key
    //   alive.
    // See https://learn.microsoft.com/dotnet/api/system.runtime.compilerservices.conditionalweaktable-2.
    private readonly ConditionalWeakTable<IResource, Task<TResult>> _results = new();
    private readonly object _lock = new();

    /// <summary>
    /// Returns the result cached for <paramref name="resource"/>, or starts <paramref name="evaluate"/> and caches its
    /// task when there is none.
    /// </summary>
    public Task<TResult> GetOrAdd(IResource resource, Func<Task<TResult>> evaluate)
    {
        lock (_lock)
        {
            // The evaluation starts inside the lock so that concurrent evaluations for one resource share one task.
            // ConditionalWeakTable.GetValue can't replace the lock: when it's called concurrently for one key, it can
            // call its factory more than once, which would run the callback more than once.
            if (!_results.TryGetValue(resource, out var result))
            {
                result = evaluate();
                _results.AddOrUpdate(resource, result);
            }

            return result;
        }
    }

    /// <summary>
    /// Gets the result cached for <paramref name="resource"/> without starting an evaluation.
    /// </summary>
    public bool TryGet(IResource resource, [NotNullWhen(true)] out Task<TResult>? result)
    {
        lock (_lock)
        {
            return _results.TryGetValue(resource, out result);
        }
    }

    /// <summary>
    /// Removes the result cached for <paramref name="resource"/>. Results cached for other resources are kept.
    /// </summary>
    public void Forget(IResource resource)
    {
        lock (_lock)
        {
            _results.Remove(resource);
        }
    }
}
