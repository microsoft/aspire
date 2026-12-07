// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Tracks the resource images sent on one WatchResources stream so each distinct image is sent only once,
/// and splits the images that still have to be sent into messages of bounded size.
/// </summary>
/// <remarks>
/// A new table must be used for every stream: the client discards its table when it reconnects, and keys are
/// only meaningful within the stream that defined them. Keys are sequential rather than content hashes so that
/// two different images can never share a key.
/// <para>
/// An image is only kept while a resource on the stream uses it. Without that, a long-lived stream whose resources
/// keep changing images would retain every image it ever sent. The dashboard applies the same rule to its copy of
/// the table, so an image that is released and later used again is sent again under a new key.
/// </para>
/// </remarks>
internal sealed class ResourceIconTable(ILogger logger)
{
    /// <summary>
    /// The most image data, in characters, that one message may carry. A single image over this is not sent.
    /// </summary>
    /// <remarks>
    /// The dashboard rejects messages over 16 MiB, which fails the whole resource subscription. Sending each image
    /// once isn't enough to stay under that: around 49 resources with distinct maximum-size images (~350 KB each
    /// as data URIs) exceed it in the initial snapshot. 4 MiB keeps image-only messages far below the limit and
    /// leaves most of it to the resources themselves. Data URIs are ASCII, so characters equal bytes on the wire.
    /// </remarks>
    internal const int MaxIconCharsPerMessage = 4 * 1024 * 1024;

    private readonly Dictionary<string, IconEntry> _entriesByData = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _dataByResourceName = new(StringComparers.ResourceName);
    private readonly List<KeyValuePair<string, string>> _pendingIcons = [];
    private readonly HashSet<string> _oversizedResourceNames = new(StringComparers.ResourceName);
    private long _nextKey;

    /// <summary>
    /// Gets the number of distinct images currently used by the resources on the stream.
    /// </summary>
    internal int Count => _entriesByData.Count;

    /// <summary>
    /// Records that <paramref name="resourceName"/> now uses the image <paramref name="data"/> and gets its key.
    /// An image that no resource on the stream is using yet is queued until <see cref="TakePendingIcons"/>
    /// assigns it to a message.
    /// </summary>
    /// <returns>
    /// The key, or <see langword="null"/> when the image is too large to send. The resource is then sent without
    /// an image and the dashboard shows its default icon.
    /// </returns>
    public string? GetKey(string resourceName, string data)
    {
        // WithResourceIcon limits image files to 256 KiB, but IconData can also be set directly on the annotation
        // or the snapshot. An image over the dashboard's 16 MiB receive limit would fail the whole resource
        // subscription, on every retry, so only this resource's image is given up.
        if (data.Length > MaxIconCharsPerMessage)
        {
            ReleaseImage(resourceName);

            // Resources are republished often. Warn once per resource rather than on every update.
            if (_oversizedResourceNames.Add(resourceName))
            {
                logger.LogWarning(
                    "The icon image of resource '{ResourceName}' is {Length} characters as a data URI, which is over the {MaxLength} character limit. The resource is shown with its default icon.",
                    resourceName,
                    data.Length,
                    MaxIconCharsPerMessage);
            }

            return null;
        }

        _oversizedResourceNames.Remove(resourceName);

        if (_dataByResourceName.TryGetValue(resourceName, out var previousData))
        {
            if (string.Equals(previousData, data, StringComparison.Ordinal))
            {
                return _entriesByData[data].Key;
            }

            ReleaseImage(resourceName);
        }

        if (!_entriesByData.TryGetValue(data, out var entry))
        {
            // Never reuse a key: the dashboard may still hold a released key's image until it has processed the
            // message that stops using it.
            entry = new IconEntry((_nextKey++).ToString(CultureInfo.InvariantCulture));
            _entriesByData.Add(data, entry);
            _pendingIcons.Add(new(entry.Key, data));
        }

        entry.ResourceCount++;
        _dataByResourceName[resourceName] = data;

        return entry.Key;
    }

    /// <summary>
    /// Records that <paramref name="resourceName"/> no longer uses an image, because it was deleted or updated
    /// to not have one. The image is forgotten when no other resource on the stream uses it.
    /// </summary>
    public void Release(string resourceName)
    {
        ReleaseImage(resourceName);
        _oversizedResourceNames.Remove(resourceName);
    }

    private void ReleaseImage(string resourceName)
    {
        if (!_dataByResourceName.Remove(resourceName, out var data))
        {
            return;
        }

        var entry = _entriesByData[data];
        if (--entry.ResourceCount == 0)
        {
            // If the image is still pending it stays queued: an earlier change in the message being built
            // references its key, so it must still be sent.
            _entriesByData.Remove(data);
        }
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
            // No single image is over the limit, so the count check only stops an empty batch being emitted.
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

    private sealed class IconEntry(string key)
    {
        public string Key { get; } = key;

        public int ResourceCount { get; set; }
    }
}
