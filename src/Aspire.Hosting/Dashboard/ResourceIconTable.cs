// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Google.Protobuf.Collections;

namespace Aspire.Hosting.Dashboard;

/// <summary>
/// Tracks the resource images sent on one WatchResources stream so each distinct image is sent only once.
/// </summary>
/// <remarks>
/// A new table must be used for every stream: the client discards its table when it reconnects, and keys are
/// only meaningful within the stream that defined them. Keys are sequential rather than content hashes so that
/// two different images can never share a key.
/// </remarks>
internal sealed class ResourceIconTable
{
    private readonly Dictionary<string, string> _keysByData = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the key for <paramref name="data"/>, adding the image to <paramref name="messageIcons"/> the first time it is used on the stream.
    /// </summary>
    public string GetKey(string data, MapField<string, string> messageIcons)
    {
        if (!_keysByData.TryGetValue(data, out var key))
        {
            key = _keysByData.Count.ToString(CultureInfo.InvariantCulture);
            _keysByData.Add(data, key);
            messageIcons.Add(key, data);
        }

        return key;
    }
}
