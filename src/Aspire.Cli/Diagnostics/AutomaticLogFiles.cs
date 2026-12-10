// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Hosting.Utils;
using Aspire.Shared;

namespace Aspire.Cli.Diagnostics;

/// <summary>
/// Owns the naming and retention of automatic CLI log files in the dedicated logs directory.
/// </summary>
internal static partial class AutomaticLogFiles
{
    // Arbitrarily chosen to balance a long diagnostic history with avoiding excessive storage.
    private const int RetainedLogFileCount = 1000;

    // A large batch drains a backlog of old logs in a few background sweeps.
    private const int MaxPrunedLogFilesPerRun = 10_000;

    // Bounds the cost of a sweep in very large directories, where examining every file could take minutes.
    private const int MaxExaminedFilesPerRun = 50_000;
    internal const string PruneLockFileName = "prune.lock";

    private const string RetentionDirectoryName = "log-retention";
    private const string LogTimestampFormat = "yyyyMMdd'T'HHmmss";
    private const string DetachedChildLogTimestampFormat = "yyyyMMdd'T'HHmmssfff";
    private const string DetachedChildLogFileNamePattern = @"^cli_[0-9]{8}T[0-9]{9}_detach-child_[0-9a-f]{32}\.log\z";
    private const string LogFileNamePattern = @"^cli_[0-9]{8}T[0-9]{6}_[0-9a-f]{8}\.log\z|" + DetachedChildLogFileNamePattern;
    private static readonly string[] s_logTimestampFormats = [LogTimestampFormat, DetachedChildLogTimestampFormat];
    private static readonly TimeSpan s_unmarkedLogRetention = TimeSpan.FromDays(7);

    // Retention scans only direct children and never follow links out of the CLI-owned directories.
    private static readonly EnumerationOptions s_retentionEnumerationOptions = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    /// <summary>
    /// Generates a unique, chronologically-sortable automatic log file path, for example
    /// <c>cli_20261209T110000_12345678.log</c>.
    /// </summary>
    /// <param name="logsDirectory">The directory where log files will be written.</param>
    /// <param name="timeProvider">The time provider for timestamp generation.</param>
    internal static string GenerateLogFilePath(string logsDirectory, TimeProvider timeProvider)
    {
        var timestamp = timeProvider.GetUtcNow().ToString(LogTimestampFormat, CultureInfo.InvariantCulture);
        return Path.Combine(logsDirectory, $"cli_{timestamp}_{Guid.NewGuid().ToString("N")[..8]}.log");
    }

    /// <summary>
    /// Generates an automatic log file path for a detached child process, for example
    /// <c>cli_20261209T110000123_detach-child_0123456789abcdef0123456789abcdef.log</c>.
    /// </summary>
    /// <remarks>
    /// The parent chooses this path and passes it to the child.
    /// </remarks>
    /// <param name="logsDirectory">The directory where log files will be written.</param>
    /// <param name="timeProvider">The time provider for timestamp generation.</param>
    internal static string GenerateDetachedChildLogFilePath(string logsDirectory, TimeProvider timeProvider)
    {
        var timestamp = timeProvider.GetUtcNow().ToString(DetachedChildLogTimestampFormat, CultureInfo.InvariantCulture);
        return Path.Combine(logsDirectory, $"cli_{timestamp}_detach-child_{Guid.NewGuid():N}.log");
    }

    internal static bool IsGeneratedLogFileName(string fileName) => GeneratedLogFileNameRegex().IsMatch(fileName);

    internal static bool IsDetachedChildLogFileName(string fileName) => DetachedChildLogFileNameRegex().IsMatch(fileName);

    /// <summary>
    /// Determines whether a custom log path is inside the CLI-managed <c>logs</c> or <c>cli</c> directories.
    /// </summary>
    /// <remarks>
    /// This is a best-effort check that keeps custom logs from interfering with CLI-managed files, such as
    /// automatic logs being pruned or retention markers being overwritten. It isn't a security boundary.
    /// A path is reserved when it is the same as or below either directory, either as written or after
    /// resolving symbolic links, for example <c>~/.aspire/logs/debug.log</c> or a link that points into
    /// <c>~/.aspire/cli</c>. Paths are compared case-insensitively on every platform, so case variants
    /// are reserved even on case-sensitive filesystems. Other aliases, such as Windows short names,
    /// alternate data streams, or device paths, aren't recognized.
    /// </remarks>
    internal static bool IsReservedLogFilePath(string logFilePath, string logsDirectory)
    {
        logsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logsDirectory));
        var cliDirectory = GetCliDirectory(logsDirectory);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logFilePath));

        // Check the path as written first so the common case doesn't touch the filesystem.
        if (IsSameOrBelow(path, logsDirectory) || IsSameOrBelow(path, cliDirectory))
        {
            return true;
        }

        var resolvedPath = ResolveSymlinks(path);
        return IsSameOrBelow(resolvedPath, ResolveSymlinks(logsDirectory))
            || IsSameOrBelow(resolvedPath, ResolveSymlinks(cliDirectory));

        static string ResolveSymlinks(string path) => Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveSymlinks(path));

        static bool IsSameOrBelow(string path, string reservedPath)
            => string.Equals(path, reservedPath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(reservedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetCliDirectory(string logsDirectory)
    {
        var aspireHomeDirectory = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(logsDirectory)))?.FullName
            ?? throw new ArgumentException("The logs directory must have a parent directory.", nameof(logsDirectory));
        return Path.Combine(aspireHomeDirectory, "cli");
    }

    internal static string GetRetentionDirectory(string logsDirectory) => Path.Combine(GetCliDirectory(logsDirectory), RetentionDirectoryName);

    internal static string GetCompletedDirectory(string logsDirectory) => Path.Combine(GetRetentionDirectory(logsDirectory), "completed");

    internal static string GetCompletionMarkerPath(string logsDirectory, string logFilePath)
        => Path.Combine(GetCompletedDirectory(logsDirectory), Path.GetFileName(logFilePath));

    internal static void ClearCompletionMarker(string logsDirectory, string logFilePath)
    {
        var markerPath = GetCompletionMarkerPath(logsDirectory, logFilePath);
        if (File.Exists(markerPath))
        {
            File.Delete(markerPath);
        }
    }

    internal static void WriteCompletionMarker(string logsDirectory, string logFilePath)
    {
        if (!IsGeneratedLogFileName(Path.GetFileName(logFilePath)))
        {
            return;
        }

        var completedDirectory = GetCompletedDirectory(logsDirectory);
        EnsureRetentionDirectory(logsDirectory);
        DirectoryHelper.CreateWithOwnerOnlyPermissions(completedDirectory);

        using var marker = OpenOwnerOnlyFile(GetCompletionMarkerPath(logsDirectory, logFilePath), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        marker.SetLength(0);
    }

    /// <summary>
    /// Opens a retention file, creating it readable and writable only by the current user on Unix.
    /// </summary>
    internal static FileStream OpenOwnerOnlyFile(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize = 4096)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = share,
            BufferSize = bufferSize
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    /// <summary>
    /// Starts a retention sweep on a background thread.
    /// </summary>
    internal static Task PruneInBackgroundAsync(string logsDirectory, CancellationToken cancellationToken)
        => Task.Run(() => Prune(logsDirectory, cancellationToken), CancellationToken.None);

    /// <summary>
    /// Deletes the oldest eligible log files beyond the retention limit.
    /// </summary>
    internal static void Prune(string logsDirectory, CancellationToken cancellationToken = default)
        => Prune(logsDirectory, MaxPrunedLogFilesPerRun, MaxExaminedFilesPerRun, cancellationToken);

    /// <summary>
    /// Deletes up to <paramref name="maxDeletes"/> of the oldest eligible log files beyond the retention limit,
    /// examining at most <paramref name="maxExaminedFiles"/> log files and completion markers.
    /// </summary>
    internal static void Prune(string logsDirectory, int maxDeletes, int maxExaminedFiles, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        using var pruneLock = TryAcquirePruneLock(logsDirectory);
        if (pruneLock is null)
        {
            return;
        }

        // This cutoff is a heuristic: it reclaims legacy and crash logs without writer PIDs, but a quiet detached
        // session can still be active after a week without writes.
        var cutoff = DateTime.UtcNow - s_unmarkedLogRetention;
        var completedDirectory = GetCompletedDirectory(logsDirectory);
        if (!TryGetPruneCandidates(logsDirectory, completedDirectory, cutoff, RetainedLogFileCount + maxDeletes, maxExaminedFiles, cancellationToken, out var candidates))
        {
            return;
        }

        var remainingDeleteCount = candidates.Count - RetainedLogFileCount;
        foreach (var candidate in candidates)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (remainingDeleteCount <= 0)
            {
                break;
            }

            // A candidate can stop being eligible after the scan, for example when it is deleted, rewritten,
            // or reopened by a new writer. It then no longer counts toward the eligible logs found, so one fewer
            // deletion is needed to get back to the retained count.
            candidate.File.Refresh();
            if (!IsEligibleForPruningCore(candidate.File, completedDirectory, cutoff))
            {
                remainingDeleteCount--;
                continue;
            }

            if (TryDeleteLogFile(candidate.File))
            {
                remainingDeleteCount--;
                TryDeleteFile(Path.Combine(completedDirectory, candidate.File.Name));
            }
        }

        // Remove markers whose logs were deleted elsewhere, such as by a user or by a sweep that stopped early.
        DeleteMarkers(
            completedDirectory,
            marker => IsCompletionMarkerForMissingLog(logsDirectory, marker),
            maxExaminedFiles,
            cancellationToken);
    }

    /// <summary>
    /// Collects eligible logs sorted oldest first, stopping once <paramref name="maxCandidates"/> are found or
    /// <paramref name="maxExaminedFiles"/> logs have been examined.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stopping early keeps the time and memory of a sweep bounded in directories with hundreds of thousands of
    /// logs, at the cost of strict oldest-first deletion across the whole directory. Later sweeps continue the work.
    /// </para>
    /// <para>
    /// Generated names start with a UTC timestamp and NTFS enumerates in name order, so on Windows the logs found
    /// first are the oldest. Other filesystems can enumerate in any order, so a sweep can delete a log while an
    /// older one remains. A log is only deleted when at least <see cref="RetainedLogFileCount"/> newer eligible logs
    /// were found, so the newest eligible logs are always retained.
    /// </para>
    /// <para>
    /// Ineligible logs still count toward <paramref name="maxExaminedFiles"/>. When they fill the examined limit, a
    /// sweep deletes nothing until those logs complete or age past the unmarked retention period.
    /// </para>
    /// </remarks>
    private static bool TryGetPruneCandidates(
        string logsDirectory,
        string completedDirectory,
        DateTime cutoff,
        int maxCandidates,
        int maxExaminedFiles,
        CancellationToken cancellationToken,
        out List<(FileInfo File, PrunePriority Priority)> candidates)
    {
        candidates = [];
        var examinedCount = 0;

        try
        {
            foreach (var file in new DirectoryInfo(logsDirectory).EnumerateFiles("cli_*.log", s_retentionEnumerationOptions))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    candidates = [];
                    return false;
                }

                if (++examinedCount > maxExaminedFiles)
                {
                    break;
                }

                // Enumeration populates the file's metadata, so this check doesn't read the log's attributes again.
                if (!IsGeneratedLogFileName(file.Name) || !IsEligibleForPruningCore(file, completedDirectory, cutoff))
                {
                    continue;
                }

                candidates.Add((file, new PrunePriority(file.LastWriteTimeUtc, file.FullName)));
                if (candidates.Count >= maxCandidates)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            candidates = [];
            return false;
        }

        candidates.Sort(static (left, right) => left.Priority.CompareTo(right.Priority));
        return true;
    }

    private static FileStream? TryAcquirePruneLock(string logsDirectory)
    {
        try
        {
            return AcquirePruneLock(logsDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static FileStream AcquirePruneLock(string logsDirectory)
    {
        var retentionDirectory = EnsureRetentionDirectory(logsDirectory);

        // Keep this file in place: deleting it can let Unix processes lock different inodes.
        return OpenOwnerOnlyFile(Path.Combine(retentionDirectory, PruneLockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
    }

    /// <summary>
    /// Acquires the prune lock, waiting up to a second for a concurrent sweep to release it.
    /// </summary>
    internal static async Task<FileStream> AcquirePruneLockAsync(string logsDirectory, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var start = timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return AcquirePruneLock(logsDirectory);
            }
            catch (IOException) when (timeProvider.GetElapsedTime(start) < TimeSpan.FromSeconds(1))
            {
                // A concurrent sweep normally holds the lock briefly. Preserve the final filesystem
                // error if it remains unavailable instead of treating every failure as contention.
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Deletes completion markers whose logs no longer exist.
    /// </summary>
    /// <returns>The number of markers deleted.</returns>
    internal static int ClearCompletionMarkers(string logsDirectory)
        => DeleteMarkers(GetCompletedDirectory(logsDirectory), marker => IsCompletionMarkerForMissingLog(logsDirectory, marker));

    private static bool IsCompletionMarkerForMissingLog(string logsDirectory, FileInfo marker)
        => IsGeneratedLogFileName(marker.Name) && IsFileAbsent(Path.Combine(logsDirectory, marker.Name));

    /// <summary>
    /// Deletes the direct children of a retention marker directory that match <paramref name="shouldDelete"/>.
    /// </summary>
    /// <remarks>
    /// Cleanup is best effort. A missing or unreadable directory deletes nothing, and a marker that can't be
    /// deleted or that is beyond <paramref name="maxExaminedMarkers"/> is left for a later cleanup.
    /// </remarks>
    /// <returns>The number of markers deleted.</returns>
    internal static int DeleteMarkers(
        string markerDirectory,
        Func<FileInfo, bool> shouldDelete,
        int maxExaminedMarkers = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        var deletedCount = 0;
        var examinedCount = 0;
        try
        {
            foreach (var marker in new DirectoryInfo(markerDirectory).EnumerateFiles("*", s_retentionEnumerationOptions))
            {
                if (cancellationToken.IsCancellationRequested || ++examinedCount > maxExaminedMarkers)
                {
                    break;
                }

                if (!shouldDelete(marker))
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
                    // Leave the marker for a later cleanup and continue with the others.
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            // A later cleanup can retry the directory.
        }

        return deletedCount;
    }

    internal static bool IsEligibleForPruning(FileInfo file, string logsDirectory, DateTime cutoff)
    {
        file.Refresh();
        return IsEligibleForPruningCore(file, GetCompletedDirectory(logsDirectory), cutoff);
    }

    // Uses the file's cached metadata. The timestamp checks run before the marker lookup so an old log doesn't
    // need another filesystem call.
    private static bool IsEligibleForPruningCore(FileInfo file, string completedDirectory, DateTime cutoff)
    {
        try
        {
            // A recent generated name keeps an unmarked log out of pruning even if its filesystem timestamp was backdated.
            return file.Exists
                && ((file.LastWriteTimeUtc <= cutoff && !HasRecentLogNameTimestamp(file.Name, cutoff))
                    || File.Exists(Path.Combine(completedDirectory, file.Name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasRecentLogNameTimestamp(string fileName, DateTime cutoff)
    {
        // The UTC timestamp ends at the second underscore: cli_20261209T110000_12345678.log
        // or cli_20261209T110000123_detach-child_0123456789abcdef0123456789abcdef.log.
        const string prefix = "cli_";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var nameAfterPrefix = fileName.AsSpan(prefix.Length);
        var timestampLength = nameAfterPrefix.IndexOf('_');

        return timestampLength >= 0
            && DateTime.TryParseExact(nameAfterPrefix[..timestampLength], s_logTimestampFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestampUtc)
            && timestampUtc > cutoff;
    }

    private static bool IsFileAbsent(string filePath)
    {
        try
        {
            _ = File.GetAttributes(filePath);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string EnsureRetentionDirectory(string logsDirectory)
    {
        var retentionDirectory = GetRetentionDirectory(logsDirectory);
        // On Unix, creating a nested directory applies the requested mode only to the last segment, so each
        // level is created explicitly.
        DirectoryHelper.CreateWithOwnerOnlyPermissions(GetCliDirectory(logsDirectory));
        DirectoryHelper.CreateWithOwnerOnlyPermissions(retentionDirectory);
        return retentionDirectory;
    }

    // Returns true when the log was deleted or was already gone.
    private static bool TryDeleteLogFile(FileInfo file)
    {
        try
        {
            File.Delete(file.FullName);
            // On Windows, a file that another process opened with delete sharing can stay visible until it's closed.
            return !File.Exists(file.FullName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave a marker that cannot be removed for a later sweep.
        }
    }

    [GeneratedRegex(LogFileNamePattern)]
    private static partial Regex GeneratedLogFileNameRegex();

    [GeneratedRegex(DetachedChildLogFileNamePattern)]
    private static partial Regex DetachedChildLogFileNameRegex();

    // Orders logs oldest first, using the path to break timestamp ties deterministically.
    private readonly record struct PrunePriority(DateTime LastWriteTimeUtc, string FullName) : IComparable<PrunePriority>
    {
        public int CompareTo(PrunePriority other)
        {
            var timestampComparison = LastWriteTimeUtc.CompareTo(other.LastWriteTimeUtc);
            return timestampComparison != 0
                ? timestampComparison
                : StringComparer.Ordinal.Compare(FullName, other.FullName);
        }
    }
}
