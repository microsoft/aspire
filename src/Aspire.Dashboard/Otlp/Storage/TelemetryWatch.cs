// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Otlp.Storage;

/// <summary>
/// A telemetry watch whose snapshot query has already completed. <see cref="Items"/> returns the snapshot items followed by
/// new items as they're added. It supports a single reader. Dispose the watch to stop receiving new items.
/// </summary>
/// <typeparam name="T">The type of telemetry item.</typeparam>
public sealed class TelemetryWatch<T>(IAsyncEnumerable<T> items, Action onDispose) : IDisposable
{
    /// <summary>
    /// Gets the snapshot items followed by new items as they're added.
    /// </summary>
    public IAsyncEnumerable<T> Items => items;

    /// <summary>
    /// Creates a watch that converts each item with <paramref name="selector"/>. Disposing the returned watch disposes this watch.
    /// </summary>
    public TelemetryWatch<TResult> Select<TResult>(Func<T, TResult> selector) => new(items.Select(selector), onDispose);

    /// <inheritdoc />
    public void Dispose() => onDispose();
}
