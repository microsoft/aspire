// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Aspire.Cli.Diagnostics;
using Aspire.Shared;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Tracks best-effort diagnostic reports for unreachable AppHost sockets.
/// </summary>
/// <remarks>
/// Tools such as the VS Code extension poll commands like <c>aspire ps</c>. If every poll kept its log while an
/// unreachable socket remained, those logs would quickly evict every other retained log. A marker file per socket
/// lets only the first run that reports a socket keep its log. Reports are keyed by path and observed creation
/// time, so a change in either allows another report. The marker is read and written without a lock, so runs
/// that report the same socket at the same moment can each keep their log. Markers are stored with the other
/// log retention metadata under <c>cli/log-retention</c> in the Aspire home, not in the logs directory.
/// </remarks>
internal static class UnreachableSocketReports
{
    private const string MarkerDirectoryName = "unreachable-sockets";
    private const string CleanupMarkerDirectoryName = "unreachable-socket-cleanup";

    // XxHash3 produces 8 bytes, written as 16 lowercase hex characters.
    private const int MarkerFileNameLength = 16;

    /// <summary>
    /// Records that <paramref name="socketPath"/> was found unreachable.
    /// </summary>
    /// <param name="logsDirectory">The dedicated logs directory.</param>
    /// <param name="socketPath">The unreachable socket.</param>
    /// <returns><see langword="true"/> unless an earlier run already reported this socket, including when the
    /// marker can't be read or written.</returns>
    internal static bool TryRecordFirstReport(string logsDirectory, string socketPath)
        => TryRecordFirstReport(logsDirectory, socketPath, MarkerDirectoryName);

    // A read-only discovery report must not suppress the first failed attempt to remove the socket.
    internal static bool TryRecordFirstCleanupAttempt(string logsDirectory, string socketPath)
        => TryRecordFirstReport(logsDirectory, socketPath, CleanupMarkerDirectoryName);

    internal static string GetMarkerDirectory(string logsDirectory)
        => Path.Combine(AutomaticLogFiles.GetRetentionDirectory(logsDirectory), MarkerDirectoryName);

    internal static string GetCleanupMarkerDirectory(string logsDirectory)
        => Path.Combine(AutomaticLogFiles.GetRetentionDirectory(logsDirectory), CleanupMarkerDirectoryName);

    /// <summary>
    /// Deletes all unreachable socket markers, so the next run that reports each socket keeps its log.
    /// </summary>
    /// <param name="logsDirectory">The dedicated logs directory.</param>
    /// <returns>The number of markers deleted. Files that aren't markers are left in place.</returns>
    internal static int ClearMarkers(string logsDirectory)
    {
        var deletedCount = 0;
        foreach (var markerDirectory in new[] { GetMarkerDirectory(logsDirectory), GetCleanupMarkerDirectory(logsDirectory) })
        {
            var directory = new DirectoryInfo(markerDirectory);
            if (!directory.Exists)
            {
                continue;
            }

            foreach (var marker in directory.EnumerateFiles())
            {
                if (!IsMarkerFileName(marker.Name))
                {
                    continue;
                }

                try
                {
                    marker.Delete();
                    deletedCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A marker that can't be removed only suppresses one more retained log for its socket.
                }
            }
        }

        return deletedCount;
    }

    private static bool TryRecordFirstReport(string logsDirectory, string socketPath, string markerDirectoryName)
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
            // Markers contain socket paths, so on Unix every directory level is owner-only.
            var retentionDirectory = AutomaticLogFiles.EnsureRetentionDirectory(logsDirectory);
            var markerDirectory = DirectoryHelper.CreateWithOwnerOnlyPermissions(Path.Combine(retentionDirectory, markerDirectoryName));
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

    // Checks only the name, without opening the file, so an unrelated file such as a FIFO can't block a scan.
    private static bool IsMarkerFileName(string fileName)
        => fileName.Length == MarkerFileNameLength && fileName.All(static c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    private static bool TryReadMarker(string markerPath, out string creationTicks, out string socketPath)
    {
        creationTicks = string.Empty;
        socketPath = string.Empty;
        try
        {
            // Split on the first newline only: a Unix socket path can itself contain a newline.
            var content = File.ReadAllText(markerPath);
            var separator = content.IndexOf('\n');
            if (separator < 0)
            {
                return false;
            }

            creationTicks = content[..separator];
            socketPath = content[(separator + 1)..];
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
            if (!IsMarkerFileName(marker.Name))
            {
                continue;
            }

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
