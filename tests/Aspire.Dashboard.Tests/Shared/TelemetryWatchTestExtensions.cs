// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using Aspire.Dashboard.Otlp.Storage;

namespace Aspire.Dashboard.Tests;

internal static class TelemetryWatchTestExtensions
{
    /// <summary>
    /// Gets the watch, reads it and disposes it when enumeration ends.
    /// </summary>
    public static async IAsyncEnumerable<T> ReadAllAsync<T>(this Task<TelemetryWatch<T>> getWatch, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var watch = await getWatch;
        await foreach (var item in watch.Items.WithCancellation(cancellationToken))
        {
            yield return item;
        }
    }
}
