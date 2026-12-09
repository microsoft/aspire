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
internal static partial class ManagedLogFiles
{
    // Arbitrarily chosen to balance a long diagnostic history with avoiding excessive storage.
    private const int RetainedLogFileCount = 1000;

    // A larger batch drains old logs in a few background sweeps without delaying command startup.
    private const int MaxPrunedLogFilesPerRun = 1000;
    // Keep room for failed deletes among the oldest candidates so they do not consume every sweep's budget.
    private const int MaxTrackedLogFilesPerRun = RetainedLogFileCount + MaxPrunedLogFilesPerRun;
    internal const string PruneLockFileName = "prune.lock";

    private const string DetachChildSuffix = "detach-child";
    private const string LogTimestampFormat = "yyyyMMdd'T'HHmmss";
    private const string DetachChildLogTimestampFormat = "yyyyMMdd'T'HHmmssfff";
    private const string LogFileNamePattern = @"^cli_[0-9]{8}T[0-9]{6}_[0-9a-f]{8}\.log\z|^cli_[0-9]{8}T[0-9]{9}_detach-child_[0-9a-f]{32}\.log\z";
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

    internal static bool IsManagedLogFileName(string fileName) => GeneratedLogFileNameRegex().IsMatch(fileName);

    private static bool IsReservedLogFileName(string fileName) => ReservedLogFileNameRegex().IsMatch(fileName);

    internal static bool IsReservedLogFilePath(string logFilePath, string logsDirectory)
    {
        var unresolvedInputPath = OperatingSystem.IsWindows()
            ? logFilePath.Replace('/', '\\')
            : logFilePath;
        var unresolvedFileName = Path.GetFileName(unresolvedInputPath);
        var unresolvedStreamSeparator = unresolvedFileName.IndexOf(':');
        if (unresolvedStreamSeparator >= 0)
        {
            unresolvedFileName = unresolvedFileName[..unresolvedStreamSeparator];
        }

        var isReservedWindowsFileName = OperatingSystem.IsWindows()
            && ReservedLogFileNameRegex().IsMatch(unresolvedFileName);
        if ((IsUnresolvedWindowsNamespace(unresolvedInputPath) || HasWindowsDirectoryStream(unresolvedInputPath))
            && isReservedWindowsFileName)
        {
            return true;
        }

        var fullInputPath = Path.GetFullPath(logFilePath);
        var inputFileName = Path.GetFileName(fullInputPath);
        if (OperatingSystem.IsWindows())
        {
            // Windows stream syntax can alias the unnamed data stream of a managed log.
            var streamSeparator = inputFileName.IndexOf(':');
            if (streamSeparator >= 0)
            {
                inputFileName = inputFileName[..streamSeparator];
            }

            if (IsUnresolvedWindowsNamespace(fullInputPath) || HasWindowsDirectoryStream(fullInputPath))
            {
                return ReservedLogFileNameRegex().IsMatch(inputFileName);
            }
        }

        var fullLogFilePath = PathNormalizer.ResolveToFilesystemPath(NormalizeWindowsPathNamespace(fullInputPath));
        var resolvedFileName = Path.GetFileName(fullLogFilePath);
        if (OperatingSystem.IsWindows())
        {
            var resolvedStreamSeparator = resolvedFileName.IndexOf(':');
            if (resolvedStreamSeparator >= 0)
            {
                resolvedFileName = resolvedFileName[..resolvedStreamSeparator];
            }

            var rootLength = Path.GetPathRoot(fullLogFilePath)?.Length ?? 0;
            var streamSeparator = fullLogFilePath.IndexOf(':', rootLength);
            var streamSuffix = streamSeparator < 0 ? string.Empty : fullLogFilePath[streamSeparator..];
            var pathWithoutStream = streamSeparator < 0 ? fullLogFilePath : fullLogFilePath[..streamSeparator];
            if (!TryResolveWindowsShortPathAliases(pathWithoutStream, out var resolvedPath))
            {
                return IsReservedLogFileName(inputFileName) || IsReservedLogFileName(resolvedFileName);
            }

            fullLogFilePath = resolvedPath + streamSuffix;
        }
        else if (OperatingSystem.IsLinux())
        {
            if (!TryResolveLinuxCaseInsensitiveAliases(fullLogFilePath, out fullLogFilePath))
            {
                return IsReservedLogFileName(inputFileName) || IsReservedLogFileName(resolvedFileName);
            }
        }

        var fileName = Path.GetFileName(fullLogFilePath);
        if (OperatingSystem.IsWindows())
        {
            var streamSeparator = fileName.IndexOf(':');
            if (streamSeparator >= 0)
            {
                fileName = fileName[..streamSeparator];
            }
        }

        var directory = Path.GetDirectoryName(fullLogFilePath);
        if (directory is not null)
        {
            // Resolve the existing parent separately: the file itself may not exist yet, in which
            // case casing resolution of the full path can leave the parent's spelling unchanged.
            directory = PathNormalizer.ResolveToFilesystemPath(directory);
        }
        var fullLogsDirectory = Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveToFilesystemPath(NormalizeWindowsPathNamespace(Path.GetFullPath(logsDirectory))));
        var fullCompletedDirectory = Path.TrimEndingDirectorySeparator(PathNormalizer.ResolveToFilesystemPath(NormalizeWindowsPathNamespace(Path.GetFullPath(GetCompletedDirectory(logsDirectory)))));

        if (OperatingSystem.IsWindows())
        {
            if (directory is null
                || !TryResolveWindowsShortPathAliases(directory, out directory)
                || !TryResolveWindowsShortPathAliases(fullLogsDirectory, out fullLogsDirectory)
                || !TryResolveWindowsShortPathAliases(fullCompletedDirectory, out fullCompletedDirectory))
            {
                // An unresolved Windows alias cannot safely be proven outside the reserved directories.
                return ReservedLogFileNameRegex().IsMatch(fileName);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (!TryResolveLinuxCaseInsensitiveAliases(fullLogsDirectory, out fullLogsDirectory)
                || !TryResolveLinuxCaseInsensitiveAliases(fullCompletedDirectory, out fullCompletedDirectory))
            {
                return ReservedLogFileNameRegex().IsMatch(fileName);
            }
        }

        var normalizedDirectory = directory is null ? null : Path.TrimEndingDirectorySeparator(directory);

        if (normalizedDirectory is null)
        {
            return false;
        }

        var comparison = GetPathComparison(normalizedDirectory);
        var isReservedLogName = comparison == StringComparison.OrdinalIgnoreCase
            ? ReservedLogFileNameRegex().IsMatch(fileName)
            : IsManagedLogFileName(fileName);

        // The completed directory stores marker files using the corresponding automatic log name.
        // Reserve those names there so a custom log cannot collide with or be mistaken for a marker.
        return isReservedLogName
            && (string.Equals(normalizedDirectory, fullLogsDirectory, comparison)
                || string.Equals(normalizedDirectory, fullCompletedDirectory, comparison));
    }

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

    private static bool HasWindowsDirectoryStream(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var directory = Path.GetDirectoryName(path);
        if (directory is null)
        {
            return false;
        }

        var rootLength = Path.GetPathRoot(directory)?.Length ?? 0;
        return directory.IndexOf(':', rootLength) >= 0;
    }

    private static unsafe bool TryResolveWindowsShortPathAliases(string path, out string resolvedPath)
    {
        resolvedPath = path;
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        var suffix = new Stack<string>();
        var existingPath = path;
        while (!Directory.Exists(existingPath) && !File.Exists(existingPath))
        {
            var segment = Path.GetFileName(existingPath);
            var parent = Path.GetDirectoryName(existingPath);
            if (string.IsNullOrEmpty(segment) || string.IsNullOrEmpty(parent))
            {
                return false;
            }

            suffix.Push(segment);
            existingPath = parent;
        }

        // Extended Windows paths can preserve 8.3 aliases that differ from the canonical log path.
        var buffer = new char[32768];
        uint length;
        fixed (char* bufferPointer = buffer)
        {
            length = GetLongPathName(existingPath, bufferPointer, (uint)buffer.Length);
        }

        if (length == 0 || length >= (uint)buffer.Length)
        {
            return false;
        }

        resolvedPath = new string(buffer, 0, (int)length);
        while (suffix.TryPop(out var segment))
        {
            resolvedPath = Path.Combine(resolvedPath, segment);
        }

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
        return Path.Combine(aspireHomeDirectory, "cli", "log-retention");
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
        if (!IsManagedLogFileName(Path.GetFileName(logFilePath)))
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
                    remainingDeleteCount--;
                    TryDeleteFile(GetCompletionMarkerPath(logsDirectory, candidate.File.FullName));
                    break;
                case LogFileDeleteResult.Missing:
                    remainingDeleteCount--;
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

                if (!IsManagedLogFileName(Path.GetFileName(path)))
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

                if (IsManagedLogFileName(Path.GetFileName(markerPath))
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
            if (!IsManagedLogFileName(marker.Name))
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

    private static void EnsureRetentionDirectory(string logsDirectory)
    {
        var retentionDirectory = GetRetentionDirectory(logsDirectory);
        var cliDirectory = Directory.GetParent(retentionDirectory)?.FullName
            ?? throw new ArgumentException("The retention directory must have a parent directory.", nameof(logsDirectory));
        DirectoryHelper.CreateWithOwnerOnlyPermissions(cliDirectory);
        DirectoryHelper.CreateWithOwnerOnlyPermissions(retentionDirectory);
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
