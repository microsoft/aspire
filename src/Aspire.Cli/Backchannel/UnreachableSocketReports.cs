// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Aspire.Shared;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Records which unreachable AppHost sockets a CLI run has already kept a diagnostic log for.
/// </summary>
/// <remarks>
/// Tools such as the VS Code extension poll commands like <c>aspire ps</c>. If every poll kept its log while an
/// unreachable socket remained, those logs would quickly evict every other retained log. A marker file per socket
/// lets only the first run that reports a socket keep its log, and a socket recreated at the same path gets a new
/// creation time, so it is reported again. This is best-effort: the marker is read and then written without a
/// lock, so runs that report the same socket at the same moment can each keep their log.
/// </remarks>
internal static class UnreachableSocketReports
{
    private const string MarkerDirectoryName = "unreachable-sockets";

    /// <summary>
    /// Records that <paramref name="socketPath"/> was found unreachable.
    /// </summary>
    /// <param name="logsDirectory">The dedicated logs directory.</param>
    /// <param name="socketPath">The unreachable socket.</param>
    /// <returns><see langword="true"/> unless an earlier run already reported this socket, including when the
    /// marker can't be read or written.</returns>
    internal static bool TryRecordFirstReport(string logsDirectory, string socketPath)
    {
        try
        {
            var socket = new FileInfo(socketPath);
            if (!socket.Exists)
            {
                return true;
            }

            // Marker content is the socket's creation time in UTC ticks, then the socket path, for example:
            //   638745840000000000
            //   /home/user/.aspire/cli/backchannels/auxi.sock.1a2b3c4d.12345
            var socketCreationTicks = socket.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            // Markers contain socket paths, so both directories are owner-only. The logs directory is created
            // explicitly because a custom --log-file can leave it missing, and on Unix creating a nested directory
            // applies the requested mode only to the last segment.
            DirectoryHelper.CreateWithOwnerOnlyPermissions(logsDirectory);
            var markerDirectory = DirectoryHelper.CreateWithOwnerOnlyPermissions(Path.Combine(logsDirectory, MarkerDirectoryName));
            var markerPath = Path.Combine(markerDirectory.FullName, GetMarkerFileName(socketPath));
            if (TryReadMarker(markerPath, out var recordedTicks, out _) && recordedTicks == socketCreationTicks)
            {
                return false;
            }

            File.WriteAllText(markerPath, socketCreationTicks + "\n" + socketPath);
            DeleteMarkersForRemovedSockets(markerDirectory);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string GetMarkerFileName(string socketPath)
        => Convert.ToHexString(XxHash3.Hash(Encoding.UTF8.GetBytes(socketPath))).ToLowerInvariant();

    private static bool TryReadMarker(string markerPath, out string creationTicks, out string socketPath)
    {
        creationTicks = string.Empty;
        socketPath = string.Empty;
        try
        {
            var lines = File.ReadAllLines(markerPath);
            if (lines is not [var ticks, var path])
            {
                return false;
            }

            creationTicks = ticks;
            socketPath = path;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Markers are written only when a socket is first reported, so this cleanup runs rarely. Markers for removed
    // sockets are deleted the next time any socket is first reported. A file is treated as a marker only when its
    // name is the hash of the socket path it records, so unrelated files in the directory are left alone.
    private static void DeleteMarkersForRemovedSockets(DirectoryInfo markerDirectory)
    {
        foreach (var marker in markerDirectory.EnumerateFiles())
        {
            try
            {
                if (TryReadMarker(marker.FullName, out var creationTicks, out var socketPath) &&
                    long.TryParse(creationTicks, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                    marker.Name == GetMarkerFileName(socketPath) &&
                    !File.Exists(socketPath))
                {
                    marker.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A marker that can't be removed now is retried the next time a socket is first reported.
            }
        }
    }
}
