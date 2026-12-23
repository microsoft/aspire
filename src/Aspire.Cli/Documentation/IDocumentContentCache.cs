// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Documentation;

/// <summary>
/// Interface for caching documentation content with ETag support.
/// </summary>
internal interface IDocumentContentCache
{
    /// <summary>
    /// Gets cached documentation content by key.
    /// </summary>
    /// <param name="key">The cache key (e.g., URL or topic identifier).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The cached content, or null if not found.</returns>
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets documentation content and its ETag in the cache as one entry.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="content">The content to cache.</param>
    /// <param name="etag">The ETag of the content, or null if it has none.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task SetAsync(string key, string content, string? etag, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the cached ETag for a URL.
    /// </summary>
    /// <param name="url">The URL to get the ETag for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The cached ETag, or null if not found.</returns>
    Task<string?> GetETagAsync(string url, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the cached content and ETag for a key.
    /// </summary>
    /// <param name="key">The cache key to invalidate.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task InvalidateAsync(string key, CancellationToken cancellationToken = default);
}
