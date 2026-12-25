// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using Aspire.Dashboard.Model;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Tracks the custom resource icons (SVG markup) sent on one WatchResources stream so each distinct icon is sent
/// only once, and splits the icons that still have to be sent into messages of bounded size.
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
    /// The most icon markup, in UTF-8 bytes, that one message may carry.
    /// </summary>
    /// <remarks>
    /// The dashboard rejects messages over 16 MiB, which fails the whole resource subscription. Sending each icon
    /// once isn't enough to stay under that: a few hundred resources with distinct maximum-size icons exceed it in
    /// the initial snapshot. 4 MiB keeps icon-only messages far below the limit and leaves most of it to the
    /// resources themselves.
    /// </remarks>
    internal const int MaxIconBytesPerMessage = 4 * 1024 * 1024;

    private readonly Dictionary<string, IconEntry> _entriesByData = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IconEntry> _entriesByResourceName = new(StringComparers.ResourceName);
    private readonly List<(string Key, string Data, int ByteCount)> _pendingIcons = [];
    private readonly HashSet<string> _oversizedResourceNames = new(StringComparers.ResourceName);
    private long _nextKey;

    /// <summary>
    /// Gets the number of distinct images currently used by the resources on the stream.
    /// </summary>
    internal int Count => _entriesByData.Count;

    /// <summary>
    /// Records that <paramref name="resourceName"/> now uses the image <paramref name="data"/>, or no image when it
    /// is <see langword="null"/>, and gets its key. An image that no resource on the stream is using yet is queued
    /// until <see cref="TakePendingIcons"/> assigns it to a message.
    /// </summary>
    /// <returns>
    /// The key, or <see langword="null"/> when there is no image or it is too large to send. The resource is then
    /// sent without an image and the dashboard shows its default icon.
    /// </returns>
    public string? GetKey(string resourceName, string? data)
    {
        // Resources are republished on every state change, almost always with the same image. Check for that first:
        // the image already passed the size check, and comparing the same string instance is cheap.
        if (_entriesByResourceName.TryGetValue(resourceName, out var current) && string.Equals(current.Data, data, StringComparison.Ordinal))
        {
            return current.Key;
        }

        ReleaseImage(resourceName);
        if (data is null)
        {
            _oversizedResourceNames.Remove(resourceName);
            return null;
        }

        // WithResourceIcon limits SVG files to MaxSvgBytes, but IconSvg can also be set directly on the
        // annotation or the snapshot. Apply the same limit here: the dashboard doesn't render larger icons, and one
        // large enough would exceed its 16 MiB receive limit and fail the whole resource subscription on every retry.
        // UTF-8 never has fewer bytes than UTF-16 chars, so a long string is rejected without counting its bytes.
        var byteCount = data.Length > ResourceIconLimits.MaxSvgBytes ? data.Length : Encoding.UTF8.GetByteCount(data);
        if (byteCount > ResourceIconLimits.MaxSvgBytes)
        {
            // Resources are republished often. Warn once per resource rather than on every update.
            if (_oversizedResourceNames.Add(resourceName))
            {
                logger.LogWarning(
                    "The SVG icon of resource '{ResourceName}' is over the {MaxLength} byte limit. The resource is shown with its default icon.",
                    resourceName,
                    ResourceIconLimits.MaxSvgBytes);
            }

            return null;
        }

        _oversizedResourceNames.Remove(resourceName);

        if (!_entriesByData.TryGetValue(data, out var entry))
        {
            // Never reuse a key: the dashboard may still hold a released key's image until it has processed the
            // message that stops using it.
            entry = new IconEntry((_nextKey++).ToString(CultureInfo.InvariantCulture), data);
            _entriesByData.Add(data, entry);
            _pendingIcons.Add((entry.Key, data, byteCount));
        }

        entry.ResourceCount++;
        _entriesByResourceName[resourceName] = entry;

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
        if (_entriesByResourceName.Remove(resourceName, out var entry) && --entry.ResourceCount == 0)
        {
            // If the image is still pending it stays queued: an earlier change in the message being built
            // references its key, so it must still be sent.
            _entriesByData.Remove(entry.Data);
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
        if (_pendingIcons.Count == 0)
        {
            return [];
        }

        List<WatchResourcesChanges>? precedingMessages = null;
        var batch = new WatchResourcesChanges();
        var batchBytes = 0;

        foreach (var (key, data, byteCount) in _pendingIcons)
        {
            // No single icon is over the limit, so the count check only stops an empty batch being emitted.
            if (batch.Icons.Count > 0 && batchBytes + byteCount > MaxIconBytesPerMessage)
            {
                (precedingMessages ??= []).Add(batch);
                batch = new WatchResourcesChanges();
                batchBytes = 0;
            }

            batch.Icons.Add(key, data);
            batchBytes += byteCount;
        }

        _pendingIcons.Clear();

        // The last batch travels with the resources. In the common case it is the only one.
        messageIcons.Add(batch.Icons);

        return precedingMessages ?? [];
    }

    private sealed class IconEntry(string key, string data)
    {
        public string Key { get; } = key;

        public string Data { get; } = data;

        public int ResourceCount { get; set; }
    }
}
