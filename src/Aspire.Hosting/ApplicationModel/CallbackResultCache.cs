// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Holds the cached results of a callback annotation, one for each resource the callback was evaluated for.
/// </summary>
/// <typeparam name="TResult">The type of the result produced by the callback.</typeparam>
internal sealed class CallbackResultCache<TResult>
{
    // One annotation instance can be attached to several resources, and its result holds what the earlier callbacks of
    // the resource it was evaluated for produced. Reusing that result for another resource would copy the other
    // resource's arguments or environment variables (including secrets) into it, so each resource gets its own entry.
    // Resources are compared by reference so that an object which replaces a resource never reuses another object's
    // result.
    private readonly Dictionary<IResource, Task<TResult>> _results = new(ReferenceEqualityComparer.Instance);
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
            if (!_results.TryGetValue(resource, out var result))
            {
                result = evaluate();
                _results[resource] = result;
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
