// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.InteropServices;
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

    // A larger batch drains old logs in a few background sweeps without delaying command startup.
    private const int MaxPrunedLogFilesPerRun = 1000;
    // Keep extra candidates so a sweep can get past some failed deletes without paging the directory.
    private const int MaxTrackedLogFilesPerRun = RetainedLogFileCount + MaxPrunedLogFilesPerRun;
    internal const string PruneLockFileName = "prune.lock";

    private const string DetachChildSuffix = "detach-child";
    private const string RetentionDirectoryName = "log-retention";
    private const string LogTimestampFormat = "yyyyMMdd'T'HHmmss";
    private const string DetachChildLogTimestampFormat = "yyyyMMdd'T'HHmmssfff";
    private const string DetachedChildLogFileNamePattern = @"^cli_[0-9]{8}T[0-9]{9}_detach-child_[0-9a-f]{32}\.log\z";
    private const string LogFileNamePattern = @"^cli_[0-9]{8}T[0-9]{6}_[0-9a-f]{8}\.log\z|" + DetachedChildLogFileNamePattern;
    private static readonly TimeSpan s_unmarkedLogRetention = TimeSpan.FromDays(7);
    private static readonly IComparer<PrunePriority> s_newestFirstComparer = Comparer<PrunePriority>.Create(static (left, right) => ComparePrunePriority(right, left));

    /// <summary>
    /// Generates a unique, chronologically-sortable automatic log file path.
    /// </summary>
    /// <param name="logsDirectory">The directory where log files will be written.</param>
    /// <param name="timeProvider">The time provider for timestamp generation.</param>
    /// <param name="suffix">The detached-child suffix, when generating a detached child's log path.</param>
    internal static string GenerateLogFilePath(string logsDirectory, TimeProvider timeProvider, string? suffix = null)
    {
        var (timestamp, id) = suffix switch
        {
            null => (timeProvider.GetUtcNow().ToString(LogTimestampFormat, CultureInfo.InvariantCulture), Guid.NewGuid().ToString("N")[..8]),
            DetachChildSuffix => (timeProvider.GetUtcNow().ToString(DetachChildLogTimestampFormat, CultureInfo.InvariantCulture), Guid.NewGuid().ToString("N")),
            _ => throw new ArgumentException($"The only supported log file suffix is '{DetachChildSuffix}'.", nameof(suffix))
        };

        var name = suffix is null
            ? $"cli_{timestamp}_{id}.log"
            : $"cli_{timestamp}_{suffix}_{id}.log";
        return Path.Combine(logsDirectory, name);
    }

    internal static bool IsGeneratedLogFileName(string fileName) => GeneratedLogFileNameRegex().IsMatch(fileName);

    internal static bool IsDetachedChildLogFileName(string fileName) => DetachedChildLogFileNameRegex().IsMatch(fileName);

    private static bool IsReservedLogFileName(string fileName) => ReservedLogFileNameRegex().IsMatch(fileName);

    internal static bool IsReservedLogFilePath(string logFilePath, string logsDirectory)
    {
        logsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizeWindowsPathNamespace(logsDirectory)));
        var retentionDirectory = GetRetentionDirectory(logsDirectory);
        var completedDirectory = GetCompletedDirectory(logsDirectory);
        var pruneLockPath = Path.Combine(retentionDirectory, PruneLockFileName);

        if (OperatingSystem.IsWindows())
        {
            logFilePath = logFilePath.Replace('/', '\\');
            if (IsUnresolvedWindowsNamespace(logFilePath))
            {
                // Without a known volume or share, there is no reliable directory comparison.
                return HasPotentiallyReservedName(logFilePath);
            }
        }

        var inputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizeWindowsPathNamespace(logFilePath)));
        if (OperatingSystem.IsWindows())
        {
            // NTFS accepts stream suffixes on directory components as well as file components.
            // Compare "logs::$INDEX_ALLOCATION\cli_...log::$DATA" to its underlying path.
            var rootLength = Path.GetPathRoot(inputPath)?.Length ?? 0;
            inputPath = Path.Join(inputPath[..rootLength], string.Join('\\',
                inputPath[rootLength..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(WithoutStreamSuffix)));
        }

        // Check the lexical spelling even if permissions prevent alias resolution, or the reserved
        // path itself is a symlink. A descendant cannot use prune.lock as a directory.
        if (IsReservedPath(inputPath, logsDirectory, retentionDirectory, completedDirectory, pruneLockPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return true;
        }

        var inputResolved = TryResolveLogPath(inputPath, out var resolvedPath);
        var logsResolved = TryResolveLogPath(logsDirectory, out var resolvedLogsDirectory);
        var retentionResolved = TryResolveLogPath(retentionDirectory, out var resolvedRetentionDirectory);
        var completedResolved = TryResolveLogPath(completedDirectory, out var resolvedCompletedDirectory);
        var lockResolved = TryResolveLogPath(pruneLockPath, out var resolvedPruneLockPath);

        var directory = Path.GetDirectoryName(resolvedPath);
        if (directory is null)
        {
            return false;
        }

        var fullyResolved = inputResolved && logsResolved && retentionResolved && completedResolved && lockResolved;
        var comparison = fullyResolved ? GetPathComparison(directory) : StringComparison.OrdinalIgnoreCase;
        if (IsReservedPath(resolvedPath, resolvedLogsDirectory, resolvedRetentionDirectory, resolvedCompletedDirectory, resolvedPruneLockPath, comparison))
        {
            return true;
        }

        // Alias resolution can fail after following a symlink, for example under a Linux
        // directory that can be traversed but not enumerated. Retain and check both spellings.
        return !fullyResolved
            && (IsReservedPath(inputPath, logsDirectory, retentionDirectory, completedDirectory, pruneLockPath, comparison)
                || IsReservedPath(resolvedPath, logsDirectory, retentionDirectory, completedDirectory, pruneLockPath, comparison)
                || IsReservedLogFileName(Path.GetFileName(inputPath))
                || IsReservedLogFileName(Path.GetFileName(resolvedPath)));
    }

    private static bool IsReservedPath(string path, string logs, string retention, string completed, string pruneLock, StringComparison comparison)
    {
        if (string.Equals(path, logs, comparison)
            || string.Equals(path, retention, comparison)
            || string.Equals(path, completed, comparison)
            || string.Equals(path, pruneLock, comparison)
            || path.StartsWith(pruneLock + Path.DirectorySeparatorChar, comparison))
        {
            return true;
        }

        var fileName = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);
        // The completed directory stores marker files using the corresponding automatic log name.
        return (comparison == StringComparison.OrdinalIgnoreCase ? IsReservedLogFileName(fileName) : IsGeneratedLogFileName(fileName))
            && (string.Equals(directory, logs, comparison) || string.Equals(directory, completed, comparison));
    }

    private static bool TryResolveLogPath(string path, out string resolvedPath)
    {
        if (!PathNormalizer.TryResolveSymlinks(path, out resolvedPath))
        {
            resolvedPath = Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveSymlinks(path));
            return false;
        }

        resolvedPath = Path.TrimEndingDirectorySeparator(resolvedPath);
        if (OperatingSystem.IsLinux())
        {
            return TryResolveLinuxCaseInsensitiveAliases(resolvedPath, out resolvedPath);
        }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return true;
        }

        // Resolve the longest existing prefix. On macOS, casing and Unicode normalization can
        // differ even when the new file (or retention directory) does not exist yet.
        var suffix = new Stack<string>();
        var existingPath = resolvedPath;
        while (!Path.Exists(existingPath))
        {
            var parent = Path.GetDirectoryName(existingPath);
            if (parent is null)
            {
                return false;
            }

            suffix.Push(Path.GetFileName(existingPath));
            existingPath = parent;
        }

        if (!(OperatingSystem.IsWindows()
            ? TryResolveWindowsShortPathAliases(existingPath, out var canonicalPath)
            : PathNormalizer.TryResolveToFilesystemPath(existingPath, out canonicalPath)))
        {
            return false;
        }

        while (suffix.TryPop(out var segment))
        {
            canonicalPath = Path.Combine(canonicalPath, segment);
        }

        resolvedPath = canonicalPath;
        return true;
    }

    private static bool HasPotentiallyReservedName(string path)
    {
        var names = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0)
        {
            return false;
        }

        return IsReservedLogFileName(WithoutStreamSuffix(names[^1]))
            || WithoutStreamSuffix(names[^1]).Equals("logs", StringComparison.OrdinalIgnoreCase)
            || names.Select(WithoutStreamSuffix).Any(name =>
                name.Equals(RetentionDirectoryName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(PruneLockFileName, StringComparison.OrdinalIgnoreCase));
    }

    private static string WithoutStreamSuffix(string name)
        => name.IndexOf(':') is var separator && separator >= 0 ? name[..separator] : name;

    private static StringComparison GetPathComparison(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return StringComparison.OrdinalIgnoreCase;
        }

        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return StringComparison.Ordinal;
        }

        var existingDirectory = directory;
        while (!Directory.Exists(existingDirectory))
        {
            existingDirectory = Path.GetDirectoryName(existingDirectory)!;
            if (string.IsNullOrEmpty(existingDirectory))
            {
                return StringComparison.OrdinalIgnoreCase;
            }
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(existingDirectory))
            {
                var name = Path.GetFileName(entry);
                for (var index = 0; index < name.Length; index++)
                {
                    var character = name[index];
                    var caseVariant = char.IsUpper(character)
                        ? char.ToLowerInvariant(character)
                        : char.ToUpperInvariant(character);
                    if (caseVariant == character)
                    {
                        continue;
                    }

                    var alternate = Path.Combine(existingDirectory, name[..index] + caseVariant + name[(index + 1)..]);
                    if (!Path.Exists(alternate))
                    {
                        return StringComparison.Ordinal;
                    }

                    if (OperatingSystem.IsLinux())
                    {
                        if (!TryResolveLinuxCaseInsensitiveAliases(Path.GetFullPath(alternate), out var resolvedAlternate))
                        {
                            return StringComparison.OrdinalIgnoreCase;
                        }

                        return string.Equals(
                            Path.GetFullPath(entry),
                            resolvedAlternate,
                            StringComparison.Ordinal)
                                ? StringComparison.OrdinalIgnoreCase
                                : StringComparison.Ordinal;
                    }

                    return string.Equals(
                        PathNormalizer.ResolvePathCasing(Path.GetFullPath(entry)),
                        PathNormalizer.ResolvePathCasing(Path.GetFullPath(alternate)),
                        StringComparison.Ordinal)
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StringComparison.OrdinalIgnoreCase;
        }

        return StringComparison.OrdinalIgnoreCase;
    }

    internal static string NormalizeWindowsPathNamespace(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        if (IsWindowsDriveNamespacePath(path))
        {
            return path[4..];
        }

        return path;
    }

    private static bool IsUnresolvedWindowsNamespace(string path)
        => OperatingSystem.IsWindows()
            && (path.StartsWith(@"\\?\", StringComparison.Ordinal)
                || path.StartsWith(@"\\.\", StringComparison.Ordinal)
                || path.StartsWith(@"\??\", StringComparison.Ordinal))
            && !path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase)
            && !IsWindowsDriveNamespacePath(path);

    private static bool IsWindowsDriveNamespacePath(string path)
        => OperatingSystem.IsWindows()
            && path.Length > 6
            && (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            && char.IsAsciiLetter(path[4])
            && path[5] == ':'
            && path[6] == '\\';

    private static unsafe bool TryResolveWindowsShortPathAliases(string path, out string resolvedPath)
    {
        resolvedPath = path;
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        // Windows paths can preserve 8.3 aliases that differ from the canonical log path.
        var buffer = new char[32768];
        uint length;
        fixed (char* bufferPointer = buffer)
        {
            length = GetLongPathName(path, bufferPointer, (uint)buffer.Length);
        }

        if (length == 0 || length >= (uint)buffer.Length)
        {
            return false;
        }

        resolvedPath = new string(buffer, 0, (int)length);
        return true;
    }

    private static bool TryResolveLinuxCaseInsensitiveAliases(string path, out string resolvedPath)
    {
        resolvedPath = path;
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var current = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            if (!Path.Exists(candidate))
            {
                current = candidate;
                continue;
            }

            try
            {
                string? caseInsensitiveMatch = null;
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    var entryName = Path.GetFileName(entry);
                    if (string.Equals(entryName, segment, StringComparison.Ordinal))
                    {
                        caseInsensitiveMatch = entry;
                        break;
                    }

                    if (caseInsensitiveMatch is null
                        && string.Equals(entryName, segment, StringComparison.OrdinalIgnoreCase))
                    {
                        caseInsensitiveMatch = entry;
                    }
                }

                current = caseInsensitiveMatch ?? candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        resolvedPath = current;
        return true;
    }

    private static int ComparePrunePriority(PrunePriority left, PrunePriority right)
    {
        var timestampComparison = left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc);
        return timestampComparison != 0
            ? timestampComparison
            : StringComparer.Ordinal.Compare(left.FullName, right.FullName);
    }

    internal static string GetRetentionDirectory(string logsDirectory)
    {
        var aspireHomeDirectory = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(logsDirectory)))?.FullName
            ?? throw new ArgumentException("The logs directory must have a parent directory.", nameof(logsDirectory));
        return Path.Combine(aspireHomeDirectory, "cli", RetentionDirectoryName);
    }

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

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.Read
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var marker = new FileStream(GetCompletionMarkerPath(logsDirectory, logFilePath), options);
        marker.SetLength(0);
    }

    /// <summary>
    /// Starts a retention sweep on a background thread.
    /// </summary>
    internal static Task PruneInBackgroundAsync(string logsDirectory, CancellationToken cancellationToken)
        => Task.Run(() => Prune(logsDirectory, cancellationToken), CancellationToken.None);

    /// <summary>
    /// Deletes the oldest eligible log files beyond the retention limit.
    /// </summary>
    internal static void Prune(string logsDirectory)
        => Prune(logsDirectory, CancellationToken.None);

    internal static void Prune(string logsDirectory, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        using var pruneLock = TryAcquirePruneLock(logsDirectory);
        if (pruneLock is null || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var completedDirectory = GetCompletedDirectory(logsDirectory);
        // This cutoff is a heuristic: it reclaims legacy and crash logs without writer PIDs, but a quiet detached
        // session can still be active after a week without writes.
        var cutoff = DateTime.UtcNow - s_unmarkedLogRetention;
        if (!TryGetPruneCandidates(logsDirectory, cutoff, cancellationToken, out var candidates, out var eligibleCount))
        {
            return;
        }

        var remainingDeleteCount = Math.Min(
            eligibleCount - RetainedLogFileCount,
            MaxPrunedLogFilesPerRun);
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

            if (!IsEligibleForPruning(candidate.File, logsDirectory, cutoff))
            {
                remainingDeleteCount--;
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            switch (TryDeleteLogFile(candidate.File))
            {
                case LogFileDeleteResult.Deleted:
                case LogFileDeleteResult.Missing:
                    remainingDeleteCount--;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // A later sweep can remove the now-orphaned marker.
                        return;
                    }

                    TryDeleteFile(GetCompletionMarkerPath(logsDirectory, candidate.File.FullName));
                    break;
            }
        }

        CleanupOrphanedMarkers(logsDirectory, completedDirectory, cancellationToken);
    }

    private static bool TryGetPruneCandidates(
        string logsDirectory,
        DateTime cutoff,
        CancellationToken cancellationToken,
        out List<(FileInfo File, PrunePriority Priority)> selectedCandidates,
        out int eligibleCount)
    {
        var candidates = new PriorityQueue<(FileInfo File, PrunePriority Priority), PrunePriority>(s_newestFirstComparer);
        eligibleCount = 0;

        try
        {
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false
            };

            foreach (var path in Directory.EnumerateFiles(logsDirectory, "cli_*.log", options))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    selectedCandidates = [];
                    return false;
                }

                if (!IsGeneratedLogFileName(Path.GetFileName(path)))
                {
                    continue;
                }

                var file = new FileInfo(path);
                if (!IsEligibleForPruning(file, logsDirectory, cutoff))
                {
                    continue;
                }

                eligibleCount++;
                var priority = new PrunePriority(file.LastWriteTimeUtc, file.FullName);
                if (candidates.Count < MaxTrackedLogFilesPerRun)
                {
                    candidates.Enqueue((file, priority), priority);
                }
                else if (candidates.TryPeek(out _, out var newestCandidatePriority)
                    && ComparePrunePriority(priority, newestCandidatePriority) < 0)
                {
                    candidates.Dequeue();
                    candidates.Enqueue((file, priority), priority);
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            selectedCandidates = [];
            return false;
        }

        var oldestFirstComparer = Comparer<PrunePriority>.Create(ComparePrunePriority);
        selectedCandidates = candidates.UnorderedItems
            .Select(item => item.Element)
            .OrderBy(candidate => candidate.Priority, oldestFirstComparer)
            .ToList();
        return true;
    }

    internal static FileStream? TryAcquirePruneLock(string logsDirectory)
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
        var retentionDirectory = GetRetentionDirectory(logsDirectory);
        EnsureRetentionDirectory(logsDirectory);

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 1
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        // Keep this file in place: deleting it can let Unix processes lock different inodes.
        return new FileStream(Path.Combine(retentionDirectory, PruneLockFileName), options);
    }

    private static void CleanupOrphanedMarkers(string logsDirectory, string completedDirectory, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var markerPath in Directory.EnumerateFiles(completedDirectory, "*.log"))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (IsGeneratedLogFileName(Path.GetFileName(markerPath))
                    && IsFileAbsent(Path.Combine(logsDirectory, Path.GetFileName(markerPath))))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    TryDeleteFile(markerPath);
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            // A later sweep can retry marker cleanup.
        }
    }

    internal static int ClearCompletionMarkers(string logsDirectory)
    {
        var completedDirectory = new DirectoryInfo(GetCompletedDirectory(logsDirectory));
        if (!completedDirectory.Exists)
        {
            return 0;
        }

        var deletedCount = 0;
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false
        };
        foreach (var marker in completedDirectory.EnumerateFiles("*", options))
        {
            if (!IsGeneratedLogFileName(marker.Name))
            {
                continue;
            }

            if (!IsFileAbsent(Path.Combine(logsDirectory, marker.Name)))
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
                // Continue clearing other markers when a file is temporarily unavailable.
            }
        }

        return deletedCount;
    }

    internal static bool IsEligibleForPruning(FileInfo file, string logsDirectory, DateTime cutoff)
    {
        try
        {
            file.Refresh();
            if (!file.Exists)
            {
                return false;
            }

            // A recent generated name keeps an unmarked log out of pruning even if its filesystem timestamp was backdated.
            return File.Exists(GetCompletionMarkerPath(logsDirectory, file.FullName))
                || (file.LastWriteTimeUtc <= cutoff && !HasRecentLogNameTimestamp(file.Name, cutoff));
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
        var format = timestampLength switch
        {
            15 => LogTimestampFormat,
            18 => DetachChildLogTimestampFormat,
            _ => null
        };

        return format is not null
            && DateTime.TryParseExact(nameAfterPrefix[..timestampLength], format, CultureInfo.InvariantCulture,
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
        var cliDirectory = Directory.GetParent(retentionDirectory)?.FullName
            ?? throw new ArgumentException("The retention directory must have a parent directory.", nameof(logsDirectory));
        // On Unix, creating a nested directory applies the requested mode only to the last segment, so each
        // level is created explicitly.
        DirectoryHelper.CreateWithOwnerOnlyPermissions(cliDirectory);
        DirectoryHelper.CreateWithOwnerOnlyPermissions(retentionDirectory);
        return retentionDirectory;
    }

    private static LogFileDeleteResult TryDeleteLogFile(FileInfo file)
    {
        try
        {
            if (!file.Exists)
            {
                return LogFileDeleteResult.Missing;
            }

            File.Delete(file.FullName);
            return File.Exists(file.FullName)
                ? LogFileDeleteResult.Failed
                : LogFileDeleteResult.Deleted;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return LogFileDeleteResult.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LogFileDeleteResult.Failed;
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

    [GeneratedRegex(LogFileNamePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedLogFileNameRegex();

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetLongPathName(string shortPath, char* longPath, uint bufferLength);

    private readonly record struct PrunePriority(DateTime LastWriteTimeUtc, string FullName);

    private enum LogFileDeleteResult
    {
        Deleted,
        Missing,
        Failed
    }
}
