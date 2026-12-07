// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aspire.Cli.Diagnostics;

/// <summary>
/// Owns the naming, ownership marker, and retention of automatic CLI log files in the dedicated logs directory.
/// </summary>
/// <remarks>
/// A file is managed only when its name matches <see cref="GenerateLogFilePath"/> and its first line is the
/// marker written by <see cref="WriteHeader"/> for that same name. Custom <c>--log-file</c> targets and legacy
/// logs have no marker, so they are never pruned even when their names look generated.
/// </remarks>
internal static partial class ManagedLogFiles
{
    // Keep a useful diagnostic history even when background tools invoke the CLI frequently.
    // The limit includes the current process's file.
    private const int RetainedLogFileCount = 1000;

    // Limit filesystem work on the startup path when many tracked logs have accumulated.
    private const int MaxPrunedLogFilesPerRun = 100;
    internal const string PruneLockFileName = "log-retention.lock";
    private const string HeaderPrefix = "# Aspire CLI managed diagnostic log: ";
    private const string HeaderPidPrefix = " (pid ";

    // Process start times and file timestamps come from different clocks and can have coarse precision.
    private static readonly TimeSpan s_processStartTimeTolerance = TimeSpan.FromSeconds(2);

    // Shared by suffix validation and the name regex, so every generated name stays prunable.
    private const string SuffixPattern = "[a-z0-9-]+";

    /// <summary>
    /// Generates a unique, chronologically-sortable managed log file path.
    /// </summary>
    /// <param name="logsDirectory">The directory where log files will be written.</param>
    /// <param name="timeProvider">The time provider for timestamp generation.</param>
    /// <param name="suffix">An optional suffix inserted before <c>_managed.log</c>, such as <c>detach-child</c>. It may
    /// contain only ASCII lowercase letters, digits, and hyphens, because pruning recognizes only those names.</param>
    /// <exception cref="ArgumentException"><paramref name="suffix"/> is empty or contains any other character.</exception>
    internal static string GenerateLogFilePath(string logsDirectory, TimeProvider timeProvider, string? suffix = null)
    {
        if (suffix is not null && !SuffixRegex().IsMatch(suffix))
        {
            throw new ArgumentException("The suffix must be one or more ASCII lowercase letters, digits, or hyphens.", nameof(suffix));
        }

        var timestamp = timeProvider.GetUtcNow().ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var id = Guid.NewGuid().ToString("N")[..8];
        var name = suffix is null
            ? $"cli_{timestamp}_{id}_managed.log"
            : $"cli_{timestamp}_{id}_{suffix}_managed.log";
        return Path.Combine(logsDirectory, name);
    }

    /// <summary>
    /// Writes the ownership marker that makes a newly created log file eligible for pruning.
    /// </summary>
    /// <remarks>
    /// The marker records the current process ID so pruning can skip a log whose writer is still running
    /// even where file locks are not enforced.
    /// </remarks>
    internal static void WriteHeader(TextWriter writer, string logFilePath)
    {
        writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{HeaderPrefix}{Path.GetFileName(logFilePath)}{HeaderPidPrefix}{Environment.ProcessId})"));
    }

    // Most CLI invocations create a log file, and tools such as the VS Code extension poll
    // commands like `aspire ps`, so the logs directory grows without bound unless old files are removed.
    // Pruning is best-effort, and any file that cannot be deleted is left for a later run.
    /// <summary>
    /// Deletes the oldest managed log files beyond the retention limit.
    /// </summary>
    /// <param name="logsDirectory">The dedicated logs directory.</param>
    /// <param name="reserveSlot">Whether the caller is about to create a managed log that counts toward the limit.</param>
    internal static void Prune(string logsDirectory, bool reserveSlot)
    {
        // A concurrent CLI can perform the sweep instead; never wait for it on the startup path.
        using var pruneLock = TryAcquirePruneLock(logsDirectory);
        if (pruneLock is null)
        {
            return;
        }

        FileInfo[] logFiles;
        try
        {
            // Do not follow links that may point outside the logs directory. Excluding them here also
            // keeps them out of the retention count and the prune loop.
            logFiles = new DirectoryInfo(logsDirectory).GetFiles("cli_*_managed.log")
                .Where(file => GeneratedLogFileNameRegex().IsMatch(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        // The count uses names only, so a run within the limit opens no files. Headers are read only for the
        // files this run tries to delete.
        var excessCount = logFiles.Length - (RetainedLogFileCount - (reserveSlot ? 1 : 0));
        if (excessCount <= 0)
        {
            return;
        }

        // Only files that are gone count toward the per-run limit. Otherwise old logs that can't be deleted, such
        // as logs held open by long-running commands, could fill the limit on every run and keep newer inactive
        // logs from ever being pruned. A file that another CLI process pruned first also counts, so concurrent
        // runs that see the same excess do not each delete it again from newer logs.
        var prunedCount = 0;
        foreach (var file in logFiles.OrderBy(file => file.LastWriteTimeUtc))
        {
            switch (TryDeleteInactiveLogFile(file))
            {
                case DeleteResult.Deleted or DeleteResult.AlreadyGone:
                    prunedCount++;
                    break;

                // A file without the marker, such as a custom --log-file that uses a generated name, does not
                // count toward the limit. Unmarked files newer than the last one checked are not seen, so they
                // can still lead to pruning more managed logs than needed. The per-run cap applies only to
                // deletions, so many old unmarked files can't use it up and stop managed logs from being pruned.
                case DeleteResult.NotManaged:
                    excessCount--;
                    break;
            }

            if (prunedCount >= Math.Min(excessCount, MaxPrunedLogFilesPerRun))
            {
                break;
            }
        }
    }

    private static FileStream? TryAcquirePruneLock(string logsDirectory)
    {
        try
        {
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

            // Unlike FileLock, leave this file in place: deleting it on release can let Unix processes
            // lock different inodes, and must not remove a pre-existing user file at this path.
            return new FileStream(Path.Combine(logsDirectory, PruneLockFileName), options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Matches names produced by GenerateLogFilePath, for example:
    //   cli_20260212T180000_1a2b3c4d_managed.log
    //   cli_20260212T180000_1a2b3c4d_detach-child_managed.log
    // Both regexes end with \z because $ would also match before a trailing newline.
    [GeneratedRegex(@"^cli_[0-9]{8}T[0-9]{6}_[0-9a-f]{8}(?:_" + SuffixPattern + @")?_managed\.log\z")]
    private static partial Regex GeneratedLogFileNameRegex();

    [GeneratedRegex("^" + SuffixPattern + @"\z")]
    private static partial Regex SuffixRegex();

    private static DeleteResult TryDeleteInactiveLogFile(FileInfo file)
    {
        try
        {
            // Long-running commands such as `aspire run` keep their log open with FileShare.Read.
            // On Unix .NET enforces exclusive access with an advisory flock, which may be unavailable, for
            // example on network filesystems or when DOTNET_SYSTEM_IO_DISABLEFILELOCKING is set, so the
            // writer's process ID in the header is checked as well.
            // Windows must allow delete sharing so File.Delete can mark this open file for deletion.
            var share = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, share);
            if (!TryReadHeader(stream, file.Name, out var writerProcessId))
            {
                return DeleteResult.NotManaged;
            }

            if (IsWriterRunning(writerProcessId, file))
            {
                return DeleteResult.InUse;
            }

            File.Delete(file.FullName);
            return DeleteResult.Deleted;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return DeleteResult.AlreadyGone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DeleteResult.InUse;
        }
    }

    // A process ID can be reused after its process exits, so a running process counts as the writer only if
    // it started before the log was created. When its start time can't be read, the log is kept.
    private static bool IsWriterRunning(int processId, FileInfo file)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return false;
            }

            file.Refresh();
            return process.StartTime.ToUniversalTime() <= file.CreationTimeUtc + s_processStartTimeTolerance;
        }
        catch (ArgumentException)
        {
            // No process has this ID.
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception)
        {
            return true;
        }
    }

    // Managed files start with a header line that names the file itself and the process that wrote it, for example:
    //   # Aspire CLI managed diagnostic log: cli_20260212T180000_1a2b3c4d_detach-child_managed.log (pid 12345)
    // The reader skips the UTF-8 byte order mark that StreamWriter writes first, and only the first character
    // of the "\n" or "\r\n" line ending is checked. Binding the marker to the filename keeps a renamed copy
    // from becoming another managed log.
    private static bool TryReadHeader(Stream stream, string fileName, out int processId)
    {
        processId = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        var expectedPrefix = HeaderPrefix + fileName + HeaderPidPrefix;

        // The ID is at most 10 digits, followed by ")" and the first line-ending character.
        Span<char> header = stackalloc char[expectedPrefix.Length + 12];
        header = header[..reader.ReadBlock(header)];
        if (!header.StartsWith(expectedPrefix))
        {
            return false;
        }

        var rest = header[expectedPrefix.Length..];
        var end = rest.IndexOf(')');
        return end > 0
            && end + 1 < rest.Length
            && rest[end + 1] is '\r' or '\n'
            && int.TryParse(rest[..end], NumberStyles.None, CultureInfo.InvariantCulture, out processId);
    }

    private enum DeleteResult
    {
        Deleted,
        AlreadyGone,
        NotManaged,
        InUse,
    }
}
