// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Reflection;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// The .NET watcher that the repository pins for each supported SDK major (eng/Versions.props), as the project file stamps
/// it on this assembly. The packed Aspire.Hosting.Dotnet must ship exactly these watchers.
/// </summary>
internal static class PinnedWatchers
{
    // One AssemblyMetadata item per SDK major, for example:
    //   [assembly: AssemblyMetadata("AspireDotnetWatchPinnedVersion.10", "10.0.405")]
    private const string MetadataKeyPrefix = "AspireDotnetWatchPinnedVersion.";

    /// <summary>
    /// Gets the pinned watcher version of each SDK major, ordered by major.
    /// </summary>
    public static IReadOnlyDictionary<int, string> Versions { get; } = ReadVersions();

    /// <summary>
    /// Returns whether <paramref name="version"/> is a prerelease, such as the release candidate of a new SDK major. Those
    /// watchers ship without the Aspire versions runtimeconfig.
    /// </summary>
    public static bool IsPrerelease(string version) => version.Contains('-', StringComparison.Ordinal);

    private static SortedDictionary<int, string> ReadVersions()
    {
        var versions = new SortedDictionary<int, string>();
        foreach (var attribute in typeof(PinnedWatchers).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attribute.Key.StartsWith(MetadataKeyPrefix, StringComparison.Ordinal) && attribute.Value is { Length: > 0 } version)
            {
                versions.Add(int.Parse(attribute.Key.AsSpan(MetadataKeyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture), version);
            }
        }

        return versions.Count > 0
            ? versions
            : throw new InvalidOperationException($"The test assembly has no '{MetadataKeyPrefix}<SDK major>' metadata; see the project file.");
    }
}
