// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents a resource annotation whose callback should be evaluated at most once for each resource,
/// with the result cached for subsequent retrievals.
/// </summary>
/// <typeparam name="TContext">The type of the context passed to the callback.</typeparam>
/// <typeparam name="TResult">The type of the result produced by the callback.</typeparam>
/// <remarks>
/// The same annotation instance can be attached to several resources. A result holds what the earlier callbacks of the
/// resource it was evaluated for produced, and can depend on that resource, so it's never reused for another resource.
/// A cached result doesn't keep its resource alive, so an annotation instance that outlives the resources it was
/// evaluated for doesn't keep them, or their results, in memory.
/// </remarks>
internal interface ICallbackResourceAnnotation<TContext, TResult>
{
    /// <summary>
    /// Evaluates the callback for the resource of <paramref name="context"/> if it has not been evaluated for that
    /// resource yet, caching the result. Subsequent calls for the same resource return the cached result regardless of
    /// the rest of the context passed.
    /// </summary>
    /// <param name="context">
    /// The context for the callback evaluation. It must be associated with a resource. Only used on the first call for
    /// that resource.
    /// </param>
    /// <returns>The cached result of the callback evaluation for the resource.</returns>
    /// <exception cref="InvalidOperationException">The context is not associated with a resource.</exception>
    Task<TResult> EvaluateOnceAsync(TContext context);

    /// <summary>
    /// Peeks at the callback result already cached for <paramref name="resource"/> without ever executing the callback.
    /// </summary>
    /// <param name="resource">The resource whose cached result to get.</param>
    /// <param name="result">
    /// When this method returns <see langword="true"/>, the task previously produced by
    /// <see cref="EvaluateOnceAsync"/> for <paramref name="resource"/>; otherwise <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a cached result exists for <paramref name="resource"/>; otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// This is a read-only peek: unlike <see cref="EvaluateOnceAsync"/> it never invokes the callback and never
    /// populates the cache. It exists so that read-only consumers (such as <c>aspire describe</c> observing live
    /// resource snapshots) can inspect values that DCP has already resolved without racing DCP's own
    /// cache lifecycle. Invoking the callback from such a consumer would run it with the consumer's cancellation
    /// token and could cache a canceled or faulted task that DCP would later reuse on the resource's execution path.
    /// </remarks>
    bool TryGetCachedResult(IResource resource, out Task<TResult>? result);

    /// <summary>
    /// Clears the result cached for <paramref name="resource"/> so that the next call to <see cref="EvaluateOnceAsync"/>
    /// for that resource will re-execute the callback. Results cached for other resources are kept.
    /// </summary>
    /// <param name="resource">The resource whose cached result to clear.</param>
    /// <remarks>
    /// Use <see cref="ForgetCachedResult"/> when a resource decorated with this callback annotation is restarted.
    /// </remarks>
    void ForgetCachedResult(IResource resource);
}
