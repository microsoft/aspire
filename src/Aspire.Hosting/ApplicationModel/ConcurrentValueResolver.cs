// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Resolves the values that make up a combined value concurrently.
/// </summary>
/// <remarks>
/// Reading values one at a time hides later blockers. For example, an expression that uses two parameters
/// without values would only report the second parameter as unresolved after the first one is set. Starting
/// every read up front lets each pending value report itself at the same time.
/// </remarks>
internal static class ConcurrentValueResolver
{
    /// <summary>
    /// Resolves every source concurrently and returns the results in source order.
    /// </summary>
    /// <remarks>
    /// When a read fails, the remaining reads are canceled because the combined value can no longer be produced.
    /// The exception thrown is the lowest-index failure that wasn't caused by that cancellation, so the reported
    /// error doesn't depend on which unrelated read happened to finish first.
    /// </remarks>
    public static async ValueTask<TResult[]> ResolveAllAsync<TSource, TResult>(
        IReadOnlyList<TSource> sources,
        Func<TSource, CancellationToken, ValueTask<TResult>> resolve,
        CancellationToken cancellationToken)
    {
        var results = new TResult[sources.Count];
        if (sources.Count == 0)
        {
            return results;
        }

        if (sources.Count == 1)
        {
            results[0] = await resolve(sources[0], cancellationToken).ConfigureAwait(false);
            return results;
        }

        using var failureCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reads = new Task<ReadResult<TResult>>[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            reads[i] = ReadAsync(sources[i], resolve, failureCts);
        }

        // Every read must be awaited before failureCts is disposed, even after a failure is found.
        ExceptionDispatchInfo? firstFailure = null;
        ExceptionDispatchInfo? firstCanceledRead = null;
        for (var i = 0; i < reads.Length; i++)
        {
            var read = await reads[i].ConfigureAwait(false);
            if (read.Failure is null)
            {
                results[i] = read.Value;
            }
            else if (read.CausedCancellation)
            {
                firstFailure ??= read.Failure;
            }
            else
            {
                firstCanceledRead ??= read.Failure;
            }
        }

        // When the caller's token is canceled, no read caused the cancellation, so the
        // lowest-index cancellation exception is reported instead.
        (firstFailure ?? firstCanceledRead)?.Throw();

        return results;
    }

    private static async Task<ReadResult<TResult>> ReadAsync<TSource, TResult>(
        TSource source,
        Func<TSource, CancellationToken, ValueTask<TResult>> resolve,
        CancellationTokenSource failureCts)
    {
        try
        {
            return new(await resolve(source, failureCts.Token).ConfigureAwait(false), Failure: null, CausedCancellation: false);
        }
        catch (Exception ex)
        {
            // A read that fails after cancellation was requested is usually failing because of that
            // cancellation, so it isn't treated as the cause. Concurrent failures that both observe an
            // uncanceled token are both causes; the lowest index wins.
            var causedCancellation = !failureCts.IsCancellationRequested;
            failureCts.Cancel();
            return new(default!, ExceptionDispatchInfo.Capture(ex), causedCancellation);
        }
    }

    private readonly record struct ReadResult<TResult>(TResult Value, ExceptionDispatchInfo? Failure, bool CausedCancellation);
}
