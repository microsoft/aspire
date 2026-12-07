// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.Collections;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Tracks the resource images sent on one WatchResources stream so each distinct image is sent only once,
/// and splits the images that still have to be sent into messages of bounded size.
/// </summary>
/// <remarks>
/// A new table must be used for every stream: the client discards its table when it reconnects, and keys are
/// only meaningful within the stream that defined them. Keys are sequential rather than content hashes so that
/// two different images can never share a key.
/// </remarks>
internal sealed class ResourceIconTable
{
    /// <summary>
    /// The most image data, in characters, that one message may carry unless a single image is larger.
    /// </summary>
    /// <remarks>
    /// The dashboard rejects messages over 16 MiB, which fails the whole resource subscription. Sending each image
    /// once isn't enough to stay under that: around 49 resources with distinct maximum-size images (~350 KB each
    /// as data URIs) exceed it in the initial snapshot. 4 MiB keeps image-only messages far below the limit and
    /// leaves most of it to the resources themselves. Data URIs are ASCII, so characters equal bytes on the wire.
    /// </remarks>
    internal const int MaxIconCharsPerMessage = 4 * 1024 * 1024;

    private readonly Dictionary<string, string> _keysByData = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, string>> _pendingIcons = [];

    /// <summary>
    /// Gets the key for <paramref name="data"/>. The first time an image is used on the stream it is queued
    /// until <see cref="TakePendingIcons"/> assigns it to a message.
    /// </summary>
    public string GetKey(string data)
    {
        if (!_keysByData.TryGetValue(data, out var key))
        {
            key = _keysByData.Count.ToString(CultureInfo.InvariantCulture);
            _keysByData.Add(data, key);
            _pendingIcons.Add(new(key, data));
        }

        return key;
    }

    /// <summary>
    /// Moves the queued images into <paramref name="messageIcons"/>, the <c>icons</c> table of the message whose
    /// resources reference them.
    /// </summary>
    /// <returns>
    /// Image-only messages holding the images that didn't fit. They must be written to the stream, in order,
    /// before the message that owns <paramref name="messageIcons"/> so every key is defined before it is used.
    /// </returns>
    public IReadOnlyList<WatchResourcesChanges> TakePendingIcons(MapField<string, string> messageIcons)
    {
        List<WatchResourcesChanges>? precedingMessages = null;
        var batch = new WatchResourcesChanges();
        var batchChars = 0;

        foreach (var (key, data) in _pendingIcons)
        {
            // A batch always takes at least one image, so an image over the limit still gets sent, on its own.
            if (batch.Icons.Count > 0 && batchChars + data.Length > MaxIconCharsPerMessage)
            {
                (precedingMessages ??= []).Add(batch);
                batch = new WatchResourcesChanges();
                batchChars = 0;
            }

            batch.Icons.Add(key, data);
            batchChars += data.Length;
        }

        _pendingIcons.Clear();

        // The last batch travels with the resources. In the common case it is the only one.
        messageIcons.Add(batch.Icons);

        return precedingMessages ?? [];
    }
}
