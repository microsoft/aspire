// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Aspire.Tray;

/// <summary>Reads Git repository and worktree metadata from the filesystem.</summary>
internal static partial class TrayGitCheckoutReader
{
    public static TrayGitCheckout? Read(string appHostPath)
    {
        try
        {
            appHostPath = Path.GetFullPath(appHostPath);
            if (!System.IO.Directory.Exists(Path.GetDirectoryName(appHostPath)))
            {
                // A removed checkout must not inherit Git metadata from an unrelated ancestor.
                return null;
            }
            for (var root = Path.GetDirectoryName(appHostPath); root is not null; root = Path.GetDirectoryName(root))
            {
                var git = Path.Combine(root, ".git");
                if (File.Exists(git))
                {
                    // Linked worktrees use "gitdir: /repo/.git/worktrees/cart"; relative paths
                    // are relative to the pointer file, not the tray's working directory.
                    var pointer = ReadMetadata(git);
                    if (!pointer.StartsWith("gitdir:", StringComparison.Ordinal))
                    {
                        return null;
                    }
                    // Resolve links first: Git resolves a relative pointer from the real directory,
                    // while Path.GetFullPath would cancel ".." against a link's own name.
                    var realRoot = ResolveLinks(root);
                    git = ResolveLinks(Path.GetFullPath(pointer[7..].Trim(), realRoot));
                    var backPointer = Path.Combine(git, "gitdir");
                    // A copied checkout retains its old .git pointer. Git's administrative
                    // gitdir file must point back to this checkout's .git, not the original.
                    // Git writes both pointers with symbolic links resolved, while an AppHost can be
                    // reported through a link (/tmp and /var on macOS, or a linked workspace folder),
                    // so compare the real paths.
                    if (!File.Exists(Path.Combine(git, "commondir")) || !File.Exists(backPointer)
                        || !TrayAppHostPath.Comparer.Equals(ResolveLinks(Path.GetFullPath(ReadMetadata(backPointer), git)),
                            Path.Combine(realRoot, ".git")))
                    {
                        return null;
                    }
                }
                else if (!System.IO.Directory.Exists(git))
                {
                    continue;
                }

                // commondir usually contains "../..". HEAD belongs to the individual checkout.
                // https://git-scm.com/docs/gitrepository-layout
                var commonFile = Path.Combine(git, "commondir");
                var common = File.Exists(commonFile) ? Path.GetFullPath(ReadMetadata(commonFile), git) : git;
                if (!System.IO.Directory.Exists(common) || !File.Exists(Path.Combine(common, "HEAD")))
                {
                    return null;
                }
                var headFile = Path.Combine(git, "HEAD");
                if (!File.Exists(headFile))
                {
                    return null;
                }
                var head = ReadMetadata(headFile);
                const string BranchPrefix = "ref: refs/heads/";
                var label = head.StartsWith(BranchPrefix, StringComparison.Ordinal) ? head[BranchPrefix.Length..] : Path.GetFileName(root);
                if (string.IsNullOrWhiteSpace(label))
                {
                    label = Path.GetFileName(root);
                }
                if (string.IsNullOrWhiteSpace(label))
                {
                    // A checkout mounted as a drive root (subst X: C:\src\cart) has no name of its
                    // own, so name it after the directory behind the drive.
                    label = Path.GetFileName(Path.TrimEndingDirectorySeparator(ResolveLinks(root)));
                }
                var relative = Path.GetRelativePath(root, appHostPath);
                // The real path identifies the repository, however each checkout was reached.
                common = Path.TrimEndingDirectorySeparator(ResolveLinks(common));
                // Match the platform's path comparison without making branch labels case-insensitive.
                var key = OperatingSystem.IsWindows()
                    ? new TrayApplicationKey(common.ToUpperInvariant(), relative.ToUpperInvariant())
                    : new TrayApplicationKey(common, relative);
                // Ordinary repositories store metadata in <checkout>/.git; bare repositories
                // commonly use <name>.git directly, with no main checkout. Use a synthetic
                // <name> root for presentation so the parent directory does not name the app.
                // https://git-scm.com/docs/git-worktree
                var commonName = Path.GetFileName(common);
                var canonicalRoot = commonName.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(common) ?? root
                    : commonName.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                        ? common[..^4] : common;
                var canonicalPath = Path.Combine(canonicalRoot, relative);
                return new(key, root, label.ReplaceLineEndings(" ").Replace('\t', ' '), canonicalPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // Missing or unreadable Git metadata must never hide an AppHost or guess a group.
        }
        return null;
    }

    /// <summary>
    /// Returns the real path, with symbolic links and junctions resolved in every existing segment.
    /// <see cref="Path.GetFullPath(string)"/> does not follow links, and
    /// <see cref="FileSystemInfo.ResolveLinkTarget"/> only follows one in the last segment. On
    /// Windows the result is also free of substituted drives and of 8.3 short names, including in
    /// extended-length paths, which <see cref="Path.GetFullPath(string)"/> leaves as they are.
    /// </summary>
    private static string ResolveLinks(string path)
    {
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && GetWindowsFinalPath(path) is { } final)
        {
            return final;
        }
        // A link's target can itself lie under a link. Start over from the target, with a bound
        // so a cycle of links ends instead of looping.
        for (var followed = 0; followed < 32; followed++)
        {
            var root = Path.GetPathRoot(path) ?? "";
            var resolved = root;
            string? restart = null;
            var segments = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length; i++)
            {
                resolved = Path.Combine(resolved, segments[i]);
                // Every segment but the last is a directory, so one query usually answers both
                // whether it exists and whether it is a link.
                FileSystemInfo info = new DirectoryInfo(resolved);
                if (!info.Exists)
                {
                    info = new FileInfo(resolved);
                    if (!info.Exists)
                    {
                        // Nothing below a missing segment can be a link.
                        return Path.Combine([resolved, .. segments[(i + 1)..]]);
                    }
                }
                // Symbolic links carry this attribute on every platform, as do Windows junctions.
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    restart = Path.Combine([target.FullName, .. segments[(i + 1)..]]);
                    break;
                }
            }
            if (restart is null)
            {
                return resolved;
            }
            path = Path.GetFullPath(restart);
        }
        throw new IOException("Too many levels of symbolic links.");
    }

    /// <summary>
    /// Asks Windows for the path it opens, or returns null when the path cannot be opened (a
    /// missing segment, for example), in which case the caller walks the segments instead.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static unsafe string? GetWindowsFinalPath(string path)
    {
        // No access rights are requested, so this works on a directory whose contents the user may
        // not read, and FILE_FLAG_BACKUP_SEMANTICS is what lets CreateFile open a directory at all.
        // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-createfilew
        const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000;
        // CreateFile rejects a path of MAX_PATH (260) characters or more unless it is in the
        // extended-length form, whatever the process's long path setting. Without the prefix a
        // checkout near that limit would resolve here while its longer ".git" path fell back to
        // the segment walk, and the two results would no longer be comparable.
        // https://learn.microsoft.com/windows/win32/fileio/maximum-file-path-limitation
        var extended = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
        using var handle = CreateFile(extended, 0, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            return null;
        }
        // Flags 0 are FILE_NAME_NORMALIZED | VOLUME_NAME_DOS: long names, on a drive letter. The
        // result is the length without the terminator when it fits, and the size needed otherwise.
        // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew
        var buffer = new char[512];
        var length = Query();
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = Query();
        }
        if (length == 0 || length > buffer.Length)
        {
            return null;
        }

        uint Query()
        {
            fixed (char* pointer = buffer)
            {
                return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            }
        }
        // The path comes back in the extended-length form:
        //   \\?\C:\src\shop\.git
        //   \\?\UNC\server\share\shop\.git
        // Anything else, such as a volume without a drive letter, is only valid with its prefix.
        var final = new string(buffer, 0, (int)length);
        const string UncPrefix = @"\\?\UNC\";
        const string Prefix = @"\\?\";
        return final.StartsWith(UncPrefix, StringComparison.Ordinal) ? @"\\" + final[UncPrefix.Length..]
            : final.StartsWith(Prefix, StringComparison.Ordinal) && final.Length > Prefix.Length + 1 && final[Prefix.Length + 1] == ':'
                ? final[Prefix.Length..]
            : final;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags);

    private static string ReadMetadata(string path)
    {
        // Git replaces refs by renaming a lock file over them. Presentation reads must
        // permit that replacement, including on Windows, rather than blocking git switch.
        using var stream = OpenMetadata(path);
        using var reader = new StreamReader(stream);
        var buffer = new char[4097];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        return length <= 4096 ? new string(buffer, 0, length).Trim() : throw new IOException("Git metadata exceeds 4096 characters.");
    }

    internal static FileStream OpenMetadata(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
